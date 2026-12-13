using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Xunit;
using Zipper.ArchiveTests;

namespace Zipper.Tests;

/// <summary>
/// Ticket #843 bounded resource cases: honest high compression, a declared-size lie
/// over tiny physical bytes, genuine depth-two Archive nesting, the #1606 depth-3
/// 4×4×4 fanout, and the exact 1,000-entry cap — plus at-limit and one-over budget
/// rejection. All reads are read-only; nothing here extracts to the filesystem.
/// </summary>
public class ArchiveResourceCaseTests : WorkingDirectoryTestBase
{
    private const string Oversized = "33554433";

    private static ArchiveFixtureArtifact BuildControl(string caseKey) =>
        ArchiveFixtureBuilder.BuildControl(caseKey, 42, CancellationToken.None);

    private static uint ReadUInt32(byte[] bytes, long offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)offset, 4));

    /// <summary>Builds a synthetic definition that never enters the catalog.</summary>
    private static ArchiveTestCaseDefinition Synthetic(string caseKey, ArchiveTestRecipe recipe) =>
        new(caseKey, 1, 1, "valid", [ArchiveTestCatalog.CompatibilitySuite], recipe);

    // ---- high-ratio-bounded ----

    [Fact]
    public void Build_HighRatioBounded_ExpandedBytesAreHonestAndRepeated()
    {
        var artifact = BuildControl("high-ratio-bounded");
        var entry = artifact.Layout.Entries[0];
        var content = artifact.Entries[0].Content;

        Assert.Equal(1024 * 1024, content.Length);
        Assert.Equal(1024 * 1024, (long)entry.UncompressedSize);
        Assert.All(content, byte_ => Assert.Equal((byte)0x41, byte_));

        // Honest sizes, high ratio: the physical Archive stays a tiny fraction of the
        // expanded content, and the declared sizes match the actual bytes.
        Assert.True(
            content.Length / artifact.ArchiveBytes.Length > 100,
            $"expected a high ratio, got {content.Length} expanded over {artifact.ArchiveBytes.Length} physical");
        Assert.True(artifact.ArchiveBytes.Length < 128 * 1024, "physical Archive must stay well under budget");
    }

    [Fact]
    public void Read_HighRatioBounded_ReferenceReaderReturnsExactContent()
    {
        var artifact = BuildControl("high-ratio-bounded");

        using var archive = new ZipArchive(new MemoryStream(artifact.ArchiveBytes), ZipArchiveMode.Read);
        using var stream = archive.GetEntry("hi-ratio.bin")!.Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        Assert.Equal(artifact.Entries[0].ContentSha256, Convert.ToHexStringLower(SHA256.HashData(copy.ToArray())));
    }

    // ---- declared-size-oversized ----

    [Fact]
    public void Build_DeclaredSizeOversized_DeclaresBeyondBudgetWithoutGrowingBytes()
    {
        var control = BuildControl("valid-deflate");
        var artifact = BuildControl("declared-size-oversized");
        var entry = artifact.Layout.Entries[0];

        // Both headers declare 32 MiB + 1 — beyond the expanded budget...
        Assert.Equal(
            32 * 1024 * 1024 + 1u,
            ReadUInt32(artifact.ArchiveBytes, entry.LocalHeaderOffset + 22));
        Assert.Equal(
            32 * 1024 * 1024 + 1u,
            ReadUInt32(artifact.ArchiveBytes, entry.CentralDirectoryOffset + 24));

        // ...while the physical bytes stay the control's tiny size: a pure declaration
        // lie that must never cause a proportional allocation.
        Assert.Equal(control.ArchiveBytes.Length, artifact.ArchiveBytes.Length);
        Assert.Equal(400, artifact.Entries[0].Content.Length);

        // The declared value is recorded separately from the actual content length.
        Assert.Equal(2, artifact.Mutations.Count);
        Assert.All(artifact.Mutations, mutation =>
        {
            Assert.Equal("declared-size-oversized", mutation.Code);
            Assert.Contains(Oversized, mutation.DeclaredValue, StringComparison.Ordinal);
            Assert.Contains("actual-content-length=400", mutation.DeclaredValue, StringComparison.Ordinal);
        });
    }

    // ---- declared-size-undersized ----

    [Fact]
    public void Build_DeclaredSizeUndersized_RewritesBothHeaderSizesWithoutMovingPayload()
    {
        const uint UndersizedBy = 16;
        var control = BuildControl("valid-deflate");
        var artifact = BuildControl("declared-size-undersized");
        var entry = control.Layout.Entries[0];
        Assert.True(entry.CompressedSize > UndersizedBy);
        Assert.True(entry.UncompressedSize > UndersizedBy);

        var declaredCompressedSize = entry.CompressedSize - UndersizedBy;
        var declaredUncompressedSize = entry.UncompressedSize - UndersizedBy;
        var declaredValue =
            $"declared-compressed-size={declaredCompressedSize} actual-compressed-size={entry.CompressedSize} " +
            $"declared-uncompressed-size={declaredUncompressedSize} actual-uncompressed-size={entry.UncompressedSize}";
        var expectedBytes = (byte[])control.ArchiveBytes.Clone();

        void WriteUInt32(long offset, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(expectedBytes.AsSpan((int)offset, 4), value);

        var localCompressedSizeOffset = entry.LocalHeaderOffset + 18;
        var localUncompressedSizeOffset = entry.LocalHeaderOffset + 22;
        var centralCompressedSizeOffset = entry.CentralDirectoryOffset + 20;
        var centralUncompressedSizeOffset = entry.CentralDirectoryOffset + 24;
        WriteUInt32(localCompressedSizeOffset, checked((uint)declaredCompressedSize));
        WriteUInt32(localUncompressedSizeOffset, checked((uint)declaredUncompressedSize));
        WriteUInt32(centralCompressedSizeOffset, checked((uint)declaredCompressedSize));
        WriteUInt32(centralUncompressedSizeOffset, checked((uint)declaredUncompressedSize));

        Assert.Equal(expectedBytes, artifact.ArchiveBytes);
        Assert.Equal(4, artifact.Mutations.Count);
        Assert.Collection(
            artifact.Mutations,
            mutation => Assert.Equal(localCompressedSizeOffset, mutation.Offset),
            mutation => Assert.Equal(localUncompressedSizeOffset, mutation.Offset),
            mutation => Assert.Equal(centralCompressedSizeOffset, mutation.Offset),
            mutation => Assert.Equal(centralUncompressedSizeOffset, mutation.Offset));
        Assert.All(artifact.Mutations, mutation =>
        {
            Assert.Equal("declared-size-undersized", mutation.Code);
            Assert.Equal("before-mutation", mutation.OffsetBasis);
            Assert.Equal(declaredValue, mutation.DeclaredValue);
            Assert.Equal(control.ArchiveBytes.Length, mutation.BeforeSize);
            Assert.Equal(control.ArchiveBytes.Length, mutation.AfterSize);
        });

        var mutatedLayout = ArchiveFixtureLayout.Read(artifact.ArchiveBytes);
        var mutatedEntry = Assert.Single(mutatedLayout.Entries);
        Assert.Equal(control.Layout.EocdOffset, mutatedLayout.EocdOffset);
        Assert.Equal(control.Layout.CentralDirectoryOffset, mutatedLayout.CentralDirectoryOffset);
        Assert.Equal(entry.LocalHeaderOffset, mutatedEntry.LocalHeaderOffset);
        Assert.Equal(entry.DataOffset, mutatedEntry.DataOffset);
        Assert.Equal(entry.CentralDirectoryOffset, mutatedEntry.CentralDirectoryOffset);
        Assert.Equal(
            control.ArchiveBytes.AsSpan((int)entry.DataOffset, (int)entry.CompressedSize).ToArray(),
            artifact.ArchiveBytes.AsSpan((int)entry.DataOffset, (int)entry.CompressedSize).ToArray());
    }

    [Theory]
    [InlineData(16u, 17u)]
    [InlineData(17u, 16u)]
    public void Apply_DeclaredSizeUndersized_RejectsSizeAtReductionBoundary(
        uint compressedSize, uint uncompressedSize)
    {
        var control = BuildControl("valid-deflate");
        var entry = control.Layout.Entries[0];
        var boundaryControl = control with
        {
            Layout = control.Layout with
            {
                Entries = [entry with { CompressedSize = compressedSize, UncompressedSize = uncompressedSize }],
            },
        };

        var error = Assert.Throws<InvalidOperationException>(
            () => ArchiveFixtureMutator.Apply(ArchiveTestMutationKind.DeclaredSizeUndersized, boundaryControl));

        Assert.Contains("must both exceed 16 bytes", error.Message, StringComparison.Ordinal);
    }

    // ---- nested-archives-depth-two ----

    [Fact]
    public void Build_NestedArchivesDepthTwo_InnerArchiveIsRealAndFinite()
    {
        var artifact = BuildControl("nested-archives-depth-two");
        var innerBytes = artifact.Entries[0].Content;

        using (var inner = new ZipArchive(new MemoryStream(innerBytes), ZipArchiveMode.Read))
        {
            Assert.Single(inner.Entries);
            using var stream = inner.GetEntry("inner.txt")!.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal("atc-nested-inner"u8.ToArray(), copy.ToArray());
        }

        // The outer Archive holds the inner Archive plus one plain sibling file.
        using var outer = new ZipArchive(new MemoryStream(artifact.ArchiveBytes), ZipArchiveMode.Read);
        Assert.Equal(2, outer.Entries.Count);
        Assert.NotNull(outer.GetEntry("inner.zip"));
        Assert.NotNull(outer.GetEntry("outer.txt"));
    }

    [Fact]
    public void Build_NestedArchivesDepthTwo_HasNoRecursiveReferenceOrThirdLevel()
    {
        var artifact = BuildControl("nested-archives-depth-two");

        // The inner Archive's single member is a regular file: depth two exactly, no
        // self-reference, no nested-nested Archive.
        using var inner = new ZipArchive(new MemoryStream(artifact.Entries[0].Content), ZipArchiveMode.Read);
        Assert.All(inner.Entries, entry => Assert.Equal("inner.txt", entry.Name));
    }

    // ---- nested-archives-cumulative-budget-boundary ----

    [Fact]
    public void Build_NestedCumulativeBoundary_AggregateReachesBudgetExactly()
    {
        var artifact = BuildControl("nested-archives-cumulative-budget-boundary");

        // Recursive expansion: outer content plus every nested expansion,
        // measured from the bytes (inner Archives parsed, not trusted).
        long nested = 0;
        long outerContent = 0;
        foreach (var entry in artifact.Entries)
        {
            outerContent += entry.Content.Length;
            if (entry.Name.EndsWith(".zip", StringComparison.Ordinal))
            {
                using var inner = new ZipArchive(new MemoryStream(entry.Content), ZipArchiveMode.Read);
                foreach (var innerEntry in inner.Entries)
                {
                    nested += innerEntry.Length;
                }
            }
        }

        Assert.Equal(ArchiveTestCaseSemantics.MaxExpandedBytesBudget, outerContent + nested);
        Assert.True(artifact.ArchiveBytes.Length <= ArchiveTestCaseSemantics.MaxArchivePhysicalBytes);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(99)]
    public void Build_NestedCumulativeBoundary_IsSeedIndependent(int seed)
    {
        var first = ArchiveFixtureBuilder.Build(ArchiveTestCatalog.GetCase("nested-archives-cumulative-budget-boundary"), 42, CancellationToken.None);
        var second = ArchiveFixtureBuilder.Build(ArchiveTestCatalog.GetCase("nested-archives-cumulative-budget-boundary"), seed, CancellationToken.None);

        Assert.Equal(first.ArchiveBytes, second.ArchiveBytes);
    }

    [Fact]
    public void Build_NestedCumulativeExceeded_ThrowsBeforePublication()
    {
        // One pad byte over the boundary bound. Build has no filesystem
        // output, so throwing here means GenerateAsync can never stage it:
        // rejection happens before destination publication by construction.
        // This recipe trips the upfront budget pre-check.
        var boundary = ArchiveTestCatalog.GetCase("nested-archives-cumulative-budget-boundary");
        var over = boundary with
        {
            Recipe = new ArchiveTestRecipe(
            [
                boundary.Recipe.Entries[0],
                boundary.Recipe.Entries[1],
                boundary.Recipe.Entries[2] with { Length = boundary.Recipe.Entries[2].Length + 1 },
            ]),
        };

        var error = Assert.Throws<InvalidDataException>(() =>
            ArchiveFixtureBuilder.Build(over, 42, CancellationToken.None));
        Assert.Contains("budget", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_NestedCumulativeBoundTooSmall_ThrowsBeforePublication()
    {
        // A pad bound below what the budget needs trips the builder's own
        // checked accounting even though the upfront pre-check passes.
        var boundary = ArchiveTestCatalog.GetCase("nested-archives-cumulative-budget-boundary");
        var tight = boundary with
        {
            Recipe = new ArchiveTestRecipe(
            [
                boundary.Recipe.Entries[0],
                boundary.Recipe.Entries[1],
                boundary.Recipe.Entries[2] with { Length = 1000 },
            ]),
        };

        var error = Assert.Throws<InvalidDataException>(() =>
            ArchiveFixtureBuilder.Build(tight, 42, CancellationToken.None));
        Assert.Contains("cumulative nested expansion", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(10L, 5L, 3L, 7L, 25L)]
    [InlineData(0L, 0L, 0L, 0L, 0L)]
    public void CumulativeNestedExpansion_SumsContentPlusNested(long contentA, long nestedA, long contentB, long nestedB, long expected)
    {
        Assert.Equal(expected, ArchiveFixtureBuilder.CumulativeNestedExpansion([(contentA, nestedA), (contentB, nestedB)]));
    }

    [Fact]
    public void CumulativeNestedExpansion_Overflow_ThrowsInsteadOfWrapping()
    {
        Assert.Throws<OverflowException>(() =>
            ArchiveFixtureBuilder.CumulativeNestedExpansion([(long.MaxValue, 0L), (1L, 0L)]));
    }

    // ---- nested-archives-fanout-depth-three ----

    private const int FanoutLeafExpandedBytes = 256 * 1024;
    private const int FanoutPhysicalOuterBudget = 128 * 1024;

    [Fact]
    public void Build_NestedFanoutDepthThree_WalksFourByFourByFourLeaves()
    {
        var artifact = BuildControl("nested-archives-fanout-depth-three");
        var leaf = new byte[FanoutLeafExpandedBytes];
        Array.Fill(leaf, (byte)0x41);
        var leafSha = Convert.ToHexStringLower(SHA256.HashData(leaf));

        Assert.Equal(4, artifact.Entries.Count);
        var layer2Names = artifact.Entries.Select(entry => entry.Name).ToArray();
        Assert.Equal(["layer2-0.zip", "layer2-1.zip", "layer2-2.zip", "layer2-3.zip"], layer2Names);
        AssertUnixHostMetadata(artifact.ArchiveBytes, artifact.Layout);
        var sampleLayer2 = artifact.Entries[0].Content;
        AssertUnixHostMetadata(sampleLayer2, ArchiveFixtureLayout.Read(sampleLayer2));
        var sampleLayer3 = ReadFirstMember(sampleLayer2);
        AssertUnixHostMetadata(sampleLayer3, ArchiveFixtureLayout.Read(sampleLayer3));

        var leafCount = 0;
        long recursive = 0;
        foreach (var layer2 in artifact.Entries)
        {
            recursive = checked(recursive + layer2.Content.Length);
            using var layer2Archive = new ZipArchive(new MemoryStream(layer2.Content), ZipArchiveMode.Read);
            Assert.Equal(4, layer2Archive.Entries.Count);
            foreach (var layer3Entry in layer2Archive.Entries)
            {
                Assert.StartsWith("layer3-", layer3Entry.Name, StringComparison.Ordinal);
                Assert.EndsWith(".zip", layer3Entry.Name, StringComparison.Ordinal);
                using var layer3Stream = layer3Entry.Open();
                using var layer3Copy = new MemoryStream();
                layer3Stream.CopyTo(layer3Copy);
                var layer3Bytes = layer3Copy.ToArray();
                recursive = checked(recursive + layer3Bytes.Length);
                using var layer3Archive = new ZipArchive(new MemoryStream(layer3Bytes), ZipArchiveMode.Read);
                Assert.Equal(4, layer3Archive.Entries.Count);
                foreach (var leafEntry in layer3Archive.Entries)
                {
                    Assert.StartsWith("leaf-", leafEntry.Name, StringComparison.Ordinal);
                    using var leafStream = leafEntry.Open();
                    using var leafCopy = new MemoryStream();
                    leafStream.CopyTo(leafCopy);
                    Assert.Equal(leaf, leafCopy.ToArray());
                    recursive = checked(recursive + leafCopy.Length);
                    leafCount++;
                }
            }
        }

        Assert.Equal(64, leafCount);
        Assert.All(artifact.Entries, entry => Assert.Equal(leafSha, Convert.ToHexStringLower(SHA256.HashData(
            ReadNestedLeaf(entry.Content)))));
        Assert.True(recursive <= ArchiveTestCaseSemantics.MaxExpandedBytesBudget, $"recursive expansion {recursive}");
        Assert.True(artifact.ArchiveBytes.Length <= FanoutPhysicalOuterBudget, $"physical {artifact.ArchiveBytes.Length}");
        Assert.True(artifact.ArchiveBytes.Length <= ArchiveTestCaseSemantics.MaxArchivePhysicalBytes);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(99)]
    public void Build_NestedFanoutDepthThree_BytesAreIdenticalAcrossSeeds(int seed)
    {
        var first = ArchiveFixtureBuilder.Build(ArchiveTestCatalog.GetCase("nested-archives-fanout-depth-three"), 42, CancellationToken.None);
        var second = ArchiveFixtureBuilder.Build(ArchiveTestCatalog.GetCase("nested-archives-fanout-depth-three"), seed, CancellationToken.None);

        Assert.Equal(first.ArchiveBytes, second.ArchiveBytes);
        Assert.Equal(first.ArchiveSha256, second.ArchiveSha256);
    }

    [Fact]
    public void Build_NestedFanoutWrongOuterCount_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("nested-archives-fanout-depth-three");
        var shortRecipe = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                catalog.Recipe.Entries[1],
                catalog.Recipe.Entries[2],
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(shortRecipe, 42, CancellationToken.None));
        Assert.Contains("nested fanout", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_NestedFanoutMismatchedLeafLength_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("nested-archives-fanout-depth-three");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                catalog.Recipe.Entries[1],
                catalog.Recipe.Entries[2],
                catalog.Recipe.Entries[3] with { Length = catalog.Recipe.Entries[0].Length + 1 },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("nested fanout", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_NestedFanoutOverBudget_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("nested-archives-fanout-depth-three");
        var over = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0] with { Length = 1024 * 1024 },
                catalog.Recipe.Entries[1] with { Length = 1024 * 1024 },
                catalog.Recipe.Entries[2] with { Length = 1024 * 1024 },
                catalog.Recipe.Entries[3] with { Length = 1024 * 1024 },
            ]),
        };

        var error = Assert.Throws<InvalidDataException>(() =>
            ArchiveFixtureBuilder.Build(over, 42, CancellationToken.None));
        Assert.Contains("budget", error.Message, StringComparison.Ordinal);
    }

    private static void AssertUnixHostMetadata(byte[] archiveBytes, ArchiveFixtureLayout layout)
    {
        foreach (var entry in layout.Entries)
        {
            Assert.Equal(3, BinaryPrimitives.ReadUInt16LittleEndian(archiveBytes.AsSpan((int)entry.CentralDirectoryOffset + 4, 2)) >> 8);
            Assert.Equal(0x81A4_0000u, BinaryPrimitives.ReadUInt32LittleEndian(archiveBytes.AsSpan((int)entry.CentralDirectoryOffset + 38, 4)));
        }
    }

    private static byte[] ReadFirstMember(byte[] archiveBytes)
    {
        using var archive = new ZipArchive(new MemoryStream(archiveBytes), ZipArchiveMode.Read);
        using var stream = archive.Entries[0].Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static byte[] ReadNestedLeaf(byte[] layer2Bytes)
    {
        using var layer2 = new ZipArchive(new MemoryStream(layer2Bytes), ZipArchiveMode.Read);
        using var layer3Stream = layer2.Entries[0].Open();
        using var layer3Copy = new MemoryStream();
        layer3Stream.CopyTo(layer3Copy);
        using var layer3 = new ZipArchive(new MemoryStream(layer3Copy.ToArray()), ZipArchiveMode.Read);
        using var leafStream = layer3.Entries[0].Open();
        using var leafCopy = new MemoryStream();
        leafStream.CopyTo(leafCopy);
        return leafCopy.ToArray();
    }

    // ---- zip-bomb-quoted-overlap-deflate ----

    private const int QuotedOverlapEntryCount = 32;
    private const int QuotedOverlapKernelBytes = 512 * 1024;
    private const int QuotedOverlapPhysicalBudget = 128 * 1024;

    [Fact]
    public void Build_QuotedOverlapDeflate_ChainsDistinctHeadersOntoOneKernel()
    {
        var artifact = BuildControl("zip-bomb-quoted-overlap-deflate");
        var kernel = new byte[QuotedOverlapKernelBytes];
        Array.Fill(kernel, (byte)0x41);

        Assert.Equal(QuotedOverlapEntryCount, artifact.Layout.EntryCount);
        Assert.Equal(QuotedOverlapEntryCount, artifact.Entries.Count);
        Assert.Equal(
            QuotedOverlapEntryCount,
            artifact.Layout.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            QuotedOverlapEntryCount,
            artifact.Layout.Entries.Select(entry => entry.LocalHeaderOffset).Distinct().Count());
        Assert.All(artifact.Layout.Entries, entry => Assert.Equal((ushort)8, entry.Method));

        var kernelEnd = artifact.Layout.Entries[^1].DataOffset + artifact.Layout.Entries[^1].CompressedSize;
        long previousComp = long.MaxValue;
        long previousUncomp = long.MaxValue;
        for (var index = 0; index < QuotedOverlapEntryCount; index++)
        {
            var entry = artifact.Layout.Entries[index];
            Assert.Equal($"f-{index:000}.bin", entry.Name);
            Assert.True(entry.CompressedSize < previousComp);
            Assert.True(entry.UncompressedSize < previousUncomp);
            previousComp = entry.CompressedSize;
            previousUncomp = entry.UncompressedSize;
            Assert.Equal(kernelEnd, entry.DataOffset + entry.CompressedSize);
            if (index == QuotedOverlapEntryCount - 1)
            {
                continue;
            }

            var quote = artifact.ArchiveBytes.AsSpan((int)entry.DataOffset, 5);
            Assert.Equal(0, quote[0]);
            var quotedLen = BinaryPrimitives.ReadUInt16LittleEndian(quote.Slice(1, 2));
            var quotedNlen = BinaryPrimitives.ReadUInt16LittleEndian(quote.Slice(3, 2));
            Assert.Equal((ushort)~quotedLen, quotedNlen);
            Assert.Equal(artifact.Layout.Entries[index + 1].LocalHeaderOffset, entry.DataOffset + 5);
            Assert.Equal(
                5,
                artifact.Layout.Entries[index + 1].LocalHeaderOffset
                    - (entry.LocalHeaderOffset + 30 + entry.LocalNameLength));
            Assert.Equal(
                (uint)(30 + artifact.Layout.Entries[index + 1].LocalNameLength),
                quotedLen);
        }

        using var archive = new ZipArchive(new MemoryStream(artifact.ArchiveBytes), ZipArchiveMode.Read);
        Assert.Equal(QuotedOverlapEntryCount, archive.Entries.Count);
        for (var index = 0; index < QuotedOverlapEntryCount; index++)
        {
            using var stream = archive.Entries[index].Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(artifact.Entries[index].Content, copy.ToArray());
            Assert.Equal(
                artifact.Entries[index].ContentSha256,
                Convert.ToHexStringLower(SHA256.HashData(copy.ToArray())));
            Assert.True(copy.ToArray().AsSpan().EndsWith(kernel));
        }

        var expanded = artifact.Entries.Sum(entry => (long)entry.Content.Length);
        Assert.True(expanded <= ArchiveTestCaseSemantics.MaxExpandedBytesBudget);
        Assert.True(artifact.ArchiveBytes.Length <= QuotedOverlapPhysicalBudget, $"physical {artifact.ArchiveBytes.Length}");
        Assert.True(expanded / artifact.ArchiveBytes.Length > 100);
    }

    [Fact]
    public void Build_QuotedOverlapDeflate_AllowsOverlapRejectionOnStrictReaders()
    {
        var definition = ArchiveTestCatalog.GetCase("zip-bomb-quoted-overlap-deflate");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);
        var expectationFile = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);
        var read = Assert.Single(
            expectationFile.Expectations,
            expectation => expectation.Profile == "strict" && expectation.Operation == "read-entry");
        Assert.Contains("read-entry-content-matches", read.AllowedOutcomes);
        Assert.Contains("read-entry-fails", read.AllowedOutcomes);
        Assert.Contains("no-partial-writes", read.Invariants);
        Assert.All(
            expectationFile.Expectations,
            expectation => Assert.Contains("no-partial-writes", expectation.Invariants));
    }

    [Fact]
    public void Build_QuotedOverlapOneEntry_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-quoted-overlap-deflate");
        var shortRecipe = catalog with
        {
            Recipe = new ArchiveTestRecipe([catalog.Recipe.Entries[0]]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(shortRecipe, 42, CancellationToken.None));
        Assert.Contains("quoted-overlap DEFLATE", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_QuotedOverlapMixedCodec_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-quoted-overlap-deflate");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                catalog.Recipe.Entries[1] with { PayloadCodec = "stored" },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("quoted-overlap DEFLATE", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_QuotedOverlapDirectoryMember_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-quoted-overlap-deflate");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                ArchiveTestRecipeEntry.Directory("quoted-dir/") with
                {
                    PayloadCodec = "deflate",
                    Length = catalog.Recipe.Entries[0].Length,
                },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("quoted-overlap DEFLATE", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_QuotedOverlapOverBudget_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-quoted-overlap-deflate");
        var over = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                .. Enumerable.Range(0, 32)
                    .Select(index => ArchiveTestRecipeEntry.File($"f-{index:000}.bin", 1024 * 1024, "deflate")),
            ]),
        };

        var error = Assert.Throws<InvalidDataException>(() =>
            ArchiveFixtureBuilder.Build(over, 42, CancellationToken.None));
        Assert.Contains($"{ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget", error.Message, StringComparison.Ordinal);
    }

    // ---- zip-bomb-zip64-quoted-overlap ----

    private const int Zip64QuotedOverlapEntryCount = 16;
    private const int Zip64QuotedOverlapKernelBytes = 1024 * 1024;
    private const int Zip64QuotedOverlapPhysicalBudget = 128 * 1024;
    private const ushort Zip64QuotedOverlapVersion = 45;
    private const int Zip64QuotedOverlapLocalExtraLength = 20;
    private const int Zip64QuotedOverlapCentralExtraLength = 28;

    [Fact]
    public void Build_Zip64QuotedOverlap_ChainsZip64HeadersOntoOneKernel()
    {
        var artifact = BuildControl("zip-bomb-zip64-quoted-overlap");
        var kernel = new byte[Zip64QuotedOverlapKernelBytes];
        Array.Fill(kernel, (byte)0x41);

        Assert.Equal(Zip64QuotedOverlapEntryCount, artifact.Layout.EntryCount);
        Assert.Equal(Zip64QuotedOverlapEntryCount, artifact.Entries.Count);
        Assert.Equal(
            Zip64QuotedOverlapEntryCount,
            artifact.Layout.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            Zip64QuotedOverlapEntryCount,
            artifact.Layout.Entries.Select(entry => entry.LocalHeaderOffset).Distinct().Count());
        Assert.All(artifact.Layout.Entries, entry =>
        {
            Assert.Equal((ushort)8, entry.Method);
            Assert.Equal(Zip64QuotedOverlapLocalExtraLength, entry.LocalExtraLength);
            Assert.Equal(Zip64QuotedOverlapCentralExtraLength, entry.CentralExtraLength);
            Assert.Equal(
                ArchiveFixtureLayout.Zip64ExtraFieldId,
                BinaryPrimitives.ReadUInt16LittleEndian(
                    artifact.ArchiveBytes.AsSpan((int)entry.LocalHeaderOffset + 30 + entry.LocalNameLength, 2)));
            Assert.Equal(
                Zip64QuotedOverlapVersion,
                BinaryPrimitives.ReadUInt16LittleEndian(
                    artifact.ArchiveBytes.AsSpan((int)entry.LocalHeaderOffset + 4, 2)));
            Assert.Equal(
                ArchiveFixtureLayout.Zip64SizeSentinel,
                BinaryPrimitives.ReadUInt32LittleEndian(
                    artifact.ArchiveBytes.AsSpan((int)entry.LocalHeaderOffset + 18, 4)));
            Assert.Equal(
                ArchiveFixtureLayout.Zip64SizeSentinel,
                BinaryPrimitives.ReadUInt32LittleEndian(
                    artifact.ArchiveBytes.AsSpan((int)entry.LocalHeaderOffset + 22, 4)));
        });

        Assert.Equal(
            ArchiveFixtureLayout.Zip64LocatorSignature,
            BinaryPrimitives.ReadUInt32LittleEndian(
                artifact.ArchiveBytes.AsSpan((int)artifact.Layout.EocdOffset - 20, 4)));
        Assert.Equal(
            ArchiveFixtureLayout.Zip64EocdSignature,
            BinaryPrimitives.ReadUInt32LittleEndian(
                artifact.ArchiveBytes.AsSpan((int)artifact.Layout.EocdOffset - 76, 4)));

        var kernelEnd = artifact.Layout.Entries[^1].DataOffset + artifact.Layout.Entries[^1].CompressedSize;
        Assert.Equal(artifact.Layout.CentralDirectoryOffset, kernelEnd);
        long previousComp = long.MaxValue;
        long previousUncomp = long.MaxValue;
        for (var index = 0; index < Zip64QuotedOverlapEntryCount; index++)
        {
            var entry = artifact.Layout.Entries[index];
            Assert.Equal($"z64-{index:000}.bin", entry.Name);
            Assert.True(entry.CompressedSize < previousComp);
            Assert.True(entry.UncompressedSize < previousUncomp);
            previousComp = entry.CompressedSize;
            previousUncomp = entry.UncompressedSize;
            Assert.Equal(kernelEnd, entry.DataOffset + entry.CompressedSize);
            if (index == Zip64QuotedOverlapEntryCount - 1)
            {
                continue;
            }

            var quote = artifact.ArchiveBytes.AsSpan((int)entry.DataOffset, 5);
            Assert.Equal(0, quote[0]);
            var quotedLen = BinaryPrimitives.ReadUInt16LittleEndian(quote.Slice(1, 2));
            var quotedNlen = BinaryPrimitives.ReadUInt16LittleEndian(quote.Slice(3, 2));
            Assert.Equal((ushort)~quotedLen, quotedNlen);
            Assert.Equal(artifact.Layout.Entries[index + 1].LocalHeaderOffset, entry.DataOffset + 5);
            Assert.Equal(
                30 + artifact.Layout.Entries[index + 1].LocalNameLength
                    + artifact.Layout.Entries[index + 1].LocalExtraLength,
                quotedLen);
        }

        using var archive = new ZipArchive(new MemoryStream(artifact.ArchiveBytes), ZipArchiveMode.Read);
        Assert.Equal(Zip64QuotedOverlapEntryCount, archive.Entries.Count);
        for (var index = 0; index < Zip64QuotedOverlapEntryCount; index++)
        {
            using var stream = archive.Entries[index].Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.Equal(artifact.Entries[index].Content, copy.ToArray());
            Assert.Equal(
                artifact.Entries[index].ContentSha256,
                Convert.ToHexStringLower(SHA256.HashData(copy.ToArray())));
            Assert.True(copy.ToArray().AsSpan().EndsWith(kernel));
        }

        var expanded = artifact.Entries.Sum(entry => (long)entry.Content.Length);
        Assert.True(expanded <= ArchiveTestCaseSemantics.MaxExpandedBytesBudget);
        Assert.True(artifact.ArchiveBytes.Length <= Zip64QuotedOverlapPhysicalBudget, $"physical {artifact.ArchiveBytes.Length}");
        Assert.True(expanded / artifact.ArchiveBytes.Length > 100);
    }

    [Fact]
    public void Build_Zip64QuotedOverlap_AllowsOverlapRejectionOnStrictReaders()
    {
        var definition = ArchiveTestCatalog.GetCase("zip-bomb-zip64-quoted-overlap");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);
        var expectationFile = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);
        var read = Assert.Single(
            expectationFile.Expectations,
            expectation => expectation.Profile == "strict" && expectation.Operation == "read-entry");
        Assert.Contains("read-entry-content-matches", read.AllowedOutcomes);
        Assert.Contains("read-entry-fails", read.AllowedOutcomes);
        Assert.Contains("no-partial-writes", read.Invariants);
        Assert.All(
            expectationFile.Expectations,
            expectation => Assert.Contains("no-partial-writes", expectation.Invariants));
    }

    [Fact]
    public void Build_Zip64QuotedOverlapOneEntry_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-zip64-quoted-overlap");
        var shortRecipe = catalog with
        {
            Recipe = new ArchiveTestRecipe([catalog.Recipe.Entries[0]]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(shortRecipe, 42, CancellationToken.None));
        Assert.Contains("Zip64 quoted-overlap", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_Zip64QuotedOverlapMixedCodec_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-zip64-quoted-overlap");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                catalog.Recipe.Entries[1] with { PayloadCodec = "stored" },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("Zip64 quoted-overlap", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_Zip64QuotedOverlapDirectoryMember_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-zip64-quoted-overlap");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                ArchiveTestRecipeEntry.Directory("zip64-quoted-dir/") with
                {
                    PayloadCodec = "deflate",
                    Length = catalog.Recipe.Entries[0].Length,
                },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("Zip64 quoted-overlap", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_Zip64QuotedOverlapOverBudget_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-zip64-quoted-overlap");
        var over = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                .. Enumerable.Range(0, 16)
                    .Select(index => ArchiveTestRecipeEntry.File($"z64-{index:000}.bin", 2 * 1024 * 1024, "deflate")),
            ]),
        };

        var error = Assert.Throws<InvalidDataException>(() =>
            ArchiveFixtureBuilder.Build(over, 42, CancellationToken.None));
        Assert.Contains($"{ArchiveTestCaseSemantics.MaxExpandedBytesBudget}-byte budget", error.Message, StringComparison.Ordinal);
    }

    // ---- zip-bomb-extra-field-overlap-bzip2 ----

    private const int ExtraFieldOverlapEntryCount = 16;
    private const int ExtraFieldOverlapLeafBytes = 1024 * 1024;
    private const int ExtraFieldOverlapPhysicalBudget = 64 * 1024;
    private const ushort QuotedExtraFieldHeaderId = 0xFFFF;

    [Fact]
    public void Build_ExtraFieldOverlapBzip2_SharesOneStreamAcrossDistinctLocalHeaders()
    {
        var artifact = BuildControl("zip-bomb-extra-field-overlap-bzip2");
        var expected = new byte[ExtraFieldOverlapLeafBytes];
        Array.Fill(expected, (byte)0x41);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(expected));

        Assert.Equal(ExtraFieldOverlapEntryCount, artifact.Layout.EntryCount);
        Assert.Equal(ExtraFieldOverlapEntryCount, artifact.Entries.Count);
        Assert.Equal(
            ExtraFieldOverlapEntryCount,
            artifact.Layout.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            ExtraFieldOverlapEntryCount,
            artifact.Layout.Entries.Select(entry => entry.LocalHeaderOffset).Distinct().Count());
        Assert.Single(artifact.Layout.Entries.Select(entry => entry.DataOffset).Distinct());
        Assert.All(artifact.Layout.Entries, entry =>
        {
            Assert.Equal((ushort)12, entry.Method);
            Assert.Equal((uint)ExtraFieldOverlapLeafBytes, entry.UncompressedSize);
            Assert.Equal(expectedSha, Convert.ToHexStringLower(SHA256.HashData(
                artifact.Entries[entry.Ordinal].Content)));
        });

        var payloadOffset = artifact.Layout.Entries[0].DataOffset;
        for (var index = 0; index < ExtraFieldOverlapEntryCount; index++)
        {
            var entry = artifact.Layout.Entries[index];
            Assert.Equal(payloadOffset, entry.DataOffset);
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(
                artifact.ArchiveBytes.AsSpan((int)entry.LocalHeaderOffset + 28, 2));
            if (index == ExtraFieldOverlapEntryCount - 1)
            {
                Assert.Equal(0, extraLen);
                continue;
            }

            var headerId = BinaryPrimitives.ReadUInt16LittleEndian(
                artifact.ArchiveBytes.AsSpan((int)entry.LocalHeaderOffset + 30 + entry.LocalNameLength, 2));
            var extraDataSize = BinaryPrimitives.ReadUInt16LittleEndian(
                artifact.ArchiveBytes.AsSpan((int)entry.LocalHeaderOffset + 30 + entry.LocalNameLength + 2, 2));
            var spanToPayload = payloadOffset - (entry.LocalHeaderOffset + 30 + entry.LocalNameLength + 4);
            Assert.Equal(QuotedExtraFieldHeaderId, headerId);
            Assert.Equal(spanToPayload, extraDataSize);
            Assert.Equal(4 + spanToPayload, extraLen);
            Assert.True(extraLen <= ushort.MaxValue);
        }

        using var source = new MemoryStream(
            artifact.ArchiveBytes,
            (int)payloadOffset,
            (int)artifact.Layout.Entries[0].CompressedSize,
            writable: false);
        using var bz2 = new ICSharpCode.SharpZipLib.BZip2.BZip2InputStream(source);
        using var inflated = new MemoryStream();
        bz2.CopyTo(inflated);
        Assert.Equal(expected, inflated.ToArray());
        Assert.True(artifact.ArchiveBytes.Length <= ExtraFieldOverlapPhysicalBudget, $"physical {artifact.ArchiveBytes.Length}");
        Assert.True(
            artifact.Entries.Sum(entry => (long)entry.Content.Length) <= ArchiveTestCaseSemantics.MaxExpandedBytesBudget);
    }

    [Fact]
    public void Build_ExtraFieldOverlapBzip2_AllowsOverlapRejectionOnFullCodecReaders()
    {
        var definition = ArchiveTestCatalog.GetCase("zip-bomb-extra-field-overlap-bzip2");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);
        var expectationFile = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);
        var readFull = Assert.Single(
            expectationFile.Expectations,
            expectation => expectation.Profile == "full-codec" && expectation.Operation == "read-entry");
        Assert.Contains("read-entry-content-matches", readFull.AllowedOutcomes);
        Assert.Contains("read-entry-fails", readFull.AllowedOutcomes);
        var readUnsupported = Assert.Single(
            expectationFile.Expectations,
            expectation => expectation.Profile == "unsupported-reader" && expectation.Operation == "read-entry");
        Assert.Equal(["unsupported-method-rejected"], readUnsupported.AllowedOutcomes);
    }

    [Fact]
    public void Build_ExtraFieldOverlapOneEntry_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-extra-field-overlap-bzip2");
        var shortRecipe = catalog with
        {
            Recipe = new ArchiveTestRecipe([catalog.Recipe.Entries[0]]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(shortRecipe, 42, CancellationToken.None));
        Assert.Contains("extra-field BZip2 overlap", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ExtraFieldOverlapDirectoryMember_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-extra-field-overlap-bzip2");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                ArchiveTestRecipeEntry.Directory("overlap-dir/") with
                {
                    PayloadCodec = "bzip2",
                    Length = catalog.Recipe.Entries[0].Length,
                },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("extra-field BZip2 overlap", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ExtraFieldOverlapMixedCodec_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-extra-field-overlap-bzip2");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                catalog.Recipe.Entries[1] with { PayloadCodec = "deflate" },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("extra-field BZip2 overlap", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ExtraFieldOverlapMismatchedLength_ThrowsBeforePublication()
    {
        var catalog = ArchiveTestCatalog.GetCase("zip-bomb-extra-field-overlap-bzip2");
        var mixed = catalog with
        {
            Recipe = new ArchiveTestRecipe(
            [
                catalog.Recipe.Entries[0],
                catalog.Recipe.Entries[1] with { Length = catalog.Recipe.Entries[0].Length + 1 },
            ]),
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ArchiveFixtureBuilder.Build(mixed, 42, CancellationToken.None));
        Assert.Contains("extra-field BZip2 overlap", error.Message, StringComparison.Ordinal);
    }

    // ---- many-small-entries ----

    [Fact]
    public void Build_ManySmallEntries_IsExactlyAtTheEntryCap()
    {
        var artifact = BuildControl("many-small-entries");

        Assert.Equal(ArchiveTestCaseSemantics.MaxEntries, artifact.Layout.EntryCount);
        Assert.Equal(
            Enumerable.Range(0, ArchiveTestCaseSemantics.MaxEntries),
            artifact.Layout.Entries.Select(entry => entry.Ordinal));
        Assert.Equal(
            artifact.Layout.EntryCount,
            artifact.Layout.Entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count());

        // The small members carry distinct deterministic content (SHA chain over the
        // distinct names): spot-check first vs last.
        Assert.NotEqual(artifact.Entries[0].ContentSha256, artifact.Entries[^1].ContentSha256);
    }

    [Fact]
    public async Task GenerateAsync_ManySmallEntries_SidecarStaysWithinBudget()
    {
        var result = await ArchiveTestSuiteGenerator.GenerateAsync(
            ArchiveTestRequest.Create(["many-small-entries"], 42, Path.Combine(TempDir, "many")),
            CancellationToken.None);

        var jsonPath = Directory.GetFiles(result.PublishedDirectory, "*.json").Single();
        var jsonLength = new FileInfo(jsonPath).Length;
        Assert.True(jsonLength <= ArchiveTestRequest.MaxSidecarBytes, $"sidecar is {jsonLength} bytes");

        var testCase = ArchiveTestJson.Parse(await File.ReadAllBytesAsync(jsonPath));
        Assert.Equal(ArchiveTestCaseSemantics.MaxEntries, testCase.Entries.Count);
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    // ---- at-limit and one-over budget rejection ----

    [Fact]
    public void Build_EntriesOneOverCap_ThrowsDescriptively()
    {
        var recipe = new ArchiveTestRecipe(
        [
            .. Enumerable.Range(0, ArchiveTestCaseSemantics.MaxEntries + 1)
                .Select(index => ArchiveTestRecipeEntry.File($"over-{index:0000}.txt", 4, "stored")),
        ]);

        var ex = Assert.Throws<InvalidDataException>(
            () => ArchiveFixtureBuilder.Build(Synthetic("synthetic-over-entries", recipe), 42, CancellationToken.None));
        Assert.Contains($"{ArchiveTestCaseSemantics.MaxEntries}-entry budget", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_PhysicalBytesOneOver_ThrowsDescriptively()
    {
        var recipe = new ArchiveTestRecipe(
        [
            ArchiveTestRecipeEntry.File(
                "big.bin", (int)ArchiveTestCaseSemantics.MaxArchivePhysicalBytes + 1, "stored"),
        ]);

        var ex = Assert.Throws<InvalidDataException>(
            () => ArchiveFixtureBuilder.Build(Synthetic("synthetic-over-physical", recipe), 42, CancellationToken.None));
        Assert.Contains("physical Archive budget", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ExpandedBytesOneOver_ThrowsDescriptively()
    {
        var recipe = new ArchiveTestRecipe(
        [
            ArchiveTestRecipeEntry.File(
                "wide.bin", (int)ArchiveTestCaseSemantics.MaxExpandedBytesBudget + 1, "stored"),
        ]);

        var ex = Assert.Throws<InvalidDataException>(
            () => ArchiveFixtureBuilder.Build(Synthetic("synthetic-over-expanded", recipe), 42, CancellationToken.None));
        Assert.Contains("expanded budget", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_ExpandedBytesSumOneOver_ThrowsDescriptively()
    {
        // Individually legal members whose cumulative expanded content exceeds the
        // budget: the checked sum must reject before any payload is generated.
        const int meg = 1024 * 1024;
        var recipe = new ArchiveTestRecipe(
        [
            .. Enumerable.Range(0, 33)
                .Select(index => ArchiveTestRecipeEntry.File($"sum-{index:00}.bin", meg, "stored")),
        ]);

        var ex = Assert.Throws<InvalidDataException>(
            () => ArchiveFixtureBuilder.Build(Synthetic("synthetic-over-expanded-sum", recipe), 42, CancellationToken.None));
        Assert.Contains("expanded budget", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_SameCasesDifferentOrder_ProduceIdenticalFixtureIds()
    {
        var forward = await ArchiveTestSuiteGenerator.GenerateAsync(
            ArchiveTestRequest.Create(["high-ratio-bounded", "nested-archives-depth-two"], 42, Path.Combine(TempDir, "fwd")),
            CancellationToken.None);
        var backward = await ArchiveTestSuiteGenerator.GenerateAsync(
            ArchiveTestRequest.Create(["nested-archives-depth-two", "high-ratio-bounded"], 42, Path.Combine(TempDir, "bwd")),
            CancellationToken.None);

        // Selection order never changes a case's bytes or Fixture ID (REQ-210).
        Assert.Equal(
            forward.FixtureIds.Order(StringComparer.Ordinal),
            backward.FixtureIds.Order(StringComparer.Ordinal));
        foreach (var fixtureId in forward.FixtureIds)
        {
            Assert.True(File.Exists(Path.Combine(backward.PublishedDirectory, fixtureId + ".zip")));
        }
    }
}
