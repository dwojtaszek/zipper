using System.Text.Json;
using Xunit;

using Zipper.Config;
using Zipper.Tests.TestHelpers;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ProductionSetTests : WorkingDirectoryTestBase
{
    private readonly string testOutputPath;

    public ProductionSetTests()
    {
        this.testOutputPath = this.TempDir;
    }

    // === CLI Validation Tests ===
    [Fact]
    public void ProductionSet_RequiresBatesPrefix()
    {
        var args = new[] { "--production-set", "--count", "10", "--output-path", this.testOutputPath };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void ProductionSet_ConflictsWithLoadfileOnly()
    {
        var args = new[] { "--production-set", "--loadfile-only", "--count", "10", "--output-path", this.testOutputPath, "--bates-prefix", "TEST" };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void ProductionZip_RequiresProductionSet()
    {
        var args = new[] { "--production-zip", "--count", "10", "--output-path", this.testOutputPath, "--type", "pdf", "--bates-prefix", "TEST" };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void VolumeSize_RequiresProductionSet()
    {
        var args = new[] { "--volume-size", "100", "--count", "10", "--output-path", this.testOutputPath, "--type", "pdf", "--bates-prefix", "TEST" };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void ProductionSet_ValidArgs_ParsesCorrectly()
    {
        var args = new[]
        {
            "--production-set", "--count", "50", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD", "--bates-start", "1", "--bates-digits", "6",
            "--volume-size", "25", "--type", "pdf",
        };
        var request = Cli.Pipeline.Build(args);

        Assert.NotNull(request);
        Assert.True(request.Production.ProductionSet);
        Assert.Equal(50L, request.Output.FileCount);
        Assert.Equal("PROD", request.Bates!.Prefix);
        Assert.Equal(6, request.Bates.Digits);
        Assert.Equal(25, request.Production.VolumeSize);
    }

    [Fact]
    public void ProductionSet_DefaultVolumeSize_Is5000()
    {
        var args = new[]
        {
            "--production-set", "--count", "10", "--output-path", this.testOutputPath,
            "--bates-prefix", "TEST", "--type", "pdf",
        };
        var request = Cli.Pipeline.Build(args);

        Assert.NotNull(request);
        Assert.Equal(5000, request.Production.VolumeSize);
    }

    [Fact]
    public void ProductionSet_DefaultFileType_IsPdf()
    {
        var args = new[]
        {
            "--production-set", "--count", "10", "--output-path", this.testOutputPath,
            "--bates-prefix", "TEST",
        };
        var request = Cli.Pipeline.Build(args);

        Assert.NotNull(request);
        Assert.Equal("pdf", request.Output.FileType);
    }

    [Fact]
    public async Task ProductionSet_WithBatesPageSuffix_NamesEverySingleDocumentImageWithPageSuffix()
    {
        var args = new[]
        {
            "--production-set", "--count", "3", "--output-path", this.testOutputPath,
            "--bates-prefix", "PSX", "--bates-page-suffix", "--type", "pdf",
        };
        var request = Cli.Pipeline.Build(args);
        Assert.NotNull(request);

        var result = await ProductionSetGenerator.GenerateAsync(request!);

        var images = Directory.GetFiles(Path.Combine(result.ProductionPath, "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.Equal(3, images.Length);
        Assert.All(images, path => Assert.Matches(@"^PSX\d{8}_001\.tif$", Path.GetFileName(path)));
    }

    [Fact]
    public async Task ProductionSet_WithoutBatesPageSuffix_NamesSingleDocumentImageWithoutPageSuffix()
    {
        var args = new[]
        {
            "--production-set", "--count", "3", "--output-path", this.testOutputPath,
            "--bates-prefix", "PSX", "--type", "pdf",
        };
        var request = Cli.Pipeline.Build(args);
        Assert.NotNull(request);

        var result = await ProductionSetGenerator.GenerateAsync(request!);

        var images = Directory.GetFiles(Path.Combine(result.ProductionPath, "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.Equal(3, images.Length);
        Assert.All(images, path => Assert.Matches(@"^PSX\d{8}\.tif$", Path.GetFileName(path)));
    }

    // === End-to-End Generation Tests ===
    [Fact]
    public async Task ProductionSet_GeneratesDirectoryStructure()
    {
        var request = this.CreateTestRequest(count: 5);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // Verify directory structure
        Assert.True(Directory.Exists(Path.Combine(result.ProductionPath, "DATA")));
        Assert.True(Directory.Exists(Path.Combine(result.ProductionPath, "NATIVES")));
        Assert.True(Directory.Exists(Path.Combine(result.ProductionPath, "TEXT")));
        Assert.True(Directory.Exists(Path.Combine(result.ProductionPath, "IMAGES")));
    }

    [Fact]
    public async Task ProductionSet_CreatesCorrectFileCount()
    {
        var request = this.CreateTestRequest(count: 10);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.*", SearchOption.AllDirectories);
        var textFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "TEXT"), "*.*", SearchOption.AllDirectories);
        var imageFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "IMAGES"), "*.*", SearchOption.AllDirectories);

        Assert.Equal(10, nativeFiles.Length);
        Assert.Equal(10, textFiles.Length);
        Assert.Equal(10, imageFiles.Length);
    }

    [Fact]
    public async Task ProductionSet_BatesNumberingIsCorrect()
    {
        var request = this.CreateTestRequest(count: 3, batesPrefix: "DOC", batesStart: 1, batesDigits: 6);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.*", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal("DOC000001", nativeFiles[0]);
        Assert.Equal("DOC000002", nativeFiles[1]);
        Assert.Equal("DOC000003", nativeFiles[2]);
    }

    [Fact]
    public async Task ProductionSet_VolumeSubfoldersCreated()
    {
        var request = this.CreateTestRequest(count: 10, volumeSize: 3);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // 10 docs / 3 per volume = 4 volumes
        Assert.Equal(4, result.VolumeCount);

        var volDirs = Directory.GetDirectories(Path.Combine(result.ProductionPath, "NATIVES"));
        Assert.Equal(4, volDirs.Length);
        Assert.Contains(volDirs, d => string.Equals(Path.GetFileName(d), "VOL001", StringComparison.Ordinal));
        Assert.Contains(volDirs, d => Path.GetFileName(d) == "VOL004");
    }

    [Fact]
    public async Task ProductionSet_DatLoadFileIsValid()
    {
        var request = this.CreateTestRequest(count: 5);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datContent = await File.ReadAllLinesAsync(result.DatFilePath);

        // Header + 5 data rows
        Assert.Equal(6, datContent.Length);

        // Header should contain expected columns
        var header = datContent[0];
        Assert.Contains("DOCID", header, StringComparison.Ordinal);
        Assert.Contains("BATES_NUMBER", header, StringComparison.Ordinal);
        Assert.Contains("NATIVE_PATH", header, StringComparison.Ordinal);
        Assert.Contains("IMAGE_PATH", header, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionSet_OptLoadFileIsValid()
    {
        var request = this.CreateTestRequest(count: 5);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var optContent = await File.ReadAllLinesAsync(result.OptFilePath);

        // 5 data rows (no header in OPT)
        Assert.Equal(5, optContent.Length);

        // Each line should contain the Bates number
        Assert.StartsWith("TEST", optContent[0], StringComparison.Ordinal);
        Assert.Contains(".tif", optContent[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionSet_ManifestJsonIsValid()
    {
        var request = this.CreateTestRequest(count: 8, volumeSize: 5);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var json = await File.ReadAllTextAsync(result.ManifestPath);
        var manifest = JsonSerializer.Deserialize<JsonElement>(json);

        Assert.Equal(8, manifest.GetProperty("nativeFileCount").GetInt64());
        Assert.Equal(2, manifest.GetProperty("volumeCount").GetInt32());
        Assert.Equal(5, manifest.GetProperty("volumeSize").GetInt32());
        Assert.Equal("TEST", manifest.GetProperty("batesRange").GetProperty("prefix").GetString());
        Assert.Equal("DATA", manifest.GetProperty("directories").GetProperty("data").GetString());
    }

    [Fact]
    public async Task ProductionSet_WithZip_CreatesArchive()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { ProductionZip = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        Assert.NotNull(result.ZipFilePath);
        ZipAssert.AssertValidZip(result.ZipFilePath);
        Assert.True(new FileInfo(result.ZipFilePath).Length > 0);
    }

    [Theory]
    [InlineData(ZipCompressionMethod.Store)]
    [InlineData(ZipCompressionMethod.Deflate)]
    public async Task ProductionSet_WithZip_MultiVolumeWithFamiliesAndText_MatchesDiskTreeAndCompressionMethod(ZipCompressionMethod method)
    {
        var request = this.CreateTestRequest(count: 4, volumeSize: 2, fileType: "eml");
        request.Output = request.Output with { WithText = true, CompressionMethod = method };
        request.Production = request.Production with { ProductionZip = true };

        var result = await ProductionSetGenerator.GenerateAsync(request);

        Assert.NotNull(result.ZipFilePath);
        Assert.NotNull(result.ProductionPath);
        ZipAssert.AssertProductionZipMatchesDisk(result.ZipFilePath, result.ProductionPath, method);
    }

    [Fact]
    public async Task ProductionSet_WithoutZip_NoArchive()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { ProductionZip = false };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        Assert.Null(result.ZipFilePath);
    }

    [Fact]
    public async Task ProductionSet_WithSeed_IsReproducible()
    {
        var request1 = this.CreateTestRequest(count: 5, seed: 42);
        var result1 = await ProductionSetGenerator.GenerateAsync(request1);
        var dat1 = await File.ReadAllTextAsync(result1.DatFilePath);

        if (Directory.Exists(result1.ProductionPath))
        {
            Directory.Delete(result1.ProductionPath, true);
        }

        var request2 = this.CreateTestRequest(count: 5, seed: 42);
        var result2 = await ProductionSetGenerator.GenerateAsync(request2);
        var dat2 = await File.ReadAllTextAsync(result2.DatFilePath);

        Assert.Equal(dat1, dat2);
    }

    // === Integration Test via CLI ===
    [Fact]
    public async Task ProductionSet_FullCLI_EndToEnd()
    {
        var args = new[]
        {
            "--production-set", "--count", "5", "--output-path", this.testOutputPath,
            "--bates-prefix", "E2E", "--type", "pdf", "--seed", "99",
        };

        var (exitCode, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(0, exitCode);

        // Find the production directory
        var prodDirs = Directory.GetDirectories(this.testOutputPath, "PRODUCTION_*");
        Assert.Single(prodDirs);

        // Verify structure
        Assert.True(Directory.Exists(Path.Combine(prodDirs[0], "DATA")));
        Assert.True(Directory.Exists(Path.Combine(prodDirs[0], "NATIVES")));
        Assert.True(File.Exists(Path.Combine(prodDirs[0], "DATA", "loadfile.dat")));
        Assert.True(File.Exists(Path.Combine(prodDirs[0], "DATA", "loadfile.opt")));
        Assert.True(File.Exists(Path.Combine(prodDirs[0], "_manifest.json")));
    }

    // === C3: EML files in production sets (regression) ===
    [Fact]
    public async Task ProductionSet_WithEml_CreatesNonZeroNativeFiles()
    {
        // C3 regression: EML files in production sets were zero-byte because
        // PlaceholderFiles.GetContent("eml") returns Array.Empty<byte>() and
        // no EML-specific generation branch existed.
        var request = this.CreateTestRequest(count: 5, fileType: "eml");
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.eml", SearchOption.AllDirectories);
        Assert.Equal(5, nativeFiles.Length);

        // Each native file should have non-zero content
        foreach (var file in nativeFiles)
        {
            var info = new FileInfo(file);
            Assert.True(info.Length > 0, $"EML native file {file} is zero bytes");
        }
    }

    [Fact]
    public async Task ProductionSet_WithEml_ContainsValidEmailHeaders()
    {
        // Verify EML content in production sets has valid email headers
        var request = this.CreateTestRequest(count: 3, fileType: "eml");
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.eml", SearchOption.AllDirectories);

        foreach (var file in nativeFiles)
        {
            var content = await File.ReadAllTextAsync(file);
            Assert.Contains("From:", content, StringComparison.Ordinal);
            Assert.Contains("To:", content, StringComparison.Ordinal);
            Assert.Contains("Subject:", content, StringComparison.Ordinal);
            Assert.Contains("Date:", content, StringComparison.Ordinal);
        }
    }

    private FileGenerationRequest CreateTestRequest(
        int count = 10,
        string batesPrefix = "TEST",
        long batesStart = 1,
        int batesDigits = 8,
        int volumeSize = 5000,
        int? seed = null,
        string fileType = "pdf")
    {
        return new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = this.testOutputPath,
                FileCount = count,
                FileType = fileType,
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                VolumeSize = volumeSize,
            },
            Metadata = new MetadataConfig { Seed = seed },
            Bates = new BatesNumberConfig
            {
                Prefix = batesPrefix,
                Start = batesStart,
                Digits = batesDigits,
            },
        };
    }

    [Fact]
    public async Task ProductionSet_FileCountOne_CreatesSingleFile()
    {
        var request = this.CreateTestRequest(count: 1);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        Assert.Equal(1, result.TotalDocuments);
        Assert.Equal(1, result.VolumeCount);

        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.*", SearchOption.AllDirectories);
        Assert.Single(nativeFiles);
    }

    [Fact]
    public async Task ProductionSet_VolumeSizeOne_EveryFileInOwnVolume()
    {
        var request = this.CreateTestRequest(count: 5, volumeSize: 1);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        Assert.Equal(5, result.VolumeCount);

        var volDirs = Directory.GetDirectories(Path.Combine(result.ProductionPath, "NATIVES"));
        Assert.Equal(5, volDirs.Length);
    }

    [Fact]
    public async Task ProductionSet_VolumeSizeExceedsCount_SingleVolume()
    {
        var request = this.CreateTestRequest(count: 5, volumeSize: 100);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        Assert.Equal(1, result.VolumeCount);

        var volDirs = Directory.GetDirectories(Path.Combine(result.ProductionPath, "NATIVES"));
        Assert.Single(volDirs);
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("xlsx")]
    public async Task ProductionSet_WithOfficeTypes_CreatesNativeFiles(string fileType)
    {
        var request = this.CreateTestRequest(count: 3, fileType: fileType);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), $"*.{fileType}", SearchOption.AllDirectories);
        Assert.Equal(3, nativeFiles.Length);

        foreach (var file in nativeFiles)
        {
            var info = new FileInfo(file);
            Assert.True(info.Length > 0);
        }
    }

    [Fact]
    public async Task ProductionSet_WithTiff_CreatesNativeFiles()
    {
        var request = this.CreateTestRequest(count: 3, fileType: "tiff");
        request.Tiff = request.Tiff with { PageRange = (1, 5) };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.tiff", SearchOption.AllDirectories);
        Assert.Equal(3, nativeFiles.Length);

        foreach (var file in nativeFiles)
        {
            var info = new FileInfo(file);
            Assert.True(info.Length > 0);
        }
    }

    [Fact]
    public async Task ProductionSet_WithCustomEncoding_ProducesValidDat()
    {
        var request = this.CreateTestRequest(count: 3);
        request.LoadFile = request.LoadFile with { Encoding = "UTF-16" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datContent = await File.ReadAllTextAsync(result.DatFilePath, System.Text.Encoding.Unicode);
        Assert.Contains("DOCID", datContent, StringComparison.Ordinal);
        Assert.Equal(4, datContent.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task ProductionSet_AuditFile_TotalRecordsEqualsFileCount()
    {
        const int fileCount = 6;
        var request = this.CreateTestRequest(count: fileCount);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datPropsPath = Path.Combine(result.ProductionPath, "DATA", "loadfile_properties.json");
        Assert.True(File.Exists(datPropsPath));
        var json = await File.ReadAllTextAsync(datPropsPath);
        var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(fileCount, doc.RootElement.GetProperty("totalRecords").GetInt64());
    }

    [Fact]
    public async Task ProductionSet_WithEolLF_GeneratesLfDatAndOpt()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Delimiters = request.Delimiters with { EndOfLine = "LF" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datBytes = await File.ReadAllBytesAsync(result.DatFilePath);
        var datContent = System.Text.Encoding.UTF8.GetString(datBytes);
        Assert.Contains("\n", datContent, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", datContent, StringComparison.Ordinal);

        var optBytes = await File.ReadAllBytesAsync(result.OptFilePath);
        var optContent = System.Text.Encoding.UTF8.GetString(optBytes);
        Assert.Contains("\n", optContent, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", optContent, StringComparison.Ordinal);

        var datPropsPath = Path.Combine(result.ProductionPath, "DATA", "loadfile_properties.json");
        var datPropsJson = await File.ReadAllTextAsync(datPropsPath);
        var datDoc = JsonDocument.Parse(datPropsJson);
        Assert.Equal("LF", datDoc.RootElement.GetProperty("properties").GetProperty("lineEnding").GetString());

        var optPropsPath = Path.Combine(result.ProductionPath, "DATA", "loadfile.opt_properties.json");
        var optPropsJson = await File.ReadAllTextAsync(optPropsPath);
        var optDoc = JsonDocument.Parse(optPropsJson);
        Assert.Equal("LF", optDoc.RootElement.GetProperty("properties").GetProperty("lineEnding").GetString());
    }

    [Fact]
    public async Task ProductionSet_WithAttachments_ManifestCountsMatchFilesOnDisk()
    {
        var request = this.CreateTestRequest(count: 5);
        request.Output = request.Output with { FileType = "eml" };
        request.Metadata = request.Metadata with { WithFamilies = true, Seed = 42 };
        request.LoadFile = request.LoadFile with { AttachmentRate = 100 };

        var result = await ProductionSetGenerator.GenerateAsync(request);

        var nativesDir = Path.Combine(result.ProductionPath, "NATIVES");
        var filesOnDisk = Directory.GetFiles(nativesDir, "*.*", SearchOption.AllDirectories);
        long actualFilesCount = filesOnDisk.Length;

        var manifestPath = Path.Combine(result.ProductionPath, "_manifest.json");
        var manifestJson = await File.ReadAllTextAsync(manifestPath);
        var doc = JsonDocument.Parse(manifestJson);

        long manifestNativeCount = doc.RootElement.GetProperty("nativeFileCount").GetInt64();
        long parentCount = doc.RootElement.GetProperty("parentNativeFileCount").GetInt64();
        long attachmentCount = doc.RootElement.GetProperty("attachmentNativeFileCount").GetInt64();

        Assert.Equal(actualFilesCount, manifestNativeCount);
        Assert.Equal(5, parentCount);
        Assert.True(attachmentCount > 0);
        Assert.Equal(parentCount + attachmentCount, manifestNativeCount);
    }

    [SkippableFact]
    public async Task ProductionSet_OnFailure_CleansUpPartialOutput()
    {
        Skip.If(OperatingSystem.IsWindows(), "Directory permissions don't prevent file creation on Windows");

        var outputPath = Path.Combine(this.TempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outputPath);

        try
        {
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 500,
                    FileType = "pdf",
                },
                Production = new ProductionConfig { ProductionSet = true, VolumeSize = 100 },
                Bates = new BatesNumberConfig { Prefix = "FAIL", Start = 1, Digits = 8 },
            };

            // Start the generation task in the background
            var generateTask = ProductionSetGenerator.GenerateAsync(request);

            // Poll until the production directory and VOL002 are created.
            // Coverage collection can delay directory setup well past 10s.
            string? productionDir = null;
            var vol2Deleted = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 60000)
            {
                var dirs = Directory.GetDirectories(outputPath, "PRODUCTION_*");
                if (dirs.Length > 0)
                {
                    productionDir = dirs[0];
                    var vol2TextPath = Path.Combine(productionDir, "TEXT", "VOL002");
                    if (Directory.Exists(vol2TextPath))
                    {
                        // Delete a future volume directory before the generator reaches it.
                        // Since the generator processes VOL001 first, VOL002 is currently empty
                        // and can be deleted safely without race conditions.
                        // When the generator reaches VOL002, it will throw DirectoryNotFoundException.
                        Directory.Delete(vol2TextPath, true);
                        vol2Deleted = true;
                        break;
                    }
                }

                await Task.Delay(1);
            }

            // We must have found the production directory
            Assert.NotNull(productionDir);
            Assert.True(vol2Deleted, "Test did not induce the intended VOL002 deletion failure.");

            // The generation task should now fail mid-write (when it tries to write to VOL002)
            await Assert.ThrowsAnyAsync<System.IO.DirectoryNotFoundException>(() => generateTask);

            // Verify: no PRODUCTION_* directory should remain
            var productionDirs = Directory.GetDirectories(outputPath, "PRODUCTION_*");
            Assert.Empty(productionDirs);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                for (int i = 0; i < 3; i++)
                {
                    try
                    {
                        Directory.Delete(outputPath, true);
                        break;
                    }
                    catch (System.IO.IOException)
                    {
                        if (i == 2) throw;
                        await Task.Delay(100);
                    }
                }
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_OnRollingProductionFailure_LogsProductionIdContext()
    {
        // Output path is an existing file, so the first Rolling Production Set's
        // directory creation throws IOException inside the rolling loop.
        var outputFile = Path.Combine(this.TempDir, $"zipper_prod_ctx_{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(outputFile, "not a directory");
        try
        {
            var (_, errorOutput) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(async () =>
            {
                var request = new FileGenerationRequest
                {
                    Output = new OutputConfig
                    {
                        OutputPath = outputFile,
                        FileCount = 10,
                        FileType = "pdf",
                    },
                    Production = new ProductionConfig { ProductionSet = true, VolumeSize = 10, ProductionId = "PROD_A,PROD_B", RollingCount = 2 },
                    Bates = new BatesNumberConfig { Prefix = "CTX", Start = 1, Digits = 8 },
                };

                await Assert.ThrowsAnyAsync<IOException>(() => ProductionSetGenerator.GenerateAsync(request));
            });

            Assert.Contains("PROD_A", errorOutput, StringComparison.Ordinal);
            Assert.Contains("(1 of 2)", errorOutput, StringComparison.Ordinal);
            Assert.Contains("failed:", errorOutput, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(outputFile);
        }
    }

    [Fact]
    public async Task GenerateAsync_SourceDrivenOriginalsMode_MirrorsSourcePathsUnderOriginals()
    {
        var outputPath = Path.Combine(this.TempDir, $"zipper_prod_src_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputPath);
        try
        {
            var request = CreateSourceDrivenProductionRequest(outputPath, SourcePathMode.Originals);
            var result = await ProductionSetGenerator.GenerateAsync(request);
            var prodPath = result.ProductionPath;

            Assert.True(File.Exists(Path.Combine(prodPath, "ORIGINALS", "clients", "acme", "scan.pdf")));
            Assert.True(File.Exists(Path.Combine(prodPath, "ORIGINALS", "root.docx")));

            // Derived artifacts stay volume-rooted and Bates-named
            Assert.True(File.Exists(Path.Combine(prodPath, "TEXT", "VOL001", "SRC00000001.txt")));

            var dat = await File.ReadAllTextAsync(Path.Combine(prodPath, "DATA", "loadfile.dat"));
            Assert.Contains(@"ORIGINALS\clients\acme\scan.pdf", dat, StringComparison.Ordinal);

            // Production Set identity is the Bates Number (DOCID column); TEXT path stays volume-rooted
            Assert.Contains("SRC00000001", dat, StringComparison.Ordinal);
            Assert.Contains(@"TEXT\VOL001\SRC00000001.txt", dat, StringComparison.Ordinal);

            var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(prodPath, "_manifest.json")));
            Assert.Equal("ORIGINALS", manifest.RootElement.GetProperty("directories").GetProperty("originals").GetString());

            // Multi-type source sets report all participating File Types, not the first record's
            Assert.Equal("docx,pdf", manifest.RootElement.GetProperty("fileType").GetString());
        }
        finally
        {
            Directory.Delete(outputPath, true);
        }
    }

    [Fact]
    public async Task GenerateAsync_SourceDrivenPreserveMode_KeepsSourceSubdirsUnderVolume()
    {
        var outputPath = Path.Combine(this.TempDir, $"zipper_prod_src_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputPath);
        try
        {
            var request = CreateSourceDrivenProductionRequest(outputPath, SourcePathMode.PreserveSubdirs);
            var result = await ProductionSetGenerator.GenerateAsync(request);
            var prodPath = result.ProductionPath;

            Assert.True(File.Exists(Path.Combine(prodPath, "NATIVES", "VOL001", "clients", "acme", "SRC00000001.pdf")));
            Assert.True(File.Exists(Path.Combine(prodPath, "NATIVES", "VOL001", "SRC00000002.docx")));

            var dat = await File.ReadAllTextAsync(Path.Combine(prodPath, "DATA", "loadfile.dat"));
            Assert.Contains(@"NATIVES\VOL001\clients\acme\SRC00000001.pdf", dat, StringComparison.Ordinal);

            var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(prodPath, "_manifest.json")));
            Assert.False(manifest.RootElement.GetProperty("directories").TryGetProperty("originals", out _));
        }
        finally
        {
            Directory.Delete(outputPath, true);
        }
    }

    [Fact]
    public async Task GenerateAsync_SourceDrivenBatesMode_UsesStandardProductionLayout()
    {
        var outputPath = Path.Combine(this.TempDir, $"zipper_prod_src_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputPath);
        try
        {
            var request = CreateSourceDrivenProductionRequest(outputPath, SourcePathMode.Bates);
            var result = await ProductionSetGenerator.GenerateAsync(request);
            var prodPath = result.ProductionPath;

            Assert.True(File.Exists(Path.Combine(prodPath, "NATIVES", "VOL001", "SRC00000001.pdf")));
            Assert.True(File.Exists(Path.Combine(prodPath, "NATIVES", "VOL001", "SRC00000002.docx")));

            // Production Set identity is the Bates Number (DOCID column)
            var dat = await File.ReadAllTextAsync(Path.Combine(prodPath, "DATA", "loadfile.dat"));
            Assert.Contains("SRC00000001", dat, StringComparison.Ordinal);
            Assert.Contains(@"NATIVES\VOL001\SRC00000001.pdf", dat, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(outputPath, true);
        }
    }

    private static FileGenerationRequest CreateSourceDrivenProductionRequest(string outputPath, SourcePathMode mode)
    {
        return new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = outputPath,
                FileCount = 2,
                FileType = "pdf",
                SourceFileTypes = new List<string> { "docx", "pdf" },
            },
            Production = new ProductionConfig { ProductionSet = true, VolumeSize = 10, ProductionId = "CUSTPROD", SourcePathMode = mode },
            Bates = new BatesNumberConfig { Prefix = "SRC", Start = 1, Digits = 8 },
            SourceRecords = new List<Zipper.SourceInput.SourceRecord>
            {
                new() { RelativePath = "clients/acme/scan.pdf", FileType = "pdf" },
                new() { RelativePath = "root.docx", FileType = "docx" },
            },
        };
    }

    [Fact]
    public async Task GenerateAsync_WithMultiPageTiff_ShouldWritePageLevelImageFilesToDisk()
    {
        // Arrange
        var outputPath = Path.Combine(this.TempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outputPath);

        try
        {
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 1,
                    FileType = "tiff",
                },
                Production = new ProductionConfig { ProductionSet = true },
                Bates = new BatesNumberConfig { Prefix = "PLAN", Start = 1, Digits = 8 },
                Tiff = new TiffConfig { PageRange = (3, 3) }, // Multi-page TIFF (3 pages)
                LoadFile = new LoadFileConfig { Formats = new List<LoadFileFormat> { LoadFileFormat.Opt } }
            };

            // Act
            var result = await ProductionSetGenerator.GenerateAsync(request);

            // Assert
            var productionDir = Directory.GetDirectories(outputPath, "PRODUCTION_*").FirstOrDefault();
            Assert.NotNull(productionDir);

            // Multi-page page-suffixed image files should exist
            var image1 = Path.Combine(productionDir, "IMAGES", "VOL001", "PLAN00000001_001.tif");
            var image2 = Path.Combine(productionDir, "IMAGES", "VOL001", "PLAN00000001_002.tif");
            var image3 = Path.Combine(productionDir, "IMAGES", "VOL001", "PLAN00000001_003.tif");
            var baseImage = Path.Combine(productionDir, "IMAGES", "VOL001", "PLAN00000001.tif");

            Assert.True(File.Exists(image1));
            Assert.True(File.Exists(image2));
            Assert.True(File.Exists(image3));
            Assert.False(File.Exists(baseImage)); // Base image file should not be written when pages > 1
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_WithChaosModeWithoutCrossFormatOrNativeType_ThrowsInvalidOperationException()
    {
        var outputPath = Path.Combine(this.TempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 1,
                    FileType = "pdf",
                },
                Chaos = new ChaosConfig
                {
                    ChaosMode = true,
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                },
                Bates = new BatesNumberConfig
                {
                    Prefix = "PLAN",
                    Start = 1,
                    Digits = 8,
                },
                LoadfileOnly = false,
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ProductionSetGenerator.GenerateAsync(request));
            Assert.Equal(ChaosScenarios.GenerationChaosRequirement, exception.Message);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_DatColumnChaosOnProductionSet_DoesNotMutateDatLines()
    {
        // Arrange
        var request = this.CreateTestRequest(count: 5, batesPrefix: "ABC", batesDigits: 6);
        request.Chaos = new ChaosConfig
        {
            ChaosMode = true,
            ChaosAmount = "100%",
            ChaosTypes = "columns",
        };
        // Production Set emits DAT lines without a DAT chaos engine, so DAT-column chaos
        // never reaches them even when the request is Loadfile-Only eligible.
        request.LoadfileOnly = true;

        // Act
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // Assert
        var propertiesPath = Path.Combine(result.ProductionPath, "DATA", "loadfile_properties.json");
        Assert.True(File.Exists(propertiesPath));
        var json = await File.ReadAllTextAsync(propertiesPath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var chaosModeElement = doc.RootElement.GetProperty("chaosMode");

        // DAT-column chaos targets Load File line rendering, which Production Set does not use for DAT lines.
        Assert.Equal(0, chaosModeElement.GetProperty("totalAnomalies").GetInt32());
    }

    [Fact]
    public async Task GenerateAsync_WithEmailChaos_AuditsEmailAnomaliesOnEveryLoadFileAudit()
    {
        // Arrange
        var request = this.CreateTestRequest(count: 5, batesPrefix: "ABC", batesDigits: 6, fileType: "eml");
        request.Chaos = new ChaosConfig
        {
            ChaosMode = true,
            ChaosAmount = "100%",
            ChaosTypes = "encoded-word",
        };

        // Act
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // Assert: the DAT and OPT Audit Files both record the email anomalies.
        foreach (var auditName in new[] { "loadfile_properties.json", "loadfile.opt_properties.json" })
        {
            var json = await File.ReadAllTextAsync(Path.Combine(result.ProductionPath, "DATA", auditName));
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var chaosMode = doc.RootElement.GetProperty("chaosMode");

            Assert.Equal(5, chaosMode.GetProperty("totalAnomalies").GetInt32());
            Assert.All(
                chaosMode.GetProperty("injectedAnomalies").EnumerateArray(),
                anomaly => Assert.Equal("encoded-word", anomaly.GetProperty("errorType").GetString()));

            // The audit names each record by the Bates Number that its DAT DOCID carries.
            Assert.All(
                chaosMode.GetProperty("injectedAnomalies").EnumerateArray(),
                anomaly => Assert.Matches(@"^ABC\d{6}$", anomaly.GetProperty("recordID").GetString()!));
        }
    }

    [Fact]
    public void ProductionSet_RollingArgs_ParsesCorrectly()

    {
        var args = new[]
        {
            "--production-set", "--count", "10", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD",
            "--production-id", "PROD001",
            "--rolling-count", "3",
            "--rolling-bates-mode", "continuous"
        };
        var request = Cli.Pipeline.Build(args);

        Assert.NotNull(request);
        Assert.Equal("PROD001", request.Production.ProductionId);
        Assert.Equal(3, request.Production.RollingCount);
        Assert.Equal(RollingBatesMode.Continuous, request.Production.RollingBatesMode);
    }

    [Fact]
    public void ProductionSet_RollingCountNonPositive_FailsValidation()
    {
        var args = new[]
        {
            "--production-set", "--count", "10", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD",
            "--rolling-count", "0"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void ProductionSet_DuplicateProductionIds_FailsValidation()
    {
        var args = new[]
        {
            "--production-set", "--count", "10", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD",
            "--rolling-count", "2",
            "--production-id", "PROD001,PROD001"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void ProductionSet_RollingBatesModeInvalid_FailsValidation()
    {
        var args = new[]
        {
            "--production-set", "--count", "10", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD",
            "--rolling-bates-mode", "invalid"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void ProductionSet_ContinuousBatesOverlap_FailsValidation()
    {
        // If they specify multiple bates prefixes and starts that overlap in continuous mode
        var args = new[]
        {
            "--production-set", "--count", "10", "--output-path", this.testOutputPath,
            "--rolling-count", "2",
            "--bates-prefix", "PROD,PROD",
            "--bates-start", "1,5", // Range 1: 1..10 (size 10), Range 2: 5..14 (size 10) -> overlaps!
            "--production-id", "PROD001,PROD002"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public async Task ProductionSet_ContinuousBates_GeneratesSequentialRanges()
    {
        var args = new[]
        {
            "--production-set", "--count", "5", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD",
            "--bates-start", "1",
            "--production-id", "PROD001",
            "--rolling-count", "3",
            "--rolling-bates-mode", "continuous"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.NotNull(request);

        var result = await ProductionSetGenerator.GenerateAsync(request);
        Assert.NotNull(result);

        // Check directories exist
        var dir1 = Path.Combine(this.testOutputPath, "PROD001");
        var dir2 = Path.Combine(this.testOutputPath, "PROD002");
        var dir3 = Path.Combine(this.testOutputPath, "PROD003");
        Assert.True(Directory.Exists(dir1));
        Assert.True(Directory.Exists(dir2));
        Assert.True(Directory.Exists(dir3));

        // Check manifest metadata for Set 1
        var manifest1Path = Path.Combine(dir1, "_manifest.json");
        var json1 = await File.ReadAllTextAsync(manifest1Path);
        using var doc1 = JsonDocument.Parse(json1);
        Assert.Equal("PROD001", doc1.RootElement.GetProperty("productionId").GetString());
        Assert.Equal(1, doc1.RootElement.GetProperty("rollingSequenceNumber").GetInt32());
        Assert.Equal("PROD00000001", doc1.RootElement.GetProperty("batesNumberStart").GetString());
        Assert.Equal("PROD00000005", doc1.RootElement.GetProperty("batesNumberEnd").GetString());
        Assert.Equal("continuous", doc1.RootElement.GetProperty("batesRangeMode").GetString());

        // Check manifest metadata for Set 2
        var manifest2Path = Path.Combine(dir2, "_manifest.json");
        var json2 = await File.ReadAllTextAsync(manifest2Path);
        using var doc2 = JsonDocument.Parse(json2);
        Assert.Equal("PROD002", doc2.RootElement.GetProperty("productionId").GetString());
        Assert.Equal(2, doc2.RootElement.GetProperty("rollingSequenceNumber").GetInt32());
        Assert.Equal("PROD00000006", doc2.RootElement.GetProperty("batesNumberStart").GetString());
        Assert.Equal("PROD00000010", doc2.RootElement.GetProperty("batesNumberEnd").GetString());

        // Check manifest metadata for Set 3
        var manifest3Path = Path.Combine(dir3, "_manifest.json");
        var json3 = await File.ReadAllTextAsync(manifest3Path);
        using var doc3 = JsonDocument.Parse(json3);
        Assert.Equal("PROD003", doc3.RootElement.GetProperty("productionId").GetString());
        Assert.Equal(3, doc3.RootElement.GetProperty("rollingSequenceNumber").GetInt32());
        Assert.Equal("PROD00000011", doc3.RootElement.GetProperty("batesNumberStart").GetString());
        Assert.Equal("PROD00000015", doc3.RootElement.GetProperty("batesNumberEnd").GetString());

        // Check DAT, OPT, and Native Files agree for all 3 sets
        var sets = new[]
        {
            (Dir: dir1, Start: 1, End: 5),
            (Dir: dir2, Start: 6, End: 10),
            (Dir: dir3, Start: 11, End: 15),
        };

        foreach (var (dir, start, _) in sets)
        {
            var datLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.dat"));
            var optLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.opt"));
            Assert.Equal(6, datLines.Length); // header + 5 rows
            Assert.Equal(5, optLines.Length);

            var headers = Validation.ProductionSetPostValidator.ParseDatLine(datLines[0], '\x14', '\xfe');
            int docIdIdx = headers.IndexOf("DOCID");
            int batesIdx = headers.IndexOf("BATES_NUMBER");
            int nativeIdx = headers.IndexOf("NATIVE_PATH");

            for (int i = 0; i < 5; i++)
            {
                var expectedBates = $"PROD{start + i:D8}";
                var datRow = Validation.ProductionSetPostValidator.ParseDatLine(datLines[i + 1], '\x14', '\xfe');
                Assert.Equal(expectedBates, datRow[docIdIdx]);
                Assert.Equal(expectedBates, datRow[batesIdx]);
                Assert.Equal($@"NATIVES\VOL001\{expectedBates}.pdf", datRow[nativeIdx]);

                // Check native file on disk
                Assert.True(File.Exists(Path.Combine(dir, "NATIVES", "VOL001", $"{expectedBates}.pdf")));

                // Check OPT row
                var optRow = optLines[i].Split(',');
                Assert.Equal(expectedBates, optRow[0]);
                Assert.Equal($@"IMAGES\VOL001\{expectedBates}.tif", optRow[2]);
            }
        }
    }

    [Fact]
    public async Task ProductionSet_RestartBates_GeneratesRestartedRanges()
    {
        var args = new[]
        {
            "--production-set", "--count", "5", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD",
            "--bates-start", "1",
            "--production-id", "PROD001",
            "--rolling-count", "2",
            "--rolling-bates-mode", "restart"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.NotNull(request);

        var result = await ProductionSetGenerator.GenerateAsync(request);
        Assert.NotNull(result);

        // Check directories exist
        var dir1 = Path.Combine(this.testOutputPath, "PROD001");
        var dir2 = Path.Combine(this.testOutputPath, "PROD002");
        Assert.True(Directory.Exists(dir1));
        Assert.True(Directory.Exists(dir2));

        // Check manifest metadata for Set 1
        var manifest1Path = Path.Combine(dir1, "_manifest.json");
        var json1 = await File.ReadAllTextAsync(manifest1Path);
        using var doc1 = JsonDocument.Parse(json1);
        Assert.Equal("PROD001", doc1.RootElement.GetProperty("productionId").GetString());
        Assert.Equal("PROD00000001", doc1.RootElement.GetProperty("batesNumberStart").GetString());
        Assert.Equal("PROD00000005", doc1.RootElement.GetProperty("batesNumberEnd").GetString());
        Assert.Equal("restart", doc1.RootElement.GetProperty("batesRangeMode").GetString());

        // Check manifest metadata for Set 2
        var manifest2Path = Path.Combine(dir2, "_manifest.json");
        var json2 = await File.ReadAllTextAsync(manifest2Path);
        using var doc2 = JsonDocument.Parse(json2);
        Assert.Equal("PROD002", doc2.RootElement.GetProperty("productionId").GetString());
        Assert.Equal("PROD00000001", doc2.RootElement.GetProperty("batesNumberStart").GetString());
        Assert.Equal("PROD00000005", doc2.RootElement.GetProperty("batesNumberEnd").GetString());

        // Check DAT, OPT, and Native Files restart for both sets
        foreach (var dir in new[] { dir1, dir2 })
        {
            var datLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.dat"));
            var optLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.opt"));
            Assert.Equal(6, datLines.Length);
            Assert.Equal(5, optLines.Length);

            var headers = Validation.ProductionSetPostValidator.ParseDatLine(datLines[0], '\x14', '\xfe');
            int docIdIdx = headers.IndexOf("DOCID");
            int batesIdx = headers.IndexOf("BATES_NUMBER");
            int nativeIdx = headers.IndexOf("NATIVE_PATH");

            for (int i = 0; i < 5; i++)
            {
                var expectedBates = $"PROD{1 + i:D8}";
                var datRow = Validation.ProductionSetPostValidator.ParseDatLine(datLines[i + 1], '\x14', '\xfe');
                Assert.Equal(expectedBates, datRow[docIdIdx]);
                Assert.Equal(expectedBates, datRow[batesIdx]);
                Assert.Equal($@"NATIVES\VOL001\{expectedBates}.pdf", datRow[nativeIdx]);
                Assert.True(File.Exists(Path.Combine(dir, "NATIVES", "VOL001", $"{expectedBates}.pdf")));

                var optRow = optLines[i].Split(',');
                Assert.Equal(expectedBates, optRow[0]);
                Assert.Equal($@"IMAGES\VOL001\{expectedBates}.tif", optRow[2]);
            }
        }
    }

    [Fact]
    public async Task ProductionSet_ContinuousBates_WithFamilies_GeneratesSequentialRangesWithAttachments()
    {
        var args = new[]
        {
            "--production-set", "--count", "2", "--output-path", this.testOutputPath,
            "--bates-prefix", "FAM",
            "--bates-start", "1",
            "--production-id", "FAM001",
            "--rolling-count", "2",
            "--rolling-bates-mode", "continuous",
            "--type", "eml",
            "--with-families",
            "--seed", "42",
            "--attachment-rate", "100"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.NotNull(request);

        var result = await ProductionSetGenerator.GenerateAsync(request);
        Assert.NotNull(result);

        var dir1 = Path.Combine(this.testOutputPath, "FAM001");
        var dir2 = Path.Combine(this.testOutputPath, "FAM002");
        Assert.True(Directory.Exists(dir1));
        Assert.True(Directory.Exists(dir2));

        // Set 1 has parents FAM00000001, FAM00000002
        // Set 2 has parents FAM00000003, FAM00000004
        var expectedSetStarts = new[] { (Dir: dir1, ParentStart: 1), (Dir: dir2, ParentStart: 3) };

        foreach (var (dir, parentStart) in expectedSetStarts)
        {
            var datLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.dat"));
            var optLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.opt"));

            var headers = Validation.ProductionSetPostValidator.ParseDatLine(datLines[0], '\x14', '\xfe');
            int docIdIdx = headers.IndexOf("DOCID");
            int batesIdx = headers.IndexOf("BATES_NUMBER");
            int begAttachIdx = headers.IndexOf("BEGATTACH");
            int endAttachIdx = headers.IndexOf("ENDATTACH");
            int parentDocIdIdx = headers.IndexOf("PARENTDOCID");

            // 2 parents + 2 attachments = 4 rows (+ 1 header)
            Assert.Equal(5, datLines.Length);
            Assert.Equal(4, optLines.Length);

            for (int p = 0; p < 2; p++)
            {
                var expectedParentBates = $"FAM{parentStart + p:D8}";
                var expectedChildBates = $"{expectedParentBates}_A001";

                int parentRowIdx = (p * 2) + 1;
                int childRowIdx = (p * 2) + 2;

                var parentDatRow = Validation.ProductionSetPostValidator.ParseDatLine(datLines[parentRowIdx], '\x14', '\xfe');
                var childDatRow = Validation.ProductionSetPostValidator.ParseDatLine(datLines[childRowIdx], '\x14', '\xfe');

                // Parent assertions
                Assert.Equal(expectedParentBates, parentDatRow[docIdIdx]);
                Assert.Equal(expectedParentBates, parentDatRow[batesIdx]);
                Assert.Equal(expectedParentBates, parentDatRow[begAttachIdx]);
                Assert.Equal(expectedChildBates, parentDatRow[endAttachIdx]);
                Assert.Empty(parentDatRow[parentDocIdIdx]);

                // Child assertions
                Assert.Equal(expectedChildBates, childDatRow[docIdIdx]);
                Assert.Equal(expectedChildBates, childDatRow[batesIdx]);
                Assert.Equal(expectedParentBates, childDatRow[begAttachIdx]);
                Assert.Equal(expectedChildBates, childDatRow[endAttachIdx]);
                Assert.Equal(expectedParentBates, childDatRow[parentDocIdIdx]);

                // OPT assertions
                var parentOptRow = optLines[p * 2].Split(',');
                var childOptRow = optLines[(p * 2) + 1].Split(',');
                Assert.Equal(expectedParentBates, parentOptRow[0]);
                Assert.Equal(expectedChildBates, childOptRow[0]);
            }
        }
    }

    [Fact]
    public async Task ProductionSet_Rolling_CustomPrefixesAndStarts_GeneratesIndependentRanges()
    {
        var args = new[]
        {
            "--production-set", "--count", "3", "--output-path", this.testOutputPath,
            "--bates-prefix", "ALPHA,BETA",
            "--bates-start", "100,500",
            "--production-id", "SET001",
            "--rolling-count", "2"
        };
        var request = Cli.Pipeline.Build(args);
        Assert.NotNull(request);

        var result = await ProductionSetGenerator.GenerateAsync(request);
        Assert.NotNull(result);

        var dir1 = Path.Combine(this.testOutputPath, "SET001");
        var dir2 = Path.Combine(this.testOutputPath, "SET002");
        Assert.True(Directory.Exists(dir1));
        Assert.True(Directory.Exists(dir2));

        var expectedConfigs = new[]
        {
            (Dir: dir1, Prefix: "ALPHA", Start: 100),
            (Dir: dir2, Prefix: "BETA", Start: 500),
        };

        foreach (var (dir, prefix, start) in expectedConfigs)
        {
            var manifestPath = Path.Combine(dir, "_manifest.json");
            var json = await File.ReadAllTextAsync(manifestPath);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal($"{prefix}{start:D8}", doc.RootElement.GetProperty("batesNumberStart").GetString());
            Assert.Equal($"{prefix}{start + 2:D8}", doc.RootElement.GetProperty("batesNumberEnd").GetString());

            var datLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.dat"));
            var optLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.opt"));
            Assert.Equal(4, datLines.Length);
            Assert.Equal(3, optLines.Length);

            var headers = Validation.ProductionSetPostValidator.ParseDatLine(datLines[0], '\x14', '\xfe');
            int docIdIdx = headers.IndexOf("DOCID");
            int batesIdx = headers.IndexOf("BATES_NUMBER");
            int nativeIdx = headers.IndexOf("NATIVE_PATH");

            for (int i = 0; i < 3; i++)
            {
                var expectedBates = $"{prefix}{start + i:D8}";
                var datRow = Validation.ProductionSetPostValidator.ParseDatLine(datLines[i + 1], '\x14', '\xfe');
                Assert.Equal(expectedBates, datRow[docIdIdx]);
                Assert.Equal(expectedBates, datRow[batesIdx]);
                Assert.Equal($@"NATIVES\VOL001\{expectedBates}.pdf", datRow[nativeIdx]);
                Assert.True(File.Exists(Path.Combine(dir, "NATIVES", "VOL001", $"{expectedBates}.pdf")));

                var optRow = optLines[i].Split(',');
                Assert.Equal(expectedBates, optRow[0]);
                Assert.Equal($@"IMAGES\VOL001\{expectedBates}.tif", optRow[2]);
            }
        }
    }

    [Fact]
    public async Task ProductionSet_Rolling_SourceDriven_GeneratesSequentialRanges()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = this.testOutputPath,
                FileCount = 2,
                FileType = "pdf",
                SourceFileTypes = new List<string> { "docx", "pdf" },
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                VolumeSize = 10,
                ProductionId = "SRC001",
                RollingCount = 2,
                RollingBatesMode = RollingBatesMode.Continuous,
            },
            Bates = new BatesNumberConfig { Prefix = "SRC", Start = 10, Digits = 8 },
            SourceRecords = new List<Zipper.SourceInput.SourceRecord>
            {
                new() { RelativePath = "folder/first.pdf", FileType = "pdf" },
                new() { RelativePath = "folder/second.docx", FileType = "docx" },
            },
        };

        var result = await ProductionSetGenerator.GenerateAsync(request);
        Assert.NotNull(result);

        var dir1 = Path.Combine(this.testOutputPath, "SRC001");
        var dir2 = Path.Combine(this.testOutputPath, "SRC002");
        Assert.True(Directory.Exists(dir1));
        Assert.True(Directory.Exists(dir2));

        // Set 1: SRC00000010, SRC00000011
        // Set 2: SRC00000012, SRC00000013
        var sets = new[]
        {
            (Dir: dir1, Start: 10),
            (Dir: dir2, Start: 12),
        };

        foreach (var (dir, start) in sets)
        {
            var datLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.dat"));
            var optLines = await File.ReadAllLinesAsync(Path.Combine(dir, "DATA", "loadfile.opt"));
            Assert.Equal(3, datLines.Length);
            Assert.Equal(2, optLines.Length);

            var headers = Validation.ProductionSetPostValidator.ParseDatLine(datLines[0], '\x14', '\xfe');
            int docIdIdx = headers.IndexOf("DOCID");
            int batesIdx = headers.IndexOf("BATES_NUMBER");

            for (int i = 0; i < 2; i++)
            {
                var expectedBates = $"SRC{start + i:D8}";
                var datRow = Validation.ProductionSetPostValidator.ParseDatLine(datLines[i + 1], '\x14', '\xfe');
                Assert.Equal(expectedBates, datRow[docIdIdx]);
                Assert.Equal(expectedBates, datRow[batesIdx]);

                var optRow = optLines[i].Split(',');
                Assert.Equal(expectedBates, optRow[0]);
            }
        }
    }

    // === Redacted Production Tests ===

    [Fact]
    public void RedactedProduction_RequiresProductionSet()
    {
        var args = new[] { "--redacted-production", "--count", "10", "--output-path", this.testOutputPath, "--bates-prefix", "TEST" };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void RedactedProduction_ConflictsWithLoadfileOnly()
    {
        var args = new[] { "--redacted-production", "--production-set", "--loadfile-only", "--count", "10", "--output-path", this.testOutputPath, "--bates-prefix", "TEST" };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void RedactedProduction_WithInvalidPolicy_FailsValidation()
    {
        var args = new[] { "--redacted-production", "--production-set", "--withheld-native-policy", "invalid", "--count", "10", "--output-path", this.testOutputPath, "--bates-prefix", "TEST" };
        var request = Cli.Pipeline.Build(args);
        Assert.Null(request);
    }

    [Fact]
    public void RedactedProduction_ValidArgs_ParsesCorrectly()
    {
        var args = new[]
        {
            "--production-set", "--redacted-production", "--count", "10", "--output-path", this.testOutputPath,
            "--bates-prefix", "PROD", "--withheld-native-policy", "omit-native-path",
        };
        var request = Cli.Pipeline.Build(args);

        Assert.NotNull(request);
        Assert.True(request.Production.RedactedProduction);
        Assert.Equal("omit-native-path", request.Production.WithheldNativePolicy);
    }

    [Fact]
    public async Task RedactedProduction_CreatesRedactedDirectories()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        Assert.True(Directory.Exists(Path.Combine(result.ProductionPath, "REDACTED")));
        Assert.True(Directory.Exists(Path.Combine(result.ProductionPath, "REDACTED", "IMAGES")));
        Assert.True(Directory.Exists(Path.Combine(result.ProductionPath, "REDACTED", "TEXT")));
    }

    [Fact]
    public async Task RedactedProduction_CreatesRedactedImageFiles()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var redactedImages = Directory.GetFiles(Path.Combine(result.ProductionPath, "REDACTED", "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.Equal(3, redactedImages.Length);

        foreach (var file in redactedImages)
        {
            Assert.True(new FileInfo(file).Length > 0);
        }
    }

    [Fact]
    public async Task RedactedProduction_DatHeader_IncludesRedactedColumns()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datContent = await File.ReadAllTextAsync(result.DatFilePath);
        var headerLine = datContent.Split('\n')[0];
        Assert.Contains("REDACTED_IMAGE_PATH", headerLine, StringComparison.Ordinal);
        Assert.Contains("REDACTED_TEXT_PATH", headerLine, StringComparison.Ordinal);
        Assert.Contains("NATIVE_WITHHELD", headerLine, StringComparison.Ordinal);
        Assert.Contains("REDACTION_REASON", headerLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedactedProduction_WithWithheldPolicy_OmitsNativePath()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true, WithheldNativePolicy = "omit-native-path" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datContent = await File.ReadAllTextAsync(result.DatFilePath);
        var lines = datContent.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // Skip header line
        foreach (var line in lines.Skip(1))
        {
            var fields = Validation.ProductionSetPostValidator.ParseDatLine(line.TrimEnd('\r'), '\x14', '\xfe');
            // NATIVE_PATH is column index 3
            Assert.Equal(string.Empty, fields[3]);
            // NATIVE_WITHHELD is column index 12
            Assert.Equal("YES", fields[12]);
        }
    }

    [Fact]
    public async Task RedactedProduction_WithKeepNative_KeepsNativePath()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true, WithheldNativePolicy = "keep-native" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datContent = await File.ReadAllTextAsync(result.DatFilePath);
        var lines = datContent.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines.Skip(1))
        {
            var fields = Validation.ProductionSetPostValidator.ParseDatLine(line.TrimEnd('\r'), '\x14', '\xfe');
            // NATIVE_PATH should not be empty
            Assert.False(string.IsNullOrEmpty(fields[3]));
            // NATIVE_WITHHELD is column index 12
            Assert.Equal("NO", fields[12]);
        }
    }

    [Fact]
    public async Task RedactedProduction_WithWithText_CreatesRedactedTextFiles()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true };
        request.Output = request.Output with { WithText = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var redactedTexts = Directory.GetFiles(Path.Combine(result.ProductionPath, "REDACTED", "TEXT"), "*.txt", SearchOption.AllDirectories);
        Assert.Equal(3, redactedTexts.Length);

        foreach (var file in redactedTexts)
        {
            var content = await File.ReadAllTextAsync(file);
            Assert.Contains("Redacted text", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RedactedProduction_Manifest_IncludesRedactionStats()
    {
        var request = this.CreateTestRequest(count: 5);
        request.Production = request.Production with { RedactedProduction = true, WithheldNativePolicy = "omit-native-path" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var manifestPath = Path.Combine(result.ProductionPath, "_manifest.json");
        var json = await File.ReadAllTextAsync(manifestPath);
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(5, doc.RootElement.GetProperty("redactedFileCount").GetInt64());
        Assert.Equal(5, doc.RootElement.GetProperty("withheldNativeFileCount").GetInt64());
        Assert.Equal("REDACTED", doc.RootElement.GetProperty("directories").GetProperty("redacted").GetString());

        var reasons = doc.RootElement.GetProperty("redactionReasons");
        Assert.True(reasons.EnumerateObject().Any());
    }

    [Fact]
    public async Task RedactedProduction_WithoutRedactedMode_NoRedactedColumns()
    {
        var request = this.CreateTestRequest(count: 3);
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datContent = await File.ReadAllTextAsync(result.DatFilePath);
        var headerLine = datContent.Split('\n')[0];
        Assert.DoesNotContain("REDACTED_IMAGE_PATH", headerLine, StringComparison.Ordinal);
        Assert.DoesNotContain("NATIVE_WITHHELD", headerLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedactedProduction_WithReplacePlaceholder_ShowsPlaceholderPath()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true, WithheldNativePolicy = "replace-with-placeholder" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var datContent = await File.ReadAllTextAsync(result.DatFilePath);
        var lines = datContent.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines.Skip(1))
        {
            var fields = Validation.ProductionSetPostValidator.ParseDatLine(line.TrimEnd('\r'), '\x14', '\xfe');
            // NATIVE_PATH should contain PLACEHOLDER
            Assert.Contains("PLACEHOLDER", fields[3], StringComparison.Ordinal);
            // NATIVE_WITHHELD is column index 12
            Assert.Equal("YES", fields[12]);
        }
    }

    // --- REQ-148 negative outcome tests: corrupt artifacts and assert validator failure ---

    [Fact]
    public async Task RedactedProduction_PostValidator_ValidSet_PassesWithNoErrors()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true };
        request.Output = request.Output with { WithText = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var report = Validation.ProductionSetPostValidator.Validate(result.ProductionPath, request);

        Assert.Equal("passed", report.Status);
        Assert.Equal(0, report.ErrorCount);
    }

    [Fact]
    public async Task RedactedProduction_PostValidator_MissingRedactedImage_ReportsPathExistenceError()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true };
        request.Output = request.Output with { WithText = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // Delete one redacted image file
        var redactedImages = Directory.GetFiles(Path.Combine(result.ProductionPath, "REDACTED", "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.NotEmpty(redactedImages);
        File.Delete(redactedImages[0]);

        var report = Validation.ProductionSetPostValidator.Validate(result.ProductionPath, request);

        Assert.Equal("failed", report.Status);
        Assert.True(report.ErrorCount > 0);
        var finding = report.Findings.First(f => f.Code == "PathExistence" && f.Message.Contains("redacted image", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("error", finding.Severity);
        Assert.NotNull(finding.Path);
        Assert.True(finding.Line > 0);
    }

    [Fact]
    public async Task RedactedProduction_PostValidator_MissingRedactedText_ReportsPathExistenceError()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true };
        request.Output = request.Output with { WithText = true };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // Delete one redacted text file
        var redactedTexts = Directory.GetFiles(Path.Combine(result.ProductionPath, "REDACTED", "TEXT"), "*.txt", SearchOption.AllDirectories);
        Assert.NotEmpty(redactedTexts);
        File.Delete(redactedTexts[0]);

        var report = Validation.ProductionSetPostValidator.Validate(result.ProductionPath, request);

        Assert.Equal("failed", report.Status);
        Assert.True(report.ErrorCount > 0);
        var finding = report.Findings.First(f => f.Code == "PathExistence" && f.Message.Contains("redacted text", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("error", finding.Severity);
        Assert.True(finding.Line > 0);
    }

    [Fact]
    public async Task RedactedProduction_PostValidator_InvalidNativeWithheld_ReportsInvalidValueError()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true, WithheldNativePolicy = "keep-native" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // Corrupt the DAT: replace NATIVE_WITHHELD values with "MAYBE"
        var datContent = await File.ReadAllTextAsync(result.DatFilePath);
        var lines = datContent.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var headerFields = Validation.ProductionSetPostValidator.ParseDatLine(lines[0], '\x14', '\xfe');
        int nativeWithheldIdx = headerFields.IndexOf("NATIVE_WITHHELD");
        Assert.True(nativeWithheldIdx >= 0, "DAT header should contain NATIVE_WITHHELD column");

        var colDelim = '\x14';
        var quoteDelim = '\xfe';
        var rebuiltLines = new List<string> { lines[0] };
        foreach (var line in lines.Skip(1))
        {
            var fields = Validation.ProductionSetPostValidator.ParseDatLine(line, colDelim, quoteDelim);
            fields[nativeWithheldIdx] = "MAYBE";
            // Rejoin with quote-wrapping to match Concordance DAT format
            rebuiltLines.Add(string.Join(colDelim, fields.Select(f => quoteDelim + f + quoteDelim)));
        }
        await File.WriteAllTextAsync(result.DatFilePath, string.Join("\r\n", rebuiltLines) + "\r\n");

        var report = Validation.ProductionSetPostValidator.Validate(result.ProductionPath, request);

        Assert.Equal("failed", report.Status);
        Assert.True(report.ErrorCount > 0);
        var finding = report.Findings.First(f => f.Code == "InvalidValue" && f.Message.Contains("NATIVE_WITHHELD", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("error", finding.Severity);
        Assert.Contains("MAYBE", finding.Message, StringComparison.Ordinal);
        Assert.True(finding.Line > 0);
    }

    [Fact]
    public async Task RedactedProduction_PostValidator_ValidYesNo_NativeWithheld_Passes()
    {
        // keep-native → NATIVE_WITHHELD = NO for all records
        var keepPath = Path.Combine(this.testOutputPath, "keep");
        Directory.CreateDirectory(keepPath);
        var requestKeep = this.CreateTestRequest(count: 3);
        requestKeep.Output = requestKeep.Output with { OutputPath = keepPath };
        requestKeep.Production = requestKeep.Production with { RedactedProduction = true, WithheldNativePolicy = "keep-native" };
        var resultKeep = await ProductionSetGenerator.GenerateAsync(requestKeep);
        var reportKeep = Validation.ProductionSetPostValidator.Validate(resultKeep.ProductionPath, requestKeep);
        Assert.Equal("passed", reportKeep.Status);
        Assert.Equal(0, reportKeep.ErrorCount);

        // omit-native-path → NATIVE_WITHHELD = YES for all records
        var omitPath = Path.Combine(this.testOutputPath, "omit");
        Directory.CreateDirectory(omitPath);
        var requestOmit = this.CreateTestRequest(count: 3);
        requestOmit.Output = requestOmit.Output with { OutputPath = omitPath };
        requestOmit.Production = requestOmit.Production with { RedactedProduction = true, WithheldNativePolicy = "omit-native-path" };
        var resultOmit = await ProductionSetGenerator.GenerateAsync(requestOmit);
        var reportOmit = Validation.ProductionSetPostValidator.Validate(resultOmit.ProductionPath, requestOmit);
        Assert.Equal("passed", reportOmit.Status);
        Assert.Equal(0, reportOmit.ErrorCount);
    }

    [Fact]
    public async Task RedactedProduction_PostValidator_MissingNativeFile_ReportsPathExistenceError()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Production = request.Production with { RedactedProduction = true, WithheldNativePolicy = "keep-native" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        // Delete one native file (keep-native policy means NATIVE_PATH is populated)
        var nativeFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.*", SearchOption.AllDirectories);
        Assert.NotEmpty(nativeFiles);
        File.Delete(nativeFiles[0]);

        var report = Validation.ProductionSetPostValidator.Validate(result.ProductionPath, request);

        Assert.Equal("failed", report.Status);
        Assert.True(report.ErrorCount > 0);
        var finding = report.Findings.First(f => f.Code == "PathExistence" && f.Message.Contains("native file", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("error", finding.Severity);
        Assert.True(finding.Line > 0);
    }

    [Fact]
    public async Task GenerateAsync_PreExistingProductionZip_ThrowsAndPreservesSentinelBytes()
    {
        var tempDir = Path.Combine(this.testOutputPath, Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);

        var sentinelBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 };
        var zipPath = Path.Combine(tempDir, "CASE001.zip");
        await File.WriteAllBytesAsync(zipPath, sentinelBytes);

        var request = this.CreateTestRequest(count: 1);
        request.Output = request.Output with { OutputPath = tempDir };
        request.Production = request.Production with
        {
            ProductionId = "CASE001",
            ProductionZip = true,
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ProductionSetGenerator.GenerateAsync(request));
        Assert.Contains("already exists", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.True(File.Exists(zipPath), "Pre-existing ZIP archive was deleted!");
        var actualBytes = await File.ReadAllBytesAsync(zipPath);
        Assert.Equal(sentinelBytes, actualBytes);
        Assert.False(Directory.Exists(Path.Combine(tempDir, "CASE001")), "Production directory should not exist on collision!");
    }

    [Fact]
    public async Task GenerateAsync_WhenGenerationFails_DoesNotDeletePreExistingZipWhenProductionZipDisabled()
    {
        var tempDir = Path.Combine(this.testOutputPath, Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);

        var sentinelBytes = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 };
        var zipPath = Path.Combine(tempDir, "CASE001.zip");
        await File.WriteAllBytesAsync(zipPath, sentinelBytes);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var request = this.CreateTestRequest(count: 5);
        request.Output = request.Output with { OutputPath = tempDir };
        request.Production = request.Production with
        {
            ProductionId = "CASE001",
            ProductionZip = false,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProductionSetGenerator.GenerateAsync(request, cts.Token));

        Assert.True(File.Exists(zipPath), "Pre-existing ZIP archive was deleted during failure cleanup when ProductionZip is disabled!");
        var actualBytes = await File.ReadAllBytesAsync(zipPath);
        Assert.Equal(sentinelBytes, actualBytes);
    }

    [Fact]
    public async Task ProductionSet_WithoutTiffRealism_PreservesPlaceholderBytes()
    {
        var request = this.CreateTestRequest(count: 3);
        request.Tiff = new Config.TiffConfig { RealismMode = "none" };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var imageFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.NotEmpty(imageFiles);

        var placeholderBytes = PlaceholderFiles.GetContent("tiff");
        foreach (var img in imageFiles)
        {
            var bytes = await File.ReadAllBytesAsync(img);
            Assert.Equal(placeholderBytes, bytes);
        }
    }

    [Fact]
    public async Task ProductionSet_WithTiffRealism_GeneratesDistinctPageImagesWithBates()
    {
        var request = this.CreateTestRequest(count: 3, fileType: "tiff");
        request.Tiff = new Config.TiffConfig
        {
            PageRange = (2, 2),
            RealismMode = "group4",
        };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var imageFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.Equal(6, imageFiles.Length); // 3 docs * 2 pages each

        var placeholderBytes = PlaceholderFiles.GetContent("tiff");
        var hashes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var img in imageFiles)
        {
            var bytes = await File.ReadAllBytesAsync(img);
            Assert.NotEqual(placeholderBytes, bytes);

            // Verify TIFF header and dimensions
            Assert.Equal(0x49, bytes[0]);
            Assert.Equal(0x49, bytes[1]);
            Assert.Equal(42, BitConverter.ToUInt16(bytes, 2));

            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            hashes.Add(hash);
        }

        // Each page has a unique Bates number in its endorsement band, producing distinct images
        Assert.Equal(imageFiles.Length, hashes.Count);
    }

    [Fact]
    public async Task ProductionSet_WithTiffRealismUncompressed_EmitsValidUncompressedTiff()
    {
        var request = this.CreateTestRequest(count: 2, fileType: "tiff");
        request.Tiff = new Config.TiffConfig
        {
            PageRange = (1, 1),
            RealismMode = "uncompressed",
            Compression = "uncompressed",
        };
        var result = await ProductionSetGenerator.GenerateAsync(request);

        var imageFiles = Directory.GetFiles(Path.Combine(result.ProductionPath, "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.Equal(2, imageFiles.Length);

        foreach (var img in imageFiles)
        {
            var bytes = await File.ReadAllBytesAsync(img);
            Assert.True(bytes.Length > 1_000_000); // Uncompressed 2550x3300 1-bit is ~1MB
            Assert.Equal(0x49, bytes[0]);
            Assert.Equal(0x49, bytes[1]);
            Assert.Equal(1u, TiffTestHelpers.ReadFirstIfdTags(bytes)[259].Value); // Compression: 1 (Uncompressed)
        }
    }

    [Fact]
    public async Task ProductionSet_WithTiffRealismAndSameSeed_EmitsIdenticalPageImages()
    {
        var runs = new List<List<(string RelativePath, string Hash)>>();
        foreach (var run in new[] { "run-a", "run-b" })
        {
            var request = this.CreateTestRequest(count: 3, fileType: "tiff", seed: 42);
            request.Output = request.Output with { OutputPath = Path.Combine(this.testOutputPath, run) };
            request.Tiff = new Config.TiffConfig { PageRange = (1, 5), RealismMode = "group4" };
            var result = await ProductionSetGenerator.GenerateAsync(request);

            var imagesRoot = Path.Combine(result.ProductionPath, "IMAGES");
            var images = Directory.GetFiles(imagesRoot, "*.tif", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => (
                    RelativePath: Path.GetRelativePath(imagesRoot, path),
                    Hash: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))))
                .ToList();
            Assert.NotEmpty(images);
            runs.Add(images);
        }

        Assert.Equal(runs[0], runs[1]);
    }
}




