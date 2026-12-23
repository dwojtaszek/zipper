using System.Globalization;

namespace Zipper.ShapeCapture;

/// <summary>
/// Pure function of Seed, record number, and column index (REQ-288), matching the Answer Key
/// per-record content plan so <c>--record-indexes</c> replays the same cells.
/// </summary>
internal static class SyntheticCell
{
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Lower = "abcdefghjkmnpqrstuvwxyz";
    private const string Digits = "0123456789";
    private const string Punct = "-_./";

    internal static string Create(int seed, long recordNumber, int columnIndex, ShapeColumn column, bool forceEmpty)
    {
        ArgumentNullException.ThrowIfNull(column);

        if (forceEmpty)
        {
            return string.Empty;
        }

        if (column.EmptyRate > 0
            && column.Role is not ColumnRole.Identity
            && Mix(seed, recordNumber, columnIndex, 0x9E3779B97F4A7C15UL) % 10000 < (ulong)Math.Round(column.EmptyRate * 10000, MidpointRounding.AwayFromZero))
        {
            return string.Empty;
        }

        int length = ChooseLength(seed, recordNumber, columnIndex, column);
        if (length <= 0)
        {
            return string.Empty;
        }

        var pattern = column.Shapes.Count > 0 ? column.Shapes[0].Pattern : "A{1}";
        var chars = new char[length];
        int written = 0;
        var rng = new SplitMix64(Mix(seed, recordNumber, columnIndex, 0xBF58476D1CE4E5B9UL));

        foreach (var (cls, run) in ParsePattern(pattern))
        {
            for (int i = 0; i < run && written < length; i++)
            {
                chars[written++] = NextChar(ref rng, cls, recordNumber, written);
            }
        }

        while (written < length)
        {
            chars[written] = NextChar(ref rng, 'A', recordNumber, written);
            written++;
        }

        if (column.Role == ColumnRole.Identity)
        {
            StampRecordNumber(chars, recordNumber);
        }

        return new string(chars);
    }

    private static int ChooseLength(int seed, long recordNumber, int columnIndex, ShapeColumn column)
    {
        if (column.LengthMin == column.LengthMax)
        {
            return column.LengthMax;
        }

        int min = Math.Max(0, column.LengthMin);
        int max = Math.Max(min, column.LengthMax);
        if (max == min)
        {
            return min;
        }

        var span = (ulong)(max - min + 1);
        return min + (int)(Mix(seed, recordNumber, columnIndex, 0x94D049BB133111EBUL) % span);
    }

    private static IEnumerable<(char Class, int Run)> ParsePattern(string pattern)
    {
        int i = 0;
        while (i < pattern.Length)
        {
            char cls = pattern[i++];
            int run = 1;
            if (i < pattern.Length && pattern[i] == '{')
            {
                int close = pattern.IndexOf('}', i + 1);
                if (close > i
                    && int.TryParse(pattern.AsSpan(i + 1, close - i - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                    && parsed > 0)
                {
                    run = parsed;
                    i = close + 1;
                }
            }

            yield return (cls, run);
        }
    }

    private static char NextChar(ref SplitMix64 rng, char cls, long recordNumber, int offset)
    {
        return cls switch
        {
            'A' => Upper[(int)(rng.Next() % (ulong)Upper.Length)],
            'a' => Lower[(int)(rng.Next() % (ulong)Lower.Length)],
            '0' => Digits[(int)((rng.Next() + (ulong)recordNumber + (ulong)offset) % (ulong)Digits.Length)],
            's' => ' ',
            'p' => Punct[(int)(rng.Next() % (ulong)Punct.Length)],
            'c' => ' ',
            _ => 'X',
        };
    }

    private static void StampRecordNumber(char[] chars, long recordNumber)
    {
        var stamp = recordNumber.ToString("D8", CultureInfo.InvariantCulture);
        int start = Math.Max(0, chars.Length - stamp.Length);
        for (int i = 0; i < stamp.Length && start + i < chars.Length; i++)
        {
            chars[start + i] = stamp[i];
        }
    }

    internal static ulong Mix(int seed, long recordNumber, int columnIndex, ulong salt)
    {
        unchecked
        {
            ulong z = (uint)seed;
            z ^= (ulong)recordNumber * 0xD6E8FEB866D0A1E5UL;
            z ^= (ulong)(uint)columnIndex * 0xA24BAED4963EE407UL;
            z ^= salt;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    private struct SplitMix64
    {
        private ulong state;

        internal SplitMix64(ulong state) => this.state = state == 0 ? 0x9E3779B97F4A7C15UL : state;

        internal ulong Next()
        {
            unchecked
            {
                this.state += 0x9E3779B97F4A7C15UL;
                ulong z = this.state;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }
    }
}
