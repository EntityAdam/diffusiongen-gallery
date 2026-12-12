using Gallery.Core.Features.Media.Removal.Managers.Validators;
using Gallery.Core.Features.Media.Removal.Managers.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Features.Diagnostics.Models;

namespace Gallery.Core.Features.Media.Removal.Managers;

internal sealed class RemovalManager(GalleryLifetime galleryLifetime, VaultSession vaultSession, Action startDriveQueue)
{
    private const string ImageIdContextKey = "Image.Id";
    private const string ImageMarkedForDeletionContextKey = "Image.MarkedForDeletion";
    private const string CatalogEntryWasRemovedContextKey = "Gallery.CatalogRemoved";

    public async Task<List<RemovalItem>> PrepareRemovalAsync(IEnumerable<string> imageIds)
    {
        ArgumentNullException.ThrowIfNull(imageIds);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        return await PrepareRemovalItemsAsync(galleryStore, imageIds, keyLease.Bytes);
    }

    public async Task RemoveAsync(IReadOnlyList<RemovalItem> removalItems,
        Action<RemovalResult>? reportRemoval)
    {
        ArgumentNullException.ThrowIfNull(removalItems);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        if (removalItems.Count == 0) throw new InvalidOperationException("Select marked media items to remove.");
        var distinctRemovalItems = removalItems.DistinctBy(removalItem => removalItem.Id).ToArray();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        var removalFailures = new List<Exception>();
        var receipts = new List<RemovalResult>(distinctRemovalItems.Length);
        var queueStartFailure = await RunWithRemovalGateAsync(galleryStore, async () =>
        {
            foreach (var removalItem in distinctRemovalItems)
            {
                try
                {
                    await RemoveOneAsync(galleryStore, removalItem.Id, keyLease.Bytes);
                    receipts.Add(new(removalItem.Id, true, null, null));
                }
                catch (GalleryRemovalException galleryRemovalException)
                {
                    removalFailures.Add(galleryRemovalException);
                    var catalogEntryWasRemoved =
                        (bool)galleryRemovalException.ContextualDataByName.ValuesByName[CatalogEntryWasRemovedContextKey];
                    receipts.Add(new(removalItem.Id, catalogEntryWasRemoved, null,
                        new(removalItem.Id, galleryRemovalException.Message, galleryRemovalException)));
                }
            }
        });
        var observerFailures = DeliverRemovalReceipts(receipts, reportRemoval);
        if (CanRethrowQueueStartFailure(queueStartFailure, removalFailures, observerFailures))
            ExceptionDispatchInfo.Throw(queueStartFailure);
        ThrowCombinedRemovalFailures(removalFailures, observerFailures, queueStartFailure);
    }

    private static async Task<List<RemovalItem>> PrepareRemovalItemsAsync(IGalleryStore galleryStore, IEnumerable<string> imageIds, byte[] key)
    {
        var removalItems = new List<RemovalItem>();
        foreach (var id in imageIds.Distinct(StringComparer.Ordinal))
            removalItems.Add(await PrepareRemovalItemAsync(galleryStore, id, key));
        return removalItems;
    }

    private static async Task<RemovalItem> PrepareRemovalItemAsync(IGalleryStore galleryStore, string id, byte[] key)
    {
        var imageRecord = await galleryStore.ReadRecordAsync(id, key);
        if (!RemovalRules.CanRemove(imageRecord))
            throw new ImageNotMarkedForDeletionException($"'{imageRecord.Name}' (media item '{imageRecord.Id}') must be marked for deletion first.",
                LogEventGallery.PrepareRemoval, new ContextualData()
                .Add(ImageIdContextKey, imageRecord.Id).Add(ImageMarkedForDeletionContextKey, false));
        return new(id, imageRecord.Name);
    }

    private async Task<Exception?> RunWithRemovalGateAsync(IGalleryStore galleryStore, Func<Task> collectReceipts)
    {
        Exception? queueStartFailure = null;
        await galleryStore.Gate.WaitAsync();
        try
        {
            await collectReceipts();
        }
        finally
        {
            galleryStore.Gate.Release();
            // A prior unobserved queue fault must not hide receipts for removals that already committed.
            try { startDriveQueue(); }
            catch (Exception exception) { queueStartFailure = exception; }
        }
        return queueStartFailure;
    }

    private static bool CanRethrowQueueStartFailure(
        [NotNullWhen(true)] Exception? queueStartFailure,
        IReadOnlyCollection<Exception> removalFailures, IReadOnlyCollection<Exception> observerFailures) =>
        queueStartFailure is not null && removalFailures.Count == 0 && observerFailures.Count == 0;

    private static List<Exception> DeliverRemovalReceipts(
        IEnumerable<RemovalResult> removalResults, Action<RemovalResult>? reportRemoval)
    {
        var observerFailures = new List<Exception>();
        foreach (var removalResult in removalResults)
        {
            try { reportRemoval?.Invoke(removalResult); }
            catch (Exception exception) { observerFailures.Add(exception); }
        }
        return observerFailures;
    }

    private static void ThrowCombinedRemovalFailures(IReadOnlyCollection<Exception> removalFailures,
        IReadOnlyCollection<Exception> observerFailures, Exception? queueStartFailure)
    {
        if (removalFailures.Count == 0 && observerFailures.Count == 0) return;
        var allFailures = removalFailures.Concat(observerFailures)
            .Concat(queueStartFailure is null ? [] : [queueStartFailure]).ToArray();
        throw new AggregateException(
            $"Failed to completely remove {removalFailures.Count} media item(s); {observerFailures.Count} receipt observer(s) failed" +
            (queueStartFailure is null ? "" : "; the drive queue could not restart") + ": " +
            string.Join(", ", allFailures.Select(failure => failure.Message)),
            allFailures);
    }

    private static async Task RemoveOneAsync(IGalleryStore galleryStore, string id, byte[] key)
    {
        try
        {
            var imageRecord = await galleryStore.ReadRecordAsync(id, key);
            EnsureMarkedForRemoval(imageRecord);
            await DeleteGalleryRecordAsync(galleryStore, imageRecord, key);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or GalleryException or CryptographicException
            or System.Data.Common.DbException or CatalogStorageException)
        {
            throw new GalleryRemovalException($"Could not remove media item '{id}': {exception.Message}",
                new RemovalFailureLogEvent(), new ContextualData()
                    .Add(ImageIdContextKey, id).Add(CatalogEntryWasRemovedContextKey, false), exception);
        }
    }

    private static void EnsureMarkedForRemoval(ImageRecord imageRecord)
    {
        if (!RemovalRules.CanRemove(imageRecord))
            throw new ImageNotMarkedForDeletionException($"Media item '{imageRecord.Id}' is no longer marked for deletion.",
                LogEventGallery.RemoveImage, new ContextualData()
                .Add(ImageIdContextKey, imageRecord.Id).Add(ImageMarkedForDeletionContextKey, false));
    }

    // The catalog row and the queued ciphertext delete commit together; the drive queue deletes the file.
    private static Task DeleteGalleryRecordAsync(IGalleryStore galleryStore, ImageRecord imageRecord, byte[] key) =>
        galleryStore.DeleteImageAndEnqueueAsync(imageRecord.Id,
            DriveOperationProcessor.Create(DriveOperationKind.DeleteFile, imageRecord.StoredPath, imageRecord.Id, key), key);
}
