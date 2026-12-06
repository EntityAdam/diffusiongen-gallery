using Gallery.Tests;
using Gallery.Web.Components;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Gallery.BrowserTests;

public sealed class GalleryPurgeTests
{
    [Fact]
    public async Task Permanent_gallery_deletion_requires_fresh_confirmation_in_the_dialog()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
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

        const string deleteAction = "Permanently delete gallery";
        var open = page.GetByRole(AriaRole.Region, new() { Name = "Gallery deletion" })
            .GetByRole(AriaRole.Button, new() { Name = deleteAction, Exact = true });
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Permanently delete gallery?", Exact = true });
        var phrase = dialog.GetByLabel("Type PURGE to confirm", new() { Exact = true });
        var cancel = dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true });
        var confirm = dialog.GetByRole(AriaRole.Button, new() { Name = deleteAction, Exact = true });

        await Expect(open).ToBeVisibleAsync();
        await Expect(page.GetByLabel("Type PURGE to confirm", new() { Exact = true })).ToHaveCountAsync(0);
        await open.ClickAsync();
        await Expect(dialog).ToBeVisibleAsync();
        await Expect(cancel).ToBeFocusedAsync();
        await Expect(confirm).ToBeDisabledAsync();
        await phrase.FillAsync("purge");
        await Expect(confirm).ToBeDisabledAsync();
        await phrase.FillAsync("PURGE");
        await Expect(confirm).ToBeEnabledAsync();
        await cancel.ClickAsync();
        await Expect(dialog).ToHaveCountAsync(0);
        Assert.True(vault.Scope.Vault.VaultExists);

        await open.ClickAsync();
        await Expect(phrase).ToHaveValueAsync("");
        await Expect(confirm).ToBeDisabledAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(dialog).ToHaveCountAsync(0);
        Assert.True(vault.Scope.Vault.VaultExists);

        await open.ClickAsync();
        await phrase.FillAsync("PURGE");
        await confirm.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Create a private gallery", Exact = true })).ToBeVisibleAsync();
        Assert.False(vault.Scope.Vault.VaultExists);
    }
}
