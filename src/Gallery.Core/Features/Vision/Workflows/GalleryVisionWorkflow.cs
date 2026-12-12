using System.Collections.Immutable;
using System.Text;
using Gallery.Core.Features.Collections;
using Gallery.Core.Features.Curation;
using Gallery.Core.Features.Media;
using Gallery.Core.Features.Tags;
using Gallery.Core.Features.Tags.CatalogStores;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vision.Endpoints;
using Gallery.Core.Features.Vision.Validators;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Core.Features.Vision.Workflows;

internal sealed class GalleryVisionWorkflow(
    GalleryLifetime galleryLifetime, VaultSession vaultSession, VisionManager? visionManager) : IGalleryVision
{
    [Flags]
    private enum VisionTagSources
    {
        None = 0,
        Existing = 1,
        Suggested = 2
    }

    private enum VisionApprovalMode
    {
        Full,
        TagsOnly
    }

    private const string VisionSettingsId = "vision-settings";
    private readonly SemaphoreSlim checkpointSessionGate = new(1, 1);
    private UnlockedVaultSession? checkpointGeneration;
    private VisionCheckpointSession? checkpointSession;

    private IGalleryStore galleryStore => galleryLifetime.Current.GalleryStore;

    public Task<IReadOnlyList<string>> GetVisionModelsAsync(VisionSettings visionSettings) =>
        RequiredVisionManager().GetModelsAsync(visionSettings);

    public async Task<(string Description, string Tags)> AnalyzeImageAsync(VisionSettings visionSettings, string imageData, CancellationToken cancellationToken = default)
    {
        var visionManager = RequiredVisionManager();
        IReadOnlyList<string> existingTagNames;
        using (var keyLease = vaultSession.AcquireUnlockedSession().Borrow())
            existingTagNames = await TagCatalogStore.LoadTagNamesAsync(galleryStore, keyLease.Bytes);
        cancellationToken.ThrowIfCancellationRequested();
        var result = await visionManager.AnalyzeImageAsync(visionSettings, imageData, existingTagNames, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return (result.Description, FilterVisionTags(result.Tags, existingTagNames, TagSources(visionSettings.UseExistingTags, visionSettings.SuggestNewTags)));
    }

    public async Task<MediaSet?> SuggestDestinationSetAsync(string collectionId, IEnumerable<string> mediaIds)
    {
        var unlockedVaultSession = vaultSession.AcquireUnlockedSession();
        var cancellationToken = unlockedVaultSession.RevocationToken;
        var suggestionInputs = await LoadSetSuggestionInputsAsync(unlockedVaultSession, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var collectionDefinition = RequireSuggestionCollection(suggestionInputs.Catalog, collectionId);
        var sets = FindSuggestionSets(suggestionInputs.Catalog, collectionId);
        var images = SelectSuggestionImages(suggestionInputs.Records, mediaIds);
        EnsureSuggestionInputsAreUsable(images, sets);
        var visionSettings = suggestionInputs.Settings;
        var suggestedId = await RequiredVisionManager().SuggestSetAsync(visionSettings.ForLane(visionSettings.GetLanes()[0]),
            collectionDefinition.Name, sets, images, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return FindSuggestedSet(sets, suggestedId);
    }

    private static CollectionDefinition RequireSuggestionCollection(CollectionCatalog collectionCatalog, string collectionId) =>
        CollectionOrganizer.RequireCollection(collectionCatalog, collectionId);

    private static MediaSet[] FindSuggestionSets(CollectionCatalog collectionCatalog, string collectionId) =>
        collectionCatalog.Sets.Where(mediaSet => mediaSet.CollectionId == collectionId).ToArray();

    private static ImageRecord[] SelectSuggestionImages(List<ImageRecord> imageRecords, IEnumerable<string> mediaIds)
    {
        var selectedMediaIds = mediaIds.ToHashSet();
        return imageRecords.Where(imageRecord => selectedMediaIds.Contains(imageRecord.Id)).ToArray();
    }

    private static void EnsureSuggestionInputsAreUsable(ImageRecord[] images, MediaSet[] sets)
    {
        if (images.Length == 0 || sets.Length == 0)
            throw new InvalidOperationException("Choose media and a collection with existing sets first.");
        if (images.All(imageRecord => string.IsNullOrWhiteSpace(imageRecord.Description) && string.IsNullOrWhiteSpace(imageRecord.Tags)))
            throw new InvalidOperationException("Analyze or tag the selected media first so the model has content to use.");
    }

    private async Task<(CollectionCatalog Catalog, List<ImageRecord> Records, VisionSettings Settings)> LoadSetSuggestionInputsAsync(
        UnlockedVaultSession unlockedVaultSession, CancellationToken cancellationToken)
    {
        // Location changes drain leases before publishing a replacement store.
        using var keyLease = unlockedVaultSession.Borrow();
        var galleryStore = this.galleryStore;
        await galleryStore.Gate.WaitAsync(cancellationToken);
        try
        {
            var collectionCatalog = await CollectionOrganizer.ReadCollectionsAsync(galleryStore, keyLease.Bytes);
            cancellationToken.ThrowIfCancellationRequested();
            var records = await galleryStore.ReadRecordsAsync(keyLease.Bytes);
            cancellationToken.ThrowIfCancellationRequested();
            var visionSettings = await galleryStore.ReadSettingsAsync<VisionSettings>(VisionSettingsId, VisionSettingsId, keyLease.Bytes) ?? new();
            return (collectionCatalog, records, visionSettings);
        }
        finally { galleryStore.Gate.Release(); }
    }

    private static MediaSet? FindSuggestedSet(MediaSet[] sets, string suggestedId) =>
        sets.FirstOrDefault(mediaSet => mediaSet.Id == suggestedId);

    public async Task<VisionSettings> LoadSettingsAsync()
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        return await galleryStore.ReadSettingsAsync<VisionSettings>(VisionSettingsId, VisionSettingsId, keyLease.Bytes) ?? new();
    }

    public async Task SaveSettingsAsync(VisionSettings visionSettings)
    {
        visionSettings = VisionSettingsValidator.ValidateAndNormalize(visionSettings);
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        await galleryStore.SaveSettingsAsync(visionSettings, VisionSettingsId, VisionSettingsId, keyLease.Bytes);
    }

    public async Task<VisionCheckpointSession> OpenVisionCheckpointAsync()
    {
        var generation = vaultSession.AcquireUnlockedSession();
        await checkpointSessionGate.WaitAsync(generation.RevocationToken);
        try
        {
            if (ReferenceEquals(checkpointGeneration, generation) && checkpointSession is not null) return checkpointSession;
            var galleryStore = this.galleryStore;
            var visionCheckpoint = await ReadVisionCheckpointAsync(generation, galleryStore);
            generation.RevocationToken.ThrowIfCancellationRequested();
            checkpointGeneration = generation;
            checkpointSession = CreateVisionCheckpointSession(generation, galleryStore, visionCheckpoint);
            return checkpointSession;
        }
        finally { checkpointSessionGate.Release(); }
    }

    private async Task<VisionCheckpoint> ReadVisionCheckpointAsync(UnlockedVaultSession unlockedVaultSession, IGalleryStore galleryStore)
    {
        await galleryStore.Gate.WaitAsync(unlockedVaultSession.RevocationToken);
        try
        {
            using var keyLease = unlockedVaultSession.Borrow();
            return await galleryStore.ReadSettingsAsync<VisionCheckpoint>(VisionCheckpoint.SettingId, VisionCheckpoint.SettingPurpose, keyLease.Bytes) ?? new();
        }
        finally { galleryStore.Gate.Release(); }
    }

    private VisionCheckpointSession CreateVisionCheckpointSession(UnlockedVaultSession unlockedVaultSession, IGalleryStore galleryStore, VisionCheckpoint visionCheckpoint) =>
        new(visionCheckpoint, unlockedVaultSession.RevocationToken,
            visionCheckpoint => SaveVisionCheckpointAsync(unlockedVaultSession, galleryStore, visionCheckpoint),
            (draft, visionCheckpoint) => ApproveVisionAsync(unlockedVaultSession, galleryStore, draft.Id, draft.Description, draft.Tags, draft.Model, draft.Analysis,
                draft.TagsOnly ? VisionApprovalMode.TagsOnly : VisionApprovalMode.Full,
                TagSources(draft.UseExistingTags, draft.SuggestNewTags), visionCheckpoint));

    private static async Task SaveVisionCheckpointAsync(UnlockedVaultSession unlockedVaultSession, IGalleryStore galleryStore, VisionCheckpoint visionCheckpoint)
    {
        await galleryStore.Gate.WaitAsync(unlockedVaultSession.RevocationToken);
        try
        {
            using var keyLease = unlockedVaultSession.Borrow();
            await galleryStore.SaveSettingsAsync(visionCheckpoint, VisionCheckpoint.SettingId, VisionCheckpoint.SettingPurpose, keyLease.Bytes);
        }
        finally { galleryStore.Gate.Release(); }
    }

    public async Task<VisionAnalysisResult> AnalyzeForDraftAsync(string id, VisionSettings visionSettings, CancellationToken cancellationToken = default)
    {
        var unlockedVaultSession = vaultSession.AcquireUnlockedSession();
        var galleryStore = this.galleryStore;
        using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, unlockedVaultSession.RevocationToken);
        using var keyLease = unlockedVaultSession.Borrow();
        var (imageRecord, existingTagNames) = await LoadDraftAnalysisInputsAsync(id, galleryStore, keyLease.Bytes, cancellationTokenSource.Token);
        cancellationTokenSource.Token.ThrowIfCancellationRequested();
        var preview = await GalleryMediaReader.ReadPreviewAsync(galleryStore, imageRecord, keyLease.Bytes, ImageResolution.Fit);
        cancellationTokenSource.Token.ThrowIfCancellationRequested();
        var visionAnalysisResult = await RequiredVisionManager().AnalyzeResultAsync(visionSettings, preview, existingTagNames, cancellationTokenSource.Token);
        cancellationTokenSource.Token.ThrowIfCancellationRequested();
        return EnrichDraftAnalysis(visionAnalysisResult, imageRecord, existingTagNames, visionSettings);
    }

    private static async Task<(ImageRecord Source, IReadOnlyList<string> Names)> LoadDraftAnalysisInputsAsync(
        string id, IGalleryStore galleryStore, byte[] key, CancellationToken cancellationToken)
    {
        var imageRecord = await galleryStore.ReadRecordAsync(id, key);
        await galleryStore.Gate.WaitAsync(cancellationToken);
        try { return (imageRecord, (await TagCatalogStore.ReadAsync(galleryStore, key)).Names); }
        finally { galleryStore.Gate.Release(); }
    }

    private static VisionAnalysisResult EnrichDraftAnalysis(VisionAnalysisResult visionAnalysisResult, ImageRecord imageRecord,
        IReadOnlyList<string> existingTagNames, VisionSettings visionSettings)
    {
        var tags = FilterVisionTags(visionAnalysisResult.Tags, existingTagNames, TagSources(visionSettings.UseExistingTags, visionSettings.SuggestNewTags));
        var warning = tags == visionAnalysisResult.Tags
            ? visionAnalysisResult.Warning
            : (visionAnalysisResult.Warning + " Tag assignments were filtered/canonicalized using the selected tag settings.").Trim();
        var analysis = visionAnalysisResult.VisionAnalysis is null ? null : visionAnalysisResult.VisionAnalysis with
        {
            ExistingTagCandidates = visionSettings.UseExistingTags ? existingTagNames.ToImmutableArray() : [],
            ImageInput = imageRecord.IsVideo ? "video-thumbnail" : "fit-preview",
            SourceContentHash = imageRecord.ContentSha256,
            SourceDescription = imageRecord.Description,
            PreviousRunId = imageRecord.VisionFacts?.RunId ?? "",
            Facts = visionAnalysisResult.VisionAnalysis.Facts with { SourceContentHash = imageRecord.ContentSha256 }
        };
        return visionAnalysisResult with { Tags = tags, Warning = warning, VisionAnalysis = analysis };
    }

    private static VisionTagSources TagSources(bool shouldUseExistingTags, bool shouldSuggestNewTags) =>
        (shouldUseExistingTags ? VisionTagSources.Existing : VisionTagSources.None)
        | (shouldSuggestNewTags ? VisionTagSources.Suggested : VisionTagSources.None);

    private static string FilterVisionTags(string tags, IReadOnlyList<string> canonicalTagNames, VisionTagSources tagSources)
    {
        var canonicalTagNamesByTagName = canonicalTagNames.ToDictionary(name => name, StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(tag => tag.Length <= 100 && !tag.Any(char.IsControl))
            .Where(tag => IsTagSourceAllowed(canonicalTagNamesByTagName, tag, tagSources))
            .Select(tag => canonicalTagNamesByTagName.GetValueOrDefault(tag, tag)).Distinct(StringComparer.OrdinalIgnoreCase).Take(100));
    }

    private static bool IsTagSourceAllowed(IReadOnlyDictionary<string, string> canonicalTagNamesByTagName,
        string tag, VisionTagSources tagSources) =>
        canonicalTagNamesByTagName.ContainsKey(tag)
            ? (tagSources & VisionTagSources.Existing) != 0
            : (tagSources & VisionTagSources.Suggested) != 0;

    public async Task<ImageRecord> ApproveVisionAsync(string id, string description, string tags, string model,
        VisionAnalysis? visionAnalysis, bool tagsOnly = false, bool shouldUseExistingTags = true, bool shouldSuggestNewTags = true)
    {
        var unlockedVaultSession = vaultSession.AcquireUnlockedSession();
        return await ApproveVisionAsync(unlockedVaultSession, galleryStore, id, description, tags, model, visionAnalysis,
            tagsOnly ? VisionApprovalMode.TagsOnly : VisionApprovalMode.Full, TagSources(shouldUseExistingTags, shouldSuggestNewTags), null);
    }

    private static async Task<ImageRecord> ApproveVisionAsync(UnlockedVaultSession unlockedVaultSession, IGalleryStore galleryStore,
        string id, string description, string tags, string model, VisionAnalysis? visionAnalysis,
        VisionApprovalMode approvalMode, VisionTagSources tagSources, VisionCheckpoint? visionCheckpoint)
    {
        using var keyLease = unlockedVaultSession.Borrow();
        await galleryStore.Gate.WaitAsync(unlockedVaultSession.RevocationToken);
        try
        {
            var record = await galleryStore.ReadRecordAsync(id, keyLease.Bytes);
            var catalog = await TagCatalogStore.ReadAsync(galleryStore, keyLease.Bytes);
            if (approvalMode == VisionApprovalMode.Full && visionAnalysis is not null && IsStaleAnalysis(record, visionAnalysis))
                throw new InvalidOperationException("This analysis is stale. The image, vision notes or accepted analysis changed. Analyze again before approval.");
            var approvedImageRecord = BuildApprovedRecord(record, description, tags, model, visionAnalysis, approvalMode, tagSources, catalog.Names);
            var approvedTagCatalog = BuildApprovedTagCatalog(catalog, approvedImageRecord);
            unlockedVaultSession.RevocationToken.ThrowIfCancellationRequested();
            await galleryStore.CommitVisionApprovalAsync(approvedImageRecord, approvedTagCatalog,
                approvalMode == VisionApprovalMode.Full ? visionAnalysis : null, visionCheckpoint, keyLease.Bytes);
            return approvedImageRecord;
        }
        finally { galleryStore.Gate.Release(); }
    }

    private static bool IsStaleAnalysis(ImageRecord imageRecord, VisionAnalysis visionAnalysis) =>
        imageRecord.ContentSha256 != visionAnalysis.SourceContentHash
        || imageRecord.Description != visionAnalysis.SourceDescription
        || (imageRecord.VisionFacts?.RunId ?? "") != visionAnalysis.PreviousRunId;

    private static ImageRecord BuildApprovedRecord(ImageRecord imageRecord, string description, string tags, string model,
        VisionAnalysis? visionAnalysis, VisionApprovalMode approvalMode, VisionTagSources tagSources, IReadOnlyList<string> tagNames)
    {
        var approvalIsTagsOnly = approvalMode == VisionApprovalMode.TagsOnly;
        var eligibleTags = FilterVisionTags(tags, tagNames, tagSources);
        return imageRecord with
        {
            Description = approvalIsTagsOnly || string.IsNullOrWhiteSpace(description) ? imageRecord.Description : description,
            Tags = LibraryRules.MergeTags(imageRecord.Tags, eligibleTags),
            AnalysisModel = approvalIsTagsOnly ? imageRecord.AnalysisModel : model,
            VisionFacts = !approvalIsTagsOnly && visionAnalysis is not null ? visionAnalysis.Facts : imageRecord.VisionFacts
        };
    }

    private static TagCatalog BuildApprovedTagCatalog(TagCatalog tagCatalog, ImageRecord imageRecord) =>
        new(TagCatalogStore.NormalizeTagNames(tagCatalog.Names.Concat(TagCatalogStore.TagsOf(imageRecord))));

    public async Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id)
    {
        var unlockedVaultSession = vaultSession.AcquireUnlockedSession();
        var galleryStore = this.galleryStore;
        using var keyLease = unlockedVaultSession.Borrow();
        await galleryStore.Gate.WaitAsync(unlockedVaultSession.RevocationToken);
        try
        {
            var imageRecord = await galleryStore.ReadRecordAsync(id, keyLease.Bytes);
            var visionAnalysis = await galleryStore.ReadVisionAnalysisAsync(id, keyLease.Bytes);
            unlockedVaultSession.RevocationToken.ThrowIfCancellationRequested();
            return visionAnalysis is not null && MatchesAcceptedAnalysis(imageRecord, visionAnalysis) ? visionAnalysis : null;
        }
        finally { galleryStore.Gate.Release(); }
    }

    private static bool MatchesAcceptedAnalysis(ImageRecord imageRecord, VisionAnalysis visionAnalysis) =>
        visionAnalysis.SourceContentHash == imageRecord.ContentSha256 && visionAnalysis.RunId == imageRecord.VisionFacts?.RunId;

    public async Task<ExportFile> ExportVisionAnalysisAsync(string id)
    {
        var visionAnalysis = await ReadVisionAnalysisAsync(id) ?? throw new InvalidOperationException("No accepted structured analysis is available.");
        return new($"{id}.analysis.json", "application/json", Encoding.UTF8.GetBytes(visionAnalysis.Json));
    }

    private VisionManager RequiredVisionManager() => visionManager
        ?? throw new InvalidOperationException("The vision manager is not configured.");
}
