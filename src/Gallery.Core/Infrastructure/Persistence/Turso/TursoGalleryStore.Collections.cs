using System.Data.Common;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

internal sealed partial class TursoGalleryStore
{
    public Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, CollectionCatalog collectionCatalog,
        IReadOnlyList<SavedView>? views, byte[] key) =>
        ExecuteAsync(key, connection => CommitCollectionCatalogAsync(connection, imageRecords, collectionCatalog, views));

    public Task CommitCollectionRemovalAsync(CollectionCatalog collectionCatalog, IReadOnlyList<string> removedImageIds,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key) => ExecuteAsync(key, async connection =>
    {
        using var transaction = connection.BeginTransaction();
        foreach (var id in removedImageIds)
            await DeleteImageAsync(connection, transaction, id);
        await EnqueueAsync(connection, transaction, deletions);
        await UpsertSettingAsync(connection, transaction, CollectionCatalog.SettingId, collectionCatalog);
        transaction.Commit();
    });

    public Task CommitCollectionImportAsync(CollectionCatalog? collectionCatalog, TagCatalog? tagCatalog, CollectionImportReceipt collectionImportReceipt,
        IAsyncEnumerable<ImportCatalogEntry> newMediaCatalogEntries, IAsyncEnumerable<CollectionImportEdit> edits, byte[] key) =>
        ExecuteAsync(key, async connection =>
        {
            using var transaction = connection.BeginTransaction();
            await foreach (var importCatalogEntry in newMediaCatalogEntries)
                await WriteImportEntryAsync(connection, transaction, importCatalogEntry, key);
            await foreach (var collectionImportEdit in edits)
            {
                if (collectionImportEdit.ImageRecordExists) await WriteRecordAsync(connection, transaction, collectionImportEdit.ImageRecord, RecordWriteMode.Update);
                if (collectionImportEdit.VisionAnalysis is { } analysis)
                    await UpsertVisionAnalysisAsync(connection, transaction, collectionImportEdit.ImageRecord.Id, analysis);
                else if (collectionImportEdit.ImageRecordExists)
                    await NonQueryAsync(connection, "DELETE FROM vision_analysis WHERE image_id=$id", transaction, ("$id", collectionImportEdit.ImageRecord.Id));
            }
            if (collectionCatalog is not null) await UpsertSettingAsync(connection, transaction, CollectionCatalog.SettingId, collectionCatalog);
            if (tagCatalog is not null) await UpsertSettingAsync(connection, transaction, TagCatalog.SettingId, tagCatalog);
            await UpsertSettingAsync(connection, transaction, CollectionImportReceipt.SettingId, collectionImportReceipt);
            transaction.Commit();
        });

    private static async Task CommitCollectionCatalogAsync(DbConnection dbConnection, IReadOnlyList<ImageRecord> imageRecords,
        CollectionCatalog collectionCatalog, IReadOnlyList<SavedView>? views)
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        await UpdateCollectionRecordsAsync(dbConnection, dbTransaction, imageRecords);
        await UpsertSettingAsync(dbConnection, dbTransaction, CollectionCatalog.SettingId, collectionCatalog);
        if (views is not null)
            await UpsertSettingAsync(dbConnection, dbTransaction, SavedViewsSettingId, views);
        dbTransaction.Commit();
    }

    private static async Task UpdateCollectionRecordsAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        IReadOnlyList<ImageRecord> imageRecords)
    {
        foreach (var imageRecord in imageRecords)
            await WriteRecordAsync(dbConnection, dbTransaction, imageRecord, RecordWriteMode.Update);
    }
}
