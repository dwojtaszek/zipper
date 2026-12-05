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

            if (field.AsSpan().IndexOfAny(CsvSpecialChars) >= 0)
            {
                destination.Append('"');
                destination.Append(field.Replace("\"", "\"\"", StringComparison.Ordinal));
                destination.Append('"');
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

    private static string EscapeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }

        if (field.AsSpan().IndexOfAny(CsvSpecialChars) >= 0)
        {
            return $"\"{field.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return field;
    }
}
