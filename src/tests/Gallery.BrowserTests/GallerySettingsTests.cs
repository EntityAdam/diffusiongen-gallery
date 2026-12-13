using Gallery.Tests;
using Gallery.Web.Components;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Gallery.BrowserTests;

public sealed class GallerySettingsTests
{
    [Fact]
    public async Task Unknown_workspace_route_returns_not_found()
    {
        await using var application = new WebApplicationFactory<App>();
        application.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        using var client = application.CreateClient();
        using var response = await client.GetAsync("/settings/unknown");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Gallery_settings_offer_rename_and_keep_panic_in_the_sidebar()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var originalName = vault.Scope.Vault.VaultName;
        vault.Scope.Vault.LockVault();

        await using var application = new WebApplicationFactory<App>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(vault.Scope)));
        application.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        using var client = application.CreateClient();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.GotoAsync(new Uri(client.BaseAddress!, "settings/gallery").AbsoluteUri);
        await page.GetByLabel("Passphrase", new() { Exact = true }).FillAsync(TestVault.Passphrase);
        await page.GetByRole(AriaRole.Button, new() { Name = "Unlock gallery", Exact = true }).ClickAsync();

        var rename = page.GetByRole(AriaRole.Button, new() { Name = "Rename", Exact = true });
        var name = page.GetByRole(AriaRole.Textbox, new() { Name = "Gallery name", Exact = true });
        await Expect(rename).ToBeVisibleAsync();
        await Expect(page.GetByText($"Catalog location: {vault.Scope.Vault.VaultRoot}", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Save media location", Exact = true })).ToHaveCountAsync(0);
        await Expect(name).ToHaveCountAsync(0);
        await rename.ClickAsync();
        await Expect(name).ToHaveValueAsync(originalName);
        await name.FillAsync("Discard this name");
        await page.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
        await Expect(name).ToHaveCountAsync(0);
        await rename.ClickAsync();
        await Expect(name).ToHaveValueAsync(originalName);
        await name.FillAsync("Renamed test gallery");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save name", Exact = true }).ClickAsync();
        await Expect(name).ToHaveCountAsync(0);
        await Expect(page.GetByText("Renamed test gallery", new() { Exact = true }).First).ToBeVisibleAsync();
        Assert.Equal("Renamed test gallery", vault.Scope.Vault.VaultName);

        await page.GetByRole(AriaRole.Tab, new() { Name = "Gallery security", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Inactivity auto-lock", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Trigger panic lock now", Exact = true })).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Panic lock gallery (Ctrl+Shift+L)", Exact = true })).ToBeVisibleAsync();
    }
}
