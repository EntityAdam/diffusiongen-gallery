using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Collections;

internal static class CollectionSourceFingerprint
{
    internal static readonly JsonSerializerOptions V1 = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ApplyV1Contract } }
    };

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
