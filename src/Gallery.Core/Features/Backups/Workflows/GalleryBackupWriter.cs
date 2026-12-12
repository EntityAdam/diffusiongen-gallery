using Gallery.Core.Features.Media.Processors;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using Gallery.Core.Features.Backups.Targets;
using Gallery.Core.Features.Media;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Core.Features.Files.Processors;

namespace Gallery.Core.Features.Backups;

internal sealed class GalleryBackupWriter(GalleryLifetime galleryLifetime, VaultSession vaultSession, HttpClient? httpClient) : IGalleryBackup
{
    private const string LocalDestinationType = BackupSettingsProcessor.LocalDestinationType;
    private const string AzureDestinationType = BackupSettingsProcessor.AzureDestinationType;
    private const string FullBackupType = "full";
    private const string IncrementalBackupType = "incremental";

    public async Task<BackupOptions> LoadBackupOptionsAsync()
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        var storedBackupSettings = await galleryStore.ReadSettingsAsync<StoredBackupSettings>(
            StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, keyLease.Bytes);
        return BackupSettingsProcessor.ToOptions(storedBackupSettings);
    }

    public async Task<BackupOptions> SaveBackupOptionsAsync(
        string destinationType, string localDirectory, string azureContainer,
        string azurePrefix, string azureConnectionString)
    {
        var normalized = BackupSettingsProcessor.Normalize(destinationType, localDirectory, azureContainer, azurePrefix);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        await galleryStore.BackupGate.WaitAsync();
        try
        {
            var storedBackupSettings = await galleryStore.ReadSettingsAsync<StoredBackupSettings>(
                StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, keyLease.Bytes);
            var requestedBackupSettings = BackupSettingsProcessor.Prepare(
                normalized.Type, normalized.LocalDirectory, normalized.AzureContainer, normalized.AzurePrefix, azureConnectionString, storedBackupSettings);
            var backupSettingsToSave = storedBackupSettings is not null && BackupSettingsProcessor.SameDestination(storedBackupSettings, requestedBackupSettings)
                ? requestedBackupSettings with { LastBackupName = storedBackupSettings.LastBackupName, LastBackupType = storedBackupSettings.LastBackupType }
                : requestedBackupSettings;
            await galleryStore.SaveSettingsAsync(backupSettingsToSave, StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, keyLease.Bytes);
            return BackupSettingsProcessor.ToOptions(backupSettingsToSave);
        }
        finally
        {
            galleryStore.BackupGate.Release();
        }
    }

    public Task<BackupRunResult> CreateFullBackupAsync() => CreateBackupAsync(BackupMode.Full);

    public Task<BackupRunResult> CreateIncrementalBackupAsync() => CreateBackupAsync(BackupMode.Incremental);

    private async Task<BackupRunResult> CreateBackupAsync(BackupMode mode)
    {
        var backupIsIncremental = mode == BackupMode.Incremental;
        using var activity = BackupArchive.ActivitySource.StartActivity(backupIsIncremental ? "backup.incremental" : "backup.full");
        activity?.SetTag("backup.type",
            backupIsIncremental ? IncrementalBackupType : FullBackupType);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var location = galleryLifetime.Current;
        var galleryStore = location.GalleryStore;
        await galleryStore.BackupGate.WaitAsync();
        string? stagingDirectory = null;
        try
        {
            var storedBackupSettings = await galleryStore.ReadSettingsAsync<StoredBackupSettings>(
                StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, keyLease.Bytes)
                ?? throw new InvalidOperationException("Configure a backup destination before starting a backup.");
            var vaultStore = location.VaultStore;
            var backupTarget = CreateBackupTarget(storedBackupSettings, vaultStore.Root);
            var previousName = backupIsIncremental
                ? storedBackupSettings.LastBackupName ?? throw new InvalidOperationException("Create a full backup before creating an incremental backup.")
                : null;
            var (createdAt, backupId, backupType, archiveName) = PrepareArchiveName(mode);
            stagingDirectory = Path.Combine(Path.GetTempPath(), "diffusiongen-backup-" + backupId);
            var (archivePath, manifestPath) = PrepareStagingPaths(stagingDirectory, archiveName);
            BackupArchive.Manifest? parentManifest = null;
            var previousChainLength = 0;
            if (previousName is not null)
            {
                var previousChain = await BackupChainValidator.ValidateChainAsync(
                    galleryLifetime.StoreFactory, backupTarget, previousName, stagingDirectory, keyLease.Bytes);
                parentManifest = previousChain.Manifest;
                previousChainLength = previousChain.Length;
            }

            var capturedSnapshot = await CaptureSnapshotAsync(galleryStore, vaultStore, stagingDirectory,
                keyLease.Bytes, mode, parentManifest, activity);
            var mediaEntriesByRecordId = capturedSnapshot.MediaEntriesByRecordId;
            var databaseFingerprint = capturedSnapshot.DatabaseFingerprint;
            var vaultHeaderSha256 = capturedSnapshot.VaultHeaderSha256;

            if (backupIsIncremental && parentManifest is not null
                && BackupArchive.IsUnchangedSince(parentManifest, mediaEntriesByRecordId, databaseFingerprint, vaultHeaderSha256))
            {
                activity?.SetTag("backup.skipped", true);
                return new(backupType, previousName!, 0, mediaEntriesByRecordId.Count, 0, createdAt, WasSkipped: true);
            }
            if (backupIsIncremental && !BackupChain.CanAppendIncremental(previousChainLength))
                throw new InvalidOperationException("The backup chain is at its maximum length. Create a new full backup.");

            var manifest = new BackupArchive.Manifest(1, backupId, backupType, previousName, createdAt,
                mediaEntriesByRecordId.ToImmutableDictionary(StringComparer.Ordinal), databaseFingerprint, vaultHeaderSha256);
            return await PublishArchiveAsync(galleryStore, backupTarget, storedBackupSettings, archiveName, archivePath, manifestPath,
                manifest, capturedSnapshot, keyLease.Bytes, activity);
        }
        finally
        {
            try
            {
                if (stagingDirectory is not null) Directory.Delete(stagingDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.TraceError("Backup staging cleanup failed for '{0}': {1}", stagingDirectory, exception);
            }
            finally { galleryStore.BackupGate.Release(); }
        }
    }

    private static (DateTimeOffset CreatedAt, string BackupId, string BackupType, string ArchiveName) PrepareArchiveName(BackupMode mode)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var backupId = Guid.NewGuid().ToString("N");
        var backupType = mode == BackupMode.Incremental ? IncrementalBackupType : FullBackupType;
        return (createdAt, backupId, backupType, $"{backupType}-{createdAt:yyyyMMdd'T'HHmmssfff'Z'}-{backupId}.zip");
    }

    private static (string ArchivePath, string ManifestPath) PrepareStagingPaths(string stagingDirectory, string archiveName)
    {
        Directory.CreateDirectory(stagingDirectory);
        return (Path.Combine(stagingDirectory, archiveName), Path.Combine(stagingDirectory, "manifest.enc"));
    }

    private static async Task<BackupRunResult> PublishArchiveAsync(
        IGalleryStore galleryStore, IBackupTarget backupTarget, StoredBackupSettings settings, string archiveName,
        string archivePath, string manifestPath, BackupArchive.Manifest manifest, CapturedSnapshot capturedSnapshot,
        byte[] key, Activity? activity)
    {
        await BackupArchive.WriteAsync(archivePath, manifest, capturedSnapshot.StagedMediaPathsBySha256, key);
        await File.WriteAllBytesAsync(manifestPath, BackupArchive.ReadArchiveManifest(archivePath));
        var archiveBytes = new FileInfo(archivePath).Length;
        activity?.SetTag("backup.archive.bytes_written", archiveBytes);
        activity?.SetTag("backup.media.files_copied", capturedSnapshot.StagedMediaPathsBySha256.Count);
        await backupTarget.UploadAsync(archiveName, archivePath);
        await backupTarget.UploadAsync(BackupArchive.ManifestName(archiveName), manifestPath);

        var storedBackupSettings = await galleryStore.ReadSettingsAsync<StoredBackupSettings>(StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, key);
        if (storedBackupSettings is null || !BackupSettingsProcessor.SameDestination(settings, storedBackupSettings))
            throw new InvalidOperationException("The backup completed, but the destination settings changed before its status could be saved. Verify the archive and run a new full backup if needed.");
        await galleryStore.SaveSettingsAsync(settings with
        {
            LastBackupName = archiveName,
            LastBackupType = manifest.BackupType
        }, StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, key);
        return new(manifest.BackupType, archiveName, capturedSnapshot.StagedMediaPathsBySha256.Count, capturedSnapshot.MediaEntriesByRecordId.Count, archiveBytes, manifest.CreatedAt);
    }

    private sealed record CapturedSnapshot(
        Dictionary<string, BackupArchive.MediaEntry> MediaEntriesByRecordId,
        Dictionary<string, string> StagedMediaPathsBySha256,
        string DatabaseFingerprint, string VaultHeaderSha256);

    private static async Task<CapturedSnapshot> CaptureSnapshotAsync(
        IGalleryStore galleryStore, VaultStore vaultStore, string stagingDirectory, byte[] key,
        BackupMode mode, BackupArchive.Manifest? previousManifest, Activity? activity)
    {
        var mediaEntriesByRecordId = new Dictionary<string, BackupArchive.MediaEntry>(StringComparer.Ordinal);
        var stagedMediaPathsBySha256 = new Dictionary<string, string>(StringComparer.Ordinal);
        await galleryStore.Gate.WaitAsync();
        try
        {
            var records = await galleryStore.ReadRecordsAsync(key);
            activity?.SetTag("backup.library.image_count", records.Count);
            var vaultHeaderPath = Path.Combine(stagingDirectory, VaultStore.HeaderFileName);
            var databasePath = Path.Combine(stagingDirectory, GalleryStoreFactory.CatalogFileName);
            await vaultStore.CopyHeaderAsync(vaultHeaderPath);
            await galleryStore.CreateSnapshotAsync(databasePath, key);
            var vaultHeaderSha256 = await FileSha256.ComputeAsync(vaultHeaderPath);
            var databaseFingerprint = await galleryStore.ComputeSnapshotFingerprintAsync(databasePath, StoredBackupSettings.SettingId, key);

            long mediaHashedBytes = 0;
            var stopwatch = Stopwatch.StartNew();
            foreach (var record in records)
            {
                var sourcePath = Path.GetFullPath(record.StoredPath);
                if (!File.Exists(sourcePath))
                    throw new FileNotFoundException($"Cannot back up '{record.Name}': its encrypted media file is missing.", sourcePath);
                var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
                var expectedExtension = record.IsVideo ? ".dmp4" : ".dpng";
                if (extension != expectedExtension)
                    throw new InvalidOperationException($"Cannot back up '{record.Name}': expected an encrypted {expectedExtension} file.");

                string sha256;
                await using (var fileStream = File.OpenRead(sourcePath))
                {
                    mediaHashedBytes += fileStream.Length;
                    sha256 = Convert.ToHexString(await SHA256.HashDataAsync(fileStream)).ToLowerInvariant();
                }
                var mediaEntry = new BackupArchive.MediaEntry(sourcePath, sha256, extension);
                mediaEntriesByRecordId.Add(record.Id, mediaEntry);

                var mediaEntryIsUnchanged = previousManifest is not null
                    && previousManifest.Media.TryGetValue(record.Id, out var parentManifestEntry)
                    && BackupArchive.AreMediaEntriesEquivalent(parentManifestEntry, mediaEntry);
                if (mode == BackupMode.Incremental && mediaEntryIsUnchanged) continue;

                if (!stagedMediaPathsBySha256.TryGetValue(sha256, out var stagedPath))
                {
                    stagedPath = Path.Combine(stagingDirectory, "media-" + sha256 + ".blob");
                    File.Copy(sourcePath, stagedPath, overwrite: false);
                    await using var fileStream = File.OpenRead(stagedPath);
                    var stagedHash = Convert.ToHexString(await SHA256.HashDataAsync(fileStream)).ToLowerInvariant();
                    if (stagedHash != sha256)
                        throw new IOException($"Encrypted media changed while backing up '{record.Name}'; retry the backup.");
                    stagedMediaPathsBySha256.Add(sha256, stagedPath);
                }
                byte[] plaintext;
                try
                {
                    plaintext = await StoredMediaProcessor.ReadAsync(stagedPath, record.Id, key);
                }
                catch (Exception exception) when (exception is CryptographicException or InvalidDataException)
                {
                    throw new InvalidOperationException(
                        $"Cannot back up '{record.Name}': its encrypted media failed authentication.", exception);
                }
                CryptographicOperations.ZeroMemory(plaintext);
            }
            stopwatch.Stop();
            activity?.SetTag("backup.library.media_hashed_bytes", mediaHashedBytes);
            activity?.SetTag("backup.library.media_hash_elapsed_ms", stopwatch.Elapsed.TotalMilliseconds);
            return new(mediaEntriesByRecordId, stagedMediaPathsBySha256, databaseFingerprint, vaultHeaderSha256);
        }
        finally { galleryStore.Gate.Release(); }
    }

    private enum BackupMode
    {
        Full,
        Incremental
    }

    private IBackupTarget CreateBackupTarget(StoredBackupSettings storedBackupSettings, string vaultRoot)
    {
        if (storedBackupSettings.DestinationType == LocalDestinationType)
        {
            var directory = Path.GetFullPath(storedBackupSettings.LocalDirectory);
            var resolvedDirectory = ResolveDirectoryAliases(directory);
            var resolvedVaultRoot = ResolveDirectoryAliases(vaultRoot);
            if (StorageFileSystem.IsPathWithin(resolvedDirectory, resolvedVaultRoot))
                throw new InvalidOperationException("The backup folder cannot be inside the gallery data folder.");
            return new BackupTargetLocal(directory);
        }
        if (storedBackupSettings.DestinationType == AzureDestinationType)
        {
            return new BackupTargetAzure(storedBackupSettings.AzureConnectionString, storedBackupSettings.AzureContainer, storedBackupSettings.AzurePrefix, httpClient);
        }
        throw new InvalidOperationException("The saved backup destination is not supported.");
    }

    private static string ResolveDirectoryAliases(string path, int remainingAliasDepth = 40)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)
            ?? throw new InvalidOperationException("The backup folder path has no filesystem root.");
        var resolvedPath = root;
        var segments = fullPath[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var resolvedPathExists = true;
        foreach (var segment in segments)
        {
            var candidate = Path.Combine(resolvedPath, segment);
            if (!resolvedPathExists)
            {
                resolvedPath = candidate;
                continue;
            }

            var directoryInfo = new DirectoryInfo(candidate);
            if (directoryInfo.LinkTarget is not null)
            {
                if (remainingAliasDepth == 0)
                    throw new IOException($"Too many nested backup directory aliases at '{candidate}'.");
                var fileSystemInfo = directoryInfo.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new IOException($"Could not resolve backup directory alias '{candidate}'.");
                resolvedPath = ResolveDirectoryAliases(fileSystemInfo.FullName, remainingAliasDepth - 1);
            }
            else
            {
                resolvedPath = candidate;
                resolvedPathExists = directoryInfo.Exists;
            }
        }
        return Path.GetFullPath(resolvedPath);
    }
}
