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
        var plan = AnswerKeyPlanner.PlanRecord(seed, request.Output.FileCount, request.Metadata.DuplicateRate, workItem.Index);
#pragma warning disable S2245 // Seeded replay, not cryptographic randomness.
        var random = new Random(unchecked(seed + (int)plan.ContentIndex));
#pragma warning restore S2245
        var email = EmailFactory.Create(
            (int)plan.ContentIndex,
            (int)plan.ContentIndex,
            category: null,
            random,
            EmailFactory.SeededReferenceDate);
        var source = string.Create(
            CultureInfo.InvariantCulture,
            $"DOC{plan.ContentIndex:D8}\n{email.Subject}\n{email.Body}");
        var mapped = PdfAnswerKeyEncoder.ToWinAnsiText(source);
        var extracted = PdfAnswerKeyEncoder.Normalize(mapped);
        return new GeneratedFileContent
        {
            Content = PdfAnswerKeyEncoder.Encode(mapped),
            ExtractedText = extracted,
        };
    }
}
