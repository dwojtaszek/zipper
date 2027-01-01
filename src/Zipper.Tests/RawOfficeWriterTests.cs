using System.IO.Compression;
using System.Xml.Linq;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawOfficeWriterTests
{
    private static readonly RawRenderer Renderer = new(RawMatter.Load("corporate-discovery"), 42, ["America/New_York", "America/New_York"]);

    private static Dictionary<string, XElement> Parts(byte[] bytes)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        return archive.Entries.Where(entry => entry.FullName != "mimetype").ToDictionary(
            entry => entry.FullName,
            entry =>
            {
                using var stream = entry.Open();
                return XElement.Load(stream);
            },
            StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("docx", "forecast-r2")]
    [InlineData("xlsx", "forecast-r2")]
    [InlineData("pptx", "deck-r1")]
    [InlineData("odt", "renewal-r2")]
    [InlineData("ods", "forecast-r2")]
    [InlineData("odp", "deck-r1")]
    public void Packages_CarryTheRevisionAndReplayByteForByte(string type, string revision)
    {
        var document = Renderer.Document(revision, "en");

        var bytes = RawOfficeWriter.Write(document, type);

        Assert.Equal(bytes, RawOfficeWriter.Write(Renderer.Document(revision, "en"), type));
        var parts = Parts(bytes);
        var all = string.Concat(parts.Values.Select(part => part.Value));
        Assert.Contains(document.Title, all, StringComparison.Ordinal);
        Assert.Contains(document.LastModifiedBy, all, StringComparison.Ordinal);
        Assert.Contains(document.Modified.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture), all, StringComparison.Ordinal);
    }

    [Fact]
    public void Spreadsheets_KeepTypedValuesFormulaAndCachedResult()
    {
        var document = Renderer.Document("forecast-r2", "en");
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
        XNamespace office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";

        var net = Parts(RawOfficeWriter.Write(document, "xlsx"))["xl/worksheets/sheet1.xml"].Descendants(s + "c").Single(c => (string?)c.Attribute("r") == "B4");
        Assert.Equal("B2*(1-B3)", net.Element(s + "f")!.Value);
        Assert.Equal(92000m, (decimal)net.Element(s + "v")!);

        var cell = Parts(RawOfficeWriter.Write(document, "ods"))["content.xml"].Descendants(table + "table-cell").Single(c => c.Attribute(table + "formula") is not null);
        Assert.Equal("of:=[.B2]*(1-[.B3])", (string?)cell.Attribute(table + "formula"));
        Assert.Equal(92000m, (decimal)cell.Attribute(office + "value")!);
    }

    [Fact]
    public void DocumentWithATable_EndsInAParagraph()
    {
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var body = Parts(RawOfficeWriter.Write(Renderer.Document("forecast-r2", "en"), "docx"))["word/document.xml"].Element(w + "body")!;

        Assert.NotNull(body.Element(w + "tbl"));
        Assert.Equal(w + "p", body.Elements().Last().Name);
    }

    [Fact]
    public void TextThatLooksLikeAFormula_StaysText()
    {
        var document = Renderer.Document("forecast-r2", "en") with { Rows = [], Paragraphs = ["=HYPERLINK(1) <&>"] };
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        var sheet = Parts(RawOfficeWriter.Write(document, "xlsx"))["xl/worksheets/sheet1.xml"];

        Assert.Empty(sheet.Descendants(s + "f"));
        Assert.Contains(sheet.Descendants(s + "t"), t => t.Value == "=HYPERLINK(1) <&>");
    }

    [Theory]
    [InlineData("ja", "eastAsia", "language-asian", "ja")]
    [InlineData("zh-Hant", "eastAsia", "language-asian", "zh")]
    [InlineData("hi", "bidi", "language-complex", "hi")]
    public void Languages_GoInTheScriptSpecificSlot(string tag, string ooxml, string odf, string value)
    {
        var document = Renderer.Document("renewal-r2", "en") with { Language = tag };
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";

        var docx = Parts(RawOfficeWriter.Write(document, "docx"))["word/document.xml"];
        var odt = Parts(RawOfficeWriter.Write(document, "odt"))["content.xml"];

        Assert.All(docx.Descendants(w + "lang"), lang => Assert.Equal(tag, (string?)lang.Attribute(w + ooxml)));
        Assert.Equal(value, (string?)odt.Descendants(style + "text-properties").Single().Attribute(style + odf));
    }

    [Fact]
    public void Presentations_PutFiguresOnASecondSlideWithSpeakerNotes()
    {
        var document = Renderer.Document("deck-r1", "en") with { Paragraphs = ["Narrative"] };
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
        XNamespace presentation = "urn:oasis:names:tc:opendocument:xmlns:presentation:1.0";

        var pptx = Parts(RawOfficeWriter.Write(document, "pptx"));
        var pages = Parts(RawOfficeWriter.Write(document, "odp"))["content.xml"].Descendants(draw + "page").ToList();

        Assert.Contains("Narrative", pptx["ppt/slides/slide1.xml"].Value, StringComparison.Ordinal);
        Assert.Contains("92,000.00", pptx["ppt/slides/slide2.xml"].Value, StringComparison.Ordinal);
        Assert.Equal("Narrative", pptx["ppt/notesSlides/notesSlide1.xml"].Descendants(a + "t").Single().Value);
        Assert.Equal(2, pages.Count);
        Assert.Contains("92,000.00", pages[1].Value, StringComparison.Ordinal);
        Assert.Equal("Narrative", pages[1].Element(presentation + "notes")!.Value);
    }

    [Fact]
    public void Figures_AreTypedAsMoneyAndDate_AndSlidesHoldRealTables()
    {
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
        XNamespace table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
        var book = Renderer.Document("forecast-r2", "en");

        var xlsx = Parts(RawOfficeWriter.Write(book, "xlsx"));
        var codes = xlsx["xl/styles.xml"].Descendants(s + "numFmt").Select(f => (string)f.Attribute("formatCode")!).ToList();
        Assert.Equal(["yyyy-mm-dd", "\"USD \"#,##0.00"], codes);
        var ods = Parts(RawOfficeWriter.Write(book, "ods"))["content.xml"].Descendants(table + "table-cell").ToList();
        Assert.Contains(ods, c => (string?)c.Attribute(office + "value-type") == "currency" && (string?)c.Attribute(office + "currency") == "USD");
        Assert.Contains(ods, c => (string?)c.Attribute(office + "value-type") == "date" && c.Value == (string?)c.Attribute(office + "date-value"));

        var deck = Renderer.Document("deck-r1", "en");
        Assert.Single(Parts(RawOfficeWriter.Write(deck, "pptx"))["ppt/slides/slide2.xml"].Descendants(a + "tbl"));
        Assert.Single(Parts(RawOfficeWriter.Write(deck, "odp"))["content.xml"].Descendants(table + "table"));
    }

    [Fact]
    public void MixedLanguageDocuments_TagTheSecondaryParagraph()
    {
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
        XNamespace fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";
        var document = Renderer.Document("renewal-r2", "en", "de");

        var runs = Parts(RawOfficeWriter.Write(document, "docx"))["word/document.xml"].Descendants(w + "lang").Select(l => (string)l.Attribute(w + "val")!).ToList();
        Assert.Equal("de", runs[^1]);
        Assert.All(runs[..^1], language => Assert.Equal("en", language));
        var styles = Parts(RawOfficeWriter.Write(document, "odt"))["content.xml"].Descendants(style + "text-properties").Select(p => (string?)p.Attribute(fo + "language"));
        Assert.Equal(["en", "de"], styles);
        Assert.Equal("de", document.LanguageOf(document.Paragraphs[^1]));
    }
}
