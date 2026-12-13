using System.Text.Json.Serialization;
using Gallery.Core.Models;

namespace Gallery.Tests;

internal sealed record LegacyBrowseIndex(int Version, long Revision, int TotalRecords, string[] All, string[] Active, string[] Marked);
internal sealed record LegacyHash(string PngSha256, ulong Hash);

internal sealed record PngFixture([property: JsonPropertyName("png")] IEnumerable<PngChunk> Chunks);
internal sealed record PngChunk(string Keyword, string Value);
internal sealed record CompletionFixture([property: JsonPropertyName("choices")] CompletionChoice[] Choices)
{
    public static string Create(string content) => System.Text.Json.JsonSerializer.Serialize(
        new CompletionFixture([new CompletionChoice(new CompletionMessage(content))]), FixtureJson.Default.CompletionFixture);
}
internal sealed record CompletionChoice([property: JsonPropertyName("message")] CompletionMessage Message);
internal sealed record CompletionMessage([property: JsonPropertyName("content")] string Content);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LegacyBrowseIndex))]
[JsonSerializable(typeof(Dictionary<string, LegacyHash>))]
[JsonSerializable(typeof(ImageRecord))]
[JsonSerializable(typeof(ImageRecordEdit))]
[JsonSerializable(typeof(SavedView))]
[JsonSerializable(typeof(ReviewState))]
[JsonSerializable(typeof(StorageOverview))]
[JsonSerializable(typeof(DuplicateScan))]
[JsonSerializable(typeof(BackupRunResult))]
[JsonSerializable(typeof(RemovalResult))]
[JsonSerializable(typeof(RemovalFailure))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Gallery.Stress.BuildState))]
[JsonSerializable(typeof(VisionSettings))]
[JsonSerializable(typeof(VaultManagementTests.AzureRequest[]))]
[JsonSerializable(typeof(IEnumerable<ImageRecord>))]
[JsonSerializable(typeof(PngFixture))]
[JsonSerializable(typeof(CompletionFixture))]
// ExportFile accepts a ReadOnlySpan<byte> and only needs an outbound contract.
#pragma warning disable SYSLIB1225 // The generated writer never calls the span constructor.
[JsonSerializable(typeof(ExportFile), GenerationMode = JsonSourceGenerationMode.Serialization)]
internal partial class FixtureJson : JsonSerializerContext;
#pragma warning restore SYSLIB1225
