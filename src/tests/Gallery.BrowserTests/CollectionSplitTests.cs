using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Tests;
using Gallery.Web.Components;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Gallery.BrowserTests;

public sealed class CollectionSplitTests
{
    [Fact]
    public async Task SplitGalleryCanBeOpenedFromThePickerAndImportedBack()
    {
        var root = Directory.CreateTempSubdirectory("gallery-split-browser-").FullName;
        var destination = Path.Combine(root, "shard");

        try
        {
            var gallery = GalleryScope.Create(Path.Combine(root, "source"),
                new GalleryRuntimeOptions { StateDirectory = Path.Combine(root, "state") }, new HttpClient());
            await using var galleryCleanup = gallery.CloseOnDispose();
            await gallery.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase, "Source gallery");
            var collection = await gallery.Collections.CreateCollectionAsync("Travel");
            await gallery.Collections.CreateSetAsync(collection.Id, "Japan");
            gallery.Vault.LockVault();

            await using var application = new WebApplicationFactory<App>().WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(gallery)));
            application.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
            using var client = application.CreateClient();
            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.LaunchAsync();
            var page = await browser.NewPageAsync();
            await page.GotoAsync(new Uri(client.BaseAddress!, "collections").AbsoluteUri);
            await page.GetByLabel("Passphrase", new() { Exact = true }).FillAsync(TestVault.Passphrase);
            await page.GetByRole(AriaRole.Button, new() { Name = "Unlock gallery", Exact = true }).ClickAsync();

            await page.Locator(".collection-container-open").Filter(new() { HasText = "Travel" }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Split into new gallery" }).ClickAsync();
            var form = page.GetByRole(AriaRole.Dialog, new() { Name = "Split into a new gallery" });
            await Expect(form.GetByRole(AriaRole.Button, new() { Name = "Split collection" })).ToBeDisabledAsync();
            await form.GetByLabel("New gallery folder").FillAsync(destination);
            await form.GetByLabel("New gallery passphrase").FillAsync(TestVault.Passphrase);
            await form.GetByLabel("Confirm new passphrase").FillAsync(TestVault.Passphrase);
            await form.GetByRole(AriaRole.Button, new() { Name = "Split collection" }).ClickAsync();

            var result = page.GetByRole(AriaRole.Dialog, new() { Name = "New gallery created" });
            await Expect(result.GetByText("Your recovery words.")).ToBeVisibleAsync();
            var done = result.GetByRole(AriaRole.Button, new() { Name = "Return to source gallery" });
            await Expect(done).ToBeDisabledAsync();
            await result.GetByLabel("I saved all 32 words securely", new() { Exact = false }).ClickAsync();
            await done.ClickAsync();
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Create your first collection" })).ToBeVisibleAsync();

            await page.GetByRole(AriaRole.Button, new() { Name = "Panic lock gallery (Ctrl+Shift+L)" }).ClickAsync();
            var picker = page.GetByRole(AriaRole.Button, new() { Name = "Galleries", Exact = true });
            await Expect(picker).ToContainTextAsync("Source gallery");
            await picker.ClickAsync();
            await page.GetByRole(AriaRole.Option).Filter(new() { HasText = "Travel" }).ClickAsync();
            await Expect(picker).ToContainTextAsync("Travel");
            await page.GetByLabel("Passphrase", new() { Exact = true }).FillAsync(TestVault.Passphrase);
            await page.GetByRole(AriaRole.Button, new() { Name = "Unlock gallery", Exact = true }).ClickAsync();
            await page.Locator(".collection-container-open").Filter(new() { HasText = "Travel" }).ClickAsync();
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Japan", Exact = true })).ToBeVisibleAsync();

            await page.GetByRole(AriaRole.Button, new() { Name = "Panic lock gallery (Ctrl+Shift+L)" }).ClickAsync();
            await picker.ClickAsync();
            await page.GetByRole(AriaRole.Option).Filter(new() { HasText = "Source gallery" }).ClickAsync();
            await Expect(picker).ToContainTextAsync("Source gallery");
            await page.GetByLabel("Passphrase", new() { Exact = true }).FillAsync(TestVault.Passphrase);
            await page.GetByRole(AriaRole.Button, new() { Name = "Unlock gallery", Exact = true }).ClickAsync();

            await page.GetByRole(AriaRole.Button, new() { Name = "Import collection", Exact = true }).ClickAsync();
            var import = page.GetByRole(AriaRole.Dialog, new() { Name = "Import collection", Exact = true });
            await import.GetByRole(AriaRole.Button, new() { Name = "Known galleries", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Option).Filter(new() { HasText = "Travel" }).ClickAsync();
            await import.GetByLabel("Passphrase", new() { Exact = true }).FillAsync(TestVault.Passphrase);
            await import.GetByRole(AriaRole.Button, new() { Name = "Unlock source", Exact = true }).ClickAsync();
            await import.GetByLabel("Import mode", new() { Exact = true }).SelectOptionAsync("KeepSourceData");
            await import.GetByRole(AriaRole.Button, new() { Name = "Review import", Exact = true }).ClickAsync();
            await import.GetByRole(AriaRole.Button, new() { Name = "Import and remove source collection", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Dialog, new() { Name = "Collection imported" })
                .GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();
            await page.Locator(".collection-container-open").Filter(new() { HasText = "Travel" }).ClickAsync();
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Japan", Exact = true })).ToBeVisibleAsync();
            await gallery.DriveOperations.WaitForDriveOperationsAsync();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
