using System.Text;
using System.Threading.Channels;
using Xunit;
using Zipper.Config;

namespace Zipper.Tests;

public sealed class OutputCollisionOwnershipTests : TempDirectoryTestBase
{
    [Fact]
    public async Task ProductionFileMaterializer_CreateZipAsync_PreExistingDestination_ThrowsAndPreservesOriginalBytes()
    {
        var sourceDir = Path.Combine(this.TempDir, "PROD_1");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "doc.txt"), "payload");

        var zipPath = Path.Combine(this.TempDir, "PROD_1.zip");
        const string marker = "UNOWNED-PREEXISTING-ZIP-MARKER";
        await File.WriteAllTextAsync(zipPath, marker);

        var materializer = new ProductionFileMaterializer();
        await Assert.ThrowsAsync<IOException>(() =>
            materializer.CreateZipAsync(sourceDir, zipPath, ZipCompressionMethod.Deflate, CancellationToken.None));

        Assert.True(File.Exists(zipPath));
        Assert.Equal(marker, await File.ReadAllTextAsync(zipPath));
    }

    [Fact]
    public async Task ProductionFileMaterializer_CreateZipAsync_MidWriteFailure_DeletesOwnedPartialZip()
    {
        var sourceDir = Path.Combine(this.TempDir, "PROD_PARTIAL");
        Directory.CreateDirectory(sourceDir);
        var lockedFile = Path.Combine(sourceDir, "locked.bin");
        await File.WriteAllBytesAsync(lockedFile, [1, 2, 3]);
        var zipPath = Path.Combine(this.TempDir, "PROD_PARTIAL.zip");

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(lockedFile, UnixFileMode.None);
            try
            {
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    new ProductionFileMaterializer().CreateZipAsync(sourceDir, zipPath, ZipCompressionMethod.Deflate, CancellationToken.None));
                Assert.False(File.Exists(zipPath));
            }
            finally
            {
                File.SetUnixFileMode(lockedFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        else
        {
            await using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                new ProductionFileMaterializer().CreateZipAsync(sourceDir, zipPath, ZipCompressionMethod.Deflate, CancellationToken.None));
            Assert.False(File.Exists(zipPath));
        }
    }

    [Fact]
    public async Task ProductionSetOrchestrator_CompetingZipCreatedAfterPreflight_PreservesUnownedZip()
    {
        var workDir = Path.Combine(Directory.GetCurrentDirectory(), $".zipper-1616-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var zipPath = Path.Combine(workDir, "RACE_PROD.zip");
            const string marker = "COMPETING-WRITER-ZIP-BYTES";

            var inner = new ProductionFileMaterializer();
            var racing = new RacingZipMaterializer(inner, zipPath, marker);

            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    FileCount = 1,
                    FileType = "pdf",
                    OutputPath = workDir,
                },
                Bates = new BatesNumberConfig
                {
                    Prefix = "RACE",
                    Start = 1,
                    Digits = 6,
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                    ProductionZip = true,
                    ProductionId = "RACE_PROD",
                },
            };

            await Assert.ThrowsAnyAsync<Exception>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, racing, new HashComputer(), CancellationToken.None));

            Assert.True(File.Exists(zipPath));
            Assert.Equal(marker, await File.ReadAllTextAsync(zipPath));
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                Directory.Delete(workDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ZipArchiveSink_PreExistingSidecarLoadFile_ThrowsAndPreservesOriginalBytes()
    {
        var zipPath = Path.Combine(this.TempDir, "archive_collision.zip");
        var datPath = Path.Combine(this.TempDir, "archive_collision.dat");
        const string marker = "PREEXISTING-DAT-MARKER";
        await File.WriteAllTextAsync(datPath, marker);

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 1,
                FileType = "pdf",
                OutputPath = this.TempDir,


            },
        };

        var channel = Channel.CreateUnbounded<FileData>();
        channel.Writer.Complete();

        var sink = new ZipArchiveSink();
        await Assert.ThrowsAsync<IOException>(() =>
            sink.CreateArchiveAsync(zipPath, "archive_collision.dat", datPath, request, channel.Reader));

        Assert.True(File.Exists(datPath));
        Assert.Equal(marker, await File.ReadAllTextAsync(datPath));
    }

    private sealed class RacingZipMaterializer(ProductionFileMaterializer inner, string raceZipPath, string marker) : IFileMaterializer
    {
        public bool ShouldValidate => inner.ShouldValidate;
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => inner.CreateDirectoryAsync(path, cancellationToken);
        public Task WriteBytesAsync(string path, byte[] content, CancellationToken cancellationToken = default) => inner.WriteBytesAsync(path, content, cancellationToken);
        public Task WriteTextAsync(string path, string text, Encoding encoding, CancellationToken cancellationToken = default) => inner.WriteTextAsync(path, text, encoding, cancellationToken);
        public Stream OpenWriteStream(string path) => inner.OpenWriteStream(path);
        public void AddFileData(FileData data) => inner.AddFileData(data);
        public Task WriteChildAttachmentAsync(string childNativePath, (string filename, byte[] content) attach, CancellationToken cancellationToken = default) => inner.WriteChildAttachmentAsync(childNativePath, attach, cancellationToken);
        public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteDirectoryAsync(path, cancellationToken);
        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteFileAsync(path, cancellationToken);
        public Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken = default) => inner.DirectoryExistsAsync(path, cancellationToken);
        public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) => inner.FileExistsAsync(path, cancellationToken);

        public async Task CreateZipAsync(string sourceDir, string zipPath, ZipCompressionMethod method, CancellationToken cancellationToken = default)
        {
            if (string.Equals(zipPath, raceZipPath, StringComparison.OrdinalIgnoreCase) && !File.Exists(raceZipPath))
            {
                await File.WriteAllTextAsync(raceZipPath, marker, cancellationToken);
            }

            await inner.CreateZipAsync(sourceDir, zipPath, method, cancellationToken);
        }
    }
}
