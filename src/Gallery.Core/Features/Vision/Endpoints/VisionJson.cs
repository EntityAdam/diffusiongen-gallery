using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Gallery.Core.Features.Vision.Endpoints;

internal sealed record SuggestedSet(string Id, string Name);
internal sealed record SuggestionMedia(string Description, string Tags);
internal sealed record SetSuggestionInput(
    [property: JsonPropertyName("collection")] string Collection,
    [property: JsonPropertyName("sets")] IEnumerable<SuggestedSet> Sets,
    [property: JsonPropertyName("media")] IEnumerable<SuggestionMedia> Media);

[JsonSerializable(typeof(SetSuggestionInput))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(JsonObject))]
internal partial class VisionJson : JsonSerializerContext;
