using System.Text;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.ShapeCapture;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ShapeRegenerationTests : WorkingDirectoryTestBase
{
    [Fact]
    public async Task Regenerate_SameSeedAndRecord_EmitsIdenticalCells()
    {
        var shape = CaptureSample();
        var firstDir = Path.Combine(this.TempDir, "regen-a");
        var secondDir = Path.Combine(this.TempDir, "regen-b");
        var first = await ShapeRegenerator.WriteAsync(shape, seed: 42, firstDir, recordIndexes: null, CancellationToken.None);
        var second = await ShapeRegenerator.WriteAsync(shape, seed: 42, secondDir, recordIndexes: null, CancellationToken.None);
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
    }

    [Fact]
    public async Task Regenerate_RecordIndexes_MatchFullRunCells()
    {
        var shape = CaptureSample(records: 5);
        var fullDir = Path.Combine(this.TempDir, "full");
        var replayDir = Path.Combine(this.TempDir, "replay");
        var full = await ShapeRegenerator.WriteAsync(shape, 7, fullDir, null, CancellationToken.None);
        var replay = await ShapeRegenerator.WriteAsync(shape, 7, replayDir, [2, 5], CancellationToken.None);

        var fullLines = File.ReadAllLines(full);
        var replayLines = File.ReadAllLines(replay);
        Assert.Equal(fullLines[0], replayLines[0]);
        Assert.Equal(fullLines[2], replayLines[1]);
        Assert.Equal(fullLines[5], replayLines[2]);
    }

    [Fact]
    public async Task Regenerate_ContainsNoSourceValues()
    {
        var source = Path.Combine(this.TempDir, "secret.dat");
        File.WriteAllText(
            source,
            ShapeCaseSet.DatRow("CONTROL NUMBER", "FILE PATH") + "\r\n"
            + ShapeCaseSet.DatRow("DOC00000001", ShapeCaseSet.SecretPath) + "\r\n",
            Encoding.UTF8);
        var shape = DeliveryShapeReader.CaptureFile(source, "2.0.0-test");
        var dest = Path.Combine(this.TempDir, "synthetic");
        var written = await ShapeRegenerator.WriteAsync(shape, 42, dest, null, CancellationToken.None);
        var text = File.ReadAllText(written);
        ShapeCaptureTests.AssertNoSecretLeak(text, approvedHeaders: ["CONTROL NUMBER", "FILE PATH"]);
    }

    [Fact]
    public async Task Workflow_RegenerateWithoutShapeReview_Fails()
    {
        var shapePath = WriteUnreviewedShape();
        var modules = Parse(
            "--regenerate-from-shape", shapePath,
            "--seed", "42",
            "--output-path", Path.Combine(this.TempDir, "out"));
        var (exit, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => ShapeCaptureCliWorkflow.RunAsync(modules, CancellationToken.None));
        Assert.Equal(1, exit);
        Assert.Contains("Shape Review", stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(this.TempDir, "out")));
    }

    [Fact]
    public async Task Workflow_RegenerateWithShapeReviewed_WritesSyntheticDelivery()
    {
        var shapePath = WriteUnreviewedShape();
        var dest = Path.Combine(this.TempDir, "out");
        var modules = Parse(
            "--regenerate-from-shape", shapePath,
            "--shape-reviewed",
            "--seed", "42",
            "--output-path", dest);
        var exit = await ShapeCaptureCliWorkflow.RunAsync(modules, CancellationToken.None);
        Assert.Equal(0, exit);
        Assert.True(File.Exists(Path.Combine(dest, "synthetic.dat")));
    }

    private ShapeFile CaptureSample(int records = 3)
    {
        var path = Path.Combine(this.TempDir, $"sample-{records}.dat");
        var builder = new StringBuilder();
        builder.Append(ShapeCaseSet.DatRow("CONTROL NUMBER", "FILE PATH")).Append("\r\n");
        for (int i = 1; i <= records; i++)
        {
            builder.Append(ShapeCaseSet.DatRow($"DOC{i:D8}", ShapeCaseSet.SecretPath)).Append("\r\n");
        }

        File.WriteAllText(path, builder.ToString(), Encoding.UTF8);
        return DeliveryShapeReader.CaptureFile(path, "2.0.0-test");
    }

    private string WriteUnreviewedShape()
    {
        var source = Path.Combine(this.TempDir, "src.dat");
        File.WriteAllText(
            source,
            ShapeCaseSet.DatRow("CONTROL NUMBER", "FILE PATH") + "\r\n"
            + ShapeCaseSet.DatRow("DOC00000001", "folder/doc.pdf") + "\r\n",
            Encoding.UTF8);
        var shape = DeliveryShapeReader.CaptureFile(source, "2.0.0-test");
        var path = Path.Combine(this.TempDir, "src.shape.json");
        File.WriteAllBytes(path, ShapeCaptureJson.Serialize(shape));
        return path;
    }

    private static CliModuleSet Parse(params string[] args)
    {
        var modules = CliModules.Create();
        Assert.True(modules.Parse(args), "expected the arguments to parse");
        return modules;
    }
}
