using System.Diagnostics;
using System.Text.Json;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Stress.Cli;
using Gallery.Stress.Core;

namespace Gallery.Stress;

public static class OpenOnceCommand
{
    public static async Task<JsonElement> RunAsync(StressOptions options, CancellationToken token)
    {
        var vault = Safety.CanonicalPath(options.Required("vault"));
        Safety.ValidateOutputPath(options.Workspace);
        Safety.ValidateOutputPath(vault);
        // Measurement may inspect a real vault only when explicitly requested. Build/cleanup always require a marker.
        if (!options.Flag("allow-real-vault")) Safety.RequireStressVault(vault);
        var backend = StressVault.ResolveBackend(options, vault);
        int? requestedPageSize = options.Get("page-size", "").Length == 0 ? null : options.Int("page-size", 49);
        if (requestedPageSize is < 1 or > 1000) throw new ArgumentException("Page size must be 1–1000.");
        var passphrase = await File.ReadAllTextAsync(options.Get("passphrase-file", StressVault.PassphrasePath(options.Workspace)), token);
        var results = new ResultWriter(options.Workspace);
        using var listener = new VaultOpenListener();
        var steps = new Dictionary<string, double>();
        var milestones = new Dictionary<string, double>();
        var ioStart = ProcessMeasurements.ReadIo();
        var allocatedStart = GC.GetTotalAllocatedBytes(true);
        var gcStart = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        var pauseStart = GC.GetTotalPauseDuration();
        var total = Stopwatch.StartNew();
        var start = Stopwatch.GetTimestamp();
        using var service = StressVault.CreateScope(options.Workspace, vault);
        steps["create"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        await Step("open", () => service.Vault.OpenExistingVaultAsync(vault));
        var passphraseSubmitted = Stopwatch.GetTimestamp();
        await Step("unlock", () => service.Vault.UnlockWithPassphraseAsync(passphrase));
        milestones["key_unlocked"] = Stopwatch.GetElapsedTime(passphraseSubmitted).TotalMilliseconds;
        // Drift guard: mirrors Home.razor UnlockAsync/ReloadAsync, including first visible thumbnails.
        // Blazor rendering and browser auto-lock interop are outside this process measurement.
        UiPreferences? preferences = null;
        await Step("preferences", async () => { preferences = await service.Settings.LoadPreferencesAsync(); service.Vault.ConfigureAutoLock(preferences.AutoLockMinutes); });
        var pageSize = requestedPageSize ?? (preferences!.GridDensity == "compact" ? 49 : 12);
        var markedOnly = preferences!.ActiveTool == "trash";
        List<ImageRecord> records = [];
        Dictionary<string, ImageRecord>? byId = null;
        GalleryCatalog? initial = null;
        await Step("load", async () =>
        {
            initial = await service.Catalog.LoadInitialPageAsync(pageSize, markedOnly, token);
            records = initial.ImageRecords;
        });
        if (initial!.IsComplete) milestones["catalog_loaded"] = Stopwatch.GetElapsedTime(passphraseSubmitted).TotalMilliseconds;
        string mediaDirectory = vault;
        await Step("media_options", async () => { var media = await service.Settings.LoadMediaStorageOptionsAsync(); mediaDirectory = string.IsNullOrWhiteSpace(media.MediaDirectory) ? vault : media.MediaDirectory; });
        await Step("ingestion_options", async () => { await service.Settings.LoadIngestionOptionsAsync(); });
        await Step("dictionary", () => { byId = records.ToDictionary(r => r.Id); return Task.CompletedTask; });
        await Step("vision_settings", async () => { await service.Vision.LoadSettingsAsync(); });
        await Step("storage_overview", async () => { await service.Storage.CachedStorageOverviewAsync(); });
        ImageRecord[] firstPage = [];
        await Step("first_page_selection", () =>
        {
            firstPage = service.Catalog.Filter(records, markedOnly ? new GalleryFilter { Deletion = "marked" } : new GalleryFilter()).Take(pageSize).ToArray();
            return Task.CompletedTask;
        });
        milestones["gallery_ready"] = Stopwatch.GetElapsedTime(passphraseSubmitted).TotalMilliseconds;
        steps["passphrase_to_gallery_ready"] = milestones["gallery_ready"];
        await Step("first_page_thumbnails", async () =>
        {
            foreach (var record in firstPage)
            {
                token.ThrowIfCancellationRequested();
                await service.Media.ThumbnailAsync(record.Id);
            }
        });
        milestones["thumbnails_ready"] = Stopwatch.GetElapsedTime(passphraseSubmitted).TotalMilliseconds;
        total.Stop();
        steps["total_to_interactive"] = total.Elapsed.TotalMilliseconds;
        if (options.Flag("wait-for-catalog") && !initial.IsComplete)
        {
            await Step("catalog_background", async () => { await service.Catalog.LoadCatalogAsync(token); });
            milestones["catalog_loaded"] = Stopwatch.GetElapsedTime(passphraseSubmitted).TotalMilliseconds;
        }
        if (options.Flag("wait-for-drive-idle"))
            await Step("drive_idle", async () => await service.DriveOperations.WaitForDriveOperationsAsync().WaitAsync(token));
        var ioEnd = ProcessMeasurements.ReadIo();
        var memory = GC.GetGCMemoryInfo();
        var pauseMs = (GC.GetTotalPauseDuration() - pauseStart).TotalMilliseconds;
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var simulated = false;
        var marker = Path.Combine(vault, "stress-vault.json");
        if (File.Exists(marker))
        {
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(marker, token));
            simulated = json.RootElement.TryGetProperty("simulated", out var value) && value.GetBoolean();
        }
        var result = new OpenRow(
            Env: results.Environment with { CatalogBackend = StressVault.BackendName(backend), VaultDrive = ResultWriter.DescribeDrive(vault), MediaDrive = ResultWriter.DescribeDrive(mediaDirectory), DefenderExclusion = "user-declared:" + options.Get("defender-exclusion", "unknown") },
            Label: options.Get("label", "unlabelled"),
            Run: options.Int("run", 1),
            Pid: Environment.ProcessId,
            Cache: options.Get("cache", "warm"),
            CachePurge: options.Get("cache-purge", "none"),
            Simulated: simulated,
            Records: initial.TotalRecords,
            LoadedRecords: records.Count,
            FirstPageCacheHit: initial.WasServedFromCache,
            CatalogCompleteAtOpen: initial.IsComplete,
            CatalogBytes: FileSize(Path.Combine(vault, "gallery.db")),
            WalBytes: FileSize(Path.Combine(vault, "gallery.db-wal")),
            RecordBytes: (listener.Tags.GetValueOrDefault("gallery.first_page.record_bytes") ?? listener.Tags.GetValueOrDefault("gallery.load.record_bytes")) as long?,
            Steps: steps,
            Milestones: milestones,
            PageSize: pageSize,
            MeasurementTarget: "passphrase_to_gallery_ready",
            Telemetry: listener.Tags,
            Metrics: listener.Metrics(),
            Io: new IoSample(
                ReadBytes: ioEnd.ReadBytes - ioStart.ReadBytes,
                ReadOps: ioEnd.ReadOps - ioStart.ReadOps),
            Gc: new GcSample(
                AllocatedBytes: GC.GetTotalAllocatedBytes(true) - allocatedStart,
                Gen0: GC.CollectionCount(0) - gcStart[0],
                Gen1: GC.CollectionCount(1) - gcStart[1],
                Gen2: GC.CollectionCount(2) - gcStart[2],
                PauseMs: pauseMs,
                ManagedBytesAtEnd: GC.GetTotalMemory(false),
                HeapSizeAfterLastGcBytes: memory.HeapSizeBytes,
                FragmentedBytesAfterLastGc: memory.FragmentedBytes,
                CommittedBytesAfterLastGc: memory.TotalCommittedBytes),
            PeakWorkingSetBytes: ProcessMeasurements.PeakWorkingSetBytes(),
            PeakPrivateBytes: OperatingSystem.IsWindows() ? (long?)process.PeakPagedMemorySize64 : null,
            ThumbnailOrder: "newest",
            UiRenderingIncluded: false);
        GC.KeepAlive(byId);
        await service.Vault.CloseVaultAsync();
        return JsonSerializer.SerializeToElement(result, ReportJson.Default.OpenRow);

        async Task Step(string name, Func<Task> action)
        {
            token.ThrowIfCancellationRequested();
            var timestamp = Stopwatch.GetTimestamp();
            await action();
            steps[name] = Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
        }
    }

    private static long FileSize(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
}
