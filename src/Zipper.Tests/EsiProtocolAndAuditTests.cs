using System.IO.Compression;
using System.Text;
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
}
