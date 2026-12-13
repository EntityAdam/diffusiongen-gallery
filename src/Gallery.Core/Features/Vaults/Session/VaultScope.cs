using Gallery.Core.Infrastructure.Persistence;

namespace Gallery.Core.Features.Vaults.Session;

// Checkout release and location changes must share the same session and lock generation.
internal sealed class VaultScope
{
    internal GalleryLifetime Lifetime { get; }
    internal VaultSession Session { get; }
    internal VaultSessionLockPolicy LockPolicy { get; }
    internal VaultAccess Access { get; }

    internal VaultScope(IGalleryStore store, VaultStore vault, VaultSession session, IGalleryStoreFactory? factory = null)
    {
        Lifetime = new GalleryLifetime(store, vault, factory);
        Session = session;
        LockPolicy = new VaultSessionLockPolicy(Lifetime, session);
        Access = new VaultAccess(Lifetime, session, LockPolicy);
    }
}
