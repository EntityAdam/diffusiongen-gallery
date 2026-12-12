using System.Data.Common;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Ingestion.Managers;

// The caller holds the catalog gate through deletion and both catalog writes.
internal sealed class OriginalSourceDeletionRecorder(IGalleryStore galleryStore, ImageRecord imageRecord,
    OriginalSourceDeletionMethod originalSourceDeletionMethod, byte[] key)
{
    internal OriginalSourceDeletion? State { get; private set; } = imageRecord.OriginalDeletion;
    internal bool SourceWasDeleted { get; private set; }
    private bool deletionWasRequestedByHandle;

    internal Task DeletePathAsync() => TrackAsync(() =>
        ImportSource.DeleteVerifiedPathAsync(imageRecord.SourcePath, imageRecord.Sha256, ConfirmAsync));

    internal async Task TrackAsync(Func<Task> delete)
    {
        await SaveAsync(new(originalSourceDeletionMethod, DeletedAt: null));
        try
        {
            await delete();
        }
        catch (Exception failure) when (!deletionWasRequestedByHandle && !SourceWasDeleted && File.Exists(imageRecord.SourcePath))
        {
            try { await SaveAsync(imageRecord.OriginalDeletion); }
            catch (Exception rollbackFailure)
            {
                throw new AggregateException("Original deletion failed and its pending catalog entry could not be cleared.",
                    failure, rollbackFailure);
            }
            throw;
        }
    }

    internal void MarkDeletionRequestedByHandle() => deletionWasRequestedByHandle = true;

    internal async Task ConfirmAsync()
    {
        SourceWasDeleted = true;
        try { await SaveAsync(new(originalSourceDeletionMethod, DateTimeOffset.UtcNow)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or GalleryException or DbException)
        {
            throw new IOException("The original was deleted, but the gallery could not confirm the deletion in its catalog.", exception);
        }
    }

    private async Task SaveAsync(OriginalSourceDeletion? originalSourceDeletion)
    {
        await galleryStore.UpdateAsync(imageRecord with { OriginalDeletion = originalSourceDeletion }, key);
        State = originalSourceDeletion;
    }
}
