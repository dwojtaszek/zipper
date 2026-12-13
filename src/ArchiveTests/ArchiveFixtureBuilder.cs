using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

using ICSharpCode.SharpZipLib.BZip2;

namespace Zipper.ArchiveTests;

/// <summary>
/// One built entry: the recipe's expected content bytes and hash, returned from the
/// recipe itself — the oracle is not derived by re-reading the writer's result.
/// </summary>
internal sealed record ArchiveFixtureEntryExpectation(
    int Ordinal,
    string Name,
    bool IsDirectory,
    ushort Method,
    byte[] Content,
    string ContentSha256,
    string PayloadCodec);

internal sealed record ArchiveFixtureArtifact(
    byte[] ArchiveBytes,
    string ArchiveSha256,
    ArchiveFixtureLayout Layout,
    IReadOnlyList<ArchiveFixtureEntryExpectation> Entries,
    IReadOnlyList<ArchiveTestMutation> Mutations);

/// <summary>
/// Builds the valid baseline (control) Archives for Archive Test cases using the
/// standard <see cref="ZipArchive"/> library for ordinary stored/deflate recipes
/// (never the Standard-mode pipeline), then captures the exact structure layout.
/// Hand-built constructions serialize headers directly around controlled DEFLATE,
/// Deflate64, or BZip2 streams. Budgets (REQ-213) are enforced with checked arithmetic
/// during writes, one artifact at a time. No filesystem output.
/// </summary>
internal static class ArchiveFixtureBuilder
{
    private static readonly DateTimeOffset FixedDosTimestamp = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// External attributes the standard writer records for a plain entry on a Unix host:
    /// <c>S_IFREG | 0644</c> for a file and <c>S_IFDIR | 0755</c> for a trailing-slash
    /// name, shifted into the high 16 bits. Pinned explicitly so the Archive bytes never
    /// depend on the build host's <c>ZipArchive</c> defaults, which are zero on Windows
    /// (issue #1178).
    /// </summary>
    private const uint UnixFileExternalAttributes = (0x8000u | 0x1A4u) << 16;

    private const uint UnixDirectoryExternalAttributes = (0x4000u | 0x1EDu) << 16;

    internal static uint UnixDefaultExternalAttributes(string entryName) =>
        entryName.EndsWith('/') ? UnixDirectoryExternalAttributes : UnixFileExternalAttributes;

    /// <summary>
    /// The 64-byte non-Archive prefix for the prefixed cases (ticket #873): ASCII text
    /// carrying no ZIP signatures, so it is inert data, never a structure. Shared with
    /// the unrebased mutation so both cases carry the identical prefix bytes.
    /// </summary>
    internal static byte[] ArchivePrefixStub { get; } = BuildPrefixStub();

    private static byte[] BuildPrefixStub()
    {
        var stub = Encoding.ASCII.GetBytes("# zipper prefixed-archive stub (CD rebased past this line).");
        if (stub.Length > 63)
        {
            throw new InvalidOperationException("The Archive prefix stub exceeds 63 bytes.");
        }

        var padded = new byte[64];
        stub.CopyTo(padded, 0);
        Array.Fill(padded, (byte)'.', stub.Length, 63 - stub.Length);
        padded[63] = (byte)'\n';
        return padded;
    }

    internal static ArchiveFixtureArtifact BuildControl(string caseKey, int seed, CancellationToken cancellationToken) =>
        Build(ArchiveTestCatalog.GetCase(caseKey), seed, cancellationToken);

    internal static ArchiveFixtureArtifact Build(ArchiveTestCaseDefinition definition, int seed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        cancellationToken.ThrowIfCancellationRequested();

        // Hard budget pre-checks (REQ-213, ticket #843): reject one-over recipes before
        // generating any payload — an oversized recipe never allocates or hashes its
        // content. The uncompressed member length is exact for stored entries and a
        // safe v1 upper bound overall: no catalog case may carry a single member whose
        // expanded content alone exceeds the physical Archive budget (that is the
        // decompression-bomb shape this catalog refuses by scope). The in-loop checks
        // below remain as write-time backstops.
        if (definition.Recipe.Entries.Count > ArchiveTestCaseSemantics.MaxEntries)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' exceeds the {ArchiveTestCaseSemantics.MaxEntries}-entry budget.");
        }

        long totalExpanded = 0;
        foreach (var recipeEntry in definition.Recipe.Entries)
        {
            // Unknown method strings fail here, never silently become deflate.
            ArchiveTestCodec.WireCode(recipeEntry.PayloadCodec);
            totalExpanded = checked(totalExpanded + recipeEntry.Length);
        }

        if (totalExpanded > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' exceeds the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte expanded budget.");
        }

        foreach (var recipeEntry in definition.Recipe.Entries)
        {
            if (30L + Encoding.UTF8.GetByteCount(recipeEntry.Name) + recipeEntry.Length
                > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
            {
                throw new InvalidDataException(
                    $"Archive Test case '{definition.CaseKey}' exceeds the {ArchiveTestCaseSemantics.MaxArchivePhysicalBytes}-byte physical Archive budget.");
            }
        }

        // Malformed cases start from their named valid control at the same Seed, then apply
        // the ordered mutation chain; the artifact keeps the control's layout and entry
        // expectations (before-mutation coordinates) plus the ordered mutation records.
        if (definition.Mutations is { Count: > 0 } chain && definition.ControlCaseKey is { } controlCaseKey)
        {
            var controlDefinition = ArchiveTestCatalog.GetCase(controlCaseKey);
            if (controlDefinition.IsMutation)
            {
                throw new InvalidOperationException(
                    $"Archive Test case '{definition.CaseKey}': its control '{controlCaseKey}' is itself a mutation case; controls must be valid cases.");
            }

            if (definition.ControlConstruction is { } controlConstruction)
            {
                controlDefinition = controlDefinition with { Construction = controlConstruction };
            }

            // The control's own comment expectation carries over to every re-read: a
            // comment-bearing control must not be misread mid-chain.
            var controlExpectedCommentLength = controlDefinition.Construction switch
            {
                ArchiveControlConstruction.ArchiveComment => ArchiveTestCatalog.SignatureCommentLength,
                ArchiveControlConstruction.PinnedMaxEocdComment => ushort.MaxValue,
                _ => 0,
            };
            var current = Build(controlDefinition, seed, cancellationToken);
            var records = new List<ArchiveTestMutation>();
            for (var index = 0; index < chain.Count; index++)
            {
                var mutated = ArchiveFixtureMutator.Apply(chain[index], current);
                records.AddRange(mutated.Mutations);
                current = current with
                {
                    ArchiveBytes = mutated.ArchiveBytes,
                    ArchiveSha256 = mutated.ArchiveSha256,
                    Mutations = [],
                };

                // A later mutation still needs field offsets: recompute the layout from
                // the current bytes instead of reusing the control's (now possibly
                // stale) coordinates — never a stale offset. An unreadable intermediate
                // (e.g. a truncation already removed the EOCD) is an invalid recipe
                // sequence and is rejected descriptively.
                if (index + 1 < chain.Count)
                {
                    try
                    {
                        current = current with
                        {
                            Layout = ArchiveFixtureLayout.Read(current.ArchiveBytes, controlExpectedCommentLength),
                        };
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"Archive Test case '{definition.CaseKey}': invalid mutation chain — the intermediate Archive after '{chain[index].ToCaseKey()}' has no readable layout, so '{chain[index + 1].ToCaseKey()}' cannot be applied ({ex.GetType().Name}: {ex.Message}).", ex);
                    }
                }
            }

            return current with { Mutations = records };
        }

        if (BuildSpecializedControl(definition, seed, cancellationToken) is { } specialized)
        {
            return specialized;
        }

        if (definition.Recipe.Entries.Any(e => ArchiveTestCodec.WireCode(e.PayloadCodec) is ArchiveTestCodec.Deflate64 or ArchiveTestCodec.Bzip2))
        {
            return BuildHandBuiltCoded(definition, seed, cancellationToken);
        }

        var expectations = new List<ArchiveFixtureEntryExpectation>(definition.Recipe.Entries.Count);
        using var stream = new MemoryStream();
        // Non-seekable write target: the standard writer cannot patch the local header
        // afterwards, so it emits data descriptors with the signature (APPNOTE §4.3.9).
        // The unsigned-descriptor baseline is built the same way first, then stripped.
        Stream writeTarget = definition.Construction is ArchiveControlConstruction.NonSeekableDescriptor
            or ArchiveControlConstruction.StripDescriptorSignature
            ? new NonSeekableMemoryStream(stream)
            : stream;
        using (var archive = new ZipArchive(writeTarget, ZipArchiveMode.Create, leaveOpen: true))
        {
            var ordinal = 0;
            long expandedBytes = 0;
            foreach (var recipeEntry in definition.Recipe.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ordinal >= ArchiveTestCaseSemantics.MaxEntries)
                {
                    throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' exceeds the {ArchiveTestCaseSemantics.MaxEntries}-entry budget.");
                }

                // Policy-sensitive entries (ticket #842) keep their names verbatim: the
                // name bytes are the hazard under test, so the generation-time guard is
                // bypassed for them alone. Bounded deep paths use the dedicated
                // 64-segment guard. This builder only writes in-memory Archive bytes.
                ValidateRecipeEntryPath(recipeEntry, definition.CaseKey);

                var content = GeneratePayload(definition.CaseKey, seed, recipeEntry);
                expandedBytes = checked(expandedBytes + content.Length);
                if (expandedBytes > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
                {
                    throw new InvalidDataException(
                        $"Archive Test case '{definition.CaseKey}' exceeds the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte expanded budget.");
                }

                if (stream.Length + 30L + Encoding.UTF8.GetByteCount(recipeEntry.Name) + content.Length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
                {
                    throw new InvalidDataException(
                        $"Archive Test case '{definition.CaseKey}' exceeds the {ArchiveTestCaseSemantics.MaxArchivePhysicalBytes}-byte physical Archive budget.");
                }

                var code = ArchiveTestCodec.WireCode(recipeEntry.PayloadCodec);
                var level = code == ArchiveTestCodec.Stored ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
                var entry = archive.CreateEntry(recipeEntry.Name, level);
                entry.LastWriteTime = FixedDosTimestamp;
                // Pin the external attributes to a host-independent value: the standard
                // writer synthesizes host-OS metadata (Unix mode bits on Linux/macOS,
                // zero on Windows), which would otherwise make the frozen goldens differ
                // by build host (issue #1178). Documented Unix mode bits win (e.g.
                // S_IFLNK | 0777 for symlink entries); every other entry gets the Unix
                // default the writer produced when the goldens were frozen. Pure metadata
                // bytes — no filesystem object is ever created.
                entry.ExternalAttributes = unchecked((int)(recipeEntry.ExternalAttributes != 0
                    ? recipeEntry.ExternalAttributes
                    : UnixDefaultExternalAttributes(recipeEntry.Name)));
                using (var entryStream = entry.Open())
                {
                    entryStream.Write(content);
                }

                expectations.Add(new ArchiveFixtureEntryExpectation(
                    Ordinal: ordinal,
                    Name: recipeEntry.Name,
                    IsDirectory: recipeEntry.IsDirectory,
                    Method: code,
                    Content: content,
                    ContentSha256: Convert.ToHexStringLower(SHA256.HashData(content)),
                    PayloadCodec: recipeEntry.PayloadCodec));

                ordinal++;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var archiveBytes = stream.ToArray();

        // Baseline construction (valid, never a defect): applied after the standard
        // writer finalized the Archive, before layout capture, so the captured layout
        // reflects the constructed bytes.
        if (definition.Construction is ArchiveControlConstruction.LocalExtraField)
        {
            archiveBytes = EnrichLocalExtraField(archiveBytes, definition.CaseKey);
        }
        else if (definition.Construction is ArchiveControlConstruction.InfoZipUnicodePath)
        {
            archiveBytes = EnrichUnicodePath(archiveBytes, definition.CaseKey, Encoding.UTF8.GetBytes("../../escaped.txt"));
        }
        else if (definition.Construction is ArchiveControlConstruction.UnicodePathClean)
        {
            archiveBytes = EnrichUnicodePath(archiveBytes, definition.CaseKey, Encoding.UTF8.GetBytes("safe.txt"));
        }
        else if (definition.Construction is ArchiveControlConstruction.PrefixedArchive)
        {
            archiveBytes = PrependPrefix(archiveBytes, definition.CaseKey);
        }
        else if (definition.Construction is ArchiveControlConstruction.HostileNameNullByte)
        {
            archiveBytes = PatchHostileName(archiveBytes, definition.CaseKey, static name =>
            {
                if (name.Length != 15 || name[10] != (byte)'X')
                {
                    throw new InvalidOperationException("The null-byte baseline expects the 15-byte placeholder name 'report.pdfX.exe' with 'X' at name index 10.");
                }

                name[10] = 0x00;
            });
        }
        else if (definition.Construction is ArchiveControlConstruction.HostileNameControlChars)
        {
            archiveBytes = PatchHostileName(archiveBytes, definition.CaseKey, static name =>
            {
                if (name.Length != 15 || name[0] != (byte)'r' || name[1] != (byte)'e' || name[2] != (byte)'p' || name[10] != (byte)'X')
                {
                    throw new InvalidOperationException("The C0 baseline expects the 15-byte placeholder name 'report.pdfX.exe'.");
                }

                name[0] = 0x01;
                name[1] = 0x02;
                name[2] = 0x03;
            });
        }
        else if (definition.Construction is ArchiveControlConstruction.HostileNameSiblingPrefix)
        {
            archiveBytes = PatchHostileName(archiveBytes, definition.CaseKey, static name =>
            {
                if (name.AsSpan().SequenceEqual("sibling-placeholderx"u8))
                {
                    "x/../../docs../e.txt"u8.CopyTo(name);
                }
                else if (name.AsSpan().SequenceEqual("encoded-placeholderx"u8))
                {
                    "..%2f..%2fescape.txt"u8.CopyTo(name);
                }
                else
                {
                    throw new InvalidOperationException(
                        "The sibling-prefix baseline expects the 20-byte name placeholders 'sibling-placeholderx' and 'encoded-placeholderx'.");
                }
            });
        }
        else if (definition.Construction is ArchiveControlConstruction.StripDescriptorSignature)
        {
            archiveBytes = StripDescriptorSignature(archiveBytes, definition.CaseKey);
        }
        else if (definition.Construction is ArchiveControlConstruction.Cp437Name)
        {
            archiveBytes = SwapCp437NameByte(archiveBytes, definition.CaseKey);
        }
        else if (definition.Construction is ArchiveControlConstruction.EncodingTrailByteName)
        {
            archiveBytes = SwapEncodingNameTrailByte(archiveBytes, definition.CaseKey);
        }
        else if (definition.Construction is ArchiveControlConstruction.LocalCodecRewrite)
        {
            archiveBytes = RewriteLocalNameToCp932(archiveBytes, definition.CaseKey);
        }
        else if (definition.Construction is ArchiveControlConstruction.ArchiveComment)
        {
            archiveBytes = AppendSignatureComment(archiveBytes, definition.CaseKey);
        }

        if (archiveBytes.Length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' Archive is {archiveBytes.Length} bytes, over the physical budget.");
        }

        var expectedCommentLength = definition.Construction is ArchiveControlConstruction.ArchiveComment
            ? ArchiveTestCatalog.SignatureCommentLength
            : 0;
        var allowLocalCentralNameDivergence =
            definition.Construction is ArchiveControlConstruction.LocalCodecRewrite;
        var layout = ArchiveFixtureLayout.Read(
            archiveBytes, expectedCommentLength, allowLocalCentralNameDivergence);
        // Host-dependent Unix metadata (ticket #842, issue #1178): the standard writer
        // records the build host in the central version-made-by host byte, so pin it to
        // the Unix host — or a recipe's declared host system — for every
        // entry. Only that host byte changes; no captured layout field moves.
        PatchHostSystem(archiveBytes, definition.Recipe.Entries, layout);
        if (definition.Construction is ArchiveControlConstruction.Cp437Name)
        {
            // The raw name bytes are CP437: record the legacy-decoded readable name while
            // the hex stays the physical bytes.
            layout = layout with
            {
                Entries = [.. layout.Entries.Select(e => e.Ordinal == 0 ? e with { Name = "café.txt" } : e)],
            };
        }
        if (definition.Construction is ArchiveControlConstruction.EncodingTrailByteName)
        {
            // The raw name bytes are the legacy codec's physical bytes: record the
            // codec-decoded readable name while the hex stays the physical bytes
            // (ticket #887).
            var decoded = EncodingTrailByteCases[definition.CaseKey].DecodedName;
            layout = layout with
            {
                Entries = [.. layout.Entries.Select(e => e.Ordinal == 0 ? e with { Name = decoded } : e)],
            };
        }
        return new ArchiveFixtureArtifact(
            ArchiveBytes: archiveBytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(archiveBytes)),
            Layout: layout,
            Entries: expectations,
            Mutations: []);
    }

    private static ArchiveFixtureArtifact? BuildSpecializedControl(
        ArchiveTestCaseDefinition definition, int seed, CancellationToken cancellationToken) =>
        definition.Construction switch
        {
            ArchiveControlConstruction.Zip64HandBuilt or ArchiveControlConstruction.Zip64HandBuiltWithRealEocdValues =>
                BuildHandBuiltZip64(definition, seed, cancellationToken,
                    useRealEocdValues: definition.Construction is ArchiveControlConstruction.Zip64HandBuiltWithRealEocdValues),
            ArchiveControlConstruction.OverlappingEntries => BuildHandBuiltOverlapping(definition, seed, cancellationToken),
            ArchiveControlConstruction.PinnedDeflate64LongMatch => BuildHandBuiltPinnedDeflate64(definition, cancellationToken),
            ArchiveControlConstruction.DeflateStoredBlock => BuildHandBuiltDeflateStoredBlock(definition, seed, cancellationToken),
            ArchiveControlConstruction.NestedCumulativeBudget => BuildHandBuiltNestedBudget(definition, cancellationToken),
            ArchiveControlConstruction.NestedFanoutDepthThree => BuildHandBuiltNestedFanout(definition, cancellationToken),
            ArchiveControlConstruction.ExtraFieldOverlappingBzip2 =>
                BuildHandBuiltExtraFieldOverlappingBzip2(definition, cancellationToken),
            ArchiveControlConstruction.QuotedOverlappingDeflate =>
                BuildHandBuiltQuotedOverlappingDeflate(definition, cancellationToken),
            ArchiveControlConstruction.Zip64QuotedOverlappingDeflate =>
                BuildHandBuiltZip64QuotedOverlapping(definition, cancellationToken),
            ArchiveControlConstruction.PinnedMaxEocdComment => BuildPinnedMaxEocdComment(definition),
            ArchiveControlConstruction.Zip64Descriptor => BuildHandBuiltZip64Descriptor(definition, seed, withSignature: true, cancellationToken),
            ArchiveControlConstruction.Zip64DescriptorNoSignature => BuildHandBuiltZip64Descriptor(definition, seed, withSignature: false, cancellationToken),
            _ => null,
        };

    /// <summary>
    /// Rewrites the central version-made-by host byte (upper byte at central + 4) to the
    /// Unix host for every entry, or to a recipe's declared host system when one aligns
    /// with the entry ordinal (pass an empty recipe list for Archives with no declared
    /// hosts). The standard writer records the build host there (<c>Unix</c> on
    /// Linux/macOS, <c>Windows</c> on Windows), so pinning it keeps the Archive bytes
    /// host-independent (issue #1178). The version low byte and every other field stay
    /// untouched, so the previously captured layout remains valid without a re-read.
    /// Patches the freshly built buffer in place — no other holder of these bytes exists.
    /// </summary>
    private static void PatchHostSystem(
        byte[] archiveBytes,
        IReadOnlyList<ArchiveTestRecipeEntry> recipeEntries,
        ArchiveFixtureLayout layout)
    {
        for (var ordinal = 0; ordinal < layout.Entries.Count; ordinal++)
        {
            var hostSystem = ordinal < recipeEntries.Count && recipeEntries[ordinal].HostSystem is { } declaredHost
                ? declaredHost
                : ArchiveTestCatalog.UnixHostSystem;

            var entry = layout.Entries[ordinal];
            var versionMadeBy = BinaryPrimitives.ReadUInt16LittleEndian(
                archiveBytes.AsSpan((int)entry.CentralDirectoryOffset + 4, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(
                archiveBytes.AsSpan((int)entry.CentralDirectoryOffset + 4, 2),
                (ushort)((hostSystem << 8) | (versionMadeBy & 0xFF)));
        }
    }

    /// <summary>
    /// Builds an Archive whose entry metadata is host-independent (issue #1178): the
    /// callback creates the entries, then every entry gets the Unix default external
    /// attributes (trailing-slash names are directories) and the Unix version-made-by
    /// host byte. Used for the inner Archives embedded as fixture payloads, whose bytes
    /// would otherwise vary by build host and make the enclosing case host-dependent too.
    /// </summary>
    internal static byte[] BuildHostIndependentArchive(Action<ZipArchive> writeEntries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            writeEntries(archive);
        }

        var archiveBytes = stream.ToArray();
        var layout = ArchiveFixtureLayout.Read(archiveBytes);
        for (var ordinal = 0; ordinal < layout.Entries.Count; ordinal++)
        {
            var entry = layout.Entries[ordinal];
            BinaryPrimitives.WriteUInt32LittleEndian(
                archiveBytes.AsSpan((int)entry.CentralDirectoryOffset + 38, 4),
                UnixDefaultExternalAttributes(entry.Name));
        }

        PatchHostSystem(archiveBytes, [], layout);
        return archiveBytes;
    }

    /// <summary>
    /// Baseline construction for the valid-extra-field control: inserts an 8-byte
    /// local-header extra subfield (subfield ID 0x9999, 4 data bytes) after entry 0's
    /// local name. The linked mechanical changes of the baseline — recorded here,
    /// separately from any intentional mutation — are entry 0's local extra-length
    /// (0 → 8), every later entry's central relative-local-header offset (+8), and the
    /// EOCD central-directory offset (+8; the central directory's own size is unchanged
    /// because the extra field lives in the local header). The central directory keeps its
    /// own empty extra area: local and central extra fields may legitimately differ.
    /// The result is re-read by <see cref="ArchiveFixtureLayout.Read"/> and by tests
    /// through the reference reader with matching content hashes.
    /// </summary>
    private static byte[] EnrichLocalExtraField(byte[] archiveBytes, string caseKey)
    {
        const int ExtraLength = 8;
        ReadOnlySpan<byte> extra = [0x99, 0x99, 0x04, 0x00, 0xaa, 0xbb, 0xcc, 0xdd];

        var baseLayout = ArchiveFixtureLayout.Read(archiveBytes);
        if (baseLayout.Entries.Count == 0 || baseLayout.Entries[0].LocalExtraLength != 0 || baseLayout.Entries[0].CentralExtraLength != 0)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the extra-field baseline expects at least one entry and no pre-existing extra fields.");
        }

        var first = baseLayout.Entries[0];
        var insertAt = checked(first.LocalHeaderOffset + 30 + first.LocalNameLength);

        var enriched = new byte[checked(archiveBytes.Length + ExtraLength)];
        archiveBytes.AsSpan()[..(int)insertAt].CopyTo(enriched);
        extra.CopyTo(enriched.AsSpan((int)insertAt));
        archiveBytes.AsSpan((int)insertAt).CopyTo(enriched.AsSpan((int)insertAt + ExtraLength));

        // Linked change 1: entry 0's local extra-length, 0 → 8.
        BinaryPrimitives.WriteUInt16LittleEndian(enriched.AsSpan((int)first.LocalHeaderOffset + 28, 2), ExtraLength);

        // Linked change 2: later entries' central relative-local-header offsets, +8. The
        // central headers themselves have shifted +8 in the enriched bytes.
        foreach (var entry in baseLayout.Entries)
        {
            if (entry.Ordinal == 0)
            {
                continue;
            }

            var centralRelativeOffset = (int)entry.CentralDirectoryOffset + ExtraLength + 42;
            var relative = BinaryPrimitives.ReadUInt32LittleEndian(enriched.AsSpan(centralRelativeOffset, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(enriched.AsSpan(centralRelativeOffset, 4), relative + ExtraLength);
        }

        // Linked change 3: the EOCD central-directory offset shifts +8 (the central
        // directory bytes themselves are unchanged, so its size does not grow). The EOCD
        // record itself has shifted by the inserted length in the enriched bytes.
        var eocdOffset = (int)baseLayout.EocdOffset + ExtraLength;
        var centralDirectoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(enriched.AsSpan(eocdOffset + 16, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(enriched.AsSpan(eocdOffset + 16, 4), centralDirectoryOffset + ExtraLength);

        return enriched;
    }

    /// <summary>
    /// Baseline construction for the unicode-path-extra-mismatch case (ticket #871)
    /// and the clean Unicode Path control (ticket #934): inserts an Info-ZIP
    /// Unicode Path subfield (0x7075, version 1, CRC-32 of the standard name,
    /// given UTF-8 Unicode name) into entry 0's local header and central
    /// header. The local insert shifts every later physical offset by the
    /// subfield length (re-linked like <see cref="EnrichLocalExtraField"/>); the
    /// central insert grows the central directory by the same length. Entry 0's own
    /// relative-local-header offset is unchanged; the EOCD central-directory offset
    /// shifts by one subfield length and its size grows by one subfield length.
    /// </summary>
    private static byte[] EnrichUnicodePath(byte[] archiveBytes, string caseKey, byte[] unicodeName)
    {
        var subfield = new byte[checked(4 + 1 + 4 + unicodeName.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(subfield, 0x7075);
        BinaryPrimitives.WriteUInt16LittleEndian(subfield.AsSpan(2), checked((ushort)(1 + 4 + unicodeName.Length)));
        subfield[4] = 1;
        var baseLayout = ArchiveFixtureLayout.Read(archiveBytes);
        if (baseLayout.Entries.Count == 0 || baseLayout.Entries[0].LocalExtraLength != 0 || baseLayout.Entries[0].CentralExtraLength != 0)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the Unicode Path baseline expects at least one entry and no pre-existing extra fields.");
        }

        var first = baseLayout.Entries[0];
        if (first.Name != "safe.txt")
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the Unicode Path baseline expects the standard name 'safe.txt'; found '{first.Name}'.");
        }

        BinaryPrimitives.WriteUInt32LittleEndian(subfield.AsSpan(5), Crc32(Convert.FromHexString(first.NameHex)));
        unicodeName.CopyTo(subfield.AsSpan(9));

        var localInsertAt = checked(first.LocalHeaderOffset + 30 + first.LocalNameLength);
        var localEnriched = new byte[checked(archiveBytes.Length + subfield.Length)];
        archiveBytes.AsSpan()[..(int)localInsertAt].CopyTo(localEnriched);
        subfield.CopyTo(localEnriched.AsSpan((int)localInsertAt));
        archiveBytes.AsSpan((int)localInsertAt).CopyTo(localEnriched.AsSpan((int)localInsertAt + subfield.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(localEnriched.AsSpan((int)first.LocalHeaderOffset + 28, 2), checked((ushort)subfield.Length));
        foreach (var entry in baseLayout.Entries)
        {
            if (entry.Ordinal == 0)
            {
                continue;
            }

            var centralRelativeOffset = (int)entry.CentralDirectoryOffset + subfield.Length + 42;
            var relative = BinaryPrimitives.ReadUInt32LittleEndian(localEnriched.AsSpan(centralRelativeOffset, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(localEnriched.AsSpan(centralRelativeOffset, 4), checked(relative + (uint)subfield.Length));
        }

        var localEocdOffset = (int)baseLayout.EocdOffset + subfield.Length;
        var localCentralOffset = BinaryPrimitives.ReadUInt32LittleEndian(localEnriched.AsSpan(localEocdOffset + 16, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(localEnriched.AsSpan(localEocdOffset + 16, 4), checked(localCentralOffset + (uint)subfield.Length));

        var relaidCentralOffset = checked(baseLayout.Entries[0].CentralDirectoryOffset + subfield.Length);
        var relaidEocdOffset = checked(baseLayout.EocdOffset + subfield.Length);
        var centralInsertAt = checked(relaidCentralOffset + 46 + first.LocalNameLength);
        var enriched = new byte[checked(localEnriched.Length + subfield.Length)];
        localEnriched.AsSpan()[..(int)centralInsertAt].CopyTo(enriched);
        subfield.CopyTo(enriched.AsSpan((int)centralInsertAt));
        localEnriched.AsSpan((int)centralInsertAt).CopyTo(enriched.AsSpan((int)centralInsertAt + subfield.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(enriched.AsSpan((int)relaidCentralOffset + 30, 2), checked((ushort)subfield.Length));

        // The central insert lands inside the central directory, after its start: the
        // EOCD shifts by one more subfield length and the central size grows, while
        // the central-directory offset field (already rebased by the local insert)
        // stays put.
        var eocdOffset = (int)relaidEocdOffset + subfield.Length;
        var centralSize = BinaryPrimitives.ReadUInt32LittleEndian(enriched.AsSpan(eocdOffset + 12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(enriched.AsSpan(eocdOffset + 12, 4), checked(centralSize + (uint)subfield.Length));

        return enriched;
    }

    /// <summary>
    /// Baseline construction for the prefix-rebased case (ticket #873): prepends the
    /// 64-byte stub before the control's bytes and rebases every central
    /// relative-local-header offset and the EOCD central-directory offset past it.
    /// Counts and sizes are unchanged; the result stays a readable Archive for
    /// prefix-tolerant readers.
    /// </summary>
    private static byte[] PrependPrefix(byte[] archiveBytes, string caseKey)
    {
        var prefix = ArchivePrefixStub;
        var baseLayout = ArchiveFixtureLayout.Read(archiveBytes);

        // Pinned to a plain (non-Zip64, comment-free) control: Zip64 sentinels
        // would need the Zip64 EOCD locator and extended fields rebased too.
        if (baseLayout.CentralDirectoryOffset == ArchiveFixtureLayout.Zip64SizeSentinel
            || baseLayout.Entries.Any(e => e.LocalHeaderOffset == ArchiveFixtureLayout.Zip64SizeSentinel))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the prefix baseline cannot rebase Zip64 sentinel offsets.");
        }

        var prefixed = new byte[checked(archiveBytes.Length + prefix.Length)];
        prefix.CopyTo(prefixed, 0);
        archiveBytes.CopyTo(prefixed, prefix.Length);

        foreach (var entry in baseLayout.Entries)
        {
            var centralRelativeOffset = checked((int)entry.CentralDirectoryOffset + prefix.Length + 42);
            var relative = BinaryPrimitives.ReadUInt32LittleEndian(prefixed.AsSpan(centralRelativeOffset, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(prefixed.AsSpan(centralRelativeOffset, 4), checked(relative + (uint)prefix.Length));
        }

        var eocdOffset = checked((int)baseLayout.EocdOffset + prefix.Length);
        var centralDirectoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(prefixed.AsSpan(eocdOffset + 16, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(prefixed.AsSpan(eocdOffset + 16, 4), checked(centralDirectoryOffset + (uint)prefix.Length));

        return prefixed;
    }

    /// <summary>
    /// Baseline construction for hostile-name cases (tickets #876 and #1290):
    /// rewrites each standard header name in place, identically in the local and
    /// central header, via the .NET writer's placeholder name. Same-length only: no
    /// structure moves, so the captured layout stays valid and the sidecar records the
    /// exact hostile raw bytes. The writer itself would reject some of these names,
    /// which is why the raw-name path exists.
    /// </summary>
    private static byte[] PatchHostileName(byte[] archiveBytes, string caseKey, Action<byte[]> patch)
    {
        var layout = ArchiveFixtureLayout.Read(archiveBytes);
        if (layout.Entries.Count == 0)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the hostile-name baseline expects at least one entry.");
        }

        foreach (var entry in layout.Entries)
        {
            if (entry.LocalNameLength != entry.CentralNameLength)
            {
                throw new InvalidOperationException(
                    $"Archive Test case '{caseKey}': the hostile-name baseline expects agreeing local and central name lengths.");
            }

            var name = archiveBytes.AsSpan((int)entry.LocalHeaderOffset + 30, entry.LocalNameLength).ToArray();
            patch(name);
            name.CopyTo(archiveBytes.AsSpan((int)entry.LocalHeaderOffset + 30));
            name.CopyTo(archiveBytes.AsSpan((int)entry.CentralDirectoryOffset + 46));
        }

        return archiveBytes;
    }

    /// <summary>
    /// Baseline construction for the valid-descriptor-no-signature control: removes the
    /// 4-byte optional signature (PK\x07\x08) from the single entry's data descriptor.
    /// The linked mechanical change is the EOCD central-directory offset (-4); the
    /// 32-bit descriptor itself (CRC-32, compressed size, uncompressed size) follows
    /// immediately at the descriptor offset. Both forms are valid (APPNOTE §4.3.9).
    /// </summary>
    private static byte[] StripDescriptorSignature(byte[] archiveBytes, string caseKey)
    {
        var layout = ArchiveFixtureLayout.Read(archiveBytes);
        if (layout.Entries.Count != 1 || !layout.Entries[0].HasDataDescriptor)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the strip-signature baseline expects exactly one entry written with a data descriptor.");
        }

        var descriptorOffset = (int)layout.Entries[0].DataDescriptorOffset;
        if (BinaryPrimitives.ReadUInt32LittleEndian(archiveBytes.AsSpan(descriptorOffset, 4)) != 0x08074b50)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': expected the data descriptor signature 0x08074b50 at offset {descriptorOffset}.");
        }

        var stripped = new byte[archiveBytes.Length - 4];
        archiveBytes.AsSpan()[..descriptorOffset].CopyTo(stripped);
        archiveBytes.AsSpan(descriptorOffset + 4).CopyTo(stripped.AsSpan(descriptorOffset));

        // Linked change: the EOCD (and with it the central directory start) shifts -4;
        // the EOCD's central-directory offset field must reflect the shift.
        var eocdOffset = stripped.Length - 22;
        var centralDirectoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(stripped.AsSpan(eocdOffset + 16, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(stripped.AsSpan(eocdOffset + 16, 4), centralDirectoryOffset - 4);

        return stripped;
    }

    /// <summary>
    /// Baseline construction for the valid-cp437-name control: swaps one ASCII name byte
    /// ('x' at index 3 of the placeholder name) for the legacy CP437 byte 0x82 ("é") in
    /// both the local and the central header. The byte length is unchanged, so no other
    /// structure moves; bit 11 stays clear (the known-raw-bytes approach, never an OS
    /// default code page).
    /// </summary>
    private static byte[] SwapCp437NameByte(byte[] archiveBytes, string caseKey)
    {
        const byte Cp437EAcute = 0x82;
        const int SwapIndex = 3;
        var layout = ArchiveFixtureLayout.Read(archiveBytes);
        if (layout.Entries.Count == 0)
        {
            throw new InvalidOperationException($"Archive Test case '{caseKey}': the CP437 baseline expects at least one entry.");
        }

        var first = layout.Entries[0];
        if (first.LocalNameLength != 8 || first.NameHex != Convert.ToHexStringLower("cafx.txt"u8))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the CP437 baseline expects the 8-byte placeholder name 'cafx.txt'; found '{first.Name}'.");
        }

        archiveBytes[(int)first.LocalHeaderOffset + 30 + SwapIndex] = Cp437EAcute;
        archiveBytes[(int)first.CentralDirectoryOffset + 46 + SwapIndex] = Cp437EAcute;
        return archiveBytes;
    }

    /// <summary>The legacy-codec trail-byte cases (ticket #887): the lead byte and
    /// codec-decoded readable name per Case Key. Each character encodes to exactly
    /// two bytes whose trail byte is 0x5C — CP932 表 (0x95 0x5C), Big5 許 (0xB3 0x5C),
    /// GBK 乗 (0x81 0x5C) — so the six-byte placeholder "ab.txt" becomes the
    /// six-byte raw name "\xNN\x5C.txt" with no offsets shifted.</summary>
    internal static readonly IReadOnlyDictionary<string, (byte LeadByte, string DecodedName)> EncodingTrailByteCases =
        new Dictionary<string, (byte, string)>
        {
            ["encoding-cp932-trail-backslash"] = (0x95, "表.txt"),
            ["encoding-big5-trail-backslash"] = (0xB3, "許.txt"),
            ["encoding-gbk-trail-backslash"] = (0x81, "乗.txt"),
        };

    /// <summary>
    /// Baseline construction for the encoding-cp932/big5/gbk-trail-backslash controls
    /// (ticket #887): swaps the leading two ASCII name bytes for the case's legacy-codec
    /// character (lead byte plus the 0x5C trail byte) in both the local and the central
    /// header. The byte length is unchanged, so no other structure moves; bit 11 stays
    /// clear (the known-raw-bytes approach, never an OS default code page).
    /// </summary>
    private static byte[] SwapEncodingNameTrailByte(byte[] archiveBytes, string caseKey)
    {
        if (!EncodingTrailByteCases.TryGetValue(caseKey, out var spec))
        {
            throw new InvalidOperationException($"Archive Test case '{caseKey}': no legacy-codec name is defined for the EncodingTrailByteName construction.");
        }

        var layout = ArchiveFixtureLayout.Read(archiveBytes);
        if (layout.Entries.Count == 0)
        {
            throw new InvalidOperationException($"Archive Test case '{caseKey}': the encoding baseline expects at least one entry.");
        }

        var first = layout.Entries[0];
        if (first.LocalNameLength != 6 || first.NameHex != Convert.ToHexStringLower("ab.txt"u8))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the encoding baseline expects the 6-byte placeholder name 'ab.txt'; found '{first.Name}'.");
        }

        archiveBytes[(int)first.LocalHeaderOffset + 30] = spec.LeadByte;
        archiveBytes[(int)first.LocalHeaderOffset + 31] = 0x5C;
        archiveBytes[(int)first.CentralDirectoryOffset + 46] = spec.LeadByte;
        archiveBytes[(int)first.CentralDirectoryOffset + 47] = 0x5C;
        return archiveBytes;
    }

    /// <summary>
    /// Rewrites the local name of the #1283 control to CP932 bytes and clears its
    /// UTF-8 flag, leaving the equal-length UTF-8 central name and its bit 11 untouched.
    /// </summary>
    private static byte[] RewriteLocalNameToCp932(byte[] archiveBytes, string caseKey)
    {
        const string LogicalName = "§.txt";
        const ushort Utf8NameFlag = 0x0800;

        var layout = ArchiveFixtureLayout.Read(archiveBytes);
        if (layout.Entries.Count != 1)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the local codec rewrite expects exactly one entry.");
        }

        var entry = layout.Entries[0];
        var localName = CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes(LogicalName);
        var centralName = Encoding.UTF8.GetBytes(LogicalName);
        var localFlagsOffset = (int)entry.LocalHeaderOffset + 6;
        var centralFlagsOffset = (int)entry.CentralDirectoryOffset + 8;
        var localFlags = BinaryPrimitives.ReadUInt16LittleEndian(
            archiveBytes.AsSpan(localFlagsOffset, 2));
        var centralFlags = BinaryPrimitives.ReadUInt16LittleEndian(
            archiveBytes.AsSpan(centralFlagsOffset, 2));
        if (entry.Name != LogicalName
            || entry.LocalNameLength != localName.Length
            || entry.CentralNameLength != centralName.Length
            || (localFlags & Utf8NameFlag) == 0
            || (centralFlags & Utf8NameFlag) == 0
            || !archiveBytes.AsSpan((int)entry.CentralDirectoryOffset + 46, entry.CentralNameLength)
                .SequenceEqual(centralName))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{caseKey}': the local codec rewrite expects the equal-length UTF-8 name '{LogicalName}'.");
        }

        localName.CopyTo(archiveBytes.AsSpan((int)entry.LocalHeaderOffset + 30, entry.LocalNameLength));
        BinaryPrimitives.WriteUInt16LittleEndian(
            archiveBytes.AsSpan(localFlagsOffset, 2),
            (ushort)(localFlags & ~Utf8NameFlag));
        return archiveBytes;
    }

    private static ArchiveFixtureArtifact BuildPinnedMaxEocdComment(ArchiveTestCaseDefinition definition)
    {
        // CPython 3.14.10 output through the EOCD, followed by 65,535 ASCII X bytes.
        // The regeneration recipe and complete Archive hash are in docs/archive-test-suites.md.
        if (definition.Recipe.Entries.Count != 1 || definition.Recipe.Entries[0].IsDirectory)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the pinned max-EOCD baseline expects one file entry.");
        }

        var entry = definition.Recipe.Entries[0];
        if (ArchiveTestCodec.WireCode(entry.PayloadCodec) != ArchiveTestCodec.Stored
            || entry.PayloadPrefix is not { Length: 100 } content
            || entry.Length != content.Length)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': pinned max-EOCD recipe must match the 100-byte stored entry.");
        }

        var prefix = Convert.FromBase64String(
            "UEsDBBQAAAAAAAAAIQDMK8MoZAAAAGQAAAAFAAAAZC50eHSLgQOCTxUyU3C8Xz/2TqiZ" +
            "St5pW5ul2Brjpt1N9S7rnA+wmwHTEqTsTt4vIUzVW6KHvaIVdoYqXkEahXC9ujJIRq6z" +
            "+A8IxX/ZihaRXZ1D6gRTdbZKwYh3/nmiGr5rmGJyW1TKUEsBAhQDFAAAAAAAAAAhAMwr" +
            "wyhkAAAAZAAAAAUAAAAAAAAAAAAAAIABAAAAAGQudHh0UEsFBgAAAAABAAEAMwAAAIcAAAD//w==");
        var bytes = new byte[prefix.Length + ushort.MaxValue];
        prefix.CopyTo(bytes, 0);
        bytes.AsSpan(prefix.Length).Fill((byte)'X');

        var archiveSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var contentSha = Convert.ToHexStringLower(SHA256.HashData(content));
        if (!archiveSha.Equals("375c216e6e14e50b5905b87b905e1c9a470f77dadcdf4b44281ef8bf650a0969", StringComparison.Ordinal)
            || !contentSha.Equals("b4b497d4a5a17c953cdf31226c8d28e330ad08b4250140dadd16088b7ed4d00f", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': pinned max-EOCD bytes or recipe payload no longer match provenance.");
        }

        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: archiveSha,
            Layout: ArchiveFixtureLayout.Read(bytes, ushort.MaxValue),
            Entries:
            [
                new ArchiveFixtureEntryExpectation(
                    Ordinal: 0, Name: entry.Name, IsDirectory: false, Method: ArchiveTestCodec.Stored,
                    Content: content, ContentSha256: contentSha,
                    PayloadCodec: entry.PayloadCodec),
            ],
            Mutations: []);
    }

    /// <summary>
    /// Baseline construction for the valid-signatures-in-comment control: appends the
    /// signature-like comment after the EOCD and sets the EOCD comment-length field.
    /// The comment bytes are pure data; the declared length (never a signature search)
    /// is what locates the EOCD afterwards.
    /// </summary>
    private static byte[] AppendSignatureComment(byte[] archiveBytes, string caseKey)
    {
        var comment = ArchiveTestCatalog.SignatureComment;
        if (comment.Length != ArchiveTestCatalog.SignatureCommentLength)
        {
            throw new InvalidOperationException($"Archive Test case '{caseKey}': the comment bytes and declared length disagree.");
        }

        var eocdOffset = archiveBytes.Length - 22;
        var commented = new byte[checked(archiveBytes.Length + comment.Length)];
        archiveBytes.AsSpan().CopyTo(commented);
        comment.CopyTo(commented.AsSpan(archiveBytes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(commented.AsSpan(eocdOffset + 20, 2), (ushort)comment.Length);

        return commented;
    }

    /// <summary>
    /// Baseline construction for the valid-zip64-small control: serializes the tiny
    /// genuine Zip64 records directly, because the standard writer never selects Zip64
    /// for small Archives. One stored entry with 32-bit sentinels everywhere required:
    /// local header sizes 0xFFFFFFFF with a local Zip64 extra field (uncompressed then
    /// compressed size, in specification order), a central header with size and offset
    /// sentinels resolved by its Zip64 extra field (uncompressed, compressed, local
    /// header offset), and a coherent Zip64 EOCD (56 bytes) plus locator (20 bytes)
    /// before the EOCD. The default construction uses sentinels for the regular EOCD
    /// counts and span; the #1286 variant writes their real small values while keeping
    /// both Zip64 records. Required version fields are 45 throughout. The physical
    /// content stays tiny (ticket #841 step 6).
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltZip64(
        ArchiveTestCaseDefinition definition,
        int seed,
        CancellationToken cancellationToken,
        bool useRealEocdValues)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition.Recipe.Entries.Count != 1 || definition.Recipe.Entries[0].IsDirectory || definition.Recipe.Entries[0].PayloadCodec != "stored")
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the Zip64 baseline expects exactly one stored file entry.");
        }

        var recipeEntry = definition.Recipe.Entries[0];
        var content = GeneratePayload(definition.CaseKey, seed, recipeEntry);
        var name = Encoding.UTF8.GetBytes(recipeEntry.Name);
        var crc = Crc32(content);

        // Local header + Zip64 local extra (uncompressed then compressed size).
        var localExtra = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(localExtra, 0x0001);                 // Zip64 extra field id
        BinaryPrimitives.WriteUInt16LittleEndian(localExtra.AsSpan(2), 16);           // subfield data size
        BinaryPrimitives.WriteUInt64LittleEndian(localExtra.AsSpan(4), (ulong)content.Length);     // uncompressed size
        BinaryPrimitives.WriteUInt64LittleEndian(localExtra.AsSpan(12), (ulong)content.Length);    // compressed size (stored)

        // Central header Zip64 extra (uncompressed, compressed, local header offset).
        var centralExtra = new byte[28];
        BinaryPrimitives.WriteUInt16LittleEndian(centralExtra, 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(centralExtra.AsSpan(2), 24);
        BinaryPrimitives.WriteUInt64LittleEndian(centralExtra.AsSpan(4), (ulong)content.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(centralExtra.AsSpan(12), (ulong)content.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(centralExtra.AsSpan(20), 0);         // local header offset

        var localHeaderLength = 30 + name.Length + localExtra.Length;
        var centralDirectoryOffset = localHeaderLength + content.Length;
        var centralHeaderLength = 46 + name.Length + centralExtra.Length;
        var zip64EocdOffset = centralDirectoryOffset + centralHeaderLength;

        var bytes = new byte[checked(zip64EocdOffset + 56 + 20 + 22)];
        Span<byte> b = bytes;

        // Local header.
        BinaryPrimitives.WriteUInt32LittleEndian(b, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(4), 45);                     // version needed: Zip64
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(6), 0);                      // flags
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(8), 0);                      // method: stored
        WriteDosTimestamp(b.Slice(10));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(14), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(18), 0xFFFFFFFF);            // compressed size sentinel
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(22), 0xFFFFFFFF);            // uncompressed size sentinel
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(26), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(28), (ushort)localExtra.Length);
        name.CopyTo(b.Slice(30));
        localExtra.CopyTo(b.Slice(30 + name.Length));
        content.CopyTo(b.Slice(localHeaderLength));

        // Central header.
        var c = centralDirectoryOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c), 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 4), 45);                 // version made by
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 6), 45);                 // version needed
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 8), 0);                  // flags
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 10), 0);                 // method
        WriteDosTimestamp(b.Slice(c + 12));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 16), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 20), 0xFFFFFFFF);        // compressed size sentinel
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 24), 0xFFFFFFFF);        // uncompressed size sentinel
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 28), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 30), (ushort)centralExtra.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 32), 0);                 // entry comment length
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 34), 0);                 // disk number
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 36), 0);                 // internal attributes
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 38), 0);                 // external attributes
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 42), 0xFFFFFFFF);        // local header offset sentinel
        name.CopyTo(b.Slice(c + 46));
        centralExtra.CopyTo(b.Slice(c + 46 + name.Length));

        // Zip64 EOCD (56 bytes).
        var z = zip64EocdOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(z), 0x06064b50);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 4), 44);                 // size of remaining record
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(z + 12), 45);                // version made by
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(z + 14), 45);                // version needed
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(z + 16), 0);                 // disk number
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(z + 20), 0);                 // disk with central directory
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 24), 1);                 // entries on this disk
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 32), 1);                 // total entries
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 40), (ulong)centralHeaderLength);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 48), (ulong)centralDirectoryOffset);
        // z + 56: extensible data (empty).

        // Zip64 EOCD locator (20 bytes), immediately before the EOCD.
        var l = zip64EocdOffset + 56;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(l), 0x07064b50);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(l + 4), 0);                  // disk with Zip64 EOCD
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(l + 8), (ulong)zip64EocdOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(l + 16), 1);                 // total disks

        // EOCD with sentinels: counts and span resolved through the Zip64 EOCD.
        var e = zip64EocdOffset + 56 + 20;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(e), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 6), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 8), 0xFFFF);             // entry count sentinel
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 10), 0xFFFF);            // total count sentinel
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(e + 12), 0xFFFFFFFF);        // central size sentinel
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(e + 16), 0xFFFFFFFF);        // central offset sentinel
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 20), 0);                 // comment length

        var layout = ArchiveFixtureLayout.Read(bytes);
        if (useRealEocdValues)
        {
            // Keep the Zip64 records, but put their real small values in the regular
            // EOCD too so readers may legitimately select either end record (#1286).
            var eocdOffset = checked((int)layout.EocdOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(eocdOffset + 8, 2), checked((ushort)layout.EntryCount));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(eocdOffset + 10, 2), checked((ushort)layout.EntryCount));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(eocdOffset + 12, 4), checked((uint)layout.CentralDirectorySize));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(eocdOffset + 16, 4), checked((uint)layout.CentralDirectoryOffset));
        }

        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries:
            [
                new ArchiveFixtureEntryExpectation(
                    Ordinal: 0,
                    Name: recipeEntry.Name,
                    IsDirectory: false,
                    Method: ArchiveTestCodec.Stored,
                    Content: content,
                    ContentSha256: Convert.ToHexStringLower(SHA256.HashData(content)),
                    PayloadCodec: recipeEntry.PayloadCodec),
            ],
            Mutations: []);
    }

    /// <summary>
    /// Baseline construction for the zip-bomb-overlapping-deflate case (ticket #872):
    /// one real DEFLATE stream under a single local header at offset 0, with
    /// one identical central header per recipe entry all pointing at that local
    /// header. The shared physical range is the whole point (Fifield's overlapping
    /// construction): a tiny physical Archive declares N times the payload's
    /// expansion, honestly and within the 32 MiB expanded budget. All recipe entries
    /// must share one deflate file entry; the content varies with the seed like
    /// every other payload. The compressed bytes come from DeflateStream Optimal
    /// and are deterministic per seed on one runtime but not frozen across
    /// runtimes (same caveat as valid-deflate; only stored/header-only Fixture IDs
    /// are byte goldens per #846).
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltOverlapping(
        ArchiveTestCaseDefinition definition, int seed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = definition.Recipe.Entries.Count;
        if (count < 2 || count > ArchiveTestCaseSemantics.MaxEntries)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the overlapping baseline expects 2 to {ArchiveTestCaseSemantics.MaxEntries} entries; found {count}.");
        }

        var recipeEntry = definition.Recipe.Entries[0];
        if (recipeEntry.IsDirectory || recipeEntry.PayloadCodec != "deflate"
            || definition.Recipe.Entries.Any(e => e.Name != recipeEntry.Name || e.Length != recipeEntry.Length || e.PayloadCodec != recipeEntry.PayloadCodec || e.IsDirectory))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the overlapping baseline expects every entry to be the same deflate file.");
        }

        var content = GeneratePayload(definition.CaseKey, seed, recipeEntry);
        byte[] compressed;
        using (var squeezed = new MemoryStream())
        {
            using (var deflate = new DeflateStream(squeezed, CompressionLevel.Optimal, leaveOpen: true))
            {
                deflate.Write(content);
            }

            compressed = squeezed.ToArray();
        }

        var name = Encoding.UTF8.GetBytes(recipeEntry.Name);
        var crc = Crc32(content);
        var localHeaderLength = checked(30 + name.Length);
        var centralDirectoryOffset = checked(localHeaderLength + compressed.Length);
        var centralHeaderLength = checked(46 + name.Length);
        var eocdOffset = checked(centralDirectoryOffset + centralHeaderLength * count);

        var bytes = new byte[checked(eocdOffset + 22)];
        Span<byte> b = bytes;

        BinaryPrimitives.WriteUInt32LittleEndian(b, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(4), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(6), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(8), 8);
        WriteDosTimestamp(b.Slice(10));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(14), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(18), (uint)compressed.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(22), (uint)content.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(26), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(28), 0);
        name.CopyTo(b.Slice(30));
        compressed.CopyTo(b.Slice(localHeaderLength));

        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            var c = checked(centralDirectoryOffset + centralHeaderLength * ordinal);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c), 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 6), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 8), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 10), 8);
            WriteDosTimestamp(b.Slice(c + 12));
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 16), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 20), (uint)compressed.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 24), (uint)content.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 28), (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 30), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 32), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 34), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 36), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 38), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 42), 0);
            name.CopyTo(b.Slice(c + 46));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(eocdOffset), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(eocdOffset + 4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(eocdOffset + 6), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(eocdOffset + 8), (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(eocdOffset + 10), (ushort)count);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(eocdOffset + 12), (uint)(centralHeaderLength * count));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(eocdOffset + 16), (uint)centralDirectoryOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(eocdOffset + 20), 0);

        if (bytes.Length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' Archive is {bytes.Length} bytes, over the physical budget.");
        }

        var layout = ArchiveFixtureLayout.Read(bytes);
        var contentSha = Convert.ToHexStringLower(SHA256.HashData(content));
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries: [.. definition.Recipe.Entries.Select((entry, ordinal) => new ArchiveFixtureEntryExpectation(
                Ordinal: ordinal,
                Name: entry.Name,
                IsDirectory: false,
                Method: ArchiveTestCodec.Deflate,
                Content: content,
                ContentSha256: contentSha,
                PayloadCodec: entry.PayloadCodec))],
            Mutations: []);
    }

    internal const ushort QuotedExtraFieldHeaderId = 0xFFFF;
    private const int ExtraFieldOverlapPhysicalBudget = 64 * 1024;

    /// <summary>
    /// Fifield extra-field-quoted overlapping BZip2 (ticket #1607): each LFH
    /// except the last wraps subsequent LFHs in an unallocated extra-field
    /// record so every DataOffset lands on one method-12 stream.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltExtraFieldOverlappingBzip2(
        ArchiveTestCaseDefinition definition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = definition.Recipe.Entries.Count;
        if (count < 2
            || definition.Recipe.Entries.Any(entry =>
                entry.IsDirectory || entry.PayloadCodec != "bzip2"
                || entry.Length != definition.Recipe.Entries[0].Length)
            || definition.Recipe.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != count)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': extra-field BZip2 overlap expects at least two distinct bzip2 files of one shared expanded size.");
        }

        var leafExpanded = definition.Recipe.Entries[0].Length;
        var declared = checked((long)count * leafExpanded);
        if (declared > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' declared expansion of {declared} bytes exceeds the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget.");
        }

        var content = new byte[leafExpanded];
        Array.Fill(content, (byte)0x41);
        var compressed = BZip2(content);
        var names = definition.Recipe.Entries.Select(entry => Encoding.UTF8.GetBytes(entry.Name)).ToArray();
        var extraLens = new int[count];
        var lfhLens = new int[count];
        extraLens[count - 1] = 0;
        lfhLens[count - 1] = checked(30 + names[count - 1].Length);
        for (var index = count - 2; index >= 0; index--)
        {
            extraLens[index] = checked(4 + lfhLens[index + 1]);
            if (extraLens[index] > ushort.MaxValue)
            {
                throw new InvalidDataException(
                    $"Archive Test case '{definition.CaseKey}' extra-field length {extraLens[index]} exceeds 65535.");
            }

            lfhLens[index] = checked(30 + names[index].Length + extraLens[index]);
        }

        var offsets = new int[count];
        for (var index = 1; index < count; index++)
        {
            offsets[index] = checked(offsets[index - 1] + 30 + names[index - 1].Length + 4);
        }

        var payloadOffset = checked(offsets[count - 1] + lfhLens[count - 1]);
        var centralSize = 0;
        foreach (var name in names)
        {
            centralSize = checked(centralSize + 46 + name.Length);
        }

        var centralOffset = checked(payloadOffset + compressed.Length);
        var eocdOffset = checked(centralOffset + centralSize);
        var bytes = new byte[checked(eocdOffset + 22)];
        var crc = Crc32(content);
        for (var index = 0; index < count; index++)
        {
            WriteQuotedLocalHeader(
                bytes.AsSpan(offsets[index]), ArchiveTestCodec.Bzip2, crc, (uint)compressed.Length,
                (uint)content.Length, names[index], (ushort)extraLens[index]);
            if (extraLens[index] > 0)
            {
                var extra = bytes.AsSpan(offsets[index] + 30 + names[index].Length);
                BinaryPrimitives.WriteUInt16LittleEndian(extra, QuotedExtraFieldHeaderId);
                BinaryPrimitives.WriteUInt16LittleEndian(extra.Slice(2), (ushort)(extraLens[index] - 4));
            }
        }

        compressed.CopyTo(bytes.AsSpan(payloadOffset));
        var centralCursor = centralOffset;
        for (var index = 0; index < count; index++)
        {
            WriteQuotedCentralHeader(
                bytes.AsSpan(centralCursor), ArchiveTestCodec.Bzip2, crc, (uint)compressed.Length,
                (uint)content.Length, names[index], (uint)offsets[index]);
            centralCursor = checked(centralCursor + 46 + names[index].Length);
        }

        WriteQuotedEocd(bytes, eocdOffset, count, centralSize, centralOffset);
        EnsureQuotedPhysicalBudget(
            definition.CaseKey, bytes.Length, ExtraFieldOverlapPhysicalBudget, "extra-field-overlap");

        var layout = ArchiveFixtureLayout.Read(bytes);
        var contentSha = Convert.ToHexStringLower(SHA256.HashData(content));
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries: [.. definition.Recipe.Entries.Select((entry, ordinal) => new ArchiveFixtureEntryExpectation(
                Ordinal: ordinal,
                Name: entry.Name,
                IsDirectory: false,
                Method: ArchiveTestCodec.Bzip2,
                Content: content,
                ContentSha256: contentSha,
                PayloadCodec: "bzip2"))],
            Mutations: []);
    }

    private static void WriteQuotedLocalHeader(
        Span<byte> span, ushort method, uint crc, uint compressedSize, uint uncompressedSize,
        byte[] name, ushort extraLen)
    {
        var version = ArchiveTestCodec.VersionNeeded(method);
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4), version);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(8), method);
        WriteDosTimestamp(span.Slice(10));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(14), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(18), compressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(22), uncompressedSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(26), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28), extraLen);
        name.CopyTo(span.Slice(30));
    }

    private static void WriteQuotedCentralHeader(
        Span<byte> span, ushort method, uint crc, uint compressedSize, uint uncompressedSize,
        byte[] name, uint localOffset)
    {
        var version = ArchiveTestCodec.VersionNeeded(method);
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4), version);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6), version);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(10), method);
        WriteDosTimestamp(span.Slice(12));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20), compressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24), uncompressedSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28), (ushort)name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(42), localOffset);
        name.CopyTo(span.Slice(46));
    }

    private static void WriteQuotedEocd(byte[] bytes, int eocdOffset, int count, int centralSize, int centralOffset)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(eocdOffset), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(eocdOffset + 8), (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(eocdOffset + 10), (ushort)count);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(eocdOffset + 12), (uint)centralSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(eocdOffset + 16), (uint)centralOffset);
    }

    private static void EnsureQuotedPhysicalBudget(string caseKey, int length, int budget, string label)
    {
        if (length > budget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{caseKey}' Archive is {length} bytes, over the {budget}-byte {label} physical budget.");
        }

        if (length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{caseKey}' Archive is {length} bytes, over the physical budget.");
        }
    }

    private const int QuotedOverlapPhysicalBudget = 128 * 1024;

    /// <summary>
    /// Fifield quoted-overlap DEFLATE (ticket #1608): each LFH except the last is
    /// followed by a non-final stored block that quotes the next LFH so every
    /// DataOffset chain ends on one method-8 kernel.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltQuotedOverlappingDeflate(
        ArchiveTestCaseDefinition definition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = definition.Recipe.Entries.Count;
        if (count < 2
            || definition.Recipe.Entries.Any(entry =>
                entry.IsDirectory || entry.PayloadCodec != "deflate"
                || entry.Length != definition.Recipe.Entries[0].Length)
            || definition.Recipe.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != count)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': quoted-overlap DEFLATE expects at least two distinct deflate files of one shared kernel size.");
        }

        var names = definition.Recipe.Entries.Select(entry => Encoding.UTF8.GetBytes(entry.Name)).ToArray();
        var lfhLens = names.Select(name => checked(30 + name.Length)).ToArray();
        var offsets = new int[count];
        for (var index = 1; index < count; index++)
        {
            offsets[index] = checked(offsets[index - 1] + lfhLens[index - 1] + 5);
        }

        var kernel = new byte[definition.Recipe.Entries[0].Length];
        Array.Fill(kernel, (byte)0x41);
        var compressedKernel = Deflate(kernel);
        var kernelOffset = checked(offsets[count - 1] + lfhLens[count - 1]);
        var dataEnd = checked(kernelOffset + compressedKernel.Length);
        var uncompSizes = new int[count];
        uncompSizes[count - 1] = kernel.Length;
        for (var index = count - 2; index >= 0; index--)
        {
            uncompSizes[index] = checked(lfhLens[index + 1] + uncompSizes[index + 1]);
        }

        var declared = uncompSizes.Sum(size => (long)size);
        if (declared > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' declared expansion of {declared} bytes exceeds the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget.");
        }

        var centralSize = names.Sum(name => 46 + name.Length);
        var centralOffset = dataEnd;
        var eocdOffset = checked(centralOffset + centralSize);
        var bytes = new byte[checked(eocdOffset + 22)];
        var contents = new byte[count][];
        contents[count - 1] = kernel;
        WriteQuotedLocalHeader(
            bytes.AsSpan(offsets[count - 1]), ArchiveTestCodec.Deflate, Crc32(kernel),
            (uint)(dataEnd - kernelOffset), (uint)kernel.Length, names[count - 1], 0);
        for (var index = count - 2; index >= 0; index--)
        {
            var quoted = bytes.AsSpan(offsets[index + 1], lfhLens[index + 1]);
            contents[index] = new byte[checked(lfhLens[index + 1] + contents[index + 1].Length)];
            quoted.CopyTo(contents[index]);
            contents[index + 1].CopyTo(contents[index], lfhLens[index + 1]);
            var dataOffset = checked(offsets[index] + lfhLens[index]);
            WriteQuotedLocalHeader(
                bytes.AsSpan(offsets[index]), ArchiveTestCodec.Deflate, Crc32(contents[index]),
                (uint)(dataEnd - dataOffset), (uint)uncompSizes[index], names[index], 0);
            WriteStoredQuote(bytes, dataOffset, lfhLens[index + 1]);
        }

        compressedKernel.CopyTo(bytes.AsSpan(kernelOffset));
        var centralCursor = centralOffset;
        for (var index = 0; index < count; index++)
        {
            var dataOffset = checked(offsets[index] + lfhLens[index]);
            WriteQuotedCentralHeader(
                bytes.AsSpan(centralCursor), ArchiveTestCodec.Deflate, Crc32(contents[index]),
                (uint)(dataEnd - dataOffset), (uint)uncompSizes[index], names[index], (uint)offsets[index]);
            centralCursor = checked(centralCursor + 46 + names[index].Length);
        }

        WriteQuotedEocd(bytes, eocdOffset, count, centralSize, centralOffset);
        EnsureQuotedPhysicalBudget(
            definition.CaseKey, bytes.Length, QuotedOverlapPhysicalBudget, "quoted-overlap");

        var layout = ArchiveFixtureLayout.Read(bytes);
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries: [.. definition.Recipe.Entries.Select((entry, ordinal) => new ArchiveFixtureEntryExpectation(
                Ordinal: ordinal,
                Name: entry.Name,
                IsDirectory: false,
                Method: ArchiveTestCodec.Deflate,
                Content: contents[ordinal],
                ContentSha256: Convert.ToHexStringLower(SHA256.HashData(contents[ordinal])),
                PayloadCodec: "deflate"))],
            Mutations: []);
    }

    private const int Zip64QuotedLocalExtraLength = 20;
    private const int Zip64QuotedCentralExtraLength = 28;
    private const ushort Zip64QuotedVersion = 45;

    /// <summary>
    /// Fifield Zip64 quoted-overlap DEFLATE (ticket #1609): Zip64-framed LFHs
    /// chained by 5-byte stored-block quotes onto one method-8 kernel, with a
    /// Zip64 EOCD and locator.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltZip64QuotedOverlapping(
        ArchiveTestCaseDefinition definition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = definition.Recipe.Entries.Count;
        if (count < 2
            || definition.Recipe.Entries.Any(entry =>
                entry.IsDirectory || entry.PayloadCodec != "deflate"
                || entry.Length != definition.Recipe.Entries[0].Length)
            || definition.Recipe.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != count)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': Zip64 quoted-overlap DEFLATE expects at least two distinct deflate files of one shared kernel size.");
        }

        var names = definition.Recipe.Entries.Select(entry => Encoding.UTF8.GetBytes(entry.Name)).ToArray();
        var lfhLens = names.Select(name => checked(30 + name.Length + Zip64QuotedLocalExtraLength)).ToArray();
        var offsets = new int[count];
        for (var index = 1; index < count; index++)
        {
            offsets[index] = checked(offsets[index - 1] + lfhLens[index - 1] + 5);
        }

        var kernel = new byte[definition.Recipe.Entries[0].Length];
        Array.Fill(kernel, (byte)0x41);
        var compressedKernel = Deflate(kernel);
        var kernelOffset = checked(offsets[count - 1] + lfhLens[count - 1]);
        var dataEnd = checked(kernelOffset + compressedKernel.Length);
        var uncompSizes = new int[count];
        uncompSizes[count - 1] = kernel.Length;
        for (var index = count - 2; index >= 0; index--)
        {
            uncompSizes[index] = checked(lfhLens[index + 1] + uncompSizes[index + 1]);
        }

        var declared = uncompSizes.Sum(size => (long)size);
        if (declared > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' declared expansion of {declared} bytes exceeds the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget.");
        }

        var centralSize = names.Sum(name => 46 + name.Length + Zip64QuotedCentralExtraLength);
        var centralOffset = dataEnd;
        var zip64EocdOffset = checked(centralOffset + centralSize);
        var bytes = new byte[checked(zip64EocdOffset + 56 + 20 + 22)];
        var contents = new byte[count][];
        contents[count - 1] = kernel;
        WriteZip64QuotedLocalHeader(
            bytes.AsSpan(offsets[count - 1]), Crc32(kernel), (uint)(dataEnd - kernelOffset),
            (uint)kernel.Length, names[count - 1]);
        for (var index = count - 2; index >= 0; index--)
        {
            var quoted = bytes.AsSpan(offsets[index + 1], lfhLens[index + 1]);
            contents[index] = new byte[checked(lfhLens[index + 1] + contents[index + 1].Length)];
            quoted.CopyTo(contents[index]);
            contents[index + 1].CopyTo(contents[index], lfhLens[index + 1]);
            var dataOffset = checked(offsets[index] + lfhLens[index]);
            WriteZip64QuotedLocalHeader(
                bytes.AsSpan(offsets[index]), Crc32(contents[index]), (uint)(dataEnd - dataOffset),
                (uint)uncompSizes[index], names[index]);
            WriteStoredQuote(bytes, dataOffset, lfhLens[index + 1]);
        }

        compressedKernel.CopyTo(bytes.AsSpan(kernelOffset));
        var centralCursor = centralOffset;
        for (var index = 0; index < count; index++)
        {
            var dataOffset = checked(offsets[index] + lfhLens[index]);
            WriteZip64QuotedCentralHeader(
                bytes.AsSpan(centralCursor), Crc32(contents[index]), (uint)(dataEnd - dataOffset),
                (uint)uncompSizes[index], names[index], (uint)offsets[index]);
            centralCursor = checked(centralCursor + 46 + names[index].Length + Zip64QuotedCentralExtraLength);
        }

        WriteQuotedZip64EndRecords(bytes, zip64EocdOffset, count, centralSize, centralOffset);
        EnsureQuotedPhysicalBudget(
            definition.CaseKey, bytes.Length, QuotedOverlapPhysicalBudget, "Zip64 quoted-overlap");

        var layout = ArchiveFixtureLayout.Read(bytes);
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries: [.. definition.Recipe.Entries.Select((entry, ordinal) => new ArchiveFixtureEntryExpectation(
                Ordinal: ordinal,
                Name: entry.Name,
                IsDirectory: false,
                Method: ArchiveTestCodec.Deflate,
                Content: contents[ordinal],
                ContentSha256: Convert.ToHexStringLower(SHA256.HashData(contents[ordinal])),
                PayloadCodec: "deflate"))],
            Mutations: []);
    }

    private static void WriteZip64QuotedLocalHeader(
        Span<byte> span, uint crc, uint compressedSize, uint uncompressedSize, byte[] name)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4), Zip64QuotedVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(8), ArchiveTestCodec.Deflate);
        WriteDosTimestamp(span.Slice(10));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(14), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(18), ArchiveFixtureLayout.Zip64SizeSentinel);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(22), ArchiveFixtureLayout.Zip64SizeSentinel);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(26), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28), Zip64QuotedLocalExtraLength);
        name.CopyTo(span.Slice(30));
        var extra = span.Slice(30 + name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(extra, (ushort)ArchiveFixtureLayout.Zip64ExtraFieldId);
        BinaryPrimitives.WriteUInt16LittleEndian(extra.Slice(2), 16);
        BinaryPrimitives.WriteUInt64LittleEndian(extra.Slice(4), uncompressedSize);
        BinaryPrimitives.WriteUInt64LittleEndian(extra.Slice(12), compressedSize);
    }

    private static void WriteZip64QuotedCentralHeader(
        Span<byte> span, uint crc, uint compressedSize, uint uncompressedSize,
        byte[] name, uint localOffset)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4), Zip64QuotedVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(6), Zip64QuotedVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(10), ArchiveTestCodec.Deflate);
        WriteDosTimestamp(span.Slice(12));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20), ArchiveFixtureLayout.Zip64SizeSentinel);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24), ArchiveFixtureLayout.Zip64SizeSentinel);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(30), Zip64QuotedCentralExtraLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(42), ArchiveFixtureLayout.Zip64SizeSentinel);
        name.CopyTo(span.Slice(46));
        var extra = span.Slice(46 + name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(extra, (ushort)ArchiveFixtureLayout.Zip64ExtraFieldId);
        BinaryPrimitives.WriteUInt16LittleEndian(extra.Slice(2), 24);
        BinaryPrimitives.WriteUInt64LittleEndian(extra.Slice(4), uncompressedSize);
        BinaryPrimitives.WriteUInt64LittleEndian(extra.Slice(12), compressedSize);
        BinaryPrimitives.WriteUInt64LittleEndian(extra.Slice(20), localOffset);
    }

    private static void WriteQuotedZip64EndRecords(
        byte[] bytes, int zip64EocdOffset, int count, int centralSize, int centralOffset)
    {
        var zip64 = bytes.AsSpan(zip64EocdOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(zip64, ArchiveFixtureLayout.Zip64EocdSignature);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64.Slice(4), 44);
        BinaryPrimitives.WriteUInt16LittleEndian(zip64.Slice(12), Zip64QuotedVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(zip64.Slice(14), Zip64QuotedVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64.Slice(24), (ulong)count);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64.Slice(32), (ulong)count);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64.Slice(40), (ulong)centralSize);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64.Slice(48), (ulong)centralOffset);

        var locator = bytes.AsSpan(zip64EocdOffset + 56);
        BinaryPrimitives.WriteUInt32LittleEndian(locator, ArchiveFixtureLayout.Zip64LocatorSignature);
        BinaryPrimitives.WriteUInt64LittleEndian(locator.Slice(8), (ulong)zip64EocdOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(locator.Slice(16), 1);

        var eocd = bytes.AsSpan(zip64EocdOffset + 76);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, ArchiveFixtureLayout.EocdSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(8), ArchiveFixtureLayout.Zip64CountSentinel);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(10), ArchiveFixtureLayout.Zip64CountSentinel);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(12), ArchiveFixtureLayout.Zip64SizeSentinel);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(16), ArchiveFixtureLayout.Zip64SizeSentinel);
    }

    private static void WriteStoredQuote(byte[] bytes, int offset, int quotedLen)
    {
        bytes[offset] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 1), (ushort)quotedLen);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 3), unchecked((ushort)~quotedLen));
    }

    /// <summary>
    /// The pinned genuine Deflate64 stream for the Deflate64-specific control
    /// (ticket #931): the <see cref="LongMatchContent"/> bytes compressed with
    /// <c>7zz a -tzip -mm=Deflate64 -mx=9</c> (7-Zip 26.03, linux-x64).
    /// Uncompressed SHA-256
    /// 92267b4cc99ade8b536e3c1794cabf9cd795d5a9c766993086d8caa17cdbce5e
    /// (42,000 bytes); stream SHA-256
    /// 06e2a48e75ea96db139fb5e448143c0fe00def40c3c2ce9113d1fb290861517a
    /// (2,233 bytes). The bytes encode our own content, carrying no
    /// third-party license.
    /// </summary>
    private const string PinnedDeflate64LongMatchStream =
        "AOoFFfqy0zxQBCViSbDRAqT+Im7Ht8O2lhAWuRj8V38yF4vWjVgEmmTFGZi3IKaQpFmCW2WPJCsuwmb52BpNQQ+gm2fI0KeL428wWUQiGlrJqv/LadI6Aq0Euk/we+67to6pYkn/Lrioe1/W7pL+EtYVp/d08z/hywVZ33iMowDP6/vVDO5xcOvNTERPMv3/Nlmu1HRqINZPVxZqcEaZczRraEvdmw9Qgp+JRNCSRMPsTH5mYkjvSPHOd9PuOiFe6O8DXv5Hwz6KU1a70Jum0gPX5NQGKRkQ2sSuMRFpNQ1+NicLQLu21nOiAKMfUnXKax8XUAMNkd7H79n7daWS3DC8JnExt/CXMS7OyUW2xeccwCSRRrNce+VFIKDaknpnoEEqun4bVPt5Ud3WRWhz6Ps9AVo6fLEoAzSBPw1jjWt2bQiXJPmsED9uMM8l/+Opr7BxalJ9wrEZHuW6rYFUwoFTJJXGuYHsNNGwOsl2n9uzHK/06GhHwmd/br7oqEL2rTkAm4n1Z3auLNvaCJkVwJmm2zmXmb4fdnz3DKhGLODJeD2bfNBFOH3D51+H0cttvqRhxV1zfpZI34mQ9RYJ0EaWDY8WxQXpruDa8V69bkiaViPex5hxFUKOqJO9sq+xUHkxNknkHrmZvqxIjNhlbbNGkAo7JrAswODC4Qh7i3gBaLVLh4bMMIQgoWskUVxnduMPeQhxUXv5u9KH1lafSY+OCrxR2Zlpa3VROHOzV" +
        "OvgSeHw/hmgne0oFgOWTO8+DBw04rfJiuu2VI/GGu4APRmjChAtsDz1ZiPkVEmFcN5GMT1CH5OG5sKBOYfXFUTcXeyOyoXUqgSJiRQnqkPpRWb2xKyBqeKYOXx+Gxz3ujoCLBd2OqdsiKgDOfvhlgEPi3QDciZ5qTftxOncFEBQv3WEsl+4uuCZvgG5t3xaT163ozKNGga0vme2uKX8B6XIaIb5GCG6DZEPYGGKriH6po4Bt8iDyVYQ3v37TdZGWTk6zhvuPy37GwV/qKYVnOpwMzpp3MFv+6a1a/SFtPQuYNLj19TEtNyk7Swk9uDkSSyt7nu9M/8XEVO+cVGbEgipe5rh4xVZ/ibPursAuITp1JTKoOrdjwzdni/kQW0AYNDUPSuWi8r9vEZKUgd327FnALUdjmZHPHg6uzxl8Ckr5j2a2g50oyhv2p9E5NySS63rZTZszBgpkJqq6CV5E2EQP/mhvkzqHDU7rPsE8M1LksXXao9wwduYg39GRmjqRTOH7EYg4SMKf1wbwoFRyT22RBW/24Gjzrx1A9meBJfJ28K4ji/+wBXGrxfpeuLsm0ZOy56/gJVX92EiGD1Etv5WYqJBX0fa6Ui3TvTsjBmCrobDAbEgW+8gw29nOtFbTUOz9LGC50jSLtVc1Tw2QCh6K7iu4KSNrg8gsm3GZfMbwjOQTxtWVoB4g46m0zEMqPwYo4/RsPsc3TJq8LTClcFGYujRIe6MyXpiKWVn9C" +
        "AVopxtAeuMpi0yjOwjlmKPQwW4VvZWWpMXnbKQq7G2fqp/1MshEKQ14J6MDJdr2LmtsoAaGIY6QKyrKUX9LR4WkWZwCupVv8bVunqheO3BeajynBUa/EQQteeXcTOu4tmna95IgETdkrB52JT7O7NlYdPqXvruu4KXIzgAgJk/n271rGjCyiO7E5NcWMSmotBtYVaNWV5yPOYf9Hwg2Vcau8u+vBRB2zywGeXSs81aN5KAl6rYJRmO9AouGk5QE6IlHXkH+UOozLb/n6Tz0NIdzgDkJKF6XoYcr0lrZ2+B971mum0VLBBJfMl6hdTfsRJ6MrE80V+Q2aJNrHfqCQVVUw68jktuLfW0fGc6oD5tnDY+WSJvwadK16R9uLnCqsqvGe9W/QKTNM1vTvFSP76XtK8sRN0YebV+xbLYO1++guDpP95DBtMrL8fwMnwrS2Q6hY/EzmpL4nGW1/Ciq2h2k2ABvWAvTrw1BKLyjlXNGbG21iDtdJiaJi6Airhg3d2HFPnNDb6xxNuasAlNJXSU7AB0AYv+a3lDV+ccSuPQlF5liUuiGTzo1Lwe7RFogM7EYC080YVTYvy5VVKi9DY5iTvEfNLA+TuJkUj6uI+ZXeL1egwzcldnqfsQmH7u1/vHv8H+BWwAWWs3Qpu9N6G69N0dicObYw+HCsAyrmE7lsn33JPxZecbIz4rkqS5FF+EtRU7jRozHHYCWlYKmESH4q4HwSucaLypdrVZkpX" +
        "r/ylYYTHzf41OnqBRoRIXuTRlMi4KncoYB28gxCEjW4nLB+Rp5HAaHRlPdF1kF2BZykHv/hgSllUXfXLhxkxWsBL3ugbbAdrHu+MFdGhP4S/6wUPS6mfoIBHGaeWAmu3pj5sT+pYl5dMEkLZzpg4Sz7jqOPZAnMqvXpAxXoTQu++AF/Jhx5Yx8Dg4w55c4ImIRC791vo57As7bm0YSW6GuLOLEEj+uhnPUuMiwbgzkp5DmvONL9xLANHs8oKnagwnoWjXGabEmv6Of6wRRJefb2ovNXSsVuZ4Qnr+8hXb9fDQr/8SEt0TIprn1NuaPD7crPPx/5tdU54qfvwVqB3HtrPjRu5EdRWWqX8LlrwJnxr9Ouu+9IEjzsIX9Y2NZW0U+YqLS+5wa//2mi2YzFJ/O3BZSYWIANdc/29XbblDjSM8kmZoJd2R3cNu/ZFhZmvbudoXESMeADTiAUAjHox4ACAPDgQAAAAAgPxfC0Gv1+v1er1er4c8OBAAAAAAAPJ/LQS9Xq/X6/V6vV6v1+v1er1er4c8OBAAAAAAAPJ/LQS9Xq/X6/V6vV6v1+v1er1er9fr9Xq9Xq/X6/V6vV6v1+v1esq9AwEAAAAEQJz7iywwwUUSj8fj8Xg8Ho/H4/F4PB6Px+PxeDwej8fj8Xg8Ho/H4/F4PB6Px+PxeDwej8fj8Xg8Ho/H4/F4PB6PN/DfKP4bxX+j+G8U/43iv1H8N+rmGxUej8fj8XgvCg==";

    /// <summary>
    /// The seed-independent content for the Deflate64-specific control: a
    /// 2,000-byte hash-chained chunk, 36,000 filler bytes, the chunk again
    /// (at a 38,000-byte distance, only reachable with a 64 KiB window), and
    /// 2,000 closing bytes. Fixed so the pinned stream matches at every seed.
    /// </summary>
    private static byte[] LongMatchContent()
    {
        var chunk = new byte[2000];
        var prefix = Encoding.UTF8.GetBytes("zipper-deflate64-long-match\n");
        var filled = 0;
        var counter = 0;
        var counterBytes = new byte[4];
        while (filled < chunk.Length)
        {
            BinaryPrimitives.WriteInt32LittleEndian(counterBytes, counter);
            var block = SHA256.HashData([.. prefix, .. counterBytes]);
            var copyLength = Math.Min(block.Length, chunk.Length - filled);
            block.AsSpan(0, copyLength).CopyTo(chunk.AsSpan(filled));
            filled += copyLength;
            counter++;
        }

        var content = new byte[42000];
        chunk.CopyTo(content, 0);
        Array.Fill(content, (byte)'X', 2000, 36000);
        chunk.CopyTo(content, 38000);
        Array.Fill(content, (byte)'Y', 40000, 2000);
        return content;
    }

    /// <summary>
    /// Baseline for the Deflate64-specific control (ticket #931): headers
    /// serialized directly around the pinned genuine Deflate64 stream. The
    /// content hash is verified against provenance before any byte is written,
    /// so recipe drift fails fast instead of publishing a corrupt control.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltPinnedDeflate64(
        ArchiveTestCaseDefinition definition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition.Recipe.Entries.Count != 1 || definition.Recipe.Entries[0].IsDirectory)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the pinned Deflate64 baseline expects exactly one file entry.");
        }

        var recipeEntry = definition.Recipe.Entries[0];
        var code = ArchiveTestCodec.WireCode(recipeEntry.PayloadCodec);
        if (code != ArchiveTestCodec.Deflate64)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the pinned Deflate64 baseline expects method \"deflate64\"; found \"{recipeEntry.PayloadCodec}\".");
        }

        var name = Encoding.UTF8.GetBytes(recipeEntry.Name);
        var content = LongMatchContent();
        if (content.Length != recipeEntry.Length)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the pinned Deflate64 content is {content.Length} bytes; the recipe declares {recipeEntry.Length}.");
        }

        var contentSha = Convert.ToHexStringLower(SHA256.HashData(content));
        if (!contentSha.Equals("92267b4cc99ade8b536e3c1794cabf9cd795d5a9c766993086d8caa17cdbce5e", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the Deflate64 content no longer matches its pinned provenance hash.");
        }

        var encoded = Convert.FromBase64String(PinnedDeflate64LongMatchStream);
        var encodedSha = Convert.ToHexStringLower(SHA256.HashData(encoded));
        if (!encodedSha.Equals("06e2a48e75ea96db139fb5e448143c0fe00def40c3c2ce9113d1fb290861517a", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the pinned Deflate64 stream no longer matches its provenance hash.");
        }
        checked
        {
            if ((long)content.Length > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
            {
                throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' exceeds the expanded budget.");
            }

            if (30L + name.Length + encoded.Length + 46L + name.Length + 22 > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
            {
                throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' exceeds the physical Archive budget.");
            }
        }

        using var stream = new MemoryStream();
        var version = ArchiveTestCodec.VersionNeeded(code);
        WriteLocalHeader(stream, version, code, content, encoded, name);
        var centralDirectoryOffset = stream.Position;
        WriteCentralHeader(stream, version, code, content, encoded, name, 0);
        var centralDirectorySize = checked((int)(stream.Position - centralDirectoryOffset));
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), (uint)centralDirectorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), (uint)centralDirectoryOffset);
        stream.Write(eocd);

        var bytes = stream.ToArray();
        var layout = ArchiveFixtureLayout.Read(bytes);
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries:
            [
                new ArchiveFixtureEntryExpectation(
                    Ordinal: 0,
                    Name: recipeEntry.Name,
                    IsDirectory: false,
                    Method: code,
                    Content: content,
                    ContentSha256: contentSha,
                    PayloadCodec: recipeEntry.PayloadCodec),
            ],
            Mutations: []);
    }

    /// <summary>Builds a method-8 control with RFC 1951 stored blocks so literal
    /// bytes can be flipped while the stream remains decodable.</summary>
    private static ArchiveFixtureArtifact BuildHandBuiltDeflateStoredBlock(
        ArchiveTestCaseDefinition definition, int seed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition.Recipe.Entries.Count != 1
            || definition.Recipe.Entries[0].IsDirectory
            || ArchiveTestCodec.WireCode(definition.Recipe.Entries[0].PayloadCodec) != ArchiveTestCodec.Deflate)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the stored-block DEFLATE baseline expects exactly one method-8 file entry.");
        }

        var recipeEntry = definition.Recipe.Entries[0];
        ValidateSegmentBudget(definition.CaseKey, recipeEntry.Name, maxSegments: 2, "depth-2 entry path budget");
        var content = GeneratePayload(definition.CaseKey, seed, recipeEntry);
        var encoded = DeflateStoredBlocks(content);
        var name = Encoding.UTF8.GetBytes(recipeEntry.Name);
        var version = ArchiveTestCodec.VersionNeeded(ArchiveTestCodec.Deflate);

        using var stream = new MemoryStream();
        WriteLocalHeader(stream, version, ArchiveTestCodec.Deflate, content, encoded, name);
        var centralDirectoryOffset = stream.Position;
        WriteCentralHeader(stream, version, ArchiveTestCodec.Deflate, content, encoded, name, 0);
        var centralDirectorySize = checked((int)(stream.Position - centralDirectoryOffset));
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), (uint)centralDirectorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), (uint)centralDirectoryOffset);
        stream.Write(eocd);

        var bytes = stream.ToArray();
        if (bytes.Length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' Archive is {bytes.Length} bytes, over the physical budget.");
        }

        var contentSha = Convert.ToHexStringLower(SHA256.HashData(content));
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: ArchiveFixtureLayout.Read(bytes),
            Entries:
            [
                new ArchiveFixtureEntryExpectation(
                    Ordinal: 0,
                    Name: recipeEntry.Name,
                    IsDirectory: false,
                    Method: ArchiveTestCodec.Deflate,
                    Content: content,
                    ContentSha256: contentSha,
                    PayloadCodec: recipeEntry.PayloadCodec),
            ],
            Mutations: []);
    }

    private static byte[] DeflateStoredBlocks(ReadOnlySpan<byte> content)
    {
        var blockCount = Math.Max(1, checked((content.Length + ushort.MaxValue - 1) / ushort.MaxValue));
        var encoded = new byte[checked(content.Length + blockCount * 5)];
        var contentOffset = 0;
        var encodedOffset = 0;

        for (var block = 0; block < blockCount; block++)
        {
            var length = Math.Min(ushort.MaxValue, content.Length - contentOffset);
            encoded[encodedOffset++] = block == blockCount - 1 ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(encoded.AsSpan(encodedOffset), (ushort)length);
            BinaryPrimitives.WriteUInt16LittleEndian(encoded.AsSpan(encodedOffset + 2), unchecked((ushort)~length));
            encodedOffset += 4;
            content.Slice(contentOffset, length).CopyTo(encoded.AsSpan(encodedOffset));
            contentOffset += length;
            encodedOffset += length;
        }

        return encoded;
    }

    /// <summary>
    /// Baseline for the Zip64 data-descriptor controls (ticket #934): a tiny
    /// genuine Zip64 Archive whose single deflate entry streams through a data
    /// descriptor (24 bytes with the signature, 20 without: CRC-32 then 8-byte
    /// sizes), because the standard writer never selects Zip64 for small
    /// Archives. Local sizes are sentinels resolved by a 16-byte Zip64 extra;
    /// the central header resolves through a 24-byte extra. Serialized in one
    /// pass at computed offsets: nothing relinks.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltZip64Descriptor(
        ArchiveTestCaseDefinition definition, int seed, bool withSignature, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition.Recipe.Entries.Count != 1 || definition.Recipe.Entries[0].IsDirectory || definition.Recipe.Entries[0].PayloadCodec != "deflate")
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the Zip64 descriptor baseline expects exactly one deflate file entry.");
        }

        var recipeEntry = definition.Recipe.Entries[0];
        var content = GeneratePayload(definition.CaseKey, seed, recipeEntry);
        var encoded = Deflate(content);
        var crc = Crc32(content);
        var name = Encoding.UTF8.GetBytes(recipeEntry.Name);
        checked
        {
            if ((long)content.Length > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
            {
                throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' exceeds the expanded budget.");
            }
        }

        const ushort Code = 8;
        const ushort Version = 45;
        var flags = (ushort)(NameFlags(name) | 0x0008);
        var descriptorLength = withSignature ? 24 : 20;
        var localExtraLength = 20;
        var centralExtraLength = 28;
        var localHeaderLength = 30 + name.Length + localExtraLength;
        var dataLength = encoded.Length;
        var centralDirectoryOffset = localHeaderLength + dataLength + descriptorLength;
        var centralHeaderLength = 46 + name.Length + centralExtraLength;
        var zip64EocdOffset = centralDirectoryOffset + centralHeaderLength;
        var totalLength = zip64EocdOffset + 56 + 20 + 22;
        if (totalLength > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' exceeds the physical Archive budget.");
        }

        var bytes = new byte[totalLength];
        Span<byte> b = bytes;

        // Local header with Zip64 sentinels and a 16-byte Zip64 extra.
        BinaryPrimitives.WriteUInt32LittleEndian(b, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(6), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(8), Code);
        WriteDosTimestamp(b.Slice(10));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(14), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(18), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(22), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(26), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(28), (ushort)localExtraLength);
        name.CopyTo(b.Slice(30));
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(30 + name.Length), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(30 + name.Length + 2), 16);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(30 + name.Length + 4), (ulong)content.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(30 + name.Length + 12), (ulong)encoded.Length);
        encoded.CopyTo(b.Slice(localHeaderLength));

        // Data descriptor with 8-byte sizes.
        var d = localHeaderLength + dataLength;
        var cursor = d;
        if (withSignature)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(cursor), 0x08074b50);
            cursor += 4;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(cursor), crc);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(cursor + 4), (ulong)encoded.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(cursor + 12), (ulong)content.Length);

        // Central header with sentinels and a 24-byte Zip64 extra.
        var c = centralDirectoryOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c), 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 6), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 8), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 10), Code);
        WriteDosTimestamp(b.Slice(c + 12));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 16), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 20), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 24), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 28), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 30), (ushort)centralExtraLength);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 32), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 34), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 36), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 38), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(c + 42), 0xFFFFFFFF);
        name.CopyTo(b.Slice(c + 46));
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 46 + name.Length), 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(c + 46 + name.Length + 2), 24);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(c + 46 + name.Length + 4), (ulong)content.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(c + 46 + name.Length + 12), (ulong)encoded.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(c + 46 + name.Length + 20), 0);

        // Zip64 EOCD (56 bytes), locator (20 bytes), and EOCD with sentinels.
        var z = zip64EocdOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(z), 0x06064b50);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 4), 44);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(z + 12), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(z + 14), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(z + 16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(z + 20), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 24), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 32), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 40), (ulong)centralHeaderLength);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(z + 48), (ulong)centralDirectoryOffset);
        var l = z + 56;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(l), 0x07064b50);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(l + 4), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(l + 8), (ulong)z);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(l + 16), 1);
        var e = l + 20;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(e), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 6), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 8), 0xFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 10), 0xFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(e + 12), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(e + 16), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(e + 20), 0);

        var layout = ArchiveFixtureLayout.Read(bytes);
        var contentSha = Convert.ToHexStringLower(SHA256.HashData(content));
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries:
            [
                new ArchiveFixtureEntryExpectation(
                    Ordinal: 0,
                    Name: recipeEntry.Name,
                    IsDirectory: false,
                    Method: Code,
                    Content: content,
                    ContentSha256: contentSha,
                    PayloadCodec: recipeEntry.PayloadCodec),
            ],
            Mutations: []);
    }

    /// <summary>
    /// Sums one expansion level with checked arithmetic (ticket #935): every
    /// member contributes its content length plus its nested expansion (zero
    /// for regular files). This helper is one level; zip-in-zip callers (ticket
    /// #1606) pass a complete inner total from NestedFanoutInnerExpansion.
    /// Overflow throws instead of wrapping past the budget.
    /// </summary>
    internal static long CumulativeNestedExpansion(IEnumerable<(long ContentLength, long NestedExpansion)> members)
    {
        long total = 0;
        foreach (var (contentLength, nestedExpansion) in members)
        {
            total = checked(total + contentLength + nestedExpansion);
        }

        return total;
    }

    /// <summary>
    /// Baseline for the cumulative nested-budget boundary (ticket #935): the
    /// recipe's inner entries declare their nested expansions; each becomes an
    /// inner Archive with one deflated zero entry of exactly that size. The pad
    /// entry declares an upper bound; the builder computes the exact pad that
    /// lands the recursive total (outer content plus every nested expansion)
    /// on the 32 MiB budget, so the boundary holds on every runtime. A recipe
    /// whose needs exceed the bound, or whose total exceeds the budget, fails
    /// here with checked arithmetic — before any publication.
    /// Seed-independent by construction.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltNestedBudget(
        ArchiveTestCaseDefinition definition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition.Recipe.Entries.Count != 3
            || definition.Recipe.Entries[0].IsDirectory || definition.Recipe.Entries[0].PayloadCodec != "stored"
            || definition.Recipe.Entries[1].IsDirectory || definition.Recipe.Entries[1].PayloadCodec != "stored"
            || definition.Recipe.Entries[2].IsDirectory || definition.Recipe.Entries[2].PayloadCodec != "stored")
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the nested-budget baseline expects two stored inner Archives and one stored pad entry.");
        }

        var inners = new List<(string Name, byte[] Archive, long Expanded)>(2);
        foreach (var recipeEntry in definition.Recipe.Entries.Take(2))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var archive = BuildNestedInnerArchive(recipeEntry.Length);
            inners.Add((recipeEntry.Name, archive, recipeEntry.Length));
        }

        var padBound = (long)definition.Recipe.Entries[2].Length;
        var innerBytesTotal = inners.Sum(inner => (long)inner.Archive.Length);
        var padLength = checked(ArchiveTestCaseSemantics.MaxExpandedBytesBudget
            - inners.Sum(inner => inner.Expanded)
            - innerBytesTotal);
        if (padLength < 0 || padLength > padBound)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' cumulative nested expansion needs a {padLength}-byte pad for the budget with a {padBound}-byte bound: over-limit recipes fail before publication.");
        }

        var total = CumulativeNestedExpansion(
            inners.Select(inner => ((long)inner.Archive.Length, inner.Expanded)).Append((padLength, 0)));
        if (total != ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': cumulative nested expansion is {total} bytes, expected exactly the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget.");
        }

        using var stream = new MemoryStream();
        var expectations = new List<ArchiveFixtureEntryExpectation>(3);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var ordinal = 0;
            foreach (var (name, innerBytes, _) in inners)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = FixedDosTimestamp;
                // Pin host-dependent metadata (issue #1178): the nested-budget control
                // would otherwise vary by build host like the frozen stored control.
                entry.ExternalAttributes = unchecked((int)UnixDefaultExternalAttributes(name));
                using var entryStream = entry.Open();
                entryStream.Write(innerBytes);
                expectations.Add(new ArchiveFixtureEntryExpectation(
                    Ordinal: ordinal++,
                    Name: name,
                    IsDirectory: false,
                    Method: ArchiveTestCodec.Stored,
                    Content: innerBytes,
                    ContentSha256: Convert.ToHexStringLower(SHA256.HashData(innerBytes)),
                    PayloadCodec: "stored"));
            }

            var pad = new byte[padLength];
            var padEntry = archive.CreateEntry(definition.Recipe.Entries[2].Name, CompressionLevel.NoCompression);
            padEntry.LastWriteTime = FixedDosTimestamp;
            padEntry.ExternalAttributes = unchecked((int)UnixDefaultExternalAttributes(definition.Recipe.Entries[2].Name));
            using (var entryStream = padEntry.Open())
            {
                entryStream.Write(pad);
            }

            expectations.Add(new ArchiveFixtureEntryExpectation(
                Ordinal: ordinal,
                Name: definition.Recipe.Entries[2].Name,
                IsDirectory: false,
                Method: ArchiveTestCodec.Stored,
                Content: pad,
                ContentSha256: Convert.ToHexStringLower(SHA256.HashData(pad)),
                PayloadCodec: "stored"));
        }

        var bytes = stream.ToArray();
        if (bytes.Length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' Archive is {bytes.Length} bytes, over the physical budget.");
        }

        var layout = ArchiveFixtureLayout.Read(bytes);
        PatchHostSystem(bytes, [], layout);
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries: [.. expectations],
            Mutations: []);
    }

    /// <summary>
    /// Depth-3 recursive fanout (ticket #1606): one deterministic layer-3 Archive
    /// of four deflated repeated-byte leaves, replicated into four layer-2 Archives,
    /// then into four outer stored members. Recipe Length is the leaf expanded size.
    /// Checked recursive expansion must stay inside the 32 MiB budget; the physical
    /// outer Archive must stay inside 128 KiB.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltNestedFanout(
        ArchiveTestCaseDefinition definition, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const int fanout = 4;
        const int physicalOuterBudget = 128 * 1024;
        if (definition.Recipe.Entries.Count != fanout
            || definition.Recipe.Entries.Any(entry =>
                entry.IsDirectory || entry.PayloadCodec != "stored" || entry.Length != definition.Recipe.Entries[0].Length))
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the nested fanout baseline expects {fanout} stored outer members with a shared leaf expanded size.");
        }

        var leafExpanded = definition.Recipe.Entries[0].Length;
        var leafTotal = checked((long)fanout * fanout * fanout * leafExpanded);
        if (leafTotal > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' cumulative nested expansion of {leafTotal} leaf bytes exceeds the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget.");
        }

        var leaf = new byte[leafExpanded];
        Array.Fill(leaf, (byte)0x41);
        var layer3 = BuildHostIndependentArchive(archive =>
        {
            for (var index = 0; index < fanout; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = archive.CreateEntry($"leaf-{index}.bin", CompressionLevel.Optimal);
                entry.LastWriteTime = FixedDosTimestamp;
                using var entryStream = entry.Open();
                entryStream.Write(leaf);
            }
        });
        var layer2 = BuildHostIndependentArchive(archive =>
        {
            for (var index = 0; index < fanout; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = archive.CreateEntry($"layer3-{index}.zip", CompressionLevel.NoCompression);
                entry.LastWriteTime = FixedDosTimestamp;
                using var entryStream = entry.Open();
                entryStream.Write(layer3);
            }
        });

        using var stream = new MemoryStream();
        var expectations = new List<ArchiveFixtureEntryExpectation>(fanout);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var index = 0; index < fanout; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = definition.Recipe.Entries[index].Name;
                var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = FixedDosTimestamp;
                entry.ExternalAttributes = unchecked((int)UnixDefaultExternalAttributes(name));
                using var entryStream = entry.Open();
                entryStream.Write(layer2);
                expectations.Add(new ArchiveFixtureEntryExpectation(
                    Ordinal: index,
                    Name: name,
                    IsDirectory: false,
                    Method: ArchiveTestCodec.Stored,
                    Content: layer2,
                    ContentSha256: Convert.ToHexStringLower(SHA256.HashData(layer2)),
                    PayloadCodec: "stored"));
            }
        }

        var bytes = stream.ToArray();
        if (bytes.Length > physicalOuterBudget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' Archive is {bytes.Length} bytes, over the {physicalOuterBudget}-byte nested-fanout physical budget.");
        }

        if (bytes.Length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' Archive is {bytes.Length} bytes, over the physical budget.");
        }

        var total = CumulativeNestedExpansion(
            expectations.Select(entry => ((long)entry.Content.Length, NestedFanoutInnerExpansion(entry.Content))));
        if (total > ArchiveTestCaseSemantics.MaxExpandedBytesBudget)
        {
            throw new InvalidDataException(
                $"Archive Test case '{definition.CaseKey}' cumulative nested expansion is {total} bytes, over the {ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget.");
        }

        var layout = ArchiveFixtureLayout.Read(bytes);
        PatchHostSystem(bytes, [], layout);
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries: [.. expectations],
            Mutations: []);
    }

    private static long NestedFanoutInnerExpansion(byte[] archiveBytes)
    {
        long nested = 0;
        using var archive = new ZipArchive(new MemoryStream(archiveBytes), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var entryStream = entry.Open();
            using var copy = new MemoryStream();
            entryStream.CopyTo(copy);
            var payload = copy.ToArray();
            nested = checked(nested + payload.Length);
            if (entry.Name.EndsWith(".zip", StringComparison.Ordinal))
            {
                nested = checked(nested + NestedFanoutInnerExpansion(payload));
            }
        }

        return nested;
    }

    /// <summary>Builds one deterministic inner Archive holding a single deflated
    /// zero entry of the given expanded length. Metadata is pinned host-independent
    /// (issue #1178), so the enclosing nested-budget case is host-independent too.</summary>
    private static byte[] BuildNestedInnerArchive(int expandedLength) =>
        BuildHostIndependentArchive(archive =>
        {
            var entry = archive.CreateEntry("big.bin", CompressionLevel.Optimal);
            entry.LastWriteTime = FixedDosTimestamp;
            using var entryStream = entry.Open();
            var remaining = expandedLength;
            var zeros = new byte[Math.Min(65536, remaining)];
            while (remaining > 0)
            {
                var chunk = Math.Min(zeros.Length, remaining);
                entryStream.Write(zeros, 0, chunk);
                remaining -= chunk;
            }
        });

    /// <summary>
    /// Baseline construction for recipes naming Deflate64 or BZip2 entries (ticket
    /// #896): every entry's headers are serialized directly around real codec bytes.
    /// Stored and deflate members encode exactly as their names say; Deflate64 members
    /// carry a Deflate-subset stream (all matches within 32 KiB, so any Deflate64
    /// decoder accepts it) labeled 9; BZip2 members carry a SharpZipLib-encoded
    /// stream labeled 12. No data descriptors: sizes are known before headers emit.
    /// SharpZipLib cannot encode methods 9/12 into ZIP framing (verified: its ZIP
    /// writer rejects both), so only its standalone BZip2 stream is reused here.
    /// </summary>
    private static ArchiveFixtureArtifact BuildHandBuiltCoded(
        ArchiveTestCaseDefinition definition, int seed, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition.Construction is not null)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the coded baseline does not apply {definition.Construction} construction steps.");
        }

        var count = definition.Recipe.Entries.Count;
        if (count == 0 || count > ArchiveTestCaseSemantics.MaxEntries)
        {
            throw new InvalidOperationException(
                $"Archive Test case '{definition.CaseKey}': the coded baseline expects 1 to {ArchiveTestCaseSemantics.MaxEntries} entries; found {count}.");
        }

        var payloads = new List<(byte[] Name, byte[] Content, byte[] Encoded, ushort Code)>(count);
        foreach (var recipeEntry in definition.Recipe.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = ArchiveTestCodec.WireCode(recipeEntry.PayloadCodec);
            if (recipeEntry.IsDirectory && code != ArchiveTestCodec.Stored)
            {
                throw new InvalidOperationException(
                    $"Archive Test case '{definition.CaseKey}': the coded baseline expects stored directories only; found directory '{recipeEntry.Name}' with method \"{recipeEntry.PayloadCodec}\".");
            }

            if (recipeEntry.ExternalAttributes != 0 || recipeEntry.HostSystem is not null)
            {
                throw new InvalidOperationException(
                    $"Archive Test case '{definition.CaseKey}': the coded baseline drops Unix metadata; found entry '{recipeEntry.Name}' with external attributes or a host system.");
            }

            ValidateRecipeEntryPath(recipeEntry, definition.CaseKey);

            var content = GeneratePayload(definition.CaseKey, seed, recipeEntry);
            payloads.Add((Encoding.UTF8.GetBytes(recipeEntry.Name), content, EncodePayload(code, content), code));
        }

        using var stream = new MemoryStream();
        var localOffsets = new long[count];
        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            var (name, content, encoded, code) = payloads[ordinal];
            var version = ArchiveTestCodec.VersionNeeded(code);
            localOffsets[ordinal] = stream.Position;
            WriteLocalHeader(stream, version, code, content, encoded, name);
        }

        var centralDirectoryOffset = stream.Position;
        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            var (name, content, encoded, code) = payloads[ordinal];
            var version = ArchiveTestCodec.VersionNeeded(code);
            WriteCentralHeader(stream, version, code, content, encoded, name, localOffsets[ordinal]);
        }

        var centralDirectorySize = checked((int)(stream.Position - centralDirectoryOffset));
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), (ushort)count);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), (uint)centralDirectorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), (uint)centralDirectoryOffset);
        stream.Write(eocd);

        var bytes = stream.ToArray();
        if (bytes.Length > ArchiveTestCaseSemantics.MaxArchivePhysicalBytes)
        {
            throw new InvalidDataException($"Archive Test case '{definition.CaseKey}' Archive is {bytes.Length} bytes, over the physical budget.");
        }

        var layout = ArchiveFixtureLayout.Read(bytes);
        return new ArchiveFixtureArtifact(
            ArchiveBytes: bytes,
            ArchiveSha256: Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Layout: layout,
            Entries: [.. definition.Recipe.Entries.Select((entry, ordinal) => new ArchiveFixtureEntryExpectation(
                Ordinal: ordinal,
                Name: entry.Name,
                IsDirectory: entry.IsDirectory,
                Method: ArchiveTestCodec.WireCode(entry.PayloadCodec),
                Content: payloads[ordinal].Content,
                ContentSha256: Convert.ToHexStringLower(SHA256.HashData(payloads[ordinal].Content)),
                PayloadCodec: entry.PayloadCodec))],
            Mutations: []);
    }

    /// <summary>Encodes one entry's content for its method code.</summary>
    private static byte[] EncodePayload(ushort code, byte[] content) => code switch
    {
        0 => content,
        8 or 9 => Deflate(content),
        12 => BZip2(content),
        _ => throw new InvalidOperationException($"Unknown Archive Test method code {code}."),
    };

    private static byte[] Deflate(byte[] content)
    {
        using var squeezed = new MemoryStream();
        using (var deflate = new DeflateStream(squeezed, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(content);
        }

        return squeezed.ToArray();
    }

    private static byte[] BZip2(byte[] content)
    {
        using var squeezed = new MemoryStream();
        using (var bz2 = new BZip2OutputStream(squeezed, 9))
        {
            bz2.Write(content);
        }

        return squeezed.ToArray();
    }

    private static void WriteLocalHeader(Stream stream, ushort version, ushort code, byte[] content, byte[] encoded, byte[] name)
    {
        var header = new byte[checked(30 + name.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), NameFlags(name));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), code);
        WriteDosTimestamp(header.AsSpan(10));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14), Crc32(content));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), (uint)encoded.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(22), (uint)content.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(26), (ushort)name.Length);
        name.CopyTo(header.AsSpan(30));
        stream.Write(header);
        stream.Write(encoded);
    }

    private static void WriteCentralHeader(Stream stream, ushort version, ushort code, byte[] content, byte[] encoded, byte[] name, long localOffset)
    {
        var header = new byte[checked(46 + name.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), NameFlags(name));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), code);
        WriteDosTimestamp(header.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), Crc32(content));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)encoded.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)content.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), (ushort)name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(42), (uint)localOffset);
        name.CopyTo(header.AsSpan(46));
        stream.Write(header);
    }

    /// <summary>General-purpose flags for a hand-built header: bit 11 (UTF-8) when the
    /// name bytes are not pure ASCII, matching the standard writer; bit 3 (data
    /// descriptor) is never set because sizes are known before headers emit.</summary>
    private static ushort NameFlags(byte[] name) =>
        Array.Exists(name, static b => b >= 0x80) ? (ushort)0x0800 : (ushort)0;

    /// <summary>The fixed DOS timestamp (2024-01-01 UTC) as the little-endian time+date words.</summary>
    private static void WriteDosTimestamp(Span<byte> timeAndDate)
    {
        // 2024-01-01 00:00:00 → DOS time 0x0000, DOS date 0x5821 (year 44 offset, month 1, day 1).
        BinaryPrimitives.WriteUInt16LittleEndian(timeAndDate, 0x0000);
        BinaryPrimitives.WriteUInt16LittleEndian(timeAndDate.Slice(2), 0x5821);
    }

    /// <summary>CRC-32 (IEEE, reflected, polynomial 0xEDB88320) over the payload; the
    /// reference reader validates the same value on read. Internal so the orphan-hidden
    /// mutation (ticket #869) builds a consistent hidden header without duplicating it.</summary>
    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return ~crc;
    }

    /// <summary>
    /// A narrow non-seekable view over bounded owned memory: the standard writer sees
    /// <see cref="Stream.CanSeek"/> false and emits data descriptors with the signature.
    /// Not a generic stream-adapter framework (ticket #841 step 1): it delegates every
    /// operation to the owned inner buffer and forbids seeking and position reads.
    /// </summary>
    private sealed class NonSeekableMemoryStream(MemoryStream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("The non-seekable descriptor target is write-only.");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("The non-seekable descriptor target forbids seeking.");
        public override void SetLength(long value) => throw new NotSupportedException("The non-seekable descriptor target forbids resizing.");
        public override long Position
        {
            get => throw new NotSupportedException("The non-seekable descriptor target forbids position reads.");
            set => throw new NotSupportedException("The non-seekable descriptor target forbids seeking.");
        }
    }

    /// <summary>
    /// Deterministic seed-varying payload from an explicit stable recipe: SHA-256 chain
    /// over (caseKey, seed, entry name, block counter). No shared mutable Random state
    /// and no dependence on suite selection or generation order.
    /// </summary>
    private static byte[] GeneratePayload(string caseKey, int seed, ArchiveTestRecipeEntry entry)
    {
        if (entry.IsDirectory)
        {
            return [];
        }

        var bytes = new byte[entry.Length];
        var filled = 0;
        var counter = 0;
        while (filled < entry.Length)
        {
            var block = SHA256.HashData([
                .. Encoding.UTF8.GetBytes(caseKey),
                0x0a,
                .. Encoding.ASCII.GetBytes(seed.ToString(CultureInfo.InvariantCulture)),
                0x0a,
                .. Encoding.UTF8.GetBytes(entry.Name),
                0x0a,
                .. BitConverter.GetBytes(counter),
            ]);

            if (entry.PayloadPrefix is { Length: > 0 } prefix && filled == 0)
            {
                var prefixLength = Math.Min(prefix.Length, entry.Length);
                prefix.AsSpan()[..prefixLength].CopyTo(bytes);
                filled = prefixLength;
            }
            else
            {
                var copyLength = Math.Min(block.Length, entry.Length - filled);
                block.AsSpan()[..copyLength].CopyTo(bytes.AsSpan(filled));
                filled += copyLength;
            }

            counter = checked(counter + 1);
        }

        return bytes;
    }

    private static void ValidateRecipeEntryPath(ArchiveTestRecipeEntry recipeEntry, string caseKey)
    {
        if (recipeEntry.IsBoundedDeepName)
        {
            ValidateDeepPathBudget(caseKey, recipeEntry.Name);
        }
        else if (!recipeEntry.IsPolicyName)
        {
            ValidateSegmentBudget(caseKey, recipeEntry.Name, maxSegments: 2, "depth-2 entry path budget");
        }
    }

    /// <summary>Bounds opt-in deep recipe paths, including the 63/64 segment
    /// boundary pair. Destination profiles determine their own limits.</summary>
    internal static void ValidateDeepPathBudget(string caseKey, string name) =>
        ValidateSegmentBudget(caseKey, name, maxSegments: 64, "64-segment deep-path budget");

    private static void ValidateSegmentBudget(string caseKey, string name, int maxSegments, string budgetLabel)
    {
        var segments = name.TrimEnd('/').Split('/');
        if (segments.Length > maxSegments)
        {
            throw new InvalidDataException($"Archive Test case '{caseKey}' entry '{name}' exceeds the {budgetLabel}.");
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new InvalidDataException($"Archive Test case '{caseKey}' entry '{name}' has an empty or relative path segment.");
            }
        }
    }
}
