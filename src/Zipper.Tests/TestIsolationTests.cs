using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace Zipper.Tests;

/// <summary>
/// Enforces process-global state isolation in xUnit tests:
/// CWD mutations (<c>Directory.SetCurrentDirectory</c> / <c>Environment.CurrentDirectory =</c>)
/// must be serialized in <c>[Collection("ConsoleTests")]</c> (directly or via
/// <see cref="WorkingDirectoryTestBase"/>), and console redirection must go through
/// <see cref="ConsoleOutputCapture"/> rather than calling <c>Console.SetOut</c>/<c>Console.SetError</c>.
/// </summary>
public sealed class TestIsolationTests
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex CwdMutationRegex = new(
        @"\b(?:Directory\.SetCurrentDirectory\s*\(|Environment\.CurrentDirectory\s*=[^=])",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ConsoleRedirectionRegex = new(
        @"\bConsole\.Set(?:Out|Error)\s*\(",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ConsoleTestsCollectionRegex = new(
        @"\[Collection\(\s*""ConsoleTests""\s*\)\]",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex InheritsWorkingDirectoryBaseRegex = new(
        @":\s*WorkingDirectoryTestBase\b",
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
    }

    internal static List<string> FindGlobalStateViolations(string source, string relativePath)
    {
        var violations = new List<string>();
        var codeWithoutComments = StripComments(source);

        if (CwdMutationRegex.IsMatch(codeWithoutComments)
            && !ConsoleTestsCollectionRegex.IsMatch(codeWithoutComments)
            && !InheritsWorkingDirectoryBaseRegex.IsMatch(codeWithoutComments))
        {
            violations.Add(
                $"{relativePath}: mutates process current working directory without serialization. " +
                "Add [Collection(\"ConsoleTests\")] or inherit WorkingDirectoryTestBase so CWD changes cannot race with parallel xUnit tests.");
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

    private static string StripComments(string source)
    {
        var withoutBlockComments = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline, RegexTimeout);
        return Regex.Replace(withoutBlockComments, @"//[^\r\n]*", string.Empty, RegexOptions.None, RegexTimeout);
    }
}
