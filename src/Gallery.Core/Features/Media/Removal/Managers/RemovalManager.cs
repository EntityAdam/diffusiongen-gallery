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

    public async Task<List<RemovalItem>> PrepareRemovalAsync(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var store = galleryLifetime.Current.GalleryStore;
        return await PrepareRemovalItemsAsync(store, ids, keyLease.Bytes);
    }

    public async Task RemoveAsync(IReadOnlyList<RemovalItem> removalItems,
        Action<RemovalResult>? reportRemoval)
    {
        ArgumentNullException.ThrowIfNull(removalItems);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        if (removalItems.Count == 0) throw new InvalidOperationException("Select marked media items to remove.");
        var distinctRemovalItems = removalItems.DistinctBy(removalItem => removalItem.Id).ToArray();
        var store = galleryLifetime.Current.GalleryStore;
        var failures = new List<Exception>();
        var receipts = new List<RemovalResult>(distinctRemovalItems.Length);
        var queueStartFailure = await RunWithRemovalGateAsync(store, async () =>
        {
            foreach (var removalItem in distinctRemovalItems)
            {
                try
                {
                    await RemoveOneAsync(store, removalItem.Id, keyLease.Bytes);
                    receipts.Add(new(removalItem.Id, true, null, null));
                }
                catch (GalleryRemovalException exception)
                {
                    failures.Add(exception);
                    var catalogEntryWasRemoved =
                        (bool)exception.ContextualDataByName.ValuesByName[CatalogEntryWasRemovedContextKey];
                    receipts.Add(new(removalItem.Id, catalogEntryWasRemoved, null,
                        new(removalItem.Id, exception.Message, exception)));
                }
            }
        });
        var observerFailures = DeliverRemovalReceipts(receipts, reportRemoval);
        if (CanRethrowQueueStartFailure(queueStartFailure, failures, observerFailures))
            ExceptionDispatchInfo.Throw(queueStartFailure);
        ThrowCombinedRemovalFailures(failures, observerFailures, queueStartFailure);
    }

    private static async Task<List<RemovalItem>> PrepareRemovalItemsAsync(IGalleryStore store, IEnumerable<string> ids, byte[] key)
    {
        var removalItems = new List<RemovalItem>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            removalItems.Add(await PrepareRemovalItemAsync(store, id, key));
        return removalItems;
    }

    private static async Task<RemovalItem> PrepareRemovalItemAsync(IGalleryStore store, string id, byte[] key)
    {
        var imageRecord = await store.ReadRecordAsync(id, key);
        if (!RemovalRules.CanRemove(imageRecord))
            throw new ImageNotMarkedForDeletionException($"'{imageRecord.Name}' (media item '{imageRecord.Id}') must be marked for deletion first.",
                LogEventGallery.PrepareRemoval, new ContextualData()
                .Add(ImageIdContextKey, imageRecord.Id).Add(ImageMarkedForDeletionContextKey, false));
        return new(id, imageRecord.Name);
    }

    private async Task<Exception?> RunWithRemovalGateAsync(IGalleryStore store, Func<Task> collectReceipts)
    {
        Exception? queueStartFailure = null;
        await store.Gate.WaitAsync();
        try
        {
            await collectReceipts();
        }
        finally
        {
            store.Gate.Release();
            // A prior unobserved queue fault must not hide receipts for removals that already committed.
            try { startDriveQueue(); }
            catch (Exception exception) { queueStartFailure = exception; }
        }
        return queueStartFailure;
    }

    private static bool CanRethrowQueueStartFailure(
        [NotNullWhen(true)] Exception? queueStartFailure,
        IReadOnlyCollection<Exception> failures, IReadOnlyCollection<Exception> observerFailures) =>
        queueStartFailure is not null && failures.Count == 0 && observerFailures.Count == 0;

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

    private static void ThrowCombinedRemovalFailures(IReadOnlyCollection<Exception> failures,
        IReadOnlyCollection<Exception> observerFailures, Exception? queueStartFailure)
    {
        if (failures.Count == 0 && observerFailures.Count == 0) return;
        var allFailures = failures.Concat(observerFailures)
            .Concat(queueStartFailure is null ? [] : [queueStartFailure]).ToArray();
        throw new AggregateException(
            $"Failed to completely remove {failures.Count} media item(s); {observerFailures.Count} receipt observer(s) failed" +
            (queueStartFailure is null ? "" : "; the drive queue could not restart") + ": " +
            string.Join(", ", allFailures.Select(failure => failure.Message)),
            allFailures);
    }

    private static async Task RemoveOneAsync(IGalleryStore store, string id, byte[] key)
    {
        try
        {
            var imageRecord = await store.ReadRecordAsync(id, key);
            EnsureMarkedForRemoval(imageRecord);
            await DeleteGalleryRecordAsync(store, imageRecord, key);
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
    private static Task DeleteGalleryRecordAsync(IGalleryStore store, ImageRecord imageRecord, byte[] key) =>
        store.DeleteImageAndEnqueueAsync(imageRecord.Id,
            DriveOperationProcessor.Create(DriveOperationKind.DeleteFile, imageRecord.StoredPath, imageRecord.Id, key), key);
}
