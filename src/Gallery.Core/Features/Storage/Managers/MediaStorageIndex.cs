using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Core.Features.Files.Processors;

namespace Gallery.Core.Features.Storage;

internal sealed class MediaStorageIndex(
    GalleryLifetime galleryLifetime, VaultSession vaultSession, GalleryDriveQueue galleryDriveQueue) : IGalleryStorage
{
    internal const string SettingId = "media-index";
    private const string SettingPurpose = "media-index:v1";

    internal sealed record MediaIndexMarker(DateTimeOffset ScheduledAt);

    public Task RebuildStorageIndexAsync() =>
        RebuildStorageIndexAsync((galleryStore, key) => galleryStore.ClearMediaIndexAsync(key));

    internal async Task RebuildStorageIndexAsync(Func<IGalleryStore, byte[], Task> clearIndexAsync)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        var imageRecords = await galleryStore.ReadRecordsAsync(keyLease.Bytes);
        await galleryStore.Gate.WaitAsync();
        try
        {
            await galleryStore.DeleteSettingsAsync(keyLease.Bytes, SettingId);
            await clearIndexAsync(galleryStore, keyLease.Bytes);
            await ScheduleUnderGateAsync(imageRecords, keyLease.Bytes);
        }
        finally { galleryStore.Gate.Release(); }
        galleryDriveQueue.Start();
    }

    /// <summary>Schedules the one-time scan that seeds the media index; later loads read the index instead of the drive.</summary>
    internal async Task ScheduleAsync(IReadOnlyCollection<ImageRecord> imageRecords, byte[] key, CancellationToken cancellationToken = default)
    {
        var galleryStore = galleryLifetime.Current.GalleryStore;
        await galleryStore.Gate.WaitAsync(cancellationToken);
        try { await ScheduleUnderGateAsync(imageRecords, key); }
        finally { galleryStore.Gate.Release(); }
    }

    private async Task ScheduleUnderGateAsync(IReadOnlyCollection<ImageRecord> imageRecords, byte[] key)
    {
        var galleryLoadActivity = System.Diagnostics.Activity.Current is { OperationName: "gallery.load" } activity ? activity : null;
        galleryLoadActivity?.SetTag("gallery.load.media_index_scheduled", false);
        var location = galleryLifetime.Current;
        var galleryStore = location.GalleryStore;
        if (await galleryStore.ReadSettingsAsync<MediaIndexMarker>(SettingId, SettingPurpose, key) is not null) return;
        var imageRoot = Path.Combine(location.VaultStore.Root, "images");
        var scans = CreateScanPlan(imageRoot, imageRecords, key);
        await galleryStore.EnqueueDriveOperationsAsync(scans, key);
        await galleryStore.SaveSettingsAsync(new MediaIndexMarker(DateTimeOffset.UtcNow), SettingId, SettingPurpose, key);
        galleryLoadActivity?.SetTag("gallery.load.media_index_scheduled", true);
    }

    internal async Task<bool> IsPendingAsync(byte[] key)
    {
        var galleryStore = galleryLifetime.Current.GalleryStore;
        return await galleryStore.ReadSettingsAsync<MediaIndexMarker>(SettingId, SettingPurpose, key) is null
            || await galleryStore.CountDriveOperationsAsync(DriveOperationKind.ScanDirectory, key) > 0;
    }

    public async Task<StorageOverview?> CachedStorageOverviewAsync()
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        var storageOverview = await galleryStore.ReadSettingsAsync<StorageOverview>(StorageOverview.SettingId, StorageOverview.SettingPurpose, keyLease.Bytes);
        if (storageOverview is null) return null;
        var currentRevision = await galleryStore.ReadStorageRevisionAsync(keyLease.Bytes);
        return storageOverview with { IsStale = IsStaleAtRevision(storageOverview, currentRevision) };
    }

    public async Task<StorageOverview> RefreshStorageOverviewAsync()
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var galleryStore = location.GalleryStore;
        var revision = await galleryStore.ReadStorageRevisionAsync(keyLease.Bytes);
        var imageRecords = await galleryStore.ReadRecordsAsync(keyLease.Bytes);
        var indexedLengthsByPathFingerprint = await galleryStore.ReadMediaIndexAsync(keyLease.Bytes);
        var indexIsPending = await IsPendingAsync(keyLease.Bytes);
        StorageOverview overview;
        List<(byte[] Directory, IndexedFile File)> measuredFiles;
        (overview, measuredFiles) = await Task.Run(() =>
            MeasureStorage(location.VaultStore.Root, imageRecords, indexedLengthsByPathFingerprint, keyLease.Bytes));
        await IndexMeasurementsIfCurrentAsync(galleryStore, revision, measuredFiles, keyLease.Bytes);
        var storageOverview = overview with { IsIndexPending = indexIsPending, CatalogRevision = revision };
        await galleryStore.SaveSettingsAsync(storageOverview, StorageOverview.SettingId, StorageOverview.SettingPurpose, keyLease.Bytes);
        var currentRevision = await galleryStore.ReadStorageRevisionAsync(keyLease.Bytes);
        return storageOverview with { IsStale = IsStaleAtRevision(storageOverview, currentRevision) };
    }

    private static (StorageOverview Overview, List<(byte[] Directory, IndexedFile File)> Measured) MeasureStorage(
        string vaultRoot, IEnumerable<ImageRecord> imageRecords, Dictionary<string, long> indexedLengthsByPathFingerprint, byte[] key)
    {
        var vaultMeasurement = MeasureVaultFiles(vaultRoot);
        var imageMeasurement = MeasureImageFiles(imageRecords, indexedLengthsByPathFingerprint, key);
        return (new(vaultMeasurement.DatabaseBytes, imageMeasurement.FileCount, imageMeasurement.Bytes,
            vaultMeasurement.FileCount, vaultMeasurement.Bytes, imageMeasurement.Missing, DateTimeOffset.UtcNow),
            imageMeasurement.Measured);
    }

    private static (long DatabaseBytes, int FileCount, long Bytes) MeasureVaultFiles(string vaultRoot)
    {
        var databasePath = Path.Combine(vaultRoot, GalleryStoreFactory.CatalogFileName);
        string[] databaseFilePaths = [databasePath, databasePath + "-wal", databasePath + "-shm"];
        long databaseBytes = 0, vaultBytes = 0;
        var vaultFileCount = 0;
        foreach (var path in databaseFilePaths.Append(Path.Combine(vaultRoot, VaultStore.HeaderFileName)))
        {
            var length = StorageFileSystem.FileLength(path);
            if (length is null) continue;
            vaultFileCount++;
            vaultBytes += length.Value;
            if (databaseFilePaths.Contains(path)) databaseBytes += length.Value;
        }

        return (databaseBytes, vaultFileCount, vaultBytes);
    }

    // Indexed files are counted from the database; only files the index has not seen are measured on disk.
    private static (int FileCount, long Bytes, int Missing, List<(byte[] Directory, IndexedFile File)> Measured) MeasureImageFiles(
        IEnumerable<ImageRecord> imageRecords, Dictionary<string, long> indexedLengthsByPathFingerprint, byte[] key)
    {
        long imageBytes = 0;
        int imageFileCount = 0, missing = 0;
        var measuredFiles = new List<(byte[] Directory, IndexedFile File)>();
        foreach (var path in imageRecords.Select(imageRecord => imageRecord.StoredPath).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            var targetPathFingerprint = DriveOperationProcessor.PathFingerprint(key, path);
            if (!indexedLengthsByPathFingerprint.TryGetValue(Convert.ToHexString(targetPathFingerprint), out var length))
            {
                var measuredLength = StorageFileSystem.FileLength(path);
                if (measuredLength is null) { missing++; continue; }
                length = measuredLength.Value;
                measuredFiles.Add((DriveOperationProcessor.PathFingerprint(key, Path.GetDirectoryName(path)!), new IndexedFile(targetPathFingerprint, length)));
            }
            imageFileCount++;
            imageBytes += length;
        }
        return (imageFileCount, imageBytes, missing, measuredFiles);
    }

    internal static async Task IndexMeasurementsIfCurrentAsync(
        IGalleryStore galleryStore, long snapshotRevision,
        IReadOnlyCollection<(byte[] Directory, IndexedFile File)> measuredFiles, byte[] key)
    {
        if (measuredFiles.Count == 0) return;
        await galleryStore.Gate.WaitAsync();
        try
        {
            if (await galleryStore.ReadStorageRevisionAsync(key) == snapshotRevision)
                await galleryStore.IndexFilesAsync(measuredFiles, key);
        }
        finally { galleryStore.Gate.Release(); }
    }

    private static bool IsStaleAtRevision(StorageOverview storageOverview, long currentRevision) =>
        storageOverview.CatalogRevision != currentRevision;

    private static List<NewDriveOperation> CreateScanPlan(
        string imageRoot, IReadOnlyCollection<ImageRecord> imageRecords, byte[] key)
    {
        var scans = new List<NewDriveOperation>
        {
            DriveOperationProcessor.Create(DriveOperationKind.ScanDirectory, imageRoot, null, key, operationIsRecursive: true)
        };
        scans.AddRange(ExternalMediaDirectories(imageRecords.Select(imageRecord => imageRecord.StoredPath), imageRoot)
            .Select(directory => DriveOperationProcessor.Create(DriveOperationKind.ScanDirectory, directory, null, key)));
        return scans;
    }

    internal static IEnumerable<string> ExternalMediaDirectories(IEnumerable<string> storedPaths, string imageRoot) =>
        storedPaths.Select(path => Path.GetDirectoryName(path)!)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(directory => !StorageFileSystem.IsPathWithin(directory, imageRoot));
}
