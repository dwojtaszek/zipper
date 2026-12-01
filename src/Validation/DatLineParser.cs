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
        int len = span.Length;
        int i = 0;
        StringBuilder? sb = null;

        while (true)
        {
            if (quoteDelim != '\0' && i < len && span[i] == quoteDelim)
            {
                int start = i + 1;
                int cur = start;
                bool hasEscaped = false;
                bool closed = false;

                while (cur < len)
                {
                    if (span[cur] == quoteDelim)
                    {
                        if (cur + 1 < len && span[cur + 1] == quoteDelim)
                        {
                            hasEscaped = true;
                            cur += 2;
                            continue;
                        }

                        closed = true;
                        break;
                    }

                    cur++;
                }

                if (closed && !hasEscaped && (cur + 1 == len || span[cur + 1] == colDelim))
                {
                    fields.Add(cur == start ? string.Empty : span.Slice(start, cur - start).ToString());
                    if (cur + 1 == len)
                    {
                        break;
                    }

                    i = cur + 2;
                    continue;
                }
            }

            // General fallback for unquoted, partially quoted, or escaped-quote fields
            sb ??= new StringBuilder();
            sb.Clear();
            bool inQuotes = false;
            int fieldStart = i;
            bool simpleUnquoted = true;

            while (i < len)
            {
                char c = span[i];
                if (quoteDelim != '\0' && c == quoteDelim)
                {
                    if (simpleUnquoted)
                    {
                        simpleUnquoted = false;
                        if (i > fieldStart)
                        {
                            sb.Append(span.Slice(fieldStart, i - fieldStart));
                        }
                    }

                    if (inQuotes && i + 1 < len && span[i + 1] == quoteDelim)
                    {
                        sb.Append(quoteDelim);
                        i += 2;
                        continue;
                    }

                    inQuotes = !inQuotes;
                    i++;
                }
                else if (c == colDelim && !inQuotes)
                {
                    break;
                }
                else
                {
                    if (!simpleUnquoted)
                    {
                        sb.Append(c);
                    }

                    i++;
                }
            }

            if (simpleUnquoted)
            {
                fields.Add(i == fieldStart ? string.Empty : span.Slice(fieldStart, i - fieldStart).ToString());
            }
            else
            {
                fields.Add(sb.ToString());
            }

            if (i >= len)
            {
                break;
            }

            // Skip delimiter
            i++;
        }

        return fields;
    }
}
