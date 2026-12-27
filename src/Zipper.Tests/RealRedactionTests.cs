using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.Redaction;

namespace Zipper.Tests;

/// <summary>
/// Covers real redaction of chosen text with no surviving secrets (REQ-292)
/// and planted redaction leaks with external expected-answer sidecar (REQ-293).
/// </summary>
[Collection("ConsoleTests")]
public sealed class RealRedactionTests : IDisposable
{
    private readonly string tempDir = Path.Combine(
        Directory.GetCurrentDirectory(),
        "results",
        "zipper-redaction-" + Guid.NewGuid().ToString("N")[..8]);

    public RealRedactionTests()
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
    public async Task RealRedaction_RemovesSecrets_NoSurvivingSecretsInDelivery()
    {
        var outDir = Path.Combine(this.tempDir, "clean");
        int exit = await Program.Main([
            "--type", "pdf", "--count", "5", "--seed", "42",
            "--production-set", "--bates-prefix", "RED",
            "--with-text",
            "--redacted-production", "--real-redaction",
            "--withheld-native-policy", "omit-native-path",
            "--output-path", outDir,
        ]);
        Assert.Equal(0, exit);

        var prodDir = FindProductionDir(outDir);

        // No unredacted natives or unredacted text files stay in the delivery.
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(prodDir, "NATIVES"), "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(prodDir, "TEXT"), "*", SearchOption.AllDirectories));

        // Redacted text and images exist and contain zero occurrences of any secret.
        var redactedTextFiles = Directory.EnumerateFiles(Path.Combine(prodDir, "REDACTED", "TEXT"), "*.txt", SearchOption.AllDirectories).ToList();
        Assert.Equal(5, redactedTextFiles.Count);

        foreach (string file in Directory.EnumerateFiles(prodDir, "*", SearchOption.AllDirectories))
        {
            string raw = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file));
            Assert.DoesNotContain("SECRET-REDACT-42-", raw, StringComparison.Ordinal);
        }

        // DAT TEXT_PATH points at REDACTED/TEXT, never unredacted TEXT/.
        string datText = await File.ReadAllTextAsync(Path.Combine(prodDir, "DATA", "loadfile.dat"), Encoding.UTF8);
        Assert.Contains(@"REDACTED\TEXT\", datText, StringComparison.Ordinal);
        Assert.DoesNotContain("\xfeTEXT\\", datText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealRedaction_SameSeed_DeterministicBytes()
    {
        var out1 = Path.Combine(this.tempDir, "det-1");
        var out2 = Path.Combine(this.tempDir, "det-2");

        string[] args1 = ["--type", "pdf", "--count", "3", "--seed", "19", "--production-set", "--bates-prefix", "DET", "--with-text", "--redacted-production", "--real-redaction", "--withheld-native-policy", "omit-native-path", "--output-path", out1];
        string[] args2 = ["--type", "pdf", "--count", "3", "--seed", "19", "--production-set", "--bates-prefix", "DET", "--with-text", "--redacted-production", "--real-redaction", "--withheld-native-policy", "omit-native-path", "--output-path", out2];

        Assert.Equal(0, await Program.Main(args1));
        Assert.Equal(0, await Program.Main(args2));

        var p1 = FindProductionDir(out1);
        var p2 = FindProductionDir(out2);
        Assert.Equal(
            await File.ReadAllBytesAsync(Path.Combine(p1, "REDACTED", "TEXT", "VOL001", "DET00000001.txt")),
            await File.ReadAllBytesAsync(Path.Combine(p2, "REDACTED", "TEXT", "VOL001", "DET00000001.txt")));
    }

    [Fact]
    public async Task PlantedRedactionLeaks_AllThreeKindsDetected_AndCleanDocsClean()
    {
        var outDir = Path.Combine(this.tempDir, "leaks");
        int exit = await Program.Main([
            "--type", "pdf", "--count", "5", "--seed", "77",
            "--production-set", "--bates-prefix", "LEAK",
            "--with-text",
            "--redacted-production", "--real-redaction", "--plant-redaction-leaks",
            "--withheld-native-policy", "omit-native-path",
            "--output-path", outDir,
        ]);
        Assert.Equal(0, exit);

        var prodDir = FindProductionDir(outDir);

        // Answer key sidecar lives outside the delivery directory.
        Assert.Empty(Directory.EnumerateFiles(prodDir, "*answer_key*", SearchOption.AllDirectories));
        string sidecarPath = Directory.EnumerateFiles(outDir, "*_redaction_answer_key.json").Single();
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecarPath));

        var leaks = doc.RootElement.GetProperty("leaks").EnumerateArray().ToList();
        var clean = doc.RootElement.GetProperty("cleanDocuments").EnumerateArray().ToList();
        Assert.Equal(3, leaks.Count);
        Assert.Equal(2, clean.Count);

        var kinds = leaks.Select(l => l.GetProperty("kind").GetString()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("text-under-box-pdf", kinds);
        Assert.Contains("unredacted-text-left", kinds);
        Assert.Contains("metadata-leak", kinds);

        // Every planted leak's secret is found in its declared artifact.
        foreach (var leak in leaks)
        {
            string kind = leak.GetProperty("kind").GetString()!;
            string secret = leak.GetProperty("secret").GetString()!;
            string relPath = leak.GetProperty("artifactPath").GetString()!;
            string fullPath = Path.Combine(prodDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing leak artifact: {relPath}");

            string raw = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(fullPath));
            Assert.Contains(secret, raw, StringComparison.Ordinal);

            if (kind == "text-under-box-pdf")
            {
                Assert.StartsWith("%PDF-1.4", raw, StringComparison.Ordinal);
                Assert.Contains("0 0 0 rg", raw, StringComparison.Ordinal);
                Assert.Contains("re f", raw, StringComparison.Ordinal);
            }
        }

        // Every clean document has ZERO surviving secret occurrences anywhere in the delivery.
        var allDeliveryContent = new List<string>();
        foreach (string file in Directory.EnumerateFiles(prodDir, "*", SearchOption.AllDirectories))
        {
            allDeliveryContent.Add(Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file)));
        }

        foreach (var cleanDoc in clean)
        {
            string secret = cleanDoc.GetProperty("secret").GetString()!;
            foreach (string raw in allDeliveryContent)
            {
                Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task RedactionSidecar_CancelledPublication_PreservesPriorKeyAndAllowsRetry()
    {
        string path = Path.Combine(this.tempDir, "redaction.json");
        await File.WriteAllTextAsync(path, "previous");
        var key = new RedactionAnswerKey(1, 42, [], []);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RealRedactionService.WriteAnswerKeySidecarAsync(path, key, cancellation.Token));
        Assert.Equal("previous", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(this.tempDir));
        await RealRedactionService.WriteAnswerKeySidecarAsync(path, key, CancellationToken.None);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Single(Directory.GetFiles(this.tempDir));
    }

    [Fact]
    public async Task RedactionSidecar_FailedRename_RemovesStagingFileAndAllowsRetry()
    {
        string path = Path.Combine(this.tempDir, "blocked.json");
        Directory.CreateDirectory(path);
        var key = new RedactionAnswerKey(1, 7, [], []);
        var expected = OperatingSystem.IsWindows() ? typeof(UnauthorizedAccessException) : typeof(IOException);
        await Assert.ThrowsAsync(expected, () =>
            RealRedactionService.WriteAnswerKeySidecarAsync(path, key, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(this.tempDir));
        Directory.Delete(path);
        await RealRedactionService.WriteAnswerKeySidecarAsync(path, key, CancellationToken.None);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task RealRedaction_FlagValidation_RequiresParentFlags()
    {
        Assert.Equal(1, await Program.Main(["--type", "pdf", "--count", "1", "--production-set", "--real-redaction", "--output-path", this.tempDir]));
        Assert.Equal(1, await Program.Main(["--type", "pdf", "--count", "1", "--production-set", "--redacted-production", "--plant-redaction-leaks", "--output-path", this.tempDir]));
    }

    private static string FindProductionDir(string outDir) =>
        Directory.GetDirectories(outDir).First(d => File.Exists(Path.Combine(d, "DATA", "loadfile.dat")));
}
