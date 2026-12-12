using Gallery.Core.Features.Media.Processors;
using System.IO.Compression;
using System.Security.Cryptography;
using Gallery.Core.Features.Backups.Targets;
using Gallery.Core.Features.Media;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Features.Files.Processors;

namespace Gallery.Core.Features.Backups;

internal static class BackupRestoreStaging
{
    // The caller owns and clears the returned key after it finishes publishing the staged vault.
    internal static async Task<(IGalleryStore Store, byte[] Key)> StageRestoreAsync(
        IGalleryStoreFactory galleryStoreFactory, IBackupTarget backupTarget, string latestBackupName, string staging,
        string destination, string credential, VaultCredentialKind vaultCredentialKind)
    {
        Func<VaultStore, string, Task<byte[]>> unlockVault = vaultCredentialKind == VaultCredentialKind.RecoveryPhrase
            ? UnlockWithRecoveryPhraseAsync
            : UnlockWithPassphraseAsync;
        return await StageRestoreCoreAsync(
            galleryStoreFactory, backupTarget, latestBackupName, staging, destination, credential, unlockVault);
    }

    private static async Task<(IGalleryStore Store, byte[] Key)> StageRestoreCoreAsync(
        IGalleryStoreFactory galleryStoreFactory, IBackupTarget backupTarget, string latestBackupName, string staging,
        string destination, string credential, Func<VaultStore, string, Task<byte[]>> unlockVault)
    {
        var restoreChain = new RestoreChain();
        try
        {
            await LoadChainAsync(galleryStoreFactory, backupTarget, latestBackupName, staging, credential, unlockVault, restoreChain);
            var galleryStore = galleryStoreFactory.Create(staging);
            await RestoreMediaAsync(galleryStore, restoreChain.LatestManifest!, restoreChain.ArchivePaths, staging, destination, restoreChain.Key!, restoreChain.ArchiveIndexByBlobName);
            return (galleryStore, restoreChain.Key!);
        }
        catch
        {
            if (restoreChain.Key is not null) CryptographicOperations.ZeroMemory(restoreChain.Key);
            throw;
        }
    }

    private sealed class RestoreChain
    {
        internal byte[]? Key { get; set; }
        internal BackupArchive.Manifest? LatestManifest { get; set; }
        internal List<string> ArchivePaths { get; } = [];
        internal Dictionary<string, int> ArchiveIndexByBlobName { get; } = new(StringComparer.Ordinal);
    }

    private static async Task LoadChainAsync(
        IGalleryStoreFactory galleryStoreFactory, IBackupTarget backupTarget, string latestBackupName, string staging,
        string credential, Func<VaultStore, string, Task<byte[]>> unlockVault, RestoreChain restoreChain)
    {
        var visitedArchiveNames = new HashSet<string>(StringComparer.Ordinal);
        var currentBackupName = latestBackupName;
        while (true)
        {
            BackupChain.Visit(backupTarget, currentBackupName, visitedArchiveNames, "The backup chain contains a cycle or is too long.");
            var archivePath = Path.Combine(staging, $"backup-{restoreChain.ArchivePaths.Count}.zip");
            await backupTarget.DownloadAsync(currentBackupName, archivePath);
            restoreChain.ArchivePaths.Add(archivePath);
            var archiveLength = new FileInfo(archivePath).Length;
            using var zipArchive = ZipFile.OpenRead(archivePath);
            BackupArchive.RequireEntriesWithinArchive(zipArchive, archiveLength);
            foreach (var zipArchiveEntry in zipArchive.Entries)
                if (zipArchiveEntry.FullName.StartsWith("media/", StringComparison.Ordinal))
                    restoreChain.ArchiveIndexByBlobName.TryAdd(zipArchiveEntry.FullName, restoreChain.ArchivePaths.Count - 1);
            if (restoreChain.Key is null)
            {
                await BackupArchive.ExtractRequiredEntryAsync(zipArchive, BackupArchive.VaultHeaderFileName, Path.Combine(staging, BackupArchive.VaultHeaderFileName),
                    BackupArchive.MaximumVaultHeaderBytes);
                var vaultStore = new VaultStore(staging);
                restoreChain.Key = await unlockVault(vaultStore, credential);
            }
            var manifest = ArchiveManifestProcessor.Read<BackupArchive.Manifest>(BackupArchive.ReadArchiveManifest(zipArchive), restoreChain.Key);
            BackupChain.ValidateManifest(manifest, "Unsupported or corrupt backup manifest.");
            if (restoreChain.LatestManifest is null)
            {
                restoreChain.LatestManifest = manifest;
                await StageAndVerifyCatalogAsync(galleryStoreFactory, zipArchive, archiveLength, manifest, staging, restoreChain.Key);
            }
            var parentName = BackupChain.ReadParentName(manifest,
                "The full backup cannot have a parent.", "The backup chain must lead to a full backup.");
            if (parentName is null) break;
            currentBackupName = parentName;
        }
    }

    private static async Task StageAndVerifyCatalogAsync(IGalleryStoreFactory galleryStoreFactory, ZipArchive zipArchive,
        long archiveLength, BackupArchive.Manifest manifest, string staging, byte[] key)
    {
        await BackupArchive.ExtractRequiredEntryAsync(zipArchive, BackupArchive.CatalogFileName, Path.Combine(staging, BackupArchive.CatalogFileName), archiveLength);
        if (manifest.VaultHeaderSha256 != await FileSha256.ComputeAsync(Path.Combine(staging, BackupArchive.VaultHeaderFileName))
            || manifest.DatabaseFingerprint != await BackupArchive.ReadSnapshotFingerprintAsync(
                galleryStoreFactory.Create(staging), Path.Combine(staging, BackupArchive.CatalogFileName), key))
            throw new CryptographicException("Backup header or database integrity check failed.");
    }

    private static Task<byte[]> UnlockWithRecoveryPhraseAsync(VaultStore vaultStore, string credential) =>
        vaultStore.UnlockWithRecoveryPhraseAsync(credential);

    private static Task<byte[]> UnlockWithPassphraseAsync(VaultStore vaultStore, string credential) =>
        vaultStore.UnlockWithPassphraseAsync(credential);

    private static async Task RestoreMediaAsync(IGalleryStore galleryStore, BackupArchive.Manifest manifest,
        IReadOnlyList<string> archivePaths, string staging, string destination, byte[] key,
        IReadOnlyDictionary<string, int> archiveIndexByBlobName)
    {
        var imageRecords = await galleryStore.ReadRecordsAsync(key);
        if (imageRecords.Count != manifest.Media.Count)
            throw new CryptographicException("The backup catalog and manifest disagree.");
        var restoresByArchiveIndex = BuildRestorePlan(imageRecords, manifest, archiveIndexByBlobName);
        await RestorePlannedMediaAsync(galleryStore, restoresByArchiveIndex, archivePaths, staging, destination, key);
    }

    private static SortedDictionary<int, List<(ImageRecord Record, BackupArchive.MediaEntry Entry, string Relative)>> BuildRestorePlan(
        IReadOnlyList<ImageRecord> imageRecords, BackupArchive.Manifest manifest,
        IReadOnlyDictionary<string, int> archiveIndexByBlobName)
    {
        var restoresByArchiveIndex = new SortedDictionary<int, List<(ImageRecord Record, BackupArchive.MediaEntry Entry, string Relative)>>();
        foreach (var imageRecord in imageRecords)
        {
            var relative = StoredMediaProcessor.RelativePath(imageRecord);
            if (!manifest.Media.TryGetValue(imageRecord.Id, out var mediaEntry))
                throw new CryptographicException("Invalid media entry in the backup manifest.");
            if (!IsValidRestoreEntry(imageRecord, mediaEntry, relative))
                throw new CryptographicException("Invalid media entry in the backup manifest.");
            if (!archiveIndexByBlobName.TryGetValue(BackupArchive.MediaBlobEntryName(mediaEntry.Sha256), out var archiveIndex))
                throw new InvalidOperationException($"The full/incremental chain is missing media for '{imageRecord.Name}'.");
            if (!restoresByArchiveIndex.TryGetValue(archiveIndex, out var restores))
                restoresByArchiveIndex.Add(archiveIndex, restores = []);
            restores.Add((imageRecord, mediaEntry, relative));
        }
        return restoresByArchiveIndex;
    }

    private static bool IsValidRestoreEntry(ImageRecord imageRecord, BackupArchive.MediaEntry? mediaEntry, string relative) =>
        mediaEntry is not null
        && mediaEntry.Extension == Path.GetExtension(relative)
        && mediaEntry.StoredPath == imageRecord.StoredPath
        && BackupArchive.IsValidSha256(mediaEntry.Sha256);

    private static async Task RestorePlannedMediaAsync(IGalleryStore galleryStore,
        SortedDictionary<int, List<(ImageRecord Record, BackupArchive.MediaEntry Entry, string Relative)>> restoresByArchiveIndex,
        IReadOnlyList<string> archivePaths, string staging, string destination, byte[] key)
    {
        foreach (var (archiveIndex, restores) in restoresByArchiveIndex)
        {
            var archivePath = archivePaths[archiveIndex];
            var archiveLength = new FileInfo(archivePath).Length;
            using var zipArchive = ZipFile.OpenRead(archivePath);
            foreach ((ImageRecord imageRecord, BackupArchive.MediaEntry mediaEntry, string relative) in restores)
            {
                var mediaPath = Path.Combine(staging, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(mediaPath)!);
                await BackupArchive.ExtractRequiredEntryAsync(zipArchive, BackupArchive.MediaBlobEntryName(mediaEntry.Sha256), mediaPath, archiveLength);
                if (await FileSha256.ComputeAsync(mediaPath) != mediaEntry.Sha256)
                    throw new CryptographicException("Encrypted backup media failed its integrity check.");
                var plaintext = await StoredMediaProcessor.ReadAsync(mediaPath, imageRecord.Id, key);
                CryptographicOperations.ZeroMemory(plaintext);
                await galleryStore.UpdateAsync(imageRecord with { StoredPath = Path.Combine(destination, relative) }, key);
            }
        }
    }
}
