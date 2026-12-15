namespace Zipper.Config;

/// <summary>ZIP compression method codes as defined in the ZIP specification.</summary>
public enum ZipCompressionMethod
{
    /// <summary>Method 0: no compression (Store). Fastest write, largest output.</summary>
    Store = 0,

    /// <summary>Method 8: standard DEFLATE. Default and backward-compatible.</summary>
    Deflate = 8,

    /// <summary>Method 9: Enhanced Deflate (64 KB window). Typically similar ratio to Deflate.</summary>
    Deflate64 = 9,

    /// <summary>Method 12: BZip2 block compression. Usually better ratio than Deflate.</summary>
    BZip2 = 12,
}

public sealed record OutputConfig
{
    public string OutputPath { get; init; } = string.Empty;

    public long FileCount { get; init; }

    /// <summary>
    /// Optional original 1-based record indexes to emit. Null means every record from 1 through
    /// <see cref="FileCount"/>. Used by <c>--record-indexes</c> so bisection keeps Bates Numbers
    /// and Source Record identity after compaction.
    /// </summary>
    public IReadOnlyList<long>? RecordIndexes { get; init; }

    public string FileType { get; init; } = "pdf";

    /// <summary>
    /// The declared File Type mix (from <c>--types</c>), or null for a single File Type.
    /// When set, <see cref="FileType"/> holds the first declared type.
    /// </summary>
    public IReadOnlyList<FileTypeRatio>? FileTypeRatios { get; init; }

    /// <summary>The exact per-index File Type assignment for a mixed run, or null for a single File Type.</summary>
    public FileTypePlan? FileTypePlan { get; init; }

    /// <summary>
    /// The distinct File Types (lowercased, sorted) supplied by Source-Driven Generation rows
    /// (<c>--input-csv</c>/<c>--directory-template</c>), or null when no source input is used.
    /// </summary>
    public IReadOnlyList<string>? SourceFileTypes { get; init; }

    public int Folders { get; init; } = 1;

    public int Concurrency { get; init; } = PerformanceConstants.DefaultConcurrency;

    public int? MaxInFlight { get; init; }

    public bool WithText { get; init; }

    public long? TargetZipSize { get; init; }

    public bool IncludeLoadFile { get; init; }

    /// <summary>ZIP compression method for all output Archives. Defaults to Deflate (method 8) for backward compatibility.</summary>
    public ZipCompressionMethod CompressionMethod { get; init; } = ZipCompressionMethod.Deflate;

    public string FileTypeLower => this.FileType.ToLowerInvariant();

    public bool IsEml => string.Equals(this.FileTypeLower, "eml", StringComparison.Ordinal);

    public bool IsTiff => string.Equals(this.FileTypeLower, "tiff", StringComparison.Ordinal);

    /// <summary>Gets whether more than one File Type participates in this run.</summary>
    public bool IsMixedFileTypes => this.FileTypePlan is not null || this.FileTypeRatios is { Count: > 1 } || this.SourceFileTypes is { Count: > 1 };

    /// <summary>Returns whether the given File Type participates in this run (single type, mix, or source-driven).</summary>
    public bool HasFileType(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (this.FileTypePlan is not null)
        {
            return this.FileTypePlan.ContainsType(type);
        }

        if (this.FileTypeRatios is not null)
        {
            return this.FileTypeRatios.Any(r => string.Equals(r.Type, type, StringComparison.OrdinalIgnoreCase));
        }

        if (this.SourceFileTypes is not null)
        {
            return this.SourceFileTypes.Contains(type, StringComparer.OrdinalIgnoreCase);
        }

        return string.Equals(this.FileTypeLower, type, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns the File Type assigned to the given 1-based file index.</summary>
    public string ResolveFileType(long index) => this.FileTypePlan?.GetFileType(index) ?? this.FileTypeLower;

    /// <summary>Display string for banners: the single type, the declared mix (type:weight pairs), or the source-driven types.</summary>
    public string FileTypeDisplay => this.FileTypeRatios is { Count: > 0 }
        ? string.Join(",", this.FileTypeRatios.Select(r => $"{r.Type}:{r.Weight}"))
        : this.SourceFileTypes is { Count: > 1 }
            ? string.Join(",", this.SourceFileTypes)
            : this.FileType;
}
