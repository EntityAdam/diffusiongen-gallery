using System.Security.Cryptography;
using Gallery.Core.Features.Files.Processors;
using Gallery.Core.Features.Media.Processors;
using Gallery.Core.Features.Settings;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Tags.CatalogStores;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Features.Vaults.Publication;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Collections;

internal sealed class CollectionSplitter(GalleryLifetime galleryLifetime, VaultSession vaultSession, GalleryDriveQueue galleryDriveQueue)
{
    internal async Task<CollectionSplitResult> SplitAsync(string collectionId, string directory, string passphrase,
        string confirmation, IProgress<CollectionSplitProgress>? progress)
    {
        VaultManager.ValidateCredentialConfirmation(passphrase, confirmation);
        VaultManager.ValidatePassphrase(passphrase);
        var unlockedVaultSession = vaultSession.AcquireUnlockedSession();
        using var key = unlockedVaultSession.Borrow();
        var location = galleryLifetime.Current;
        var galleryStore = location.GalleryStore;
        var previousDriveFailure = galleryDriveQueue.CaptureFailure();
        CollectionSplitResult collectionSplitResult;
        await galleryStore.Gate.WaitAsync(unlockedVaultSession.RevocationToken);
        try
        {
            var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, key.Bytes);
            var destination = ValidateDestination(directory, location.VaultStore.Root, mediaRoot);
            var catalog = await CollectionOrganizer.ReadCollectionsAsync(galleryStore, key.Bytes);
            var collection = CollectionOrganizer.RequireCollection(catalog, collectionId);
            var sets = catalog.Sets.Where(set => set.CollectionId == collectionId).ToArray();
            var setIds = sets.Select(set => set.Id).ToHashSet();
            var imageRecords = (await galleryStore.ReadRecordsAsync(key.Bytes))
                .Where(imageRecord => imageRecord.SetId is { } setId && setIds.Contains(setId)).ToArray();
            var remainingCatalog = new CollectionCatalog(catalog.Collections.Remove(collection),
                catalog.Sets.RemoveRange(sets), checked(catalog.Revision + 1));
            var imageRecordIds = imageRecords.Select(imageRecord => imageRecord.Id).ToArray();
            var deletions = imageRecords.Select(imageRecord =>
                DriveOperationProcessor.Create(DriveOperationKind.DeleteFile, imageRecord.StoredPath, imageRecord.Id, key.Bytes)).ToArray();

            var published = await CreateDestinationAsync(destination, passphrase, new([collection], [.. sets]), imageRecords,
                galleryStore, location.VaultStore.CatalogBackend, key.Bytes, unlockedVaultSession, progress);
            // Publication must precede source mutation. After publication always return the new credentials.
            try
            {
                using var vaultCheckout = VaultCheckout.Acquire(destination);
                if (!File.Exists(Path.Combine(destination, GalleryStoreFactory.CatalogFileName))
                    || !published.Header.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(destination, VaultStore.HeaderFileName))))
                    throw new IOException("The destination gallery changed before source cleanup.");
                await galleryStore.CommitCollectionRemovalAsync(remainingCatalog, imageRecordIds, deletions, key.Bytes);
                collectionSplitResult = new(destination, published.Recovery, imageRecords.Length, RemovedFromSource: true, Warning: null);
            }
            catch (Exception exception)
            {
                return new(destination, published.Recovery, imageRecords.Length, RemovedFromSource: false,
                    Warning: $"Source removal could not be confirmed. Check both galleries before retrying. {exception.Message}");
            }
        }
        finally { galleryStore.Gate.Release(); }

        if (collectionSplitResult.MediaCount > 0)
        {
            try { await galleryDriveQueue.StartAfterCommitAsync(previousDriveFailure); }
            catch (Exception exception)
            {
                collectionSplitResult = collectionSplitResult with { Warning = $"Source file cleanup is queued. Check Drive operations. {exception.Message}" };
            }
        }
        try
        {
            if (galleryLifetime.History?.Remember(collectionSplitResult.Directory) == false)
                throw new IOException("The known galleries list is unavailable.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var warning = $"The new gallery could not be added to the Galleries picker. Open it using the folder below. {exception.Message}";
            collectionSplitResult = collectionSplitResult with { Warning = collectionSplitResult.Warning is null ? warning : $"{collectionSplitResult.Warning} {warning}" };
        }
        return collectionSplitResult;
    }

    private async Task<(string Recovery, byte[] Header)> CreateDestinationAsync(string destination, string passphrase, CollectionCatalog collectionCatalog,
        ImageRecord[] imageRecords, IGalleryStore source, CatalogBackend catalogBackend, byte[] sourceKey,
        UnlockedVaultSession unlockedVaultSession, IProgress<CollectionSplitProgress>? progress)
    {
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, ".gallery-split-" + Guid.NewGuid().ToString("N"));
        unlockedVaultSession.RevocationToken.ThrowIfCancellationRequested();
        byte[]? destinationKey = null;
        try
        {
            progress?.Report(new(0, imageRecords.Length));
            var created = await new VaultStore(staging).CreateVaultAsync(passphrase, collectionCatalog.Collections[0].Name, catalogBackend);
            destinationKey = created.Key;
            var target = galleryLifetime.StoreFactory.Create(staging, catalogBackend);
            await target.InitializeAsync(destinationKey);
            var tagCatalog = new TagCatalog(TagCatalogStore.NormalizeTagNames(imageRecords.SelectMany(TagCatalogStore.TagsOf)));
            await using (await source.OpenOperationAsync(sourceKey))
            await using (await target.OpenOperationAsync(destinationKey))
            {
                await target.CommitCollectionCatalogAsync([], collectionCatalog, null, destinationKey);
                await target.CommitTagCatalogAsync([], tagCatalog, null, destinationKey);
                for (var index = 0; index < imageRecords.Length; index++)
                {
                    // Copying media counts as activity while preserving the ability to lock or close.
                    vaultSession.RecordActivity();
                    unlockedVaultSession.RevocationToken.ThrowIfCancellationRequested();
                    await CopyMediaAsync(source, target, imageRecords[index], staging, destination, tagCatalog, sourceKey, destinationKey);
                    if ((index + 1) % 25 == 0 || index + 1 == imageRecords.Length)
                        progress?.Report(new(index + 1, imageRecords.Length));
                }
                await target.PrepareForPublicationAsync(destinationKey);
            }
            var header = File.ReadAllBytes(Path.Combine(staging, VaultStore.HeaderFileName));
            unlockedVaultSession.RevocationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            return (created.Recovery, header);
        }
        finally
        {
            if (destinationKey is not null) CryptographicOperations.ZeroMemory(destinationKey);
            VaultCreationPublication.DeleteStaging(staging);
        }
    }

    private static async Task CopyMediaAsync(IGalleryStore source, IGalleryStore target, ImageRecord record,
        string staging, string destination, TagCatalog tagCatalog, byte[] sourceKey, byte[] destinationKey)
    {
        var relativePath = StoredMediaProcessor.RelativePath(record);
        var stagedPath = Path.Combine(staging, relativePath);
        await StoredMediaProcessor.CopyEncryptedAsync(record, record.Id, stagedPath, sourceKey, destinationKey);

        var destinationRecord = record with { StoredPath = Path.Combine(destination, relativePath) };
        using var thumbnail = await source.ReadThumbnailAsync(record.Id, sourceKey);
        await target.InsertAsync(destinationRecord, thumbnail, destinationKey);
        var analysis = await source.ReadVisionAnalysisAsync(record.Id, sourceKey);
        if (analysis is not null)
            await target.CommitVisionApprovalAsync(destinationRecord, tagCatalog, analysis, null, destinationKey);
    }

    private static string ValidateDestination(string directory, string sourceRoot, string mediaRoot)
    {
        if (!Path.IsPathFullyQualified(directory.Trim()))
            throw new InvalidOperationException("Enter a fully qualified path for the new gallery folder.");
        var destination = CatalogDirectoryRules.NormalizeVaultDirectory(directory);
        var parent = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException("The parent folder for the new gallery must already exist.");
        destination = Path.Combine(StorageFileSystem.ResolveDirectoryLinks(parent), Path.GetFileName(destination));
        CatalogDirectoryRules.RequireLocalCatalogDirectory(destination);
        if (StorageFileSystem.IsPathWithin(destination, StorageFileSystem.ResolveDirectoryLinks(sourceRoot))
            || StorageFileSystem.IsPathWithin(destination, StorageFileSystem.ResolveDirectoryLinks(Path.Combine(mediaRoot, "images"))))
            throw new InvalidOperationException("Choose a destination outside the source gallery and its encrypted media folder.");
        if (Path.Exists(destination) || new DirectoryInfo(destination).LinkTarget is not null)
            throw new IOException("The destination already exists. Enter a path for a new folder.");
        return destination;
    }
}
