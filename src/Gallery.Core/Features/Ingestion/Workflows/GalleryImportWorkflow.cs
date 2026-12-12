using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Features.Ingestion.Managers;
using Gallery.Core.Features.Ingestion.Managers.Models;
using Gallery.Core.Features.Ingestion.Managers.Scanners;
using Gallery.Core.Features.Ingestion.Managers.Validators;
using Gallery.Core.Features.Ingestion.Processors;
using Gallery.Core.Features.Settings;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Core.Features.Validators;

namespace Gallery.Core.Features.Ingestion.Workflows;

internal sealed class GalleryImportWorkflow(GalleryLifetime galleryLifetime, VaultSession vaultSession, VideoTools? videoTools) : IGalleryIngestion
{
    private readonly ImportMediaPreparer importMediaPreparer = new(videoTools);

    public bool VideoToolsAvailable => importMediaPreparer.VideoToolsAreAvailable;

    public async Task<ImageRecord> ImportAsync(Stream stream, string name, string sourceFolder, string sourcePath = "")
    {
        MediaImporter.ValidateImportName(name);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var galleryStore = location.GalleryStore;
        await using var catalogOperation = await galleryStore.OpenOperationAsync(keyLease.Bytes);
        var mediaImporter = new MediaImporter(galleryStore, galleryStore.Gate, importMediaPreparer);
        if (Path.IsPathFullyQualified(sourcePath))
        {
            var sourceDirectory = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(sourceDirectory) && Directory.Exists(sourceDirectory))
                await ReconcilePendingSourceDeletionsAsync(
                    galleryStore, sourceDirectory, FolderSearchScope.SelectedFolder, keyLease.Bytes);
        }
        await mediaImporter.PrepareFingerprintIndexAsync(keyLease.Bytes);
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        return await mediaImporter.ImportAsync(stream, name, sourceFolder, sourcePath, keyLease.Bytes, mediaRoot);
    }

    public async Task ImportFolderAsync(string folder, FolderSearchScope searchScope, Action<string>? progress = null,
        SourceRetention sourceRetention = SourceRetention.Retain, Func<ImportProgress, Task>? reportProgress = null,
        Action<IngestionTimingReport>? reportTimings = null, IngestionOptions? ingestionOptions = null,
        IngestionScan? ingestionScan = null, bool includeImages = true, bool includeVideos = true)
    {
        OperationChoiceValidator.Validate(searchScope);
        OperationChoiceValidator.Validate(sourceRetention);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var galleryStore = location.GalleryStore;
        await using var catalogOperation = await galleryStore.OpenOperationAsync(keyLease.Bytes);
        ingestionOptions ??= await galleryStore.ReadSettingsAsync<IngestionOptions>(IngestionOptions.SettingId, IngestionOptions.SettingPurpose, keyLease.Bytes)
            ?? new IngestionOptions();
        IngestionOptionsValidator.Validate(ingestionOptions);
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        var mediaImporter = new MediaImporter(galleryStore, galleryStore.Gate, importMediaPreparer);
        await ReconcilePendingSourceDeletionsAsync(galleryStore, folder, searchScope, keyLease.Bytes);
        await mediaImporter.ImportFolderAsync(folder, searchScope, progress, sourceRetention, reportProgress, reportTimings,
            ingestionOptions, ingestionScan, SelectMedia(includeImages, includeVideos), location.VaultStore.Root, mediaRoot, keyLease.Bytes);
    }

    public async Task VerifyImportedAsync(string id)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        var mediaImporter = new MediaImporter(galleryStore, galleryStore.Gate, importMediaPreparer);
        await mediaImporter.VerifyImportedAsync(id, keyLease.Bytes);
    }

    public async Task<IReadOnlyList<IngestedOriginal>> ScanOriginalsAsync(CancellationToken cancellationToken = default)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        var records = await galleryStore.ReadRecordsAsync(keyLease.Bytes);
        return await Task.Run(() =>
        {
            var originals = new List<IngestedOriginal>(records.Count);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                originals.Add(IngestedOriginals.Scan(record));
            }
            return originals;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<OriginalDeletionResult>> DeleteOriginalsAsync(
        IReadOnlyList<IngestedOriginal> ingestedOriginals, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ingestedOriginals);
        var originals = ingestedOriginals.DistinctBy(ingestedOriginal => ingestedOriginal.Id).ToArray();
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        await using var catalogOperation = await galleryStore.OpenOperationAsync(keyLease.Bytes);
        var mediaImporter = new MediaImporter(galleryStore, galleryStore.Gate, importMediaPreparer);
        var originalDeletionResults = new List<OriginalDeletionResult>(originals.Length);
        var attemptedPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var ingestedOriginal in originals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            originalDeletionResults.Add(attemptedPaths.Add(ingestedOriginal.SourcePath)
                ? await IngestedOriginals.DeleteAsync(galleryStore, mediaImporter, ingestedOriginal, keyLease.Bytes, cancellationToken)
                : new(ingestedOriginal, "Another selected gallery item already uses this source path."));
        }
        return originalDeletionResults;
    }

    public async Task<IngestionScan> ScanFolderAsync(string folder, FolderSearchScope searchScope)
    {
        OperationChoiceValidator.Validate(searchScope);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        var galleryStore = location.GalleryStore;
        await using (var catalogOperation = await galleryStore.OpenOperationAsync(keyLease.Bytes))
            await ReconcilePendingSourceDeletionsAsync(galleryStore, folder, searchScope, keyLease.Bytes);
        return await IngestionSourceScanner.ScanAsync(folder, searchScope, location.VaultStore.Root, mediaRoot);
    }

    public async Task<IngestionSpaceEstimate> EstimateIngestionSpaceAsync(
        IngestionScan ingestionScan, bool includeImages, bool includeVideos)
    {
        ArgumentNullException.ThrowIfNull(ingestionScan);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        IngestionSourceScanner.ValidateScan(ingestionScan, ingestionScan.Folder, ingestionScan.SearchScope, location.VaultStore.Root, mediaRoot);
        var files = ingestionScan.SelectFiles(SelectMedia(includeImages, includeVideos));
        return await Task.Run(() => IngestionSourceScanner.MeasureSpace(ingestionScan, files));
    }

    private static IngestionMediaSelection SelectMedia(bool includeImages, bool includeVideos) =>
        (includeImages ? IngestionMediaSelection.Images : IngestionMediaSelection.None)
        | (includeVideos ? IngestionMediaSelection.Videos : IngestionMediaSelection.None);

    private static async Task ReconcilePendingSourceDeletionsAsync(
        IGalleryStore galleryStore, string folder, FolderSearchScope searchScope, byte[] key)
    {
        await galleryStore.Gate.WaitAsync();
        try
        {
            var catalogSources = await galleryStore.ReadImportSourcesAsync(key);
            var pendingByPath = catalogSources.Where(catalogImportSource => catalogImportSource.OriginalSourceDeletion is { DeletedAt: null })
                .ToLookup(catalogImportSource => Path.GetFullPath(catalogImportSource.SourcePath),
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            await ImportSource.ReconcilePendingDeletesAsync(folder, searchScope, catalogSources, async (path, hash) =>
            {
                foreach (var source in pendingByPath[path].Where(catalogImportSource => string.Equals(catalogImportSource.Sha256, hash, StringComparison.OrdinalIgnoreCase)))
                {
                    var record = await galleryStore.ReadRecordAsync(source.Id, key);
                    if (record.OriginalDeletion is not { DeletedAt: null } pending) continue;
                    var originalSourceDeletionRecorder = new OriginalSourceDeletionRecorder(galleryStore, record, pending.Method, key);
                    await originalSourceDeletionRecorder.ConfirmAsync();
                }
            });
        }
        finally { galleryStore.Gate.Release(); }
    }

    internal async Task<List<CatalogImportSource>> ReadImportSourcesAsync()
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        return await galleryLifetime.Current.GalleryStore.ReadImportSourcesAsync(keyLease.Bytes);
    }

    // Stress recovery makes many independent verification calls. Bind their shared resources to a
    // real vault-key lease so lock, close and relocation still drain all keyed handles first.
    internal async ValueTask<IAsyncDisposable> OpenCatalogOperationAsync()
    {
        var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        try { return new LeasedCatalogOperation(await galleryLifetime.Current.GalleryStore.OpenOperationAsync(keyLease.Bytes), keyLease); }
        catch { keyLease.Dispose(); throw; }
    }

    private sealed class LeasedCatalogOperation(IAsyncDisposable asyncDisposable, KeyLease keyLease) : IAsyncDisposable
    {
        private int disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { await asyncDisposable.DisposeAsync(); }
            finally { keyLease.Dispose(); }
        }
    }
}
