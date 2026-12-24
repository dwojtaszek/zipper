using System.Text;
using Xunit;
using Zipper.ShapeCapture;

namespace Zipper.Tests;

/// <summary>
/// REQ-288 reproduction target: same error class in 15 of 20 known failing cases
/// (honest floor 10 of 20). Faults that depend on exact text may not reproduce.
/// </summary>
public class ShapeReproductionTests : TempDirectoryTestBase
{
    internal const int Target = 15;
    internal const int Floor = 10;

    [Fact]
    public async Task Regeneration_ReproducesStructuralErrorClasses_AtLeastFloorOfTwenty()
    {
        var hits = new List<string>();
        var misses = new List<string>();

        foreach (var fixture in ShapeCaseSet.All())
        {
            var source = Path.Combine(this.TempDir, fixture.FileName);
            File.WriteAllBytes(source, fixture.Bytes);
            var original = DeliveryShapeReader.CaptureFile(source, "2.0.0-test");
            Assert.Contains(original.ErrorClasses, item => item.Class == fixture.ErrorClass);

            var approved = fixture.HeaderApproved
                ? original.Columns.Select(column => column.Name).ToArray()
                : [];
            ShapeCaptureTests.AssertNoSecretLeak(
                Encoding.UTF8.GetString(ShapeCaptureJson.Serialize(original)),
                approved,
                fixture.Key);

            var dest = Path.Combine(this.TempDir, fixture.Key + "-out");
            var written = await ShapeRegenerator.WriteAsync(original, seed: 42, dest, null, CancellationToken.None);
            var regeneratedText = File.ReadAllText(written, DetectReadEncoding(written));
            ShapeCaptureTests.AssertNoSecretLeak(regeneratedText, approved, fixture.Key);

            var replayed = DeliveryShapeReader.CaptureFile(written, "2.0.0-test");
            if (replayed.ErrorClasses.Any(item => item.Class == fixture.ErrorClass))
            {
                hits.Add(fixture.Key);
            }
            else
            {
                misses.Add($"{fixture.Key} (wanted {fixture.ErrorClass}; got {string.Join(",", replayed.ErrorClasses.Select(item => item.Class))})");
            }
        }

        Console.WriteLine(
            $"Shape reproduction: {hits.Count} of 20 (target {Target}, floor {Floor}). Hits: {string.Join(", ", hits)}. Misses: {string.Join("; ", misses)}");
        Assert.True(
            hits.Count >= Floor,
            $"Reproduction floor is {Floor} of 20; reproduced {hits.Count}. Misses: {string.Join("; ", misses)}");
    }

    [Fact]
    public async Task SyntheticCell_IsPureFunctionOfSeedRecordAndColumn()
    {
        var column = new ShapeColumn
        {
            Name = "CONTROL NUMBER",
            Role = ColumnRole.Identity,
            LengthMin = 11,
            LengthMax = 11,
            Shapes = [new ShapePattern { Pattern = "A{3}0{8}", Count = 1 }],
        };

        var first = SyntheticCell.Create(42, 9, 0, column, forceEmpty: false);
        var second = SyntheticCell.Create(42, 9, 0, column, forceEmpty: false);
        var otherRecord = SyntheticCell.Create(42, 10, 0, column, forceEmpty: false);
        Assert.Equal(first, second);
        Assert.NotEqual(first, otherRecord);
        await Task.CompletedTask;
    }

    private static Encoding DetectReadEncoding(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode;
        }

        return Encoding.UTF8;
    }
}
