using System.IO.Compression;
using System.Text.Json;
using Xunit;
using Zipper.Config;
using Zipper.SourceInput;
using Zipper.Validation;

namespace Zipper.Tests;

public sealed class ProductionSetVolumeSizeFamilyTests : TempDirectoryTestBase
{
    [Fact]
    public async Task GenerateAsync_EmailFamiliesWithVolumeSize2_EnforcesNativeFileCapAndReconcilesManifestAndZip()
    {
        var workDir = Path.Combine(this.TempDir, "exact-fit");
        Directory.CreateDirectory(workDir);

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 4,
                FileType = "eml",
                OutputPath = workDir,
            },
            Bates = new BatesNumberConfig
            {
                Prefix = "BC",
                Start = 1,
                Digits = 6,
            },
            Metadata = new MetadataConfig
            {
                WithFamilies = true,
                Seed = 42,
            },
            LoadFile = new LoadFileConfig
            {
                AttachmentRate = 100,
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionZip = true,
                ProductionId = "F",
                VolumeSize = 2,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        var nativesRoot = Path.Combine(result.ProductionPath, "NATIVES");
        var volDirs = Directory.GetDirectories(nativesRoot, "VOL*").OrderBy(d => d, StringComparer.Ordinal).ToArray();
        Assert.Equal(4, volDirs.Length);
        Assert.Equal(4, result.VolumeCount);

        int totalDiskNatives = 0;
        foreach (var volDir in volDirs)
        {
            int count = Directory.GetFiles(volDir).Length;
            Assert.InRange(count, 1, 2);
            totalDiskNatives += count;
        }

        Assert.Equal(8, totalDiskNatives);

        // Reconcile _manifest.json
        using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(result.ManifestPath));
        var root = manifestDoc.RootElement;
        Assert.Equal(4, root.GetProperty("volumeCount").GetInt32());
        Assert.Equal(2, root.GetProperty("volumeSize").GetInt32());
        Assert.Equal(8, root.GetProperty("nativeFileCount").GetInt32());

        // Reconcile ZIP inventory per Volume
        var zipPath = Path.Combine(workDir, "F.zip");
        Assert.True(File.Exists(zipPath));
        using var zip = ZipFile.OpenRead(zipPath);
        var zipNativesByVol = zip.Entries
            .Where(e => e.FullName.Contains("/NATIVES/VOL", StringComparison.Ordinal) && !string.IsNullOrEmpty(e.Name))
            .GroupBy(e => e.FullName.Split('/')[2])
            .ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(4, zipNativesByVol.Count);
        Assert.All(zipNativesByVol.Values, count => Assert.InRange(count, 1, 2));

        // Post-validator must pass
        var report = ProductionSetPostValidator.Validate(result.ProductionPath, request);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task GenerateAsync_OversizedDocumentFamily_SplitsAcrossVolumesWithoutExceedingCap()
    {
        var workDir = Path.Combine(this.TempDir, "oversized");
        Directory.CreateDirectory(workDir);

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 2,
                FileType = "eml",
                OutputPath = workDir,
            },
            Bates = new BatesNumberConfig
            {
                Prefix = "OV",
                Start = 1,
                Digits = 6,
            },
            Metadata = new MetadataConfig
            {
                WithFamilies = true,
                Seed = 7,
            },
            LoadFile = new LoadFileConfig
            {
                AttachmentRate = 100,
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "OV_PROD",
                VolumeSize = 1,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        var nativesRoot = Path.Combine(result.ProductionPath, "NATIVES");
        var volDirs = Directory.GetDirectories(nativesRoot, "VOL*").OrderBy(d => d, StringComparer.Ordinal).ToArray();
        Assert.Equal(4, volDirs.Length);
        Assert.Equal(4, result.VolumeCount);
        Assert.All(volDirs, d => Assert.Single(Directory.GetFiles(d)));

        var report = ProductionSetPostValidator.Validate(result.ProductionPath, request);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public async Task GenerateAsync_SourcePathPreserveWithFamiliesAndVolumeRollover_CreatesRolledVolumeSubdirsWithoutOrphans()
    {
        var workDir = Path.Combine(this.TempDir, "preserve-rollover");
        Directory.CreateDirectory(workDir);

        var sourceRecords = new SourceRecord[]
        {
            new() { RelativePath = "custodian-a/inbox/mail1.eml", FileType = "eml" },
            new() { RelativePath = "custodian-b/sent/mail2.eml", FileType = "eml" },
            new() { RelativePath = "custodian-c/archive/2026/mail3.eml", FileType = "eml" },
        };

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = sourceRecords.Length,
                FileType = "eml",
                OutputPath = workDir,
            },
            Bates = new BatesNumberConfig
            {
                Prefix = "PR",
                Start = 1,
                Digits = 6,
            },
            Metadata = new MetadataConfig
            {
                WithFamilies = true,
                Seed = 42,
            },
            LoadFile = new LoadFileConfig
            {
                AttachmentRate = 100,
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "PR_PROD",
                VolumeSize = 2,
                SourcePathMode = SourcePathMode.PreserveSubdirs,
            },
            SourceRecords = sourceRecords,
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        var nativesRoot = Path.Combine(result.ProductionPath, "NATIVES");
        var volDirs = Directory.GetDirectories(nativesRoot, "VOL*").OrderBy(d => d, StringComparer.Ordinal).ToArray();
        Assert.Equal(3, volDirs.Length);
        Assert.Equal(3, result.VolumeCount);

        foreach (var volDir in volDirs)
        {
            var files = Directory.GetFiles(volDir, "*", SearchOption.AllDirectories);
            Assert.InRange(files.Length, 1, 2);

            foreach (var subDir in Directory.GetDirectories(volDir, "*", SearchOption.AllDirectories))
            {
                Assert.NotEmpty(Directory.GetFiles(subDir, "*", SearchOption.AllDirectories));
            }
        }

        Assert.True(File.Exists(Path.Combine(nativesRoot, "VOL001", "custodian-a", "inbox", "PR000001.eml")));
        Assert.True(File.Exists(Path.Combine(nativesRoot, "VOL002", "custodian-b", "sent", "PR000002.eml")));
        Assert.True(File.Exists(Path.Combine(nativesRoot, "VOL003", "custodian-c", "archive", "2026", "PR000003.eml")));
        Assert.False(Directory.Exists(Path.Combine(nativesRoot, "VOL001", "custodian-b")));

        var report = ProductionSetPostValidator.Validate(result.ProductionPath, request);
        Assert.Empty(report.Findings);
    }

    [Theory]
    [InlineData(1, 42)]
    [InlineData(2, 42)]
    [InlineData(3, 99)]
    [InlineData(5, 123)]
    public void VolumeAllocator_NeverExceedsVolumeSizeAndPreservesOrder(int volumeSize, int seed)
    {
        var rng = new Random(seed);
        var allocator = new ProductionSetOrchestrator.VolumeAllocator(volumeSize);
        var countsByVolume = new Dictionary<int, int>();
        int lastVolume = 1;

        for (int doc = 0; doc < 50; doc++)
        {
            int childCount = rng.Next(0, 6);
            var (parentVol, childVols) = allocator.AllocateFamily(childCount);

            Assert.True(parentVol >= lastVolume);
            countsByVolume[parentVol] = countsByVolume.GetValueOrDefault(parentVol) + 1;
            lastVolume = parentVol;

            if (1 + childCount <= volumeSize)
            {
                Assert.All(childVols, cv => Assert.Equal(parentVol, cv));
            }

            foreach (int cv in childVols)
            {
                Assert.True(cv >= lastVolume);
                countsByVolume[cv] = countsByVolume.GetValueOrDefault(cv) + 1;
                lastVolume = cv;
            }
        }

        Assert.Equal(lastVolume, allocator.CurrentVolumeIndex);
        Assert.All(countsByVolume.Values, count => Assert.InRange(count, 1, volumeSize));
    }

    [Fact]
    public async Task GenerateAsync_VolumeCluster2_TargetsOnlyVol002TiffFiles()
    {
        var workDir = Path.Combine(this.TempDir, "volume-cluster");
        Directory.CreateDirectory(workDir);

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 20,
                FileType = "tiff",
                OutputPath = workDir,
            },
            Bates = new BatesNumberConfig
            {
                Prefix = "TEST",
                Start = 1,
                Digits = 8,
            },
            Metadata = new MetadataConfig { Seed = 42 },
            Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "tiff-dimension-lie",
                ChaosCluster = "volume:2",
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "V",
                VolumeSize = 5,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        string sidecar = Path.Combine(Path.GetDirectoryName(result.DatFilePath)!, "loadfile_properties.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecar));
        var recordIds = doc.RootElement.GetProperty("chaosMode").GetProperty("injectedAnomalies")
            .EnumerateArray()
            .Select(a => a.GetProperty("recordID").GetString())
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["TEST00000006", "TEST00000007", "TEST00000008", "TEST00000009", "TEST00000010"], recordIds);

        var dat = await File.ReadAllTextAsync(result.DatFilePath);
        Assert.Contains("VOL002", dat, StringComparison.Ordinal);
        Assert.All(recordIds, id => Assert.Contains(id, dat, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_VolumeWithNoEligibleTiff_EmitsZeroTiffAnomalies()
    {
        var workDir = Path.Combine(this.TempDir, "volume-empty-tiff");
        Directory.CreateDirectory(workDir);

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 6,
                FileType = "pdf",
                FileTypeRatios = [new FileTypeRatio { Type = "pdf", Weight = 5 }, new FileTypeRatio { Type = "tiff", Weight = 1 }],
                FileTypePlan = new FileTypePlan(
                    [new FileTypeRatio { Type = "pdf", Weight = 5 }, new FileTypeRatio { Type = "tiff", Weight = 1 }],
                    6),
                OutputPath = workDir,
            },
            Bates = new BatesNumberConfig { Prefix = "MIX", Start = 1, Digits = 8 },
            Metadata = new MetadataConfig { Seed = 42, WithFamilies = true },
            LoadFile = new LoadFileConfig { AttachmentRate = 100 },
            Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "tiff-dimension-lie",
                ChaosCluster = "volume:1",
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "M",
                VolumeSize = 2,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);
        string sidecar = Path.Combine(Path.GetDirectoryName(result.DatFilePath)!, "loadfile_properties.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecar));
        Assert.Equal(0, doc.RootElement.GetProperty("chaosMode").GetProperty("totalAnomalies").GetInt32());
    }

    [Fact]
    public async Task GenerateAsync_RecordIndexesInVolume2_KeepsOriginalVolumeAndTiffAnomaly()
    {
        var workDir = Path.Combine(this.TempDir, "volume-replay");
        Directory.CreateDirectory(workDir);

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 20,
                FileType = "tiff",
                OutputPath = workDir,
                RecordIndexes = [6L],
            },
            Bates = new BatesNumberConfig { Prefix = "TEST", Start = 1, Digits = 8 },
            Metadata = new MetadataConfig { Seed = 42 },
            Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "tiff-dimension-lie",
                ChaosCluster = "volume:2",
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "R",
                VolumeSize = 5,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        string sidecar = Path.Combine(Path.GetDirectoryName(result.DatFilePath)!, "loadfile_properties.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecar));
        var recordIds = doc.RootElement.GetProperty("chaosMode").GetProperty("injectedAnomalies")
            .EnumerateArray()
            .Select(a => a.GetProperty("recordID").GetString())
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToArray();
        Assert.Equal(["TEST00000006"], recordIds);

        var dat = await File.ReadAllTextAsync(result.DatFilePath);
        Assert.Contains("VOL002", dat, StringComparison.Ordinal);
        Assert.Contains("TEST00000006", dat, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST00000001", dat, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST00000007", dat, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GenerateAsync_RecordIndexes_WritesSameDocumentFilesAsFullRun(bool redacted, bool withText)
    {
        var full = await GenerateAsync("full", null);
        var replay = await GenerateAsync("replay", [2L, 5L, 9L, 12L]);

        string[] replayed = ["TEST00000002", "TEST00000005", "TEST00000009", "TEST00000012"];
        var expected = full.Where(file => replayed.Any(id => Path.GetFileName(file.Key).StartsWith(id, StringComparison.Ordinal))).ToList();
        Assert.Contains(expected, file => file.Key.EndsWith("_A001.txt", StringComparison.Ordinal));
        Assert.True(expected.Select(file => Path.GetFileName(Path.GetDirectoryName(file.Key))).Distinct().Count() > 1);
        Assert.Equal(redacted && withText, expected.Any(file => file.Key.StartsWith(Path.Combine("REDACTED", "TEXT"), StringComparison.Ordinal)));

        Assert.Equal(expected.Select(file => file.Key), replay.Select(file => file.Key));
        Assert.All(expected.Zip(replay), pair => Assert.True(
            pair.First.Value.AsSpan().SequenceEqual(pair.Second.Value), $"{pair.First.Key} differs from the full run."));

        async Task<List<KeyValuePair<string, byte[]>>> GenerateAsync(string name, IReadOnlyList<long>? recordIndexes)
        {
            var output = Path.Combine(this.TempDir, name);
            Directory.CreateDirectory(output);
            var result = await ProductionSetOrchestrator.GenerateAsync(
                new FileGenerationRequest
                {
                    Output = new OutputConfig { FileCount = 12, FileType = "eml", OutputPath = output, WithText = withText, RecordIndexes = recordIndexes },
                    Bates = new BatesNumberConfig { Prefix = "TEST", Start = 1, Digits = 8 },
                    Metadata = new MetadataConfig { Seed = 42, WithFamilies = true },
                    LoadFile = new LoadFileConfig { AttachmentRate = 50 },
                    Production = new ProductionConfig { ProductionSet = true, ProductionId = "R", VolumeSize = 5, RedactedProduction = redacted },
                },
                new ProductionFileMaterializer(),
                new HashComputer(),
                CancellationToken.None);

            string[] documentFolders = ["NATIVES", "TEXT", "IMAGES", "REDACTED"];
            return documentFolders
                .Select(folder => Path.Combine(result.ProductionPath, folder))
                .Where(Directory.Exists)
                .SelectMany(folder => Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                .Select(file => KeyValuePair.Create(Path.GetRelativePath(result.ProductionPath, file), File.ReadAllBytes(file)))
                .OrderBy(file => file.Key, StringComparer.Ordinal)
                .ToList();
        }
    }
}
