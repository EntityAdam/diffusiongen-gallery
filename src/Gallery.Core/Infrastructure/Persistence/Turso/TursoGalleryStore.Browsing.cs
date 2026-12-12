using System.Data.Common;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

internal sealed partial class TursoGalleryStore
{
    public Task<GalleryCatalog?> ReadInitialPageAsync(int pageSize, InitialPageMode mode, byte[] key, CancellationToken cancellationToken) =>
        ExecuteAsync<GalleryCatalog?>(key,
            dbConnection => ReadInitialPageAsync(dbConnection, pageSize, mode, cancellationToken),
            cancellationToken: cancellationToken);

    private static async Task<GalleryCatalog?> ReadInitialPageAsync(DbConnection dbConnection, int pageSize,
        InitialPageMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var dbTransaction = dbConnection.BeginTransaction();
        var revision = await ReadRevisionAsync(dbConnection);
        var catalogRecordCount = await CountInitialPageRecordsAsync(dbConnection, dbTransaction);
        var catalogFitsOnOnePage = catalogRecordCount <= pageSize;
        var imageRecords = await ReadInitialPageRecordsAsync(dbConnection, dbTransaction, pageSize, mode, catalogFitsOnOnePage, cancellationToken);
        dbTransaction.Commit();
        // This is an indexed query, not a hit in the legacy encrypted first-page cache.
        return new GalleryCatalog(imageRecords, revision, catalogRecordCount, catalogFitsOnOnePage, true, false);
    }

    private static async Task<int> CountInitialPageRecordsAsync(DbConnection dbConnection, DbTransaction dbTransaction) =>
        Convert.ToInt32(await ScalarAsync(dbConnection, "SELECT COUNT(*) FROM media", dbTransaction));

    private static Task<List<ImageRecord>> ReadInitialPageRecordsAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        int pageSize, InitialPageMode mode, bool catalogFitsOnOnePage, CancellationToken cancellationToken) =>
        ReadRecordsAsync(dbConnection,
            (catalogFitsOnOnePage ? "" : "WHERE m.is_marked_for_deletion=$marked ") +
            "ORDER BY m.imported_ticks DESC,m.rowid LIMIT $limit",
            cancellationToken, dbTransaction, catalogFitsOnOnePage
                ? [("$limit", pageSize)]
                : [("$marked", mode == InitialPageMode.Marked ? 1L : 0L), ("$limit", pageSize)]);

    public Task<GalleryCatalog> ReadCatalogSnapshotAsync(byte[] key, CancellationToken cancellationToken) => ExecuteAsync(key, async dbConnection =>
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        var revision = await ReadRevisionAsync(dbConnection);
        var imageRecords = await ReadRecordsAsync(dbConnection, "ORDER BY m.rowid", cancellationToken, dbTransaction);
        dbTransaction.Commit();
        return new GalleryCatalog(imageRecords, revision, imageRecords.Count, true, true, false);
    }, cancellationToken: cancellationToken);

    public Task<List<ImageRecord>> ReadBrowseRecordsAsync(IEnumerable<string> imageRecordIds, byte[] key, CancellationToken cancellationToken)
    {
        var distinctRecordIds = imageRecordIds.Distinct(StringComparer.Ordinal).ToArray();
        return ExecuteAsync(key, dbConnection => ReadBrowseRecordsAsync(dbConnection, distinctRecordIds, cancellationToken),
            cancellationToken: cancellationToken);
    }

    public Task<long> RefreshGenerationMetadataAsync(GalleryCatalog galleryCatalog, IReadOnlyList<ImageRecord> refreshedRecords,
        byte[] key, CancellationToken cancellationToken) =>
        ExecuteAsync<long>(key,
            dbConnection => RefreshGenerationMetadataAsync(dbConnection, galleryCatalog, refreshedRecords, cancellationToken),
            cancellationToken: cancellationToken);

    private static async Task<List<ImageRecord>> ReadBrowseRecordsAsync(DbConnection dbConnection,
        IReadOnlyList<string> requestedImageRecordIds, CancellationToken cancellationToken)
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        var imageRecords = await ReadBrowseRecordsAsync(dbConnection, dbTransaction, requestedImageRecordIds, cancellationToken);
        dbTransaction.Commit();
        return imageRecords;
    }

    private static async Task<List<ImageRecord>> ReadBrowseRecordsAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        IReadOnlyList<string> requestedImageRecordIds, CancellationToken cancellationToken)
    {
        var recordsById = new Dictionary<string, ImageRecord>(StringComparer.Ordinal);
        for (var offset = 0; offset < requestedImageRecordIds.Count; offset += CollectionMembershipBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var imageRecordIdsInBatch = requestedImageRecordIds.Skip(offset).Take(CollectionMembershipBatchSize).ToArray();
            var parameters = imageRecordIdsInBatch.Select((id, index) => ("$id" + index, (object?)id)).ToArray();
            var parameterNames = string.Join(',', imageRecordIdsInBatch.Select((_, index) => "$id" + index));
            var imageRecords = await ReadRecordsAsync(dbConnection, $"WHERE m.id IN ({parameterNames})",
                cancellationToken, dbTransaction, parameters);
            foreach (var imageRecord in imageRecords) recordsById.Add(imageRecord.Id, imageRecord);
        }

        return requestedImageRecordIds.Where(recordsById.ContainsKey).Select(id => recordsById[id]).ToList();
    }

    private static async Task<long> RefreshGenerationMetadataAsync(DbConnection dbConnection, GalleryCatalog galleryCatalog,
        IReadOnlyList<ImageRecord> refreshedRecords, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var dbTransaction = dbConnection.BeginTransaction();
        var currentRevision = await ReadRevisionAsync(dbConnection, dbTransaction);
        if (currentRevision != galleryCatalog.Revision)
            throw new CatalogRevisionConflictException(galleryCatalog.Revision, currentRevision);
        await WriteRefreshedRecordsAsync(dbConnection, dbTransaction, refreshedRecords, cancellationToken);
        var revision = await ReadRevisionAsync(dbConnection, dbTransaction);
        cancellationToken.ThrowIfCancellationRequested();
        dbTransaction.Commit();
        return revision;
    }

    private static async Task WriteRefreshedRecordsAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        IReadOnlyList<ImageRecord> refreshedRecords, CancellationToken cancellationToken)
    {
        foreach (var imageRecord in refreshedRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WriteRecordAsync(dbConnection, dbTransaction, imageRecord, RecordWriteMode.Update);
        }
    }
}
