using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Models;
using Microsoft.Data.Sqlite;

using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;

internal sealed partial class GalleryStore
{
    public async Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, CollectionCatalog collectionCatalog,
        IReadOnlyList<SavedView>? views, byte[] key)
    {
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await UpdateCatalogRecordsAsync(sqliteConnection, sqliteTransaction, imageRecords, key);
        await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, CollectionCatalog.SettingId,
            EncodeSetting(collectionCatalog, CollectionCatalog.SettingPurpose, key));
        if (views is not null)
            await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, SavedViewsId, EncodeSetting(views, SavedViewsPurpose, key));
        sqliteTransaction.Commit();
    }

    public async Task CommitCollectionRemovalAsync(CollectionCatalog collectionCatalog, IReadOnlyList<string> removedImageIds,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key)
    {
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        foreach (var removedImageId in removedImageIds)
            await DeleteImageAsync(sqliteConnection, sqliteTransaction, removedImageId);
        await EnqueueAsync(sqliteConnection, sqliteTransaction, deletions);
        await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, CollectionCatalog.SettingId,
            EncodeSetting(collectionCatalog, CollectionCatalog.SettingPurpose, key));
        sqliteTransaction.Commit();
    }

    public async Task CommitCollectionImportAsync(CollectionCatalog? collectionCatalog, TagCatalog? tagCatalog, CollectionImportReceipt collectionImportReceipt,
        IAsyncEnumerable<ImportCatalogEntry> newMediaCatalogEntries, IAsyncEnumerable<CollectionImportEdit> edits, byte[] key)
    {
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await foreach (var importCatalogEntry in newMediaCatalogEntries)
            await InsertImportCatalogEntryAsync(sqliteConnection, sqliteTransaction, importCatalogEntry, key);
        await foreach (var collectionImportEdit in edits)
        {
            if (collectionImportEdit.ImageRecordExists) await WriteUpdatedRecordAsync(sqliteConnection, sqliteTransaction, collectionImportEdit.ImageRecord, key, CancellationToken.None);
            if (collectionImportEdit.VisionAnalysis is { } analysis)
                await SaveVisionAnalysisAsync(sqliteConnection, sqliteTransaction, collectionImportEdit.ImageRecord.Id,
                    EncodeSetting(analysis, $"vision-analysis:v1:{collectionImportEdit.ImageRecord.Id}", key));
            else if (collectionImportEdit.ImageRecordExists)
            {
                using var sqliteCommand = sqliteConnection.CreateCommand();
                sqliteCommand.Transaction = sqliteTransaction;
                sqliteCommand.CommandText = "DELETE FROM vision_analysis WHERE image_id = $id";
                sqliteCommand.Parameters.AddWithValue("$id", collectionImportEdit.ImageRecord.Id);
                await sqliteCommand.ExecuteNonQueryAsync();
            }
        }
        if (collectionCatalog is not null)
            await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, CollectionCatalog.SettingId,
                EncodeSetting(collectionCatalog, CollectionCatalog.SettingPurpose, key));
        if (tagCatalog is not null)
            await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, TagCatalog.SettingId, EncodeSetting(tagCatalog, TagCatalog.SettingPurpose, key));
        await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, CollectionImportReceipt.SettingId,
            EncodeSetting(collectionImportReceipt, CollectionImportReceipt.Purpose, key));
        sqliteTransaction.Commit();
    }

    private static async Task UpdateCatalogRecordsAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        IReadOnlyList<ImageRecord> imageRecords, byte[] key)
    {
        foreach (var imageRecord in imageRecords)
        {
            using var command = GalleryStoreCommandFactory.CreateUpdateImage(sqliteConnection, imageRecord.Id, EncodeRecord(imageRecord, key), sqliteTransaction);
            RequireSingleImageMutation(await command.ExecuteNonQueryAsync(), imageRecord.Id, UpdateAction, UpdatedOutcome);
        }
    }

    private static async Task SaveCatalogSettingAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction, string settingId, byte[] payload)
    {
        using var command = GalleryStoreCommandFactory.CreateSaveSettings(sqliteConnection, settingId, payload);
        command.Transaction = sqliteTransaction;
        await command.ExecuteNonQueryAsync();
    }
}
