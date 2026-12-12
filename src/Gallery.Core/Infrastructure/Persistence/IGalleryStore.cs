using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Tags;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

/// <summary>
/// Catalog persistence and atomic catalog, drive-work, and vision-approval boundaries. No database-provider types cross this port.
/// Callers supply their generation-bound leased key, including for operations the SQLite adapter can do while locked.
/// </summary>
internal interface IGalleryStore : IGalleryBrowseReader, IGalleryMediaStoreReader, IGalleryCatalogSnapshots, IGalleryImportStore
{
    SemaphoreSlim Gate { get; }
    SemaphoreSlim BackupGate { get; }
    // The caller must keep its vault-key lease alive until this operation is disposed.
    // Adapters may reuse resources across its constituent catalog calls.
    ValueTask<IAsyncDisposable> OpenOperationAsync(byte[] key) => ValueTask.FromResult<IAsyncDisposable>(EmptyCatalogOperation.Instance);
    Task InitializeAsync(byte[] key);
    Task PrepareForPublicationAsync(byte[] key);
    Task DeleteSettingsAsync(byte[] key, params string[] ids);
    Task<long> ReadStorageRevisionAsync(byte[] key, CancellationToken cancellationToken = default);
    async Task<List<CatalogImportSource>> ReadImportSourcesAsync(byte[] key) => (await ReadRecordsAsync(key))
        .Select(record => new CatalogImportSource(record.Id, record.SourcePath, record.Sha256, record.OriginalBytes,
            record.OriginalDeletion)).ToList();
    Task InsertAsync(ImageRecord imageRecord, ImageThumbnail imageThumbnail, byte[] key);
    Task UpdateAsync(ImageRecord imageRecord, byte[] key);
    Task UpdateRecordsAsync(IReadOnlyList<ImageRecord> imageRecords, byte[] key);
    Task DeleteAsync(string id, byte[] key);
    Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, CollectionCatalog collectionCatalog, IReadOnlyList<SavedView>? views, byte[] key);
    Task CommitCollectionRemovalAsync(CollectionCatalog collectionCatalog, IReadOnlyList<string> removedIds,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key);
    Task CommitCollectionImportAsync(CollectionCatalog? collectionCatalog, TagCatalog? tagCatalog, CollectionImportReceipt collectionImportReceipt,
        IAsyncEnumerable<ImportCatalogEntry> newMediaCatalogEntries, IAsyncEnumerable<CollectionImportEdit> edits, byte[] key);
    Task CommitTagCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, TagCatalog tagCatalog, IReadOnlyList<SavedView>? views, byte[] key);
    Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id, byte[] key);
    Task CommitVisionApprovalAsync(ImageRecord imageRecord, TagCatalog tagCatalog, VisionAnalysis? visionAnalysis, VisionCheckpoint? visionCheckpoint, byte[] key);
    Task<T?> ReadSettingsAsync<T>(string id, string purpose, byte[] key) where T : class;
    Task SaveSettingsAsync<T>(T value, string id, string purpose, byte[] key);
    Task<List<SavedView>> LoadViewsAsync(byte[] key);
    Task SaveViewAsync(string name, GalleryFilter galleryFilter, byte[] key);
    Task DeleteViewAsync(string name, byte[] key);
    // Returns the committed revision; throws CatalogRevisionConflictException when the source snapshot is stale.
    Task<long> RefreshGenerationMetadataAsync(GalleryCatalog galleryCatalog, IReadOnlyList<ImageRecord> refreshedImageRecords,
        byte[] key, CancellationToken cancellationToken);
    Task EnqueueDriveOperationsAsync(IReadOnlyCollection<NewDriveOperation> newDriveOperations, byte[] key);
    Task DeleteImageAndEnqueueAsync(string id, NewDriveOperation newDriveOperation, byte[] key);
    Task UpdateImageAndEnqueueAsync(ImageRecord imageRecord, byte[] key, NewDriveOperation newDriveOperation, long? supersededSequence = null);
    Task<List<DriveOperation>> ReadDueDriveOperationsAsync(int limit, long now, byte[] key);
    Task<List<DriveOperation>> ReadOutstandingDeletesAsync(byte[] key);
    Task<DriveOperation?> FindPendingDriveOperationAsync(string kind, byte[] target, byte[] key);
    Task<DriveOperation?> FindUnfinishedDriveOperationAsync(string kind, byte[] target, byte[] key);
    Task RemoveDriveOperationAsync(long sequence, byte[] key);
    Task CompleteDriveOperationsAsync(IReadOnlyCollection<DriveOperationResult> driveOperationResults, byte[] key);
    Task<DriveQueueCounts> ReadDriveQueueCountsAsync(byte[] key);
    Task<int> CountDriveOperationsAsync(string kind, byte[] key);
    Task CancelUnfinishedDriveOperationsAsync(byte[] key);
    Task RetryFailedDriveOperationsAsync(byte[] key);
    Task ClearDriveStateAsync(byte[] key);
    Task ClearMediaIndexAsync(byte[] key);
    Task ReplaceDirectoryIndexAsync(byte[] directory, IReadOnlyCollection<IndexedFile> files,
        IReadOnlyCollection<NewDriveOperation> discoveredDriveOperations, byte[] key);
    Task IndexFilesAsync(IReadOnlyCollection<(byte[] Directory, IndexedFile File)> files, byte[] key);
    Task RemoveIndexedFileAsync(byte[] target, byte[] key);
    Task<Dictionary<string, long>> ReadMediaIndexAsync(byte[] key);
    Task<ImageRecord?> TryReadRecordAsync(string id, byte[] key);
}

internal sealed class EmptyCatalogOperation : IAsyncDisposable
{
    internal static readonly EmptyCatalogOperation Instance = new();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
