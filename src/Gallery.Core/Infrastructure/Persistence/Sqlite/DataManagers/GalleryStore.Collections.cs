using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Models;
using Microsoft.Data.Sqlite;

using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;

internal sealed partial class GalleryStore
{
    public async Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> records, CollectionCatalog catalog,
        IReadOnlyList<SavedView>? views, byte[] key)
    {
        await using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction();
        await UpdateCatalogRecordsAsync(connection, transaction, records, key);
        await SaveCatalogSettingAsync(connection, transaction, CollectionCatalog.SettingId,
            EncodeSetting(catalog, CollectionCatalog.SettingPurpose, key));
        if (views is not null)
            await SaveCatalogSettingAsync(connection, transaction, SavedViewsId, EncodeSetting(views, SavedViewsPurpose, key));
        transaction.Commit();
    }

    public async Task CommitCollectionSplitAsync(CollectionCatalog remainingCatalog, IReadOnlyList<string> removedIds,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key)
    {
        await using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction();
        foreach (var id in removedIds)
            await DeleteImageAsync(connection, transaction, id);
        await EnqueueAsync(connection, transaction, deletions);
        await SaveCatalogSettingAsync(connection, transaction, CollectionCatalog.SettingId,
            EncodeSetting(remainingCatalog, CollectionCatalog.SettingPurpose, key));
        transaction.Commit();
    }

    private static async Task UpdateCatalogRecordsAsync(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<ImageRecord> records, byte[] key)
    {
        foreach (var record in records)
        {
            using var command = GalleryStoreCommandFactory.CreateUpdateImage(connection, record.Id, EncodeRecord(record, key), transaction);
            RequireSingleImageMutation(await command.ExecuteNonQueryAsync(), record.Id, UpdateAction, UpdatedOutcome);
        }
    }

    private static async Task SaveCatalogSettingAsync(SqliteConnection connection, SqliteTransaction transaction, string id, byte[] payload)
    {
        using var command = GalleryStoreCommandFactory.CreateSaveSettings(connection, id, payload);
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }
}
