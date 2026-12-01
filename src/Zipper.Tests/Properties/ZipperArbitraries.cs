using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FsCheck;
using FsCheck.Fluent;
using Zipper.ArchiveTests;
using Zipper.Config;

namespace Zipper.Tests.Properties;

/// <summary>
/// Bounded input for Load File composer flag combinations, column counts, and record alignment property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct MetadataFlagCombinationInput(
    bool IncludeMetadata,
    bool IncludeCustodian,
    bool IncludeDateRange,
    bool IncludeFileSize,
    bool IncludePageCount,
    bool IncludeHash,
    bool IncludeNativePath,
    bool IncludeTextPath,
    bool IncludeEmailFields,
    bool IncludeCompressionMethod,
    string? ColumnProfile,
    BatesNumberConfig? BatesConfig,
    ProductionConfig? ProductionConfig,
    int AttachmentRate,
    int FileCount,
    int Seed);

/// <summary>
/// Bounded input for Load File emitter byte count, preamble, and line-ending contract property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct EmitterPropertyInput(
    string EncodingName,
    bool UseByteOrderMark,
    string EndOfLine,
    bool HasHeader,
    int RecordCount,
    int ColumnCount,
    int Seed);

/// <summary>
/// Bounded input for EDRM-XML load file writer structure and character escaping property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct XmlLoadFilePropertyInput(
    int FileCount,
    bool WithFamilies,
    bool WithText,
    bool WithHash,
    int AttachmentRate,
    int Seed,
    string MetadataValue);

/// <summary>
/// Bounded input for family plan attachment calculation and child order property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct FamilyPlanPropertyInput(
    int FileCount,
    double AttachmentRate,
    int Seed);

/// <summary>
/// Bounded input for companion load file audit writer JSON serialization and total record conservation property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct AuditWriterPropertyInput(
    int FileCount,
    int AttachmentRate,
    bool WithFamilies,
    bool IsLoadfileOnly,
    LoadFileFormat Format,
    int Seed);

/// <summary>
/// Bounded input for coded column generator determinism and category membership property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct CodedGeneratorPropertyInput(
    string[] Categories,
    int[]? DistributionIndices,
    bool MultiValue,
    int MultiValueMin,
    int MultiValueMax,
    int DocumentIndex,
    int Seed);

/// <summary>
/// Bounded input for validation fault-injection, supplemental Bates Number range,
/// rolling Bates, and Volume Analyzer property tests.
/// <para>
/// One shared input struct serves the <c>ValidationPropertyTests</c> suite; each property
/// reads only the fields that vary its own domain:
/// <list type="bullet">
/// <item><see cref="FileCount"/> and <see cref="MutationType"/> drive single-fault injection.</item>
/// <item><see cref="PriorStart"/>/<see cref="PriorLength"/> and
/// <see cref="PlannedStart"/>/<see cref="PlannedLength"/> drive supplemental interval
/// generation (<see cref="PlannedStart"/> is generated as a small offset from
/// <see cref="PriorStart"/> so overlap, adjacency, and disjoint cases all appear).</item>
/// <item><see cref="SecondBaselineGap"/>, <see cref="Placement"/>, and
/// <see cref="PlacementOffset"/> drive the supplemental interval placement so every
/// branch of the iff-contract is exercised instead of relying on uniform draws.</item>
/// <item><see cref="PrefixCount"/>, <see cref="BatesStarts"/>, <see cref="SequenceNumber"/>, <see cref="UseRestartMode"/>, and <see cref="UseExplicitStarts"/> drive rolling Bates resolution.</item>
/// <item><see cref="VolumeSeed"/> seeds Volume Analyzer record generation.</item>
/// </list>
/// </para>
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ValidationMutationPropertyInput(
    int FileCount,
    int MutationType,
    int PriorStart,
    int PriorLength,
    int PlannedStart,
    int PlannedLength,
    int SecondBaselineGap,
    int Placement,
    int PlacementOffset,
    int PrefixCount,
    int[] BatesStarts,
    int SequenceNumber,
    bool UseRestartMode,
    bool UseExplicitStarts,
    int VolumeSeed);

/// <summary>
/// Bounded input for Bates Number sequence and range property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct BatesPropertyInput(
    string Prefix,
    long Start,
    int Digits,
    int Count);

/// <summary>Bounded Bates Number increment for the monotonic sequence property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct BatesIncrementPropertyInput(long Increment);

/// <summary>Bounded Production Set file, volume, and redaction shape.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ProductionSetPlanPropertyInput(
    int FileCount,
    int VolumeSize,
    bool RedactedProduction);

/// <summary>Bounded Rolling Production Set file count and rolling index.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct RollingProductionSetPropertyInput(
    int FileCount,
    int RollingIndex);

/// <summary>
/// Bounded input for DAT / OPT document-key matching property tests. <see cref="OtherKey"/> is
/// always distinct from <see cref="Key"/> and from its first-page form, so Bates / DocId
/// collisions and mismatches are generated by construction.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct DocumentKeyMatchPropertyInput(
    string Key,
    string OtherKey,
    bool AppendFirstPageSuffix,
    bool VaryCase,
    bool Mismatch);

/// <summary>
/// Bounded input for distribution and folder-allocation property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct DistributionPropertyInput(
    int TotalFiles,
    int FolderCount,
    int Seed);

/// <summary>
/// Bounded input for Load File record serialization and parsing round-trip property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct DelimitedRecordPropertyInput(
    char ColumnDelimiter,
    char QuoteDelimiter,
    char NewlineDelimiter,
    string[] Columns,
    string[] Values);

/// <summary>
/// Bounded seed and Email index for RFC 5322 threading header serialization properties.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct EmailThreadHeadersPropertyInput(int Seed, int RootIndex);

/// <summary>
/// Bounded Unicode subject, seed, and folding switch for RFC 2047 serializer properties.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct Rfc2047SubjectPropertyInput(string Subject, int Seed, bool Fold);

/// <summary>
/// Bounded input for path validation and sanitization property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct PathSegmentPropertyInput(
    string RawText,
    char ReplacementChar);

/// <summary>Bounded DOS device names reserved by the Production ID and Source Path sanitizers.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct DeviceNamePropertyInput(
    string ProductionDeviceName,
    string SourceDeviceName);

/// <summary>Bounded relative-source-path segment count.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct SourcePathSegmentsPropertyInput(int SegmentCount);

/// <summary>Bounded extension mapping entry, unsupported extension, and case mask for the File Type map property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct SourceFileTypeMapPropertyInput(
    string Extension,
    string CanonicalType,
    string UnsupportedExtension,
    int CaseMask);

/// <summary>Bounded Source CSV shape: row count, per-row File Type indexes, and case seed.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct SourceCsvRoundTripPropertyInput(
    int RowCount,
    int[] TypeIndexes,
    int CaseSeed);

/// <summary>Bounded extension mapping entry for the Source Record intake property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct SourceRecordIntakePropertyInput(
    string Extension,
    string CanonicalType);

/// <summary>Bounded header alias variants and case mask for the Source Record column mapping property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct CsvHeaderAliasPropertyInput(
    int ControlAliasSeed,
    int BatesAliasSeed,
    int CaseMask);

/// <summary>Bounded naming convention, case mask, and field tokens for the naming helper properties.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct NamingConventionPropertyInput(
    string Convention,
    int CaseMask,
    string Token1,
    string Token2,
    string Token3);

/// <summary>Bounded comma-run length for the MIME realism validator property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct CommaRunPropertyInput(int CommaCount);

/// <summary>
/// Bounded entry specification for Archive Test Fixture generation property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ArchiveEntrySpec(
    string Name,
    string CompressionMethod,
    int LocalHeaderMethod,
    int CentralDirectoryMethod,
    string PayloadCodec,
    int PayloadLength);

/// <summary>
/// Bounded input for Archive Test Fixture layout, mutation, semantics, and module property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ArchiveFixturePropertyInput(
    string SuiteName,
    string RawSuiteInput,
    bool IsCanonicalSuite,
    int Seed,
    int SingleMutationCaseIndex,
    int SuiteCaseIndex,
    ArchiveEntrySpec[] Entries);

/// <summary>
/// Bounded seed and payload length for method-8 stored-block serialization properties.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct DeflateStoredBlockPropertyInput(int Seed, int PayloadLength);

/// <summary>
/// Bounded input for Ordering Window admission, blocking, and cancellation property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct OrderingWindowPropertyInput(
    int WindowSize,
    int ItemCount,
    int[] CompletionOrder,
    int CommitsBeforeProbe);

/// <summary>
/// Bounded CLI flag combination for cross-cutting rule exclusivity property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct CliFlagCombinationPropertyInput(
    bool HasFileType,
    bool HasFileTypes,
    bool HasCount,
    bool LoadfileOnly,
    bool ProductionSet,
    bool RedactedProduction,
    bool HasBatesPrefix,
    bool HasColumnProfile,
    bool HasSourceInput,
    bool HasSourcePathMode);

/// <summary>
/// Bounded File Data projection for the disk-backed spool serializer round-trip property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct FileDataPropertyInput(
    long Index,
    int FolderNumber,
    string FolderName,
    string FileName,
    string FilePathInZip,
    string FileType,
    int DataLength,
    int PageCount,
    string Hash,
    bool HasHashes,
    HashAlgorithm HashAlgorithm,
    string HashValue,
    bool HasAttachment,
    string AttachmentFilename,
    int AttachmentLength,
    bool HasEmail,
    bool HasCc,
    string EmailRecipient,
    string EmailSender,
    string EmailSubject,
    long SentDateTicks,
    string CcAddress,
    string ControlNumberOverride,
    string BatesNumberOverride,
    bool HasThreading,
    bool HasThreadAncestry,
    string MessageId,
    string InReplyTo,
    string References,
    string ThreadId,
    bool IsInclusive,
    string ThreadParentId,
    bool HasSourceMetadata,
    string[] MetadataKeys,
    string[] MetadataValues,
    int ItemCount,
    string? RedactedImageRelPath,
    string? RedactedTextRelPath,
    string? TextRelPath,
    string? ImageRelPath,
    string? NativePathOverride,
    string? RedactionReason);

/// <summary>
/// Bounded hash algorithm, payload, and seed for the HashUtility property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct HashPropertyInput(
    HashAlgorithm Algorithm,
    byte[] Data,
    int Seed);

/// <summary>
/// Bounded arbitrary TIFF bytes for the TiffPreflightValidator bounds-safety property.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct TiffBytesPropertyInput(
    byte[] Content);

/// <summary>
/// Bounded TIFF anomaly type and seed for the TiffPreflightValidator chaos property.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct TiffChaosPropertyInput(
    int ChaosTypeIndex,
    int Seed);

/// <summary>
/// Bounded strict-prefix delimiter flag and value for the DelimiterModule build property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct StrictDelimiterPropertyInput(
    int RoleIndex,
    string Value,
    bool IsValidStrict,
    bool IsQuoteOnlyNone,
    string ExpectedParsed);

/// <summary>
/// Bounded legacy (non-prefixed) delimiter flag and value for the DelimiterModule build
/// property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct LegacyDelimiterPropertyInput(
    int RoleIndex,
    string Value);

/// <summary>
/// Bounded End-of-Line flag value plus the mode flags that gate it, for the DelimiterModule
/// build property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct EolDelimiterPropertyInput(
    string Eol,
    bool LoadfileOnly,
    bool ProductionSet);

/// <summary>
/// Bounded seed-derived values for the chaos applier and column generator property tests.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ChaosSeedPropertyInput(
    int Seed,
    int RecordOrdinal,
    int LineNumber,
    int DataLength,
    int PageCount,
    int FileOrdinal);

/// <summary>
/// Long record count and tenths-of-a-percent for exact Chaos Engine target-count properties.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ChaosLongPercentagePropertyInput(
    long RecordCount,
    int PercentageTenths);

/// <summary>
/// Bounded record count, target count, and seed for adversarial value tail planning properties.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct AdversarialValueTailPropertyInput(
    int RecordCount,
    int TargetCount,
    int Seed);

/// <summary>
/// Bounded record count, anomaly count, and selectors for Chaos expectation sidecar
/// serializer/parser round-trip and mutation properties.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ChaosExpectationCaseInput(
    int RecordCount,
    int AnomalyCount,
    int LineSeed,
    int TypeSeed,
    int MutationKind);

[StructLayout(LayoutKind.Auto)]
public readonly record struct NativeAnomalyLineInput(int Line);

/// <summary>
/// Bounded total-record, target-amount, mode, and seed for the <c>ChaosSampler</c> selection
/// property tests. Both bounds are drawn directly so the zero-amount case is reachable.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ChaosSamplerSelectionPropertyInput(
    int TotalRecords,
    int Amount,
    bool UsePercentage,
    int Seed);

[StructLayout(LayoutKind.Auto)]
public readonly record struct AdversarialColumnKeyPropertyInput(int KeyVariant);

[StructLayout(LayoutKind.Auto)]
public readonly record struct DatAnomalyTypePropertyInput(string Type, int EncodingIndex);

[StructLayout(LayoutKind.Auto)]
public readonly record struct EmailAnomalyTypePropertyInput(string Type);

[StructLayout(LayoutKind.Auto)]
public readonly record struct TiffAnomalyTypePropertyInput(string Type);

[StructLayout(LayoutKind.Auto)]
public readonly record struct DatRecordAnomalyTypePropertyInput(string Type);

/// <summary>Bounded source-path collision depth for the DAT path-pointer anomaly property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct PathPointerCollisionPropertyInput(int CollisionDepth);

[StructLayout(LayoutKind.Auto)]
public readonly record struct OptAnomalyTypePropertyInput(string Type, int PageCount);

[StructLayout(LayoutKind.Auto)]
public readonly record struct CsvAnomalyTypePropertyInput(string Type);

[StructLayout(LayoutKind.Auto)]
public readonly record struct ConcordanceAnomalyTypePropertyInput(string Type);

[StructLayout(LayoutKind.Auto)]
public readonly record struct XmlAnomalyPropertyInput(string Type, int DocumentCount);

[StructLayout(LayoutKind.Auto)]
public readonly record struct CrossFormatAnomalyPropertyInput(int Seed, string Type);

[StructLayout(LayoutKind.Auto)]
public readonly record struct MetadataBudgetRepeatPropertyInput(int RepeatCount);

/// <summary>Bounded Comparison Engine bucket counts and empty-identifier mode.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ComparisonCountsPropertyInput(
    int Unchanged,
    int Changed,
    int Replaced,
    int Removed,
    int Added,
    int EmptyIdentifierMode);

/// <summary>Bounded supplemental comparison sizes; <see cref="OverlapCount"/> stays within <see cref="PriorCount"/>.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct SupplementalComparisonPropertyInput(
    int PriorCount,
    int OverlapCount,
    int FreshCount);

/// <summary>Bounded identical-manifest record count for the Comparison Engine property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ComparisonManifestSizePropertyInput(int Count);

/// <summary>Bounded contiguous, gap, and trailing segments for the Bates Range Analyzer property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct BatesRangeAnalysisPropertyInput(
    int FirstSegmentCount,
    int GapSize,
    int SecondSegmentCount);

/// <summary>Bounded duplicate-detection record count and supplemental inter-set gap.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct DuplicateDetectionPropertyInput(
    int Count,
    int InterSetGap);

/// <summary>Bounded number and text generator selections for the column generator properties.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct NumberGeneratorPropertyInput(
    int Min,
    int Max,
    string? Distribution,
    int FolderNumber,
    string Extension,
    string NamedGenerator);

/// <summary>Bounded distribution, empty-rate mode, and seed for the row generator property.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ColumnDistributionPropertyInput(
    string Distribution,
    bool ForceAllEmpty,
    int Seed);

/// <summary>
/// Shared FsCheck Arbitrary registrations for Zipper domain property-based tests.
/// <para>
/// Seed ranges are drawn from <c>0</c> (inclusive) so they match the CLI's documented
/// non-negative <c>--seed</c> contract and stay inside the domain the seed shrinkers
/// explore: a shrinker that halves a seed also yields <c>0</c>, and a counterexample that
/// lands on <c>0</c> is a value the generator can produce. No production path treats
/// <c>0</c> differently from any other seed — every consumer branches on
/// <c>Metadata.Seed.HasValue</c>, never on the seed being positive.
/// </para>
/// </summary>
public static class ZipperArbitraries
{
    public static Arbitrary<NativeAnomalyLineInput> NativeAnomalyLineInputArb() =>
        Gen.Choose(2, 20).Select(line => new NativeAnomalyLineInput(line)).ToArbitrary();

    private static readonly string[] SamplePrefixes =
    [
        string.Empty,
        "DOC",
        "BATES",
        "PROD_",
        "CLIENT-01-",
        "A",
        "Z99_"
    ];

    /// <summary>
    /// Supported extension-to-canonical-File-Type mappings shared by the Source Input
    /// property suites and their generators.
    /// </summary>
    internal static readonly IReadOnlyList<(string Extension, string CanonicalType)> SupportedExtensionMappings =
    [
        (".pdf", "pdf"),
        (".jpg", "jpg"),
        (".jpeg", "jpg"),
        (".tif", "tiff"),
        (".tiff", "tiff"),
        (".eml", "eml"),
        (".docx", "docx"),
        (".xlsx", "xlsx")
    ];

    private static readonly string[] UnsupportedExtensions =
    [
        ".txt", ".exe", ".zip", ".png", ".gif", ".dat", ".opt", ".xml", ".json", ".bin"
    ];

    private static readonly string[] NamingConventions =
    [
        "UPPERCASE",
        "lowercase",
        "PascalCase",
        "snake_case"
    ];

    private static readonly string[] SampleFieldTokens =
    [
        "Doc", "Control", "Number", "Custodian", "Name", "Beg", "Bates",
        "Attachment", "Count", "File", "Path", "Hash", "Value", "Sent", "Date"
    ];

    private static readonly string[] AsciiReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];

    private static readonly string[] ProductionIdReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00b9", "COM\u00b2", "COM\u00b3",
        "LPT\u00b9", "LPT\u00b2", "LPT\u00b3"
    ];

    private static readonly string[] DatApplierChaosTypes =
        [.. ChaosAnomalyTypes.DatDefault, "unknown-type"];

    private static readonly string[] OptApplierChaosTypes =
        [.. ChaosAnomalyTypes.Opt, "unknown-opt"];

    private static readonly (char Col, char Quote, char Newline)[] ValidDelimiterTriples =
    [
        ('\x14', '\xfe', '\xae'),
        ('|', '^', '~'),
        (',', '"', ';'),
        ('\t', '\'', '`')
    ];

    public static Arbitrary<BatesPropertyInput> BatesPropertyInputArb()
    {
        var gen =
            from prefix in Gen.Elements(SamplePrefixes)
            from start in Gen.Choose(0, 500_000).Select(x => (long)x)
            from digits in Gen.Choose(1, 12)
            from count in Gen.Choose(1, 250)
            select new BatesPropertyInput(prefix, start, digits, count);

        return Arb.From(gen, ShrinkBatesInput);
    }

    public static Arbitrary<BatesIncrementPropertyInput> BatesIncrementPropertyInputArb() =>
        Arb.From(
            Gen.Choose(1, 10).Select(increment => new BatesIncrementPropertyInput(increment)),
            ShrinkBatesIncrementInput);

    public static Arbitrary<ProductionSetPlanPropertyInput> ProductionSetPlanPropertyInputArb()
    {
        var gen =
            from fileCount in Gen.Choose(1, 120)
            from volumeSize in Gen.Choose(1, 50)
            from redactedProduction in Gen.Elements(true, false)
            select new ProductionSetPlanPropertyInput(fileCount, volumeSize, redactedProduction);

        return Arb.From(gen, ShrinkProductionSetPlanInput);
    }

    public static Arbitrary<RollingProductionSetPropertyInput> RollingProductionSetPropertyInputArb()
    {
        var gen =
            from fileCount in Gen.Choose(1, 60)
            from rollingIndex in Gen.Choose(1, 5)
            select new RollingProductionSetPropertyInput(fileCount, rollingIndex);

        return Arb.From(gen, ShrinkRollingProductionSetInput);
    }

    public static Arbitrary<DocumentKeyMatchPropertyInput> DocumentKeyMatchPropertyInputArb()
    {
        var keyChars = new[] { 'a', 'b', 'c', 'X', 'Y', 'Z', '0', '1', '_' };

        var gen =
            from length in Gen.Choose(1, 10)
            from chars in Gen.ArrayOf(Gen.Elements(keyChars), length)
            from appendSuffix in Gen.Elements(false, true)
            from varyCase in Gen.Elements(false, true)
            from mismatch in Gen.Elements(false, true)
            let key = new string(chars)
            select new DocumentKeyMatchPropertyInput(key, key + "Q", appendSuffix, varyCase, mismatch);

        return Arb.From(gen);
    }

    public static Arbitrary<DistributionPropertyInput> DistributionPropertyInputArb()
    {
        var gen =
            from totalFiles in Gen.Choose(1, 500)
            from folderCount in Gen.Choose(1, 50)
            from seed in Gen.Choose(0, 100_000)
            select new DistributionPropertyInput(totalFiles, folderCount, seed);

        return Arb.From(gen, ShrinkDistributionInput);
    }

    public static Arbitrary<DelimitedRecordPropertyInput> DelimitedRecordPropertyInputArb()
    {
        var cellChars = new[]
        {
            'a', 'b', 'c', '0', '1', ' ', '_', '-', '/', '\\', '.', ':',
            '\x14', '\xfe', '\xae', '|', '^', '~', ',', '"', ';', '\t', '\'',
            '\r', '\n', 'é', 'Ω'
        };

        var cellGen =
            from len in Gen.Choose(0, 24)
            from chars in Gen.ArrayOf(Gen.Elements(cellChars), len)
            select new string(chars);

        var gen =
            from delims in Gen.Elements(ValidDelimiterTriples)
            from colCount in Gen.Choose(1, 8)
            from rawValues in Gen.ArrayOf(cellGen, colCount)
            let columns = Enumerable.Range(1, colCount)
                .Select(i => $"COL_{i}")
                .ToArray()
            select new DelimitedRecordPropertyInput(
                delims.Col,
                delims.Quote,
                delims.Newline,
                columns,
                rawValues);

        return Arb.From(gen, ShrinkDelimitedRecordInput);
    }

    public static Arbitrary<EmailThreadHeadersPropertyInput> EmailThreadHeadersPropertyInputArb()
    {
        var gen =
            from seed in Gen.Choose(0, 100_000)
            from rootIndex in Gen.Choose(1, 100_000)
            select new EmailThreadHeadersPropertyInput(seed, rootIndex);

        return Arb.From(gen);
    }

    public static Arbitrary<Rfc2047SubjectPropertyInput> Rfc2047SubjectPropertyInputArb()
    {
        string[] fragments = [" ", "A", "z", "é", "ñ", "ø", "漢字", "😀", "ß", "™"];
        var gen =
            from length in Gen.Choose(0, 80)
            from parts in Gen.ArrayOf(Gen.Elements(fragments), length)
            from seed in Gen.Choose(0, 100_000)
            from fold in Gen.Elements(false, true)
            select new Rfc2047SubjectPropertyInput($"é{string.Concat(parts)}", seed, fold);

        return Arb.From(gen);
    }

    public static Arbitrary<PathSegmentPropertyInput> PathSegmentPropertyInputArb()
    {
        var alphabet = new[]
        {
            'a', 'Z', '0', '9', '_', '-', ' ', '.', '/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0', '\t', '\n'
        };

        var rawGen = Gen.OneOf(
            from len in Gen.Choose(0, 32)
            from chars in Gen.ArrayOf(Gen.Elements(alphabet), len)
            select new string(chars),
            Gen.Elements(
                "CON", "PRN", "AUX", "NUL", "COM1", "COM9", "LPT1", "LPT9",
                "con.txt", "aux.pdf", "..", ".", "../secret", "trailing.", "trailing ",
                "valid_name", "Folder-01", "COM\u00b9", "LPT\u00b2", "LPT\u00b3"));

        var gen =
            from raw in rawGen
            from replacement in Gen.Elements('_', '-')
            select new PathSegmentPropertyInput(raw, replacement);

        return Arb.From(gen, ShrinkPathSegmentInput);
    }

    private static readonly (string Codec, int WireCode)[] SupportedArchiveCodecs =
    [
        ("stored", 0),
        ("deflate", 8),
        ("deflate64", 9),
        ("bzip2", 12)
    ];

    private static readonly string[] CanonicalSuites = [.. ArchiveTestCatalog.SupportedSuites];

    private static readonly string[] NonCanonicalSuites =
    [
        "unknown",
        "invalid_suite",
        "fuzz",
        "smoke_v2",
        "all-suites",
        "none",
        "   "
    ];

    /// <summary>
    /// Malformed-suite Archive Test cases that carry exactly one mutation and a control case.
    /// Shared with <c>ArchiveFixturePropertyTests</c> so the generator can draw a direct case
    /// index instead of folding a wide seed through a modulo reduction.
    /// </summary>
    internal static readonly IReadOnlyList<ArchiveTestCaseDefinition> SingleMutationMalformedCases =
        ArchiveTestCatalog.ListSuite(ArchiveTestCatalog.MalformedSuite)
            .Where(definition => definition.Mutations is { Count: 1 } && definition.ControlCaseKey is not null)
            .ToList();

    /// <summary>
    /// Number of Archive Test cases in each supported suite. Used to draw a case index that is
    /// already in range for the selected suite.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> SuiteCaseCounts =
        ArchiveTestCatalog.SupportedSuites.ToDictionary(
            suite => suite,
            suite => ArchiveTestCatalog.ListSuite(suite).Count,
            StringComparer.Ordinal);

    /// <summary>
    /// Strict-prefix delimiter values exercised by the delimiter property tests. The pool mixes
    /// valid <c>ascii:</c>/<c>char:</c> prefixes, out-of-range and malformed prefixes, the
    /// quote-only <c>none</c> keyword, and the empty value that means "flag not supplied".
    /// </summary>
    private static readonly (string Value, bool IsValidStrict, bool IsQuoteOnlyNone, string ExpectedParsed)[] StrictDelimiterValues =
    [
        ("ascii:0", true, false, "\0"),
        ("ascii:20", true, false, "\u0014"),
        ("ascii:65", true, false, "A"),
        ("ascii:254", true, false, "\u00fe"),
        ("ascii:255", true, false, "\u00ff"),
        ("ascii:256", false, false, string.Empty),
        ("ascii:-1", false, false, string.Empty),
        ("ascii:abc", false, false, string.Empty),
        ("ascii:", false, false, string.Empty),
        ("char:;", true, false, ";"),
        ("char:z", true, false, "z"),
        ("char:1", true, false, "1"),
        ("char:", false, false, string.Empty),
        ("char", false, false, string.Empty),
        ("none", false, true, string.Empty),
        ("NONE", false, true, string.Empty),
        ("None", false, true, string.Empty),
        ("20", false, false, string.Empty),
        (";", false, false, string.Empty),
        (string.Empty, true, false, string.Empty),
    ];

    /// <summary>
    /// Legacy (non-prefixed) delimiter values exercised by the delimiter property tests. The pool
    /// mixes escape sequences, numeric codes, out-of-range codes, and multi-character values.
    /// </summary>
    private static readonly string[] LegacyDelimiterValues =
    [
        "\\t", "\\n", "\\r", "\\r\\n",
        "\t", "\n", "\r",
        "0", "20", "65", "255", "256", "-1",
        "abc", ";", "|", "NONE", string.Empty,
    ];

    public static Arbitrary<ArchiveEntrySpec> ArchiveEntrySpecArb()
    {
        var gen =
            from codecInfo in Gen.Elements(SupportedArchiveCodecs)
            from payloadLen in Gen.Choose(8, 64)
            select new ArchiveEntrySpec(
                $"file_{codecInfo.Codec}.bin",
                codecInfo.Codec,
                codecInfo.WireCode,
                codecInfo.WireCode,
                codecInfo.Codec,
                payloadLen);

        return Arb.From(gen, ShrinkArchiveEntrySpec);
    }

    public static Arbitrary<ArchiveFixturePropertyInput> ArchiveFixturePropertyInputArb()
    {
        var entrySpecGen =
            from codecInfo in Gen.Elements(SupportedArchiveCodecs)
            from payloadLen in Gen.Choose(8, 64)
            select (codecInfo.Codec, codecInfo.WireCode, payloadLen);

        var entriesGen =
            from count in Gen.Choose(1, 4)
            from specs in Gen.ArrayOf(entrySpecGen, count)
            select specs.Select((s, index) => new ArchiveEntrySpec(
                $"entry_{index}_{s.Codec}.dat",
                s.Codec,
                s.WireCode,
                s.WireCode,
                s.Codec,
                s.payloadLen)).ToArray();

        var canonicalSuiteGen =
            from suite in Gen.Elements(CanonicalSuites)
            from casing in Gen.Elements(0, 1, 2, 3)
            let cased = casing switch
            {
                1 => suite.ToUpperInvariant(),
                2 => char.ToUpperInvariant(suite[0]) + suite[1..],
                3 => suite.Length > 2 ? char.ToUpperInvariant(suite[0]) + suite[1..^1] + char.ToUpperInvariant(suite[^1]) : suite.ToUpperInvariant(),
                _ => suite.ToLowerInvariant(),
            }
            select (Suite: suite, Raw: cased, IsCanonical: true);

        var nonCanonicalSuiteGen =
            from suite in Gen.Elements(CanonicalSuites)
            from ws in Gen.Elements(1, 2, 3)
            from invalidName in Gen.Elements(NonCanonicalSuites)
            from raw in Gen.Elements(
                invalidName,
                ws switch
                {
                    1 => $"  {suite}  ",
                    2 => $"\t{suite}\n",
                    _ => $" {suite}",
                })
            select (Suite: suite, Raw: raw, IsCanonical: false);

        var suiteGen = Gen.OneOf(
            canonicalSuiteGen,
            canonicalSuiteGen,
            canonicalSuiteGen,
            canonicalSuiteGen,
            nonCanonicalSuiteGen);

        var gen =
            from suiteInfo in suiteGen
            from seed in Gen.Choose(0, 100_000)
            from singleMutationCaseIndex in Gen.Choose(0, SingleMutationMalformedCases.Count - 1)
            from suiteCaseIndex in Gen.Choose(0, SuiteCaseCounts[suiteInfo.Suite] - 1)
            from entries in entriesGen
            select new ArchiveFixturePropertyInput(
                suiteInfo.Suite,
                suiteInfo.Raw,
                suiteInfo.IsCanonical,
                seed,
                singleMutationCaseIndex,
                suiteCaseIndex,
                entries);

        return Arb.From(gen, ShrinkArchiveFixturePropertyInput);
    }

    public static Arbitrary<DeflateStoredBlockPropertyInput> DeflateStoredBlockPropertyInputArb()
    {
        var gen =
            from seed in Gen.Choose(0, 100_000)
            from payloadLength in Gen.Choose(0, 512)
            select new DeflateStoredBlockPropertyInput(seed, payloadLength);

        return Arb.From(gen, ShrinkDeflateStoredBlockPropertyInput);
    }

    /// <summary>
    /// Strict-prefix delimiter flags exercised by the delimiter property tests. The order is a
    /// stable draw order for the properties; it does not mirror the order
    /// <c>DelimiterModule.TryBuild</c> validates the flags in, because each property case
    /// supplies exactly one flag.
    /// </summary>
    public static readonly IReadOnlyList<string> StrictDelimiterFlags =
        Array.AsReadOnly(
            new[]
            {
                "--col-delim",
                "--quote-delim",
                "--newline-delim",
                "--multi-delim",
                "--nested-delim",
            });

    /// <summary>
    /// Legacy (non-prefixed) delimiter flags exercised by the delimiter property tests.
    /// </summary>
    public static readonly IReadOnlyList<string> LegacyDelimiterFlags =
        Array.AsReadOnly(
            new[]
            {
                "--delimiter-column",
                "--delimiter-quote",
                "--delimiter-newline",
            });

    public static Arbitrary<OrderingWindowPropertyInput> OrderingWindowPropertyInputArb()
    {
        var gen =
            from windowSize in Gen.Choose(1, 6)
            from itemCount in Gen.Choose(1, 12)
            from keys in Gen.ArrayOf(Gen.Choose(0, 1_000_000), itemCount)
            from commitsBeforeProbe in Gen.Choose(0, itemCount)
            let completionOrder = Enumerable.Range(1, itemCount)
                .OrderBy(index => keys[index - 1])
                .ToArray()
            select new OrderingWindowPropertyInput(windowSize, itemCount, completionOrder, commitsBeforeProbe);

        return Arb.From(gen, ShrinkOrderingWindowInput);
    }

    public static Arbitrary<CliFlagCombinationPropertyInput> CliFlagCombinationPropertyInputArb()
    {
        var gen =
            from hasFileType in Gen.Elements(true, false)
            from hasFileTypes in Gen.Elements(true, false)
            from hasCount in Gen.Elements(true, false)
            from loadfileOnly in Gen.Elements(true, false)
            from productionSet in Gen.Elements(true, false)
            from redactedProduction in Gen.Elements(true, false)
            from hasBatesPrefix in Gen.Elements(true, false)
            from hasColumnProfile in Gen.Elements(true, false)
            from hasSourceInput in Gen.Elements(true, false)
            from hasSourcePathMode in Gen.Elements(true, false)
            select new CliFlagCombinationPropertyInput(
                hasFileType,
                hasFileTypes,
                hasCount,
                loadfileOnly,
                productionSet,
                redactedProduction,
                hasBatesPrefix,
                hasColumnProfile,
                hasSourceInput,
                hasSourcePathMode);

        return Arb.From(gen, ShrinkCliFlagCombinationInput);
    }

    public static Arbitrary<FileDataPropertyInput> FileDataPropertyInputArb()
    {
        var textGen = Gen.Elements(
            string.Empty,
            "a",
            "DOC00000001.pdf",
            "folder name",
            "Ünïcødé",
            "  padded  ");

        var gen =
            from index in Gen.Choose(1, 100_000).Select(x => (long)x)
            from folderNumber in Gen.Choose(0, 999)
            from folderName in textGen
            from fileName in textGen
            from filePathInZip in textGen
            from fileType in Gen.Elements(string.Empty, "pdf", "jpg", "eml")
            from dataLength in Gen.Choose(0, 100_000)
            from pageCount in Gen.Choose(0, 5_000)
            from hash in Gen.Elements(string.Empty, "d41d8cd98f00b204e9800998ecf8427e")
            from hasHashes in Gen.Elements(true, false)
            from hashAlgorithm in Gen.Elements(HashAlgorithm.MD5, HashAlgorithm.SHA1, HashAlgorithm.SHA256)
            from hashValue in Gen.Elements(string.Empty, "abc123")
            from hasAttachment in Gen.Elements(true, false)
            from attachmentFilename in textGen
            from attachmentLength in Gen.Choose(0, 4_096)
            from hasEmail in Gen.Elements(true, false)
            from hasCc in Gen.Elements(true, false)
            from emailRecipient in textGen
            from emailSender in textGen
            from emailSubject in textGen
            from sentDateTicks in Gen.Choose(0, 2_000_000_000).Select(x => (long)x)
            from ccAddress in textGen
            from controlNumberOverride in Gen.Elements(string.Empty, "DOC00000001")
            from batesNumberOverride in Gen.Elements(string.Empty, "BATES00000001")
            from hasThreading in Gen.Elements(true, false)
            from hasThreadAncestry in Gen.Elements(true, false)
            from messageId in Gen.Elements(string.Empty, "<msg.42.00000001.0001@example.com>", "<msg.abc@test.org>")
            from inReplyTo in Gen.Elements(string.Empty, "<msg.42.00000001.0001@example.com>")
            from references in Gen.Elements(string.Empty, "<root@test.org> <parent@test.org>")
            from threadId in Gen.Elements(string.Empty, "DOC00000001", "CUSTOM-THREAD-ID")
            from isInclusive in Gen.Elements(true, false)
            from threadParentId in Gen.Elements(string.Empty, "DOC00000001")
            from hasSourceMetadata in Gen.Elements(true, false)
            from metadataKeyDraw in Gen.ArrayOf(Gen.Elements("custodian", "author", "date-sent"))
            let metadataKeys = metadataKeyDraw.Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal).ToArray()
            from metadataValues in Gen.ArrayOf(textGen, metadataKeys.Length)
            from itemCount in Gen.Choose(1, 4)
            from redactedImageRelPath in Gen.Elements((string?)null, string.Empty, "REDACTED/VOL001/BATES001.tif")
            from redactedTextRelPath in Gen.Elements((string?)null, string.Empty, "REDACTED_TEXT/VOL001/BATES001.txt")
            from textRelPath in Gen.Elements((string?)null, string.Empty, "TEXT/VOL001/BATES001.txt")
            from imageRelPath in Gen.Elements((string?)null, string.Empty, "IMAGES/VOL001/BATES001.tif")
            from nativePathOverride in Gen.Elements((string?)null, string.Empty, "PLACEHOLDER/VOL001/BATES001.pdf")
            from redactionReason in Gen.Elements((string?)null, string.Empty, "PII")
            select new FileDataPropertyInput(
                index,
                folderNumber,
                folderName,
                fileName,
                filePathInZip,
                fileType,
                dataLength,
                pageCount,
                hash,
                hasHashes,
                hashAlgorithm,
                hashValue,
                hasAttachment,
                attachmentFilename,
                attachmentLength,
                hasEmail,
                hasCc,
                emailRecipient,
                emailSender,
                emailSubject,
                sentDateTicks,
                ccAddress,
                controlNumberOverride,
                batesNumberOverride,
                hasThreading,
                hasThreadAncestry,
                messageId,
                inReplyTo,
                references,
                threadId,
                isInclusive,
                threadParentId,
                hasSourceMetadata,
                metadataKeys,
                metadataValues,
                itemCount,
                redactedImageRelPath,
                redactedTextRelPath,
                textRelPath,
                imageRelPath,
                nativePathOverride,
                redactionReason);

        return Arb.From(gen, ShrinkFileDataInput);
    }

    public static Arbitrary<HashPropertyInput> HashPropertyInputArb()
    {
        var gen =
            from algorithm in Gen.Elements(HashAlgorithm.MD5, HashAlgorithm.SHA1, HashAlgorithm.SHA256)
            from length in Gen.Choose(0, 512)
            from bytes in Gen.ArrayOf(Gen.Choose(0, 255).Select(x => (byte)x), length)
            from seed in Gen.Choose(0, 1_000_000)
            select new HashPropertyInput(algorithm, bytes, seed);

        return Arb.From(gen, ShrinkHashInput);
    }

    public static Arbitrary<TiffBytesPropertyInput> TiffBytesPropertyInputArb()
    {
        var rawBytes =
            from length in Gen.Choose(0, 256)
            from content in Gen.ArrayOf(Gen.Choose(0, 255).Select(x => (byte)x), length)
            select new TiffBytesPropertyInput(content);

        // A valid header with a random first-IFD offset and tail drives the directory parser past its early returns.
        var randomDirectory =
            from bigEndian in Gen.Elements(false, true)
            from tailLength in Gen.Choose(0, 256)
            from tail in Gen.ArrayOf(Gen.Choose(0, 255).Select(x => (byte)x), tailLength)
            from ifdOffset in Gen.Choose(0, 512).Select(x => (uint)x)
            select new TiffBytesPropertyInput(HeaderWithRandomDirectory(bigEndian, ifdOffset, tail));

        return Arb.From(Gen.OneOf(rawBytes, randomDirectory), ShrinkTiffBytesInput);
    }

    public static Arbitrary<TiffChaosPropertyInput> TiffChaosPropertyInputArb()
    {
        var gen =
            from chaosTypeIndex in Gen.Choose(0, ChaosAnomalyTypes.Tiff.Count - 1)
            from seed in Gen.Choose(0, 100_000)
            select new TiffChaosPropertyInput(chaosTypeIndex, seed);

        return Arb.From(gen, ShrinkTiffChaosInput);
    }

    private static byte[] HeaderWithRandomDirectory(bool bigEndian, uint ifdOffset, byte[] tail)
    {
        var content = new byte[8 + tail.Length];
        content[0] = bigEndian ? (byte)'M' : (byte)'I';
        content[1] = content[0];
        if (bigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(content.AsSpan(2), 42);
            BinaryPrimitives.WriteUInt32BigEndian(content.AsSpan(4), ifdOffset);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(content.AsSpan(2), 42);
            BinaryPrimitives.WriteUInt32LittleEndian(content.AsSpan(4), ifdOffset);
        }

        tail.CopyTo(content, 8);
        return content;
    }

    public static Arbitrary<StrictDelimiterPropertyInput> StrictDelimiterPropertyInputArb()
    {
        var gen =
            from roleIndex in Gen.Choose(0, StrictDelimiterFlags.Count - 1)
            from spec in Gen.Elements(StrictDelimiterValues)
            select new StrictDelimiterPropertyInput(
                roleIndex,
                spec.Value,
                spec.IsValidStrict,
                spec.IsQuoteOnlyNone,
                spec.ExpectedParsed);

        return Arb.From(gen, ShrinkStrictDelimiterInput);
    }

    public static Arbitrary<LegacyDelimiterPropertyInput> LegacyDelimiterPropertyInputArb()
    {
        var gen =
            from roleIndex in Gen.Choose(0, LegacyDelimiterFlags.Count - 1)
            from value in Gen.Elements(LegacyDelimiterValues)
            select new LegacyDelimiterPropertyInput(roleIndex, value);

        return Arb.From(gen, ShrinkLegacyDelimiterInput);
    }

    public static Arbitrary<EolDelimiterPropertyInput> EolDelimiterPropertyInputArb()
    {
        var gen =
            from eol in Gen.Elements("CRLF", "LF", "CR", "crlf", "lf", "cr", "bogus", "CRLF ", string.Empty)
            from loadfileOnly in Gen.Elements(true, false)
            from productionSet in Gen.Elements(true, false)
            select new EolDelimiterPropertyInput(eol, loadfileOnly, productionSet);

        return Arb.From(gen, ShrinkEolDelimiterInput);
    }

    public static Arbitrary<ChaosSeedPropertyInput> ChaosSeedPropertyInputArb()
    {
        var gen =
            from seed in Gen.Choose(0, 1_000_000)
            from recordOrdinal in Gen.Choose(0, 9_999)
            from lineNumber in Gen.Choose(1, 500)
            from dataLength in Gen.Choose(128, 100_127)
            from pageCount in Gen.Choose(1, 50)
            from fileOrdinal in Gen.Choose(1, 99_999)
            select new ChaosSeedPropertyInput(seed, recordOrdinal, lineNumber, dataLength, pageCount, fileOrdinal);

        return Arb.From(gen, ShrinkChaosSeedInput);
    }

    public static Arbitrary<AdversarialValueTailPropertyInput> AdversarialValueTailPropertyInputArb()
    {
        var gen =
            from recordCount in Gen.Choose(1, 500)
            from targetCount in Gen.Choose(0, recordCount)
            from seed in Gen.Choose(0, 1_000_000)
            select new AdversarialValueTailPropertyInput(recordCount, targetCount, seed);

        return Arb.From(gen);
    }

    public static Arbitrary<ChaosLongPercentagePropertyInput> ChaosLongPercentagePropertyInputArb()
    {
        var gen =
            from recordCountThousands in Gen.Choose(2_685_208, 2_785_208)
            from percentageTenths in Gen.Choose(1, 999)
            select new ChaosLongPercentagePropertyInput((long)recordCountThousands * 1_000, percentageTenths);

        return Arb.From(gen, ShrinkChaosLongPercentageInput);
    }

    public static Arbitrary<ChaosSamplerSelectionPropertyInput> ChaosSamplerSelectionPropertyInputArb()
    {
        var gen =
            from totalRecords in Gen.Choose(1, 500)
            from amount in Gen.Choose(0, 100)
            from usePercentage in Gen.Elements(true, false)
            from seed in Gen.Choose(0, 1_000_000)
            select new ChaosSamplerSelectionPropertyInput(totalRecords, amount, usePercentage, seed);

        return Arb.From(gen, ShrinkChaosSamplerSelectionInput);
    }

    public static Arbitrary<AdversarialColumnKeyPropertyInput> AdversarialColumnKeyPropertyInputArb() =>
        Arb.From(
            Gen.Choose(0, 3).Select(variant => new AdversarialColumnKeyPropertyInput(variant)),
            input => input.KeyVariant == 0
                ? []
                : [input with { KeyVariant = 0 }]);

    public static Arbitrary<DatAnomalyTypePropertyInput> DatAnomalyTypePropertyInputArb()
    {
        var gen =
            from type in Gen.Elements(DatApplierChaosTypes)
            from encodingIndex in Gen.Choose(0, 2)
            select new DatAnomalyTypePropertyInput(type, encodingIndex);

        return Arb.From(gen, ShrinkDatAnomalyTypeInput);
    }

    public static Arbitrary<EmailAnomalyTypePropertyInput> EmailAnomalyTypePropertyInputArb() =>
        Gen.Elements(ChaosAnomalyTypes.Email.ToArray())
            .Select(type => new EmailAnomalyTypePropertyInput(type))
            .ToArbitrary();

    public static Arbitrary<TiffAnomalyTypePropertyInput> TiffAnomalyTypePropertyInputArb() =>
        Gen.Elements(ChaosAnomalyTypes.Tiff.ToArray())
            .Select(type => new TiffAnomalyTypePropertyInput(type))
            .ToArbitrary();

    public static Arbitrary<DatRecordAnomalyTypePropertyInput> DatRecordAnomalyTypePropertyInputArb() =>
        Gen.Elements(ChaosAnomalyTypes.DatRecordOnly.ToArray())
            .Select(type => new DatRecordAnomalyTypePropertyInput(type))
            .ToArbitrary();

    public static Arbitrary<PathPointerCollisionPropertyInput> PathPointerCollisionPropertyInputArb() =>
        Arb.From(
            Gen.Choose(1, 5).Select(depth => new PathPointerCollisionPropertyInput(depth)),
            input => input.CollisionDepth == 1
                ? []
                : [input with { CollisionDepth = 1 }]);

    public static Arbitrary<OptAnomalyTypePropertyInput> OptAnomalyTypePropertyInputArb()
    {
        var gen =
            from type in Gen.Elements(OptApplierChaosTypes)
            from pageCount in Gen.Choose(1, 20)
            select new OptAnomalyTypePropertyInput(type, pageCount);

        return Arb.From(gen, ShrinkOptAnomalyTypeInput);
    }

    public static Arbitrary<CsvAnomalyTypePropertyInput> CsvAnomalyTypePropertyInputArb() =>
        Gen.Elements(ChaosAnomalyTypes.Csv.ToArray())
            .Select(type => new CsvAnomalyTypePropertyInput(type))
            .ToArbitrary();

    public static Arbitrary<ConcordanceAnomalyTypePropertyInput> ConcordanceAnomalyTypePropertyInputArb() =>
        Gen.Elements(ChaosAnomalyTypes.Concordance.ToArray())
            .Select(type => new ConcordanceAnomalyTypePropertyInput(type))
            .ToArbitrary();

    public static Arbitrary<XmlAnomalyPropertyInput> XmlAnomalyPropertyInputArb()
    {
        var gen =
            from type in Gen.Elements(ChaosAnomalyTypes.EdrmXml.ToArray())
            from documentCount in Gen.Choose(1, 6)
            select new XmlAnomalyPropertyInput(type, documentCount);

        return Arb.From(gen, ShrinkXmlAnomalyInput);
    }

    public static Arbitrary<CrossFormatAnomalyPropertyInput> CrossFormatAnomalyPropertyInputArb()
    {
        var gen =
            from seed in Gen.Choose(0, 1_000_000)
            from type in Gen.Elements(ChaosAnomalyTypes.CrossFormat.All.ToArray())
            select new CrossFormatAnomalyPropertyInput(seed, type);

        return Arb.From(gen, ShrinkCrossFormatAnomalyInput);
    }

    public static Arbitrary<MetadataBudgetRepeatPropertyInput> MetadataBudgetRepeatPropertyInputArb() =>
        Arb.From(
            Gen.Choose(1, 300).Select(count => new MetadataBudgetRepeatPropertyInput(count)),
            input => input.RepeatCount == 1
                ? []
                : [input with { RepeatCount = 1 }]);

    public static Arbitrary<ComparisonCountsPropertyInput> ComparisonCountsPropertyInputArb()
    {
        var gen =
            from unchanged in Gen.Choose(0, 14)
            from changed in Gen.Choose(0, 14)
            from replaced in Gen.Choose(0, 14)
            from removed in Gen.Choose(0, 14)
            from added in Gen.Choose(0, 14)
            from emptyIdentifierMode in Gen.Choose(0, 2)
            select new ComparisonCountsPropertyInput(unchanged, changed, replaced, removed, added, emptyIdentifierMode);

        return Arb.From(gen, ShrinkComparisonCountsInput);
    }

    public static Arbitrary<SupplementalComparisonPropertyInput> SupplementalComparisonPropertyInputArb()
    {
        var gen =
            from priorCount in Gen.Choose(1, 25)
            from overlapCount in Gen.Choose(0, priorCount)
            from freshCount in Gen.Choose(1, 25)
            select new SupplementalComparisonPropertyInput(priorCount, overlapCount, freshCount);

        return Arb.From(gen, ShrinkSupplementalComparisonInput);
    }

    public static Arbitrary<ComparisonManifestSizePropertyInput> ComparisonManifestSizePropertyInputArb() =>
        Arb.From(
            Gen.Choose(1, 60).Select(count => new ComparisonManifestSizePropertyInput(count)),
            input => input.Count == 1
                ? []
                : [input with { Count = 1 }]);

    public static Arbitrary<BatesRangeAnalysisPropertyInput> BatesRangeAnalysisPropertyInputArb()
    {
        var gen =
            from firstSegmentCount in Gen.Choose(2, 21)
            from gapSize in Gen.Choose(1, 10)
            from secondSegmentCount in Gen.Choose(1, 15)
            select new BatesRangeAnalysisPropertyInput(firstSegmentCount, gapSize, secondSegmentCount);

        return Arb.From(gen, ShrinkBatesRangeAnalysisInput);
    }

    public static Arbitrary<DuplicateDetectionPropertyInput> DuplicateDetectionPropertyInputArb()
    {
        var gen =
            from count in Gen.Choose(2, 16)
            from interSetGap in Gen.Choose(2, 11)
            select new DuplicateDetectionPropertyInput(count, interSetGap);

        return Arb.From(gen, ShrinkDuplicateDetectionInput);
    }

    public static Arbitrary<NumberGeneratorPropertyInput> NumberGeneratorPropertyInputArb()
    {
        var gen =
            from a in Gen.Choose(-10_000, 10_000)
            from b in Gen.Choose(-10_000, 10_000)
            from distribution in Gen.Elements((string?)null, "uniform", "exponential", "gaussian", "normal")
            from folderNumber in Gen.Choose(1, 20)
            from extension in Gen.Elements("pdf", "docx", "xlsx", "eml", "tiff")
            from namedGenerator in Gen.Elements(
                "emailsubject", "md5hash", "sha1hash", "sha256hash", "reviewnote", "encoding", "timezone", "customgen")
            select new NumberGeneratorPropertyInput(
                Math.Min(a, b),
                Math.Max(a, b),
                distribution,
                folderNumber,
                extension,
                namedGenerator);

        return Arb.From(gen, ShrinkNumberGeneratorInput);
    }

    public static Arbitrary<ColumnDistributionPropertyInput> ColumnDistributionPropertyInputArb()
    {
        var gen =
            from distribution in Gen.Elements("uniform", "pareto", "weighted", "gaussian", "normal", "exponential")
            from forceAllEmpty in Gen.Elements(true, false)
            from seed in Gen.Choose(0, 1_000_000)
            select new ColumnDistributionPropertyInput(distribution, forceAllEmpty, seed);

        return Arb.From(gen, ShrinkColumnDistributionInput);
    }

    public static Arbitrary<DeviceNamePropertyInput> DeviceNamePropertyInputArb()
    {
        var gen =
            from productionName in Gen.Elements(ProductionIdReservedDeviceNames)
            from sourceName in Gen.Elements(AsciiReservedDeviceNames)
            select new DeviceNamePropertyInput(productionName, sourceName);

        return Arb.From(gen);
    }

    public static Arbitrary<SourcePathSegmentsPropertyInput> SourcePathSegmentsPropertyInputArb() =>
        Arb.From(
            Gen.Choose(1, 4).Select(count => new SourcePathSegmentsPropertyInput(count)),
            input => input.SegmentCount == 1
                ? []
                : [input with { SegmentCount = 1 }]);

    public static Arbitrary<SourceFileTypeMapPropertyInput> SourceFileTypeMapPropertyInputArb()
    {
        var gen =
            from mapping in Gen.Elements(SupportedExtensionMappings.ToArray())
            from unsupported in Gen.Elements(UnsupportedExtensions)
            from caseMask in Gen.Choose(0, 255)
            select new SourceFileTypeMapPropertyInput(
                mapping.Extension,
                mapping.CanonicalType,
                unsupported,
                caseMask);

        return Arb.From(gen, ShrinkSourceFileTypeMapInput);
    }

    public static Arbitrary<SourceCsvRoundTripPropertyInput> SourceCsvRoundTripPropertyInputArb()
    {
        var gen =
            from rowCount in Gen.Choose(1, 6)
            from caseSeed in Gen.Choose(0, 255)
            from typeIndexes in Gen.ArrayOf(Gen.Choose(0, SupportedExtensionMappings.Count - 1), rowCount)
            select new SourceCsvRoundTripPropertyInput(rowCount, typeIndexes, caseSeed);

        return Arb.From(gen, ShrinkSourceCsvRoundTripInput);
    }

    public static Arbitrary<SourceRecordIntakePropertyInput> SourceRecordIntakePropertyInputArb()
    {
        var gen =
            from mapping in Gen.Elements(SupportedExtensionMappings.ToArray())
            select new SourceRecordIntakePropertyInput(mapping.Extension, mapping.CanonicalType);

        return Arb.From(gen);
    }

    public static Arbitrary<CsvHeaderAliasPropertyInput> CsvHeaderAliasPropertyInputArb()
    {
        var gen =
            from controlAliasSeed in Gen.Choose(0, 1)
            from batesAliasSeed in Gen.Choose(0, 2)
            from caseMask in Gen.Choose(0, 255)
            select new CsvHeaderAliasPropertyInput(controlAliasSeed, batesAliasSeed, caseMask);

        return Arb.From(gen, ShrinkCsvHeaderAliasInput);
    }

    public static Arbitrary<NamingConventionPropertyInput> NamingConventionPropertyInputArb()
    {
        var gen =
            from convention in Gen.Elements(NamingConventions)
            from caseMask in Gen.Choose(0, 255)
            from tokens in Gen.ArrayOf(Gen.Elements(SampleFieldTokens), 3)
            select new NamingConventionPropertyInput(convention, caseMask, tokens[0], tokens[1], tokens[2]);

        return Arb.From(gen, ShrinkNamingConventionInput);
    }

    public static Arbitrary<CommaRunPropertyInput> CommaRunPropertyInputArb() =>
        Arb.From(
            Gen.Choose(1, 20).Select(count => new CommaRunPropertyInput(count)),
            input => input.CommaCount == 1
                ? []
                : [input with { CommaCount = 1 }]);

    private static IEnumerable<ChaosLongPercentagePropertyInput> ShrinkChaosLongPercentageInput(
        ChaosLongPercentagePropertyInput input)
    {
        if (input.RecordCount > 2_685_208_000L)
        {
            yield return input with { RecordCount = 2_685_208_000L };
        }

        if (input.PercentageTenths > 1)
        {
            yield return input with { PercentageTenths = 1 };
        }
    }

    private static IEnumerable<BatesPropertyInput> ShrinkBatesInput(BatesPropertyInput input)
    {
        if (input.Count > 1)
        {
            int halfCount = input.Count / 2;
            if (halfCount > 1)
            {
                yield return input with { Count = halfCount };
            }

            yield return input with { Count = 1 };
        }

        if (input.Start > 0)
        {
            long halfStart = input.Start / 2;
            if (halfStart > 0)
            {
                yield return input with { Start = halfStart };
            }

            yield return input with { Start = 0 };
        }

        if (input.Digits > 1)
        {
            yield return input with { Digits = Math.Max(1, input.Digits - 1) };
        }

        if (input.Prefix.Length > 0)
        {
            yield return input with { Prefix = string.Empty };
        }
    }

    private static IEnumerable<DistributionPropertyInput> ShrinkDistributionInput(DistributionPropertyInput input)
    {
        if (input.TotalFiles > 1)
        {
            int halfTotal = input.TotalFiles / 2;
            if (halfTotal > 1)
            {
                yield return input with { TotalFiles = halfTotal };
            }

            yield return input with { TotalFiles = 1 };
        }

        if (input.FolderCount > 1)
        {
            int halfFolders = input.FolderCount / 2;
            if (halfFolders > 1)
            {
                yield return input with { FolderCount = halfFolders };
            }

            yield return input with { FolderCount = 1 };
        }
    }

    private static IEnumerable<DelimitedRecordPropertyInput> ShrinkDelimitedRecordInput(DelimitedRecordPropertyInput input)
    {
        if (input.Columns.Length > 1)
        {
            int half = Math.Max(1, input.Columns.Length / 2);
            yield return input with
            {
                Columns = input.Columns[..half],
                Values = input.Values[..half],
            };
            yield return input with
            {
                Columns = input.Columns[1..],
                Values = input.Values[1..],
            };
        }

        for (int i = 0; i < input.Values.Length; i++)
        {
            if (input.Values[i].Length > 0)
            {
                var shorterValues = (string[])input.Values.Clone();
                shorterValues[i] = input.Values[i][..(input.Values[i].Length / 2)];
                yield return input with { Values = shorterValues };
            }
        }
    }

    private static IEnumerable<PathSegmentPropertyInput> ShrinkPathSegmentInput(PathSegmentPropertyInput input)
    {
        if (!string.IsNullOrEmpty(input.RawText))
        {
            if (input.RawText.Length > 2)
            {
                yield return input with { RawText = input.RawText[..(input.RawText.Length / 2)] };
            }

            if (input.RawText.Length > 1)
            {
                yield return input with { RawText = input.RawText[1..] };
                yield return input with { RawText = input.RawText[..^1] };
            }
            else
            {
                yield return input with { RawText = string.Empty };
            }
        }
    }

    private static IEnumerable<ArchiveEntrySpec> ShrinkArchiveEntrySpec(ArchiveEntrySpec spec)
    {
        if (spec.PayloadLength > 8)
        {
            yield return spec with { PayloadLength = Math.Max(8, spec.PayloadLength / 2) };
        }
    }

    private static IEnumerable<ArchiveFixturePropertyInput> ShrinkArchiveFixturePropertyInput(ArchiveFixturePropertyInput input)
    {
        if (input.Entries.Length > 1)
        {
            int half = input.Entries.Length / 2;
            if (half > 1)
            {
                yield return input with { Entries = input.Entries[..half] };
            }

            yield return input with { Entries = [input.Entries[0]] };
        }

        if (input.Entries.Length == 1 && input.Entries[0].PayloadLength > 8)
        {
            var shorter = (ArchiveEntrySpec[])input.Entries.Clone();
            shorter[0] = shorter[0] with { PayloadLength = Math.Max(8, shorter[0].PayloadLength / 2) };
            yield return input with { Entries = shorter };
        }

        if (input.Seed > 0)
        {
            int halfSeed = input.Seed / 2;
            if (halfSeed > 0)
            {
                yield return input with { Seed = halfSeed };
            }

            yield return input with { Seed = 0 };
        }

        if (input.IsCanonicalSuite && input.RawSuiteInput != input.SuiteName)
        {
            yield return input with { RawSuiteInput = input.SuiteName };
        }

        if (input.SingleMutationCaseIndex > 0)
        {
            yield return input with { SingleMutationCaseIndex = input.SingleMutationCaseIndex / 2 };
            yield return input with { SingleMutationCaseIndex = 0 };
        }

        if (input.SuiteCaseIndex > 0)
        {
            yield return input with { SuiteCaseIndex = input.SuiteCaseIndex / 2 };
            yield return input with { SuiteCaseIndex = 0 };
        }
    }

    private static IEnumerable<DeflateStoredBlockPropertyInput> ShrinkDeflateStoredBlockPropertyInput(
        DeflateStoredBlockPropertyInput input)
    {
        if (input.PayloadLength > 0)
        {
            yield return input with { PayloadLength = input.PayloadLength / 2 };
            yield return input with { PayloadLength = 0 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<OrderingWindowPropertyInput> ShrinkOrderingWindowInput(OrderingWindowPropertyInput input)
    {
        if (input.WindowSize > 1)
        {
            yield return input with { WindowSize = Math.Max(1, input.WindowSize / 2) };
        }

        if (input.ItemCount > 1)
        {
            int half = input.ItemCount / 2;
            if (half > 1)
            {
                yield return input with
                {
                    ItemCount = half,
                    CompletionOrder = Enumerable.Range(1, half).ToArray(),
                    CommitsBeforeProbe = Math.Min(input.CommitsBeforeProbe, half),
                };
            }

            yield return input with
            {
                ItemCount = 1,
                CompletionOrder = [1],
                CommitsBeforeProbe = Math.Min(input.CommitsBeforeProbe, 1),
            };
        }

        if (input.CommitsBeforeProbe > 0)
        {
            yield return input with { CommitsBeforeProbe = 0 };
        }
    }

    private static IEnumerable<CliFlagCombinationPropertyInput> ShrinkCliFlagCombinationInput(CliFlagCombinationPropertyInput input)
    {
        if (input.HasFileType)
        {
            yield return input with { HasFileType = false };
        }

        if (input.HasFileTypes)
        {
            yield return input with { HasFileTypes = false };
        }

        if (input.HasCount)
        {
            yield return input with { HasCount = false };
        }

        if (input.LoadfileOnly)
        {
            yield return input with { LoadfileOnly = false };
        }

        if (input.ProductionSet)
        {
            yield return input with { ProductionSet = false };
        }

        if (input.RedactedProduction)
        {
            yield return input with { RedactedProduction = false };
        }

        if (input.HasBatesPrefix)
        {
            yield return input with { HasBatesPrefix = false };
        }

        if (input.HasColumnProfile)
        {
            yield return input with { HasColumnProfile = false };
        }

        if (input.HasSourceInput)
        {
            yield return input with { HasSourceInput = false };
        }

        if (input.HasSourcePathMode)
        {
            yield return input with { HasSourcePathMode = false };
        }
    }

    private static IEnumerable<FileDataPropertyInput> ShrinkFileDataInput(FileDataPropertyInput input)
    {
        if (input.DataLength > 0)
        {
            yield return input with { DataLength = input.DataLength / 2 };
            yield return input with { DataLength = 0 };
        }

        if (input.PageCount > 0)
        {
            yield return input with { PageCount = input.PageCount / 2 };
            yield return input with { PageCount = 0 };
        }

        if (input.AttachmentLength > 0)
        {
            yield return input with { AttachmentLength = input.AttachmentLength / 2 };
            yield return input with { AttachmentLength = 0 };
        }

        if (input.FolderNumber > 0)
        {
            yield return input with { FolderNumber = input.FolderNumber / 2 };
            yield return input with { FolderNumber = 0 };
        }

        if (input.HasAttachment)
        {
            yield return input with { HasAttachment = false };
        }

        if (input.HasEmail)
        {
            yield return input with { HasEmail = false };
        }

        if (input.HasThreading)
        {
            yield return input with { HasThreading = false };
        }

        if (input.HasHashes)
        {
            yield return input with { HasHashes = false };
        }

        if (input.HasSourceMetadata)
        {
            yield return input with { HasSourceMetadata = false };
        }

        if (input.ItemCount > 1)
        {
            yield return input with { ItemCount = input.ItemCount - 1 };
            yield return input with { ItemCount = 1 };
        }
    }

    private static IEnumerable<HashPropertyInput> ShrinkHashInput(HashPropertyInput input)
    {
        if (input.Data.Length > 0)
        {
            yield return input with { Data = input.Data[..(input.Data.Length / 2)] };
            yield return input with { Data = [] };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<TiffBytesPropertyInput> ShrinkTiffBytesInput(TiffBytesPropertyInput input)
    {
        if (input.Content.Length > 0)
        {
            yield return input with { Content = input.Content[..(input.Content.Length / 2)] };
            yield return input with { Content = [] };
        }
    }

    private static IEnumerable<TiffChaosPropertyInput> ShrinkTiffChaosInput(TiffChaosPropertyInput input)
    {
        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<StrictDelimiterPropertyInput> ShrinkStrictDelimiterInput(StrictDelimiterPropertyInput input)
    {
        if (input.RoleIndex > 0)
        {
            yield return input with { RoleIndex = input.RoleIndex / 2 };
            yield return input with { RoleIndex = 0 };
        }

        if (input.Value.Length > 0)
        {
            yield return input with
            {
                Value = string.Empty,
                IsValidStrict = true,
                IsQuoteOnlyNone = false,
                ExpectedParsed = string.Empty,
            };
        }
    }

    private static IEnumerable<LegacyDelimiterPropertyInput> ShrinkLegacyDelimiterInput(LegacyDelimiterPropertyInput input)
    {
        if (input.RoleIndex > 0)
        {
            yield return input with { RoleIndex = input.RoleIndex / 2 };
            yield return input with { RoleIndex = 0 };
        }

        if (input.Value.Length > 0)
        {
            yield return input with { Value = input.Value[..(input.Value.Length / 2)] };
            yield return input with { Value = string.Empty };
        }
    }

    private static IEnumerable<EolDelimiterPropertyInput> ShrinkEolDelimiterInput(EolDelimiterPropertyInput input)
    {
        if (input.Eol.Length > 0)
        {
            yield return input with { Eol = input.Eol[..(input.Eol.Length / 2)] };
            yield return input with { Eol = string.Empty };
        }

        if (input.LoadfileOnly)
        {
            yield return input with { LoadfileOnly = false };
        }

        if (input.ProductionSet)
        {
            yield return input with { ProductionSet = false };
        }
    }

    private static IEnumerable<ChaosSeedPropertyInput> ShrinkChaosSeedInput(ChaosSeedPropertyInput input)
    {
        if (input.RecordOrdinal > 0)
        {
            yield return input with { RecordOrdinal = input.RecordOrdinal / 2 };
            yield return input with { RecordOrdinal = 0 };
        }

        if (input.LineNumber > 1)
        {
            yield return input with { LineNumber = input.LineNumber / 2 };
            yield return input with { LineNumber = 1 };
        }

        if (input.DataLength > 128)
        {
            yield return input with { DataLength = Math.Max(128, input.DataLength / 2) };
        }

        if (input.PageCount > 1)
        {
            yield return input with { PageCount = input.PageCount / 2 };
            yield return input with { PageCount = 1 };
        }

        if (input.FileOrdinal > 1)
        {
            yield return input with { FileOrdinal = input.FileOrdinal / 2 };
            yield return input with { FileOrdinal = 1 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    public static Arbitrary<MetadataFlagCombinationInput> MetadataFlagCombinationInputArb()
    {
        var profiles = new[]
        {
            null,
            "minimal",
            "standard",
            "litigation",
            "full",
            "legacywithmetadata",
            "legacyeml",
            "legacywithcollectionmetadata",
        };

        var prefixes = new[] { "DOC", "BATES", "PROD_", string.Empty };

        var gen =
            from meta in Gen.Elements(true, false)
            from custodian in Gen.Elements(true, false)
            from dateRange in Gen.Elements(true, false)
            from fileSize in Gen.Elements(true, false)
            from pageCount in Gen.Elements(true, false)
            from hash in Gen.Elements(true, false)
            from nativePath in Gen.Elements(true, false)
            from textPath in Gen.Elements(true, false)
            from emailFields in Gen.Elements(true, false)
            from compression in Gen.Elements(true, false)
            from profile in Gen.Elements(profiles)
            from hasBates in Gen.Elements(true, false)
            from batesPrefix in Gen.Elements(prefixes)
            from batesStart in Gen.Choose(0, 50_000)
            from batesDigits in Gen.Choose(1, 10)
            from isProd in Gen.Elements(true, false)
            from volSize in Gen.Choose(100, 5000)
            from rollingMode in Gen.Elements(RollingBatesMode.Continuous, RollingBatesMode.Restart)
            from attachmentRate in Gen.Choose(0, 100)
            from fileCount in Gen.Choose(1, 10)
            from seed in Gen.Choose(0, 100_000)
            let bates = hasBates
                ? new BatesNumberConfig { Prefix = batesPrefix, Start = batesStart, Digits = batesDigits }
                : null
            let prod = isProd
                ? new ProductionConfig { ProductionSet = true, VolumeSize = volSize, RollingBatesMode = rollingMode }
                : null
            select new MetadataFlagCombinationInput(
                meta, custodian, dateRange, fileSize, pageCount, hash,
                nativePath, textPath, emailFields, compression, profile,
                bates, prod, attachmentRate, fileCount, seed);

        return Arb.From(gen, ShrinkMetadataFlagCombinationInput);
    }

    public static Arbitrary<EmitterPropertyInput> EmitterPropertyInputArb()
    {
        var encodings = new[] { "UTF-8", "UTF-16LE", "ANSI", "ASCII" };
        var eols = new[] { "CRLF", "LF", "CR" };

        var gen =
            from enc in Gen.Elements(encodings)
            from bom in Gen.Elements(true, false)
            from eol in Gen.Elements(eols)
            from hasHeader in Gen.Elements(true, false)
            from recordCount in Gen.Choose(0, 10)
            from colCount in Gen.Choose(1, 5)
            from seed in Gen.Choose(0, 100_000)
            select new EmitterPropertyInput(enc, bom, eol, hasHeader, recordCount, colCount, seed);

        return Arb.From(gen, ShrinkEmitterPropertyInput);
    }

    public static Arbitrary<XmlLoadFilePropertyInput> XmlLoadFilePropertyInputArb()
    {
        var sampleStrings = new[]
        {
            "Normal Text",
            "Special & < > \" ' Characters",
            "Unicode: 日本語, Español (ñ), Greek (Ω)",
            "Whitespace: \t spaces and \r\n newlines",
            string.Empty,
            "Control Chars: \t \n \r",
            "A &amp; B &lt; C &gt; D",
        };

        var gen =
            from count in Gen.Choose(1, 8)
            from withFamilies in Gen.Elements(true, false)
            from withText in Gen.Elements(true, false)
            from withHash in Gen.Elements(true, false)
            from rate in Gen.Choose(0, 100)
            from seed in Gen.Choose(0, 100_000)
            from meta in Gen.Elements(sampleStrings)
            select new XmlLoadFilePropertyInput(count, withFamilies, withText, withHash, rate, seed, meta);

        return Arb.From(gen, ShrinkXmlLoadFileInput);
    }

    public static Arbitrary<FamilyPlanPropertyInput> FamilyPlanPropertyInputArb()
    {
        var gen =
            from count in Gen.Choose(1, 20)
            from rate in Gen.Choose(0, 100).Select(x => (double)x)
            from seed in Gen.Choose(0, 100_000)
            select new FamilyPlanPropertyInput(count, rate, seed);

        return Arb.From(gen, ShrinkFamilyPlanInput);
    }

    public static Arbitrary<AuditWriterPropertyInput> AuditWriterPropertyInputArb()
    {
        var gen =
            from count in Gen.Choose(1, 15)
            from rate in Gen.Choose(0, 100)
            from withFamilies in Gen.Elements(true, false)
            from isLoadfileOnly in Gen.Elements(true, false)
            from fmt in Gen.Elements(Enum.GetValues<LoadFileFormat>())
            from seed in Gen.Choose(0, 100_000)
            select new AuditWriterPropertyInput(count, rate, withFamilies, isLoadfileOnly, fmt, seed);

        return Arb.From(gen, ShrinkAuditWriterInput);
    }

    /// <summary>
    /// Number of single-fault categories <c>ValidationPropertyTests</c> can inject into a
    /// standard-mode output (PostGenerationValidator property). The property folds the
    /// generator's wider <c>MutationType</c> draw onto this count with a modulus, so it must
    /// stay equal to the property's fault-injection switch arity.
    /// </summary>
    public const int PostGenerationFaultCount = 4;

    /// <summary>
    /// Number of single-fault categories <c>ValidationPropertyTests</c> can inject into a
    /// synthetic Production Set (ProductionSetPostValidator property). Shared with the
    /// generator so the modulus in the property and this range cannot drift apart.
    /// </summary>
    public const int ProductionSetFaultCount = 15;

    public static Arbitrary<ValidationMutationPropertyInput> ValidationMutationPropertyInputArb()
    {
        var gen =
            from fileCount in Gen.Choose(2, 6)
            from mutationType in Gen.Choose(0, ProductionSetFaultCount - 1)
            from priorStart in Gen.Choose(1, 50_000)
            from priorLength in Gen.Choose(0, 50)
            from plannedOffset in Gen.Choose(-60, 60)
            from plannedLength in Gen.Choose(0, 50)
            from secondBaselineGap in Gen.Choose(0, 2)
            from placement in Gen.Choose(0, 3)
            from placementOffset in Gen.Choose(0, priorLength)
            from prefixCount in Gen.Choose(1, 6)
            from rawStarts in Gen.ArrayOf(Gen.Choose(1, 50_000), prefixCount)
            from sequenceNumber in Gen.Choose(1, prefixCount)
            from useRestartMode in Gen.Elements(true, false)
            from useExplicitStarts in Gen.Elements(true, false)
            from volumeSeed in Gen.Choose(0, 999_999)
            select new ValidationMutationPropertyInput(
                fileCount,
                mutationType,
                priorStart,
                priorLength,
                Math.Max(1, priorStart + plannedOffset),
                plannedLength,
                secondBaselineGap,
                placement,
                placementOffset,
                prefixCount,
                ToStrictlyIncreasing(rawStarts),
                sequenceNumber,
                useRestartMode,
                useExplicitStarts,
                volumeSeed);

        return Arb.From(gen, ShrinkValidationMutationInput);
    }

    public static Arbitrary<ChaosExpectationCaseInput> ChaosExpectationCaseInputArb()
    {
        var gen =
            from recordCount in Gen.Choose(1, 8)
            from anomalyCount in Gen.Choose(0, recordCount)
            from lineSeed in Gen.Choose(0, 7)
            from typeSeed in Gen.Choose(0, 3)
            from mutationKind in Gen.Choose(0, 3)
            select new ChaosExpectationCaseInput(recordCount, anomalyCount, lineSeed, typeSeed, mutationKind);

        return Arb.From(gen, ShrinkChaosExpectationCaseInput);
    }

    /// <summary>
    /// Sorts the raw per-volume starts and adds a fixed spacing so every element is
    /// strictly greater than its predecessor. Rolling volume Bates transitions are only
    /// observable when consecutive volumes cannot collide, so the generator enforces the
    /// precondition instead of leaving the test to discard non-increasing draws.
    /// </summary>
    private static int[] ToStrictlyIncreasing(int[] rawStarts)
    {
        var sorted = (int[])rawStarts.Clone();
        Array.Sort(sorted);
        for (var i = 0; i < sorted.Length; i++)
        {
            sorted[i] += i * 1_000;
        }

        return sorted;
    }

    public static Arbitrary<CodedGeneratorPropertyInput> CodedGeneratorPropertyInputArb()
    {
        var samplePools = new[]
        {
            new[] { "Alpha", "Beta", "Gamma", "Delta" },
            new[] { "Red", "Green", "Blue", "Yellow", "Orange" },
            new[] { "CatA", "CatB" },
            new[] { "SoleCategory" },
            new[] { "Dup1", "Dup1", "Dup2", "Dup2", "Unique" },
        };

        var gen =
            from pool in Gen.Elements(samplePools)
            from hasIndices in Gen.Elements(true, false)
            from multiValue in Gen.Elements(true, false)
            from minCount in Gen.Choose(1, 3)
            from maxCount in Gen.Choose(3, 5)
            from docIndex in Gen.Choose(0, 50)
            from seed in Gen.Choose(0, 100_000)
            let indices = hasIndices ? Enumerable.Range(0, 10).Select(i => (i + seed) % pool.Length).ToArray() : null
            select new CodedGeneratorPropertyInput(pool, indices, multiValue, minCount, Math.Max(minCount, maxCount), docIndex, seed);

        return Arb.From(gen, ShrinkCodedGeneratorInput);
    }

    private static IEnumerable<MetadataFlagCombinationInput> ShrinkMetadataFlagCombinationInput(MetadataFlagCombinationInput input)
    {
        if (input.FileCount > 1)
        {
            int half = input.FileCount / 2;
            if (half > 1)
            {
                yield return input with { FileCount = half };
            }

            yield return input with { FileCount = 1 };
        }

        if (input.AttachmentRate > 0)
        {
            yield return input with { AttachmentRate = input.AttachmentRate / 2 };
            yield return input with { AttachmentRate = 0 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }

        if (input.ColumnProfile is not null)
        {
            yield return input with { ColumnProfile = null };
        }

        if (input.BatesConfig is not null)
        {
            yield return input with { BatesConfig = null };
        }

        if (input.ProductionConfig is not null)
        {
            yield return input with { ProductionConfig = null };
        }

        if (input.IncludeEmailFields)
        {
            yield return input with { IncludeEmailFields = false };
        }

        if (input.IncludePageCount)
        {
            yield return input with { IncludePageCount = false };
        }

        if (input.IncludeTextPath)
        {
            yield return input with { IncludeTextPath = false };
        }

        if (input.IncludeMetadata)
        {
            yield return input with { IncludeMetadata = false };
        }

        if (input.IncludeHash)
        {
            yield return input with { IncludeHash = false };
        }

        if (input.IncludeCompressionMethod)
        {
            yield return input with { IncludeCompressionMethod = false };
        }

        if (input.IncludeDateRange)
        {
            yield return input with { IncludeDateRange = false };
        }

        if (input.IncludeCustodian)
        {
            yield return input with { IncludeCustodian = false };
        }

        if (input.IncludeFileSize)
        {
            yield return input with { IncludeFileSize = false };
        }

        if (input.IncludeNativePath)
        {
            yield return input with { IncludeNativePath = false };
        }
    }

    private static IEnumerable<EmitterPropertyInput> ShrinkEmitterPropertyInput(EmitterPropertyInput input)
    {
        if (input.RecordCount > 0)
        {
            yield return input with { RecordCount = input.RecordCount / 2 };
            yield return input with { RecordCount = 0 };
        }

        if (input.ColumnCount > 1)
        {
            yield return input with { ColumnCount = Math.Max(1, input.ColumnCount / 2) };
            yield return input with { ColumnCount = 1 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }

        if (input.HasHeader)
        {
            yield return input with { HasHeader = false };
        }
    }

    private static IEnumerable<XmlLoadFilePropertyInput> ShrinkXmlLoadFileInput(XmlLoadFilePropertyInput input)
    {
        if (input.FileCount > 1)
        {
            yield return input with { FileCount = input.FileCount / 2 };
            yield return input with { FileCount = 1 };
        }

        if (input.AttachmentRate > 0)
        {
            yield return input with { AttachmentRate = input.AttachmentRate / 2 };
            yield return input with { AttachmentRate = 0 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }

        if (input.WithFamilies)
        {
            yield return input with { WithFamilies = false };
        }

        if (input.WithText)
        {
            yield return input with { WithText = false };
        }

        if (input.WithHash)
        {
            yield return input with { WithHash = false };
        }
    }

    private static IEnumerable<FamilyPlanPropertyInput> ShrinkFamilyPlanInput(FamilyPlanPropertyInput input)
    {
        if (input.FileCount > 1)
        {
            int half = input.FileCount / 2;
            if (half > 1)
            {
                yield return input with { FileCount = half };
            }

            yield return input with { FileCount = 1 };
        }

        if (input.AttachmentRate > 0.0)
        {
            yield return input with { AttachmentRate = input.AttachmentRate / 2.0 };
            yield return input with { AttachmentRate = 0.0 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<AuditWriterPropertyInput> ShrinkAuditWriterInput(AuditWriterPropertyInput input)
    {
        if (input.FileCount > 1)
        {
            int half = input.FileCount / 2;
            if (half > 1)
            {
                yield return input with { FileCount = half };
            }

            yield return input with { FileCount = 1 };
        }

        if (input.AttachmentRate > 0)
        {
            yield return input with { AttachmentRate = input.AttachmentRate / 2 };
            yield return input with { AttachmentRate = 0 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }

        if (input.WithFamilies)
        {
            yield return input with { WithFamilies = false };
        }

        if (input.IsLoadfileOnly)
        {
            yield return input with { IsLoadfileOnly = false };
        }
    }

    private static IEnumerable<CodedGeneratorPropertyInput> ShrinkCodedGeneratorInput(CodedGeneratorPropertyInput input)
    {
        if (input.Categories.Length > 2)
        {
            var shorter = input.Categories[..(input.Categories.Length / 2)];
            yield return input with
            {
                Categories = shorter,
                DistributionIndices = input.DistributionIndices?
                    .Select(i => i % shorter.Length)
                    .ToArray(),
            };
        }

        if (input.DocumentIndex > 0)
        {
            yield return input with { DocumentIndex = input.DocumentIndex / 2 };
            yield return input with { DocumentIndex = 0 };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<ValidationMutationPropertyInput> ShrinkValidationMutationInput(ValidationMutationPropertyInput input)
    {
        if (input.FileCount > 2)
        {
            int half = input.FileCount / 2;
            if (half >= 2)
            {
                yield return input with { FileCount = half };
            }

            yield return input with { FileCount = 2 };
        }

        if (input.MutationType > 0)
        {
            yield return input with { MutationType = input.MutationType / 2 };
            yield return input with { MutationType = 0 };
        }

        if (input.PrefixCount > 1)
        {
            int half = input.PrefixCount / 2;
            if (half > 1)
            {
                yield return input with
                {
                    PrefixCount = half,
                    BatesStarts = input.BatesStarts[..half],
                    SequenceNumber = Math.Min(input.SequenceNumber, half),
                };
            }

            yield return input with
            {
                PrefixCount = 1,
                BatesStarts = input.BatesStarts[..1],
                SequenceNumber = 1,
            };
        }

        if (input.SequenceNumber > 1)
        {
            yield return input with { SequenceNumber = input.SequenceNumber - 1 };
            yield return input with { SequenceNumber = 1 };
        }

        if (input.PriorLength > 0)
        {
            yield return input with { PriorLength = input.PriorLength - 1 };
            yield return input with { PriorLength = 0 };
        }

        if (input.PlannedLength > 0)
        {
            yield return input with { PlannedLength = input.PlannedLength - 1 };
            yield return input with { PlannedLength = 0 };
        }

        if (input.UseExplicitStarts)
        {
            yield return input with { UseExplicitStarts = false };
        }

        if (input.UseRestartMode)
        {
            yield return input with { UseRestartMode = false };
        }

        if (input.SecondBaselineGap > 0)
        {
            yield return input with { SecondBaselineGap = 0 };
        }

        if (input.Placement > 0)
        {
            yield return input with { Placement = 0 };
        }

        if (input.PlacementOffset > 0)
        {
            yield return input with { PlacementOffset = 0 };
        }

        if (input.VolumeSeed > 0)
        {
            yield return input with { VolumeSeed = input.VolumeSeed / 2 };
            yield return input with { VolumeSeed = 0 };
        }
    }

    private static IEnumerable<ChaosExpectationCaseInput> ShrinkChaosExpectationCaseInput(ChaosExpectationCaseInput input)
    {
        if (input.RecordCount > 1)
        {
            int half = input.RecordCount / 2;
            if (half >= 1)
            {
                yield return input with { RecordCount = half, AnomalyCount = Math.Min(input.AnomalyCount, half) };
            }

            yield return input with { RecordCount = 1, AnomalyCount = Math.Min(input.AnomalyCount, 1) };
        }

        if (input.AnomalyCount > 0)
        {
            yield return input with { AnomalyCount = 0 };
        }

        if (input.LineSeed > 0)
        {
            yield return input with { LineSeed = 0 };
        }

        if (input.TypeSeed > 0)
        {
            yield return input with { TypeSeed = 0 };
        }

        if (input.MutationKind > 0)
        {
            yield return input with { MutationKind = 0 };
        }
    }

    private static IEnumerable<BatesIncrementPropertyInput> ShrinkBatesIncrementInput(BatesIncrementPropertyInput input)
    {
        if (input.Increment > 1)
        {
            yield return input with { Increment = 1 };
        }
    }

    private static IEnumerable<ProductionSetPlanPropertyInput> ShrinkProductionSetPlanInput(
        ProductionSetPlanPropertyInput input)
    {
        if (input.FileCount > 1)
        {
            yield return input with { FileCount = Math.Max(1, input.FileCount / 2) };
            yield return input with { FileCount = 1 };
        }

        if (input.VolumeSize > 1)
        {
            yield return input with { VolumeSize = 1 };
        }

        if (input.RedactedProduction)
        {
            yield return input with { RedactedProduction = false };
        }
    }

    private static IEnumerable<RollingProductionSetPropertyInput> ShrinkRollingProductionSetInput(
        RollingProductionSetPropertyInput input)
    {
        if (input.FileCount > 1)
        {
            yield return input with { FileCount = Math.Max(1, input.FileCount / 2) };
            yield return input with { FileCount = 1 };
        }

        if (input.RollingIndex > 1)
        {
            yield return input with { RollingIndex = 1 };
        }
    }

    private static IEnumerable<ChaosSamplerSelectionPropertyInput> ShrinkChaosSamplerSelectionInput(
        ChaosSamplerSelectionPropertyInput input)
    {
        if (input.TotalRecords > 1)
        {
            yield return input with { TotalRecords = Math.Max(1, input.TotalRecords / 2) };
            yield return input with { TotalRecords = 1 };
        }

        if (input.Amount > 0)
        {
            yield return input with { Amount = input.Amount / 2 };
            yield return input with { Amount = 0 };
        }

        if (input.UsePercentage)
        {
            yield return input with { UsePercentage = false };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<DatAnomalyTypePropertyInput> ShrinkDatAnomalyTypeInput(DatAnomalyTypePropertyInput input)
    {
        if (input.EncodingIndex > 0)
        {
            yield return input with { EncodingIndex = 0 };
        }
    }

    private static IEnumerable<OptAnomalyTypePropertyInput> ShrinkOptAnomalyTypeInput(OptAnomalyTypePropertyInput input)
    {
        if (input.PageCount > 1)
        {
            yield return input with { PageCount = 1 };
        }
    }

    private static IEnumerable<XmlAnomalyPropertyInput> ShrinkXmlAnomalyInput(XmlAnomalyPropertyInput input)
    {
        if (input.DocumentCount > 1)
        {
            yield return input with { DocumentCount = 1 };
        }
    }

    private static IEnumerable<CrossFormatAnomalyPropertyInput> ShrinkCrossFormatAnomalyInput(
        CrossFormatAnomalyPropertyInput input)
    {
        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<ComparisonCountsPropertyInput> ShrinkComparisonCountsInput(
        ComparisonCountsPropertyInput input)
    {
        if (input.Unchanged > 0)
        {
            yield return input with { Unchanged = 0 };
        }

        if (input.Changed > 0)
        {
            yield return input with { Changed = 0 };
        }

        if (input.Replaced > 0)
        {
            yield return input with { Replaced = 0 };
        }

        if (input.Removed > 0)
        {
            yield return input with { Removed = 0 };
        }

        if (input.Added > 0)
        {
            yield return input with { Added = 0 };
        }

        if (input.EmptyIdentifierMode > 0)
        {
            yield return input with { EmptyIdentifierMode = 0 };
        }
    }

    private static IEnumerable<SupplementalComparisonPropertyInput> ShrinkSupplementalComparisonInput(
        SupplementalComparisonPropertyInput input)
    {
        if (input.PriorCount > 1)
        {
            int half = Math.Max(1, input.PriorCount / 2);
            yield return input with { PriorCount = half, OverlapCount = Math.Min(input.OverlapCount, half) };
            yield return input with { PriorCount = 1, OverlapCount = Math.Min(input.OverlapCount, 1) };
        }

        if (input.OverlapCount > 0)
        {
            yield return input with { OverlapCount = 0 };
        }

        if (input.FreshCount > 1)
        {
            yield return input with { FreshCount = Math.Max(1, input.FreshCount / 2) };
            yield return input with { FreshCount = 1 };
        }
    }

    private static IEnumerable<BatesRangeAnalysisPropertyInput> ShrinkBatesRangeAnalysisInput(
        BatesRangeAnalysisPropertyInput input)
    {
        if (input.FirstSegmentCount > 2)
        {
            yield return input with { FirstSegmentCount = 2 };
        }

        if (input.GapSize > 1)
        {
            yield return input with { GapSize = 1 };
        }

        if (input.SecondSegmentCount > 1)
        {
            yield return input with { SecondSegmentCount = 1 };
        }
    }

    private static IEnumerable<DuplicateDetectionPropertyInput> ShrinkDuplicateDetectionInput(
        DuplicateDetectionPropertyInput input)
    {
        if (input.Count > 2)
        {
            yield return input with { Count = 2 };
        }

        if (input.InterSetGap > 2)
        {
            yield return input with { InterSetGap = 2 };
        }
    }

    private static IEnumerable<NumberGeneratorPropertyInput> ShrinkNumberGeneratorInput(NumberGeneratorPropertyInput input)
    {
        if (input.Min < 0)
        {
            int half = Math.Min(input.Max, input.Min / 2);
            if (half != input.Min)
            {
                yield return input with { Min = half };
            }
        }

        if (input.Max > 0)
        {
            int half = Math.Max(input.Min, input.Max / 2);
            if (half != input.Max)
            {
                yield return input with { Max = half };
            }
        }

        if (input.Distribution is not null)
        {
            yield return input with { Distribution = null };
        }

        if (input.FolderNumber > 1)
        {
            yield return input with { FolderNumber = 1 };
        }
    }

    private static IEnumerable<ColumnDistributionPropertyInput> ShrinkColumnDistributionInput(
        ColumnDistributionPropertyInput input)
    {
        if (input.ForceAllEmpty)
        {
            yield return input with { ForceAllEmpty = false };
        }

        if (input.Seed > 0)
        {
            yield return input with { Seed = input.Seed / 2 };
            yield return input with { Seed = 0 };
        }
    }

    private static IEnumerable<SourceFileTypeMapPropertyInput> ShrinkSourceFileTypeMapInput(
        SourceFileTypeMapPropertyInput input)
    {
        if (input.CaseMask > 0)
        {
            yield return input with { CaseMask = 0 };
        }
    }

    private static IEnumerable<SourceCsvRoundTripPropertyInput> ShrinkSourceCsvRoundTripInput(
        SourceCsvRoundTripPropertyInput input)
    {
        if (input.RowCount > 1)
        {
            int half = Math.Max(1, input.RowCount / 2);
            yield return input with { RowCount = half, TypeIndexes = input.TypeIndexes[..half] };
            yield return input with { RowCount = 1, TypeIndexes = [input.TypeIndexes[0]] };
        }

        if (input.CaseSeed > 0)
        {
            yield return input with { CaseSeed = 0 };
        }

        if (input.TypeIndexes.Any(index => index > 0))
        {
            yield return input with { TypeIndexes = Array.ConvertAll(input.TypeIndexes, index => index > 0 ? 0 : index) };
        }
    }

    private static IEnumerable<CsvHeaderAliasPropertyInput> ShrinkCsvHeaderAliasInput(CsvHeaderAliasPropertyInput input)
    {
        if (input.ControlAliasSeed > 0 || input.BatesAliasSeed > 0 || input.CaseMask > 0)
        {
            yield return new CsvHeaderAliasPropertyInput(0, 0, 0);
        }
    }

    private static IEnumerable<NamingConventionPropertyInput> ShrinkNamingConventionInput(
        NamingConventionPropertyInput input)
    {
        if (input.CaseMask > 0)
        {
            yield return input with { CaseMask = 0 };
        }
    }
}
