using System.Globalization;
using System.Text;

namespace Zipper.AnswerKey;

internal static class PdfAnswerKeyEncoder
{
    private const int PageWidth = 612;
    private const int PageHeight = 792;
    private const int FontSize = 12;
    private const int LineHeight = 14;
    private const int LeftMargin = 72;
    private const int TopMargin = 720;
    private const int BottomMargin = 72;
    private const int MaxLineChars = 90;

    internal static string ToWinAnsiText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var chars = new char[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            chars[i] = c switch
            {
                '\u2022' => '*',
                '\n' or '\r' or '\t' => c,
                >= ' ' and <= '~' => c,
                _ => '?',
            };
        }

        return new string(chars);
    }

    internal static string Normalize(string text)
        => string.Join(' ', ToWinAnsiText(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static byte[] Encode(string text)
    {
        var lines = WrapLines(text ?? string.Empty);
        int linesPerPage = Math.Max(1, (TopMargin - BottomMargin) / LineHeight);
        var pages = new List<List<string>>();
        for (int i = 0; i < lines.Count; i += linesPerPage)
        {
            pages.Add(lines.GetRange(i, Math.Min(linesPerPage, lines.Count - i)));
        }

        if (pages.Count == 0)
        {
            pages.Add([string.Empty]);
        }

        var objects = new List<byte[]>();
        int pagesObjectNumber = 2;
        int firstPageObjectNumber = 3;
        int fontObjectNumber = firstPageObjectNumber + (pages.Count * 2);

        objects.Add(Obj(1, "<< /Type /Catalog /Pages 2 0 R >>"));

        var kids = new StringBuilder();
        kids.Append("<< /Type /Pages /Kids [");
        for (int i = 0; i < pages.Count; i++)
        {
            if (i > 0)
            {
                kids.Append(' ');
            }

            kids.Append((firstPageObjectNumber + (i * 2)).ToString(CultureInfo.InvariantCulture)).Append(" 0 R");
        }

        kids.Append("] /Count ").Append(pages.Count.ToString(CultureInfo.InvariantCulture)).Append(" >>");
        objects.Add(Obj(pagesObjectNumber, kids.ToString()));

        for (int i = 0; i < pages.Count; i++)
        {
            int pageObjectNumber = firstPageObjectNumber + (i * 2);
            int contentObjectNumber = pageObjectNumber + 1;
            objects.Add(Obj(
                pageObjectNumber,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Contents {contentObjectNumber} 0 R /Resources << /Font << /F1 {fontObjectNumber} 0 R >> >> >>")));
            objects.Add(StreamObj(contentObjectNumber, PageContent(pages[i])));
        }

        objects.Add(Obj(fontObjectNumber, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));

        using var output = new MemoryStream();
        output.Write("%PDF-1.4\n"u8);
        var offsets = new List<long>(objects.Count);
        foreach (var obj in objects)
        {
            offsets.Add(output.Position);
            output.Write(obj);
        }

        long xrefPosition = output.Position;
        var xref = new StringBuilder();
        xref.Append("xref\n0 ").Append((objects.Count + 1).ToString(CultureInfo.InvariantCulture)).Append('\n');
        xref.Append("0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            xref.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        xref.Append("trailer << /Size ").Append((objects.Count + 1).ToString(CultureInfo.InvariantCulture))
            .Append(" /Root 1 0 R >>\nstartxref\n")
            .Append(xrefPosition.ToString(CultureInfo.InvariantCulture))
            .Append("\n%%EOF\n");
        output.Write(Encoding.ASCII.GetBytes(xref.ToString()));
        return output.ToArray();
    }

    private static List<string> WrapLines(string text)
    {
        var result = new List<string>();
        foreach (var paragraph in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (paragraph.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            var words = paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var line = new StringBuilder();
            foreach (var word in words)
            {
                if (line.Length == 0)
                {
                    line.Append(word);
                    continue;
                }

                if (line.Length + 1 + word.Length > MaxLineChars)
                {
                    result.Add(line.ToString());
                    line.Clear();
                    line.Append(word);
                }
                else
                {
                    line.Append(' ').Append(word);
                }
            }

            if (line.Length > 0)
            {
                result.Add(line.ToString());
            }
        }

        return result;
    }

    private static byte[] PageContent(IReadOnlyList<string> lines)
    {
        var content = new StringBuilder();
        content.Append("BT\n/F1 ").Append(FontSize.ToString(CultureInfo.InvariantCulture)).Append(" Tf\n")
            .Append(LeftMargin.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(TopMargin.ToString(CultureInfo.InvariantCulture)).Append(" Td\n");
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                content.Append("0 -").Append(LineHeight.ToString(CultureInfo.InvariantCulture)).Append(" Td\n");
            }

            content.Append('(').Append(EscapePdfString(lines[i])).Append(") Tj\n");
        }

        content.Append("ET\n");
        return Encoding.ASCII.GetBytes(content.ToString());
    }

    private static string EscapePdfString(string line)
    {
        var builder = new StringBuilder(line.Length);
        foreach (char c in line)
        {
            byte b = MapWinAnsi(c);
            switch (b)
            {
                case (byte)'\\':
                    builder.Append("\\\\");
                    break;
                case (byte)'(':
                    builder.Append("\\(");
                    break;
                case (byte)')':
                    builder.Append("\\)");
                    break;
                default:
                    if (b < 32 || b > 126)
                    {
                        builder.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
                    }
                    else
                    {
                        builder.Append((char)b);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    private static byte MapWinAnsi(char c) => c switch
    {
        >= ' ' and <= '~' => (byte)c,
        _ => (byte)'?',
    };

    private static byte[] Obj(int number, string body)
        => Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{number} 0 obj\n{body}\nendobj\n"));

    private static byte[] StreamObj(int number, byte[] stream)
    {
        var header = Encoding.ASCII.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"{number} 0 obj\n<< /Length {stream.Length} >>\nstream\n"));
        var footer = "\nendstream\nendobj\n"u8;
        var combined = new byte[header.Length + stream.Length + footer.Length];
        header.CopyTo(combined, 0);
        stream.CopyTo(combined, header.Length);
        footer.CopyTo(combined.AsSpan(header.Length + stream.Length));
        return combined;
    }
}
