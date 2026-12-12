using System.Diagnostics.CodeAnalysis;

namespace Gallery.Core.Exceptions;

/// <summary>Provider-neutral failure crossing the experimental catalog adapter boundary.</summary>
[ExcludeFromCodeCoverage]
public sealed class CatalogStorageException : GalleryTechnicalException
{
    public CatalogStorageException() { }
    public CatalogStorageException(string message) : base(message) { }
    public CatalogStorageException(string message, Exception exception) : base(message, exception) { }
    public CatalogStorageException(string message, LogEventBase logEvent,
        ContextualData? contextualData = null, Exception? exception = null)
        : base(message, logEvent, contextualData, exception) { }

    protected override string ReasonCore => "The gallery catalog operation failed.";
}
