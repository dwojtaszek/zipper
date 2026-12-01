using System.Buffers.Binary;
using System.Text;

namespace Zipper.ArchiveTests;

/// <summary>
/// Exact structure offsets of one owned generated Archive, captured with checked
/// BinaryPrimitives reads after the standard writer finalized its central directory.
/// This is not a general untrusted-ZIP parser: it only reads archives produced by
/// <see cref="ArchiveFixtureBuilder"/> (EOCD last, a declared comment, counts known).
/// Signature-like bytes inside payloads, names, or comments are data and are never
/// searched for: the EOCD is located from the archive length minus its record minus the
/// caller-declared comment length. Zip64 sentinels in the EOCD or a central header are
/// resolved through the Zip64 EOCD locator and the central Zip64 extra field (APPNOTE
/// §4.5.3), reading only the fields whose 32-bit counterparts are sentinels, in
/// specification order.
/// </summary>
internal sealed record ArchiveFixtureEntryLayout(
    int Ordinal,
    long LocalHeaderOffset,
    long DataOffset,
    long CentralDirectoryOffset,
    int LocalNameLength,
    int LocalExtraLength,
    int CentralNameLength,
    int CentralExtraLength,
    int CentralCommentLength,
    uint Crc32,
    long CompressedSize,
    long UncompressedSize,
    ushort Method,
    bool HasDataDescriptor,
    long DataDescriptorOffset,
    string Name,
    string NameHex,
    string LocalNameHex,
    string? UnicodePathNameHex = null);

internal sealed record ArchiveFixtureLayout(
    long EocdOffset,
    long CentralDirectoryOffset,
    long CentralDirectorySize,
    int EntryCount,
    long TotalBytes,
    IReadOnlyList<ArchiveFixtureEntryLayout> Entries)
{
    internal const uint EocdSignature = 0x06054b50;
    internal const uint CentralHeaderSignature = 0x02014b50;
    internal const uint LocalHeaderSignature = 0x04034b50;
    internal const uint Zip64EocdSignature = 0x06064b50;
    internal const uint Zip64LocatorSignature = 0x07064b50;
    internal const uint Zip64ExtraFieldId = 0x0001;
    internal const uint Zip64SizeSentinel = 0xFFFFFFFF;
    internal const ushort Zip64CountSentinel = 0xFFFF;
    internal const ushort DataDescriptorFlag = 0x0008;
    private const int CentralHeaderFixedSize = 46;

    /// <summary>
    /// Reads the layout of an owned Archive. The caller declares the archive comment
    /// length when it constructed one (ticket #841): the EOCD sits at
    /// <c>length - 22 - expectedCommentLength</c>, located by length, never by search.
    /// </summary>
    internal static ArchiveFixtureLayout Read(
        ReadOnlySpan<byte> archive,
        int expectedCommentLength = 0,
        bool allowLocalCentralNameDivergence = false)
    {
        const int EocdLength = 22;

        if (expectedCommentLength is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedCommentLength), "The expected comment length must not be negative.");
        }

        if (archive.Length < checked(EocdLength + expectedCommentLength))
        {
            throw new InvalidDataException(
                $"Archive is {archive.Length} bytes, too small for an EOCD record ({EocdLength}) plus the declared {expectedCommentLength}-byte comment.");
        }

        var eocdOffset = archive.Length - EocdLength - expectedCommentLength;
        if (BinaryPrimitives.ReadUInt32LittleEndian(Slice(archive, eocdOffset, 4, "EOCD signature")) != EocdSignature)
        {
            throw new InvalidDataException($"Expected the EOCD signature 0x06054b50 at offset {eocdOffset} (owned archives declare their comment length); bytes differ.");
        }

        var commentLength = ReadUInt16(archive, eocdOffset + 20, "EOCD comment length");
        if (commentLength != expectedCommentLength)
        {
            throw new InvalidDataException($"EOCD comment length is {commentLength}, expected the declared {expectedCommentLength}.");
        }

        var diskNumber = ReadUInt16(archive, eocdOffset + 4, "EOCD disk number");
        var centralDirectoryDisk = ReadUInt16(archive, eocdOffset + 6, "EOCD central directory disk");
        if (diskNumber != 0 || centralDirectoryDisk != 0)
        {
            throw new InvalidDataException($"EOCD disk fields must be zero for a single-disk Archive; got disk {diskNumber}, central directory disk {centralDirectoryDisk}.");
        }

        var thisDiskEntries = (int)ReadUInt16(archive, eocdOffset + 8, "EOCD entry count on this disk");
        var totalEntries = (int)ReadUInt16(archive, eocdOffset + 10, "EOCD total entry count");
        var centralDirectorySize = (long)ReadUInt32(archive, eocdOffset + 12, "EOCD central directory size");
        var centralDirectoryOffset = (long)ReadUInt32(archive, eocdOffset + 16, "EOCD central directory offset");

        // Zip64: when the EOCD's counts or spans are sentinels, the real values live in
        // the Zip64 EOCD, located through the locator that immediately precedes the EOCD
        // in owned archives (never a search).
        if (thisDiskEntries == Zip64CountSentinel || totalEntries == Zip64CountSentinel
            || centralDirectorySize == Zip64SizeSentinel || centralDirectoryOffset == Zip64SizeSentinel)
        {
            var zip64 = ReadZip64EndRecord(archive, eocdOffset);
            thisDiskEntries = zip64.ThisDiskEntryCount;
            totalEntries = zip64.EntryCount;
            centralDirectorySize = zip64.CentralDirectorySize;
            centralDirectoryOffset = zip64.CentralDirectoryOffset;
        }
        else if (checked(centralDirectoryOffset + centralDirectorySize) != eocdOffset)
        {
            throw new InvalidDataException(
                $"Central directory span ({centralDirectoryOffset}..{centralDirectoryOffset + centralDirectorySize}) does not end at the EOCD offset {eocdOffset}.");
        }

        if (thisDiskEntries != totalEntries)
        {
            throw new InvalidDataException($"EOCD entry counts disagree: disk {thisDiskEntries}, total {totalEntries}.");
        }

        // A central header is at least CentralHeaderFixedSize bytes, so a declared count
        // larger than the span can hold is corrupt: reject it before allocating an array
        // sized by the record.
        if (totalEntries > centralDirectorySize / CentralHeaderFixedSize)
        {
            throw new InvalidDataException(
                $"Declared {totalEntries} entries, but the {centralDirectorySize}-byte central directory holds at most {centralDirectorySize / CentralHeaderFixedSize}.");
        }

        var entries = new ArchiveFixtureEntryLayout[totalEntries];
        var cursor = (long)centralDirectoryOffset;
        for (var ordinal = 0; ordinal < totalEntries; ordinal++)
        {
            entries[ordinal] = ReadCentralEntry(archive, ordinal, ref cursor);
        }

        // The span check (central directory ends at the EOCD, or at the Zip64 EOCD for
        // Zip64 archives) already ran per branch above; here the walked bytes must cover
        // exactly the declared span.
        var centralEnd = checked((long)centralDirectoryOffset + centralDirectorySize);
        if (cursor != centralEnd)
        {
            throw new InvalidDataException($"Central directory walk ended at {cursor}, expected {centralEnd}.");
        }

        for (var ordinal = 0; ordinal < totalEntries; ordinal++)
        {
            entries[ordinal] = AttachLocalHeader(
                archive, entries[ordinal], allowLocalCentralNameDivergence);
        }

        return new ArchiveFixtureLayout(
            EocdOffset: eocdOffset,
            CentralDirectoryOffset: centralDirectoryOffset,
            CentralDirectorySize: centralDirectorySize,
            EntryCount: totalEntries,
            TotalBytes: archive.Length,
            Entries: entries);
    }

    /// <summary>
    /// Resolves the sentinel EOCD fields through the Zip64 EOCD record, located through
    /// the locator that immediately precedes the EOCD in owned archives (never a search).
    /// </summary>
    private static (int ThisDiskEntryCount, int EntryCount, long CentralDirectorySize, long CentralDirectoryOffset) ReadZip64EndRecord(
        ReadOnlySpan<byte> archive,
        long eocdOffset)
    {
        var locatorOffset = checked(eocdOffset - 20);
        if (BinaryPrimitives.ReadUInt32LittleEndian(Slice(archive, locatorOffset, 4, "Zip64 EOCD locator signature")) != Zip64LocatorSignature)
        {
            throw new InvalidDataException($"Expected the Zip64 EOCD locator signature 0x07064b50 at offset {locatorOffset} (immediately before the EOCD in owned archives).");
        }

        var zip64EocdOffset = ReadZip64Value(archive, locatorOffset + 8, "Zip64 EOCD locator offset");
        if (BinaryPrimitives.ReadUInt32LittleEndian(Slice(archive, zip64EocdOffset, 4, "Zip64 EOCD signature")) != Zip64EocdSignature)
        {
            throw new InvalidDataException($"Expected the Zip64 EOCD signature 0x06064b50 at offset {zip64EocdOffset}.");
        }

        var diskNumber = ReadUInt32(archive, zip64EocdOffset + 16, "Zip64 EOCD disk number");
        var centralDirectoryDisk = ReadUInt32(archive, zip64EocdOffset + 20, "Zip64 EOCD central directory disk");
        if (diskNumber != 0 || centralDirectoryDisk != 0)
        {
            throw new InvalidDataException(
                $"Zip64 EOCD disk fields must be zero for a single-disk Archive; got disk {diskNumber}, central directory disk {centralDirectoryDisk}.");
        }

        var thisDiskEntryCount = ReadZip64Value(archive, zip64EocdOffset + 24, "Zip64 EOCD entry count on this disk");
        if (thisDiskEntryCount > int.MaxValue)
        {
            throw new InvalidDataException($"Zip64 EOCD declares {thisDiskEntryCount} entries on this disk, over the supported {int.MaxValue} maximum.");
        }

        var entryCount = ReadZip64Value(archive, zip64EocdOffset + 32, "Zip64 EOCD total entry count");
        if (entryCount > int.MaxValue)
        {
            throw new InvalidDataException($"Zip64 EOCD declares {entryCount} entries, over the supported {int.MaxValue} maximum.");
        }

        var centralDirectorySize = ReadZip64Value(archive, zip64EocdOffset + 40, "Zip64 EOCD central directory size");
        var centralDirectoryOffset = ReadZip64Value(archive, zip64EocdOffset + 48, "Zip64 EOCD central directory offset");
        // Subtract rather than add: both Zip64 values are 64-bit, so their sum can overflow.
        if (centralDirectoryOffset > zip64EocdOffset || centralDirectorySize != zip64EocdOffset - centralDirectoryOffset)
        {
            throw new InvalidDataException(
                $"Central directory span ({centralDirectoryOffset}..{centralDirectoryOffset + centralDirectorySize}) does not end at the Zip64 EOCD offset {zip64EocdOffset}.");
        }

        return ((int)thisDiskEntryCount, (int)entryCount, centralDirectorySize, centralDirectoryOffset);
    }

    private static ArchiveFixtureEntryLayout ReadCentralEntry(ReadOnlySpan<byte> archive, int ordinal, ref long cursor)
    {
        var start = cursor;
        if (BinaryPrimitives.ReadUInt32LittleEndian(Slice(archive, start, 4, $"entry {ordinal} central signature")) != CentralHeaderSignature)
        {
            throw new InvalidDataException($"Expected the central header signature 0x02014b50 at offset {start} for entry {ordinal}.");
        }

        var method = ReadUInt16(archive, start + 10, $"entry {ordinal} method");
        var crc32 = ReadUInt32(archive, start + 16, $"entry {ordinal} CRC-32");
        var compressedSize = (long)ReadUInt32(archive, start + 20, $"entry {ordinal} compressed size");
        var uncompressedSize = (long)ReadUInt32(archive, start + 24, $"entry {ordinal} uncompressed size");
        var nameLength = ReadUInt16(archive, start + 28, $"entry {ordinal} central name length");
        var extraLength = ReadUInt16(archive, start + 30, $"entry {ordinal} central extra length");
        var commentLength = ReadUInt16(archive, start + 32, $"entry {ordinal} central comment length");
        var localHeaderOffset = (long)ReadUInt32(archive, start + 42, $"entry {ordinal} local header offset");
        var nameBytes = Slice(archive, start + CentralHeaderFixedSize, nameLength, $"entry {ordinal} name");

        // Zip64 sentinels resolve through the central Zip64 extra field (0x0001):
        // APPNOTE §4.5.3 packs only the fields whose 32-bit counterparts are
        // sentinels, in specification order (uncompressed size, compressed size,
        // local header offset), with no gaps. Advance the cursor by the 8 bytes of
        // each field actually present instead of reading fixed offsets.
        if (uncompressedSize == Zip64SizeSentinel || compressedSize == Zip64SizeSentinel || localHeaderOffset == Zip64SizeSentinel)
        {
            var zip64Extra = extraLength < 4
                ? null
                : EnumerateExtraSubfields(archive, ordinal, checked(start + CentralHeaderFixedSize + nameLength), extraLength, "central extra area")
                    .FirstOrDefault(subfield => subfield.Tag == Zip64ExtraFieldId);
            if (zip64Extra is null)
            {
                throw new InvalidDataException(
                    $"Entry {ordinal} declares Zip64 sentinel sizes but its central extra field is not a Zip64 (0x0001) extra field.");
            }

            var zip64DataSize = zip64Extra.Size;
            var zip64DataStart = zip64Extra.DataStart;
            var zip64DataEnd = checked(zip64DataStart + zip64DataSize);

            var zip64Cursor = zip64DataStart;
            if (uncompressedSize == Zip64SizeSentinel)
            {
                uncompressedSize = ReadZip64Field(archive, ref zip64Cursor, zip64DataEnd, zip64DataSize, ordinal, "uncompressed size");
            }

            if (compressedSize == Zip64SizeSentinel)
            {
                compressedSize = ReadZip64Field(archive, ref zip64Cursor, zip64DataEnd, zip64DataSize, ordinal, "compressed size");
            }

            if (localHeaderOffset == Zip64SizeSentinel)
            {
                localHeaderOffset = ReadZip64Field(archive, ref zip64Cursor, zip64DataEnd, zip64DataSize, ordinal, "local header offset");
            }
        }

        cursor = checked(start + CentralHeaderFixedSize + nameLength + extraLength + commentLength);

        var nameHex = Convert.ToHexStringLower(nameBytes);
        return new ArchiveFixtureEntryLayout(
            Ordinal: ordinal,
            LocalHeaderOffset: localHeaderOffset,
            DataOffset: 0,
            CentralDirectoryOffset: start,
            LocalNameLength: 0,
            LocalExtraLength: 0,
            CentralNameLength: nameLength,
            CentralExtraLength: extraLength,
            CentralCommentLength: commentLength,
            Crc32: crc32,
            CompressedSize: compressedSize,
            UncompressedSize: uncompressedSize,
            Method: method,
            HasDataDescriptor: false,
            DataDescriptorOffset: 0,
            Name: Encoding.UTF8.GetString(nameBytes),
            NameHex: nameHex,
            LocalNameHex: nameHex);
    }

    private static ArchiveFixtureEntryLayout AttachLocalHeader(
        ReadOnlySpan<byte> archive,
        ArchiveFixtureEntryLayout entry,
        bool allowLocalCentralNameDivergence)
    {
        var offset = entry.LocalHeaderOffset;
        if (BinaryPrimitives.ReadUInt32LittleEndian(Slice(archive, offset, 4, $"entry {entry.Ordinal} local signature")) != LocalHeaderSignature)
        {
            throw new InvalidDataException($"Expected the local header signature 0x04034b50 at offset {offset} for entry {entry.Ordinal}.");
        }

        var flags = ReadUInt16(archive, offset + 6, $"entry {entry.Ordinal} general purpose flags");
        var localMethod = ReadUInt16(archive, offset + 8, $"entry {entry.Ordinal} local method");
        if (localMethod != entry.Method)
        {
            throw new InvalidDataException(
                $"Entry {entry.Ordinal} method mismatch: local header {localMethod}, central header {entry.Method}.");
        }

        var nameLength = ReadUInt16(archive, offset + 26, $"entry {entry.Ordinal} local name length");
        var extraLength = ReadUInt16(archive, offset + 28, $"entry {entry.Ordinal} local extra length");
        var localNameBytes = Slice(archive, offset + 30, nameLength, $"entry {entry.Ordinal} local name");
        if (!allowLocalCentralNameDivergence
            && !localNameBytes.SequenceEqual(Convert.FromHexString(entry.NameHex)))
        {
            throw new InvalidDataException($"Entry {entry.Ordinal} name mismatch between local and central headers.");
        }

        var dataOffset = checked(offset + 30 + nameLength + extraLength);
        var hasDescriptor = (flags & DataDescriptorFlag) != 0;
        var descriptorOffset = hasDescriptor ? checked(dataOffset + entry.CompressedSize) : 0;

        return entry with
        {
            LocalNameLength = nameLength,
            LocalExtraLength = extraLength,
            LocalNameHex = Convert.ToHexStringLower(localNameBytes),
            DataOffset = dataOffset,
            HasDataDescriptor = hasDescriptor,
            DataDescriptorOffset = descriptorOffset,
            UnicodePathNameHex = ScanUnicodePathName(
                archive, entry, offset, nameLength, extraLength, localNameBytes),
        };
    }

    /// <summary>
    /// Scans one entry's local-header extra area for the Info-ZIP Unicode Path subfield
    /// (0x7075, ticket #871): 2-byte tag, 2-byte data size, 1-byte version, 4-byte
    /// CRC-32 of that header's standard name, then the UTF-8 Unicode name. Returns the
    /// Unicode name bytes as lowercase hex, or null when the entry carries no 0x7075
    /// field. Owned Archives carry it only from the unicode-path construction, which
    /// writes the same Unicode name bytes in both headers with each CRC computed from
    /// its own standard name: a truncated area, trailing garbage, a non-1 version, a
    /// per-header CRC mismatch, or a central divergence is a generator bug and fails
    /// loudly.
    /// </summary>
    private static string? ScanUnicodePathName(
        ReadOnlySpan<byte> archive,
        ArchiveFixtureEntryLayout entry,
        long headerOffset,
        int nameLength,
        int extraLength,
        ReadOnlySpan<byte> localNameBytes)
    {
        const ushort UnicodePathTag = 0x7075;
        string? unicodeHex = null;
        foreach (var subfield in EnumerateExtraSubfields(archive, entry.Ordinal, checked(headerOffset + 30 + nameLength), extraLength, "extra area"))
        {
            if (subfield.Tag == UnicodePathTag)
            {
                unicodeHex = ValidateUnicodePathData(
                    archive, entry, localNameBytes, subfield.DataStart, subfield.Size, "local");
            }
        }

        if (ScanCentralUnicodePathName(archive, entry) != unicodeHex)
        {
            throw new InvalidDataException($"Entry {entry.Ordinal} Unicode Path differs between local and central headers.");
        }

        return unicodeHex;
    }

    /// <summary>One extra-area subfield: tag, data start, and data size.</summary>
    private sealed record ExtraSubfield(ushort Tag, long DataStart, int Size);

    /// <summary>Walks an extra area's subfields with bounds checks; malformed areas fail loudly.</summary>
    private static IReadOnlyList<ExtraSubfield> EnumerateExtraSubfields(ReadOnlySpan<byte> archive, int ordinal, long areaStart, int areaLength, string areaName)
    {
        var subfields = new List<ExtraSubfield>();
        var cursor = areaStart;
        var end = checked(areaStart + areaLength);
        while (cursor < end)
        {
            if (checked(cursor + 4) > end)
            {
                throw new InvalidDataException($"Entry {ordinal} {areaName} ends with {end - cursor} trailing bytes, not a subfield header.");
            }

            var tag = BinaryPrimitives.ReadUInt16LittleEndian(Slice(archive, cursor, 2, $"entry {ordinal} extra field tag"));
            var size = BinaryPrimitives.ReadUInt16LittleEndian(Slice(archive, cursor + 2, 2, $"entry {ordinal} extra field size"));
            var dataStart = checked(cursor + 4);
            if (checked(dataStart + size) > end)
            {
                throw new InvalidDataException($"Entry {ordinal} extra subfield 0x{tag:x4} claims {size} data bytes past the {areaLength}-byte {areaName}.");
            }

            subfields.Add(new ExtraSubfield(tag, dataStart, size));
            cursor = checked(dataStart + size);
        }

        return subfields;
    }

    /// <summary>Validates a 0x7075 data area (version 1, CRC of this header's standard name) and returns the Unicode name hex.</summary>
    private static string ValidateUnicodePathData(
        ReadOnlySpan<byte> archive,
        ArchiveFixtureEntryLayout entry,
        ReadOnlySpan<byte> standardName,
        long dataStart,
        int size,
        string headerName)
    {
        const int PrefixLength = 5;
        if (size < PrefixLength)
        {
            throw new InvalidDataException($"Entry {entry.Ordinal} Unicode Path subfield is {size} bytes, smaller than the 5-byte version-plus-CRC prefix.");
        }

        if (archive[(int)dataStart] != 1)
        {
            throw new InvalidDataException($"Entry {entry.Ordinal} Unicode Path version is {archive[(int)dataStart]}, expected 1.");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(Slice(archive, dataStart + 1, 4, $"entry {entry.Ordinal} Unicode Path CRC")) != ArchiveFixtureBuilder.Crc32(standardName))
        {
            throw new InvalidDataException($"Entry {entry.Ordinal} {headerName} Unicode Path CRC does not match its standard header name.");
        }

        return Convert.ToHexStringLower(Slice(archive, dataStart + PrefixLength, size - PrefixLength, $"entry {entry.Ordinal} Unicode Path name").ToArray());
    }

    /// <summary>Reads the 0x7075 Unicode name from the central header, or null.</summary>
    private static string? ScanCentralUnicodePathName(ReadOnlySpan<byte> archive, ArchiveFixtureEntryLayout entry)
    {
        const ushort UnicodePathTag = 0x7075;
        foreach (var subfield in EnumerateExtraSubfields(
            archive, entry.Ordinal,
            checked(entry.CentralDirectoryOffset + CentralHeaderFixedSize + entry.CentralNameLength),
            entry.CentralExtraLength, "central extra area"))
        {
            if (subfield.Tag == UnicodePathTag)
            {
                return ValidateUnicodePathData(
                    archive,
                    entry,
                    Convert.FromHexString(entry.NameHex),
                    subfield.DataStart,
                    subfield.Size,
                    "central");
            }
        }

        return null;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> archive, long offset, string field)
    {
        var slice = Slice(archive, offset, 2, field);
        return BinaryPrimitives.ReadUInt16LittleEndian(slice);
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> archive, long offset, string field)
    {
        var slice = Slice(archive, offset, 4, field);
        return BinaryPrimitives.ReadUInt32LittleEndian(slice);
    }

    private static ulong ReadUInt64(ReadOnlySpan<byte> archive, long offset, string field)
    {
        var slice = Slice(archive, offset, 8, field);
        return BinaryPrimitives.ReadUInt64LittleEndian(slice);
    }

    private static long ReadZip64Value(ReadOnlySpan<byte> archive, long offset, string field)
    {
        var value = ReadUInt64(archive, offset, field);
        if (value > long.MaxValue)
        {
            throw new InvalidDataException($"Zip64 field '{field}' value {value} exceeds the supported signed 64-bit range.");
        }

        return (long)value;
    }

    private static long ReadZip64Field(
        ReadOnlySpan<byte> archive,
        ref long cursor,
        long dataEnd,
        int dataSize,
        int ordinal,
        string field)
    {
        if (checked(cursor + 8) > dataEnd)
        {
            throw new InvalidDataException(
                $"Entry {ordinal} Zip64 extra field holds {dataSize} data bytes, too few for its {field} field.");
        }

        var value = ReadZip64Value(archive, cursor, $"entry {ordinal} Zip64 {field}");
        cursor = checked(cursor + 8);
        return value;
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> archive, long offset, int length, string field)
    {
        // Compare by subtraction: Zip64 offsets can be near long.MaxValue, so the
        // checked sum would throw OverflowException instead of the descriptive error.
        if (offset < 0 || length < 0 || offset > archive.Length || length > archive.Length - offset)
        {
            throw new InvalidDataException($"Field '{field}' at offset {offset} with length {length} is out of range for a {archive.Length}-byte Archive.");
        }

        return archive.Slice((int)offset, length);
    }
}
