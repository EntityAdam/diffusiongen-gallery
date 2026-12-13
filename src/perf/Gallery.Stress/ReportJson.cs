using System.Text.Json;
using System.Text.Json.Serialization;
using Gallery.Core.Services;
using Gallery.Stress.Core;

namespace Gallery.Stress;

internal sealed record ProfileRow(ResultEnvironment Env, CatalogProfile Profile);
internal sealed record SimulationRow(ResultEnvironment Env, bool Simulated, long Records, long CatalogBytes,
    long WalBytes, double WallMs, int BatchRows, string RecordCalibration);
internal sealed record IngestionRow(ResultEnvironment Env, string Label, int Batch, long CumulativeFiles,
    long CumulativeMediaBytes, long CatalogBytes, long WalBytes, IngestionTimingReport? Report, double GenerationMs,
    double RecoveryMs, long GeneratedBytes, long RegeneratedFiles, long ReusedFiles, long CommittedFiles,
    Dictionary<string, MetricSummary> CatalogMetrics, bool Recovered);
public sealed record MetricSummary(int Count, double Sum, double P50, double P95, double Max);

internal sealed record OpenFailureRow(ResultEnvironment Env, string Label, string Cache, string CachePurge,
    int Run, bool Warmup, bool Failed, bool Simulated, long? Records, long CatalogBytes, string MeasurementTarget,
    string ErrorType, int? ExitCode);
internal sealed record OpenRow(ResultEnvironment Env, string Label, int Run, int Pid, string Cache, string CachePurge,
    bool Simulated, long Records, int LoadedRecords, bool FirstPageCacheHit, bool CatalogCompleteAtOpen,
    long CatalogBytes, long WalBytes, long? RecordBytes, Dictionary<string, double> Steps,
    Dictionary<string, double> Milestones, int PageSize, string MeasurementTarget,
    IReadOnlyDictionary<string, object> Telemetry, Dictionary<string, MetricSummary> Metrics, IoSample Io, GcSample Gc,
    long? PeakWorkingSetBytes, long? PeakPrivateBytes, string ThumbnailOrder, bool UiRenderingIncluded);
internal sealed record IoSample(long? ReadBytes, long? ReadOps);
internal sealed record GcSample(long AllocatedBytes, int Gen0, int Gen1, int Gen2, double PauseMs,
    long ManagedBytesAtEnd, long HeapSizeAfterLastGcBytes, long FragmentedBytesAfterLastGc, long CommittedBytesAfterLastGc);

internal sealed record LargeImageRow(ResultEnvironment Env, string Tier, int Workers, int Files, long Bytes,
    int Width, int Height, long Pixels, JsonElement Report, JsonElement Memory, List<JsonElement> Viewer,
    bool HighMemory, bool SlowOriginal);
internal sealed record RejectionRow(ResultEnvironment Env, string Edge, int Samples, bool Rejected);
internal sealed record LargeIngestionRow(string CatalogBackend, int Pid, IngestionTimingReport Report, MemorySample Memory);
internal sealed record MemorySample(long? PeakWorkingSetBytes, long? PeakPrivateBytes, long PrivateBytes, long LohBytes, int Gen2);
internal sealed record ViewerRow(string CatalogBackend, int Pid, string Cache, string CachePurge,
    bool PurgeBeforeEachOperation, int Samples, ViewerTimings Viewer);
internal sealed record ViewerTimings(Latency Preview, Latency Fit, Latency Original, Latency Verify);
internal sealed record Latency(int Count, double P50Ms, double P95Ms, double MaxMs);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProfileRow))]
[JsonSerializable(typeof(SimulationRow))]
[JsonSerializable(typeof(IngestionRow))]
[JsonSerializable(typeof(OpenFailureRow))]
[JsonSerializable(typeof(OpenRow))]
[JsonSerializable(typeof(LargeImageRow))]
[JsonSerializable(typeof(RejectionRow))]
[JsonSerializable(typeof(LargeIngestionRow))]
[JsonSerializable(typeof(ViewerRow))]
internal partial class ReportJson : JsonSerializerContext;
