using Gallery.Core.Features.Curation;
using Gallery.Core.Features.Duplicates.Validators;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Core.Features.Duplicates;

internal sealed class GalleryDuplicates(DuplicateScanner duplicateScanner, GalleryRecordEditor galleryRecordEditor) : IGalleryDuplicates
{
    public Task<DuplicateScan?> CachedDuplicateScanAsync() => duplicateScanner.CachedDuplicateScanAsync();

    public Task<DuplicateScan> ScanDuplicatesAsync(IProgress<(int Completed, int Total)>? progress = null) =>
        duplicateScanner.ScanDuplicatesAsync(progress);

    public ImageRecord PickDuplicateKeeper(IEnumerable<ImageRecord> imageRecords) =>
        DuplicateRules.PickDuplicateKeeper(DuplicateCandidatesValidator.Validate(imageRecords));

    public HashSet<string> InitialDuplicateKeepers(IReadOnlyCollection<ImageRecord> duplicateImageRecords) =>
        DuplicateRules.InitialDuplicateKeepers(DuplicateCandidatesValidator.Validate(duplicateImageRecords));

    /// <summary>Unmarks the kept copies, marks the other copies for deletion, and returns the committed records.</summary>

    public Task<List<ImageRecord>> ApplyDuplicateDecisionAsync(IReadOnlyCollection<string> groupImageIds, IReadOnlySet<string> keeperImageIds) =>
        galleryRecordEditor.ApplyDuplicateDecisionAsync(groupImageIds, keeperImageIds);
}
