using System.Diagnostics;
using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Features.Ingestion.Managers.Reporters;
using Gallery.Core.Features.Ingestion.Processors;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Core.Features.Ingestion.Managers;

// Each phase has exclusive access to the item until the batch advances.
internal sealed class PendingImport(int index, string path)
{
    private StagedImport? stagedImport;

    public int Index { get; } = index;
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public long Started { get; } = Stopwatch.GetTimestamp();
    public ImportCatalogEntry? StagedEntry => stagedImport?.ImportCatalogEntry;
    public ImportSource? OpenedSource { get; private set; }
    public ImageRecord? CommittedRecord { get; private set; }
    public bool WasSkipped { get; set; }
    public Exception? Failure { get; private set; }

    public ImportSource OpenSource(SourceRetention retention) =>
        OpenedSource = new ImportSource(Path, retention == SourceRetention.DeleteAfterVerification);

    public async Task StageAsync(PreparedImport prepared) =>
        stagedImport = await StagedImportWriter.WriteAsync(prepared);

    public void AcceptCommit()
    {
        CommittedRecord = stagedImport!.ImportCatalogEntry.ImageRecord;
        stagedImport = null;
    }

    public void RecordFailure(Exception failure) => Failure = Failure is { } previous
        ? new AggregateException(previous, failure)
        : failure;

    public async Task CloseSourceAsync(IngestionTimings? timings)
    {
        if (OpenedSource is not { } source) return;
        OpenedSource = null;
        var start = Stopwatch.GetTimestamp();
        try { await source.DisposeAsync(); }
        finally { timings?.Record(IngestionStage.CloseSource, start); }
    }

    public async Task<Exception?> CleanupAsync(IngestionTimings? timings)
    {
        Exception? failure = null;
        try { await CloseSourceAsync(timings); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failure = exception;
        }

        if (stagedImport is { } staged)
        {
            stagedImport = null;
            try { StagedImportWriter.RemoveUncommitted(staged); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                var removeFailure = new IOException("Uncommitted ciphertext could not be removed.", exception);
                failure = failure is null ? removeFailure : new AggregateException(failure, removeFailure);
            }
        }

        if (failure is not null) RecordFailure(failure);
        return failure;
    }
}
