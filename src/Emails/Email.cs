namespace Zipper.Emails;

/// <summary>
/// Represents email metadata and content for building EML files.
/// </summary>
public record Email
{
    public string To { get; init; } = string.Empty;

    public string From { get; init; } = string.Empty;

    public string Subject { get; init; } = string.Empty;

    public DateTime SentDate { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// UTC offset used to express <see cref="SentDate"/> on the Date header and
    /// Load File sent-date columns. Default <see cref="TimeSpan.Zero"/> keeps
    /// <c>+00:00</c> output byte-identical to unspread runs.
    /// </summary>
    public TimeSpan UtcOffset { get; init; } = TimeSpan.Zero;

    public string Body { get; init; } = string.Empty;

    public string? Cc { get; init; }

    public string? Bcc { get; init; }

    public string? ReplyTo { get; init; }

    public bool IsHighPriority { get; init; }

    public bool RequestReadReceipt { get; init; }

    public string? MessageId { get; init; }

    public string? InReplyTo { get; init; }

    public string? References { get; init; }

    public string? ThreadId { get; init; }

    public bool? IsInclusive { get; init; }

    public string? ThreadParentId { get; init; }

    public string? HtmlBody { get; init; }

    public IReadOnlyList<EmailAttachment>? Attachments { get; init; }
}
