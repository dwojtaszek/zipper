using System.Buffers;
using System.Text;

namespace Zipper.Emails;

/// <summary>
/// Encodes body text into MIME Quoted-Printable transfer encoding per RFC 2045.
/// </summary>
internal static class QuotedPrintableHelper
{
    private const int MaxLineLength = 76;
    private const int StackBufferLimit = 256;
    private const string HexDigits = "0123456789ABCDEF";

    /// <summary>
    /// Encodes a UTF-8 text into Quoted-Printable representation with soft line breaks.
    /// </summary>
    public static string Encode(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length * 2);
        var remaining = text.AsSpan();
        Span<byte> stackBytes = stackalloc byte[StackBufferLimit];

        while (true)
        {
            int lfIndex = remaining.IndexOf('\n');
            bool hasMoreLines = lfIndex >= 0;
            ReadOnlySpan<char> line;
            if (hasMoreLines)
            {
                line = lfIndex > 0 && remaining[lfIndex - 1] == '\r'
                    ? remaining[..(lfIndex - 1)]
                    : remaining[..lfIndex];
                remaining = remaining[(lfIndex + 1)..];
            }
            else
            {
                line = remaining;
            }

            EncodeLine(line, sb, stackBytes);

            if (!hasMoreLines)
            {
                break;
            }

            sb.Append("\r\n");
        }

        return sb.ToString();
    }

    private static void EncodeLine(ReadOnlySpan<char> line, StringBuilder sb, Span<byte> stackBytes)
    {
        if (line.IsEmpty)
        {
            return;
        }

        int maxByteCount = Encoding.UTF8.GetMaxByteCount(line.Length);
        byte[]? rented = null;
        try
        {
            Span<byte> buffer = maxByteCount <= stackBytes.Length
                ? stackBytes
                : (rented = ArrayPool<byte>.Shared.Rent(maxByteCount));

            int byteCount = Encoding.UTF8.GetBytes(line, buffer);
            EncodeLineBytes(buffer[..byteCount], sb);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static void EncodeLineBytes(ReadOnlySpan<byte> lineBytes, StringBuilder sb)
    {
        int currentLineLength = 0;

        for (int i = 0; i < lineBytes.Length; i++)
        {
            byte b = lineBytes[i];
            bool encodeByte = ShouldEncodeByte(b, i == lineBytes.Length - 1, currentLineLength);
            int tokenLength = encodeByte ? 3 : 1;

            // If adding token would exceed MaxLineLength (allowing 1 char for soft break '='), insert soft break
            if (currentLineLength + tokenLength > MaxLineLength - 1)
            {
                sb.Append("=\r\n");
                currentLineLength = 0;
            }

            if (encodeByte)
            {
                sb.Append('=');
                sb.Append(HexDigits[b >> 4]);
                sb.Append(HexDigits[b & 0x0F]);
            }
            else
            {
                sb.Append((char)b);
            }

            currentLineLength += tokenLength;
        }
    }

    private static bool ShouldEncodeByte(byte b, bool isLastByte, int currentLineLength)
    {
        // Safe ASCII: printable characters except '='
        if (b is >= 33 and <= 126 and not 61)
        {
            return false;
        }

        // Space or Tab: trailing whitespace at end of line or right before a soft break must be encoded per RFC 2045
        if (b is 32 or 9)
        {
            return isLastByte || currentLineLength + 1 >= MaxLineLength - 1;
        }

        return true;
    }
}
