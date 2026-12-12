using System.Data.Common;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

internal sealed partial class TursoGalleryStore
{
    public Task CommitCollectionCatalogAsync(IReadOnlyList<ImageRecord> records, CollectionCatalog catalog,
        IReadOnlyList<SavedView>? views, byte[] key) =>
        ExecuteAsync(key, connection => CommitCollectionCatalogAsync(connection, records, catalog, views));

    public Task CommitCollectionRemovalAsync(CollectionCatalog remainingCatalog, IReadOnlyList<string> removedIds,
        IReadOnlyList<NewDriveOperation> deletions, byte[] key) => ExecuteAsync(key, async connection =>
    {
        using var transaction = connection.BeginTransaction();
        foreach (var id in removedIds)
            await DeleteImageAsync(connection, transaction, id);
        await EnqueueAsync(connection, transaction, deletions);
        await UpsertSettingAsync(connection, transaction, CollectionCatalog.SettingId, remainingCatalog);
        transaction.Commit();
    });

    public Task CommitCollectionImportAsync(CollectionCatalog? catalog, TagCatalog? tagCatalog, CollectionImportReceipt receipt,
        IAsyncEnumerable<ImportCatalogEntry> newMediaCatalogEntries, IAsyncEnumerable<CollectionImportEdit> edits, byte[] key) =>
        ExecuteAsync(key, async connection =>
        {
            using var transaction = connection.BeginTransaction();
            await foreach (var entry in newMediaCatalogEntries)
                await WriteImportEntryAsync(connection, transaction, entry, key);
            await foreach (var edit in edits)
            {
                if (edit.Existing) await WriteRecordAsync(connection, transaction, edit.Record, RecordWriteMode.Update);
                if (edit.Analysis is { } analysis)
                    await UpsertVisionAnalysisAsync(connection, transaction, edit.Record.Id, analysis);
                else if (edit.Existing)
                    await NonQueryAsync(connection, "DELETE FROM vision_analysis WHERE image_id=$id", transaction, ("$id", edit.Record.Id));
            }
            if (catalog is not null) await UpsertSettingAsync(connection, transaction, CollectionCatalog.SettingId, catalog);
            if (tagCatalog is not null) await UpsertSettingAsync(connection, transaction, TagCatalog.SettingId, tagCatalog);
            await UpsertSettingAsync(connection, transaction, CollectionImportReceipt.SettingId, receipt);
            transaction.Commit();
        });

    private static async Task CommitCollectionCatalogAsync(DbConnection connection, IReadOnlyList<ImageRecord> records,
        CollectionCatalog catalog, IReadOnlyList<SavedView>? views)
    {
        using var transaction = connection.BeginTransaction();
        await UpdateCollectionRecordsAsync(connection, transaction, records);
        await UpsertSettingAsync(connection, transaction, CollectionCatalog.SettingId, catalog);
        if (views is not null)
            await UpsertSettingAsync(connection, transaction, SavedViewsSettingId, views);
        transaction.Commit();
    }

    private static async Task UpdateCollectionRecordsAsync(DbConnection connection, DbTransaction transaction,
        IReadOnlyList<ImageRecord> records)
    {
        foreach (var record in records)
            await WriteRecordAsync(connection, transaction, record, RecordWriteMode.Update);
    }
}
