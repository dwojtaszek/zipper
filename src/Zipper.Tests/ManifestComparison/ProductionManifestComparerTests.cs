using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.ManifestComparison;

namespace Zipper.Tests;

// Serialized with WorkingDirectoryTestBase tests because this class changes process CWD.
[Collection("ConsoleTests")]
public class ProductionManifestComparerTests
{
    [Fact]
    public async Task CompareAndReportAsync_WithNullMode_ShouldThrowArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ProductionManifestComparer.CompareAndReportAsync("path1,path2", null!, "output.json"));
    }

    [Fact]
    public async Task CompareAndReportAsync_WithNullOutputPath_ShouldThrowArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ProductionManifestComparer.CompareAndReportAsync("path1,path2", "replacement", null!));
    }

    [Fact]
    public async Task CompareAndReportAsync_WithEmptyManifestPaths_ShouldThrowArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ProductionManifestComparer.CompareAndReportAsync(string.Empty, "replacement", "output.json"));
    }

    [Fact]
    public async Task CompareAndReportAsync_WithSingleManifestPath_ShouldThrowArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ProductionManifestComparer.CompareAndReportAsync("path1", "replacement", "output.json"));
    }

    [Fact]
    public async Task CompareAndReportAsync_WithNonExistentManifestPath_ShouldThrowFileNotFoundException()
    {
        var path1 = Path.Combine(Path.GetTempPath(), $"nonexistent_manifest_{Guid.NewGuid()}.json");
        var path2 = Path.Combine(Path.GetTempPath(), $"nonexistent_manifest_{Guid.NewGuid()}.json");

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            ProductionManifestComparer.CompareAndReportAsync($"{path1},{path2}", "replacement", "output.json"));
    }

    [Fact]
    public async Task CompareAndReportAsync_WithMalformedManifestJson_ShouldThrowJsonException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_malformed_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifest1 = Path.Combine(tempDir, "manifest1.json");
            var manifest2 = Path.Combine(tempDir, "manifest2.json");

            await File.WriteAllTextAsync(manifest1, "{ malformed json }");
            await File.WriteAllTextAsync(manifest2, "{ malformed json }");

            await Assert.ThrowsAsync<JsonException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{manifest1},{manifest2}", "replacement", Path.Combine(tempDir, "output.json")));
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithNullManifestJson_ShouldThrowInvalidDataException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_null_json_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifest1 = Path.Combine(tempDir, "manifest1.json");
            var manifest2 = Path.Combine(tempDir, "manifest2.json");

            await File.WriteAllTextAsync(manifest1, "null");
            await File.WriteAllTextAsync(manifest2, "null");

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{manifest1},{manifest2}", "replacement", Path.Combine(tempDir, "output.json")));
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithMissingDatFile_ShouldThrowFileNotFoundException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_missing_dat_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifest1Path = Path.Combine(tempDir, "manifest1.json");
            var manifest2Path = Path.Combine(tempDir, "manifest2.json");

            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new { Dat = "DATA/nonexistent.dat" }
            };

            var json = JsonSerializer.Serialize(manifestData);
            await File.WriteAllTextAsync(manifest1Path, json);
            await File.WriteAllTextAsync(manifest2Path, json);

            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{manifest1Path},{manifest2Path}", "replacement", Path.Combine(tempDir, "output.json")));
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithPathTraversalInDatPath_ShouldThrowInvalidOperationException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_traversal_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifest1Path = Path.Combine(tempDir, "manifest1.json");
            var manifest2Path = Path.Combine(tempDir, "manifest2.json");

            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new { Dat = "../DATA/secret.dat" }
            };

            var json = JsonSerializer.Serialize(manifestData);
            await File.WriteAllTextAsync(manifest1Path, json);
            await File.WriteAllTextAsync(manifest2Path, json);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{manifest1Path},{manifest2Path}", "replacement", Path.Combine(tempDir, "output.json")));
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithEmptyDatPath_ShouldTreatAsDefaultAndThrowFileNotFound()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_empty_dat_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifest1Path = Path.Combine(tempDir, "manifest1.json");
            var manifest2Path = Path.Combine(tempDir, "manifest2.json");
            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new { Dat = string.Empty }
            };

            var json = JsonSerializer.Serialize(manifestData);
            await File.WriteAllTextAsync(manifest1Path, json);
            await File.WriteAllTextAsync(manifest2Path, json);

            var ex = await Assert.ThrowsAsync<FileNotFoundException>(() =>
                ProductionManifestComparer.CompareAndReportAsync(
                    $"{manifest1Path},{manifest2Path}", "replacement", Path.Combine(tempDir, "output.json")));

            Assert.EndsWith(Path.Combine("DATA", "loadfile.dat"), ex.FileName!, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithBareManifestFilenameInCurrentDirectory_ShouldNotThrow()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_bare_manifest_{Guid.NewGuid()}");
        var originalCurrentDirectory = Directory.GetCurrentDirectory();
        Directory.CreateDirectory(tempDir);
        try
        {
            CreateTestProductionSet(tempDir, string.Empty, "VOL001", new[] { "ABC00000001" });
            // Process-global CWD is safe here: the assembly disables test parallelization
            // (LoadFileOnlyGeneratorTests.cs, issue #433).
            Directory.SetCurrentDirectory(tempDir);
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync(
                "_manifest.json,_manifest.json",
                "replacement",
                outputPath);

            Assert.True(success);
            Assert.True(File.Exists(outputPath));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCurrentDirectory);
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public void QualifyManifestPath_WithRelativeInput_AnchorsToBaseDirectory()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), $"qualify_base_{Guid.NewGuid()}");

        // The process working directory differs from the captured base, so a
        // base-anchored result proves the input was not resolved against the cwd.
        Assert.Equal(
            Path.Combine(baseDirectory, "prior_manifest.json"),
            ProductionManifestComparer.QualifyManifestPath("prior_manifest.json", baseDirectory));
    }

    [SkippableFact]
    public void QualifyManifestPath_WithWindowsDriveRelativeInput_UsesBaseDirectoryOnSameDrive()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Drive-relative paths keep a separate current directory per drive.");
        var currentRoot = Path.GetPathRoot(Directory.GetCurrentDirectory())!;
        Skip.If(currentRoot.Length < 2 || currentRoot[1] != ':',
            "The working directory must be on a drive-letter path.");

        var input = currentRoot[..2] + "prior.json";
        var baseDirectory = Path.Combine(currentRoot, $"qualify_manifest_{Guid.NewGuid()}");

        Assert.Equal(
            Path.Combine(baseDirectory, "prior.json"),
            ProductionManifestComparer.QualifyManifestPath(input, baseDirectory));
    }

    [SkippableFact]
    public void QualifyManifestPath_WithWindowsDriveRelativeInput_PreservesDirectoryOnOtherDrive()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Drive-relative paths keep a separate current directory per drive.");
        var currentRoot = Path.GetPathRoot(Directory.GetCurrentDirectory())!;
        Skip.If(currentRoot.Length < 2 || currentRoot[1] != ':',
            "The working directory must be on a drive-letter path.");
        // Any drive other than the current one can supply the remembered directory,
        // so check each until one does instead of skipping after the first.
        string? input = null;
        string? remembered = null;
        foreach (var drive in Directory.GetLogicalDrives())
        {
            if (string.Equals(drive, currentRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidateInput = drive[..2] + "prior.json";
            var candidateRemembered = Path.GetFullPath(candidateInput);
            if (string.Equals(
                    candidateRemembered,
                    Path.Combine(drive, "prior.json"),
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            input = candidateInput;
            remembered = candidateRemembered;
            break;
        }

        Skip.If(input is null, "No other drive has a remembered non-root directory.");
        var baseDirectory = Path.Combine(currentRoot, $"qualify_manifest_{Guid.NewGuid()}");

        Assert.Equal(
            remembered,
            ProductionManifestComparer.QualifyManifestPath(input!, baseDirectory));
    }

    [Fact]
    public async Task CompareAndReportAsync_WithParentSegmentDatPathTowardsSiblingPrefixDirectory_ShouldRejectAsEscapingManifestDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_sibling_prefix_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "prod1");
            CreateTestProductionSet(tempDir, "prod1", "VOL001", new[] { "ABC00000001" });
            CreateTestProductionSet(tempDir, "prod1_other", "VOL001", new[] { "ABC00000002" });

            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new { Dat = "../prod1_other/DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
            };
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifestData));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync(
                    $"{manifestPath},{manifestPath}",
                    "replacement",
                    Path.Combine(tempDir, "report.json")));

            Assert.Contains("escapes the manifest directory", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithRootedDatPathInsideManifestDirectory_ShouldRejectRootedPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_rooted_dat_inside_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifestPath = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var prodDir = Path.GetDirectoryName(manifestPath)!;
            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new
                {
                    Dat = Path.Combine(prodDir, "DATA", "loadfile.dat"),
                    Opt = "DATA/loadfile.opt"
                },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
            };
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifestData));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync(
                    $"{manifestPath},{manifestPath}",
                    "replacement",
                    Path.Combine(tempDir, "report.json")));

            Assert.Contains("escapes the manifest directory", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithDriveRootedDatPath_ShouldRejectRootedPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_drive_rooted_dat_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifestPath = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new { Dat = "C:/", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
            };
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifestData));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync(
                    $"{manifestPath},{manifestPath}",
                    "replacement",
                    Path.Combine(tempDir, "report.json")));

            Assert.Contains("escapes the manifest directory", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [SkippableFact]
    public async Task CompareAndReportAsync_WithCircularDatDirectoryLink_ReportsResolutionFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_dat_link_cycle_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifestPath = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var prodDir = Path.GetDirectoryName(manifestPath)!;
            var loopPath = Path.Combine(prodDir, "LOOP");

            try
            {
                Directory.CreateSymbolicLink(loopPath, loopPath);
            }
            catch (Exception linkEx) when (TestPaths.IsSymlinkCreationUnsupported(linkEx))
            {
                Skip.If(true, $"Symlink creation is not supported: {linkEx.Message}");
                return;
            }

            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new { Dat = "LOOP/loadfile.dat", Opt = "DATA/loadfile.opt" }
            };
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifestData));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync(
                    $"{manifestPath},{manifestPath}",
                    "replacement",
                    Path.Combine(tempDir, "report.json")));

            Assert.Contains("cannot be resolved", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [SkippableFact]
    public async Task CompareAndReportAsync_WithDatPathThroughSymlinkOutsideManifestDirectory_ShouldReject()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_dat_symlink_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifestPath = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var prodDir = Path.GetDirectoryName(manifestPath)!;
            var siblingDir = Path.Combine(tempDir, "PROD001_other");
            CreateTestProductionSet(tempDir, "PROD001_other", "VOL001", new[] { "ABC00000002" });

            var linkPath = Path.Combine(prodDir, "SIBLING");
            try
            {
                Directory.CreateSymbolicLink(linkPath, siblingDir);
            }
            catch (Exception linkEx) when (TestPaths.IsSymlinkCreationUnsupported(linkEx))
            {
                Skip.If(true, $"Symlink creation is not supported: {linkEx.Message}");
                return;
            }

            var manifestData = new
            {
                ProductionId = "PROD001",
                LoadFiles = new { Dat = "SIBLING/DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
            };
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifestData));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync(
                    $"{manifestPath},{manifestPath}",
                    "replacement",
                    Path.Combine(tempDir, "report.json")));

            Assert.Contains("escapes the manifest directory", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithMissingBatesColumnInDat_ShouldThrowInvalidDataException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_missing_bates_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var manifest1Path = CreateTestProductionSetWithCustomDatHeader(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" }, "þNO_BATES_COLþ\u0014þBEGBATCHþ");
            var manifest2Path = CreateTestProductionSetWithCustomDatHeader(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" }, "þNO_BATES_COLþ\u0014þBEGBATCHþ");

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{manifest1Path},{manifest2Path}", "replacement", Path.Combine(tempDir, "output.json")));
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithDirectoryPathInput_ShouldResolveManifestJson()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_dir_input_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prod1Dir = Path.Combine(tempDir, "PROD001");
            var prod2Dir = Path.Combine(tempDir, "PROD002");
            CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{prod1Dir},{prod2Dir}", "replacement", outputPath);

            Assert.True(success);
            Assert.True(File.Exists(outputPath));
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithEmptyManifests_ShouldGenerateValidReport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_empty_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", Array.Empty<string>());
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", Array.Empty<string>());
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath);

            Assert.True(success);
            Assert.True(File.Exists(outputPath));

            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("summary").GetProperty("totalPriorRecords").GetInt32());
            Assert.Equal(0, root.GetProperty("summary").GetProperty("totalNewRecords").GetInt32());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithOverlappingBatesRanges_ShouldDetectOverlaps()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_overlaps_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001", "ABC00000002" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002", "ABC00000003" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "supplemental", outputPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var overlaps = doc.RootElement.GetProperty("batesAnalysis").GetProperty("overlaps");
            Assert.True(overlaps.GetArrayLength() > 0);
            Assert.Equal("ABC00000002", overlaps[0].GetProperty("start").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithBatesGaps_ShouldDetectGaps()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_gaps_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001", "ABC00000002" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000005", "ABC00000006" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "supplemental", outputPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var gaps = doc.RootElement.GetProperty("batesAnalysis").GetProperty("gaps");
            Assert.True(gaps.GetArrayLength() > 0);
            Assert.Equal("ABC00000003", gaps[0].GetProperty("start").GetString());
            Assert.Equal("ABC00000004", gaps[0].GetProperty("end").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithMarkdownOutput_ShouldWriteMarkdownReport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_md_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath);

            Assert.True(success);
            Assert.True(File.Exists(outputPath));

            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
            Assert.True(File.Exists(summaryPath));

            var reportMd = await File.ReadAllTextAsync(summaryPath);
            Assert.Contains("# Production Set Comparison Report", reportMd, StringComparison.Ordinal);
            Assert.Contains("Total Prior Records", reportMd, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithMarkdownSummary_ShouldContainAllRequiredSectionsAndMetrics()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_md_sections_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001", "ABC00000002" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002", "ABC00000005" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath);

            Assert.True(success);
            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
            Assert.True(File.Exists(summaryPath));

            var reportMd = await File.ReadAllTextAsync(summaryPath);
            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var summaryJson = doc.RootElement.GetProperty("summary");

            // Verify Headers & Mode
            Assert.Contains("# Production Set Comparison Report", reportMd, StringComparison.Ordinal);
            Assert.Contains("**Mode:** REPLACEMENT", reportMd, StringComparison.Ordinal);
            Assert.Contains("## Summary", reportMd, StringComparison.Ordinal);
            Assert.Contains("## Bates Number Analysis", reportMd, StringComparison.Ordinal);
            Assert.Contains("## Volume Analysis", reportMd, StringComparison.Ordinal);

            // Verify Metrics match JSON report totals
            Assert.Contains($"| Total Prior Records | {summaryJson.GetProperty("totalPriorRecords").GetInt32()} |", reportMd, StringComparison.Ordinal);
            Assert.Contains($"| Total New Records | {summaryJson.GetProperty("totalNewRecords").GetInt32()} |", reportMd, StringComparison.Ordinal);
            Assert.Contains($"| Added Records | {summaryJson.GetProperty("addedCount").GetInt32()} |", reportMd, StringComparison.Ordinal);
            Assert.Contains($"| Removed Records | {summaryJson.GetProperty("removedCount").GetInt32()} |", reportMd, StringComparison.Ordinal);
            Assert.Contains($"| Unchanged Records | {summaryJson.GetProperty("unchangedCount").GetInt32()} |", reportMd, StringComparison.Ordinal);
            Assert.Contains($"| Changed Records (Metadata/Hash) | {summaryJson.GetProperty("changedCount").GetInt32()} |", reportMd, StringComparison.Ordinal);
            Assert.Contains($"| Replaced Records (Different Bates) | {summaryJson.GetProperty("replacedCount").GetInt32()} |", reportMd, StringComparison.Ordinal);
            Assert.Contains($"| Duplicates/Overlaps | {summaryJson.GetProperty("duplicateCount").GetInt32()} |", reportMd, StringComparison.Ordinal);

            // Verify Bates & Volume tables
            Assert.Contains("ABC00000001 - ABC00000002", reportMd, StringComparison.Ordinal);
            Assert.Contains("| PROD001 | VOL001 |", reportMd, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithGapsOverlapsAndMultipleSets_ShouldRenderSpecialMarkdownSections()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_md_special_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001", "ABC00000002" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002", "ABC00000005" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "supplemental", outputPath);

            Assert.True(success);
            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
            var reportMd = await File.ReadAllTextAsync(summaryPath);

            Assert.Contains("### Prior Bates Ranges by Production Set", reportMd, StringComparison.Ordinal);
            Assert.Contains("* **PROD001:** ABC00000001 - ABC00000002", reportMd, StringComparison.Ordinal);
            Assert.Contains("### Skipped Bates Ranges (Gaps)", reportMd, StringComparison.Ordinal);
            Assert.Contains("- `ABC00000003` to `ABC00000004`", reportMd, StringComparison.Ordinal);
            Assert.Contains("### Overlapping Bates Ranges", reportMd, StringComparison.Ordinal);
            Assert.Contains("- `ABC00000002` to `ABC00000002`", reportMd, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithConsoleSummary_ShouldOutputFormattedSummaryToConsole()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_console_summary_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001", "ABC00000002" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000005" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var (success, consoleOutput, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "supplemental", outputPath));

            Assert.True(success);

            Assert.Contains("PRODUCTION MANIFEST COMPARISON SUMMARY", consoleOutput, StringComparison.Ordinal);
            Assert.Contains("Mode: SUPPLEMENTAL", consoleOutput, StringComparison.Ordinal);
            Assert.Contains("Total Prior Records: 2", consoleOutput, StringComparison.Ordinal);
            Assert.Contains("Total New Records:   1", consoleOutput, StringComparison.Ordinal);
            Assert.Contains("Prior Bates Range:   ABC00000001 - ABC00000002", consoleOutput, StringComparison.Ordinal);
            Assert.Contains("New Bates Range:     ABC00000005 - ABC00000005", consoleOutput, StringComparison.Ordinal);
            Assert.Contains("Gaps Detected:       1 range(s) skipped.", consoleOutput, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_AcrossAllModes_ShouldMaintainSummaryParity()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_modes_parity_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });

            string[] modes = { "replacement", "supplemental", "reproduction" };
            foreach (var mode in modes)
            {
                var outputPath = Path.Combine(tempDir, $"report_{mode}.json");
                var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", mode, outputPath);

                Assert.True(success);
                var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
                Assert.True(File.Exists(summaryPath), $"Markdown summary missing for mode {mode}");

                var markdownContent = await File.ReadAllTextAsync(summaryPath);
                Assert.Contains($"**Mode:** {mode.ToUpperInvariant()}", markdownContent, StringComparison.Ordinal);
            }
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithDuplicateRecordsInSets_ShouldIdentifyDuplicates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_dups_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001", "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("summary").GetProperty("duplicateCount").GetInt32() > 0);
            Assert.True(root.GetProperty("details").GetProperty("duplicates").GetArrayLength() > 0);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithUnknownEncoding_ShouldWarnAndFallBackToUtf8()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_unknown_encoding_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSetWithEncoding(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" }, "GARBAGE-ENCODING-XYZ");
            var p2 = CreateTestProductionSetWithEncoding(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" }, "GARBAGE-ENCODING-XYZ");
            var outputPath = Path.Combine(tempDir, "report.json");

            var (success, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath));

            Assert.True(success, "Comparison should succeed even with unrecognized encoding");
            Assert.True(File.Exists(outputPath), "Output JSON should still be written");

            Assert.Contains("GARBAGE-ENCODING-XYZ", stderr, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("UTF-8", stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithLargeBatesGapAboveInt32Max_WritesPositiveJsonTotalAndSummaryMarkdown()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_large_gap_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "B0000000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "B0000000001", "B2147483650" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath);

            Assert.True(success);
            Assert.True(File.Exists(outputPath));

            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var batesAnalysis = doc.RootElement.GetProperty("batesAnalysis");
            var totalSkipped = batesAnalysis.GetProperty("totalSkippedBates").GetInt64();
            Assert.Equal(2147483648L, totalSkipped);

            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
            Assert.True(File.Exists(summaryPath));
            var summaryMd = await File.ReadAllTextAsync(summaryPath);
            Assert.Contains("# Production Set Comparison Report", summaryMd, StringComparison.Ordinal);
            Assert.Contains("### Skipped Bates Ranges (Gaps)", summaryMd, StringComparison.Ordinal);
            Assert.Contains("- `B0000000002` to `B2147483649`", summaryMd, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithOverflowingGapAggregate_ThrowsOverflowException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_overflow_gap_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "A0000000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[]
            {
                "A0000000001",
                "A6000000000000000000",
                "B0000000001",
                "B6000000000000000000"
            });
            var outputPath = Path.Combine(tempDir, "report.json");

            var ex = await Assert.ThrowsAsync<OverflowException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath));

            Assert.Contains("Total skipped Bates numbers exceeds the maximum supported value", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    // REQ-180: comma-list entries are trimmed; comparison succeeds with both
    // paths resolved despite surrounding whitespace.
    [Fact]
    public async Task CompareAndReportAsync_WithSurroundingWhitespaceInList_TrimsPathsAndSucceeds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_req180_trim_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"  {p1}  ,  {p2}  ", "replacement", outputPath);

            Assert.True(success);
            Assert.True(File.Exists(outputPath), "Trimmed entries must resolve to real manifests.");
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    // REQ-180: empty entries are removed before the cardinality check.
    [Fact]
    public async Task CompareAndReportAsync_WithEmptyEntriesInList_RemovesEmptiesAndSucceeds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_req180_empty_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},,{p2},", "replacement", outputPath);

            Assert.True(success);
            Assert.True(File.Exists(outputPath));
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    // REQ-180: a single surviving entry fails the minimum-two rule after
    // normalization — before output generation, so no report files appear.
    [Fact]
    public async Task CompareAndReportAsync_WithOnlyOneNonEmptyEntry_ThrowsWithoutLeavingReport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_req180_one_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var outputPath = Path.Combine(tempDir, "report.json");
            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");

            await Assert.ThrowsAsync<ArgumentException>(() =>
                ProductionManifestComparer.CompareAndReportAsync("prior.json,,", "replacement", outputPath));

            Assert.False(File.Exists(outputPath), "No JSON report may be written on cardinality failure.");
            Assert.False(File.Exists(summaryPath), "No Markdown summary may be written on cardinality failure.");
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    // REQ-180: whitespace-only entries normalize to zero entries and fail
    // before output generation.
    [Fact]
    public async Task CompareAndReportAsync_WithWhitespaceOnlyEntries_ThrowsWithoutLeavingReport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_req180_ws_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var outputPath = Path.Combine(tempDir, "report.json");
            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");

            await Assert.ThrowsAsync<ArgumentException>(() =>
                ProductionManifestComparer.CompareAndReportAsync(", ,", "replacement", outputPath));

            Assert.False(File.Exists(outputPath), "No JSON report may be written when zero entries survive.");
            Assert.False(File.Exists(summaryPath), "No Markdown summary may be written when zero entries survive.");
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    // REQ-178: unrecoverable comparison errors shall propagate before a report is written.
    [Fact]
    public async Task CompareAndReportAsync_WhenSummaryPathIsDirectory_ShouldThrowWithoutLeavingReport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_summary_collision_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");
            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
            var sentinelPath = Path.Combine(summaryPath, "sentinel.txt");
            Directory.CreateDirectory(summaryPath);
            await File.WriteAllTextAsync(sentinelPath, "pre-existing");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath));

            Assert.False(File.Exists(outputPath), "No partial JSON report may remain after summary publication failure.");
            Assert.True(Directory.Exists(summaryPath), "Pre-existing directory must remain untouched.");
            Assert.True(File.Exists(sentinelPath), "Pre-existing content must remain untouched.");
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    // REQ-178: pre-existing user files must be preserved when publication fails.
    [Fact]
    public async Task CompareAndReportAsync_WhenSummaryPathIsDirectory_ShouldPreservePreExistingReport()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_summary_collision_existing_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");
            var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
            await File.WriteAllTextAsync(outputPath, "PRE-EXISTING-REPORT");
            Directory.CreateDirectory(summaryPath);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath));

            var preserved = await File.ReadAllTextAsync(outputPath);
            Assert.Equal("PRE-EXISTING-REPORT", preserved);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    // REQ-178: staging artifacts must never leak after a successful comparison.
    [Fact]
    public async Task CompareAndReportAsync_OnSuccess_ShouldLeaveNoStagingFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_staging_clean_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000002" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath);

            Assert.True(success);
            var leftovers = Directory.GetFiles(tempDir, "*.staging*");
            Assert.Empty(leftovers);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_WithFullyRenumberedVolume_ShouldReportChangedInJsonAndMarkdown()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_volume_status_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var p1 = CreateTestProductionSet(tempDir, "PROD001", "VOL001", new[] { "ABC00000001", "ABC00000002" });
            var p2 = CreateTestProductionSet(tempDir, "PROD002", "VOL001", new[] { "ABC00000003", "ABC00000004" });
            var outputPath = Path.Combine(tempDir, "report.json");

            var success = await ProductionManifestComparer.CompareAndReportAsync($"{p1},{p2}", "replacement", outputPath);

            Assert.True(success);
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
            var volume = Assert.Single(report.RootElement.GetProperty("volumeAnalysis").EnumerateArray());
            Assert.Equal("changed", volume.GetProperty("status").GetString());

            var markdown = await File.ReadAllTextAsync(Path.ChangeExtension(outputPath, ".summary.md"));
            Assert.Contains("| PROD001 | VOL001 | ABC00000001 - ABC00000002 | ABC00000003 - ABC00000004 | changed |", markdown, StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    private static string CreateTestProductionSet(string baseDir, string prodId, string volume, string[] batesNumbers)
    {
        return CreateTestProductionSetWithCustomDatHeader(baseDir, prodId, volume, batesNumbers, "þBATES_NUMBERþ\u0014þVOLUMEþ\u0014þFILE_PATHþ\u0014þMD5HASHþ");
    }

    private static string CreateTestProductionSetWithEncoding(string baseDir, string prodId, string volume, string[] batesNumbers, string encoding)
    {
        var prodDir = Path.Combine(baseDir, prodId);
        var dataDir = Path.Combine(prodDir, "DATA");
        Directory.CreateDirectory(dataDir);

        var datPath = Path.Combine(dataDir, "loadfile.dat");
        var sb = new StringBuilder();
        sb.AppendLine("þBATES_NUMBERþ\u0014þVOLUMEþ\u0014þFILE_PATHþ\u0014þMD5HASHþ");
        foreach (var bates in batesNumbers)
        {
            sb.AppendLine($"þ{bates}þ\u0014þ{volume}þ\u0014þIMAGES/001.tifþ\u0014þd41d8cd98f00b204e9800998ecf8427eþ");
        }
        File.WriteAllText(datPath, sb.ToString(), Encoding.UTF8);

        var manifestData = new
        {
            ProductionId = prodId,
            BatesNumberStart = batesNumbers.Length > 0 ? batesNumbers[0] : string.Empty,
            BatesNumberEnd = batesNumbers.Length > 0 ? batesNumbers[^1] : string.Empty,
            BatesRange = new { Start = batesNumbers.Length > 0 ? batesNumbers[0] : string.Empty, End = batesNumbers.Length > 0 ? batesNumbers[^1] : string.Empty, Prefix = "ABC", Digits = 8 },
            LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
            Settings = new { Encoding = encoding, ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
        };

        var manifestPath = Path.Combine(prodDir, "_manifest.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

        return manifestPath;
    }


    private static string CreateTestProductionSetWithCustomDatHeader(string baseDir, string prodId, string volume, string[] batesNumbers, string datHeader)
    {
        var prodDir = Path.Combine(baseDir, prodId);
        var dataDir = Path.Combine(prodDir, "DATA");
        Directory.CreateDirectory(dataDir);

        var datPath = Path.Combine(dataDir, "loadfile.dat");
        var sb = new StringBuilder();
        sb.AppendLine(datHeader);
        foreach (var bates in batesNumbers)
        {
            sb.AppendLine($"þ{bates}þ\u0014þ{volume}þ\u0014þIMAGES/001.tifþ\u0014þd41d8cd98f00b204e9800998ecf8427eþ");
        }
        File.WriteAllText(datPath, sb.ToString(), Encoding.UTF8);

        var manifestData = new
        {
            ProductionId = prodId,
            BatesNumberStart = batesNumbers.Length > 0 ? batesNumbers[0] : string.Empty,
            BatesNumberEnd = batesNumbers.Length > 0 ? batesNumbers[^1] : string.Empty,
            BatesRange = new { Start = batesNumbers.Length > 0 ? batesNumbers[0] : string.Empty, End = batesNumbers.Length > 0 ? batesNumbers[^1] : string.Empty, Prefix = "ABC", Digits = 8 },
            LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
            Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
        };

        var manifestPath = Path.Combine(prodDir, "_manifest.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

        return manifestPath;
    }

    private static void CleanupDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            try
            {
                Directory.Delete(path, true);
            }
            catch
            {
                // Best effort
            }
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_HashFallback_Sha256WhenMd5Missing()
    {
        // Tests lines 294-300: hash fallback priority MD5 → SHA256 → SHA1
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_hash_fallback_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "PROD001");
            var dataDir = Path.Combine(prodDir, "DATA");
            Directory.CreateDirectory(dataDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            var sb = new StringBuilder();
            // Header with SHA256HASH but no MD5HASH
            sb.AppendLine("þBATES_NUMBERþ\u0014þVOLUMEþ\u0014þFILE_PATHþ\u0014þSHA256HASHþ");
            sb.AppendLine($"þABC00000001þ\u0014þVOL001þ\u0014þIMAGES/001.tifþ\u0014þe3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855þ");
            File.WriteAllText(datPath, sb.ToString(), Encoding.UTF8);

            var manifestData = new
            {
                ProductionId = "PROD001",
                BatesNumberStart = "ABC00000001",
                BatesNumberEnd = "ABC00000001",
                BatesRange = new { Start = "ABC00000001", End = "ABC00000001", Prefix = "ABC", Digits = 8 },
                LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
            };
            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

            var outputPath = Path.Combine(tempDir, "report.json");
            var success = await ProductionManifestComparer.CompareAndReportAsync($"{manifestPath},{manifestPath}", "replacement", outputPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var details = doc.RootElement.GetProperty("details");
            var unchanged = details.GetProperty("unchanged");
            Assert.Equal(1, unchanged.GetArrayLength());
            var record = unchanged[0];
            Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", record.GetProperty("hash").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_HashFallback_Sha1WhenMd5AndSha256Missing()
    {
        // Tests lines 294-300: hash fallback priority MD5 → SHA256 → SHA1
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_hash_fallback_sha1_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "PROD001");
            var dataDir = Path.Combine(prodDir, "DATA");
            Directory.CreateDirectory(dataDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            var sb = new StringBuilder();
            // Header with SHA1HASH but no MD5HASH or SHA256HASH
            sb.AppendLine("þBATES_NUMBERþ\u0014þVOLUMEþ\u0014þFILE_PATHþ\u0014þSHA1HASHþ");
            sb.AppendLine($"þABC00000001þ\u0014þVOL001þ\u0014þIMAGES/001.tifþ\u0014þda39a3ee5e6b4b0d3255bfef95601890afd80709þ");
            File.WriteAllText(datPath, sb.ToString(), Encoding.UTF8);

            var manifestData = new
            {
                ProductionId = "PROD001",
                BatesNumberStart = "ABC00000001",
                BatesNumberEnd = "ABC00000001",
                BatesRange = new { Start = "ABC00000001", End = "ABC00000001", Prefix = "ABC", Digits = 8 },
                LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
            };
            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

            var outputPath = Path.Combine(tempDir, "report.json");
            var success = await ProductionManifestComparer.CompareAndReportAsync($"{manifestPath},{manifestPath}", "replacement", outputPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var details = doc.RootElement.GetProperty("details");
            var unchanged = details.GetProperty("unchanged");
            Assert.Equal(1, unchanged.GetArrayLength());
            var record = unchanged[0];
            Assert.Equal("da39a3ee5e6b4b0d3255bfef95601890afd80709", record.GetProperty("hash").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_VolumeInference_FromFilePath()
    {
        // Tests lines 302-309: volume inference from file path when VOLUME column is missing
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_volume_inference_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "PROD001");
            var dataDir = Path.Combine(prodDir, "DATA");
            Directory.CreateDirectory(dataDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            var sb = new StringBuilder();
            // Header WITHOUT VOLUME column
            sb.AppendLine("þBATES_NUMBERþ\u0014þFILE_PATHþ\u0014þMD5HASHþ");
            sb.AppendLine($"þABC00000001þ\u0014þNATIVES/VOL003/file1.pdfþ\u0014þd41d8cd98f00b204e9800998ecf8427eþ");
            sb.AppendLine($"þABC00000002þ\u0014þNATIVES/VOL005/file2.pdfþ\u0014þd41d8cd98f00b204e9800998ecf8427eþ");
            File.WriteAllText(datPath, sb.ToString(), Encoding.UTF8);

            var manifestData = new
            {
                ProductionId = "PROD001",
                BatesNumberStart = "ABC00000001",
                BatesNumberEnd = "ABC00000002",
                BatesRange = new { Start = "ABC00000001", End = "ABC00000002", Prefix = "ABC", Digits = 8 },
                LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "\u0014", QuoteDelimiter = "þ" }
            };
            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

            var outputPath = Path.Combine(tempDir, "report.json");
            var success = await ProductionManifestComparer.CompareAndReportAsync($"{manifestPath},{manifestPath}", "replacement", outputPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(outputPath);
            using var doc = JsonDocument.Parse(reportJson);
            var details = doc.RootElement.GetProperty("details");
            var unchanged = details.GetProperty("unchanged");
            Assert.Equal(2, unchanged.GetArrayLength());
            var volumes = new HashSet<string>();
            foreach (var record in unchanged.EnumerateArray())
            {
                volumes.Add(record.GetProperty("volume").GetString() ?? "");
            }
            Assert.Contains("VOL003", volumes);
            Assert.Contains("VOL005", volumes);
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_ParseDelimiter_None_ReturnsNullChar()
    {
        // Tests line 329: ParseDelimiter "none" returns '\x00'
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_parse_delim_none_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "PROD001");
            var dataDir = Path.Combine(prodDir, "DATA");
            Directory.CreateDirectory(dataDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            // With "none" the entire row is a single field even though it contains the
            // default DAT column delimiter (ASCII 20), which must not split it.
            File.WriteAllText(datPath, "BATES_NUMBER\nABC00000001\u0014EXTRA\n", Encoding.UTF8);

            var manifestData = new
            {
                ProductionId = "PROD001",
                BatesNumberStart = "ABC00000001",
                BatesNumberEnd = "ABC00000001",
                BatesRange = new { Start = "ABC00000001", End = "ABC00000001", Prefix = "ABC", Digits = 8 },
                LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "none", QuoteDelimiter = "none" }
            };
            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

            var outputPath = Path.Combine(tempDir, "report.json");
            var success = await ProductionManifestComparer.CompareAndReportAsync($"{manifestPath},{manifestPath}", "replacement", outputPath);

            Assert.True(success);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
            var record = doc.RootElement.GetProperty("details").GetProperty("unchanged")[0];
            Assert.Equal("ABC00000001\u0014EXTRA", record.GetProperty("batesNumber").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_ParseDelimiter_AsciiCode_ReturnsChar()
    {
        // Tests lines 330-335: ParseDelimiter "ascii:XX" returns char
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_parse_delim_ascii_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "PROD001");
            var dataDir = Path.Combine(prodDir, "DATA");
            Directory.CreateDirectory(dataDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            // Use ASCII 20 (DC4) as delimiter
            var delim = (char)20;
            File.WriteAllText(datPath, $"BATES_NUMBER{delim}VOLUME{delim}FILE_PATH{delim}MD5HASH\nABC00000001{delim}VOL001{delim}IMAGES/001.tif{delim}d41d8cd98f00b204e9800998ecf8427e\n", Encoding.UTF8);

            var manifestData = new
            {
                ProductionId = "PROD001",
                BatesNumberStart = "ABC00000001",
                BatesNumberEnd = "ABC00000001",
                BatesRange = new { Start = "ABC00000001", End = "ABC00000001", Prefix = "ABC", Digits = 8 },
                LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "ascii:20", QuoteDelimiter = "none" }
            };
            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

            var outputPath = Path.Combine(tempDir, "report.json");
            var success = await ProductionManifestComparer.CompareAndReportAsync($"{manifestPath},{manifestPath}", "replacement", outputPath);

            Assert.True(success);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
            var record = doc.RootElement.GetProperty("details").GetProperty("unchanged")[0];
            Assert.Equal("ABC00000001", record.GetProperty("batesNumber").GetString());
            Assert.Equal("IMAGES/001.tif", record.GetProperty("filePath").GetString());
            Assert.Equal("VOL001", record.GetProperty("volume").GetString());
            Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", record.GetProperty("hash").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_ParseDelimiter_CharPrefix_ReturnsChar()
    {
        // Tests lines 337-341: ParseDelimiter "char:X" returns char
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_parse_delim_char_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "PROD001");
            var dataDir = Path.Combine(prodDir, "DATA");
            Directory.CreateDirectory(dataDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            // Use | as delimiter
            File.WriteAllText(datPath, "BATES_NUMBER|VOLUME|FILE_PATH|MD5HASH\nABC00000001|VOL001|IMAGES/001.tif|d41d8cd98f00b204e9800998ecf8427e\n", Encoding.UTF8);

            var manifestData = new
            {
                ProductionId = "PROD001",
                BatesNumberStart = "ABC00000001",
                BatesNumberEnd = "ABC00000001",
                BatesRange = new { Start = "ABC00000001", End = "ABC00000001", Prefix = "ABC", Digits = 8 },
                LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "char:|", QuoteDelimiter = "none" }
            };
            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

            var outputPath = Path.Combine(tempDir, "report.json");
            var success = await ProductionManifestComparer.CompareAndReportAsync($"{manifestPath},{manifestPath}", "replacement", outputPath);

            Assert.True(success);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
            var record = doc.RootElement.GetProperty("details").GetProperty("unchanged")[0];
            Assert.Equal("ABC00000001", record.GetProperty("batesNumber").GetString());
            Assert.Equal("IMAGES/001.tif", record.GetProperty("filePath").GetString());
            Assert.Equal("VOL001", record.GetProperty("volume").GetString());
            Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", record.GetProperty("hash").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }

    [Fact]
    public async Task CompareAndReportAsync_ParseDelimiter_EmptyCharPrefix_FallsBackToDefault()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"test_parse_delim_empty_char_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prodDir = Path.Combine(tempDir, "PROD001");
            var dataDir = Path.Combine(prodDir, "DATA");
            Directory.CreateDirectory(dataDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            File.WriteAllText(datPath, "BATES_NUMBER\x14VOLUME\x14FILE_PATH\x14MD5HASH\nABC00000001\x14VOL001\x14IMAGES/001.tif\x14d41d8cd98f00b204e9800998ecf8427e\n", Encoding.UTF8);

            var manifestData = new
            {
                ProductionId = "PROD001",
                BatesNumberStart = "ABC00000001",
                BatesNumberEnd = "ABC00000001",
                BatesRange = new { Start = "ABC00000001", End = "ABC00000001", Prefix = "ABC", Digits = 8 },
                LoadFiles = new { Dat = "DATA/loadfile.dat", Opt = "DATA/loadfile.opt" },
                Settings = new { Encoding = "UTF-8", ColumnDelimiter = "char:", QuoteDelimiter = "none" }
            };
            var manifestPath = Path.Combine(prodDir, "_manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestData));

            var outputPath = Path.Combine(tempDir, "report.json");
            var success = await ProductionManifestComparer.CompareAndReportAsync($"{manifestPath},{manifestPath}", "replacement", outputPath);

            Assert.True(success);
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
            var record = doc.RootElement.GetProperty("details").GetProperty("unchanged")[0];
            Assert.Equal("ABC00000001", record.GetProperty("batesNumber").GetString());
        }
        finally
        {
            CleanupDirectory(tempDir);
        }
    }
}
