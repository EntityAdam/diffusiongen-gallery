using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class DomainArchitectureTests
{
    [Fact]
    public void CoreSource_UsesExplicitRoleFoldersWithoutShared()
    {
        var coreSource = Path.Combine(SourceRoot(), "Gallery.Core");

        Assert.False(Directory.Exists(Path.Combine(coreSource, "Shared")));
        Assert.True(File.Exists(Path.Combine(coreSource, "Features", "Validators", "OperationChoiceValidator.cs")));
        Assert.True(File.Exists(Path.Combine(coreSource, "Services", "GalleryDisplay.cs")));
        Assert.True(File.Exists(Path.Combine(coreSource, "Features", "Formatters", "GalleryDisplay.cs")));
    }

    [Fact]
    public void VaultSource_SeparatesAccessAndPersistenceFromOrchestration()
    {
        var vaultRoot = Path.Combine(SourceRoot(), "Gallery.Core", "Features", "Vaults");
        foreach (var (folder, name) in new[]
        {
            ("Security", "VaultAccess"),
            ("Security", "VaultCredentialKind"),
            ("Persistence", "VaultHistory"),
            ("Persistence", "VaultStore")
        })
        {
            Assert.True(File.Exists(Path.Combine(vaultRoot, folder, name + ".cs")));
            Assert.False(File.Exists(Path.Combine(vaultRoot, name + ".cs")));
        }
    }

    [Fact]
    public void ProjectBoundary_HasNoHostFriendAccessOrLinkedDomainSource()
    {
        var sourceRoot = SourceRoot();
        var coreProject = XDocument.Load(Path.Combine(sourceRoot, "Gallery.Core", "Gallery.Core.csproj"));
        var migrationsProject = XDocument.Load(Path.Combine(sourceRoot, "Gallery.Migrations", "Gallery.Migrations.csproj"));
        var webProject = XDocument.Load(Path.Combine(sourceRoot, "Gallery.Web", "Gallery.Web.csproj"));

        Assert.Equal("Microsoft.NET.Sdk", coreProject.Root!.Attribute("Sdk")!.Value);
        Assert.EndsWith("Gallery.Migrations.csproj",
            Assert.Single(coreProject.Descendants("ProjectReference")).Attribute("Include")!.Value);
        Assert.Empty(migrationsProject.Descendants("ProjectReference"));
        Assert.Empty(migrationsProject.Descendants("FrameworkReference"));
        Assert.Empty(coreProject.Descendants("FrameworkReference"));
        Assert.DoesNotContain(coreProject.Descendants("InternalsVisibleTo"),
            friend => friend.Attribute("Include")!.Value == "Gallery.Web");
        Assert.Empty(coreProject.Descendants("Compile"));
        Assert.Empty(webProject.Descendants("Compile"));
        Assert.EndsWith("Gallery.Core.csproj",
            Assert.Single(webProject.Descendants("ProjectReference")).Attribute("Include")!.Value);
    }

    private static string SourceRoot([CallerFilePath] string path = "") =>
        Directory.GetParent(Path.GetDirectoryName(path)!)!.Parent!.FullName;
}
