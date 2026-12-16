using System.Text;
using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;

namespace Zipper.Tests;

public class DatSerializerTests
{
    [Fact]
    public void FormatMetadata_ReportsDat()
    {
        var serializer = new DatSerializer();
        Assert.Equal("DAT", serializer.FormatName);
        Assert.Equal(".dat", serializer.FileExtension);
    }

    [Fact]
    public void RenderHeader_ProducesDelimitedHeader()
    {
        var serializer = new DatSerializer();
        var columns = new List<string> { "DOCID", "FILEPATH", "CUSTODIAN" };

        var content = serializer.RenderHeader(columns);

        Assert.Equal("þDOCIDþ\x14þFILEPATHþ\x14þCUSTODIANþ", content);
    }

    [Fact]
    public void RenderRecord_ProducesDelimitedRow()
    {
        var serializer = new DatSerializer();
        var columns = new List<string> { "DOCID", "FILEPATH" };
        var record = new LoadFileRecord
        {
            Columns = columns,
            Values = new[] { "DOC001", "folder/file.pdf" },
        };

        var content = serializer.RenderRecord(record);

        Assert.Equal("þDOC001þ\x14þfolder/file.pdfþ", content);
    }

    [Fact]
    public void RenderRecord_EscapesQuoteDelimiter()
    {
        var serializer = new DatSerializer();
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B" },
            Values = new[] { "\xfelead", "mid\xfetail" },
        };

        var content = serializer.RenderRecord(record);

        Assert.Equal("þ\xfe\xfeleadþ\x14þmid\xfe\xfetailþ", content);
    }

    [Fact]
    public void RenderRecord_ReplacesNewlines()
    {
        var serializer = new DatSerializer(columnDelimiter: '\x14', quoteDelimiter: '\xfe', newlineDelimiter: "<NL>");
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B", "C", "D" },
            Values = new[] { "a\r\nb", "c\rd", "e\r", "\nf" },
        };

        var content = serializer.RenderRecord(record);

        Assert.Equal("þa<NL>bþ\x14þc<NL>dþ\x14þe<NL>þ\x14þ<NL>fþ", content);
    }

    [Fact]
    public void NoQuoteMode_OmitsQuoteDelimiters()
    {
        var serializer = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '\0', newlineDelimiter: "~");
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B" },
            Values = new[] { "x", "y\r\nz" },
        };

        Assert.Equal("x|y~z", serializer.RenderRecord(record));
    }

    [Fact]
    public void QuoteOnlyAndNoEscapeModes_PreserveNewlines()
    {
        var quoteOnly = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '"', newlineDelimiter: string.Empty);
        var noEscape = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '\0', newlineDelimiter: string.Empty);
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B" },
            Values = new[] { "\"x\"", "y\r\nz" },
        };

        Assert.Equal("\"\"\"x\"\"\"|\"y\r\nz\"", quoteOnly.RenderRecord(record));
        Assert.Equal("\"x\"|y\r\nz", noEscape.RenderRecord(record));
    }

    [Fact]
    public void RequestConstructor_UsesFallbacksAndConfiguredDelimiters()
    {
        var fallback = new DatSerializer(new FileGenerationRequest
        {
            Delimiters = new DelimiterConfig
            {
                ColumnDelimiter = string.Empty,
                QuoteDelimiter = string.Empty,
                NewlineDelimiter = string.Empty,
            },
        });
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B" },
            Values = new[] { "x", "y\nz" },
        };
        Assert.Equal("x\x14y\nz", fallback.RenderRecord(record));

        byte[] utf8 = new byte[16];
        Assert.True(fallback.TryRenderRecordUtf8(record, utf8, out int written));
        Assert.Equal("x\x14y\nz", Encoding.UTF8.GetString(utf8, 0, written));

        var configured = new DatSerializer(new FileGenerationRequest
        {
            Delimiters = new DelimiterConfig
            {
                ColumnDelimiter = "|",
                QuoteDelimiter = "\"",
                NewlineDelimiter = "~",
            },
        });
        Assert.Equal("\"x\"|\"y~z\"", configured.RenderRecord(record));
        Assert.False(configured.TryRenderRecordUtf8(record, utf8, out int failedWritten));
        Assert.Equal(0, failedWritten);
    }

    [Fact]
    public void RenderHeader_EscapesSpecialCharacters()
    {
        var serializer = new DatSerializer();
        var columns = new List<string> { "has\xfeþ", "has\nline" };

        var content = serializer.RenderHeader(columns);

        Assert.Equal("þhas\xfe\xfe\xfe\xfeþ\x14þhas\xaelineþ", content);
    }

    [Fact]
    public void RenderHeader_DoesNotEscapePlainColumns()
    {
        var serializer = new DatSerializer();
        var columns = new List<string> { "DOCID", "FILEPATH" };

        var content = serializer.RenderHeader(columns);

        Assert.Equal("þDOCIDþ\x14þFILEPATHþ", content);
    }

    [Fact]
    public void RenderRecord_ShortValues_RendersTrailingEmptyFields()
    {
        var serializer = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '\0');
        var record = new LoadFileRecord
        {
            Columns = new List<string> { "A", "B", "C" },
            Values = new[] { "x", "y" },
        };

        var content = serializer.RenderRecord(record);

        Assert.Equal("x|y|", content);
    }

    [Fact]
    public void TryRenderRecordUtf8_FastPathAndExactBufferFit_MatchesUtf8Bytes()
    {
        var serializers = new[]
        {
            new DatSerializer('\x14', '\xfe', "\xae"),
            new DatSerializer('\x7f', '\x7f', "\xae"),
            new DatSerializer('|', '\x80', "\xae"),
            new DatSerializer('|', '"', string.Empty),
            new DatSerializer('|', '\0', "\xae"),
        };
        var records = new[]
        {
            new LoadFileRecord
            {
                Columns = new List<string> { "A", "B", "C" },
                Values = new[] { "DOC1", string.Empty },
            },
            new LoadFileRecord
            {
                Columns = new List<string> { "A", "B" },
                Values = new List<string> { "v1", null! },
            },
            new LoadFileRecord
            {
                Columns = new List<string> { "A" },
                Values = new[] { "DOC1" },
            },
        };

        foreach (var serializer in serializers)
        {
            foreach (var record in records)
            {
                byte[] expected = Encoding.UTF8.GetBytes(serializer.RenderRecord(record));
                byte[] exact = new byte[expected.Length];
                Assert.True(serializer.TryRenderRecordUtf8(record, exact, out int written));
                Assert.Equal(expected.Length, written);
                Assert.Equal(expected, exact);

                if (expected.Length > 0)
                {
                    byte[] tooShort = new byte[expected.Length - 1];
                    Assert.False(serializer.TryRenderRecordUtf8(record, tooShort, out int shortWritten));
                    Assert.Equal(0, shortWritten);
                }
            }
        }
    }

    [Fact]
    public void TryRenderRecordUtf8_RejectsUnsupportedDelimitersAndSpecialValues()
    {
        byte[] buffer = new byte[64];
        var plain = new LoadFileRecord
        {
            Columns = new List<string> { "A" },
            Values = new[] { "abc" },
        };

        var nonAsciiCol = new DatSerializer(columnDelimiter: '\x80', quoteDelimiter: '"');
        Assert.False(nonAsciiCol.TryRenderRecordUtf8(plain, buffer, out int w1));
        Assert.Equal(0, w1);

        var threeByteQuote = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '\u20AC');
        Assert.False(threeByteQuote.TryRenderRecordUtf8(plain, buffer, out int w2));
        Assert.Equal(0, w2);

        var asciiQuote = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '"');
        var withQuoteAtStart = new LoadFileRecord
        {
            Columns = new List<string> { "A" },
            Values = new[] { "\"abc" },
        };
        Assert.False(asciiQuote.TryRenderRecordUtf8(withQuoteAtStart, buffer, out int w3));
        Assert.Equal(0, w3);

        var nonAsciiValue = new LoadFileRecord
        {
            Columns = new List<string> { "A" },
            Values = new[] { "café" },
        };
        Assert.False(asciiQuote.TryRenderRecordUtf8(nonAsciiValue, buffer, out int w4));
        Assert.Equal(0, w4);

        var leadingNewline = new LoadFileRecord
        {
            Columns = new List<string> { "A" },
            Values = new[] { "\rabc" },
        };
        Assert.False(asciiQuote.TryRenderRecordUtf8(leadingNewline, buffer, out int w5));
        Assert.Equal(0, w5);

        var noQuoteLeadingNewline = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '\0', newlineDelimiter: "~");
        Assert.False(noQuoteLeadingNewline.TryRenderRecordUtf8(leadingNewline, buffer, out int w6));
        Assert.Equal(0, w6);

        var noNewlineReplacement = new DatSerializer(columnDelimiter: '|', quoteDelimiter: '"', newlineDelimiter: string.Empty);
        Assert.True(noNewlineReplacement.TryRenderRecordUtf8(leadingNewline, buffer, out int w7));
        Assert.Equal("\"\rabc\"", Encoding.UTF8.GetString(buffer, 0, w7));
    }

    [Fact]
    public void TryRenderRecordTo_MatchesRenderRecordAndRejectsEveryShortBufferLength()
    {
        var cases = new (DatSerializer Serializer, LoadFileRecord Record)[]
        {
            (
                new DatSerializer('\x14', '\xfe', "<NL>"),
                new LoadFileRecord
                {
                    Columns = new List<string> { "A", "B", "C", "D", "E" },
                    Values = new[] { "plain", "\xfelead\xfetail", "a\r\nb\rc\r", "d\ne" },
                }),
            (
                new DatSerializer('|', '\0', "~"),
                new LoadFileRecord
                {
                    Columns = new List<string> { "A", "B", "C" },
                    Values = new[] { string.Empty, "a\r\nb", "c\nd" },
                }),
            (
                new DatSerializer('|', '"', string.Empty),
                new LoadFileRecord
                {
                    Columns = new List<string> { "A", "B" },
                    Values = new[] { "x\"y", "z\r\nw" },
                }),
            (
                new DatSerializer('|', '\0', string.Empty),
                new LoadFileRecord
                {
                    Columns = new List<string> { "A", "B" },
                    Values = new[] { "p", "q\nr" },
                }),
            (
                new DatSerializer('|', '"', "<NL>"),
                new LoadFileRecord
                {
                    Columns = new List<string> { "A" },
                    Values = new[] { "\"" },
                }),
            (
                new DatSerializer('|', '\0', "<NL>"),
                new LoadFileRecord
                {
                    Columns = new List<string> { "A" },
                    Values = new[] { "a\r\n" },
                }),
            (
                new DatSerializer('|', '\0', "<NL>"),
                new LoadFileRecord
                {
                    Columns = new List<string> { "A" },
                    Values = new[] { "a\n" },
                }),
        };

        foreach (var (serializer, record) in cases)
        {
            string expected = serializer.RenderRecord(record);
            char[] exact = new char[expected.Length];
            Assert.True(serializer.TryRenderRecordTo(record, exact, out int written));
            Assert.Equal(expected.Length, written);
            Assert.Equal(expected, new string(exact, 0, written));

            for (int len = 0; len < expected.Length; len++)
            {
                char[] shortBuf = new char[len];
                Assert.False(serializer.TryRenderRecordTo(record, shortBuf, out int shortWritten));
                Assert.Equal(0, shortWritten);
            }
        }
    }
}
