using System.Security.Cryptography;
using Gallery.Core.Features.Files.Processors;
using Gallery.Core.Features.Media.Processors;
using Gallery.Core.Features.Settings;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Tags.CatalogStores;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Features.Vaults.Publication;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Collections;

internal sealed class CollectionSplitter(GalleryLifetime galleryLifetime, VaultSession vaultSession, GalleryDriveQueue driveQueue)
{
    internal async Task<CollectionSplitResult> SplitAsync(string collectionId, string directory, string passphrase,
        string confirmation, IProgress<CollectionSplitProgress>? progress)
    {
        VaultManager.ValidateCredentialConfirmation(passphrase, confirmation);
        VaultManager.ValidatePassphrase(passphrase);
        var generation = vaultSession.AcquireUnlockedSession();
        using var key = generation.Borrow();
        var location = galleryLifetime.Current;
        var store = location.GalleryStore;
        var previousDriveFailure = driveQueue.CaptureFailure();
        CollectionSplitResult result;
        await store.Gate.WaitAsync(generation.RevocationToken);
        try
        {
            var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(location, key.Bytes);
            var destination = ValidateDestination(directory, location.VaultStore.Root, mediaRoot);
            var catalog = await CollectionOrganizer.ReadCollectionsAsync(store, key.Bytes);
            var collection = CollectionOrganizer.RequireCollection(catalog, collectionId);
            var sets = catalog.Sets.Where(set => set.CollectionId == collectionId).ToArray();
            var setIds = sets.Select(set => set.Id).ToHashSet();
            var records = (await store.ReadRecordsAsync(key.Bytes))
                .Where(record => record.SetId is { } setId && setIds.Contains(setId)).ToArray();
            var remainingCatalog = new CollectionCatalog(catalog.Collections.Remove(collection),
                catalog.Sets.RemoveRange(sets), checked(catalog.Revision + 1));
            var ids = records.Select(record => record.Id).ToArray();
            var deletions = records.Select(record =>
                DriveOperationProcessor.Create(DriveOperationKind.DeleteFile, record.StoredPath, record.Id, key.Bytes)).ToArray();

            var published = await CreateDestinationAsync(destination, passphrase, new([collection], [.. sets]), records,
                store, location.VaultStore.CatalogBackend, key.Bytes, generation, progress);
            // Publication must precede source mutation. After publication always return the new credentials.
            try
            {
                using var destinationCheckout = VaultCheckout.Acquire(destination);
                if (!File.Exists(Path.Combine(destination, GalleryStoreFactory.CatalogFileName))
                    || !published.Header.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(destination, VaultStore.HeaderFileName))))
                    throw new IOException("The destination gallery changed before source cleanup.");
                await store.CommitCollectionSplitAsync(remainingCatalog, ids, deletions, key.Bytes);
                result = new(destination, published.Recovery, records.Length, RemovedFromSource: true, Warning: null);
            }
            catch (Exception exception)
            {
                return new(destination, published.Recovery, records.Length, RemovedFromSource: false,
                    Warning: $"Source removal could not be confirmed. Check both galleries before retrying. {exception.Message}");
            }
        }
        finally { store.Gate.Release(); }

        if (result.MediaCount > 0)
        {
            try { await driveQueue.StartAfterCommitAsync(previousDriveFailure); }
            catch (Exception exception)
            {
                result = result with { Warning = $"Source file cleanup is queued. Check Drive operations. {exception.Message}" };
            }
        }
        try
        {
            if (galleryLifetime.History?.Remember(result.Directory) == false)
                throw new IOException("The known galleries list is unavailable.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var warning = $"The new gallery could not be added to the Galleries picker. Open it using the folder below. {exception.Message}";
            result = result with { Warning = result.Warning is null ? warning : $"{result.Warning} {warning}" };
        }
        return result;
    }

    private async Task<(string Recovery, byte[] Header)> CreateDestinationAsync(string destination, string passphrase, CollectionCatalog catalog,
        ImageRecord[] records, IGalleryStore source, CatalogBackend backend, byte[] sourceKey,
        UnlockedVaultSession generation, IProgress<CollectionSplitProgress>? progress)
    {
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, ".gallery-split-" + Guid.NewGuid().ToString("N"));
        generation.RevocationToken.ThrowIfCancellationRequested();
        byte[]? destinationKey = null;
        try
        {
            progress?.Report(new(0, records.Length));
            var created = await new VaultStore(staging).CreateVaultAsync(passphrase, catalog.Collections[0].Name, backend);
            destinationKey = created.Key;
            var target = galleryLifetime.StoreFactory.Create(staging, backend);
            await target.InitializeAsync(destinationKey);
            var tags = new TagCatalog(TagCatalogStore.NormalizeTagNames(records.SelectMany(TagCatalogStore.TagsOf)));
            await using (await source.OpenOperationAsync(sourceKey))
            await using (await target.OpenOperationAsync(destinationKey))
            {
                await target.CommitCollectionCatalogAsync([], catalog, null, destinationKey);
                await target.CommitTagCatalogAsync([], tags, null, destinationKey);
                for (var index = 0; index < records.Length; index++)
                {
                    // Copying media counts as activity while preserving the ability to lock or close.
                    vaultSession.RecordActivity();
                    generation.RevocationToken.ThrowIfCancellationRequested();
                    await CopyMediaAsync(source, target, records[index], staging, destination, tags, sourceKey, destinationKey);
                    if ((index + 1) % 25 == 0 || index + 1 == records.Length)
                        progress?.Report(new(index + 1, records.Length));
                }
                await target.PrepareForPublicationAsync(destinationKey);
            }
            var header = File.ReadAllBytes(Path.Combine(staging, VaultStore.HeaderFileName));
            generation.RevocationToken.ThrowIfCancellationRequested();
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
        string staging, string destination, TagCatalog tags, byte[] sourceKey, byte[] destinationKey)
    {
        var relativePath = StoredMediaProcessor.RelativePath(record);
        var stagedPath = Path.Combine(staging, relativePath);
        var content = await StoredMediaProcessor.ReadAsync(record, sourceKey);
        byte[] encrypted;
        try { encrypted = VaultCrypto.Encrypt(content, destinationKey, $"image:{record.Id}"); }
        finally { CryptographicOperations.ZeroMemory(content); }
        Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
        await using (var file = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await file.WriteAsync(encrypted);
            file.Flush(flushToDisk: true);
        }
        await StoredMediaProcessor.VerifyCiphertextAsync(stagedPath, record.Id, destinationKey);

        var destinationRecord = record with { StoredPath = Path.Combine(destination, relativePath) };
        using var thumbnail = await source.ReadThumbnailAsync(record.Id, sourceKey);
        await target.InsertAsync(destinationRecord, thumbnail, destinationKey);
        var analysis = await source.ReadVisionAnalysisAsync(record.Id, sourceKey);
        if (analysis is not null)
            await target.CommitVisionApprovalAsync(destinationRecord, tags, analysis, null, destinationKey);
    }

    private static string ValidateDestination(string directory, string sourceRoot, string mediaRoot)
    {
        if (!Path.IsPathFullyQualified(directory.Trim()))
            throw new InvalidOperationException("Enter a fully qualified path for the new gallery folder.");
        var destination = CatalogDirectoryRules.NormalizeVaultDirectory(directory);
        var parent = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException("The parent folder for the new gallery must already exist.");
        destination = Path.Combine(ResolveDirectoryLinks(parent), Path.GetFileName(destination));
        CatalogDirectoryRules.RequireLocalCatalogDirectory(destination);
        if (StorageFileSystem.IsPathWithin(destination, ResolveDirectoryLinks(sourceRoot))
            || StorageFileSystem.IsPathWithin(destination, ResolveDirectoryLinks(Path.Combine(mediaRoot, "images"))))
            throw new InvalidOperationException("Choose a destination outside the source gallery and its encrypted media folder.");
        if (Path.Exists(destination) || new DirectoryInfo(destination).LinkTarget is not null)
            throw new IOException("The destination already exists. Enter a path for a new folder.");
        return destination;
    }

    private static string ResolveDirectoryLinks(string directory)
    {
        var current = new DirectoryInfo(directory);
        if (current.Parent is not { } parent) return current.FullName;
        var path = Path.Combine(ResolveDirectoryLinks(parent.FullName), current.Name);
        var info = new DirectoryInfo(path);
        var target = info.LinkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true);
        return target is null ? path : ResolveDirectoryLinks(target.FullName);
    }
}
