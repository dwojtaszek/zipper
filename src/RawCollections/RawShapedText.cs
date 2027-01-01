using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Zipper.RawCollections;

/// <summary>A positioned glyph in font units. <c>Text</c> is empty after the first glyph of a cluster.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RawGlyph(ushort Id, int Advance, int X, int Y, string Text);

/// <summary>A stretch of shaped text that a line may not break.</summary>
internal sealed record RawShapedPiece(string Text, IReadOnlyList<RawGlyph> Glyphs);

/// <summary>
/// CJK, Thai and Indic runs of the authored corpus, shaped with HarfBuzz by tests/raw-pdf/build_fonts.py
/// so that the runtime stays managed (#1849). Text outside the corpus is not in the table.
/// </summary>
internal static class RawShapedText
{
    private static readonly Lazy<FrozenDictionary<string, FrozenDictionary<string, RawShapedPiece[]>>> Table = new(Load);

    /// <summary>Looks in the document language first: Chinese and Japanese draw the same characters differently.</summary>
    internal static bool TryGet(
        string run, string language, [NotNullWhen(true)] out string? face, [NotNullWhen(true)] out RawShapedPiece[]? pieces)
    {
        if (Table.Value.TryGetValue(language, out var own) && own.TryGetValue(run, out pieces))
        {
            face = language;
            return true;
        }

        foreach (var (tag, runs) in Table.Value.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (runs.TryGetValue(run, out pieces))
            {
                face = tag;
                return true;
            }
        }

        (face, pieces) = (null, null);
        return false;
    }

    private static FrozenDictionary<string, FrozenDictionary<string, RawShapedPiece[]>> Load()
    {
        using var stream = typeof(RawShapedText).Assembly.GetManifestResourceStream("raw-fonts/shaped.json")!;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateObject().ToFrozenDictionary(
            face => face.Name,
            face => face.Value.EnumerateObject().ToFrozenDictionary(
                run => run.Name,
                run => run.Value.EnumerateArray().Select(piece => new RawShapedPiece(
                    piece[0].GetString()!,
                    [.. piece[1].EnumerateArray().Select(g => new RawGlyph(
                        g[0].GetUInt16(), g[1].GetInt32(), g[2].GetInt32(), g[3].GetInt32(), g[4].GetString()!))])).ToArray(),
                StringComparer.Ordinal),
            StringComparer.Ordinal);
    }
}
