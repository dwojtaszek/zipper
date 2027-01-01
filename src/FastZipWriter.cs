using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using ICSharpCode.SharpZipLib.BZip2;
using Zipper.Config;

namespace Zipper;

[StructLayout(LayoutKind.Auto)]
internal readonly record struct ZipEntryCompression(ZipCompressionMethod Method, CompressionLevel Level = CompressionLevel.Optimal)
{
    public static implicit operator ZipEntryCompression(CompressionLevel level)
        => new(level == CompressionLevel.NoCompression ? ZipCompressionMethod.Store : ZipCompressionMethod.Deflate, level);

    public Stream Open(Stream output) => this.Method switch
    {
        ZipCompressionMethod.Deflate => new DeflateStream(output, this.Level, leaveOpen: true),
        // Use the smallest 100 KB block to bound memory per concurrent compressor.
        ZipCompressionMethod.BZip2 => new BZip2OutputStream(output, 1) { IsStreamOwner = false },
        _ => throw new InvalidOperationException($"Unexpected stream compression method {this.Method}."),
    };
}

/// <summary>
/// Slicing-by-8 IEEE 802.3 CRC32 (polynomial 0xEDB88320) using pure managed spans.
/// </summary>
internal static class FastCrc32
{
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
        => ~Update(0xFFFFFFFFu, data);

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        var table = Table;
        int i = 0;
        int len = data.Length;

        while (len - i >= 8)
        {
            uint low = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            uint high = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
            crc = table[1792 + (low & 0xFF)]
                ^ table[1536 + ((low >> 8) & 0xFF)]
                ^ table[1280 + ((low >> 16) & 0xFF)]
                ^ table[1024 + (low >> 24)]
                ^ table[768 + (high & 0xFF)]
                ^ table[512 + ((high >> 8) & 0xFF)]
                ^ table[256 + ((high >> 16) & 0xFF)]
                ^ table[high >> 24];
            i += 8;
        }

        while (len - i >= 4)
        {
            crc ^= BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            crc = table[768 + (crc & 0xFF)]
                ^ table[512 + ((crc >> 8) & 0xFF)]
                ^ table[256 + ((crc >> 16) & 0xFF)]
                ^ table[crc >> 24];
            i += 4;
        }

        while (i < len)
        {
            crc = (crc >> 8) ^ table[(crc ^ data[i]) & 0xFF];
            i++;
        }

        return crc;
    }

    private static uint[] BuildTable()
    {
        var t = new uint[2048];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            t[i] = c;
        }

        for (uint i = 0; i < 256; i++)
        {
            uint c = t[i];
            for (int slice = 1; slice < 8; slice++)
            {
                c = (c >> 8) ^ t[c & 0xFF];
                t[(slice * 256) + i] = c;
            }
        }

        return t;
    }
}

/// <summary>
/// Holds pre-compressed ZIP entry bytes and metadata so static payloads are compressed once
/// and unique payloads can be compressed in parallel on producer threads.
/// </summary>
internal readonly record struct PrecompressedZipPayload(
    ReadOnlyMemory<byte> CompressedData,
    uint Crc32,
    int UncompressedLength,
    ushort Method,
    IMemoryOwner<byte>? Owner = null)
{
    private const int MaxCachedStaticBytes = 256 * 1024;
    private static readonly ConditionalWeakTable<byte[], BoxedPayload> BZip2Cache = new();
    private static readonly ConditionalWeakTable<byte[], BoxedPayload> StoreCache = new();
    private static readonly ConditionalWeakTable<byte[], BoxedPayload> FastestCache = new();
    private static readonly ConditionalWeakTable<byte[], BoxedPayload> OptimalCache = new();
    private static readonly ConditionalWeakTable<byte[], BoxedPayload> SmallestSizeCache = new();

    [ThreadStatic]
    private static MemoryStream? threadCompressionBuffer;

    public static PrecompressedZipPayload GetOrCompressStatic(byte[] raw, ZipEntryCompression level)
    {
        if (raw.Length <= MaxCachedStaticBytes)
        {
            var cache = level.Method == ZipCompressionMethod.BZip2 ? BZip2Cache : level.Level switch
            {
                CompressionLevel.NoCompression => StoreCache,
                CompressionLevel.Fastest => FastestCache,
                CompressionLevel.Optimal => OptimalCache,
                CompressionLevel.SmallestSize => SmallestSizeCache,
                _ => null,
            };

            if (cache is not null)
            {
                if (cache.TryGetValue(raw, out var boxed))
                {
                    return boxed.Value;
                }

                var computed = CompressOwned(raw, level, poolResult: false);
                cache.AddOrUpdate(raw, new BoxedPayload(computed));
                return computed;
            }
        }

        return CompressOwned(raw, level, poolResult: true);
    }

    public static PrecompressedZipPayload Compress(ReadOnlySpan<byte> raw, ZipEntryCompression level)
        => CompressOwned(raw, level, poolResult: true);

    /// <summary>
    /// For DEFLATE, compresses
    /// <paramref name="content"/> with <see cref="DeflateStream"/> and appends <paramref name="randomPadding"/>
    /// directly as RFC 1951 stored DEFLATE blocks (BTYPE=00), avoiding wasted hash-chain work on random data.
    /// </summary>
    public static PrecompressedZipPayload CompressWithRandomPadding(
        ReadOnlySpan<byte> content,
        ReadOnlySpan<byte> randomPadding,
        ZipEntryCompression level)
    {
        if (randomPadding.IsEmpty)
        {
            return CompressOwned(content, level, poolResult: true);
        }

        if (level.Method == ZipCompressionMethod.BZip2)
        {
            return CompressOwned(content, level, poolResult: true, randomPadding);
        }

        int totalUncompressed = content.Length + randomPadding.Length;
        uint crc = ~FastCrc32.Update(FastCrc32.Update(0xFFFFFFFFu, content), randomPadding);

        if (level.Method == ZipCompressionMethod.Store)
        {
            var storeOwner = MemoryPool<byte>.Shared.Rent(totalUncompressed);
            var storeSpan = storeOwner.Memory.Span;
            content.CopyTo(storeSpan);
            randomPadding.CopyTo(storeSpan.Slice(content.Length));
            return new PrecompressedZipPayload(storeOwner.Memory[..totalUncompressed], crc, totalUncompressed, Method: 0, Owner: storeOwner);
        }

        int prefixLen = 0;
        byte[]? prefixBuf = null;
        if (!content.IsEmpty)
        {
            var ms = threadCompressionBuffer;
            if (ms is null)
            {
                ms = new MemoryStream(Math.Max(256, Math.Min(content.Length, 65536)));
                threadCompressionBuffer = ms;
            }
            else
            {
                ms.SetLength(0);
                ms.Position = 0;
            }

            using (var deflate = new DeflateStream(ms, level.Level, leaveOpen: true))
            {
                deflate.Write(content);
                deflate.Flush(); // Z_SYNC_FLUSH: ends compressed block with BFINAL=0 and aligns to byte boundary.
                prefixLen = (int)ms.Length;
            }

            // DeflateStream.Dispose appends a final empty block; prefixLen excludes it so stored blocks can follow.
            prefixBuf = ms.GetBuffer();
            if (ms.Capacity > 1024 * 1024)
            {
                threadCompressionBuffer = null;
            }
        }

        const int maxStoredBlockSize = 65535;
        int blockCount = (randomPadding.Length + maxStoredBlockSize - 1) / maxStoredBlockSize;
        int totalCompressed = prefixLen + randomPadding.Length + (blockCount * 5);
        var owner = MemoryPool<byte>.Shared.Rent(totalCompressed);
        var dest = owner.Memory.Span;

        if (prefixLen > 0)
        {
            prefixBuf.AsSpan(0, prefixLen).CopyTo(dest);
        }

        int destPos = prefixLen;
        int srcPos = 0;
        while (srcPos < randomPadding.Length)
        {
            int chunkLen = Math.Min(maxStoredBlockSize, randomPadding.Length - srcPos);
            bool isFinal = srcPos + chunkLen == randomPadding.Length;
            dest[destPos] = isFinal ? (byte)0x01 : (byte)0x00;
            BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(destPos + 1, 2), (ushort)chunkLen);
            BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(destPos + 3, 2), (ushort)~chunkLen);
            destPos += 5;
            randomPadding.Slice(srcPos, chunkLen).CopyTo(dest.Slice(destPos, chunkLen));
            destPos += chunkLen;
            srcPos += chunkLen;
        }

        return new PrecompressedZipPayload(owner.Memory[..destPos], crc, totalUncompressed, Method: 8, Owner: owner);
    }

    private static PrecompressedZipPayload CompressOwned(ReadOnlySpan<byte> raw, ZipEntryCompression level, bool poolResult, ReadOnlySpan<byte> padding = default)
    {
        uint crc = ~FastCrc32.Update(FastCrc32.Update(0xFFFFFFFFu, raw), padding);
        int length = raw.Length + padding.Length;

        if (level.Method == ZipCompressionMethod.Store || (raw.IsEmpty && level.Method == ZipCompressionMethod.Deflate))
        {
            if (!poolResult)
            {
                return new PrecompressedZipPayload(raw.ToArray(), crc, raw.Length, Method: 0);
            }

            if (raw.Length == 0)
            {
                return new PrecompressedZipPayload(ReadOnlyMemory<byte>.Empty, crc, 0, Method: 0);
            }

            var owner = MemoryPool<byte>.Shared.Rent(raw.Length);
            raw.CopyTo(owner.Memory.Span);
            return new PrecompressedZipPayload(owner.Memory[..raw.Length], crc, raw.Length, Method: 0, Owner: owner);
        }

        var ms = threadCompressionBuffer;
        if (ms is null)
        {
            ms = new MemoryStream(Math.Max(256, Math.Min(raw.Length, 65536)));
            threadCompressionBuffer = ms;
        }
        else
        {
            ms.SetLength(0);
            ms.Position = 0;
        }

        using (var compressor = level.Open(ms))
        {
            compressor.Write(raw);
            if (!padding.IsEmpty)
            {
                compressor.Write(padding);
            }
        }

        int compressedLen = (int)ms.Length;
        byte[] internalBuf = ms.GetBuffer();
        if (ms.Capacity > 1024 * 1024)
        {
            threadCompressionBuffer = null;
        }

        if (!poolResult || compressedLen == 0)
        {
            var copy = compressedLen == 0 ? Array.Empty<byte>() : internalBuf.AsSpan(0, compressedLen).ToArray();
            return new PrecompressedZipPayload(copy, crc, length, Method: (ushort)level.Method);
        }

        var rented = MemoryPool<byte>.Shared.Rent(compressedLen);
        internalBuf.AsSpan(0, compressedLen).CopyTo(rented.Memory.Span);
        return new PrecompressedZipPayload(rented.Memory[..compressedLen], crc, length, Method: (ushort)level.Method, Owner: rented);
    }

    private sealed class BoxedPayload(PrecompressedZipPayload value)
    {
        public PrecompressedZipPayload Value { get; } = value;
    }
}

/// <summary>Optional per-entry fields. The default adds nothing to the entry.</summary>
/// <param name="ExternalAttributes">DOS attributes in the low word, Unix mode in the high word.</param>
/// <param name="UnixModified">UTC modification time for the <c>0x5455</c> extended timestamp field.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ZipEntryMetadata(uint ExternalAttributes, int? UnixModified);

/// <summary>
/// Minimal, spec-compliant streaming ZIP32/ZIP64 writer supporting pre-compressed entries
/// and buffered sequential I/O.
/// </summary>
internal sealed class FastZipWriter : IDisposable, IAsyncDisposable
{
    private const uint LocalFileHeaderSignature = 0x04034B50;
    private const uint CentralDirHeaderSignature = 0x02014B50;
    private const uint Zip64EocdSignature = 0x06064B50;
    private const uint Zip64EocdLocatorSignature = 0x07064B50;
    private const uint EocdSignature = 0x06054B50;
    private const ushort Zip64ExtraTag = 0x0001;
    private const ushort ExtendedTimestampTag = 0x5455;
    private const int ExtendedTimestampLength = 9;
    private static readonly byte[] EmptyDeflateBlock = [0x03, 0x00];
    private const ushort Utf8Flag = 0x0800;
    private const ushort DataDescriptorFlag = 0x0008;
    private const int WriteBufferSize = 256 * 1024;

    private readonly Stream output;
    private readonly bool leaveOpen;
    private readonly (ushort Time, ushort Date) defaultTimestamp;
    private (ushort Time, ushort Date) streamingTimestamp;
    private readonly MemoryStream centralDirectory;
    private byte[] writeBuffer;
    private int writeBufferPos;
    private long writtenBytes;
    private long entryCount;
    private bool hasOpenEntryStream;
    private bool faulted;
    private bool disposed;

    public FastZipWriter(Stream output, bool leaveOpen = false)
    {
        this.output = output ?? throw new ArgumentNullException(nameof(output));
        this.leaveOpen = leaveOpen;
        this.writtenBytes = this.output.CanSeek ? this.output.Position : 0;
        this.writeBuffer = ArrayPool<byte>.Shared.Rent(WriteBufferSize);
        this.centralDirectory = new MemoryStream(64 * 1024);
        this.defaultTimestamp = EncodeDosDateTime(DateTime.UtcNow);
    }

    private static ushort VersionNeeded(ushort method, bool zip64)
        => (method, zip64) switch
        {
            ((ushort)ZipCompressionMethod.BZip2, _) => 46,
            (_, true) => 45,
            _ => 20,
        };

    public void WritePrecompressedEntry(string entryName, in PrecompressedZipPayload payload, DateTime? lastWriteTime = null, ZipEntryMetadata metadata = default)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        if (this.hasOpenEntryStream)
        {
            throw new InvalidOperationException("Cannot write an entry while a streaming entry is still open.");
        }

        if (this.faulted)
        {
            throw new InvalidOperationException("Cannot write to a faulted FastZipWriter.");
        }

        if (entryName.Contains('\\', StringComparison.Ordinal))
        {
            entryName = entryName.Replace('\\', '/');
        }

        long localHeaderOffset = this.writtenBytes;
        long compressedSize = payload.CompressedData.Length;
        long uncompressedSize = payload.UncompressedLength;
        var timestamp = lastWriteTime.HasValue ? EncodeDosDateTime(lastWriteTime.Value) : this.defaultTimestamp;

        int maxNameBytes = Encoding.UTF8.GetMaxByteCount(entryName.Length);
        byte[]? rentedName = maxNameBytes > 512 ? ArrayPool<byte>.Shared.Rent(maxNameBytes) : null;
        try
        {
            Span<byte> nameBuf = rentedName is not null ? rentedName : stackalloc byte[512];
            int nameLen;
            ushort flags;
            if (entryName.Length <= nameBuf.Length && Ascii.FromUtf16(entryName.AsSpan(), nameBuf, out int asciiLen) == OperationStatus.Done)
            {
                nameLen = asciiLen;
                flags = 0;
            }
            else
            {
                nameLen = Encoding.UTF8.GetBytes(entryName.AsSpan(), nameBuf);
                flags = Utf8Flag;
            }

            if (nameLen > ushort.MaxValue)
            {
                throw new ArgumentException("Encoded ZIP entry name exceeds the 65535-byte limit.", nameof(entryName));
            }

            ReadOnlySpan<byte> nameBytes = nameBuf[..nameLen];

            bool needsZip64Sizes = compressedSize >= uint.MaxValue || uncompressedSize >= uint.MaxValue;
            bool needsZip64Offset = localHeaderOffset >= uint.MaxValue;
            ushort versionNeeded = VersionNeeded(payload.Method, needsZip64Sizes || needsZip64Offset);

            Span<byte> lfh = stackalloc byte[30 + 20];
            BinaryPrimitives.WriteUInt32LittleEndian(lfh[0..4], LocalFileHeaderSignature);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh[4..6], versionNeeded);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh[6..8], flags);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh[8..10], payload.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh[10..12], timestamp.Time);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh[12..14], timestamp.Date);
            BinaryPrimitives.WriteUInt32LittleEndian(lfh[14..18], payload.Crc32);
            BinaryPrimitives.WriteUInt32LittleEndian(lfh[18..22], needsZip64Sizes ? uint.MaxValue : (uint)compressedSize);
            BinaryPrimitives.WriteUInt32LittleEndian(lfh[22..26], needsZip64Sizes ? uint.MaxValue : (uint)uncompressedSize);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh[26..28], (ushort)nameLen);

            int extraLen = 0;
            if (needsZip64Sizes)
            {
                extraLen = 20;
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[30..32], Zip64ExtraTag);
                BinaryPrimitives.WriteUInt16LittleEndian(lfh[32..34], 16);
                BinaryPrimitives.WriteUInt64LittleEndian(lfh[34..42], (ulong)uncompressedSize);
                BinaryPrimitives.WriteUInt64LittleEndian(lfh[42..50], (ulong)compressedSize);
            }

            BinaryPrimitives.WriteUInt16LittleEndian(lfh[28..30], (ushort)(extraLen + (metadata.UnixModified.HasValue ? ExtendedTimestampLength : 0)));

            this.WriteBuffered(lfh[..30]);
            this.WriteBuffered(nameBytes);
            if (extraLen > 0)
            {
                this.WriteBuffered(lfh.Slice(30, extraLen));
            }

            if (metadata.UnixModified is { } modified)
            {
                Span<byte> extended = stackalloc byte[ExtendedTimestampLength];
                WriteExtendedTimestamp(extended, modified);
                this.WriteBuffered(extended);
            }

            if (compressedSize > 0)
            {
                this.WriteBuffered(payload.CompressedData.Span);
            }

            this.AppendCentralDirectoryEntry(
                nameBytes,
                flags,
                payload.Method,
                payload.Crc32,
                compressedSize,
                uncompressedSize,
                localHeaderOffset,
                timestamp: timestamp,
                metadata: metadata);
            this.entryCount++;
        }
        finally
        {
            if (rentedName is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedName);
            }
        }
    }

    public void WriteRawEntry(string entryName, ReadOnlySpan<byte> rawData, ZipEntryCompression level)
    {
        var payload = PrecompressedZipPayload.Compress(rawData, level);
        try
        {
            this.WritePrecompressedEntry(entryName, in payload);
        }
        finally
        {
            payload.Owner?.Dispose();
        }
    }

    public Stream OpenEntryStream(string entryName, ZipEntryCompression level, DateTime? lastWriteTime = null)
    {
        ObjectDisposedException.ThrowIf(this.disposed, this);
        if (this.hasOpenEntryStream)
        {
            throw new InvalidOperationException("Cannot open a new streaming entry while another is still open.");
        }

        if (this.faulted)
        {
            throw new InvalidOperationException("Cannot open an entry on a faulted FastZipWriter.");
        }

        if (entryName.Contains('\\', StringComparison.Ordinal))
        {
            entryName = entryName.Replace('\\', '/');
        }

        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);
        if (nameBytes.Length > ushort.MaxValue)
        {
            throw new ArgumentException("Encoded ZIP entry name exceeds the 65535-byte limit.", nameof(entryName));
        }

        if (!Enum.IsDefined(level.Level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Unsupported compression level.");
        }

        bool canPatchHeader = this.output.CanSeek;
        if (!canPatchHeader && level.Method == ZipCompressionMethod.Store)
        {
            throw new NotSupportedException("Stored (uncompressed) streaming entries require a seekable output stream.");
        }

        this.FlushBuffer();

        long localHeaderOffset = this.writtenBytes;
        ushort flags = (ushort)((nameBytes.Length == entryName.Length ? 0 : Utf8Flag) | (canPatchHeader ? 0 : DataDescriptorFlag));
        ushort method = (ushort)level.Method;
        this.streamingTimestamp = lastWriteTime.HasValue ? EncodeDosDateTime(lastWriteTime.Value) : this.defaultTimestamp;

        // Declare ZIP64 size sentinels and extra field upfront so seekable patching and sequential readers agree on 64-bit sizes.
        Span<byte> lfh = stackalloc byte[30];
        BinaryPrimitives.WriteUInt32LittleEndian(lfh[0..4], LocalFileHeaderSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh[4..6], VersionNeeded(method, zip64: true));
        BinaryPrimitives.WriteUInt16LittleEndian(lfh[6..8], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh[8..10], method);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh[10..12], this.streamingTimestamp.Time);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh[12..14], this.streamingTimestamp.Date);
        BinaryPrimitives.WriteUInt32LittleEndian(lfh[14..18], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(lfh[18..22], uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(lfh[22..26], uint.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh[26..28], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(lfh[28..30], 20);

        Span<byte> zip64Extra = stackalloc byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(zip64Extra[0..2], Zip64ExtraTag);
        BinaryPrimitives.WriteUInt16LittleEndian(zip64Extra[2..4], 16);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64Extra[4..12], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64Extra[12..20], 0);

        try
        {
            this.output.Write(lfh);
            this.output.Write(nameBytes);
            this.output.Write(zip64Extra);
            this.writtenBytes += 30 + nameBytes.Length + 20;
        }
        catch
        {
            this.faulted = true;
            throw;
        }

        this.hasOpenEntryStream = true;
        return new StreamingEntryStream(this, nameBytes, flags, method, level, localHeaderOffset, canPatchHeader);
    }

    private void CompleteStreamingEntry(
        byte[] nameBytes,
        ushort flags,
        ushort method,
        uint crc32,
        long compressedSize,
        long uncompressedSize,
        long localHeaderOffset,
        bool canPatchHeader)
    {
        try
        {
            if (this.faulted)
            {
                return;
            }

            this.writtenBytes += compressedSize;

            if (canPatchHeader)
            {
                long endPos = this.output.Position;
                this.output.Position = localHeaderOffset + 14;
                Span<byte> crcBuf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(crcBuf, crc32);
                this.output.Write(crcBuf);

                this.output.Position = localHeaderOffset + 30 + nameBytes.Length + 4;
                Span<byte> sizesBuf = stackalloc byte[16];
                BinaryPrimitives.WriteUInt64LittleEndian(sizesBuf[0..8], (ulong)uncompressedSize);
                BinaryPrimitives.WriteUInt64LittleEndian(sizesBuf[8..16], (ulong)compressedSize);
                this.output.Write(sizesBuf);
                this.output.Position = endPos;
            }
            else
            {
                Span<byte> descriptor = stackalloc byte[24];
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor[0..4], 0x08074B50);
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..8], crc32);
                BinaryPrimitives.WriteUInt64LittleEndian(descriptor[8..16], (ulong)compressedSize);
                BinaryPrimitives.WriteUInt64LittleEndian(descriptor[16..24], (ulong)uncompressedSize);
                this.output.Write(descriptor);
                this.writtenBytes += 24;
            }

            this.AppendCentralDirectoryEntry(
                nameBytes,
                flags,
                method,
                crc32,
                compressedSize,
                uncompressedSize,
                localHeaderOffset,
                forceZip64Sizes: true);
            this.entryCount++;
        }
        catch
        {
            this.faulted = true;
            throw;
        }
        finally
        {
            this.hasOpenEntryStream = false;
        }
    }

    private (ushort Time, ushort Date) CurrentTimestamp => this.hasOpenEntryStream ? this.streamingTimestamp : this.defaultTimestamp;

    private void AppendCentralDirectoryEntry(
        ReadOnlySpan<byte> nameBytes,
        ushort flags,
        ushort method,
        uint crc32,
        long compressedSize,
        long uncompressedSize,
        long localHeaderOffset,
        bool forceZip64Sizes = false,
        (ushort Time, ushort Date)? timestamp = null,
        ZipEntryMetadata metadata = default)
    {
        bool z64Uncomp = forceZip64Sizes || uncompressedSize >= uint.MaxValue;
        bool z64Comp = forceZip64Sizes || compressedSize >= uint.MaxValue;
        bool z64Offset = localHeaderOffset >= uint.MaxValue;
        bool needsZip64 = z64Uncomp || z64Comp || z64Offset;

        int extraDataLen = (z64Uncomp ? 8 : 0) + (z64Comp ? 8 : 0) + (z64Offset ? 8 : 0);
        int zip64Len = needsZip64 ? 4 + extraDataLen : 0;
        int extraTotalLen = zip64Len + (metadata.UnixModified.HasValue ? ExtendedTimestampLength : 0);
        ushort versionNeeded = VersionNeeded(method, needsZip64);
        var entryTimestamp = timestamp ?? this.CurrentTimestamp;

        Span<byte> cd = stackalloc byte[46 + 28];
        BinaryPrimitives.WriteUInt32LittleEndian(cd[0..4], CentralDirHeaderSignature);
        // A Unix mode in the attributes is honored only when the entry says Unix made it.
        int madeBy = (metadata.ExternalAttributes >> 16) != 0 ? versionNeeded | (3 << 8) : versionNeeded;
        BinaryPrimitives.WriteUInt16LittleEndian(cd[4..6], (ushort)madeBy);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[6..8], versionNeeded);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[8..10], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[10..12], method);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[12..14], entryTimestamp.Time);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[14..16], entryTimestamp.Date);
        BinaryPrimitives.WriteUInt32LittleEndian(cd[16..20], crc32);
        BinaryPrimitives.WriteUInt32LittleEndian(cd[20..24], z64Comp ? uint.MaxValue : (uint)compressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(cd[24..28], z64Uncomp ? uint.MaxValue : (uint)uncompressedSize);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[28..30], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[30..32], (ushort)extraTotalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[32..34], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[34..36], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(cd[36..38], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(cd[38..42], metadata.ExternalAttributes);
        BinaryPrimitives.WriteUInt32LittleEndian(cd[42..46], z64Offset ? uint.MaxValue : (uint)localHeaderOffset);

        this.centralDirectory.Write(cd[..46]);
        this.centralDirectory.Write(nameBytes);

        if (needsZip64)
        {
            int pos = 46;
            BinaryPrimitives.WriteUInt16LittleEndian(cd.Slice(pos, 2), Zip64ExtraTag);
            pos += 2;
            BinaryPrimitives.WriteUInt16LittleEndian(cd.Slice(pos, 2), (ushort)extraDataLen);
            pos += 2;
            if (z64Uncomp)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(cd.Slice(pos, 8), (ulong)uncompressedSize);
                pos += 8;
            }

            if (z64Comp)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(cd.Slice(pos, 8), (ulong)compressedSize);
                pos += 8;
            }

            if (z64Offset)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(cd.Slice(pos, 8), (ulong)localHeaderOffset);
                pos += 8;
            }

            this.centralDirectory.Write(cd.Slice(46, zip64Len));
        }

        if (metadata.UnixModified is { } modified)
        {
            Span<byte> extended = stackalloc byte[ExtendedTimestampLength];
            WriteExtendedTimestamp(extended, modified);
            this.centralDirectory.Write(extended);
        }
    }

    private static void WriteExtendedTimestamp(Span<byte> field, int modified)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(field, ExtendedTimestampTag);
        BinaryPrimitives.WriteUInt16LittleEndian(field[2..], ExtendedTimestampLength - 4);
        field[4] = 1; // Only the modification time follows.
        BinaryPrimitives.WriteInt32LittleEndian(field[5..], modified);
    }

    private void WriteBuffered(ReadOnlySpan<byte> data)
    {
        this.writtenBytes += data.Length;

        if (this.writeBufferPos + data.Length <= this.writeBuffer.Length)
        {
            data.CopyTo(this.writeBuffer.AsSpan(this.writeBufferPos));
            this.writeBufferPos += data.Length;
            return;
        }

        try
        {
            if (this.writeBufferPos > 0)
            {
                this.output.Write(this.writeBuffer, 0, this.writeBufferPos);
                this.writeBufferPos = 0;
            }

            if (data.Length >= this.writeBuffer.Length)
            {
                this.output.Write(data);
            }
            else
            {
                data.CopyTo(this.writeBuffer);
                this.writeBufferPos = data.Length;
            }
        }
        catch
        {
            this.faulted = true;
            throw;
        }
    }

    private void FlushBuffer()
    {
        if (this.writeBufferPos > 0)
        {
            try
            {
                this.output.Write(this.writeBuffer, 0, this.writeBufferPos);
                this.writeBufferPos = 0;
            }
            catch
            {
                this.faulted = true;
                throw;
            }
        }
    }

    private void FinishArchive()
    {
        long cdOffset = this.writtenBytes;
        long cdSize = this.centralDirectory.Length;

        if (cdSize > 0)
        {
            this.FlushBuffer();
            this.output.Write(this.centralDirectory.GetBuffer(), 0, (int)cdSize);
            this.writtenBytes += cdSize;
        }

        bool needsZip64Eocd = this.entryCount >= ushort.MaxValue
            || cdSize >= uint.MaxValue
            || cdOffset >= uint.MaxValue;

        if (needsZip64Eocd)
        {
            long zip64EocdOffset = this.writtenBytes;
            Span<byte> z64 = stackalloc byte[56 + 20];
            BinaryPrimitives.WriteUInt32LittleEndian(z64[0..4], Zip64EocdSignature);
            BinaryPrimitives.WriteUInt64LittleEndian(z64[4..12], 44);
            BinaryPrimitives.WriteUInt16LittleEndian(z64[12..14], 45);
            BinaryPrimitives.WriteUInt16LittleEndian(z64[14..16], 45);
            BinaryPrimitives.WriteUInt32LittleEndian(z64[16..20], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(z64[20..24], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(z64[24..32], (ulong)this.entryCount);
            BinaryPrimitives.WriteUInt64LittleEndian(z64[32..40], (ulong)this.entryCount);
            BinaryPrimitives.WriteUInt64LittleEndian(z64[40..48], (ulong)cdSize);
            BinaryPrimitives.WriteUInt64LittleEndian(z64[48..56], (ulong)cdOffset);

            BinaryPrimitives.WriteUInt32LittleEndian(z64[56..60], Zip64EocdLocatorSignature);
            BinaryPrimitives.WriteUInt32LittleEndian(z64[60..64], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(z64[64..72], (ulong)zip64EocdOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(z64[72..76], 1);

            this.WriteBuffered(z64);
        }

        Span<byte> eocd = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[0..4], EocdSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[4..6], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[6..8], 0);
        ushort clampedCount = this.entryCount >= ushort.MaxValue ? ushort.MaxValue : (ushort)this.entryCount;
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[8..10], clampedCount);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[10..12], clampedCount);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[12..16], cdSize >= uint.MaxValue ? uint.MaxValue : (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd[16..20], cdOffset >= uint.MaxValue ? uint.MaxValue : (uint)cdOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd[20..22], 0);

        this.WriteBuffered(eocd);
        this.FlushBuffer();
    }

    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        if (this.hasOpenEntryStream)
        {
            this.faulted = true;
        }

        this.disposed = true;
        try
        {
            if (!this.faulted)
            {
                this.FinishArchive();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(this.writeBuffer);
            this.writeBuffer = Array.Empty<byte>();
            this.centralDirectory.Dispose();
            if (!this.leaveOpen)
            {
                this.output.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed)
        {
            return;
        }

        if (this.hasOpenEntryStream)
        {
            this.faulted = true;
        }

        this.disposed = true;
        try
        {
            if (!this.faulted)
            {
                this.FinishArchive();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(this.writeBuffer);
            this.writeBuffer = Array.Empty<byte>();
            await this.centralDirectory.DisposeAsync().ConfigureAwait(false);
            if (!this.leaveOpen)
            {
                await this.output.DisposeAsync().ConfigureAwait(false);
            }
        }
    }


    private static (ushort Time, ushort Date) EncodeDosDateTime(DateTime value)
    {
        int year = Math.Clamp(value.Year, 1980, 2107) - 1980;
        ushort date = (ushort)((year << 9) | (value.Month << 5) | value.Day);
        ushort time = (ushort)((value.Hour << 11) | (value.Minute << 5) | (value.Second >> 1));
        return (time, date);
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesWritten { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        // SharpZipLib's BZip2OutputStream suppresses final block write and flush errors in Dispose.
        public ExceptionDispatchInfo? FinalizationFailure { get; private set; }

        public override void Flush()
        {
            try
            {
                inner.Flush();
            }
            catch (Exception ex)
            {
                this.FinalizationFailure = ExceptionDispatchInfo.Capture(ex);
                throw;
            }
        }

        public override void WriteByte(byte value)
        {
            try
            {
                inner.WriteByte(value);
                this.BytesWritten++;
            }
            catch (Exception ex)
            {
                this.FinalizationFailure = ExceptionDispatchInfo.Capture(ex);
                throw;
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            this.BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            this.BytesWritten += buffer.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            this.BytesWritten += buffer.Length;
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            this.BytesWritten += count;
        }
    }

    private sealed class StreamingEntryStream : Stream
    {
        private readonly FastZipWriter owner;
        private readonly byte[] nameBytes;
        private readonly ushort flags;
        private readonly ushort method;
        private readonly long localHeaderOffset;
        private readonly bool canPatchHeader;
        private readonly CountingStream countingStream;
        private readonly Stream targetStream;
        private uint crc = 0xFFFFFFFFu;
        private long uncompressedSize;
        private bool closed;

        public StreamingEntryStream(
            FastZipWriter owner,
            byte[] nameBytes,
            ushort flags,
            ushort method,
            ZipEntryCompression level,
            long localHeaderOffset,
            bool canPatchHeader)
        {
            this.owner = owner;
            this.nameBytes = nameBytes;
            this.flags = flags;
            this.method = method;
            this.localHeaderOffset = localHeaderOffset;
            this.canPatchHeader = canPatchHeader;
            this.countingStream = new CountingStream(owner.output);
            this.targetStream = method == 0 ? this.countingStream : level.Open(this.countingStream);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !this.closed;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            ObjectDisposedException.ThrowIf(this.closed, this);
            try
            {
                this.targetStream.Flush();
            }
            catch
            {
                this.owner.faulted = true;
                throw;
            }
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this.closed, this);
            try
            {
                await this.targetStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                this.owner.faulted = true;
                throw;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(this.closed, this);
            try
            {
                this.targetStream.Write(buffer, offset, count);
            }
            catch
            {
                this.owner.faulted = true;
                throw;
            }

            this.crc = FastCrc32.Update(this.crc, buffer.AsSpan(offset, count));
            this.uncompressedSize += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(this.closed, this);
            try
            {
                this.targetStream.Write(buffer);
            }
            catch
            {
                this.owner.faulted = true;
                throw;
            }

            this.crc = FastCrc32.Update(this.crc, buffer);
            this.uncompressedSize += buffer.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(this.closed, this);
            try
            {
                await this.targetStream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                this.owner.faulted = true;
                throw;
            }

            this.crc = FastCrc32.Update(this.crc, buffer.Span);
            this.uncompressedSize += buffer.Length;
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(this.closed, this);
            try
            {
                await this.targetStream.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                this.owner.faulted = true;
                throw;
            }

            this.crc = FastCrc32.Update(this.crc, buffer.AsSpan(offset, count));
            this.uncompressedSize += count;
        }

        private bool NeedsEmptyDeflateBlock => this.method == 8 && this.countingStream.BytesWritten == 0;

        private void CompleteEntry()
        {
            this.countingStream.FinalizationFailure?.Throw();
            this.owner.CompleteStreamingEntry(
                this.nameBytes,
                this.flags,
                this.method,
                ~this.crc,
                this.countingStream.BytesWritten,
                this.uncompressedSize,
                this.localHeaderOffset,
                this.canPatchHeader);
        }

        protected override void Dispose(bool disposing)
        {
            if (!this.closed && disposing)
            {
                this.closed = true;
                if (this.owner.faulted)
                {
                    this.owner.hasOpenEntryStream = false;
                }
                else
                {
                    try
                    {
                        if (this.method != 0)
                        {
                            this.targetStream.Dispose();
                            if (this.NeedsEmptyDeflateBlock)
                            {
                                this.countingStream.Write(EmptyDeflateBlock);
                            }
                        }

                        this.CompleteEntry();
                    }
                    catch
                    {
                        this.owner.faulted = true;
                        this.owner.hasOpenEntryStream = false;
                        throw;
                    }
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!this.closed)
            {
                this.closed = true;
                if (this.owner.faulted)
                {
                    this.owner.hasOpenEntryStream = false;
                }
                else
                {
                    try
                    {
                        if (this.method != 0)
                        {
                            await this.targetStream.DisposeAsync().ConfigureAwait(false);
                            if (this.NeedsEmptyDeflateBlock)
                            {
                                await this.countingStream.WriteAsync(EmptyDeflateBlock).ConfigureAwait(false);
                            }
                        }

                        this.CompleteEntry();
                    }
                    catch
                    {
                        this.owner.faulted = true;
                        this.owner.hasOpenEntryStream = false;
                        throw;
                    }
                }
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
