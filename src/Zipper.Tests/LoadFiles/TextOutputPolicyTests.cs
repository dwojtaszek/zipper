using System.Text;
using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;

namespace Zipper.Tests;

public class TextOutputPolicyTests
{
    private static FileGenerationRequest Req(LoadFileFormat format, string? encoding = null, bool isExplicit = false, string eol = "CRLF")
    {
        return new FileGenerationRequest
        {
            LoadFile = new LoadFileConfig
            {
                Formats = new List<LoadFileFormat> { format },
                Encoding = encoding ?? "UTF-8",
                IsEncodingExplicit = isExplicit
            },
            Delimiters = new DelimiterConfig
            {
                EndOfLine = eol
            }
        };
    }

    [Fact]
    public void Constructor_NullRequest_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new TextOutputPolicy(null!, LoadFileFormat.Dat, WriterMode.Standard, hasChaos: false));
    }

    [Theory]
    [InlineData("ANSI", "ASCII", "ASCII")]
    [InlineData("ANSI", "漢Āé😀", "?Aé??")]
    [InlineData("ANSI", "A漢", "A?")]
    [InlineData("ASCII", "漢Āé😀", "?????")]
    [InlineData("UTF-8", "漢Āé😀", "漢Āé😀")]
    [InlineData("UTF-16", "漢Āé😀", "漢Āé😀")]
    public void NormalizeForAnomalies_SingleByteFallback_MatchesEncodedCharacters(string encoding, string value, string expected)
    {
        var policy = new TextOutputPolicy(Req(LoadFileFormat.Opt, encoding, isExplicit: true), LoadFileFormat.Opt, WriterMode.LoadfileOnly, hasChaos: true);
        Assert.Equal(expected, policy.NormalizeForAnomalies(value));
    }

    [Fact]
    public void Opt_Standard_NoExplicitEncoding_DefaultsToAnsi()
    {
        var req = Req(LoadFileFormat.Opt, encoding: "UTF-8", isExplicit: false);
        var policy = new TextOutputPolicy(req, LoadFileFormat.Opt, WriterMode.Standard, hasChaos: false);

        Assert.Equal(1252, policy.Encoding.CodePage); // Windows-1252 / ANSI
        Assert.Equal(Environment.NewLine, policy.EndOfLine);
    }

    [Fact]
    public void Opt_ExplicitEncoding_UsesExplicit()
    {
        var req = Req(LoadFileFormat.Opt, encoding: "UTF-16", isExplicit: true);
        var policy = new TextOutputPolicy(req, LoadFileFormat.Opt, WriterMode.Standard, hasChaos: false);

        Assert.Equal(Encoding.Unicode.CodePage, policy.Encoding.CodePage);
    }

    [Fact]
    public void Dat_Standard_NoChaos_PlatformNewLine()
    {
        var req = Req(LoadFileFormat.Dat, eol: "LF");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Dat, WriterMode.Standard, hasChaos: false);

        Assert.Equal(Environment.NewLine, policy.EndOfLine);
    }

    [Fact]
    public void Dat_LoadfileOnly_ConfiguredNewLine()
    {
        var req = Req(LoadFileFormat.Dat, eol: "LF");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Dat, WriterMode.LoadfileOnly, hasChaos: false);

        Assert.Equal("\n", policy.EndOfLine);
    }

    [Fact]
    public void Dat_StandardMode_LoadfileOnlyFlag_ConfiguredNewLine()
    {
        var req = Req(LoadFileFormat.Dat, eol: "CR");
        req.LoadfileOnly = true;
        var policy = new TextOutputPolicy(req, LoadFileFormat.Dat, WriterMode.Standard, hasChaos: false);
        Assert.Equal("\r", policy.EndOfLine);
    }

    [Fact]
    public void Dat_Standard_WithChaos_ConfiguredNewLine()
    {
        var req = Req(LoadFileFormat.Dat, eol: "CR");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Dat, WriterMode.Standard, hasChaos: true);

        Assert.Equal("\r", policy.EndOfLine);
    }

    [Fact]
    public void Csv_Standard_NoChaos_PlatformNewLine()
    {
        var req = Req(LoadFileFormat.Csv, eol: "CR");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Csv, WriterMode.Standard, hasChaos: false);

        Assert.Equal(Environment.NewLine, policy.EndOfLine);
    }

    [Fact]
    public void Csv_ConfiguredEncoding_UsesIt()
    {
        var req = Req(LoadFileFormat.Csv, encoding: "ASCII", isExplicit: true);
        var policy = new TextOutputPolicy(req, LoadFileFormat.Csv, WriterMode.Standard, hasChaos: false);

        Assert.Equal(Encoding.ASCII.CodePage, policy.Encoding.CodePage);
    }

    [Fact]
    public void Csv_WithChaos_PlatformNewLine()
    {
        var req = Req(LoadFileFormat.Csv, eol: "CR");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Csv, WriterMode.Standard, hasChaos: true);

        // Csv should always use Environment.NewLine even with chaos
        Assert.Equal(Environment.NewLine, policy.EndOfLine);
    }

    [Fact]
    public void Concordance_Standard_NoChaos_PlatformNewLine()
    {
        var req = Req(LoadFileFormat.Concordance, eol: "CR");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Concordance, WriterMode.Standard, hasChaos: false);

        Assert.Equal(Environment.NewLine, policy.EndOfLine);
    }

    [Fact]
    public void Concordance_WithChaos_PlatformNewLine()
    {
        var req = Req(LoadFileFormat.Concordance, eol: "CR");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Concordance, WriterMode.Standard, hasChaos: true);

        // Concordance should always use Environment.NewLine even with chaos
        Assert.Equal(Environment.NewLine, policy.EndOfLine);
    }

    [Fact]
    public void Concordance_LoadfileOnly_ConfiguredNewLine()
    {
        var req = Req(LoadFileFormat.Concordance, eol: "LF");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Concordance, WriterMode.LoadfileOnly, hasChaos: false);

        // Loadfile-Only honours --eol so Line Ending validation matches the request.
        Assert.Equal("\n", policy.EndOfLine);
    }

    [Fact]
    public void Csv_LoadfileOnly_ConfiguredNewLine()
    {
        var req = Req(LoadFileFormat.Csv, eol: "CR");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Csv, WriterMode.LoadfileOnly, hasChaos: false);

        Assert.Equal("\r", policy.EndOfLine);
    }

    [Fact]
    public void Opt_ImplicitNonUtf8_UsesResolvedEncoding()
    {
        var req = Req(LoadFileFormat.Opt, encoding: "ASCII", isExplicit: false);
        var policy = new TextOutputPolicy(req, LoadFileFormat.Opt, WriterMode.Standard, hasChaos: false);

        // If implicit but not UTF8, it should preserve the requested encoding
        Assert.Equal(Encoding.ASCII.CodePage, policy.Encoding.CodePage);
    }

    [Fact]
    public void Dat_ProductionSet_ConfiguredNewLine()
    {
        var req = Req(LoadFileFormat.Dat, eol: "LF");
        var policy = new TextOutputPolicy(req, LoadFileFormat.Dat, WriterMode.ProductionSet, hasChaos: false);
        Assert.Equal("\n", policy.EndOfLine);
    }

    [Fact]
    public void Opt_ProductionSet_NoExplicitEncoding_DefaultsToAnsi()
    {
        var req = Req(LoadFileFormat.Opt, encoding: "UTF-8", isExplicit: false);
        var policy = new TextOutputPolicy(req, LoadFileFormat.Opt, WriterMode.ProductionSet, hasChaos: false);
        Assert.Equal(1252, policy.Encoding.CodePage);
    }
}
