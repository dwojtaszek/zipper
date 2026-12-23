using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.Config;
using Zipper.RoundTrip;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class CheckExportTests : TempDirectoryTestBase
{
    [Fact]
    public async Task CleanDelivery_StatusPassed()
    {
        var delivery = await GenerateDeliveryAsync("clean");
        var reportPath = Path.Combine(this.TempDir, "clean.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--output", reportPath]));
        Assert.Equal(0, exit);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        Assert.Equal("passed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("counts").GetProperty("unverified").GetInt32());
        Assert.Equal(0, json.RootElement.GetProperty("counts").GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task UnreadIdentity_UnverifiedAndNonzeroExit()
    {
        var delivery = await GenerateDeliveryAsync("unread");
        var images = Directory.GetFiles(Path.Combine(delivery, "IMAGES"), "*.tif", SearchOption.AllDirectories);
        await File.WriteAllBytesAsync(images[0], [0x49, 0x49, 0x2A, 0x00]);

        var reportPath = Path.Combine(this.TempDir, "unread.json");
        var (exit, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--seed", "42", "--output", reportPath]));
        var report = File.Exists(reportPath) ? await File.ReadAllTextAsync(reportPath) : $"missing report stdout={stdout} stderr={stderr}";
        Assert.True(exit != 0, report);
        using var json = JsonDocument.Parse(report);
        Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
        Assert.Contains(
            json.RootElement.GetProperty("findings").EnumerateArray(),
            finding => finding.GetProperty("severity").GetString() == "unverified"
                && finding.GetProperty("class").GetString() == "identity-unread");
    }

    [Fact]
    public async Task SwappedNatives_ReportsNativeContentSwapped()
    {
        var delivery = await GenerateDeliveryAsync("swap", fileCount: 2, duplicateRate: 0);
        var natives = Directory.GetFiles(Path.Combine(delivery, "NATIVES"), "*.eml", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, natives.Length);
        var first = await File.ReadAllBytesAsync(natives[0]);
        var second = await File.ReadAllBytesAsync(natives[1]);
        await File.WriteAllBytesAsync(natives[0], second);
        await File.WriteAllBytesAsync(natives[1], first);

        var reportPath = Path.Combine(this.TempDir, "swap.json");
        var (exit, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--output", reportPath]));
        var report = File.Exists(reportPath) ? await File.ReadAllTextAsync(reportPath) : $"missing report stdout={stdout} stderr={stderr}";
        Assert.True(exit != 0, report);
        using var json = JsonDocument.Parse(report);
        Assert.Contains(
            json.RootElement.GetProperty("findings").EnumerateArray(),
            finding => finding.GetProperty("class").GetString() == "native-content-swapped");
    }

    [Fact]
    public async Task ExactCopyPairWithoutDat_ReportsCopyIndistinguishable()
    {
        var delivery = Path.Combine(this.TempDir, "loose");
        var natives = Path.Combine(delivery, "NATIVES");
        Directory.CreateDirectory(natives);
        var payload = RoundTripIdentity.Format(42, 2, 20, 0, RoundTripIdentity.KindContent, 1, RoundTripIdentity.ArtifactNative, 0);
        var eml = RoundTripIdentity.StampEmail(Encoding.ASCII.GetBytes("From: a@b.com\r\n\r\nbody"), payload);
        await File.WriteAllBytesAsync(Path.Combine(natives, "a.eml"), eml);
        await File.WriteAllBytesAsync(Path.Combine(natives, "b.eml"), eml);
        var reportPath = Path.Combine(this.TempDir, "copies.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--seed", "42", "--count", "2", "--duplicate-rate", "20", "--output", reportPath]));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        Assert.Contains(
            json.RootElement.GetProperty("findings").EnumerateArray(),
            finding => finding.GetProperty("class").GetString() == "copy-indistinguishable"
                && finding.GetProperty("severity").GetString() == "info");
        _ = exit;
    }

    [Fact]
    public async Task ExplainRequest_ConflictsWithCheckExport()
    {
        var (exit, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", this.TempDir, "--explain-request"]));
        Assert.Equal(1, exit);
        Assert.Contains("--check-export", stderr, StringComparison.Ordinal);
        Assert.Contains("Unexpected", stderr, StringComparison.Ordinal);
    }

    private async Task<string> GenerateDeliveryAsync(string name, int fileCount = 2, int duplicateRate = 20)
    {
        var workDir = Path.Combine(this.TempDir, name);
        Directory.CreateDirectory(workDir);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = fileCount,
                FileType = "eml",
                OutputPath = workDir,
                WithText = true,
            },
            Bates = new BatesNumberConfig { Prefix = "RT", Start = 1, Digits = 8 },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = true,
                DuplicateRate = duplicateRate,
                RoundTripIdentity = true,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = 0 },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "RT1",
                VolumeSize = 10,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);
        return result.ProductionPath;
    }
}
