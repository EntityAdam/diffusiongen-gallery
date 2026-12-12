using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Tags;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

/// <summary>
/// Runs every catalog call on <see cref="DatabaseThreadScheduler"/> so blocking driver work never occupies the caller's
/// thread. Gates are shared with the adapter so callers and the adapter keep serializing on the same instances.
/// </summary>
internal sealed class DedicatedThreadGalleryStore(IGalleryStore galleryStore, DatabaseThreadScheduler databaseThreadScheduler) : IGalleryStore
{
    public DedicatedThreadGalleryStore(IGalleryStore inner) : this(inner, DatabaseThreadScheduler.Shared) { }

    internal IGalleryStore Inner => galleryStore;

    public SemaphoreSlim Gate => galleryStore.Gate;
    public SemaphoreSlim BackupGate => galleryStore.BackupGate;

    public async ValueTask<IAsyncDisposable> OpenOperationAsync(byte[] key)
    {
        var iAsyncDisposable = await databaseThreadScheduler.RunAsync(async () => await galleryStore.OpenOperationAsync(key));
        return iAsyncDisposable is EmptyCatalogOperation ? iAsyncDisposable : new DispatchedOperation(iAsyncDisposable, databaseThreadScheduler);
    }

    private sealed class DispatchedOperation(IAsyncDisposable iAsyncDisposable, DatabaseThreadScheduler scheduler) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await scheduler.RunAsync(async () => await iAsyncDisposable.DisposeAsync());
    }

    public Task InitializeAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.InitializeAsync(key));
    public Task PrepareForPublicationAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.PrepareForPublicationAsync(key));
    public Task DeleteSettingsAsync(byte[] key, params string[] settingIds) => databaseThreadScheduler.RunAsync(() => galleryStore.DeleteSettingsAsync(key, settingIds));
    public Task<long> ReadStorageRevisionAsync(byte[] key, CancellationToken cancellationToken = default) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadStorageRevisionAsync(key, cancellationToken), cancellationToken);
    public Task<List<CatalogImportSource>> ReadImportSourcesAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.ReadImportSourcesAsync(key));
    public Task InsertAsync(ImageRecord imageRecord, ImageThumbnail imageThumbnail, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.InsertAsync(imageRecord, imageThumbnail, key));
    public Task UpdateAsync(ImageRecord imageRecord, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.UpdateAsync(imageRecord, key));
    public Task UpdateRecordsAsync(IReadOnlyList<ImageRecord> imageRecords, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.UpdateRecordsAsync(imageRecords, key));
    public Task DeleteAsync(string id, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.DeleteAsync(id, key));
    public Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, CollectionCatalog collectionCatalog,
        IReadOnlyList<SavedView>? views, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CommitCollectionCatalogAsync(imageRecords, collectionCatalog, views, key));
    public Task CommitCollectionRemovalAsync(CollectionCatalog collectionCatalog, IReadOnlyList<string> ids,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CommitCollectionRemovalAsync(collectionCatalog, ids, deletions, key));
    public Task CommitCollectionImportAsync(CollectionCatalog? collectionCatalog, TagCatalog? tagCatalog, CollectionImportReceipt collectionImportReceipt,
        IAsyncEnumerable<ImportCatalogEntry> newMediaCatalogEntries, IAsyncEnumerable<CollectionImportEdit> collectionImportEdits, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CommitCollectionImportAsync(collectionCatalog, tagCatalog, collectionImportReceipt, newMediaCatalogEntries, collectionImportEdits, key));
    public Task CommitTagCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, TagCatalog tagCatalog, IReadOnlyList<SavedView>? views,
        byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.CommitTagCatalogAsync(imageRecords, tagCatalog, views, key));
    public Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadVisionAnalysisAsync(id, key));
    public Task CommitVisionApprovalAsync(ImageRecord imageRecord, TagCatalog tagCatalog, VisionAnalysis? visionAnalysis,
        VisionCheckpoint? visionCheckpoint, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CommitVisionApprovalAsync(imageRecord, tagCatalog, visionAnalysis, visionCheckpoint, key));
    public Task<T?> ReadSettingsAsync<T>(string id, string purpose, byte[] key) where T : class =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadSettingsAsync<T>(id, purpose, key));
    public Task SaveSettingsAsync<T>(T value, string id, string purpose, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.SaveSettingsAsync(value, id, purpose, key));
    public Task<List<SavedView>> LoadViewsAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.LoadViewsAsync(key));
    public Task SaveViewAsync(string name, GalleryFilter galleryFilter, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.SaveViewAsync(name, galleryFilter, key));
    public Task DeleteViewAsync(string name, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.DeleteViewAsync(name, key));
    public Task<long> RefreshGenerationMetadataAsync(GalleryCatalog galleryCatalog, IReadOnlyList<ImageRecord> refreshedImageRecords,
        byte[] key, CancellationToken cancellationToken) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.RefreshGenerationMetadataAsync(galleryCatalog, refreshedImageRecords, key, cancellationToken), cancellationToken);
    public Task EnqueueDriveOperationsAsync(IReadOnlyCollection<NewDriveOperation> newDriveOperations, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.EnqueueDriveOperationsAsync(newDriveOperations, key));
    public Task DeleteImageAndEnqueueAsync(string id, NewDriveOperation newDriveOperation, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.DeleteImageAndEnqueueAsync(id, newDriveOperation, key));
    public Task UpdateImageAndEnqueueAsync(ImageRecord imageRecord, byte[] key, NewDriveOperation newDriveOperation,
        long? supersededSequence = null) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.UpdateImageAndEnqueueAsync(imageRecord, key, newDriveOperation, supersededSequence));
    public Task<List<DriveOperation>> ReadDueDriveOperationsAsync(int limit, long now, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadDueDriveOperationsAsync(limit, now, key));
    public Task<List<DriveOperation>> ReadOutstandingDeletesAsync(byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadOutstandingDeletesAsync(key));
    public Task<DriveOperation?> FindPendingDriveOperationAsync(string kind, byte[] target, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.FindPendingDriveOperationAsync(kind, target, key));
    public Task<DriveOperation?> FindUnfinishedDriveOperationAsync(string kind, byte[] target, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.FindUnfinishedDriveOperationAsync(kind, target, key));
    public Task RemoveDriveOperationAsync(long sequence, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.RemoveDriveOperationAsync(sequence, key));
    public Task CompleteDriveOperationsAsync(IReadOnlyCollection<DriveOperationResult> driveOperationResults, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CompleteDriveOperationsAsync(driveOperationResults, key));
    public Task<DriveQueueCounts> ReadDriveQueueCountsAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.ReadDriveQueueCountsAsync(key));
    public Task<int> CountDriveOperationsAsync(string kind, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.CountDriveOperationsAsync(kind, key));
    public Task CancelUnfinishedDriveOperationsAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.CancelUnfinishedDriveOperationsAsync(key));
    public Task RetryFailedDriveOperationsAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.RetryFailedDriveOperationsAsync(key));
    public Task ClearDriveStateAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.ClearDriveStateAsync(key));
    public Task ClearMediaIndexAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.ClearMediaIndexAsync(key));
    public Task ReplaceDirectoryIndexAsync(byte[] directory, IReadOnlyCollection<IndexedFile> files,
        IReadOnlyCollection<NewDriveOperation> discoveredDriveOperations, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReplaceDirectoryIndexAsync(directory, files, discoveredDriveOperations, key));
    public Task IndexFilesAsync(IReadOnlyCollection<(byte[] Directory, IndexedFile File)> files, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.IndexFilesAsync(files, key));
    public Task RemoveIndexedFileAsync(byte[] target, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.RemoveIndexedFileAsync(target, key));
    public Task<Dictionary<string, long>> ReadMediaIndexAsync(byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.ReadMediaIndexAsync(key));
    public Task<ImageRecord?> TryReadRecordAsync(string id, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.TryReadRecordAsync(id, key));

    public Task<long> CountRecordsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CountRecordsAsync(key, cancellationToken), cancellationToken);
    public Task<List<ImageRecord>> ReadRecordsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadRecordsAsync(key, cancellationToken), cancellationToken);
    public Task<GalleryCatalog?> ReadInitialPageAsync(int pageSize, InitialPageMode mode, byte[] key, CancellationToken cancellationToken) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadInitialPageAsync(pageSize, mode, key, cancellationToken), cancellationToken);
    public Task<GalleryCatalog> ReadCatalogSnapshotAsync(byte[] key, CancellationToken cancellationToken) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadCatalogSnapshotAsync(key, cancellationToken), cancellationToken);
    public Task<List<ImageRecord>> ReadBrowseRecordsAsync(IEnumerable<string> imageRecordIds, byte[] key, CancellationToken cancellationToken) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadBrowseRecordsAsync(imageRecordIds, key, cancellationToken), cancellationToken);

    public Task<ImageRecord> ReadRecordAsync(string id, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.ReadRecordAsync(id, key));
    public Task<ImageThumbnail> ReadThumbnailAsync(string id, byte[] key) => databaseThreadScheduler.RunAsync(() => galleryStore.ReadThumbnailAsync(id, key));
    public Task<ImageThumbnail> ReadBrowsingThumbnailAsync(string id, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadBrowsingThumbnailAsync(id, key));

    public Task CreateSnapshotAsync(string destinationPath, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CreateSnapshotAsync(destinationPath, key));
    public Task<string> ComputeSnapshotFingerprintAsync(string snapshotPath, string excludedSettingId, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ComputeSnapshotFingerprintAsync(snapshotPath, excludedSettingId, key));

    public Task<ImportCommitResult> CommitImportsAsync(IReadOnlyList<ImportCatalogEntry> importCatalogEntries, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.CommitImportsAsync(importCatalogEntries, key));
    public Task<(ImageRecord Record, ImageThumbnail Thumbnail)> ReadVerificationAsync(string id, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ReadVerificationAsync(id, key));
    public Task BackfillFingerprintsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.BackfillFingerprintsAsync(key, cancellationToken), cancellationToken);
    public Task<bool> ContainsFingerprintAsync(string sourceSha256, byte[] key) =>
        databaseThreadScheduler.RunAsync(() => galleryStore.ContainsFingerprintAsync(sourceSha256, key));
}
