using Gallery.Core.Infrastructure.Persistence;


namespace Gallery.Core.Features.Vaults.Session;

internal sealed record GalleryLocation(IGalleryStore GalleryStore, VaultStore VaultStore, VaultCheckout? VaultCheckout);

/// <summary>
/// Owns the location generations and checkout for one gallery scope. The lifecycle gate serializes
/// acquisition, publication and release. A location may be replaced only after the drive player stops
/// and all vault-key leases drain; operations holding a lease therefore retain one location generation.
/// Current publishes the paired stores and checkout atomically. Retired checkouts remain owned by the
/// publishing operation until it finishes old-location cleanup. Disposal admission is thread safe.
/// </summary>
internal sealed class GalleryLifetime(
    IGalleryStore galleryStore, VaultStore vaultStore, IGalleryStoreFactory? galleryStoreFactory = null,
    Func<string, VaultCheckout>? acquireCheckout = null)
{
    // Serializes disposal admission with checkout publication so disposal cleanup observes every published checkout.
    private readonly object publicationGate = new();
    private GalleryLocation galleryLocation = new(galleryStore, vaultStore, null);
    private int disposalStarted;
    private VaultHistory? history;

    internal IGalleryStoreFactory StoreFactory { get; } = galleryStoreFactory ?? new GalleryStoreFactory();

    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal GalleryLocation Current => Volatile.Read(ref galleryLocation);
    internal VaultHistory? History => Volatile.Read(ref history);
    internal bool HasStartedDisposal => Volatile.Read(ref disposalStarted) != 0;

    internal void InitializeHistory(VaultHistory vaultHistory)
    {
        if (Interlocked.CompareExchange(ref history, vaultHistory, null) is not null)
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
        var galleryLocation = Current;
        if (galleryLocation.VaultCheckout is not null) return;
        var vaultCheckout = (acquireCheckout ?? VaultCheckout.Acquire)(galleryLocation.VaultStore.Root);
        lock (publicationGate)
        {
            if (!HasStartedDisposal)
            {
                Volatile.Write(ref this.galleryLocation, galleryLocation with { VaultCheckout = vaultCheckout });
                return;
            }
        }
        vaultCheckout.Dispose();
        throw new ObjectDisposedException(GetType().FullName);
    }

    internal void ReleaseCheckout()
    {
        var galleryLocation = Current;
        galleryLocation.VaultCheckout?.Dispose();
        Volatile.Write(ref this.galleryLocation, galleryLocation with { VaultCheckout = null });
    }

    internal VaultCheckout? PublishLocation(IGalleryStore galleryStore, VaultStore vaultStore, VaultCheckout? vaultCheckout)
    {
        lock (publicationGate)
        {
            ObjectDisposedException.ThrowIf(HasStartedDisposal, this);
            var retiredLocation = Interlocked.Exchange(ref galleryLocation, new(galleryStore, vaultStore, vaultCheckout));
            return retiredLocation.VaultCheckout;
        }
    }
}
