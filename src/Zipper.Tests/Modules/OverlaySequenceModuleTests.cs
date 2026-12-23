using System.Text.Json;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.OverlaySequences;

namespace Zipper.Tests;

/// <summary>
/// Overlay Sequence CLI workflow — module parsing, the closed flag set, seed/output
/// validation, publication, and exit codes (REQ-289, ADR-0010).
/// </summary>
[Collection("ConsoleTests")]
public class OverlaySequenceModuleTests : WorkingDirectoryTestBase
{
    private static CliModuleSet Parse(params string[] args)
    {
        var modules = CliModules.Create();
        Assert.True(modules.Parse(args), "expected the arguments to parse");
        return modules;
    }

    private static async Task<int> RunAsync(params string[] args) =>
        await OverlaySequenceCliWorkflow.RunAsync(Parse(args), CancellationToken.None);

    private static async Task<(int ExitCode, string Stderr)> RunWithCapturedErrorAsync(params string[] args)
    {
        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => RunAsync(args));
        return (exitCode, stderr);
    }

    [Fact]
    public void TryApply_OverlaySequenceFlag_ParsesRequest()
    {
        var modules = Parse("--overlay-sequence", "--seed", "42", "--output-path", Path.Combine(TempDir, "seq"));

        Assert.True(modules.OverlaySequence.IsRequested);
        Assert.Equal(42, modules.Metadata.Seed);
        Assert.Contains("--overlay-sequence", modules.ConsumedFlags);
    }

    [Fact]
    public void TakesValue_OverlaySequence_IsParameterless()
    {
        Assert.False(new OverlaySequenceModule().TakesValue("--overlay-sequence"));
    }

    [Fact]
    public async Task RunAsync_MissingSeed_ReturnsError()
    {
        var (exitCode, stderr) = await RunWithCapturedErrorAsync(
            "--overlay-sequence", "--output-path", Path.Combine(TempDir, "no-seed"));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: --overlay-sequence requires --seed.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_NegativeSeed_ReturnsError()
    {
        var (exitCode, stderr) = await RunWithCapturedErrorAsync(
            "--overlay-sequence", "--seed", "-1", "--output-path", Path.Combine(TempDir, "neg-seed"));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: --seed must be a non-negative integer.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_MissingOutputPath_ReturnsError()
    {
        var (exitCode, stderr) = await RunWithCapturedErrorAsync("--overlay-sequence", "--seed", "42");

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: --output-path is required for --overlay-sequence.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_AnswerKeyRejected_ReturnsError()
    {
        var (exitCode, stderr) = await RunWithCapturedErrorAsync(
            "--overlay-sequence", "--seed", "42", "--answer-key", "--output-path", Path.Combine(TempDir, "ak"));

        Assert.Equal(1, exitCode);
        Assert.Contains("--answer-key", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_BatesPrefixRejected_ReturnsError()
    {
        var (exitCode, stderr) = await RunWithCapturedErrorAsync(
            "--overlay-sequence", "--seed", "42", "--bates-prefix", "ABC", "--output-path", Path.Combine(TempDir, "bates"));

        Assert.Equal(1, exitCode);
        Assert.Contains("--bates-prefix", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ExistingDirectory_ReturnsError()
    {
        var destination = Path.Combine(TempDir, "exists");
        Directory.CreateDirectory(destination);
        var (exitCode, stderr) = await RunWithCapturedErrorAsync(
            "--overlay-sequence", "--seed", "42", "--output-path", destination);

        Assert.Equal(1, exitCode);
        Assert.Contains("already exists", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SeededSequence_PublishesDatStepsAndEndStates()
    {
        var destination = Path.Combine(TempDir, "seq-out");
        var exitCode = await RunAsync("--overlay-sequence", "--seed", "42", "--output-path", destination);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(Path.Combine(destination, "00-first-load.dat")));
        Assert.True(File.Exists(Path.Combine(destination, "01-append.dat")));
        Assert.True(File.Exists(Path.Combine(destination, "02-overlay.dat")));
        Assert.True(File.Exists(Path.Combine(destination, "03-overlay-merge.dat")));
        Assert.True(File.Exists(Path.Combine(destination, "04-append-overlay.dat")));
        Assert.True(File.Exists(Path.Combine(destination, "05-shared-overlay-identifier.dat")));
        Assert.True(File.Exists(Path.Combine(destination, OverlaySequenceJson.FileName)));

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(destination, OverlaySequenceJson.FileName)));
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(42, json.RootElement.GetProperty("seed").GetInt32());
        Assert.Equal("relativity-rdc", json.RootElement.GetProperty("platform").GetString());
        Assert.Equal("Control Number", json.RootElement.GetProperty("overlayIdentifier").GetString());
        Assert.Equal("not-applicable", json.RootElement.GetProperty("answerKey").GetString());
        Assert.Equal(5, json.RootElement.GetProperty("steps").GetArrayLength());
        Assert.Equal(5, json.RootElement.GetProperty("errorProbes").GetArrayLength());
    }

    [Fact]
    public async Task RunAsync_SameSeed_IsByteIdentical()
    {
        var first = Path.Combine(TempDir, "seq-a");
        var second = Path.Combine(TempDir, "seq-b");
        Assert.Equal(0, await RunAsync("--overlay-sequence", "--seed", "42", "--output-path", first));
        Assert.Equal(0, await RunAsync("--overlay-sequence", "--seed", "42", "--output-path", second));

        var firstFiles = Directory.GetFiles(first).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        var secondFiles = Directory.GetFiles(second).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(firstFiles, secondFiles);
        foreach (var name in firstFiles)
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(first, name!)), File.ReadAllBytes(Path.Combine(second, name!)));
        }
    }

    [Fact]
    public async Task RunAsync_DifferentSeed_ChangesSyntheticValues()
    {
        var first = Path.Combine(TempDir, "seq-s1");
        var second = Path.Combine(TempDir, "seq-s2");
        Assert.Equal(0, await RunAsync("--overlay-sequence", "--seed", "1", "--output-path", first));
        Assert.Equal(0, await RunAsync("--overlay-sequence", "--seed", "2", "--output-path", second));
        Assert.NotEqual(
            File.ReadAllBytes(Path.Combine(first, "00-first-load.dat")),
            File.ReadAllBytes(Path.Combine(second, "00-first-load.dat")));
    }

    [Fact]
    public void OverlaySequence_IsNotAGenerationMode()
    {
        var modules = CliModules.Create();
        Assert.False(modules.OverlaySequence.IsRequested);
        var request = Zipper.Cli.Pipeline.Build(Parse("--type", "pdf", "--count", "1", "--output-path", Path.Combine(TempDir, "std")));
        Assert.NotNull(request);
        Assert.IsType<StandardMode>(Program.SelectMode(request));
    }
}
