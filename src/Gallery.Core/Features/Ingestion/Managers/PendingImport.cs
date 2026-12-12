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

    public async Task StageAsync(PreparedImport preparedImport) =>
        stagedImport = await StagedImportWriter.WriteAsync(preparedImport);

    public void AcceptCommit()
    {
        CommittedRecord = stagedImport!.ImportCatalogEntry.ImageRecord;
        stagedImport = null;
    }

    public void RecordFailure(Exception failure) => Failure = Failure is { } exceptionStoredOnImport
        ? new AggregateException(exceptionStoredOnImport, failure)
        : failure;

    public async Task CloseSourceAsync(IngestionTimings? ingestionTimings)
    {
        if (OpenedSource is not { } importSource) return;
        OpenedSource = null;
        var start = Stopwatch.GetTimestamp();
        try { await importSource.DisposeAsync(); }
        finally { ingestionTimings?.Record(IngestionStage.CloseSource, start); }
    }

    public async Task<Exception?> CleanupAsync(IngestionTimings? ingestionTimings)
    {
        Exception? failure = null;
        try { await CloseSourceAsync(ingestionTimings); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failure = exception;
        }

        if (this.stagedImport is { } stagedImport)
        {
            this.stagedImport = null;
            try { StagedImportWriter.RemoveUncommitted(stagedImport); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                var removeFailure = new IOException("Uncommitted ciphertext could not be removed.", exception);
                failure = failure is null ? removeFailure : new global::System.AggregateException(failure, removeFailure);
            }
        }

        if (failure is not null) RecordFailure(failure);
        return failure;
    }
}
