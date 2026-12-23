using System.Globalization;
using System.Text;
using Zipper.Emails;

namespace Zipper.AnswerKey;

internal static class AnswerKeyContent
{
    internal const string WordTerm = "heliotrope";
    internal const string WordDecoy = "heliotropes";
    internal const string PhraseTerm = "amber lantern";
    internal const string PhraseDecoy = "lantern amber";
    internal const string PhraseTermJson = "\"amber lantern\"";
    internal const string ExtraBodyWord = "qindarka";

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

    internal static string AttachmentExtractedText(long contentIndex, string fileName, string originalSubject)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"Attachment {fileName} for document {contentIndex:D8} subject {originalSubject}.");

    internal static string? PlantedBodyFragment(int seed, long documentCount, int duplicateRate, long originalRecordNumber)
    {
        int ordinal = AnswerKeyPlanner.OriginalOrdinalInBlock(
            seed, documentCount, duplicateRate, originalRecordNumber);
        return (ordinal % 4) switch
        {
            0 => WordTerm,
            1 => WordDecoy,
            2 => PhraseTerm,
            3 => PhraseDecoy,
            _ => null,
        };
    }

    internal static Email PlantSearchTerms(Email email, string? fragment)
    {
        if (string.IsNullOrEmpty(fragment))
        {
            return email;
        }

        return email with { Body = string.IsNullOrEmpty(email.Body) ? fragment : email.Body + "\n" + fragment };
    }

    internal static Email ApplyNearMiss(Email email, AnswerKeyNearMissKind kind, long recordNumber)
    {
        return kind switch
        {
            AnswerKeyNearMissKind.BodyWord => email with
            {
                Body = string.IsNullOrEmpty(email.Body)
                    ? ExtraBodyWord
                    : email.Body + " " + ExtraBodyWord,
            },
            AnswerKeyNearMissKind.SubjectCase => email with { Subject = ToggleFirstLetter(email.Subject) },
            AnswerKeyNearMissKind.SentSecond => email with { SentDate = email.SentDate.AddSeconds(1) },
            AnswerKeyNearMissKind.Recipient => email with
            {
                To = EmailFactory.GenerateEmailAddress(checked((int)recordNumber), "nearmiss"),
            },
            AnswerKeyNearMissKind.Bcc => email with
            {
                Bcc = EmailFactory.GenerateEmailAddress(checked((int)recordNumber), "bccnearmiss"),
            },
            _ => email,
        };
    }

    internal static EmailAttachment VaryAttachment(EmailAttachment? original, long contentIndex, string originalSubject)
    {
        if (original is null)
        {
            const string fileName = "nearmiss.txt";
            var text = AttachmentExtractedText(contentIndex, fileName, originalSubject) + " " + ExtraBodyWord;
            return new EmailAttachment
            {
                FileName = fileName,
                Content = ToUtf8(text),
                ContentType = "text/plain",
            };
        }

        var variedName = "nearmiss-" + original.FileName;
        var variedText = AttachmentExtractedText(contentIndex, variedName, originalSubject) + " " + ExtraBodyWord;
        return new EmailAttachment
        {
            FileName = variedName,
            Content = ToUtf8(variedText),
            ContentType = "text/plain",
        };
    }

    internal static EmailAttachment WithOriginalSubject(EmailAttachment attachment, long contentIndex, string originalSubject)
    {
        var text = AttachmentExtractedText(contentIndex, attachment.FileName, originalSubject);
        return new EmailAttachment
        {
            FileName = attachment.FileName,
            Content = ToUtf8(text),
            ContentType = "text/plain",
        };
    }

    internal static long OriginalRecordNumber(AnswerKeyRecordPlan record)
        => record.OriginalRecordNumber
            ?? record.ResemblesRecordNumber
            ?? record.RecordNumber;

    private static string ToggleFirstLetter(string subject)
    {
        if (string.IsNullOrEmpty(subject))
        {
            return "X";
        }

        char first = subject[0];
        char toggled = char.IsUpper(first) ? char.ToLowerInvariant(first) : char.ToUpperInvariant(first);
        if (toggled == first)
        {
            return "X" + subject;
        }

        return toggled + subject[1..];
    }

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
