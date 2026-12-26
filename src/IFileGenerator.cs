using Zipper.Emails;

namespace Zipper;

/// <summary>
/// Result of file content generation, including content bytes and attachment metadata.
/// </summary>
internal record GeneratedFileContent
{
    /// <summary>
    /// The generated file content as a byte array.
    /// </summary>
    public byte[] Content { get; init; } = Array.Empty<byte>();

    /// <summary>
    /// The primary (first) Attachment, retained for single-Attachment metadata consumers.
    /// </summary>
    public (string filename, byte[] content)? Attachment { get; init; }

    /// <summary>
    /// All attachment filename/content pairs emitted into the generated EML.
    /// </summary>
    public IReadOnlyList<(string filename, byte[] content)> Attachments { get; init; }
        = Array.Empty<(string filename, byte[] content)>();

    /// <summary>
    /// Returns all generated Attachments, falling back to the primary Attachment for existing generators.
    /// </summary>
    public IReadOnlyList<(string filename, byte[] content)> GetAttachments()
    {
        if (this.Attachments.Count > 0)
        {
            return this.Attachments;
        }

        return this.Attachment.HasValue
            ? new[] { this.Attachment.Value }
            : Array.Empty<(string filename, byte[] content)>();
    }

    /// <summary>
    /// Email template used to generate EML content, propagated to FileData for load file metadata consistency.
    /// </summary>
    public Email? Email { get; init; }

    /// <summary>
    /// Page count (populated for TIFF with page range).
    /// </summary>
    public int PageCount { get; init; } = 1;

    /// <summary>
    /// Per-record Extracted Text written instead of the static placeholder when Answer Key mode is on.
    /// </summary>
    public string? ExtractedText { get; init; }

    /// <summary>
    /// Per-attachment Extracted Text aligned with <see cref="GetAttachments"/> when Answer Key mode is on.
    /// </summary>
    public IReadOnlyList<string> AttachmentExtractedTexts { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Interface for file content generators. Each implementation handles a specific
/// file type, eliminating string-based dispatch across the codebase.
/// </summary>
internal interface IFileGenerator
{
    /// <summary>
    /// The file type this generator handles (lowercase, e.g. "pdf", "eml", "docx").
    /// </summary>
    string FileType { get; }

    /// <summary>
    /// Whether this generator produces placeholder-based (pre-computed static) content.
    /// Placeholder generators use zero-length byte arrays as valid content,
    /// while non-placeholder generators return content that varies per work item.
    /// </summary>
    bool IsPlaceholderBased { get; }

    /// <summary>
    /// Whether this generator returns the same pre-computed static content array for every
    /// work item under the given request, enabling static pre-compression and hash caching.
    /// </summary>
    bool UsesStaticPayload(FileGenerationRequest request) => this.IsPlaceholderBased;

    /// <summary>
    /// Generates file content for the given work item and request configuration.
    /// </summary>
    GeneratedFileContent Generate(FileWorkItem workItem, FileGenerationRequest request);
}
