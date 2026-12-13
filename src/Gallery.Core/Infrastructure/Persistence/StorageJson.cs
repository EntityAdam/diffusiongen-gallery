using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Gallery.Core.Features.Backups;
using Gallery.Core.Features.Duplicates;
using Gallery.Core.Features.Storage;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Vaults.Publication;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ImageRecord))]
[JsonSerializable(typeof(VisionAnalysis))]
[JsonSerializable(typeof(VisionCheckpoint))]
[JsonSerializable(typeof(VisionSettings))]
[JsonSerializable(typeof(DriveOperationPayload))]
[JsonSerializable(typeof(CollectionCatalog))]
[JsonSerializable(typeof(CollectionImportReceipt))]
[JsonSerializable(typeof(Dictionary<string, PerceptualHash>))]
[JsonSerializable(typeof(DuplicateScan))]
[JsonSerializable(typeof(IngestionOptions))]
[JsonSerializable(typeof(List<SavedView>))]
[JsonSerializable(typeof(IReadOnlyList<SavedView>))]
[JsonSerializable(typeof(Sqlite.DataManagers.GalleryStore.BrowseIndex))]
[JsonSerializable(typeof(MediaStorageIndex.MediaIndexMarker))]
[JsonSerializable(typeof(MediaStorageOptions))]
[JsonSerializable(typeof(StorageOverview))]
[JsonSerializable(typeof(StoredBackupSettings))]
[JsonSerializable(typeof(BackupArchive.Manifest))]
[JsonSerializable(typeof(TagCatalog))]
[JsonSerializable(typeof(UiPreferences))]
[JsonSerializable(typeof(VaultCreationPublication.CreationPublication))]
[JsonSerializable(typeof(ImmutableArray<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class StorageJson : JsonSerializerContext
{
    // The two stores share the same closed set of persisted settings.
    internal static JsonTypeInfo<T> Contract<T>() =>
        Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
        ?? throw new NotSupportedException($"Missing generated storage contract for {typeof(T).Name}.");
}
