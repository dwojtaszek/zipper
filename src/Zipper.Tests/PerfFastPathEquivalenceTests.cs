using System.Text;
using Xunit;
using Zipper.Config;
using Zipper.Emails;
using Zipper.LoadFiles;
using Zipper.Profiles;

namespace Zipper.Tests;

/// <summary>
/// Direct equivalence guards ensuring PR #1566's optimized fast paths remain
/// byte-for-byte identical to their reference implementations across edge cases.
/// </summary>
public sealed class PerfFastPathEquivalenceTests
{
    private static uint ReferenceCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }

        return ~crc;
    }

    [Fact]
    public void FastCrc32_SlicingBy8_MatchesBitwiseReferenceAcrossAllLengthsOffsetsAndChunkSplits()
    {
        var rng = new Random(1566);
        var backing = new byte[256];
        rng.NextBytes(backing);

        // Cover 0..72 bytes (tail lengths 0..7, exact 8/16/32/64 boundaries) and unaligned offsets 0..7.
        for (int length = 0; length <= 72; length++)
        {
            for (int offset = 0; offset < 8; offset++)
            {
                var slice = backing.AsSpan(offset, length);
                Assert.Equal(ReferenceCrc32(slice), FastCrc32.Compute(slice));
            }
        }

        // Verify incremental Update split at every boundary matches single-shot Compute.
        var full = backing.AsSpan(3, 137);
        uint expectedFull = ReferenceCrc32(full);
        Assert.Equal(expectedFull, FastCrc32.Compute(full));

        for (int split = 0; split <= full.Length; split += 7)
        {
            uint state = 0xFFFFFFFFu;
            state = FastCrc32.Update(state, full[..split]);
            state = FastCrc32.Update(state, full[split..]);
            Assert.Equal(expectedFull, ~state);
        }
    }

    [Fact]
    public void Serializers_FastUtf8AndCharPaths_MatchRenderRecordAcrossEdgeCasesAndExactBufferBounds()
    {
        string[] columns = ["Control Number", "Title", "Notes", "Extra"];
        LoadFileRecord[] cases =
        [
            new() { Columns = columns, Values = new[] { "DOC00000001", "Simple Title", "Plain ASCII", "OK" }, RecordId = "DOC00000001" },
            new() { Columns = columns, Values = new List<string> { "DOC00000002", string.Empty, "a,b", "end" }, RecordId = "DOC00000002" },
            new() { Columns = columns, Values = new[] { "DOC00000003", "Has \"quotes\"", "Line1\r\nLine2", "tail" }, RecordId = "DOC00000003" },
            new() { Columns = columns, Values = new[] { "DOC00000004", "Has \xfe thorn", "Line1\nLine2", "café" }, RecordId = "DOC00000004" },
            new() { Columns = columns, Values = new[] { "DOC00000005" }, RecordId = "DOC00000005" }, // fewer values than columns
            new() { Columns = columns, Values = Array.Empty<string>(), RecordId = "DOC00000006" },
        ];

        ILoadFileSerializer[] serializers =
        [
            new DatSerializer(),
            new DatSerializer('|', '"', "~"),
            new DatSerializer('|', '\0', "~"),
            new CsvSerializer(),
            new OptSerializer(),
        ];

        byte[] utf8Buf = new byte[512];
        char[] charBuf = new char[512];
        var sb = new StringBuilder();

        foreach (var serializer in serializers)
        {
            foreach (var record in cases)
            {
                string expected = serializer.RenderRecord(record);
                byte[] expectedUtf8 = Encoding.UTF8.GetBytes(expected);

                // RenderRecordTo(StringBuilder) must always match RenderRecord.
                sb.Clear();
                serializer.RenderRecordTo(record, sb);
                Assert.Equal(expected, sb.ToString());

                // TryRenderRecordUtf8: whenever it succeeds, bytes must match UTF-8 RenderRecord exactly,
                // and exact-fit vs exact-1 buffer bounds must be respected.
                if (serializer.TryRenderRecordUtf8(record, utf8Buf, out int writtenBytes))
                {
                    Assert.Equal(expectedUtf8, utf8Buf.AsSpan(0, writtenBytes).ToArray());

                    if (expectedUtf8.Length > 0)
                    {
                        Assert.False(serializer.TryRenderRecordUtf8(record, utf8Buf.AsSpan(0, expectedUtf8.Length - 1), out int shortBytes));
                        Assert.Equal(0, shortBytes);
                    }

                    Assert.True(serializer.TryRenderRecordUtf8(record, utf8Buf.AsSpan(0, expectedUtf8.Length), out int exactBytes));
                    Assert.Equal(expectedUtf8.Length, exactBytes);
                    Assert.Equal(expectedUtf8, utf8Buf.AsSpan(0, exactBytes).ToArray());
                }

                // TryRenderRecordTo(Span<char>): whenever it succeeds, chars must match RenderRecord exactly,
                // and exact-fit vs exact-1 buffer bounds must be respected.
                if (serializer.TryRenderRecordTo(record, charBuf, out int writtenChars))
                {
                    Assert.Equal(expected, new string(charBuf, 0, writtenChars));

                    if (expected.Length > 0)
                    {
                        Assert.False(serializer.TryRenderRecordTo(record, charBuf.AsSpan(0, expected.Length - 1), out int shortChars));
                        Assert.Equal(0, shortChars);
                    }

                    Assert.True(serializer.TryRenderRecordTo(record, charBuf.AsSpan(0, expected.Length), out int exactChars));
                    Assert.Equal(expected.Length, exactChars);
                    Assert.Equal(expected, new string(charBuf, 0, exactChars));
                }
            }
        }
    }

    [Fact]
    public void Composers_StreamingBufferReuse_MatchesNonReusingCompositionIdentically()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 6,
                FileType = "eml",
                WithText = true,
            },
            Metadata = new MetadataConfig
            {
                WithMetadata = true,
                WithFamilies = true,
                WithThreading = true,
                WithCollectionMetadata = true,
                Seed = 42,
            },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
            Hash = new HashConfig
            {
                Mode = HashMode.Simulated,
                Algorithms = new HashSet<HashAlgorithm> { HashAlgorithm.MD5, HashAlgorithm.SHA256 },
            },
        };

        var processedFiles = Enumerable.Range(1, 6).Select(i =>
        {
            var wi = new FileWorkItem
            {
                Index = i,
                FolderNumber = 1,
                FolderName = "folder_001",
                FileName = $"{i:D8}.eml",
                FilePathInZip = $"folder_001/{i:D8}.eml",
                FileType = "eml",
            };
            return new FileData
            {
                WorkItem = wi,
                DataLength = 1024 * i,
                PageCount = 1,
                Attachment = i % 2 == 0 ? ("invoice.pdf", Array.Empty<byte>()) : null,
                AttachmentLength = i % 2 == 0 ? 512 : 0,
                Hashes = HashComputer.ComputeSimulatedHashesIfEnabled(wi, request),
                Email = new Email
                {
                    From = $"sender{i}@example.com",
                    To = $"recipient{i}@example.com",
                    Cc = i % 2 == 0 ? $"cc{i}@example.com" : null,
                    Subject = $"Subject {i}",
                    Body = "Body",
                    SentDate = new DateTime(2025, 1, i, 12, 0, 0, DateTimeKind.Utc),
                    ThreadId = $"TH{i:D4}",
                    IsInclusive = i % 2 == 0,
                    ThreadParentId = i > 1 ? $"DOC{i - 1:D8}" : null,
                },
            };
        }).ToList();

        AssertStreamingMatchesReference(
            new DatComposer(request, WriterMode.Standard).Compose(processedFiles),
            new DatComposer(request, WriterMode.Standard).ComposeForStreaming(processedFiles));

        AssertStreamingMatchesReference(
            new OptComposer(request, WriterMode.Standard).Compose(processedFiles),
            new OptComposer(request, WriterMode.Standard).ComposeForStreaming(processedFiles));

        var loadfileOnlyRequest = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "/tmp",
                FileCount = 6,
                FileType = "pdf",
            },
            Metadata = new MetadataConfig
            {
                Seed = 77,
                WithMetadata = true,
                ColumnProfile = BuiltInProfiles.GetProfile("standard"),
            },
            Bates = new BatesNumberConfig { Prefix = "LF", Start = 1, Digits = 6 },
        };

        AssertStreamingMatchesReference(
            new DatComposer(loadfileOnlyRequest, WriterMode.LoadfileOnly).Compose(Array.Empty<FileData>()),
            new DatComposer(loadfileOnlyRequest, WriterMode.LoadfileOnly).ComposeForStreaming(Array.Empty<FileData>()));

        AssertStreamingMatchesReference(
            new OptComposer(loadfileOnlyRequest, WriterMode.LoadfileOnly).Compose(Array.Empty<FileData>()),
            new OptComposer(loadfileOnlyRequest, WriterMode.LoadfileOnly).ComposeForStreaming(Array.Empty<FileData>()));
    }

    private static void AssertStreamingMatchesReference(
        IEnumerable<LoadFileRecord> referenceRecords,
        IEnumerable<LoadFileRecord> streamingRecords)
    {
        var reference = referenceRecords
            .Select(r => (r.RecordId, Columns: r.Columns.ToArray(), Values: r.Values.ToArray()))
            .ToList();

        var streaming = streamingRecords
            .Select(r => (r.RecordId, Columns: r.Columns.ToArray(), Values: r.Values.ToArray()))
            .ToList();

        Assert.Equal(reference.Count, streaming.Count);
        for (int i = 0; i < reference.Count; i++)
        {
            Assert.Equal(reference[i].RecordId, streaming[i].RecordId);
            Assert.Equal(reference[i].Columns, streaming[i].Columns);
            Assert.Equal(reference[i].Values, streaming[i].Values);
        }
    }
}
