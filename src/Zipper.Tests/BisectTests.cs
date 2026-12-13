using Xunit;
using Zipper.Bisect;

namespace Zipper.Tests;

// BisectCliWorkflow.RunProbeAsync resolves its probe directory from the process CWD
// and Program.Main validates --output-path against the CWD at that moment, so this
// class must not run in parallel with the CWD-mutating ConsoleTests collection.
[Collection("ConsoleTests")]
public sealed class BisectTests
{
    [Fact]
    public async Task DdminReducer_ShrinksSinglePlantedFailureIn1000ItemsTo1Minimal()
    {
        var items = Enumerable.Range(1, 1000).ToList();
        var (minimal, steps) = await DdminReducer.ReduceAsync(items, subset => Task.FromResult(subset.Contains(731)), maxSteps: 100);

        Assert.Single(minimal);
        Assert.Equal(731, minimal[0]);
        Assert.True(steps > 0 && steps <= 40);
    }

    [Fact]
    public async Task DdminReducer_ShrinksTwoItemInteractionToExactPair()
    {
        var items = Enumerable.Range(1, 64).ToList();
        var (minimal, _) = await DdminReducer.ReduceAsync(items, subset => Task.FromResult(subset.Contains(12) && subset.Contains(51)), maxSteps: 200);

        Assert.Equal([12, 51], minimal);
    }

    [Fact]
    public async Task DdminReducer_RespectsMaxStepsBudget()
    {
        var items = Enumerable.Range(1, 64).ToList();
        int invocations = 0;
        var (_, steps) = await DdminReducer.ReduceAsync(
            items,
            subset =>
            {
                invocations++;
                return Task.FromResult(subset.Contains(12) && subset.Contains(51));
            },
            maxSteps: 3);

        Assert.Equal(3, steps);
        Assert.Equal(3, invocations);
    }

    [Fact]
    public async Task DdminReducer_StripOptionalFlagsAsync_RemovesUnnecessaryFlagsOnlyAndRespectsBudget()
    {
        var args = new[] { "--type", "pdf", "--with-text", "--with-metadata", "--with-families" };
        var (result, stripped, steps) = await DdminReducer.StripOptionalFlagsAsync(
            args,
            candidate => Task.FromResult(candidate.Contains("--with-metadata")),
            maxSteps: 10,
            initialSteps: 2);

        Assert.Contains("--with-metadata", result);
        Assert.DoesNotContain("--with-text", result);
        Assert.DoesNotContain("--with-families", result);
        Assert.Equal(["--with-text", "--with-families"], stripped);
        Assert.Equal(5, steps);

        var (budgetedArgs, budgetedStripped, budgetedSteps) = await DdminReducer.StripOptionalFlagsAsync(
            args,
            _ => Task.FromResult(true),
            maxSteps: 3,
            initialSteps: 2);

        Assert.Equal(["--with-text"], budgetedStripped);
        Assert.Contains("--with-metadata", budgetedArgs);
        Assert.Equal(3, budgetedSteps);
    }

    [Fact]
    public void BisectCliWorkflow_TryParseArgs_ValidatesFlagsAndDefaults()
    {
        Assert.False(BisectCliWorkflow.TryParseArgs(["--bisect-timeout", "10"], out _, out _, out _, out _, out _, out var err1));
        Assert.Contains("--bisect-cmd", err1, StringComparison.Ordinal);
        Assert.False(BisectCliWorkflow.TryParseArgs(["--bisect-cmd"], out _, out _, out _, out _, out _, out _));
        Assert.False(BisectCliWorkflow.TryParseArgs(["--bisect-cmd", "false", "--archive-test-suite", "smoke"], out _, out _, out _, out _, out _, out _));

        Assert.False(BisectCliWorkflow.TryParseArgs(["--bisect-cmd", "false", "--bisect-timeout", "0"], out _, out _, out _, out _, out _, out _));
        Assert.False(BisectCliWorkflow.TryParseArgs(["--bisect-cmd", "false", "--bisect-max-steps", "-1"], out _, out _, out _, out _, out _, out _));

        Assert.True(BisectCliWorkflow.TryParseArgs(
            ["--bisect-cmd", "test -d \"$ZIPPER_BISECT_PATH\"", "--bisect-timeout", "15", "--bisect-max-steps", "20", "--count", "100", "--type", "pdf"],
            out var cmd,
            out var timeout,
            out var maxSteps,
            out var baseArgs,
            out var initialCount,
            out _));
        Assert.Equal("test -d \"$ZIPPER_BISECT_PATH\"", cmd);
        Assert.Equal(15, timeout);
        Assert.Equal(20, maxSteps);
        Assert.Equal(100, initialCount);
        Assert.Contains("--type", baseArgs);
    }

    [Fact]
    public void BisectCliWorkflow_ExecuteTargetCommand_PassesEnvVarAndHandlesExitCodes()
    {
        string temp = Path.Combine(Path.GetTempPath(), $"zipper-bisect-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            string failCmd = OperatingSystem.IsWindows() ? "exit /b 1" : "test -d \"$ZIPPER_BISECT_PATH\" && exit 1";
            string passCmd = OperatingSystem.IsWindows() ? "exit /b 0" : "test -d \"$ZIPPER_BISECT_PATH\" && exit 0";
            Assert.True(BisectCliWorkflow.ExecuteTargetCommand(failCmd, temp, 5));
            Assert.False(BisectCliWorkflow.ExecuteTargetCommand(passCmd, temp, 5));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task BisectCliWorkflow_VerifyConsistentAsync_DetectsFlakyPredicate()
    {
        int calls = 0;
        Assert.False(await BisectCliWorkflow.VerifyConsistentAsync(() => Task.FromResult(++calls == 1)));
        Assert.True(await BisectCliWorkflow.VerifyConsistentAsync(() => Task.FromResult(true)));
    }

    [Fact]
    public async Task BisectCliWorkflow_RunAsync_ReducesFailingPredicateAndRejectsBadArgs()
    {
        string failCmd = OperatingSystem.IsWindows() ? "exit /b 1" : "exit 1";
        string passCmd = OperatingSystem.IsWindows() ? "exit /b 0" : "exit 0";
        Assert.Equal(0, await BisectCliWorkflow.RunAsync(["--bisect-cmd", failCmd, "--count", "2", "--type", "pdf", "--folders", "1", "--bisect-max-steps", "8", "--bisect-timeout", "10"]));
        Assert.Equal(1, await BisectCliWorkflow.RunAsync(["--bisect-cmd", passCmd, "--count", "2", "--type", "pdf", "--folders", "1"]));
        Assert.Equal(1, await BisectCliWorkflow.RunAsync(["--bisect-cmd"]));
    }
}
