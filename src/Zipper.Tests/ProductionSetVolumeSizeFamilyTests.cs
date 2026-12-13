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
}
