using System.Buffers.Binary;
using System.Text;
using Xunit;
using Zipper.ArchiveTests;

namespace Zipper.Tests;

public class ArchiveFixtureLayoutTests
{
    private static byte[] BuildSingleStoredEntry(int length)
    {
        var definition = new ArchiveTestCaseDefinition(
            "layout-control", 1, 1, "valid", ["smoke"],
            new ArchiveTestRecipe([ArchiveTestRecipeEntry.File("a.txt", length, "stored")]));
        return ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None).ArchiveBytes;
    }

    [Fact]
    public void Read_SingleStoredControl_CapturesExactOffsets()
    {
        var archive = BuildSingleStoredEntry(40);
        var layout = ArchiveFixtureLayout.Read(archive);

        var entry = Assert.Single(layout.Entries);
        Assert.Equal(0, entry.LocalHeaderOffset);
        Assert.Equal("a.txt", entry.Name);
        Assert.Equal("612e747874", entry.NameHex);
        Assert.Equal((ushort)0, entry.Method);
        Assert.False(entry.HasDataDescriptor);

        // Independent raw-byte inspection, not the reader's own fields.
        Assert.Equal(0x04034b50u, BinaryPrimitives.ReadUInt32LittleEndian(archive));
        Assert.Equal(20u, BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(4))); // version needed 2.0, flags 0
        Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(8))); // method
        Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(18))); // uncompressed
        Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(22))); // compressed
        Assert.Equal("a.txt", Encoding.UTF8.GetString(archive.AsSpan(30, 5))); // local name field

        Assert.Equal(30 + "a.txt".Length, entry.DataOffset);

        Assert.Equal(0x02014b50u, BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan((int)entry.CentralDirectoryOffset)));
        Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan((int)layout.EocdOffset)));
        Assert.Equal(layout.EocdOffset, layout.CentralDirectoryOffset + layout.CentralDirectorySize);
        Assert.Equal(archive.Length, layout.TotalBytes);
        Assert.Equal(archive.Length, layout.EocdOffset + 22);
    }

    [Fact]
    public void Read_RecordsCrcAndSizesFromCentralHeader()
    {
        var archive = BuildSingleStoredEntry(40);
        var layout = ArchiveFixtureLayout.Read(archive);
        var entry = Assert.Single(layout.Entries);

        // CRC-32 and sizes come straight from the central header the standard writer emitted.
        Assert.Equal(
            BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan((int)entry.CentralDirectoryOffset + 16)),
            entry.Crc32);
        Assert.Equal((uint)40, entry.UncompressedSize);
        Assert.Equal((uint)40, entry.CompressedSize);

        // Local header duplicates the sizes for a seekable stored write (no descriptor).
        Assert.Equal(entry.Crc32, BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(14)));
        Assert.Equal((uint)40, BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(18)));
    }

    [Fact]
    public void Read_TruncatedArchive_ThrowsDescriptively()
    {
        var archive = BuildSingleStoredEntry(40);

        var error = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive[..^1]));

        Assert.Contains("EOCD", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_ShortGarbageBytes_ThrowsDescriptively()
    {
        var garbage = new byte[10];

        var error = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(garbage));

        Assert.Contains("too small", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_FlippedEocdSignature_ThrowsDescriptively()
    {
        var archive = BuildSingleStoredEntry(40);
        archive[^22] = 0x00; // break the EOCD signature

        var error = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));

        Assert.Contains("0x06054b50", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_FlippedCentralSignature_ThrowsDescriptively()
    {
        var archive = BuildSingleStoredEntry(40);
        var layout = ArchiveFixtureLayout.Read(archive);
        archive[(int)layout.CentralDirectoryOffset] = 0x00;

        var error = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));

        Assert.Contains("0x02014b50", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_FlippedLocalSignature_ThrowsDescriptively()
    {
        var archive = BuildSingleStoredEntry(40);
        archive[0] = 0x00;

        var error = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));

        Assert.Contains("0x04034b50", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_LocalCentralNameMismatch_ThrowsByDefault()
    {
        var archive = BuildSingleStoredEntry(40);
        archive[30] = (byte)'b';

        var error = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));

        Assert.Contains("name mismatch between local and central headers", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_DivergentNamesWithUnicodePath_ValidatesEachHeaderCrc()
    {
        var (archive, _, _) = BuildDivergentUnicodePathArchive();

        var layout = ArchiveFixtureLayout.Read(archive, allowLocalCentralNameDivergence: true);

        var entry = Assert.Single(layout.Entries);
        Assert.Equal("§ab.txt", entry.Name);
        Assert.Equal("819861622e747874", entry.LocalNameHex);
        Assert.Equal("c2a761622e747874", entry.NameHex);
        Assert.Equal("c2a761622e747874", entry.UnicodePathNameHex);
    }

    [Fact]
    public void Read_DivergentNamesWithInvalidLocalUnicodePathCrc_ThrowsDescriptively()
    {
        var (archive, localUnicodePathCrcOffset, _) = BuildDivergentUnicodePathArchive();
        archive[localUnicodePathCrcOffset] ^= 0x01;

        var error = Assert.Throws<InvalidDataException>(
            () => ArchiveFixtureLayout.Read(archive, allowLocalCentralNameDivergence: true));

        Assert.Contains("local", error.Message, StringComparison.Ordinal);
        Assert.Contains("CRC", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_DivergentNamesWithInvalidCentralUnicodePathCrc_ThrowsDescriptively()
    {
        var (archive, _, centralUnicodePathCrcOffset) = BuildDivergentUnicodePathArchive();
        archive[centralUnicodePathCrcOffset] ^= 0x01;

        var error = Assert.Throws<InvalidDataException>(
            () => ArchiveFixtureLayout.Read(archive, allowLocalCentralNameDivergence: true));

        Assert.Contains("central", error.Message, StringComparison.Ordinal);
        Assert.Contains("CRC", error.Message, StringComparison.Ordinal);
    }

    private static (byte[] Archive, int LocalUnicodePathCrcOffset, int CentralUnicodePathCrcOffset) BuildDivergentUnicodePathArchive()
    {
        const string LogicalName = "§ab.txt";
        var artifact = ArchiveFixtureBuilder.BuildControl("valid-unicode-path", 42, CancellationToken.None);
        var entry = Assert.Single(artifact.Layout.Entries);
        var archive = (byte[])artifact.ArchiveBytes.Clone();
        var localName = CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes(LogicalName);
        var centralName = Encoding.UTF8.GetBytes(LogicalName);
        var unicodeName = Encoding.UTF8.GetBytes(LogicalName);
        Assert.Equal(entry.LocalNameLength, localName.Length);
        Assert.Equal(entry.CentralNameLength, centralName.Length);

        var localNameOffset = checked((int)entry.LocalHeaderOffset + 30);
        var centralNameOffset = checked((int)entry.CentralDirectoryOffset + 46);
        var localExtraOffset = localNameOffset + entry.LocalNameLength;
        var centralExtraOffset = centralNameOffset + entry.CentralNameLength;
        Assert.Equal((ushort)0x7075, BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(localExtraOffset, 2)));
        Assert.Equal((ushort)0x7075, BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(centralExtraOffset, 2)));

        localName.CopyTo(archive.AsSpan(localNameOffset, entry.LocalNameLength));
        centralName.CopyTo(archive.AsSpan(centralNameOffset, entry.CentralNameLength));
        unicodeName.CopyTo(archive.AsSpan(localExtraOffset + 9, unicodeName.Length));
        unicodeName.CopyTo(archive.AsSpan(centralExtraOffset + 9, unicodeName.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(
            archive.AsSpan(localExtraOffset + 5, 4), ArchiveFixtureBuilder.Crc32(localName));
        BinaryPrimitives.WriteUInt32LittleEndian(
            archive.AsSpan(centralExtraOffset + 5, 4), ArchiveFixtureBuilder.Crc32(centralName));

        var localFlagsOffset = checked((int)entry.LocalHeaderOffset + 6);
        var localFlags = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(localFlagsOffset, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(archive.AsSpan(localFlagsOffset, 2), (ushort)(localFlags & ~0x0800));

        return (archive, localExtraOffset + 5, centralExtraOffset + 5);
    }

    [Theory]
    [InlineData(false, false, true)] // offset-only: the packed extra holds one 8-byte field
    [InlineData(true, false, false)] // uncompressed-size-only
    [InlineData(false, true, false)] // compressed-size-only
    [InlineData(true, true, false)] // both sizes, no offset
    [InlineData(false, true, true)] // compressed size then offset
    [InlineData(true, false, true)] // uncompressed size then offset
    [InlineData(true, true, true)] // all three, specification order
    public void Read_CentralZip64Extra_ParsesOnlyPackedSentinelFields(
        bool uncompressedSentinel, bool compressedSentinel, bool offsetSentinel)
    {
        // Values above uint.MaxValue prove the reader keeps 64-bit sizes instead of
        // truncating them; the physical bytes stay tiny because the layout reader
        // does not follow the declared payload sizes for a descriptor-free entry.
        const ulong DeclaredUncompressed = 5_000_000_123;
        const ulong DeclaredCompressed = 5_000_000_456;
        const ulong LocalHeaderOffset = 8;

        var zip64Values = new List<ulong>(3);
        if (uncompressedSentinel)
        {
            zip64Values.Add(DeclaredUncompressed);
        }

        if (compressedSentinel)
        {
            zip64Values.Add(DeclaredCompressed);
        }

        if (offsetSentinel)
        {
            zip64Values.Add(LocalHeaderOffset);
        }

        var archive = BuildCentralZip64Variant(
            compressedSize32: compressedSentinel ? ArchiveFixtureLayout.Zip64SizeSentinel : 567,
            uncompressedSize32: uncompressedSentinel ? ArchiveFixtureLayout.Zip64SizeSentinel : 1234,
            localHeaderOffset32: offsetSentinel ? ArchiveFixtureLayout.Zip64SizeSentinel : (uint)LocalHeaderOffset,
            zip64Values);

        var layout = ArchiveFixtureLayout.Read(archive);
        var entry = Assert.Single(layout.Entries);
        Assert.Equal(uncompressedSentinel ? DeclaredUncompressed : 1234UL, (ulong)entry.UncompressedSize);
        Assert.Equal(compressedSentinel ? DeclaredCompressed : 567UL, (ulong)entry.CompressedSize);
        Assert.Equal(LocalHeaderOffset, (ulong)entry.LocalHeaderOffset);
    }

    [Fact]
    public void Read_CentralZip64Extra_AfterUnrelatedSubfield_UsesPackedValues()
    {
        const ulong DeclaredUncompressed = 5_000_000_123;
        const ulong DeclaredCompressed = 5_000_000_456;

        var archive = BuildCentralZip64Variant(
            compressedSize32: ArchiveFixtureLayout.Zip64SizeSentinel,
            uncompressedSize32: ArchiveFixtureLayout.Zip64SizeSentinel,
            localHeaderOffset32: 8,
            zip64Values: [DeclaredUncompressed, DeclaredCompressed],
            prependUnknownExtra: true);

        var layout = ArchiveFixtureLayout.Read(archive);
        var entry = Assert.Single(layout.Entries);
        Assert.Equal(DeclaredUncompressed, (ulong)entry.UncompressedSize);
        Assert.Equal(DeclaredCompressed, (ulong)entry.CompressedSize);
        Assert.Equal(8, entry.LocalHeaderOffset);
    }

    [Fact]
    public void Read_CentralZip64Extra_ValueBeyondSignedRange_ThrowsDescriptively()
    {
        var archive = BuildCentralZip64Variant(
            compressedSize32: 567,
            uncompressedSize32: 1234,
            localHeaderOffset32: ArchiveFixtureLayout.Zip64SizeSentinel,
            zip64Values: [ulong.MaxValue]);

        var exception = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));
        Assert.Contains("signed 64-bit range", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_CentralZip64Extra_TooShortForSentinelField_ThrowsDescriptively()
    {
        var archive = BuildCentralZip64Variant(
            compressedSize32: 567,
            uncompressedSize32: 1234,
            localHeaderOffset32: ArchiveFixtureLayout.Zip64SizeSentinel,
            zip64Values: [8],
            zip64DeclaredDataSize: 4);

        var exception = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));
        Assert.Contains("too few for its local header offset field", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_EntryCountLargerThanCentralDirectory_ThrowsBeforeAllocating()
    {
        var archive = BuildCentralZip64Variant(
            compressedSize32: 567,
            uncompressedSize32: 1234,
            localHeaderOffset32: 8,
            zip64Values: [],
            eocdEntryCount: 2);

        var exception = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));
        Assert.Contains("holds at most", exception.Message, StringComparison.Ordinal);
    }

    private static byte[] BuildCentralZip64Variant(
        uint compressedSize32,
        uint uncompressedSize32,
        uint localHeaderOffset32,
        List<ulong> zip64Values,
        bool prependUnknownExtra = false,
        int eocdEntryCount = 1,
        int? zip64DeclaredDataSize = null)
    {
        const int PrefixLength = 8;
        const int LocalHeaderLength = 30;
        var name = "a"u8.ToArray();
        var payload = new byte[] { 0x42 };
        var localHeaderOffset = PrefixLength;
        var centralDirectoryOffset = localHeaderOffset + LocalHeaderLength + name.Length + payload.Length;
        var unknownExtraLength = prependUnknownExtra ? 8 : 0;
        var zip64DataSize = zip64Values.Count == 0 ? 0 : zip64DeclaredDataSize ?? zip64Values.Count * 8;
        var zip64ExtraLength = zip64Values.Count == 0 ? 0 : 4 + zip64DataSize;
        var extraLength = unknownExtraLength + zip64ExtraLength;
        var centralHeaderLength = 46 + name.Length + extraLength;
        var eocdOffset = centralDirectoryOffset + centralHeaderLength;
        var bytes = new byte[eocdOffset + 22];
        var b = bytes.AsSpan();

        // Local header at a non-zero offset, so a wrong fixed-offset read cannot
        // accidentally land on the correct value.
        var local = localHeaderOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(local), 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(local + 4), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(local + 8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(local + 14), ArchiveFixtureBuilder.Crc32(payload));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(local + 18), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(local + 22), (uint)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(local + 26), (ushort)name.Length);
        name.CopyTo(b.Slice(local + 30));
        payload.CopyTo(b.Slice(local + 30 + name.Length));

        var central = centralDirectoryOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(central), 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(central + 4), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(central + 6), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(central + 10), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(central + 16), ArchiveFixtureBuilder.Crc32(payload));
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(central + 20), compressedSize32);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(central + 24), uncompressedSize32);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(central + 28), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(central + 30), (ushort)extraLength);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(central + 42), localHeaderOffset32);
        name.CopyTo(b.Slice(central + 46));
        if (extraLength > 0)
        {
            var extra = central + 46 + name.Length;
            if (prependUnknownExtra)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(extra), 0x5455);
                BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(extra + 2), 4);
                extra += unknownExtraLength;
            }

            if (zip64ExtraLength > 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(extra), 0x0001);
                BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(extra + 2), (ushort)zip64DataSize);
                for (var i = 0; i < zip64Values.Count && (i + 1) * 8 <= zip64DataSize; i++)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(extra + 4 + i * 8), zip64Values[i]);
                }
            }
        }

        var eocd = eocdOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(eocd), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(eocd + 8), (ushort)eocdEntryCount);
        BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(eocd + 10), (ushort)eocdEntryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(eocd + 12), (uint)centralHeaderLength);
        BinaryPrimitives.WriteUInt32LittleEndian(b.Slice(eocd + 16), (uint)centralDirectoryOffset);
        return bytes;
    }

    [Fact]
    public void Read_Zip64EocdSplitArchive_ThrowsSingleDiskInvariant()
    {
        var archive = ArchiveFixtureBuilder.BuildControl("valid-zip64-small", 42, CancellationToken.None).ArchiveBytes;
        var zip64EocdOffset = Zip64EocdOffsetOf(archive);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(zip64EocdOffset + 16, 4), 1);

        var exception = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));
        Assert.Contains("Zip64 EOCD disk fields must be zero", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_Zip64EocdPerDiskCountMismatch_ThrowsCountDisagreement()
    {
        var archive = ArchiveFixtureBuilder.BuildControl("valid-zip64-small", 42, CancellationToken.None).ArchiveBytes;
        var zip64EocdOffset = Zip64EocdOffsetOf(archive);
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(zip64EocdOffset + 24, 8), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(zip64EocdOffset + 32, 8), 2);

        var exception = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));
        Assert.Contains("EOCD entry counts disagree", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_Zip64LocatorOffsetBeyondArchive_ThrowsDescriptively()
    {
        var archive = ArchiveFixtureBuilder.BuildControl("valid-zip64-small", 42, CancellationToken.None).ArchiveBytes;
        var layout = ArchiveFixtureLayout.Read(archive);
        var locatorOffset = checked((int)layout.EocdOffset - 20);
        BinaryPrimitives.WriteUInt64LittleEndian(archive.AsSpan(locatorOffset + 8, 8), long.MaxValue - 1);

        var exception = Assert.Throws<InvalidDataException>(() => ArchiveFixtureLayout.Read(archive));
        Assert.Contains("out of range", exception.Message, StringComparison.Ordinal);
    }

    private static int Zip64EocdOffsetOf(byte[] archive)
    {
        var layout = ArchiveFixtureLayout.Read(archive);
        return checked((int)(layout.CentralDirectoryOffset + layout.CentralDirectorySize));
    }

    [Fact]
    public void Read_EmptyArchive_EocdOnlyLayout()
    {
        var layout = ArchiveFixtureLayout.Read(Convert.FromHexString("504b0506000000000000000000000000000000000000"));

        Assert.Equal(0, layout.EocdOffset);
        Assert.Equal(22, layout.TotalBytes);
        Assert.Empty(layout.Entries);
        Assert.Equal(0, layout.CentralDirectoryOffset);
    }
}
