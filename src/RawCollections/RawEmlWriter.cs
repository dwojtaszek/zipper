using Zipper.Emails;

namespace Zipper.RawCollections;

/// <summary>One physical copy of a logical message (#1837), handed to <see cref="EmailSerializer"/>.</summary>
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
        string? received = null;
        if (recipient is not null)
        {
            string domain = recipient.Address[(recipient.Address.IndexOf('@', StringComparison.Ordinal) + 1)..];
            var delivered = EmailSerializer.NumericOffsetDate(message.Delivered.ToOffset(receivingOffset));
            received = $"from mail.{domain} by mx.{domain} for <{Address(recipient.Address)}>; {delivered}";
        }

        string body = message.Body;
        if (message.Quoted is { } quoted)
        {
            body += FormattableString.Invariant($"\r\n\r\nOn {EmailSerializer.NumericOffsetDate(quoted.Sent)}, {quoted.From.Name} wrote:\r\n> ")
                + quoted.Body.ReplaceLineEndings("\r\n> ");
        }

        var parent = threading ? message.Quoted : null;
        var email = new Email
        {
            From = Mailbox(message.From),
            To = string.Join(",\r\n ", message.To.Select(Mailbox)),
            Subject = message.Subject,
            SentDate = message.Sent.UtcDateTime,
            UtcOffset = message.Sent.Offset,
            MessageId = message.Id,
            InReplyTo = parent?.Id,
            References = parent is null ? null : References(message),
            Body = body,
            Attachments = [.. attachments.Select(a => new EmailAttachment { FileName = a.FileName, Content = a.Content, ContentType = ContentType(a.FileName) })],
        };
        return EmailSerializer.ToRawEml(email, received, realism ?? MimeRealismOptions.Disabled);
    }

    /// <summary>Every ancestor, oldest first.</summary>
    internal static string References(RawMessage message)
        => string.Join(' ', Ancestors(message).Select(ancestor => $"<{EmailSerializer.Safe(ancestor.Id)}>"));

    internal static IEnumerable<RawMessage> Ancestors(RawMessage message)
        => message.Quoted is { } parent ? Ancestors(parent).Append(parent) : [];

    private static string Address(string address)
        => Rfc2047Helper.ContainsNonAscii(EmailSerializer.Safe(address)) || address.IndexOfAny([' ', '<', '>', ',']) >= 0
            ? throw new ArgumentException($"Invalid mail address '{address}'.")
            : address;

    private static string Mailbox(RawPerson person)
    {
        string name = EmailSerializer.Safe(person.Name);
        string display = Rfc2047Helper.ContainsNonAscii(name)
            ? Rfc2047Helper.EncodeSubject(name)
            : "\"" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        return $"{display} <{Address(person.Address)}>";
    }

    internal static string ContentType(string fileName) => Path.GetExtension(fileName) switch
    {
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".odt" => "application/vnd.oasis.opendocument.text",
        ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
        ".odp" => "application/vnd.oasis.opendocument.presentation",
        var extension => ContentTypeHelper.GetContentTypeForExtension(extension),
    };
}
