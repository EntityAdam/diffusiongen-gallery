using Gallery.Core.Models;

namespace Gallery.Core.Services;

/// <summary>Configures vision analysis, manages checkpoints, and applies suggestions.</summary>
public interface IGalleryVision
{
    Task<MediaSet?> SuggestDestinationSetAsync(string collectionId, IEnumerable<string> mediaIds);
    Task<VisionSettings> LoadSettingsAsync();
    Task SaveSettingsAsync(VisionSettings visionSettings);
    Task<VisionCheckpointSession> OpenVisionCheckpointAsync();
    Task<IReadOnlyList<string>> GetVisionModelsAsync(VisionSettings visionSettings);
    Task<(string Description, string Tags)> AnalyzeImageAsync(
        VisionSettings visionSettings, string imageData, CancellationToken cancellationToken = default);
    Task<VisionAnalysisResult> AnalyzeForDraftAsync(
        string id, VisionSettings visionSettings, CancellationToken cancellationToken = default);
    Task<ImageRecord> ApproveVisionAsync(string id, string description, string tags, string model,
        VisionAnalysis? visionAnalysis, bool tagsOnly = false, bool useExistingTags = true, bool suggestNewTags = true);
    Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id);
    Task<ExportFile> ExportVisionAnalysisAsync(string id);
}
