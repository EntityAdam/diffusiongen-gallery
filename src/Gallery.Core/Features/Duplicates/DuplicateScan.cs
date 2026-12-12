using System.Collections.Immutable;

namespace Gallery.Core.Models;

public sealed record DuplicateScan(
    [property: System.Text.Json.Serialization.JsonPropertyName("Groups")] ImmutableArray<DuplicateGroup> DuplicateGroups,
    int ScannedCount, DateTimeOffset ScannedAt)
{
    public int DuplicateCount => DuplicateGroups.Sum(duplicateGroup => duplicateGroup.ImageIds.Length - 1);
    public long ReclaimableBytes => DuplicateGroups.Sum(duplicateGroup => duplicateGroup.ReclaimableBytes);
}
