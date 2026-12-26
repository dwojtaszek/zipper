using Xunit;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class FileGenerationRequestTests
{
    [Fact]
    public void DelimiterConfig_GetColumnChar_ReturnsFirstChar()
    {
        var config = new DelimiterConfig { ColumnDelimiter = "|" };
        Assert.Equal('|', config.GetColumnChar());
    }

    [Fact]
    public void DelimiterConfig_GetQuoteChar_WithQuote_ReturnsFirstChar()
    {
        var config = new DelimiterConfig { QuoteDelimiter = "\"" };
        Assert.Equal('"', config.GetQuoteChar());
    }

    [Fact]
    public void DelimiterConfig_GetQuoteChar_EmptyQuote_ReturnsNullChar()
    {
        var config = new DelimiterConfig { QuoteDelimiter = string.Empty };
        Assert.Equal('\0', config.GetQuoteChar());
    }

    [Fact]
    public void DelimiterConfig_HasQuote_WithQuote_ReturnsTrue()
    {
        var config = new DelimiterConfig { QuoteDelimiter = "\"" };
        Assert.True(config.HasQuote);
    }

    [Fact]
    public void DelimiterConfig_HasQuote_EmptyQuote_ReturnsFalse()
    {
        var config = new DelimiterConfig { QuoteDelimiter = string.Empty };
        Assert.False(config.HasQuote);
    }

    [Fact]
    public void Clone_CreatesIndependentCopy()
    {
        var original = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 100, FileType = "pdf" },
            Metadata = new MetadataConfig { WithMetadata = true },
            Chaos = new ChaosConfig { ChaosAmount = "5%" },
        };
        var clone = original.Clone();

        Assert.Equal(100, clone.Output.FileCount);
        Assert.Equal("pdf", clone.Output.FileType);
        Assert.True(clone.Metadata.WithMetadata);
        Assert.Equal("5%", clone.Chaos.ChaosAmount);
    }

    [Fact]
    public void Clone_ModifyingClone_DoesNotAffectOriginal()
    {
        var original = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 100 },
            Chaos = new ChaosConfig { ChaosAmount = "5%" },
        };
        var clone = original.Clone();

        clone.Output = clone.Output with { FileCount = 200 };
        clone.Chaos = clone.Chaos with { ChaosAmount = "10%" };

        Assert.Equal(100, original.Output.FileCount);
        Assert.Equal("5%", original.Chaos.ChaosAmount);
        Assert.Equal(200, clone.Output.FileCount);
        Assert.Equal("10%", clone.Chaos.ChaosAmount);
    }

    [Fact]
    public void Clone_FormatsList_IsIsolatedFromOriginal()
    {
        var original = new FileGenerationRequest
        {
            LoadFile = new LoadFileConfig { Formats = new List<LoadFileFormat> { LoadFileFormat.Dat } },
        };
        var clone = original.Clone();

        Assert.NotSame(original.LoadFile.Formats, clone.LoadFile.Formats);

        var newFormats = new List<LoadFileFormat>(clone.LoadFile.Formats) { LoadFileFormat.Csv };
        clone.LoadFile = clone.LoadFile with { Formats = newFormats };

        Assert.Single(original.LoadFile.Formats);
        Assert.Equal(2, clone.LoadFile.Formats.Count);
    }
}
