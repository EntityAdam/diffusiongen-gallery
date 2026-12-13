using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gallery.Web.Components.Features.Vision;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(JsonElement))]
internal partial class VisionDisplayJson : JsonSerializerContext;
