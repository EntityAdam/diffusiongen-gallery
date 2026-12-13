using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gallery.Core.Models;

namespace Gallery.Tests;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Dictionary<string, object>), TypeInfoPropertyName = "Observations")]
[JsonSerializable(typeof(ImmutableDictionary<string, JsonElement>), TypeInfoPropertyName = "Context")]
[JsonSerializable(typeof(ImageRecord))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(HttpStatusCode))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(string[][]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(ImmutableArray<string>))]
internal partial class AssertionJson : JsonSerializerContext
{
    internal static JsonElement Element(object? value) => JsonSerializer.SerializeToElement(value!, Default.Object);
    internal static string Text(object? value) => JsonSerializer.Serialize(value!, Default.Object);
}
