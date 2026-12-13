using Gallery.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class ArchitectureAnalyzerTests
{
    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Where(path => Path.GetFileName(path) is "System.Private.CoreLib.dll" or "System.Runtime.dll"
            or "System.Collections.dll" or "System.Text.Json.dll" or "System.IO.dll")
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    internal static async Task<Diagnostic[]> AnalyzeAsync(string source, DiagnosticAnalyzer analyzer, string assembly = "Gallery.Core")
    {
        var compilation = CSharpCompilation.Create(assembly, [CSharpSyntaxTree.ParseText(source)], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers([analyzer]).GetAnalyzerDiagnosticsAsync();
        Assert.DoesNotContain(diagnostics, d => d.Id == "AD0001");
        return diagnostics.ToArray();
    }

    [Theory]
    [InlineData("Services", "class GalleryScope { int counter; }", "must be readonly")]
    [InlineData("Services", "public class GalleryScope { public Features.Hidden[] Expose() => null; }", "exposes interior")]
    [InlineData("Features.Backups", "class GalleryRestore { class Nested { Azure.Storage.Client[] clients; } }", "workflow member")]
    [InlineData("Features.Backups", "class GalleryBackupWriter { void Run() { var local = new Azure.Storage.Client(); } }", "workflow local")]
    [InlineData("Infrastructure.Persistence.Sqlite.DataManagers", "class GalleryStore { public System.Collections.Generic.List<Microsoft.Data.Sqlite.Connection[]> Read() => null; }", "provider detail")]
    [InlineData("Models", "class ReviewState { public void Capture() {} }", "expose state only")]
    [InlineData("Exceptions", "class GalleryException { public virtual string Reason => null; }", "Reason must have a fixed getter")]
    [InlineData("Features.Curation", "public class LibraryRules {}", "must remain internal")]
    public async Task RejectsBoundaryViolations(string area, string declaration, string message)
    {
        var diagnostics = await AnalyzeAsync($$"""
            namespace Azure.Storage { public class Client {} }
            namespace Microsoft.Data.Sqlite { public class Connection {} }
            namespace Gallery.Core.Features { public class Hidden {} }
            namespace Gallery.Core.{{area}} { {{declaration}} }
            """, new ArchitectureAnalyzer());
        Assert.Contains(diagnostics, d => d.Id == "GAL001" && d.GetMessage().Contains(message));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChecksEditSettersAndContextOverloads(bool invalid)
    {
        var diagnostics = await AnalyzeAsync($$"""
            namespace Gallery.Core.Models {
                class ImageRecordEdit {
                    public string Id { get; {{(invalid ? "private set;" : "")}} }
                    {{string.Join("\n", new[] { "Description", "UserDescription", "Tags", "AnalysisModel", "IsFavorite",
                        "IsMarkedForDeletion", "Collections", "Rating", "IsReviewed" }.Select(n => $"public string {n} {{ get; }}"))}}
                }
            }
            namespace Gallery.Core.Exceptions {
                class ContextualData {
                    {{string.Join("\n", new[] { "string", "int", "long", "float", "double", "decimal", "bool", "System.DateTime" }
                        .Select(t => $"public void Add(string name, {t} value) {{ }}"))}}
                    {{(invalid ? "public void Add(string name, object value) {}" : "")}}
                }
            }
            """, new ArchitectureAnalyzer());
        Assert.Equal(invalid, diagnostics.Any(d => d.GetMessage().Contains("Id read-only")));
        Assert.Equal(invalid, diagnostics.Any(d => d.GetMessage().Contains("supported Add")));
    }
}
