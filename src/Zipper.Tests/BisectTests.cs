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

    [Fact]
    public void BisectCliWorkflow_TryParseArgs_RejectsTimeoutThatOverflowsMillisecondWait()
    {
        Assert.False(BisectCliWorkflow.TryParseArgs(
            ["--bisect-cmd", "exit 1", "--bisect-timeout", "2147484", "--count", "1", "--type", "pdf"],
            out _,
            out _,
            out _,
            out _,
            out _,
            out var overflowError));
        Assert.Contains("--bisect-timeout", overflowError, StringComparison.Ordinal);

        Assert.True(BisectCliWorkflow.TryParseArgs(
            ["--bisect-cmd", "exit 1", "--bisect-timeout", "2147483", "--count", "1", "--type", "pdf"],
            out _,
            out var timeout,
            out _,
            out _,
            out _,
            out _));
        Assert.Equal(2147483, timeout);
    }

    [Fact]
    public async Task BisectCliWorkflow_RunAsync_PreservesOriginalRecordIdentityForPlantedBatesFailure()
    {
        string predicate = OperatingSystem.IsWindows()
            ? "python -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('TEST00000003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\""
            : "python3 -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('TEST00000003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\"";

        var (exit, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            BisectCliWorkflow.RunAsync([
                "--bisect-cmd", predicate,
                "--loadfile-only",
                "--type", "pdf",
                "--count", "4",
                "--seed", "42",
                "--bates-prefix", "TEST",
                "--folders", "1",
                "--bisect-max-steps", "32",
                "--bisect-timeout", "30"]));

        Assert.True(exit == 0, stderr + stdout);
        Assert.Empty(stderr);
        Assert.Contains("4 -> 1 record(s)", stdout, StringComparison.Ordinal);
        Assert.Contains("--record-indexes 3", stdout, StringComparison.Ordinal);

        string replayDir = Path.Combine(Directory.GetCurrentDirectory(), $"zipper-bisect-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(replayDir);
        try
        {
            Assert.Equal(0, await Program.Main([
                "--loadfile-only",
                "--type", "pdf",
                "--count", "4",
                "--seed", "42",
                "--bates-prefix", "TEST",
                "--folders", "1",
                "--record-indexes", "3",
                "--output-path", replayDir]));
            string dat = Assert.Single(Directory.GetFiles(replayDir, "*.dat", SearchOption.AllDirectories));
            string text = await File.ReadAllTextAsync(dat);
            Assert.Contains("TEST00000003", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST00000001", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST00000002", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST00000004", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(replayDir, recursive: true);
        }
    }

    [Fact]
    public async Task BisectCliWorkflow_RunAsync_StandardModePreservesOriginalRecordIdentity()
    {
        string predicate = OperatingSystem.IsWindows()
            ? "python -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('TEST00000003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\""
            : "python3 -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('TEST00000003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\"";

        var (exit, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            BisectCliWorkflow.RunAsync([
                "--bisect-cmd", predicate,
                "--type", "pdf",
                "--count", "4",
                "--seed", "42",
                "--bates-prefix", "TEST",
                "--folders", "1",
                "--bisect-max-steps", "32",
                "--bisect-timeout", "30"]));

        Assert.True(exit == 0, stderr + stdout);
        Assert.Empty(stderr);
        Assert.Contains("4 -> 1 record(s)", stdout, StringComparison.Ordinal);
        Assert.Contains("--record-indexes 3", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BisectCliWorkflow_RunAsync_StartsFromExistingRecordIndexes()
    {
        string predicate = OperatingSystem.IsWindows()
            ? "python -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('TEST00000003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\""
            : "python3 -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('TEST00000003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\"";

        var (exit, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            BisectCliWorkflow.RunAsync([
                "--bisect-cmd", predicate,
                "--loadfile-only",
                "--type", "pdf",
                "--count", "4",
                "--record-indexes", "3,4",
                "--seed", "42",
                "--bates-prefix", "TEST",
                "--folders", "1",
                "--bisect-max-steps", "16",
                "--bisect-timeout", "30"]));

        Assert.True(exit == 0, stderr + stdout);
        Assert.Contains("2 -> 1 record(s)", stdout, StringComparison.Ordinal);
        Assert.Contains("--record-indexes 3", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("--record-indexes 1", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgramMain_StandardSparseHighIndex_CompletesWithoutOrderingWindowStall()
    {
        string replayDir = Path.Combine(Directory.GetCurrentDirectory(), $"zipper-sparse-high-{Guid.NewGuid():N}");
        Directory.CreateDirectory(replayDir);
        try
        {
            Assert.Equal(0, await Program.Main([
                "--type", "pdf",
                "--count", "80",
                "--record-indexes", "80",
                "--seed", "42",
                "--bates-prefix", "TEST",
                "--folders", "1",
                "--output-path", replayDir]));
            string dat = Assert.Single(Directory.GetFiles(replayDir, "*.dat", SearchOption.AllDirectories));
            string text = await File.ReadAllTextAsync(dat);
            Assert.Contains("TEST00000080", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST00000001", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(replayDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProgramMain_LoadfileOnlyOpt_RecordIndexesKeepsOriginalBates()
    {
        string replayDir = Path.Combine(Directory.GetCurrentDirectory(), $"zipper-opt-indexes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(replayDir);
        try
        {
            Assert.Equal(0, await Program.Main([
                "--loadfile-only",
                "--loadfile-format", "opt",
                "--type", "pdf",
                "--count", "4",
                "--seed", "42",
                "--bates-prefix", "TEST",
                "--folders", "1",
                "--record-indexes", "3",
                "--output-path", replayDir]));
            string opt = Assert.Single(Directory.GetFiles(replayDir, "*.opt", SearchOption.AllDirectories));
            string text = await File.ReadAllTextAsync(opt);
            Assert.Contains("TEST00000003", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST00000001", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST00000002", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TEST00000004", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(replayDir, recursive: true);
        }
    }

    [Fact]
    public async Task BisectCliWorkflow_RunAsync_SourceCsvKeepsOriginalBatesOnReplaySubset()
    {
        string csvDir = Path.Combine(Directory.GetCurrentDirectory(), $"zipper-bisect-csv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(csvDir);
        string csvPath = Path.Combine(csvDir, "rows.csv");
        await File.WriteAllTextAsync(csvPath, "FilePath,FileType,Bates Number\na.pdf,pdf,SRC0001\nb.pdf,pdf,SRC0002\nc.pdf,pdf,SRC0003\nd.pdf,pdf,SRC0004\n");
        string predicate = OperatingSystem.IsWindows()
            ? "python -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('SRC0003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\""
            : "python3 -c \"import os,pathlib,sys; root=os.environ['ZIPPER_BISECT_PATH']; sys.exit(1 if any('SRC0003' in p.read_text(errors='ignore') for p in pathlib.Path(root).rglob('*') if p.is_file()) else 0)\"";

        try
        {
            var (exit, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
                BisectCliWorkflow.RunAsync([
                    "--bisect-cmd", predicate,
                    "--loadfile-only",
                    "--input-csv", csvPath,
                    "--bates-prefix", "SRC",
                    "--bisect-max-steps", "32",
                    "--bisect-timeout", "30"]));

            Assert.True(exit == 0, stderr + stdout);
            Assert.Empty(stderr);
            Assert.Contains("4 -> 1 record(s)", stdout, StringComparison.Ordinal);
            Assert.Contains("--record-indexes 3", stdout, StringComparison.Ordinal);

            string replayDir = Path.Combine(Directory.GetCurrentDirectory(), $"zipper-bisect-csv-replay-{Guid.NewGuid():N}");
            Directory.CreateDirectory(replayDir);
            try
            {
                Assert.Equal(0, await Program.Main([
                    "--loadfile-only",
                    "--input-csv", csvPath,
                    "--bates-prefix", "SRC",
                    "--record-indexes", "3",
                    "--output-path", replayDir]));
                string dat = Assert.Single(Directory.GetFiles(replayDir, "*.dat", SearchOption.AllDirectories));
                string text = await File.ReadAllTextAsync(dat);
                Assert.Contains("SRC0003", text, StringComparison.Ordinal);
                Assert.DoesNotContain("SRC0001", text, StringComparison.Ordinal);
                Assert.DoesNotContain("SRC0002", text, StringComparison.Ordinal);
                Assert.DoesNotContain("SRC0004", text, StringComparison.Ordinal);
            }
            finally
            {
                Directory.Delete(replayDir, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(csvDir, recursive: true);
        }
    }

    [Fact]
    public async Task BisectCliWorkflow_RunAsync_DistinguishesGenerationFailureFromTargetExitZero()
    {
        var (passExit, _, passErr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            BisectCliWorkflow.RunAsync(["--bisect-cmd", OperatingSystem.IsWindows() ? "exit /b 0" : "exit 0", "--count", "2", "--type", "pdf", "--loadfile-only"]));
        Assert.Equal(1, passExit);
        Assert.Contains("target command exited 0", passErr, StringComparison.Ordinal);

        var (genExit, _, genErr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            BisectCliWorkflow.RunAsync(["--bisect-cmd", OperatingSystem.IsWindows() ? "exit /b 1" : "exit 1", "--count", "2", "--type", "pdf", "--loadfile-only", "--hash-mode", "actual"]));
        Assert.Equal(1, genExit);
        Assert.Contains("generation", genErr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("target command exited 0", genErr, StringComparison.Ordinal);
    }
}
