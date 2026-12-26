using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Zipper.Tests;

/// <summary>
/// Enforces process-global state isolation in xUnit tests:
/// CWD mutations (<c>Directory.SetCurrentDirectory</c> / <c>Environment.CurrentDirectory =</c>),
/// direct CWD reads (<c>Directory.GetCurrentDirectory</c> / <c>Environment.CurrentDirectory</c>),
/// and CWD-coupled CLI entry points (<c>Program.Main</c>, <c>BisectCliWorkflow.Run*</c>,
/// <c>ConformanceCliWorkflow.Run</c>, <c>ArchiveTestCliWorkflow.RunAsync</c>,
/// <c>CliModules.Create</c>, <c>PipelineTestHelper.*</c>) must be serialized in
/// <c>[Collection("ConsoleTests")]</c> (directly or via <see cref="WorkingDirectoryTestBase"/>),
/// and console redirection must go through <see cref="ConsoleOutputCapture"/> rather than
/// calling <c>Console.SetOut</c>/<c>Console.SetError</c>.
/// </summary>
public sealed class TestIsolationTests
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex ConsoleRedirectionRegex = new(
        @"\bConsole\.Set(?:Out|Error)\s*\(",
        RegexOptions.Compiled,
        RegexTimeout);

    [Fact]
    public void WorkingDirectoryTestBase_ShouldDeclareInheritableConsoleTestsCollection()
    {
        var collectionUsage = typeof(CollectionAttribute).GetCustomAttribute<AttributeUsageAttribute>();
        Assert.NotNull(collectionUsage);
        Assert.True(collectionUsage.Inherited, "xUnit CollectionAttribute must remain inheritable for WorkingDirectoryTestBase subclasses.");

        var hasConsoleTests = typeof(WorkingDirectoryTestBase)
            .GetCustomAttributesData()
            .Any(attr => string.Equals(attr.AttributeType.FullName, typeof(CollectionAttribute).FullName, StringComparison.Ordinal)
                && attr.ConstructorArguments.Count == 1
                && string.Equals(attr.ConstructorArguments[0].Value as string, "ConsoleTests", StringComparison.Ordinal));

        Assert.True(hasConsoleTests, "WorkingDirectoryTestBase must declare [Collection(\"ConsoleTests\")].");
    }

    [Fact]
    public void TestFiles_GlobalCwdAndConsoleMutations_ShouldBeIsolated()
    {
        var testsRoot = Path.Combine(RepoRootFinder.Find(), "src", "Zipper.Tests");
        var files = Directory.GetFiles(testsRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(files);

        var violations = new List<string>();
        foreach (var file in files)
        {
            var relPath = Path.GetRelativePath(testsRoot, file).Replace('\\', '/');
            if (string.Equals(relPath, "TestIsolationTests.cs", StringComparison.Ordinal))
            {
                continue;
            }

            var source = File.ReadAllText(file);
            violations.AddRange(FindGlobalStateViolations(source, relPath));
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FindGlobalStateViolations_ShouldCatchUnserializedCwdMutationAndDirectConsoleRedirection()
    {
        const string unserializedCwdSource = """
            public class ProductionManifestComparerTests
            {
                [Fact]
                public void Test()
                {
                    Directory.SetCurrentDirectory("/tmp");
                }
            }
            """;

        const string directConsoleSource = """
            public class SomeTests
            {
                [Fact]
                public void Test()
                {
                    Console.SetOut(TextWriter.Null);
                }
            }
            """;

        const string serializedCwdSource = """
            [Collection("ConsoleTests")]
            public class ProductionManifestComparerTests
            {
                [Fact]
                public void Test()
                {
                    Directory.SetCurrentDirectory("/tmp");
                }
            }
            """;

        var cwdFindings = FindGlobalStateViolations(unserializedCwdSource, "ManifestComparison/ProductionManifestComparerTests.cs");
        Assert.Single(cwdFindings);
        Assert.Contains("[Collection(\"ConsoleTests\")]", cwdFindings[0], StringComparison.Ordinal);

        var consoleFindings = FindGlobalStateViolations(directConsoleSource, "SomeTests.cs");
        Assert.Single(consoleFindings);
        Assert.Contains("ConsoleOutputCapture.RunWithCapturedOutput", consoleFindings[0], StringComparison.Ordinal);

        Assert.Empty(FindGlobalStateViolations(serializedCwdSource, "ManifestComparison/ProductionManifestComparerTests.cs"));
        Assert.Empty(FindGlobalStateViolations(directConsoleSource, "TestHelpers/ConsoleOutputCapture.cs"));
        Assert.Single(FindGlobalStateViolations(serializedCwdSource + "\n" + unserializedCwdSource.Replace(
            "ProductionManifestComparerTests", "UnserializedTests", StringComparison.Ordinal), "MixedTests.cs"));
    }

    [Fact]
    public void FindGlobalStateViolations_ShouldCatchUnserializedCwdReadsAndCliWorkflowEntryPoints()
    {
        // Regression shapes for #1644/#1649/#1647 (OutputCollisionOwnershipTests), #1627/#1653 (BisectTests),
        // and #1628 (EsiProtocolAndAuditTests).
        const string unserializedGetCwdSource = """
            public sealed class OutputCollisionOwnershipTests : TempDirectoryTestBase
            {
                [Fact]
                public void Test()
                {
                    var workDir = Path.Combine(Directory.GetCurrentDirectory(), "race");
                }
            }
            """;

        const string unserializedBisectSource = """
            public sealed class BisectTests
            {
                [Fact]
                public async Task Test()
                {
                    await BisectCliWorkflow.RunAsync(["--bisect-cmd", "exit 1"]);
                }
            }
            """;

        const string unserializedProgramMainSource = """
            public sealed class EsiProtocolAndAuditTests : TempDirectoryTestBase
            {
                [Fact]
                public async Task Test()
                {
                    await Program.Main(["--audit-production", this.TempDir]);
                }
            }
            """;

        const string serializedBisectSource = """
            [Collection("ConsoleTests")]
            public sealed class BisectTests
            {
                [Fact]
                public async Task Test()
                {
                    await BisectCliWorkflow.RunAsync(["--bisect-cmd", "exit 1"]);
                }
            }
            """;

        var getCwdFindings = FindGlobalStateViolations(unserializedGetCwdSource, "OutputCollisionOwnershipTests.cs");
        Assert.Single(getCwdFindings);
        Assert.Contains("[Collection(\"ConsoleTests\")]", getCwdFindings[0], StringComparison.Ordinal);

        var bisectFindings = FindGlobalStateViolations(unserializedBisectSource, "BisectTests.cs");
        Assert.Single(bisectFindings);
        Assert.Contains("[Collection(\"ConsoleTests\")]", bisectFindings[0], StringComparison.Ordinal);

        var mainFindings = FindGlobalStateViolations(unserializedProgramMainSource, "EsiProtocolAndAuditTests.cs");
        Assert.Single(mainFindings);
        Assert.Contains("[Collection(\"ConsoleTests\")]", mainFindings[0], StringComparison.Ordinal);

        Assert.Empty(FindGlobalStateViolations(serializedBisectSource, "BisectTests.cs"));
    }

    private static readonly string[] WatchedTokens =
    [
        "SetCurrentDirectory",
        "GetCurrentDirectory",
        "CurrentDirectory",
        "Program",
        "BisectCliWorkflow",
        "ConformanceCliWorkflow",
        "ArchiveTestCliWorkflow",
        "PipelineTestHelper",
        "CliModules",
        "Console.SetOut",
        "Console.SetError",
    ];

    internal static List<string> FindGlobalStateViolations(string source, string relativePath)
    {
        var hasWatchedToken = false;
        foreach (var token in WatchedTokens)
        {
            if (source.Contains(token, StringComparison.Ordinal))
            {
                hasWatchedToken = true;
                break;
            }
        }

        if (!hasWatchedToken)
        {
            return [];
        }

        var violations = new List<string>();
        var codeWithoutComments = StripComments(source);
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();

        var mutatingTypes = root.DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>()
            .Where(IsCwdMutation)
            .Select(access => access.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault())
            .Distinct()
            .ToHashSet();

        foreach (var type in mutatingTypes)
        {
            if (type is not null && IsSerialized(type))
            {
                continue;
            }

            violations.Add(
                $"{relativePath}: {type?.Identifier.ValueText ?? "top-level code"} mutates process current working directory without serialization. " +
                "Add [Collection(\"ConsoleTests\")] or inherit WorkingDirectoryTestBase so CWD changes cannot race with parallel xUnit tests.");
        }

        var cwdDependentTypes = root.DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>()
            .Where(access => IsCwdDependentAccess(access, relativePath))
            .Select(access => access.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault())
            .Distinct();

        foreach (var type in cwdDependentTypes)
        {
            if (mutatingTypes.Contains(type) || (type is not null && IsSerialized(type)))
            {
                continue;
            }

            violations.Add(
                $"{relativePath}: {type?.Identifier.ValueText ?? "top-level code"} reads process current working directory or invokes a CWD-coupled CLI entry point without serialization. " +
                "Add [Collection(\"ConsoleTests\")] or inherit WorkingDirectoryTestBase so parallel CWD mutations cannot race with this test.");
        }

        if (!string.Equals(relativePath, "TestHelpers/ConsoleOutputCapture.cs", StringComparison.Ordinal)
            && ConsoleRedirectionRegex.IsMatch(codeWithoutComments))
        {
            violations.Add(
                $"{relativePath}: calls Console.SetOut/Console.SetError directly. " +
                "Use ConsoleOutputCapture.RunWithCapturedOutput to keep console redirection isolated across parallel xUnit tests.");
        }

        return violations;
    }

    private static bool IsCwdMutation(MemberAccessExpressionSyntax access) =>
        (RightmostName(access.Expression), access.Name.Identifier.ValueText) switch
        {
            ("Directory", "SetCurrentDirectory") =>
                access.Parent is InvocationExpressionSyntax invocation && invocation.Expression == access,
            ("Environment", "CurrentDirectory") =>
                access.Parent is AssignmentExpressionSyntax assignment && assignment.Left == access,
            _ => false,
        };

    private static bool IsCwdDependentAccess(MemberAccessExpressionSyntax access, string relativePath)
    {
        var receiver = RightmostName(access.Expression);
        var member = access.Name.Identifier.ValueText;
        var isInvocation = access.Parent is InvocationExpressionSyntax invocation && invocation.Expression == access;

        return (receiver, member) switch
        {
            ("Directory", "GetCurrentDirectory") => isInvocation,
            ("Environment", "CurrentDirectory") =>
                !(access.Parent is AssignmentExpressionSyntax assignment && assignment.Left == access),
            ("Program", "Main") => isInvocation,
            ("BisectCliWorkflow", "RunAsync" or "RunProbeAsync") => isInvocation,
            ("ConformanceCliWorkflow", "Run") => isInvocation,
            ("ArchiveTestCliWorkflow", "RunAsync") => isInvocation,
            ("PipelineTestHelper", "Parse" or "Build") => isInvocation,
            ("CliModules", "Create") =>
                isInvocation && !string.Equals(relativePath, "Cli/PipelineTestHelper.cs", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static bool IsSerialized(TypeDeclarationSyntax type) =>
        type.BaseList?.Types.Any(baseType => RightmostName(baseType.Type) == nameof(WorkingDirectoryTestBase)) == true
        || type.AttributeLists.SelectMany(list => list.Attributes).Any(attribute =>
            RightmostName(attribute.Name) is "Collection" or "CollectionAttribute"
            && attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression)
            && literal.Token.ValueText == "ConsoleTests");

    private static string? RightmostName(ExpressionSyntax expression) => expression switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        QualifiedNameSyntax name => name.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax name => name.Name.Identifier.ValueText,
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        _ => null,
    };

    private static string StripComments(string source)
    {
        var withoutBlockComments = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline, RegexTimeout);
        return Regex.Replace(withoutBlockComments, @"//[^\r\n]*", string.Empty, RegexOptions.None, RegexTimeout);
    }
}
