using System.Text;

namespace Zipper.ShapeCapture;

/// <summary>
/// Reads a failing delivery (file or directory of Load Files) and builds a Shape File.
/// Values never leave the per-row parser.
/// </summary>
internal static class DeliveryShapeReader
{
    internal const int SniffBytes = 8192;

    internal static bool TryCapture(
        string path,
        string zipperVersion,
        out ShapeFile? shape,
        out string? error)
    {
        shape = null;
        error = null;

        try
        {
            if (Directory.Exists(path))
            {
                var delivery = FindDeliveryFile(path);
                if (delivery is null)
                {
                    error = $"No DAT, CSV, Concordance, or OPT Load File found in '{path}'.";
                    return false;
                }

                path = delivery;
            }

            if (!File.Exists(path))
            {
                error = $"Delivery '{path}' does not exist.";
                return false;
            }

            shape = CaptureFile(path, zipperVersion);
            return true;
        }
        catch (InvalidDataException ex)
        {
            error = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            error = $"Cannot read delivery '{path}': {ex.Message}";
            return false;
        }
    }

    internal static ShapeFile CaptureFile(string path, string zipperVersion)
    {
        var bytes = File.ReadAllBytes(path);
        var (encoding, encodingName, bom, bomLength, invalidUtf8) = DetectEncoding(bytes);
        int payloadOffset = bom ? bomLength : 0;
        int sniffLength = Math.Min(Math.Max(0, bytes.Length - payloadOffset), SniffBytes);
        var sniff = encoding.GetString(bytes, payloadOffset, sniffLength);
        var (format, columnDelimiter, quoteDelimiter) = DetectFormat(path, sniff, bytes);

        var intake = new ShapeIntake();
        if (invalidUtf8)
        {
            intake.AddError(ErrorClasses.InvalidUtf8);
        }

        using var stream = new MemoryStream(bytes, payloadOffset, bytes.Length - payloadOffset, writable: false);
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false);
        DelimitedDeliveryParser.Parse(reader, columnDelimiter, quoteDelimiter, intake);

        int? newlineReplacement = format is "dat" ? 0xAE : null;
        var delimiters = new ShapeDelimiters
        {
            ColumnAscii = columnDelimiter,
            QuoteAscii = quoteDelimiter,
            NewlineReplacementAscii = newlineReplacement,
        };

        return intake.Build(zipperVersion, format, encodingName, bom, delimiters);
    }

    internal static string? FindDeliveryFile(string directory)
    {
        string[] preferred =
        [
            "loadfile.dat",
            "loadfile.csv",
            "loadfile.opt",
        ];
        foreach (var name in preferred)
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        foreach (var nested in new[] { "DATA", "data" })
        {
            var nestedDir = Path.Combine(directory, nested);
            if (Directory.Exists(nestedDir))
            {
                var nestedHit = FindDeliveryFile(nestedDir);
                if (nestedHit is not null)
                {
                    return nestedHit;
                }
            }
        }

        var files = Directory.GetFiles(directory)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var file in files)
        {
            var ext = Path.GetExtension(file);
            if (ext is ".dat" or ".csv" or ".opt" or ".txt")
            {
                return file;
            }
        }

        return null;
    }

    internal static (Encoding Encoding, string Name, bool Bom, int BomLength, bool InvalidUtf8) DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false), "UTF-8", true, 3, false);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return (Encoding.Unicode, "UTF-16", true, 2, false);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode, "UTF-16", true, 2, false);
        }

        bool invalidUtf8 = !IsValidUtf8(bytes);
        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false), "UTF-8", false, 0, invalidUtf8);
    }

    internal static (string Format, char ColumnDelimiter, char? QuoteDelimiter) DetectFormat(string path, string sniff, byte[] raw)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        int dc4 = CountChar(sniff, '\x14');
        int comma = CountChar(sniff, ',');
        int thorn = CountChar(sniff, '\xfe');
        int quote = CountChar(sniff, '"');

        if (ext == ".opt" || (dc4 == 0 && LooksLikeOpt(sniff)))
        {
            return ("opt", ',', null);
        }

        if (dc4 > 0 || ext == ".dat")
        {
            char? quoteDelim = thorn > 0 ? '\xfe' : quote > 0 ? '"' : '\xfe';
            return ("dat", dc4 > 0 ? '\x14' : ',', quoteDelim);
        }

        if (ext == ".csv" || comma >= dc4)
        {
            return ("csv", ',', '"');
        }

        _ = raw;
        return ("dat", '\x14', '\xfe');
    }

    private static bool LooksLikeOpt(string sniff)
    {
        var first = sniff.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(first))
        {
            return false;
        }

        var parts = first.Split(',');
        return parts.Length is 7 or 8 && !parts[0].Contains(' ', StringComparison.Ordinal);
    }

    private static int CountChar(string text, char value)
    {
        int count = 0;
        foreach (var c in text)
        {
            if (c == value)
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsValidUtf8(byte[] bytes)
    {
        try
        {
            _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
