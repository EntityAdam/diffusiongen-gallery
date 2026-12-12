using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Tags;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

/// <summary>
/// Runs every catalog call on <see cref="DatabaseThreadScheduler"/> so blocking driver work never occupies the caller's
/// thread. Gates are shared with the adapter so callers and the adapter keep serializing on the same instances.
/// </summary>
internal sealed class DedicatedThreadGalleryStore(IGalleryStore inner, DatabaseThreadScheduler scheduler) : IGalleryStore
{
    public DedicatedThreadGalleryStore(IGalleryStore inner) : this(inner, DatabaseThreadScheduler.Shared) { }

    internal IGalleryStore Inner => inner;

    public SemaphoreSlim Gate => inner.Gate;
    public SemaphoreSlim BackupGate => inner.BackupGate;

    public async ValueTask<IAsyncDisposable> OpenOperationAsync(byte[] key)
    {
        var operation = await scheduler.RunAsync(async () => await inner.OpenOperationAsync(key));
        return operation is EmptyCatalogOperation ? operation : new DispatchedOperation(operation, scheduler);
    }

    private sealed class DispatchedOperation(IAsyncDisposable operation, DatabaseThreadScheduler scheduler) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await scheduler.RunAsync(async () => await operation.DisposeAsync());
    }

    public Task InitializeAsync(byte[] key) => scheduler.RunAsync(() => inner.InitializeAsync(key));
    public Task PrepareForPublicationAsync(byte[] key) => scheduler.RunAsync(() => inner.PrepareForPublicationAsync(key));
    public Task DeleteSettingsAsync(byte[] key, params string[] ids) => scheduler.RunAsync(() => inner.DeleteSettingsAsync(key, ids));
    public Task<long> ReadStorageRevisionAsync(byte[] key, CancellationToken cancellationToken = default) =>
        scheduler.RunAsync(() => inner.ReadStorageRevisionAsync(key, cancellationToken), cancellationToken);
    public Task<List<CatalogImportSource>> ReadImportSourcesAsync(byte[] key) => scheduler.RunAsync(() => inner.ReadImportSourcesAsync(key));
    public Task InsertAsync(ImageRecord imageRecord, ImageThumbnail imageThumbnail, byte[] key) =>
        scheduler.RunAsync(() => inner.InsertAsync(imageRecord, imageThumbnail, key));
    public Task UpdateAsync(ImageRecord imageRecord, byte[] key) => scheduler.RunAsync(() => inner.UpdateAsync(imageRecord, key));
    public Task UpdateRecordsAsync(IReadOnlyList<ImageRecord> imageRecords, byte[] key) =>
        scheduler.RunAsync(() => inner.UpdateRecordsAsync(imageRecords, key));
    public Task DeleteAsync(string id, byte[] key) => scheduler.RunAsync(() => inner.DeleteAsync(id, key));
    public Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> records, CollectionCatalog catalog,
        IReadOnlyList<SavedView>? views, byte[] key) =>
        scheduler.RunAsync(() => inner.CommitCollectionCatalogAsync(records, catalog, views, key));
    public Task CommitCollectionRemovalAsync(CollectionCatalog remainingCatalog, IReadOnlyList<string> removedIds,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key) =>
        scheduler.RunAsync(() => inner.CommitCollectionRemovalAsync(remainingCatalog, removedIds, deletions, key));
    public Task CommitCollectionImportAsync(CollectionCatalog? catalog, TagCatalog? tagCatalog, CollectionImportReceipt receipt,
        IAsyncEnumerable<ImportCatalogEntry> newMediaCatalogEntries, IAsyncEnumerable<CollectionImportEdit> edits, byte[] key) =>
        scheduler.RunAsync(() => inner.CommitCollectionImportAsync(catalog, tagCatalog, receipt, newMediaCatalogEntries, edits, key));
    public Task CommitTagCatalogAsync(IReadOnlyList<ImageRecord> records, TagCatalog catalog, IReadOnlyList<SavedView>? views,
        byte[] key) => scheduler.RunAsync(() => inner.CommitTagCatalogAsync(records, catalog, views, key));
    public Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id, byte[] key) =>
        scheduler.RunAsync(() => inner.ReadVisionAnalysisAsync(id, key));
    public Task CommitVisionApprovalAsync(ImageRecord record, TagCatalog catalog, VisionAnalysis? analysis,
        VisionCheckpoint? checkpoint, byte[] key) =>
        scheduler.RunAsync(() => inner.CommitVisionApprovalAsync(record, catalog, analysis, checkpoint, key));
    public Task<T?> ReadSettingsAsync<T>(string id, string purpose, byte[] key) where T : class =>
        scheduler.RunAsync(() => inner.ReadSettingsAsync<T>(id, purpose, key));
    public Task SaveSettingsAsync<T>(T value, string id, string purpose, byte[] key) =>
        scheduler.RunAsync(() => inner.SaveSettingsAsync(value, id, purpose, key));
    public Task<List<SavedView>> LoadViewsAsync(byte[] key) => scheduler.RunAsync(() => inner.LoadViewsAsync(key));
    public Task SaveViewAsync(string name, GalleryFilter galleryFilter, byte[] key) =>
        scheduler.RunAsync(() => inner.SaveViewAsync(name, galleryFilter, key));
    public Task DeleteViewAsync(string name, byte[] key) => scheduler.RunAsync(() => inner.DeleteViewAsync(name, key));
    public Task<long> RefreshGenerationMetadataAsync(GalleryCatalog sourceSnapshot, IReadOnlyList<ImageRecord> refreshedRecords,
        byte[] key, CancellationToken token) =>
        scheduler.RunAsync(() => inner.RefreshGenerationMetadataAsync(sourceSnapshot, refreshedRecords, key, token), token);
    public Task EnqueueDriveOperationsAsync(IReadOnlyCollection<NewDriveOperation> operations, byte[] key) =>
        scheduler.RunAsync(() => inner.EnqueueDriveOperationsAsync(operations, key));
    public Task DeleteImageAndEnqueueAsync(string id, NewDriveOperation newDriveOperation, byte[] key) =>
        scheduler.RunAsync(() => inner.DeleteImageAndEnqueueAsync(id, newDriveOperation, key));
    public Task UpdateImageAndEnqueueAsync(ImageRecord imageRecord, byte[] key, NewDriveOperation newDriveOperation,
        long? supersededSequence = null) =>
        scheduler.RunAsync(() => inner.UpdateImageAndEnqueueAsync(imageRecord, key, newDriveOperation, supersededSequence));
    public Task<List<DriveOperation>> ReadDueDriveOperationsAsync(int limit, long now, byte[] key) =>
        scheduler.RunAsync(() => inner.ReadDueDriveOperationsAsync(limit, now, key));
    public Task<List<DriveOperation>> ReadOutstandingDeletesAsync(byte[] key) =>
        scheduler.RunAsync(() => inner.ReadOutstandingDeletesAsync(key));
    public Task<DriveOperation?> FindPendingDriveOperationAsync(string kind, byte[] target, byte[] key) =>
        scheduler.RunAsync(() => inner.FindPendingDriveOperationAsync(kind, target, key));
    public Task<DriveOperation?> FindUnfinishedDriveOperationAsync(string kind, byte[] target, byte[] key) =>
        scheduler.RunAsync(() => inner.FindUnfinishedDriveOperationAsync(kind, target, key));
    public Task RemoveDriveOperationAsync(long sequence, byte[] key) =>
        scheduler.RunAsync(() => inner.RemoveDriveOperationAsync(sequence, key));
    public Task CompleteDriveOperationsAsync(IReadOnlyCollection<DriveOperationResult> driveOperationResults, byte[] key) =>
        scheduler.RunAsync(() => inner.CompleteDriveOperationsAsync(driveOperationResults, key));
    public Task<DriveQueueCounts> ReadDriveQueueCountsAsync(byte[] key) => scheduler.RunAsync(() => inner.ReadDriveQueueCountsAsync(key));
    public Task<int> CountDriveOperationsAsync(string kind, byte[] key) => scheduler.RunAsync(() => inner.CountDriveOperationsAsync(kind, key));
    public Task CancelUnfinishedDriveOperationsAsync(byte[] key) => scheduler.RunAsync(() => inner.CancelUnfinishedDriveOperationsAsync(key));
    public Task RetryFailedDriveOperationsAsync(byte[] key) => scheduler.RunAsync(() => inner.RetryFailedDriveOperationsAsync(key));
    public Task ClearDriveStateAsync(byte[] key) => scheduler.RunAsync(() => inner.ClearDriveStateAsync(key));
    public Task ClearMediaIndexAsync(byte[] key) => scheduler.RunAsync(() => inner.ClearMediaIndexAsync(key));
    public Task ReplaceDirectoryIndexAsync(byte[] directory, IReadOnlyCollection<IndexedFile> files,
        IReadOnlyCollection<NewDriveOperation> discoveredDriveOperations, byte[] key) =>
        scheduler.RunAsync(() => inner.ReplaceDirectoryIndexAsync(directory, files, discoveredDriveOperations, key));
    public Task IndexFilesAsync(IReadOnlyCollection<(byte[] Directory, IndexedFile File)> files, byte[] key) =>
        scheduler.RunAsync(() => inner.IndexFilesAsync(files, key));
    public Task RemoveIndexedFileAsync(byte[] target, byte[] key) => scheduler.RunAsync(() => inner.RemoveIndexedFileAsync(target, key));
    public Task<Dictionary<string, long>> ReadMediaIndexAsync(byte[] key) => scheduler.RunAsync(() => inner.ReadMediaIndexAsync(key));
    public Task<ImageRecord?> TryReadRecordAsync(string id, byte[] key) => scheduler.RunAsync(() => inner.TryReadRecordAsync(id, key));

    public Task<long> CountRecordsAsync(byte[] key, CancellationToken token = default) =>
        scheduler.RunAsync(() => inner.CountRecordsAsync(key, token), token);
    public Task<List<ImageRecord>> ReadRecordsAsync(byte[] key, CancellationToken token = default) =>
        scheduler.RunAsync(() => inner.ReadRecordsAsync(key, token), token);
    public Task<GalleryCatalog?> ReadInitialPageAsync(int pageSize, InitialPageMode mode, byte[] key, CancellationToken token) =>
        scheduler.RunAsync(() => inner.ReadInitialPageAsync(pageSize, mode, key, token), token);
    public Task<GalleryCatalog> ReadCatalogSnapshotAsync(byte[] key, CancellationToken token) =>
        scheduler.RunAsync(() => inner.ReadCatalogSnapshotAsync(key, token), token);
    public Task<List<ImageRecord>> ReadBrowseRecordsAsync(IEnumerable<string> ids, byte[] key, CancellationToken token) =>
        scheduler.RunAsync(() => inner.ReadBrowseRecordsAsync(ids, key, token), token);

    public Task<ImageRecord> ReadRecordAsync(string id, byte[] key) => scheduler.RunAsync(() => inner.ReadRecordAsync(id, key));
    public Task<ImageThumbnail> ReadThumbnailAsync(string id, byte[] key) => scheduler.RunAsync(() => inner.ReadThumbnailAsync(id, key));
    public Task<ImageThumbnail> ReadBrowsingThumbnailAsync(string id, byte[] key) =>
        scheduler.RunAsync(() => inner.ReadBrowsingThumbnailAsync(id, key));

    public Task CreateSnapshotAsync(string destinationPath, byte[] key) =>
        scheduler.RunAsync(() => inner.CreateSnapshotAsync(destinationPath, key));
    public Task<string> ComputeSnapshotFingerprintAsync(string snapshotPath, string excludedSettingId, byte[] key) =>
        scheduler.RunAsync(() => inner.ComputeSnapshotFingerprintAsync(snapshotPath, excludedSettingId, key));

    public Task<ImportCommitResult> CommitImportsAsync(IReadOnlyList<ImportCatalogEntry> importCatalogEntries, byte[] key) =>
        scheduler.RunAsync(() => inner.CommitImportsAsync(importCatalogEntries, key));
    public Task<(ImageRecord Record, ImageThumbnail Thumbnail)> ReadVerificationAsync(string id, byte[] key) =>
        scheduler.RunAsync(() => inner.ReadVerificationAsync(id, key));
    public Task BackfillFingerprintsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        scheduler.RunAsync(() => inner.BackfillFingerprintsAsync(key, cancellationToken), cancellationToken);
    public Task<bool> ContainsFingerprintAsync(string sourceSha256, byte[] key) =>
        scheduler.RunAsync(() => inner.ContainsFingerprintAsync(sourceSha256, key));
}
