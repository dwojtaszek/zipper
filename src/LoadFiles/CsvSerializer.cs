using System.Buffers;
using System.Text;

namespace Zipper.LoadFiles;

/// <summary>
/// Renders <see cref="LoadFileRecord"/> instances to CSV (RFC 4180): comma-separated, with
/// header and field values quoted only when they contain a comma, quote, or newline.
/// </summary>
internal sealed class CsvSerializer : ILoadFileSerializer
{
    private static readonly SearchValues<char> CsvSpecialChars = SearchValues.Create([',', '"', '\r', '\n']);
    private static readonly SearchValues<byte> CsvSpecialBytes = SearchValues.Create([(byte)',', (byte)'"', (byte)'\r', (byte)'\n']);

    public string FormatName => "CSV";

    public string FileExtension => ".csv";

    public string RenderHeader(IReadOnlyList<string> columns) => string.Join(",", columns.Select(EscapeCsvField));

    public string RenderRecord(LoadFileRecord record)
    {
        var sb = new StringBuilder(record.Columns.Count * 20);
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
                destination.Append(',');
            }

            if (i >= valCount)
            {
                continue;
            }

            var field = values[i];
            if (string.IsNullOrEmpty(field))
            {
                continue;
            }

            var span = field.AsSpan();
            if (span.IndexOfAny(CsvSpecialChars) >= 0)
            {
                AppendEscapedCsvField(destination, span);
            }
            else
            {
                destination.Append(field);
            }
        }
    }

    public bool TryRenderRecordUtf8(LoadFileRecord record, Span<byte> destination, out int bytesWritten)
        => TryRenderCommaSeparatedAsciiUtf8(record, destination, replaceCommasWithSemicolons: false, out bytesWritten);

    internal static bool TryRenderCommaSeparatedAsciiUtf8(
        LoadFileRecord record,
        Span<byte> destination,
        bool replaceCommasWithSemicolons,
        out int bytesWritten)
    {
        int colCount = record.Columns.Count;
        var values = record.Values;
        var valueArray = values as string[];
        int valCount = valueArray is not null ? valueArray.Length : values.Count;
        int pos = 0;
        int len = destination.Length;

        for (int i = 0; i < colCount; i++)
        {
            if (i > 0)
            {
                if (pos >= len)
                {
                    bytesWritten = 0;
                    return false;
                }

                destination[pos++] = (byte)',';
            }

            if (i >= valCount)
            {
                continue;
            }

            var field = valueArray is not null ? valueArray[i] : values[i];
            if (string.IsNullOrEmpty(field))
            {
                continue;
            }

            if (pos + field.Length > len)
            {
                bytesWritten = 0;
                return false;
            }

            var target = destination.Slice(pos, field.Length);
            if (Ascii.FromUtf16(field.AsSpan(), target, out int written) != OperationStatus.Done)
            {
                bytesWritten = 0;
                return false;
            }

            if (replaceCommasWithSemicolons)
            {
                if (target.IndexOf((byte)',') >= 0)
                {
                    target.Replace((byte)',', (byte)';');
                }
            }
            else if (target.IndexOfAny(CsvSpecialBytes) >= 0)
            {
                bytesWritten = 0;
                return false;
            }

            pos += written;
        }

        bytesWritten = pos;
        return true;
    }

    private static void AppendEscapedCsvField(StringBuilder destination, ReadOnlySpan<char> span)
    {
        destination.Append('"');
        while (true)
        {
            int quoteIdx = span.IndexOf('"');
            if (quoteIdx < 0)
            {
                destination.Append(span);
                break;
            }

            destination.Append(span[..quoteIdx]);
            destination.Append("\"\"");
            span = span[(quoteIdx + 1)..];
        }

        destination.Append('"');
    }

    private static string EscapeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }

        var span = field.AsSpan();
        if (span.IndexOfAny(CsvSpecialChars) >= 0)
        {
            var sb = new StringBuilder(span.Length + 4);
            AppendEscapedCsvField(sb, span);
            return sb.ToString();
        }

        return field;
    }
}
