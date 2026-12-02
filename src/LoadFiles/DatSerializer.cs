using System.Buffers;
using System.Text;

namespace Zipper.LoadFiles;

/// <summary>
/// Renders <see cref="LoadFileRecord"/> instances to standard DAT (Concordance) format
/// (ASCII 20 column delimiter, ASCII 254 quote delimiter by default).
/// Field values are quote-wrapped, the quote character is doubled when it appears in a
/// value, and embedded newlines are replaced with the configured newline delimiter.
/// </summary>
internal sealed class DatSerializer : ILoadFileSerializer
{
    private readonly char columnDelimiter;
    private readonly char quoteDelimiter;
    private readonly bool hasQuote;
    private readonly string newlineDelimiter;
    private readonly SearchValues<char> escapeChars;
    private readonly bool needsEscapeScan;
    private readonly bool supportsFastUtf8;
    private readonly byte utf8ColDelim;
    private readonly byte utf8Quote0;
    private readonly byte utf8Quote1;
    private readonly int utf8QuoteLen;
    private readonly bool quoteIsAscii;
    private readonly bool hasNewlineDelim;

    public DatSerializer(char columnDelimiter = '\x14', char quoteDelimiter = '\xfe', string newlineDelimiter = "\xae")
    {
        this.columnDelimiter = columnDelimiter;
        this.quoteDelimiter = quoteDelimiter;
        this.hasQuote = quoteDelimiter != '\0';
        this.newlineDelimiter = newlineDelimiter;
        (this.escapeChars, this.needsEscapeScan) = BuildEscapeSearchValues(this.hasQuote, this.quoteDelimiter, this.newlineDelimiter);
        this.hasNewlineDelim = !string.IsNullOrEmpty(this.newlineDelimiter);
        this.supportsFastUtf8 = InitFastUtf8(this.columnDelimiter, this.hasQuote, this.quoteDelimiter, out this.utf8ColDelim, out this.utf8Quote0, out this.utf8Quote1, out this.utf8QuoteLen, out this.quoteIsAscii);
    }

    public DatSerializer(FileGenerationRequest request)
    {
        // Mirror the defensive fallbacks the legacy writer used so unset delimiters
        // cannot throw or drift from historical output.
        this.columnDelimiter = !string.IsNullOrEmpty(request.Delimiters.ColumnDelimiter)
            ? request.Delimiters.ColumnDelimiter[0]
            : '\x14';
        this.hasQuote = !string.IsNullOrEmpty(request.Delimiters.QuoteDelimiter);
        this.quoteDelimiter = this.hasQuote ? request.Delimiters.QuoteDelimiter[0] : '\xfe';
        this.newlineDelimiter = request.Delimiters.NewlineDelimiter;
        (this.escapeChars, this.needsEscapeScan) = BuildEscapeSearchValues(this.hasQuote, this.quoteDelimiter, this.newlineDelimiter);
        this.hasNewlineDelim = !string.IsNullOrEmpty(this.newlineDelimiter);
        this.supportsFastUtf8 = InitFastUtf8(this.columnDelimiter, this.hasQuote, this.quoteDelimiter, out this.utf8ColDelim, out this.utf8Quote0, out this.utf8Quote1, out this.utf8QuoteLen, out this.quoteIsAscii);
    }

    private static bool InitFastUtf8(
        char colDelim,
        bool hasQuote,
        char quoteDelim,
        out byte utf8Col,
        out byte q0,
        out byte q1,
        out int qLen,
        out bool qAscii)
    {
        utf8Col = 0;
        q0 = 0;
        q1 = 0;
        qLen = 0;
        qAscii = false;

        if (colDelim >= 128)
        {
            return false;
        }

        utf8Col = (byte)colDelim;
        if (!hasQuote)
        {
            return true;
        }

        Span<byte> buf = stackalloc byte[4];
        int written = Encoding.UTF8.GetBytes(System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref quoteDelim, 1), buf);
        if (written > 2)
        {
            return false;
        }

        q0 = buf[0];
        q1 = written == 2 ? buf[1] : (byte)0;
        qLen = written;
        qAscii = quoteDelim < 128;
        return true;
    }

    private static (SearchValues<char> Values, bool Enabled) BuildEscapeSearchValues(bool hasQuote, char quoteDelim, string newlineDelim)
    {
        bool hasNewline = !string.IsNullOrEmpty(newlineDelim);
        if (hasQuote && hasNewline)
        {
            return (SearchValues.Create([quoteDelim, '\r', '\n']), true);
        }

        if (hasQuote)
        {
            return (SearchValues.Create([quoteDelim]), true);
        }

        if (hasNewline)
        {
            return (SearchValues.Create(['\r', '\n']), true);
        }

        return (SearchValues.Create(ReadOnlySpan<char>.Empty), false);
    }

    public string FormatName => "DAT";

    public string FileExtension => ".dat";

    public string RenderHeader(IReadOnlyList<string> columns)
    {
        var sb = new StringBuilder(columns.Count * 16);
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(this.columnDelimiter);
            }

            this.AppendField(sb, columns[i]);
        }

        return sb.ToString();
    }

    public string RenderRecord(LoadFileRecord record)
    {
        var sb = new StringBuilder(record.Columns.Count * 24);
        this.RenderRecordTo(record, sb);
        return sb.ToString();
    }

    public void RenderRecordTo(LoadFileRecord record, StringBuilder destination)
    {
        int colCount = record.Columns.Count;
        var values = record.Values;
        int valCount = values.Count;
        for (int i = 0; i < colCount; i++)
        {
            if (i > 0)
            {
                destination.Append(this.columnDelimiter);
            }

            var value = i < valCount ? values[i] : string.Empty;
            this.AppendField(destination, value);
        }
    }

    public bool TryRenderRecordUtf8(LoadFileRecord record, Span<byte> destination, out int bytesWritten)
    {
        if (!this.supportsFastUtf8)
        {
            bytesWritten = 0;
            return false;
        }

        int colCount = record.Columns.Count;
        var values = record.Values;
        int valCount = values.Count;
        int pos = 0;
        int len = destination.Length;
        byte colDelim = this.utf8ColDelim;
        int qLen = this.utf8QuoteLen;
        byte q0 = this.utf8Quote0;
        byte q1 = this.utf8Quote1;
        bool checkAsciiQuote = this.quoteIsAscii;
        bool checkNewlines = this.hasNewlineDelim;

        for (int i = 0; i < colCount; i++)
        {
            if (i > 0)
            {
                if (pos >= len)
                {
                    bytesWritten = 0;
                    return false;
                }

                destination[pos++] = colDelim;
            }

            if (qLen > 0)
            {
                if (pos + qLen > len)
                {
                    bytesWritten = 0;
                    return false;
                }

                destination[pos++] = q0;
                if (qLen == 2)
                {
                    destination[pos++] = q1;
                }
            }

            var value = i < valCount ? values[i] : string.Empty;
            if (!string.IsNullOrEmpty(value))
            {
                if (pos + value.Length > len)
                {
                    bytesWritten = 0;
                    return false;
                }

                var target = destination.Slice(pos, value.Length);
                if (System.Text.Ascii.FromUtf16(value.AsSpan(), target, out int written) != OperationStatus.Done)
                {
                    bytesWritten = 0;
                    return false;
                }

                if (checkAsciiQuote && target.IndexOf(q0) >= 0)
                {
                    bytesWritten = 0;
                    return false;
                }

                pos += written;
            }

            if (qLen > 0)
            {
                if (pos + qLen > len)
                {
                    bytesWritten = 0;
                    return false;
                }

                destination[pos++] = q0;
                if (qLen == 2)
                {
                    destination[pos++] = q1;
                }
            }
        }

        if (checkNewlines && destination.Slice(0, pos).IndexOfAny((byte)'\r', (byte)'\n') >= 0)
        {
            bytesWritten = 0;
            return false;
        }

        bytesWritten = pos;
        return true;
    }

    public bool TryRenderRecordTo(LoadFileRecord record, Span<char> destination, out int charsWritten)
    {
        int colCount = record.Columns.Count;
        var values = record.Values;
        int valCount = values.Count;
        int pos = 0;
        int len = destination.Length;
        char colDelim = this.columnDelimiter;
        bool quote = this.hasQuote;
        char quoteChar = this.quoteDelimiter;
        bool escapeScan = this.needsEscapeScan;

        for (int i = 0; i < colCount; i++)
        {
            if (i > 0)
            {
                if (pos >= len)
                {
                    charsWritten = 0;
                    return false;
                }

                destination[pos++] = colDelim;
            }

            if (quote)
            {
                if (pos >= len)
                {
                    charsWritten = 0;
                    return false;
                }

                destination[pos++] = quoteChar;
            }

            var value = i < valCount ? values[i] : string.Empty;
            if (!string.IsNullOrEmpty(value))
            {
                var span = value.AsSpan();
                if (!escapeScan || span.IndexOfAny(this.escapeChars) < 0)
                {
                    if (pos + span.Length > len)
                    {
                        charsWritten = 0;
                        return false;
                    }

                    span.CopyTo(destination.Slice(pos));
                    pos += span.Length;
                }
                else
                {
                    if (!this.TryAppendEscaped(destination, ref pos, span))
                    {
                        charsWritten = 0;
                        return false;
                    }
                }
            }

            if (quote)
            {
                if (pos >= len)
                {
                    charsWritten = 0;
                    return false;
                }

                destination[pos++] = quoteChar;
            }
        }

        charsWritten = pos;
        return true;
    }

    private bool TryAppendEscaped(Span<char> destination, ref int pos, ReadOnlySpan<char> span)
    {
        bool replaceNewlines = !string.IsNullOrEmpty(this.newlineDelimiter);
        int i = 0;
        while (i < span.Length)
        {
            int next = span.Slice(i).IndexOfAny(this.escapeChars);
            if (next < 0)
            {
                var tail = span.Slice(i);
                if (pos + tail.Length > destination.Length)
                {
                    return false;
                }

                tail.CopyTo(destination.Slice(pos));
                pos += tail.Length;
                return true;
            }

            if (next > 0)
            {
                if (pos + next > destination.Length)
                {
                    return false;
                }

                span.Slice(i, next).CopyTo(destination.Slice(pos));
                pos += next;
            }

            int idx = i + next;
            char c = span[idx];
            if (this.hasQuote && c == this.quoteDelimiter)
            {
                if (pos + 2 > destination.Length)
                {
                    return false;
                }

                destination[pos++] = this.quoteDelimiter;
                destination[pos++] = this.quoteDelimiter;
                i = idx + 1;
            }
            else if (replaceNewlines && c == '\r')
            {
                var nl = this.newlineDelimiter.AsSpan();
                if (pos + nl.Length > destination.Length)
                {
                    return false;
                }

                nl.CopyTo(destination.Slice(pos));
                pos += nl.Length;
                i = idx + 1 < span.Length && span[idx + 1] == '\n' ? idx + 2 : idx + 1;
            }
            else if (replaceNewlines && c == '\n')
            {
                var nl = this.newlineDelimiter.AsSpan();
                if (pos + nl.Length > destination.Length)
                {
                    return false;
                }

                nl.CopyTo(destination.Slice(pos));
                pos += nl.Length;
                i = idx + 1;
            }
            else
            {
                if (pos + 1 > destination.Length)
                {
                    return false;
                }

                destination[pos++] = c;
                i = idx + 1;
            }
        }

        return true;
    }

    private void AppendField(StringBuilder sb, string value)
    {
        if (this.hasQuote)
        {
            sb.Append(this.quoteDelimiter);
        }

        if (!string.IsNullOrEmpty(value))
        {
            var span = value.AsSpan();
            if (!this.needsEscapeScan || span.IndexOfAny(this.escapeChars) < 0)
            {
                sb.Append(value);
            }
            else
            {
                this.AppendEscaped(sb, span);
            }
        }

        if (this.hasQuote)
        {
            sb.Append(this.quoteDelimiter);
        }
    }

    private void AppendEscaped(StringBuilder sb, ReadOnlySpan<char> span)
    {
        bool replaceNewlines = !string.IsNullOrEmpty(this.newlineDelimiter);
        int i = 0;
        while (i < span.Length)
        {
            int next = span.Slice(i).IndexOfAny(this.escapeChars);
            if (next < 0)
            {
                sb.Append(span.Slice(i));
                break;
            }

            if (next > 0)
            {
                sb.Append(span.Slice(i, next));
            }

            i = this.AppendEscapeChar(sb, span, i + next, replaceNewlines);
        }
    }

    private int AppendEscapeChar(StringBuilder sb, ReadOnlySpan<char> span, int index, bool replaceNewlines)
    {
        char c = span[index];
        if (this.hasQuote && c == this.quoteDelimiter)
        {
            sb.Append(this.quoteDelimiter).Append(this.quoteDelimiter);
            return index + 1;
        }

        if (replaceNewlines && c == '\r')
        {
            sb.Append(this.newlineDelimiter);
            return index + 1 < span.Length && span[index + 1] == '\n' ? index + 2 : index + 1;
        }

        if (replaceNewlines && c == '\n')
        {
            sb.Append(this.newlineDelimiter);
            return index + 1;
        }

        sb.Append(c);
        return index + 1;
    }
}
