using System.Text;
using Xunit;
using Zipper.Config;

namespace Zipper.Tests;

public class ProductionSetOrchestratorTests
{
    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(2, false, true)]
    public async Task GenerateAsync_NativeFileRemovedBeforeValidation_ShouldFailBeforeZipAndRetainFailedSet(int damagedSet, bool failReportWrite, bool crossFormatChaos)
    {
        var output = Path.Combine(Path.GetTempPath(), "native-validation-" + Guid.NewGuid().ToString("N"));
        try
        {
            var request = CreateRequest(1, "pdf", output);
            if (crossFormatChaos)
                request.Chaos = new ChaosConfig { ChaosMode = true, ChaosScenario = "cross-format-desync", ChaosAmount = "1" };
            request.Production = request.Production with { RollingCount = 2, ProductionId = "FIRST,SECOND", ProductionZip = true };
            var setName = damagedSet == 1 ? "FIRST" : "SECOND";
            var reportPath = Path.Combine(output, setName, "_validation_report.json");
            var removed = false;
            var materializer = new FaultingMaterializerDecorator(new ProductionFileMaterializer())
            {
                BeforeWriteText = path =>
                {
                    if (path == reportPath && removed && failReportWrite)
                        throw new IOException("Injected report write failure.");
                },
                AfterWriteText = path =>
                {
                    if (path == Path.Combine(output, setName, "_manifest.json") && !removed)
                    {
                        File.Delete(Directory.GetFiles(Path.Combine(output, setName, "NATIVES"), "*.pdf", SearchOption.AllDirectories).Single());
                        removed = true;
                    }
                },
            };
            await Assert.ThrowsAsync<Zipper.Validation.ValidationFailedException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));
            Assert.True(Directory.Exists(Path.Combine(output, setName)));
            if (failReportWrite)
                Assert.False(File.Exists(reportPath));
            else
            {
                Assert.False(File.ReadAllBytes(reportPath).AsSpan().StartsWith(Encoding.UTF8.Preamble));
                using var report = System.Text.Json.JsonDocument.Parse(File.ReadAllText(reportPath));
                Assert.Equal("failed", report.RootElement.GetProperty("status").GetString());
                var findings = report.RootElement.GetProperty("findings").EnumerateArray().ToArray();
                Assert.Contains(findings, finding => finding.GetProperty("code").GetString() == "PathExistence");
                Assert.DoesNotContain(findings, finding => finding.GetProperty("code").GetString() == "PostGeneration");
                Assert.Equal(findings.Count(finding => finding.GetProperty("severity").GetString() == "error"),
                    report.RootElement.GetProperty("errorCount").GetInt32());
            }
            Assert.False(File.Exists(Path.Combine(output, setName + ".zip")));
            if (damagedSet == 2)
                Assert.True(File.Exists(Path.Combine(output, "FIRST.zip")));
        }
        finally
        {
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task GenerateAsync_EachRollingSet_ShouldValidateLineEndingsBeforeZip(int damagedSet, bool crossFormatChaos)
    {
        var output = Path.Combine(Path.GetTempPath(), "rolling-validation-" + Guid.NewGuid().ToString("N"));
        try
        {
            var request = CreateRequest(1, "pdf", output);
            request.Delimiters = request.Delimiters with { EndOfLine = "LF" };
            if (crossFormatChaos)
                request.Chaos = new ChaosConfig { ChaosMode = true, ChaosScenario = "cross-format-desync", ChaosAmount = "1" };
            request.Production = request.Production with { RollingCount = 2, ProductionId = "FIRST,SECOND", ProductionZip = true };
            var setName = damagedSet == 1 ? "FIRST" : "SECOND";
            var materializer = new FaultingMaterializerDecorator(new ProductionFileMaterializer())
            {
                AfterWriteText = path =>
                {
                    if (path == Path.Combine(output, setName, "_manifest.json"))
                    {
                        var dat = Path.Combine(output, setName, "DATA", "loadfile.dat");
                        File.WriteAllText(dat, File.ReadAllText(dat).Replace("\n", "\r\n", StringComparison.Ordinal));
                    }
                },
            };

            await Assert.ThrowsAsync<Zipper.Validation.ValidationFailedException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));
            using var failedReport = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(output, setName, "_validation_report.json")));
            Assert.Equal("failed", failedReport.RootElement.GetProperty("status").GetString());
            Assert.Contains(failedReport.RootElement.GetProperty("findings").EnumerateArray(),
                finding => finding.GetProperty("code").GetString() == "LineEnding"
                    && finding.GetProperty("path").GetString() == Path.Combine(output, setName, "DATA", "loadfile.dat")
                    && finding.GetProperty("message").GetString()!.Contains("Inconsistent line ending", StringComparison.Ordinal));
            Assert.False(File.Exists(Path.Combine(output, setName + ".zip")));
        }
        finally
        {
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }
    }

    [Theory]
    [InlineData("eml", "header-fold", 1, "loadfile", false)]
    [InlineData("eml", "header-fold", 1, "loadfile.opt", false)]
    [InlineData("eml", "header-fold", 2, "loadfile", false)]
    [InlineData("eml", "header-fold", 2, "loadfile.opt", false)]
    [InlineData("tiff", "tiff-truncated-ifd", 1, "loadfile", false)]
    [InlineData("tiff", "tiff-truncated-ifd", 1, "loadfile.opt", false)]
    [InlineData("tiff", "tiff-truncated-ifd", 2, "loadfile", false)]
    [InlineData("tiff", "tiff-truncated-ifd", 2, "loadfile.opt", false)]
    [InlineData("eml", "header-fold", 1, "loadfile", true)]
    [InlineData("tiff", "tiff-truncated-ifd", 2, "loadfile.opt", true)]
    public async Task GenerateAsync_EachRollingSet_ShouldVerifyNativeChaosSidecar(string type, string anomaly, int damagedSet, string sidecarBase, bool malformedName)
    {
        var output = Path.Combine(Path.GetTempPath(), "rolling-chaos-" + Guid.NewGuid().ToString("N"));
        try
        {
            var request = CreateRequest(1, type, output);
            request.Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "1", ChaosTypes = anomaly };
            request.Production = request.Production with { RollingCount = 2, ProductionId = "FIRST,SECOND", ProductionZip = true };
            var setName = damagedSet == 1 ? "FIRST" : "SECOND";
            var materializer = new FaultingMaterializerDecorator(new ProductionFileMaterializer())
            {
                AfterWriteText = path =>
                {
                    if (path == Path.Combine(output, setName, "_manifest.json"))
                    {
                        var sidecar = Path.Combine(output, setName, "DATA", sidecarBase + "_chaos_expectations.json");
                        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(sidecar))!;
                        if (malformedName)
                            json["loadFile"] = 42;
                        else
                            json["invariants"]!["expectedDataRecords"] = 99;
                        File.WriteAllText(sidecar, json.ToJsonString());
                    }
                },
            };

            await Assert.ThrowsAsync<Zipper.Validation.ValidationFailedException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));
            using var failedReport = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(output, setName, "_validation_report.json")));
            Assert.Equal("failed", failedReport.RootElement.GetProperty("status").GetString());
            Assert.Contains(failedReport.RootElement.GetProperty("findings").EnumerateArray(),
                finding => finding.GetProperty("code").GetString() == "ChaosExpectation"
                    && finding.GetProperty("path").GetString() == Path.Combine(output, setName, "DATA", malformedName
                        ? sidecarBase + "_chaos_expectations.json" : sidecarBase == "loadfile" ? "loadfile.dat" : "loadfile.opt")
                    && finding.GetProperty("message").GetString()!.Contains(malformedName ? "unexpected JSON type" : "Produced record count", StringComparison.Ordinal));
            Assert.False(File.Exists(Path.Combine(output, setName + ".zip")));
        }
        finally
        {
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }
    }

    [Fact]
    public async Task GenerateAsync_DelegatesDiskWrites_ToMaterializer()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());

        await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotEmpty(materializer.CreatedDirectories);
        Assert.Contains(materializer.CreatedDirectories, p => p.EndsWith("DATA", System.StringComparison.Ordinal));
        Assert.Contains(materializer.CreatedDirectories, p => p.EndsWith("NATIVES", System.StringComparison.Ordinal));
        Assert.Contains(materializer.CreatedDirectories, p => p.EndsWith("TEXT", System.StringComparison.Ordinal));
        Assert.Contains(materializer.CreatedDirectories, p => p.EndsWith("IMAGES", System.StringComparison.Ordinal));

        var nativeWrite = Assert.Single(materializer.WrittenBytes, w => w.path.EndsWith(".pdf", System.StringComparison.Ordinal));
        Assert.NotEmpty(nativeWrite.content);

        var textWrite = Assert.Single(materializer.WrittenTexts, w => w.path.EndsWith(".txt", System.StringComparison.Ordinal));
        Assert.Contains("Extracted text", textWrite.text, System.StringComparison.Ordinal);

        var imageWrite = Assert.Single(materializer.WrittenBytes, w => w.path.EndsWith(".tif", System.StringComparison.Ordinal));
        Assert.NotEmpty(imageWrite.content);

        Assert.Contains(materializer.WrittenBytes, w => w.path.Contains("VOL001", System.StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_RedactedMode_DelegatesRedactedFiles_ToMaterializer()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Output = request.Output with { WithText = true };
        request.Production = request.Production with { RedactedProduction = true };
        await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.Contains(materializer.CreatedDirectories, p => p.Contains("REDACTED", System.StringComparison.Ordinal));
        var redactedImage = Assert.Single(materializer.WrittenBytes, w => w.path.Contains("REDACTED", System.StringComparison.Ordinal) && w.path.EndsWith(".tif", System.StringComparison.Ordinal));
        var redactedText = Assert.Single(materializer.WrittenTexts, w => w.path.Contains("REDACTED", System.StringComparison.Ordinal) && w.path.EndsWith(".txt", System.StringComparison.Ordinal));
        Assert.Contains("Redacted text", redactedText.text, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Config.HashAlgorithm.MD5)]
    [InlineData(Config.HashAlgorithm.SHA1)]
    [InlineData(Config.HashAlgorithm.SHA256)]
    public async Task GenerateAsync_HashComputation_UsesSharedHashComputer(Config.HashAlgorithm algorithm)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Hash = request.Hash with { Mode = Config.HashMode.Actual, Algorithms = new HashSet<Config.HashAlgorithm> { algorithm } };
        var hashComputer = new HashComputer();
        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, hashComputer);

        var fileData = Assert.Single(materializer.FileDataItems);
        var writtenNative = Assert.Single(materializer.WrittenBytes, w => w.path.EndsWith("DOC00000001.pdf", StringComparison.Ordinal));

        var expectedHash = algorithm switch
        {
            Config.HashAlgorithm.MD5 => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(writtenNative.content)).ToLowerInvariant(),
#pragma warning disable CA5350 // SHA-1 tested for e-discovery compatibility
            Config.HashAlgorithm.SHA1 => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(writtenNative.content)).ToLowerInvariant(),
#pragma warning restore CA5350
            Config.HashAlgorithm.SHA256 => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(writtenNative.content)).ToLowerInvariant(),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        };

        Assert.NotNull(fileData.Hashes);
        Assert.True(fileData.Hashes.TryGetValue(algorithm, out var actualDigest));
        Assert.Equal(expectedHash, actualDigest);

        if (algorithm == Config.HashAlgorithm.MD5)
        {
            Assert.Equal(expectedHash, fileData.Hash);
        }
    }

    [Fact]
    public async Task GenerateAsync_SeededGoldenBaseline_MatchesGoldenParity()
    {
        var tempDir1 = Path.Combine(Path.GetTempPath(), "ProdSetGolden1_" + Guid.NewGuid().ToString("N"));
        var tempDir2 = Path.Combine(Path.GetTempPath(), "ProdSetGolden2_" + Guid.NewGuid().ToString("N"));
        try
        {
            var request1 = CreateRequest(count: 3, fileType: "pdf", outputPath: tempDir1);
            request1.Metadata = new MetadataConfig { Seed = 42 };
            request1.Bates = new BatesNumberConfig { Prefix = "GOLD", Start = 1, Digits = 6, Increment = 1 };
            request1.Production = request1.Production with { ProductionId = "GOLDPROD", VolumeSize = 2 };

            var result1 = await ProductionSetOrchestrator.GenerateAsync(
                request1,
                new ProductionFileMaterializer(),
                new HashComputer());

            var request2 = CreateRequest(count: 3, fileType: "pdf", outputPath: tempDir2);
            request2.Metadata = new MetadataConfig { Seed = 42 };
            request2.Bates = new BatesNumberConfig { Prefix = "GOLD", Start = 1, Digits = 6, Increment = 1 };
            request2.Production = request2.Production with { ProductionId = "GOLDPROD", VolumeSize = 2 };

            var result2 = await ProductionSetOrchestrator.GenerateAsync(
                request2,
                new ProductionFileMaterializer(),
                new HashComputer());

            Assert.NotNull(result1);
            Assert.NotNull(result2);
            Assert.False(File.ReadAllBytes(Path.Combine(result1.ProductionPath, "_validation_report.json"))
                .AsSpan().StartsWith(Encoding.UTF8.Preamble));

            var manifest1 = GoldenBaselineHarness.GenerateTimestampNormalizedSha256Manifest(result1.ProductionPath);
            var manifest2 = GoldenBaselineHarness.GenerateTimestampNormalizedSha256Manifest(result2.ProductionPath);

            Assert.NotEmpty(manifest1);
            var lines1 = manifest1.Split('\n').Select(static line => line.TrimEnd('\r')).ToArray();
            var lines2 = manifest2.Split('\n').Select(static line => line.TrimEnd('\r')).ToArray();
            Assert.NotEmpty(lines1);
            Assert.Equal(lines1, lines2);
            Assert.Contains("DATA/loadfile.dat", manifest1, StringComparison.Ordinal);
            Assert.Contains("DATA/loadfile_properties.json", manifest1, StringComparison.Ordinal);
            Assert.Contains("DATA/loadfile.opt", manifest1, StringComparison.Ordinal);
            Assert.Contains("DATA/loadfile.opt_properties.json", manifest1, StringComparison.Ordinal);
            Assert.Contains("_manifest.json", manifest1, StringComparison.Ordinal);
            Assert.Contains("_validation_report.json", manifest1, StringComparison.Ordinal);
            Assert.Contains("NATIVES/VOL001/GOLD000001.pdf", manifest1, StringComparison.Ordinal);
            Assert.Contains("NATIVES/VOL002/GOLD000003.pdf", manifest1, StringComparison.Ordinal);
            Assert.Contains("TEXT/VOL001/GOLD000001.txt", manifest1, StringComparison.Ordinal);
            Assert.Contains("IMAGES/VOL001/GOLD000001.tif", manifest1, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir1))
            {
                Directory.Delete(tempDir1, true);
            }

            if (Directory.Exists(tempDir2))
            {
                Directory.Delete(tempDir2, true);
            }
        }
    }

    [Fact]
    public void FilterNonJsonManifestLines_WindowsCrLfManifest_ExcludesJsonArtifacts()
    {
        var manifest = string.Join(
            "\r\n",
            new[]
            {
                "aaaa  DATA/loadfile.dat",
                "bbbb  _manifest.json",
                "cccc  _validation_report.json",
                "dddd  NATIVES/VOL001/GOLD000001.pdf",
            });

        var lines = FilterNonJsonManifestLines(manifest);

        Assert.Equal(new[] { "aaaa  DATA/loadfile.dat", "dddd  NATIVES/VOL001/GOLD000001.pdf" }, lines);
    }

    [Fact]
    public async Task GenerateAsync_WithFamiliesAndEml_GeneratesChildAttachments()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "eml", outputPath: Path.GetTempPath());
        request.Metadata = request.Metadata with { WithFamilies = true, MimeRealism = "standard", Seed = 42 };
        request.LoadFile = request.LoadFile with { AttachmentRate = 100 };

        await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        var fileData = Assert.Single(materializer.FileDataItems);
        int attachmentCount = fileData.GetAttachmentMetadata().Count;
        Assert.True(attachmentCount > 1);
        Assert.Equal(attachmentCount, materializer.Attachments.Count);
        Assert.All(materializer.Attachments, a => Assert.NotEmpty(a.content));
        Assert.Empty(fileData.AttachmentPayloads);
        Assert.Empty(fileData.Attachment!.Value.content);
        Assert.Equal(materializer.Attachments[0].content.Length, fileData.AttachmentLength);
        Assert.Contains(materializer.WrittenTexts, w => w.path.Contains("_A001.txt", StringComparison.Ordinal));
        Assert.Contains(materializer.WrittenTexts, w => w.path.Contains("_A002.txt", StringComparison.Ordinal));
        Assert.Contains(materializer.WrittenBytes, w => w.path.Contains("_A001.tif", StringComparison.Ordinal));
        Assert.Contains(materializer.WrittenBytes, w => w.path.Contains("_A002.tif", StringComparison.Ordinal));

        for (int attachmentIndex = 1; attachmentIndex <= attachmentCount; attachmentIndex++)
        {
            string childId = $"_A{attachmentIndex:D3}";
            Assert.Contains(materializer.Attachments, attachment => attachment.path.Contains(childId, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task GenerateAsync_WithSourceRecordsAndOriginalsMode_CreatesSourceDirectories()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 2, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { SourcePathMode = SourcePathMode.Originals };
        request.SourceRecords = new List<Zipper.SourceInput.SourceRecord>
        {
            new() { RelativePath = "nested/folder/doc1.pdf", FileType = "pdf" },
            new() { RelativePath = "root.pdf", FileType = "pdf" },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.Contains(materializer.CreatedDirectories, d => d.Contains("nested/folder", StringComparison.Ordinal) || d.Contains("nested\\folder", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_WhenDirectoryExists_ThrowsInvalidOperationException()
    {
        var materializer = new FakeMaterializer { DirectoryExistsResult = true };
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));
    }

    [Fact]
    public async Task GenerateAsync_WithNullArguments_ThrowsArgumentNullException()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        var hashComputer = new HashComputer();

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ProductionSetOrchestrator.GenerateAsync(null!, materializer, hashComputer));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, null!, hashComputer));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, materializer, null!));
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task GenerateAsync_WithNativeTypeAndNativeOnlyScenario_ThrowsInvalidOperationException(string nativeType)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: nativeType, outputPath: Path.GetTempPath());
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosScenario = "structured-import-failures" };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));

        Assert.Equal(ChaosScenarios.NativeScenarioRequirement, exception.Message);
        Assert.Empty(materializer.CreatedDirectories);
    }

    [Theory]
    [InlineData("eml", "cross-format-desync")]
    [InlineData("tiff", "broken-families")]
    public async Task GenerateAsync_WithNativeTypeAndCrossFormatScenario_DoesNotThrow(string nativeType, string scenario)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: nativeType, outputPath: Path.GetTempPath());
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosScenario = scenario };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
    }

    [Fact]
    public async Task GenerateAsync_WithNativeTypeAndScenarioButChaosModeOff_DoesNotThrow()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "tiff", outputPath: Path.GetTempPath());
        request.Chaos = request.Chaos with { ChaosMode = false, ChaosScenario = "structured-import-failures" };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("structured-import-failures")]
    public async Task GenerateAsync_WithChaosModeAndNoEmailsTiffsOrCrossFormatScenario_ThrowsInvalidOperationException(string? scenario)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosScenario = scenario };
        request.LoadfileOnly = false;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));
        Assert.Contains("--loadfile-only", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--type eml", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--type tiff", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cross-format", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_WithChaosModeAndFileTypeMixWithoutNativeType_ThrowsInvalidOperationException()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 2, fileType: "pdf", outputPath: Path.GetTempPath());
        var ratios = new[]
        {
            new FileTypeRatio { Type = "pdf", Weight = 1 },
            new FileTypeRatio { Type = "jpg", Weight = 1 },
        };
        request.Output = request.Output with
        {
            FileTypeRatios = ratios,
            FileTypePlan = new FileTypePlan(ratios, fileCount: 2),
        };
        request.Chaos = request.Chaos with { ChaosMode = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));
    }

    [Theory]
    [InlineData("pdf", "cross-format-desync")]
    [InlineData("pdf", "broken-families")]
    [InlineData("pdf", "Cross-Format-Desync")]
    [InlineData("eml", null)]
    [InlineData("tiff", null)]
    public async Task GenerateAsync_WithChaosModeAllowedForProductionSet_DoesNotThrow(string fileType, string? scenario)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: fileType, outputPath: Path.GetTempPath());
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosScenario = scenario };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
        Assert.NotEmpty(materializer.CreatedDirectories);
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task GenerateAsync_WithChaosModeAndNativeTypeInFileTypeMix_DoesNotThrow(string nativeType)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 2, fileType: "pdf", outputPath: Path.GetTempPath());
        var ratios = new[]
        {
            new FileTypeRatio { Type = "pdf", Weight = 1 },
            new FileTypeRatio { Type = nativeType, Weight = 1 },
        };
        request.Output = request.Output with
        {
            FileTypeRatios = ratios,
            FileTypePlan = new FileTypePlan(ratios, fileCount: 2),
        };
        request.Chaos = request.Chaos with { ChaosMode = true };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
        Assert.NotEmpty(materializer.CreatedDirectories);
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task GenerateAsync_WithChaosModeAndNativeTypeInSourceFileTypes_DoesNotThrow(string nativeType)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Output = request.Output with { SourceFileTypes = new[] { "pdf", nativeType } };
        request.Chaos = request.Chaos with { ChaosMode = true };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
        Assert.NotEmpty(materializer.CreatedDirectories);
    }

    [Theory]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    public async Task GenerateAsync_WithCrossFormatChaosAndUnsetProductionSetFlag_DoesNotThrow(string scenario)
    {
        // This orchestrator is the Production Set mode; the mode-selection flag is not required here.
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { ProductionSet = false };
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosScenario = scenario };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
    }

    [Fact]
    public async Task GenerateAsync_WithCancelledToken_ThrowsOperationCanceledException()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 5, fileType: "pdf", outputPath: Path.GetTempPath());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer(), cts.Token));
    }

    [Theory]
    [InlineData("omit-native-path", "")]
    [InlineData("replace-with-placeholder", "PLACEHOLDER/VOL001/DOC00000001.pdf")]
    public async Task GenerateAsync_RedactedMode_AppliesWithheldNativePolicy(string policy, string expectedOverride)
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { RedactedProduction = true, WithheldNativePolicy = policy };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        var fileData = Assert.Single(materializer.FileDataItems);
        Assert.Equal(expectedOverride, fileData.NativePathOverride);
    }

    [Fact]
    public async Task GenerateAsync_WithZip_CallsCreateZipAsync()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { ProductionZip = true };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result.ZipFilePath);
        Assert.True(materializer.ZipCreated);
    }

    [Fact]
    public async Task CreateZipAsync_WithCancelledToken_ThrowsOperationCanceledException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ZipCancelTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var sourceDir = Path.Combine(tempDir, "source");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "doc.txt"), "hello");
        var zipPath = Path.Combine(tempDir, "output.zip");

        try
        {
            var materializer = new ProductionFileMaterializer();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                materializer.CreateZipAsync(sourceDir, zipPath, cts.Token));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_WhenProductionZipExists_ThrowsInvalidOperationException()
    {
        var materializer = new FakeMaterializer { FileExistsResult = true };
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { ProductionZip = true };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer()));

        Assert.Contains("already exists", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(materializer.CreatedDirectories);
        Assert.Empty(materializer.DeletedFiles);
    }

    [Fact]
    public async Task GenerateAsync_OnPartialProductionZipFailure_CleansUpPartialArchiveAndPreservesSentinels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdZipPartialFail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sentinelBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
            var sentinelPath = Path.Combine(tempDir, "unowned_sentinel.bin");
            await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);

            var request = CreateRequest(count: 2, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with { ProductionZip = true, ProductionId = "PROD_PARTIAL" };

            var decorator = new FaultingMaterializerDecorator(new ProductionFileMaterializer())
            {
                OnCreateZipAsync = async (sourceDir, zipPath, method, ct) =>
                {
                    var partialBytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x01, 0x02 };
                    await File.WriteAllBytesAsync(zipPath, partialBytes, ct);
                    Assert.True(File.Exists(zipPath));
                    File.Delete(zipPath);
                    throw new IOException("Simulated disk fault while writing production zip");
                },
            };

            await Assert.ThrowsAsync<IOException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, decorator, new HashComputer()));

            var prodZipPath = Path.Combine(tempDir, "PROD_PARTIAL.zip");
            var prodDirPath = Path.Combine(tempDir, "PROD_PARTIAL");

            Assert.False(File.Exists(prodZipPath), "Partial owned production zip must be cleaned up on failure.");
            Assert.False(Directory.Exists(prodDirPath), "Owned production directory must be cleaned up on failure.");
            Assert.True(File.Exists(sentinelPath), "Unowned sentinel file must be preserved.");
            var actualSentinelBytes = await File.ReadAllBytesAsync(sentinelPath);
            Assert.Equal(sentinelBytes, actualSentinelBytes);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_RollingSetNativeWriteFailure_CleansUpCompletedEarlierSetsAndPreservesSentinels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdRollingFail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sentinelBytes = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
            var sentinelPath = Path.Combine(tempDir, "unowned_sentinel.bin");
            await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);

            var request = CreateRequest(count: 2, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with
            {
                ProductionZip = true,
                ProductionId = "PROD_1,PROD_2",
                RollingCount = 2,
            };

            var decorator = new FaultingMaterializerDecorator(new ProductionFileMaterializer())
            {
                OnWriteBytesAsync = (path, content, ct) =>
                {
                    if (path.Contains("PROD_2", StringComparison.Ordinal) && path.Contains("NATIVES", StringComparison.Ordinal))
                    {
                        throw new IOException("Simulated disk error writing set 2 native file");
                    }
                    return Task.FromResult(false);
                },
            };

            await Assert.ThrowsAsync<IOException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, decorator, new HashComputer()));

            var prod1DirPath = Path.Combine(tempDir, "PROD_1");
            var prod1ZipPath = Path.Combine(tempDir, "PROD_1.zip");
            var prod2DirPath = Path.Combine(tempDir, "PROD_2");
            var prod2ZipPath = Path.Combine(tempDir, "PROD_2.zip");

            Assert.False(Directory.Exists(prod1DirPath), "Completed owned set 1 directory must be cleaned up when later set fails.");
            Assert.False(File.Exists(prod1ZipPath), "Completed owned set 1 zip must be cleaned up when later set fails.");
            Assert.False(Directory.Exists(prod2DirPath), "Partial owned set 2 directory must be cleaned up when later set fails.");
            Assert.False(File.Exists(prod2ZipPath), "Set 2 zip must not exist.");
            Assert.True(File.Exists(sentinelPath), "Unowned sentinel file must be preserved.");
            var actualSentinelBytes = await File.ReadAllBytesAsync(sentinelPath);
            Assert.Equal(sentinelBytes, actualSentinelBytes);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_ActiveCancellationDuringZipCreation_CleansUpOwnedZipAndDirectoryAndPreservesSentinels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdZipCancelDirect_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sentinelBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
            var sentinelPath = Path.Combine(tempDir, "unowned_sentinel.bin");
            await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);

            var request = CreateRequest(count: 2, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with { ProductionZip = true, ProductionId = "PROD_ZIP_CANCEL" };

            using var cts = new CancellationTokenSource();
            var innerMaterializer = new ProductionFileMaterializer();
            var decorator = new FaultingMaterializerDecorator(innerMaterializer)
            {
                OnCreateZipAsync = async (sourceDir, zipPath, method, ct) =>
                {
                    Assert.True(Directory.Exists(sourceDir));
                    Assert.True(File.Exists(Path.Combine(sourceDir, "_manifest.json")));
                    cts.Cancel();
                    await innerMaterializer.CreateZipAsync(sourceDir, zipPath, method, cts.Token);
                },
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, decorator, new HashComputer(), cts.Token));

            var prodZipPath = Path.Combine(tempDir, "PROD_ZIP_CANCEL.zip");
            var prodDirPath = Path.Combine(tempDir, "PROD_ZIP_CANCEL");

            Assert.False(File.Exists(prodZipPath), "Owned production zip must be cleaned up on cancellation.");
            Assert.False(Directory.Exists(prodDirPath), "Owned production directory must be cleaned up on cancellation.");
            Assert.True(File.Exists(sentinelPath), "Unowned sentinel file must be preserved.");
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(sentinelPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_ActiveCancellationDuringSecondRollingSet_CleansUpCompletedFirstSetAndPreservesSentinels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdRollingCancelDirect_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sentinelBytes = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
            var sentinelPath = Path.Combine(tempDir, "unowned_sentinel.bin");
            await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);

            var request = CreateRequest(count: 2, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with
            {
                ProductionZip = true,
                ProductionId = "PROD_1,PROD_2",
                RollingCount = 2,
            };

            using var cts = new CancellationTokenSource();
            var innerMaterializer = new ProductionFileMaterializer();
            var decorator = new FaultingMaterializerDecorator(innerMaterializer)
            {
                OnWriteBytesAsync = (path, content, ct) =>
                {
                    if (path.Contains("PROD_2", StringComparison.Ordinal) && path.Contains("NATIVES", StringComparison.Ordinal))
                    {
                        var prod1DirPath = Path.Combine(tempDir, "PROD_1");
                        var prod1ZipPath = Path.Combine(tempDir, "PROD_1.zip");
                        Assert.True(Directory.Exists(prod1DirPath), "Set 1 directory must exist before set 2 is cancelled.");
                        Assert.True(File.Exists(prod1ZipPath), "Set 1 zip must exist before set 2 is cancelled.");
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                    }
                    return Task.FromResult(false);
                },
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, decorator, new HashComputer(), cts.Token));

            var p1Dir = Path.Combine(tempDir, "PROD_1");
            var p1Zip = Path.Combine(tempDir, "PROD_1.zip");
            var p2Dir = Path.Combine(tempDir, "PROD_2");
            var p2Zip = Path.Combine(tempDir, "PROD_2.zip");

            Assert.False(Directory.Exists(p1Dir), "Completed set 1 directory must be cleaned up when run is cancelled.");
            Assert.False(File.Exists(p1Zip), "Completed set 1 zip must be cleaned up when run is cancelled.");
            Assert.False(Directory.Exists(p2Dir), "Partial set 2 directory must be cleaned up when run is cancelled.");
            Assert.False(File.Exists(p2Zip), "Set 2 zip must not exist.");
            Assert.True(File.Exists(sentinelPath), "Unowned sentinel file must be preserved.");
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(sentinelPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerateAsync_PreExistingLaterSetOutput_FailsUpfrontWithoutCreatingNewArtifacts(bool preCreateZip)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdPreExistingLater_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var outerSentinelBytes = new byte[] { 0x11, 0x22, 0x33, 0x44 };
            var outerSentinelPath = Path.Combine(tempDir, "unowned_outer.bin");
            await File.WriteAllBytesAsync(outerSentinelPath, outerSentinelBytes);

            var laterCollisionBytes = new byte[] { 0x55, 0x66, 0x77, 0x88 };
            var prod2DirPath = Path.Combine(tempDir, "PROD_2");
            var prod2ZipPath = Path.Combine(tempDir, "PROD_2.zip");
            var internalSentinelPath = Path.Combine(prod2DirPath, "pre_existing_data.bin");

            if (preCreateZip)
            {
                await File.WriteAllBytesAsync(prod2ZipPath, laterCollisionBytes);
            }
            else
            {
                Directory.CreateDirectory(prod2DirPath);
                await File.WriteAllBytesAsync(internalSentinelPath, laterCollisionBytes);
            }

            var request = CreateRequest(count: 2, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with
            {
                ProductionZip = true,
                ProductionId = "PROD_1,PROD_2",
                RollingCount = 2,
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, new ProductionFileMaterializer(), new HashComputer()));

            Assert.Contains("already exists", ex.Message, StringComparison.OrdinalIgnoreCase);

            var prod1DirPath = Path.Combine(tempDir, "PROD_1");
            var prod1ZipPath = Path.Combine(tempDir, "PROD_1.zip");

            Assert.False(Directory.Exists(prod1DirPath), "Set 1 directory must not have been created on upfront failure.");
            Assert.False(File.Exists(prod1ZipPath), "Set 1 zip must not have been created on upfront failure.");

            if (preCreateZip)
            {
                Assert.True(File.Exists(prod2ZipPath), "Pre-existing later set zip must remain.");
                var actualZipBytes = await File.ReadAllBytesAsync(prod2ZipPath);
                Assert.Equal(laterCollisionBytes, actualZipBytes);
            }
            else
            {
                Assert.True(Directory.Exists(prod2DirPath), "Pre-existing later set directory must remain.");
                Assert.True(File.Exists(internalSentinelPath), "Pre-existing internal file must remain.");
                var actualInternalBytes = await File.ReadAllBytesAsync(internalSentinelPath);
                Assert.Equal(laterCollisionBytes, actualInternalBytes);
            }

            Assert.True(File.Exists(outerSentinelPath), "Outer sentinel file must be preserved.");
            var actualOuterBytes = await File.ReadAllBytesAsync(outerSentinelPath);
            Assert.Equal(outerSentinelBytes, actualOuterBytes);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerateAsync_UnownedLaterSetCollisionAfterUpfrontChecks_CleansOwnedEarlierSetsAndPreservesCollision(bool collideZip)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdLaterCollision_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var outerSentinelBytes = new byte[] { 0x99, 0x88, 0x77, 0x66 };
            var outerSentinelPath = Path.Combine(tempDir, "unowned_outer.bin");
            await File.WriteAllBytesAsync(outerSentinelPath, outerSentinelBytes);

            var collisionSentinelBytes = new byte[] { 0xCA, 0xFE, 0xBA, 0xBE };
            var prod2DirPath = Path.Combine(tempDir, "PROD_2");
            var prod2ZipPath = Path.Combine(tempDir, "PROD_2.zip");
            var internalCollisionPath = Path.Combine(prod2DirPath, "unowned_internal.bin");

            var request = CreateRequest(count: 2, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with
            {
                ProductionZip = true,
                ProductionId = "PROD_1,PROD_2",
                RollingCount = 2,
            };

            var innerMaterializer = new ProductionFileMaterializer();
            var decorator = new FaultingMaterializerDecorator(innerMaterializer);
            decorator.OnCreateZipAsync = async (sourceDir, zipPath, method, ct) =>
            {
                await innerMaterializer.CreateZipAsync(sourceDir, zipPath, method, ct);

                if (collideZip)
                {
                    await File.WriteAllBytesAsync(prod2ZipPath, collisionSentinelBytes, ct);
                }
                else
                {
                    Directory.CreateDirectory(prod2DirPath);
                    await File.WriteAllBytesAsync(internalCollisionPath, collisionSentinelBytes, ct);
                }
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, decorator, new HashComputer()));

            Assert.Contains("already exists", ex.Message, StringComparison.OrdinalIgnoreCase);

            var prod1DirPath = Path.Combine(tempDir, "PROD_1");
            var prod1ZipPath = Path.Combine(tempDir, "PROD_1.zip");

            Assert.False(Directory.Exists(prod1DirPath), "Completed owned set 1 directory must be cleaned up when set 2 collides.");
            Assert.False(File.Exists(prod1ZipPath), "Completed owned set 1 zip must be cleaned up when set 2 collides.");

            if (collideZip)
            {
                Assert.True(File.Exists(prod2ZipPath), "Unowned colliding zip must be preserved.");
                var actualZipBytes = await File.ReadAllBytesAsync(prod2ZipPath);
                Assert.Equal(collisionSentinelBytes, actualZipBytes);
            }
            else
            {
                Assert.True(Directory.Exists(prod2DirPath), "Unowned colliding directory must be preserved.");
                Assert.True(File.Exists(internalCollisionPath), "Unowned file in colliding directory must be preserved.");
                var actualInternalBytes = await File.ReadAllBytesAsync(internalCollisionPath);
                Assert.Equal(collisionSentinelBytes, actualInternalBytes);
            }

            Assert.True(File.Exists(outerSentinelPath), "Outer sentinel file must be preserved.");
            var actualOuterBytes = await File.ReadAllBytesAsync(outerSentinelPath);
            Assert.Equal(outerSentinelBytes, actualOuterBytes);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_ValidationFailure_ThrowsValidationFailedExceptionAndLeavesArtifactsForInspection()
    {
        // Tests lines 666-669: validation failure throws ValidationFailedException
        // and leaves the production directory intact for inspection (no cleanup for ValidationFailedException, lines 159-192)
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdValidationFail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sentinelBytes = new byte[] { 0x11, 0x22, 0x33, 0x44 };
            var sentinelPath = Path.Combine(tempDir, "unowned_sentinel.bin");
            await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);

            var request = CreateRequest(count: 1, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with { ProductionZip = true, ProductionId = "PROD_VALIDATION" };

            // Decorator that makes validation fail by not writing native files
            // (DAT will reference them but they won't exist on disk)
            var innerMaterializer = new ProductionFileMaterializer();
            var decorator = new FaultingMaterializerDecorator(innerMaterializer)
            {
                OnWriteBytesAsync = (path, content, ct) =>
                {
                    // Skip writing native files (they're written to NATIVES/ directory)
                    if (path.Contains("NATIVES", StringComparison.Ordinal) && path.EndsWith(".pdf", StringComparison.Ordinal))
                    {
                        // Don't write the native file - validation will fail because it's missing
                        return Task.FromResult(true); // Handled - suppress inner call
                    }
                    return Task.FromResult(false); // Not handled - let decorator call inner
                }
            };

            var ex = await Assert.ThrowsAsync<Validation.ValidationFailedException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, decorator, new HashComputer()));

            Assert.Contains("Production Set validation failed", ex.Message);

            // ValidationFailedException does NOT trigger cleanup (line 159: ex is not ValidationFailedException)
            // The production directory is left intact for inspection
            // The zip is NOT created because validation runs before zip creation (line 266)
            var prodDirPath = Path.Combine(tempDir, "PROD_VALIDATION");
            var prodZipPath = Path.Combine(tempDir, "PROD_VALIDATION.zip");

            Assert.True(Directory.Exists(prodDirPath), "Production directory must be left for inspection on validation failure.");
            Assert.False(File.Exists(prodZipPath), "Production zip is not created when validation fails (validation runs before zip creation).");
            Assert.True(File.Exists(sentinelPath), "Unowned sentinel file must be preserved.");

            // Verify validation report exists
            var reportPath = Path.Combine(prodDirPath, "_validation_report.json");
            Assert.True(File.Exists(reportPath), "Validation report must exist.");
            var reportJson = await File.ReadAllTextAsync(reportPath);
            Assert.Contains("failed", reportJson, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PathExistence", reportJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_RollingSetValidationFailureOnSecondSet_LeavesAllArtifactsForInspection()
    {
        // A ValidationFailedException is intentionally not cleaned up: both the completed
        // first set and the partial failed set stay on disk for inspection.
        var tempDir = Path.Combine(Path.GetTempPath(), "ProdRollingValidationFail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var sentinelBytes = new byte[] { 0x55, 0x66, 0x77, 0x88 };
            var sentinelPath = Path.Combine(tempDir, "unowned_sentinel.bin");
            await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);

            var request = CreateRequest(count: 1, fileType: "pdf", outputPath: tempDir);
            request.Production = request.Production with
            {
                ProductionZip = true,
                ProductionId = "PROD_1,PROD_2",
                RollingCount = 2,
            };

            var innerMaterializer = new ProductionFileMaterializer();
            var decorator = new FaultingMaterializerDecorator(innerMaterializer)
            {
                OnWriteBytesAsync = (path, content, ct) =>
                {
                    // Skip writing native files for the second set only
                    if (path.Contains("PROD_2", StringComparison.Ordinal) && path.Contains("NATIVES", StringComparison.Ordinal) && path.EndsWith(".pdf", StringComparison.Ordinal))
                    {
                        // Don't write the native file - validation will fail because it's missing
                        return Task.FromResult(true); // Handled - suppress inner call
                    }
                    return Task.FromResult(false); // Not handled - let decorator call inner
                }
            };

            var ex = await Assert.ThrowsAsync<Validation.ValidationFailedException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, decorator, new HashComputer()));

            Assert.Contains("Production Set validation failed", ex.Message);

            // ValidationFailedException does NOT trigger cleanup (line 159)
            // Both sets are left intact for inspection
            var prod1DirPath = Path.Combine(tempDir, "PROD_1");
            var prod1ZipPath = Path.Combine(tempDir, "PROD_1.zip");
            var prod2DirPath = Path.Combine(tempDir, "PROD_2");
            var prod2ZipPath = Path.Combine(tempDir, "PROD_2.zip");

            Assert.True(Directory.Exists(prod1DirPath), "Completed set 1 directory must be left for inspection on validation failure.");
            Assert.True(File.Exists(prod1ZipPath), "Completed set 1 zip must be left for inspection on validation failure.");
            Assert.True(Directory.Exists(prod2DirPath), "Partial set 2 directory must be left for inspection on validation failure.");
            Assert.False(File.Exists(prod2ZipPath), "Set 2 zip is not created when validation fails (validation runs before zip creation).");
            Assert.True(File.Exists(sentinelPath), "Unowned sentinel file must be preserved.");

            // Verify validation report exists for set 2
            var reportPath = Path.Combine(prod2DirPath, "_validation_report.json");
            Assert.True(File.Exists(reportPath), "Validation report must exist for failed set.");
            var reportJson = await File.ReadAllTextAsync(reportPath);
            Assert.Contains("failed", reportJson, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PathExistence", reportJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }


    [Fact]
    public async Task GenerateAsync_ContinuousRollingStartOverflow_FailsCleanlyAndCleansUpCompletedSet()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 2, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { RollingCount = 2, ProductionId = "FIRST,SECOND" };
        request.Bates = request.Bates! with { Start = long.MaxValue - 3, Increment = 2 };

        var (exception, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer())));

        Assert.NotNull(exception);
        Assert.Contains("Error: Rolling Production Set 'FIRST' (1 of 2) failed:", stderr, StringComparison.Ordinal);
        Assert.Contains("Bates Number range for rolling set 2 is outside the supported 64-bit range.", stderr, StringComparison.Ordinal);
        Assert.Contains(materializer.DeletedDirectories, path => path.EndsWith("FIRST", StringComparison.Ordinal));
        Assert.DoesNotContain(materializer.WrittenTexts, item => item.path.Contains("SECOND", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_ContinuousRollingSingleSetAtBatesMax_CompletesWithoutUnusedNextStart()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 1, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { RollingCount = 1, ProductionId = "ONLY" };
        request.Bates = request.Bates! with { Start = long.MaxValue, Increment = 1 };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
        Assert.Contains(materializer.WrittenBytes, item => item.path.Contains("ONLY", StringComparison.Ordinal) && item.path.EndsWith(".pdf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_ContinuousRollingNextSetHasExplicitStart_SkipsUnusedNextStart()
    {
        var materializer = new FakeMaterializer();
        var request = CreateRequest(count: 2, fileType: "pdf", outputPath: Path.GetTempPath());
        request.Production = request.Production with { RollingCount = 2, ProductionId = "FIRST,SECOND" };
        request.Bates = request.Bates! with
        {
            Start = long.MaxValue - 3,
            Increment = 2,
            Starts = new[] { long.MaxValue - 3, 100L },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(request, materializer, new HashComputer());

        Assert.NotNull(result);
        Assert.Contains(materializer.WrittenBytes, item => item.path.EndsWith("DOC00000100.pdf", StringComparison.Ordinal));
        Assert.Contains(materializer.WrittenBytes, item => item.path.EndsWith("DOC00000102.pdf", StringComparison.Ordinal));
    }

    private sealed class FakeMaterializer : IFileMaterializer
    {
        public bool DirectoryExistsResult { get; set; }
        public bool FileExistsResult { get; set; }
        public List<string> CreatedDirectories { get; } = new();
        public List<string> DeletedDirectories { get; } = new();
        public List<string> DeletedFiles { get; } = new();
        public List<(string path, byte[] content)> WrittenBytes { get; } = new();
        public List<(string path, string text, Encoding encoding)> WrittenTexts { get; } = new();
        public List<FileData> FileDataItems { get; } = new();
        public List<(string path, byte[] content)> Attachments { get; } = new();

        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            this.CreatedDirectories.Add(path);
            return Task.CompletedTask;
        }

        public Task WriteBytesAsync(string path, byte[] content, CancellationToken cancellationToken = default)
        {
            this.WrittenBytes.Add((path, content));
            return Task.CompletedTask;
        }

        public Task WriteTextAsync(string path, string text, Encoding encoding, CancellationToken cancellationToken = default)
        {
            this.WrittenTexts.Add((path, text, encoding));
            return Task.CompletedTask;
        }

        public Stream OpenWriteStream(string path)
        {
            return new FakeStream();
        }

        public void AddFileData(FileData data)
        {
            this.FileDataItems.Add(data);
        }

        public Task WriteChildAttachmentAsync(string childNativePath, (string filename, byte[] content) attach, CancellationToken cancellationToken = default)
        {
            this.Attachments.Add((childNativePath, attach.content));
            return Task.CompletedTask;
        }

        public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            this.DeletedDirectories.Add(path);
            return Task.CompletedTask;
        }

        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
        {
            this.DeletedFiles.Add(path);
            return Task.CompletedTask;
        }

        public Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(this.DirectoryExistsResult);
        }

        public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(this.FileExistsResult);
        }

        public bool ShouldValidate => false;

        public Task CreateZipAsync(string sourceDir, string zipPath, Config.ZipCompressionMethod method, CancellationToken cancellationToken = default)
        {
            this.ZipCreated = true;
            return Task.CompletedTask;
        }

        public bool ZipCreated { get; private set; }

        public Task CreateZipAsync(string sourceDir, string zipPath, CancellationToken cancellationToken = default)
        {
            this.ZipCreated = true;
            return Task.CompletedTask;
        }
    }


    private sealed class FakeStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    /// <summary>
    /// Splits a golden manifest into comparable lines, dropping the <c>.json</c> artifacts the
    /// parity check excludes (notably the wall-clock-dependent <c>_manifest.json</c>).
    /// The <c>'\r'</c> trim is required: the harness joins lines with
    /// <c>StringBuilder.AppendLine()</c> (<c>Environment.NewLine</c>), so on Windows every line
    /// except the last keeps a trailing <c>'\r'</c> after splitting on <c>'\n'</c> and the
    /// <c>.json</c> suffix check would never match.
    /// </summary>
    internal static string[] FilterNonJsonManifestLines(string manifest)
    {
        return manifest
            .Split('\n')
            .Select(static line => line.TrimEnd('\r'))
            .Where(static line => !line.EndsWith(".json", StringComparison.Ordinal))
            .ToArray();
    }

    [Fact]
    public async Task GenerateAsync_WithTiffChaos_MutatesEmittedNativeTiffBytes()
    {
        var cleanOutput = Path.Combine(Path.GetTempPath(), "tiff-clean-" + Guid.NewGuid().ToString("N"));
        var chaosOutput = Path.Combine(Path.GetTempPath(), "tiff-chaos-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cleanRequest = CreateRequest(1, "tiff", cleanOutput);
            cleanRequest.Production = cleanRequest.Production with { ProductionId = "PROD001" };
            cleanRequest.Metadata = new MetadataConfig { Seed = 42 };
            await ProductionSetOrchestrator.GenerateAsync(cleanRequest, new ProductionFileMaterializer(), new HashComputer());

            var chaosRequest = CreateRequest(1, "tiff", chaosOutput);
            chaosRequest.Production = chaosRequest.Production with { ProductionId = "PROD001" };
            chaosRequest.Metadata = new MetadataConfig { Seed = 42 };
            chaosRequest.Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "tiff-strip-offset",
            };
            await ProductionSetOrchestrator.GenerateAsync(chaosRequest, new ProductionFileMaterializer(), new HashComputer());

            var cleanTiff = Directory.GetFiles(Path.Combine(cleanOutput, "PROD001", "NATIVES"), "*.tif*", SearchOption.AllDirectories).Single();
            var chaosTiff = Directory.GetFiles(Path.Combine(chaosOutput, "PROD001", "NATIVES"), "*.tif*", SearchOption.AllDirectories).Single();

            byte[] cleanBytes = await File.ReadAllBytesAsync(cleanTiff);
            byte[] chaosBytes = await File.ReadAllBytesAsync(chaosTiff);
            Assert.False(cleanBytes.SequenceEqual(chaosBytes));
        }
        finally
        {
            if (Directory.Exists(cleanOutput)) Directory.Delete(cleanOutput, true);
            if (Directory.Exists(chaosOutput)) Directory.Delete(chaosOutput, true);
        }
    }

    [Fact]
    public async Task GenerateAsync_WithEmlAttachments_WritesChildAttachmentExtractedText()
    {
        var output = Path.Combine(Path.GetTempPath(), "child-attach-text-" + Guid.NewGuid().ToString("N"));
        try
        {
            var request = CreateRequest(1, "eml", output);
            request.Production = request.Production with { ProductionId = "PROD001" };
            request.Metadata = new MetadataConfig { Seed = 42, WithFamilies = true };
            request.LoadFile = new LoadFileConfig { Encoding = "UTF-8", AttachmentRate = 100 };

            await ProductionSetOrchestrator.GenerateAsync(request, new ProductionFileMaterializer(), new HashComputer());

            var expectedChildBates = Zipper.LoadFiles.FamilyPlan.GetChildId("DOC00000001", 1);
            var childTextPath = Path.Combine(output, "PROD001", "TEXT", "VOL001", $"{expectedChildBates}.txt");
            Assert.True(File.Exists(childTextPath), $"Expected child text file at {childTextPath}");
            Assert.Equal($"Extracted text for attachment {expectedChildBates}.", await File.ReadAllTextAsync(childTextPath));
        }
        finally
        {
            if (Directory.Exists(output)) Directory.Delete(output, true);
        }
    }

    private static FileGenerationRequest CreateRequest(int count, string fileType, string outputPath)
    {
        return new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = outputPath,
                FileCount = count,
                FileType = fileType,
            },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                VolumeSize = 5000,
                RedactedProduction = false,
                WithheldNativePolicy = "keep-native",
                SourcePathMode = Config.SourcePathMode.Bates,
            },
            Metadata = new MetadataConfig { Seed = null },
            Bates = new BatesNumberConfig
            {
                Prefix = "DOC",
                Start = 1,
                Digits = 8,
                Increment = 1,
            },
            Hash = new HashConfig
            {
                Mode = Config.HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm>(),
            },
            LoadFile = new LoadFileConfig
            {
                Encoding = "UTF-8",
            },
        };
    }

    [Fact]
    public async Task GenerateAsync_RollingCountZero_ClampsToOneProduction()
    {
        var output = Path.Combine(Path.GetTempPath(), $"zipper_roll0_{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            var request = CreateRequest(2, "pdf", output);
            request.Production = request.Production with { RollingCount = 0, ProductionId = "PROD001" };

            var result = await ProductionSetOrchestrator.GenerateAsync(request, new ProductionFileMaterializer(), new HashComputer());

            Assert.Equal(2, result.TotalDocuments);
            Assert.True(Directory.Exists(Path.Combine(output, "PROD001")));
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_ProductionZipAlreadyExists_ThrowsInvalidOperationException()
    {
        var output = Path.Combine(Path.GetTempPath(), $"zipper_pzip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            var request = CreateRequest(2, "pdf", output);
            request.Production = request.Production with { ProductionZip = true, ProductionId = "PRODZIP" };
            var existingZip = Path.Combine(output, "PRODZIP.zip");
            await File.WriteAllBytesAsync(existingZip, new byte[] { 0x50, 0x4B, 0x05, 0x06 });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ProductionSetOrchestrator.GenerateAsync(request, new ProductionFileMaterializer(), new HashComputer()));

            Assert.Contains("Production zip already exists", ex.Message, StringComparison.Ordinal);
            Assert.Contains("PRODZIP.zip", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_RollingBatesRestartWithPerProductionStartsAndPrefixes_UsesEachConfiguredStartAndPrefix()
    {
        var output = Path.Combine(Path.GetTempPath(), $"zipper_roll1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            var request = CreateRequest(2, "pdf", output);
            request.Production = request.Production with
            {
                RollingCount = 2,
                RollingBatesMode = Config.RollingBatesMode.Restart,
                ProductionId = "ROLL001",
            };
            request.Bates = new BatesNumberConfig
            {
                Prefix = "FALLBACK",
                Start = 50,
                Digits = 4,
                Increment = 1,
                Prefixes = ["PA", "PB"],
                Starts = [10, 200],
            };

            var lastResult = await ProductionSetOrchestrator.GenerateAsync(request, new ProductionFileMaterializer(), new HashComputer());

            Assert.Equal(2, lastResult.TotalDocuments);
            var firstDat = await File.ReadAllTextAsync(Path.Combine(output, "ROLL001", "DATA", "loadfile.dat"));
            var secondDat = await File.ReadAllTextAsync(Path.Combine(output, "ROLL002", "DATA", "loadfile.dat"));
            Assert.Contains("PA0010", firstDat, StringComparison.Ordinal);
            Assert.Contains("PA0011", firstDat, StringComparison.Ordinal);
            Assert.Contains("PB0200", secondDat, StringComparison.Ordinal);
            Assert.Contains("PB0201", secondDat, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, true);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_RollingBatesRestartWithFewerStartsThanRollingCount_FallsBackToBaseStartAndPrefix()
    {
        var output = Path.Combine(Path.GetTempPath(), $"zipper_roll2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            var request = CreateRequest(2, "pdf", output);
            request.Production = request.Production with
            {
                RollingCount = 2,
                RollingBatesMode = Config.RollingBatesMode.Restart,
                ProductionId = "ROLLFB001",
            };
            request.Bates = new BatesNumberConfig
            {
                Prefix = "BASE",
                Start = 5,
                Digits = 4,
                Increment = 1,
                Prefixes = ["ONLY1"],
                Starts = [99],
            };

            var lastResult = await ProductionSetOrchestrator.GenerateAsync(request, new ProductionFileMaterializer(), new HashComputer());

            Assert.Equal(2, lastResult.TotalDocuments);
            var firstDat = await File.ReadAllTextAsync(Path.Combine(output, "ROLLFB001", "DATA", "loadfile.dat"));
            var secondDat = await File.ReadAllTextAsync(Path.Combine(output, "ROLLFB002", "DATA", "loadfile.dat"));
            Assert.Contains("ONLY10099", firstDat, StringComparison.Ordinal);
            Assert.Contains("BASE0005", secondDat, StringComparison.Ordinal);
            Assert.Contains("BASE0006", secondDat, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, true);
            }
        }
    }
}
