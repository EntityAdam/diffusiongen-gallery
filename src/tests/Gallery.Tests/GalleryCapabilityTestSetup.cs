using Bunit;
using Gallery.Web.Components.Features.Collections;
using Microsoft.Extensions.Configuration;
using ShadCn.Blazor.Components;
using Gallery.Core.Services;
using Gallery.Web.Components.Workspace;
using Gallery.Web.Composition;
using Microsoft.Extensions.DependencyInjection;

namespace Gallery.Tests;

internal static class GalleryCapabilityTestSetup
{
    internal static BunitContext CreateContext(TestVault? vault = null)
    {
        var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<IConfiguration>(new ConfigurationManager());
        ui.Services.AddShadCnBlazorComponents();
        ui.Services.AddScoped<OrganizationHistory>();
        if (vault is not null) ui.Services.AddGalleryCapabilities(vault.Scope);
        return ui;
    }

    public static IServiceCollection AddGalleryCapabilities(this IServiceCollection services, GalleryScope gallery)
    {
        services.AddSingleton(gallery);
        GalleryServiceRegistration.RegisterCapabilities(services);
        return services;
    }

    public static WorkspaceGalleryServices Workspace(GalleryScope gallery) =>
        new(gallery.Vault, gallery.Settings, gallery.Catalog, gallery.Collections, gallery.Tags,
            gallery.Media, gallery.MediaMaintenance, gallery.Records, gallery.Duplicates, gallery.Vision);
}
