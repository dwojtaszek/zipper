using System.Text;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.Protocols;
using Zipper.Validation;

namespace Zipper.Tests;

public sealed class EsiProtocolAndAuditTests : TempDirectoryTestBase
{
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
}
