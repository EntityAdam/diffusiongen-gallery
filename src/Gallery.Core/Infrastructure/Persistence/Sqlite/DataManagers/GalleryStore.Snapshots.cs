using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;

internal sealed partial class GalleryStore
{
    public Task PrepareForPublicationAsync(byte[]? key = null) => Task.CompletedTask;

    public Task<string> ComputeSnapshotFingerprintAsync(string snapshotPath, string excludedSettingId, byte[]? key = null) =>
        ComputeContentFingerprintAsync(snapshotPath, excludedSettingId);

    public async Task CreateSnapshotAsync(string destinationPath, byte[]? key = null)
    {
        await using var source = await OpenAsync();
        await using var destination = await OpenConnectionAsync(destinationPath, SqliteOpenMode.ReadWriteCreate);
        source.BackupDatabase(destination);
    }

    // Hashes the schema and every row of a snapshot in a deterministic order. The file bytes cannot be
    // used directly because writing backup status into the settings table changes the database on every run.
    public static async Task<string> ComputeContentFingerprintAsync(string snapshotPath, string excludedSettingId)
    {
        await using var sqliteConnection = await OpenSnapshotAsync(snapshotPath);
        using var incrementalHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var tableNames = await AppendSchemaFingerprintAsync(sqliteConnection, incrementalHash);
        await AppendTableFingerprintsAsync(sqliteConnection, incrementalHash, tableNames, excludedSettingId);
        return CompleteFingerprint(incrementalHash);
    }

    private static string CompleteFingerprint(IncrementalHash incrementalHash) =>
        Convert.ToHexString(incrementalHash.GetHashAndReset()).ToLowerInvariant();

    private static Task<SqliteConnection> OpenSnapshotAsync(string snapshotPath) =>
        OpenConnectionAsync(snapshotPath, SqliteOpenMode.ReadOnly);

    private static async Task<List<string>> AppendSchemaFingerprintAsync(SqliteConnection sqliteConnection, IncrementalHash incrementalHash)
    {
        var tableNames = new List<string>();
        using var sqliteCommand = GalleryStoreCommandFactory.CreateReadFingerprintSchema(sqliteConnection);
        await using var sqliteDataReader = await sqliteCommand.ExecuteReaderAsync();
        while (await sqliteDataReader.ReadAsync())
        {
            AppendFingerprintValue(incrementalHash, sqliteDataReader.GetString(0));
            AppendFingerprintValue(incrementalHash, sqliteDataReader.GetString(1));
            AppendFingerprintValue(incrementalHash, sqliteDataReader.GetString(2));
            if (sqliteDataReader.GetString(0) == "table") tableNames.Add(sqliteDataReader.GetString(1));
        }
        return tableNames;
    }

    private static async Task AppendTableFingerprintsAsync(SqliteConnection sqliteConnection, IncrementalHash incrementalHash,
        IEnumerable<string> tableNames, string excludedSettingId)
    {
        foreach (var tableName in tableNames)
            await AppendTableFingerprintAsync(sqliteConnection, incrementalHash, tableName, excludedSettingId);
    }

    private static async Task AppendTableFingerprintAsync(SqliteConnection sqliteConnection, IncrementalHash incrementalHash,
        string tableName, string excludedSettingId)
    {
        using var sqliteCommand = GalleryStoreCommandFactory.CreateReadFingerprintRows(sqliteConnection, tableName, excludedSettingId);
        AppendFingerprintValue(incrementalHash, "table:" + tableName);
        await using var sqliteDataReader = await sqliteCommand.ExecuteReaderAsync();
        while (await sqliteDataReader.ReadAsync())
            AppendRowFingerprint(incrementalHash, sqliteDataReader);
    }

    private static void AppendRowFingerprint(IncrementalHash incrementalHash, SqliteDataReader sqliteDataReader)
    {
        AppendFingerprintValue(incrementalHash, "row");
        for (var columnOrdinal = 0; columnOrdinal < sqliteDataReader.FieldCount; columnOrdinal++)
            AppendFingerprintValue(incrementalHash, sqliteDataReader.IsDBNull(columnOrdinal) ? null : sqliteDataReader.GetValue(columnOrdinal));
    }

    private static void AppendFingerprintValue(IncrementalHash incrementalHash, object? value)
    {
        byte tag;
        byte[] bytes;
        (tag, bytes) = value switch
        {
            null => ((byte)0, Array.Empty<byte>()),
            byte[] blob => ((byte)1, blob),
            string text => ((byte)2, System.Text.Encoding.UTF8.GetBytes(text)),
            long integer => ((byte)3, BitConverter.GetBytes(integer)),
            double real => ((byte)4, BitConverter.GetBytes(real)),
            _ => ((byte)5, System.Text.Encoding.UTF8.GetBytes(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""))
        };
        incrementalHash.AppendData([tag]);
        incrementalHash.AppendData(BitConverter.GetBytes(bytes.Length));
        incrementalHash.AppendData(bytes);
    }
}
