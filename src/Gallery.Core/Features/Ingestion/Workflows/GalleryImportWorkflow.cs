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

    public bool VideoToolsAvailable => importMediaPreparer.VideoToolsAvailable;

    public async Task<ImageRecord> ImportAsync(Stream input, string name, string sourceFolder, string sourcePath = "")
    {
        MediaImporter.ValidateImportName(name);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var store = location.GalleryStore;
        await using var catalogOperation = await store.OpenOperationAsync(keyLease.Bytes);
        var importer = new MediaImporter(store, store.Gate, importMediaPreparer);
        if (Path.IsPathFullyQualified(sourcePath))
        {
            var sourceDirectory = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(sourceDirectory) && Directory.Exists(sourceDirectory))
                await ReconcilePendingSourceDeletionsAsync(
                    store, sourceDirectory, FolderSearchScope.SelectedFolder, keyLease.Bytes);
        }
        await importer.PrepareFingerprintIndexAsync(keyLease.Bytes);
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        return await importer.ImportAsync(input, name, sourceFolder, sourcePath, keyLease.Bytes, mediaRoot);
    }

    public async Task ImportFolderAsync(string folder, FolderSearchScope searchScope, Action<string>? progress = null,
        SourceRetention sourceRetention = SourceRetention.Retain, Func<ImportProgress, Task>? reportProgress = null,
        Action<IngestionTimingReport>? reportTimings = null, IngestionOptions? options = null,
        IngestionScan? scan = null, bool includeImages = true, bool includeVideos = true)
    {
        OperationChoiceValidator.Validate(searchScope);
        OperationChoiceValidator.Validate(sourceRetention);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var store = location.GalleryStore;
        await using var catalogOperation = await store.OpenOperationAsync(keyLease.Bytes);
        options ??= await store.ReadSettingsAsync<IngestionOptions>(IngestionOptions.SettingId, IngestionOptions.SettingPurpose, keyLease.Bytes)
            ?? new IngestionOptions();
        IngestionOptionsValidator.Validate(options);
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        var importer = new MediaImporter(store, store.Gate, importMediaPreparer);
        await ReconcilePendingSourceDeletionsAsync(store, folder, searchScope, keyLease.Bytes);
        await importer.ImportFolderAsync(folder, searchScope, progress, sourceRetention, reportProgress, reportTimings,
            options, scan, SelectMedia(includeImages, includeVideos), location.VaultStore.Root, mediaRoot, keyLease.Bytes);
    }

    public async Task VerifyImportedAsync(string id)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var store = galleryLifetime.Current.GalleryStore;
        var importer = new MediaImporter(store, store.Gate, importMediaPreparer);
        await importer.VerifyImportedAsync(id, keyLease.Bytes);
    }

    public async Task<IReadOnlyList<IngestedOriginal>> ScanOriginalsAsync(CancellationToken cancellationToken = default)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var store = galleryLifetime.Current.GalleryStore;
        var records = await store.ReadRecordsAsync(keyLease.Bytes);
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
        IReadOnlyList<IngestedOriginal> selected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var originals = selected.DistinctBy(original => original.Id).ToArray();
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var store = galleryLifetime.Current.GalleryStore;
        await using var catalogOperation = await store.OpenOperationAsync(keyLease.Bytes);
        var importer = new MediaImporter(store, store.Gate, importMediaPreparer);
        var results = new List<OriginalDeletionResult>(originals.Length);
        var attemptedPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var original in originals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(attemptedPaths.Add(original.SourcePath)
                ? await IngestedOriginals.DeleteAsync(store, importer, original, keyLease.Bytes, cancellationToken)
                : new(original, "Another selected gallery item already uses this source path."));
        }
        return results;
    }

    public async Task<IngestionScan> ScanFolderAsync(string folder, FolderSearchScope searchScope)
    {
        OperationChoiceValidator.Validate(searchScope);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        var store = location.GalleryStore;
        await using (var catalogOperation = await store.OpenOperationAsync(keyLease.Bytes))
            await ReconcilePendingSourceDeletionsAsync(store, folder, searchScope, keyLease.Bytes);
        return await IngestionSourceScanner.ScanAsync(folder, searchScope, location.VaultStore.Root, mediaRoot);
    }

    public async Task<IngestionSpaceEstimate> EstimateIngestionSpaceAsync(
        IngestionScan scan, bool includeImages, bool includeVideos)
    {
        ArgumentNullException.ThrowIfNull(scan);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, keyLease.Bytes);
        IngestionSourceScanner.ValidateScan(scan, scan.Folder, scan.SearchScope, location.VaultStore.Root, mediaRoot);
        var files = scan.SelectFiles(SelectMedia(includeImages, includeVideos));
        return await Task.Run(() => IngestionSourceScanner.MeasureSpace(scan, files));
    }

    private static IngestionMediaSelection SelectMedia(bool includeImages, bool includeVideos) =>
        (includeImages ? IngestionMediaSelection.Images : IngestionMediaSelection.None)
        | (includeVideos ? IngestionMediaSelection.Videos : IngestionMediaSelection.None);

    private static async Task ReconcilePendingSourceDeletionsAsync(
        IGalleryStore store, string folder, FolderSearchScope searchScope, byte[] key)
    {
        await store.Gate.WaitAsync();
        try
        {
            var catalogSources = await store.ReadImportSourcesAsync(key);
            var pendingByPath = catalogSources.Where(source => source.OriginalDeletion is { DeletedAt: null })
                .ToLookup(source => Path.GetFullPath(source.SourcePath),
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            await ImportSource.ReconcilePendingDeletesAsync(folder, searchScope, catalogSources, async (path, hash) =>
            {
                foreach (var source in pendingByPath[path].Where(source => string.Equals(source.Sha256, hash, StringComparison.OrdinalIgnoreCase)))
                {
                    var record = await store.ReadRecordAsync(source.Id, key);
                    if (record.OriginalDeletion is not { DeletedAt: null } pending) continue;
                    var originalSourceDeletionRecorder = new OriginalSourceDeletionRecorder(store, record, pending.Method, key);
                    await originalSourceDeletionRecorder.ConfirmAsync();
                }
            });
        }
        finally { store.Gate.Release(); }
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

    private sealed class LeasedCatalogOperation(IAsyncDisposable operation, KeyLease keyLease) : IAsyncDisposable
    {
        private int disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { await operation.DisposeAsync(); }
            finally { keyLease.Dispose(); }
        }
    }
}
