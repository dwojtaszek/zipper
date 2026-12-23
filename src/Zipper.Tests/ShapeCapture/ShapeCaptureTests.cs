using System.Text;
using Xunit;
using Zipper.ShapeCapture;

namespace Zipper.Tests;

public class ShapeCaptureTests : TempDirectoryTestBase
{
    [Fact]
    public void CaptureFile_DatDelivery_WritesColumnsEncodingsDelimitersCountsAndNoValues()
    {
        var path = Path.Combine(this.TempDir, "sample.dat");
        File.WriteAllText(
            path,
            ShapeCaseSet.DatRow("CONTROL NUMBER", "FILE PATH") + "\r\n"
            + ShapeCaseSet.DatRow("DOC00000001", ShapeCaseSet.SecretPath) + "\r\n",
            Encoding.UTF8);

        var shape = DeliveryShapeReader.CaptureFile(path, "2.0.0-test");

        Assert.Equal(1, shape.SchemaVersion);
        Assert.Equal("delivery-shape", shape.Kind);
        Assert.Equal("2.0.0-test", shape.ZipperVersion);
        Assert.Equal("dat", shape.SourceFormat);
        Assert.Equal("UTF-8", shape.Encoding);
        Assert.Equal(0x14, shape.Delimiters.ColumnAscii);
        Assert.Equal(0xFE, shape.Delimiters.QuoteAscii);
        Assert.Equal(1, shape.RecordCount);
        Assert.Contains(shape.Columns, column => column.Name == "CONTROL NUMBER");
        Assert.Contains(shape.Columns, column => column.Role == ColumnRole.Identity);
        var json = Encoding.UTF8.GetString(ShapeCaptureJson.Serialize(shape));
        AssertNoSecretLeak(json, approvedHeaders: ["CONTROL NUMBER", "FILE PATH"]);
    }

    [Fact]
    public void CaptureFile_NeverWritesSourceValuesOfFourOrMoreCharacters()
    {
        foreach (var fixture in ShapeCaseSet.All())
        {
            var path = Path.Combine(this.TempDir, fixture.FileName);
            File.WriteAllBytes(path, fixture.Bytes);
            var shape = DeliveryShapeReader.CaptureFile(path, "2.0.0-test");
            var json = Encoding.UTF8.GetString(ShapeCaptureJson.Serialize(shape));
            var approved = fixture.HeaderApproved
                ? shape.Columns.Select(column => column.Name).ToArray()
                : [];
            AssertNoSecretLeak(json, approved, fixture.Key);
        }
    }

    [Fact]
    public void FileGenerationRequest_HasNoShapeCaptureFields()
    {
        var names = typeof(FileGenerationRequest).GetProperties()
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("Shape", names);
        Assert.DoesNotContain("CaptureShape", names);
        Assert.DoesNotContain("ShapeFile", names);
    }

    [Fact]
    public void ShapeFile_RoundTrip_PreservesReviewedFlag()
    {
        var original = new ShapeFile
        {
            ZipperVersion = "2.0.0",
            SourceFormat = "csv",
            Encoding = "UTF-8",
            LineEnding = "crlf",
            Delimiters = new ShapeDelimiters { ColumnAscii = 44, QuoteAscii = 34 },
            Columns = [new ShapeColumn { Name = "CONTROL NUMBER", Shapes = [] }],
            ErrorClasses = [],
            Reviewed = true,
        };

        var parsed = ShapeCaptureJson.Parse(ShapeCaptureJson.Serialize(original));
        Assert.True(parsed.Reviewed);
        Assert.Equal("csv", parsed.SourceFormat);
    }

    internal static void AssertNoSecretLeak(string haystack, IEnumerable<string>? approvedHeaders = null, string? caseKey = null)
    {
        var approved = new HashSet<string>(approvedHeaders ?? [], StringComparer.Ordinal);
        foreach (var secret in ShapeCaseSet.SecretValues())
        {
            if (secret.Length < 4)
            {
                continue;
            }

            if (approved.Contains(secret))
            {
                continue;
            }

            Assert.DoesNotContain(secret, haystack, StringComparison.Ordinal);
        }

        _ = caseKey;
    }
}
