using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Zipper.Emails;

/// <summary>
/// Raw Collection mail (#1837): every attachment in order, encoded headers and an optional delivery
/// trace. Standard callers never come here, so their bytes stay as they were.
/// </summary>
internal static partial class EmailSerializer
{
    /// <param name="email">Addresses arrive formatted; the subject arrives as plain text.</param>
    /// <param name="received">The delivery trace of an inbound copy, or null for the sender's copy.</param>
    /// <param name="realism">Only multipart/alternative and quoted-printable text apply.</param>
    internal static byte[] ToRawEml(Email email, string? received, MimeRealismOptions realism)
    {
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(realism);
        string id = Safe(email.MessageId!);
        var eml = new StringBuilder();
        if (received is not null)
        {
            Header(eml, "Received", Safe(received));
        }

        Header(eml, "From", email.From);
        Header(eml, "To", email.To);
        eml.Append("Subject: ").Append(Rfc2047Helper.EncodeSubject(Safe(email.Subject))).Append("\r\n");
        var sent = TimeZoneSpread.ToZoned(email);
        Header(eml, "Date", NumericOffsetDate(sent));
        Header(eml, "Message-ID", EnsureAngleBrackets(id));
        if (email.InReplyTo is { } parent)
        {
            Header(eml, "In-Reply-To", EnsureAngleBrackets(Safe(parent)));
            Header(eml, "References", Safe(email.References!));
        }

        Header(eml, "MIME-Version", "1.0");

        string body = email.Body.ReplaceLineEndings("\r\n");
        var attachments = email.Attachments ?? [];
        if (attachments.Count == 0)
        {
            RawBody(eml, id, body, realism);
            return EncodeStringBuilderUtf8(eml);
        }

        string boundary = RawBoundary(id);
        Header(eml, "Content-Type", $"multipart/mixed; boundary=\"{boundary}\"");
        eml.Append("\r\n--").Append(boundary).Append("\r\n");
        RawBody(eml, id, body, realism);
        foreach (var attachment in attachments)
        {
            eml.Append("--").Append(boundary).Append("\r\n");
            RawPart(eml, GetContentType(attachment), attachment.FileName, attachment.Content);
        }

        eml.Append("--").Append(boundary).Append("--\r\n");
        return EncodeStringBuilderUtf8(eml);
    }

    /// <summary>A date with a numeric offset without a colon, as RFC 5322 writes it.</summary>
    internal static string NumericOffsetDate(DateTimeOffset at)
        => at.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture)
            + at.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", string.Empty, StringComparison.Ordinal);

    // Derived from the message, so that every replay and copy uses the same separator.
    private static string RawBoundary(string id)
        => "----=_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)), 0, 16);

    private static void RawBody(StringBuilder eml, string id, string body, MimeRealismOptions realism)
    {
        if (!realism.MultipartAlternative)
        {
            RawText(eml, "text/plain; charset=utf-8", body, realism);
            return;
        }

        string boundary = RawBoundary(id + "/alternative");
        Header(eml, "Content-Type", $"multipart/alternative; boundary=\"{boundary}\"");
        eml.Append("\r\n--").Append(boundary).Append("\r\n");
        RawText(eml, "text/plain; charset=utf-8", body, realism);
        eml.Append("--").Append(boundary).Append("\r\n");
        string html = System.Net.WebUtility.HtmlEncode(body).Replace("\r\n", "<br>\r\n", StringComparison.Ordinal);
        RawText(eml, "text/html; charset=utf-8", $"<html><body><p>{html}</p></body></html>", realism);
        eml.Append("--").Append(boundary).Append("--\r\n");
    }

    private static void RawText(StringBuilder eml, string type, string text, MimeRealismOptions realism)
    {
        if (!realism.QuotedPrintableBody)
        {
            RawPart(eml, type, null, Encoding.UTF8.GetBytes(text));
            return;
        }

        Header(eml, "Content-Type", type);
        Header(eml, "Content-Transfer-Encoding", "quoted-printable");
        eml.Append("\r\n").Append(QuotedPrintableHelper.Encode(text)).Append("\r\n");
    }

    private static void RawPart(StringBuilder eml, string type, string? fileName, byte[] content)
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

        eml.Append("\r\n");
        AppendBase64Content(eml, content);
        eml.Append("\r\n");
    }

    private static void Header(StringBuilder eml, string name, string value)
        => eml.Append(name).Append(": ").Append(value).Append("\r\n");

    internal static string Safe(string value)
        => value.Any(char.IsControl)
            ? throw new ArgumentException($"A mail header must not contain control characters: '{value}'.")
            : value;
}
