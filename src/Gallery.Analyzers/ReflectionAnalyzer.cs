using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Gallery.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReflectionAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Rule = new("GAL002", "Avoid runtime reflection",
        "Replace runtime reflection through {0} with a typed operation", "Architecture", DiagnosticSeverity.Error, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterOperationAction(Check, OperationKind.Invocation, OperationKind.PropertyReference,
            OperationKind.MethodReference, OperationKind.ObjectCreation);
    }

    // Only skip the SDK serializer generator. Razor component bodies still belong to Gallery.
    internal static bool IsGeneratedSerializer(SyntaxTree tree) =>
        tree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) &&
        tree.FilePath.Replace('\\', '/').Contains("/System.Text.Json.SourceGeneration.JsonSourceGenerator/", StringComparison.Ordinal);

    private static void Check(OperationAnalysisContext context)
    {
        var operation = context.Operation;
        ISymbol? member = operation switch
        {
            IInvocationOperation call => call.TargetMethod,
            IMemberReferenceOperation reference => reference.Member,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null
        };
        if (member?.ContainingType is not { } owner) return;

        if (owner.Name is not ("Type" or "AppDomain" or "AssemblyLoadContext" or "Activator" or "ActivatorUtilities"
            or "Delegate" or "DefaultJsonTypeInfoResolver")
            && owner.ContainingNamespace?.Name != "Reflection") return;

        if (operation.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax) return;
        if (IsGeneratedSerializer(operation.Syntax.SyntaxTree)) return;

        var forbidden = owner.ToDisplayString() switch
        {
            "System.AppDomain" => member.Name is "GetAssemblies" or "Load" or "CreateInstance" or "CreateInstanceAndUnwrap",
            "System.Runtime.Loader.AssemblyLoadContext" => member.Name is "All" or "Assemblies" || member.Name.StartsWith("LoadFrom", StringComparison.Ordinal),
            "System.Type" => member.Name is not ("Name" or "FullName" or "Equals" or "GetHashCode" or "ToString"),
            "System.Activator" or "System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver" => true,
            "Microsoft.Extensions.DependencyInjection.ActivatorUtilities" => member.Name is "CreateInstance" or "CreateFactory" or "GetServiceOrCreateInstance",
            "System.Delegate" => member.Name is "DynamicInvoke" or "CreateDelegate" or "Method",
            "System.Reflection.MemberInfo" => member.Name != "Name",
            _ => owner.ContainingNamespace?.ToDisplayString() == "System.Reflection"
        };
        if (!forbidden) return;

        // Blazor's router requires the host assembly token.
        if (operation is IPropertyReferenceOperation { Property.Name: "Assembly", Instance: ITypeOfOperation { TypeOperand.Name: "Program" } }
            && context.Compilation.AssemblyName == "Gallery.Web"
            && context.ContainingSymbol.ContainingType?.ToDisplayString() == "Gallery.Web.Components.Routes"
            && Path.GetFileName(operation.Syntax.GetLocation().GetMappedLineSpan().Path) == "Routes.razor")
            return;

        context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), member.ToDisplayString()));
    }
}
