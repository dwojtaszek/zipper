using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.Protocols;
using Zipper.Validation;

namespace Zipper.Tests;

public sealed class EsiProtocolAndAuditTests : WorkingDirectoryTestBase
{
    [Theory]
    [InlineData(true, "7zz.exe")]
    [InlineData(false, "7zz")]
    public void ReaderCandidates_UseInstalledLocationsThenAbsolutePathEntries(bool windows, string standalone)
    {
        var first = Path.Combine(this.TempDir, "Program Files");
        var second = Path.Combine(this.TempDir, "Program Files (x86)");
        var tools = Path.Combine(this.TempDir, "tools with spaces");
        var path = string.Join(Path.PathSeparator, "relative", string.Empty, $"\"{tools}\"");
        var candidates = EsiProtocolValidator.ReaderCandidates(windows, [first, second], path).ToArray();

        Assert.Equal(Path.Combine(windows ? Path.Combine(first, "7-Zip") : first, windows ? "7z.exe" : "7z"), candidates[0]);
        Assert.Contains(Path.Combine(windows ? Path.Combine(second, "7-Zip") : second, windows ? "7z.exe" : "7z"), candidates);
        Assert.Equal(Path.Combine(tools, standalone), candidates[^1]);
        Assert.All(candidates, file => Assert.True(Path.IsPathFullyQualified(file)));
    }

    [Fact]
    public void AuditDirectory_WithZipAndNoInstalledReader_ReportsUnavailable()
    {
        using (var zip = ZipFile.Open(Path.Combine(this.TempDir, "delivery.zip"), ZipArchiveMode.Create))
        {
            zip.CreateEntry("DOC001.txt");
        }

        var report = EsiProtocolValidator.AuditDirectory(this.TempDir, EsiProtocolProfile.Sec2026, []);
        Assert.Equal("skipped-tool-unavailable", report.Checks["archive-7zip"]);
        Assert.Equal("passed", report.Status);
    }

    [Fact]
    public void AuditDirectory_UnlaunchableReaderDoesNotHideWorkingReader()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var unusable = Path.Combine(this.TempDir, "7z");
        File.WriteAllText(unusable, "not executable");
        var reader = Path.Combine(this.TempDir, "7zz");
        File.WriteAllText(reader, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(reader, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(this.TempDir, "delivery.zip"), "stub");

        var report = EsiProtocolValidator.AuditDirectory(this.TempDir, EsiProtocolProfile.Sec2026, [unusable, reader]);
        Assert.Equal("checked", report.Checks["archive-7zip"]);
    }

    [Fact]
    public void AuditDirectory_VerboseReaderOutputExceedingPipeBuffer_DoesNotDeadlock()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var reader = Path.Combine(this.TempDir, "7zz-verbose");
        File.WriteAllText(
            reader,
            "#!/bin/sh\n" +
            "i=0\n" +
            "line=\"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\"\n" +
            "while [ \"$i\" -lt 2500 ]; do\n" +
            "  printf '%s\\n' \"$line\"\n" +
            "  printf '%s\\n' \"$line\" >&2\n" +
            "  i=$((i + 1))\n" +
            "done\n" +
            "exit 0\n");
        File.SetUnixFileMode(reader, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(this.TempDir, "delivery.zip"), "stub");

        var report = EsiProtocolValidator.AuditDirectory(this.TempDir, EsiProtocolProfile.Sec2026, [reader]);
        Assert.Equal("checked", report.Checks["archive-7zip"]);
        Assert.Equal("passed", report.Status);
        Assert.DoesNotContain(report.Findings, f => f.Code == "ESI_7ZIP_TIMEOUT");
    }

    [Fact]
    public void EsiProtocolProfile_ResolvesBuiltInAndRejectsUnknown()
    {
        Assert.True(EsiProtocolProfile.TryResolve("sec-2026", null, out var sec, out _));
        Assert.Equal(2000, sec!.MaxFilesPerFolder);

        Assert.True(EsiProtocolProfile.TryResolve("doj-atr", null, out var doj, out _));
        Assert.Equal(5000, doj!.MaxFilesPerFolder);

        Assert.False(EsiProtocolProfile.TryResolve("unknown-proto", null, out _, out _));
        Assert.False(EsiProtocolProfile.TryResolve("sec-2026", "custom.json", out _, out _));
    }

    [Fact]
    public void EsiProtocolValidator_PassesCompliantProductionDirectory()
    {
        var dir = Path.Combine(this.TempDir, "compliant");
        Directory.CreateDirectory(Path.Combine(dir, "NATIVES", "VOL001"));
        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "PROD_000001.pdf"), "ok");
        File.WriteAllBytes(Path.Combine(dir, "load.dat"), Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("DOCID\r\n")).ToArray());

        var report = EsiProtocolValidator.AuditDirectory(dir, EsiProtocolProfile.Sec2026);
        Assert.Equal("passed", report.Status);
        Assert.Equal(0, report.ErrorCount);
        Assert.Equal("sec-2026", report.ProtocolId);
        Assert.Equal("checked", report.Checks["folder-file-cap"]);
        Assert.Equal("checked", report.Checks["filename-policy"]);
        Assert.Equal("checked", report.Checks["dat-bom"]);
    }

    [Fact]
    public void EsiProtocolValidator_FlagsFolderCapSpaceFilenameAndMissingBom()
    {
        var dir = Path.Combine(this.TempDir, "noncompliant");
        Directory.CreateDirectory(Path.Combine(dir, "NATIVES", "VOL001"));
        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "bad name.pdf"), "x");
        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "ok_2.pdf"), "x");
        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "ok_3.pdf"), "x");
        File.WriteAllBytes(Path.Combine(dir, "load.dat"), Encoding.UTF8.GetBytes("DOCID\r\n"));

        var strict = EsiProtocolProfile.Sec2026 with { MaxFilesPerFolder = 2 };
        var report = EsiProtocolValidator.AuditDirectory(dir, strict);

        Assert.Equal("failed", report.Status);
        Assert.Contains(report.Findings, f => f.Code == "ESI_FOLDER_CAP");
        Assert.Contains(report.Findings, f => f.Code == "ESI_FILENAME_POLICY");
        Assert.Contains(report.Findings, f => f.Code == "ESI_DAT_BOM");
    }

    [Fact]
    public void ProductionModule_AppliesSec2026DefaultVolumeSizeAndRejectsConflict()
    {
        var mod1 = new ProductionModule();
        Assert.False(mod1.TryApply("--esi-protocol", null));
        Assert.False(mod1.TryApply("--esi-protocol-file", null));
        Assert.True(mod1.TryApply("--production-set", null));
        Assert.True(mod1.TryApply("--esi-protocol", "sec-2026"));
        Assert.True(mod1.TryBuild(out var cfg));
        Assert.Equal(2000, cfg.VolumeSize);
        Assert.Equal("sec-2026", cfg.EsiProtocol);

        var mod2 = new ProductionModule();
        Assert.True(mod2.TryApply("--production-set", null));
        Assert.True(mod2.TryApply("--esi-protocol", "sec-2026"));
        Assert.True(mod2.TryApply("--volume-size", "3000"));
        Assert.False(mod2.TryBuild(out _));
    }

    [Fact]
    public async Task AuditProductionCliWorkflow_ReturnsZeroOnCompliantAndOneOnFailure()
    {
        var dir = Path.Combine(this.TempDir, "cli-audit");
        Directory.CreateDirectory(Path.Combine(dir, "NATIVES", "VOL001"));
        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "DOC_001.txt"), "ok");
        File.WriteAllBytes(Path.Combine(dir, "load.dat"), Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("DOCID\r\n")).ToArray());

        Assert.Equal(0, await Program.Main(["--audit-production", dir, "--esi-protocol", "sec-2026"]));

        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "bad space.txt"), "nope");
        Assert.Equal(1, await Program.Main(["--audit-production", dir, "--esi-protocol", "sec-2026"]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("sec-2026", "--esi-protocol", "sec-2026")]
    [InlineData(null, "--encoding", "UTF-16", "--dat-delimiters", "csv")]
    [InlineData(null, "--encoding", "ANSI")]
    public async Task AuditProduction_ListedNativeFileMissing_FailsAndNamesFile(string? protocol, params string[] extraArgs)
    {
        var dir = await this.GenerateProductionAsync(extraArgs);

        var (cleanExit, cleanJson) = await AuditAsync(dir, protocol);
        Assert.Equal(0, cleanExit);
        Assert.Equal("passed", cleanJson.GetProperty("status").GetString());

        File.Delete(Path.Combine(dir, "NATIVES", "VOL001", "TEST00000002.pdf"));

        var (exit, json) = await AuditAsync(dir, protocol);
        Assert.Equal(1, exit);
        Assert.Equal("failed", json.GetProperty("status").GetString());
        Assert.Equal(1, json.GetProperty("errorCount").GetInt32());
        var finding = Assert.Single(json.GetProperty("findings").EnumerateArray());
        Assert.Equal("PathExistence", finding.GetProperty("code").GetString());
        Assert.Equal("error", finding.GetProperty("severity").GetString());
        Assert.Equal(3, finding.GetProperty("line").GetInt32());
        Assert.Equal("NATIVES/VOL001/TEST00000002.pdf", finding.GetProperty("referencedPath").GetString());
        Assert.Contains("TEST00000002.pdf", finding.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--redacted-production", "--withheld-native-policy", "keep-native")]
    [InlineData("--redacted-production", "--withheld-native-policy", "omit-native-path")]
    [InlineData("--redacted-production", "--withheld-native-policy", "replace-with-placeholder")]
    [InlineData("--type", "eml", "--attachment-rate", "100", "--with-families")]
    public async Task AuditProduction_CleanSet_Passes(params string[] extraArgs)
    {
        foreach (var protocol in new[] { null, "sec-2026" })
        {
            string[] genArgs = protocol is null ? extraArgs : [.. extraArgs, "--esi-protocol", protocol];
            var dir = await this.GenerateProductionAsync(genArgs);
            var (exit, json) = await AuditAsync(dir, protocol);
            Assert.Equal(0, exit);
            Assert.Empty(json.GetProperty("findings").EnumerateArray());
            Directory.Delete(Path.Combine(this.TempDir, "production"), recursive: true);
        }
    }

    [Theory]
    [InlineData("DOCID,TEXT_PATH", "DOC1,TEXT/missing.txt", null)]
    [InlineData("DOCID,NATIVE_PATH", "DOC1,PLACEHOLDER/VOL001/DOC1.pdf", null)]
    [InlineData("DOCID,NATIVE_PATH", "DOC1,", null)]
    [InlineData("DOCID,NATIVE_PATH", "DOC1,PLACEHOLDER/../missing.pdf", "is outside the production set.")]
    [InlineData("DOCID,NATIVE_PATH", "DOC1,../outside.pdf", "is outside the production set.")]
    [InlineData("DOCID,NATIVE_PATH", @"DOC1,NATIVES\VOL001\DOC1.pdf", "does not exist.")]
    public async Task AuditProduction_HandWrittenDat_ChecksOnlyListedNativeFiles(string header, string row, string? expectedMessage)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(row);
        var dir = Path.Combine(this.TempDir, "set");
        Directory.CreateDirectory(Path.Combine(dir, "DATA"));
        await File.WriteAllTextAsync(Path.Combine(this.TempDir, "outside.pdf"), "outside");
        await File.WriteAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.dat"), [header.Replace(',', '\x14'), row.Replace(',', '\x14')]);

        var (exit, json) = await AuditAsync(dir, protocol: null);

        Assert.Equal(expectedMessage is null ? 0 : 1, exit);
        var messages = json.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("message").GetString()!);
        if (expectedMessage is null)
            Assert.Empty(messages);
        else
            Assert.EndsWith(expectedMessage, Assert.Single(messages), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"settings":1}""")]
    [InlineData("""{"settings":{},"settings":{}}""")]
    public async Task AuditProduction_UnusableManifestSettings_StillChecksDefaultDat(string manifest)
    {
        var dir = await this.GenerateProductionAsync();
        await File.WriteAllTextAsync(Path.Combine(dir, "_manifest.json"), manifest);
        Assert.Equal(0, (await AuditAsync(dir, protocol: null)).Exit);

        File.Delete(Path.Combine(dir, "NATIVES", "VOL001", "TEST00000001.pdf"));

        Assert.Equal(1, (await AuditAsync(dir, protocol: null)).Exit);
    }

    [Fact]
    public async Task AuditProduction_UnquotedDat_KeepsThornInNativePath()
    {
        var dir = await this.GenerateProductionAsync("--quote-delim", "none");
        var native = Path.Combine(dir, "NATIVES", "VOL001", "TEST00000001.pdf");
        File.Move(native, Path.Combine(dir, "NATIVES", "VOL001", "\u00fe1.pdf"));
        var dat = Path.Combine(dir, "DATA", "loadfile.dat");
        await File.WriteAllTextAsync(dat, (await File.ReadAllTextAsync(dat)).Replace("TEST00000001.pdf", "\u00fe1.pdf", StringComparison.Ordinal));

        Assert.Equal(0, (await AuditAsync(dir, protocol: null)).Exit);
    }

    [Fact]
    public async Task AuditProduction_LockedDat_ReportsFailureInsteadOfThrowing()
    {
        var dir = await this.GenerateProductionAsync();
        await using var locked = new FileStream(Path.Combine(dir, "DATA", "loadfile.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var (exit, json) = await AuditAsync(dir, protocol: null);

        Assert.Equal(1, exit);
        Assert.Equal("MissingEvidence", Assert.Single(json.GetProperty("findings").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task AuditProduction_CleanSetWithoutProtocol_KeepsReportBytes()
    {
        var dir = await this.GenerateProductionAsync();

        var (exit, stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(["--audit-production", dir]));

        Assert.Equal(0, exit);
        const string expected = """
            {
              "status": "passed",
              "errorCount": 0,
              "warningCount": 0,
              "checkedFileCounts": {},
              "checkedLoadFileRowCounts": {},
              "findings": [],
              "checks": {
                "protocol": "skipped-no-protocol"
              },
              "aggregateCounts": {}
            }

            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), stdout.ReplaceLineEndings("\n"));
    }

    private async Task<string> GenerateProductionAsync(params string[] extraArgs)
    {
        var output = Path.Combine(this.TempDir, "production");
        string[] type = extraArgs.Contains("--type") ? [] : ["--type", "pdf"];
        Assert.Equal(0, await Program.Main([
            "--production-set", .. type, "--count", "3", "--seed", "42", "--with-text",
            "--bates-prefix", "TEST", "--output-path", output, .. extraArgs]));
        return Assert.Single(Directory.GetDirectories(output));
    }

    private static async Task<(int Exit, JsonElement Report)> AuditAsync(string dir, string? protocol)
    {
        string[] protocolArgs = protocol is null ? [] : ["--esi-protocol", protocol];
        var (exit, stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main(["--audit-production", dir, .. protocolArgs]));
        using var doc = JsonDocument.Parse(stdout);
        return (exit, doc.RootElement.Clone());
    }

    [Theory]
    [InlineData("ANSI")]
    [InlineData("UTF-16")]
    public async Task Pipeline_RejectsDatEncodingIncompatibleWithSec2026Bom(string encoding)
    {
        var output = Path.Combine(this.TempDir, $"esi-{encoding}");
        var (_, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--type", "pdf",
                "--count", "2",
                "--bates-prefix", "TEST",
                "--encoding", encoding,
                "--esi-protocol", "sec-2026",
                "--output-path", output]));
        Assert.False(Directory.Exists(output));
        Assert.Contains("UTF-8 DAT BOM", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pipeline_AllowsUtf8AliasAndNoProtocolAnsi()
    {
        var utf8Out = Path.Combine(this.TempDir, "esi-utf8");
        var (utf8Exit, _, utf8Err) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--type", "pdf",
                "--count", "1",
                "--bates-prefix", "TEST",
                "--encoding", "utf-8",
                "--esi-protocol", "sec-2026",
                "--output-path", utf8Out]));
        Assert.Equal(0, utf8Exit);
        Assert.Empty(utf8Err);
        Assert.Equal(0, await Program.Main(["--audit-production", utf8Out, "--esi-protocol", "sec-2026"]));

        var custom = Path.Combine(this.TempDir, "opt-out.json");
        await File.WriteAllTextAsync(custom, """{"id":"opt-out","maxFilesPerFolder":5000,"requireDatBom":false}""");
        var customOut = Path.Combine(this.TempDir, "esi-custom");
        var (customExit, _, customErr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--type", "pdf",
                "--count", "1",
                "--bates-prefix", "TEST",
                "--encoding", "ANSI",
                "--esi-protocol-file", custom,
                "--output-path", customOut]));
        Assert.Equal(0, customExit);
        Assert.Empty(customErr);

        var ansiOut = Path.Combine(this.TempDir, "no-protocol-ansi");
        var (ansiExit, _, ansiErr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--type", "pdf",
                "--count", "1",
                "--bates-prefix", "TEST",
                "--encoding", "ANSI",
                "--output-path", ansiOut]));
        Assert.Equal(0, ansiExit);
        Assert.Empty(ansiErr);
    }

    [Fact]
    public void EsiProtocolProfile_RejectsMalformedAndNullFilenamePattern()
    {
        string malformed = Path.Combine(this.TempDir, "malformed.json");
        File.WriteAllText(malformed, """{"id":"custom","filenamePattern":"["}""");
        Assert.False(EsiProtocolProfile.TryResolve(null, malformed, out _, out var malformedError));
        Assert.Contains("filenamePattern", malformedError, StringComparison.OrdinalIgnoreCase);

        string nullPattern = Path.Combine(this.TempDir, "null-pattern.json");
        File.WriteAllText(nullPattern, """{"id":"custom","filenamePattern":null}""");
        Assert.False(EsiProtocolProfile.TryResolve(null, nullPattern, out _, out var nullError));
        Assert.Contains("filenamePattern", nullError, StringComparison.OrdinalIgnoreCase);

        string omitted = Path.Combine(this.TempDir, "omitted.json");
        File.WriteAllText(omitted, """{"id":"custom","maxFilesPerFolder":2000}""");
        Assert.True(EsiProtocolProfile.TryResolve(null, omitted, out var profile, out _));
        Assert.Equal("^[A-Za-z0-9_.\\-]+$", profile!.FilenamePattern);
    }

    [Fact]
    public async Task Pipeline_RejectsMalformedFilenamePatternBeforeWritingOutput()
    {
        string protocol = Path.Combine(this.TempDir, "bad-pattern.json");
        await File.WriteAllTextAsync(protocol, """{"id":"custom","filenamePattern":"["}""");
        string output = Path.Combine(this.TempDir, "esi-bad-pattern");
        var (exit, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--type", "pdf",
                "--count", "2",
                "--bates-prefix", "TEST",
                "--esi-protocol-file", protocol,
                "--output-path", output]));
        Assert.Equal(1, exit);
        Assert.False(Directory.Exists(output));
        Assert.Contains("filenamePattern", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuditProductionCliWorkflow_RejectsMalformedFilenamePattern()
    {
        var dir = Path.Combine(this.TempDir, "audit-bad-pattern");
        Directory.CreateDirectory(Path.Combine(dir, "NATIVES", "VOL001"));
        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "DOC_001.txt"), "ok");
        string protocol = Path.Combine(this.TempDir, "audit-bad.json");
        await File.WriteAllTextAsync(protocol, """{"id":"custom","filenamePattern":"["}""");
        var (exit, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main(["--audit-production", dir, "--esi-protocol-file", protocol]));
        Assert.Equal(1, exit);
        Assert.Contains("filenamePattern", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EsiProtocolValidator_ReportsNonmatchingFilenameAndPassesMatchingPattern()
    {
        var dir = Path.Combine(this.TempDir, "pattern-audit");
        Directory.CreateDirectory(Path.Combine(dir, "NATIVES", "VOL001"));
        File.WriteAllText(Path.Combine(dir, "NATIVES", "VOL001", "DOC_001.txt"), "ok");
        File.WriteAllBytes(Path.Combine(dir, "load.dat"), Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("DOCID\r\n")).ToArray());

        var digitsOnly = EsiProtocolProfile.Sec2026 with { FilenamePattern = "^[0-9]+$" };
        var mismatch = EsiProtocolValidator.AuditDirectory(dir, digitsOnly);
        Assert.Equal("failed", mismatch.Status);
        Assert.Contains(mismatch.Findings, f => f.Code == "ESI_FILENAME_POLICY");

        var matching = EsiProtocolProfile.Sec2026 with { FilenamePattern = "^[A-Za-z0-9_.\\-]+$" };
        var ok = EsiProtocolValidator.AuditDirectory(dir, matching);
        Assert.Equal("passed", ok.Status);
        Assert.Equal("checked", ok.Checks["filename-policy"]);
    }

    [Fact]
    public async Task Pipeline_NoEsiProtocol_KeepsDefaultVolumeSizeAndStableValidationReportV2()
    {
        var module = new ProductionModule();
        Assert.True(module.TryApply("--production-set", null));
        Assert.True(module.TryBuild(out var config));
        Assert.Equal(5000, config.VolumeSize);
        Assert.Null(config.EsiProtocol);

        string output = Path.Combine(this.TempDir, "no-esi");
        Assert.Equal(0, await Program.Main([
            "--production-set",
            "--type", "pdf",
            "--count", "2",
            "--seed", "42",
            "--production-id", "P01",
            "--bates-prefix", "TEST",
            "--output-path", output]));

        string report = Assert.Single(Directory.GetFiles(output, "_validation_report.json", SearchOption.AllDirectories));
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(report)))
        {
            Assert.Equal("passed", doc.RootElement.GetProperty("status").GetString());
            Assert.False(doc.RootElement.TryGetProperty("protocolId", out _));
        }

        // JsonSerializer WriteIndented uses Environment.NewLine; hash the LF form so Windows CRLF matches Linux.
        string normalized = (await File.ReadAllTextAsync(report)).Replace("\r\n", "\n", StringComparison.Ordinal);
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        Assert.Equal("6E143D2D3F3D932603E5184A7E74ACC63065C8182A796A7BD50CAFABD29227F6", sha);
    }

    [Fact]
    public void EsiProtocolValidator_FlagsOriginalsFolderCap()
    {
        var dir = Path.Combine(this.TempDir, "originals-cap");
        Directory.CreateDirectory(Path.Combine(dir, "ORIGINALS", "mail"));
        File.WriteAllText(Path.Combine(dir, "ORIGINALS", "mail", "a.pdf"), "a");
        File.WriteAllText(Path.Combine(dir, "ORIGINALS", "mail", "b.pdf"), "b");
        var report = EsiProtocolValidator.AuditDirectory(dir, EsiProtocolProfile.Sec2026 with { MaxFilesPerFolder = 1 });
        Assert.Equal("failed", report.Status);
        Assert.Contains(report.Findings, f => f.Code == "ESI_FOLDER_CAP");
    }

    [Theory]
    [InlineData("bates")]
    [InlineData("preserve")]
    [InlineData("originals")]
    public async Task Pipeline_SourcePathModes_HonorFolderCap(string mode)
    {
        string csv = Path.Combine(this.TempDir, $"src-{mode}.csv");
        await File.WriteAllTextAsync(csv, mode == "originals"
            ? "FilePath,FileType\nmail/a.pdf,pdf\nnotes/b.pdf,pdf\n"
            : "FilePath,FileType\nmail/a.pdf,pdf\nmail/b.pdf,pdf\n");
        string protocol = Path.Combine(this.TempDir, $"cap-{mode}.json");
        await File.WriteAllTextAsync(protocol, """{"id":"cap1","maxFilesPerFolder":1}""");
        string output = Path.Combine(this.TempDir, $"out-{mode}");
        var (exit, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--input-csv", csv,
                "--source-path-mode", mode,
                "--bates-prefix", "TEST",
                "--esi-protocol-file", protocol,
                "--output-path", output]));
        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        Assert.Equal(0, await Program.Main(["--audit-production", Directory.GetDirectories(output)[0], "--esi-protocol-file", protocol]));
    }

    [Fact]
    public async Task Pipeline_OriginalsSameFolder_RejectsOverCapBeforeWrite()
    {
        string csv = Path.Combine(this.TempDir, "same-folder.csv");
        await File.WriteAllTextAsync(csv, "FilePath,FileType\nmail/a.pdf,pdf\nmail/b.pdf,pdf\n");
        string protocol = Path.Combine(this.TempDir, "cap1.json");
        await File.WriteAllTextAsync(protocol, """{"id":"cap1","maxFilesPerFolder":1}""");
        string output = Path.Combine(this.TempDir, "over-cap");
        var (exit, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--input-csv", csv,
                "--source-path-mode", "originals",
                "--bates-prefix", "TEST",
                "--esi-protocol-file", protocol,
                "--output-path", output]));
        Assert.Equal(1, exit);
        Assert.Contains("limit 1", stderr, StringComparison.Ordinal);
        Assert.True(!Directory.Exists(output) || Directory.GetDirectories(output).Length == 0);
    }

    [Fact]
    public async Task Pipeline_OriginalsSameFolder_RecordIndexesUnderCap_Succeeds()
    {
        string csv = Path.Combine(this.TempDir, "sparse-folder.csv");
        await File.WriteAllTextAsync(csv, "FilePath,FileType\nmail/a.pdf,pdf\nmail/b.pdf,pdf\n");
        string protocol = Path.Combine(this.TempDir, "cap1-sparse.json");
        await File.WriteAllTextAsync(protocol, """{"id":"cap1","maxFilesPerFolder":1}""");
        string output = Path.Combine(this.TempDir, "under-cap");
        var (exit, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main([
                "--production-set",
                "--input-csv", csv,
                "--source-path-mode", "originals",
                "--bates-prefix", "TEST",
                "--record-indexes", "1",
                "--esi-protocol-file", protocol,
                "--output-path", output]));
        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        Assert.Equal(0, await Program.Main(["--audit-production", Directory.GetDirectories(output)[0], "--esi-protocol-file", protocol]));
    }
}
