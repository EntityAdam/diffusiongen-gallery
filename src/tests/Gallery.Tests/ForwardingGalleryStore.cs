using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Tags;
using Gallery.Core.Models;
using Gallery.Core.Infrastructure.Persistence;

namespace Gallery.Tests;

// Forward unrelated calls to the real store, including its gates and operation lifetime.
internal abstract class ForwardingGalleryStore(IGalleryStore inner) : IGalleryStore
{
    protected IGalleryStore Inner { get; } = inner;
    public SemaphoreSlim Gate => Inner.Gate;
    public SemaphoreSlim BackupGate => Inner.BackupGate;
    public ValueTask<IAsyncDisposable> OpenOperationAsync(byte[] key) => Inner.OpenOperationAsync(key);

    public Task InitializeAsync(byte[] key) => Inner.InitializeAsync(key);
    public Task PrepareForPublicationAsync(byte[] key) => Inner.PrepareForPublicationAsync(key);
    public Task DeleteSettingsAsync(byte[] key, params string[] settingIds) => Inner.DeleteSettingsAsync(key, settingIds);
    public Task<long> ReadStorageRevisionAsync(byte[] key, CancellationToken cancellationToken = default) =>
        Inner.ReadStorageRevisionAsync(key, cancellationToken);
    public Task<List<CatalogImportSource>> ReadImportSourcesAsync(byte[] key) => Inner.ReadImportSourcesAsync(key);
    public Task InsertAsync(ImageRecord imageRecord, ImageThumbnail imageThumbnail, byte[] key) =>
        Inner.InsertAsync(imageRecord, imageThumbnail, key);
    public Task UpdateAsync(ImageRecord imageRecord, byte[] key) => Inner.UpdateAsync(imageRecord, key);
    public Task UpdateRecordsAsync(IReadOnlyList<ImageRecord> imageRecords, byte[] key) =>
        Inner.UpdateRecordsAsync(imageRecords, key);
    public Task DeleteAsync(string id, byte[] key) => Inner.DeleteAsync(id, key);
    public Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, CollectionCatalog collectionCatalog,
        IReadOnlyList<SavedView>? views, byte[] key) =>
        Inner.CommitCollectionCatalogAsync(imageRecords, collectionCatalog, views, key);
    public Task CommitCollectionRemovalAsync(CollectionCatalog collectionCatalog, IReadOnlyList<string> ids,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key) =>
        Inner.CommitCollectionRemovalAsync(collectionCatalog, ids, deletions, key);
    public Task CommitCollectionImportAsync(CollectionCatalog? collectionCatalog, TagCatalog? tagCatalog, CollectionImportReceipt collectionImportReceipt,
        IAsyncEnumerable<ImportCatalogEntry> newMediaCatalogEntries, IAsyncEnumerable<CollectionImportEdit> collectionImportEdits, byte[] key) =>
        Inner.CommitCollectionImportAsync(collectionCatalog, tagCatalog, collectionImportReceipt, newMediaCatalogEntries, collectionImportEdits, key);
    public Task CommitTagCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, TagCatalog tagCatalog, IReadOnlyList<SavedView>? views,
        byte[] key) => Inner.CommitTagCatalogAsync(imageRecords, tagCatalog, views, key);
    public Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id, byte[] key) =>
        Inner.ReadVisionAnalysisAsync(id, key);
    public Task CommitVisionApprovalAsync(ImageRecord imageRecord, TagCatalog tagCatalog, VisionAnalysis? visionAnalysis,
        VisionCheckpoint? visionCheckpoint, byte[] key) =>
        Inner.CommitVisionApprovalAsync(imageRecord, tagCatalog, visionAnalysis, visionCheckpoint, key);
    public virtual Task<T?> ReadSettingsAsync<T>(string id, string purpose, byte[] key) where T : class =>
        Inner.ReadSettingsAsync<T>(id, purpose, key);
    public Task SaveSettingsAsync<T>(T value, string id, string purpose, byte[] key) =>
        Inner.SaveSettingsAsync(value, id, purpose, key);
    public Task<List<SavedView>> LoadViewsAsync(byte[] key) => Inner.LoadViewsAsync(key);
    public Task SaveViewAsync(string name, GalleryFilter galleryFilter, byte[] key) =>
        Inner.SaveViewAsync(name, galleryFilter, key);
    public Task DeleteViewAsync(string name, byte[] key) => Inner.DeleteViewAsync(name, key);
    public virtual Task<long> RefreshGenerationMetadataAsync(GalleryCatalog galleryCatalog, IReadOnlyList<ImageRecord> refreshedImageRecords,
        byte[] key, CancellationToken cancellationToken) =>
        Inner.RefreshGenerationMetadataAsync(galleryCatalog, refreshedImageRecords, key, cancellationToken);
    public Task EnqueueDriveOperationsAsync(IReadOnlyCollection<NewDriveOperation> newDriveOperations, byte[] key) =>
        Inner.EnqueueDriveOperationsAsync(newDriveOperations, key);
    public Task DeleteImageAndEnqueueAsync(string id, NewDriveOperation newDriveOperation, byte[] key) =>
        Inner.DeleteImageAndEnqueueAsync(id, newDriveOperation, key);
    public Task UpdateImageAndEnqueueAsync(ImageRecord imageRecord, byte[] key, NewDriveOperation newDriveOperation,
        long? supersededSequence = null) =>
        Inner.UpdateImageAndEnqueueAsync(imageRecord, key, newDriveOperation, supersededSequence);
    public Task<List<DriveOperation>> ReadDueDriveOperationsAsync(int limit, long now, byte[] key) =>
        Inner.ReadDueDriveOperationsAsync(limit, now, key);
    public Task<List<DriveOperation>> ReadOutstandingDeletesAsync(byte[] key) =>
        Inner.ReadOutstandingDeletesAsync(key);
    public Task<DriveOperation?> FindPendingDriveOperationAsync(string kind, byte[] target, byte[] key) =>
        Inner.FindPendingDriveOperationAsync(kind, target, key);
    public Task<DriveOperation?> FindUnfinishedDriveOperationAsync(string kind, byte[] target, byte[] key) =>
        Inner.FindUnfinishedDriveOperationAsync(kind, target, key);
    public Task RemoveDriveOperationAsync(long sequence, byte[] key) =>
        Inner.RemoveDriveOperationAsync(sequence, key);
    public Task CompleteDriveOperationsAsync(IReadOnlyCollection<DriveOperationResult> driveOperationResults, byte[] key) =>
        Inner.CompleteDriveOperationsAsync(driveOperationResults, key);
    public Task<DriveQueueCounts> ReadDriveQueueCountsAsync(byte[] key) => Inner.ReadDriveQueueCountsAsync(key);
    public Task<int> CountDriveOperationsAsync(string kind, byte[] key) => Inner.CountDriveOperationsAsync(kind, key);
    public Task CancelUnfinishedDriveOperationsAsync(byte[] key) => Inner.CancelUnfinishedDriveOperationsAsync(key);
    public Task RetryFailedDriveOperationsAsync(byte[] key) => Inner.RetryFailedDriveOperationsAsync(key);
    public Task ClearDriveStateAsync(byte[] key) => Inner.ClearDriveStateAsync(key);
    public Task ClearMediaIndexAsync(byte[] key) => Inner.ClearMediaIndexAsync(key);
    public Task ReplaceDirectoryIndexAsync(byte[] directory, IReadOnlyCollection<IndexedFile> files,
        IReadOnlyCollection<NewDriveOperation> discoveredDriveOperations, byte[] key) =>
        Inner.ReplaceDirectoryIndexAsync(directory, files, discoveredDriveOperations, key);
    public Task IndexFilesAsync(IReadOnlyCollection<(byte[] Directory, IndexedFile File)> files, byte[] key) =>
        Inner.IndexFilesAsync(files, key);
    public Task RemoveIndexedFileAsync(byte[] target, byte[] key) => Inner.RemoveIndexedFileAsync(target, key);
    public Task<Dictionary<string, long>> ReadMediaIndexAsync(byte[] key) => Inner.ReadMediaIndexAsync(key);
    public Task<ImageRecord?> TryReadRecordAsync(string id, byte[] key) => Inner.TryReadRecordAsync(id, key);

    public Task<long> CountRecordsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        Inner.CountRecordsAsync(key, cancellationToken);
    public virtual Task<List<ImageRecord>> ReadRecordsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        Inner.ReadRecordsAsync(key, cancellationToken);
    public Task<GalleryCatalog?> ReadInitialPageAsync(int pageSize, InitialPageMode mode, byte[] key, CancellationToken cancellationToken) =>
        Inner.ReadInitialPageAsync(pageSize, mode, key, cancellationToken);
    public Task<GalleryCatalog> ReadCatalogSnapshotAsync(byte[] key, CancellationToken cancellationToken) =>
        Inner.ReadCatalogSnapshotAsync(key, cancellationToken);
    public Task<List<ImageRecord>> ReadBrowseRecordsAsync(IEnumerable<string> imageRecordIds, byte[] key, CancellationToken cancellationToken) =>
        Inner.ReadBrowseRecordsAsync(imageRecordIds, key, cancellationToken);

    public Task<ImageRecord> ReadRecordAsync(string id, byte[] key) => Inner.ReadRecordAsync(id, key);
    public Task<ImageThumbnail> ReadThumbnailAsync(string id, byte[] key) => Inner.ReadThumbnailAsync(id, key);
    public Task<ImageThumbnail> ReadBrowsingThumbnailAsync(string id, byte[] key) =>
        Inner.ReadBrowsingThumbnailAsync(id, key);

    public Task CreateSnapshotAsync(string destinationPath, byte[] key) =>
        Inner.CreateSnapshotAsync(destinationPath, key);
    public Task<string> ComputeSnapshotFingerprintAsync(string snapshotPath, string excludedSettingId, byte[] key) =>
        Inner.ComputeSnapshotFingerprintAsync(snapshotPath, excludedSettingId, key);

    public Task<ImportCommitResult> CommitImportsAsync(IReadOnlyList<ImportCatalogEntry> importCatalogEntries, byte[] key) =>
        Inner.CommitImportsAsync(importCatalogEntries, key);
    public Task<(ImageRecord Record, ImageThumbnail Thumbnail)> ReadVerificationAsync(string id, byte[] key) =>
        Inner.ReadVerificationAsync(id, key);
    public Task BackfillFingerprintsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        Inner.BackfillFingerprintsAsync(key, cancellationToken);
    public Task<bool> ContainsFingerprintAsync(string sourceSha256, byte[] key) =>
        Inner.ContainsFingerprintAsync(sourceSha256, key);
}
