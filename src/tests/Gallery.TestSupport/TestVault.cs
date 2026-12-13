using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Features.Vision.Endpoints;
using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;
using Gallery.Core.Services;
using Microsoft.Extensions.Configuration;

namespace Gallery.Tests;

internal sealed class TestVault : IDisposable, IAsyncDisposable
{
    public const string Passphrase = "a strong unique test passphrase";
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "gallery-tests-" + Guid.NewGuid().ToString("N"));
    public IConfiguration Configuration { get; }
    public VaultStore Vault { get; }
    public GalleryStore Store { get; }
    public RawGalleryStore RawStore { get; }
    public VaultSession Session { get; } = new();
    public GalleryLifetime Lifetime { get; }
    public VaultAccess Access { get; }
    public GalleryScope Scope { get; }

    public TestVault(VideoTools? video = null, VisionManager? vision = null)
    {
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gallery:DataDirectory"] = Root,
            ["Gallery:StateDirectory"] = Root + "-state"
        }).Build();
        Vault = new(Root);
        Store = new(Path.Combine(Root, "gallery.db"));
        RawStore = new(Path.Combine(Root, "gallery.db"));
        var vault = new VaultScope(Store, Vault, Session);
        Lifetime = vault.Lifetime;
        Access = vault.Access;
        Scope = new(vault, video, vision);
    }

    public async Task InitializeAsync()
    {
        var created = await Vault.CreateVaultAsync(Passphrase);
        Session.Unlock(created.Key);
    }

    public void Dispose() => Task.Run(async () => await DisposeAsync()).GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await Scope.CloseAndDisposeAsync();
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        if (Directory.Exists(Root + "-state")) Directory.Delete(Root + "-state", recursive: true);
    }
}
