using System.Security.Cryptography;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Curation.Validators;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Core.Features.Curation;

internal sealed class GalleryRecordEditor(
    GalleryLifetime galleryLifetime, VaultSession vaultSession, IGalleryRecordTagCommitter galleryRecordTagCommitter) : IGalleryRecordEditor
{
    public ImageRecordEdit ApplyReviewDecision(ImageRecordEdit imageRecordEdit, ReviewAction reviewAction, int rating = 0)
    {
        ArgumentNullException.ThrowIfNull(imageRecordEdit);
        if (!Enum.IsDefined(reviewAction))
            throw new InvalidOperationException(
                $"Review action value {(int)reviewAction} is invalid; choose Keep, Favorite, MarkDeletion, or Rate.");
        if (HasInvalidReviewRating(reviewAction, rating))
            throw new InvalidOperationException($"Rating {rating} must be between 1 and 5.");
        return ReviewDecision.Apply(imageRecordEdit, reviewAction, rating);
    }

    public ReviewState CaptureReviewState(ImageRecord imageRecord)
    {
        ArgumentNullException.ThrowIfNull(imageRecord);
        return ReviewDecision.Capture(imageRecord);
    }

    public ReviewState CaptureReviewState(ImageRecordEdit imageRecordEdit)
    {
        ArgumentNullException.ThrowIfNull(imageRecordEdit);
        return ReviewDecision.Capture(imageRecordEdit);
    }

    public async Task<ImageRecord> RestoreReviewStateAsync(string id, ReviewState reviewState)
    {
        ArgumentNullException.ThrowIfNull(reviewState);
        ImageRecordEditValidator.ValidateRating(reviewState.Rating);
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        await galleryStore.Gate.WaitAsync();
        try
        {
            var image = await galleryStore.ReadRecordAsync(id, key.Bytes);
            var restored = ReviewDecision.Restore(image, reviewState);
            await galleryStore.UpdateAsync(restored, key.Bytes);
            return restored;
        }
        finally { galleryStore.Gate.Release(); }
    }

    public ImageRecordEdit SetCuration(ImageRecordEdit imageRecordEdit, int? rating, bool? imageIsReviewed)
    {
        ArgumentNullException.ThrowIfNull(imageRecordEdit);
        ImageRecordEditValidator.ValidateRating(rating);
        return LibraryRules.SetCuration(imageRecordEdit, rating, imageIsReviewed);
    }

    public ImageRecordEdit SetDeletionMark(ImageRecordEdit imageRecordEdit, bool imageIsMarkedForDeletion)
    {
        ArgumentNullException.ThrowIfNull(imageRecordEdit);
        return LibraryRules.SetDeletionMark(imageRecordEdit, imageIsMarkedForDeletion);
    }

    public ImageRecord ApplyEdit(ImageRecord imageRecord, Func<ImageRecordEdit, ImageRecordEdit> update)
    {
        ArgumentNullException.ThrowIfNull(imageRecord);
        ArgumentNullException.ThrowIfNull(update);
        var imageRecordEdit = update(new ImageRecordEdit(imageRecord));
        ImageRecordEditValidator.Validate(imageRecordEdit, imageRecord.Id);
        return LibraryRules.ApplyEdit(imageRecord, imageRecordEdit);
    }

    public async Task<ImageRecord> UpdateAsync(string id, Func<ImageRecordEdit, ImageRecordEdit> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        await galleryStore.Gate.WaitAsync();
        try { return await UpdateRecordAsync(galleryStore, id, update, key.Bytes); }
        finally { galleryStore.Gate.Release(); }
    }

    public async Task<List<ImageRecord>> UpdateManyAsync(IEnumerable<string> imageIds, Func<ImageRecordEdit, ImageRecordEdit> update)
    {
        ArgumentNullException.ThrowIfNull(imageIds);
        ArgumentNullException.ThrowIfNull(update);
        // Callbacks can mutate the caller's ID collection; capture the batch before invoking them.
        var uniqueImageIds = imageIds.Distinct(StringComparer.Ordinal).ToList();
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        await galleryStore.Gate.WaitAsync();
        try { return await UpdateBatchAsync(uniqueImageIds, id => UpdateRecordAsync(galleryStore, id, update, key.Bytes)); }
        finally { galleryStore.Gate.Release(); }
    }

    private async Task<ImageRecord> UpdateRecordAsync(IGalleryStore galleryStore, string imageId, Func<ImageRecordEdit, ImageRecordEdit> update, byte[] key)
    {
        var record = await galleryStore.ReadRecordAsync(imageId, key);
        var proposedRecord = ApplyEdit(record, update);
        if (proposedRecord == record) return record;
        // Placement is changed only by atomic hierarchy operations, never by legacy edit callbacks.
        if (!proposedRecord.Collections.SequenceEqual(record.Collections)
            && (record.SetId is not null || await galleryStore.ReadSettingsAsync<CollectionCatalog>(
                CollectionCatalog.SettingId, CollectionCatalog.SettingPurpose, key) is not null))
            throw new InvalidOperationException("Choose a destination set to change organization.");
        if (record.Tags == proposedRecord.Tags) await galleryStore.UpdateAsync(proposedRecord, key);
        else await galleryRecordTagCommitter.CommitEditedTagsAsync(galleryStore, record, proposedRecord, key);
        return proposedRecord;
    }

    /// <summary>Unmarks the kept copies, marks the other copies for deletion, and returns the committed records.</summary>
    public async Task<List<ImageRecord>> ApplyDuplicateDecisionAsync(IReadOnlyCollection<string> groupImageIds, IReadOnlySet<string> keeperImageIds)
    {
        ArgumentNullException.ThrowIfNull(groupImageIds);
        ArgumentNullException.ThrowIfNull(keeperImageIds);
        var capturedGroupImageIds = groupImageIds.ToArray();
        var validatedKeeperImageIds = ValidateDuplicateKeepers(capturedGroupImageIds, keeperImageIds);
        var uniqueGroupImageIds = capturedGroupImageIds.Distinct(StringComparer.Ordinal).ToArray();
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryStore = galleryLifetime.Current.GalleryStore;
        await galleryStore.Gate.WaitAsync();
        try
        {
            var groupRecords = new List<ImageRecord>(uniqueGroupImageIds.Length);
            var failures = new List<Exception>();
            foreach (var imageId in uniqueGroupImageIds)
            {
                try { groupRecords.Add(await galleryStore.ReadRecordAsync(imageId, key.Bytes)); }
                catch (Exception exception) when (exception is GalleryException or InvalidOperationException
                    or CryptographicException or IOException)
                {
                    failures.Add(new InvalidOperationException($"Could not update gallery record '{imageId}'.", exception));
                }
            }
            ThrowFailures(failures);

            var updatedRecords = groupRecords.Select(imageRecord =>
                ApplyEdit(imageRecord, imageRecordEdit => SetDeletionMark(imageRecordEdit, !validatedKeeperImageIds.Contains(imageRecord.Id)))).ToList();
            var changedRecords = updatedRecords.Where((imageRecord, index) => imageRecord != groupRecords[index]).ToArray();
            if (changedRecords.Length > 0) await galleryStore.UpdateRecordsAsync(changedRecords, key.Bytes);
            return updatedRecords;
        }
        finally { galleryStore.Gate.Release(); }
    }

    private static HashSet<string> ValidateDuplicateKeepers(string[] groupImageIds, IReadOnlySet<string> keeperImageIds)
    {
        if (keeperImageIds.Count == 0) throw new InvalidOperationException("Keep at least one media item in the group.");
        var groupImageIdSet = groupImageIds.ToHashSet(StringComparer.Ordinal);
        var invalidKeeperIds = keeperImageIds.Where(imageId => !groupImageIdSet.Contains(imageId)).ToArray();
        if (invalidKeeperIds.Length > 0)
            throw new InvalidOperationException(
                $"Kept media items [{string.Join(", ", invalidKeeperIds)}] must belong to the group. Valid media IDs: [{string.Join(", ", groupImageIds)}].");
        return keeperImageIds.ToHashSet(StringComparer.Ordinal);
    }

    private static bool HasInvalidReviewRating(ReviewAction reviewAction, int rating) =>
        reviewAction == ReviewAction.Rate && rating is < 1 or > 5;

    private static async Task<List<ImageRecord>> UpdateBatchAsync(
        IReadOnlyList<string> imageIds, Func<string, Task<ImageRecord>> update)
    {
        List<ImageRecord> records;
        List<Exception> failures;
        (records, failures) = await UpdateRecordsAsync(imageIds, update);
        ThrowFailures(failures);
        return records;
    }

    private static async Task<(List<ImageRecord> Records, List<Exception> Failures)> UpdateRecordsAsync(
        IReadOnlyList<string> imageIds, Func<string, Task<ImageRecord>> update)
    {
        var records = new List<ImageRecord>(imageIds.Count);
        var failures = new List<Exception>();
        foreach (var id in imageIds)
        {
            try { records.Add(await update(id)); }
            catch (Exception exception) when (exception is GalleryException or InvalidOperationException or CryptographicException or IOException)
            {
                failures.Add(new InvalidOperationException($"Could not update gallery record '{id}'.", exception));
            }
        }
        return (records, failures);
    }

    private static void ThrowFailures(List<Exception> failures)
    {
        if (failures.Count == 0) return;
        var summary = string.Join(", ", failures.Select(exception => exception.Message));
        throw new AggregateException($"Failed to update {failures.Count} gallery record(s): {summary}", failures);
    }

    public string MergeTags(string existing, string additions) => LibraryRules.MergeTags(existing, additions);

    public string RemoveTag(string existing, string tag) => LibraryRules.RemoveTag(existing, tag);
}
