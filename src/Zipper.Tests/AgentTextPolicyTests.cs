using System.Text.RegularExpressions;
using Xunit;

namespace Zipper.Tests;

public sealed class AgentTextPolicyTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing AGENTS.md.");
    }

    [Fact]
    public void SourceFiles_ShouldUseFileScopedNamespaces()
    {
        var srcDir = Path.Combine(RepoRoot, "src");
        var blockScopedRegex = new Regex(@"^\s*namespace\s+[\w.]+\s*(\r?\n\s*)?\{", RegexOptions.Multiline, TimeSpan.FromSeconds(1));
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            if (blockScopedRegex.IsMatch(content))
            {
                violations.Add(Path.GetRelativePath(RepoRoot, file));
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Use file-scoped namespaces (`namespace X;`) in: {string.Join(", ", violations)}");
    }

    [Fact]
    public void RootAgentInstructions_ShouldStayWithinByteBudget()
    {
        var agentsBytes = new FileInfo(Path.Combine(RepoRoot, "AGENTS.md")).Length;
        var claudeBytes = new FileInfo(Path.Combine(RepoRoot, "CLAUDE.md")).Length;
        var reviewBytes = new FileInfo(Path.Combine(RepoRoot, "REVIEW.md")).Length;

        Assert.True(agentsBytes <= 2000, $"AGENTS.md is {agentsBytes} bytes (budget <= 2000). Move enforceable rules to tests/lints.");
        Assert.True(claudeBytes <= 300, $"CLAUDE.md is {claudeBytes} bytes (budget <= 300). Keep it a thin pointer to AGENTS.md.");
        Assert.True(reviewBytes <= 2000, $"REVIEW.md is {reviewBytes} bytes (budget <= 2000). Move enforceable rules to tests/lints.");
    }

    [Fact]
    public void AgentFacingDocs_ShouldNotContainStaleRuleOrRetiredReviewerReferences()
    {
        var files = new List<string>
        {
            Path.Combine(RepoRoot, "AGENTS.md"),
            Path.Combine(RepoRoot, "CLAUDE.md"),
            Path.Combine(RepoRoot, "REVIEW.md"),
            Path.Combine(RepoRoot, "CI.md"),
            Path.Combine(RepoRoot, ".ratchet", "checks.yaml"),
        };
        files.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md", SearchOption.AllDirectories));

        var violations = FindStaleAgentReferences(RepoRoot, files);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FindStaleAgentReferences_DeletedRulesAndReviewers_ReportsViolations()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zipper-agent-ref-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var doc = Path.Combine(tempRoot, "guide.md");
            File.WriteAllText(doc, "Violates Critical Rule 5.\nRun nori-code-reviewer or the autoreview skill.\nValid invariant text.\n");

            var violations = FindStaleAgentReferences(tempRoot, [doc]);

            Assert.Equal(3, violations.Count);
            Assert.Contains(violations, v => v.Contains("guide.md:1:", StringComparison.Ordinal) && v.Contains("Critical Rule 5", StringComparison.Ordinal));
            Assert.Contains(violations, v => v.Contains("guide.md:2:", StringComparison.Ordinal) && v.Contains("nori-code-reviewer", StringComparison.Ordinal));
            Assert.Contains(violations, v => v.Contains("guide.md:2:", StringComparison.Ordinal) && v.Contains("autoreview skill", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static List<string> FindStaleAgentReferences(string repoRoot, IEnumerable<string> files)
    {
        var pattern = new Regex(
            @"\b(?:Critical Rules?\s+\d+|nori-code-reviewer|autoreview skill)\b",
            RegexOptions.None,
            TimeSpan.FromSeconds(1));
        var violations = new List<string>();

        foreach (var file in files)
        {
            if (!File.Exists(file))
            {
                continue;
            }

            var relPath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in pattern.Matches(lines[i]))
                {
                    violations.Add($"{relPath}:{i + 1}: Remove stale reference '{match.Value}' — link to the active invariant or gate instead.");
                }
            }
        }

        return violations;
    }

    [Fact]
    public void HistoricalSuperpowersPlans_ShouldNotAccumulate()
    {
        var plansDir = Path.Combine(RepoRoot, "docs", "superpowers", "plans");
        var count = Directory.Exists(plansDir)
            ? Directory.GetFiles(plansDir, "*.md", SearchOption.AllDirectories).Length
            : 0;

        Assert.Equal(0, count);
    }
}
