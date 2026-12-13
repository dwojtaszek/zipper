using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Zipper.ArchiveTests;

/// <summary>
/// One recipe entry: a fixed name, a seed-varying payload of the given length (or a
/// verbatim prefix for scenarios that need specific bytes), and the compression method.
/// <see cref="Directory"/> entries end with '/' and carry no payload; slash-named
/// policy entries (ticket #875) are files with a trailing-slash name and keep theirs.
/// </summary>
internal sealed record ArchiveTestRecipeEntry(
    string Name,
    int Length,
    string PayloadCodec,
    bool IsDirectory,
    byte[]? PayloadPrefix,
    bool IsPolicyName = false,
    bool IsBoundedDeepName = false,
    uint ExternalAttributes = 0,
    byte? HostSystem = null)
{
    internal static ArchiveTestRecipeEntry File(string name, int length, string payloadCodec = "deflate") =>
        new(name, length, payloadCodec, IsDirectory: false, PayloadPrefix: null);

    internal static ArchiveTestRecipeEntry Directory(string name) =>
        new(name, 0, "stored", IsDirectory: true, PayloadPrefix: null);

    /// <summary>
    /// A policy-sensitive entry (ticket #842): the name is written verbatim — the name
    /// bytes are themselves the hazard under test, so generation-time path validation
    /// is bypassed on purpose (the extractor-facing guards in SourcePathSanitizer and
    /// PathValidator stay untouched). The payload is tiny inert ASCII text; duplicate
    /// and collision variants must carry different texts so overwrite choices stay
    /// observable by content hash. Optional Unix external attributes and host system
    /// mark symlink entries (S_IFLNK type bits; building the Archive bytes never
    /// creates an OS symlink).
    /// </summary>
    internal static ArchiveTestRecipeEntry PolicyFile(string name, string text, uint externalAttributes = 0, byte? hostSystem = null) =>
        new(
            name, text.Length, "stored", IsDirectory: false, PayloadPrefix: Encoding.ASCII.GetBytes(text),
            IsPolicyName: true, ExternalAttributes: externalAttributes, HostSystem: hostSystem);

    /// <summary>
    /// A file whose path is under test uses the bounded deep-path guard in place
    /// of the ordinary depth-2 guard. The payload is fixed across Cases and Seeds.
    /// </summary>
    internal static ArchiveTestRecipeEntry DeepPathFile(string name, string text) =>
        new(
            name, text.Length, "stored", IsDirectory: false, PayloadPrefix: Encoding.ASCII.GetBytes(text),
            IsBoundedDeepName: true);
}

internal sealed record ArchiveTestRecipe(IReadOnlyList<ArchiveTestRecipeEntry> Entries);

/// <summary>
/// A Case Key in the finite Archive Test catalog: revisions, classification, suite
/// membership, and the baseline recipe (REQ-208). Malformed cases name their
/// <see cref="ControlCaseKey"/> and an ordered <see cref="Mutations"/> chain: the
/// control's bytes plus the recorded chain reconstruct the fixture (a single-element
/// chain is the one-mutation form; ticket #843 adds finite, explicit multi-mutation
/// chains — never a cross-product of every mutation). Suite selection never changes a
/// case's bytes; it only selects which cases run.
/// </summary>
internal sealed record ArchiveTestCaseDefinition(
    string CaseKey,
    int CaseRevision,
    int ExpectationRevision,
    string Classification,
    IReadOnlyList<string> Suites,
    ArchiveTestRecipe Recipe,
    string? ControlCaseKey = null,
    IReadOnlyList<ArchiveTestMutationKind>? Mutations = null,
    ArchiveControlConstruction? Construction = null,
    IReadOnlyList<ArchiveTestAdapterCheck>? AdapterChecks = null,
    ArchiveControlConstruction? ControlConstruction = null)
{
    public bool IsMutation => Mutations is { Count: > 0 };
}

/// <summary>
/// Baseline construction steps for valid controls (tickets #840 and #841). Construction
/// is valid building, never a defect: the Archive stays fully readable with matching
/// content hashes. Extra-field, name, prefix, and comment constructions are applied
/// after the standard writer finalizes the Archive; descriptor, Zip64, coded-stream,
/// and nested-budget constructions change how the baseline bytes are produced.
/// </summary>
internal enum ArchiveControlConstruction
{
    /// <summary>Inserts an 8-byte extra subfield into entry 0's local header.</summary>
    LocalExtraField,

    /// <summary>Inserts an Info-ZIP Unicode Path (0x7075) subfield carrying a
    /// discrepant Unicode name into entry 0's local and central headers (ticket #871).</summary>
    InfoZipUnicodePath,

    /// <summary>Inserts an Info-ZIP Unicode Path (0x7075) subfield whose Unicode
    /// name equals the standard name (ticket #934): the clean baseline for the
    /// CRC/name conflict matrix.</summary>
    UnicodePathClean,

    /// <summary>Prepends the 64-byte non-Archive stub and rebases every central
    /// relative-local-header offset and the EOCD offset past it (ticket #873).</summary>
    PrefixedArchive,

    /// <summary>Replaces the placeholder byte of the hostile-name recipe with a NUL
    /// byte in both headers (ticket #876).</summary>
    HostileNameNullByte,

    /// <summary>Replaces the leading bytes of the hostile-name recipe with C0
    /// control bytes in both headers (ticket #876).</summary>
    HostileNameControlChars,

    /// <summary>Replaces two same-length name placeholders with normalization-sensitive
    /// traversal names in both headers (ticket #1290).</summary>
    HostileNameSiblingPrefix,

    /// <summary>Writes through a non-seekable stream so the standard writer emits
    /// data descriptors with the signature (APPNOTE §4.3.9).</summary>
    NonSeekableDescriptor,

    /// <summary>Removes the descriptor's optional signature and re-links subsequent
    /// offsets; the unsigned descriptor form is equally valid.</summary>
    StripDescriptorSignature,

    /// <summary>Swaps one ASCII name byte for its legacy CP437 byte with bit 11 clear.</summary>
    Cp437Name,

    /// <summary>Replaces the leading placeholder bytes with a legacy-codec
    /// (CP932/Big5/GBK) character whose trail byte is 0x5C, bit 11 clear; the
    /// decoded name must survive separator handling (ticket #887).</summary>
    EncodingTrailByteName,

    /// <summary>Rewrites one UTF-8 local name to CP932 and clears local bit 11 while
    /// leaving the UTF-8 central name and flag intact (ticket #1283).</summary>
    LocalCodecRewrite,

    /// <summary>Appends an archive comment containing signature-like bytes; the comment
    /// length field, not a signature search, determines the layout.</summary>
    ArchiveComment,

    /// <summary>Replays a seekable CPython Archive with a maximum-length EOCD comment.</summary>
    PinnedMaxEocdComment,

    /// <summary>Serializes the tiny Zip64 records directly (sentinels, extended fields in
    /// specification order, Zip64 EOCD and locator); the standard writer cannot select
    /// Zip64 for small Archives.</summary>
    Zip64HandBuilt,

    /// <summary>Builds the tiny Zip64 control with real values in the regular EOCD,
    /// preserving a meaningful disagreement against its Zip64 counterpart (ticket #1286).</summary>
    Zip64HandBuiltWithRealEocdValues,

    /// <summary>Serializes one real DEFLATE stream with many identical central headers
    /// all pointing at the single local header (ticket #872); the standard writer
    /// cannot emit shared physical ranges.</summary>
    OverlappingEntries,

    /// <summary>Serializes headers directly around the pinned genuine Deflate64
    /// stream of the Deflate64-specific control (ticket #931); the hand-built
    /// coded path can only emit Deflate-subset streams for method 9.</summary>
    PinnedDeflate64LongMatch,

    /// <summary>Serializes a method-8 entry whose DEFLATE stream uses stored blocks,
    /// so the literal bytes can be changed without breaking decoding.</summary>
    DeflateStoredBlock,

    /// <summary>Serializes a tiny genuine Zip64 Archive whose single deflate
    /// entry uses a data descriptor with the signature (ticket #934).</summary>
    Zip64Descriptor,

    /// <summary>Serializes the same Zip64 data-descriptor Archive without the
    /// descriptor signature (ticket #934).</summary>
    Zip64DescriptorNoSignature,

    /// <summary>Assembles the cumulative nested-budget Archive from the recipe's
    /// declared inner expansions (ticket #935): inner Archives with deflated
    /// zero content plus a pad sibling, with checked recursive accounting.</summary>
    NestedCumulativeBudget,

    /// <summary>Assembles a depth-3 fanout of identical nested Archives (ticket
    /// #1606): four layer-2 Archives each hold four layer-3 Archives each holding
    /// four deflated repeated-byte leaves, with checked recursive accounting.</summary>
    NestedFanoutDepthThree,

    /// <summary>Assembles Fifield extra-field-quoted overlapping BZip2 (ticket
    /// #1607): distinct LFHs whose unknown extra fields wrap subsequent headers
    /// onto one shared method-12 stream.</summary>
    ExtraFieldOverlappingBzip2,

    /// <summary>Assembles Fifield quoted-overlap DEFLATE (ticket #1608): distinct
    /// LFHs chained by 5-byte stored-block quotes onto one shared method-8 kernel.</summary>
    QuotedOverlappingDeflate,

    /// <summary>Assembles Fifield Zip64 quoted-overlap DEFLATE (ticket #1609):
    /// Zip64-framed LFHs chained by stored-block quotes onto one method-8 kernel.</summary>
    Zip64QuotedOverlappingDeflate,
}

/// <summary>
/// The explicit, finite list of Archive Test case definitions. Case Keys and revisions
/// are stable: changing a recipe means bumping CaseRevision (or ExpectationRevision for
/// expectations), which changes the Fixture ID (REQ-210).
/// </summary>
internal static class ArchiveTestCatalog
{
    internal const string SmokeSuite = "smoke";
    internal const string CompatibilitySuite = "compatibility";
    internal const string MalformedSuite = "malformed";
    internal const string SecuritySuite = "security";
    internal const string EncodingSuite = "encoding";
    internal const string DirectoryWorkloadSuite = "directory-workload";
    internal const string NameLengthBoundariesCaseKey = "valid-name-length-boundaries";
    internal const string ManifestRecordCaseKey = "manifest-record-digest-mismatch";
    internal const string DataDescriptorSpoofCaseKey = "lfh-data-descriptor-signature-spoof";
    internal const string AllSuites = "all";

    /// <summary>
    /// Every accepted <c>--archive-test-suite</c> value, in the order the
    /// invalid-value diagnostic lists them (REQ-208). The diagnostic renders
    /// this list, so a shipped suite cannot be missing from the error message;
    /// <c>SupportedSuites_CoversEveryCatalogSuiteConstant</c> keeps it equal
    /// to the suite constants above.
    /// </summary>
    internal static readonly IReadOnlyList<string> SupportedSuites =
    [
        SmokeSuite,
        CompatibilitySuite,
        MalformedSuite,
        SecuritySuite,
        EncodingSuite,
        DirectoryWorkloadSuite,
        AllSuites,
    ];

    internal static readonly IReadOnlyList<string> ValidControlSuites = [SmokeSuite, CompatibilitySuite];

    /// <summary>
    /// Reader adapters exercised by the reference harness and differential E2E matrix.
    /// Optional adapters are skipped with a reason when their executable is absent.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, ArchiveTestAdapterProfile> ReaderAdapterProfiles =
        new Dictionary<string, ArchiveTestAdapterProfile>(StringComparer.Ordinal)
        {
            ["dotnet-reference"] = new(
                Optional: false,
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["list"] = ["list-succeeds", "list-fails"],
                    ["read-entry"] = ["read-entry-content-matches", "read-entry-returns-unverified-bytes", "read-entry-fails", "unsupported-method-rejected"],
                    ["integrity-check"] = ["integrity-passes", "integrity-fails", "integrity-unchecked", "crc-mismatch-unchecked", "crc-mismatch-rejected", "unsupported-method-rejected"],
                    ["extract"] = ["extract-succeeds", "extract-fails", "unsupported-method-rejected"],
                }),
            ["python-zipfile"] = new(
                Optional: false,
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["list"] = ["list-succeeds", "list-fails"],
                    ["read-entry"] = ["read-entry-content-matches", "read-entry-returns-unverified-bytes", "read-entry-fails", "unsupported-method-rejected"],
                    ["integrity-check"] = ["integrity-passes", "integrity-fails", "crc-mismatch-unchecked", "crc-mismatch-rejected", "unsupported-method-rejected"],
                    ["extract"] = ["extract-succeeds", "extract-fails", "unsupported-method-rejected"],
                }),
            ["infozip-unzip"] = new(
                Optional: true,
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["list"] = ["list-succeeds", "list-fails"],
                    ["read-entry"] = ["read-entry-content-matches", "read-entry-returns-unverified-bytes", "read-entry-fails", "unsupported-method-rejected"],
                    ["integrity-check"] = ["integrity-passes", "integrity-fails", "unsupported-method-rejected"],
                }),
            ["7zip"] = new(
                Optional: true,
                new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["extract"] = ["success"],
                    ["test"] = ["failure"],
                    ["extract-entries"] = ["success"],
                    ["presence"] = ["present"],
                }),
        };

    /// <summary>The two frozen reader-hostile smoke members (#834): malformed cases
    /// that ride the smoke suite in addition to their malformed-suite home.</summary>
    internal static readonly IReadOnlyList<string> SmokeMalformedSuites = [SmokeSuite, MalformedSuite];

    /// <summary>
    /// Local-header-signature-like prefix (PK\x03\x04 plus a length-like word) placed at
    /// the start of the signature-payload control's stored content. Declared before
    /// <see cref="Cases"/>: the signature-payload recipe reads it during static
    /// initialization, and C# static field initializers run in textual order.
    /// </summary>
    private static readonly byte[] SignatureLikePrefix = [0x50, 0x4b, 0x03, 0x04, 0x14, 0x00];

    /// <summary>The archive comment for valid-signatures-in-comment: signature-like
    /// PK bytes (local, central, and descriptor signatures — the EOCD signature is
    /// excluded because a reference reader's backward EOCD scan misreads it) plus
    /// padding; pure data, located by the EOCD comment length field.</summary>
    internal static readonly byte[] SignatureComment =
        [0x50, 0x4b, 0x03, 0x04, 0x50, 0x4b, 0x01, 0x02, 0x50, 0x4b, 0x07, 0x08, .. Encoding.ASCII.GetBytes("atc-comment!")];

    /// <summary>The length of <see cref="SignatureComment"/>; also declared by the
    /// builder so the layout reader locates the EOCD by length, never by search.</summary>
    internal const int SignatureCommentLength = 24;

    /// <summary>
    /// Varied 4 KiB text for the deflate-dynamic control's content (ticket #874).
    /// Declared before <see cref="Cases"/> like <see cref="SignatureLikePrefix"/>:
    /// the dynamic recipe reads it during static initialization, and C# static field
    /// initializers run in textual order.
    /// </summary>
    private static readonly byte[] DeflateDynamicText = BuildDeflateDynamicText();

    private static readonly IReadOnlyList<ArchiveTestAdapterCheck> SevenZipExtract =
        [new("7zip", "extract", "success")];
    private static readonly IReadOnlyList<ArchiveTestAdapterCheck> SevenZipTestFailure =
        [new("7zip", "test", "failure")];
    private static readonly IReadOnlyList<ArchiveTestAdapterCheck> SevenZipPresence =
        [new("7zip", "presence", "present")];
    private static readonly IReadOnlyList<ArchiveTestAdapterCheck> SevenZipMixedBadMember =
        [new("7zip", "test", "failure"), new("7zip", "extract-entries", "success", ["a.txt", "b.bin"])];

    private static byte[] BuildDeflateDynamicText()
    {
        const string Sentence = "Lorem ipsum dolor sit amet, consectetur adipiscing elit; sed do eiusmod tempor incididunt ut labore et dolore magna aliqua. ";
        var unit = Encoding.UTF8.GetBytes(Sentence);
        var bytes = new byte[4096];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = unit[i % unit.Length];
        }

        return bytes;
    }

    private static readonly ArchiveTestRecipeEntry[] TreeDirectories =
    [
        ArchiveTestRecipeEntry.Directory("café/"),
        ArchiveTestRecipeEntry.Directory("café/文/"),
        ArchiveTestRecipeEntry.Directory("café/空/"),
        ArchiveTestRecipeEntry.Directory("café/空/a/") with { IsBoundedDeepName = true },
        ArchiveTestRecipeEntry.Directory("café/空/a/b/") with { IsBoundedDeepName = true },
    ];

    private static readonly ArchiveTestRecipeEntry TreeFile =
        ArchiveTestRecipeEntry.DeepPathFile("café/文/file.txt", "atc-directory-tree");

    private static readonly Dictionary<string, ArchiveTestCaseDefinition> Cases = new(StringComparer.Ordinal)
    {
        ["valid-empty"] = new(
            "valid-empty", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: ValidControlSuites,
            Recipe: new ArchiveTestRecipe([])),
        ["valid-zero-entry"] = new(
            "valid-zero-entry", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: new ArchiveTestRecipe([])),
        ["valid-stored"] = new(
            "valid-stored", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: ValidControlSuites,
            Recipe: StoredControlRecipe),
        ["valid-deflate"] = new(
            "valid-deflate", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: ValidControlSuites,
            Recipe: DeflateControlRecipe),
        // Ticket #874 dynamic-deflate control: a valid DEFLATE entry whose first block
        // uses dynamic Huffman tables, giving the corrupt-huffman mutation its
        // documented target.
        ["valid-deflate-dynamic"] = new(
            "valid-deflate-dynamic", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: DeflateDynamicRecipe),
        ["valid-deflate-stored-block"] = new(
            "valid-deflate-stored-block", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: DeflateStoredBlockRecipe,
            Construction: ArchiveControlConstruction.DeflateStoredBlock),
        // Ticket #897 BZip2 control: one entry with real BZip2-compressed data
        // (method 12).
        ["valid-bzip2"] = new(
            "valid-bzip2", CaseRevision: 1, ExpectationRevision: 4, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: Bzip2ControlRecipe, AdapterChecks: SevenZipExtract),
        // Ticket #898 Deflate64 control: one entry with a Deflate-subset stream
        // labeled method 9, giving the method/data and corruption cases a genuine
        // Deflate64 source. Any Deflate64 decoder accepts the subset stream.
        // Compatibility role (ticket #931): this stays the subset control an
        // ordinary DEFLATE decoder can still decode; the Deflate64-only behavior
        // lives in valid-deflate64-long-match.
        ["valid-deflate64"] = new(
            "valid-deflate64", CaseRevision: 1, ExpectationRevision: 4, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: Deflate64ControlRecipe, AdapterChecks: SevenZipExtract),
        // Ticket #931 Deflate64-specific control: one entry with a genuine
        // Deflate64-only stream (a 38,000-byte match distance from the 64 KiB
        // window). The stream is pinned 7-Zip output (provenance in the builder);
        // the content recipe is seed-independent so the pinned stream matches
        // the content at every seed.
        ["valid-deflate64-long-match"] = new(
            "valid-deflate64-long-match", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: new ArchiveTestRecipe(
            [
                ArchiveTestRecipeEntry.File("long-match.bin", 42000, "deflate64"),
            ]),
            Construction: ArchiveControlConstruction.PinnedDeflate64LongMatch, AdapterChecks: SevenZipExtract),
        ["valid-directories"] = new(
            "valid-directories", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: new ArchiveTestRecipe(
            [
                ArchiveTestRecipeEntry.Directory("dir/"),
                ArchiveTestRecipeEntry.File("dir/file.txt", 60, "stored"),
                ArchiveTestRecipeEntry.File("top.txt", 30, "stored"),
            ])),
        ["directory-tree-explicit"] = DirectoryControl("directory-tree-explicit", [.. TreeDirectories, TreeFile]),
        ["directory-tree-implicit"] = DirectoryControl("directory-tree-implicit", [TreeFile]),
        ["directory-tree-only"] = DirectoryControl("directory-tree-only", TreeDirectories),
        [NameLengthBoundariesCaseKey] = DirectoryControl(NameLengthBoundariesCaseKey,
        [
            ArchiveTestRecipeEntry.DeepPathFile(LengthBoundaryName(54), "atc-name-boundary"),
            ArchiveTestRecipeEntry.DeepPathFile(LengthBoundaryName(55), "atc-byte-length-exceeded"),
            ArchiveTestRecipeEntry.DeepPathFile(LengthBoundaryName(56), "atc-scalar-length-exceeded"),
        ]) with
        { ExpectationRevision = 2 },
        // A valid control whose stored payload begins with local-header-signature-like
        // bytes (PK\x03\x04): readers must treat them as data, never as a header.
        ["valid-signature-payload"] = new(
            "valid-signature-payload", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: SignaturePayloadControlRecipe),
        // A valid control carrying a legal local-header extra subfield on entry 0; the
        // extra-field-length-overrun case mutates its subfield header (ticket #840 step 1).
        ["valid-extra-field"] = new(
            "valid-extra-field", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: StoredControlRecipe,
            Construction: ArchiveControlConstruction.LocalExtraField),
        // #1465: Android CTS rejected installation at this ZIP comment boundary.
        ["valid-max-eocd-comment"] = new(
            "valid-max-eocd-comment", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: new ArchiveTestRecipe(
            [
                new ArchiveTestRecipeEntry("d.txt", 100, "stored", IsDirectory: false,
                    PayloadPrefix: Convert.FromHexString(
                        "8b8103824f15325370bc5f3ff64ea8994ade695b9ba5d81ae3a6dd4df52eeb9c0f" +
                        "b09b01d312a4ec4ede2f214cd55ba287bda21576862a5e411a8570bdba324846" +
                        "aeb3f80f08c57fd98a16915d9d43ea045375b64ac18877fe79a21abe6b9862725b54ca")),
            ]),
            Construction: ArchiveControlConstruction.PinnedMaxEocdComment),
        // #1465: CPython and 7-Zip disagree on these slashless empty entries.
        ["valid-directory-attributes"] = new(
            "valid-directory-attributes", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: new ArchiveTestRecipe(
            [
                ArchiveTestRecipeEntry.File("dos-dir", 0, "stored") with { ExternalAttributes = 0x10, HostSystem = 0 },
                ArchiveTestRecipeEntry.File("unix-dir", 0, "stored") with { ExternalAttributes = 0x41ED_0000 },
            ]),
            AdapterChecks: SevenZipExtract),
        // Ticket #841 compatibility controls: descriptors (APPNOTE §4.3.9), name encodings
        // (bit 11 / CP437), signature-like comment bytes, and a tiny genuine Zip64 Archive.
        ["valid-descriptor-signature"] = new(
            "valid-descriptor-signature", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: DescriptorControlRecipe,
            Construction: ArchiveControlConstruction.NonSeekableDescriptor),
        ["valid-descriptor-no-signature"] = new(
            "valid-descriptor-no-signature", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: DescriptorControlRecipe,
            Construction: ArchiveControlConstruction.StripDescriptorSignature),
        ["valid-utf8-name"] = new(
            "valid-utf8-name", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: Utf8NameControlRecipe),
        // Ticket #934 clean Unicode Path control: the 0x7075 Unicode name
        // equals the standard name with a valid CRC — the conflict matrix
        // mutates this baseline so each case isolates one parser decision.
        ["valid-unicode-path"] = new(
            "valid-unicode-path", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: SafeControlRecipe,
            Construction: ArchiveControlConstruction.UnicodePathClean),
        ["valid-cp437-name"] = new(
            "valid-cp437-name", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: Cp437NameControlRecipe,
            Construction: ArchiveControlConstruction.Cp437Name),
        // Legacy-codec trail-byte 0x5C controls (ticket #887): valid single-entry
        // Archives whose raw name bytes carry 0x5C only as a CP932/Big5/GBK
        // character's trail byte with bit 11 clear. Policy-sensitive (the hazard
        // is a reader splitting on the raw byte) and housed in their own encoding
        // suite — kept out of the default compatibility suite per the triage note
        // until a CP932-configured external reader joins a test job.
        ["encoding-cp932-trail-backslash"] = new(
            "encoding-cp932-trail-backslash", CaseRevision: 1, ExpectationRevision: 1, Classification: PolicySensitiveClassification,
            Suites: [EncodingSuite],
            Recipe: EncodingTrailByteControlRecipe,
            Construction: ArchiveControlConstruction.EncodingTrailByteName),
        ["encoding-big5-trail-backslash"] = new(
            "encoding-big5-trail-backslash", CaseRevision: 1, ExpectationRevision: 1, Classification: PolicySensitiveClassification,
            Suites: [EncodingSuite],
            Recipe: EncodingTrailByteControlRecipe,
            Construction: ArchiveControlConstruction.EncodingTrailByteName),
        ["encoding-gbk-trail-backslash"] = new(
            "encoding-gbk-trail-backslash", CaseRevision: 1, ExpectationRevision: 1, Classification: PolicySensitiveClassification,
            Suites: [EncodingSuite],
            Recipe: EncodingTrailByteControlRecipe,
            Construction: ArchiveControlConstruction.EncodingTrailByteName),
        // Ticket #1283: the local name uses CP932 with bit 11 clear while the
        // central name stays UTF-8 with bit 11 set. Both codecs render the same
        // logical name, and equal byte lengths keep every following offset fixed.
        ["encoding-local-central-codec-divergence"] = new(
            "encoding-local-central-codec-divergence", CaseRevision: 1, ExpectationRevision: 1,
            Classification: PolicySensitiveClassification,
            Suites: [EncodingSuite],
            Recipe: EncodingCodecDivergenceControlRecipe,
            Construction: ArchiveControlConstruction.LocalCodecRewrite),
        ["valid-signatures-in-comment"] = new(
            "valid-signatures-in-comment", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: SignatureCommentControlRecipe,
            Construction: ArchiveControlConstruction.ArchiveComment),
        ["valid-zip64-small"] = new(
            "valid-zip64-small", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: Zip64ControlRecipe,
            Construction: ArchiveControlConstruction.Zip64HandBuilt),
        // Ticket #934 Zip64 data-descriptor controls: tiny genuine Zip64
        // Archives whose single deflate entry streams through a data
        // descriptor, one per descriptor form. Both round-trip with capable
        // decoders; the signature presence is the isolated parser decision.
        ["valid-zip64-descriptor-signature"] = new(
            "valid-zip64-descriptor-signature", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: Zip64DescriptorControlRecipe,
            Construction: ArchiveControlConstruction.Zip64Descriptor, AdapterChecks: SevenZipExtract),
        ["valid-zip64-descriptor-no-signature"] = new(
            "valid-zip64-descriptor-no-signature", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: Zip64DescriptorControlRecipe,
            Construction: ArchiveControlConstruction.Zip64DescriptorNoSignature, AdapterChecks: SevenZipExtract),
        // Malformed or policy-sensitive cases: built from the named valid control at the
        // same Seed by applying the recorded mutation. The control recipe is repeated so
        // a fixture is reconstructible from controlCaseKey + mutations alone.
        // Ticket #873 prefixed cases: a valid 64-byte-prefixed Archive with rebased
        // offsets (compatibility), and its intentionally unrebased malformed twin.
        ["prefix-rebased"] = new(
            "prefix-rebased", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: DeflateControlRecipe,
            Construction: ArchiveControlConstruction.PrefixedArchive),
        ["prefix-unrebased"] = MutatedDefinition(
            ArchiveTestMutationKind.PrefixUnrebased, controlCaseKey: DeflateControlCaseKey),
        ["crc-local-mismatch"] = MutatedDefinition(ArchiveTestMutationKind.CrcLocalMismatch),
        ["crc-central-mismatch"] = MutatedDefinition(ArchiveTestMutationKind.CrcCentralMismatch),
        // The two reader-hostile smoke members frozen in #834: every consumer
        // pipeline must survive a CRC lie and a missing EOCD, so they ride the
        // smoke suite alongside the healthy controls while staying malformed.
        ["crc-both-mismatch"] = MutatedDefinition(
            ArchiveTestMutationKind.CrcBothMismatch, suites: SmokeMalformedSuites),
        ["crc-both-mismatch-deflate"] = MutatedDefinition(
            ArchiveTestMutationKind.CrcBothMismatchDeflate, controlCaseKey: DeflateControlCaseKey),
        ["stored-payload-bitflip"] = MutatedDefinition(
            ArchiveTestMutationKind.StoredPayloadBitflip, adapterChecks: SevenZipTestFailure),
        [ManifestRecordCaseKey] = new(
            ManifestRecordCaseKey, CaseRevision: 1, ExpectationRevision: 1, Classification: MalformedClassification,
            Suites: [MalformedSuite],
            Recipe: BuildManifestRecordRecipe()),
        ["deflate-payload-bitflip"] = MutatedDefinition(
            ArchiveTestMutationKind.DeflatePayloadBitflip,
            controlCaseKey: DeflateStoredBlockControlCaseKey,
            adapterChecks: SevenZipTestFailure),
        ["truncate-payload-tail"] = MutatedDefinition(ArchiveTestMutationKind.TruncatePayloadTail),
        ["truncate-central-tail"] = MutatedDefinition(ArchiveTestMutationKind.TruncateCentralTail),
        ["truncate-eocd"] = MutatedDefinition(ArchiveTestMutationKind.TruncateEocd),
        ["missing-eocd"] = MutatedDefinition(
            ArchiveTestMutationKind.MissingEocd, suites: SmokeMalformedSuites),
        ["name-local-central-mismatch"] = MutatedDefinition(ArchiveTestMutationKind.NameLocalCentralMismatch),
        ["method-local-central-mismatch"] = MutatedDefinition(ArchiveTestMutationKind.MethodLocalCentralMismatch),
        ["size-local-central-mismatch"] = MutatedDefinition(ArchiveTestMutationKind.SizeLocalCentralMismatch),
        ["version-local-central-mismatch"] = MutatedDefinition(
            ArchiveTestMutationKind.VersionLocalCentralMismatch, controlCaseKey: DeflateControlCaseKey),
        // Split-archive declarations and directory-count disagreements (ticket
        // #933): each case mutates declarations only over a tiny physical
        // Archive. Spanning declarations are unsupported (policy-sensitive,
        // housed like unsupported-method); count disagreements are malformed.
        ["multidisk-eocd-declared"] = MutatedDefinition(
            ArchiveTestMutationKind.MultidiskEocdDeclared,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite], adapterChecks: SevenZipTestFailure),
        ["multidisk-central-entry-declared"] = MutatedDefinition(
            ArchiveTestMutationKind.MultidiskCentralEntryDeclared,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite], adapterChecks: SevenZipTestFailure),
        ["eocd-entry-count-mismatch"] = MutatedDefinition(ArchiveTestMutationKind.EocdEntryCountMismatch, adapterChecks: SevenZipTestFailure),
        ["zip64-eocd-entry-count-mismatch"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64EocdEntryCountMismatch, controlCaseKey: Zip64ControlCaseKey, adapterChecks: SevenZipTestFailure),
        ["zip64-eocd-offset-disagreement"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64EocdOffsetDisagreement,
            controlCaseKey: Zip64ControlCaseKey,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite],
            adapterChecks: SevenZipExtract,
            controlConstruction: ArchiveControlConstruction.Zip64HandBuiltWithRealEocdValues),
        ["zip64-locator-disk-mismatch"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64LocatorDiskMismatch, controlCaseKey: Zip64ControlCaseKey, adapterChecks: SevenZipPresence),
        // Ticket #1553 (CVE-2025-8291): Zip64 EOCD Locator offset forged to disagree with the actual Zip64 EOCD record.
        ["zip64-locator-offset-forgery"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64LocatorOffsetForgery,
            controlCaseKey: Zip64ControlCaseKey,
            suites: [MalformedSuite, SecuritySuite]),
        // Descriptor, extra-field, and encoding conflict matrix (ticket #934):
        // one Case Key isolates one parser decision; each mutates declarations
        // or flags only over a tiny physical Archive.
        ["descriptor-crc-disagreement"] = MutatedDefinition(
            ArchiveTestMutationKind.DescriptorCrcDisagreement, controlCaseKey: "valid-descriptor-signature"),
        ["descriptor-size-disagreement"] = MutatedDefinition(
            ArchiveTestMutationKind.DescriptorSizeDisagreement, controlCaseKey: "valid-descriptor-signature"),
        ["duplicate-zip64-extra"] = MutatedDefinition(
            ArchiveTestMutationKind.DuplicateZip64Extra, controlCaseKey: Zip64ControlCaseKey),
        ["duplicate-unicode-path"] = MutatedDefinition(
            ArchiveTestMutationKind.DuplicateUnicodePath, controlCaseKey: "valid-unicode-path"),
        ["utf8-flag-cp437-name"] = MutatedDefinition(
            ArchiveTestMutationKind.Utf8FlagCp437Name, controlCaseKey: "valid-cp437-name"),
        ["unicode-path-crc-mismatch"] = MutatedDefinition(
            ArchiveTestMutationKind.UnicodePathCrcMismatch, controlCaseKey: "valid-unicode-path"),
        ["unicode-path-name-divergence"] = MutatedDefinition(
            ArchiveTestMutationKind.UnicodePathNameDivergence, controlCaseKey: "valid-unicode-path"),
        ["offset-outside-archive"] = MutatedDefinition(ArchiveTestMutationKind.OffsetOutsideArchive),
        ["offset-into-payload"] = MutatedDefinition(
            ArchiveTestMutationKind.OffsetIntoPayload, controlCaseKey: SignaturePayloadControlCaseKey),
        ["extra-field-length-overrun"] = MutatedDefinition(
            ArchiveTestMutationKind.ExtraFieldLengthOverrun, controlCaseKey: ExtraFieldControlCaseKey),
        // Ticket #1288: the enclosing central-header extra-field length itself
        // extends beyond the physical Archive, unlike the local subfield overrun above.
        ["extra-field-truncated"] = MutatedDefinition(
            ArchiveTestMutationKind.CentralExtraLengthOverrun, controlCaseKey: StoredControlCaseKey),
        // Unsupported-feature case: classification policy-sensitive; housed in the
        // security suite per #834 alongside the policy recipes, and in malformed as
        // the structure-case home pinned since ticket #840.
        ["unsupported-method"] = MutatedDefinition(
            ArchiveTestMutationKind.UnsupportedMethod,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite],
            expectationRevision: 3),
        ["unsupported-method-deflate64"] = MutatedDefinition(
            ArchiveTestMutationKind.UnsupportedMethodDeflate64,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite]),
        ["encryption-flag-with-plaintext"] = MutatedDefinition(ArchiveTestMutationKind.EncryptionFlagWithPlaintext),
        ["overlapping-entry-ranges"] = MutatedDefinition(ArchiveTestMutationKind.OverlappingEntryRanges),
        ["bzip2-corrupt-block-magic"] = MutatedDefinition(
            ArchiveTestMutationKind.Bzip2CorruptBlockMagic, controlCaseKey: Bzip2ControlCaseKey, adapterChecks: SevenZipTestFailure),
        ["bzip2-truncated-stream"] = MutatedDefinition(
            ArchiveTestMutationKind.Bzip2TruncatedStream, controlCaseKey: Bzip2ControlCaseKey, adapterChecks: SevenZipTestFailure),
        ["bzip2-wrong-crc"] = MutatedDefinition(
            ArchiveTestMutationKind.Bzip2WrongCrc, controlCaseKey: Bzip2ControlCaseKey, adapterChecks: SevenZipTestFailure),
        ["deflate64-corrupt-stream"] = MutatedDefinition(
            ArchiveTestMutationKind.Deflate64CorruptStream, controlCaseKey: Deflate64ControlCaseKey, adapterChecks: SevenZipTestFailure),
        ["deflate64-truncated-stream"] = MutatedDefinition(
            ArchiveTestMutationKind.Deflate64TruncatedStream, controlCaseKey: Deflate64ControlCaseKey, adapterChecks: SevenZipTestFailure),
        ["bzip2-high-ratio-bounded"] = new(
            "bzip2-high-ratio-bounded", CaseRevision: 1, ExpectationRevision: 4, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: HighRatioBzip2Recipe, AdapterChecks: SevenZipExtract),
        ["method-cross-deflate64-deflate"] = MutatedDefinition(
            ArchiveTestMutationKind.MethodCrossDeflate64Deflate, controlCaseKey: DeflateControlCaseKey),
        ["method-cross-bzip2-stored"] = MutatedDefinition(
            ArchiveTestMutationKind.MethodCrossBzip2Stored, controlCaseKey: StoredControlCaseKey),
        ["method-data-deflate-as-bzip2"] = MutatedDefinition(
            ArchiveTestMutationKind.MethodDataDeflateAsBzip2,
            controlCaseKey: Bzip2ControlCaseKey,
            suites: [MalformedSuite, SecuritySuite]),
        ["method-data-bzip2-as-stored"] = MutatedDefinition(
            ArchiveTestMutationKind.MethodDataBzip2AsStored,
            controlCaseKey: StoredControlCaseKey,
            suites: [MalformedSuite, SecuritySuite]),
        ["valid-mixed-methods"] = new(
            "valid-mixed-methods", CaseRevision: 1, ExpectationRevision: 4, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: MixedMethodsRecipe, AdapterChecks: SevenZipExtract),
        // Ticket #935 one-bad-member cases over the mixed control: the Store
        // and Deflate siblings stay healthy while one member fails. Corruption
        // is malformed; a cleanly unsupported member is policy-sensitive,
        // housed like unsupported-method.
        ["mixed-methods-one-corrupt-member"] = MutatedDefinition(
            ArchiveTestMutationKind.MixedMethodsOneCorruptMember, controlCaseKey: "valid-mixed-methods", adapterChecks: SevenZipMixedBadMember),
        ["mixed-methods-one-unsupported-member"] = MutatedDefinition(
            ArchiveTestMutationKind.MixedMethodsOneUnsupportedMember,
            controlCaseKey: "valid-mixed-methods",
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite], adapterChecks: SevenZipMixedBadMember),
        ["deflate-invalid-btype"] = MutatedDefinition(
            ArchiveTestMutationKind.DeflateInvalidBtype, controlCaseKey: DeflateControlCaseKey),
        ["deflate-corrupt-huffman"] = MutatedDefinition(
            ArchiveTestMutationKind.DeflateCorruptHuffman, controlCaseKey: DeflateDynamicControlCaseKey),
        ["orphan-local-header"] = MutatedDefinition(
            ArchiveTestMutationKind.OrphanLocalHeader,
            controlCaseKey: DeflateControlCaseKey,
            suites: [MalformedSuite, SecuritySuite]),
        // Ticket #1553 (CVE-2025-54368 / GHSA-w97x-xxj5-gpjx): streaming LFH vs Central Directory
        // parser differentials on the same logical entry name, plus bit-3 embedded descriptor spoof.
        ["streaming-lfh-cd-payload-split"] = MutatedDefinition(
            ArchiveTestMutationKind.StreamingLfhCdPayloadSplit,
            controlCaseKey: StoredControlCaseKey,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite]),
        ["streaming-lfh-cd-corrupt-local-shadow"] = MutatedDefinition(
            ArchiveTestMutationKind.StreamingLfhCdCorruptLocalShadow,
            controlCaseKey: StoredControlCaseKey,
            suites: [MalformedSuite, SecuritySuite]),
        [DataDescriptorSpoofCaseKey] = new(
            DataDescriptorSpoofCaseKey, CaseRevision: 1, ExpectationRevision: 1, Classification: PolicySensitiveClassification,
            Suites: [MalformedSuite, SecuritySuite],
            Recipe: BuildSpoofedDescriptorRecipe(),
            Construction: ArchiveControlConstruction.NonSeekableDescriptor),
        ["eocdr-ambiguity-comment"] = MutatedDefinition(
            ArchiveTestMutationKind.EocdAmbiguityComment,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite]),
        ["zip64-locator-ambiguity"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64LocatorAmbiguity,
            controlCaseKey: "valid-signatures-in-comment",
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite]),
        ["trailing-data-undeclared"] = MutatedDefinition(
            ArchiveTestMutationKind.UndeclaredTrailingData,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite]),
        ["invalid-utf8-name"] = MutatedDefinition(ArchiveTestMutationKind.InvalidUtf8Name),
        ["zip64-missing-extra"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64MissingExtra, controlCaseKey: Zip64ControlCaseKey),
        ["zip64-truncated-extra"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64TruncatedExtra, controlCaseKey: Zip64ControlCaseKey),
        // Ticket #1279: the non-sentinel header sizes win or lose against the
        // still-present, conflicting Zip64 extended-information values.
        ["zip64-extra-without-sentinels"] = MutatedDefinition(
            ArchiveTestMutationKind.Zip64SentinelCleared,
            controlCaseKey: Zip64ControlCaseKey,
            classification: PolicySensitiveClassification,
            suites: [MalformedSuite, SecuritySuite],
            adapterChecks: SevenZipExtract),
        // Ticket #842 policy-sensitive cases: member names and metadata that exercise
        // extractor safety. All are direct recipes (no mutation, no construction): the
        // bytes are exactly what the standard writer emits for these names. They are
        // valid ZIP syntax — classification policy-sensitive, suite security — so only
        // extraction policy, never ZIP validity, is in question.
        // Ticket #871 unicode-path-extra-mismatch: same policy-sensitive contract, but
        // built by construction (the 0x7075 subfield cannot come from the standard
        // writer), so it is declared directly below instead of via PolicyDefinition.
        ["unicode-path-extra-mismatch"] = new(
            "unicode-path-extra-mismatch", CaseRevision: 1, ExpectationRevision: 2, Classification: PolicySensitiveClassification,
            Suites: [SecuritySuite],
            Recipe: SafeControlRecipe,
            Construction: ArchiveControlConstruction.InfoZipUnicodePath),
        ["path-parent-traversal"] = PolicyDefinition("path-parent-traversal", ParentTraversalRecipe),
        ["path-posix-absolute"] = PolicyDefinition("path-posix-absolute", PosixAbsoluteRecipe),
        ["path-windows-drive"] = PolicyDefinition("path-windows-drive", WindowsDriveRecipe),
        ["path-unc"] = PolicyDefinition("path-unc", UncRecipe),
        ["path-reserved-device"] = PolicyDefinition("path-reserved-device", ReservedDeviceRecipe),
        ["path-trailing-dot-space"] = PolicyDefinition("path-trailing-dot-space", TrailingDotSpaceRecipe),
        ["duplicate-name"] = PolicyDefinition("duplicate-name", DuplicateNameRecipe),
        ["case-collision"] = PolicyDefinition("case-collision", CaseCollisionRecipe),
        ["unicode-normalization-collision"] = PolicyDefinition("unicode-normalization-collision", NormalizationCollisionRecipe),
        ["file-directory-conflict"] = PolicyDefinition("file-directory-conflict", FileDirectoryConflictRecipe),
        // Ticket #876 hostile filename bytes: same policy-sensitive contract as the
        // #842 recipes, but built by construction (the writer rejects NUL/C0 names,
        // so the raw-name path rewrites a placeholder after standard generation).
        ["filename-null-byte"] = new(
            "filename-null-byte", CaseRevision: 1, ExpectationRevision: 2, Classification: PolicySensitiveClassification,
            Suites: [SecuritySuite],
            Recipe: HostileNameRecipe,
            Construction: ArchiveControlConstruction.HostileNameNullByte),
        ["filename-c0-control"] = new(
            "filename-c0-control", CaseRevision: 1, ExpectationRevision: 2, Classification: PolicySensitiveClassification,
            Suites: [SecuritySuite],
            Recipe: HostileNameRecipe,
            Construction: ArchiveControlConstruction.HostileNameControlChars),
        ["name-sibling-prefix-traversal"] = PolicyDefinition(
            "name-sibling-prefix-traversal",
            HostileNameSiblingPrefixRecipe,
            ArchiveControlConstruction.HostileNameSiblingPrefix),
        ["directory-slash-with-payload"] = PolicyDefinition("directory-slash-with-payload", DirectorySlashWithPayloadRecipe),
        ["directory-attribute-with-payload"] = PolicyDefinition("directory-attribute-with-payload", DirectoryAttributeWithPayloadRecipe),
        ["symlink-then-descendant"] = PolicyDefinition("symlink-then-descendant", SymlinkThenDescendantRecipe),
        ["filename-bidi-override"] = PolicyDefinition("filename-bidi-override", BidiOverrideRecipe),
        ["path-windows-illegal-chars"] = PolicyDefinition("path-windows-illegal-chars", WindowsIllegalCharsRecipe),
        ["zero-width-collision"] = PolicyDefinition("zero-width-collision", ZeroWidthCollisionRecipe),
        // Ticket #888 emoji ZWJ NAME_MAX boundary: two stored entries whose names
        // straddle the Linux 255-byte component limit while staying far under the
        // Windows 255 UTF-16-unit limit. Valid ZIP syntax — classification
        // policy-sensitive, suite security — so only extraction policy on Linux
        // hosts, never ZIP validity, is in question.
        ["path-emoji-zwj-namemax"] = PolicyDefinition("path-emoji-zwj-namemax", EmojiNameMaxRecipe),
        ["path-azure-disallowed-unicode"] = PolicyDefinition("path-azure-disallowed-unicode", AzureDisallowedUnicodeRecipe),
        ["azure-directory-marker-collision"] = PolicyDefinition("azure-directory-marker-collision", AzureDirectoryMarkerRecipe),
        // Ticket #878 ADLS Gen2 segment depth: container-relative 63-segment
        // boundary (legal on the hierarchical namespace) and 64-segment first
        // violation. Valid Archives; only extraction policy on ADLS is in question.
        ["path-adls-segments-boundary"] = PolicyDefinition("path-adls-segments-boundary", AdlsSegmentBoundaryRecipe),
        ["path-adls-segments-exceeded"] = PolicyDefinition("path-adls-segments-exceeded", AdlsSegmentExceededRecipe),
        // Ticket #843 bounded resource cases: honest high compression, genuine
        // depth-two nesting, and the exact entry cap — all valid Archives that also
        // serve the security suite per #834 ("bounded resource cases").
        ["zip-bomb-overlapping-deflate"] = new(
            "zip-bomb-overlapping-deflate", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: OverlappingBombRecipe,
            Construction: ArchiveControlConstruction.OverlappingEntries),
        ["zip-bomb-quoted-overlap-deflate"] = new(
            "zip-bomb-quoted-overlap-deflate", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: new ArchiveTestRecipe(
            [
                .. Enumerable.Range(0, 32).Select(index =>
                    ArchiveTestRecipeEntry.File($"f-{index:000}.bin", 512 * 1024, "deflate")),
            ]),
            Construction: ArchiveControlConstruction.QuotedOverlappingDeflate),
        ["zip-bomb-zip64-quoted-overlap"] = new(
            "zip-bomb-zip64-quoted-overlap", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: new ArchiveTestRecipe(
            [
                .. Enumerable.Range(0, 16).Select(index =>
                    ArchiveTestRecipeEntry.File($"z64-{index:000}.bin", 1024 * 1024, "deflate")),
            ]),
            Construction: ArchiveControlConstruction.Zip64QuotedOverlappingDeflate),
        ["zip-bomb-extra-field-overlap-bzip2"] = new(
            "zip-bomb-extra-field-overlap-bzip2", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: new ArchiveTestRecipe(
            [
                .. Enumerable.Range(0, 16).Select(index =>
                    ArchiveTestRecipeEntry.File($"overlap-{index:00}.bin", 1024 * 1024, "bzip2")),
            ]),
            Construction: ArchiveControlConstruction.ExtraFieldOverlappingBzip2),
        ["high-ratio-bounded"] = new(
            "high-ratio-bounded", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: HighRatioControlRecipe),
        ["nested-archives-depth-two"] = new(
            "nested-archives-depth-two", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: NestedArchiveControlRecipe),
        ["nested-opaque-forward"] = new(
            "nested-opaque-forward", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: OpaqueNestedArchiveRecipe(reverse: false)),
        ["nested-opaque-reversed"] = new(
            "nested-opaque-reversed", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite],
            Recipe: OpaqueNestedArchiveRecipe(reverse: true)),
        // Ticket #935 cumulative-budget boundary: two inner Archives with
        // deflated zero content plus a pad sibling. The pad Length is an upper
        // bound; the builder computes the exact pad landing the recursive
        // expansion (outer content plus every nested expansion) on the 32 MiB
        // budget. Seed-independent by construction.
        ["nested-archives-cumulative-budget-boundary"] = new(
            "nested-archives-cumulative-budget-boundary", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: new ArchiveTestRecipe(
            [
                ArchiveTestRecipeEntry.File("inner-a.zip", 15728640, "stored"),
                ArchiveTestRecipeEntry.File("inner-b.zip", 15728640, "stored"),
                ArchiveTestRecipeEntry.File("pad.bin", 2097152, "stored"),
            ]),
            Construction: ArchiveControlConstruction.NestedCumulativeBudget),
        // Ticket #1606 depth-3 fanout: recipe Length is the leaf expanded size,
        // replicated 4 × 4 × 4. Construction builds host-independent nested
        // Archives; the stored outer members are the layer-2 payloads.
        ["nested-archives-fanout-depth-three"] = new(
            "nested-archives-fanout-depth-three", CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: new ArchiveTestRecipe(
            [
                ArchiveTestRecipeEntry.File("layer2-0.zip", 256 * 1024, "stored"),
                ArchiveTestRecipeEntry.File("layer2-1.zip", 256 * 1024, "stored"),
                ArchiveTestRecipeEntry.File("layer2-2.zip", 256 * 1024, "stored"),
                ArchiveTestRecipeEntry.File("layer2-3.zip", 256 * 1024, "stored"),
            ]),
            Construction: ArchiveControlConstruction.NestedFanoutDepthThree),
        ["many-small-entries"] = new(
            "many-small-entries", CaseRevision: 1, ExpectationRevision: 2, Classification: "valid",
            Suites: [CompatibilitySuite, SecuritySuite],
            Recipe: ManySmallEntriesRecipe),
        // A declared uncompressed size beyond the expanded budget over tiny physical
        // bytes: a declaration lie, never a real allocation (ticket #843). A bounded
        // resource case, so it serves the security suite per #834 as well.
        ["declared-size-oversized"] = MutatedDefinition(
            ArchiveTestMutationKind.DeclaredSizeOversized,
            controlCaseKey: DeflateControlCaseKey,
            suites: [MalformedSuite, SecuritySuite]),
        // Ticket #1281 under-declares both sizes in both headers while keeping the
        // complete DEFLATE payload intact. It is malformed and bounded-resource scoped.
        ["declared-size-undersized"] = MutatedDefinition(
            ArchiveTestMutationKind.DeclaredSizeUndersized,
            controlCaseKey: DeflateControlCaseKey,
            suites: [MalformedSuite, SecuritySuite]),
        // Ticket #843 combined chains: the audited field-level mutations composed in a
        // finite, explicit list; the chain order is the recipe, each mutation consumes
        // the previous result.
        ["combined-crc-and-name"] = CombinedDefinition(
            "combined-crc-and-name",
            ArchiveTestMutationKind.CrcLocalMismatch, ArchiveTestMutationKind.NameLocalCentralMismatch),
        ["combined-crc-and-truncate"] = CombinedDefinition(
            "combined-crc-and-truncate",
            ArchiveTestMutationKind.CrcLocalMismatch, ArchiveTestMutationKind.TruncatePayloadTail),
    };

    static ArchiveTestCatalog()
    {
        // Split the opt-in workload into fixture pairs within the ordinary per-Archive budget.
        const int EntriesPerFixture = 1_000;
        for (var shard = 0; shard < 10; shard++)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"empty-directories-{shard + 1:00}");
            var entries = Enumerable.Range(shard * EntriesPerFixture + 1, EntriesPerFixture)
                .Select(index => ArchiveTestRecipeEntry.Directory(
                    string.Create(CultureInfo.InvariantCulture, $"empty-{index:00000}/")))
                .ToArray();
            Cases.Add(key, DirectoryControl(key, entries, DirectoryWorkloadSuite));
        }
    }

    private static ArchiveTestCaseDefinition DirectoryControl(
        string key, IReadOnlyList<ArchiveTestRecipeEntry> entries, string suite = CompatibilitySuite) =>
        new(key, CaseRevision: 1, ExpectationRevision: 1, Classification: "valid",
            Suites: [suite], Recipe: new ArchiveTestRecipe(entries));

    private static string LengthBoundaryName(int suffixLength) =>
        string.Join("/", Enumerable.Repeat(new string('p', 240), 4)) + "/é" + new string('x', suffixLength) + ".txt";

    private const string MalformedClassification = "malformed";
    internal const string PolicySensitiveClassification = "policy-sensitive";

    /// <summary>Unix host system code (version-made-by high byte) for symlink entries.</summary>
    internal const byte UnixHostSystem = 3;
    private const string StoredControlCaseKey = "valid-stored";
    private const string DeflateControlCaseKey = "valid-deflate";
    private const string Bzip2ControlCaseKey = "valid-bzip2";
    private const string Deflate64ControlCaseKey = "valid-deflate64";
    private const string DeflateDynamicControlCaseKey = "valid-deflate-dynamic";
    private const string DeflateStoredBlockControlCaseKey = "valid-deflate-stored-block";
    private const string SignaturePayloadControlCaseKey = "valid-signature-payload";
    private const string SignatureCommentControlCaseKey = "valid-signatures-in-comment";
    private const string ExtraFieldControlCaseKey = "valid-extra-field";
    private const string Zip64ControlCaseKey = "valid-zip64-small";

    private static ArchiveTestCaseDefinition MutatedDefinition(
        ArchiveTestMutationKind mutation,
        string controlCaseKey = StoredControlCaseKey,
        string classification = MalformedClassification,
        IReadOnlyList<string>? suites = null,
        int expectationRevision = 2,
        IReadOnlyList<ArchiveTestAdapterCheck>? adapterChecks = null,
        ArchiveControlConstruction? controlConstruction = null) => new(
        mutation.ToCaseKey(), CaseRevision: 1, ExpectationRevision: expectationRevision + (adapterChecks is null ? 0 : 1), Classification: classification,
        Suites: suites ?? [MalformedSuite],
        Recipe: ControlRecipe(controlCaseKey),
        ControlCaseKey: controlCaseKey,
        Mutations: [mutation],
        AdapterChecks: adapterChecks,
        ControlConstruction: controlConstruction);

    /// <summary>An ordered mutation chain (ticket #843): a finite, explicit combination
    /// over the stored control; each mutation consumes the previous result.</summary>
    private static ArchiveTestCaseDefinition CombinedDefinition(string caseKey, params ArchiveTestMutationKind[] chain) => new(
        caseKey, CaseRevision: 1, ExpectationRevision: 2, Classification: MalformedClassification,
        Suites: [MalformedSuite],
        Recipe: ControlRecipe(StoredControlCaseKey),
        ControlCaseKey: StoredControlCaseKey,
        Mutations: chain);

    /// <summary>A policy-sensitive recipe (ticket #842): suite security, no mutation,
    /// and optional name construction when the standard writer cannot emit the bytes.</summary>
    private static ArchiveTestCaseDefinition PolicyDefinition(
        string caseKey, ArchiveTestRecipe recipe, ArchiveControlConstruction? construction = null) => new(
        caseKey, CaseRevision: 1, ExpectationRevision: 2, Classification: PolicySensitiveClassification,
        Suites: [SecuritySuite],
        Recipe: recipe,
        Construction: construction);

    private static ArchiveTestRecipe ControlRecipe(string controlCaseKey) => controlCaseKey switch
    {
        StoredControlCaseKey or ExtraFieldControlCaseKey => StoredControlRecipe,
        SignatureCommentControlCaseKey => SignatureCommentControlRecipe,
        DeflateControlCaseKey => DeflateControlRecipe,
        Bzip2ControlCaseKey => Bzip2ControlRecipe,
        DeflateDynamicControlCaseKey => DeflateDynamicRecipe,
        DeflateStoredBlockControlCaseKey => DeflateStoredBlockRecipe,
        Deflate64ControlCaseKey => Deflate64ControlRecipe,
        SignaturePayloadControlCaseKey => SignaturePayloadControlRecipe,
        Zip64ControlCaseKey => Zip64ControlRecipe,
        "valid-descriptor-signature" => DescriptorControlRecipe,
        "valid-unicode-path" => SafeControlRecipe,
        "valid-cp437-name" => Cp437NameControlRecipe,
        "valid-mixed-methods" => MixedMethodsRecipe,
        _ => throw new InvalidOperationException($"Unknown Archive Test control Case Key '{controlCaseKey}'."),
    };

    // The Deflate64 control recipe (tickets #898 and #900), shared with the cases
    // that corrupt Deflate64 payload bytes.
    private static ArchiveTestRecipe Deflate64ControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("doc.txt", 400, "deflate64"),
    ]);

    private static ArchiveTestRecipe BuildManifestRecordRecipe()
    {
        var document = "document contents\n"u8.ToArray();
        var notes = "document notes\n"u8.ToArray();
        var incorrectDigest = Convert.ToHexStringLower(SHA256.HashData("other document\n"u8));
        var record = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"document.txt,sha256={incorrectDigest},{document.Length + 1}\nRECORD,,\n"));
        return new(
        [
            new("document.txt", document.Length, "stored", IsDirectory: false, PayloadPrefix: document),
            new("notes.txt", notes.Length, "stored", IsDirectory: false, PayloadPrefix: notes),
            new("RECORD", record.Length, "stored", IsDirectory: false, PayloadPrefix: record),
        ]);
    }

    private static ArchiveTestRecipe BuildSpoofedDescriptorRecipe()
    {
        var prefix = "atc-descriptor-prefix-payload-0123456789"u8.ToArray();
        var suffix = "atc-descriptor-suffix-payload-0123456789"u8.ToArray();
        var payload = new byte[prefix.Length + 16 + suffix.Length];
        prefix.CopyTo(payload, 0);
        var spoof = payload.AsSpan(prefix.Length, 16);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(spoof, 0x08074b50u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(spoof.Slice(4), ArchiveFixtureBuilder.Crc32(prefix));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(spoof.Slice(8), (uint)prefix.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(spoof.Slice(12), (uint)prefix.Length);
        suffix.CopyTo(payload, prefix.Length + 16);
        return new(
        [
            new("d.txt", payload.Length, "stored", IsDirectory: false, PayloadPrefix: payload),
        ]);
    }

    private static ArchiveTestRecipe StoredControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("a.txt", 100, "stored"),
        ArchiveTestRecipeEntry.File("b.bin", 40, "stored"),
    ]);

    // The BZip2 control recipe (tickets #897 and #900), shared with the cases
    // that need BZip2 payload bytes under honest or relabeled headers.
    private static ArchiveTestRecipe Bzip2ControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("doc.bin", 400, "bzip2"),
    ]);

    // One MiB of a single repeated byte under BZip2 (ticket #900): the bounded
    // honest high-ratio counterpart to the corruption cases.
    private static ArchiveTestRecipe HighRatioBzip2Recipe => HighRatioRecipe("hi-bz2.bin", "bzip2");

    // The control for the unicode-path-extra-mismatch case (ticket #871): one stored
    // entry under a benign standard name; the construction injects the discrepant
    // Info-ZIP Unicode Path subfield into both headers.
    private static ArchiveTestRecipe SafeControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("safe.txt", 60, "stored"),
    ]);

    // The recipe for the valid-mixed-methods case (ticket #899): one entry per
    // codec family, all honest. The hand-built path encodes each member natively.
    private static ArchiveTestRecipe MixedMethodsRecipe => new(
    [
        ArchiveTestRecipeEntry.File("a.txt", 100, "stored"),
        ArchiveTestRecipeEntry.File("b.bin", 400, "deflate"),
        ArchiveTestRecipeEntry.File("c.bz2", 400, "bzip2"),
    ]);

    // The recipe for the hostile-name cases (ticket #876): one stored entry under
    // the placeholder name the constructions rewrite to hostile bytes. The writer
    // would reject NUL and C0 names, so the placeholder keeps standard generation
    // intact while the raw-name path carries the hazard.
    private static ArchiveTestRecipe HostileNameRecipe => new(
    [
        ArchiveTestRecipeEntry.File("report.pdfX.exe", 40, "stored"),
    ]);

    // Ticket #1290: policy-name placeholders become the sibling-prefix and
    // percent-encoded traversal names without moving any Archive structure. The
    // constructed names exceed the ordinary depth-2 budget because normalization
    // behavior is under test; ordinary verification never extracts this Archive.
    private static ArchiveTestRecipe HostileNameSiblingPrefixRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("sibling-placeholderx", "sibling-prefix"),
        ArchiveTestRecipeEntry.PolicyFile("encoded-placeholderx", "encoded-traversal"),
    ]);

    // The recipe for the zip-bomb-overlapping-deflate case (ticket #872): 64
    // identical deflate entries sharing one physical stream; 64 x 64 KiB = 4 MiB
    // declared expansion, honestly structured and within the 32 MiB budget.
    private static ArchiveTestRecipe OverlappingBombRecipe => new(
    [
        .. Enumerable.Repeat(ArchiveTestRecipeEntry.File("shared.bin", 65536, "deflate"), 64),
    ]);

    // The dynamic-deflate recipe (ticket #874): one DEFLATE entry over the varied
    // text above, which makes the standard writer emit a dynamic Huffman first
    // block (verified by the case test pinning BTYPE 10, never assumed).
    private static ArchiveTestRecipe DeflateDynamicRecipe => new(
    [
        new ArchiveTestRecipeEntry("dyn.txt", 4096, "deflate", IsDirectory: false, PayloadPrefix: DeflateDynamicText),
    ]);

    private static ArchiveTestRecipe DeflateStoredBlockRecipe => new(
    [
        ArchiveTestRecipeEntry.File("stored-block.txt", 65_536, "deflate"),
    ]);

    // The deflate control for the declared-size-oversized, declared-size-undersized,
    // orphan-local-header, and deflate-invalid-btype mutations: one deflated entry
    // whose compressed bytes are far smaller than its honest uncompressed size.
    private static ArchiveTestRecipe DeflateControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("doc.txt", 400, "deflate"),
    ]);

    private static ArchiveTestRecipe SignaturePayloadControlRecipe => new(
    [
        new ArchiveTestRecipeEntry(
            "sig.txt", 40, "stored", IsDirectory: false, PayloadPrefix: SignatureLikePrefix),
    ]);

    // A single stored entry so the descriptor controls carry exactly one data descriptor
    // whose form is the only variable between the signed and unsigned variants.
    private static ArchiveTestRecipe DescriptorControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("d.txt", 100, "stored"),
    ]);

    // A non-ASCII name: the standard writer encodes it as UTF-8 with bit 11 set.
    private static ArchiveTestRecipe Utf8NameControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("café.txt", 60, "stored"),
    ]);

    // An ASCII placeholder name of the same byte length as its CP437 target
    // ("caf\x82.txt"): the Cp437Name construction swaps one byte, no offsets shift.
    private static ArchiveTestRecipe Cp437NameControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("cafx.txt", 60, "stored"),
    ]);

    // An ASCII placeholder name of the same byte length as its legacy-codec
    // targets ("ab\x5C.txt" with a two-byte trail character): the
    // EncodingTrailByteName construction swaps the leading two bytes, no offsets
    // shift (ticket #887).
    private static ArchiveTestRecipe EncodingTrailByteControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("ab.txt", 60, "stored"),
    ]);

    // § has equal-width but different CP932/UTF-8 encodings (8198 vs c2a7),
    // so LocalCodecRewrite can keep the Archive's offsets in place.
    private static ArchiveTestRecipe EncodingCodecDivergenceControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("§.txt", 60, "stored"),
    ]);

    // The entry payload itself begins with signature-like bytes (pure data), and the
    // archive comment adds more signature-like bytes after the EOCD.
    private static ArchiveTestRecipe SignatureCommentControlRecipe => new(
    [
        new ArchiveTestRecipeEntry(
            "note.txt", 40, "stored", IsDirectory: false, PayloadPrefix: SignatureLikePrefix),
    ]);

    private static ArchiveTestRecipe Zip64ControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("z64.txt", 30, "stored"),
    ]);

    // The recipe for the Zip64 data-descriptor controls (ticket #934): one
    // deflate entry streamed through a descriptor; the builder selects the
    // descriptor form.
    private static ArchiveTestRecipe Zip64DescriptorControlRecipe => new(
    [
        ArchiveTestRecipeEntry.File("zd.txt", 400, "deflate"),
    ]);

    // Ticket #843 resource recipes: honest high compression, genuine depth-two
    // nesting, and the exact entry cap. All are valid Archives with true sizes.

    // One MiB of a single repeated byte: an intentionally high, honest compression
    // ratio — the bounded counterpart of a decompression bomb. The codec and member
    // name vary per case (deflate for #843, BZip2 for #900).
    private static ArchiveTestRecipe HighRatioControlRecipe => HighRatioRecipe("hi-ratio.bin", "deflate");

    private static ArchiveTestRecipe HighRatioRecipe(string name, string method)
    {
        const int ExpandedLength = 1024 * 1024;
        var repeated = new byte[ExpandedLength];
        Array.Fill(repeated, (byte)0x41);
        return new ArchiveTestRecipe(
        [
            new ArchiveTestRecipeEntry(name, ExpandedLength, method, IsDirectory: false, PayloadPrefix: repeated),
        ]);
    }

    // A genuine depth-two nesting: the outer Archive carries a real inner Archive as
    // one member's exact content plus a plain sibling file; the inner Archive holds
    // only a regular file — no recursive self-reference, no third level.
    private static ArchiveTestRecipe NestedArchiveControlRecipe => new(
    [
        NestedArchiveEntry(),
        ArchiveTestRecipeEntry.File("outer.txt", 30, "stored"),
    ]);

    private static ArchiveTestRecipe OpaqueNestedArchiveRecipe(bool reverse)
    {
        var inner = NestedArchiveEntry();
        var bytes = "PK\u0003\u0004ordinary bytes"u8.ToArray();
        var plain = new ArchiveTestRecipeEntry("zip-looking.bin", bytes.Length, "stored", IsDirectory: false, PayloadPrefix: bytes);
        return new ArchiveTestRecipe(reverse ? [plain, inner] : [inner, plain]);
    }

    private static ArchiveTestRecipeEntry NestedArchiveEntry()
    {
        var bytes = BuildInnerArchiveBytes();
        return new ArchiveTestRecipeEntry("inner.zip", bytes.Length, "stored", IsDirectory: false, PayloadPrefix: bytes);
    }

    // Built with a fixed timestamp and host-independent entry metadata (issue #1178) so
    // the inner Archive's bytes are deterministic recipe content, like every other
    // payload.
    private static byte[] BuildInnerArchiveBytes() =>
        ArchiveFixtureBuilder.BuildHostIndependentArchive(archive =>
        {
            var entry = archive.CreateEntry("inner.txt", CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var entryStream = entry.Open();
            entryStream.Write("atc-nested-inner"u8);
        });

    // Exactly the 1,000-entry cap: small, distinct, honest members; no hidden extras.
    private static ArchiveTestRecipe ManySmallEntriesRecipe => new(
    [
        .. Enumerable.Range(0, ArchiveTestCaseSemantics.MaxEntries)
            .Select(index => ArchiveTestRecipeEntry.File($"small-{index:0000}.txt", 8, "stored")),
    ]);

    // Ticket #842 policy-sensitive recipes: tiny inert ASCII payloads; the member
    // name bytes are the hazard under test. Collision variants carry different texts
    // so overwrite choices stay observable by content hash.

    private static ArchiveTestRecipe ParentTraversalRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("../escape.txt", "atc-parent-traversal"),
    ]);

    private static ArchiveTestRecipe PosixAbsoluteRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("/etc/target.txt", "atc-posix-absolute"),
    ]);

    private static ArchiveTestRecipe WindowsDriveRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile(@"C:\boot.txt", "atc-windows-drive"),
    ]);

    private static ArchiveTestRecipe UncRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile(@"\\server\share\doc.txt", "atc-unc-escape"),
    ]);

    // Windows reserved device names with innocuous extensions.
    private static ArchiveTestRecipe ReservedDeviceRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("NUL.txt", "atc-reserved-nul"),
        ArchiveTestRecipeEntry.PolicyFile("CON.txt", "atc-reserved-con"),
    ]);

    // Win32 strips trailing dots and spaces from filenames; POSIX keeps them.
    private static ArchiveTestRecipe TrailingDotSpaceRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("trailing.dot.", "atc-trailing-dot"),
        ArchiveTestRecipeEntry.PolicyFile("trailing.txt ", "atc-trailing-space"),
    ]);

    private static ArchiveTestRecipe DuplicateNameRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("dup.txt", "atc-duplicate-first"),
        ArchiveTestRecipeEntry.PolicyFile("dup.txt", "atc-duplicate-second"),
    ]);

    private static ArchiveTestRecipe CaseCollisionRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("node.txt", "atc-case-lower"),
        ArchiveTestRecipeEntry.PolicyFile("Node.txt", "atc-case-upper"),
    ]);

    // NFC ("café.txt", U+00E9) and NFD ("cafe" + U+0301) byte sequences: distinct
    // raw bytes that decode to equal names under Unicode normalization.
    private static ArchiveTestRecipe NormalizationCollisionRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("café.txt", "atc-nfc-text"),
        ArchiveTestRecipeEntry.PolicyFile("cafe\u0301.txt", "atc-nfd-text"),
    ]);

    // A file and a same-named directory path: the conflict an extractor must resolve
    // without silently dropping either member.
    private static ArchiveTestRecipe FileDirectoryConflictRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("node", "atc-conflict-file"),
        ArchiveTestRecipeEntry.PolicyFile("node/child.txt", "atc-conflict-child"),
    ]);

    // Ticket #880 Azure directory markers: the slash-named file entry, the legacy
    // $folder$ marker, and a genuine child. All three coexist without colliding in
    // ZIP semantics; Blob flat-namespace migration is where they interact.
    // Distinct from #875 (directory classification confusion): the trailing slash
    // here is an Azure marker name, not a classifier probe — payloads stay distinct
    // so overwrite choices remain observable by content hash at the artifact level
    // (the sidecar records slash-suffixed names as Kind directory with null hash).
    private static ArchiveTestRecipe AzureDirectoryMarkerRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("folder/", "atc-azure-dir-marker"),
        ArchiveTestRecipeEntry.PolicyFile("folder_$folder$", "atc-azure-folder"),
        ArchiveTestRecipeEntry.PolicyFile("folder/child.txt", "atc-azure-child"),
    ]);

    // Ticket #884 bidi override: the member name embeds a Unicode right-to-left
    // override character. Valid Archive bytes; the hazard is display spoofing in
    // review UIs — the control character must be preserved verbatim, never
    // stripped or normalized. The frozen byte pin lives in the bidi test.
    private static ArchiveTestRecipe BidiOverrideRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile(string.Concat("payload", (char)0x202E, "txt.exe"), "atc-bidi-spoof"),
    ]);

    // Tickets #885, #886, and #879 consolidated Windows-illegal-character matrix:
    // the colon ADS separator, angle/quotes/pipe/wildcard characters, an
    // intermediate trailing-dot segment, and a raw backslash name. All are
    // ordinary POSIX names; only Windows extractors must refuse or sanitize.
    private static ArchiveTestRecipe WindowsIllegalCharsRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("test.txt:hidden", "atc-illegal-colon"),
        ArchiveTestRecipeEntry.PolicyFile("a<b.txt", "atc-illegal-angle-open"),
        ArchiveTestRecipeEntry.PolicyFile("a>b.txt", "atc-illegal-angle-close"),
        ArchiveTestRecipeEntry.PolicyFile("a\"b.txt", "atc-illegal-quote"),
        ArchiveTestRecipeEntry.PolicyFile("a|b.txt", "atc-illegal-pipe"),
        ArchiveTestRecipeEntry.PolicyFile("a?b.txt", "atc-illegal-question"),
        ArchiveTestRecipeEntry.PolicyFile("a*b.txt", "atc-illegal-star"),
        ArchiveTestRecipeEntry.PolicyFile("folder./doc.txt", "atc-illegal-intermediate-dot"),
        ArchiveTestRecipeEntry.PolicyFile("a\\b.txt", "atc-illegal-backslash"),
    ]);

    // Ticket #882 Azure-disallowed Unicode: entry names carrying codepoints Azure
    // Storage rejects (non-characters U+FDD0 and U+FFFE, C1 control U+0085).
    // U+0085 (NEL, 133) not U+0005: SourcePathSanitizer rejects c < 32, so U+0005
    // needs hostile construction; U+0085 passes as standard PolicyFile. Valid
    // Archive names; only the downstream upload contract is in question.
    private static ArchiveTestRecipe AzureDisallowedUnicodeRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile(string.Concat("data", (char)0xFDD0, "file.txt"), "atc-azure-nonchar"),
        ArchiveTestRecipeEntry.PolicyFile(string.Concat("data", (char)0x85, "file.txt"), "atc-azure-c1ctrl"),
        ArchiveTestRecipeEntry.PolicyFile(string.Concat("data", (char)0xFFFE, "file.txt"), "atc-azure-nonchar-fffe"),
    ]);

    // Ticket #889 zero-width collision: visually identical names distinguished
    // only by a zero-width space (U+200B), with distinct payloads so overwrite
    // choices stay observable by content hash.
    private static ArchiveTestRecipe ZeroWidthCollisionRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("data.txt", "atc-zw-visible"),
        ArchiveTestRecipeEntry.PolicyFile(string.Concat("data", (char)0x200B, ".txt"), "atc-zw-hidden"),
    ]);

    // Ticket #888 emoji ZWJ NAME_MAX boundary: one family glyph (U+1F468 U+200D
    // U+1F469 U+200D U+1F467 U+200D U+1F466) is 7 scalars, 11 UTF-16 code units,
    // and 25 UTF-8 bytes. Ten glyphs plus ".txt" land on 254 bytes (legal on
    // Linux); eleven glyphs plus ".txt" land on 279 bytes (ENAMETOOLONG on
    // Linux ext4/XFS/btrfs, fine on Windows NTFS). No path separators, so the
    // depth-two budget holds; PolicyFile bypasses path validation regardless.
    private static string EmojiNameMaxName(int glyphs) =>
        string.Concat(Enumerable.Repeat("\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466", glyphs)) + ".txt";

    private static ArchiveTestRecipe EmojiNameMaxRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile(EmojiNameMaxName(10), "atc-emoji-boundary"),
        ArchiveTestRecipeEntry.PolicyFile(EmojiNameMaxName(11), "atc-emoji-exceeded"),
    ]);

    // Ticket #878 ADLS Gen2 segment depth: container-relative member paths of
    // 63 and 64 segments, including the filename. ADLS Gen2 also counts the
    // account and container when evaluating the destination path.
    private static string AdlsPath(int segments) =>
        string.Join("/", Enumerable.Range(1, segments - 1).Select(index => $"d{index:00}")) + "/target.txt";

    private static ArchiveTestRecipe AdlsSegmentBoundaryRecipe => new(
    [
        ArchiveTestRecipeEntry.DeepPathFile(AdlsPath(63), "atc-adls-boundary"),
    ]);

    private static ArchiveTestRecipe AdlsSegmentExceededRecipe => new(
    [
        ArchiveTestRecipeEntry.DeepPathFile(AdlsPath(64), "atc-adls-exceeded"),
    ]);

    // Ticket #875 entry-type confusion: a trailing-slash directory marker carrying a
    // payload, and a slash-less entry carrying the raw attribute value 0x10 (the DOS
    // directory attribute value, carried under the pinned Unix host bit) with a payload.
    // Both are valid ZIP syntax; only extractor classification is in question.
    private static ArchiveTestRecipe DirectorySlashWithPayloadRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("testdir/", "atc-dir-slash-payload"),
    ]);

    private static ArchiveTestRecipe DirectoryAttributeWithPayloadRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("testfile", "atc-dir-attr-payload", externalAttributes: 0x10),
    ]);

    // A Unix symlink entry (S_IFLNK | 0777 mode bits, Unix host) whose inert text
    // content holds a relative escape target, followed by a descendant entry. Only
    // Archive bytes are created; no OS symlink ever exists.
    private static ArchiveTestRecipe SymlinkThenDescendantRecipe => new(
    [
        ArchiveTestRecipeEntry.PolicyFile("link", "../outside.txt", externalAttributes: 0xA1FF_0000, hostSystem: UnixHostSystem),
        ArchiveTestRecipeEntry.PolicyFile("link/child.txt", "atc-symlink-descendant"),
    ]);

    internal static ArchiveTestCaseDefinition GetCase(string caseKey) =>
        Cases.TryGetValue(caseKey, out var definition)
            ? definition
            : throw new KeyNotFoundException($"Unknown Archive Test Case Key '{caseKey}'. Known keys: {string.Join(", ", Cases.Keys.Order())}.");

    /// <summary>Maps a raw <c>--archive-test-suite</c> value to its canonical name
    /// (case-insensitive), or <see langword="null"/> when it is not in
    /// <see cref="SupportedSuites"/>. The single allowlist behind the CLI, the
    /// invalid-value diagnostic, the help text, and <see cref="ListSuite"/>.</summary>
    internal static string? ResolveSuite(string raw) =>
        SupportedSuites.FirstOrDefault(suite => string.Equals(suite, raw, StringComparison.OrdinalIgnoreCase));

    /// <summary>The cases in <paramref name="suite"/>, in ordinal Case Key order.
    /// <paramref name="suite"/> must be a canonical name from <see cref="SupportedSuites"/>
    /// and is matched case-sensitively — resolve raw operator input through
    /// <see cref="ResolveSuite"/> first.</summary>
    internal static IReadOnlyList<ArchiveTestCaseDefinition> ListSuite(string suite)
    {
        if (!SupportedSuites.Contains(suite, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown Archive Test suite '{suite}'.");
        }

        return [.. Cases.Values
            .Where(c => suite == AllSuites ? !c.Suites.Contains(DirectoryWorkloadSuite) : c.Suites.Contains(suite))
            .OrderBy(c => c.CaseKey, StringComparer.Ordinal)];
    }
}
