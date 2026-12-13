using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Gallery.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JsonContractAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Rule = new("GAL003", "Use generated JSON contracts",
        "Pass generated JSON metadata to {0}", "Architecture", DiagnosticSeverity.Error, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterOperationAction(Check, OperationKind.Invocation, OperationKind.ObjectCreation, OperationKind.MethodReference);
    }

    private static void Check(OperationAnalysisContext context)
    {
        var operation = context.Operation;
        if (ReflectionAnalyzer.IsGeneratedSerializer(operation.Syntax.SyntaxTree)) return;
        var method = operation switch
        {
            IInvocationOperation call => call.TargetMethod,
            IMethodReferenceOperation reference => reference.Method,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null
        };
        if (method is null || method.ContainingType.Name is not ("JsonSerializer" or "JsonContent" or
            "HttpClientJsonExtensions" or "HttpContentJsonExtensions" or "JsonStringEnumConverter")) return;
        if (method.ContainingType.ToDisplayString() is not ("System.Text.Json.JsonSerializer" or
            "System.Net.Http.Json.JsonContent" or "System.Net.Http.Json.HttpClientJsonExtensions" or
            "System.Net.Http.Json.HttpContentJsonExtensions" or "System.Text.Json.Serialization.JsonStringEnumConverter")) return;
        if (method.Parameters.Any(p => p.Type.Name is "JsonTypeInfo" or "JsonSerializerContext")) return;
        context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), method.Name));
    }
}
