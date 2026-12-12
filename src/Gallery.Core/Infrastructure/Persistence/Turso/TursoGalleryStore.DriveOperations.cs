using System.Data.Common;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

// Queued drive operations and the cached media index. Catalog changes that imply drive work commit together
// with the queued operation, so the catalog and the queue can never disagree after a crash.
internal sealed partial class TursoGalleryStore
{
    public Task EnqueueDriveOperationsAsync(IReadOnlyCollection<NewDriveOperation> newDriveOperations, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        if (newDriveOperations.Count == 0) return;
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await EnqueueAsync(sqliteConnection, sqliteTransaction, newDriveOperations);
        sqliteTransaction.Commit();
    });

    public Task DeleteImageAndEnqueueAsync(string id, NewDriveOperation newDriveOperation, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await DeleteImageAsync(sqliteConnection, sqliteTransaction, id);
        await EnqueueAsync(sqliteConnection, sqliteTransaction, [newDriveOperation]);
        sqliteTransaction.Commit();
    });

    /// <summary>Updates a record, drops a superseded queued operation and enqueues follow-up drive work atomically.</summary>
    public Task UpdateImageAndEnqueueAsync(ImageRecord imageRecord, byte[] key, NewDriveOperation newDriveOperation, long? supersededSequence = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await UpdateImageAsync(sqliteConnection, sqliteTransaction, imageRecord, key);
        if (supersededSequence is long sequence)
            await RemoveSupersededOperationAsync(sqliteConnection, sqliteTransaction, sequence);
        await EnqueueAsync(sqliteConnection, sqliteTransaction, [newDriveOperation]);
        sqliteTransaction.Commit();
    });


    private static async Task ApplyDriveResultsAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        IReadOnlyCollection<DriveOperationResult> driveOperationResults)
    {
        foreach (var driveOperationResult in driveOperationResults)
        {
            using var sqliteCommand = driveOperationResult.Outcome == DriveOperationOutcome.Done
                ? DriveOperationCommandFactory.CreateDeletePlayed(dbConnection, dbTransaction, driveOperationResult)
                : DriveOperationCommandFactory.CreateUpdateOutcome(dbConnection, dbTransaction, driveOperationResult);
            await sqliteCommand.ExecuteNonQueryAsync();
        }
    }

    private static async Task DeleteImageAsync(DbConnection dbConnection, DbTransaction dbTransaction, string id) =>
        RequireOne(await NonQueryAsync(dbConnection, "DELETE FROM media WHERE id=$id", dbTransaction, ("$id", id)), id);

    private static Task UpdateImageAsync(DbConnection dbConnection, DbTransaction dbTransaction, ImageRecord imageRecord, byte[] key) =>
        WriteRecordAsync(dbConnection, dbTransaction, imageRecord, RecordWriteMode.Update);

    private static async Task RemoveSupersededOperationAsync(DbConnection dbConnection, DbTransaction dbTransaction, long sequence)
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateDelete(dbConnection, dbTransaction, sequence);
        await sqliteCommand.ExecuteNonQueryAsync();
    }

    private static async Task EnqueueAsync(DbConnection dbConnection, DbTransaction dbTransaction, IEnumerable<NewDriveOperation> newDriveOperations)
    {
        foreach (var newDriveOperation in newDriveOperations)
        {
            using var sqliteCommand = DriveOperationCommandFactory.CreateEnqueueOrReset(dbConnection, dbTransaction, newDriveOperation);
            await sqliteCommand.ExecuteNonQueryAsync();
        }
    }

    public Task<List<DriveOperation>> ReadDueDriveOperationsAsync(int limit, long now, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateReadDue(sqliteConnection, limit, now);
        return await ReadOperationsAsync(sqliteCommand);
    });

    public Task<List<DriveOperation>> ReadOutstandingDeletesAsync(byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateReadOutstandingDeletes(sqliteConnection);
        return await ReadOperationsAsync(sqliteCommand);
    });

    public Task<DriveOperation?> FindPendingDriveOperationAsync(string kind, byte[] target, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateFind(sqliteConnection, kind, target);
        var driveOperations = await ReadOperationsAsync(sqliteCommand);
        if (driveOperations.Count == 0) return null;
        return driveOperations.Single();
    });

    public Task<DriveOperation?> FindUnfinishedDriveOperationAsync(string kind, byte[] target, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateFindUnfinished(sqliteConnection, kind, target);
        var driveOperations = await ReadOperationsAsync(sqliteCommand);
        if (driveOperations.Count == 0) return null;
        return driveOperations.Single();
    });

    private static async Task<List<DriveOperation>> ReadOperationsAsync(DbCommand dbCommand)
    {
        await using var dbDataReader = await dbCommand.ExecuteReaderAsync();
        var driveOperations = new List<DriveOperation>();
        while (await dbDataReader.ReadAsync())
            driveOperations.Add(new(dbDataReader.GetInt64(0), dbDataReader.GetString(1), dbDataReader.GetFieldValue<byte[]>(2),
                dbDataReader.IsDBNull(3) ? null : dbDataReader.GetString(3), dbDataReader.GetFieldValue<byte[]>(4), dbDataReader.GetInt32(5), dbDataReader.GetInt64(6)));
        return driveOperations;
    }

    public Task RemoveDriveOperationAsync(long sequence, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateDelete(sqliteConnection, null, sequence);
        await sqliteCommand.ExecuteNonQueryAsync();
    });

    /// <summary>Records a played batch in one transaction: finished operations leave the queue, others are rescheduled.</summary>
    public Task CompleteDriveOperationsAsync(IReadOnlyCollection<DriveOperationResult> driveOperationResults, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        if (driveOperationResults.Count == 0) return;
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await ApplyDriveResultsAsync(sqliteConnection, sqliteTransaction, driveOperationResults);
        sqliteTransaction.Commit();
    });

    public Task<DriveQueueCounts> ReadDriveQueueCountsAsync(byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateCounts(sqliteConnection);
        return await ReadQueueCountsAsync(sqliteCommand);
    });

    private static async Task<DriveQueueCounts> ReadQueueCountsAsync(DbCommand dbCommand)
    {
        await using var dbDataReader = await dbCommand.ExecuteReaderAsync();
        if (!await dbDataReader.ReadAsync())
            throw WithResultShapeContext(
                new InvalidOperationException("Expected one drive queue count row, but found 0."),
                DriveQueueCountsCommand, observedRowCount: 0);
        return new(dbDataReader.GetInt32(0), dbDataReader.GetInt32(1), dbDataReader.IsDBNull(2) ? null : dbDataReader.GetInt64(2));
    }

    public Task<int> CountDriveOperationsAsync(string kind, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateCountKind(sqliteConnection, kind);
        return Convert.ToInt32(await sqliteCommand.ExecuteScalarAsync());
    });

    public Task CancelUnfinishedDriveOperationsAsync(byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateCancelUnfinished(sqliteConnection);
        await sqliteCommand.ExecuteNonQueryAsync();
    });

    public Task RetryFailedDriveOperationsAsync(byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateRetryFailed(sqliteConnection);
        await sqliteCommand.ExecuteNonQueryAsync();
    });

    /// <summary>Drops queued work and the index; both describe paths of a gallery location that no longer applies.</summary>
    public Task ClearDriveStateAsync(byte[]? key = null) => ExecuteAsync(key, async connection =>
    {
        using var transaction = connection.BeginTransaction();
        await NonQueryAsync(connection, "DELETE FROM drive_operations", transaction);
        await NonQueryAsync(connection, MediaIndexDeleteSql, transaction);
        transaction.Commit();
    });

    public Task ClearMediaIndexAsync(byte[]? key = null) => ExecuteAsync(key, async connection =>
    {
        using var transaction = connection.BeginTransaction();
        await NonQueryAsync(connection, MediaIndexDeleteSql, transaction);
        await NonQueryAsync(connection, "UPDATE storage_overview_state SET revision=revision+1 WHERE id=1", transaction);
        transaction.Commit();
    });

    /// <summary>Replaces one directory's cached listing and enqueues the work it discovered, atomically.</summary>
    public Task ReplaceDirectoryIndexAsync(byte[] directory, IReadOnlyCollection<IndexedFile> files,
        IReadOnlyCollection<NewDriveOperation> discoveredDriveOperations, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await DeleteDirectoryIndexAsync(sqliteConnection, sqliteTransaction, directory);
        await UpsertIndexedFilesAsync(sqliteConnection, sqliteTransaction, directory, files);
        await EnqueueAsync(sqliteConnection, sqliteTransaction, discoveredDriveOperations);
        sqliteTransaction.Commit();
    });

    public Task IndexFilesAsync(IReadOnlyCollection<(byte[] Directory, IndexedFile File)> files, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        if (files.Count == 0) return;
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await UpsertIndexedFilesAsync(sqliteConnection, sqliteTransaction, files);
        sqliteTransaction.Commit();
    });

    private static async Task DeleteDirectoryIndexAsync(DbConnection dbConnection, DbTransaction dbTransaction, byte[] directory)
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateDeleteDirectoryIndex(dbConnection, dbTransaction, directory);
        await sqliteCommand.ExecuteNonQueryAsync();
    }

    private static async Task UpsertIndexedFilesAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        IReadOnlyCollection<(byte[] Directory, IndexedFile File)> files)
    {
        byte[] directory;
        IndexedFile indexedFile;
        foreach (var indexedEntry in files)
        {
            (directory, indexedFile) = indexedEntry;
            await UpsertIndexedFilesAsync(dbConnection, dbTransaction, directory, [indexedFile]);
        }
    }

    private static async Task UpsertIndexedFilesAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        byte[] directory, IEnumerable<IndexedFile> files)
    {
        foreach (var indexedFile in files)
        {
            using var sqliteCommand = DriveOperationCommandFactory.CreateUpsertIndexedFile(dbConnection, dbTransaction, directory, indexedFile);
            await sqliteCommand.ExecuteNonQueryAsync();
        }
    }

    public Task RemoveIndexedFileAsync(byte[] target, byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateDeleteIndexedFile(sqliteConnection, target);
        await sqliteCommand.ExecuteNonQueryAsync();
    });

    public Task<Dictionary<string, long>> ReadMediaIndexAsync(byte[]? key = null) => ExecuteAsync(key, async sqliteConnection =>
    {
        using var sqliteCommand = DriveOperationCommandFactory.CreateReadIndex(sqliteConnection);
        return await ReadIndexedLengthsAsync(sqliteCommand);
    });

    private static async Task<Dictionary<string, long>> ReadIndexedLengthsAsync(DbCommand dbCommand)
    {
        await using var dbDataReader = await dbCommand.ExecuteReaderAsync();
        var lengthsByTarget = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await dbDataReader.ReadAsync())
            lengthsByTarget[Convert.ToHexString(dbDataReader.GetFieldValue<byte[]>(0))] = dbDataReader.GetInt64(1);
        return lengthsByTarget;
    }


}
