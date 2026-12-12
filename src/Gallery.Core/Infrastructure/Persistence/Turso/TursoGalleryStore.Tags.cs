using System.Data.Common;
using Gallery.Core.Features.Tags;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

internal sealed partial class TursoGalleryStore
{
    public Task CommitTagCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, TagCatalog tagCatalog,
        IReadOnlyList<SavedView>? views, byte[] key) =>
        ExecuteAsync(key, dbConnection => CommitTagCatalogAsync(dbConnection, imageRecords, tagCatalog, views));

    private static async Task CommitTagCatalogAsync(DbConnection dbConnection, IReadOnlyList<ImageRecord> imageRecords,
        TagCatalog tagCatalog, IReadOnlyList<SavedView>? views)
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        await UpdateTagRecordsAsync(dbConnection, dbTransaction, imageRecords);
        await UpsertSettingAsync(dbConnection, dbTransaction, TagCatalog.SettingId, tagCatalog);
        if (views is not null)
            await UpsertSettingAsync(dbConnection, dbTransaction, SavedViewsSettingId, views);
        dbTransaction.Commit();
    }

    private static async Task UpdateTagRecordsAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        IReadOnlyList<ImageRecord> imageRecords)
    {
        var existingImageRecords = await ReadBrowseRecordsAsync(dbConnection, dbTransaction,
            imageRecords.Select(imageRecord => imageRecord.Id).Distinct(StringComparer.Ordinal).ToArray(), CancellationToken.None);
        var existingImageRecordsById = existingImageRecords.ToDictionary(record => record.Id, StringComparer.Ordinal);
        foreach (var record in imageRecords)
        {
            await WriteMediaRowAsync(dbConnection, dbTransaction, record, RecordWriteMode.Update);
            await UpsertMediaMetadataAsync(dbConnection, dbTransaction, record);
            if (!existingImageRecordsById.TryGetValue(record.Id, out var existing)
                || !existing.Collections.SequenceEqual(record.Collections))
                await ReplaceCollectionsAsync(dbConnection, dbTransaction, record);
            if (existing is null || existing.Generation != record.Generation)
                await ReplaceGenerationAsync(dbConnection, dbTransaction, record);
            existingImageRecordsById[record.Id] = record;
        }
    }
}
