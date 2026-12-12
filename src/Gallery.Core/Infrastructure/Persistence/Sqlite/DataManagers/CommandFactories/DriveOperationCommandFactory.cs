using System.Data.Common;
using System.Data;
using Gallery.Core.Features.Storage.DriveOperations;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;

internal static class DriveOperationCommandFactory
{
    public static DbCommand CreateEnqueueOrReset(DbConnection dbConnection, DbTransaction dbTransaction, NewDriveOperation newDriveOperation)
    {
        var dbCommand = Create(dbConnection, dbTransaction, """
            INSERT INTO drive_operations (kind, target, image_id, payload, state, attempts, not_before, error)
            VALUES ($kind, $target, $imageId, $payload, 'pending', 0, 0, NULL)
            ON CONFLICT(kind, target) DO UPDATE SET image_id = excluded.image_id, payload = excluded.payload,
                state = 'pending', attempts = 0, not_before = 0, error = NULL, revision = drive_operations.revision + 1
            """);
        AddTextParameter(dbCommand, "$kind", newDriveOperation.Kind);
        dbCommand.AddParameter("$target", DbType.Binary).Value = newDriveOperation.Target.ToArray();
        AddTextParameter(dbCommand, "$imageId", newDriveOperation.ImageId);
        dbCommand.AddParameter("$payload", DbType.Binary).Value = newDriveOperation.Payload.ToArray();
        return dbCommand;
    }

    public static DbCommand CreateReadDue(DbConnection dbConnection, int limit, long now)
    {
        var dbCommand = Create(dbConnection, null, """
            SELECT sequence, kind, target, image_id, payload, attempts, revision FROM drive_operations
            WHERE state = 'pending' AND not_before <= $now ORDER BY sequence LIMIT $limit
            """);
        dbCommand.AddParameter("$now", DbType.Int64).Value = now;
        dbCommand.AddParameter("$limit", DbType.Int32).Value = limit;
        return dbCommand;
    }

    public static DbCommand CreateReadOutstandingDeletes(DbConnection dbConnection)
    {
        var dbCommand = Create(dbConnection, null, """
            SELECT sequence, kind, target, image_id, payload, attempts, revision FROM drive_operations
            WHERE kind = $kind ORDER BY sequence
            """);
        dbCommand.AddParameter("$kind", DbType.String, DriveOperationKind.DeleteFile.Length).Value = DriveOperationKind.DeleteFile;
        return dbCommand;
    }

    public static DbCommand CreateFind(DbConnection dbConnection, string kind, byte[] target)
    {
        var dbCommand = Create(dbConnection, null, """
            SELECT sequence, kind, target, image_id, payload, attempts, revision FROM drive_operations
            WHERE kind = $kind AND target = $target AND state = 'pending'
            """);
        AddTextParameter(dbCommand, "$kind", kind);
        dbCommand.AddParameter("$target", DbType.Binary).Value = target;
        return dbCommand;
    }

    public static DbCommand CreateFindUnfinished(DbConnection dbConnection, string kind, byte[] target)
    {
        var dbCommand = Create(dbConnection, null, """
            SELECT sequence, kind, target, image_id, payload, attempts, revision FROM drive_operations
            WHERE kind = $kind AND target = $target AND state IN ('pending', 'failed')
            """);
        AddTextParameter(dbCommand, "$kind", kind);
        dbCommand.AddParameter("$target", DbType.Binary).Value = target;
        return dbCommand;
    }

    public static DbCommand CreateDelete(DbConnection dbConnection, DbTransaction? dbTransaction, long sequence)
    {
        var dbCommand = Create(dbConnection, dbTransaction, "DELETE FROM drive_operations WHERE sequence = $sequence");
        dbCommand.AddParameter("$sequence", DbType.Int64).Value = sequence;
        return dbCommand;
    }

    public static DbCommand CreateDeletePlayed(DbConnection dbConnection, DbTransaction dbTransaction, DriveOperationResult driveOperationResult)
    {
        var dbCommand = Create(dbConnection, dbTransaction,
            "DELETE FROM drive_operations WHERE sequence = $sequence AND revision = $revision");
        dbCommand.AddParameter("$sequence", DbType.Int64).Value = driveOperationResult.Sequence;
        dbCommand.AddParameter("$revision", DbType.Int64).Value = driveOperationResult.Revision;
        return dbCommand;
    }

    public static DbCommand CreateUpdateOutcome(DbConnection dbConnection, DbTransaction dbTransaction, DriveOperationResult driveOperationResult)
    {
        var dbCommand = Create(dbConnection, dbTransaction, """
            UPDATE drive_operations SET state = $state, attempts = $attempts, not_before = $notBefore, error = $error
            WHERE sequence = $sequence AND revision = $revision
            """);
        var state = driveOperationResult.Outcome == DriveOperationOutcome.Failed ? "failed" : "pending";
        AddTextParameter(dbCommand, "$state", state);
        dbCommand.AddParameter("$attempts", DbType.Int32).Value = driveOperationResult.Attempts;
        dbCommand.AddParameter("$notBefore", DbType.Int64).Value = driveOperationResult.NotBefore;
        AddTextParameter(dbCommand, "$error", driveOperationResult.Error);
        dbCommand.AddParameter("$sequence", DbType.Int64).Value = driveOperationResult.Sequence;
        dbCommand.AddParameter("$revision", DbType.Int64).Value = driveOperationResult.Revision;
        return dbCommand;
    }

    // NextDue covers every pending operation, including ones already due, so the player never idles with work left.
    public static DbCommand CreateCounts(DbConnection dbConnection) =>
        Create(dbConnection, null, """
            SELECT
                (SELECT COUNT(*) FROM drive_operations WHERE state = 'pending'),
                (SELECT COUNT(*) FROM drive_operations WHERE state = 'failed'),
                (SELECT MIN(not_before) FROM drive_operations WHERE state = 'pending')
            """);

    public static DbCommand CreateCountKind(DbConnection dbConnection, string kind)
    {
        var dbCommand = Create(dbConnection, null, "SELECT COUNT(*) FROM drive_operations WHERE kind = $kind");
        AddTextParameter(dbCommand, "$kind", kind);
        return dbCommand;
    }

    public static DbCommand CreateCancelUnfinished(DbConnection dbConnection) =>
        Create(dbConnection, null, "DELETE FROM drive_operations WHERE state IN ('pending', 'failed')");

    public static DbCommand CreateRetryFailed(DbConnection dbConnection) =>
        Create(dbConnection, null, "UPDATE drive_operations SET state = 'pending', attempts = 0, not_before = 0, error = NULL WHERE state = 'failed'");

    public static DbCommand CreateClear(DbConnection dbConnection) =>
        Create(dbConnection, null, "DELETE FROM drive_operations; DELETE FROM media_index;");

    public static DbCommand CreateClearIndex(DbConnection dbConnection, DbTransaction dbTransaction) =>
        Create(dbConnection, dbTransaction, """
            DELETE FROM media_index;
            UPDATE storage_overview_state SET revision = revision + 1 WHERE id = 1;
            """);

    public static DbCommand CreateDeleteDirectoryIndex(DbConnection dbConnection, DbTransaction dbTransaction, byte[] directory)
    {
        var dbCommand = Create(dbConnection, dbTransaction, "DELETE FROM media_index WHERE directory = $directory");
        dbCommand.AddParameter("$directory", DbType.Binary).Value = directory;
        return dbCommand;
    }

    public static DbCommand CreateUpsertIndexedFile(DbConnection dbConnection, DbTransaction dbTransaction,
        byte[] directory, IndexedFile indexedFile)
    {
        var dbCommand = Create(dbConnection, dbTransaction, """
            INSERT INTO media_index (target, directory, length) VALUES ($target, $directory, $length)
            ON CONFLICT(target) DO UPDATE SET directory = excluded.directory, length = excluded.length
            """);
        dbCommand.AddParameter("$target", DbType.Binary).Value = indexedFile.Target.ToArray();
        dbCommand.AddParameter("$directory", DbType.Binary).Value = directory;
        dbCommand.AddParameter("$length", DbType.Int64).Value = indexedFile.Length;
        return dbCommand;
    }

    public static DbCommand CreateDeleteIndexedFile(DbConnection dbConnection, byte[] target)
    {
        var dbCommand = Create(dbConnection, null, "DELETE FROM media_index WHERE target = $target");
        dbCommand.AddParameter("$target", DbType.Binary).Value = target;
        return dbCommand;
    }

    public static DbCommand CreateReadIndex(DbConnection dbConnection) =>
        Create(dbConnection, null, "SELECT target, length FROM media_index");

    private static DbCommand Create(DbConnection dbConnection, DbTransaction? dbTransaction, string sql)
    {
        var dbCommand = dbConnection.CreateCommand();
        dbCommand.Transaction = dbTransaction;
        dbCommand.CommandText = sql;
        return dbCommand;
    }

    private static void AddTextParameter(DbCommand dbCommand, string name, string? value) =>
        dbCommand.AddParameter(name, DbType.String, Math.Max(value?.Length ?? 0, 1)).Value = (object?)value ?? DBNull.Value;
}
