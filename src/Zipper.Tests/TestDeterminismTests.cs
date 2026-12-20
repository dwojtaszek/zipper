using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Zipper.Tests;

public sealed class TestDeterminismTests
{
    private static readonly CSharpCompilation BaseCompilation = CSharpCompilation.Create(
        "TestDeterminism",
        [CSharpSyntaxTree.ParseText("global using System; global using System.Security.Cryptography;")],
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)));

    [Fact]
    public void TestSources_ShouldNotUseUnseededRandomness()
    {
        var repoRoot = RepoRootFinder.Find();
        var testRoots = new[]
        {
            Path.Combine(repoRoot, "src", "Zipper.Tests"),
            Path.Combine(repoRoot, "src", "Zipper.Analyzers.Tests"),
        };

        var files = testRoots
            .Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(files);

        var trees = files
            .Select(file => (
                RelPath: Path.GetRelativePath(repoRoot, file).Replace('\\', '/'),
                Text: File.ReadAllText(file)))
            .Where(item => item.Text.Contains("Random", StringComparison.Ordinal))
            .Select(item => (
                item.RelPath,
                Tree: CSharpSyntaxTree.ParseText(item.Text, path: item.RelPath)))
            .ToList();

        var compilation = BaseCompilation.AddSyntaxTrees(trees.Select(t => t.Tree));
        var violations = new List<string>();
        foreach (var (relPath, tree) in trees)
        {
            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            violations.AddRange(FindUnseededRandomViolations(tree, model, relPath));
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FindUnseededRandomViolations_ShouldCatchHistoricalUnseededMistakesAndAllowSeededRandom()
    {
        const string sample = """
            using System;
            using System.Security.Cryptography;

            namespace SampleTests;

            public sealed class ExampleTests
            {
                public void Bad()
                {
                    var a = new Random();
                    Random b = new();
                    var c = Random.Shared.Next();
                    var d = RandomNumberGenerator.GetInt32(10);
                }

                public void Good()
                {
                    // new Random() and Random.Shared inside comments are ignored.
                    var seeded = new Random(42);
                    Random typedSeeded = new(99);
                    var text = "new Random() Random.Shared";
                }
            }
            """;

        var violations = FindUnseededRandomViolations(sample, "src/Zipper.Tests/ExampleTests.cs");

        Assert.Equal(4, violations.Count);
        Assert.Contains(violations, v => v.Contains(":10:", StringComparison.Ordinal) && v.Contains("new Random(42)", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains(":11:", StringComparison.Ordinal) && v.Contains("new Random(42)", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains(":12:", StringComparison.Ordinal) && v.Contains("Random.Shared", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains(":13:", StringComparison.Ordinal) && v.Contains("RandomNumberGenerator", StringComparison.Ordinal));
    }

    internal static List<string> FindUnseededRandomViolations(string source, string relativePath)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: relativePath);
        var model = BaseCompilation.AddSyntaxTrees(tree).GetSemanticModel(tree, ignoreAccessibility: true);
        return FindUnseededRandomViolations(tree, model, relativePath);
    }

    private static List<string> FindUnseededRandomViolations(SyntaxTree tree, SemanticModel model, string relativePath)
    {
        var root = tree.GetRoot();
        var violations = new List<string>();

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case ObjectCreationExpressionSyntax creation when creation.ArgumentList is null or { Arguments.Count: 0 }:
                    if (IsSystemRandom(model.GetTypeInfo(creation).Type))
                    {
                        var line = creation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        violations.Add($"{relativePath}:{line}: Do not call unseeded `new Random()` in tests — pass an explicit constant seed (e.g., `new Random(42)`).");
                    }

                    break;

                case ImplicitObjectCreationExpressionSyntax implicitCreation when implicitCreation.ArgumentList.Arguments.Count == 0:
                    if (IsSystemRandom(model.GetTypeInfo(implicitCreation).Type))
                    {
                        var line = implicitCreation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        violations.Add($"{relativePath}:{line}: Do not call unseeded `new()` for System.Random in tests — pass an explicit constant seed (e.g., `new Random(42)`).");
                    }

                    break;

                case MemberAccessExpressionSyntax memberAccess:
                    CheckMemberAccess(model, memberAccess, relativePath, violations);
                    break;
            }
        }

        return violations;
    }

    private static void CheckMemberAccess(
        SemanticModel model,
        MemberAccessExpressionSyntax memberAccess,
        string relativePath,
        List<string> violations)
    {
        var name = memberAccess.Name.Identifier.ValueText;
        if (name == "Shared" && IsSystemRandom(model.GetTypeInfo(memberAccess.Expression).Type))
        {
            var line = memberAccess.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            violations.Add($"{relativePath}:{line}: Do not use `Random.Shared` in tests — pass an explicit seeded `new Random(42)` instead.");
            return;
        }

        if (memberAccess.Expression.ToString().Contains("RandomNumberGenerator", StringComparison.Ordinal)
            && IsRandomNumberGenerator(model.GetTypeInfo(memberAccess.Expression).Type))
        {
            var line = memberAccess.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            violations.Add($"{relativePath}:{line}: Do not use `RandomNumberGenerator` in tests — use an explicit seeded `new Random(42)` instead.");
        }
    }

    private static bool IsSystemRandom(ITypeSymbol? type) =>
        type is not null && string.Equals(type.ToDisplayString(), "System.Random", StringComparison.Ordinal);

    private static bool IsRandomNumberGenerator(ITypeSymbol? type) =>
        type is not null
        && string.Equals(type.ToDisplayString(), "System.Security.Cryptography.RandomNumberGenerator", StringComparison.Ordinal);
}
