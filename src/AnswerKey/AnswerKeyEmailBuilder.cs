using Zipper.Emails;

namespace Zipper.AnswerKey;

internal sealed class AnswerKeyGeneratedEmail
{
    public required Email Email { get; init; }

    public EmailAttachment? Attachment { get; init; }

    public required string ExtractedText { get; init; }

    public IReadOnlyList<string> AttachmentExtractedTexts { get; init; } = [];
}

internal static class AnswerKeyEmailBuilder
{
    internal static AnswerKeyGeneratedEmail Create(
        int seed,
        long documentCount,
        int duplicateRate,
        AnswerKeyRecordPlan record,
        double attachmentRate,
        bool timeZoneSpread = false)
    {
#pragma warning disable S2245 // Seeded replay, not cryptographic randomness.
        var random = new Random(unchecked(seed + (int)record.ContentIndex));
#pragma warning restore S2245
        return Create(
            seed,
            documentCount,
            duplicateRate,
            record,
            attachmentRate,
            random,
            applyCopyTransformations: true,
            timeZoneSpread);
    }

    internal static AnswerKeyGeneratedEmail Create(
        int seed,
        long documentCount,
        int duplicateRate,
        AnswerKeyRecordPlan record,
        double attachmentRate,
        Random random,
        bool applyCopyTransformations = true,
        bool timeZoneSpread = false)
    {
        ArgumentNullException.ThrowIfNull(random);

        var email = EmailFactory.Create(
            (int)record.ContentIndex,
            (int)record.ContentIndex,
            category: null,
            random,
            EmailFactory.SeededReferenceDate);

        if (timeZoneSpread)
        {
            email = TimeZoneSpread.Apply(email, seed, record.ContentIndex);
        }

        long originalRecordNumber = AnswerKeyContent.OriginalRecordNumber(record);
        email = AnswerKeyContent.PlantSearchTerms(
            email,
            AnswerKeyContent.PlantedBodyFragment(seed, documentCount, duplicateRate, originalRecordNumber));
        string originalSubject = email.Subject;

        if (record.NearMissKind is { } nearMissKind && nearMissKind != AnswerKeyNearMissKind.Attachment)
        {
            email = AnswerKeyContent.ApplyNearMiss(email, nearMissKind, record.RecordNumber);
        }

        long messageIdIndex = record.IsCopy ? record.ContentIndex : record.RecordNumber;
        email = email with { MessageId = AnswerKeyPlanner.FormatMessageId(messageIdIndex, seed) };

        var attachment = EmailAttachmentPicker.Default.Pick(
            record.ContentIndex, attachmentRate, EmailAttachmentPicker.PlaceholderPool, random);
        if (attachment is not null)
        {
            attachment = AnswerKeyContent.WithOriginalSubject(attachment, record.ContentIndex, originalSubject);
        }

        if (record.NearMissKind == AnswerKeyNearMissKind.Attachment)
        {
            attachment = AnswerKeyContent.VaryAttachment(attachment, record.ContentIndex, originalSubject);
        }

        if (applyCopyTransformations && record.CopyKind == AnswerKeyCopyKind.BodySpacing)
        {
            email = AnswerKeyContent.ApplyBodySpacing(email);
        }

        var attachmentTexts = attachment is not null
            ? new[] { AnswerKeyContent.AttachmentExtractedText(record.ContentIndex, attachment.FileName, originalSubject) }
            : Array.Empty<string>();
        if (record.NearMissKind == AnswerKeyNearMissKind.Attachment && attachment is not null)
        {
            attachmentTexts = new[] { System.Text.Encoding.UTF8.GetString(attachment.Content) };
        }

        return new AnswerKeyGeneratedEmail
        {
            Email = email,
            Attachment = attachment,
            ExtractedText = AnswerKeyContent.BuildExtractedText(email),
            AttachmentExtractedTexts = attachmentTexts,
        };
    }
}
