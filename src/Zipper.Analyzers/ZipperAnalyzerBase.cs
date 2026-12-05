using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Zipper.Analyzers;

public abstract class ZipperAnalyzerBase : DiagnosticAnalyzer
{
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        RegisterActions(context);
    }

    protected abstract void RegisterActions(AnalysisContext context);

    protected static bool IsInEnclosingType(SyntaxNode node, Func<string, bool> predicate)
    {
        if (node is null)
        {
            throw new ArgumentNullException(nameof(node));
        }

        if (predicate is null)
        {
            throw new ArgumentNullException(nameof(predicate));
        }

        return node.Ancestors()
            .OfType<TypeDeclarationSyntax>()
            .Any(typeDecl => predicate(typeDecl.Identifier.Text));
    }
}
