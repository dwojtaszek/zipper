using System.Text;

namespace Zipper.Validation;

/// <summary>
/// Shared DAT line parser. Centralizes the delimiter-aware field splitter so
/// that post-generation validators and manifest comparison do not each carry
/// their own copy of the same parsing loop.
/// </summary>
public static class DatLineParser
{
    /// <summary>
    /// Splits a single DAT / Concordance line into fields, honouring the
    /// configured column delimiter and quote delimiter.
    /// </summary>
    public static List<string> Parse(string line, char colDelim, char quoteDelim)
    {
        ArgumentNullException.ThrowIfNull(line);
        var fields = new List<string>();
        var span = line.AsSpan();
        int i = 0;
        StringBuilder? sb = null;

        while (true)
        {
            if (TryScanSimpleQuotedField(span, i, colDelim, quoteDelim, out int start, out int length, out int nextIndex))
            {
                fields.Add(length == 0 ? string.Empty : span.Slice(start, length).ToString());
                if (nextIndex < 0)
                {
                    break;
                }

                i = nextIndex;
                continue;
            }

            fields.Add(ParseFallbackField(span, ref i, colDelim, quoteDelim, ref sb));
            if (i >= span.Length)
            {
                break;
            }

            i++;
        }

        return fields;
    }

    /// <summary>
    /// Fast-path scan for a cleanly quoted field containing no escaped doubled quotes.
    /// Sets <paramref name="nextIndex"/> to -1 when the field terminates at end-of-line.
    /// </summary>
    internal static bool TryScanSimpleQuotedField(
        ReadOnlySpan<char> span,
        int fieldStart,
        char colDelim,
        char quoteDelim,
        out int contentStart,
        out int contentLength,
        out int nextIndex)
    {
        contentStart = 0;
        contentLength = 0;
        nextIndex = -1;

        if (quoteDelim == '\0' || fieldStart >= span.Length || span[fieldStart] != quoteDelim)
        {
            return false;
        }

        int start = fieldStart + 1;
        int relClose = span.Slice(start).IndexOf(quoteDelim);
        if (relClose < 0)
        {
            return false;
        }

        int closePos = start + relClose;
        int afterClose = closePos + 1;
        if (afterClose < span.Length && span[afterClose] != colDelim)
        {
            return false;
        }

        contentStart = start;
        contentLength = closePos - start;
        nextIndex = afterClose < span.Length ? afterClose + 1 : -1;
        return true;
    }

    /// <summary>
    /// Scans a non-simple field without allocating, reporting whether it is plain unquoted text.
    /// Leaves <paramref name="index"/> on the terminating delimiter or at <c>span.Length</c>.
    /// </summary>
    internal static bool ScanFallbackField(ReadOnlySpan<char> span, ref int index, char colDelim, char quoteDelim)
    {
        bool inQuotes = false;
        bool simpleUnquoted = true;
        int len = span.Length;

        while (index < len)
        {
            char c = span[index];
            if (quoteDelim != '\0' && c == quoteDelim)
            {
                simpleUnquoted = false;
                if (inQuotes && index + 1 < len && span[index + 1] == quoteDelim)
                {
                    index += 2;
                    continue;
                }

                inQuotes = !inQuotes;
                index++;
            }
            else if (c == colDelim && !inQuotes)
            {
                break;
            }
            else
            {
                index++;
            }
        }

        return simpleUnquoted;
    }

    private static string ParseFallbackField(
        ReadOnlySpan<char> span,
        ref int index,
        char colDelim,
        char quoteDelim,
        ref StringBuilder? sb)
    {
        int fieldStart = index;
        bool simpleUnquoted = ScanFallbackField(span, ref index, colDelim, quoteDelim);
        if (simpleUnquoted)
        {
            return index == fieldStart ? string.Empty : span.Slice(fieldStart, index - fieldStart).ToString();
        }

        sb ??= new StringBuilder();
        sb.Clear();
        UnescapeQuotedSlice(span.Slice(fieldStart, index - fieldStart), quoteDelim, sb);
        return sb.ToString();
    }

    private static void UnescapeQuotedSlice(ReadOnlySpan<char> slice, char quoteDelim, StringBuilder sb)
    {
        bool inQuotes = false;
        int i = 0;
        while (i < slice.Length)
        {
            char c = slice[i];
            if (quoteDelim != '\0' && c == quoteDelim)
            {
                if (inQuotes && i + 1 < slice.Length && slice[i + 1] == quoteDelim)
                {
                    sb.Append(quoteDelim);
                    i += 2;
                    continue;
                }

                inQuotes = !inQuotes;
                i++;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
    }
}
