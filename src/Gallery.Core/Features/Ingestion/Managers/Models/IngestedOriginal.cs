namespace Gallery.Core.Models;

public enum IngestedOriginalStatus
{
    Found,
    Missing,
    Deleted,
    Unavailable,
    NoRecordedPath,
    SizeChanged,
    NoExactGalleryCopy
}

public sealed record IngestedOriginal(string Id, string Name, string SourcePath, long Bytes, IngestedOriginalStatus Status)
{
    public OriginalSourceDeletion? OriginalDeletion { get; init; }
}

public sealed record OriginalDeletionResult(IngestedOriginal IngestedOriginal, string? Error);
