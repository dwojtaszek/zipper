using System.Text;

using Xunit;
using Zipper.LoadFiles;

namespace Zipper.Tests;

public class LoadFileEmitterTests
{
    /// <summary>
    /// Minimal serializer that renders columns/values verbatim, pipe-delimited,
    /// so emitter behaviour (preamble, EOL, ordering, chaos) is asserted in isolation.
    /// </summary>
    private sealed class FakeSerializer : ILoadFileSerializer
    {
        public string FormatName => "FAKE";

        public string FileExtension => ".fake";

        public string RenderHeader(IReadOnlyList<string> columns) => string.Join("|", columns);

        public string RenderRecord(LoadFileRecord record) =>
            string.Join("|", record.Values);
    }

    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static LoadFileRecord Rec(string id, params (string Col, string Val)[] cells) => new()
    {
        Columns = cells.Select(c => c.Col).ToList(),
        Values = cells.Select(c => c.Val).ToArray(),
        RecordId = id,
    };

    [Fact]
    public async Task NoChaos_WithHeader_WritesHeaderThenRecords()
    {
        using var ms = new MemoryStream();
        var records = new[]
        {
            Rec("1", ("A", "x"), ("B", "y")),
            Rec("2", ("A", "p"), ("B", "q")),
        };

        await LoadFileEmitter.EmitAsync(ms, new FakeSerializer(), new[] { "A", "B" }, records, NoBom, "\n", chaosEngine: null);

        var content = NoBom.GetString(ms.ToArray());
        Assert.Equal("A|B\nx|y\np|q\n", content);
    }

    [Fact]
    public async Task NoChaos_NoHeader_WritesRecordsOnly()
    {
        using var ms = new MemoryStream();
        var records = new[] { Rec("1", ("A", "x")), Rec("2", ("A", "y")) };

        await LoadFileEmitter.EmitAsync(ms, new FakeSerializer(), Array.Empty<string>(), records, NoBom, "\r\n", chaosEngine: null);

        Assert.Equal("x\r\ny\r\n", NoBom.GetString(ms.ToArray()));
    }

    [Fact]
    public async Task NoChaos_EmitsEncodingPreamble()
    {
        using var ms = new MemoryStream();
        var withBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        await LoadFileEmitter.EmitAsync(ms, new FakeSerializer(), Array.Empty<string>(), new[] { Rec("1", ("A", "x")) }, withBom, "\n", chaosEngine: null);

        var bytes = ms.ToArray();
        Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmitAsync_DoesNotWriteBomWhenStreamAlreadyHasBytes(bool useChaos)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x41);
        var withBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        ChaosEngine? chaos = useChaos
            ? new ChaosEngine(2, "0", null, LoadFileFormat.Dat, "|", "\"", "\n", seed: 1)
            : null;

        await LoadFileEmitter.EmitAsync(ms, new FakeSerializer(), Array.Empty<string>(), new[] { Rec("1", ("A", "x")) }, withBom, "\n", chaos);

        var bytes = ms.ToArray();
        Assert.Equal(0x41, bytes[0]);
        Assert.False(bytes.Length >= 4 && bytes[1] == 0xEF && bytes[2] == 0xBB && bytes[3] == 0xBF);
    }

    [Fact]
    public async Task EmitRenderedLinesAsync_ConfiguredEol_WritesPreambleAndRows()
    {
        using var ms = new MemoryStream();
        var withBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        string[] lines = ["A|B", "x|y"];

        await LoadFileEmitter.EmitRenderedLinesAsync(ms, lines, withBom, "\r\n");

        byte[] expected = withBom.GetPreamble().Concat(withBom.GetBytes("A|B\r\nx|y\r\n")).ToArray();
        Assert.Equal(expected, ms.ToArray());
    }

    [Fact]
    public async Task NoChaos_StreamsLargeInputWithoutLoss()
    {
        using var ms = new MemoryStream();
        var records = Enumerable.Range(0, 5000).Select(i => Rec(i.ToString(System.Globalization.CultureInfo.InvariantCulture), ("A", $"v{i}")));

        await LoadFileEmitter.EmitAsync(ms, new FakeSerializer(), Array.Empty<string>(), records, NoBom, "\n", chaosEngine: null);

        var lines = NoBom.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5000, lines.Length);
        Assert.Equal("v0", lines[0]);
        Assert.Equal("v4999", lines[4999]);
    }

    [Fact]
    public async Task Chaos_WithNoTargets_MatchesNoChaosOutput()
    {
        var records = new[] { Rec("1", ("A", "x"), ("B", "y")), Rec("2", ("A", "p"), ("B", "q")) };
        var header = new[] { "A", "B" };

        using var plain = new MemoryStream();
        await LoadFileEmitter.EmitAsync(plain, new FakeSerializer(), header, records, NoBom, "\n", chaosEngine: null);

        // 3 lines total (header + 2 records); zero chaos amount => no interception, no anomalies.
        var chaos = new ChaosEngine(3, "0", null, LoadFileFormat.Dat, "|", "\"", "\n", seed: 1);
        using var chaosMs = new MemoryStream();
        await LoadFileEmitter.EmitAsync(chaosMs, new FakeSerializer(), header, records, NoBom, "\n", chaos);

        Assert.Equal(plain.ToArray(), chaosMs.ToArray());
    }

    [Fact]
    public async Task FileStreamBackgroundWriter_MatchesMemoryStreamByteForByte_IncludingFallbackAndTrailingRows()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"zipper-emitter-parity-{Guid.NewGuid():N}.dat");
        try
        {
            var serializer = new DatSerializer();
            var header = new[] { "Control Number", "Description" };
            var payload = new string('A', 500);
            var hugeFallback = new string('é', 140_000); // > 256 KiB UTF-8 => forces StringBuilder fallback after background writer starts
            var records = Enumerable.Range(1, 1200)
                .Select(i => Rec(
                    i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ("Control Number", $"DOC{i:D8}"),
                    ("Description", i == 700 ? hugeFallback : payload)))
                .ToList();

            using var memory = new MemoryStream();
            await LoadFileEmitter.EmitAsync(memory, serializer, header, records, NoBom, "\r\n", chaosEngine: null, trailingEmptyRows: 2);

            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: false))
            {
                await LoadFileEmitter.EmitAsync(fs, serializer, header, records, NoBom, "\r\n", chaosEngine: null, trailingEmptyRows: 2);
            }

            Assert.Equal(memory.ToArray(), await File.ReadAllBytesAsync(tempPath));
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task FileStreamBackgroundWriter_WriterIoFailure_PropagatesOriginalIoException()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"zipper-emitter-fault-{Guid.NewGuid():N}.dat");
        try
        {
            var serializer = new DatSerializer();
            var header = new[] { "Control Number", "Description" };
            var payload = new string('B', 500);
            var records = Enumerable.Range(1, 2000)
                .Select(i => Rec(
                    i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ("Control Number", $"DOC{i:D8}"),
                    ("Description", payload)));

            await using var fs = new FaultingFileStream(tempPath, failAfterWriteCalls: 2);
            var ex = await Assert.ThrowsAsync<IOException>(() =>
                LoadFileEmitter.EmitAsync(fs, serializer, header, records, NoBom, "\r\n", chaosEngine: null));

            Assert.Contains("Simulated background write failure", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task FileStreamBackgroundWriter_MidStreamCancellation_AwaitsWriterAndStopsQueuedWrites()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"zipper-emitter-cancel-{Guid.NewGuid():N}.dat");
        using var firstWriteEntered = new ManualResetEventSlim(false);
        using var releaseFirstWrite = new ManualResetEventSlim(false);
        try
        {
            var serializer = new DatSerializer();
            var header = new[] { "Control Number", "Description" };
            var payload = new string('C', 500);
            using var cts = new CancellationTokenSource();

            IEnumerable<LoadFileRecord> StreamRecords()
            {
                for (int i = 1; i <= 5000; i++)
                {
                    if (i == 2500)
                    {
                        // Sync FileStream uses a 262,144-byte buffer with a 258,048-byte flush threshold
                        // (~495 records/chunk), so by record 2500 chunk 1 is blocked and 4 chunks are queued.
                        Assert.True(firstWriteEntered.Wait(TimeSpan.FromSeconds(10)));
                        cts.Cancel();
                    }

                    yield return Rec(
                        i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ("Control Number", $"DOC{i:D8}"),
                        ("Description", payload));
                }
            }

            await using var fs = new GatedFileStream(tempPath, firstWriteEntered, releaseFirstWrite);
            var emitTask = LoadFileEmitter.EmitAsync(
                fs,
                serializer,
                header,
                StreamRecords(),
                NoBom,
                "\r\n",
                chaosEngine: null,
                cancellationToken: cts.Token);

            // EmitAsync ran synchronously through cancellation and finally's Abort()/TryComplete(),
            // and is now suspended on await writerTask while the first write remains gated.
            Assert.True(firstWriteEntered.IsSet);
            Assert.False(emitTask.IsCompleted);

            releaseFirstWrite.Set();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => emitTask);

            Assert.Equal(1, fs.CompletedWriteCalls);
        }
        finally
        {
            releaseFirstWrite.Set();
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Theory]
    [InlineData("LF", "\n")]
    [InlineData("lf", "\n")]
    [InlineData("CR", "\r")]
    [InlineData("cr", "\r")]
    [InlineData("CRLF", "\r\n")]
    [InlineData("crlf", "\r\n")]
    [InlineData("unknown", "\r\n")]
    public void GetEolString_KnownAndUnknownSpecifiers_MapToControlChars(string specifier, string expected)
        => Assert.Equal(expected, LoadFileEmitter.GetEolString(specifier));

    [Fact]
    public void GetEolString_NullSpecifier_DefaultsToCrLf()
        => Assert.Equal("\r\n", LoadFileEmitter.GetEolString(null!));

    [Fact]
    public async Task EmitAsync_NegativeTrailingEmptyRows_Throws()
    {
        using var ms = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            LoadFileEmitter.EmitAsync(
                ms,
                new FakeSerializer(),
                Array.Empty<string>(),
                Array.Empty<LoadFileRecord>(),
                NoBom,
                "\n",
                chaosEngine: null,
                trailingEmptyRows: -1));
    }

    [Fact]
    public async Task EmitRenderedLinesAsync_NullArguments_Throw()
    {
        using var ms = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            LoadFileEmitter.EmitRenderedLinesAsync(null!, Array.Empty<string>(), NoBom, "\n"));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            LoadFileEmitter.EmitRenderedLinesAsync(ms, null!, NoBom, "\n"));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            LoadFileEmitter.EmitRenderedLinesAsync(ms, Array.Empty<string>(), null!, "\n"));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            LoadFileEmitter.EmitRenderedLinesAsync(ms, Array.Empty<string>(), NoBom, null!));
    }

    [Fact]
    public async Task NoChaos_Utf16_WritesRecordsWithConfiguredEol()
    {
        using var ms = new MemoryStream();
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
        var records = new[] { Rec("1", ("A", "x")), Rec("2", ("A", "y")) };

        await LoadFileEmitter.EmitAsync(
            ms,
            new FakeSerializer(),
            new[] { "A" },
            records,
            utf16,
            "\n",
            chaosEngine: null);

        Assert.Equal("A\nx\ny\n", utf16.GetString(ms.ToArray()));
    }

    [Fact]
    public async Task NoChaos_NonMemoryStream_FlushesLongRowsAndTrailingEmptyRows()
    {
        using var inner = new MemoryStream();
        await using var stream = new ForwardingStream(inner);
        var records = new[] { Rec("1", ("A", new string('Z', 20_000))) };

        await LoadFileEmitter.EmitAsync(
            stream,
            new FakeSerializer(),
            new[] { "A" },
            records,
            NoBom,
            "\n",
            chaosEngine: null,
            trailingEmptyRows: 2);

        Assert.Equal("A\n" + new string('Z', 20_000) + "\n\n\n", NoBom.GetString(inner.ToArray()));
    }

    [Fact]
    public async Task Chaos_FullAmount_InterceptsLinesAndWritesTrailingEmptyRows()
    {
        var records = new[] { Rec("1", ("A", "plain")) };
        var header = new[] { "A" };
        ChaosEngine Chaos() => new(2, "100%", "csv-embedded-newline", LoadFileFormat.Csv, ",", "\"", "\n", seed: 1);

        using var plain = new MemoryStream();
        await LoadFileEmitter.EmitAsync(plain, new FakeSerializer(), header, records, NoBom, "\n", chaosEngine: null, trailingEmptyRows: 0);

        var chaosZero = Chaos();
        using var zero = new MemoryStream();
        await LoadFileEmitter.EmitAsync(zero, new FakeSerializer(), header, records, NoBom, "\n", chaosZero, trailingEmptyRows: 0);

        var chaosTwo = Chaos();
        using var two = new MemoryStream();
        await LoadFileEmitter.EmitAsync(two, new FakeSerializer(), header, records, NoBom, "\n", chaosTwo, trailingEmptyRows: 2);

        byte[] zeroBytes = zero.ToArray();
        byte[] twoBytes = two.ToArray();
        Assert.NotEmpty(chaosZero.Anomalies);
        Assert.NotEqual(plain.ToArray(), zeroBytes);
        Assert.Equal(zeroBytes.Concat(NoBom.GetBytes("\n\n")).ToArray(), twoBytes);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    public async Task Chaos_BufferedEmitter_HandlesOversizedLinesAndMixedInterceptedRecords(string encodingName)
    {
        Encoding encoding = string.Equals(encodingName, "utf-16", StringComparison.OrdinalIgnoreCase)
            ? Encoding.Unicode
            : NoBom;
        var serializer = new DatSerializer();
        var header = new[] { "Control Number", "Description" };
        string hugeLine = new string('X', 300_000); // > 256 KiB buffer in UTF-8 and > 600 KiB in UTF-16
        var records = Enumerable.Range(1, 20)
            .Select(i => Rec(
                $"DOC{i:D4}",
                ("Control Number", $"DOC{i:D4}"),
                ("Description", i == 10 ? hugeLine : $"row-{i}")))
            .ToList();

        var chaos = new ChaosEngine(records.Count + 1, "50%", "quotes", LoadFileFormat.Dat, "\u0014", "\u00fe", "\r\n", seed: 42);
        using var ms = new MemoryStream();
        await LoadFileEmitter.EmitAsync(ms, serializer, header, records, encoding, "\r\n", chaos);

        string decoded = encoding.GetString(ms.ToArray());
        if (decoded.Length > 0 && decoded[0] == '\uFEFF')
        {
            decoded = decoded[1..];
        }

        string[] lines = decoded.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(records.Count + 1, lines.Length);
        Assert.Contains(hugeLine, lines[10], StringComparison.Ordinal);
        Assert.True(chaos.Anomalies.Count > 0);
    }

    private sealed class ForwardingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);
    }

    private sealed class FaultingFileStream(string path, int failAfterWriteCalls)
        : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: false)
    {
        private int writeCalls;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Interlocked.Increment(ref this.writeCalls) >= failAfterWriteCalls)
            {
                throw new IOException("Simulated background write failure");
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Interlocked.Increment(ref this.writeCalls) >= failAfterWriteCalls)
            {
                throw new IOException("Simulated background write failure");
            }

            base.Write(buffer);
        }
    }

    private sealed class GatedFileStream(string path, ManualResetEventSlim firstWriteEntered, ManualResetEventSlim releaseFirstWrite)
        : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: false)
    {
        private int enteredWriteCalls;
        private int completedWriteCalls;

        public int CompletedWriteCalls => Volatile.Read(ref this.completedWriteCalls);

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Interlocked.Increment(ref this.enteredWriteCalls) == 1)
            {
                firstWriteEntered.Set();
                releaseFirstWrite.Wait(TimeSpan.FromSeconds(30));
            }

            base.Write(buffer, offset, count);
            Interlocked.Increment(ref this.completedWriteCalls);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Interlocked.Increment(ref this.enteredWriteCalls) == 1)
            {
                firstWriteEntered.Set();
                releaseFirstWrite.Wait(TimeSpan.FromSeconds(30));
            }

            base.Write(buffer);
            Interlocked.Increment(ref this.completedWriteCalls);
        }
    }
}
