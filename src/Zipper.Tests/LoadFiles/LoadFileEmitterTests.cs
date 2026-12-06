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
            var payload = new string('A', 200);
            var hugeFallback = new string('é', 40_000); // > 64 KiB UTF-8 => forces StringBuilder fallback after background writer started
            var records = Enumerable.Range(1, 700)
                .Select(i => Rec(
                    i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ("Control Number", $"DOC{i:D8}"),
                    ("Description", i == 500 ? hugeFallback : payload)))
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
        try
        {
            var serializer = new DatSerializer();
            var header = new[] { "Control Number", "Description" };
            var payload = new string('C', 500);
            using var firstWriteEntered = new ManualResetEventSlim(false);
            using var releaseFirstWrite = new ManualResetEventSlim(false);
            using var cts = new CancellationTokenSource();

            IEnumerable<LoadFileRecord> StreamRecords()
            {
                for (int i = 1; i <= 5000; i++)
                {
                    if (i == 900)
                    {
                        // Multiple 64 KiB chunks are queued behind the blocked first background write.
                        Assert.True(firstWriteEntered.Wait(TimeSpan.FromSeconds(5)));
                        cts.Cancel();
                        releaseFirstWrite.Set();
                    }

                    yield return Rec(
                        i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ("Control Number", $"DOC{i:D8}"),
                        ("Description", payload));
                }
            }

            await using var fs = new GatedFileStream(tempPath, firstWriteEntered, releaseFirstWrite);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                LoadFileEmitter.EmitAsync(fs, serializer, header, StreamRecords(), NoBom, "\r\n", chaosEngine: null, cancellationToken: cts.Token));

            // Writer task must have finished before EmitAsync returned and must not write aborted queued chunks.
            Assert.Equal(1, fs.CompletedWriteCalls);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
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
        private int writeCalls;

        public int CompletedWriteCalls => Volatile.Read(ref this.writeCalls);

        public override void Write(byte[] buffer, int offset, int count)
        {
            int call = Interlocked.Increment(ref this.writeCalls);
            if (call == 1)
            {
                firstWriteEntered.Set();
                releaseFirstWrite.Wait(TimeSpan.FromSeconds(5));
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int call = Interlocked.Increment(ref this.writeCalls);
            if (call == 1)
            {
                firstWriteEntered.Set();
                releaseFirstWrite.Wait(TimeSpan.FromSeconds(5));
            }

            base.Write(buffer);
        }
    }
}
