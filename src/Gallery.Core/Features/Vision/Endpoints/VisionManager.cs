using Gallery.Core.Models;

namespace Gallery.Core.Features.Vision.Endpoints;

internal sealed class VisionManager(HttpClient httpClient)
{
    public Task<IReadOnlyList<string>> GetModelsAsync(VisionSettings visionSettings) =>
        CreateGateway(visionSettings).GetModelsAsync(visionSettings.RequestTimeoutSeconds);

    public Task<(string Description, string Tags)> AnalyzeImageAsync(VisionSettings visionSettings, string imageData, IReadOnlyList<string>? existingTags = null, CancellationToken cancellationToken = default) =>
        CreateGateway(visionSettings).AnalyzeImageAsync(visionSettings.Model, visionSettings.RequestTimeoutSeconds, imageData, existingTags, cancellationToken);

    public Task<string> SuggestSetAsync(VisionSettings visionSettings, string collection, IReadOnlyList<MediaSet> sets, IReadOnlyList<ImageRecord> images,
        CancellationToken cancellationToken = default) =>
        CreateGateway(visionSettings).SuggestSetAsync(collection, sets, images, cancellationToken);

    public Task<VisionAnalysisResult> AnalyzeResultAsync(VisionSettings visionSettings, string imageData,
        IReadOnlyList<string> existingTags, CancellationToken cancellationToken) =>
        CreateGateway(visionSettings).AnalyzeResultAsync(visionSettings.Model, visionSettings.RequestTimeoutSeconds, imageData,
            visionSettings.UseExistingTags ? existingTags : [], cancellationToken);

    private VisionService CreateGateway(VisionSettings visionSettings) =>
        new(httpClient, visionSettings);
}
