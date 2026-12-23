using System.Text;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.ShapeCapture;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ShapeCaptureModuleTests : WorkingDirectoryTestBase
{
    [Fact]
    public void TryApply_CaptureFlags_ParsesRawValues()
    {
        var modules = Parse("--capture-shape", "failing.dat", "--shape-output", "out.shape.json");
        Assert.Equal("failing.dat", modules.ShapeCapture.RawCapturePath);
        Assert.Equal("out.shape.json", modules.ShapeCapture.RawShapeOutput);
        Assert.True(modules.ShapeCapture.IsRequested);
    }

    [Theory]
    [InlineData("--capture-shape")]
    [InlineData("--shape-output")]
    [InlineData("--regenerate-from-shape")]
    public void Parse_MissingValueForShapeFlags_ReturnsFalse(string flag)
    {
        Assert.False(CliModules.Create().Parse([flag]));
    }

    [Fact]
    public async Task RunAsync_Capture_WritesShapeFileAndPrintsShapeReviewReminder()
    {
        var delivery = Path.Combine(this.TempDir, "failing.dat");
        File.WriteAllText(
            delivery,
            ShapeCaseSet.DatRow("CONTROL NUMBER", "FILE PATH") + "\r\n"
            + ShapeCaseSet.DatRow("DOC00000001", ShapeCaseSet.SecretPath) + "\r\n",
            Encoding.UTF8);
        var shapePath = Path.Combine(this.TempDir, "failing.shape.json");

        var (exit, stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => ShapeCaptureCliWorkflow.RunAsync(
                Parse("--capture-shape", delivery, "--shape-output", shapePath),
                CancellationToken.None));

        Assert.Equal(0, exit);
        Assert.True(File.Exists(shapePath));
        Assert.Contains(ShapeCaptureCliWorkflow.ShapeReviewReminder, stdout, StringComparison.Ordinal);
        ShapeCaptureTests.AssertNoSecretLeak(File.ReadAllText(shapePath), ["CONTROL NUMBER", "FILE PATH"]);
    }

    [Fact]
    public async Task RunAsync_CapturePathOutsideWorkingDirectory_Fails()
    {
        var outside = Path.Combine(Path.GetTempPath(), "zipper-shape-" + Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllText(outside, "CONTROL NUMBER,FILE PATH\n");
        try
        {
            var exit = await ShapeCaptureCliWorkflow.RunAsync(
                Parse("--capture-shape", outside),
                CancellationToken.None);
            Assert.Equal(1, exit);
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task RunAsync_CaptureCombinedWithGenerationFlag_Fails()
    {
        var delivery = Path.Combine(this.TempDir, "x.dat");
        File.WriteAllText(delivery, "CONTROL NUMBER,FILE PATH\r\nDOC00000001,a.pdf\r\n");
        Assert.Equal(1, await ShapeCaptureCliWorkflow.RunAsync(
            Parse("--capture-shape", delivery, "--loadfile-only"),
            CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_CaptureAndRegenerateTogether_Fails()
    {
        Assert.Equal(1, await ShapeCaptureCliWorkflow.RunAsync(
            Parse("--capture-shape", "a.dat", "--regenerate-from-shape", "a.shape.json"),
            CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_ExistingShapeOutput_Fails()
    {
        var delivery = Path.Combine(this.TempDir, "x.dat");
        File.WriteAllText(delivery, ShapeCaseSet.DatRow("CONTROL NUMBER", "FILE PATH") + "\r\n" + ShapeCaseSet.DatRow("DOC00000001", "a.pdf") + "\r\n");
        var shapePath = Path.Combine(this.TempDir, "x.shape.json");
        File.WriteAllText(shapePath, "{}");
        Assert.Equal(1, await ShapeCaptureCliWorkflow.RunAsync(
            Parse("--capture-shape", delivery, "--shape-output", shapePath),
            CancellationToken.None));
    }

    [Fact]
    public async Task ProgramMain_WithoutShapeFlags_StillGenerates()
    {
        var output = Path.Combine(this.TempDir, "gen");
        var exit = await Program.Main(["--type", "pdf", "--count", "1", "--output-path", output, "--seed", "42"]);
        Assert.Equal(0, exit);
        Assert.NotEmpty(Directory.GetFiles(output, "*.zip"));
    }

    private static CliModuleSet Parse(params string[] args)
    {
        var modules = CliModules.Create();
        Assert.True(modules.Parse(args), "expected the arguments to parse");
        return modules;
    }
}
