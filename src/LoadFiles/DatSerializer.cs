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

    public DatSerializer(char columnDelimiter = '\x14', char quoteDelimiter = '\xfe', string newlineDelimiter = "\xae")
    {
        this.columnDelimiter = columnDelimiter;
        this.quoteDelimiter = quoteDelimiter;
        this.hasQuote = quoteDelimiter != '\0';
        this.newlineDelimiter = newlineDelimiter;
        (this.escapeChars, this.needsEscapeScan) = BuildEscapeSearchValues(this.hasQuote, this.quoteDelimiter, this.newlineDelimiter);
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

            i += next;
            char c = span[i];
            if (this.hasQuote && c == this.quoteDelimiter)
            {
                sb.Append(this.quoteDelimiter);
                sb.Append(this.quoteDelimiter);
                i++;
            }
            else if (replaceNewlines && c == '\r')
            {
                if (i + 1 < span.Length && span[i + 1] == '\n')
                {
                    i += 2;
                }
                else
                {
                    i++;
                }

                sb.Append(this.newlineDelimiter);
            }
            else if (replaceNewlines && c == '\n')
            {
                sb.Append(this.newlineDelimiter);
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
