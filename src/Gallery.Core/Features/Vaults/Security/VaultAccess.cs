using System.Security.Cryptography;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults.Security;

namespace Gallery.Core.Features.Vaults;

/// <summary>
/// GalleryScope owns and shares this coordinator for the scope's lifetime. The session lock policy
/// serializes explicit-lock generation changes with conditional session restoration; the gallery
/// lifetime gate protects checkout changes. The session drains key leases before checkout release.
/// </summary>
internal sealed class VaultAccess
{
    private readonly GalleryLifetime galleryLifetime;
    private readonly VaultSession vaultSession;
    private readonly VaultSessionLockPolicy vaultSessionLockPolicy;

    public VaultAccess(
        GalleryLifetime galleryLifetime,
        VaultSession vaultSession,
        VaultSessionLockPolicy vaultSessionLockPolicy)
    {
        this.galleryLifetime = galleryLifetime;
        this.vaultSession = vaultSession;
        this.vaultSessionLockPolicy = vaultSessionLockPolicy;
        vaultSession.AutoLocked += ReleaseCheckoutAndPublishAutoLock;
    }

    public event Action? AutoLocked;

    public void LockVault()
    {
        var vaultCheckout = vaultSessionLockPolicy.LockAndCaptureCheckout();
        _ = ReleaseCheckoutAfterOperationsAsync(vaultCheckout);
    }

    public Task UnlockWithPassphraseAsync(string passphrase) =>
        UnlockAsync(passphrase, VaultCredentialKind.Passphrase);

    public Task UnlockWithRecoveryPhraseAsync(string recoveryPhrase) =>
        UnlockAsync(recoveryPhrase, VaultCredentialKind.RecoveryPhrase);

    private async Task UnlockAsync(string credential, VaultCredentialKind credentialKind)
    {
        using var activity = VaultOpenTelemetry.ActivitySource.StartActivity("vault.unlock");
        activity?.SetTag("vault.unlock.method",
            credentialKind == VaultCredentialKind.RecoveryPhrase ? "recovery" : "passphrase");
        var started = VaultOpenTelemetry.Start(activity);
        if (credentialKind == VaultCredentialKind.RecoveryPhrase)
            credential = RecoveryPhraseValidator.Normalize(credential);
        var lockRequestsAtAdmission = vaultSessionLockPolicy.ExplicitLockRequests;
        await galleryLifetime.Gate.WaitAsync();
        VaultOpenTelemetry.Record(activity, "vault.unlock.gate_wait_ms", started);
        VaultCheckout? vaultCheckout = null;
        try
        {
            if (vaultSessionLockPolicy.ExplicitLockRequests != lockRequestsAtAdmission)
                throw new InvalidOperationException("Vault unlock was superseded by an explicit lock request.");
            var checkoutWasMissing = galleryLifetime.Current.VaultCheckout is null;
            galleryLifetime.EnsureCheckout();
            if (checkoutWasMissing) vaultCheckout = galleryLifetime.Current.VaultCheckout;
            var store = galleryLifetime.Current.VaultStore;
            var key = credentialKind == VaultCredentialKind.RecoveryPhrase
                ? await store.UnlockWithRecoveryPhraseAsync(credential)
                : await store.UnlockWithPassphraseAsync(credential);
            try
            {
                var historyStarted = VaultOpenTelemetry.Start(activity);
                galleryLifetime.History?.Save(store.Root);
                VaultOpenTelemetry.Record(activity, "vault.unlock.history_save_ms", historyStarted);
                vaultSessionLockPolicy.UnlockIfCurrent(key, lockRequestsAtAdmission);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally
        {
            bool vaultUnlockWasSuperseded;
            vaultUnlockWasSuperseded = vaultSessionLockPolicy.ExplicitLockRequests != lockRequestsAtAdmission;
            galleryLifetime.Gate.Release();
            // A lock during initial acquisition could not capture the unpublished checkout.
            if (vaultUnlockWasSuperseded && vaultCheckout is not null)
                _ = ReleaseCheckoutAfterOperationsAsync(vaultCheckout);
            VaultOpenTelemetry.Record(activity, "vault.unlock.elapsed_ms", started);
        }
    }

    private void ReleaseCheckoutAndPublishAutoLock()
    {
        _ = ReleaseCheckoutAfterOperationsAsync(galleryLifetime.Current.VaultCheckout);
        AutoLockNotificationPublisher.Publish(AutoLocked);
    }

    // Waits for leased work (ingestion, queued drive work) without holding the lifecycle gate, so the user can
    // unlock again while that work continues. The checkout is kept if the gallery was unlocked meanwhile.
    internal async Task ReleaseCheckoutAfterOperationsAsync()
    {
        await galleryLifetime.Gate.WaitAsync();
        VaultCheckout? vaultCheckout;
        try { vaultCheckout = galleryLifetime.Current.VaultCheckout; }
        finally { galleryLifetime.Gate.Release(); }
        await ReleaseCheckoutAfterOperationsAsync(vaultCheckout);
    }

    internal async Task ReleaseCheckoutAfterOperationsAsync(VaultCheckout? vaultCheckout)
    {
        if (vaultCheckout is null) return;
        while (true)
        {
            await vaultSession.WhenDrainedAsync();
            await galleryLifetime.Gate.WaitAsync();
            Task? task;
            try { task = TryReleaseCheckoutAfterOperationsAsync(vaultCheckout); }
            finally { galleryLifetime.Gate.Release(); }
            if (task is null) return;
            await task;
        }
    }

    // Caller owns galleryLifetime.Gate, which excludes unlock and location replacement.
    internal Task? TryReleaseCheckoutAfterOperationsAsync(VaultCheckout expectedCheckout)
    {
        if (!ReferenceEquals(galleryLifetime.Current.VaultCheckout, expectedCheckout)) return null;
        bool vaultIsUnlocked;
        Task task;
        (vaultIsUnlocked, task) = vaultSession.ReadCheckoutReleaseState();
        if (vaultIsUnlocked) return null;
        if (!task.IsCompleted) return task;
        galleryLifetime.ReleaseCheckout();
        return null;
    }
}
