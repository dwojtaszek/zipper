using Zipper.Profiles;

namespace Zipper.Config;

public sealed record MetadataConfig
{
    public bool WithMetadata { get; init; }

    public ColumnProfile? ColumnProfile { get; init; }

    public int? Seed { get; init; }

    /// <summary>Opt-in Answer Key mode. Requires <see cref="Seed"/>. Turns on Extracted Text.</summary>
    public bool AnswerKey { get; init; }

    /// <summary>Percentage of records that are extra copies beyond the originals (0-100). Default 0.</summary>
    public int DuplicateRate { get; init; }

    /// <summary>
    /// Opt-in Round-Trip Identity stamps (REQ-283). Requires Answer Key, Seed, and Production Set.
    /// </summary>
    public bool RoundTripIdentity { get; init; }

    /// <summary>
    /// When set, each Email Date header and Load File sent-date column uses a UTC
    /// offset from the fixed <c>TimeZoneSpread</c> table. Compatible with <see cref="AnswerKey"/>.
    /// </summary>
    public bool TimeZoneSpread { get; init; }

    public string? DateFormatOverride { get; init; }

    public int? EmptyPercentageOverride { get; init; }

    public int? CustodianCountOverride { get; init; }

    public bool WithFamilies { get; init; }

    public bool WithCollectionMetadata { get; init; }

    public bool WithThreading { get; init; }

    public string? ThreadRealism { get; init; }

    public string? MimeRealism { get; init; }

    public Emails.MimeRealismOptions GetMimeRealismOptions() => Emails.MimeRealismOptions.Parse(this.MimeRealism);

    internal bool ShouldIncludeEmlColumns(OutputConfig output) => output.HasFileType("eml");

    internal bool ShouldIncludeMetadataColumns(OutputConfig output) => this.WithMetadata || output.HasFileType("eml");

    internal bool ShouldIncludeCompressionColumn(OutputConfig output) => this.ShouldIncludeMetadataColumns(output);

    internal bool ShouldIncludeCollectionMetadataColumns() => this.WithCollectionMetadata;
}
