using System.Text;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawPdfWriterTests
{
    private static readonly RawRenderer Renderer = new(RawMatter.Load("corporate-discovery"), 42, ["+05:30", "America/New_York"]);

    private static string Text(byte[] pdf) => Encoding.Latin1.GetString(pdf);

    [Fact]
    public void Document_ReplaysByteForByte_WithEventDatesAndLanguage()
    {
        var pdf = RawPdfWriter.Write(Renderer.Document("renewal-r1", "en"));

        Assert.Equal(pdf, RawPdfWriter.Write(Renderer.Document("renewal-r1", "en")));
        Assert.Contains("/CreationDate (D:20240304194000+05'30')", Text(pdf), StringComparison.Ordinal);
        Assert.Contains("/Lang (en)", Text(pdf), StringComparison.Ordinal);
        Assert.Contains("/CIDFontType2", Text(pdf), StringComparison.Ordinal);
    }

    [Fact]
    public void LongText_BreaksIntoPagesWithoutClipping()
    {
        var document = Renderer.Document("renewal-r1", "en") with { Paragraphs = [.. Enumerable.Repeat(new string('w', 400), 30)] };

        Assert.DoesNotContain("/Count 1 ", Text(RawPdfWriter.Write(document)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\u5408\u540c")]
    [InlineData("\u0e44\u0e17\u0e22")]
    [InlineData("\U0001F600")]
    public void MissingGlyph_Fails(string text)
        => Assert.Throws<InvalidOperationException>(
            () => RawPdfWriter.Write(Renderer.Document("renewal-r1", "en") with { Paragraphs = [text] }));

    [Fact]
    public void Subset_KeepsCompositeComponents_AndIsSmall()
    {
        var font = RawFont.Default;
        var glyph = font.Glyph(new Rune('\u00e9'));

        var subset = font.Subset([glyph]);

        // The e and the accent that make up the character add outlines beyond the notdef glyph.
        Assert.True(subset.Length > font.Subset([]).Length + 100);
        Assert.True(subset.Length < 40_000);
    }

    [Fact]
    public void EmbeddedFonts_CarryTheirLicence()
    {
        using var stream = typeof(Zipper.RawCollections.RawPdfWriter).Assembly.GetManifestResourceStream("raw-fonts/OFL.txt");
        using var reader = new StreamReader(stream!);

        var licence = reader.ReadToEnd();

        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", licence, StringComparison.Ordinal);
        Assert.Contains("Adobe", licence, StringComparison.Ordinal);
    }
}
