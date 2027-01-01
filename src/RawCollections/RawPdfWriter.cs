using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Zipper.RawCollections;

/// <summary>A searchable PDF with an embedded font subset (#1837). Left-to-right scripts without shaping only.</summary>
internal static class RawPdfWriter
{
    private const int PageWidth = 595;
    private const int PageHeight = 842;
    private const int Margin = 50;
    private const int TextWidth = PageWidth - (2 * Margin);

    internal static byte[] Write(RawDocument document)
    {
        var font = RawFont.Default;
        var characters = new SortedDictionary<ushort, string>();
        var pages = Layout(document, font, characters);

        byte[] subset = font.Subset(characters.Keys);
        string name = Tag(characters.Keys) + "+NotoSans-Regular";
        var objects = new List<byte[]>
        {
            Ascii($"<< /Type /Catalog /Pages 2 0 R /Lang ({document.Language}) >>"),
            Ascii($"<< /Type /Pages /Count {pages.Count} /Kids [{string.Join(' ', pages.Select((_, i) => FormattableString.Invariant($"{9 + (2 * i)} 0 R")))}] >>"),
            Ascii($"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H /DescendantFonts [4 0 R] /ToUnicode 6 0 R >>"),
            Ascii($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{name} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 5 0 R /CIDToGIDMap /Identity /W [{string.Join(' ', characters.Keys.Select(g => FormattableString.Invariant($"{g} [{font.Width(g)}]")))}] >>"),
            Ascii($"<< /Type /FontDescriptor /FontName /{name} /Flags 4 /FontBBox [{string.Join(' ', font.BoundingBox)}] /ItalicAngle 0 /Ascent {font.Ascent} /Descent {font.Descent} /CapHeight 714 /StemV 80 /FontFile2 7 0 R >>"),
            Stream(Ascii(ToUnicode(characters)), string.Empty),
            Stream(subset, FormattableString.Invariant($"/Length1 {subset.Length}")),
            Ascii($"<< /Title {Hex(document.Title)} /Author {Hex(document.Author)} /Producer (Zipper) /CreationDate ({PdfDate(document.Created)}) /ModDate ({PdfDate(document.Modified)}) >>"),
        };
        foreach (var (content, i) in pages.Select((content, i) => (content, i)))
        {
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Resources << /Font << /F1 3 0 R >> >> /Contents {10 + (2 * i)} 0 R >>"));
            objects.Add(Stream(Ascii(content), string.Empty));
        }

        return Assemble(objects);
    }

    private static List<string> Layout(RawDocument document, RawFont font, SortedDictionary<ushort, string> characters)
    {
        var pages = new List<StringBuilder> { new() };
        double y = PageHeight - Margin;

        void Room(double height)
        {
            if (y - height < Margin)
            {
                pages.Add(new StringBuilder());
                y = PageHeight - Margin;
            }

            y -= height;
        }

        void Draw(string line, double x, int size)
        {
            var page = pages[^1];
            page.Append(CultureInfo.InvariantCulture, $"BT /F1 {size} Tf {x:0.##} {y:0.##} Td <");
            foreach (var rune in line.EnumerateRunes())
            {
                ushort glyph = font.Glyph(rune);
                characters.TryAdd(glyph, rune.ToString());
                page.Append(CultureInfo.InvariantCulture, $"{glyph:X4}");
            }

            page.Append("> Tj ET\n");
        }

        void Paragraph(string text, int size)
        {
            foreach (var line in Wrap(text, font, size, TextWidth))
            {
                Room(size * 1.5);
                Draw(line, Margin, size);
            }

            y -= size * 0.8;
        }

        Paragraph(document.Title, 16);
        foreach (var paragraph in document.Paragraphs)
        {
            Paragraph(paragraph, 11);
        }

        foreach (var row in document.Rows)
        {
            double column = (double)TextWidth / row.Count;
            var cells = row.Select(cell => Wrap(RawOfficeWriter.Display(cell), font, 11, column - 6)).ToList();
            for (int line = 0; line < cells.Max(cell => cell.Count); line++)
            {
                Room(16);
                for (int i = 0; i < cells.Count; i++)
                {
                    if (line < cells[i].Count)
                    {
                        Draw(cells[i][line], Margin + (i * column), 11);
                    }
                }
            }
        }

        return [.. pages.Select(page => page.ToString())];
    }

    /// <summary>Greedy wrap at spaces. A word wider than the line breaks between characters, so nothing is clipped.</summary>
    private static List<string> Wrap(string text, RawFont font, int size, double width)
    {
        double Measure(string value) => value.EnumerateRunes().Sum(rune => font.Width(font.Glyph(rune))) * size / 1000.0;

        var lines = new List<string>();
        foreach (var paragraph in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = new StringBuilder();
            foreach (var word in paragraph.Split(' '))
            {
                if (line.Length > 0 && Measure($"{line} {word}") > width)
                {
                    lines.Add(line.ToString());
                    line.Clear();
                }

                if (line.Length > 0)
                {
                    line.Append(' ');
                }

                foreach (var rune in word.EnumerateRunes())
                {
                    if (line.Length > 0 && Measure($"{line}{rune}") > width)
                    {
                        lines.Add(line.ToString());
                        line.Clear();
                    }

                    line.Append(rune.ToString());
                }
            }

            lines.Add(line.ToString());
        }

        return lines;
    }

    private static string ToUnicode(SortedDictionary<ushort, string> characters)
    {
        var map = new StringBuilder("/CIDInit /ProcSet findresource begin 12 dict begin begincmap\n")
            .Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def /CMapName /Adobe-Identity-UCS def /CMapType 2 def\n")
            .Append("1 begincodespacerange <0000> <FFFF> endcodespacerange\n");
        foreach (var chunk in characters.Chunk(100))
        {
            map.Append(CultureInfo.InvariantCulture, $"{chunk.Length} beginbfchar\n");
            foreach (var (glyph, text) in chunk)
            {
                map.Append(CultureInfo.InvariantCulture, $"<{glyph:X4}> <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}>\n");
            }

            map.Append("endbfchar\n");
        }

        return map.Append("endcmap CMapName currentdict /CMap defineresource pop end end\n").ToString();
    }

    // Six letters that name the subset, as the PDF specification asks.
    private static string Tag(IEnumerable<ushort> glyphs)
        => string.Concat(SHA256.HashData(Encoding.ASCII.GetBytes(string.Join(',', glyphs))).Take(6).Select(b => (char)('A' + (b % 26))));

    private static string Hex(string text) => "<FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text)) + ">";

    private static string PdfDate(DateTimeOffset at)
        => "D:" + at.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            + at.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "'", StringComparison.Ordinal) + "'";

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Stream(byte[] data, string extra)
    {
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return [.. Ascii($"<< /Length {packed.Length} /Filter /FlateDecode {extra} >>\nstream\n"), .. packed.ToArray(), .. "\nendstream"u8];
    }

    private static byte[] Assemble(List<byte[]> objects)
    {
        using var pdf = new MemoryStream();
        pdf.Write("%PDF-1.7\n%\u00e2\u00e3\u00cf\u00d3\n"u8);
        var offsets = new List<long>(objects.Count);
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Write(Ascii($"{i + 1} 0 obj\n"));
            pdf.Write(objects[i]);
            pdf.Write("\nendobj\n"u8);
        }

        // The id comes from the content, so equal input gives equal bytes.
        string id = Convert.ToHexString(SHA256.HashData(pdf.ToArray()), 0, 16);
        long xref = pdf.Length;
        pdf.Write(Ascii($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n"));
        foreach (long offset in offsets)
        {
            pdf.Write(Ascii($"{offset:D10} 00000 n \n"));
        }

        pdf.Write(Ascii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R /Info 8 0 R /ID [<{id}> <{id}>] >>\nstartxref\n{xref}\n%%EOF\n"));
        return pdf.ToArray();
    }
}
