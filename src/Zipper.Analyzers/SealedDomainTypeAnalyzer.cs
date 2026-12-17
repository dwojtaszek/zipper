using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Zipper.Analyzers;

/// <summary>
/// Diagnostic analyzer enforcing sealed record/value-type patterns (ZIP004):
/// Encourages sealed keyword for types that should not be inherited.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SealedDomainTypeAnalyzer : ZipperAnalyzerBase
{
    public const string DiagnosticId = "ZIP004";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Prefer sealed for domain types",
        messageFormat: "Consider sealing {0} to prevent unintended inheritance",
        category: "Architecture",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Domain types that are not designed for inheritance should be marked sealed to preserve architectural invariants.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    protected override void RegisterActions(AnalysisContext context)
    {

        context.RegisterSyntaxNodeAction(
            AnalyzeTypeDeclarations,
            SyntaxKind.ClassDeclaration,
            SyntaxKind.RecordDeclaration);
    }

    private static void AnalyzeTypeDeclarations(SyntaxNodeAnalysisContext context)
    {
        if (context.Node is not TypeDeclarationSyntax typeDecl)
        {
            return;
        }

        if (!IsDomainType(typeDecl.Identifier.Text))
        {
            return;
        }

        // Use the symbol so modifiers combined across partial declarations
        // (for example, sealed on one part) are respected.
        if (context.SemanticModel.GetDeclaredSymbol(typeDecl, context.CancellationToken) is not INamedTypeSymbol symbol
            || symbol.IsSealed
            || symbol.IsAbstract
            || symbol.IsStatic)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, typeDecl.Identifier.GetLocation(), typeDecl.Identifier.Text));
    }

    private static bool IsDomainType(string typeName)
    {
        return typeName.IndexOf("CONFIG", StringComparison.OrdinalIgnoreCase) >= 0
            || typeName.IndexOf("PLAN", StringComparison.OrdinalIgnoreCase) >= 0
            || typeName.IndexOf("REQUEST", StringComparison.OrdinalIgnoreCase) >= 0
            || typeName.IndexOf("RESULT", StringComparison.OrdinalIgnoreCase) >= 0
            || typeName.IndexOf("MODE", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
