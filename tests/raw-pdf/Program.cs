using System.Numerics;
using SixLabors.Fonts;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;

namespace RawPdf;

internal static class Program
{
    private static void Main()
    {
        using var pdf = new PdfDocumentBuilder();
        var page = pdf.AddPage(595, 842);
        int y = 790;
        var shaped = new ShapedPage();
        foreach (string line in File.ReadLines("samples.txt"))
        {
            var fields = line.Split('|');
            string path = fields[0];
            string text = fields[1];
            var font = new FontCollection().Add(path, System.Globalization.CultureInfo.InvariantCulture).CreateFont(1000);
            var sink = new GlyphTrace();
            TextRenderer.RenderTextTo(sink, text, new TextOptions(font));
            Console.WriteLine(string.Join(',', sink.Glyphs.Select(g => FormattableString.Invariant($"{g.Id}:{g.X}:{g.Y}"))));
            shaped.Add(path, text, sink.Glyphs, y);
            var embedded = pdf.AddTrueTypeFont(File.ReadAllBytes("original-" + path));
            page.AddText(text, 16, new PdfPoint(25, y), embedded);
            y -= 52;
        }

        using var output = File.Open("sample.pdf", FileMode.CreateNew);
        output.Write(pdf.Build());
        shaped.Write();
    }
}

// Capture the original font's glyph identifiers before any PDF subsetting.
internal sealed class GlyphTrace : IGlyphRenderer
{
    internal List<(ushort Id, float X, float Y)> Glyphs { get; } = [];

    public bool BeginGlyph(in FontRectangle bounds, in GlyphRendererParameters parameters)
    {
        Glyphs.Add((parameters.GlyphId, bounds.X, bounds.Y));
        return false;
    }

    public TextDecorations EnabledDecorations() => TextDecorations.None;

    public void BeginText(in FontRectangle bounds) { }

    public void EndText() { }

    public void EndGlyph() { }

    public void BeginFigure() { }

    public void EndFigure() { }

    public void MoveTo(Vector2 point) { }

    public void LineTo(Vector2 point) { }

    public void QuadraticBezierTo(Vector2 secondControlPoint, Vector2 point) { }

    public void CubicBezierTo(Vector2 secondControlPoint, Vector2 thirdControlPoint, Vector2 point) { }

    public void SetDecoration(TextDecorations textDecorations, Vector2 start, Vector2 end, float thickness) { }
}
