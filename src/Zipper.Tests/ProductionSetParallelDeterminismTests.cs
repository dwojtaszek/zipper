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

    [Fact]
    public async Task ParallelExecution_UsesMultipleWorkersWhenConcurrencyExceedsOne()
    {
        if (Environment.ProcessorCount < 2)
        {
            return;
        }

        var outputPath = Path.Combine(this.tempDir, "parallel_dispatch");
        Directory.CreateDirectory(outputPath);

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = outputPath,
                FileCount = 16,
                FileType = "pdf",
                Concurrency = 2,
            },
            Metadata = new MetadataConfig { Seed = 42 },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "PROD001",
                VolumeSize = 16,
            },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
        };

        var materializer = new ConcurrentProbeMaterializer();
        await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());
        Assert.True(materializer.MaxActive >= 2, $"Expected parallel dispatch (>= 2 concurrent writes), observed {materializer.MaxActive}.");
    }

    private sealed class ConcurrentProbeMaterializer : IFileMaterializer
    {
        private readonly ProductionFileMaterializer _inner = new();
        private int _active;
        private int _maxActive;
        private readonly TaskCompletionSource _twoEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxActive => Volatile.Read(ref this._maxActive);

        public bool ShouldValidate => false;

        public bool SupportsParallelWrites => true;

        public void CreateDirectory(string path) => Directory.CreateDirectory(path);

        public async Task WriteFileAsync(string path, byte[] content, CancellationToken cancellationToken = default)
        {
            await this.TrackConcurrentWriteAsync(path, content, cancellationToken).ConfigureAwait(false);
        }

        public Task WriteBytesAsync(string path, byte[] content, CancellationToken cancellationToken = default)
            => this.TrackConcurrentWriteAsync(path, content, cancellationToken);

        private async Task TrackConcurrentWriteAsync(string path, byte[] content, CancellationToken cancellationToken)
        {
            int active = Interlocked.Increment(ref this._active);
            int observed;
            do
            {
                observed = Volatile.Read(ref this._maxActive);
                if (active <= observed)
                {
                    break;
                }
            }
            while (Interlocked.CompareExchange(ref this._maxActive, active, observed) != observed);

            if (active >= 2)
            {
                this._twoEntered.TrySetResult();
            }
            else
            {
                await Task.WhenAny(this._twoEntered.Task, Task.Delay(200, cancellationToken)).ConfigureAwait(false);
            }

            try
            {
                await File.WriteAllBytesAsync(path, content, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref this._active);
            }
        }

        public Task WriteChildAttachmentAsync(string childNativePath, (string filename, byte[] content) attach, CancellationToken cancellationToken = default)
            => this._inner.WriteChildAttachmentAsync(childNativePath, attach, cancellationToken);

        public Task WriteTextAsync(string path, string content, System.Text.Encoding encoding, CancellationToken cancellationToken = default)
            => this._inner.WriteTextAsync(path, content, encoding, cancellationToken);

        public Task CreateZipAsync(string sourceDir, string zipPath, string? compression = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CreateZipAsync(string sourceDir, string zipPath, ZipCompressionMethod method, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void AddFileData(FileData data)
        {
        }

        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
            => this._inner.CreateDirectoryAsync(path, cancellationToken);

        public Stream OpenWriteStream(string path)
            => this._inner.OpenWriteStream(path);

        public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default)
            => this._inner.DeleteDirectoryAsync(path, cancellationToken);

        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
            => this._inner.DeleteFileAsync(path, cancellationToken);

        public Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken = default)
            => this._inner.DirectoryExistsAsync(path, cancellationToken);

        public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
            => this._inner.FileExistsAsync(path, cancellationToken);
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
