using System.Buffers;
using Gallery.Core.Models;
using Gallery.Core.Services.Processors;

namespace Gallery.Core.Features.Browsing.Filtering;

internal static class GalleryFilterProcessor
{
    public static IEnumerable<ImageRecord> Filter(GalleryFilter galleryFilter, IEnumerable<ImageRecord> imageRecords,
        IReadOnlySet<string>? awaitingApprovalIds = null)
    {
        var tags = galleryFilter.CommaSeparatedTagNames.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var diffusionModel = galleryFilter.DiffusionModel?.Trim() ?? "";
        var searchCanCrossFields = galleryFilter.Search.Contains(' ');
        var matchingImages = imageRecords.Where(imageRecord =>
            Matches(galleryFilter, imageRecord, awaitingApprovalIds, tags, diffusionModel, searchCanCrossFields));
        return OrderImages(matchingImages, galleryFilter.Sort);
    }

    private static bool Matches(GalleryFilter galleryFilter, ImageRecord imageRecord,
        IReadOnlySet<string>? awaitingApprovalIds, string[] tags, string diffusionModel, bool searchCanCrossFields) =>
        MatchesRecordProperties(galleryFilter, imageRecord)
        && MatchesAnalysisState(galleryFilter, imageRecord, awaitingApprovalIds)
        && MatchesImportDate(galleryFilter, imageRecord)
        && MatchesSearchText(galleryFilter.Search, imageRecord, searchCanCrossFields)
        && (galleryFilter.Collection.Length == 0 || imageRecord.Collections.Contains(galleryFilter.Collection, StringComparer.OrdinalIgnoreCase))
        && (galleryFilter.Model.Length == 0 || imageRecord.AnalysisModel.Contains(galleryFilter.Model, StringComparison.OrdinalIgnoreCase))
        && (diffusionModel.Length == 0 || imageRecord.Generation?.Model.Contains(diffusionModel, StringComparison.OrdinalIgnoreCase) == true)
        && MatchesFolder(galleryFilter, imageRecord)
        && MatchesTags(tags, imageRecord)
        && StructuredVision.Matches(imageRecord.VisionFacts, imageRecord.ContentSha256, galleryFilter.Vision);

    private static bool MatchesRecordProperties(GalleryFilter galleryFilter, ImageRecord imageRecord) =>
        (galleryFilter.Deletion == GalleryFilter.AnyValue || imageRecord.IsMarkedForDeletion == (galleryFilter.Deletion == "marked"))
        && (!galleryFilter.IncludesFavoritesOnly || imageRecord.IsFavorite)
        && imageRecord.Rating >= galleryFilter.MinRating
        && (galleryFilter.Review == GalleryFilter.AnyValue || imageRecord.IsReviewed == (galleryFilter.Review == "reviewed"))
        && (galleryFilter.Media == GalleryFilter.AnyValue || imageRecord.MediaType == galleryFilter.Media)
        && imageRecord.Width >= galleryFilter.MinWidth && imageRecord.Height >= galleryFilter.MinHeight
        && MatchesOrientation(galleryFilter, imageRecord)
        && (!galleryFilter.IncludesUnorganizedOnly || imageRecord.Collections.IsEmpty)
        && (galleryFilter.Prompt.Length == 0 || imageRecord.Prompt == galleryFilter.Prompt);

    private static bool MatchesImportDate(GalleryFilter galleryFilter, ImageRecord imageRecord)
    {
        var from = galleryFilter.From;
        var to = galleryFilter.To;
        if (from is null && to is null) return true;

        var importedDate = imageRecord.ImportedAt.LocalDateTime.Date;
        return (from is null || importedDate >= from.Value.Date)
            && (to is null || importedDate <= to.Value.Date);
    }

    private static bool MatchesSearchText(string search, ImageRecord imageRecord, bool searchCanCrossFields)
    {
        if (search.Length == 0) return true;

        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (searchCanCrossFields)
            return MatchesSearchPhrase(search, imageRecord);

        return imageRecord.Name?.Contains(search, comparison) == true
            || imageRecord.OriginalName?.Contains(search, comparison) == true
            || imageRecord.Description?.Contains(search, comparison) == true
            || imageRecord.UserDescription?.Contains(search, comparison) == true
            || imageRecord.Tags?.Contains(search, comparison) == true
            || imageRecord.Metadata?.Contains(search, comparison) == true;
    }

    private static bool MatchesSearchPhrase(ReadOnlySpan<char> search, ImageRecord imageRecord)
    {
        ReadOnlySpan<string?> fields =
            [imageRecord.Name, imageRecord.OriginalName, imageRecord.Metadata, imageRecord.Description, imageRecord.UserDescription, imageRecord.Tags];
        long joinedLength = fields.Length - 1;
        foreach (var field in fields)
            joinedLength += field?.Length ?? 0;
        if (search.Length > joinedLength) return false;

        // A boundary match starts in the last search.Length - 1 characters of a field or at the separator.
        // Reserve one extra character at each end so the window can include whole surrogate pairs.
        var windowLength = (int)Math.Min(joinedLength, 2L * search.Length + 1);
        char[]? rented = null;
        Span<char> window = windowLength <= 256
            ? stackalloc char[windowLength]
            : (rented = ArrayPool<char>.Shared.Rent(windowLength)).AsSpan(0, windowLength);
        try
        {
            for (var index = 0; index < fields.Length - 1; index++)
            {
                var field = fields[index].AsSpan();
                if (field.Contains(search, StringComparison.OrdinalIgnoreCase)) return true;

                var start = Math.Max(0, field.Length - (search.Length - 1));
                if (start > 0 && start < field.Length && char.IsSurrogatePair(field[start - 1], field[start]))
                    start--;

                var tail = field[start..];
                tail.CopyTo(window);
                var length = tail.Length;
                var remaining = search.Length;
                for (var next = index + 1; next < fields.Length && remaining > 0; next++)
                {
                    window[length++] = ' ';
                    remaining--;
                    var nextField = fields[next].AsSpan();
                    var prefixLength = Math.Min(remaining, nextField.Length);
                    if (prefixLength > 0 && prefixLength < nextField.Length
                        && char.IsSurrogatePair(nextField[prefixLength - 1], nextField[prefixLength]))
                        prefixLength++;

                    nextField[..prefixLength].CopyTo(window[length..]);
                    length += prefixLength;
                    remaining -= prefixLength;
                }

                if (window[..length].Contains(search, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return fields[^1].AsSpan().Contains(search, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (rented is not null)
            {
                window.Clear();
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static bool MatchesFolder(GalleryFilter galleryFilter, ImageRecord imageRecord) =>
        galleryFilter.Folder.Length == 0 || imageRecord.SourceFolder.Contains(galleryFilter.Folder, StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(imageRecord.StoredPath)?.Contains(galleryFilter.Folder, StringComparison.OrdinalIgnoreCase) == true;

    private static bool MatchesTags(string[] tags, ImageRecord imageRecord) =>
        tags.Length == 0 || tags.All(imageRecord.Tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase).Contains);

    private static bool MatchesAnalysisState(GalleryFilter galleryFilter, ImageRecord imageRecord,
        IReadOnlySet<string>? awaitingApprovalIds) =>
        galleryFilter.Analysis == GalleryFilter.AnyValue
        || (galleryFilter.Analysis == GalleryFilter.AwaitingApproval
            ? awaitingApprovalIds?.Contains(imageRecord.Id) == true
            : (imageRecord.Description.Length > 0) == (galleryFilter.Analysis == "analyzed"));

    private static bool MatchesOrientation(GalleryFilter galleryFilter, ImageRecord imageRecord) =>
        galleryFilter.Orientation == GalleryFilter.AnyValue
        || galleryFilter.Orientation == "square" && imageRecord.Width == imageRecord.Height
        || galleryFilter.Orientation == "landscape" && imageRecord.Width > imageRecord.Height
        || galleryFilter.Orientation == "portrait" && imageRecord.Height > imageRecord.Width;

    private static IEnumerable<ImageRecord> OrderImages(IEnumerable<ImageRecord> filteredImages, string sort) => sort switch
    {
        "oldest" => filteredImages.OrderBy(imageRecord => imageRecord.ImportedAt),
        "name" => filteredImages.OrderBy(imageRecord => imageRecord.Name, StringComparer.OrdinalIgnoreCase),
        "size" => filteredImages.OrderByDescending(imageRecord => imageRecord.OriginalBytes),
        "rating" => filteredImages.OrderByDescending(imageRecord => imageRecord.Rating).ThenByDescending(imageRecord => imageRecord.ImportedAt),
        _ => filteredImages.OrderByDescending(imageRecord => imageRecord.ImportedAt)
    };
}
