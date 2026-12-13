using System.Collections.Immutable;
using System.Data.Common;
using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Models;
using Gallery.Migrations.Turso;
using Turso.Raw.Public;
using Turso;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

/// <summary>Opt-in local Turso adapter. Typed catalog values are encrypted by the engine, not by record codecs.</summary>
internal sealed partial class TursoGalleryStore(string databasePath, long walCheckpointBytes = 64L * 1024 * 1024) : IGalleryStore
{
    private const string SettingsTableName = "settings";
    private const string SettingsUpsertSql =
        "INSERT INTO " + SettingsTableName +
        "(id,payload) VALUES($id,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload";
    private const string SavedViewsSettingId = "saved-views";
    private const string SavedViewsPurpose = "saved-views:v1";
    private const string MediaIndexDeleteSql = "DELETE FROM media_index";
    private const string MediaLookupCommand = "ReadMediaRecord";
    private const string ThumbnailLookupCommand = "ReadThumbnailBytes";
    private const string DriveQueueCountsCommand = "ReadDriveQueueCounts";
    private const string CheckpointCommand = "PRAGMA wal_checkpoint(TRUNCATE)";

    private readonly string databasePath = Path.GetFullPath(databasePath);
    // The native driver holds an exclusive file handle. All use, checkpointing and snapshot copying
    // share this gate. A retained handle belongs to explicit operations whose key leases outlive it.
    private readonly SemaphoreSlim databaseGate = new(1, 1);
    private DbConnection? retainedConnection;
    private byte[]? operationKeyHash;
    private int activeOperations;
    private long nextWalMaintenanceAttempt;
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public SemaphoreSlim BackupGate { get; } = new(1, 1);

    public async ValueTask<IAsyncDisposable> OpenOperationAsync(byte[] key)
    {
        ValidateKey(key);
        await databaseGate.WaitAsync();
        try
        {
            CheckOperationKey(key);
            operationKeyHash ??= SHA256.HashData(key);
            activeOperations++;
            return new CatalogOperation(this);
        }
        finally { databaseGate.Release(); }
    }

    private sealed class CatalogOperation(TursoGalleryStore tursoGalleryStore) : IAsyncDisposable
    {
        private TursoGalleryStore? owner = tursoGalleryStore;
        public async ValueTask DisposeAsync()
        {
            var tursoGalleryStore = Interlocked.Exchange(ref owner, null);
            if (tursoGalleryStore is null) return;
            await tursoGalleryStore.databaseGate.WaitAsync();
            try
            {
                if (--tursoGalleryStore.activeOperations != 0) return;
                try { await tursoGalleryStore.CloseRetainedConnectionAsync(); }
                finally
                {
                    CryptographicOperations.ZeroMemory(tursoGalleryStore.operationKeyHash!);
                    tursoGalleryStore.operationKeyHash = null;
                }
            }
            finally { tursoGalleryStore.databaseGate.Release(); }
        }
    }

    private static void ValidateKey(byte[]? key)
    {
        if (key is null || key.Length != 32)
            throw new InvalidOperationException("The Turso catalog requires a leased vault key.");
    }

    private void CheckOperationKey(byte[] key)
    {
        if (operationKeyHash is null) return;
        var hash = SHA256.HashData(key);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(operationKeyHash, hash))
                throw new CatalogStorageException("The catalog key differs from the active operation.", new CryptographicException());
        }
        finally { CryptographicOperations.ZeroMemory(hash); }
    }

    private async ValueTask CloseRetainedConnectionAsync()
    {
        var dbConnection = retainedConnection;
        retainedConnection = null;
        if (dbConnection is not null) await dbConnection.DisposeAsync();
    }

    private enum CatalogOpenMode
    {
        CreateOrUpgrade,
        UpgradeExisting,
        ValidateExisting
    }

    private async Task<T> ExecuteAsync<T>(byte[]? key, Func<DbConnection, Task<T>> operation,
        CatalogOpenMode openMode = CatalogOpenMode.UpgradeExisting, string? path = null,
        CancellationToken cancellationToken = default)
    {
        ValidateKey(key);
        var waitStarted = Stopwatch.GetTimestamp();
        await databaseGate.WaitAsync(cancellationToken);
        CatalogMetrics.GateWaitDuration.Record(Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);
        DbConnection? ownedDbConnection = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckOperationKey(key!);
            var catalogPath = path is null ? databasePath : Path.GetFullPath(path);
            var catalogPathIsPrimary = string.Equals(catalogPath, databasePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            var canReuseRetainedConnection = catalogPathIsPrimary && activeOperations > 0;
            var connection = canReuseRetainedConnection ? retainedConnection : null;
            if (connection is null)
            {
                connection = await OpenConnectionAsync(catalogPath, key!, openMode);
                // Verification-only opens must not cache an unupgraded connection for later writes.
                if (canReuseRetainedConnection && openMode != CatalogOpenMode.ValidateExisting) retainedConnection = connection;
                else ownedDbConnection = connection;
                if (catalogPathIsPrimary) await MaintainWalAsync(connection);
            }
            var result = await operation(connection);
            // Operations dispose their readers and transactions before returning. Snapshot closes the
            // connection before copying; its next constituent call must reopen instead of reusing it.
            if (connection.State == ConnectionState.Open)
            {
                if (catalogPathIsPrimary) await MaintainWalAsync(connection);
            }
            else if (canReuseRetainedConnection) await CloseRetainedConnectionAsync();
            return result;
        }
        catch (TursoException tursoException)
        {
            await CloseRetainedConnectionAsync();
            throw new CatalogStorageException("The experimental Turso catalog operation failed.", tursoException);
        }
        catch
        {
            await CloseRetainedConnectionAsync();
            throw;
        }
        finally
        {
            try { if (ownedDbConnection is not null) await ownedDbConnection.DisposeAsync(); }
            finally { databaseGate.Release(); }
        }
    }

    private static async Task<DbConnection> OpenConnectionAsync(string catalogPath, byte[] key, CatalogOpenMode openMode)
    {
        if (openMode != CatalogOpenMode.CreateOrUpgrade && !File.Exists(catalogPath))
            throw new FileNotFoundException("The catalog is missing.", catalogPath);
        if (File.Exists(catalogPath) && new FileInfo(catalogPath).Length > 0)
        {
            using var fileStream = new FileStream(catalogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var magic = new byte[5];
            if (fileStream.Read(magic) != magic.Length || !magic.AsSpan().SequenceEqual("Turso"u8))
                throw new InvalidOperationException("The catalog is not a Turso encrypted database. Existing SQLite vaults cannot be converted by selecting an adapter.");
        }
        byte[] catalogKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32,
            info: "DiffusionGenGallery/catalog/turso/v1"u8.ToArray());
        try
        {
            var dbConnectionStringBuilder = new DbConnectionStringBuilder
            {
                ["Data Source"] = catalogPath, ["Pooling"] = false,
                ["Encryption Cipher"] = "aes256gcm", ["Encryption Key"] = Convert.ToHexString(catalogKey)
            };
            // Use the published ADO.NET API directly: 0.8.3's Sqlite facade rejects encryption keywords.
            var tursoConnection = new TursoConnection(dbConnectionStringBuilder.ConnectionString);
            try
            {
                var started = Stopwatch.GetTimestamp();
                await tursoConnection.OpenAsync();
                CatalogMetrics.ConnectionOpens.Add(1);
                CatalogMetrics.ConnectionOpenDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                await NonQueryAsync(tursoConnection, "PRAGMA foreign_keys=ON");
                await NonQueryAsync(tursoConnection, "PRAGMA temp_store=MEMORY");
                await NonQueryAsync(tursoConnection, "PRAGMA synchronous=FULL");
                var migrationStarted = Stopwatch.GetTimestamp();
                try
                {
                    if (openMode == CatalogOpenMode.ValidateExisting) TursoGalleryDatabase.Validate(tursoConnection);
                    else TursoGalleryDatabase.Upgrade(tursoConnection, allowCreate: openMode == CatalogOpenMode.CreateOrUpgrade);
                }
                finally { CatalogMetrics.MigrationDuration.Record(Stopwatch.GetElapsedTime(migrationStarted).TotalMilliseconds); }
                return tursoConnection;
            }
            catch { await tursoConnection.DisposeAsync(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(catalogKey); }
    }

    private async Task MaintainWalAsync(DbConnection dbConnection)
    {
        if (Environment.TickCount64 < nextWalMaintenanceAttempt) return;
        try
        {
            var fileInfo = new FileInfo(databasePath + "-wal");
            var bytes = fileInfo.Exists ? fileInfo.Length : 0;
            CatalogMetrics.WalSizeHistogram.Record(bytes);
            // The threshold can be exceeded by one complete transaction. Never checkpoint inside a
            // transaction or loop waiting for readers. Publication uses a mandatory checkpoint instead.
            if (bytes >= walCheckpointBytes) await CheckpointAsync(dbConnection);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TursoException)
        {
            // A transaction may already be committed. Maintenance failure must never report that
            // import as failed (callers would clean up its now-catalogued media). Retry on a later call.
            CatalogMetrics.CheckpointFailures.Add(1);
            nextWalMaintenanceAttempt = Environment.TickCount64 + 30_000;
        }
    }

    private Task ExecuteAsync(byte[]? key, Func<DbConnection, Task> operation,
        CatalogOpenMode openMode = CatalogOpenMode.UpgradeExisting, CancellationToken cancellationToken = default) =>
        ExecuteAsync(key, async dbConnection => { await operation(dbConnection); return true; }, openMode,
            cancellationToken: cancellationToken);

    private static DbCommand Command(DbConnection dbConnection, string sql, DbTransaction? dbTransaction = null,
        params (string Name, object? Value)[] parameters)
    {
        var dbCommand = dbConnection.CreateCommand();
        dbCommand.CommandText = sql;
        dbCommand.Transaction = dbTransaction;
        foreach (var parameter in parameters)
            dbCommand.AddParameter(parameter.Name, parameter.Value ?? DBNull.Value);
        return dbCommand;
    }

    private static async Task<int> NonQueryAsync(DbConnection dbConnection, string sql, DbTransaction? dbTransaction = null,
        params (string Name, object? Value)[] parameters)
    {
        using var dbCommand = Command(dbConnection, sql, dbTransaction, parameters);
        return await dbCommand.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(DbConnection dbConnection, string sql, DbTransaction? dbTransaction = null,
        params (string Name, object? Value)[] parameters)
    {
        using var dbCommand = Command(dbConnection, sql, dbTransaction, parameters);
        return await dbCommand.ExecuteScalarAsync();
    }

    public Task InitializeAsync(byte[]? key = null) =>
        ExecuteAsync(key, _ => Task.CompletedTask, CatalogOpenMode.CreateOrUpgrade);
    public Task<long> ReadStorageRevisionAsync(byte[]? key = null, CancellationToken cancellationToken = default) =>
        ExecuteAsync(key, dbConnection => ReadRevisionAsync(dbConnection), cancellationToken: cancellationToken);
    private static async Task<long> ReadRevisionAsync(DbConnection dbConnection, DbTransaction? dbTransaction = null) =>
        Convert.ToInt64(await ScalarAsync(dbConnection, "SELECT revision FROM storage_overview_state WHERE id=1", dbTransaction));

    public Task<long> CountRecordsAsync(byte[] key, CancellationToken cancellationToken = default) => ExecuteAsync(key, async dbConnection =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var dbCommand = Command(dbConnection, "SELECT COUNT(*) FROM media");
        using var cancellationTokenRegistration = cancellationToken.Register(dbCommand.Cancel);
        return Convert.ToInt64(await dbCommand.ExecuteScalarAsync(cancellationToken));
    }, cancellationToken: cancellationToken);

    public Task<List<ImageRecord>> ReadRecordsAsync(byte[] key, CancellationToken token = default) =>
        ExecuteAsync(key, dbConnection => ReadRecordsAsync(dbConnection, "ORDER BY m.rowid", token), cancellationToken: token);

    public Task<List<CatalogImportSource>> ReadImportSourcesAsync(byte[] key) =>
        ExecuteAsync(key, dbConnection => ReadImportSourcesAsync(dbConnection));

    private static async Task<List<CatalogImportSource>> ReadImportSourcesAsync(DbConnection dbConnection)
    {
        var sources = new List<CatalogImportSource>();
        using var dbCommand = Command(dbConnection, "SELECT id,source_path,source_sha256,original_bytes,original_deletion FROM media");
        await using var dbDataReader = await dbCommand.ExecuteReaderAsync();
        while (await dbDataReader.ReadAsync())
            sources.Add(new(dbDataReader.GetString(0), dbDataReader.GetString(1), dbDataReader.GetString(2), dbDataReader.GetInt64(3),
                dbDataReader.IsDBNull(4) ? null : JsonSerializer.Deserialize(dbDataReader.GetString(4), StorageJson.Default.OriginalSourceDeletion)));
        return sources;
    }

    public Task<ImageRecord> ReadRecordAsync(string id, byte[] key) => ExecuteAsync(key, async dbConnection =>
        await FindRecordAsync(dbConnection, id) ?? throw MissingRecordException(id));

    public Task<ImageRecord?> TryReadRecordAsync(string id, byte[] key) => ExecuteAsync(key, dbConnection => FindRecordAsync(dbConnection, id));

    private static async Task<ImageRecord?> FindRecordAsync(DbConnection dbConnection, string id, DbTransaction? dbTransaction = null)
    {
        var records = await ReadRecordsAsync(dbConnection, "WHERE m.id=$id", default, dbTransaction, ("$id", id));
        if (records.Count == 0) return null;
        if (records.Count == 1) return records[0];
        throw WithResultShapeContext(
            new InvalidOperationException($"Expected one media item '{id}', but found {records.Count}."),
            MediaLookupCommand, records.Count);
    }

    public Task InsertAsync(ImageRecord imageRecord, ImageThumbnail imageThumbnail, byte[] key) => ExecuteAsync(key, async dbConnection =>
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        await WriteRecordAsync(dbConnection, dbTransaction, imageRecord, RecordWriteMode.Insert);
        await NonQueryAsync(dbConnection, "INSERT INTO media_thumbnails VALUES($id,$bytes)", dbTransaction,
            ("$id", imageRecord.Id), ("$bytes", imageThumbnail.Content.ToArray()));
        dbTransaction.Commit();
    });

    public async Task<ImportCommitResult> CommitImportsAsync(IReadOnlyList<ImportCatalogEntry> importCatalogEntries, byte[] key)
    {
        await Gate.WaitAsync();
        try
        {
            return await ExecuteAsync(key, dbConnection => CommitImportsAsync(dbConnection, importCatalogEntries, key));
        }
        catch (CatalogStorageException catalogStorageException)
        {
            throw new ImportCatalogWriteException("The prepared import batch could not be committed to the gallery catalog.", catalogStorageException);
        }
        finally { Gate.Release(); }
    }

    public Task UpdateAsync(ImageRecord imageRecord, byte[] key) => ExecuteAsync(key, async dbConnection =>
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        await WriteRecordAsync(dbConnection, dbTransaction, imageRecord, RecordWriteMode.Update);
        dbTransaction.Commit();
    });

    public Task UpdateRecordsAsync(IReadOnlyList<ImageRecord> imageRecords, byte[] key) => ExecuteAsync(key, async dbConnection =>
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        foreach (var imageRecord in imageRecords)
            await WriteRecordAsync(dbConnection, dbTransaction, imageRecord, RecordWriteMode.Update);
        dbTransaction.Commit();
    });

    public Task DeleteAsync(string id, byte[]? key = null) => ExecuteAsync(key, async dbConnection =>
    {
        RequireOne(await NonQueryAsync(dbConnection, "DELETE FROM media WHERE id=$id", null, ("$id", id)), id);
    });

    private static void RequireOne(int count, string id)
    {
        if (count != 1) throw new InvalidOperationException($"Expected one media mutation for '{id}', but found {count}.");
    }

    public Task<bool> ContainsFingerprintAsync(string sourceSha256, byte[] key) =>
        ExecuteAsync(key, dbConnection => ContainsHashAsync(dbConnection, sourceSha256));

    private static async Task<bool> ContainsHashAsync(DbConnection dbConnection, string sourceSha256, DbTransaction? dbTransaction = null) =>
        Convert.ToInt64(await ScalarAsync(dbConnection, "SELECT COUNT(*) FROM media WHERE source_identity=$hash", dbTransaction,
            ("$hash", NormalizeSourceHash(sourceSha256)))) != 0;

    private static string NormalizeSourceHash(string hash) => Convert.ToHexString(SourceFingerprintValidator.Decode(hash));
    public Task BackfillFingerprintsAsync(byte[] key, CancellationToken cancellationToken = default) =>
        ExecuteAsync(key, _ => Task.CompletedTask, cancellationToken: cancellationToken);

    public Task<ImageThumbnail> ReadThumbnailAsync(string id, byte[] key) => ExecuteAsync(key, async dbConnection =>
        new ImageThumbnail(await ReadThumbnailBytesAsync(dbConnection, id)));

    private static async Task<byte[]> ReadThumbnailBytesAsync(DbConnection dbConnection, string id, DbTransaction? dbTransaction = null) =>
        (byte[]?)await ScalarAsync(dbConnection, "SELECT bytes FROM media_thumbnails WHERE media_id=$id", dbTransaction, ("$id", id))
        ?? throw WithResultShapeContext(
            new InvalidOperationException($"Expected thumbnail for '{id}', but found 0."),
            ThumbnailLookupCommand, observedRowCount: 0);

    public Task<(ImageRecord Record, ImageThumbnail Thumbnail)> ReadVerificationAsync(string id, byte[] key) => ExecuteAsync(key, async dbConnection =>
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        var imageRecord = await FindRecordAsync(dbConnection, id, dbTransaction)
            ?? throw MissingRecordException(id);
        var thumbnail = await ReadThumbnailBytesAsync(dbConnection, id, dbTransaction);
        dbTransaction.Commit();
        return (imageRecord, new ImageThumbnail(thumbnail));
    });

    public Task<T?> ReadSettingsAsync<T>(string id, string purpose, byte[] key) where T : class => ExecuteAsync(key, async dbConnection =>
    {
        var settingsPayload = (string?)await ScalarAsync(dbConnection, "SELECT payload FROM settings WHERE id=$id", null, ("$id", id));
        return settingsPayload is null ? null : JsonSerializer.Deserialize(settingsPayload, StorageJson.Contract<T>());
    });

    public Task SaveSettingsAsync<T>(T value, string id, string purpose, byte[] key) => ExecuteAsync(key, async dbConnection =>
    {
        await UpsertSettingAsync(dbConnection, null, id, value);
    });

    public Task DeleteSettingsAsync(byte[] key, params string[] ids) => ExecuteAsync(key, async dbConnection =>
    {
        await DeleteSettingsAsync(dbConnection, ids);
    });

    public async Task<List<SavedView>> LoadViewsAsync(byte[] key) =>
        await ReadSettingsAsync<List<SavedView>>(SavedViewsSettingId, SavedViewsPurpose, key) ?? [];
    public Task SaveViewAsync(string name, GalleryFilter galleryFilter, byte[] key) =>
        ChangeViewsAsync(views => SavedViewProcessor.Replace(views, name, galleryFilter), key);
    public Task DeleteViewAsync(string name, byte[] key) => ChangeViewsAsync(views => SavedViewProcessor.Remove(views, name), key);
    private async Task ChangeViewsAsync(Action<List<SavedView>> change, byte[] key)
    {
        await Gate.WaitAsync();
        try { var views = await LoadViewsAsync(key); change(views); await SaveSettingsAsync(views, SavedViewsSettingId, SavedViewsPurpose, key); }
        finally { Gate.Release(); }
    }

    private static async Task<ImportCommitResult> CommitImportsAsync(DbConnection dbConnection,
        IReadOnlyList<ImportCatalogEntry> importCatalogEntries, byte[] key)
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        var importedMediaIds = ImmutableArray.CreateBuilder<string>();
        var duplicateMediaIds = ImmutableArray.CreateBuilder<string>();
        foreach (var importCatalogEntry in importCatalogEntries)
        {
            if (await ContainsHashAsync(dbConnection, importCatalogEntry.ImageRecord.Sha256, dbTransaction))
            {
                duplicateMediaIds.Add(importCatalogEntry.ImageRecord.Id);
                continue;
            }

            await WriteImportEntryAsync(dbConnection, dbTransaction, importCatalogEntry, key);
            importedMediaIds.Add(importCatalogEntry.ImageRecord.Id);
        }

        dbTransaction.Commit();
        return new ImportCommitResult(importedMediaIds.ToImmutable(), duplicateMediaIds.ToImmutable());
    }

    private static async Task WriteImportEntryAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        ImportCatalogEntry importCatalogEntry, byte[] key)
    {
        await WriteRecordAsync(dbConnection, dbTransaction, importCatalogEntry.ImageRecord, RecordWriteMode.Insert);
        var thumbnail = VaultCrypto.Decrypt(importCatalogEntry.EncryptedThumbnail.AsSpan(), key, $"thumbnail:{importCatalogEntry.ImageRecord.Id}");
        try
        {
            await NonQueryAsync(dbConnection, "INSERT INTO media_thumbnails VALUES($id,$bytes)", dbTransaction,
                ("$id", importCatalogEntry.ImageRecord.Id), ("$bytes", thumbnail));
        }
        finally { CryptographicOperations.ZeroMemory(thumbnail); }
    }

    private static Task UpsertSettingAsync<T>(DbConnection dbConnection, DbTransaction? dbTransaction, string id, T value) =>
        NonQueryAsync(dbConnection, SettingsUpsertSql, dbTransaction,
            ("$id", id), ("$payload", JsonSerializer.Serialize(value, StorageJson.Contract<T>())));

    private static async Task DeleteSettingsAsync(DbConnection dbConnection, params string[] ids)
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        foreach (var id in ids) await NonQueryAsync(dbConnection, "DELETE FROM settings WHERE id=$id", dbTransaction, ("$id", id));
        dbTransaction.Commit();
    }

    private static InvalidOperationException MissingRecordException(string id) =>
        WithResultShapeContext(new InvalidOperationException($"Expected media item '{id}', but found 0."),
            MediaLookupCommand, observedRowCount: 0);

    private static T WithResultShapeContext<T>(T exception, string command, int observedRowCount)
        where T : Exception
    {
        exception.Data["Gallery.Turso.Command"] = command;
        exception.Data["Gallery.Turso.ObservedRowCount"] = observedRowCount;
        return exception;
    }
}
