using System.Globalization;
using System.Text;
using static System.FormattableString;

namespace RawPdf;

// Single-page feasibility fixture. Glyph positions come from the managed renderer.
internal sealed class ShapedPage
{
    private readonly List<byte[]> objects = [];
    private readonly StringBuilder fonts = new();
    private readonly StringBuilder content = new();

    internal void Add(string path, string text, IReadOnlyList<(ushort Id, float X, float Y)> glyphs, int baseline)
    {
        var metrics = File.ReadLines(path + ".metrics").Select(line => line.Split(' ')).ToArray();
        string name = metrics[0][0];
        var boxes = metrics.Skip(1).Select(values => values.Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray())
            .ToDictionary(row => row[0]);
        int fontFile = AddStream(File.ReadAllBytes(path), true);
        int descriptor = AddObject(Invariant($"<< /Type /FontDescriptor /FontName /{name} /Flags 4 /FontBBox [{string.Join(' ', metrics[0].Skip(1))}] /ItalicAngle 0 /Ascent 1000 /Descent -500 /CapHeight 700 /StemV 80 /FontFile2 {fontFile} 0 R >>"));
        var widths = new StringBuilder();
        var mappings = new Dictionary<ushort, string>();
        // Logical clusters for the two ligatures in this fixed corpus.
        string[] logical = text switch
        {
            "हिन्दी" => ["ह", "ि", "न्", "द", "ी"],
            "தமிழ்" => ["த", "ம", "ி", "ழ்"],
            _ => text.EnumerateRunes().Select(r => r.ToString()).ToArray(),
        };
        if (logical.Length != glyphs.Count || !string.Equals(string.Concat(logical), text, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Unreviewed glyph mapping");
        }

        string resource = Invariant($"F{fontFile}");
        content.AppendLine(Invariant($"/Span << /ActualText <FEFF{Hex(text)}> >> BDC BT /{resource} 16 Tf"));
        float origin = glyphs[0].Y + boxes[glyphs[0].Id][2];
        for (int i = 0; i < glyphs.Count; i++)
        {
            var (id, x, y) = glyphs[i];
            int[] box = boxes[id];
            if (mappings.TryAdd(id, logical[i]))
            {
                widths.Append(Invariant($"{id} [{box[3]}] "));
            }
            else if (!string.Equals(mappings[id], logical[i], StringComparison.Ordinal))
            {
                throw new InvalidDataException("Ambiguous glyph mapping");
            }

            double left = 25 + ((x - box[1]) * 0.016);
            double bottom = baseline + ((origin - y - box[2]) * 0.016);
            content.AppendLine(Invariant($"1 0 0 1 {left:F4} {bottom:F4} Tm <{id:X4}> Tj"));
        }

        content.AppendLine("ET EMC");
        var cmap = new StringBuilder("/CIDInit /ProcSet findresource begin 12 dict begin begincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def /CMapName /RawUnicode def /CMapType 2 def\n1 begincodespacerange <0000> <FFFF> endcodespacerange\n");
        cmap.AppendLine(Invariant($"{mappings.Count} beginbfchar"));
        foreach (var (id, value) in mappings)
        {
            cmap.AppendLine(Invariant($"<{id:X4}> <{Hex(value)}>"));
        }

        cmap.AppendLine("endbfchar endcmap CMapName currentdict /CMap defineresource pop end end");
        int unicode = AddStream(Encoding.ASCII.GetBytes(cmap.ToString().ReplaceLineEndings("\n")));
        int cid = AddObject(Invariant($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{name} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor {descriptor} 0 R /CIDToGIDMap /Identity /W [{widths}] >>"));
        int type0 = AddObject(Invariant($"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H /DescendantFonts [{cid} 0 R] /ToUnicode {unicode} 0 R >>"));
        fonts.Append(Invariant($"/{resource} {type0} 0 R "));
    }

    private static string Hex(string value) => Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(value));

    private int AddObject(string value)
    {
        objects.Add(Encoding.ASCII.GetBytes(value));
        return objects.Count;
    }

    private int AddStream(byte[] bytes, bool font = false)
    {
        string extra = font ? Invariant($" /Length1 {bytes.Length}") : "";
        byte[] prefix = Encoding.ASCII.GetBytes(Invariant($"<< /Length {bytes.Length}{extra} >>\nstream\n"));
        objects.Add([.. prefix, .. bytes, .. "\nendstream"u8]);
        return objects.Count;
    }

    internal void Write()
    {
        int stream = AddStream(Encoding.ASCII.GetBytes(content.ToString().ReplaceLineEndings("\n")));
        int pages = AddObject(Invariant($"<< /Type /Pages /Count 1 /Kids [{objects.Count + 2} 0 R] >>"));
        AddObject(Invariant($"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Resources << /Font << {fonts} >> >> /Contents {stream} 0 R >>"));
        int catalog = AddObject(Invariant($"<< /Type /Catalog /Lang (mul) /Pages {pages} 0 R >>"));
        int info = AddObject("<< /Author (Maya Chen) /CreationDate (D:20240308143000+05'30') >>");
        using var output = File.Open("shaped.pdf", FileMode.CreateNew);
        void Put(string value) => output.Write(Encoding.ASCII.GetBytes(value));
        Put("%PDF-1.7\n");
        var xref = new StringBuilder(Invariant($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n"));
        for (int i = 0; i < objects.Count; i++)
        {
            xref.Append(Invariant($"{output.Position:D10} 00000 n \n"));
            Put(Invariant($"{i + 1} 0 obj\n"));
            output.Write(objects[i]);
            Put("\nendobj\n");
        }

        Put(Invariant($"{xref}trailer << /Size {objects.Count + 1} /Root {catalog} 0 R /Info {info} 0 R >>\nstartxref\n{output.Position}\n%%EOF\n"));
    }
}
