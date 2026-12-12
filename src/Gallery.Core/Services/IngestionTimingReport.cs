using System.Globalization;
using System.Text;

namespace Gallery.Core.Services;

public enum IngestionStage
{
    Discover,
    Backfill,
    File,
    OpenSource,
    ReadSource,
    HashSource,
    DuplicateWait,
    DuplicateCheck,
    Decode,
    VideoProbe,
    Thumbnail,
    Encrypt,
    PersistWait,
    WriteMedia,
    CatalogInsert,
    CatalogCommit,
    Verify,
    DeleteSource,
    CloseSource,
    ReportProgress
}

public sealed record IngestionStageTiming(IngestionStage Stage, int Count, double TotalMs, double MeanMs,
    double P50Ms, double P95Ms, double MaxMs);

/// <summary>
/// Privacy-safe ingestion timing summary: only counts, sizes, durations, drive kinds and file-system formats are recorded,
/// never file names, folder names or paths.
/// </summary>
public sealed record IngestionTimingReport(
    string SourceDriveDescription, string GalleryDriveDescription, int Workers, int ProcessorCount,
    int FilesFound, int Imported, int Failed, long SourceBytes, double WallMs,
    IReadOnlyList<IngestionStageTiming> StageTimings)
{
    public string CatalogDriveDescription { get; init; } = "Unknown";
    public int Skipped { get; init; }

    public override string ToString()
    {
        var stringBuilder = new StringBuilder();
        AppendSummary(stringBuilder);
        AppendStageTable(stringBuilder);
        return stringBuilder.ToString();
    }

    private void AppendSummary(StringBuilder stringBuilder)
    {
        var cultureInfo = CultureInfo.InvariantCulture;
        var seconds = WallMs / 1000;
        var mib = SourceBytes / (1024d * 1024d);
        stringBuilder.AppendLine("Ingestion timings (no file or folder names recorded)");
        stringBuilder.AppendLine(cultureInfo, $"Source drive: {SourceDriveDescription} | Gallery drive: {GalleryDriveDescription} | Workers: {Workers} | CPUs: {ProcessorCount}");
        stringBuilder.AppendLine($"Catalog drive: {CatalogDriveDescription}");
        stringBuilder.AppendLine(cultureInfo, $"Files: {FilesFound} found, {Imported} imported, {Skipped} already exist, {Failed} reported issues | Source data read: {mib:F1} MiB");
        stringBuilder.AppendLine(cultureInfo, $"Wall time: {seconds:F2} s | {(seconds > 0 ? FilesFound / seconds : 0):F2} files/s | {(seconds > 0 ? mib / seconds : 0):F2} MiB/s");
    }

    private void AppendStageTable(StringBuilder stringBuilder)
    {
        var cultureInfo = CultureInfo.InvariantCulture;
        stringBuilder.AppendLine("Per-file stages run on parallel workers, so stage totals can exceed wall time.");
        stringBuilder.AppendLine(cultureInfo, $"{"Stage",-15}{"Count",8}{"Total s",10}{"Mean ms",10}{"p50 ms",10}{"p95 ms",10}{"Max ms",10}");
        foreach (var ingestionStageTiming in StageTimings)
            stringBuilder.AppendLine(cultureInfo,
                $"{ingestionStageTiming.Stage,-15}{ingestionStageTiming.Count,8}{ingestionStageTiming.TotalMs / 1000,10:F2}{ingestionStageTiming.MeanMs,10:F1}{ingestionStageTiming.P50Ms,10:F1}{ingestionStageTiming.P95Ms,10:F1}{ingestionStageTiming.MaxMs,10:F1}");
    }
}
