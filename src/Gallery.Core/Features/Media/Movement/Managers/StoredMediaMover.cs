using Gallery.Core.Features.Media.Processors;
using Gallery.Core.Features.Media.Movement.Managers.Models;
using Gallery.Core.Features.Media.Movement.Managers.Processors;
using Gallery.Core.Features.Media.Movement.Managers.Validators;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Media.Movement.Managers;

internal sealed class StoredMediaMover(
    GalleryLifetime galleryLifetime, VaultSession vaultSession,
    Func<DriveFailureSnapshot?> captureFailure, Func<DriveFailureSnapshot?, Task> startAfterCommit)
{
    internal StoredMediaMover(GalleryLifetime galleryLifetime, VaultSession vaultSession, GalleryDriveQueue galleryDriveQueue)
        : this(galleryLifetime, vaultSession, galleryDriveQueue.CaptureFailure, galleryDriveQueue.StartAfterCommitAsync) { }

    public async Task MoveAsync(string id, string folder, string name)
    {
        StoredImageMoveValidator.ValidateName(name);
        var storedImageMoveDestination = StoredImageMover.NormalizeDestination(folder, name);
        StoredImageMoveValidator.ValidateDestination(storedImageMoveDestination);
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var driveFailureSnapshot = captureFailure();
        await MoveUnderGateAsync(galleryLifetime.Current.GalleryStore, id, storedImageMoveDestination, key.Bytes);
        await startAfterCommit(driveFailureSnapshot);
    }

    private static async Task MoveUnderGateAsync(
        IGalleryStore galleryStore, string id, StoredImageMoveDestination storedImageMoveDestination, byte[] key)
    {
        await galleryStore.Gate.WaitAsync();
        try
        {
            var imageRecord = await galleryStore.ReadRecordAsync(id, key);
            var target = StoredImageMover.TargetPath(imageRecord, storedImageMoveDestination);
            StoredImageMoveValidator.ValidateDifferentPath(imageRecord.StoredPath, target);
            await MoveStoredImageAsync(galleryStore, imageRecord, target, storedImageMoveDestination.Name, key);
        }
        finally { galleryStore.Gate.Release(); }
    }

    // The old copy is deleted by the drive queue after the catalog commits. Moving an image back onto a path
    // still queued for deletion cancels that delete and keeps the file instead of copying it again.
    private static async Task MoveStoredImageAsync(IGalleryStore galleryStore, ImageRecord record, string target, string newName, byte[] key)
    {
        var newDriveOperation = DriveOperationProcessor.Create(DriveOperationKind.DeleteFile, record.StoredPath, record.Id, key);
        var driveOperation = await galleryStore.FindUnfinishedDriveOperationAsync(
            DriveOperationKind.DeleteFile, DriveOperationProcessor.PathFingerprint(key, target), key);
        if (await ReconcileQueuedDestinationDeletionAsync(
                galleryStore, record, target, newName, key, newDriveOperation, driveOperation))
            return;

        var destinationImageRecord = StoredImageMover.CopyToDestination(record, target, newName);
        await CommitNewDestinationAsync(galleryStore, destinationImageRecord, target, key, newDriveOperation);
    }

    private static async Task<bool> ReconcileQueuedDestinationDeletionAsync(
        IGalleryStore galleryStore, ImageRecord imageRecord, string target, string newName, byte[] key,
        NewDriveOperation newDriveOperation, DriveOperation? driveOperation)
    {
        if (driveOperation is null) return false;
        if (driveOperation.ImageId == imageRecord.Id && File.Exists(target))
        {
            await StoredMediaProcessor.VerifyCiphertextAsync(target, imageRecord.Id, key);
            await galleryStore.UpdateImageAndEnqueueAsync(imageRecord with { StoredPath = target, Name = newName }, key,
                newDriveOperation, driveOperation.Sequence);
            return true;
        }
        if (await QueuedFileDeletion.IsUnownedAsync(galleryStore, driveOperation.ImageId, target, key))
        {
            await QueuedFileDeletion.DeleteUnownedFileAsync(galleryStore, driveOperation, target, key);
            await galleryStore.RemoveDriveOperationAsync(driveOperation.Sequence, key);
        }
        return false;
    }

    private static async Task CommitNewDestinationAsync(
        IGalleryStore galleryStore, ImageRecord imageRecord, string target, byte[] key, NewDriveOperation newDriveOperation)
    {
        try { await galleryStore.UpdateImageAndEnqueueAsync(imageRecord, key, newDriveOperation); }
        catch
        {
            StoredImageMover.RollBackCopiedDestination(target);
            throw;
        }
    }
}
