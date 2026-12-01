using Xunit;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class StandardModeTests
{
    [Fact]
    public async Task RunAsync_WithValidRequest_LogsConfigAndResult()
    {
        var mode = new StandardMode((req, ct) => Task.FromResult(new FileGenerationResult
        {
            GenerationTime = TimeSpan.FromSeconds(5),
            FilesPerSecond = 100.0,
            ZipFilePath = "/out/test.zip",
            ActualZipSize = 1024,
            ZipSizeVerification = new ZipSizeVerificationResult(true, 0.0)
        }));

        var request = new FileGenerationRequest
        {
            Output = new Config.OutputConfig
            {
                FileType = "pdf",
                FileCount = 5,
                OutputPath = "/out",
                Folders = 1
            },
            LoadFile = new Config.LoadFileConfig
            {
                Encoding = "utf-8",
                Distribution = DistributionType.Proportional
            }
        };

        var (consoleOutput, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        Assert.True(consoleOutput.Contains("Starting parallel file generation...", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Generation complete in 5.0 seconds.", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Archive created: /out/test.zip", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Performance: 100.0 files/second", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ConcordanceOnly_ValidatesDatPath()
    {
        var directory = Directory.CreateTempSubdirectory("zipper-concordance-");
        try
        {
            var loadFilePath = Path.Combine(directory.FullName, "load.dat");
            await File.WriteAllTextAsync(loadFilePath, "\u00feCOLUMN_A\u00fe\u0014\u00feCOLUMN_B\u00fe\r\n\u00fevalue\u00fe\r\n");
            var mode = new StandardMode((_, _) => Task.FromResult(new FileGenerationResult
            {
                LoadFilePath = loadFilePath,
            }));
            var request = new FileGenerationRequest
            {
                LoadFile = new LoadFileConfig { Formats = [LoadFileFormat.Concordance] },
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => mode.RunAsync(request));

            Assert.Equal("Post-generation validation failed.", exception.Message);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_WithChaosModeAndNoEmailsOrTiffs_ThrowsInvalidOperationException()
    {
        var mode = new StandardMode((req, ct) => Task.FromResult(new FileGenerationResult()));
        var request = new FileGenerationRequest
        {
            Chaos = new Config.ChaosConfig
            {
                ChaosMode = true
            }
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => mode.RunAsync(request, CancellationToken.None));
        Assert.Contains("--loadfile-only", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--type eml", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--type tiff", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pdf", "cross-format-desync")]
    [InlineData("pdf", "broken-families")]
    public async Task RunAsync_WithChaosModeAndCrossFormatScenarioWithoutLoadfileOnly_ThrowsInvalidOperationException(string fileType, string scenario)
    {
        var mode = new StandardMode((req, ct) => Task.FromResult(new FileGenerationResult()));
        var request = new FileGenerationRequest
        {
            Output = new Config.OutputConfig { FileType = fileType },
            Chaos = new Config.ChaosConfig
            {
                ChaosMode = true,
                ChaosScenario = scenario,
            }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => mode.RunAsync(request, CancellationToken.None));
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task RunAsync_WithChaosModeAndEmailOrTiffGeneration_DoesNotThrow(string fileType)
    {
        var mode = new StandardMode((req, ct) => Task.FromResult(new FileGenerationResult()));
        var request = new FileGenerationRequest
        {
            Output = new Config.OutputConfig { FileType = fileType },
            Chaos = new Config.ChaosConfig
            {
                ChaosMode = true
            }
        };

        var (stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));
        Assert.Contains("Generation complete", stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task RunAsync_WithChaosModeAndNativeTypeInFileTypeMix_DoesNotThrow(string nativeType)
    {
        var mode = new StandardMode((req, ct) => Task.FromResult(new FileGenerationResult()));
        var request = new FileGenerationRequest
        {
            Output = CreateMixedOutput(nativeType),
            Chaos = new Config.ChaosConfig
            {
                ChaosMode = true
            }
        };

        var (stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));
        Assert.Contains("Generation complete", stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task RunAsync_WithChaosModeAndNativeTypeInSourceFileTypes_DoesNotThrow(string nativeType)
    {
        var mode = new StandardMode((req, ct) => Task.FromResult(new FileGenerationResult()));
        var request = new FileGenerationRequest
        {
            Output = new Config.OutputConfig
            {
                FileType = "pdf",
                SourceFileTypes = new[] { "pdf", nativeType },
            },
            Chaos = new Config.ChaosConfig
            {
                ChaosMode = true
            }
        };

        var (stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));
        Assert.Contains("Generation complete", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_WithChaosModeAndLoadfileOnlyFlagButNoNativeType_ThrowsInvalidOperationException()
    {
        var mode = new StandardMode((req, ct) => Task.FromResult(new FileGenerationResult()));
        var request = new FileGenerationRequest
        {
            Output = new Config.OutputConfig { FileType = "pdf" },
            LoadfileOnly = true,
            Chaos = new Config.ChaosConfig
            {
                ChaosMode = true,
                ChaosScenario = "cross-format-desync",
            }
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => mode.RunAsync(request, CancellationToken.None));
    }

    [Fact]
    public void Constructor_WithNullGenerate_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new StandardMode(null!));
    }

    private static Config.OutputConfig CreateMixedOutput(string nativeType)
    {
        var ratios = new[]
        {
            new Config.FileTypeRatio { Type = "pdf", Weight = 1 },
            new Config.FileTypeRatio { Type = nativeType, Weight = 1 },
        };
        return new Config.OutputConfig
        {
            FileType = "pdf",
            FileTypeRatios = ratios,
            FileTypePlan = new Config.FileTypePlan(ratios, fileCount: 2),
        };
    }
}

[Collection("ConsoleTests")]
public class LoadFileOnlyModeTests
{
    [Fact]
    public async Task RunAsync_SingleConcordanceFormat_WhenPathLacksExtension_DoesNotThrow()
    {
        var mode = new LoadFileOnlyMode((_, _) => Task.FromResult(new LoadFileOnlyResult
        {
            LoadFilePath = "x",
            PropertiesFilePath = "loadfile_properties.json",
            TotalRecords = 1,
        }));
        var request = new FileGenerationRequest
        {
            LoadFile = new Config.LoadFileConfig
            {
                Formats = [LoadFileFormat.Concordance],
                Encoding = "UTF-8",
            },
            Output = new Config.OutputConfig
            {
                FileCount = 1,
                OutputPath = Path.GetTempPath(),
            },
            Delimiters = new Config.DelimiterConfig { EndOfLine = "CRLF" },
        };

        await mode.RunAsync(request);
    }

    [Theory]
    [InlineData(LoadFileFormat.Csv, "COLUMN_A,COLUMN_B\r\nvalue\r\n")]
    [InlineData(LoadFileFormat.Concordance, "\u00feCOLUMN_A\u00fe\u0014\u00feCOLUMN_B\u00fe\r\n\u00fevalue\u00fe\r\n")]
    public async Task RunAsync_MultiFormat_ValidatesEachDelimitedFileFromItsOwnPath(
        LoadFileFormat format,
        string invalidLoadFile)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var xmlPath = Path.Combine(tempDir, "loadfile.xml");
            await File.WriteAllTextAsync(xmlPath, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Root/>\r\n");
            string invalidPath = Path.Combine(tempDir, format == LoadFileFormat.Csv ? "loadfile.csv" : "loadfile.concordance.dat");
            await File.WriteAllTextAsync(invalidPath, invalidLoadFile);

            var mode = new LoadFileOnlyMode((_, _) => Task.FromResult(new LoadFileOnlyResult
            {
                LoadFilePath = xmlPath,
                PropertiesFilePath = Path.Combine(tempDir, "loadfile_properties.json"),
                TotalRecords = 1,
            }));
            var request = new FileGenerationRequest
            {
                LoadFile = new Config.LoadFileConfig
                {
                    Formats = [LoadFileFormat.EdrmXml, format],
                    Encoding = "UTF-8",
                },
                Output = new Config.OutputConfig
                {
                    FileCount = 1,
                    OutputPath = tempDir,
                },
                Delimiters = new Config.DelimiterConfig { EndOfLine = "CRLF" },
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => mode.RunAsync(request));

            Assert.Equal("Post-generation validation failed.", exception.Message);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_CrossFormatChaos_ValidatesExtraFormatFromSuffixedPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var datPath = Path.Combine(tempDir, "loadfile.dat");
            var optPath = Path.Combine(tempDir, "loadfile.opt");
            var csvPath = Path.Combine(tempDir, "loadfile_csv.csv");

            await File.WriteAllTextAsync(datPath, "DOCID\u0014AUTHOR\r\nDOC00000001\u0014Alice\r\n");
            await File.WriteAllTextAsync(optPath, "DOC00000001,VOL001,img.tif,Y,,,1\r\n");
            // Invalid CSV column count on the extra non-chaos format emitted by LoadFileOnlyGenerator.
            await File.WriteAllTextAsync(csvPath, "COLUMN_A,COLUMN_B\r\nonly_one_column\r\n");

            var sidecar = new
            {
                schemaVersion = 1,
                loadFile = "loadfile.dat",
                loadFileFormat = "dat",
                totalAnomalies = 0,
                invariants = new { expectedDataRecords = 1, remainingRecordsParseCleanly = true },
                anomalies = Array.Empty<object>(),
            };
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "loadfile_chaos_expectations.json"),
                System.Text.Json.JsonSerializer.Serialize(sidecar));

            var optSidecar = new
            {
                schemaVersion = 1,
                loadFile = "loadfile.opt",
                loadFileFormat = "opt",
                totalAnomalies = 0,
                invariants = new { expectedDataRecords = 1, remainingRecordsParseCleanly = true },
                anomalies = Array.Empty<object>(),
            };
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "loadfile.opt_chaos_expectations.json"),
                System.Text.Json.JsonSerializer.Serialize(optSidecar));

            var mode = new LoadFileOnlyMode((_, _) => Task.FromResult(new LoadFileOnlyResult
            {
                LoadFilePath = datPath,
                PropertiesFilePath = Path.Combine(tempDir, "loadfile_properties.json"),
                TotalRecords = 1,
            }));
            var request = new FileGenerationRequest
            {
                LoadFile = new Config.LoadFileConfig
                {
                    Formats = [LoadFileFormat.Dat, LoadFileFormat.Opt, LoadFileFormat.Csv],
                    Encoding = "UTF-8",
                },
                Output = new Config.OutputConfig
                {
                    FileCount = 1,
                    OutputPath = tempDir,
                },
                Delimiters = new Config.DelimiterConfig { EndOfLine = "CRLF" },
                Chaos = new Config.ChaosConfig
                {
                    ChaosMode = true,
                    ChaosScenario = "cross-format-desync",
                },
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => mode.RunAsync(request));

            Assert.Equal("Post-generation validation failed.", exception.Message);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_CrossFormatChaosWithOnlyExtraFormatRequested_StillValidatesPrimaryDat()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var datPath = Path.Combine(tempDir, "loadfile.dat");
            var csvPath = Path.Combine(tempDir, "loadfile_csv.csv");

            await File.WriteAllTextAsync(datPath, "DOCID\u0014AUTHOR\r\nDOC00000001\u0014Alice\r\n");
            await File.WriteAllTextAsync(csvPath, "DOCID,AUTHOR\r\nDOC00000001,Alice\r\n");

            // The sidecar expects two data records, but the produced DAT has one.
            var datSidecar = new
            {
                schemaVersion = 1,
                loadFile = "loadfile.dat",
                loadFileFormat = "dat",
                totalAnomalies = 0,
                invariants = new { expectedDataRecords = 2, remainingRecordsParseCleanly = true },
                anomalies = Array.Empty<object>(),
            };
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "loadfile_chaos_expectations.json"),
                System.Text.Json.JsonSerializer.Serialize(datSidecar));

            var mode = new LoadFileOnlyMode((_, _) => Task.FromResult(new LoadFileOnlyResult
            {
                LoadFilePath = datPath,
                PropertiesFilePath = Path.Combine(tempDir, "loadfile_properties.json"),
                TotalRecords = 1,
            }));
            var request = new FileGenerationRequest
            {
                LoadFile = new Config.LoadFileConfig
                {
                    Formats = [LoadFileFormat.Csv],
                    Encoding = "UTF-8",
                },
                Output = new Config.OutputConfig
                {
                    FileCount = 1,
                    OutputPath = tempDir,
                },
                Delimiters = new Config.DelimiterConfig { EndOfLine = "CRLF" },
                Chaos = new Config.ChaosConfig
                {
                    ChaosMode = true,
                    ChaosScenario = "cross-format-desync",
                },
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => mode.RunAsync(request));

            Assert.Equal("Post-generation validation failed.", exception.Message);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_CrossFormatChaosWithOptFirst_ResolvesAllFormatsAndPassesWhenValid()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var datPath = Path.Combine(tempDir, "loadfile.dat");
            var optPath = Path.Combine(tempDir, "loadfile.opt");
            var csvPath = Path.Combine(tempDir, "loadfile_csv.csv");

            await File.WriteAllTextAsync(datPath, "DOCID\u0014AUTHOR\r\nDOC00000001\u0014Alice\r\n");
            await File.WriteAllTextAsync(optPath, "DOC00000001,VOL001,img.tif,Y,,,1\r\n");
            await File.WriteAllTextAsync(csvPath, "DOCID,AUTHOR\r\nDOC00000001,Alice\r\n");

            var datSidecar = new
            {
                schemaVersion = 1,
                loadFile = "loadfile.dat",
                loadFileFormat = "dat",
                totalAnomalies = 0,
                invariants = new { expectedDataRecords = 1, remainingRecordsParseCleanly = true },
                anomalies = Array.Empty<object>(),
            };
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "loadfile_chaos_expectations.json"),
                System.Text.Json.JsonSerializer.Serialize(datSidecar));

            var optSidecar = new
            {
                schemaVersion = 1,
                loadFile = "loadfile.opt",
                loadFileFormat = "opt",
                totalAnomalies = 0,
                invariants = new { expectedDataRecords = 1, remainingRecordsParseCleanly = true },
                anomalies = Array.Empty<object>(),
            };
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "loadfile.opt_chaos_expectations.json"),
                System.Text.Json.JsonSerializer.Serialize(optSidecar));

            int generationCalls = 0;
            var mode = new LoadFileOnlyMode((_, _) =>
            {
                generationCalls++;
                return Task.FromResult(new LoadFileOnlyResult
                {
                    LoadFilePath = datPath,
                    PropertiesFilePath = Path.Combine(tempDir, "loadfile_properties.json"),
                    TotalRecords = 1,
                });
            });
            var request = new FileGenerationRequest
            {
                LoadFile = new Config.LoadFileConfig
                {
                    Formats = [LoadFileFormat.Opt, LoadFileFormat.Dat, LoadFileFormat.Csv],
                    Encoding = "UTF-8",
                },
                Output = new Config.OutputConfig
                {
                    FileCount = 1,
                    OutputPath = tempDir,
                },
                Delimiters = new Config.DelimiterConfig { EndOfLine = "CRLF" },
                Chaos = new Config.ChaosConfig
                {
                    ChaosMode = true,
                    ChaosScenario = "cross-format-desync",
                },
            };

            await mode.RunAsync(request);

            Assert.Equal(1, generationCalls);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_WithValidRequest_LogsResult()
    {
        var mode = new LoadFileOnlyMode((req, ct) => Task.FromResult(new LoadFileOnlyResult
        {
            LoadFilePath = "/out/test.dat",
            PropertiesFilePath = "/out/test.json",
            TotalRecords = 42,
            GenerationTime = TimeSpan.FromSeconds(2.5)
        }));

        var request = new FileGenerationRequest
        {
            LoadFile = new Config.LoadFileConfig
            {
                Formats = new List<LoadFileFormat> { LoadFileFormat.Dat },
                Encoding = "utf-8"
            },
            Output = new Config.OutputConfig
            {
                FileCount = 42,
                OutputPath = "/out"
            },
            Delimiters = new Config.DelimiterConfig
            {
                EndOfLine = "\r\n"
            }
        };

        var (consoleOutput, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        Assert.True(consoleOutput.Contains("Starting loadfile-only generation...", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Generation complete in 2.5 seconds.", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Load file: /out/test.dat", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Properties: /out/test.json", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Records: 42", StringComparison.Ordinal));
    }

    [Fact]
    public void Constructor_WithNullGenerate_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new LoadFileOnlyMode(null!));
    }
}

[Collection("ConsoleTests")]
public class ProductionSetModeTests
{
    [Fact]
    public async Task RunAsync_WithValidRequest_LogsProductionDetails()
    {
        var mode = new ProductionSetMode((req, ct) => Task.FromResult(new ProductionSetResult
        {
            ProductionPath = "/out/prod",
            ZipFilePath = "/out/prod.zip",
            DatFilePath = "/out/prod/prod.dat",
            OptFilePath = "/out/prod/prod.opt",
            ManifestPath = "/out/prod/manifest.txt",
            TotalDocuments = 3,
            BatesRange = "TST00000001-TST00000003",
            VolumeCount = 1,
            GenerationTime = TimeSpan.FromSeconds(3.5)
        }));

        var request = new FileGenerationRequest
        {
            Output = new Config.OutputConfig
            {
                FileType = "pdf",
                FileCount = 3,
                OutputPath = "/out"
            },
            Production = new Config.ProductionConfig
            {
                VolumeSize = 1000,
                ProductionZip = true
            },
            Bates = new BatesNumberConfig { Prefix = "TST", Start = 1, Digits = 8 }
        };

        var (consoleOutput, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        Assert.True(consoleOutput.Contains("Starting production set generation...", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Production set complete in 3.5 seconds.", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Production: /out/prod", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Documents: 3", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Bates Range: TST00000001-TST00000003", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Volumes: 1", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("DAT: /out/prod/prod.dat", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("OPT: /out/prod/prod.opt", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("Manifest: /out/prod/manifest.txt", StringComparison.Ordinal));
        Assert.True(consoleOutput.Contains("ZIP: /out/prod.zip", StringComparison.Ordinal));
    }

    [Fact]
    public void Constructor_WithNullGenerate_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ProductionSetMode(null!));
    }
}
