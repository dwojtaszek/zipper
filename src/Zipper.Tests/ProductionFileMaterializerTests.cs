using System.IO.Compression;
using Xunit;

namespace Zipper.Tests;

/// <summary>
/// Guards output parity, deterministic ordering, streaming fallback, and cancellation of
/// <see cref="ProductionFileMaterializer.CreateZipAsync(string, string, Config.ZipCompressionMethod, CancellationToken)"/>.
/// </summary>
public class ProductionFileMaterializerTests
{
    [Fact]
    public async Task CreateZipAsync_WithNestedFilesAndFixedTimestamps_ProducesDeterministicSortedArchiveMatchingLegacyEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZipBytesParity_" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "PROD_SET");
        Directory.CreateDirectory(Path.Combine(sourceDir, "NATIVES"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "IMAGES", "VOL001"));
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "_manifest.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "NATIVES", "a.pdf"), "AAA");
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "NATIVES", "b.pdf"), "BBB");
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "IMAGES", "VOL001", "c.tif"), "CCC");

        // Fixed timestamps keep the comparison deterministic: entry times are the only
        // per-run variable in the archive bytes once file contents are fixed.
        var fixedTime = new DateTime(2024, 5, 5, 12, 34, 56, DateTimeKind.Utc);
        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, fixedTime);
        }

        try
        {
            var legacyZip = Path.Combine(root, "legacy.zip");
            var materializerZip1 = Path.Combine(root, "materializer1.zip");
            var materializerZip2 = Path.Combine(root, "materializer2.zip");

            ZipFile.CreateFromDirectory(sourceDir, legacyZip, CompressionLevel.Optimal, true);
            await new ProductionFileMaterializer().CreateZipAsync(
                sourceDir,
                materializerZip1,
                Config.ZipCompressionMethod.Deflate,
                CancellationToken.None);
            await new ProductionFileMaterializer().CreateZipAsync(
                sourceDir,
                materializerZip2,
                Config.ZipCompressionMethod.Deflate,
                CancellationToken.None);

            // Deterministic byte-for-byte repeatability across runs.
            Assert.Equal(await File.ReadAllBytesAsync(materializerZip1), await File.ReadAllBytesAsync(materializerZip2));

            // Deterministic sorted entry order matching the full legacy entry set.
            var materializerEntries = ReadEntryNames(materializerZip1);
            var expectedSorted = ReadEntryNames(legacyZip).OrderBy(static n => n, StringComparer.Ordinal).ToList();
            Assert.Equal(expectedSorted, materializerEntries);

            TestHelpers.ZipAssert.AssertValidZip(materializerZip1, expectedCount: expectedSorted.Count);
            using var legacyArchive = ZipFile.OpenRead(legacyZip);
            using var materializerArchive = ZipFile.OpenRead(materializerZip1);
            foreach (var name in expectedSorted)
            {
                var legacyEntry = Assert.IsType<ZipArchiveEntry>(legacyArchive.GetEntry(name));
                var materializerEntry = Assert.IsType<ZipArchiveEntry>(materializerArchive.GetEntry(name));
                Assert.Equal(legacyEntry.LastWriteTime.DateTime, materializerEntry.LastWriteTime.DateTime);
                Assert.Equal(legacyEntry.Length, materializerEntry.Length);
                Assert.Equal(legacyEntry.Crc32, materializerEntry.Crc32);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task CreateZipAsync_WithEmptyDirectories_ProducesSameEntryNamesAsZipFileCreateFromDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZipEntryParity_" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "PROD_SET");
        Directory.CreateDirectory(Path.Combine(sourceDir, "NATIVES"));
        Directory.CreateDirectory(Path.Combine(sourceDir, "EMPTY_SUB"));
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "NATIVES", "a.pdf"), "AAA");
        var emptyRoot = Path.Combine(root, "EMPTY_ROOT");
        Directory.CreateDirectory(emptyRoot);

        try
        {
            var legacyZip = Path.Combine(root, "legacy.zip");
            var materializerZip = Path.Combine(root, "materializer.zip");
            var legacyEmptyZip = Path.Combine(root, "legacy_empty.zip");
            var materializerEmptyZip = Path.Combine(root, "materializer_empty.zip");

            ZipFile.CreateFromDirectory(sourceDir, legacyZip, CompressionLevel.Optimal, true);
            await new ProductionFileMaterializer().CreateZipAsync(
                sourceDir,
                materializerZip,
                Config.ZipCompressionMethod.Deflate,
                CancellationToken.None);

            ZipFile.CreateFromDirectory(emptyRoot, legacyEmptyZip, CompressionLevel.Optimal, true);
            await new ProductionFileMaterializer().CreateZipAsync(
                emptyRoot,
                materializerEmptyZip,
                Config.ZipCompressionMethod.Deflate,
                CancellationToken.None);

            Assert.Equal(
                ReadEntryNames(legacyZip).OrderBy(static n => n, StringComparer.Ordinal).ToList(),
                ReadEntryNames(materializerZip));
            Assert.Equal(ReadEntryNames(legacyEmptyZip), ReadEntryNames(materializerEmptyZip));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void ShouldValidate_Always_ReturnsTrue()
    {
        // The filesystem-backed materializer owns Production Set artifacts, so
        // post-generation validation must run for it.
        var materializer = new ProductionFileMaterializer();

        Assert.True(materializer.ShouldValidate);
    }

    [Theory]
    [InlineData(Config.ZipCompressionMethod.Deflate)]
    [InlineData(Config.ZipCompressionMethod.Store)]
    [InlineData(Config.ZipCompressionMethod.BZip2)]
    public async Task CreateZipAsync_EdiscoveryProductionSet_MatchesStreamingHashAndIndependentReader(Config.ZipCompressionMethod method)
    {
        var root = Path.Combine(Path.GetTempPath(), "ZipProdEdiscovery_" + Guid.NewGuid().ToString("N"));
        var prodDir = Path.Combine(root, "PRODUCTION_001");
        var zipPath = Path.Combine(root, "PRODUCTION_001.zip");

        try
        {
            Directory.CreateDirectory(Path.Combine(prodDir, "DATA"));
            Directory.CreateDirectory(Path.Combine(prodDir, "NATIVES", "VOL001"));
            Directory.CreateDirectory(Path.Combine(prodDir, "NATIVES", "VOL002"));
            Directory.CreateDirectory(Path.Combine(prodDir, "IMAGES", "VOL001"));
            Directory.CreateDirectory(Path.Combine(prodDir, "IMAGES", "VOL002"));
            Directory.CreateDirectory(Path.Combine(prodDir, "TEXT", "VOL001"));
            Directory.CreateDirectory(Path.Combine(prodDir, "TEXT", "VOL002"));

            await File.WriteAllTextAsync(Path.Combine(prodDir, "_manifest.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "_validation_report.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "DATA", "loadfile.dat"), "header");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "DATA", "loadfile.opt"), "opt");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "NATIVES", "VOL001", "PROD0001.pdf"), "PDF-BYTES");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "NATIVES", "VOL002", "PROD0002.docx"), "DOCX-BYTES");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "IMAGES", "VOL001", "PROD0001.tif"), "TIF1");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "IMAGES", "VOL002", "PROD0002.tif"), "TIF2");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "TEXT", "VOL001", "PROD0001.txt"), "TXT1");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "TEXT", "VOL002", "PROD0002.txt"), "TXT2");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "TEXT", "VOL001", "EMPTY.txt"), string.Empty);

            var timestamp = new DateTime(2024, 5, 5, 12, 34, 56, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(prodDir, "_manifest.json"), timestamp);
            File.SetLastWriteTimeUtc(Path.Combine(prodDir, "DATA", "loadfile.dat"), timestamp.AddDays(1));

            await new ProductionFileMaterializer().CreateZipAsync(
                prodDir,
                zipPath,
                method,
                CancellationToken.None);

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                Assert.Equal(timestamp.ToLocalTime(), Assert.IsType<ZipArchiveEntry>(zip.GetEntry("PRODUCTION_001/_manifest.json")).LastWriteTime.DateTime);
                Assert.Equal(timestamp.AddDays(1).ToLocalTime(), Assert.IsType<ZipArchiveEntry>(zip.GetEntry("PRODUCTION_001/DATA/loadfile.dat")).LastWriteTime.DateTime);
            }

            // Reuses ZipAssert independent reader and streaming integrity assertions
            TestHelpers.ZipAssert.AssertProductionZipMatchesDisk(zipPath, prodDir, method);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Theory]
    [InlineData(Config.ZipCompressionMethod.Deflate64)]
    [InlineData((Config.ZipCompressionMethod)999)]
    public async Task CreateZipAsync_WithUnsupportedCompressionMethod_ThrowsArgumentOutOfRangeException(
        Config.ZipCompressionMethod method)
    {
        var root = Path.Combine(Path.GetTempPath(), "ZipUnsupported_" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "PROD_SET");
        var zipPath = Path.Combine(root, "PROD_SET.zip");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "_manifest.json"), "{}");

        try
        {
            var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                new ProductionFileMaterializer().CreateZipAsync(
                    sourceDir,
                    zipPath,
                    method,
                    CancellationToken.None));

            Assert.Equal("method", ex.ParamName);
            Assert.Contains("Unsupported compression method", ex.Message);
            Assert.False(File.Exists(zipPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Theory]
    [InlineData(Config.ZipCompressionMethod.Deflate)]
    [InlineData(Config.ZipCompressionMethod.Store)]
    [InlineData(Config.ZipCompressionMethod.BZip2)]
    public async Task CreateZipCore_WithLargeFileAbovePrecompressThreshold_StreamsValidEntriesInSortedOrder(
        Config.ZipCompressionMethod method)
    {
        var root = Path.Combine(Path.GetTempPath(), "ZipLargeStream_" + Guid.NewGuid().ToString("N"));
        var prodDir = Path.Combine(root, "PROD_LARGE");
        var zipPath = Path.Combine(root, "PROD_LARGE.zip");

        try
        {
            Directory.CreateDirectory(Path.Combine(prodDir, "DATA"));
            Directory.CreateDirectory(Path.Combine(prodDir, "NATIVES"));
            await File.WriteAllTextAsync(Path.Combine(prodDir, "_manifest.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "DATA", "loadfile.dat"), "header");
            await File.WriteAllTextAsync(Path.Combine(prodDir, "NATIVES", "01_small.txt"), "small-before");

            var largeBytes = new byte[128 * 1024];
            new Random(12345).NextBytes(largeBytes);
            var largePath = Path.Combine(prodDir, "NATIVES", "02_large.bin");
            await File.WriteAllBytesAsync(largePath, largeBytes);
            var largeTime = new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(largePath, largeTime);

            await File.WriteAllTextAsync(Path.Combine(prodDir, "NATIVES", "03_small.txt"), "small-after");

            // Use a 4 KiB threshold so 02_large.bin exercises the streaming fallback while small files use parallel precompression.
            ProductionFileMaterializer.CreateZipCore(prodDir, zipPath, method, maxPrecompressFileBytes: 4096, CancellationToken.None);

            var entryNames = ReadEntryNames(zipPath);
            Assert.Equal(entryNames.OrderBy(static n => n, StringComparer.Ordinal).ToList(), entryNames);

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var largeEntry = Assert.IsType<ZipArchiveEntry>(zip.GetEntry("PROD_LARGE/NATIVES/02_large.bin"));
                Assert.Equal(largeTime.ToLocalTime(), largeEntry.LastWriteTime.DateTime);
            }

            TestHelpers.ZipAssert.AssertProductionZipMatchesDisk(zipPath, prodDir, method);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Theory]
    [InlineData(Config.ZipCompressionMethod.Deflate)]
    [InlineData(Config.ZipCompressionMethod.Store)]
    [InlineData(Config.ZipCompressionMethod.BZip2)]
    public async Task CreateZipAsync_WithEmptyDirectory_CreatesValidArchiveForAllMethods(
        Config.ZipCompressionMethod method)
    {
        var root = Path.Combine(Path.GetTempPath(), "ZipEmptyDir_" + Guid.NewGuid().ToString("N"));
        var emptyDir = Path.Combine(root, "EMPTY_PROD");
        var zipPath = Path.Combine(root, "EMPTY_PROD.zip");
        Directory.CreateDirectory(emptyDir);

        try
        {
            await new ProductionFileMaterializer().CreateZipAsync(emptyDir, zipPath, method, CancellationToken.None);

            TestHelpers.ZipAssert.AssertValidZip(zipPath, expectedCount: 1);
            Assert.Equal(["EMPTY_PROD/"], ReadEntryNames(zipPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task CreateZipAsync_WhenCancelledMidRun_ThrowsOperationCanceledAndDeletesPartialZip()
    {
        var root = Path.Combine(Path.GetTempPath(), "ZipCancelMid_" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "PROD_CANCEL");
        var zipPath = Path.Combine(root, "PROD_CANCEL.zip");
        Directory.CreateDirectory(sourceDir);

        try
        {
            for (int i = 0; i < 64; i++)
            {
                await File.WriteAllBytesAsync(Path.Combine(sourceDir, $"doc_{i:D3}.bin"), new byte[1024]);
            }

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new ProductionFileMaterializer().CreateZipAsync(
                    sourceDir,
                    zipPath,
                    Config.ZipCompressionMethod.Deflate,
                    cts.Token));

            Assert.False(File.Exists(zipPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    private static IReadOnlyList<string> ReadEntryNames(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        return archive.Entries.Select(e => e.FullName).ToList();
    }
}
