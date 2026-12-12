using Gallery.Core.Models;

namespace Gallery.Core.Services;

/// <summary>Validates and persists changes to media metadata and review state.</summary>
public interface IGalleryRecordEditor
{
    ImageRecordEdit ApplyReviewDecision(ImageRecordEdit imageRecordEdit, ReviewAction action, int rating = 0);
    ReviewState CaptureReviewState(ImageRecord imageRecord);
    ReviewState CaptureReviewState(ImageRecordEdit imageRecordEdit);
    Task<ImageRecord> RestoreReviewStateAsync(string id, ReviewState state);
    ImageRecordEdit SetCuration(ImageRecordEdit imageRecordEdit, int? rating, bool? reviewed);
    ImageRecordEdit SetDeletionMark(ImageRecordEdit imageRecordEdit, bool markedForDeletion);
    ImageRecord ApplyEdit(ImageRecord imageRecord, Func<ImageRecordEdit, ImageRecordEdit> update);
    string MergeTags(string existing, string additions);
    string RemoveTag(string existing, string tag);
    Task<ImageRecord> UpdateAsync(string id, Func<ImageRecordEdit, ImageRecordEdit> update);
    Task<List<ImageRecord>> UpdateManyAsync(IEnumerable<string> ids, Func<ImageRecordEdit, ImageRecordEdit> update);
}
