using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Zipper.RawCollections;

/// <summary>
/// A searchable PDF with embedded font subsets (#1837). Latin, Greek and Cyrillic use one glyph per
/// character; other scripts use the shaped corpus of <see cref="RawShapedText"/> (#1849).
/// </summary>
internal static class RawPdfWriter
{
    private const int PageWidth = 595;
    private const int PageHeight = 842;
    private const int Margin = 50;
    private const int TextWidth = PageWidth - (2 * Margin);

    internal static byte[] Write(RawDocument document)
    {
        var fonts = new List<Face> { new(string.Empty, RawFont.Default) };
        var pages = Layout(document, fonts);

        var objects = new List<byte[]>
        {
            Ascii($"<< /Type /Catalog /Pages 2 0 R /Lang ({document.Language}) >>"),
            Array.Empty<byte>(),
            Ascii($"<< /Title {Hex(document.Title)} /Author {Hex(document.Author)} /Producer (Zipper) /CreationDate ({PdfDate(document.Created)}) /ModDate ({PdfDate(document.Modified)}) >>"),
        };
        var resources = new StringBuilder();
        for (int i = 0; i < fonts.Count; i++)
        {
            var (tag, font, characters) = (fonts[i].Tag, fonts[i].Font, fonts[i].Characters);
            byte[] subset = font.Subset(characters.Keys);
            string name = Tag(characters.Keys) + (tag.Length == 0 ? "+NotoSans-Regular" : "+Noto-" + tag);
            int first = objects.Count + 1;
            resources.Append(CultureInfo.InvariantCulture, $"/F{i + 1} {first} 0 R ");
            objects.Add(Ascii($"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H /DescendantFonts [{first + 1} 0 R] /ToUnicode {first + 3} 0 R >>"));
            objects.Add(Ascii($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{name} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor {first + 2} 0 R /CIDToGIDMap /Identity /W [{string.Join(' ', characters.Keys.Select(g => FormattableString.Invariant($"{g} [{font.Width(g)}]")))}] >>"));
            objects.Add(Ascii($"<< /Type /FontDescriptor /FontName /{name} /Flags 4 /FontBBox [{string.Join(' ', font.BoundingBox)}] /ItalicAngle 0 /Ascent {font.Ascent} /Descent {font.Descent} /CapHeight 714 /StemV 80 /FontFile2 {first + 4} 0 R >>"));
            objects.Add(Stream(Ascii(ToUnicode(characters)), string.Empty));
            objects.Add(Stream(subset, FormattableString.Invariant($"/Length1 {subset.Length}")));
        }

        int firstPage = objects.Count + 1;
        objects[1] = Ascii($"<< /Type /Pages /Count {pages.Count} /Kids [{string.Join(' ', pages.Select((_, i) => FormattableString.Invariant($"{firstPage + (2 * i)} 0 R")))}] >>");
        foreach (var (content, i) in pages.Select((content, i) => (content, i)))
        {
            objects.Add(Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Resources << /Font << {resources}>> >> /Contents {firstPage + 1 + (2 * i)} 0 R >>"));
            objects.Add(Stream(Ascii(content), string.Empty));
        }

        return Assemble(objects);
    }

    private static List<string> Layout(RawDocument document, List<Face> fonts)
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

        void Paragraph(string text, int size)
        {
            string language = document.LanguageOf(text);
            bool other = !string.Equals(language, document.Language, StringComparison.Ordinal);
            foreach (var line in Wrap(text, language, size, TextWidth))
            {
                Room(size * 1.5);

                // The catalog names the primary language, so only the other one needs a mark, per page.
                if (other)
                {
                    pages[^1].Append(CultureInfo.InvariantCulture, $"/Span << /Lang ({language}) >> BDC\n");
                }

                Draw(pages[^1], fonts, line, Margin, y, size);
                if (other)
                {
                    pages[^1].Append("EMC\n");
                }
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
            var cells = row.Select(cell => Wrap(RawOfficeWriter.Display(cell), document.Language, 11, column - 6)).ToList();
            for (int line = 0; line < cells.Max(cell => cell.Count); line++)
            {
                Room(16);
                for (int i = 0; i < cells.Count; i++)
                {
                    if (line < cells[i].Count)
                    {
                        Draw(pages[^1], fonts, cells[i][line], Margin + (i * column), y, 11);
                    }
                }
            }
        }

        return [.. pages.Select(page => page.ToString())];
    }

    // One text object per stretch in the same font. Shaped stretches place each glyph and carry their
    // logical text, because glyph order and count differ from character order in Indic scripts.
    private static void Draw(StringBuilder page, List<Face> fonts, List<Piece> line, double x, double y, int size)
    {
        for (int start = 0, end; start < line.Count; start = end)
        {
            string face = line[start].Face;
            end = start + 1;
            while (end < line.Count && string.Equals(line[end].Face, face, StringComparison.Ordinal))
            {
                end++;
            }

            int index = fonts.FindIndex(f => string.Equals(f.Tag, face, StringComparison.Ordinal));
            if (index < 0)
            {
                index = fonts.Count;
                fonts.Add(new Face(face, RawFont.Script(face)));
            }

            var (font, characters) = (fonts[index].Font, fonts[index].Characters);
            var stretch = line[start..end];
            if (face.Length == 0)
            {
                page.Append(CultureInfo.InvariantCulture, $"BT /F1 {size} Tf {x:0.##} {y:0.##} Td <");
                foreach (var rune in stretch.SelectMany(piece => piece.Text.EnumerateRunes()))
                {
                    ushort glyph = font.Glyph(rune);
                    Record(characters, glyph, rune.ToString());
                    page.Append(CultureInfo.InvariantCulture, $"{glyph:X4}");
                }

                page.Append("> Tj ET\n");
                x += stretch.Sum(piece => piece.Width) * size / 1000.0;
                continue;
            }

            page.Append(CultureInfo.InvariantCulture, $"/Span << /ActualText {Hex(string.Concat(stretch.Select(piece => piece.Text)))} >> BDC BT /F{index + 1} {size} Tf\n");
            foreach (var glyph in stretch.SelectMany(piece => piece.Glyphs!))
            {
                double scale = (double)size / font.UnitsPerEm;
                Record(characters, glyph.Id, glyph.Text);
                page.Append(CultureInfo.InvariantCulture, $"1 0 0 1 {x + (glyph.X * scale):0.##} {y + (glyph.Y * scale):0.##} Tm <{glyph.Id:X4}> Tj\n");
                x += glyph.Advance * scale;
            }

            page.Append("ET EMC\n");
        }
    }

    private static void Record(SortedDictionary<ushort, string> characters, ushort glyph, string text)
    {
        if (!characters.TryGetValue(glyph, out var known) || known.Length == 0)
        {
            characters[glyph] = text;
        }
    }

    /// <summary>Greedy wrap at spaces. A word wider than the line breaks between its pieces, so nothing is clipped.</summary>
    private static List<List<Piece>> Wrap(string text, string language, int size, double width)
    {
        var space = Latin(" ");
        var lines = new List<List<Piece>>();
        foreach (var paragraph in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = new List<Piece>();
            double used = 0;
            bool Fits(double more) => (used + more) * size / 1000.0 <= width;

            void Break()
            {
                lines.Add(line);
                line = [];
                used = 0;
            }

            void Add(Piece piece)
            {
                line.Add(piece);
                used += piece.Width;
            }

            foreach (var word in paragraph.Split(' '))
            {
                var pieces = Pieces(word, language);
                // Chinese, Japanese and Thai may break inside a word, so only their first part must fit.
                var together = pieces.Exists(piece => piece.Face is "zh-Hans" or "zh-Hant" or "ja" or "th") ? pieces.Take(1) : pieces;
                if (line.Count > 0 && !Fits(space.Width + together.Sum(piece => piece.Width)))
                {
                    Break();
                }

                if (line.Count > 0)
                {
                    Add(space);
                }

                foreach (var piece in pieces)
                {
                    // A Latin part wider than the whole line breaks between characters.
                    var parts = piece.Face.Length == 0 && piece.Width * size / 1000.0 > width
                        ? piece.Text.EnumerateRunes().Select(rune => Latin(rune.ToString()))
                        : [piece];
                    foreach (var part in parts)
                    {
                        if (line.Count > 0 && !Fits(part.Width))
                        {
                            Break();
                        }

                        Add(part);
                    }
                }
            }

            Break();
        }

        return lines;
    }

    private static List<Piece> Pieces(string word, string language)
    {
        var pieces = new List<Piece>();
        var part = new StringBuilder();
        bool latin = true;

        void Flush()
        {
            if (part.Length == 0)
            {
                return;
            }

            string run = part.ToString();
            part.Clear();
            if (latin)
            {
                pieces.Add(Latin(run));
                return;
            }

            if (!RawShapedText.TryGet(run, language, out var face, out var shaped))
            {
                // Fails with the character that has no glyph, or with the run that was never shaped.
                run.EnumerateRunes().ToList().ForEach(rune => RawFont.Default.Glyph(rune));
                throw new InvalidOperationException($"The PDF writer has no shaped text for '{run}'.");
            }

            var font = RawFont.Script(face);
            pieces.AddRange(shaped.Select(s => new Piece(face, s.Text, s.Glyphs, s.Glyphs.Sum(g => g.Advance) * 1000.0 / font.UnitsPerEm)));
        }

        foreach (var rune in word.EnumerateRunes())
        {
            bool covered = RawFont.Default.Covers(rune);
            if (covered != latin)
            {
                Flush();
                latin = covered;
            }

            part.Append(rune.ToString());
        }

        Flush();
        return pieces;
    }

    private static Piece Latin(string text)
        => new(string.Empty, text, null, text.EnumerateRunes().Sum(rune => RawFont.Default.Width(RawFont.Default.Glyph(rune))));

    private static string ToUnicode(SortedDictionary<ushort, string> characters)
    {
        var map = new StringBuilder("/CIDInit /ProcSet findresource begin 12 dict begin begincmap\n")
            .Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def /CMapName /Adobe-Identity-UCS def /CMapType 2 def\n")
            .Append("1 begincodespacerange <0000> <FFFF> endcodespacerange\n");
        foreach (var chunk in characters.Where(pair => pair.Value.Length > 0).Chunk(100))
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

        pdf.Write(Ascii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R /Info 3 0 R /ID [<{id}> <{id}>] >>\nstartxref\n{xref}\n%%EOF\n"));
        return pdf.ToArray();
    }

    private sealed record Face(string Tag, RawFont Font)
    {
        internal SortedDictionary<ushort, string> Characters { get; } = [];
    }

    // Glyphs are null for a Latin part, which maps one character to one glyph.
    private sealed record Piece(string Face, string Text, IReadOnlyList<RawGlyph>? Glyphs, double Width);
}
