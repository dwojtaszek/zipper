using System.Text;
using Xunit;
using Zipper.Config;
using Zipper.Emails;
using Zipper.LoadFiles;
using Zipper.Profiles;
using Zipper.Validation;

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

    [Fact]
    public void ValidatorRunner_SimpleUtf8CsvFastPath_MatchesTextReaderReferenceAcrossEdgeCases()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper-fastpath-csv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var runner = new ValidatorRunner();
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

            (string Name, byte[] Bytes, string[]? ExplicitHeaders, string? ExpectedEol, bool ExpectValid, string? ExpectedCategory)[] cases =
            [
                (
                    "clean-crlf-nobom",
                    utf8NoBom.GetBytes("Control Number,Title,Notes\r\nDOC00000001,Alpha,Plain\r\nDOC00000002,Beta,Clean\r\n"),
                    null,
                    "\r\n",
                    true,
                    null),
                (
                    "clean-utf8-bom-no-trailing-eol",
                    utf8WithBom.GetBytes("Control Number,Title,Notes\r\nDOC00000001,Alpha,Plain\r\nDOC00000002,Beta,NoEol"),
                    null,
                    "\r\n",
                    true,
                    null),
                (
                    "explicit-headers-clean",
                    utf8NoBom.GetBytes("Control Number,Title,Notes\r\nDOC00000001,Alpha,Plain\r\nDOC00000002,Beta,Clean\r\n"),
                    ["Control Number", "Title", "Notes"],
                    "\r\n",
                    true,
                    null),
                (
                    "duplicate-id",
                    utf8NoBom.GetBytes("Control Number,Title,Notes\r\nDOC00000001,Alpha,One\r\nDOC00000001,Beta,Two\r\n"),
                    null,
                    "\r\n",
                    false,
                    "UniqueId"),
                (
                    "normalized-alias-id-columns",
                    utf8NoBom.GetBytes("DocId,DOC_ID,Title\r\nDOC00000001,DOC00000002,First\r\nDOC00000003,DOC00000001,Second\r\n"),
                    null,
                    "\r\n",
                    false,
                    "UniqueId"),
                (
                    "column-count-mismatch",
                    utf8NoBom.GetBytes("Control Number,Title,Notes\r\nDOC00000001,OnlyTwo\r\nDOC00000002,Three,Cols,Extra\r\n"),
                    null,
                    "\r\n",
                    false,
                    "ColumnCount"),
                (
                    "quoted-fields-fallback",
                    utf8NoBom.GetBytes("Control Number,Title,Notes\r\nDOC00000001,\"Hello, World\",\"Line \"\"quoted\"\"\"\r\nDOC00000001,\"Dup\",Ok\r\n"),
                    null,
                    "\r\n",
                    false,
                    "UniqueId"),
                (
                    "invalid-utf8-fallback",
                    [.. utf8NoBom.GetBytes("Control Number,Title\r\nDOC00000001,"), 0xFF, 0xFE, .. utf8NoBom.GetBytes("\r\nDOC00000001,Dup\r\n")],
                    null,
                    "\r\n",
                    false,
                    "UniqueId"),
            ];

            foreach (var testCase in cases)
            {
                string filePath = Path.Combine(tempDir, $"{testCase.Name}.csv");
                File.WriteAllBytes(filePath, testCase.Bytes);

                var fastResult = runner.ValidateLoadFile(filePath, "csv", testCase.ExplicitHeaders, testCase.ExpectedEol, encoding: utf8NoBom);
                ValidationResult referenceResult;
                using (var reader = new StreamReader(filePath, utf8NoBom, detectEncodingFromByteOrderMarks: true))
                {
                    referenceResult = runner.ValidateLoadFile(reader, filePath, "csv", testCase.ExplicitHeaders);
                }

                Assert.Equal(testCase.ExpectValid, !fastResult.HasErrors);
                Assert.Equal(referenceResult.Findings, fastResult.Findings);
                if (testCase.ExpectedCategory is not null)
                {
                    Assert.Contains(fastResult.Findings, f => f.Category == testCase.ExpectedCategory);
                }
            }

            // Mixed/wrong EOL: fast path must reject and report LineEnding finding.
            string wrongEolPath = Path.Combine(tempDir, "wrong-eol.csv");
            File.WriteAllBytes(wrongEolPath, utf8NoBom.GetBytes("Control Number,Title\r\nDOC00000001,Ok\nDOC00000002,BadEol\r\n"));
            var wrongEolResult = runner.ValidateLoadFile(wrongEolPath, "csv", null, "\r\n", encoding: utf8NoBom);
            Assert.True(wrongEolResult.HasErrors);
            Assert.Contains(wrongEolResult.Findings, f => f.Category == "LineEnding");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ValidatorRunner_ParallelUtf8DatFastPath_MatchesTextReaderReferenceAcrossShardMergesAndAliases()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper-fastpath-dat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var runner = new ValidatorRunner();
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            const char colDelim = '\x14';
            const char quote = '\xfe';
            string padding = new('X', 150);

            // > 4 MiB guarantees TryValidateUtf8FileParallel executes (threshold is 4 * 1024 * 1024 bytes).
            const int rowCount = 24_000;

            void WriteLargeDat(string path, string headerLine, Func<int, string> formatRow)
            {
                using var writer = new StreamWriter(path, append: false, utf8NoBom, bufferSize: 65_536);
                writer.NewLine = "\r\n";
                writer.WriteLine(headerLine);
                for (int i = 1; i <= rowCount; i++)
                {
                    writer.WriteLine(formatRow(i));
                }
            }

            static string DatRow(params string[] fields) =>
                string.Join(colDelim, fields.Select(f => $"{quote}{f}{quote}"));

            var expectedPaths = new HashSet<string>(rowCount, StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i <= rowCount; i++)
            {
                expectedPaths.Add($"NATIVES/001/DOC{i:D8}.pdf");
            }

            // 1. Clean >= 4 MiB DAT with expectedPaths: parallel path succeeds with zero findings.
            string cleanPath = Path.Combine(tempDir, "clean.dat");
            WriteLargeDat(
                cleanPath,
                DatRow("Control Number", "File Path", "Notes"),
                i => DatRow($"DOC{i:D8}", $"NATIVES\\001\\DOC{i:D8}.pdf", padding));
            Assert.True(new FileInfo(cleanPath).Length >= 4 * 1024 * 1024);

            var cleanFast = runner.ValidateLoadFile(cleanPath, "dat", null, "\r\n", expectedPaths, encoding: utf8NoBom);
            ValidationResult cleanRef;
            using (var reader = new StreamReader(cleanPath, utf8NoBom, detectEncodingFromByteOrderMarks: true))
            {
                cleanRef = runner.ValidateLoadFile(reader, cleanPath, "dat", null, expectedPaths);
            }

            Assert.False(cleanFast.HasErrors);
            Assert.Equal(cleanRef.Findings, cleanFast.Findings);

            // 2. Cross-worker duplicate ID (row 1 vs last row): exercises 8-way sharded SpanIdSet.MergeFrom.
            string dupPath = Path.Combine(tempDir, "cross-shard-dup.dat");
            WriteLargeDat(
                dupPath,
                DatRow("Control Number", "File Path", "Notes"),
                i => DatRow(i == rowCount ? "DOC00000001" : $"DOC{i:D8}", $"NATIVES\\001\\DOC{i:D8}.pdf", padding));
            Assert.True(new FileInfo(dupPath).Length >= 4 * 1024 * 1024);

            var dupFast = runner.ValidateLoadFile(dupPath, "dat", null, "\r\n", expectedPaths, encoding: utf8NoBom);
            ValidationResult dupRef;
            using (var reader = new StreamReader(dupPath, utf8NoBom, detectEncodingFromByteOrderMarks: true))
            {
                dupRef = runner.ValidateLoadFile(reader, dupPath, "dat", null, expectedPaths);
            }

            Assert.True(dupFast.HasErrors);
            Assert.Contains(dupFast.Findings, f => f.Category == "UniqueId" && f.LineNumber == rowCount + 1);
            Assert.Equal(dupRef.Findings, dupFast.Findings);

            // 3. Missing expected path in final worker slice: exercises parallel path reconciliation fallback.
            string missingPathFile = Path.Combine(tempDir, "missing-path.dat");
            WriteLargeDat(
                missingPathFile,
                DatRow("Control Number", "File Path", "Notes"),
                i => DatRow($"DOC{i:D8}", i == rowCount ? "NATIVES\\001\\MISSING.pdf" : $"NATIVES\\001\\DOC{i:D8}.pdf", padding));
            Assert.True(new FileInfo(missingPathFile).Length >= 4 * 1024 * 1024);

            var missingFast = runner.ValidateLoadFile(missingPathFile, "dat", null, "\r\n", expectedPaths, encoding: utf8NoBom);
            ValidationResult missingRef;
            using (var reader = new StreamReader(missingPathFile, utf8NoBom, detectEncodingFromByteOrderMarks: true))
            {
                missingRef = runner.ValidateLoadFile(reader, missingPathFile, "dat", null, expectedPaths);
            }

            Assert.True(missingFast.HasErrors);
            Assert.Contains(missingFast.Findings, f => f.Category == "PathReconciliation" && f.LineNumber == rowCount + 1);
            Assert.Equal(missingRef.Findings, missingFast.Findings);

            // 4. Normalized ID column aliases (DocId + DOC_ID) on >= 4 MiB DAT (PR #1543 regression):
            // parallel path must detect shared SeenIds aliases and fall back so cross-column duplicates are caught.
            string aliasPath = Path.Combine(tempDir, "alias-id-columns.dat");
            WriteLargeDat(
                aliasPath,
                DatRow("DocId", "DOC_ID", "Notes"),
                i => DatRow($"DOC{i:D8}", i == rowCount ? "DOC00000001" : $"ALT{i:D8}", padding));
            Assert.True(new FileInfo(aliasPath).Length >= 4 * 1024 * 1024);

            var aliasFast = runner.ValidateLoadFile(aliasPath, "dat", null, "\r\n", encoding: utf8NoBom);
            ValidationResult aliasRef;
            using (var reader = new StreamReader(aliasPath, utf8NoBom, detectEncodingFromByteOrderMarks: true))
            {
                aliasRef = runner.ValidateLoadFile(reader, aliasPath, "dat", null);
            }

            Assert.True(aliasFast.HasErrors);
            Assert.Contains(aliasFast.Findings, f => f.Category == "UniqueId" && f.LineNumber == rowCount + 1);
            Assert.Equal(aliasRef.Findings, aliasFast.Findings);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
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
