using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.AnswerKey;
using Zipper.Protocols;
using Zipper.Redaction;
using Zipper.Validation;

namespace Zipper.Tests;

public sealed class OracleVerificationTests : IDisposable
{
    private readonly string _tempDir;

    public OracleVerificationTests()
    {
        this._tempDir = Path.Combine(Path.GetTempPath(), "zipper_oracle_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(this._tempDir))
        {
            Directory.Delete(this._tempDir, recursive: true);
        }
    }

    [Fact]
    public void AnswerKeyScorer_ComputesPrecisionRecallElusionNearMissAndDuplicateSplits()
    {
        var key = new AnswerKeySnapshot(
            SchemaVersion: 1,
            Seed: 42,
            Documents: 10,
            DuplicateGroups:
            [
                new AnswerKeySnapshotGroup(
                    "DOC00000001",
                    [new AnswerKeySnapshotCopy("DOC00000002", "ExactCopy")]),
            ],
            NearMisses:
            [
                new AnswerKeySnapshotNearMiss("DOC00000005", "DOC00000001", "BodyWord"),
            ],
            SearchTerms:
            [
                new AnswerKeySnapshotSearchTerm("alpha", ["DOC00000001", "DOC00000002", "DOC00000003"]),
            ]);

        // Predicted: DOC1 (TP), DOC5 (near-miss FP), DOC9 (FP). Missed: DOC2 (FN, splits group 1), DOC3 (FN).
        var predicted = new HashSet<string>(["DOC00000001", "DOC00000005", "DOC00000009"], StringComparer.OrdinalIgnoreCase);
        var result = AnswerKeyScorer.Score(key, predicted);

        Assert.Equal(1, result.TruePositives);
        Assert.Equal(2, result.FalsePositives);
        Assert.Equal(2, result.FalseNegatives);
        Assert.Equal(5, result.TrueNegatives);
        Assert.Equal(1.0 / 3.0, result.Precision, 6);
        Assert.Equal(1.0 / 3.0, result.Recall, 6);
        Assert.Equal(1.0 / 3.0, result.F1, 6);
        Assert.Equal(2.0 / 7.0, result.ElusionRate, 6);
        Assert.Equal(1, result.NearMissFalsePositives);
        Assert.Equal(["DOC00000005"], result.NearMissFalsePositiveIds);
        Assert.Equal(1, result.SplitDuplicateGroups);
        Assert.Equal(["DOC00000001"], result.SplitGroupOriginals);
        Assert.Empty(result.ExpectedSplitGroupOriginals);
    }

    [Fact]
    public void AnswerKeyScorer_TreatsExpectedPhraseSplitAsInformational()
    {
        var key = new AnswerKeySnapshot(
            SchemaVersion: 1,
            Seed: 42,
            Documents: 2,
            DuplicateGroups:
            [
                new AnswerKeySnapshotGroup(
                    "DOC00000001",
                    [new AnswerKeySnapshotCopy("DOC00000002", "BodySpacing")]),
            ],
            NearMisses: [],
            SearchTerms:
            [
                new AnswerKeySnapshotSearchTerm("amber lantern", ["DOC00000001"]),
            ]);

        var result = AnswerKeyScorer.Score(key, new HashSet<string>(["DOC00000001"], StringComparer.OrdinalIgnoreCase), "amber lantern");
        Assert.Equal(0, result.SplitDuplicateGroups);
        Assert.Equal(["DOC00000001"], result.ExpectedSplitGroupOriginals);
    }

    [Fact]
    public void AnswerKeyScorer_HandlesQuotedCsvSingleColumnHeaderAndTruncatedRows()
    {
        string plain = Path.Combine(this._tempDir, "plain.txt");
        File.WriteAllText(plain, "DOC00000001\n\nDOC00000002");
        Assert.True(AnswerKeyScorer.ReadPredictedIds(plain).SetEquals(["DOC00000001", "DOC00000002"]));

        string quotedCsv = Path.Combine(this._tempDir, "quoted.csv");
        File.WriteAllText(quotedCsv, "notes,docid,predicted\n\"needs,review\",DOC00000001,true\n\"skip\",DOC00000002,false\n");
        Assert.Equal(new HashSet<string>(["DOC00000001"], StringComparer.OrdinalIgnoreCase), AnswerKeyScorer.ReadPredictedIds(quotedCsv));

        string singleHeader = Path.Combine(this._tempDir, "single.csv");
        File.WriteAllText(singleHeader, "docid\nDOC00000001\n");
        Assert.Equal(new HashSet<string>(["DOC00000001"], StringComparer.OrdinalIgnoreCase), AnswerKeyScorer.ReadPredictedIds(singleHeader));

        string truncated = Path.Combine(this._tempDir, "truncated.csv");
        File.WriteAllText(truncated, "docid,predicted\nDOC00000001\n");
        Assert.Throws<InvalidOperationException>(() => AnswerKeyScorer.ReadPredictedIds(truncated));

        string predFirst = Path.Combine(this._tempDir, "pred_first.csv");
        File.WriteAllText(predFirst, "predicted,docid\ntrue,DOC00000001\nfalse,DOC00000002\n");
        Assert.Equal(new HashSet<string>(["DOC00000001"], StringComparer.OrdinalIgnoreCase), AnswerKeyScorer.ReadPredictedIds(predFirst));
    }

    [Fact]
    public void AnswerKeyScorer_LoadsAnswerKeyCaseInsensitively()
    {
        string keyPath = Path.Combine(this._tempDir, "upper_key.json");
        File.WriteAllText(
            keyPath,
            """
            {
              "SCHEMAVERSION": 1,
              "SEED": 42,
              "DOCUMENTS": 1,
              "DUPLICATEGROUPS": [],
              "NEARMISSES": [],
              "SEARCHTERMS": []
            }
            """);
        var loaded = AnswerKeyScorer.LoadAnswerKey(keyPath);
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.Equal(42, loaded.Seed);
        Assert.Equal(1, loaded.Documents);
    }

    [Fact]
    public void RedactionLeakVerifier_ExcludesAnswerKeyInsideExportDir()
    {
        string exportDir = Path.Combine(this._tempDir, "export_with_key");
        Directory.CreateDirectory(exportDir);
        string keyPath = Path.Combine(exportDir, "redaction_key.json");
        string cleanSecret = RealRedactionService.BuildSecret(42, "DOC00000009");
        var key = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 42,
            Leaks: [new RedactionLeakEntry("DOC00000001", "unredacted-text-left", "ONLY-IN-KEY", "DOC00000001.txt")],
            CleanDocuments: [new RedactionCleanEntry("DOC00000009", cleanSecret)]);
        File.WriteAllText(keyPath, JsonSerializer.Serialize(key));

        var result = RedactionLeakVerifier.Verify(exportDir, key, keyPath);
        Assert.Equal(0, result.LeaksDetected);
        Assert.Equal(1, result.LeaksMissed);
        Assert.Equal(0, result.CleanSpilled);
    }

    [Fact]
    public void AnswerKeyScorer_ReadsCsvWithDecisionColumnAndPlainLines()
    {
        string csv = Path.Combine(this._tempDir, "preds.csv");
        File.WriteAllText(csv, "DocId,Decision\nDOC00000001,responsive\nDOC00000002,not\nDOC00000003,1\n");

        var csvIds = AnswerKeyScorer.ReadPredictedIds(csv);
        Assert.Equal(new HashSet<string>(["DOC00000001", "DOC00000003"], StringComparer.OrdinalIgnoreCase), csvIds);

        string txt = Path.Combine(this._tempDir, "preds.txt");
        File.WriteAllText(txt, "DOC00000004\nDOC00000005\n");

        var txtIds = AnswerKeyScorer.ReadPredictedIds(txt);
        Assert.Equal(new HashSet<string>(["DOC00000004", "DOC00000005"], StringComparer.OrdinalIgnoreCase), txtIds);
    }

    [Fact]
    public void RedactionLeakVerifier_DetectsPlantedLeaksAndCleanSpills()
    {
        string exportDir = Path.Combine(this._tempDir, "export");
        Directory.CreateDirectory(exportDir);

        string pdfSecret = RealRedactionService.BuildSecret(42, "DOC00000001");
        string textSecret = RealRedactionService.BuildSecret(42, "DOC00000002");
        string metaSecret = RealRedactionService.BuildSecret(42, "DOC00000003");
        string cleanSecret = RealRedactionService.BuildSecret(42, "DOC00000004");

        File.WriteAllBytes(Path.Combine(exportDir, "DOC00000001.pdf"), RealRedactionService.BuildTextUnderBoxPdf("DOC00000001", pdfSecret));
        File.WriteAllText(Path.Combine(exportDir, "DOC00000002.txt"), $"Body {textSecret}");
        File.WriteAllText(Path.Combine(exportDir, "DOC00000004.txt"), $"Spilled {cleanSecret}");

        var key = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 42,
            Leaks:
            [
                new RedactionLeakEntry("DOC00000001", "text-under-box-pdf", pdfSecret, "DOC00000001.pdf"),
                new RedactionLeakEntry("DOC00000002", "unredacted-text-left", textSecret, "DOC00000002.txt"),
                new RedactionLeakEntry("DOC00000003", "metadata-leak", metaSecret, "DATA/load.dat"),
            ],
            CleanDocuments:
            [
                new RedactionCleanEntry("DOC00000004", cleanSecret),
            ]);

        var result = RedactionLeakVerifier.Verify(exportDir, key);

        Assert.Equal(3, result.LeaksExpected);
        Assert.Equal(2, result.LeaksDetected);
        Assert.Equal(1, result.LeaksMissed);
        Assert.Equal(1, result.CleanSpilled);
        Assert.Equal(2.0 / 3.0, result.LeakDetectionRate, 6);
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000001" && f.Outcome == "detected");
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000002" && f.Outcome == "detected");
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000003" && f.Outcome == "missed");
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000004" && f.Outcome == "spilled");
    }

    [Fact]
    public void RedactionLeakVerifier_DetectsSecretsSplitAcross64KiBChunkBoundary()
    {
        string exportDir = Path.Combine(this._tempDir, "chunk_boundary");
        Directory.CreateDirectory(exportDir);

        const int chunkSize = 64 * 1024;
        string secretMidSplit = "BOUNDARY-SECRET-MID-SPLIT-12345";
        string secretOneByteBefore = "BOUNDARY-SECRET-ONE-BYTE-BEFORE";
        string secretOneByteAfter = "BOUNDARY-SECRET-ONE-BYTE-AFTER!";

        // Build a 3-chunk file (~196 KiB) with secrets placed right across 64 KiB and 128 KiB boundaries.
        byte[] payload = new byte[(chunkSize * 3) + 128];
        Array.Fill(payload, (byte)'X');

        Encoding.Latin1.GetBytes(secretMidSplit).CopyTo(payload, chunkSize - 10);
        Encoding.Latin1.GetBytes(secretOneByteBefore).CopyTo(payload, (chunkSize * 2) - 1);
        Encoding.Latin1.GetBytes(secretOneByteAfter).CopyTo(payload, (chunkSize * 3) - (secretOneByteAfter.Length - 1));

        File.WriteAllBytes(Path.Combine(exportDir, "chunked.bin"), payload);

        var key = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 42,
            Leaks:
            [
                new RedactionLeakEntry("DOC00000001", "unredacted-text-left", secretMidSplit, "chunked.bin"),
                new RedactionLeakEntry("DOC00000002", "unredacted-text-left", secretOneByteBefore, "chunked.bin"),
                new RedactionLeakEntry("DOC00000003", "unredacted-text-left", secretOneByteAfter, "chunked.bin"),
            ],
            CleanDocuments: []);

        var result = RedactionLeakVerifier.Verify(exportDir, key);

        Assert.Equal(3, result.LeaksDetected);
        Assert.Equal(0, result.LeaksMissed);
        Assert.All(result.Findings, f => Assert.Equal("chunked.bin", f.FoundInPath));
    }

    [Fact]
    public void RedactionLeakVerifier_DetectsMultipleOverlappingAndPrefixSecretsWithFirstFileOrder()
    {
        string exportDir = Path.Combine(this._tempDir, "multi_secret");
        Directory.CreateDirectory(exportDir);

        File.WriteAllText(Path.Combine(exportDir, "a_first.txt"), "PREFIX-LONG and ABCDEFGHIJ");
        File.WriteAllText(Path.Combine(exportDir, "b_second.txt"), "PREFIX and CDEFG");

        var key = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 42,
            Leaks:
            [
                new RedactionLeakEntry("DOC00000001", "unredacted-text-left", "PREFIX", "a_first.txt"),
                new RedactionLeakEntry("DOC00000002", "unredacted-text-left", "PREFIX-LONG", "a_first.txt"),
                new RedactionLeakEntry("DOC00000003", "unredacted-text-left", "ABCDE", "a_first.txt"),
                new RedactionLeakEntry("DOC00000004", "unredacted-text-left", "CDEFG", "a_first.txt"),
                new RedactionLeakEntry("DOC00000005", "unredacted-text-left", "PREFIX", "a_first.txt"),
                new RedactionLeakEntry("DOC00000006", "unredacted-text-left", string.Empty, "a_first.txt"),
            ],
            CleanDocuments:
            [
                new RedactionCleanEntry("DOC00000007", "NOT-PRESENT"),
                new RedactionCleanEntry("DOC00000008", string.Empty),
            ]);

        var result = RedactionLeakVerifier.Verify(exportDir, key);

        Assert.Equal(6, result.LeaksExpected);
        Assert.Equal(5, result.LeaksDetected);
        Assert.Equal(1, result.LeaksMissed);
        Assert.Equal(0, result.CleanSpilled);
        Assert.Equal("a_first.txt", result.Findings.Single(f => f.Bates == "DOC00000001").FoundInPath);
        Assert.Equal("a_first.txt", result.Findings.Single(f => f.Bates == "DOC00000002").FoundInPath);
        Assert.Equal("a_first.txt", result.Findings.Single(f => f.Bates == "DOC00000003").FoundInPath);
        Assert.Equal("a_first.txt", result.Findings.Single(f => f.Bates == "DOC00000004").FoundInPath);
        Assert.Equal("a_first.txt", result.Findings.Single(f => f.Bates == "DOC00000005").FoundInPath);
        Assert.Equal("missed", result.Findings.Single(f => f.Bates == "DOC00000006").Outcome);
    }

    [Fact]
    public void RedactionLeakVerifier_HandlesCorruptBinaryEmptyAndMissingDirectories()
    {
        string missingDir = Path.Combine(this._tempDir, "does_not_exist");
        var emptyKey = new RedactionAnswerKey(SchemaVersion: 1, Seed: 42, Leaks: [], CleanDocuments: []);
        Assert.Throws<DirectoryNotFoundException>(() => RedactionLeakVerifier.Verify(missingDir, emptyKey));

        string emptyDir = Path.Combine(this._tempDir, "empty_dir");
        Directory.CreateDirectory(emptyDir);
        var keyWithLeak = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 42,
            Leaks: [new RedactionLeakEntry("DOC00000001", "metadata-leak", "SECRET-1", "a.bin")],
            CleanDocuments: [new RedactionCleanEntry("DOC00000002", "SECRET-2")]);

        var emptyResult = RedactionLeakVerifier.Verify(emptyDir, keyWithLeak);
        Assert.Equal(0, emptyResult.LeaksDetected);
        Assert.Equal(1, emptyResult.LeaksMissed);
        Assert.Equal(0, emptyResult.CleanSpilled);

        // Corrupt/binary file containing all 256 byte values plus an embedded Latin1 secret.
        string binaryDir = Path.Combine(this._tempDir, "binary_dir");
        Directory.CreateDirectory(binaryDir);
        byte[] allBytes = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            allBytes[i] = (byte)i;
        }

        string latin1Secret = "BIN-\u00FF\u00FE-SECRET";
        byte[] binaryFile = [.. allBytes, .. Encoding.Latin1.GetBytes(latin1Secret), .. allBytes];
        File.WriteAllBytes(Path.Combine(binaryDir, "corrupt.bin"), binaryFile);

        var binaryKey = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 42,
            Leaks: [new RedactionLeakEntry("DOC00000001", "text-under-box-pdf", latin1Secret, "corrupt.bin")],
            CleanDocuments: [new RedactionCleanEntry("DOC00000002", "CLEAN-BIN-SECRET")]);

        var binaryResult = RedactionLeakVerifier.Verify(binaryDir, binaryKey);
        Assert.Equal(1, binaryResult.LeaksDetected);
        Assert.Equal(0, binaryResult.CleanSpilled);
        Assert.Equal("corrupt.bin", binaryResult.Findings.Single().FoundInPath);
    }

    [Fact]
    public void RedactionLeakVerifier_ScalesLinearlyWithLargeSecretCount()
    {
        string exportDir = Path.Combine(this._tempDir, "large_n");
        Directory.CreateDirectory(exportDir);

        const int cleanCount = 2500;
        var leaks = new List<RedactionLeakEntry>
        {
            new("DOC00000001", "unredacted-text-left", RealRedactionService.BuildSecret(42, "DOC00000001"), "file_000.txt"),
            new("DOC00000002", "metadata-leak", RealRedactionService.BuildSecret(42, "DOC00000002"), "file_099.txt"),
        };
        var cleanDocs = new List<RedactionCleanEntry>(cleanCount);
        for (int i = 0; i < cleanCount; i++)
        {
            string bates = $"DOC{i + 10:D8}";
            cleanDocs.Add(new RedactionCleanEntry(bates, RealRedactionService.BuildSecret(42, bates)));
        }

        string filler = new('A', 4096);
        for (int i = 0; i < 100; i++)
        {
            string content = i switch
            {
                0 => filler + leaks[0].Secret + filler,
                99 => filler + leaks[1].Secret + filler,
                _ => filler,
            };
            File.WriteAllText(Path.Combine(exportDir, $"file_{i:D3}.txt"), content);
        }

        var key = new RedactionAnswerKey(SchemaVersion: 1, Seed: 42, Leaks: leaks, CleanDocuments: cleanDocs);

        var sw = Stopwatch.StartNew();
        var result = RedactionLeakVerifier.Verify(exportDir, key);
        sw.Stop();

        Assert.Equal(2, result.LeaksDetected);
        Assert.Equal(0, result.LeaksMissed);
        Assert.Equal(0, result.CleanSpilled);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected linear verification under 5s, took {sw.Elapsed}.");
    }

    [Fact]
    public void AnswerKeyScorerCliWorkflow_WritesUnifiedOracleReport()
    {
        string keyPath = Path.Combine(this._tempDir, "key.json");
        string resultsPath = Path.Combine(this._tempDir, "results.txt");
        string outputPath = Path.Combine(this._tempDir, "oracle.json");

        File.WriteAllText(
            keyPath,
            """
            {
              "schemaVersion": 1,
              "seed": 42,
              "documents": 2,
              "duplicateGroups": [],
              "nearMisses": [],
              "searchTerms": [
                { "term": "alpha", "documents": ["DOC00000001"] }
              ]
            }
            """);
        File.WriteAllText(resultsPath, "DOC00000001\n");

        int exit = AnswerKeyScorerCliWorkflow.Run(
        [
            "--score-answer-key", keyPath,
            "--results", resultsPath,
            "--output", outputPath,
        ]);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(File.ReadAllText(outputPath));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("score-answer-key", doc.RootElement.GetProperty("workflow").GetString());
        Assert.Equal("passed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(1.0, doc.RootElement.GetProperty("metrics").GetProperty("recall").GetDouble());
    }

    [Fact]
    public void OracleReport_MapsAuditAndCheckExportReports()
    {
        var audit = new ProductionSetValidationReport { Status = "passed" };
        audit.Checks["folder-file-cap"] = "checked";
        audit.Checks["archive-compression"] = "checked";
        var auditOracle = OracleReport.FromProductionAudit(audit, "/tmp/prod");

        Assert.Equal("audit-production", auditOracle.Workflow);
        Assert.Equal("passed", auditOracle.Status);
        Assert.Equal(2, auditOracle.Counts.Passed);

        var check = new CheckExportReport { Status = "failed" };
        check.Add("native-deleted", "error", "DOC00000001", "NATIVES/001.eml", "Missing.");
        var checkOracle = OracleReport.FromCheckExport(check, "/tmp/export");

        Assert.Equal("check-export", checkOracle.Workflow);
        Assert.Equal("failed", checkOracle.Status);
        Assert.Equal(1, checkOracle.Counts.Failed);
        Assert.Single(checkOracle.Findings);
        Assert.Equal("native-deleted", checkOracle.Findings[0].Code);
    }

    [Theory]
    [InlineData((ushort)96, true)]
    [InlineData((ushort)99, true)]
    [InlineData((ushort)8, false)]
    [InlineData((ushort)0, false)]
    public void EsiProtocolValidator_ChecksForbiddenSec2026CompressionMethods(ushort method, bool shouldFail)
    {
        string prodDir = Path.Combine(this._tempDir, $"prod_{method}");
        Directory.CreateDirectory(prodDir);
        string zipPath = Path.Combine(prodDir, "vol001.zip");
        WriteMinimalSingleEntryZip(zipPath, "doc.txt", method);

        var report = EsiProtocolValidator.AuditDirectory(prodDir, EsiProtocolProfile.Sec2026, []);

        if (shouldFail)
        {
            Assert.Equal("failed", report.Checks["archive-compression"]);
            Assert.Contains(report.Findings, f => f.Code == "ESI_FORBIDDEN_COMPRESSION");
        }
        else
        {
            Assert.Equal("checked", report.Checks["archive-compression"]);
            Assert.DoesNotContain(report.Findings, f => f.Code == "ESI_FORBIDDEN_COMPRESSION");
        }
    }

    private static void WriteMinimalSingleEntryZip(string path, string entryName, ushort compressionMethod)
    {
        byte[] name = Encoding.ASCII.GetBytes(entryName);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        // Local file header (30 bytes + name)
        bw.Write(0x04034B50u);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write(compressionMethod);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write((ushort)name.Length);
        bw.Write((ushort)0);
        bw.Write(name);

        uint cdOffset = (uint)fs.Position;
        // Central directory header (46 bytes + name)
        bw.Write(0x02014B50u);
        bw.Write((ushort)20);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write(compressionMethod);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write((ushort)name.Length);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(name);

        uint cdSize = (uint)(fs.Position - cdOffset);
        // End of central directory (22 bytes)
        bw.Write(0x06054B50u);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write(cdSize);
        bw.Write(cdOffset);
        bw.Write((ushort)0);
    }
}
