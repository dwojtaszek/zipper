using System.Security.Cryptography;
using Xunit;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ProductionSetParallelDeterminismTests : IDisposable
{
    private readonly string tempDir;

    public ProductionSetParallelDeterminismTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), $"zipper_prod_parallel_{Guid.NewGuid():N}");
        Directory.CreateDirectory(this.tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(this.tempDir))
        {
            Directory.Delete(this.tempDir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void SupportsParallelWrites_DefaultsFalseAndEnabledOnProductionFileMaterializer()
    {
        IFileMaterializer minimal = new MinimalMaterializer();
        IFileMaterializer production = new ProductionFileMaterializer();

        Assert.False(minimal.SupportsParallelWrites);
        Assert.True(production.SupportsParallelWrites);
    }

    [Fact]
    public async Task ParallelExecution_MatchesSequentialByteForByte_WithFamiliesAndVolumeRollover()
    {
        await this.AssertParallelMatchesSequentialAsync(
            "families",
            (outputPath, concurrency) => new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 24,
                    FileType = "eml",
                    WithText = true,
                    Concurrency = concurrency,
                },
                LoadFile = new LoadFileConfig
                {
                    AttachmentRate = 50,
                },
                Metadata = new MetadataConfig
                {
                    WithMetadata = true,
                    WithFamilies = true,
                    Seed = 42,
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                    ProductionId = "PROD001",
                    VolumeSize = 7,
                },
                Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
            });
    }

    [Fact]
    public async Task ParallelExecution_MatchesSequentialByteForByte_WithRoundTripIdentityAndAnswerKey()
    {
        await this.AssertParallelMatchesSequentialAsync(
            "roundtrip",
            (outputPath, concurrency) => new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 20,
                    FileType = "pdf",
                    Concurrency = concurrency,
                },
                Metadata = new MetadataConfig
                {
                    Seed = 42,
                    AnswerKey = true,
                    RoundTripIdentity = true,
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                    ProductionId = "PROD001",
                    VolumeSize = 10,
                },
                Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
            });
    }

    [Fact]
    public async Task ParallelExecution_MatchesSequentialByteForByte_WithRealRedactionAndLeaks()
    {
        await this.AssertParallelMatchesSequentialAsync(
            "redaction",
            (outputPath, concurrency) => new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 18,
                    FileType = "pdf",
                    WithText = true,
                    Concurrency = concurrency,
                },
                Metadata = new MetadataConfig
                {
                    Seed = 42,
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                    ProductionId = "PROD001",
                    VolumeSize = 8,
                    RedactedProduction = true,
                    RealRedaction = true,
                    PlantRedactionLeaks = true,
                },
                Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
            });
    }

    [Fact]
    public async Task ParallelExecution_MatchesSequentialByteForByte_WithRealisticMultiPageTiff()
    {
        await this.AssertParallelMatchesSequentialAsync(
            "tiff",
            (outputPath, concurrency) => new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 16,
                    FileType = "tiff",
                    Concurrency = concurrency,
                },
                Metadata = new MetadataConfig
                {
                    Seed = 42,
                },
                Tiff = new TiffConfig
                {
                    PageRange = (1, 3),
                    RealismMode = "group4",
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                    ProductionId = "PROD001",
                    VolumeSize = 8,
                },
                Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
            });
    }

    private async Task AssertParallelMatchesSequentialAsync(
        string caseName,
        Func<string, int, FileGenerationRequest> requestFactory)
    {
        var seqRoot = Path.Combine(this.tempDir, $"{caseName}_seq");
        var par1Root = Path.Combine(this.tempDir, $"{caseName}_par1");
        var par2Root = Path.Combine(this.tempDir, $"{caseName}_par2");
        Directory.CreateDirectory(seqRoot);
        Directory.CreateDirectory(par1Root);
        Directory.CreateDirectory(par2Root);

        var seqResult = await ProductionSetGenerator.GenerateAsync(requestFactory(seqRoot, 1));
        var par1Result = await ProductionSetGenerator.GenerateAsync(requestFactory(par1Root, 4));
        var par2Result = await ProductionSetGenerator.GenerateAsync(requestFactory(par2Root, 4));

        var seqHashes = HashDeterministicArtifacts(seqResult.ProductionPath);
        var par1Hashes = HashDeterministicArtifacts(par1Result.ProductionPath);
        var par2Hashes = HashDeterministicArtifacts(par2Result.ProductionPath);

        Assert.NotEmpty(seqHashes);
        Assert.Equal(seqHashes, par1Hashes);
        Assert.Equal(seqHashes, par2Hashes);
    }

    private static Dictionary<string, string> HashDeterministicArtifacts(string productionPath)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(productionPath, "*", SearchOption.AllDirectories))
        {
            var relPath = Path.GetRelativePath(productionPath, file).Replace('\\', '/');

            // Manifest and validation reports contain wall-clock timestamps / durations.
            if (relPath.EndsWith("_manifest.json", StringComparison.Ordinal)
                || relPath.EndsWith("_validation_report.json", StringComparison.Ordinal))
            {
                continue;
            }

            hashes[relPath] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }

        return hashes;
    }
}
