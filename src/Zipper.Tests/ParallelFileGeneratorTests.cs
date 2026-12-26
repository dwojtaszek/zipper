using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;
using Zipper.Config;
using Zipper.Tests.TestHelpers;

namespace Zipper.Tests;

public class ParallelFileGeneratorTests
{
    [Fact]
    public async Task GenerateFilesAsync_ShouldCreateCorrectCount()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var result = await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 10,
                    FileType = "pdf",
                    Folders = 2,
                    Concurrency = 2,
                },
            });

            Assert.Equal(10, result.FilesGenerated);
            ZipAssert.AssertValidZip(result.ZipFilePath, 10);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    [Theory]
    [InlineData(ZipCompressionMethod.Deflate)]
    [InlineData(ZipCompressionMethod.BZip2)]
    public async Task GenerateFilesAsync_WithTargetZipSize_PadsFilesToReachTargetSize(ZipCompressionMethod method)
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            // Request a 1MB ZIP file
            var targetSize = 1_000_000; // 1MB
            var generator = new ParallelFileGenerator();
            var result = await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 10,
                    FileType = "pdf",
                    Folders = 2,
                    Concurrency = 2,
                    TargetZipSize = targetSize,
                    CompressionMethod = method,
                },
            });

            Assert.Equal(10, result.FilesGenerated);
            Assert.True(File.Exists(result.ZipFilePath));

            // REQ-025: the final archive must fall within +/-10% of the target.
            // Padding is random/incompressible, so the compressed result tracks
            // the target closely; assert both-sided tolerance, not just a floor.
            var actualSize = new FileInfo(result.ZipFilePath).Length;
            var deviation = Math.Abs(actualSize - targetSize) / (double)targetSize;
            Assert.True(
                deviation <= 0.10,
                $"ZIP size {actualSize} bytes deviates {deviation:P1} from target {targetSize} bytes (REQ-025 allows +/-10%)");

            // Verify files were created (padding increases file sizes)
            using var archive = System.IO.Compression.ZipFile.OpenRead(result.ZipFilePath);
            Assert.Equal(10, archive.Entries.Count);

            // Verify entries have non-trivial sizes due to padding
            foreach (var entry in archive.Entries)
            {
                Assert.True(
                    entry.CompressedLength > 1000,
                    $"Entry {entry.FullName} has compressed length {entry.CompressedLength}, expected > 1000 bytes due to padding");
            }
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
    public async Task GenerateFilesAsync_WithImpossibleTargetSize_ThrowsInvalidOperationException()
    {
        // REQ-026: When estimated minimum compressed size already exceeds target, abort immediately.
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            // Request a very small target size (1KB) with many files — impossible to fit
            var generator = new ParallelFileGenerator();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                generator.GenerateFilesAsync(new FileGenerationRequest
                {
                    Output = new OutputConfig
                    {
                        OutputPath = outputPath,
                        FileCount = 100,
                        FileType = "pdf",
                        Folders = 1,
                        Concurrency = 1,
                        TargetZipSize = 100, // 100 bytes — impossibly small for 100 PDFs,
                    },
                }));

            Assert.Contains("target ZIP size", ex.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(outputPath));
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    // === C1: Bounded work channel prevents OOM at scale ===
    [Fact]
    public async Task GenerateFilesAsync_LargeFileCount_DoesNotDeadlock()
    {
        // C1 regression: unbounded work channel materialized ALL work items upfront,
        // causing OOM. Bounded channel with backpressure must still complete.
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var task = generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 1000,
                    FileType = "pdf",
                    Folders = 5,
                    Concurrency = 4,
                },
            });

            var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(60))) == task;
            Assert.True(completed, "GenerateFilesAsync with 1000 files did not complete within 60s (possible deadlock from bounded channel)");

            var result = await task;
            Assert.Equal(1000, result.FilesGenerated);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    // === B3: Padding truncation must not corrupt subsequent files ===
    [Fact]
    public async Task GenerateFilesAsync_MultipleFilesWithPadding_AllFilesGenerated()
    {
        // B3 regression: padding per file must apply independently.
        // Previous code mutated shared paddingPerFile var on cap.
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var result = await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 25,
                    FileType = "pdf",
                    Folders = 2,
                    Concurrency = 4,
                    TargetZipSize = 2_000_000,
                },
            });

            Assert.Equal(25, result.FilesGenerated);
            ZipAssert.AssertValidZip(result.ZipFilePath, 25);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    // === B1: Pipeline must not deadlock on errors ===
    [Fact]
    public async Task GenerateFilesAsync_CompletesWithinTimeout()
    {
        // B1 regression: fire-and-forget Task.Run in CreateWorkChannel could deadlock
        // if an exception prevented writer.Complete(). Verify pipeline always completes.
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var task = generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 5,
                    FileType = "pdf",
                    Folders = 1,
                    Concurrency = 2,
                },
            });

            var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30))) == task;
            Assert.True(completed, "GenerateFilesAsync did not complete within 30s timeout (possible deadlock)");

            var result = await task;
            Assert.Equal(5, result.FilesGenerated);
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
    public async Task GenerateFilesAsync_InvalidFolders_PropagatesException()
    {
        // B1 regression: exception inside CreateWorkChannel's Task.Run must propagate
        // via writer.Complete(ex), not hang the pipeline. Folders=0 triggers
        // ArgumentOutOfRangeException in FileDistributionHelper.GetFolderNumber.
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            {
                var task = generator.GenerateFilesAsync(new FileGenerationRequest
                {
                    Output = new OutputConfig
                    {
                        OutputPath = outputPath,
                        FileCount = 10,
                        FileType = "pdf",
                        Folders = 0,
                        Concurrency = 2,
                    },
                });

                var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30))) == task;
                Assert.True(completed, "GenerateFilesAsync did not complete within timeout (exception was swallowed, pipeline deadlocked)");

                var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => task);
                Assert.Equal("totalFolders", ex.ParamName);
            }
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
    public async Task GenerateFilesAsync_FileCountZero_ThrowsArgumentException()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
                generator.GenerateFilesAsync(new FileGenerationRequest
                {
                    Output = new OutputConfig
                    {
                        OutputPath = outputPath,
                        FileCount = 0,
                        FileType = "pdf",
                        Folders = 1,
                    },
                }));

            Assert.Contains("File count must be positive", ex.Message, StringComparison.Ordinal);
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
    public async Task GenerateFilesAsync_FileCountOne_GeneratesSingleFile()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var result = await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 1,
                    FileType = "pdf",
                    Folders = 1,
                },
            });

            Assert.Equal(1, result.FilesGenerated);
            ZipAssert.AssertValidZip(result.ZipFilePath, 1);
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
    public async Task GenerateFilesAsync_UnknownFileType_ThrowsInvalidOperationException()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                generator.GenerateFilesAsync(new FileGenerationRequest
                {
                    Output = new OutputConfig
                    {
                        OutputPath = outputPath,
                        FileCount = 5,
                        FileType = "unknown",
                        Folders = 1,
                    },
                }));

            Assert.Contains("Unknown file type", ex.Message, StringComparison.Ordinal);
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
    public async Task GenerateFilesAsync_ConcurrencyZero_UsesDefaultConcurrency()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var result = await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 10,
                    FileType = "pdf",
                    Folders = 1,
                    Concurrency = 0,
                },
            });

            Assert.Equal(10, result.FilesGenerated);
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
    public async Task GenerateFilesAsync_ConcurrencyExceedsFileCount_WorksCorrectly()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var result = await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 3,
                    FileType = "pdf",
                    Folders = 1,
                    Concurrency = 10,
                },
            });

            Assert.Equal(3, result.FilesGenerated);
            ZipAssert.AssertValidZip(result.ZipFilePath, 3);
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
    public async Task GenerateFilesAsync_NullOutputPath_ThrowsArgumentNullException()
    {
        var generator = new ParallelFileGenerator();
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = null!,
                    FileCount = 5,
                    FileType = "pdf",
                    Folders = 1,
                },
            }));
    }

    [Theory]
    [InlineData(10_485_760, 1000, 100, false, 104_357)]
    [InlineData(104_857_600, 1000, 1000, false, 104_357)]
    [InlineData(104_857_600, 1000, 500, false, 209_215)]
    public void CalculatePaddingPerFile_AtKnownInputs_ProducesPinnedValue(
        long targetSize, int baseSize, long fileCount, bool withText, long expectedPadding)
    {
        var generator = new ParallelFileGenerator();
        var result = generator.CalculatePaddingPerFile(targetSize, baseSize, fileCount, withText);
        Assert.Equal(expectedPadding, result);
    }

    [Theory]
    [InlineData(15_000, 1000, 10, false, 1_000)]
    [InlineData(15_000, 1000, 10, true, 950)]
    [InlineData(60_000, 1000, 10, false, 5_500)]
    public void CalculatePaddingPerFile_WithTargetBetweenHalvedAndDoubled_DoesNotThrowAndReturnsCorrectPadding(
        long targetSize, int baseSize, long fileCount, bool withText, long expectedPadding)
    {
        var generator = new ParallelFileGenerator();
        var result = generator.CalculatePaddingPerFile(targetSize, baseSize, fileCount, withText);
        Assert.Equal(expectedPadding, result);
    }

    [Theory]
    [InlineData(4_000, 1000, 10, false)]
    [InlineData(4_900, 1000, 10, true)]
    public void CalculatePaddingPerFile_WhenTargetBelowHalvedEstimate_ThrowsInvalidOperationException(
        long targetSize, int baseSize, long fileCount, bool withText)
    {
        var generator = new ParallelFileGenerator();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            generator.CalculatePaddingPerFile(targetSize, baseSize, fileCount, withText));
        Assert.Contains("target ZIP size", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CalculatePaddingPerFile_WithBZip2_UsesFortyPercentEstimate()
    {
        var generator = new ParallelFileGenerator();
        Assert.Equal(1600, generator.CalculatePaddingPerFile(20_000, 1000, 10, false, ZipCompressionMethod.BZip2));
        Assert.Throws<InvalidOperationException>(() =>
            generator.CalculatePaddingPerFile(3_999, 1000, 10, false, ZipCompressionMethod.BZip2));
    }

    [Fact]
    public void CalculatePaddingPerFile_WithStoreMethod_AccountsForNoCompressionRatio()
    {
        var generator = new ParallelFileGenerator();
        // With Store (1.0 ratio), base size 1000 * 10 = 10,000. Target 20,000 -> padding (20,000 - 10,000) / 10 = 1,000.
        var result = generator.CalculatePaddingPerFile(20_000, 1000, 10, false, ZipCompressionMethod.Store);
        Assert.Equal(1_000, result);

        // When target is below uncompressed size (e.g. 9,000 < 10,000), it must throw.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            generator.CalculatePaddingPerFile(9_000, 1000, 10, false, ZipCompressionMethod.Store));
        Assert.Contains("target ZIP size", ex.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 45000)]
    public async Task GenerateFilesAsync_ConsumerFaults_PipelineTerminatesWithException()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var faultingSink = new InMemorySink
            {
                IsFaulted = true,
                FaultException = new IOException("Simulated consumer fault")
            };
            var generator = new ParallelFileGenerator(faultingSink);

            // This should throw (not hang) because the consumer throws an exception
            var generationTask = generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 100,
                    FileType = "pdf",
                    Folders = 2,
                    Concurrency = 4,
                },
            });

            var completed = await Task.WhenAny(generationTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(completed == generationTask, "GenerateFilesAsync did not fail within timeout.");

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => generationTask);

            Assert.Equal("Simulated consumer fault", ex.Message);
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
    public void GenerateFileData_NonPlaceholderWithMaxPadding_TakesFallbackPath()
    {
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        var paddingPerFile = PerformanceConstants.MaxPaddingPerFile;
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "docx",
                FileCount = 1,
            }
        };
        var fileGenerator = new OfficeFileGenerator("docx");

        var fileData = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);

        // Correct path selection means it should not use MemoryPool rent and therefore MemoryOwner should be null
        Assert.Null(fileData.MemoryOwner);
        Assert.False(fileData.Data.IsEmpty);
        Assert.Equal(fileData.DataLength, fileData.Data.Length);
    }

    [Fact]
    public void GenerateFileData_WithSeedAndTargetZipSize_PooledPath_ProducesDeterministicHash()
    {
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        var paddingPerFile = 1000; // Small padding -> pooled path
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "docx",
                FileCount = 1,
            },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 },
            },
            Metadata = new MetadataConfig
            {
                Seed = 42
            }
        };
        var fileGenerator = new OfficeFileGenerator("docx");

        var fileData1 = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);
        var fileData2 = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);

        try
        {
            Assert.Equal(fileData1.Hash, fileData2.Hash);
        }
        finally
        {
            fileData1.MemoryOwner?.Dispose();
            fileData2.MemoryOwner?.Dispose();
        }
    }

    [Fact]
    public void GenerateFileData_WithSeedAndTargetZipSize_NonPooledPath_ProducesDeterministicHash()
    {
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        var paddingPerFile = PerformanceConstants.MaxPaddingPerFile; // Max padding -> non-pooled path
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "docx",
                FileCount = 1,
            },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 },
            },
            Metadata = new MetadataConfig
            {
                Seed = 42
            }
        };
        var fileGenerator = new OfficeFileGenerator("docx");

        var fileData1 = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);
        var fileData2 = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);

        try
        {
            Assert.Equal(fileData1.Hash, fileData2.Hash);
        }
        finally
        {
            fileData1.MemoryOwner?.Dispose();
            fileData2.MemoryOwner?.Dispose();
        }
    }

    [Fact]
    public void GenerateFileData_WithHashModeActual_ComputesAllConfiguredHashes()
    {
#pragma warning disable S4426 // Weak cryptographic algorithms are tested for correctness
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        const int paddingPerFile = 0;
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "docx",
                FileCount = 1,
            },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5, Config.HashAlgorithm.SHA1, Config.HashAlgorithm.SHA256 },
            },
        };
        var fileGenerator = new OfficeFileGenerator("docx");

        var fileData = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);

        try
        {
            Assert.NotNull(fileData.Hashes);
            Assert.Equal(3, fileData.Hashes!.Count);
            Assert.True(fileData.Hashes.ContainsKey(Config.HashAlgorithm.MD5));
            Assert.True(fileData.Hashes.ContainsKey(Config.HashAlgorithm.SHA1));
            Assert.True(fileData.Hashes.ContainsKey(Config.HashAlgorithm.SHA256));

            // Verify each hash is a valid lowercase hex string of correct length
            Assert.Equal(32, fileData.Hashes[Config.HashAlgorithm.MD5].Length);
            Assert.Equal(40, fileData.Hashes[Config.HashAlgorithm.SHA1].Length);
            Assert.Equal(64, fileData.Hashes[Config.HashAlgorithm.SHA256].Length);

            // Verify MD5 is also set on the Hash property (backward compat)
            Assert.Equal(fileData.Hashes[Config.HashAlgorithm.MD5], fileData.Hash);

            // Verify hashes are actual hashes of the content bytes
            var contentSpan = fileData.Data.Span;
            var expectedMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(contentSpan)).ToLowerInvariant();
#pragma warning disable S4426 // Weak cryptographic algorithms are tested for correctness
#pragma warning disable CA5350 // Weak cryptographic algorithm is used for e-discovery compat
            var expectedSha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(contentSpan)).ToLowerInvariant();
#pragma warning restore CA5350
#pragma warning restore S4426
            var expectedSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contentSpan)).ToLowerInvariant();
            Assert.Equal(expectedMd5, fileData.Hashes[Config.HashAlgorithm.MD5]);
            Assert.Equal(expectedSha1, fileData.Hashes[Config.HashAlgorithm.SHA1]);
            Assert.Equal(expectedSha256, fileData.Hashes[Config.HashAlgorithm.SHA256]);
        }
        finally
        {
            fileData.MemoryOwner?.Dispose();
        }
#pragma warning restore S4426
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("xlsx")]
    [InlineData("tiff")]
    public void GenerateFileData_StaticPayloadTypes_ReusePrecompressedPayloadAndActualHashes(string fileType)
    {
        var generator = new ParallelFileGenerator();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = fileType,
                FileCount = 2,
            },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm>
                {
                    Config.HashAlgorithm.MD5,
                    Config.HashAlgorithm.SHA1,
                    Config.HashAlgorithm.SHA256,
                },
            },
        };
        IFileGenerator fileGenerator = fileType == "tiff"
            ? new TiffFileGenerator(request)
            : new OfficeFileGenerator(fileType);
        var compression = new ZipEntryCompression(ZipCompressionMethod.BZip2, System.IO.Compression.CompressionLevel.Optimal);

        var first = generator.GenerateFileData(new FileWorkItem { Index = 1 }, 0, request, fileGenerator, precompressLevel: compression);
        var second = generator.GenerateFileData(new FileWorkItem { Index = 2 }, 0, request, fileGenerator, precompressLevel: compression);

        try
        {
            Assert.True(first.PrecompressedEntry.HasValue);
            Assert.True(second.PrecompressedEntry.HasValue);
            Assert.Null(first.PrecompressedEntry.Value.Owner);
            Assert.Null(second.PrecompressedEntry.Value.Owner);
            Assert.Equal(first.PrecompressedEntry.Value.Crc32, second.PrecompressedEntry.Value.Crc32);
            Assert.True(first.PrecompressedEntry.Value.CompressedData.Span.SequenceEqual(second.PrecompressedEntry.Value.CompressedData.Span));

            Assert.NotNull(first.Hashes);
            Assert.Same(first.Hashes, second.Hashes);

            var uncached = HashComputer.ComputeActualHashes(first.Data.Span, request.Hash);
            foreach (var (algo, expectedHex) in uncached)
            {
                Assert.Equal(expectedHex, first.Hashes![algo]);
            }
        }
        finally
        {
            first.MemoryOwner?.Dispose();
            first.PrecompressedEntry?.Owner?.Dispose();
            second.MemoryOwner?.Dispose();
            second.PrecompressedEntry?.Owner?.Dispose();
        }
    }

    [Fact]
    public void GenerateFileData_RealisticTiff_DoesNotReuseStaticPayloadOrActualHashes()
    {
        var generator = new ParallelFileGenerator();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "tiff",
                FileCount = 2,
            },
            Tiff = new TiffConfig { RealismMode = "group4" },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5, Config.HashAlgorithm.SHA256 },
            },
        };
        var fileGenerator = new TiffFileGenerator(request);
        var compression = new ZipEntryCompression(ZipCompressionMethod.Deflate, System.IO.Compression.CompressionLevel.Fastest);

        var first = generator.GenerateFileData(
            new FileWorkItem { Index = 1, BatesNumberOverride = "DOC00000001" }, 0, request, fileGenerator, precompressLevel: compression);
        var second = generator.GenerateFileData(
            new FileWorkItem { Index = 2, BatesNumberOverride = "DOC00000002" }, 0, request, fileGenerator, precompressLevel: compression);

        try
        {
            Assert.True(first.PrecompressedEntry.HasValue);
            Assert.True(second.PrecompressedEntry.HasValue);
            Assert.False(first.Data.Span.SequenceEqual(second.Data.Span));
            Assert.NotSame(first.Hashes, second.Hashes);
            Assert.NotEqual(first.Hashes![Config.HashAlgorithm.SHA256], second.Hashes![Config.HashAlgorithm.SHA256]);
        }
        finally
        {
            first.MemoryOwner?.Dispose();
            first.PrecompressedEntry?.Owner?.Dispose();
            second.MemoryOwner?.Dispose();
            second.PrecompressedEntry?.Owner?.Dispose();
        }
    }

    [Theory]
    [InlineData(0, false, false, false)]
    [InlineData(0, true, false, false)]
    [InlineData(0, false, true, false)]
    [InlineData(0, true, true, true)]
    [InlineData(1024, false, false, true)]
    [InlineData(1024, true, false, true)]
    public void HasLargeNativePayloads_MatchesPaddingAndRealisticTiff(
        long paddingPerFile, bool hasTiff, bool isRealisticTiff, bool expected)
    {
        Assert.Equal(expected, ParallelFileGenerator.HasLargeNativePayloads(paddingPerFile, hasTiff, isRealisticTiff));
    }

    [Fact]
    public void CanCacheStaticActualHashes_OnlyTrueForEnabledActualMode()
    {
        var algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 };
        Assert.True(ParallelFileGenerator.CanCacheStaticActualHashes(new HashConfig { Mode = HashMode.Actual, Algorithms = algorithms }));
        Assert.False(ParallelFileGenerator.CanCacheStaticActualHashes(new HashConfig { Mode = HashMode.Simulated, Algorithms = algorithms }));
        Assert.False(ParallelFileGenerator.CanCacheStaticActualHashes(new HashConfig { Mode = HashMode.None, Algorithms = algorithms }));
        Assert.False(ParallelFileGenerator.CanCacheStaticActualHashes(new HashConfig { Mode = HashMode.Actual, Algorithms = new HashSet<Config.HashAlgorithm>() }));
    }

    [Fact]
    public void GenerateFileData_WithHashModeNone_HashesIsNull()
    {
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        const int paddingPerFile = 0;
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "docx",
                FileCount = 1,
            },
            Hash = new HashConfig
            {
                Mode = HashMode.None,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 },
            },
        };
        var fileGenerator = new OfficeFileGenerator("docx");

        var fileData = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);

        try
        {
            Assert.Null(fileData.Hashes);
            Assert.Empty(fileData.Hash); // ponytail: hash skipped when not requested
        }
        finally
        {
            fileData.MemoryOwner?.Dispose();
        }
    }

    [Fact]
    public void GenerateFileData_WithHashModeSimulated_GeneratesDeterministicSimulatedHashes()
    {
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        const int paddingPerFile = 0;
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "docx",
                FileCount = 1,
            },
            Metadata = new MetadataConfig { Seed = 42 },
            Hash = new HashConfig
            {
                Mode = HashMode.Simulated,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5, Config.HashAlgorithm.SHA256 },
            },
        };
        var fileGenerator = new OfficeFileGenerator("docx");

        var fileData1 = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);
        var fileData2 = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);

        try
        {
            Assert.NotNull(fileData1.Hashes);
            Assert.NotNull(fileData2.Hashes);
            Assert.Equal(fileData1.Hashes![Config.HashAlgorithm.MD5], fileData2.Hashes![Config.HashAlgorithm.MD5]);
            Assert.Equal(fileData1.Hashes[Config.HashAlgorithm.SHA256], fileData2.Hashes[Config.HashAlgorithm.SHA256]);
            Assert.Equal(32, fileData1.Hashes[Config.HashAlgorithm.MD5].Length);
            Assert.Equal(64, fileData1.Hashes[Config.HashAlgorithm.SHA256].Length);

            // Simulated hashes should NOT match actual content hashes
            var contentSpan = fileData1.Data.Span;
            var actualMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(contentSpan)).ToLowerInvariant();
            Assert.NotEqual(actualMd5, fileData1.Hashes[Config.HashAlgorithm.MD5]);
        }
        finally
        {
            fileData1.MemoryOwner?.Dispose();
            fileData2.MemoryOwner?.Dispose();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    public async Task GenerateFilesAsync_WithChaosModeAndNoEmailsTiffsOrLoadfileOnly_ThrowsInvalidOperationException(string? scenario)
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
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
                    ChaosScenario = scenario,
                },
                LoadfileOnly = false,
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateFilesAsync(request));
            Assert.Contains("--loadfile-only", exception.Message, StringComparison.Ordinal);
            Assert.Contains("--type eml", exception.Message, StringComparison.Ordinal);
            Assert.Contains("--type tiff", exception.Message, StringComparison.Ordinal);
            Assert.Contains("cross-format", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task GenerateFilesAsync_WithLoadfileOnlyNativeTypeAndCrossFormatScenario_DoesNotThrow(string nativeType)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 1,
                    FileType = nativeType,
                },
                Chaos = new ChaosConfig
                {
                    ChaosMode = true,
                    ChaosScenario = "cross-format-desync",
                },
                LoadfileOnly = true,
            };

            await generator.GenerateFilesAsync(request);

            Assert.NotEmpty(Directory.EnumerateFiles(outputPath));
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("tiff")]
    public async Task GenerateFilesAsync_WithNativeTypeAndCrossFormatScenario_ThrowsInvalidOperationException(string nativeType)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 1,
                    FileType = nativeType,
                },
                Chaos = new ChaosConfig
                {
                    ChaosMode = true,
                    ChaosScenario = "cross-format-desync",
                },
                LoadfileOnly = false,
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateFilesAsync(request));

            Assert.Equal(ChaosScenarios.NativeScenarioRequirement, exception.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(outputPath));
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
    public async Task GenerateFilesAsync_WithChaosScenarioButChaosModeDisabled_DoesNotThrow()
    {
        var outputPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var generator = new ParallelFileGenerator();
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 1,
                    FileType = "eml",
                },
                Chaos = new ChaosConfig
                {
                    ChaosMode = false,
                    ChaosScenario = "structured-import-failures",
                },
                LoadfileOnly = false,
            };

            await generator.GenerateFilesAsync(request);

            Assert.NotEmpty(Directory.EnumerateFiles(outputPath));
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
    public void GenerateFileData_TotalSizeEqualsMaxPoolSize_UsesMemoryOwner()
    {
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "docx",
                FileCount = 1,
            }
        };
        var fileGenerator = new OfficeFileGenerator("docx");
        var content = fileGenerator.Generate(workItem, request).Content;

        var paddingPerFile = PerformanceConstants.MaxPoolSize - content.Length;

        var fileData = generator.GenerateFileData(workItem, paddingPerFile, request, fileGenerator);

        Assert.NotNull(fileData.MemoryOwner);
        Assert.Equal(PerformanceConstants.MaxPoolSize, fileData.DataLength);

        fileData.MemoryOwner?.Dispose();
    }

    [Fact]
    public void GenerateFileData_LargeUnpaddedContent_HandsOffGeneratedBufferWithoutCopy()
    {
        // Content above the pool limit gets a dedicated buffer. With no padding, that buffer must be the generated array itself.
        var content = new byte[PerformanceConstants.MaxPoolSize + 1];
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "tiff",
                FileCount = 1,
            }
        };

        var fileData = generator.GenerateFileData(workItem, 0, request, new FixedContentGenerator(content));

        Assert.Null(fileData.MemoryOwner);
        Assert.Equal(content.Length, fileData.DataLength);
        Assert.True(MemoryMarshal.TryGetArray(fileData.Data, out var segment));
        Assert.Same(content, segment.Array);
    }

    [Fact]
    public void GenerateFileData_LargePaddedContent_KeepsGeneratedBytesAsPrefix()
    {
        // Padding that pushes the total past the pool limit takes the dedicated-buffer path, which must copy the content first.
        var content = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var generator = new ParallelFileGenerator();
        var workItem = new FileWorkItem { Index = 1 };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = "dummy",
                FileType = "tiff",
                FileCount = 1,
            }
        };

        var fileData = generator.GenerateFileData(workItem, PerformanceConstants.MaxPoolSize, request, new FixedContentGenerator(content));

        Assert.Null(fileData.MemoryOwner);
        Assert.Equal(content.Length + PerformanceConstants.MaxPoolSize, fileData.DataLength);
        Assert.Equal(content, fileData.Data.Span[..content.Length].ToArray());
    }

    [Fact]
    public async Task GenerateFilesAsync_SequentialSameSecondCalls_AllocateDistinctBasenamesAndPreserveFirstArchive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "zipper_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var generator = new ParallelFileGenerator();

            var request1 = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = tempDir,
                    FileCount = 1,
                    FileType = "pdf",
                },
            };

            var request2 = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = tempDir,
                    FileCount = 1,
                    FileType = "jpg",
                },
            };

            var result1 = await generator.GenerateFilesAsync(request1);
            var bytes1Before = await File.ReadAllBytesAsync(result1.ZipFilePath);

            var result2 = await generator.GenerateFilesAsync(request2);
            var bytes1After = await File.ReadAllBytesAsync(result1.ZipFilePath);
            var bytes2 = await File.ReadAllBytesAsync(result2.ZipFilePath);

            Assert.NotEqual(result1.ZipFilePath, result2.ZipFilePath);
            Assert.NotEqual(result1.LoadFilePath, result2.LoadFilePath);
            Assert.Equal(bytes1Before, bytes1After);
            Assert.True(File.Exists(result1.ZipFilePath));
            Assert.True(File.Exists(result2.ZipFilePath));
            Assert.True(File.Exists(result1.LoadFilePath));
            Assert.True(File.Exists(result2.LoadFilePath));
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
    public async Task GenerateFilesAsync_ConcurrentCalls_NeverOverwriteEachOther()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "zipper_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var generator = new ParallelFileGenerator();
            const int concurrentRuns = 5;

            var tasks = Enumerable.Range(0, concurrentRuns).Select(async i =>
            {
                var request = new FileGenerationRequest
                {
                    Output = new OutputConfig
                    {
                        OutputPath = tempDir,
                        FileCount = 2,
                        FileType = "pdf",
                    },
                    Metadata = new MetadataConfig { Seed = i + 1 },
                };
                return await generator.GenerateFilesAsync(request);
            }).ToArray();

            var results = await Task.WhenAll(tasks);

            var zipPaths = results.Select(r => r.ZipFilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var loadPaths = results.Select(r => r.LoadFilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Equal(concurrentRuns, zipPaths.Count);
            Assert.Equal(concurrentRuns, loadPaths.Count);

            foreach (var r in results)
            {
                Assert.True(File.Exists(r.ZipFilePath));
                Assert.True(File.Exists(r.LoadFilePath));
            }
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
    public async Task GenerateFilesAsync_PreExistingLoadFile_AllocatesNonCollidingBasenameAndPreservesLoadFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "zipper_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var now = DateTime.UtcNow;
            var existingDatName = $"archive_{now:yyyyMMdd_HHmmss}.dat";
            var existingDatPath = Path.Combine(tempDir, existingDatName);
            var sentinelBytes = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
            await File.WriteAllBytesAsync(existingDatPath, sentinelBytes);

            var generator = new ParallelFileGenerator();
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = tempDir,
                    FileCount = 1,
                    FileType = "pdf",
                },
            };

            var result = await generator.GenerateFilesAsync(request);

            Assert.NotEqual(existingDatPath, result.LoadFilePath);
            Assert.True(File.Exists(existingDatPath));
            var actualSentinel = await File.ReadAllBytesAsync(existingDatPath);
            Assert.Equal(sentinelBytes, actualSentinel);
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
    public async Task GenerateFilesAsync_FaultDuringGeneration_CleansOnlyThisRunsPartialZipAndPreservesPreExistingFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "zipper_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var preExistingFile = Path.Combine(tempDir, "pre_existing.txt");
            await File.WriteAllTextAsync(preExistingFile, "important sentinel data");

            var faultingSink = new InMemorySink
            {
                IsFaulted = true,
                FaultException = new InvalidOperationException("Simulated consumer fault"),
            };
            var generator = new ParallelFileGenerator(faultingSink);

            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = tempDir,
                    FileCount = 5,
                    FileType = "pdf",
                },
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                generator.GenerateFilesAsync(request, timeout.Token).WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Equal(preExistingFile, Assert.Single(Directory.GetFileSystemEntries(tempDir)));
            Assert.Equal("important sentinel data", await File.ReadAllTextAsync(preExistingFile));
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
    public async Task GenerateFilesAsync_WithEmailChaos_MutatesEverySampledEmlAndAuditsIt()
    {
        var plainPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var chaosPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(plainPath);
        Directory.CreateDirectory(chaosPath);

        try
        {
            var plain = await new ParallelFileGenerator().GenerateFilesAsync(CreateEmlRequest(plainPath, new ChaosConfig()));
            var chaotic = await new ParallelFileGenerator().GenerateFilesAsync(CreateEmlRequest(chaosPath, new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "mime-boundary,encoded-word,header-fold,rf822-depth",
            }));

            using (var plainZip = ZipFile.OpenRead(plain.ZipFilePath))
            using (var chaosZip = ZipFile.OpenRead(chaotic.ZipFilePath))
            {
                var mutated = plainZip.Entries.Count(entry =>
                {
                    using var plainStream = entry.Open();
                    using var chaosStream = chaosZip.GetEntry(entry.FullName)!.Open();
                    using var plainBytes = new MemoryStream();
                    using var chaosBytes = new MemoryStream();
                    plainStream.CopyTo(plainBytes);
                    chaosStream.CopyTo(chaosBytes);
                    return !plainBytes.ToArray().AsSpan().SequenceEqual(chaosBytes.ToArray());
                });

                Assert.Equal(10, mutated);
            }

            var auditPath = Assert.Single(Directory.GetFiles(chaosPath, "*_properties.json"));
            using var audit = JsonDocument.Parse(await File.ReadAllTextAsync(auditPath));
            var chaosMode = audit.RootElement.GetProperty("chaosMode");
            Assert.True(chaosMode.GetProperty("enabled").GetBoolean());

            var anomalies = chaosMode.GetProperty("injectedAnomalies").EnumerateArray().ToList();
            Assert.Equal(10, anomalies.Count);
            Assert.All(anomalies, anomaly => Assert.EndsWith(".eml", anomaly.GetProperty("file").GetString(), StringComparison.Ordinal));
            Assert.Equal(
                new[] { "encoded-word", "header-fold", "mime-boundary", "rf822-depth" },
                anomalies.Select(anomaly => anomaly.GetProperty("errorType").GetString()!).Distinct().Order(StringComparer.Ordinal));
        }
        finally
        {
            if (Directory.Exists(plainPath))
            {
                Directory.Delete(plainPath, true);
            }

            if (Directory.Exists(chaosPath))
            {
                Directory.Delete(chaosPath, true);
            }
        }
    }

    [Theory]
    [InlineData("placeholder")]
    [InlineData("realistic")]
    public async Task GenerateFilesAsync_WithTiffChaos_MutatesEverySampledTiffAndAuditsIt(string emission)
    {
        var plainPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var chaosPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(plainPath);
        Directory.CreateDirectory(chaosPath);

        var tiff = emission == "realistic"
            ? new TiffConfig { RealismMode = "standard", ByteOrder = "mm", Compression = "group4" }
            : new TiffConfig();

        try
        {
            var plain = await new ParallelFileGenerator().GenerateFilesAsync(CreateTiffRequest(plainPath, new ChaosConfig(), tiff));
            var chaotic = await new ParallelFileGenerator().GenerateFilesAsync(CreateTiffRequest(chaosPath, new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "tiff-dimension-lie,tiff-truncated-ifd,tiff-tag-count-lie,tiff-strip-offset",
            }, tiff));

            using (var plainZip = ZipFile.OpenRead(plain.ZipFilePath))
            using (var chaosZip = ZipFile.OpenRead(chaotic.ZipFilePath))
            {
                var mutated = plainZip.Entries.Count(entry =>
                {
                    using var plainStream = entry.Open();
                    using var chaosStream = chaosZip.GetEntry(entry.FullName)!.Open();
                    using var plainBytes = new MemoryStream();
                    using var chaosBytes = new MemoryStream();
                    plainStream.CopyTo(plainBytes);
                    chaosStream.CopyTo(chaosBytes);
                    return !plainBytes.ToArray().AsSpan().SequenceEqual(chaosBytes.ToArray());
                });

                Assert.Equal(10, mutated);
            }

            var auditPath = Assert.Single(Directory.GetFiles(chaosPath, "*_properties.json"));
            using var audit = JsonDocument.Parse(await File.ReadAllTextAsync(auditPath));
            var chaosMode = audit.RootElement.GetProperty("chaosMode");
            Assert.True(chaosMode.GetProperty("enabled").GetBoolean());

            var anomalies = chaosMode.GetProperty("injectedAnomalies").EnumerateArray().ToList();
            Assert.Equal(10, anomalies.Count);
            Assert.All(anomalies, anomaly => Assert.EndsWith(".tiff", anomaly.GetProperty("file").GetString(), StringComparison.Ordinal));
            Assert.Equal(
                ChaosAnomalyTypes.Tiff.Order(StringComparer.Ordinal),
                anomalies.Select(anomaly => anomaly.GetProperty("errorType").GetString()!).Distinct().Order(StringComparer.Ordinal));
        }
        finally
        {
            if (Directory.Exists(plainPath))
            {
                Directory.Delete(plainPath, true);
            }

            if (Directory.Exists(chaosPath))
            {
                Directory.Delete(chaosPath, true);
            }
        }
    }

    private static FileGenerationRequest CreateTiffRequest(string outputPath, ChaosConfig chaos, TiffConfig tiff) => new()
    {
        Output = new OutputConfig
        {
            OutputPath = outputPath,
            FileCount = 10,
            FileType = "tiff",
            Folders = 1,
            Concurrency = 2,
        },
        Metadata = new MetadataConfig { Seed = 42 },
        Tiff = tiff,
        Chaos = chaos,
    };

    private static FileGenerationRequest CreateEmlRequest(string outputPath, ChaosConfig chaos) => new()
    {
        Output = new OutputConfig
        {
            OutputPath = outputPath,
            FileCount = 10,
            FileType = "eml",
            Folders = 1,
            Concurrency = 2,
        },
        Metadata = new MetadataConfig { Seed = 42 },
        Chaos = chaos,
    };

    [Fact]
    public async Task GenerateFilesAsync_WithTargetZipSize_DoesNotPrecomputeUnusedStaticPayload()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);

        try
        {
            var payload = new byte[128];
            var counting = new CountingStaticGenerator(payload);
            var generator = new ParallelFileGenerator(
                new ZipArchiveSink(),
                customGenerators: new Dictionary<string, IFileGenerator>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tiff"] = counting,
                });

            await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = tempDir,
                    FileCount = 4,
                    FileType = "tiff",
                    Folders = 1,
                    Concurrency = 1,
                    TargetZipSize = 100_000,
                },
                Metadata = new MetadataConfig { Seed = 42 },
            });

            // When paddingPerFile > 0, staticPayloads must not be precomputed (would add an extra Generate call).
            Assert.Equal(4, counting.CallCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private sealed class CountingStaticGenerator(byte[] content) : IFileGenerator
    {
        private int _calls;

        public int CallCount => Volatile.Read(ref this._calls);

        public string FileType => "tiff";

        public bool IsPlaceholderBased => false;

        public bool UsesStaticPayload(FileGenerationRequest request) => true;

        public GeneratedFileContent Generate(FileWorkItem workItem, FileGenerationRequest request)
        {
            Interlocked.Increment(ref this._calls);
            return new GeneratedFileContent { Content = content };
        }
    }

    private sealed class FixedContentGenerator(byte[] content) : IFileGenerator
    {
        public string FileType => "tiff";

        public bool IsPlaceholderBased => false;

        public GeneratedFileContent Generate(FileWorkItem workItem, FileGenerationRequest request) => new() { Content = content };
    }
}

