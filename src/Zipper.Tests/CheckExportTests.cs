using System.Globalization;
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
    public async Task CleanDeliveryWithEarlierNonParentNative_InfersParentFileType()
    {
        var delivery = await GenerateDeliveryAsync("parent-type");
        var earlyAttachment = Path.Combine(delivery, "NATIVES", "00000000.pdf");
        await File.WriteAllBytesAsync(earlyAttachment, "%PDF-1.4\n"u8.ToArray());
        var reportPath = Path.Combine(this.TempDir, "parent-type.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--output", reportPath]));
        Assert.Equal(0, exit);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        Assert.Equal("passed", json.RootElement.GetProperty("status").GetString());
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
    public async Task EmptyDirectoryWithSeedOnly_RequiresCount()
    {
        var emptyDir = Path.Combine(this.TempDir, "empty");
        Directory.CreateDirectory(emptyDir);
        var reportPath = Path.Combine(this.TempDir, "empty.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", emptyDir, "--seed", "42", "--output", reportPath]));
        Assert.Equal(1, exit);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        Assert.Contains(
            json.RootElement.GetProperty("findings").EnumerateArray(),
            finding => finding.GetProperty("class").GetString() == "identity-unread"
                && (finding.GetProperty("detail").GetString() ?? string.Empty).Contains("--count is required", StringComparison.Ordinal));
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

    [Fact]
    public async Task DamageMatrix_EachClassIsNamed()
    {
        var clean = await GenerateDeliveryAsync("matrix", fileCount: 8, duplicateRate: 0, withFamilies: true);
        string[] classes =
        [
            "native-content-swapped",
            "extracted-text-swapped",
            "page-image-swapped",
            "extracted-text-emptied",
            "native-truncated",
            "sent-time-shifted",
            "custodian-blanked",
            "attachment-reparented",
            "native-deleted",
            "dat-row-dropped",
        ];

        foreach (var damageClass in classes)
        {
            var damaged = Path.Combine(this.TempDir, "dmg-" + damageClass);
            CopyTree(clean, damaged);
            ApplyDamage(damaged, damageClass);
            var reportPath = Path.Combine(this.TempDir, damageClass + ".json");
            var (exit, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
                () => Program.Main(["--check-export", damaged, "--output", reportPath]));
            var report = File.Exists(reportPath)
                ? await File.ReadAllTextAsync(reportPath)
                : $"missing report stdout={stdout} stderr={stderr}";
            Assert.True(exit != 0, damageClass + " " + report);
            using var json = JsonDocument.Parse(report);
            Assert.Contains(
                json.RootElement.GetProperty("findings").EnumerateArray(),
                finding => finding.GetProperty("class").GetString() == damageClass);
        }
    }

    [Fact]
    public async Task TextMismatch_DistinguishesSwappedFromModified()
    {
        var delivery = await GenerateDeliveryAsync("text-mismatch", fileCount: 6, duplicateRate: 0);
        var texts = Directory.GetFiles(Path.Combine(delivery, "TEXT"), "*.txt", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(6, texts.Length);

        // Swap texts[0] and texts[1]
        var t0 = await File.ReadAllBytesAsync(texts[0]);
        var t1 = await File.ReadAllBytesAsync(texts[1]);
        await File.WriteAllBytesAsync(texts[0], t1);
        await File.WriteAllBytesAsync(texts[1], t0);

        // Modify texts[2] and texts[3] with novel content
        await File.AppendAllTextAsync(texts[2], "\nNOVEL_MUTATION_2\n");
        await File.AppendAllTextAsync(texts[3], "\nNOVEL_MUTATION_3\n");

        var reportPath = Path.Combine(this.TempDir, "text-mismatch.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--output", reportPath]));
        Assert.Equal(1, exit);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        var findings = json.RootElement.GetProperty("findings").EnumerateArray().ToList();
        Assert.Equal(4, findings.Count);
        Assert.Equal(2, findings.Count(f =>
            f.GetProperty("class").GetString() == "extracted-text-swapped"
            && f.GetProperty("detail").GetString() == "Extracted Text matches a different regenerated record."));
        Assert.Equal(2, findings.Count(f =>
            f.GetProperty("class").GetString() == "extracted-text-swapped"
            && f.GetProperty("detail").GetString() == "Extracted Text differs from the regenerated record."));
    }

    [Fact]
    public async Task ArtifactMismatch_DistinguishesSwappedFromModified()
    {
        var delivery = await GenerateDeliveryAsync("artifact-mismatch", fileCount: 6, duplicateRate: 0);
        var natives = Directory.GetFiles(Path.Combine(delivery, "NATIVES"), "*.eml", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(6, natives.Length);

        // Swap natives[0] and natives[1]
        var n0 = await File.ReadAllBytesAsync(natives[0]);
        var n1 = await File.ReadAllBytesAsync(natives[1]);
        await File.WriteAllBytesAsync(natives[0], n1);
        await File.WriteAllBytesAsync(natives[1], n0);

        // Modify natives[2] and natives[3] while keeping identity header intact
        await File.AppendAllTextAsync(natives[2], "\r\nNOVEL_NATIVE_2\r\n");
        await File.AppendAllTextAsync(natives[3], "\r\nNOVEL_NATIVE_3\r\n");

        var reportPath = Path.Combine(this.TempDir, "artifact-mismatch.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--output", reportPath]));
        Assert.Equal(1, exit);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        var findings = json.RootElement.GetProperty("findings").EnumerateArray().ToList();
        Assert.Equal(4, findings.Count);
        Assert.Equal(2, findings.Count(f =>
            f.GetProperty("class").GetString() == "native-content-swapped"
            && f.GetProperty("detail").GetString() == "Artifact bytes match a different regenerated record."));
        Assert.Equal(2, findings.Count(f =>
            f.GetProperty("class").GetString() == "native-content-swapped"
            && f.GetProperty("detail").GetString() == "Artifact bytes differ from the regenerated record."));
    }

    [Fact]
    public async Task LargeBatch_AllTextAndNativeMismatchWithMissingNatives_ReportsExactFindings()
    {
        const int count = 200;
        var delivery = await GenerateDeliveryAsync("large-batch", fileCount: count, duplicateRate: 0);
        var texts = Directory.GetFiles(Path.Combine(delivery, "TEXT"), "*.txt", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        var natives = Directory.GetFiles(Path.Combine(delivery, "NATIVES"), "*.eml", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(count, texts.Length);
        Assert.Equal(count, natives.Length);

        foreach (var text in texts)
        {
            await File.AppendAllTextAsync(text, "\nBATCH_MUTATED\n");
        }

        const int deletedCount = 20;
        for (int i = 0; i < deletedCount; i++)
        {
            File.Delete(natives[i]);
        }

        for (int i = deletedCount; i < count; i++)
        {
            await File.AppendAllTextAsync(natives[i], "\r\nBATCH_MUTATED\r\n");
        }

        var reportPath = Path.Combine(this.TempDir, "large-batch.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--output", reportPath]));
        Assert.Equal(1, exit);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        var findings = json.RootElement.GetProperty("findings").EnumerateArray().ToList();
        Assert.Equal(count, findings.Count(f => f.GetProperty("class").GetString() == "extracted-text-swapped"));
        Assert.Equal(count - deletedCount, findings.Count(f => f.GetProperty("class").GetString() == "native-content-swapped"));

        var deletedFindings = findings.Where(f => f.GetProperty("class").GetString() == "native-deleted").ToList();
        Assert.Equal(deletedCount * 2, deletedFindings.Count);
        Assert.All(deletedFindings, f => Assert.False(string.IsNullOrEmpty(f.GetProperty("record").GetString())));
        Assert.Equal(count, json.RootElement.GetProperty("counts").GetProperty("passed").GetInt32());
    }

    [Fact]
    public async Task RenumberedBates_WithMissingAndTruncatedNatives_ReportsExpectedFindings()
    {
        var delivery = await GenerateDeliveryAsync("renumbered-edge", fileCount: 10, duplicateRate: 0);
        string datPath = Path.Combine(delivery, "DATA", "loadfile.dat");
        var lines = await File.ReadAllLinesAsync(datPath);
        const char col = '\x14';
        for (int i = 1; i <= 3; i++)
        {
            string oldBates = $"RT{i:D8}";
            string newBates = $"RT{i + 100:D8}";
            var parts = lines[i].Split(col);
            for (int c = 0; c < parts.Length; c++)
            {
                if (parts[c].Contains(oldBates, StringComparison.Ordinal)
                    && !parts[c].Contains("NATIVES", StringComparison.Ordinal)
                    && !parts[c].Contains("TEXT", StringComparison.Ordinal)
                    && !parts[c].Contains("IMAGES", StringComparison.Ordinal))
                {
                    parts[c] = parts[c].Replace(oldBates, newBates, StringComparison.Ordinal);
                }
            }

            lines[i] = string.Join(col, parts);
        }

        await File.WriteAllLinesAsync(datPath, lines);

        var natives = Directory.GetFiles(Path.Combine(delivery, "NATIVES"), "*.eml", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        File.Delete(natives[4]);
        var truncBytes = await File.ReadAllBytesAsync(natives[5]);
        await File.WriteAllBytesAsync(natives[5], truncBytes[..Math.Max(1, truncBytes.Length / 2)]);

        var reportPath = Path.Combine(this.TempDir, "renumbered-edge.json");
        var (exit, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(
            () => Program.Main(["--check-export", delivery, "--output", reportPath]));
        Assert.Equal(1, exit);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        var findings = json.RootElement.GetProperty("findings").EnumerateArray().ToList();
        Assert.Contains(findings, f => f.GetProperty("class").GetString() == "native-deleted");
        Assert.Contains(findings, f => f.GetProperty("class").GetString() == "native-truncated");
        Assert.Equal(3, findings.Count(f =>
            f.GetProperty("class").GetString() is "dat-row-dropped" or "renumbered"));
    }

    private async Task<string> GenerateDeliveryAsync(
        string name,
        int fileCount = 2,
        int duplicateRate = 20,
        bool withFamilies = false)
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
                WithFamilies = withFamilies,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = withFamilies ? 100 : 0 },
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

    private static void CopyTree(string source, string dest)
    {
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));
        }

        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(dest, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void ApplyDamage(string root, string damageClass)
    {
        switch (damageClass)
        {
            case "native-content-swapped":
                SwapDistinct(Directory.GetFiles(Path.Combine(root, "NATIVES"), "*.eml", SearchOption.AllDirectories));
                return;
            case "extracted-text-swapped":
                SwapDistinct(Directory.GetFiles(Path.Combine(root, "TEXT"), "*.txt", SearchOption.AllDirectories));
                return;
            case "page-image-swapped":
                SwapDistinct(Directory.GetFiles(Path.Combine(root, "IMAGES"), "*.tif", SearchOption.AllDirectories));
                return;
            case "extracted-text-emptied":
                File.WriteAllBytes(Directory.GetFiles(Path.Combine(root, "TEXT"), "*.txt", SearchOption.AllDirectories)[0], []);
                return;
            case "native-truncated":
                var native = Directory.GetFiles(Path.Combine(root, "NATIVES"), "*", SearchOption.AllDirectories)[0];
                var blob = File.ReadAllBytes(native);
                File.WriteAllBytes(native, blob[..Math.Max(1, blob.Length / 2)]);
                return;
            case "native-deleted":
                File.Delete(Directory.GetFiles(Path.Combine(root, "NATIVES"), "*", SearchOption.AllDirectories)[0]);
                return;
        }

        const char col = '\x14';
        const char quote = '\xfe';
        string datPath = Path.Combine(root, "DATA", "loadfile.dat");
        var lines = File.ReadAllLines(datPath);
        var header = lines[0].Split(col).Select(cell => cell.Trim(quote)).ToArray();
        var rows = lines.Skip(1).Where(line => line.Length > 0).Select(line => line.Split(col).ToList()).ToList();

        int IndexOf(params string[] names)
        {
            for (int i = 0; i < header.Length; i++)
            {
                foreach (var name in names)
                {
                    if (string.Equals(header[i], name, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }

            throw new InvalidOperationException("missing " + string.Join(",", names));
        }

        string Strip(string cell) => cell.Trim(quote);

        if (damageClass == "sent-time-shifted")
        {
            int idx = IndexOf("EmailSentDate", "Date Sent");
            foreach (var row in rows)
            {
                string raw = Strip(row[idx]);
                if (raw.Length == 0)
                {
                    continue;
                }

                var parsed = DateTime.ParseExact(raw, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                string shifted = parsed.AddHours(5).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                row[idx] = row[idx].StartsWith(quote) ? quote + shifted + quote : shifted;
                break;
            }
        }
        else if (damageClass == "custodian-blanked")
        {
            int idx = IndexOf("CUSTODIAN", "Custodian");
            int blanked = 0;
            foreach (var row in rows)
            {
                if (Strip(row[idx]).Length > 0)
                {
                    row[idx] = quote.ToString() + quote;
                    blanked++;
                }

                if (blanked >= 10)
                {
                    break;
                }
            }
        }
        else if (damageClass == "attachment-reparented")
        {
            int parentIdx = IndexOf("PARENTDOCID");
            int begIdx = IndexOf("BEGATTACH");
            int batesIdx = IndexOf("BATES_NUMBER", "DOCID");
            var parents = rows.Where(row => Strip(row[parentIdx]).Length == 0).Select(row => Strip(row[batesIdx])).ToList();
            Assert.True(parents.Count >= 2, "need two family parents");
            foreach (var row in rows)
            {
                if (Strip(row[parentIdx]) == parents[0])
                {
                    row[parentIdx] = parents[1];
                    row[begIdx] = parents[1];
                    break;
                }
            }
        }
        else if (damageClass == "dat-row-dropped")
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var rendered = new List<string> { lines[0] };
        rendered.AddRange(rows.Select(row => string.Join(col, row)));
        File.WriteAllText(datPath, string.Join("\n", rendered) + "\n");
    }

    private static void SwapDistinct(string[] paths)
    {
        for (int i = 0; i < paths.Length; i++)
        {
            var left = File.ReadAllBytes(paths[i]);
            for (int j = i + 1; j < paths.Length; j++)
            {
                var right = File.ReadAllBytes(paths[j]);
                if (!left.AsSpan().SequenceEqual(right))
                {
                    File.WriteAllBytes(paths[i], right);
                    File.WriteAllBytes(paths[j], left);
                    return;
                }
            }
        }

        throw new InvalidOperationException("need two files with different bytes");
    }
}
