using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Collections;

internal sealed record CollectionSourceV1(
    [property: JsonPropertyName("collectionDefinition")] CollectionDefinition CollectionDefinition,
    [property: JsonPropertyName("sets")] MediaSet[] Sets,
    [property: JsonPropertyName("records")] ImageRecord[] Records);

internal sealed record CollectionPlanFingerprint(string SourceIdentity, string TargetDirectory, string Version,
    [property: JsonPropertyName("mode")] CollectionImportMode Mode, long Revision, IEnumerable<ImageRecord?> Duplicates);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(CollectionSourceV1))]
[JsonSerializable(typeof(CollectionPlanFingerprint))]
[JsonSerializable(typeof(CollectionImportReceipt))]
internal partial class CollectionImportJson : JsonSerializerContext;

internal static class CollectionSourceFingerprint
{
    internal static readonly JsonTypeInfo<CollectionSourceV1> V1 = CreateContract();

    private static JsonTypeInfo<CollectionSourceV1> CreateContract()
    {
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = CollectionImportJson.Default.WithAddedModifier(ApplyV1Contract)
        };
        options.MakeReadOnly();
        return (JsonTypeInfo<CollectionSourceV1>)options.GetTypeInfo(typeof(CollectionSourceV1));
    }

    // These are the original receipt fingerprint's JSON fields and order.
    // Changing them would prevent existing receipts from resuming.
    private static void ApplyV1Contract(JsonTypeInfo jsonTypeInfo)
    {
        string[]? propertyNames = jsonTypeInfo.Type switch
        {
            var value when value == typeof(CollectionDefinition) => ["Id", "Name", "UpdatedAt"],
            var value when value == typeof(MediaSet) => ["Id", "CollectionId", "Name", "Order"],
            var value when value == typeof(ImageRecord) =>
            [
                "Id", "Name", "OriginalName", "StoredPath", "SourceFolder", "SourcePath", "SourceCreatedAt",
                "OriginalDeletion", "ImportedAt", "Width", "Height", "OriginalBytes", "Sha256", "PngSha256",
                "Metadata", "Description", "UserDescription", "Tags", "AnalysisModel", "VisionFacts",
                "Favorite", "MarkedForDeletion", "Collections", "SetId", "SetOrder", "LegacyCollections",
                "Rating", "Reviewed", "MediaType", "ContentType", "DurationSeconds", "Generation", "MetadataVersion"
            ],
            var value when value == typeof(OriginalSourceDeletion) => ["Method", "DeletedAt"],
            var value when value == typeof(VisionFacts) => ["RunId", "SourceContentHash", "Entities", "Relationships"],
            var value when value == typeof(VisionEntity) => ["Id", "Kind", "Description", "Attributes"],
            var value when value == typeof(VisionAttribute) => ["Name", "Value"],
            var value when value == typeof(VisionRelation) => ["SubjectId", "Predicate", "ObjectId"],
            var value when value == typeof(GenerationInfo) =>
                ["Prompt", "NegativePrompt", "Cfg", "Steps", "Model", "ModelKind", "Sampler", "Scheduler", "HasWorkflow", "HasApiPrompt"],
            _ => null
        };
        if (propertyNames is null) return;

        var propertiesByName = jsonTypeInfo.Properties.ToDictionary(property => property.Name);
        jsonTypeInfo.Properties.Clear();
        foreach (var name in propertyNames)
            jsonTypeInfo.Properties.Add(propertiesByName[name]);
    }
}
