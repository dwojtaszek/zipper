using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using Zipper.Protocols;
using Zipper.Validation;

namespace Zipper.Tests;

/// <summary>
/// Covers SEC 2026 field contract emission (REQ-285) and compliance auditing (REQ-286).
/// </summary>
[Collection("ConsoleTests")]
public sealed class Sec2026ProductionAndAuditTests : IDisposable
{
    private readonly string tempDir = Path.Combine(
        Directory.GetCurrentDirectory(),
        "results",
        "zipper-sec2026-" + Guid.NewGuid().ToString("N")[..8]);

    public Sec2026ProductionAndAuditTests()
    {
        Directory.CreateDirectory(this.tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this.tempDir))
            {
                Directory.Delete(this.tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup errors on Windows file locks.
        }
    }

    [Fact]
    public async Task SecContract_AllFieldsPresent()
    {
        var outDir = Path.Combine(this.tempDir, "all-fields");
        int exit = await Program.Main([
            "--type", "eml", "--count", "10", "--seed", "7",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]);
        Assert.Equal(0, exit);

        var prodDir = FindProductionDir(outDir);
        var (headers, _) = ReadDat(Path.Combine(prodDir, "DATA", "loadfile.dat"));
        var contract = Sec2026FieldContract.LoadEmbedded();

        foreach (var field in contract.Fields)
        {
            Assert.Contains(field.DatHeader, headers);
        }

        Assert.Contains(contract.Rules.AllCustodians.FieldName, headers);
        Assert.Equal(contract.GetRequiredDatHeaders(), headers);
    }

    [Fact]
    public async Task SecContract_DateTimeZoneSplit()
    {
        var outDir = Path.Combine(this.tempDir, "date-time-zone");
        int exit = await Program.Main([
            "--type", "eml", "--count", "5", "--seed", "11",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]);
        Assert.Equal(0, exit);

        var prodDir = FindProductionDir(outDir);
        var (headers, rows) = ReadDat(Path.Combine(prodDir, "DATA", "loadfile.dat"));
        Assert.Equal(5, rows.Count);

        int dateSentIdx = headers.IndexOf("DATE_SENT");
        int timeSentIdx = headers.IndexOf("TIME_SENT");
        int tzSentIdx = headers.IndexOf("TIME_ZONE_SENT");
        int dateCreatedIdx = headers.IndexOf("DATE_CREATED");
        int timeCreatedIdx = headers.IndexOf("TIME_CREATED");
        int tzCreatedIdx = headers.IndexOf("TIME_ZONE_CREATED");

        foreach (var row in rows)
        {
            Assert.True(DateOnly.TryParseExact(row[dateSentIdx], "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
            Assert.False(row[timeSentIdx].Contains('/'));
            Assert.False(string.IsNullOrWhiteSpace(row[tzSentIdx]));
            Assert.True(DateOnly.TryParseExact(row[dateCreatedIdx], "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
            Assert.False(row[timeCreatedIdx].Contains('/'));
            Assert.Equal("GMT", row[tzCreatedIdx]);
        }
    }

    [Fact]
    public async Task SecContract_AllCustodians()
    {
        var outDir = Path.Combine(this.tempDir, "all-custodians");
        int exit = await Program.Main([
            "--type", "eml", "--count", "20", "--seed", "42",
            "--duplicate-rate", "40",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]);
        Assert.Equal(0, exit);

        var prodDir = FindProductionDir(outDir);
        var (headers, rows) = ReadDat(Path.Combine(prodDir, "DATA", "loadfile.dat"));
        int custodianIdx = headers.IndexOf("CUSTODIAN");
        int allCustodiansIdx = headers.IndexOf("ALLCUSTODIANS");

        Assert.True(allCustodiansIdx >= 0);
        foreach (var row in rows)
        {
            Assert.False(string.IsNullOrWhiteSpace(row[allCustodiansIdx]));
            Assert.Contains(row[custodianIdx], row[allCustodiansIdx], StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SecContract_NoProtocolUnchanged()
    {
        var out1 = Path.Combine(this.tempDir, "no-proto-1");
        var out2 = Path.Combine(this.tempDir, "no-proto-2");

        Assert.Equal(0, await Program.Main(["--type", "pdf", "--count", "3", "--seed", "99", "--production-set", "--bates-prefix", "STD", "--output-path", out1]));
        Assert.Equal(0, await Program.Main(["--type", "pdf", "--count", "3", "--seed", "99", "--production-set", "--bates-prefix", "STD", "--output-path", out2]));

        var dat1 = File.ReadAllBytes(Path.Combine(FindProductionDir(out1), "DATA", "loadfile.dat"));
        var dat2 = File.ReadAllBytes(Path.Combine(FindProductionDir(out2), "DATA", "loadfile.dat"));
        Assert.Equal(dat1, dat2);

        var (headers, _) = ReadDat(Path.Combine(FindProductionDir(out1), "DATA", "loadfile.dat"));
        Assert.Equal("DOCID", headers[0]);
        Assert.DoesNotContain("FIRSTBATES", headers);
    }

    [Fact]
    public async Task SecContract_ImageRules_ColorJpegAndExcelPlaceholder()
    {
        var jpgOut = Path.Combine(this.tempDir, "color-jpg");
        Assert.Equal(0, await Program.Main([
            "--type", "jpg", "--count", "2", "--seed", "5",
            "--production-set", "--bates-prefix", "CLR",
            "--esi-protocol", "sec-2026",
            "--output-path", jpgOut,
        ]));
        var jpgProd = FindProductionDir(jpgOut);
        Assert.True(File.Exists(Path.Combine(jpgProd, "IMAGES", "VOL001", "CLR00000001.jpg")));

        var xlsxOut = Path.Combine(this.tempDir, "excel-placeholder");
        Assert.Equal(0, await Program.Main([
            "--type", "xlsx", "--count", "2", "--seed", "5",
            "--production-set", "--bates-prefix", "XLS",
            "--esi-protocol", "sec-2026",
            "--output-path", xlsxOut,
        ]));
        var xlsxProd = FindProductionDir(xlsxOut);
        Assert.True(File.Exists(Path.Combine(xlsxProd, "IMAGES", "VOL001", "XLS00000001.tif")));

        var jpgReport = EsiProtocolValidator.AuditDirectory(jpgProd, EsiProtocolProfile.Sec2026);
        Assert.Equal("passed", jpgReport.Status);

        var xlsxReport = EsiProtocolValidator.AuditDirectory(xlsxProd, EsiProtocolProfile.Sec2026);
        Assert.Equal("passed", xlsxReport.Status);
    }

    [Fact]
    public async Task SecAudit_MissingFieldFails()
    {
        var outDir = Path.Combine(this.tempDir, "audit-missing");
        Assert.Equal(0, await Program.Main([
            "--type", "eml", "--count", "3", "--seed", "7",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]));

        var prodDir = FindProductionDir(outDir);
        var datPath = Path.Combine(prodDir, "DATA", "loadfile.dat");
        var originalBytes = await File.ReadAllBytesAsync(datPath);

        var cleanReport = EsiProtocolValidator.AuditDirectory(prodDir, EsiProtocolProfile.Sec2026);
        Assert.Equal("passed", cleanReport.Status);

        var contract = Sec2026FieldContract.LoadEmbedded();
        var (headers, rows) = ReadDat(datPath);

        foreach (var field in contract.Fields)
        {
            int removeIdx = headers.IndexOf(field.DatHeader);
            Assert.True(removeIdx >= 0, $"Expected header {field.DatHeader}");

            WriteDatWithoutColumn(datPath, headers, rows, removeIdx);
            var report = EsiProtocolValidator.AuditDirectory(prodDir, EsiProtocolProfile.Sec2026);
            Assert.Equal("failed", report.Status);
            Assert.Contains(
                report.Findings,
                f => f.Code == "ESI_MISSING_FIELD" && f.Message.Contains(field.DatHeader, StringComparison.Ordinal));
        }

        foreach (List<string> invalid in new List<string>[]
        {
            [headers[1], headers[0], .. headers.Skip(2)],
            [.. headers, headers[0]],
            [.. headers, "EXTRA"],
        })
        {
            WriteDat(datPath, invalid, rows);
            var report = EsiProtocolValidator.AuditDirectory(prodDir, EsiProtocolProfile.Sec2026);
            Assert.Equal("failed", report.Status);
            Assert.Equal("failed", report.Checks["field-contract"]);
            Assert.Contains(report.Findings, f => f.Code == "ESI_INVALID_HEADER");
        }

        await File.WriteAllBytesAsync(datPath, originalBytes);
    }

    [Fact]
    public async Task SecAudit_MalformedDateFails()
    {
        var outDir = Path.Combine(this.tempDir, "audit-bad-date");
        Assert.Equal(0, await Program.Main([
            "--type", "eml", "--count", "2", "--seed", "7",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]));

        var prodDir = FindProductionDir(outDir);
        var datPath = Path.Combine(prodDir, "DATA", "loadfile.dat");
        var (headers, rows) = ReadDat(datPath);
        int dateSentIdx = headers.IndexOf("DATE_SENT");
        rows[0][dateSentIdx] = "2026-08-15 10:30:00";
        WriteDat(datPath, headers, rows);

        var report = EsiProtocolValidator.AuditDirectory(prodDir, EsiProtocolProfile.Sec2026);
        Assert.Equal("failed", report.Status);
        Assert.Contains(report.Findings, f => f.Code == "ESI_INVALID_DATE" && f.Message.Contains("DATE_SENT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SecContract_Sha256MatchesNativeFiles()
    {
        var outDir = Path.Combine(this.tempDir, "sha256-natives");
        Assert.Equal(0, await Program.Main([
            "--type", "pdf", "--count", "2", "--seed", "7",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]));

        AssertDatSha256MatchesNatives(FindProductionDir(outDir));
    }

    [Fact]
    public async Task SecContract_Sha256MatchesNativeFiles_WhenHashModeSimulated()
    {
        var outDir = Path.Combine(this.tempDir, "sha256-simulated");
        Assert.Equal(0, await Program.Main([
            "--type", "pdf", "--count", "2", "--seed", "7",
            "--hash-mode", "simulated", "--hash-algorithms", "sha256",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]));

        AssertDatSha256MatchesNatives(FindProductionDir(outDir));
    }

    [Fact]
    public async Task SecContract_Sha256MatchesFamilyAttachmentNatives()
    {
        var outDir = Path.Combine(this.tempDir, "sha256-families");
        Assert.Equal(0, await Program.Main([
            "--type", "eml", "--count", "3", "--seed", "11",
            "--attachment-rate", "100", "--with-families",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]));

        var prodDir = FindProductionDir(outDir);
        var (_, rows) = ReadDat(Path.Combine(prodDir, "DATA", "loadfile.dat"));
        Assert.True(rows.Count > 3, "Expected parent and attachment rows.");
        AssertDatSha256MatchesNatives(prodDir);
    }

    [Fact]
    public async Task SecAudit_Sha256MismatchFails()
    {
        var outDir = Path.Combine(this.tempDir, "audit-sha256");
        Assert.Equal(0, await Program.Main([
            "--type", "pdf", "--count", "2", "--seed", "7",
            "--production-set", "--bates-prefix", "SEC",
            "--esi-protocol", "sec-2026",
            "--output-path", outDir,
        ]));

        var prodDir = FindProductionDir(outDir);
        var datPath = Path.Combine(prodDir, "DATA", "loadfile.dat");
        var (headers, rows) = ReadDat(datPath);
        int shaIdx = headers.IndexOf("SHA256");
        Assert.True(shaIdx >= 0);
        rows[0][shaIdx] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rows[0][headers.IndexOf("FIRSTBATES")])));
        WriteDat(datPath, headers, rows);

        var report = EsiProtocolValidator.AuditDirectory(prodDir, EsiProtocolProfile.Sec2026);
        Assert.Equal("failed", report.Status);
        Assert.Contains(report.Findings, f => f.Code == "ESI_SHA256_MISMATCH");
    }

    [Fact]
    public async Task SecAudit_NoProtocolUnchanged()
    {
        var outDir = Path.Combine(this.tempDir, "audit-no-proto");
        Assert.Equal(0, await Program.Main([
            "--type", "pdf", "--count", "2", "--seed", "3",
            "--production-set", "--bates-prefix", "STD",
            "--output-path", outDir,
        ]));

        var prodDir = FindProductionDir(outDir);
        var report = EsiProtocolValidator.AuditDirectory(prodDir, profile: null);
        Assert.Equal("passed", report.Status);
        Assert.Equal("skipped-no-protocol", report.Checks["protocol"]);
    }

    private static void AssertDatSha256MatchesNatives(string prodDir)
    {
        var (headers, rows) = ReadDat(Path.Combine(prodDir, "DATA", "loadfile.dat"));
        int shaIdx = headers.IndexOf("SHA256");
        int linkIdx = headers.IndexOf("LINK");
        int batesIdx = headers.IndexOf("FIRSTBATES");
        Assert.True(shaIdx >= 0 && linkIdx >= 0 && batesIdx >= 0);

        foreach (var row in rows)
        {
            string nativePath = Path.Combine(prodDir, row[linkIdx].Replace('\\', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(nativePath), nativePath);
            string actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(nativePath)));
            Assert.Equal(actual, row[shaIdx]);
            string batesHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row[batesIdx])));
            Assert.NotEqual(batesHash, row[shaIdx]);
        }

        var report = EsiProtocolValidator.AuditDirectory(prodDir, EsiProtocolProfile.Sec2026);
        Assert.Equal("passed", report.Status);
    }

    private static string FindProductionDir(string outDir)
    {
        return Directory.GetDirectories(outDir)
            .First(d => File.Exists(Path.Combine(d, "DATA", "loadfile.dat")));
    }

    private static (List<string> Headers, List<List<string>> Rows) ReadDat(string datPath)
    {
        var lines = File.ReadAllLines(datPath, Encoding.UTF8);
        var headers = SplitConcordance(lines[0]);
        var rows = lines.Skip(1).Where(l => !string.IsNullOrWhiteSpace(l)).Select(SplitConcordance).ToList();
        return (headers, rows);
    }

    private static List<string> SplitConcordance(string line) =>
        line.Split('\x14').Select(c => c.Trim('\xfe')).ToList();

    private static void WriteDatWithoutColumn(string datPath, List<string> headers, List<List<string>> rows, int removeIdx)
    {
        var newHeaders = headers.Where((_, i) => i != removeIdx).ToList();
        var newRows = rows.Select(r => r.Where((_, i) => i != removeIdx).ToList()).ToList();
        WriteDat(datPath, newHeaders, newRows);
    }

    private static void WriteDat(string datPath, List<string> headers, List<List<string>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join("\x14", headers.Select(h => $"\xfe{h}\xfe")));
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join("\x14", row.Select(v => $"\xfe{v}\xfe")));
        }

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        File.WriteAllText(datPath, sb.ToString(), utf8Bom);
    }
}
