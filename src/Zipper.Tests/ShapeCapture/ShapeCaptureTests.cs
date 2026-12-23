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
    public void ErrorClasses_Known_ListsEveryNamedClass()
    {
        Assert.Equal(20, ErrorClasses.Known.Length);
        Assert.Equal(ErrorClasses.Known.Distinct(StringComparer.Ordinal).Count(), ErrorClasses.Known.Length);
        foreach (var fixture in ShapeCaseSet.All())
        {
            Assert.Contains(fixture.ErrorClass, ErrorClasses.Known);
        }

        Assert.Contains(ErrorClasses.RaggedColumnCount, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.UnterminatedQuote, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.MixedLineEndings, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.DuplicateHeader, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.EmptyHeader, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.TruncatedRecord, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.EmbeddedNul, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.DuplicateIdentity, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.MissingRequiredColumn, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.FamilyOrphan, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.TrailingDelimiter, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.ExtraColumn, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.MissingHeader, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.EmptyRequiredIdentity, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.ControlInHeader, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.ZeroRecords, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.InconsistentQuoting, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.InvalidUtf8, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.OptColumnCount, ErrorClasses.Known);
        Assert.Contains(ErrorClasses.EncodingUtf16, ErrorClasses.Known);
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
