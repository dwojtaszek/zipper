using System.Text.RegularExpressions;
using Xunit;

namespace Zipper.Tests;

/// <summary>
/// Tests that verify .editorconfig contains the required settings.
/// </summary>
public class EditorConfigTests
{
    private const string EditorConfigFileName = ".editorconfig";
    private const int RegexTimeoutSeconds = 1;

    private static readonly string RepoRoot = RepoRootFinder.Find();

    [Fact]
    public void EditorConfig_ShouldHave_SecurityCategory_SetToError()
    {
        var path = Path.Combine(RepoRoot, EditorConfigFileName);
        var content = File.ReadAllText(path);

        // Regex ensures we match the setting at the start of a line (or preceded by spaces, but not #)
        // and allows flexible whitespace around the equals sign.
        var hasSecurityCategory = Regex.IsMatch(content, @"^(?!\s*#)\s*dotnet_analyzer_diagnostic\.category-Security\.severity\s*=\s*error", RegexOptions.Multiline, System.TimeSpan.FromSeconds(RegexTimeoutSeconds));

        Assert.True(
            hasSecurityCategory,
            "Expected .editorconfig to elevate security analyzer rules (category-Security) to error severity."
        );
    }

    [Theory]
    [InlineData("ZIP001")]
    [InlineData("ZIP002")]
    [InlineData("ZIP003")]
    [InlineData("ZIP004")]
    [InlineData("FGR_FLAT_ACCESS")]
    [InlineData("CA2022")]
    [InlineData("MA0042")]
    [InlineData("MA0074")]
    [InlineData("MA0240")]
    [InlineData("RCS1075")]
    [InlineData("RS0030")]
    public void EditorConfig_ShouldEnforceCriticalRuleAsErrorInProductionSection(string diagnosticId)
    {
        var path = Path.Combine(RepoRoot, EditorConfigFileName);
        var content = File.ReadAllText(path);

        var testSectionIndex = content.IndexOf("[**/{Zipper.Tests,Zipper.Analyzers.Tests}/**.cs]", StringComparison.Ordinal);
        Assert.True(testSectionIndex > 0, "Expected test-project override section in .editorconfig.");

        var productionSection = content[..testSectionIndex];
        var pattern = $@"^(?!\s*#)\s*dotnet_diagnostic\.{Regex.Escape(diagnosticId)}\.severity\s*=\s*error\b";
        var isEnforcedInProduction = Regex.IsMatch(
            productionSection,
            pattern,
            RegexOptions.Multiline,
            TimeSpan.FromSeconds(RegexTimeoutSeconds));

        Assert.True(
            isEnforcedInProduction,
            $"Expected {diagnosticId} to be set to error in the production [*.cs] section (before the test override section) of .editorconfig.");
    }

    [Fact]
    public void EditorConfig_ShouldNotDuplicateSettingsInProductionSection()
    {
        var path = Path.Combine(RepoRoot, EditorConfigFileName);
        var content = File.ReadAllText(path);

        var testSectionIndex = content.IndexOf("[**/{Zipper.Tests,Zipper.Analyzers.Tests}/**.cs]", StringComparison.Ordinal);
        Assert.True(testSectionIndex > 0, "Expected test-project override section in .editorconfig.");

        var productionSection = content[..testSectionIndex];
        var keys = Regex.Matches(
                productionSection,
                @"^(?!\s*#)\s*(?<key>[A-Za-z0-9_.-]+)\s*=",
                RegexOptions.Multiline,
                TimeSpan.FromSeconds(RegexTimeoutSeconds))
            .Select(m => m.Groups["key"].Value)
            .ToList();

        var duplicates = keys
            .GroupBy(k => k, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        Assert.True(duplicates.Count == 0, $"Duplicate .editorconfig settings: {string.Join(", ", duplicates)}");
    }

    [Fact]
    public void EditorConfig_TestSection_ShouldOnlySuppressRulesNotEnableProductionRules()
    {
        var path = Path.Combine(RepoRoot, EditorConfigFileName);
        var content = File.ReadAllText(path);

        var testSectionIndex = content.IndexOf("[**/{Zipper.Tests,Zipper.Analyzers.Tests}/**.cs]", StringComparison.Ordinal);
        Assert.True(testSectionIndex > 0, "Expected test-project override section in .editorconfig.");

        var testSection = content[testSectionIndex..];
        var activeRuleInTestSection = Regex.Match(
            testSection,
            @"^(?!\s*#)\s*dotnet_diagnostic\.\w+\.severity\s*=\s*(warning|error|suggestion)\b",
            RegexOptions.Multiline,
            TimeSpan.FromSeconds(RegexTimeoutSeconds));

        Assert.False(
            activeRuleInTestSection.Success,
            $"Found non-none diagnostic severity in test-only section ('{activeRuleInTestSection.Value.Trim()}'). Production rules must appear in [*.cs] above the test section.");
    }

    [Fact]
    public void SourceFiles_ShouldNotDisableRulesAlreadyDisabledInEditorConfig()
    {
        var editorConfigContent = File.ReadAllText(Path.Combine(RepoRoot, EditorConfigFileName));
        var testSectionIndex = editorConfigContent.IndexOf("[**/{Zipper.Tests,Zipper.Analyzers.Tests}/**.cs]", StringComparison.Ordinal);
        Assert.True(testSectionIndex > 0, "Expected test-project override section in .editorconfig.");

        var globalDisabled = ParseDisabledDiagnosticIds(editorConfigContent[..testSectionIndex]);
        var testDisabled = new HashSet<string>(globalDisabled, StringComparer.Ordinal);
        testDisabled.UnionWith(ParseDisabledDiagnosticIds(editorConfigContent[testSectionIndex..]));

        var srcRoot = Path.Combine(RepoRoot, "src");
        var files = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(files);

        var violations = new List<string>();
        foreach (var file in files)
        {
            var relPath = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            var isTestFile = relPath.StartsWith("src/Zipper.Tests/", StringComparison.Ordinal)
                || relPath.StartsWith("src/Zipper.Analyzers.Tests/", StringComparison.Ordinal);
            var disabledIds = isTestFile ? testDisabled : globalDisabled;

            violations.AddRange(FindRedundantPragmaDisables(File.ReadAllText(file), relPath, disabledIds));
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceFiles_ShouldNotContainCopyrightHeaders()
    {
        var srcRoot = Path.Combine(RepoRoot, "src");
        var files = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(files);

        var violations = new List<string>();
        foreach (var file in files)
        {
            var relPath = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            violations.AddRange(FindCopyrightHeaderViolations(File.ReadAllText(file), relPath));
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FindCopyrightHeaderViolations_StyleCopHeader_ShouldReportFixableViolation()
    {
        const string sample = "// <copyright file=\"Sample.cs\" company=\"Example\">\n// Copyright (c) Example.\n// </copyright>\nnamespace Zipper;\n";

        var violations = FindCopyrightHeaderViolations(sample, "src/Sample.cs");

        var violation = Assert.Single(violations);
        Assert.Contains("src/Sample.cs:1:", violation, StringComparison.Ordinal);
        Assert.Contains("Remove", violation, StringComparison.Ordinal);
    }

    private static List<string> FindCopyrightHeaderViolations(string source, string relativePath)
    {
        var violations = new List<string>();
        var lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"^\s*//\s*<copyright\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(RegexTimeoutSeconds)))
            {
                violations.Add($"{relativePath}:{i + 1}: Remove copyright header ('// <copyright ...>') — file copyright headers are banned in this repository.");
            }
        }

        return violations;
    }

    private static HashSet<string> ParseDisabledDiagnosticIds(string section)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(
            section,
            @"^(?!\s*#)\s*dotnet_diagnostic\.(?<id>[A-Za-z0-9_]+)\.severity\s*=\s*none\b",
            RegexOptions.Multiline,
            TimeSpan.FromSeconds(RegexTimeoutSeconds)))
        {
            ids.Add(match.Groups["id"].Value);
        }

        return ids;
    }

    private static List<string> FindRedundantPragmaDisables(string source, string relativePath, HashSet<string> disabledIds)
    {
        var violations = new List<string>();
        var lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var match = Regex.Match(
                lines[i],
                @"^\s*#pragma\s+warning\s+disable\s+(?<ids>[^/\r\n]+)",
                RegexOptions.None,
                TimeSpan.FromSeconds(RegexTimeoutSeconds));
            if (!match.Success)
            {
                continue;
            }

            foreach (var rawId in match.Groups["ids"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (disabledIds.Contains(rawId))
                {
                    violations.Add($"{relativePath}:{i + 1}: Remove redundant '#pragma warning disable {rawId}' — {rawId} is already set to 'none' in .editorconfig.");
                }
            }
        }

        return violations;
    }
}
