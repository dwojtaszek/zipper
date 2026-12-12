using System.IO.Compression;
using System.Text;
using Xunit;
using Zipper.LoadFiles;
using Zipper.Profiles;

namespace Zipper.Tests;

public sealed class FastZipWriterTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BZip2_FinalBlockWriteFailure_AbortsArchive(bool useAsync)
    {
        using var output = new FailingOutput();
        using var writer = new FastZipWriter(output, leaveOpen: true);
        var entry = writer.OpenEntryStream("entry", new ZipEntryCompression(Config.ZipCompressionMethod.BZip2));
        entry.WriteByte(42);
        output.FailNextWrite = true;
        if (useAsync)
        {
            await Assert.ThrowsAsync<IOException>(() => entry.DisposeAsync().AsTask());
        }
        else
        {
            Assert.Throws<IOException>(() => entry.Dispose());
        }

        Assert.False(output.FailNextWrite);
        Assert.Throws<InvalidOperationException>(() => writer.OpenEntryStream("next", CompressionLevel.Fastest));
    }

    private sealed class FailingOutput : MemoryStream
    {
        public bool FailNextWrite { get; set; }

        public override void WriteByte(byte value)
        {
            if (this.FailNextWrite)
            {
                this.FailNextWrite = false;
                throw new IOException("Final block write failed.");
            }

            base.WriteByte(value);
        }
    }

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

    [Fact]
    public async Task FastZipWriter_EdgePathsAndAsyncStreaming_CoveredAndValid()
    {
        // Static cache across all CompressionLevels + cache hit + large uncached payload
        byte[] small = Encoding.UTF8.GetBytes("static payload " + new string('Z', 64));
        foreach (var level in new[] { CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal, CompressionLevel.SmallestSize })
        {
            var first = PrecompressedZipPayload.GetOrCompressStatic(small, level);
            var second = PrecompressedZipPayload.GetOrCompressStatic(small, level);
            Assert.Equal(first.Crc32, second.Crc32);
            Assert.Equal(first.CompressedData.Length, second.CompressedData.Length);
        }

        byte[] large = new byte[300 * 1024];
        Array.Fill(large, (byte)0x42);
        var largePayload = PrecompressedZipPayload.GetOrCompressStatic(large, CompressionLevel.Fastest);
        largePayload.Owner?.Dispose();

        // Async streaming entry, empty deflate entry, long name (> 512 bytes), backslash normalization, and guards
        await using var ms = new MemoryStream();
        await using (var writer = new FastZipWriter(ms, leaveOpen: true))
        {
            writer.WriteRawEntry("dir\\sub\\file.txt", small, CompressionLevel.Optimal);
            string longName = new string('a', 600) + ".txt";
            writer.WriteRawEntry(longName, small, CompressionLevel.Fastest);

            Assert.Throws<ArgumentException>(() => writer.WriteRawEntry(new string('é', 33000), small, CompressionLevel.Fastest));
            Assert.Throws<ArgumentOutOfRangeException>(() => writer.OpenEntryStream("bad.txt", (CompressionLevel)99));

            await using (var emptyStream = writer.OpenEntryStream("empty_deflate.txt", CompressionLevel.Fastest))
            {
                Assert.True(emptyStream.CanWrite);
                Assert.Throws<InvalidOperationException>(() => writer.WriteRawEntry("blocked.txt", small, CompressionLevel.Fastest));
                Assert.Throws<InvalidOperationException>(() => writer.OpenEntryStream("blocked2.txt", CompressionLevel.Fastest));
            }

            Stream closedRef;
            await using (var asyncStream = writer.OpenEntryStream("async_stream.txt", CompressionLevel.Fastest))
            {
                closedRef = asyncStream;
                await asyncStream.WriteAsync(small.AsMemory());
                await asyncStream.WriteAsync(small, 0, small.Length, CancellationToken.None);
                asyncStream.Write(small, 0, small.Length);
                asyncStream.Flush();
                await asyncStream.FlushAsync(CancellationToken.None);
            }

            Assert.False(closedRef.CanWrite);
            Assert.Throws<ObjectDisposedException>(() => closedRef.Write(small));
        }

        ms.Position = 0;
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.NotNull(archive.GetEntry("dir/sub/file.txt"));
        Assert.NotNull(archive.GetEntry("empty_deflate.txt"));
        Assert.NotNull(archive.GetEntry("async_stream.txt"));

        // Non-seekable NoCompression guard
        using var backing = new MemoryStream();
        using var nonSeekable = new NonSeekableWriteStream(backing);
        using var nsWriter = new FastZipWriter(nonSeekable, leaveOpen: true);
        Assert.Throws<NotSupportedException>(() => nsWriter.OpenEntryStream("stored.dat", CompressionLevel.NoCompression));
    }

    [Fact]
    public void ValidatorRunner_LargeUtf8Dat_ExercisesParallelValidationAndDuplicateFallback()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "zipper_parallel_val_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string validPath = Path.Combine(tempDir, "valid_large.dat");
            string dupPath = Path.Combine(tempDir, "dup_large.dat");
            string payloadPad = new string('X', 180);

            // > 4 MiB valid DAT file (~22,000 rows * ~220 bytes)
            using (var sw = new StreamWriter(validPath, false, new UTF8Encoding(false)))
            {
                sw.Write("þControl Numberþ\x14þDescriptionþ\r\n");
                for (int i = 1; i <= 22000; i++)
                {
                    sw.Write($"þDOC{i:D8}þ\x14þ{payloadPad}þ\r\n");
                }
            }

            var runner = new Zipper.Validation.ValidatorRunner();
            var validReport = runner.ValidateLoadFile(validPath, "dat", null, "\r\n");
            Assert.False(validReport.HasErrors);

            // > 4 MiB DAT file with duplicate ID near the end (triggers parallel merge / sequential fallback)
            using (var sw = new StreamWriter(dupPath, false, new UTF8Encoding(false)))
            {
                sw.Write("þControl Numberþ\x14þDescriptionþ\r\n");
                for (int i = 1; i <= 22000; i++)
                {
                    int id = i == 21999 ? 1 : i;
                    sw.Write($"þDOC{id:D8}þ\x14þ{payloadPad}þ\r\n");
                }
            }

            var dupReport = runner.ValidateLoadFile(dupPath, "dat", null, "\r\n");
            Assert.True(dupReport.HasErrors);
            Assert.NotEmpty(dupReport.Findings);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal, 150_000)]
    [InlineData(CompressionLevel.Fastest, 70_000)]
    [InlineData(CompressionLevel.NoCompression, 70_000)]
    public void CompressWithRandomPadding_MultiBlockAndStore_RoundTripsExactBytes(CompressionLevel level, int paddingLength)
    {
        byte[] content = Encoding.UTF8.GetBytes("%PDF-1.4\n1 0 obj\n<< /Type /Catalog >>\nendobj\n%%EOF\n");
        byte[] padding = new byte[paddingLength];
        new Random(12345).NextBytes(padding);

        byte[] expected = new byte[content.Length + padding.Length];
        Buffer.BlockCopy(content, 0, expected, 0, content.Length);
        Buffer.BlockCopy(padding, 0, expected, content.Length, padding.Length);

        using var ms = new MemoryStream();
        using (var writer = new FastZipWriter(ms, leaveOpen: true))
        {
            var payload = PrecompressedZipPayload.CompressWithRandomPadding(content, padding, level);
            try
            {
                writer.WritePrecompressedEntry("folder_001/doc.pdf", in payload);
            }
            finally
            {
                payload.Owner?.Dispose();
            }

            var emptyPrefixPayload = PrecompressedZipPayload.CompressWithRandomPadding(ReadOnlySpan<byte>.Empty, padding.AsSpan(0, 1024), level);
            try
            {
                writer.WritePrecompressedEntry("folder_001/padonly.bin", in emptyPrefixPayload);
            }
            finally
            {
                emptyPrefixPayload.Owner?.Dispose();
            }
        }

        ms.Position = 0;
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: true);
        var entry = archive.GetEntry("folder_001/doc.pdf");
        Assert.NotNull(entry);
        using var entryStream = entry!.Open();
        using var actualMs = new MemoryStream();
        entryStream.CopyTo(actualMs);
        Assert.Equal(expected, actualMs.ToArray());

        var padOnly = archive.GetEntry("folder_001/padonly.bin");
        Assert.NotNull(padOnly);
        using var padStream = padOnly!.Open();
        using var actualPadMs = new MemoryStream();
        padStream.CopyTo(actualPadMs);
        Assert.Equal(padding.AsSpan(0, 1024).ToArray(), actualPadMs.ToArray());
    }

    [Fact]
    public void ValidateLoadFile_SimpleUtf8CsvFastPath_ValidatesAndDetectsDuplicatesAndQuotes()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper-csv-fast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var validPath = Path.Combine(tempDir, "valid.csv");
            var dupPath = Path.Combine(tempDir, "dup.csv");
            var quotedPath = Path.Combine(tempDir, "quoted.csv");

            File.WriteAllText(validPath, "Control Number,File Path\r\nDOC00000001,folder_001/a.pdf\r\nDOC00000002,folder_001/b.pdf\r\n", new UTF8Encoding(false));
            File.WriteAllText(dupPath, "Control Number,File Path\r\nDOC00000001,folder_001/a.pdf\r\nDOC00000001,folder_001/b.pdf\r\n", new UTF8Encoding(false));
            File.WriteAllText(quotedPath, "Control Number,File Path\r\n\"DOC00000001\",\"folder_001/a,b.pdf\"\r\n", new UTF8Encoding(false));

            var runner = new Zipper.Validation.ValidatorRunner();
            Assert.False(runner.ValidateLoadFile(validPath, "csv", null, "\r\n").HasErrors);
            Assert.True(runner.ValidateLoadFile(dupPath, "csv", null, "\r\n").HasErrors);
            Assert.False(runner.ValidateLoadFile(quotedPath, "csv", null, "\r\n").HasErrors);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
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
