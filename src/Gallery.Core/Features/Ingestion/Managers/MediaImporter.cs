using Gallery.Core.Features.Media.Processors;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Media;
using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Features.Ingestion.Managers.Models;
using Gallery.Core.Features.Ingestion.Managers.Reporters;
using Gallery.Core.Features.Ingestion.Managers.Scanners;
using Gallery.Core.Features.Ingestion.Managers.Validators;
using Gallery.Core.Features.Validators;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Core.Features.Ingestion.Processors;
using SixLabors.ImageSharp;

namespace Gallery.Core.Features.Ingestion.Managers;

/// <summary>Runs ingestion against the catalog selected by the caller's vault lease.</summary>
internal sealed class MediaImporter(IGalleryStore galleryStore, SemaphoreSlim catalogGate, ImportMediaPreparer importMediaPreparer)
{
    private static readonly object TimingObserverFailureFileGate = new();
    private const string TimingObserverFailureFileName = ".timing-observer-failures.ndjson";

    public static void ValidateImportName(string name) =>
        ImportRequestValidator.ValidateImportFileExtension(name, IngestionSourceScanner.Extensions);

    public async Task PrepareFingerprintIndexAsync(byte[] key)
    {
        await catalogGate.WaitAsync();
        try { await galleryStore.BackfillFingerprintsAsync(key); }
        finally { catalogGate.Release(); }
    }

    public async Task<ImageRecord> ImportAsync(Stream stream, string name, string sourceFolder,
        string sourcePath, byte[] key, string mediaRoot)
    {
        var preparedImport = await PrepareImportAsync(stream, name, sourceFolder, sourcePath, key, ingestionTimings: null, mediaRoot);
        if (preparedImport is null)
            throw new InvalidOperationException($"'{name}' is already in the gallery.");
        return await PersistImportAsync(preparedImport, name, key);
    }

    private async Task<PreparedImport?> PrepareImportAsync(
        Stream stream, string name, string sourceFolder, string sourcePath, byte[] key,
        IngestionTimings? ingestionTimings, string mediaRoot)
    {
        var sourceIsVideo = IngestionSourceScanner.IsVideoName(name);
        using var memoryStream = await ReadImportContentAsync(stream, name, sourceIsVideo, ingestionTimings);
        var bytes = memoryStream.GetBuffer().AsMemory(0, (int)memoryStream.Length);
        try
        {
            var sourceHash = ComputeSourceHash(bytes, ingestionTimings);
            if (await IsDuplicateImportAsync(sourceHash, key, ingestionTimings)) return null;
            var preparedImport = sourceIsVideo
                ? await importMediaPreparer.PrepareVideoAsync(bytes, name, sourceFolder, sourcePath, sourceHash, key, ingestionTimings, mediaRoot)
                : await ImportMediaPreparer.PrepareImageAsync(memoryStream, name, sourceFolder, sourcePath, sourceHash, key, ingestionTimings, mediaRoot);
            if (stream is FileStream sourceFile)
                preparedImport = preparedImport with
                {
                    ImageRecord = preparedImport.ImageRecord with { SourceCreatedAt = File.GetCreationTimeUtc(sourceFile.SafeFileHandle) }
                };
            return preparedImport;
        }
        finally { CryptographicOperations.ZeroMemory(memoryStream.GetBuffer()); }
    }

    private static async Task<MemoryStream> ReadImportContentAsync(
        Stream stream, string name, bool isVideo, IngestionTimings? ingestionTimings)
    {
        var stageStart = Stopwatch.GetTimestamp();
        var memoryStream = await ImportContentValidator.ReadAsync(stream,
            isVideo ? MediaSizeLimits.MaxVideoBytes : MediaSizeLimits.MaxImageBytes,
            isVideo ? "Video exceeds the 256 MiB limit." : "Image exceeds the 50 MiB limit.");
        ingestionTimings?.Record(IngestionStage.ReadSource, stageStart);
        ingestionTimings?.AddSourceBytes(memoryStream.Length);
        return memoryStream;
    }

    private static string ComputeSourceHash(ReadOnlyMemory<byte> bytes, IngestionTimings? ingestionTimings)
    {
        var stageStart = Stopwatch.GetTimestamp();
        var sourceHash = Convert.ToHexString(SHA256.HashData(bytes.Span));
        ingestionTimings?.Record(IngestionStage.HashSource, stageStart);
        return sourceHash;
    }

    private async Task<bool> IsDuplicateImportAsync(string sourceHash, byte[] key,
        IngestionTimings? ingestionTimings)
    {
        var stageStart = Stopwatch.GetTimestamp();
        await catalogGate.WaitAsync();
        ingestionTimings?.Record(IngestionStage.DuplicateWait, stageStart);
        stageStart = Stopwatch.GetTimestamp();
        try { return await galleryStore.ContainsFingerprintAsync(sourceHash, key); }
        finally
        {
            ingestionTimings?.Record(IngestionStage.DuplicateCheck, stageStart);
            catalogGate.Release();
        }
    }

    private async Task<ImageRecord> PersistImportAsync(PreparedImport preparedImport, string name, byte[] key)
    {
        StagedImport? uncommittedStagedImport = await StagedImportWriter.WriteAsync(preparedImport);
        var importCatalogEntry = uncommittedStagedImport.ImportCatalogEntry;
        try
        {
            var committed = await galleryStore.CommitImportsAsync([importCatalogEntry], key);
            if (committed.DuplicateIds.Length != 0)
                throw new InvalidOperationException($"'{name}' is already in the gallery.");
            uncommittedStagedImport = null;
            return importCatalogEntry.ImageRecord;
        }
        catch (Exception importError)
        {
            if (uncommittedStagedImport is { } stagedImport)
            {
                try { StagedImportWriter.RemoveUncommitted(stagedImport); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    throw new AggregateException(
                        $"Import failed and uncommitted ciphertext remains at '{importCatalogEntry.ImageRecord.StoredPath}'.",
                        importError, cleanupError);
                }
            }
            throw;
        }
    }

    public async Task ImportFolderAsync(string folder, FolderSearchScope folderSearchScope, Action<string>? progress,
        SourceRetention sourceRetention, Func<ImportProgress, Task>? reportProgress,
        Action<IngestionTimingReport>? reportTimings, IngestionOptions ingestionOptions, IngestionScan? ingestionScan,
        IngestionMediaSelection ingestionMediaSelection, string catalogRoot, string mediaRoot, byte[] key)
    {
        folder = ResolveImportFolder(folder);
        ValidateScanIfPresent(ingestionScan, folder, folderSearchScope, catalogRoot, mediaRoot);
        var timingSession = StartTimingSession(reportTimings, folder, mediaRoot, catalogRoot);
        try
        {
            await RunFolderImportAsync(folder, folderSearchScope, progress, sourceRetention, reportProgress,
                ingestionOptions, ingestionScan, ingestionMediaSelection, catalogRoot, mediaRoot, key, timingSession?.Timings);
        }
        finally
        {
            CompleteTimingReport(reportTimings, timingSession, catalogRoot);
        }
    }

    private async Task RunFolderImportAsync(string folder, FolderSearchScope folderSearchScope, Action<string>? progress,
        SourceRetention sourceRetention, Func<ImportProgress, Task>? reportProgress, IngestionOptions ingestionOptions,
        IngestionScan? ingestionScan, IngestionMediaSelection ingestionMediaSelection, string catalogRoot, string mediaRoot,
        byte[] key, IngestionTimings? ingestionTimings)
    {
        await ReportInitialProgressAsync(reportProgress, ingestionScan, ingestionTimings, catalogRoot);
        var mediaPaths = await ResolveMediaPathsAsync(folder, folderSearchScope, ingestionScan, ingestionMediaSelection, ingestionTimings);
        var stageStart = Stopwatch.GetTimestamp();
        await PrepareFingerprintIndexAsync(key);
        ingestionTimings?.Record(IngestionStage.Backfill, stageStart);

        using var progressGate = new SemaphoreSlim(1);
        var progressSnapshot = FolderImportProgress.CreateSnapshotBox(mediaPaths.Length);
        Task ReportFolderProgressAsync(string status, ProgressReportMode progressReportMode, string? name) =>
            FolderImportProgress.ReportAsync(progressGate, progressSnapshot, progress, reportProgress,
                status, progressReportMode, name, catalogRoot, ingestionTimings);
        Task RecordCompletionAsync(PendingImport pendingImport) =>
            FolderImportProgress.RecordCompletionAsync(progressGate, progressSnapshot,
                pendingImport.CommittedRecord is not null, pendingImport.WasSkipped && pendingImport.Failure is null, pendingImport.Failure is not null);

        var failuresByPathIndex = new Exception?[mediaPaths.Length];
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = ingestionOptions.Workers };
        ingestionTimings?.RecordDiscoveryCounts(mediaPaths.Length, ingestionOptions.Workers);
        await ReportFolderProgressAsync("Importing media...", ProgressReportMode.Immediate, null);
        foreach (var indices in Enumerable.Range(0, mediaPaths.Length).Chunk(ingestionOptions.CatalogBatchSize))
        {
            var pendingImports = indices.Select(index => new PendingImport(index, mediaPaths[index])).ToArray();
            Exception? interruption = null;
            try
            {
                await PrepareBatchAsync(pendingImports, parallelOptions, sourceRetention, key, mediaRoot, ingestionTimings,
                    ReportFolderProgressAsync);
                await CommitBatchAsync(pendingImports, key, ingestionTimings);
                await FinalizeBatchAsync(pendingImports, parallelOptions, sourceRetention, key, ingestionTimings,
                    RecordCompletionAsync, ReportFolderProgressAsync, failuresByPathIndex);
            }
            catch (Exception exception)
            {
                interruption = exception;
                throw;
            }
            finally
            {
                await CleanupBatchAsync(pendingImports, ingestionTimings, interruption);
            }
        }

        FolderImportProgress.RecordOutcome(FolderImportProgress.CurrentSnapshot(progressSnapshot), ingestionTimings);
        await ReportFolderProgressAsync(
            mediaPaths.Length == 0 ? "No supported media found." : "Ingestion complete.",
            ProgressReportMode.Immediate, null);
        ThrowImportFailures(folder, failuresByPathIndex);
    }

    private static string ResolveImportFolder(string folder)
    {
        var fullPath = Path.GetFullPath(folder);
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException("Choose an existing local folder.");
        return fullPath;
    }

    private static void ValidateScanIfPresent(
        IngestionScan? ingestionScan, string folder, FolderSearchScope folderSearchScope, string catalogRoot, string mediaRoot)
    {
        if (ingestionScan is not null) IngestionSourceScanner.ValidateScan(ingestionScan, folder, folderSearchScope, catalogRoot, mediaRoot);
    }

    private static async Task ReportInitialProgressAsync(
        Func<ImportProgress, Task>? reportProgress, IngestionScan? ingestionScan, IngestionTimings? ingestionTimings, string vaultRoot)
    {
        if (reportProgress is null) return;
        var reportStart = Stopwatch.GetTimestamp();
        try
        {
            await IngestionProgressCallbackGuard.RunAsync(vaultRoot, () =>
                reportProgress(new ImportProgress(null, 0, 0, 0,
                    ingestionScan is null ? "Scanning selected folder..." : "Checking scanned files and disk space...")));
        }
        finally { ingestionTimings?.Record(IngestionStage.ReportProgress, reportStart); }
    }

    private async Task<string[]> ResolveMediaPathsAsync(
        string folder, FolderSearchScope folderSearchScope, IngestionScan? ingestionScan,
        IngestionMediaSelection ingestionMediaSelection, IngestionTimings? ingestionTimings)
    {
        var stageStart = Stopwatch.GetTimestamp();
        var mediaPaths = await Task.Run(() =>
        {
            if (ingestionScan is null)
                return IngestionSourceScanner.DiscoverMediaPaths(folder, folderSearchScope)
                    .Where(path => IngestionSourceScanner.IsVideoName(path)
                        ? (ingestionMediaSelection & IngestionMediaSelection.Videos) != 0
                        : (ingestionMediaSelection & IngestionMediaSelection.Images) != 0).ToArray();
            var files = ingestionScan.SelectFiles(ingestionMediaSelection);
            if (files.IsEmpty) throw new InvalidOperationException("Select at least one media type with files to ingest.");
            if (files.Any(file => file.IsVideo) && !importMediaPreparer.VideoToolsAreAvailable)
                throw new InvalidOperationException("Install ffmpeg and ffprobe, or disable Include Videos.");
            IngestionSourceScanner.ValidateScannedFiles(files);
            if (!IngestionSourceScanner.MeasureSpace(ingestionScan, files).HasEnoughSpace)
                throw new IOException("There is not enough available disk space for the selected media and catalog growth.");
            return files.Select(file => file.Path).ToArray();
        });
        ingestionTimings?.Record(IngestionStage.Discover, stageStart);
        return mediaPaths;
    }

    private static (IngestionMeasurementStart Start, ConcurrentQueue<IngestionTimingObservation> Observations,
        IngestionTimings Timings)? StartTimingSession(
        Action<IngestionTimingReport>? reportTimings, string folder, string mediaRoot, string catalogRoot)
    {
        if (reportTimings is null) return null;
        var observations = new ConcurrentQueue<IngestionTimingObservation>();
        return (IngestionTimingReports.Start(folder, mediaRoot, catalogRoot),
            observations, new IngestionTimings(observations.Enqueue));
    }

    private static void CompleteTimingReport(Action<IngestionTimingReport>? reportTimings,
        (IngestionMeasurementStart Start, ConcurrentQueue<IngestionTimingObservation> Observations,
            IngestionTimings Timings)? timingSession, string catalogRoot)
    {
        if (reportTimings is null || timingSession is null) return;
        var session = timingSession.Value;
        var completedIngestionMeasurement = new CompletedIngestionMeasurement(session.Start,
            Stopwatch.GetTimestamp(), session.Observations.ToImmutableArray());
        try
        {
            IngestionProgressCallbackGuard.Run(catalogRoot,
                () => reportTimings!(IngestionTimingReports.CreateReport(completedIngestionMeasurement)));
        }
        // code-review: override[pwi.validation-exception-handling.csharp.catch-site-justification] - timing observers are diagnostic only; import outcome must remain authoritative while observer failures are durably recorded for review.
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
        {
            Trace.TraceWarning("Timing observer callback failed with {0}.",
                exception.GetType().FullName ?? exception.GetType().Name);
            RecordTimingObserverFailure(catalogRoot, exception);
            // Timing is diagnostic; an observer failure must not replace the import outcome.
        }
    }

    public async Task VerifyImportedAsync(string id, byte[] key)
    {
        var stored = await galleryStore.ReadVerificationAsync(id, key);
        using var thumbnail = stored.Thumbnail;
        var plain = await StoredMediaProcessor.ReadAsync(stored.Record, key);
        try { ImportVerificationProcessor.Verify(stored.Record, thumbnail.Content.Span, plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void ThrowImportFailures(string folder, Exception?[] failuresByPathIndex)
    {
        var failures = failuresByPathIndex.OfType<Exception>().ToList();
        if (failures.Count == 0) return;
        throw new ImportFolderException($"Importing folder '{folder}' completed with one or more file failures.",
            new LogEventFolderImportFailure(), new ContextualData()
                .Add("Folder", folder).Add("FailureCount", failures.Count), new AggregateException(failures));
    }

    private async Task PrepareBatchAsync(PendingImport[] pendingImports, ParallelOptions parallelOptions,
        SourceRetention sourceRetention, byte[] key, string mediaRoot, IngestionTimings? ingestionTimings,
        Func<string, ProgressReportMode, string?, Task> reportFolderProgress)
    {
        await Parallel.ForEachAsync(pendingImports, parallelOptions, async (pendingImport, _) =>
        {
            try
            {
                await reportFolderProgress($"Importing {pendingImport.Name}...", ProgressReportMode.Throttled, pendingImport.Name);
                var start = Stopwatch.GetTimestamp();
                var source = pendingImport.OpenSource(sourceRetention);
                ingestionTimings?.Record(IngestionStage.OpenSource, start);
                ValidateImportName(pendingImport.Name);
                var preparedImport = await PrepareImportAsync(source.Stream, pendingImport.Name, Path.GetDirectoryName(pendingImport.Path)!,
                    pendingImport.Path, key, ingestionTimings, mediaRoot);
                if (preparedImport is null)
                {
                    pendingImport.WasSkipped = true;
                    return;
                }
                start = Stopwatch.GetTimestamp();
                await pendingImport.StageAsync(preparedImport);
                ingestionTimings?.Record(IngestionStage.WriteMedia, start);
            }
            catch (Exception exception) when (IsImportFailure(exception))
            {
                pendingImport.RecordFailure(exception);
            }
        });
    }

    private async Task FinalizeBatchAsync(PendingImport[] pendingImports, ParallelOptions parallelOptions,
        SourceRetention sourceRetention, byte[] key, IngestionTimings? ingestionTimings,
        Func<PendingImport, Task> recordCompletion,
        Func<string, ProgressReportMode, string?, Task> reportFolderProgress, Exception?[] failuresByPathIndex) =>
        await Parallel.ForEachAsync(pendingImports, parallelOptions, async (pendingImport, _) =>
        {
            try
            {
                if (pendingImport.CommittedRecord is { } record && sourceRetention == SourceRetention.DeleteAfterVerification)
                    await DeleteVerifiedSourceAsync(pendingImport, record.Id, key, ingestionTimings);
            }
            catch (Exception exception) when (IsImportFailure(exception))
            {
                pendingImport.RecordFailure(exception);
            }

            await pendingImport.CleanupAsync(ingestionTimings);
            if (pendingImport.Failure is { } failure)
                failuresByPathIndex[pendingImport.Index] = new IOException($"Failed to import '{pendingImport.Path}'.", failure);
            await recordCompletion(pendingImport);
            await reportFolderProgress($"Processed {pendingImport.Name}",
                pendingImport.Failure is not null ? ProgressReportMode.Immediate : ProgressReportMode.Throttled, null);
            ingestionTimings?.Record(IngestionStage.File, pendingImport.Started);
        });

    private async Task DeleteVerifiedSourceAsync(PendingImport pendingImport, string id, byte[] key, IngestionTimings? ingestionTimings)
    {
        var start = Stopwatch.GetTimestamp();
        await VerifyImportedAsync(id, key);
        ingestionTimings?.Record(IngestionStage.Verify, start);

        start = Stopwatch.GetTimestamp();
        await catalogGate.WaitAsync();
        try
        {
            var latest = await galleryStore.ReadRecordAsync(id, key);
            var originalSourceDeletionRecorder = new OriginalSourceDeletionRecorder(galleryStore, latest, OriginalSourceDeletionMethod.Ingestion, key);
            if (pendingImport.OpenedSource is { CanDeleteByHandle: true } source)
            {
                await originalSourceDeletionRecorder.TrackAsync(async () =>
                {
                    source.DeleteVerified();
                    originalSourceDeletionRecorder.MarkDeletionRequestedByHandle();
                    await pendingImport.CloseSourceAsync(ingestionTimings);
                    await originalSourceDeletionRecorder.ConfirmAsync();
                });
            }
            else
            {
                await pendingImport.CloseSourceAsync(ingestionTimings);
                await originalSourceDeletionRecorder.DeletePathAsync();
            }
        }
        finally { catalogGate.Release(); }
        ingestionTimings?.Record(IngestionStage.DeleteSource, start);
    }

    private async Task CommitBatchAsync(PendingImport[] pendingImports, byte[] key, IngestionTimings? ingestionTimings)
    {
        var commitCandidates = pendingImports.Where(pendingImport => pendingImport.Failure is null && pendingImport.StagedEntry is not null).ToArray();
        if (commitCandidates.Length == 0) return;

        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await galleryStore.CommitImportsAsync(commitCandidates.Select(pendingImport => pendingImport.StagedEntry!).ToArray(), key);
            ingestionTimings?.Record(IngestionStage.CatalogCommit, start);
            foreach (var pendingImport in commitCandidates)
            {
                if (result.DuplicateIds.Contains(pendingImport.StagedEntry!.ImageRecord.Id))
                    pendingImport.WasSkipped = true;
                else
                    pendingImport.AcceptCommit();
            }
            if (commitCandidates.Any(pendingImport => pendingImport.CommittedRecord is not null))
                ingestionTimings?.Record(IngestionStage.CatalogInsert, start);
        }
        catch (Exception exception) when (IsImportFailure(exception))
        {
            foreach (var pendingImport in commitCandidates)
                pendingImport.RecordFailure(exception);
        }
    }

    private static async Task CleanupBatchAsync(
        PendingImport[] pendingImports, IngestionTimings? ingestionTimings, Exception? interruption)
    {
        var failures = new List<Exception>();
        foreach (var pendingImport in pendingImports)
            if (await pendingImport.CleanupAsync(ingestionTimings) is { } failure)
                failures.Add(failure);

        if (failures.Count == 0) return;
        if (interruption is not null) failures.Insert(0, interruption);
        throw new AggregateException("Import cleanup failed; inspect any remaining uncommitted ciphertext.", failures);
    }

    private static bool IsImportFailure(Exception exception) => exception is IOException or InvalidOperationException
        or UnauthorizedAccessException or GalleryException or CryptographicException or UnknownImageFormatException
        or InvalidImageContentException or DbException or AggregateException;

    private static void RecordTimingObserverFailure(string catalogRoot, Exception exception)
    {
        var eventRecord = JsonSerializer.Serialize(new TimingObserverFailureEvent(
            DateTimeOffset.UtcNow,
            exception.GetType().FullName ?? exception.GetType().Name), IngestionJson.Default.TimingObserverFailureEvent);
        var destination = Path.Combine(catalogRoot, TimingObserverFailureFileName);
        try
        {
            lock (TimingObserverFailureFileGate)
            {
                File.AppendAllText(destination, eventRecord + Environment.NewLine);
            }
        }
        // code-review: override[pwi.validation-exception-handling.csharp.catch-site-justification] - failing to append diagnostic observer-failure telemetry must not replace an already-completed import outcome.
        catch (Exception writeFailure) when (writeFailure is IOException or UnauthorizedAccessException)
        {
            // Recording observer failures is best-effort only.
        }
    }

    internal sealed record TimingObserverFailureEvent(DateTimeOffset TimestampUtc, string ExceptionType);
}
