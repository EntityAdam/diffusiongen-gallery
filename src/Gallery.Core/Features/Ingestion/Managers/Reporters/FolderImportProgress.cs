using System.Diagnostics;
using System.Runtime.CompilerServices;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Core.Features.Ingestion.Managers.Reporters;

internal enum ProgressReportMode
{
    Throttled,
    Immediate
}

internal sealed record FolderImportProgressSnapshot(
    int Total, int Completed, int Imported, int Skipped, int Failed, long LastReportTimestamp);

internal static class FolderImportProgress
{
    public static FolderImportProgressSnapshot CreateSnapshot(int total) =>
        new(total, 0, 0, 0, 0, Stopwatch.GetTimestamp());

    public static StrongBox<FolderImportProgressSnapshot> CreateSnapshotBox(int total) =>
        new(CreateSnapshot(total));

    public static FolderImportProgressSnapshot CurrentSnapshot(
        StrongBox<FolderImportProgressSnapshot> strongBox) =>
        strongBox.Value ?? throw new InvalidOperationException("Folder import progress state is unavailable.");

    public static FolderImportProgressSnapshot RecordCompletion(
        FolderImportProgressSnapshot folderImportProgressSnapshot, bool fileImportWasCommitted, bool fileWasSkipped, bool fileImportFailed) =>
        folderImportProgressSnapshot with
        {
            Completed = folderImportProgressSnapshot.Completed + 1,
            Imported = folderImportProgressSnapshot.Imported + (fileImportWasCommitted ? 1 : 0),
            Skipped = folderImportProgressSnapshot.Skipped + (fileWasSkipped ? 1 : 0),
            Failed = folderImportProgressSnapshot.Failed + (fileImportFailed ? 1 : 0)
        };

    public static async Task ReportAsync(
        SemaphoreSlim semaphoreSlim, StrongBox<FolderImportProgressSnapshot> strongBox,
        Action<string>? reportFile, Func<ImportProgress, Task>? reportProgress,
        string status, ProgressReportMode progressReportMode, string? name, string vaultRoot, IngestionTimings? ingestionTimings)
    {
        var stageStart = Stopwatch.GetTimestamp();
        await semaphoreSlim.WaitAsync();
        try
        {
            strongBox.Value = await ReportSnapshotAsync(
                CurrentSnapshot(strongBox), reportFile, reportProgress, status, progressReportMode, name, vaultRoot);
        }
        finally
        {
            semaphoreSlim.Release();
            ingestionTimings?.Record(IngestionStage.ReportProgress, stageStart);
        }
    }

    public static async Task RecordCompletionAsync(
        SemaphoreSlim semaphoreSlim, StrongBox<FolderImportProgressSnapshot> strongBox,
        bool fileImportWasCommitted, bool fileWasSkipped, bool fileImportFailed)
    {
        await semaphoreSlim.WaitAsync();
        try
        {
            strongBox.Value = RecordCompletion(
                CurrentSnapshot(strongBox), fileImportWasCommitted, fileWasSkipped, fileImportFailed);
        }
        finally { semaphoreSlim.Release(); }
    }

    public static void RecordOutcome(FolderImportProgressSnapshot folderImportProgressSnapshot, IngestionTimings? ingestionTimings) =>
        ingestionTimings?.SetOutcome(folderImportProgressSnapshot.Imported, folderImportProgressSnapshot.Skipped, folderImportProgressSnapshot.Failed);

    private static async Task<FolderImportProgressSnapshot> ReportSnapshotAsync(
        FolderImportProgressSnapshot folderImportProgressSnapshot, Action<string>? reportFile,
        Func<ImportProgress, Task>? reportProgress, string status, ProgressReportMode progressReportMode, string? name,
        string vaultRoot)
    {
        if (name is not null)
            IngestionProgressCallbackGuard.Run(vaultRoot, () => reportFile?.Invoke(name));
        var now = Stopwatch.GetTimestamp();
        if (reportProgress is null || !ShouldEmitProgress(progressReportMode, folderImportProgressSnapshot.LastReportTimestamp, now))
            return folderImportProgressSnapshot;

        await IngestionProgressCallbackGuard.RunAsync(vaultRoot, () =>
            reportProgress(new ImportProgress(folderImportProgressSnapshot.Total, folderImportProgressSnapshot.Completed, folderImportProgressSnapshot.Imported, folderImportProgressSnapshot.Failed, status)
            {
                Skipped = folderImportProgressSnapshot.Skipped
            }));
        return folderImportProgressSnapshot with { LastReportTimestamp = Stopwatch.GetTimestamp() };
    }

    private static bool ShouldEmitProgress(
        ProgressReportMode progressReportMode, long lastReportTimestamp, long nowTimestamp) =>
        progressReportMode == ProgressReportMode.Immediate
        || Stopwatch.GetElapsedTime(lastReportTimestamp, nowTimestamp).TotalMilliseconds >= 100;
}
