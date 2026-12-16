using Zipper.Config;

namespace Zipper;

public sealed class FileGenerationRequest
{
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public OutputConfig Output { get; set; } = new();

    public MetadataConfig Metadata { get; set; } = new();

    public LoadFileConfig LoadFile { get; set; } = new();

    public DelimiterConfig Delimiters { get; set; } = new();

    public BatesNumberConfig? Bates { get; set; }

    public TiffConfig Tiff { get; set; } = new();

    public ChaosConfig Chaos { get; set; } = new();

    public ProductionConfig Production { get; set; } = new();

    public HashConfig Hash { get; set; } = new();

    public bool LoadfileOnly { get; set; }

    /// <summary>
    /// Yields the original 1-based record indexes this request should emit.
    /// </summary>
    internal IEnumerable<long> EnumerateRecordIndexes()
    {
        if (this.Output.RecordIndexes is { Count: > 0 } selected)
        {
            return selected;
        }

        return EnumerateAllRecordIndexes();
    }

    internal long SelectedRecordCount =>
        this.Output.RecordIndexes is { Count: > 0 } selected ? selected.Count : this.Output.FileCount;

    private IEnumerable<long> EnumerateAllRecordIndexes()
    {
        for (long i = 1; i <= this.Output.FileCount; i++)
        {
            yield return i;
        }
    }

    /// <summary>Cached synthetic Document Family child count shared by DAT composition and Audit File generation.</summary>
    internal long? SimulatedFamilyChildCount { get; set; }

    private IReadOnlyList<SourceInput.SourceRecord>? sourceRecords;

    /// <summary>
    /// Source-Driven Generation rows (from --input-csv or --directory-template), or null for
    /// synthetic generation. When set, Output.FileCount equals the row count and row values
    /// drive record identity, paths, and File Types.
    /// </summary>
    internal IReadOnlyList<SourceInput.SourceRecord>? SourceRecords
    {
        get => this.sourceRecords;
        set => this.sourceRecords = value is null ? null : Array.AsReadOnly(value.ToArray());
    }

    /// <summary>Gets the selected DAT value column for the adversarial-values scenario.</summary>
    internal string? AdversarialValueColumnName { get; set; }

    /// <summary>Gets the validated Source Record paths retained for path-pointer collision checks.</summary>
    internal IReadOnlySet<string>? SourcePaths { get; set; }

    /// <summary>
    /// Cached synthetic Email thread plan shared by File Generation and Load File composers.
    /// EmailThreadPlan.GetOrCreate validates cached Seed, Bates, and FileCount values against
    /// the request so mutating a cloned FileGenerationRequest invalidates stale plans.
    /// </summary>
    internal Emails.EmailThreadPlan? ThreadPlan;

    public FileGenerationRequest Clone()
    {
        return new FileGenerationRequest
        {
            Output = this.Output,
            Metadata = this.Metadata,
            LoadFile = this.LoadFile with
            {
                Formats = new List<LoadFileFormat>(this.LoadFile.Formats),
            },
            Delimiters = this.Delimiters,
            Bates = this.Bates,
            Tiff = this.Tiff,
            Chaos = this.Chaos,
            Production = this.Production,
            Hash = this.Hash,
            LoadfileOnly = this.LoadfileOnly,
            SimulatedFamilyChildCount = this.SimulatedFamilyChildCount,
            AdversarialValueColumnName = this.AdversarialValueColumnName,
            sourceRecords = this.sourceRecords,
            SourcePaths = this.SourcePaths,
            ThreadPlan = this.ThreadPlan,
        };
    }
}

public sealed class FileGenerationResult
{
    public string ZipFilePath { get; set; } = string.Empty;

    public string LoadFilePath { get; set; } = string.Empty;

    public IReadOnlyDictionary<string, string> LoadFilePaths { get; set; }
        = new Dictionary<string, string>();

    public long FilesGenerated { get; set; }

    public TimeSpan GenerationTime { get; set; }

    public double FilesPerSecond { get; set; }

    public long ActualZipSize { get; set; }

    public ZipSizeVerificationResult? ZipSizeVerification { get; set; }

    internal IReadOnlyCollection<string>? ArchiveEntryPaths { get; set; }
}

public sealed record ZipSizeVerificationResult(bool IsWithinTolerance, double Deviation);
