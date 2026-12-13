using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;
using Gallery.Core.Models;
using Microsoft.Data.Sqlite;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;

internal sealed partial class GalleryStore
{
    private const string BrowseIndexId = "browse-first-page";
    private const string BrowseIndexPurpose = "browse-first-page:v1";
    private const int BrowseIndexVersion = 1;
    internal const int BrowseIndexCapacity = 1024;
    private const int BrowseQueryBatchSize = 900;

    internal sealed record BrowseIndex(int Version, long Revision, int TotalRecords,
        [property: System.Text.Json.Serialization.JsonPropertyName("All")] ImmutableArray<string> ImageRecordIds,
        [property: System.Text.Json.Serialization.JsonPropertyName("Active")] ImmutableArray<string> ActiveImageRecordIds,
        [property: System.Text.Json.Serialization.JsonPropertyName("Marked")] ImmutableArray<string> MarkedImageRecordIds);

    private sealed record BrowsePageSelection(BrowseIndex BrowseIndex, long Revision, string[] Ids);
    private sealed record BrowseRecordBatchScan(
        Dictionary<string, ImageRecord> RecordsById, long EncryptedRecordBytes);

    private sealed class BrowseIndexRevisionConflictException(long expectedRevision, long actualRevision)
        : InvalidOperationException($"Browse index revision changed from {expectedRevision} to {actualRevision} before it could be saved.");

    public async Task<GalleryCatalog?> ReadInitialPageAsync(int pageSize, InitialPageMode mode, byte[] key, CancellationToken cancellationToken)
    {
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction(deferred: true);
        var browsePageSelection = await SelectUsableBrowsePageAsync(sqliteConnection, sqliteTransaction, pageSize, mode, key, cancellationToken);
        if (browsePageSelection is null) return null;
        using var activity = VaultOpenTelemetry.ActivitySource.StartActivity("gallery.first_page");
        var imageRecords = await TryReadSelectedBrowsePageAsync(sqliteConnection, sqliteTransaction, browsePageSelection, key, cancellationToken, activity);
        if (imageRecords is null) return null;
        sqliteTransaction.Commit();
        RecordInitialPageMetrics(activity, browsePageSelection.BrowseIndex.TotalRecords, imageRecords.Count);
        return new(imageRecords, browsePageSelection.Revision, browsePageSelection.BrowseIndex.TotalRecords,
            browsePageSelection.BrowseIndex.TotalRecords == browsePageSelection.BrowseIndex.ImageRecordIds.Length, true, true);
    }

    private static async Task<BrowsePageSelection?> SelectUsableBrowsePageAsync(SqliteConnection sqliteConnection,
        SqliteTransaction sqliteTransaction, int pageSize, InitialPageMode mode, byte[] key, CancellationToken cancellationToken)
    {
        var revision = await ReadBrowseRevisionAsync(sqliteConnection, sqliteTransaction, cancellationToken);
        var cachedBrowseIndex = await ReadBrowseIndexAsync(sqliteConnection, sqliteTransaction, key, cancellationToken);
        if (!IsUsableBrowseIndex(cachedBrowseIndex, revision)) return null;

        var validBrowseIndex = cachedBrowseIndex!;
        var ids = SelectInitialPageIds(validBrowseIndex, pageSize, mode);
        EnsureInitialPageIdsAreUnique(ids);
        return new BrowsePageSelection(validBrowseIndex, revision, ids);
    }

    private static void EnsureInitialPageIdsAreUnique(IReadOnlyCollection<string> ids)
    {
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            throw new InvalidOperationException("Invalid encrypted browse index.");
    }

    private static async Task<List<ImageRecord>?> TryReadSelectedBrowsePageAsync(SqliteConnection sqliteConnection,
        SqliteTransaction sqliteTransaction, BrowsePageSelection browsePageSelection, byte[] key, CancellationToken cancellationToken,
        Activity? activity)
    {
        var imageRecords = await ReadBrowseRecordsAsync(sqliteConnection, sqliteTransaction, browsePageSelection.Ids, key, cancellationToken, activity);
        // An authenticated but inconsistent index must never serve a stale/deleted record.
        return imageRecords.Count == browsePageSelection.Ids.Length ? imageRecords : null;
    }

    private static void RecordInitialPageMetrics(Activity? activity, int catalogCount, int recordCount)
    {
        activity?.SetTag("gallery.first_page.record_count", recordCount);
        activity?.SetTag("gallery.first_page.catalog_count", catalogCount);
    }

    public async Task<GalleryCatalog> ReadCatalogSnapshotAsync(byte[] key, CancellationToken cancellationToken)
    {
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction(deferred: true);
        var revision = await ReadBrowseRevisionAsync(sqliteConnection, sqliteTransaction, cancellationToken);
        var imageRecords = await ReadImageRecordsAsync(sqliteConnection, key,
            Activity.Current is { OperationName: GalleryLoadOperationName, IsAllDataRequested: true } activity ? activity : null, cancellationToken, sqliteTransaction);
        sqliteTransaction.Commit();
        var current = true;
        try
        {
            await SaveBrowseIndexAsync(imageRecords, revision, key, cancellationToken);
        }
        catch (BrowseIndexRevisionConflictException)
        {
            current = false;
        }
        return new(imageRecords, revision, imageRecords.Count, true, current, false);
    }

    public async Task<List<ImageRecord>> ReadBrowseRecordsAsync(IEnumerable<string> ids, byte[] key, CancellationToken cancellationToken)
    {
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction(deferred: true);
        var distinctIds = SelectDistinctBrowseRecordIds(ids);
        var imageRecords = await ReadBrowseRecordsAsync(sqliteConnection, sqliteTransaction, distinctIds, key, cancellationToken, null);
        sqliteTransaction.Commit();
        return imageRecords;
    }

    private static string[] SelectDistinctBrowseRecordIds(IEnumerable<string> ids) =>
        ids.Distinct(StringComparer.Ordinal).ToArray();

    private static async Task<List<ImageRecord>> ReadBrowseRecordsAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        IReadOnlyList<string> ids, byte[] key, CancellationToken cancellationToken, Activity? activity)
    {
        if (ids.Count == 0) return [];
        var browseRecordBatchScan = await ScanBrowseRecordBatchesAsync(sqliteConnection, sqliteTransaction, ids, key, cancellationToken);
        var imageRecords = SelectBrowseRecordsInRequestedOrder(ids, browseRecordBatchScan.RecordsById);
        activity?.SetTag("gallery.first_page.record_bytes", browseRecordBatchScan.EncryptedRecordBytes);
        return imageRecords;
    }

    private static async Task<BrowseRecordBatchScan> ScanBrowseRecordBatchesAsync(SqliteConnection sqliteConnection,
        SqliteTransaction sqliteTransaction, IReadOnlyList<string> ids, byte[] key, CancellationToken cancellationToken)
    {
        var imageRecordsById = new Dictionary<string, ImageRecord>(StringComparer.Ordinal);
        long bytes = 0;
        for (var batchStart = 0; batchStart < ids.Count; batchStart += BrowseQueryBatchSize)
        {
            var batchCount = Math.Min(BrowseQueryBatchSize, ids.Count - batchStart);
            using var sqliteCommand = CreateBrowseRecordsCommand(sqliteConnection, sqliteTransaction, ids, batchStart, batchCount);
            using var cancellationTokenRegistration = cancellationToken.Register(sqliteCommand.Cancel);
            await using var sqliteDataReader = await sqliteCommand.ExecuteReaderAsync(cancellationToken);
            while (await sqliteDataReader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = MapImageRecord(sqliteDataReader);
                bytes += row.Record.Length;
                imageRecordsById.Add(row.Id, DecodeRecord(row.Id, row.Record, key));
            }
        }
        return new BrowseRecordBatchScan(imageRecordsById, bytes);
    }

    private static SqliteCommand CreateBrowseRecordsCommand(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        IReadOnlyList<string> ids, int batchStart, int batchCount)
    {
        var parameterNames = new string[batchCount];
        var sqliteCommand = sqliteConnection.CreateCommand();
        sqliteCommand.Transaction = sqliteTransaction;
        for (var i = 0; i < batchCount; i++)
        {
            var parameterName = "$id" + i;
            parameterNames[i] = parameterName;
            var id = ids[batchStart + i];
            sqliteCommand.Parameters.Add(parameterName, SqliteType.Text, Math.Max(id.Length, 1)).Value = id;
        }
        sqliteCommand.CommandText = "SELECT id, record FROM images WHERE id IN (" + string.Join(',', parameterNames) + ")";
        return sqliteCommand;
    }

    private static List<ImageRecord> SelectBrowseRecordsInRequestedOrder(IReadOnlyList<string> ids,
        IReadOnlyDictionary<string, ImageRecord> imageRecordsById)
    {
        var imageRecords = new List<ImageRecord>(ids.Count);
        foreach (var id in ids)
            if (imageRecordsById.TryGetValue(id, out var imageRecord))
                imageRecords.Add(imageRecord);
        return imageRecords;
    }

    private static bool IsUsableBrowseIndex(BrowseIndex? browseIndex, long revision) =>
        browseIndex is not null && browseIndex.Version == BrowseIndexVersion && browseIndex.Revision == revision && browseIndex.TotalRecords >= 0
        && !browseIndex.ImageRecordIds.IsDefault && !browseIndex.ActiveImageRecordIds.IsDefault && !browseIndex.MarkedImageRecordIds.IsDefault
        && browseIndex.ImageRecordIds.Length <= BrowseIndexCapacity && browseIndex.ActiveImageRecordIds.Length <= BrowseIndexCapacity && browseIndex.MarkedImageRecordIds.Length <= BrowseIndexCapacity;

    private static string[] SelectInitialPageIds(BrowseIndex browseIndex, int pageSize, InitialPageMode mode)
    {
        if (browseIndex.TotalRecords == browseIndex.ImageRecordIds.Length) return browseIndex.ImageRecordIds.ToArray();
        return (mode == InitialPageMode.Marked ? browseIndex.MarkedImageRecordIds : browseIndex.ActiveImageRecordIds).Take(pageSize).ToArray();
    }

    public async Task<long> RefreshGenerationMetadataAsync(GalleryCatalog galleryCatalog,
        IReadOnlyList<ImageRecord> refreshedImageRecords, byte[] key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        var currentRevision = await ReadBrowseRevisionAsync(sqliteConnection, sqliteTransaction, cancellationToken);
        if (currentRevision != galleryCatalog.Revision)
            throw new CatalogRevisionConflictException(galleryCatalog.Revision, currentRevision);
        await WriteRefreshedRecordsAsync(sqliteConnection, sqliteTransaction, refreshedImageRecords, key, cancellationToken);
        var revision = await ReadBrowseRevisionAsync(sqliteConnection, sqliteTransaction, cancellationToken);
        await WriteBrowseIndexAsync(sqliteConnection, sqliteTransaction, galleryCatalog.ImageRecords, revision, key, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        sqliteTransaction.Commit();
        return revision;
    }

    private async Task SaveBrowseIndexAsync(List<ImageRecord> imageRecords, long revision, byte[] key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        var currentRevision = await ReadBrowseRevisionAsync(sqliteConnection, sqliteTransaction, cancellationToken);
        if (currentRevision != revision)
            throw new BrowseIndexRevisionConflictException(revision, currentRevision);
        await WriteBrowseIndexAsync(sqliteConnection, sqliteTransaction, imageRecords, revision, key, cancellationToken);
        sqliteTransaction.Commit();
    }

    private static async Task WriteRefreshedRecordsAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        IReadOnlyList<ImageRecord> refreshedImageRecords, byte[] key, CancellationToken cancellationToken)
    {
        foreach (var imageRecord in refreshedImageRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WriteUpdatedRecordAsync(sqliteConnection, sqliteTransaction, imageRecord, key, cancellationToken);
        }
    }

    private static async Task WriteBrowseIndexAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        List<ImageRecord> imageRecords, long revision, byte[] key, CancellationToken cancellationToken)
    {
        // LINQ's stable ordering preserves the existing newest-first tie order of the catalog scan.
        var index = BuildBrowseIndex(imageRecords, revision);
        var existing = await ReadBrowseIndexAsync(sqliteConnection, sqliteTransaction, key, cancellationToken);
        if (BrowseIndexesMatch(existing, index, revision))
            return;
        using var command = GalleryStoreCommandFactory.CreateSaveSettings(sqliteConnection,
            BrowseIndexId, EncodeSetting(index, BrowseIndexPurpose, key));
        command.Transaction = sqliteTransaction;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static BrowseIndex BuildBrowseIndex(List<ImageRecord> imageRecords, long revision)
    {
        var orderedImageRecords = imageRecords.OrderByDescending(record => record.ImportedAt);
        return new BrowseIndex(BrowseIndexVersion, revision, orderedImageRecords.Count(),
            orderedImageRecords.Take(BrowseIndexCapacity).Select(record => record.Id).ToImmutableArray(),
            orderedImageRecords.Where(record => !record.IsMarkedForDeletion).Take(BrowseIndexCapacity).Select(record => record.Id).ToImmutableArray(),
            orderedImageRecords.Where(record => record.IsMarkedForDeletion).Take(BrowseIndexCapacity).Select(record => record.Id).ToImmutableArray());
    }

    private static bool BrowseIndexesMatch(BrowseIndex? existing, BrowseIndex index, long revision) =>
        existing is not null && existing.Version == index.Version && existing.Revision == revision
        && existing.TotalRecords == index.TotalRecords && !existing.ImageRecordIds.IsDefault && !existing.ActiveImageRecordIds.IsDefault
        && !existing.MarkedImageRecordIds.IsDefault && existing.ImageRecordIds.SequenceEqual(index.ImageRecordIds)
        && existing.ActiveImageRecordIds.SequenceEqual(index.ActiveImageRecordIds) && existing.MarkedImageRecordIds.SequenceEqual(index.MarkedImageRecordIds);

    private static async Task<BrowseIndex?> ReadBrowseIndexAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        byte[] key, CancellationToken cancellationToken)
    {
        using var command = GalleryStoreCommandFactory.CreateReadSettings(sqliteConnection, BrowseIndexId);
        command.Transaction = sqliteTransaction;
        var encrypted = (byte[]?)await command.ExecuteScalarAsync(cancellationToken);
        if (encrypted is null) return null;
        try { return DecodeSetting<BrowseIndex>(encrypted, BrowseIndexPurpose, key); }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            Activity.Current?.AddEvent(new ActivityEvent("gallery.browse_index.cache_unreadable",
                tags: new ActivityTagsCollection { { "exception.type", exception.GetType().FullName ?? exception.GetType().Name } }));
            return null;
        }
    }

    private static async Task<long> ReadBrowseRevisionAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction, CancellationToken cancellationToken)
    {
        using var command = GalleryStoreCommandFactory.CreateReadStorageRevision(sqliteConnection);
        command.Transaction = sqliteTransaction;
        return await ReadRequiredStorageRevisionAsync(command, cancellationToken);
    }

    // Rating, notes, names, and tags do not change newest-first membership. Preserve a valid index
    // atomically for those edits; ranking/deletion changes and other write paths invalidate via the revision trigger.
    private static async Task PreserveBrowseIndexAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        ImageRecord storedImageRecord, ImageRecord updated, byte[] key, CancellationToken cancellationToken)
    {
        if (AffectsBrowseIndex(storedImageRecord, updated)) return;
        var revision = await ReadBrowseRevisionAsync(sqliteConnection, sqliteTransaction, cancellationToken);
        var cachedBrowseIndex = await ReadBrowseIndexAsync(sqliteConnection, sqliteTransaction, key, cancellationToken);
        if (!CanAdvanceBrowseIndex(cachedBrowseIndex, revision)) return;
        var validBrowseIndex = cachedBrowseIndex!;
        using var command = GalleryStoreCommandFactory.CreateSaveSettings(sqliteConnection,
            BrowseIndexId, EncodeSetting(validBrowseIndex with { Revision = revision }, BrowseIndexPurpose, key));
        command.Transaction = sqliteTransaction;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool AffectsBrowseIndex(ImageRecord storedImageRecord, ImageRecord updated) =>
        storedImageRecord.ImportedAt != updated.ImportedAt || storedImageRecord.IsMarkedForDeletion != updated.IsMarkedForDeletion;

    private static bool CanAdvanceBrowseIndex(BrowseIndex? browseIndex, long revision) =>
        browseIndex is not null && browseIndex.Revision == revision - 1 && browseIndex.Version == BrowseIndexVersion;
}
