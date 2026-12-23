using System.Globalization;
using System.Text;
using Zipper.Emails;

namespace Zipper.AnswerKey;

internal static class AnswerKeyContent
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private const string TransportHeader =
        "Received: from mail.example.com (mail.example.com [192.0.2.1]) by mx.example.com with ESMTP id AK; Mon, 15 Jan 2024 12:00:00 +0000\r\n";

    internal static byte[] ApplyCopyKind(byte[] emlBytes, AnswerKeyCopyKind kind)
    {
        return kind switch
        {
            AnswerKeyCopyKind.ExactCopy => emlBytes,
            AnswerKeyCopyKind.TransportHeader => PrependTransportHeader(emlBytes),
            AnswerKeyCopyKind.BodySpacing => emlBytes,
            _ => emlBytes,
        };
    }

    internal static Email ApplyBodySpacing(Email email)
        => email with { Body = InsertBodySpacing(email.Body) };

    internal static string BuildExtractedText(Email email)
    {
        var builder = new StringBuilder();
        builder.Append("From: ").Append(email.From).Append("\r\n");
        builder.Append("To: ").Append(email.To).Append("\r\n");
        if (!string.IsNullOrEmpty(email.Cc))
        {
            builder.Append("Cc: ").Append(email.Cc).Append("\r\n");
        }

        if (!string.IsNullOrEmpty(email.Bcc))
        {
            builder.Append("Bcc: ").Append(email.Bcc).Append("\r\n");
        }

        builder.Append("Subject: ").Append(email.Subject).Append("\r\n");
        builder.Append("Date: ").Append(email.SentDate.ToString("ddd, dd MMM yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture)).Append("\r\n\r\n");
        builder.Append(email.Body);
        return builder.ToString();
    }

    internal static byte[] ToUtf8(string text) => Utf8NoBom.GetBytes(text);

    internal static string AttachmentExtractedText(long contentIndex, string fileName)
        => string.Create(CultureInfo.InvariantCulture, $"Attachment {fileName} for document {contentIndex:D8}.");

    private static byte[] PrependTransportHeader(byte[] emlBytes)
    {
        var headerBytes = Utf8NoBom.GetBytes(TransportHeader);
        var combined = new byte[headerBytes.Length + emlBytes.Length];
        headerBytes.CopyTo(combined, 0);
        emlBytes.CopyTo(combined, headerBytes.Length);
        return combined;
    }

    private static string InsertBodySpacing(string body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return " \t\r\n";
        }

        return body.Replace(" ", " \t ", StringComparison.Ordinal)
            .Replace("\n", "\n \t\n", StringComparison.Ordinal);
    }
}
