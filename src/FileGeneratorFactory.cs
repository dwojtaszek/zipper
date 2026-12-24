namespace Zipper;

/// <summary>
/// Factory for creating <see cref="IFileGenerator"/> instances keyed by file type string.
/// Eliminates string-based dispatch across the codebase.
/// </summary>
internal static class FileGeneratorFactory
{
    /// <summary>
    /// Creates an <see cref="IFileGenerator"/> for the specified file type.
    /// </summary>
    /// <param name="fileType">The file type: "pdf", "jpg", "tiff", "eml", "docx", "xlsx".</param>
    /// <param name="request">The generation request for context-dependent generators.</param>
    /// <returns>A file generator for the specified type, or null if the type is unknown.</returns>
    internal static IFileGenerator? Create(string fileType, FileGenerationRequest request)
    {
        if (fileType.Equals("pdf", StringComparison.OrdinalIgnoreCase))
        {
            return request.Metadata.AnswerKey
                ? new AnswerKey.PdfAnswerKeyGenerator()
                : new PlaceholderFileGenerator("pdf");
        }

        if (fileType.Equals("jpg", StringComparison.OrdinalIgnoreCase))
        {
            return new PlaceholderFileGenerator("jpg");
        }

        if (fileType.Equals("eml", StringComparison.OrdinalIgnoreCase))
        {
            return new EmlFileGenerator();
        }

        if (fileType.Equals("docx", StringComparison.OrdinalIgnoreCase))
        {
            return new OfficeFileGenerator("docx");
        }

        if (fileType.Equals("xlsx", StringComparison.OrdinalIgnoreCase))
        {
            return new OfficeFileGenerator("xlsx");
        }

        if (fileType.Equals("tiff", StringComparison.OrdinalIgnoreCase))
        {
            return new TiffFileGenerator(request);
        }

        return null;
    }

    /// <summary>
    /// Creates one generator per File Type participating in the request (the File Type Mix
    /// plan when present, else the Source-Driven Generation row types, else the single
    /// request File Type).
    /// </summary>
    internal static IReadOnlyDictionary<string, IFileGenerator> CreateMap(FileGenerationRequest request)
    {
        var output = request.Output;
        var types = output.FileTypePlan?.Types
            ?? output.SourceFileTypes
            ?? (IReadOnlyList<string>)new[] { output.FileTypeLower };
        var generators = new Dictionary<string, IFileGenerator>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            generators[type] = Create(type, request)
                ?? throw new InvalidOperationException($"Unknown file type: {type}");
        }

        return generators;
    }

    /// <summary>
    /// Determines if the specified file type is a known and supported format.
    /// </summary>
    internal static bool IsKnownType(string fileType)
    {
        return fileType.Equals("pdf", StringComparison.OrdinalIgnoreCase)
            || fileType.Equals("jpg", StringComparison.OrdinalIgnoreCase)
            || fileType.Equals("eml", StringComparison.OrdinalIgnoreCase)
            || fileType.Equals("docx", StringComparison.OrdinalIgnoreCase)
            || fileType.Equals("xlsx", StringComparison.OrdinalIgnoreCase)
            || fileType.Equals("tiff", StringComparison.OrdinalIgnoreCase);
    }
}
