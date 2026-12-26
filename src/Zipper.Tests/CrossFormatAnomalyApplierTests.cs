using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.Config;
using Zipper.Validation;

namespace Zipper.Tests;

public sealed class CrossFormatAnomalyApplierTests : IDisposable
{
    private const char ColDelim = '\x14';
    private const char QuoteDelim = '\xfe';
    private readonly string testOutputPath;

    public CrossFormatAnomalyApplierTests()
    {
        this.testOutputPath = Path.Combine(Path.GetTempPath(), $"zipper_cf_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(this.testOutputPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(this.testOutputPath))
        {
            try
            {
                Directory.Delete(this.testOutputPath, true);
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }

    private static string JoinDat(params string[] fields)
    {
        var quote = QuoteDelim.ToString();
        var col = ColDelim.ToString();
        return string.Join(col, fields.Select(f => $"{quote}{f}{quote}"));
    }

    private static (List<string> datLines, List<string> optLines) CreateSampleLines()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "", "IMAGES\\VOL001\\DOC00000001.tif", "1", "VOL001"),
            JoinDat("DOC00000002", "TEST00000002", "DOC00000001", "IMAGES\\VOL001\\DOC00000002_001.tif", "2", "VOL001"),
            JoinDat("DOC00000003", "TEST00000003", "", "IMAGES\\VOL001\\DOC00000003.tif", "1", "VOL001"),
        };

        var optLines = new List<string>
        {
            "TEST00000001,VOL001,IMAGES\\VOL001\\DOC00000001.tif,Y,,,1",
            "TEST00000002,VOL001,IMAGES\\VOL001\\DOC00000002_001.tif,Y,,,2",
            "TEST00000002_002,VOL001,IMAGES\\VOL001\\DOC00000002_002.tif,,,,",
            "TEST00000003,VOL001,IMAGES\\VOL001\\DOC00000003.tif,Y,,,1",
        };

        return (datLines, optLines);
    }

    private static (List<string> DatLines, List<string> OptLines) CreateNoFamilyLines(string idColumn = "DOCID")
    {
        var datLines = new List<string>
        {
            JoinDat(idColumn, "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "IMAGES\\VOL001\\DOC00000001.tif", "1", "VOL001"),
            JoinDat("DOC00000002", "TEST00000002", "IMAGES\\VOL001\\DOC00000002.tif", "1", "VOL001"),
            JoinDat("DOC00000003", "TEST00000003", "IMAGES\\VOL001\\DOC00000003.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "TEST00000001,VOL001,IMAGES\\VOL001\\DOC00000001.tif,Y,,,1",
            "TEST00000002,VOL001,IMAGES\\VOL001\\DOC00000002.tif,Y,,,1",
            "TEST00000003,VOL001,IMAGES\\VOL001\\DOC00000003.tif,Y,,,1",
        };

        return (datLines, optLines);
    }

    private sealed class FirstIndexRandom : Random
    {
        public override int Next(int maxValue) => 0;
    }

    [Fact]
    public void Apply_NullArguments_ThrowsArgumentNullException()
    {
        var (datLines, optLines) = CreateSampleLines();
        Assert.Throws<ArgumentNullException>(() => CrossFormatAnomalyApplier.Apply(null!, optLines, "cross-format-desync", "1"));
        Assert.Throws<ArgumentNullException>(() => CrossFormatAnomalyApplier.Apply(datLines, null!, "cross-format-desync", "1"));
        Assert.Throws<ArgumentNullException>(() => CrossFormatAnomalyApplier.Apply(datLines, optLines, "cross-format-desync", "1", (Random)null!));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    [InlineData(3, 0)]
    public void Apply_EmptyOrHeaderOnlyBuffers_ReturnsUntouchedLinesAndEmptyAnomalies(int datCount, int optCount)
    {
        var datLines = Enumerable.Range(0, datCount).Select(i => $"Line{i}").ToList();
        var optLines = Enumerable.Range(0, optCount).Select(i => $"Opt{i},V,P,Y,,,").ToList();
        var result = CrossFormatAnomalyApplier.Apply(datLines, optLines, scenarioOrTypes: "cross-format-desync", chaosAmount: "1", seed: 42);
        Assert.Equal(datLines, result.DatLines);
        Assert.Equal(optLines, result.OptLines);
        Assert.Empty(result.Anomalies);
    }

    [Fact]
    public void Apply_UnalignedOptKeys_FallsBackToUnprocessedDatRecord()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC001", "BATES001", @"IMAGES\VOL001\DOC001.tif", "1", "VOL001"),
        };
        var optLines = new List<string> { @"MISMATCHED_KEY,VOL001,IMAGES\VOL001\DOC001.tif,Y,,,1" };
        var result = CrossFormatAnomalyApplier.Apply(datLines, optLines, scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount, chaosAmount: "1", seed: 42);
        Assert.NotEmpty(result.Anomalies);
        Assert.Equal("DOC001", result.DatAnomalies[0].RecordID);
        Assert.Equal("MISMATCHED_KEY", result.OptAnomalies[0].RecordID);
    }

    [Fact]
    public void Apply_ZeroAmount_MakesNoChanges()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "0",
            seed: 42);

        Assert.Equal(datLines, result.DatLines);
        Assert.Equal(optLines, result.OptLines);
        Assert.Empty(result.Anomalies);
    }

    [Fact]
    public void Apply_DesyncPagecount_CorruptsAndProducesReciprocalPeerAudit()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        Assert.Equal(ChaosAnomalyTypes.CrossFormat.DesyncPagecount, datAnomaly.ErrorType);
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.DesyncPagecount, optAnomaly.ErrorType);

        Assert.NotNull(datAnomaly.Peer);
        Assert.Equal("loadfile.opt", datAnomaly.Peer.File);
        Assert.Equal(optAnomaly.LineNumber, datAnomaly.Peer.LineNumber);
        Assert.Equal(optAnomaly.RecordID, datAnomaly.Peer.RecordID);

        Assert.NotNull(optAnomaly.Peer);
        Assert.Equal("loadfile.dat", optAnomaly.Peer.File);
        Assert.Equal(datAnomaly.LineNumber, optAnomaly.Peer.LineNumber);
        Assert.Equal(datAnomaly.RecordID, optAnomaly.Peer.RecordID);
    }

    [Fact]
    public void Apply_DesyncPagecount_OnePageDocumentEmitsSevenColumnOptRow()
    {
        var (datLines, optLines) = CreateNoFamilyLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            seed: 42);

        Assert.Equal(optLines.Count + 1, result.OptLines.Count);
        Assert.All(result.OptLines, line => Assert.Equal(7, line.Split(',').Length));
    }

    [Fact]
    public void Apply_DesyncPagecount_BatesEnding001_UsesDistinctContinuationIdentity()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "CASE_001", "IMAGES\\VOL001\\CASE_001.tif", "1", "VOL001"),
            JoinDat("DOC00000002", "CASE_002", "IMAGES\\VOL001\\CASE_002.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "CASE_001,VOL001,IMAGES\\VOL001\\CASE_001.tif,Y,,,1",
            "CASE_002,VOL001,IMAGES\\VOL001\\CASE_002.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        var recordIds = result.OptLines.Select(line => line.Split(',')[0]).ToArray();

        Assert.Contains("CASE_001_002", recordIds);
        Assert.Equal(recordIds.Length, recordIds.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(
            result.OptLines,
            line => line.StartsWith("CASE_001_002,VOL001,IMAGES\\VOL001\\CASE_001_002.tif,", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_PageSuffixOnePageDocument_ContinuesFromDocumentBates()
    {
        // Page-suffix mode keys a one-page document's first page as TEST00000002_001, so the added
        // continuation page must extend the document Bates number rather than the first-page key (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000002", "TEST00000002", "IMAGES\\VOL001\\TEST00000002.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "TEST00000002_001,VOL001,IMAGES\\VOL001\\TEST00000002_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "TEST00000002_002,VOL001,IMAGES\\VOL001\\TEST00000002_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.Contains("_001_002", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_KeyWithoutPageSuffix_DoesNotTrimToDatKeyPrefix()
    {
        // "ABC" is a DAT Bates number, but the OPT key "ABC1234" carries no _001 page suffix, so its
        // continuation must extend "ABC1234" rather than trim the last four characters to "ABC" (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "ABC", "IMAGES\\VOL001\\ABC.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "ABC1234,VOL001,IMAGES\\VOL001\\ABC1234.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "ABC1234_002,VOL001,IMAGES\\VOL001\\ABC1234_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.StartsWith("ABC_002,", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_PageSuffixKeyWithDatBaseKeyAlsoPresent_ExtendsSuffixKey()
    {
        // DAT carries both CASE and CASE_001 as Bates numbers. The OPT key CASE_001 is its own one-page
        // document, so its continuation must extend CASE_001 rather than the base key CASE (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "CASE", "IMAGES\\VOL001\\CASE.tif", "1", "VOL001"),
            JoinDat("DOC00000002", "CASE_001", "IMAGES\\VOL001\\CASE_001.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "CASE_001,VOL001,IMAGES\\VOL001\\CASE_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "CASE_001_002,VOL001,IMAGES\\VOL001\\CASE_001_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.StartsWith("CASE_002,", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_PageSuffixKeyMatchingOnlyDatDocId_ExtendsDocumentBates()
    {
        // DAT carries ABC_001 only as a DocId; its Bates number is ABC. The OPT key ABC_001 is the first-page key
        // of document ABC, so the continuation must extend ABC rather than produce ABC_001_002 (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("ABC_001", "ABC", "IMAGES\\VOL001\\ABC.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "ABC_001,VOL001,IMAGES\\VOL001\\ABC_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "ABC_002,VOL001,IMAGES\\VOL001\\ABC_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.Contains("_001_002", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_PageSuffixKeyDocIdWithoutBates_KeepsSuffixKey()
    {
        // The DAT record has no Bates number, so its DocId CASE_001 is its document identity. The OPT key CASE_001
        // is that document's own key, so the continuation must extend CASE_001 rather than CASE (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("CASE_001", string.Empty, "IMAGES\\VOL001\\CASE_001.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "CASE_001,VOL001,IMAGES\\VOL001\\CASE_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "CASE_001_002,VOL001,IMAGES\\VOL001\\CASE_001_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.StartsWith("CASE_002,", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_BegBatesControlOverride_ExtendsBatesNotDocId()
    {
        // The standard profile writes BEGBATES, not BATES_NUMBER. Here DOCID is a control-number override (ABC_001)
        // and BEGBATES is the document Bates number ABC, so the continuation must extend ABC (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BEGBATES", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("ABC_001", "ABC", "IMAGES\\VOL001\\ABC.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "ABC_001,VOL001,IMAGES\\VOL001\\ABC_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "ABC_002,VOL001,IMAGES\\VOL001\\ABC_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.Contains("_001_002", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_BegBatesEqualToSuffixKey_KeepsSuffixKey()
    {
        // BEGBATES is the document Bates number ABC_001 itself, so its first-page key ABC_001 is the document's own key.
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BEGBATES", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("ABC_001", "ABC_001", "IMAGES\\VOL001\\ABC_001.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "ABC_001,VOL001,IMAGES\\VOL001\\ABC_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "ABC_001_002,VOL001,IMAGES\\VOL001\\ABC_001_002.tif,,,,");
    }

    [Fact]
    public void Apply_DesyncPagecount_BatesColumnFirst_KeepsSuffixKeyThatIsTheBates()
    {
        // The Bates column is the first DAT column, so its index is 0. The OPT key ABC_001 is that record's Bates
        // number, so it is the document's own key and the continuation must extend it (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("BATES_NUMBER", "DOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("ABC_001", "DOC00000001", "IMAGES\\VOL001\\ABC_001.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "ABC_001,VOL001,IMAGES\\VOL001\\ABC_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "ABC_001_002,VOL001,IMAGES\\VOL001\\ABC_001_002.tif,,,,");
    }

    [Fact]
    public void Apply_DesyncPagecount_PageSuffixKeyBatesHiddenByEarlierDocId_KeepsSuffixKey()
    {
        // R2's Bates number is ABC_001, a document Bates number of its own. R1's DocId is also ABC_001. The OPT key
        // ABC_001 is R2's Bates number, so the audit must name R2, and the continuation must still extend ABC_001 (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("ABC_001", "ABC", "IMAGES\\VOL001\\ABC.tif", "1", "VOL001"),
            JoinDat("XYZ", "ABC_001", "IMAGES\\VOL001\\ABC_001.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "ABC_001,VOL001,IMAGES\\VOL001\\ABC_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "ABC_001_002,VOL001,IMAGES\\VOL001\\ABC_001_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.StartsWith("ABC_002,", StringComparison.Ordinal));
        var datAnomaly = Assert.Single(result.DatAnomalies);
        Assert.Equal("XYZ", datAnomaly.RecordID);
        Assert.Equal("3", datAnomaly.LineNumber);
    }

    [Fact]
    public void Apply_DesyncPagecount_PageSuffixKeyAbsentFromDat_ExtendsDocumentBates()
    {
        // TEST00000002_001 has no DAT record, neither under its own key nor under its base TEST00000002.
        // It is still the first-page key of a page-suffixed one-page document, so the continuation extends
        // TEST00000002 rather than producing TEST00000002_001_002 (REQ-239).
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "IMAGES\\VOL001\\TEST00000001.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "TEST00000002_001,VOL001,IMAGES\\VOL001\\TEST00000002_001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Contains(
            result.OptLines,
            line => line == "TEST00000002_002,VOL001,IMAGES\\VOL001\\TEST00000002_002.tif,,,,");
        Assert.DoesNotContain(result.OptLines, line => line.Contains("_001_002", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_DesyncPagecount_MultipageOptKeyEnding001_PairsWithBaseDatRecordAndProducesAccurateAudit()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "IMAGES\\VOL001\\DOC00000001_001.tif", "2", "VOL001"),
            JoinDat("DOC00000002", "TEST00000002", "IMAGES\\VOL001\\DOC00000002.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "TEST00000001_001,VOL001,IMAGES\\VOL001\\DOC00000001_001.tif,Y,,,2",
            "TEST00000001_002,VOL001,IMAGES\\VOL001\\DOC00000001_002.tif,,,,",
            "TEST00000002,VOL001,IMAGES\\VOL001\\DOC00000002.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        // The multipage OPT document break TEST00000001_001 must pair with DOC00000001, not the random second doc
        Assert.Equal("DOC00000001", datAnomaly.RecordID);
        Assert.Equal("TEST00000001_001", optAnomaly.RecordID);
        Assert.NotNull(datAnomaly.Peer);
        Assert.Equal("TEST00000001_001", datAnomaly.Peer.RecordID);
        Assert.NotNull(optAnomaly.Peer);
        Assert.Equal("DOC00000001", optAnomaly.Peer.RecordID);
    }

    [Fact]
    public void Apply_DesyncPath_MultipageOptKeyEnding001_PairsWithMatchingDatRecord()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "IMAGES\\VOL001\\DOC00000001_001.tif", "2", "VOL001"),
            JoinDat("DOC00000002", "TEST00000002", "IMAGES\\VOL001\\DOC00000002.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "TEST00000001_001,VOL001,IMAGES\\VOL001\\DOC00000001_001.tif,Y,,,2",
            "TEST00000001_002,VOL001,IMAGES\\VOL001\\DOC00000001_002.tif,,,,",
            "TEST00000002,VOL001,IMAGES\\VOL001\\DOC00000002.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPath,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        Assert.Equal("DOC00000001", datAnomaly.RecordID);
        Assert.Equal("TEST00000001_001", optAnomaly.RecordID);
        Assert.NotNull(datAnomaly.Peer);
        Assert.Equal("TEST00000001_001", datAnomaly.Peer.RecordID);
        Assert.NotNull(optAnomaly.Peer);
        Assert.Equal("DOC00000001", optAnomaly.Peer.RecordID);
    }

    [Fact]
    public void Apply_DesyncOrder_SwapsOptDocumentOrderAndProducesReciprocalAudit()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncOrder,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        Assert.Equal(ChaosAnomalyTypes.CrossFormat.DesyncOrder, datAnomaly.ErrorType);
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.DesyncOrder, optAnomaly.ErrorType);

        Assert.NotNull(datAnomaly.Peer);
        Assert.Equal("loadfile.opt", datAnomaly.Peer.File);
        Assert.NotNull(optAnomaly.Peer);
        Assert.Equal("loadfile.dat", optAnomaly.Peer.File);

        // Verify OPT order actually changed while DAT preserves its original bytes
        Assert.NotEqual(optLines, result.OptLines);
        Assert.Equal(datLines, result.DatLines);
    }

    [Fact]
    public void Apply_DesyncOrder_AuditsMovedOptDocumentLineNumber()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncOrder,
            chaosAmount: "1",
            seed: 42);

        var optAnomaly = Assert.Single(result.OptAnomalies);
        int actualLineNumber = Array.FindIndex(
            result.OptLines.ToArray(),
            line => line.StartsWith($"{optAnomaly.RecordID},", StringComparison.Ordinal)) + 1;

        Assert.True(actualLineNumber > 0, $"OPT record '{optAnomaly.RecordID}' must be present in the emitted lines.");
        Assert.Equal(actualLineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), optAnomaly.LineNumber);
    }

    [Fact]
    public void Apply_CombinedDesyncScenario_AuditsFinalPeerLineNumbers()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "cross-format-desync",
            chaosAmount: "3",
            seed: 42);

        static int FindLine(IReadOnlyList<string> lines, string file, string recordId)
        {
            string marker = file == "loadfile.dat"
                ? $"{QuoteDelim}{recordId}{QuoteDelim}"
                : $"{recordId},";
            return Array.FindIndex(
                lines.ToArray(),
                line => line.StartsWith(marker, StringComparison.Ordinal)) + 1;
        }

        foreach (var anomaly in result.Anomalies)
        {
            Assert.NotNull(anomaly.Peer);
            var anomalyLines = anomaly.File == "loadfile.dat" ? result.DatLines : result.OptLines;
            int anomalyLine = FindLine(anomalyLines, anomaly.File!, anomaly.RecordID);
            Assert.True(anomalyLine > 0, $"Record '{anomaly.RecordID}' must be present in {anomaly.File}.");
            Assert.Equal(anomalyLine.ToString(System.Globalization.CultureInfo.InvariantCulture), anomaly.LineNumber);

            var peerLines = anomaly.Peer.File == "loadfile.dat" ? result.DatLines : result.OptLines;
            int peerLine = FindLine(peerLines, anomaly.Peer.File, anomaly.Peer.RecordID);
            Assert.True(peerLine > 0, $"Peer record '{anomaly.Peer.RecordID}' must be present in {anomaly.Peer.File}.");
            Assert.Equal(peerLine.ToString(System.Globalization.CultureInfo.InvariantCulture), anomaly.Peer.LineNumber);
        }
    }

    [Fact]
    public void Apply_CombinedFamilyScenario_AuditsRemovedDatRowsAtFinalGapLine()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "broken-families",
            chaosAmount: "2",
            seed: 42);

        Assert.Equal(2, result.DatLines.Count);
        Assert.Equal("2", result.DatAnomalies[0].LineNumber);
        Assert.Equal("3", result.DatAnomalies[1].LineNumber);
    }

    [Fact]
    public void Apply_DesyncPath_MutatesOptVolumeAndProducesReciprocalAudit()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPath,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        Assert.Equal(ChaosAnomalyTypes.CrossFormat.DesyncPath, datAnomaly.ErrorType);
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.DesyncPath, optAnomaly.ErrorType);

        Assert.NotNull(datAnomaly.Peer);
        Assert.Equal("loadfile.opt", datAnomaly.Peer.File);
        Assert.NotNull(optAnomaly.Peer);
        Assert.Equal("loadfile.dat", optAnomaly.Peer.File);

        Assert.Contains(result.OptLines, l => l.Contains("VOL999", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_OrphanAttachment_RemovesParentFromDatAndProducesReciprocalAudit()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.OrphanAttachment,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        Assert.Equal(ChaosAnomalyTypes.CrossFormat.OrphanAttachment, datAnomaly.ErrorType);
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.OrphanAttachment, optAnomaly.ErrorType);

        // Parent DOC00000001 should be dropped from DAT, leaving DOC00000002 orphaned
        Assert.DoesNotContain(result.DatLines, l => l.StartsWith($"\u00feDOC00000001\u00fe", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_OptLineWithoutDocBreakColumn_IsGroupedWithoutThrowing()
    {
        var (datLines, _) = CreateNoFamilyLines();
        var optLines = new List<string>
        {
            @"TEST00000001,VOL001,IMAGES\VOL001\DOC00000001.tif",
            @"TEST00000002,VOL001,IMAGES\VOL001\DOC00000002.tif",
            @"TEST00000003,VOL001,IMAGES\VOL001\DOC00000003.tif",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            seed: 42);

        Assert.Equal(datLines.Count, result.DatLines.Count);
    }

    [Fact]
    public void Apply_OrphanAttachment_WhenDocIdRepeatsAnotherRecordsBates_DropsTrueDocIdParent()
    {
        // PARENTDOCID values name DocIds, so the DocId-only lookup must not resolve a DocId that
        // repeats another record's Bates number to that Bates-bearing record.
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("D1", "B1", "", @"IMAGES\VOL001\D1.tif", "1", "VOL001"),
            JoinDat("B1", "B2", "", @"IMAGES\VOL001\B1.tif", "1", "VOL001"),
            JoinDat("D3", "B3", "B1", @"IMAGES\VOL001\D3.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            @"B1,VOL001,IMAGES\VOL001\D1.tif,Y,,,1",
            @"B2,VOL001,IMAGES\VOL001\B1.tif,Y,,,1",
            @"B3,VOL001,IMAGES\VOL001\D3.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.OrphanAttachment,
            chaosAmount: "1",
            seed: 42);

        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        Assert.Contains("parent 'B1' dropped", datAnomaly.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(result.DatLines, l => l.StartsWith($"\u00feB1\u00fe", StringComparison.Ordinal));
        Assert.Contains(result.DatLines, l => l.StartsWith($"\u00feD1\u00fe", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_MissingChild_RemovesAttachmentFromDatAndProducesReciprocalAudit()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.MissingChild,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        Assert.Equal(ChaosAnomalyTypes.CrossFormat.MissingChild, datAnomaly.ErrorType);
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.MissingChild, optAnomaly.ErrorType);

        // Child DOC00000002 should be dropped from DAT while remaining in OPT
        Assert.DoesNotContain(result.DatLines, l => l.StartsWith($"\u00feDOC00000002\u00fe", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_MissingChild_NoExistingFamilyCreatesMissingDatChildAndRetainsItsOptDocument()
    {
        var (datLines, optLines) = CreateNoFamilyLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.MissingChild,
            chaosAmount: "1",
            seed: 42);

        var header = ProductionSetPostValidator.ParseDatLine(result.DatLines[0], ColDelim, QuoteDelim);
        int docIdIndex = header.FindIndex(h => h == "DOCID");
        int endAttachIndex = header.FindIndex(h => h == "ENDATTACH");
        Assert.Equal(0, header.Count(h => h == "PARENTDOCID"));
        Assert.Equal(1, header.Count(h => h == "ENDATTACH"));
        Assert.Equal(datLines.Count - 1, result.DatLines.Count);
        Assert.Equal(optLines.Count, result.OptLines.Count);

        var records = result.DatLines.Skip(1)
            .Select(line => ProductionSetPostValidator.ParseDatLine(line, ColDelim, QuoteDelim))
            .ToList();
        var datAnomaly = Assert.Single(result.DatAnomalies);
        var optAnomaly = Assert.Single(result.OptAnomalies);
        Assert.DoesNotContain(records, fields => fields[docIdIndex] == datAnomaly.RecordID);
        Assert.Contains(records, fields => fields[endAttachIndex] == optAnomaly.RecordID);
        Assert.Equal(optAnomaly.RecordID, datAnomaly.Peer!.RecordID);
        Assert.Equal(datAnomaly.RecordID, optAnomaly.Peer!.RecordID);
        Assert.Contains(result.OptLines, line => line.StartsWith($"{optAnomaly.RecordID},", StringComparison.Ordinal));
        Assert.Equal(optAnomaly.LineNumber, datAnomaly.Peer.LineNumber);
        Assert.Equal(datAnomaly.LineNumber, optAnomaly.Peer.LineNumber);
    }

    [Fact]
    public void Apply_MissingChild_BegBatesControlOverride_EndAttachNamesChildBates()
    {
        // The standard profile writes BEGBATES, and DOCID is a control-number override. The removed child CN1 has
        // Bates number AAA, so the surviving parent's ENDATTACH must name AAA, as it does for a BATES_NUMBER DAT.
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BEGBATES", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("CN1", "AAA", "IMAGES\\VOL001\\AAA.tif", "1", "VOL001"),
            JoinDat("CN2", "BBB", "IMAGES\\VOL001\\BBB.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "AAA,VOL001,IMAGES\\VOL001\\AAA.tif,Y,,,1",
            "BBB,VOL001,IMAGES\\VOL001\\BBB.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.MissingChild,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        var header = ProductionSetPostValidator.ParseDatLine(result.DatLines[0], ColDelim, QuoteDelim);
        int endAttachIndex = header.FindIndex(h => h == "ENDATTACH");
        Assert.True(endAttachIndex >= 0);
        var parent = Assert.Single(
            result.DatLines.Skip(1).Select(line => ProductionSetPostValidator.ParseDatLine(line, ColDelim, QuoteDelim)));
        Assert.Equal("CN2", parent[header.FindIndex(h => h == "DOCID")]);
        Assert.Equal("AAA", parent[endAttachIndex]);
    }

    [Fact]
    public void Apply_BrokenParent_FullAmountTargetsDistinctDatRecords()
    {
        var (datLines, optLines) = CreateNoFamilyLines();

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.BrokenParent,
            chaosAmount: "100%",
            seed: 42);

        var header = ProductionSetPostValidator.ParseDatLine(datLines[0], ColDelim, QuoteDelim);
        int docIdIndex = header.FindIndex(column => column == "DOCID");
        var inputRecordIds = datLines.Skip(1)
            .Select(line => ProductionSetPostValidator.ParseDatLine(line, ColDelim, QuoteDelim)[docIdIndex])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetedRecordIds = result.DatAnomalies
            .Select(anomaly => anomaly.RecordID)
            .Where(inputRecordIds.Contains)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(3, result.DatAnomalies.Count);
        Assert.Equal(3, targetedRecordIds.Count);
    }

    [Fact]
    public void Apply_BrokenFamilies_WithoutParentColumnAddsColumnOnlyOnce()
    {
        var (datLines, optLines) = CreateNoFamilyLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "broken-families",
            chaosAmount: "3",
            seed: 42);

        var header = ProductionSetPostValidator.ParseDatLine(result.DatLines[0], ColDelim, QuoteDelim);

        Assert.Equal(1, header.Count(h => h == "PARENTDOCID"));
    }

    [Fact]
    public void Apply_OrphanAttachment_ControlNumberColumn_AuditsTheEmittedRecord()
    {
        var (datLines, optLines) = CreateNoFamilyLines("Control Number");
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.OrphanAttachment,
            chaosAmount: "1",
            seed: 42);

        var header = ProductionSetPostValidator.ParseDatLine(result.DatLines[0], ColDelim, QuoteDelim);
        int recordIdIndex = header.FindIndex(h => h == "Control Number");
        int parentIdIndex = header.FindIndex(h => h == "PARENTDOCID");
        var anomaly = Assert.Single(result.DatAnomalies);
        int lineNumber = Array.FindIndex(
            result.DatLines.ToArray(),
            line => line.StartsWith($"{QuoteDelim}{anomaly.RecordID}{QuoteDelim}", StringComparison.Ordinal)) + 1;

        Assert.True(lineNumber > 0);
        Assert.Equal(lineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), anomaly.LineNumber);
        var fields = ProductionSetPostValidator.ParseDatLine(result.DatLines[lineNumber - 1], ColDelim, QuoteDelim);
        Assert.Equal("DOC_PARENT_MISSING", fields[parentIdIndex]);
        Assert.False(string.IsNullOrEmpty(fields[recordIdIndex]));
    }

    [Fact]
    public void Apply_BrokenParent_CorruptsParentDocIdAndProducesReciprocalAudit()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.BrokenParent,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        var optAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.opt");

        Assert.Equal(ChaosAnomalyTypes.CrossFormat.BrokenParent, datAnomaly.ErrorType);
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.BrokenParent, optAnomaly.ErrorType);

        Assert.Contains(result.DatLines, l => l.Contains("INVALID_PARENT", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_Determinism_SameSeedProducesIdenticalResults()
    {
        var (dat1, opt1) = CreateSampleLines();
        var (dat2, opt2) = CreateSampleLines();

        var res1 = CrossFormatAnomalyApplier.Apply(dat1, opt1, scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount, chaosAmount: "1", seed: 12345);
        var res2 = CrossFormatAnomalyApplier.Apply(dat2, opt2, scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount, chaosAmount: "1", seed: 12345);

        Assert.Equal(res1.DatLines, res2.DatLines);
        Assert.Equal(res1.OptLines, res2.OptLines);
        Assert.Equal(res1.Anomalies.Count, res2.Anomalies.Count);
        for (int i = 0; i < res1.Anomalies.Count; i++)
        {
            Assert.Equal(res1.Anomalies[i].ErrorType, res2.Anomalies[i].ErrorType);
            Assert.Equal(res1.Anomalies[i].LineNumber, res2.Anomalies[i].LineNumber);
            Assert.Equal(res1.Anomalies[i].RecordID, res2.Anomalies[i].RecordID);
            Assert.Equal(res1.Anomalies[i].File, res2.Anomalies[i].File);
            Assert.Equal(res1.Anomalies[i].Peer?.LineNumber, res2.Anomalies[i].Peer?.LineNumber);
        }
    }

    [Theory]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    public void Apply_NamedScenarios_ProduceExpectedAnomalyCategories(string scenario)
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: scenario,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
        var allTypes = result.Anomalies.Select(a => a.ErrorType).Distinct().ToList();

        if (scenario == "cross-format-desync")
        {
            Assert.All(allTypes, t => Assert.Contains(t, ChaosAnomalyTypes.CrossFormat.DesyncTypes));
        }
        else
        {
            Assert.All(allTypes, t => Assert.Contains(t, ChaosAnomalyTypes.CrossFormat.FamilyTypes));
        }
    }

    [Fact]
    public void ChaosEngine_ApplyCrossFormat_DelegatesCorrectly()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = ChaosEngine.ApplyCrossFormat(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            seed: 42);

        Assert.NotEmpty(result.Anomalies);
    }

    [Fact]
    public void Validator_Dogfooding_CatchesDesyncPagecount()
    {
        var prodDir = Path.Combine(this.testOutputPath, "dogfood_pagecount");
        var (datLines, optLines) = CreateSampleLines();
        var res = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "1",
            seed: 42);

        SetupProductionSet(prodDir, res.DatLines, res.OptLines);

        var request = CreateRequest();
        var report = ProductionSetPostValidator.Validate(prodDir, request);

        Assert.Equal("failed", report.Status);
        Assert.True(report.ErrorCount > 0);
    }

    [Fact]
    public void Validator_Dogfooding_CatchesDesyncOrder()
    {
        var prodDir = Path.Combine(this.testOutputPath, "dogfood_order");
        var (datLines, optLines) = CreateSampleLines();
        var res = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncOrder,
            chaosAmount: "1",
            seed: 42);

        SetupProductionSet(prodDir, res.DatLines, res.OptLines);

        var request = CreateRequest();
        var report = ProductionSetPostValidator.Validate(prodDir, request);

        Assert.Equal("failed", report.Status);
        Assert.True(report.ErrorCount > 0);
        Assert.Contains(report.Findings, f => f.Code == "BatesConsistency");
    }

    [Fact]
    public void Validator_Dogfooding_CatchesDesyncPath()
    {
        var prodDir = Path.Combine(this.testOutputPath, "dogfood_path");
        var (datLines, optLines) = CreateSampleLines();
        var res = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPath,
            chaosAmount: "1",
            seed: 42);

        SetupProductionSet(prodDir, res.DatLines, res.OptLines);

        var request = CreateRequest();
        var report = ProductionSetPostValidator.Validate(prodDir, request);

        Assert.Equal("failed", report.Status);
        Assert.True(report.ErrorCount > 0);
        Assert.Contains(report.Findings, f => f.Code == "PathReconciliation");
    }

    [Fact]
    public void Apply_NamedScenario_WithoutAmount_UsesScenarioDefaultAmount()
    {
        var datLines = new List<string> { JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME") };
        var optLines = new List<string>();
        for (int i = 1; i <= 20; i++)
        {
            string key = $"DOC{i:D8}";
            datLines.Add(JoinDat(key, $"TEST{i:D8}", string.Empty, $"IMAGES\\VOL001\\{key}.tif", "1", "VOL001"));
            optLines.Add($"TEST{i:D8},VOL001,IMAGES\\VOL001\\{key}.tif,Y,,,1");
        }

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "cross-format-desync",
            chaosAmount: null,
            seed: 42);

        // Scenario default is 5% of 20 DAT documents; each coordinated anomaly records one DAT and one OPT entry.
        Assert.Equal(2, result.Anomalies.Count);
    }

    [Fact]
    public void Validator_Dogfooding_CatchesOrphanAttachment()
    {
        var prodDir = Path.Combine(this.testOutputPath, "dogfood_orphan");
        var (datLines, optLines) = CreateSampleLines();
        var res = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.OrphanAttachment,
            chaosAmount: "1",
            seed: 42);

        SetupProductionSet(prodDir, res.DatLines, res.OptLines);

        var report = ProductionSetPostValidator.Validate(prodDir, CreateRequest());

        Assert.Equal("failed", report.Status);
        Assert.Contains(report.Findings, f => f.Code == "BatesConsistency");
    }

    [Fact]
    public void Validator_Dogfooding_CatchesMissingChild()
    {
        var prodDir = Path.Combine(this.testOutputPath, "dogfood_missing_child");
        var (datLines, optLines) = CreateSampleLines();
        var res = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.MissingChild,
            chaosAmount: "1",
            seed: 42);

        SetupProductionSet(prodDir, res.DatLines, res.OptLines);

        var report = ProductionSetPostValidator.Validate(prodDir, CreateRequest());

        Assert.Equal("failed", report.Status);
        Assert.Contains(report.Findings, f => f.Code == "OptBoundary");
    }

    [Fact]
    public void Validator_Dogfooding_CatchesBrokenParent()
    {
        var prodDir = Path.Combine(this.testOutputPath, "dogfood_broken_parent");
        var (datLines, optLines) = CreateSampleLines();
        var res = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.BrokenParent,
            chaosAmount: "1",
            seed: 42);

        SetupProductionSet(prodDir, res.DatLines, res.OptLines);

        var report = ProductionSetPostValidator.Validate(prodDir, CreateRequest());

        Assert.Equal("failed", report.Status);
        Assert.Contains(report.Findings, f => f.Code == "BatesConsistency");
    }

    [Fact]
    public void Apply_MissingChild_OptChildNull_DoesNotSkipNextCandidate()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "", "IMAGES\\VOL001\\DOC00000001.tif", "1", "VOL001"),
            JoinDat("DOC00000002", "TEST00000002", "DOC00000001", "IMAGES\\VOL001\\DOC00000002.tif", "1", "VOL001"),
            JoinDat("DOC00000003", "TEST00000003", "DOC00000001", "IMAGES\\VOL001\\DOC00000003.tif", "1", "VOL001"),
        };
        // OPT only has parent DOC1 and child DOC3 (DOC2 has no matching OPT row)
        var optLines = new List<string>
        {
            "TEST00000001,VOL001,IMAGES\\VOL001\\DOC00000001.tif,Y,,,1",
            "TEST00000003,VOL001,IMAGES\\VOL001\\DOC00000003.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.MissingChild,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        // Because DOC2 has no OPT row, it shouldn't cause DOC3 to be skipped; DOC3 should be selected as the missing child
        var datAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat");
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.MissingChild, datAnomaly.ErrorType);
        Assert.Equal("DOC00000003", datAnomaly.RecordID);
    }

    [Fact]
    public void Apply_OrphanAttachment_DoesNotDropParentAlreadyTargeted()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "", "IMAGES\\VOL001\\DOC00000001.tif", "1", "VOL001"),
            JoinDat("DOC00000002", "TEST00000002", "DOC00000001", "IMAGES\\VOL001\\DOC00000002.tif", "1", "VOL001"),
            JoinDat("DOC00000003", "TEST00000003", "", "IMAGES\\VOL001\\DOC00000003.tif", "1", "VOL001"),
            JoinDat("DOC00000004", "TEST00000004", "DOC00000003", "IMAGES\\VOL001\\DOC00000004.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "TEST00000001,VOL001,IMAGES\\VOL001\\DOC00000001.tif,Y,,,1",
            "TEST00000002,VOL001,IMAGES\\VOL001\\DOC00000002.tif,Y,,,1",
            "TEST00000003,VOL001,IMAGES\\VOL001\\DOC00000003.tif,Y,,,1",
            "TEST00000004,VOL001,IMAGES\\VOL001\\DOC00000004.tif,Y,,,1",
        };

        // First apply desync-path targeting DOC00000001, then orphan-attachment
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: $"{ChaosAnomalyTypes.CrossFormat.DesyncPath},{ChaosAnomalyTypes.CrossFormat.OrphanAttachment}",
            chaosAmount: "2",
            random: new FirstIndexRandom());

        Assert.Equal(4, result.Anomalies.Count); // 2 DAT, 2 OPT
        var pathAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat" && a.ErrorType == ChaosAnomalyTypes.CrossFormat.DesyncPath);
        Assert.Equal("DOC00000001", pathAnomaly.RecordID);

        // DOC00000001 was targeted by desync-path, so orphan-attachment must NOT drop DOC00000001; it must target DOC00000004 with parent DOC00000003
        var orphanAnomaly = Assert.Single(result.Anomalies, a => a.File == "loadfile.dat" && a.ErrorType == ChaosAnomalyTypes.CrossFormat.OrphanAttachment);
        Assert.Equal("DOC00000004", orphanAnomaly.RecordID);
    }

    [Fact]
    public void Apply_ScenarioOrTypes_TrimsAndNormalizesWhitespaceAndCasing()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "  DESYNC-PATH  ,  DESYNC-ORDER  ",
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.NotEmpty(result.Anomalies);
        Assert.Equal(ChaosAnomalyTypes.CrossFormat.DesyncPath, result.Anomalies[0].ErrorType);
    }

    [Fact]
    public void Apply_ShortDatRows_SafelyPadsFieldsWithoutThrowing()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001"), // Only 2 fields, while header has 6 fields
        };
        var optLines = new List<string>
        {
            "TEST00000001,VOL001,IMAGES\\VOL001\\DOC00000001.tif,Y,,,1",
        };

        // Applying broken-parent requires writing to PARENTDOCID (column index 2)
        var exception = Record.Exception(() => CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.BrokenParent,
            chaosAmount: "1",
            random: new FirstIndexRandom()));

        Assert.Null(exception);
    }

    [Fact]
    public void Apply_NonCrossFormatScenario_InjectsNoAnomaliesAndPreservesLines()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "mixed-delimiters",
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Empty(result.Anomalies);
        Assert.Equal(datLines, result.DatLines);
        Assert.Equal(optLines, result.OptLines);
    }

    [Fact]
    public void Apply_UnknownOrNonCrossFormatTypes_InjectsNoAnomalies()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "unknown-type,another-non-cross-type",
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.Empty(result.Anomalies);
        Assert.Equal(datLines, result.DatLines);
        Assert.Equal(optLines, result.OptLines);
    }

    [Fact]
    public void Apply_NullOrEmptyScenarioOrTypes_StillDefaultsToAllCrossFormatTypes()
    {
        var (datLines, optLines) = CreateSampleLines();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: null,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.NotEmpty(result.Anomalies);
    }

    [Fact]
    public void Apply_DesyncOrder_CandidatePairResolvingToSameDatRecord_IsSkipped()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "", "IMAGES\\VOL001\\DOC00000001.tif", "1", "VOL001"),
        };
        // 2 OPT rows with keys not present in DAT; both fallback-clamp to DOC00000001
        var optLines = new List<string>
        {
            "UNMAPPED_A,VOL001,IMAGES\\VOL001\\A.tif,Y,,,1",
            "UNMAPPED_B,VOL001,IMAGES\\VOL001\\B.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncOrder,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        // Because both OPT documents resolve to the same DAT record (DOC00000001), desync-order must be skipped
        Assert.Empty(result.Anomalies);
        Assert.Equal(optLines, result.OptLines);
    }

    [Fact]
    public void Apply_DesyncOrder_BegBatesControlOverride_AuditsBatesMatchedRecord()
    {
        // The standard profile writes BEGBATES, and DOCID is a control-number override. The first OPT document CCC is
        // the Bates number of CN3, so the audit must name CN3 rather than the DAT record at that position (CN1).
        // The swap leaves OPT still out of DAT order (BBB, CCC, AAA), so the output remains a real desync.
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BEGBATES", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("CN1", "AAA", "IMAGES\\VOL001\\AAA.tif", "1", "VOL001"),
            JoinDat("CN2", "BBB", "IMAGES\\VOL001\\BBB.tif", "1", "VOL001"),
            JoinDat("CN3", "CCC", "IMAGES\\VOL001\\CCC.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "CCC,VOL001,IMAGES\\VOL001\\CCC.tif,Y,,,1",
            "BBB,VOL001,IMAGES\\VOL001\\BBB.tif,Y,,,1",
            "AAA,VOL001,IMAGES\\VOL001\\AAA.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncOrder,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        var datAnomaly = Assert.Single(result.DatAnomalies);
        Assert.Equal("CN3", datAnomaly.RecordID);
        Assert.Equal("4", datAnomaly.LineNumber);
        Assert.Equal(
            new[] { "BBB", "CCC", "AAA" },
            result.OptLines.Select(line => line.Split(',')[0]).ToArray());
    }

    [Fact]
    public void Apply_DesyncPath_PathWithoutVolSegment_ProducesCleanVolumePathAcrossPlatforms()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "IMAGES\\001\\DOC00000001.tif", "1", "001"),
        };
        var optLines = new List<string>
        {
            "TEST00000001,001,IMAGES\\001\\DOC00000001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPath,
            chaosAmount: "1",
            random: new FirstIndexRandom());

        Assert.NotEmpty(result.OptAnomalies);
        var modifiedRow = result.OptLines[0];
        Assert.Contains("VOL999", modifiedRow, StringComparison.Ordinal);
        // Verify path does not duplicate directory prefixes (e.g. IMAGES\VOL999\IMAGES\001\DOC00000001.tif)
        Assert.DoesNotContain("IMAGES\\VOL999\\IMAGES", modifiedRow, StringComparison.Ordinal);
        Assert.DoesNotContain("IMAGES/VOL999/IMAGES", modifiedRow, StringComparison.Ordinal);
        Assert.EndsWith("DOC00000001.tif,Y,,,1", modifiedRow, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_EmptyQuoteDelimiter_RewrittenRowsDoNotContainNulCharacters()
    {
        var datLines = new List<string>
        {
            "DOCID\u0014BATES_NUMBER\u0014PARENTDOCID\u0014IMAGE_PATH\u0014PAGECOUNT\u0014VOLUME",
            "DOC00000001\u0014TEST00000001\u0014\u0014IMAGES\\VOL001\\DOC00000001.tif\u00141\u0014VOL001",
        };
        var optLines = new List<string>
        {
            "TEST00000001,VOL001,IMAGES\\VOL001\\DOC00000001.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.BrokenParent,
            chaosAmount: "1",
            random: new FirstIndexRandom(),
            columnDelimiter: "\u0014",
            quoteDelimiter: string.Empty);

        Assert.NotEmpty(result.DatAnomalies);
        Assert.All(result.DatLines, line => Assert.DoesNotContain('\0', line));
        Assert.Contains("INVALID_PARENT_PTR", result.DatLines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("\0", result.DatLines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_DesyncPagecount_SingleOptDocWithMultipleDatRecords_DoesNotMutateSameOptDocTwice()
    {
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "TEST00000001", "IMAGES\\001\\DOC00000001.tif", "1", "001"),
            JoinDat("DOC00000002", "TEST00000002", "IMAGES\\001\\DOC00000002.tif", "1", "001"),
        };
        // Single OPT doc with key that does not match DAT doc key
        var optLines = new List<string>
        {
            "UNMAPPED_DOC,001,IMAGES\\001\\UNMAPPED_DOC.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            chaosAmount: "2",
            random: new FirstIndexRandom());

        // Exactly one pair of anomalies should be injected; the single OPT doc must not be mutated twice (which would toggle page count back)
        Assert.Single(result.DatAnomalies);
        Assert.Single(result.OptAnomalies);
        Assert.Equal(2, result.OptLines.Count);
        Assert.StartsWith("UNMAPPED_DOC_002", result.OptLines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_CrossFormatDesync_FullAmountAtScale_CompletesInLinearTime()
    {
        const int docCount = 25_000;
        var datLines = new List<string>(docCount + 1)
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
        };
        var optLines = new List<string>(docCount);
        for (int i = 1; i <= docCount; i++)
        {
            string docId = $"DOC{i:D8}";
            string imgKey = $"IMG{i:D8}_001";
            datLines.Add(JoinDat(docId, docId, $"IMAGES\\VOL001\\{imgKey}.tif", "1", "VOL001"));
            optLines.Add($"{imgKey},VOL001,IMAGES\\VOL001\\{imgKey}.tif,Y,,,1");
        }

        var sw = Stopwatch.StartNew();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "cross-format-desync",
            chaosAmount: "100%",
            seed: 42);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected linear-time completion (<5s), took {sw.Elapsed.TotalSeconds:F2}s.");
        Assert.NotEmpty(result.DatAnomalies);
        Assert.Equal(result.DatAnomalies.Count, result.OptAnomalies.Count);
        Assert.Contains(result.DatAnomalies, a => a.ErrorType == ChaosAnomalyTypes.CrossFormat.DesyncPagecount);
        Assert.Contains(result.DatAnomalies, a => a.ErrorType == ChaosAnomalyTypes.CrossFormat.DesyncOrder);
        Assert.Contains(result.DatAnomalies, a => a.ErrorType == ChaosAnomalyTypes.CrossFormat.DesyncPath);
        Assert.Equal(result.DatAnomalies.Count, result.DatAnomalies.Select(a => a.RecordID).Distinct().Count());
    }

    [Fact]
    public void Apply_BrokenFamilies_MismatchedKeysAtScale_CompletesInLinearTime()
    {
        const int docCount = 25_000;
        var datLines = new List<string>(docCount + 1)
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
        };
        var optLines = new List<string>(docCount);
        for (int i = 1; i <= docCount; i++)
        {
            string docId = $"DOC{i:D8}";
            string parentId = i % 3 == 0 ? $"DOC{i - 1:D8}" : string.Empty;
            string imgKey = $"IMG{i:D8}_001";
            datLines.Add(JoinDat(docId, docId, parentId, $"IMAGES\\VOL001\\{imgKey}.tif", "1", "VOL001"));
            optLines.Add($"{imgKey},VOL001,IMAGES\\VOL001\\{imgKey}.tif,Y,,,1");
        }

        var sw = Stopwatch.StartNew();
        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "broken-families",
            chaosAmount: "100%",
            seed: 42);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected linear-time completion (<5s), took {sw.Elapsed.TotalSeconds:F2}s.");
        Assert.NotEmpty(result.DatAnomalies);
        Assert.Equal(result.DatAnomalies.Count, result.OptAnomalies.Count);
        Assert.Contains(result.DatAnomalies, a => a.ErrorType == ChaosAnomalyTypes.CrossFormat.OrphanAttachment);
        Assert.Contains(result.DatAnomalies, a => a.ErrorType == ChaosAnomalyTypes.CrossFormat.BrokenParent);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Apply_SmallCountsAndMismatchedKeys_FullAmount_DoesNotThrow(int docCount)
    {
        var datLines = new List<string>(docCount + 1)
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
        };
        var optLines = new List<string>(docCount);
        for (int i = 1; i <= docCount; i++)
        {
            datLines.Add(JoinDat($"DOC{i:D8}", $"DOC{i:D8}", $"IMAGES\\VOL001\\IMG{i:D8}_001.tif", "1", "VOL001"));
            optLines.Add($"IMG{i:D8}_001,VOL001,IMAGES\\VOL001\\IMG{i:D8}_001.tif,Y,,,1");
        }

        var desyncResult = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "cross-format-desync",
            chaosAmount: "100%",
            seed: 42);
        var missingChildResult = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.MissingChild,
            chaosAmount: "100%",
            seed: 42);

        Assert.Equal(desyncResult.DatAnomalies.Count, desyncResult.OptAnomalies.Count);
        Assert.Empty(missingChildResult.DatAnomalies);
        Assert.Empty(missingChildResult.OptAnomalies);
    }

    [Theory]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    [InlineData("desync-pagecount,desync-order,desync-path,orphan-attachment,missing-child,broken-parent")]
    public void Apply_SameSeed_ProducesByteIdenticalOutputAcrossRepeatedRuns(string scenarioOrTypes)
    {
        var (datLines, optLines) = BuildMixedFamilyDataset(docCount: 120);

        var first = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: scenarioOrTypes,
            chaosAmount: "100%",
            seed: 42);
        var second = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: scenarioOrTypes,
            chaosAmount: "100%",
            seed: 42);

        Assert.Equal(first.DatLines, second.DatLines);
        Assert.Equal(first.OptLines, second.OptLines);
        Assert.Equal(JsonSerializer.Serialize(first.DatAnomalies), JsonSerializer.Serialize(second.DatAnomalies));
        Assert.Equal(JsonSerializer.Serialize(first.OptAnomalies), JsonSerializer.Serialize(second.OptAnomalies));
    }

    [Fact]
    public void Apply_AllCrossFormatTypes_FullAmountWithRemovalsAndMixedKeys_MaintainsPoolInvariants()
    {
        var (datLines, optLines) = BuildMixedFamilyDataset(docCount: 120);

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: "desync-pagecount,desync-order,desync-path,orphan-attachment,missing-child,broken-parent",
            chaosAmount: "100%",
            seed: 42);

        Assert.NotEmpty(result.DatAnomalies);
        Assert.Equal(result.DatAnomalies.Count, result.OptAnomalies.Count);

        string[] expectedTypes =
        [
            ChaosAnomalyTypes.CrossFormat.DesyncPagecount,
            ChaosAnomalyTypes.CrossFormat.DesyncOrder,
            ChaosAnomalyTypes.CrossFormat.DesyncPath,
            ChaosAnomalyTypes.CrossFormat.OrphanAttachment,
            ChaosAnomalyTypes.CrossFormat.MissingChild,
            ChaosAnomalyTypes.CrossFormat.BrokenParent,
        ];
        foreach (string expectedType in expectedTypes)
        {
            Assert.Contains(result.DatAnomalies, a => a.ErrorType == expectedType);
            Assert.Contains(result.OptAnomalies, a => a.ErrorType == expectedType);
        }

        // Pool invariant: no DAT record is ever double-targeted across any anomaly type.
        Assert.Equal(
            result.DatAnomalies.Count,
            result.DatAnomalies.Select(a => a.RecordID).Distinct(StringComparer.Ordinal).Count());

        // Pool invariant: no OPT document is double-targeted by pagecount/path mutations.
        var singleOptAnomalies = result.OptAnomalies
            .Where(a => a.ErrorType is ChaosAnomalyTypes.CrossFormat.DesyncPagecount or ChaosAnomalyTypes.CrossFormat.DesyncPath)
            .ToList();
        Assert.Equal(
            singleOptAnomalies.Count,
            singleOptAnomalies.Select(a => a.RecordID).Distinct(StringComparer.Ordinal).Count());

        // Oracle parity: every emitted anomaly maps cleanly to a known ChaosExpectationOracle outcome class.
        foreach (var anomaly in result.DatAnomalies.Concat(result.OptAnomalies))
        {
            Assert.False(string.IsNullOrWhiteSpace(ChaosExpectationOracle.ExpectedOutcomeClass(anomaly.ErrorType)));
        }
    }

    [Fact]
    public void Apply_DesyncOrder_MixedMappedAndUnmappedKeys_RequeuesNeighborAfterSwap()
    {
        // Pair 0 is initially invalid because OPT[0] is unmapped (falls back to DAT[0]) and OPT[1] maps to DAT[0].
        // Swapping pair 1 (OPT[1] <-> OPT[2]) moves unmapped OPT[2] into slot 1, making pair 0 valid if requeued.
        var datLines = new List<string>
        {
            JoinDat("DOCID", "BATES_NUMBER", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
            JoinDat("DOC00000001", "DOC00000001", "IMAGES\\VOL001\\DOC00000001.tif", "1", "VOL001"),
            JoinDat("DOC00000002", "DOC00000002", "IMAGES\\VOL001\\DOC00000002.tif", "1", "VOL001"),
            JoinDat("DOC00000003", "DOC00000003", "IMAGES\\VOL001\\DOC00000003.tif", "1", "VOL001"),
            JoinDat("DOC00000004", "DOC00000004", "IMAGES\\VOL001\\DOC00000004.tif", "1", "VOL001"),
        };
        var optLines = new List<string>
        {
            "UNMAPPED_0,VOL001,IMAGES\\VOL001\\UNMAPPED_0.tif,Y,,,1",
            "DOC00000001,VOL001,IMAGES\\VOL001\\DOC00000001.tif,Y,,,1",
            "DOC00000003,VOL001,IMAGES\\VOL001\\DOC00000003.tif,Y,,,1",
            "UNMAPPED_3,VOL001,IMAGES\\VOL001\\UNMAPPED_3.tif,Y,,,1",
        };

        var result = CrossFormatAnomalyApplier.Apply(
            datLines,
            optLines,
            scenarioOrTypes: ChaosAnomalyTypes.CrossFormat.DesyncOrder,
            chaosAmount: "100%",
            random: new FirstIndexRandom());

        Assert.NotEmpty(result.DatAnomalies);
        Assert.Equal(result.DatAnomalies.Count, result.OptAnomalies.Count);
        Assert.Equal(
            result.DatAnomalies.Count,
            result.DatAnomalies.Select(a => a.RecordID).Distinct(StringComparer.Ordinal).Count());
    }

    private static (List<string> DatLines, List<string> OptLines) BuildMixedFamilyDataset(int docCount)
    {
        var datLines = new List<string>(docCount + 1)
        {
            JoinDat("DOCID", "BATES_NUMBER", "PARENTDOCID", "IMAGE_PATH", "PAGECOUNT", "VOLUME"),
        };
        var optLines = new List<string>(docCount);
        for (int i = 1; i <= docCount; i++)
        {
            string docId = $"DOC{i:D8}";
            string parentId = i % 4 == 0 ? $"DOC{i - 1:D8}" : string.Empty;
            string optKey = i % 2 == 0 ? docId : $"IMG{i:D8}_001";
            datLines.Add(JoinDat(docId, docId, parentId, $"IMAGES\\VOL001\\{optKey}.tif", "1", "VOL001"));
            optLines.Add($"{optKey},VOL001,IMAGES\\VOL001\\{optKey}.tif,Y,,,1");
        }

        return (datLines, optLines);
    }

    private static FileGenerationRequest CreateRequest()
    {
        return new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = Path.GetTempPath(),
                FileCount = 3,
                FileType = "pdf",
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                VolumeSize = 10,
            },
            Metadata = new MetadataConfig { Seed = 42 },
            Bates = new BatesNumberConfig
            {
                Prefix = "TEST",
                Start = 1,
                Digits = 8,
            },
        };
    }

    private static void SetupProductionSet(string prodDir, IReadOnlyList<string> datRows, IReadOnlyList<string> optRows)
    {
        var dataDir = Path.Combine(prodDir, "DATA");
        var volDir = Path.Combine(prodDir, "IMAGES", "VOL001");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(volDir);

        File.WriteAllLines(Path.Combine(dataDir, "loadfile.dat"), datRows, Encoding.UTF8);
        File.WriteAllLines(Path.Combine(dataDir, "loadfile.opt"), optRows, Encoding.UTF8);

        // Create dummy TIFF files matching all paths in optRows
        foreach (var line in optRows)
        {
            var parts = line.Split(',');
            if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]))
            {
                var relPath = parts[2].Trim().Replace('\\', '/');
                var fullPath = Path.Combine(prodDir, relPath);
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                if (!File.Exists(fullPath))
                {
                    File.WriteAllBytes(fullPath, [0x49, 0x49, 0x2A, 0x00]);
                }
            }
        }
    }
}
