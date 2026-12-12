using Gallery.Core.Models;

namespace Gallery.Core.Features.Curation;

internal static class LibraryRules
{
    public static ImageRecord ApplyEdit(ImageRecord storedImageRecord, ImageRecordEdit imageRecordEdit)
    {
        var candidateImageRecord = ApplyFields(storedImageRecord, imageRecordEdit);
        return ShouldMarkReviewed(storedImageRecord, candidateImageRecord)
            ? candidateImageRecord with { IsReviewed = true }
            : candidateImageRecord;
    }

    private static bool ShouldMarkReviewed(ImageRecord storedImageRecord, ImageRecord candidateImageRecord) =>
        (candidateImageRecord.Rating > 0 && candidateImageRecord.Rating != storedImageRecord.Rating)
        || (candidateImageRecord.IsMarkedForDeletion && !storedImageRecord.IsMarkedForDeletion);

    public static string MergeTags(string existingTags, string tagsToAdd) =>
        string.Join(", ", (existingTags + "," + tagsToAdd).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase));

    public static string RemoveTag(string existingTags, string tag) =>
        string.Join(", ", existingTags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(existingTag => !existingTag.Equals(tag.Trim(), StringComparison.OrdinalIgnoreCase)));

    public static ImageRecordEdit SetCuration(ImageRecordEdit imageRecordEdit, int? rating, bool? imageIsReviewed) =>
        imageRecordEdit with { Rating = rating ?? imageRecordEdit.Rating,
            IsReviewed = (rating is > 0) || (imageIsReviewed ?? imageRecordEdit.IsReviewed) };

    public static ImageRecordEdit SetDeletionMark(ImageRecordEdit imageRecordEdit, bool imageIsMarkedForDeletion) =>
        imageRecordEdit with
        {
            IsMarkedForDeletion = imageIsMarkedForDeletion,
            IsReviewed = imageIsMarkedForDeletion || imageRecordEdit.IsReviewed
        };
    private static ImageRecord ApplyFields(ImageRecord imageRecord, ImageRecordEdit imageRecordEdit) => imageRecord with
    {
        Description = imageRecordEdit.Description,
        UserDescription = imageRecordEdit.UserDescription,
        Tags = imageRecordEdit.Tags,
        AnalysisModel = imageRecordEdit.AnalysisModel,
        IsFavorite = imageRecordEdit.IsFavorite,
        IsMarkedForDeletion = imageRecordEdit.IsMarkedForDeletion,
        Collections = imageRecordEdit.Collections,
        Rating = imageRecordEdit.Rating,
        IsReviewed = imageRecordEdit.IsReviewed
    };
}
