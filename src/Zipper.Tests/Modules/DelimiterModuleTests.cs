using Xunit;
using Zipper.Cli.Modules;
using Zipper.Config;
using Zipper.LoadFiles;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class DelimiterModuleTests
{
    private static bool TryBuild(string[] apply, out DelimiterConfig config, bool loadfileOnly = false, bool productionSet = false)
    {
        var module = new DelimiterModule();
        for (int i = 0; i < apply.Length; i += 2)
        {
            Assert.True(module.TryApply(apply[i], apply[i + 1]));
        }
        return module.TryBuild(loadfileOnly, productionSet, out config);
    }

    [Fact]
    public void TryBuild_DatDelimitersCsv_SetsCommaDelimiters()
    {
        Assert.True(TryBuild(new[] { "--dat-delimiters", "csv" }, out var config));

        Assert.Equal(",", config.ColumnDelimiter);
        Assert.Equal("\"", config.QuoteDelimiter);
    }

    [Fact]
    public void TryBuild_DelimiterOverride_OverridesPreset()
    {
        Assert.True(TryBuild(new[] { "--dat-delimiters", "csv", "--delimiter-column", "|" }, out var config));

        Assert.Equal("|", config.ColumnDelimiter);
        Assert.Equal("\"", config.QuoteDelimiter);
    }

    [Fact]
    public async Task CustomColumnDelimiter_AffectsOnlyDat()
    {
        Assert.True(TryBuild(["--dat-delimiters", "csv", "--delimiter-column", "|"], out var config));
        var request = new FileGenerationRequest { Delimiters = config };
        using var dat = new MemoryStream();
        using var csv = new MemoryStream();
        await new DatComposingWriter().WriteAsync(dat, request, []);
        await new CsvComposingWriter().WriteAsync(csv, request, []);
        var datHeader = System.Text.Encoding.UTF8.GetString(dat.ToArray());
        var csvHeader = System.Text.Encoding.UTF8.GetString(csv.ToArray());
        Assert.Contains("|", datHeader, StringComparison.Ordinal);
        Assert.Contains(",", csvHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("|", csvHeader, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_StrictDelimiters_OverrideOldDelimiters()
    {
        Assert.True(TryBuild(new[] { "--delimiter-column", ",", "--col-delim", "ascii:20" }, out var config, loadfileOnly: true));

        Assert.Equal("\u0014", config.ColumnDelimiter);
    }

    [Fact]
    public void TryBuild_LoadfileOnlyEol_SetsEndOfLine()
    {
        Assert.True(TryBuild(new[] { "--eol", "LF" }, out var config, loadfileOnly: true));

        Assert.Equal("LF", config.EndOfLine);
    }

    [Fact]
    public void TryBuild_EolWithProductionSet_ReturnsTrue()
    {
        Assert.True(TryBuild(new[] { "--eol", "LF" }, out _, productionSet: true));
    }

    [Fact]
    public void TryBuild_EolWithoutLoadfileOnlyOrProductionSet_ReturnsFalse()
    {
        Assert.False(TryBuild(new[] { "--eol", "LF" }, out _));
    }

    [Fact]
    public void TryBuild_InvalidEol_ReturnsFalse()
    {
        Assert.False(TryBuild(new[] { "--eol", "INVALID" }, out _, loadfileOnly: true));
    }

    [Fact]
    public void TryBuild_ValidEol_ReturnsTrue()
    {
        foreach (var eol in new[] { "CRLF", "LF", "CR" })
        {
            Assert.True(TryBuild(new[] { "--eol", eol }, out _, loadfileOnly: true));
        }
    }

    [Fact]
    public void TryBuild_InvalidStrictDelimiter_ReturnsFalse()
    {
        Assert.False(TryBuild(new[] { "--col-delim", "20" }, out _, loadfileOnly: true));
    }

    [Fact]
    public void TryBuild_InvalidDatDelimiters_ReturnsFalse()
    {
        Assert.False(TryBuild(new[] { "--dat-delimiters", "bogus" }, out _));
    }

    [Theory]
    [InlineData("\\t", "\t")]
    [InlineData("\\n", "\n")]
    [InlineData("\\r", "\r")]
    [InlineData("20", "\u0014")]
    [InlineData("254", "\u00fe")]
    [InlineData("|", "|")]
    public void ParseDelimiterArgument_ValidInputs_ReturnsCorrectValue(string input, string expected)
    {
        Assert.Equal(expected, DelimiterModule.ParseDelimiterArgument(input));
    }

    [Fact]
    public void ParseDelimiterArgument_Empty_Throws()
    {
        Assert.Throws<ArgumentException>(() => DelimiterModule.ParseDelimiterArgument(string.Empty));
    }

    [Theory]
    [InlineData("ascii:20", "\u0014")]
    [InlineData("ascii:254", "\u00fe")]
    [InlineData("char:;", ";")]
    [InlineData("char:|", "|")]
    public void ParseStrictDelimiter_ValidInputs_ReturnsCorrectValue(string input, string expected)
    {
        Assert.Equal(expected, DelimiterModule.ParseStrictDelimiter(input));
    }

    [Fact]
    public void ParseStrictDelimiter_InvalidPrefix_Throws()
    {
        Assert.Throws<ArgumentException>(() => DelimiterModule.ParseStrictDelimiter("20"));
    }

    [Fact]
    public void IsValidStrictDelimiter_ValidAscii_ReturnsTrue()
    {
        Assert.True(DelimiterModule.IsValidStrictDelimiter("ascii:20"));
        Assert.True(DelimiterModule.IsValidStrictDelimiter("ascii:0"));
        Assert.True(DelimiterModule.IsValidStrictDelimiter("ascii:255"));
    }

    [Fact]
    public void IsValidStrictDelimiter_InvalidAscii_ReturnsFalse()
    {
        Assert.False(DelimiterModule.IsValidStrictDelimiter("ascii:256"));
        Assert.False(DelimiterModule.IsValidStrictDelimiter("ascii:-1"));
        Assert.False(DelimiterModule.IsValidStrictDelimiter("ascii:abc"));
    }

    [Fact]
    public void IsValidStrictDelimiter_ValidChar_ReturnsTrue()
    {
        Assert.True(DelimiterModule.IsValidStrictDelimiter("char:;"));
        Assert.True(DelimiterModule.IsValidStrictDelimiter("char:|"));
    }

    [Fact]
    public void IsValidStrictDelimiter_InvalidFormat_ReturnsFalse()
    {
        Assert.False(DelimiterModule.IsValidStrictDelimiter("20"));
        Assert.False(DelimiterModule.IsValidStrictDelimiter(string.Empty));
        Assert.False(DelimiterModule.IsValidStrictDelimiter("ascii:"));
    }

    [Fact]
    public void TryApply_DelimiterArgs_ParsesCorrectly()
    {
        Assert.True(TryBuild(new[] { "--dat-delimiters", "csv", "--delimiter-column", "|", "--delimiter-quote", "~", "--delimiter-newline", " " }, out var config));

        Assert.Equal("|", config.ColumnDelimiter);
        Assert.Equal("~", config.QuoteDelimiter);
        Assert.Equal(" ", config.NewlineDelimiter);
    }

    [Fact]
    public void TryApply_LoadfileOnlyDelimiterArgs_ParsesCorrectly()
    {
        Assert.True(TryBuild(new[] { "--col-delim", "ascii:20", "--quote-delim", "none", "--multi-delim", "char:;", "--nested-delim", "char:\\" }, out var config, loadfileOnly: true));

        Assert.Equal("\u0014", config.ColumnDelimiter);
        Assert.Equal(string.Empty, config.QuoteDelimiter);
        Assert.Equal(";", config.MultiValueDelimiter);
        Assert.Equal("\\", config.NestedValueDelimiter);
    }

    [Fact]
    public void TryBuild_InvalidQuoteDelim_ReturnsFalse()
    {
        Assert.False(TryBuild(new[] { "--quote-delim", "20" }, out _, loadfileOnly: true));
    }

    [Fact]
    public void TryBuild_MultiCharColumnDelimiter_ReturnsFalse()
    {
        Assert.False(TryBuild(new[] { "--delimiter-column", "\\r\\n" }, out _));
    }

    [Fact]
    public void TryBuild_MultiCharDelimiterArgument_WarnsOnce()
    {
        var stderr = ConsoleOutputCapture.RunWithCapturedOutput(() =>
        {
            Assert.True(TryBuild(new[] { "--delimiter-column", "ab" }, out var config));
            Assert.Equal("a", config.ColumnDelimiter);
        }).stderr;

        Assert.Equal(1, stderr.Split("Warning: Delimiter argument", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void TryBuild_InvalidNewlineDelim_ReturnsFalse()
    {
        Assert.False(TryBuild(new[] { "--newline-delim", "20" }, out _, loadfileOnly: true));
    }

    [Fact]
    public void TryApply_UnknownFlag_ReturnsFalse()
    {
        Assert.False(new DelimiterModule().TryApply("--unknown-flag", "x"));
    }
}
