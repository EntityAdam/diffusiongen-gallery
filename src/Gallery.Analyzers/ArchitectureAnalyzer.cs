using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Gallery.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ArchitectureAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Rule = new("GAL001", "Gallery architecture boundary",
        "{0}", "Architecture", DiagnosticSeverity.Error, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.AssemblyName == "Gallery.Web")
            {
                start.RegisterCompilationEndAction(CheckWeb);
            }
            if (start.Compilation.AssemblyName != "Gallery.Core") return;
            start.RegisterCompilationEndAction(CheckCore);
            start.RegisterOperationAction(operation =>
            {
                var local = ((IVariableDeclaratorOperation)operation.Operation).Symbol;
                if (IsBackupWorkflow(local.ContainingType) && ContainsProvider(local.Type, "Azure"))
                    operation.ReportDiagnostic(Diagnostic.Create(Rule, operation.Operation.Syntax.GetLocation(),
                        $"Backup workflow local {local.Name} uses {local.Type}"));
            }, OperationKind.VariableDeclarator);
        });
    }

    private static void CheckWeb(CompilationAnalysisContext context)
    {
        var compilation = context.Compilation;
        if (!compilation.ReferencedAssemblyNames.Any(reference => reference.Name == "Gallery.Core"))
            context.ReportDiagnostic(Diagnostic.Create(Rule, Location.None, "Web must reference Core"));
        if (compilation.Assembly.GetTypeByMetadataName("Gallery.Web.Components.App") is null)
            context.ReportDiagnostic(Diagnostic.Create(Rule, Location.None, "Web must own App"));
        var models = compilation.Assembly.GlobalNamespace.GetNamespaceMembers().SingleOrDefault(n => n.Name == "Gallery")
            ?.GetNamespaceMembers().SingleOrDefault(n => n.Name == "Web")
            ?.GetNamespaceMembers().SingleOrDefault(n => n.Name == "Models");
        if (models?.GetTypeMembers().Length > 0)
            context.ReportDiagnostic(Diagnostic.Create(Rule, models.Locations.FirstOrDefault(), "Use Core models in Web"));
    }

    private static void CheckCore(CompilationAnalysisContext context)
    {
        var core = context.Compilation.Assembly;
        void Reject(ISymbol? symbol, string reason) =>
            context.ReportDiagnostic(Diagnostic.Create(Rule, symbol?.Locations.FirstOrDefault(l => l.IsInSource), reason));

        foreach (var reference in context.Compilation.ReferencedAssemblyNames)
            if (reference.Name == "Gallery.Web" || reference.Name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal))
                Reject(null, $"Core must not reference {reference.Name}");

        INamedTypeSymbol? Require(string name)
        {
            var type = core.GetTypeByMetadataName("Gallery.Core." + name);
            if (type is null) Reject(null, $"Core must own {name}");
            return type;
        }

        foreach (var name in new[] {
            "Features.Duplicates.DuplicateRules", "Features.Curation.LibraryRules", "Features.Curation.ReviewDecision",
            "Features.Browsing.PromptRules", "Features.Media.Removal.Managers.Validators.RemovalRules",
            "Features.Browsing.Filtering.GalleryFilterProcessor", "Features.Ingestion.Metadata.ComfyMetadata",
            "Features.Duplicates.PerceptualImageHasher", "Features.Vision.Endpoints.VisionService",
            "Features.Ingestion.Gateways.VideoTools", "Infrastructure.Persistence.Sqlite.DataManagers.GalleryStore",
            "Features.Vaults.VaultStore", "Features.Vaults.Session.VaultSession", "Features.Ingestion.Managers.Reporters.IngestionTimings" })
            if (Require(name) is { DeclaredAccessibility: Accessibility.Public } type)
                Reject(type, $"{type} must remain internal");

        foreach (var name in new[] { "Exceptions.GalleryBusinessException", "Exceptions.GalleryTechnicalException",
            "Exceptions.LogEventBase", "Exceptions.ExceptionCause", "Exceptions.Severity", "Services.GalleryDisplay",
            "Features.Vaults.VaultAccess", "Features.Vaults.VaultCredentialKind", "Features.Vaults.VaultHistory" })
            Require(name);

        if (Require("Features.Storage.DriveOperations.DriveOperationConflictException") is { DeclaredAccessibility: not Accessibility.Public } conflict)
            Reject(conflict, "DriveOperationConflictException must be public");

        if (Require("Services.GalleryScope") is { } scope)
        {
            foreach (var field in scope.GetMembers().OfType<IFieldSymbol>())
                if (!field.IsStatic && !field.IsReadOnly && field.Type.TypeKind != TypeKind.Delegate)
                    Reject(field, $"GalleryScope collaborator {field.Name} must be readonly");

            var contracts = PublicMembers<IPropertySymbol>(scope).Select(p => p.Type).OfType<INamedTypeSymbol>().Append(scope);
            foreach (var contract in contracts)
            foreach (var method in PublicMembers<IMethodSymbol>(contract))
            foreach (var type in Signature(method).SelectMany(Parts))
            {
                if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, core) || type is not INamedTypeSymbol) continue;
                var ns = type.ContainingNamespace.ToDisplayString();
                if (type.DeclaredAccessibility != Accessibility.Public ||
                    new[] { ".Infrastructure", ".Features", ".Composition", ".Shared" }.Any(ns.Contains))
                    Reject(method, $"{method} exposes interior type {type}");
            }
        }

        if (Require("Infrastructure.Persistence.Sqlite.DataManagers.GalleryStore") is { } store)
        {
            foreach (var member in store.GetMembers())
                if (member is INamedTypeSymbol { Name: "ImportCatalog" } ||
                    (member is IFieldSymbol || member.DeclaredAccessibility == Accessibility.Public) &&
                    MemberTypes(member).Any(t => ContainsProvider(t, "Microsoft.Data.Sqlite")))
                    Reject(member, $"Storage provider detail leaked by {member}");
        }

        foreach (var name in new[] { "Features.Backups.GalleryBackupWriter", "Features.Backups.GalleryRestore" })
            if (Require(name) is { } workflow)
                foreach (var member in MembersAndNested(workflow))
                    if (MemberTypes(member).Any(t => ContainsProvider(t, "Azure")))
                        Reject(member, $"Backup workflow member {member} uses an Azure provider type");

        foreach (var name in new[] { "Models.ImageRecordEdit", "Models.ReviewState" })
            if (Require(name) is { } model)
                foreach (var method in PublicMembers<IMethodSymbol>(model))
                    if (method.Name is "ToRecord" or "Capture") Reject(method, $"{model} must expose state only");

        if (Require("Models.ImageRecordEdit") is { } edit)
        {
            var properties = PublicMembers<IPropertySymbol>(edit).ToArray();
            string[] expected = ["Id", "Description", "UserDescription", "Tags", "AnalysisModel", "IsFavorite",
                "IsMarkedForDeletion", "Collections", "Rating", "IsReviewed"];
            if (!properties.Select(p => p.Name).Order().SequenceEqual(expected.Order()) ||
                properties.Any(p => p.Name == "Id" && p.SetMethod != null))
                Reject(edit, "ImageRecordEdit must keep Id read-only and expose only editable fields");
        }

        if (Require("Exceptions.GalleryException") is { } exception)
            foreach (var name in new[] { "Reason", "HttpStatusCode" })
                if (!PublicMembers<IPropertySymbol>(exception).Any(p => p.Name == name &&
                    p.GetMethod is { IsVirtual: false, IsAbstract: false, IsOverride: false }))
                    Reject(exception, $"GalleryException.{name} must have a fixed getter");

        if (Require("Exceptions.ContextualData") is { } data)
        {
            SpecialType[] expected = [SpecialType.System_String, SpecialType.System_Int32, SpecialType.System_Int64,
                SpecialType.System_Single, SpecialType.System_Double, SpecialType.System_Decimal, SpecialType.System_Boolean,
                SpecialType.System_DateTime];
            var overloads = PublicMembers<IMethodSymbol>(data).Where(m => m.Name == "Add").ToArray();
            if (overloads.Any(m => m.Parameters.Length != 2 || m.Parameters[0].Type.SpecialType != SpecialType.System_String) ||
                !overloads.Select(m => m.Parameters[1].Type.SpecialType).Order().SequenceEqual(expected.Order()) ||
                data.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length != 0))
                Reject(data, "ContextualData requires the supported Add overloads and a parameterless public constructor");
        }
    }

    private static IEnumerable<T> PublicMembers<T>(INamedTypeSymbol owner) where T : ISymbol =>
        owner.GetMembers().OfType<T>().Where(m => m.DeclaredAccessibility == Accessibility.Public);

    private static bool IsBackupWorkflow(INamedTypeSymbol? type)
    {
        while (type?.ContainingType is not null) type = type.ContainingType;
        return type?.ToDisplayString() is "Gallery.Core.Features.Backups.GalleryBackupWriter" or "Gallery.Core.Features.Backups.GalleryRestore";
    }

    private static IEnumerable<ISymbol> MembersAndNested(INamedTypeSymbol type) =>
        type.GetMembers().Concat(type.GetTypeMembers().SelectMany(MembersAndNested));

    private static IEnumerable<ITypeSymbol> MemberTypes(ISymbol member) => member switch
    {
        IMethodSymbol method => Signature(method),
        IFieldSymbol field => [field.Type],
        IPropertySymbol property => [property.Type],
        _ => []
    };

    private static IEnumerable<ITypeSymbol> Signature(IMethodSymbol method) =>
        method.Parameters.Select(p => p.Type).Append(method.ReturnType);

    private static bool ContainsProvider(ITypeSymbol type, string provider) =>
        Parts(type).Any(t => t.ContainingNamespace?.ToDisplayString() is { } ns &&
            (ns == provider || ns.StartsWith(provider + ".", StringComparison.Ordinal)));

    private static IEnumerable<ITypeSymbol> Parts(ITypeSymbol type)
    {
        yield return type;
        IEnumerable<ITypeSymbol> children = type switch
        {
            IArrayTypeSymbol array => [array.ElementType],
            IPointerTypeSymbol pointer => [pointer.PointedAtType],
            INamedTypeSymbol named => named.TypeArguments,
            _ => []
        };
        foreach (var child in children.SelectMany(Parts)) yield return child;
    }
}
