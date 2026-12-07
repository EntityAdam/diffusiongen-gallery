using System.Data.Common;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Ingestion.Managers;

// The caller holds the catalog gate through deletion and both catalog writes.
internal sealed class OriginalSourceDeletionRecorder(IGalleryStore store, ImageRecord record,
    OriginalSourceDeletionMethod method, byte[] key)
{
    internal OriginalSourceDeletion? State { get; private set; } = record.OriginalDeletion;
    internal bool SourceWasDeleted { get; private set; }
    private bool deletionRequestedByHandle;

    internal Task DeletePathAsync() => TrackAsync(() =>
        ImportSource.DeleteVerifiedPathAsync(record.SourcePath, record.Sha256, ConfirmAsync));

    internal async Task TrackAsync(Func<Task> delete)
    {
        await SaveAsync(new(method, DeletedAt: null));
        try
        {
            await delete();
        }
        catch (Exception failure) when (!deletionRequestedByHandle && !SourceWasDeleted && File.Exists(record.SourcePath))
        {
            try { await SaveAsync(record.OriginalDeletion); }
            catch (Exception rollbackFailure)
            {
                throw new AggregateException("Original deletion failed and its pending catalog entry could not be cleared.",
                    failure, rollbackFailure);
            }
            throw;
        }
    }

    internal void MarkDeletionRequestedByHandle() => deletionRequestedByHandle = true;

    internal async Task ConfirmAsync()
    {
        SourceWasDeleted = true;
        try { await SaveAsync(new(method, DateTimeOffset.UtcNow)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or GalleryException or DbException)
        {
            throw new IOException("The original was deleted, but the gallery could not confirm the deletion in its catalog.", exception);
        }
    }

    private async Task SaveAsync(OriginalSourceDeletion? deletion)
    {
        await store.UpdateAsync(record with { OriginalDeletion = deletion }, key);
        State = deletion;
    }
}
