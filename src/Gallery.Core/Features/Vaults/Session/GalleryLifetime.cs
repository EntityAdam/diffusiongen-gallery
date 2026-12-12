using Gallery.Core.Infrastructure.Persistence;


namespace Gallery.Core.Features.Vaults.Session;

internal sealed record GalleryLocation(IGalleryStore GalleryStore, VaultStore VaultStore, VaultCheckout? Checkout);

/// <summary>
/// Owns the location generations and checkout for one gallery scope. The lifecycle gate serializes
/// acquisition, publication and release. A location may be replaced only after the drive player stops
/// and all vault-key leases drain; operations holding a lease therefore retain one location generation.
/// Current publishes the paired stores and checkout atomically. Retired checkouts remain owned by the
/// publishing operation until it finishes old-location cleanup. Disposal admission is thread safe.
/// </summary>
internal sealed class GalleryLifetime(
    IGalleryStore galleryStore, VaultStore vaultStore, IGalleryStoreFactory? storeFactory = null,
    Func<string, VaultCheckout>? acquireCheckout = null)
{
    // Serializes disposal admission with checkout publication so disposal cleanup observes every published checkout.
    private readonly object publicationGate = new();
    private GalleryLocation publishedLocation = new(galleryStore, vaultStore, null);
    private int disposalStarted;
    private VaultHistory? history;

    internal IGalleryStoreFactory StoreFactory { get; } = storeFactory ?? new GalleryStoreFactory();

    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal GalleryLocation Current => Volatile.Read(ref publishedLocation);
    internal VaultHistory? History => Volatile.Read(ref history);
    internal bool HasStartedDisposal => Volatile.Read(ref disposalStarted) != 0;

    internal void InitializeHistory(VaultHistory value)
    {
        if (Interlocked.CompareExchange(ref history, value, null) is not null)
            throw new InvalidOperationException("Gallery history has already been initialized for this scope.");
    }

    internal bool TryBeginDisposal()
    {
        lock (publicationGate) return Interlocked.Exchange(ref disposalStarted, 1) == 0;
    }

    internal VaultCheckout AcquireLocationCheckout(string root) => VaultCheckout.Acquire(root);

    internal void EnsureCheckout()
    {
        ObjectDisposedException.ThrowIf(HasStartedDisposal, this);
        var location = Current;
        if (location.Checkout is not null) return;
        var acquiredCheckout = (acquireCheckout ?? VaultCheckout.Acquire)(location.VaultStore.Root);
        lock (publicationGate)
        {
            if (!HasStartedDisposal)
            {
                Volatile.Write(ref publishedLocation, location with { Checkout = acquiredCheckout });
                return;
            }
        }
        acquiredCheckout.Dispose();
        throw new ObjectDisposedException(GetType().FullName);
    }

    internal void ReleaseCheckout()
    {
        var location = Current;
        location.Checkout?.Dispose();
        Volatile.Write(ref publishedLocation, location with { Checkout = null });
    }

    internal VaultCheckout? PublishLocation(IGalleryStore nextGalleryStore, VaultStore nextVaultStore, VaultCheckout? nextCheckout)
    {
        lock (publicationGate)
        {
            ObjectDisposedException.ThrowIf(HasStartedDisposal, this);
            var retiredLocation = Interlocked.Exchange(ref publishedLocation, new(nextGalleryStore, nextVaultStore, nextCheckout));
            return retiredLocation.Checkout;
        }
    }
}
