using System.Buffers;
using System.Text;

namespace Zipper.LoadFiles;

/// <summary>
/// Renders <see cref="LoadFileRecord"/> instances to OPT (Opticon) format: a fixed
/// positional comma-separated layout with no header row and no quoting. Each record carries
/// the seven Opticon fields in order; empty reserved fields are rendered as empty columns.
/// </summary>
internal sealed class OptSerializer : ILoadFileSerializer
{
    public string FormatName => "OPT";

    public string FileExtension => ".opt";

    public string RenderHeader(IReadOnlyList<string> columns) => string.Empty;

    public string RenderRecord(LoadFileRecord record)
    {
        var sb = new StringBuilder(64);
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

            var value = values[i];
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (value.Contains(',', StringComparison.Ordinal))
            {
                destination.Append(value.Replace(",", ";", StringComparison.Ordinal));
            }
            else
            {
                destination.Append(value);
            }
        }
    }

    public bool TryRenderRecordTo(LoadFileRecord record, Span<char> destination, out int charsWritten)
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
                    charsWritten = 0;
                    return false;
                }

                destination[pos++] = ',';
            }

            if (i >= valCount)
            {
                continue;
            }

            var value = valueArray is not null ? valueArray[i] : values[i];
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (pos + value.Length > len)
            {
                charsWritten = 0;
                return false;
            }

            var target = destination.Slice(pos, value.Length);
            value.AsSpan().CopyTo(target);
            if (target.IndexOf(',') >= 0)
            {
                target.Replace(',', ';');
            }

            pos += value.Length;
        }

        charsWritten = pos;
        return true;
    }

    public bool TryRenderRecordUtf8(LoadFileRecord record, Span<byte> destination, out int bytesWritten)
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

            var value = valueArray is not null ? valueArray[i] : values[i];
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (pos + value.Length > len)
            {
                bytesWritten = 0;
                return false;
            }

            var target = destination.Slice(pos, value.Length);
            if (Ascii.FromUtf16(value.AsSpan(), target, out int written) != OperationStatus.Done)
            {
                bytesWritten = 0;
                return false;
            }

            if (target.IndexOf((byte)',') >= 0)
            {
                target.Replace((byte)',', (byte)';');
            }

            pos += written;
        }

        bytesWritten = pos;
        return true;
    }
}
