using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace Zipper.RawCollections;

/// <summary>The embedded TrueType font: character mapping, widths and per-document subsetting.</summary>
internal sealed class RawFont
{
    private static readonly Lazy<RawFont> NotoSans = new(() => new RawFont("raw-fonts/NotoSans-LGC.ttf"));

    private static readonly ConcurrentDictionary<string, RawFont> Scripts = new(StringComparer.Ordinal);

    private readonly Dictionary<string, byte[]> _tables = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ushort> _glyphs = [];
    private readonly int[] _offsets;

    private RawFont(string resource)
    {
        using var stream = typeof(RawFont).Assembly.GetManifestResourceStream(resource)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var file = buffer.ToArray();
        for (int i = 0; i < U16(file, 4); i++)
        {
            int record = 12 + (16 * i);
            _tables[Encoding.ASCII.GetString(file, record, 4)] = file[(int)U32(file, record + 8)..(int)(U32(file, record + 8) + U32(file, record + 12))];
        }

        var head = _tables["head"];
        var loca = _tables["loca"];
        bool longOffsets = U16(head, 50) == 1;
        _offsets = [.. Enumerable.Range(0, U16(_tables["maxp"], 4) + 1)
            .Select(i => longOffsets ? (int)U32(loca, 4 * i) : 2 * U16(loca, 2 * i))];
        UnitsPerEm = U16(head, 18);
        MapCharacters(_tables["cmap"]);
    }

    internal static RawFont Default => NotoSans.Value;

    /// <summary>The subset for one shaped language.</summary>
    internal static RawFont Script(string tag)
        => Scripts.GetOrAdd(tag, static key => new RawFont($"raw-fonts/{key}.ttf"));

    internal int UnitsPerEm { get; }

    internal int Ascent => Scale((short)U16(_tables["hhea"], 4));

    internal int Descent => Scale((short)U16(_tables["hhea"], 6));

    internal IEnumerable<int> BoundingBox => new[] { 36, 38, 40, 42 }.Select(at => Scale((short)U16(_tables["head"], at)));

    internal bool Covers(Rune rune) => _glyphs.ContainsKey(rune.Value);

    /// <summary>Fails rather than drawing a missing glyph: wrong evidence is worse than none.</summary>
    internal ushort Glyph(Rune rune)
        => _glyphs.TryGetValue(rune.Value, out ushort glyph)
            ? glyph
            : throw new InvalidOperationException($"The PDF font has no glyph for U+{rune.Value:X4}.");

    /// <summary>Advance width in thousandths of an em.</summary>
    internal int Width(ushort glyph)
        => Scale(U16(_tables["hmtx"], 4 * Math.Min(glyph, U16(_tables["hhea"], 34) - 1)));

    /// <summary>A font with outlines for the used glyphs only. Glyph ids do not change.</summary>
    internal byte[] Subset(IEnumerable<ushort> used)
    {
        var glyf = _tables["glyf"];
        var keep = new SortedSet<ushort> { 0 };
        var pending = new Stack<ushort>(used);
        while (pending.TryPop(out ushort glyph))
        {
            if (!keep.Add(glyph) || _offsets[glyph + 1] == _offsets[glyph] || (short)U16(glyf, _offsets[glyph]) >= 0)
            {
                continue;
            }

            // A composite glyph draws other glyphs, which must stay too.
            int at = _offsets[glyph] + 10;
            ushort flags;
            do
            {
                flags = U16(glyf, at);
                pending.Push(U16(glyf, at + 2));
                at += 4 + ((flags & 1) != 0 ? 4 : 2) + ((flags & 8) != 0 ? 2 : (flags & 64) != 0 ? 4 : (flags & 128) != 0 ? 8 : 0);
            }
            while ((flags & 32) != 0);
        }

        using var outlines = new MemoryStream();
        var loca = new byte[4 * _offsets.Length];
        for (int glyph = 0; glyph < _offsets.Length - 1; glyph++)
        {
            if (keep.Contains((ushort)glyph))
            {
                outlines.Write(glyf, _offsets[glyph], _offsets[glyph + 1] - _offsets[glyph]);
                outlines.Write(new byte[(int)((4 - (outlines.Length % 4)) % 4)]);
            }

            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(4 * (glyph + 1)), (uint)outlines.Length);
        }

        var head = (byte[])_tables["head"].Clone();
        head.AsSpan(8, 4).Clear();
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(50), 1);
        return Assemble([("glyf", outlines.ToArray()), ("head", head), ("hhea", _tables["hhea"]), ("hmtx", _tables["hmtx"]), ("loca", loca), ("maxp", _tables["maxp"])]);
    }

    private static byte[] Assemble(IReadOnlyList<(string Tag, byte[] Data)> tables)
    {
        int offset = 12 + (16 * tables.Count);
        var file = new byte[offset + tables.Sum(table => (table.Data.Length + 3) & ~3)];
        int power = (int)Math.Log2(tables.Count);
        BinaryPrimitives.WriteUInt32BigEndian(file, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(4), (ushort)tables.Count);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(6), (ushort)(16 << power));
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(8), (ushort)power);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(10), (ushort)((16 * tables.Count) - (16 << power)));
        int headAt = 0;
        for (int i = 0; i < tables.Count; i++)
        {
            var (tag, data) = tables[i];
            data.CopyTo(file, offset);
            var record = file.AsSpan(12 + (16 * i), 16);
            Encoding.ASCII.GetBytes(tag, record);
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], Checksum(file.AsSpan(offset, (data.Length + 3) & ~3)));
            BinaryPrimitives.WriteUInt32BigEndian(record[8..], (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)data.Length);
            headAt = string.Equals(tag, "head", StringComparison.Ordinal) ? offset : headAt;
            offset += (data.Length + 3) & ~3;
        }

        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(headAt + 8), unchecked(0xB1B0AFBA - Checksum(file)));
        return file;
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data[i..]));
        }

        return sum;
    }

    // Format 4 covers the Basic Multilingual Plane, which holds every script in this font.
    private void MapCharacters(byte[] cmap)
    {
        int table = Enumerable.Range(0, U16(cmap, 2))
            .Select(i => 4 + (8 * i))
            .Where(record => U16(cmap, record) == 3 && U16(cmap, record + 2) == 1)
            .Select(record => (int)U32(cmap, record + 4))
            .First();
        int segments = U16(cmap, table + 6) / 2;
        int ends = table + 14;
        int starts = ends + (2 * segments) + 2;
        int deltas = starts + (2 * segments);
        int ranges = deltas + (2 * segments);
        for (int i = 0; i < segments; i++)
        {
            for (int code = U16(cmap, starts + (2 * i)); code <= U16(cmap, ends + (2 * i)) && code != 0xFFFF; code++)
            {
                int range = U16(cmap, ranges + (2 * i));
                int glyph = range == 0
                    ? code
                    : U16(cmap, ranges + (2 * i) + range + (2 * (code - U16(cmap, starts + (2 * i)))));
                if (range == 0 || glyph != 0)
                {
                    glyph = (glyph + U16(cmap, deltas + (2 * i))) & 0xFFFF;
                }

                if (glyph != 0)
                {
                    _glyphs[code] = (ushort)glyph;
                }
            }
        }
    }

    private int Scale(int units) => units * 1000 / UnitsPerEm;

    private static ushort U16(byte[] data, int at) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));

    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
}
