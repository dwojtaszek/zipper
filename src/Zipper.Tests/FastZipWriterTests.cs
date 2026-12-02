using System.IO.Compression;
using System.Text;
using Xunit;
using Zipper.LoadFiles;
using Zipper.Profiles;

namespace Zipper.Tests;

public sealed class FastZipWriterTests
{
    [Fact]
    public void WriteRawEntry_StoreAndDeflateAndUtf8Name_RoundTrips()
    {
        using var ms = new MemoryStream();
        byte[] payload = Encoding.UTF8.GetBytes("hello fast zip writer world " + new string('A', 200));

        using (var writer = new FastZipWriter(ms, leaveOpen: true))
        {
            writer.WriteRawEntry("store.txt", payload, CompressionLevel.NoCompression);
            writer.WriteRawEntry("deflate_café.txt", payload, CompressionLevel.Fastest);
            writer.WriteRawEntry("empty.txt", ReadOnlySpan<byte>.Empty, CompressionLevel.Fastest);
        }

        ms.Position = 0;
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.Equal(3, archive.Entries.Count);

        foreach (string name in new[] { "store.txt", "deflate_café.txt" })
        {
            var entry = archive.GetEntry(name);
            Assert.NotNull(entry);
            using var reader = new MemoryStream();
            using (var es = entry.Open())
            {
                es.CopyTo(reader);
            }

            Assert.Equal(payload, reader.ToArray());
        }

        Assert.Equal(0, archive.GetEntry("empty.txt")!.Length);
    }

    [Fact]
    public void OpenEntryStream_SeekableWithPrefix_PreservesPrefixAndReadsBack()
    {
        using var ms = new MemoryStream();
        byte[] prefix = Enumerable.Repeat((byte)0x5A, 128).ToArray();
        ms.Write(prefix);
        byte[] content = Encoding.UTF8.GetBytes("streamed content with seekable prefix");

        using (var writer = new FastZipWriter(ms, leaveOpen: true))
        {
            using var entryStream = writer.OpenEntryStream("loadfile.dat", CompressionLevel.Fastest);
            entryStream.Write(content);
        }

        byte[] allBytes = ms.ToArray();
        Assert.Equal(prefix, allBytes[..128]);

        using var readMs = new MemoryStream(allBytes);
        using var archive = new ZipArchive(readMs, ZipArchiveMode.Read);
        var entry = archive.GetEntry("loadfile.dat");
        Assert.NotNull(entry);
        using var actual = new MemoryStream();
        using (var es = entry.Open())
        {
            es.CopyTo(actual);
        }

        Assert.Equal(content, actual.ToArray());
    }

    [Fact]
    public void OpenEntryStream_NonSeekableStream_WritesConsistentZip64Descriptor()
    {
        using var backing = new MemoryStream();
        using var nonSeekable = new NonSeekableWriteStream(backing);
        byte[] content = Encoding.ASCII.GetBytes("123456789");

        using (var writer = new FastZipWriter(nonSeekable, leaveOpen: true))
        {
            using var entryStream = writer.OpenEntryStream("streamed.dat", CompressionLevel.Fastest);
            entryStream.Write(content);
        }

        byte[] archiveBytes = backing.ToArray();

        // Verify local header declares ZIP64 size sentinels and ZIP64 extra field.
        Assert.Equal(uint.MaxValue, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(archiveBytes.AsSpan(18, 4)));
        Assert.Equal(uint.MaxValue, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(archiveBytes.AsSpan(22, 4)));
        Assert.Equal((ushort)20, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(archiveBytes.AsSpan(28, 2)));
        int extraOffset = 30 + "streamed.dat".Length;
        Assert.Equal((ushort)0x0001, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(archiveBytes.AsSpan(extraOffset, 2)));

        // Verify sequential reading with SharpZipLib ZipInputStream.
        using (var seqMs = new MemoryStream(archiveBytes))
        using (var zis = new ICSharpCode.SharpZipLib.Zip.ZipInputStream(seqMs))
        {
            var seqEntry = zis.GetNextEntry();
            Assert.NotNull(seqEntry);
            Assert.Equal("streamed.dat", seqEntry.Name);
            using var seqOut = new MemoryStream();
            zis.CopyTo(seqOut);
            Assert.Equal(content, seqOut.ToArray());
        }

        // Verify central directory + 24-byte ZIP64 descriptor with standard known-answer CRC-32 (0xCBF43926).
        using var readMs = new MemoryStream(archiveBytes);
        using var archive = new ZipArchive(readMs, ZipArchiveMode.Read);
        var entry = archive.GetEntry("streamed.dat");
        Assert.NotNull(entry);
        int descriptorOffset = extraOffset + 20 + (int)entry.CompressedLength;
        Assert.Equal(0x08074B50u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(archiveBytes.AsSpan(descriptorOffset, 4)));
        Assert.Equal(0xCBF43926u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(archiveBytes.AsSpan(descriptorOffset + 4, 4)));
        Assert.Equal((ulong)entry.CompressedLength, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(archiveBytes.AsSpan(descriptorOffset + 8, 8)));
        Assert.Equal((ulong)content.Length, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(archiveBytes.AsSpan(descriptorOffset + 16, 8)));
    }

    [Fact]
    public void DatStandardComposer_SpacedHashColumnAlias_UsesSimulatedHash()
    {
        var profile = new ColumnProfile
        {
            Name = "spaced-hash",
            Columns = new List<ColumnDefinition>
            {
                new() { Name = "DOCID", Type = "identifier", Required = true },
                new() { Name = "MD5 HASH", Type = "text", Required = true },
            },
        };

        var request = new FileGenerationRequest
        {
            LoadfileOnly = true,
            Output = new Config.OutputConfig { FileCount = 1, FileType = "pdf" },
            Metadata = new Config.MetadataConfig { ColumnProfile = profile, Seed = 42 },
            Hash = new Config.HashConfig
            {
                Mode = Config.HashMode.Simulated,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 },
            },
        };

        var composer = new DatComposer(request, WriterMode.LoadfileOnly);
        var rows = composer.Compose(Array.Empty<FileData>()).ToList();

        Assert.Single(rows);
        string md5Value = rows[0].Values[1];
        Assert.Equal(32, md5Value.Length);
        Assert.Matches("^[0-9a-f]{32}$", md5Value);
    }

    private sealed class NonSeekableWriteStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
