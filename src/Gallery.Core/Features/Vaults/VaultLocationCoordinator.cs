using Gallery.Core.Features.Media.Processors;
using System.Security.Cryptography;
using Gallery.Core.Features.Backups.Targets;
using Gallery.Core.Features.Backups;
using Gallery.Core.Features.Collections;
using Gallery.Core.Features.Media;
using Gallery.Core.Features.Settings;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Storage;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults.Publication;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Features.Files.Processors;
using GalleryLocation = Gallery.Core.Models.GalleryLocation;

namespace Gallery.Core.Features.Vaults;

internal sealed class VaultLocationCoordinator(
    GalleryLifetime galleryLifetime, VaultSession vaultSession, GalleryDriveQueue galleryDriveQueue, VaultSessionLockPolicy vaultSessionLockPolicy)
{
    private enum VaultSelectionMode { ExistingVault, NewVault }

    private const string CatalogFileName = GalleryStoreFactory.CatalogFileName;
    private const string VaultHeaderFileName = VaultStore.HeaderFileName;
    private const string VaultStagingDirectoryPrefix = ".vault-stage-";

    private IGalleryStore galleryStore => galleryLifetime.Current.GalleryStore;
    private VaultStore vaultStore => galleryLifetime.Current.VaultStore;
    private string VaultRoot => vaultStore.Root;
    private VaultHistory? history => galleryLifetime.History;

    public IReadOnlyList<GalleryLocation> KnownGalleryLocations
    {
        get
        {
            var roots = (history?.ReadGalleries() ?? []).Prepend(VaultRoot)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var galleryLocations = new List<GalleryLocation>();
            foreach (var root in roots)
            {
                try
                {
                    var vaultStore = new VaultStore(root);
                    if (vaultStore.Exists && File.Exists(Path.Combine(root, CatalogFileName)))
                        galleryLocations.Add(new(root, vaultStore.Name));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or System.Text.Json.JsonException or InvalidOperationException or ArgumentException) { }
            }
            return galleryLocations;
        }
    }

    private void EnsureActive() => ObjectDisposedException.ThrowIf(galleryLifetime.HasStartedDisposal, this);

    private async Task StopDriveAndDrainSessionAsync()
    {
        await galleryDriveQueue.StopAsync();
        await vaultSession.LockAndDrainAsync();
    }

    public Task OpenExistingVaultAsync(string directory) => SelectVaultAsync(directory, VaultSelectionMode.ExistingVault);
    public Task SelectNewVaultAsync(string directory) => SelectVaultAsync(directory, VaultSelectionMode.NewVault);

    private async Task SelectVaultAsync(string directory, VaultSelectionMode selectionMode)
    {
        var root = CatalogDirectoryRules.NormalizeVaultDirectory(directory);
        if (selectionMode == VaultSelectionMode.NewVault) CatalogDirectoryRules.RequireLocalCatalogDirectory(root);
        await galleryLifetime.Gate.WaitAsync();
        try
        {
            EnsureActive();
            if (StorageFileSystem.PathEquals(root, VaultRoot) && galleryLifetime.Current.VaultCheckout is not null)
            {
                if (selectionMode == VaultSelectionMode.NewVault)
                {
                    VaultCreationPublication.RecoverInterruptedCreation(root);
                    RequireEmptyDestination(root);
                }
                await StopDriveAndDrainSessionAsync();
                if (selectionMode == VaultSelectionMode.ExistingVault) history?.Save(root);
                return;
            }
            var vaultStore = new VaultStore(root);
            if (selectionMode == VaultSelectionMode.ExistingVault
                && (!vaultStore.Exists || !File.Exists(Path.Combine(root, CatalogFileName))))
                throw new InvalidOperationException("Select a gallery folder containing vault.json and gallery.db.");
            VaultCheckout? vaultCheckout = galleryLifetime.AcquireLocationCheckout(root);
            try
            {
                if (selectionMode == VaultSelectionMode.NewVault)
                {
                    VaultCreationPublication.RecoverInterruptedCreation(root);
                    RequireEmptyDestination(root);
                }
                await StopDriveAndDrainSessionAsync();
                EnsureActive();
                galleryLifetime.PublishLocation(galleryLifetime.StoreFactory.Create(root), vaultStore, vaultCheckout)?.Dispose();
                vaultCheckout = null; // The published location now owns the checkout, including on history-write failure.
                if (selectionMode == VaultSelectionMode.ExistingVault) history?.Save(root);
            }
            catch { vaultCheckout?.Dispose(); throw; }
        }
        finally { galleryLifetime.Gate.Release(); }
    }

    public async Task CloseVaultAsync()
    {
        await galleryLifetime.Gate.WaitAsync();
        try
        {
            try { await galleryDriveQueue.StopAsync(); }
            finally
            {
                await vaultSession.LockAndDrainAsync();
                galleryLifetime.ReleaseCheckout();
            }
        }
        finally { galleryLifetime.Gate.Release(); }
    }

    public Task MoveVaultAsync(string directory) => RelocateUnlockedVaultAsync(directory, StageVaultMoveAsync,
        destination => $"The gallery was moved to '{destination}', but old-location cleanup or history persistence failed. The verified destination is intact; inspect the original location before removing any remaining files.");

    private async Task<(IGalleryStore StagedStore, string StagingDirectory, Action CleanSource)> StageVaultMoveAsync(
        StagedLocation stagedLocation, byte[] key, Action<string> trackStagingDirectory)
    {
        var sourceRoot = VaultRoot;
        await QueuedFileDeletion.ReconcileOutstandingDeletesAsync(galleryStore, key);
        var imageRecords = await galleryStore.ReadRecordsAsync(key);
        var staging = CreateStagingDirectory(stagedLocation.Destination, VaultStagingDirectoryPrefix, trackStagingDirectory);
        await CopyCatalogToStageAsync(vaultStore, galleryStore, staging, key);
        var stagedStore = galleryLifetime.StoreFactory.Create(staging);
        await CopyVaultMediaToStageAsync(imageRecords, staging, stagedLocation.Destination, stagedStore, key);
        await ClearLocationSettingsAsync(stagedStore, key);
        return (stagedStore, staging, () => DeleteVaultData(sourceRoot, imageRecords, shouldIncludeUncataloguedMedia: false));
    }

    public async Task PurgeVaultAsync(string confirmation)
    {
        await galleryLifetime.Gate.WaitAsync();
        byte[]? key = null;
        try
        {
            if (confirmation != "PURGE")
                throw new InvalidOperationException("Type PURGE to confirm permanent destruction of this gallery.");
            galleryLifetime.EnsureCheckout();
            key = vaultSession.Key;
            await StopDriveAndDrainSessionAsync();
            var imageRecords = await ReadValidatedVaultRecordsAsync(key);
            DeleteVaultData(VaultRoot, imageRecords, shouldIncludeUncataloguedMedia: true);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            galleryLifetime.Gate.Release();
        }
    }

    private async Task<List<ImageRecord>> ReadValidatedVaultRecordsAsync(byte[] key)
    {
        await QueuedFileDeletion.ReconcileOutstandingDeletesAsync(galleryStore, key);
        var imageRecords = await galleryStore.ReadRecordsAsync(key);
        foreach (var imageRecord in imageRecords) ValidateMediaPath(imageRecord);
        return imageRecords;
    }

    /// <summary>Relocates only the encrypted catalog and header; all encrypted media stays at its existing paths.</summary>
    public Task RelocateCatalogAsync(string directory) => RelocateUnlockedVaultAsync(directory, StageCatalogRelocationAsync,
        destination => $"The local catalog is intact at '{destination}', but old catalog cleanup or history persistence failed. Media files were not moved.");

    private async Task<(IGalleryStore StagedStore, string StagingDirectory, Action CleanSource)> StageCatalogRelocationAsync(
        StagedLocation stagedLocation, byte[] key, Action<string> trackStagingDirectory)
    {
        var mediaDirectory = await GallerySettings.ReadMediaDirectoryAsync(galleryLifetime.Current, key);
        var sourceRoot = VaultRoot;
        var staging = CreateStagingDirectory(stagedLocation.Destination, ".catalog-stage-", trackStagingDirectory);
        await CopyCatalogToStageAsync(vaultStore, galleryStore, staging, key);
        var stagedStore = galleryLifetime.StoreFactory.Create(staging);
        await stagedStore.SaveSettingsAsync(new MediaStorageOptions { MediaDirectory = mediaDirectory },
            MediaStorageOptions.SettingId, MediaStorageOptions.SettingPurpose, key);
        await CollectionImporter.RelocateReceiptAsync(stagedStore, key, sourceRoot, stagedLocation.Destination);
        await stagedStore.DeleteSettingsAsync(key, StorageOverview.SettingId);
        var copiedImageRecords = await stagedStore.ReadRecordsAsync(key);
        var sourceImageRecords = await galleryStore.ReadRecordsAsync(key);
        if (!CatalogRecordsMatch(copiedImageRecords, sourceImageRecords))
            throw new IOException("The copied catalog did not match the original; relocation was stopped.");
        return (stagedStore, staging, () => DeleteCatalogFiles(sourceRoot));
    }

    private async Task RelocateUnlockedVaultAsync(string directory,
        Func<StagedLocation, byte[], Action<string>,
            Task<(IGalleryStore StagedStore, string StagingDirectory, Action CleanSource)>> prepare,
        Func<string, string> publishedFailureMessage)
    {
        var destination = CatalogDirectoryRules.NormalizeVaultDirectory(directory);
        CatalogDirectoryRules.RequireLocalCatalogDirectory(destination);
        await galleryLifetime.Gate.WaitAsync();
        byte[]? key = null;
        StagedLocation? stagedLocation = null;
        string? stagingDirectory = null;
        var shouldPreserveStagingDirectory = false;
        var lockRequestsAtStart = 0L;
        var locationWasActivated = false;
        try
        {
            galleryLifetime.EnsureCheckout();
            stagedLocation = AcquireStagedLocation(destination);
            lockRequestsAtStart = vaultSessionLockPolicy.ExplicitLockRequests;
            key = vaultSession.Key;
            await StopDriveAndDrainSessionAsync();

            IGalleryStore galleryStore;
            string staging;
            Action cleanSource;
            (galleryStore, staging, cleanSource) =
                await prepare(stagedLocation.Value, key, path => stagingDirectory = path);
            EnsureActive();
            await PublishStagedFilesAsync(staging, destination, galleryStore, key);
            stagedLocation = stagedLocation.Value with { FilesPublished = true };
            var (activatedLocation, retiredCheckout) = ActivatePublishedLocation(stagedLocation.Value);
            stagedLocation = activatedLocation;
            using var retiredSourceCheckout = retiredCheckout;
            locationWasActivated = true;
            history?.Save(destination);
            cleanSource();
        }
        catch (Exception exception)
        {
            shouldPreserveStagingDirectory = exception is StagedFilePublicationException;
            if (locationWasActivated)
                throw new IOException(publishedFailureMessage(destination), exception);
            if (stagedLocation?.FilesPublished == true)
                throw new IOException($"The verified gallery files were published to '{destination}', but the destination could not be activated. The source was not removed.", exception);
            vaultSessionLockPolicy.RestoreUnlockedSessionAfterFailure(key, lockRequestsAtStart);
            throw;
        }
        finally { FinishStagedLocation(stagedLocation, stagingDirectory, key, shouldPreserveStagingDirectory); }
    }

    internal static bool CatalogRecordsMatch(List<ImageRecord> copiedImageRecords, List<ImageRecord> sourceImageRecords)
    {
        if (copiedImageRecords.Count != sourceImageRecords.Count) return false;
        var orderedCopiedImageRecords = copiedImageRecords.OrderBy(imageRecord => imageRecord.Id).ToArray();
        var orderedSourceImageRecords = sourceImageRecords.OrderBy(imageRecord => imageRecord.Id).ToArray();
        for (var index = 0; index < orderedCopiedImageRecords.Length; index++)
        {
            var copiedRecord = orderedCopiedImageRecords[index];
            var sourceRecord = orderedSourceImageRecords[index];
            if (copiedRecord.Id != sourceRecord.Id
                || (copiedRecord with
                {
                    Collections = [],
                    LegacyCollections = [],
                    VisionFacts = null
                }) != (sourceRecord with { Collections = [], LegacyCollections = [], VisionFacts = null })
                || !ArraysMatch(copiedRecord.Collections, sourceRecord.Collections)
                || !ArraysMatch(copiedRecord.LegacyCollections, sourceRecord.LegacyCollections)
                || !VisionFactsMatch(copiedRecord.VisionFacts, sourceRecord.VisionFacts))
                return false;
        }
        return true;
    }

    private static bool VisionFactsMatch(VisionFacts? copied, VisionFacts? source)
    {
        if (copied is null || source is null) return copied is null && source is null;
        if (copied.RunId != source.RunId || copied.SourceContentHash != source.SourceContentHash
            || !ArraysMatch(copied.Relationships, source.Relationships)
            || copied.Entities.IsDefault != source.Entities.IsDefault)
            return false;
        if (copied.Entities.IsDefault) return true;
        if (copied.Entities.Length != source.Entities.Length) return false;

        for (var index = 0; index < copied.Entities.Length; index++)
        {
            var copiedEntity = copied.Entities[index];
            var sourceEntity = source.Entities[index];
            if (copiedEntity.Id != sourceEntity.Id || copiedEntity.Kind != sourceEntity.Kind
                || copiedEntity.Description != sourceEntity.Description
                || !ArraysMatch(copiedEntity.Attributes, sourceEntity.Attributes))
                return false;
        }
        return true;
    }

    private static bool ArraysMatch<T>(System.Collections.Immutable.ImmutableArray<T> copied,
        System.Collections.Immutable.ImmutableArray<T> source) where T : IEquatable<T> =>
        copied.IsDefault == source.IsDefault
        && (copied.IsDefault || copied.AsSpan().SequenceEqual(source.AsSpan()));

    internal async Task RestoreVaultFromTargetAsync(
        IBackupTarget backupTarget, string latestBackupName, string destinationDirectory,
        string credential, VaultCredentialKind vaultCredentialKind, string? name, string? sourceDirectory)
    {
        backupTarget.ValidateArchiveName(latestBackupName);
        if (vaultCredentialKind == VaultCredentialKind.RecoveryPhrase)
            credential = RecoveryPhraseValidator.Normalize(credential);
        var destination = CatalogDirectoryRules.NormalizeVaultDirectory(destinationDirectory);
        CatalogDirectoryRules.RequireLocalCatalogDirectory(destination);
        await galleryLifetime.Gate.WaitAsync();
        StagedLocation? stagedLocation = null;
        string? stagingDirectory = null;
        var shouldPreserveStagingDirectory = false;
        byte[]? key = null;
        try
        {
            EnsureActive();
            stagedLocation = AcquireStagedLocation(destination, sourceDirectory);
            var staging = CreateStagingDirectory(destination, VaultStagingDirectoryPrefix,
                path => stagingDirectory = path);
            IGalleryStore galleryStore;
            (galleryStore, key) = await BackupRestoreStaging.StageRestoreAsync(
                galleryLifetime.StoreFactory, backupTarget, latestBackupName, staging, destination, credential, vaultCredentialKind);
            await ClearLocationSettingsAsync(galleryStore, key);
            if (name is not null) await new VaultStore(staging).RenameVaultAsync(name);
            await StopDriveAndDrainSessionAsync();
            EnsureActive();
            await PublishStagedFilesAsync(staging, destination, galleryStore, key);
            stagedLocation = stagedLocation.Value with { FilesPublished = true };
            var (activatedLocation, retiredCheckout) = ActivatePublishedLocation(stagedLocation.Value);
            stagedLocation = activatedLocation;
            retiredCheckout?.Dispose();
            history?.Save(destination);
            // Restore returns to regular sign-in; credentials and plaintext never survive the operation.
        }
        catch (StagedFilePublicationException)
        {
            shouldPreserveStagingDirectory = true;
            throw;
        }
        finally { FinishStagedLocation(stagedLocation, stagingDirectory, key, shouldPreserveStagingDirectory); }
    }

    private static async Task CopyCatalogToStageAsync(
        VaultStore vaultStore, IGalleryCatalogSnapshots galleryCatalogSnapshots, string staging, byte[] key)
    {
        await vaultStore.CopyHeaderAsync(Path.Combine(staging, VaultHeaderFileName));
        await galleryCatalogSnapshots.CreateSnapshotAsync(Path.Combine(staging, CatalogFileName), key);
    }

    private static async Task CopyVaultMediaToStageAsync(IReadOnlyList<ImageRecord> imageRecords, string staging,
        string destination, IGalleryStore galleryStore, byte[] key)
    {
        foreach (var imageRecord in imageRecords)
        {
            ValidateMediaPath(imageRecord);
            var relative = StoredMediaProcessor.RelativePath(imageRecord);
            var target = Path.Combine(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(imageRecord.StoredPath, target, overwrite: false);
            if (await FileSha256.ComputeAsync(imageRecord.StoredPath) != await FileSha256.ComputeAsync(target))
                throw new IOException($"Media verification failed for '{imageRecord.Name}'. The source gallery was not removed.");
            await galleryStore.UpdateAsync(imageRecord with { StoredPath = Path.Combine(destination, relative) }, key);
        }
    }

    private StagedLocation AcquireStagedLocation(string destination, string? sourceDirectory = null)
    {
        RejectOverlappingDirectories(destination, VaultRoot);
        if (sourceDirectory is not null)
            RejectOverlappingDirectories(destination, Path.GetFullPath(sourceDirectory.Trim()));

        RequireEmptyDestination(destination);
        var vaultCheckout = galleryLifetime.AcquireLocationCheckout(destination);
        try
        {
            RequireEmptyDestination(destination);
            return new StagedLocation(destination, vaultCheckout, FilesPublished: false);
        }
        catch
        {
            vaultCheckout.Dispose();
            throw;
        }
    }

    private void FinishStagedLocation(StagedLocation? stagedLocation, string? stagingDirectory, byte[]? key,
        bool shouldPreserveStagingDirectory)
    {
        try
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            try { stagedLocation?.Checkout?.Dispose(); }
            finally
            {
                if (!shouldPreserveStagingDirectory) DeleteStagingDirectory(stagingDirectory);
            }
        }
        finally { galleryLifetime.Gate.Release(); }
    }

    internal static void DeleteStagingDirectory(string? stagingDirectory)
    {
        if (stagingDirectory is not null && Directory.Exists(stagingDirectory))
            Directory.Delete(stagingDirectory, recursive: true);
    }

    private static string CreateStagingDirectory(string destination, string prefix, Action<string> trackStagingDirectory)
    {
        var stagingDirectory = Path.Combine(destination, prefix + Guid.NewGuid().ToString("N"));
        trackStagingDirectory(stagingDirectory);
        Directory.CreateDirectory(stagingDirectory);
        return stagingDirectory;
    }

    private static async Task PublishStagedFilesAsync(string staging, string destination, IGalleryStore galleryStore, byte[] key)
    {
        await galleryStore.PrepareForPublicationAsync(key);
        PublishStagedFiles(staging, destination);
    }

    internal static void PublishStagedFiles(string staging, string destination,
        Action<string, string>? moveFileOrDirectory = null)
    {
        moveFileOrDirectory ??= MoveFileOrDirectory;
        var publishedEntryNames = new List<string>();
        try
        {
            foreach (var name in new[] { "images", CatalogFileName, VaultHeaderFileName })
            {
                var source = Path.Combine(staging, name);
                var target = Path.Combine(destination, name);
                if (!Directory.Exists(source) && !File.Exists(source)) continue;
                moveFileOrDirectory(source, target);
                publishedEntryNames.Add(name);
            }
        }
        catch (Exception exception)
        {
            var rollbackFailures = RollbackPublishedFiles(staging, destination, publishedEntryNames, moveFileOrDirectory);
            if (rollbackFailures.Count > 0)
                throw new StagedFilePublicationException(staging, exception, rollbackFailures);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
            throw;
        }
    }

    private static void MoveFileOrDirectory(string source, string destination)
    {
        if (Directory.Exists(source)) Directory.Move(source, destination);
        else File.Move(source, destination);
    }

    private static List<Exception> RollbackPublishedFiles(string staging, string destination, IEnumerable<string> publishedEntryNames,
        Action<string, string> moveFileOrDirectory)
    {
        var failures = new List<Exception>();
        foreach (var name in publishedEntryNames.Reverse())
        {
            var source = Path.Combine(destination, name);
            var target = Path.Combine(staging, name);
            try { moveFileOrDirectory(source, target); }
            catch (Exception exception) { failures.Add(exception); }
        }
        return failures;
    }

    private sealed class StagedFilePublicationException(
        string stagingDirectory, Exception exception, IReadOnlyList<Exception> rollbackFailures)
        : IOException($"Publishing staged files partially failed and rollback was incomplete. Staged data was retained at '{stagingDirectory}'.",
            new AggregateException("Publication and rollback failures.", [exception, .. rollbackFailures]));

    private static void RejectOverlappingDirectories(string destination, string source)
    {
        if (StorageFileSystem.IsPathWithin(destination, source) || StorageFileSystem.IsPathWithin(source, destination))
            throw new InvalidOperationException($"Destination '{destination}' overlaps the current gallery folder '{source}'; choose a separate destination.");
    }

    private static void RequireEmptyDestination(string directory)
    {
        if (File.Exists(directory) || Directory.Exists(directory) &&
            Directory.EnumerateFileSystemEntries(directory).Any(path => Path.GetFileName(path) != ".vault-checkout"))
            throw new InvalidOperationException($"Destination '{directory}' is not empty; choose a new or empty destination folder. Existing files will not be overwritten.");
    }

    private static void ValidateMediaPath(ImageRecord imageRecord)
    {
        var expectedEncryptedMediaExtension = imageRecord.IsVideo ? ".dmp4" : ".dpng";
        if (!string.Equals(Path.GetExtension(imageRecord.StoredPath), expectedEncryptedMediaExtension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unexpected encrypted media path for '{imageRecord.Name}'.");
        if (File.Exists(imageRecord.StoredPath) && File.GetAttributes(imageRecord.StoredPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Encrypted media cannot be a symbolic link.");
    }

    private static void DeleteVaultData(string root, IEnumerable<ImageRecord> imageRecords, bool shouldIncludeUncataloguedMedia)
    {
        var storedMediaPaths = imageRecords.Select(imageRecord => imageRecord.StoredPath).ToHashSet(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var imagesDirectory = Path.Combine(root, "images");
        if (shouldIncludeUncataloguedMedia && Directory.Exists(imagesDirectory))
        {
            var enumerationOptions = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(imagesDirectory, "*", enumerationOptions))
                if (Path.GetExtension(path) is ".dpng" or ".dmp4"
                    || path.Contains(GalleryDriveQueue.RemovalStagingMarker, StringComparison.Ordinal))
                    storedMediaPaths.Add(path);
        }
        foreach (var path in storedMediaPaths) File.Delete(path);
        if (Directory.Exists(imagesDirectory))
        {
            var enumerationOptions = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var directory in Directory.EnumerateDirectories(imagesDirectory, "*", enumerationOptions).OrderByDescending(path => path.Length))
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            if (!Directory.EnumerateFileSystemEntries(imagesDirectory).Any()) Directory.Delete(imagesDirectory);
        }
        DeleteCatalogFiles(root);
    }

    private static void DeleteCatalogFiles(string root)
    {
        // Delete the header last so a partial failure leaves an identifiable vault.
        foreach (var name in new[] { CatalogFileName + "-wal", CatalogFileName + "-shm", CatalogFileName, VaultHeaderFileName })
            File.Delete(Path.Combine(root, name));
    }

    // Queued drive work and the file index describe paths at the old location, so they never travel with a copy.
    private static async Task ClearLocationSettingsAsync(IGalleryStore galleryStore, byte[] key)
    {
        await galleryStore.DeleteSettingsAsync(key, StorageOverview.SettingId, MediaStorageIndex.SettingId, MediaStorageOptions.SettingId);
        await galleryStore.ClearDriveStateAsync(key);
        var storedBackupSettings = await galleryStore.ReadSettingsAsync<StoredBackupSettings>(StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, key);
        if (storedBackupSettings is not null)
            await galleryStore.SaveSettingsAsync(storedBackupSettings with { LastBackupName = null, LastBackupType = null },
                StoredBackupSettings.SettingId, StoredBackupSettings.SettingPurpose, key);
    }

    private (StagedLocation Location, VaultCheckout? RetiredCheckout) ActivatePublishedLocation(StagedLocation stagedLocation)
    {
        var destination = stagedLocation.Destination;
        var vaultCheckout = galleryLifetime.PublishLocation(
            galleryLifetime.StoreFactory.Create(destination), new VaultStore(destination), stagedLocation.Checkout);
        return (stagedLocation with { Checkout = null }, vaultCheckout);
    }

    private readonly record struct StagedLocation(string Destination, VaultCheckout? Checkout, bool FilesPublished);
}
