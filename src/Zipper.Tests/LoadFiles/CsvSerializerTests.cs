using Xunit;

using Zipper.LoadFiles;

namespace Zipper.Tests;

public class CsvSerializerTests
{
    [Theory]
    [InlineData("RenderRecord_PlainField_Unchanged", "Alice", "Alice")]
    [InlineData("RenderRecord_FieldWithComma_Quoted", "Smith, John", "\"Smith, John\"")]
    [InlineData("RenderRecord_FieldWithQuote_DoubledAndQuoted", "She said \"hi\"", "\"She said \"\"hi\"\"\"")]
    [InlineData("RenderRecord_FieldWithEmbeddedNewline_Quoted", "line1\nline2", "\"line1\nline2\"")]
    [InlineData("RenderRecord_FieldWithCarriageReturn_Quoted", "a\rb", "\"a\rb\"")]
    [InlineData("RenderRecord_MixedDelimitersAndQuotes_AllEscaped", "Smith, \"John\"\nNew", "\"Smith, \"\"John\"\"\nNew\"")]
    [InlineData("RenderRecord_EmptyField_EmitsNothing", "", "")]
    [InlineData("RenderRecord_LeadingComma_Quoted", ",leading", "\",leading\"")]
    [InlineData("RenderRecord_LeadingQuote_Quoted", "\"leading", "\"\"\"leading\"")]
    [InlineData("RenderRecord_LeadingLf_Quoted", "\nleading", "\"\nleading\"")]
    [InlineData("RenderRecord_LeadingCr_Quoted", "\rleading", "\"\rleading\"")]
    public void RenderRecord_EscapingRules(string scenario, string input, string expected)
    {
        var serializer = new CsvSerializer();
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "Name" },
            Values = new[] { input },
        };

        var content = serializer.RenderRecord(record);

        Assert.True(string.Equals(expected, content, StringComparison.Ordinal), $"{scenario}: expected <{expected}> but got <{content}>.");
    }

    [Fact]
    public void RenderRecord_ValueMissingForColumn_EmitsEmpty()
    {
        var serializer = new CsvSerializer();
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B" },
            Values = new[] { "1" },
        };

        var content = serializer.RenderRecord(record);

        Assert.Equal("1,", content);
    }

    [Theory]
    [InlineData("PlainHeaders_Unchanged", new[] { "DOCID", "FILEPATH", "CUSTODIAN" }, "DOCID,FILEPATH,CUSTODIAN")]
    [InlineData("HeaderWithComma_Quoted", new[] { "A,B", "C" }, "\"A,B\",C")]
    [InlineData("HeaderWithQuote_DoubledAndQuoted", new[] { "Col \"1\"", "B" }, "\"Col \"\"1\"\"\",B")]
    [InlineData("HeaderWithNewline_Quoted", new[] { "Line1\nLine2", "B" }, "\"Line1\nLine2\",B")]
    [InlineData("HeaderWithLeadingComma_Quoted", new[] { ",Leading", "B" }, "\",Leading\",B")]
    [InlineData("HeaderWithLeadingQuote_Quoted", new[] { "\"Leading", "B" }, "\"\"\"Leading\",B")]
    [InlineData("HeaderWithLeadingLf_Quoted", new[] { "\nLeading", "B" }, "\"\nLeading\",B")]
    [InlineData("HeaderWithLeadingCr_Quoted", new[] { "\rLeading", "B" }, "\"\rLeading\",B")]
    public void RenderHeader_EscapingRules(string scenario, string[] columns, string expected)
    {
        var serializer = new CsvSerializer();

        var content = serializer.RenderHeader(columns);

        Assert.True(string.Equals(expected, content, StringComparison.Ordinal), $"{scenario}: expected <{expected}> but got <{content}>.");
    }

    [Fact]
    public void FileExtension_ReturnsCsv()
    {
        var serializer = new CsvSerializer();

        Assert.Equal(".csv", serializer.FileExtension);
    }

    [Fact]
    public void FormatName_ReturnsCsv()
    {
        var serializer = new CsvSerializer();

        Assert.Equal("CSV", serializer.FormatName);
    }

    [Theory]
    [InlineData(",leading", ";leading")]
    [InlineData("mid,comma", "mid;comma")]
    [InlineData("plain", "plain")]
    public void TryRenderCommaSeparatedAsciiUtf8_ReplaceCommas_ReplacesAtIndexZeroAndMiddle(string input, string expected)
    {
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B" },
            Values = new[] { input, "ok" },
        };
        Span<byte> buffer = stackalloc byte[64];

        bool ok = CsvSerializer.TryRenderCommaSeparatedAsciiUtf8(record, buffer, replaceCommasWithSemicolons: true, out int bytesWritten);

        Assert.True(ok);
        Assert.Equal($"{expected},ok", System.Text.Encoding.UTF8.GetString(buffer[..bytesWritten]));
    }

    [Theory]
    [InlineData(",leading")]
    [InlineData("\"leading")]
    [InlineData("\nleading")]
    [InlineData("\rleading")]
    public void TryRenderCommaSeparatedAsciiUtf8_CsvMode_RejectsSpecialCharAtIndexZero(string input)
    {
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A" },
            Values = new[] { input },
        };
        Span<byte> buffer = stackalloc byte[64];

        bool ok = CsvSerializer.TryRenderCommaSeparatedAsciiUtf8(record, buffer, replaceCommasWithSemicolons: false, out int bytesWritten);

        Assert.False(ok);
        Assert.Equal(0, bytesWritten);
    }

    [Fact]
    public void TryRenderRecordUtf8_BoundaryLengthsNonArrayAndNonAscii_HandledExactly()
    {
        var serializer = new CsvSerializer();
        var listValuesRecord = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B", "C", "D" },
            Values = new List<string> { "ab", string.Empty, "cd" },
        };

        // Exact fit: "ab,,cd," => 7 bytes
        Span<byte> exact = stackalloc byte[7];
        Assert.True(serializer.TryRenderRecordUtf8(listValuesRecord, exact, out int written));
        Assert.Equal(7, written);
        Assert.Equal("ab,,cd,", System.Text.Encoding.UTF8.GetString(exact));

        // 1 byte too short for final trailing comma (pos == len at comma check)
        Span<byte> shortForComma = stackalloc byte[6];
        Assert.False(serializer.TryRenderRecordUtf8(listValuesRecord, shortForComma, out int writtenComma));
        Assert.Equal(0, writtenComma);

        // 1 byte too short for field "cd" (pos + field.Length > len)
        Span<byte> shortForField = stackalloc byte[5];
        Assert.False(serializer.TryRenderRecordUtf8(listValuesRecord, shortForField, out int writtenField));
        Assert.Equal(0, writtenField);

        // Comma in CSV mode must be rejected (verifies TryRenderRecordUtf8 passes replaceCommasWithSemicolons: false)
        var commaRecord = new LoadFileRecord { Columns = new List<string> { "A" }, Values = new[] { "a,b" } };
        Span<byte> buf = stackalloc byte[16];
        Assert.False(serializer.TryRenderRecordUtf8(commaRecord, buf, out int writtenSpec));
        Assert.Equal(0, writtenSpec);

        // Non-ASCII character must be rejected
        var unicodeRecord = new LoadFileRecord { Columns = new List<string> { "A" }, Values = new[] { "caf\u00e9" } };
        Assert.False(serializer.TryRenderRecordUtf8(unicodeRecord, buf, out int writtenUni));
        Assert.Equal(0, writtenUni);

        // Exact field fill: pos + field.Length == len must succeed (kills >= len)
        var exactFieldRecord = new LoadFileRecord { Columns = new List<string> { "A" }, Values = new[] { "ab" } };
        Span<byte> exactField = stackalloc byte[2];
        Assert.True(serializer.TryRenderRecordUtf8(exactFieldRecord, exactField, out int writtenExactField));
        Assert.Equal(2, writtenExactField);
        Assert.Equal("ab", System.Text.Encoding.UTF8.GetString(exactField));
    }

    [Fact]
    public void RenderHeader_EmptyColumnName_PreservesEmptySlot()
    {
        var serializer = new CsvSerializer();
        Assert.Equal(",B", serializer.RenderHeader(new[] { string.Empty, "B" }));
    }
}
