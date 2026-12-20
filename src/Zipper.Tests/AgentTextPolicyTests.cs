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

        Assert.True(agentsBytes <= 2000, $"AGENTS.md is {agentsBytes} bytes (budget <= 2000). Move enforceable rules to tests/lints.");
        Assert.True(claudeBytes <= 300, $"CLAUDE.md is {claudeBytes} bytes (budget <= 300). Keep it a thin pointer to AGENTS.md.");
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
