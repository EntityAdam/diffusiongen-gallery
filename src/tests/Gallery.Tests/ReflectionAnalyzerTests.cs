using Gallery.Analyzers;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class ReflectionAnalyzerTests
{
    [Fact]
    public void TestHostDisablesReflectionBasedJson() =>
        Assert.False(System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault);

    [Fact]
    public async Task RejectsSerializerOverloadsWithoutMetadata()
    {
        var diagnostics = await ArchitectureAnalyzerTests.AnalyzeAsync("""
            using Serializer = System.Text.Json.JsonSerializer;
            using System.Text.Json.Serialization.Metadata;
            class Sample {
                string Unsafe(int value) => Serializer.Serialize(value);
                string Safe(int value, JsonTypeInfo<int> contract) => Serializer.Serialize(value, contract);
            }
            """, new JsonContractAnalyzer());
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("GAL003", diagnostic.Id);
        Assert.Equal(3, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Theory]
    [InlineData("typeof(string).GetField(\"_value\", Flags.NonPublic | Flags.Instance)")]
    [InlineData("global::System.Activator.CreateInstance(typeof(string))")]
    [InlineData("typeof(string).Assembly.GetTypes()")]
    [InlineData("System.AppDomain.CurrentDomain.GetAssemblies()")]
    [InlineData("new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()")]
    public async Task RejectsRuntimeLookup(string expression)
    {
        var diagnostics = await ArchitectureAnalyzerTests.AnalyzeAsync($$"""
            using Flags = System.Reflection.BindingFlags;
            class Sample { object Read() => {{expression}}; }
            """, new ReflectionAnalyzer());
        Assert.Contains(diagnostics, d => d.Id == "GAL002");
    }

    [Fact]
    public async Task AllowsJsonPropertiesDataAccessAndDelegateCalls()
    {
        var diagnostics = await ArchitectureAnalyzerTests.AnalyzeAsync("""
            class Reader {
                string GetString(int column) => "";
                void Read(System.Text.Json.JsonElement element, System.Action callback) {
                    element.GetProperty(GetString(0));
                    callback.Invoke();
                }
            }
            """, new ReflectionAnalyzer());
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("Routes", false)]
    [InlineData("Other", true)]
    public async Task OnlyAllowsTheRouterAssemblyToken(string component, bool violation)
    {
        var diagnostics = await ArchitectureAnalyzerTests.AnalyzeAsync($$"""
            class Program {}
            namespace Gallery.Web.Components {
                class {{component}} {
            #line 1 "Routes.razor"
                    object AppAssembly => typeof(Program).Assembly;
                }
            }
            """, new ReflectionAnalyzer(), "Gallery.Web");
        Assert.Equal(violation, diagnostics.Any(d => d.Id == "GAL002"));
    }
}
