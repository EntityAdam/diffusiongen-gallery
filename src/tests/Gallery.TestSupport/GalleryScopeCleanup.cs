using Gallery.Core.Services;

namespace Gallery.Tests;

internal static class GalleryScopeCleanup
{
    internal static IAsyncDisposable CloseOnDispose(this GalleryScope scope) => new AsyncCleanup(scope);

    internal static async Task CloseAndDisposeAsync(this GalleryScope scope)
    {
        try { await scope.Vault.CloseVaultAsync(); }
        finally { scope.Dispose(); }
    }

    private sealed class AsyncCleanup(GalleryScope scope) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(scope.CloseAndDisposeAsync());
    }
}
