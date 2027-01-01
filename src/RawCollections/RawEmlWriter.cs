using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Zipper.Emails;

namespace Zipper.RawCollections;

/// <summary>
/// One physical copy of a logical message (#1837). Separate from <see cref="EmailSerializer"/>,
/// whose Standard output keeps one attachment and unencoded headers and must not change.
/// </summary>
internal static class RawEmlWriter
{
    /// <param name="recipient">The owner of an inbound copy. Null for the sender's copy, which has no delivery trace.</param>
    /// <param name="receivingOffset">The recipient's offset at delivery.</param>
    /// <param name="threading">Write In-Reply-To and References when the message quotes a parent.</param>
    internal static byte[] Write(
        RawMessage message,
        RawPerson? recipient,
        TimeSpan receivingOffset,
        bool threading,
        IReadOnlyList<(string FileName, byte[] Content)> attachments,
        MimeRealismOptions? realism = null)
    {
        realism ??= MimeRealismOptions.Disabled;
        var eml = new StringBuilder();
        if (recipient is not null)
        {
            string domain = recipient.Address[(recipient.Address.IndexOf('@', StringComparison.Ordinal) + 1)..];
            Header(eml, "Received", $"from mail.{domain} by mx.{domain} for <{Address(recipient.Address)}>; {Date(message.Delivered.ToOffset(receivingOffset))}");
        }

        Header(eml, "From", Mailbox(message.From));
        Header(eml, "To", string.Join(",\r\n ", message.To.Select(Mailbox)));
        eml.Append("Subject: ").Append(Rfc2047Helper.EncodeSubject(Safe(message.Subject))).Append("\r\n");
        Header(eml, "Date", Date(message.Sent));
        Header(eml, "Message-ID", $"<{Safe(message.Id)}>");
        if (threading && message.Quoted is { } parent)
        {
            Header(eml, "In-Reply-To", $"<{Safe(parent.Id)}>");
            Header(eml, "References", References(message));
        }

        Header(eml, "MIME-Version", "1.0");

        string body = message.Body;
        if (message.Quoted is { } quoted)
        {
            body += FormattableString.Invariant($"\r\n\r\nOn {Date(quoted.Sent)}, {quoted.From.Name} wrote:\r\n> ")
                + quoted.Body.ReplaceLineEndings("\r\n> ");
        }

        body = body.ReplaceLineEndings("\r\n");
        if (attachments.Count == 0)
        {
            Body(eml, message.Id, body, realism);
            return Encoding.UTF8.GetBytes(eml.ToString());
        }

        string boundary = Boundary(message.Id);
        Header(eml, "Content-Type", $"multipart/mixed; boundary=\"{boundary}\"");
        eml.Append("\r\n--").Append(boundary).Append("\r\n");
        Body(eml, message.Id, body, realism);
        foreach (var (name, content) in attachments)
        {
            eml.Append("--").Append(boundary).Append("\r\n");
            Part(eml, ContentType(name), name, content);
        }

        eml.Append("--").Append(boundary).Append("--\r\n");
        return Encoding.UTF8.GetBytes(eml.ToString());
    }

    /// <summary>Every ancestor, oldest first.</summary>
    internal static string References(RawMessage message)
        => string.Join(' ', Ancestors(message).Select(ancestor => $"<{Safe(ancestor.Id)}>"));

    internal static IEnumerable<RawMessage> Ancestors(RawMessage message)
        => message.Quoted is { } parent ? Ancestors(parent).Append(parent) : [];

    // Derived from the message, so that every replay and copy uses the same separator.
    private static string Boundary(string id)
        => "----=_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)), 0, 16);

    private static void Body(StringBuilder eml, string id, string body, MimeRealismOptions realism)
    {
        if (!realism.MultipartAlternative)
        {
            Text(eml, "text/plain; charset=utf-8", body, realism);
            return;
        }

        string boundary = Boundary(id + "/alternative");
        Header(eml, "Content-Type", $"multipart/alternative; boundary=\"{boundary}\"");
        eml.Append("\r\n--").Append(boundary).Append("\r\n");
        Text(eml, "text/plain; charset=utf-8", body, realism);
        eml.Append("--").Append(boundary).Append("\r\n");
        string html = System.Net.WebUtility.HtmlEncode(body).Replace("\r\n", "<br>\r\n", StringComparison.Ordinal);
        Text(eml, "text/html; charset=utf-8", $"<html><body><p>{html}</p></body></html>", realism);
        eml.Append("--").Append(boundary).Append("--\r\n");
    }

    private static void Text(StringBuilder eml, string type, string text, MimeRealismOptions realism)
    {
        if (!realism.QuotedPrintableBody)
        {
            Part(eml, type, null, Encoding.UTF8.GetBytes(text));
            return;
        }

        Header(eml, "Content-Type", type);
        Header(eml, "Content-Transfer-Encoding", "quoted-printable");
        eml.Append("\r\n").Append(QuotedPrintableHelper.Encode(text)).Append("\r\n");
    }

    private static void Part(StringBuilder eml, string type, string? fileName, byte[] content)
    {
        Header(eml, "Content-Type", type);
        Header(eml, "Content-Transfer-Encoding", "base64");
        if (fileName is not null)
        {
            // RFC 2231 keeps names that are not plain ASCII.
            string safe = Safe(fileName);
            bool plain = !Rfc2047Helper.ContainsNonAscii(safe) && safe.IndexOfAny(['"', '\\']) < 0;
            Header(eml, "Content-Disposition", "attachment;\r\n " + (plain ? $"filename=\"{safe}\"" : "filename*=utf-8''" + Uri.EscapeDataString(safe)));
        }

        eml.Append("\r\n").Append(Convert.ToBase64String(content, Base64FormattingOptions.InsertLineBreaks)).Append("\r\n");
    }

    private static void Header(StringBuilder eml, string name, string value)
        => eml.Append(name).Append(": ").Append(value).Append("\r\n");

    private static string Safe(string value)
        => value.Any(char.IsControl) ? throw new ArgumentException($"A mail header must not contain control characters: '{value}'.") : value;

    private static string Address(string address)
        => Rfc2047Helper.ContainsNonAscii(Safe(address)) || address.IndexOfAny([' ', '<', '>', ',']) >= 0
            ? throw new ArgumentException($"Invalid mail address '{address}'.")
            : address;

    private static string Mailbox(RawPerson person)
    {
        string name = Safe(person.Name);
        string display = Rfc2047Helper.ContainsNonAscii(name)
            ? Rfc2047Helper.EncodeSubject(name)
            : "\"" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        return $"{display} <{Address(person.Address)}>";
    }

    private static string Date(DateTimeOffset at)
        => at.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture)
            + at.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", string.Empty, StringComparison.Ordinal);

    internal static string ContentType(string fileName) => Path.GetExtension(fileName) switch
    {
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".odt" => "application/vnd.oasis.opendocument.text",
        ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
        ".odp" => "application/vnd.oasis.opendocument.presentation",
        var extension => ContentTypeHelper.GetContentTypeForExtension(extension),
    };
}
