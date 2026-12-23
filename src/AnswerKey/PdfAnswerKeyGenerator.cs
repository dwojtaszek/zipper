using System.Globalization;
using Zipper.Emails;

namespace Zipper.AnswerKey;

internal sealed class PdfAnswerKeyGenerator : IFileGenerator
{
    public string FileType => "pdf";

    public bool IsPlaceholderBased => false;

    public GeneratedFileContent Generate(FileWorkItem workItem, FileGenerationRequest request)
    {
        int seed = request.Metadata.Seed
            ?? throw new InvalidOperationException("Answer Key mode requires a Seed.");
        var record = AnswerKeyPlanner.PlanRecord(
            seed, request.Output.FileCount, request.Metadata.DuplicateRate, workItem.Index);
#pragma warning disable S2245 // Seeded replay, not cryptographic randomness.
        var random = new Random(unchecked(seed + (int)record.ContentIndex));
#pragma warning restore S2245
        var generated = AnswerKeyEmailBuilder.Create(
            seed,
            request.Output.FileCount,
            request.Metadata.DuplicateRate,
            record,
            request.LoadFile.AttachmentRate,
            random,
            applyCopyTransformations: false,
            request.Metadata.TimeZoneSpread);
        var attachmentText = generated.AttachmentExtractedTexts.Count > 0
            ? generated.AttachmentExtractedTexts[0]
            : string.Empty;
        var source = PdfSource(record, generated.Email, attachmentText);
        var mapped = PdfAnswerKeyEncoder.ToWinAnsiText(source);
        var extracted = PdfAnswerKeyEncoder.Normalize(mapped);
        return new GeneratedFileContent
        {
            Content = PdfAnswerKeyEncoder.Encode(mapped),
            ExtractedText = extracted,
        };
    }

    private static string PdfSource(AnswerKeyRecordPlan record, Email email, string attachmentText)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"DOC{record.ContentIndex:D8}\n{email.Subject}\n{email.From}\n{email.To}\n{email.Bcc}\n{email.SentDate:O}\n{email.Body}\n{attachmentText}");
}
