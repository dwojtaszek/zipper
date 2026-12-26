using System.IO.Compression;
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
        File.WriteAllText(Path.Combine(exportDir, "DOC00000009.txt"), $"leaked {cleanSecret}");

        var result = RedactionLeakVerifier.Verify(exportDir, key, keyPath);
        Assert.Equal(0, result.LeaksDetected);
        Assert.Equal(1, result.LeaksMissed);
        Assert.Equal(1, result.CleanSpilled);
    }

    [Fact]
    public void RedactionLeakVerifier_DecodesFlateDecodePdfStreamsAndSkipsCorruptStreams()
    {
        string exportDir = Path.Combine(this._tempDir, "export_flate");
        Directory.CreateDirectory(exportDir);

        string leakSecret = RealRedactionService.BuildSecret(99, "DOC00000001");
        string shortFilterSecret = RealRedactionService.BuildSecret(99, "DOC00000002");
        string cleanSecret = RealRedactionService.BuildSecret(99, "DOC00000003");

        File.WriteAllBytes(Path.Combine(exportDir, "DOC00000001.pdf"), BuildFlatePdf($"BT ({leakSecret}) Tj ET", "/FlateDecode", "\n"));
        File.WriteAllBytes(Path.Combine(exportDir, "DOC00000002.pdf"), BuildFlatePdf($"BT ({shortFilterSecret}) Tj ET", "/Fl /DecodeParms << /Columns 4 >>", "\r\n"));
        File.WriteAllBytes(Path.Combine(exportDir, "DOC00000003.pdf"), BuildFlatePdf($"BT ({cleanSecret}) Tj ET", "/FlateDecode", "\n"));
        File.WriteAllBytes(Path.Combine(exportDir, "corrupt.pdf"), Encoding.Latin1.GetBytes("%PDF-1.4\n1 0 obj\n<< /Filter /FlateDecode >>\nstream\nnot-valid-zlib\nendstream\nendobj\n%%EOF\n"));

        string literalEndStreamSecret = RealRedactionService.BuildSecret(99, "DOC00000004");
        File.WriteAllBytes(Path.Combine(exportDir, "DOC00000004.pdf"), BuildUncompressedFlatePdf($"endstream BT ({literalEndStreamSecret}) Tj ET"));

        var key = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 99,
            Leaks:
            [
                new RedactionLeakEntry("DOC00000001", "text-under-box-pdf", leakSecret, "DOC00000001.pdf"),
                new RedactionLeakEntry("DOC00000002", "text-under-box-pdf", shortFilterSecret, "DOC00000002.pdf"),
                new RedactionLeakEntry("DOC00000004", "text-under-box-pdf", literalEndStreamSecret, "DOC00000004.pdf"),
            ],
            CleanDocuments:
            [
                new RedactionCleanEntry("DOC00000003", cleanSecret),
            ]);

        var result = RedactionLeakVerifier.Verify(exportDir, key);
        Assert.Equal(3, result.LeaksDetected);
        Assert.Equal(0, result.LeaksMissed);
        Assert.Equal(1, result.CleanSpilled);
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000001" && f.Outcome == "detected");
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000002" && f.Outcome == "detected");
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000004" && f.Outcome == "detected");
        Assert.Contains(result.Findings, f => f.Bates == "DOC00000003" && f.Outcome == "spilled");
    }

    [Fact]
    public void RedactionLeakVerifier_CoversEdgeCasesAndChunkOverlap()
    {
        string exportDir = Path.Combine(this._tempDir, "export_edges");
        Directory.CreateDirectory(exportDir);

        string indirectSecret = RealRedactionService.BuildSecret(7, "DOC00000010");
        string chunkSecret = RealRedactionService.BuildSecret(7, "DOC00000011");

        // Indirect /Length 5 0 R + \r-only EOL + bitstream decoy + non-Flate stream + missing endstream.
        byte[] indirectZlib = CompressZlib($"BT ({indirectSecret}) Tj ET");
        byte[] indirectPdf =
        [
            .. Encoding.Latin1.GetBytes("%PDF-1.4\nbitstream\n1 0 obj\n<< /Type /Metadata >>\nstream\nplain\nendstream\n2 0 obj\n<< /Filter /FlateDecode /Length 5 0 R >>\nstream\r"),
            .. indirectZlib,
            .. Encoding.Latin1.GetBytes("\rendstream\n3 0 obj\n<< /Filter /FlateDecode >>\nstream\nno-end"),
        ];
        File.WriteAllBytes(Path.Combine(exportDir, "indirect.pdf"), indirectPdf);

        // Secret straddling the 64 KiB ScanChunkBytes boundary.
        string padded = new string('A', (64 * 1024) - 8) + chunkSecret + "tail";
        File.WriteAllBytes(Path.Combine(exportDir, "chunk.pdf"), BuildFlatePdf(padded, "/FlateDecode", "\n"));

        var key = new RedactionAnswerKey(
            SchemaVersion: 1,
            Seed: 7,
            Leaks:
            [
                new RedactionLeakEntry("DOC00000010", "text-under-box-pdf", indirectSecret, "indirect.pdf"),
                new RedactionLeakEntry("DOC00000011", "text-under-box-pdf", chunkSecret, "chunk.pdf"),
                new RedactionLeakEntry("DOC00000012", "unredacted-text-left", "", "empty.txt"),
            ],
            CleanDocuments: []);

        var result = RedactionLeakVerifier.Verify(exportDir, key);
        Assert.Equal(2, result.LeaksDetected);
        Assert.Equal(1, result.LeaksMissed);

        var emptyKey = new RedactionAnswerKey(1, 7, [], []);
        Assert.Equal(1.0, RedactionLeakVerifier.Verify(exportDir, emptyKey).LeakDetectionRate);
    }

    private static byte[] CompressZlib(string content)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] plain = Encoding.ASCII.GetBytes(content);
            zlib.Write(plain, 0, plain.Length);
        }

        return ms.ToArray();
    }

    private static byte[] BuildUncompressedFlatePdf(string content)
    {
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.NoCompression, leaveOpen: true))
            {
                byte[] plain = Encoding.ASCII.GetBytes(content);
                zlib.Write(plain, 0, plain.Length);
            }

            compressed = ms.ToArray();
        }

        byte[] header = Encoding.Latin1.GetBytes($"%PDF-1.4\n1 0 obj\n<< /Length {compressed.Length} /Filter /FlateDecode >>\nstream\n");
        byte[] footer = Encoding.Latin1.GetBytes("\nendstream\nendobj\n%%EOF\n");
        return [.. header, .. compressed, .. footer];
    }

    private static byte[] BuildFlatePdf(string content, string filterName, string eol)
    {
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                byte[] plain = Encoding.ASCII.GetBytes(content);
                zlib.Write(plain, 0, plain.Length);
            }

            compressed = ms.ToArray();
        }

        byte[] header = Encoding.Latin1.GetBytes($"%PDF-1.4\n1 0 obj\n<< /Length {compressed.Length} /Filter {filterName} >>\nstream{eol}");
        byte[] footer = Encoding.Latin1.GetBytes($"{eol}endstream\nendobj\n%%EOF\n");
        return [.. header, .. compressed, .. footer];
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
