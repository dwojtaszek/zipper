namespace Zipper.Validation;

public sealed record ValidationContext
{
    public string? ArchiveFilePath { get; init; }

    public string? ProductionSetPath { get; init; }

    public IReadOnlyDictionary<string, string> LoadFiles { get; init; } = new Dictionary<string, string>();

    public IReadOnlyCollection<string>? ArchiveEntryPaths { get; init; }

    public FileGenerationRequest Request { get; init; } = new();

    public bool SkipEolValidation { get; init; }

    public ProductionSetValidationReport? ProductionSetReport { get; set; }

    internal IReadOnlyList<FileData>? ProductionEvidence { get; init; }
    internal bool OnlyExtraCrossFormatLoadFiles { get; init; }

    public bool ValidateChaosExpectations { get; init; }

    public bool IsChaosMode { get; init; }
}
