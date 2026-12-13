using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gallery.Core.Features.Ingestion.Managers;

namespace Gallery.Core.Features.Ingestion;

internal sealed record MetadataText(string Keyword, string Value);
internal sealed record ImageMetadataPayload(
    [property: JsonPropertyName("png")] IEnumerable<MetadataText> Png,
    [property: JsonPropertyName("exif")] IEnumerable<string>? Exif);
internal sealed record VideoMetadataPayload([property: JsonPropertyName("video")] IEnumerable<MetadataText> Video);

[JsonSerializable(typeof(ImageMetadataPayload))]
[JsonSerializable(typeof(VideoMetadataPayload))]
[JsonSerializable(typeof(MediaImporter.TimingObserverFailureEvent))]
[JsonSerializable(typeof(JsonNode))]
internal partial class IngestionJson : JsonSerializerContext;
