using System.IO.Compression;
using System.Threading.Channels;
using Xunit;

using Zipper.Config;
using Zipper.Tests.TestHelpers;

namespace Zipper.Tests;

public class ZipArchiveServiceTests : TempDirectoryTestBase
{
    [Fact]
    public async Task CreateArchiveAsync_WithBasicFiles_CreatesValidArchive()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 5,
                Concurrency = 1,
                IncludeLoadFile = false,
            },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= 5; i++)
        {
            testFiles.Add(this.CreateZipTestFileData(i));
        }

        var channel = Channel.CreateUnbounded<FileData>();
        var writer = channel.Writer;
        foreach (var file in testFiles)
        {
            await writer.WriteAsync(file);
        }

        writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert
        ZipAssert.AssertValidZip(zipPath, 5, archive =>
        {
            Assert.Equal(5, archive.Entries.Count(e => e.FullName.EndsWith(".pdf", StringComparison.Ordinal)));
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_WithLoadFileIncluded_IncludesLoadFileInArchive()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 3,
                Concurrency = 1,
                IncludeLoadFile = true,
            },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= 3; i++)
        {
            testFiles.Add(this.CreateZipTestFileData(i));
        }

        var channel = Channel.CreateUnbounded<FileData>();
        var writer = channel.Writer;
        foreach (var file in testFiles)
        {
            await writer.WriteAsync(file);
        }

        writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert
        ZipAssert.AssertValidZip(zipPath, 5, archive =>
        {
            var loadEntry = archive.GetEntry("load.dat");
            Assert.NotNull(loadEntry);
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_DefaultDeflateBeatsStoreForRepetitiveText()
    {
        var payload = System.Text.Encoding.ASCII.GetBytes(new string('A', 65_536));
        var output = new OutputConfig { FileCount = 1, Concurrency = 1 };

        async Task<long> WriteAndVerifyAsync(OutputConfig config, int expectedMethod)
        {
            var path = this.GetTempFilePath();
            var channel = Channel.CreateUnbounded<FileData>();
            await channel.Writer.WriteAsync(new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileName = "repeat.txt", FilePathInZip = "repeat.txt" },
                Data = payload,
            });
            channel.Writer.Complete();

            var request = new FileGenerationRequest { Output = config };
            var loadPath = this.GetTempFilePath();
            await new ZipArchiveSink().CreateArchiveAsync(path, Path.GetFileName(loadPath), loadPath, request, channel.Reader);

            using var archive = new ICSharpCode.SharpZipLib.Zip.ZipFile(path);
            var entry = Assert.Single(archive.Cast<ICSharpCode.SharpZipLib.Zip.ZipEntry>());
            Assert.Equal("repeat.txt", entry.Name);
            Assert.Equal(expectedMethod, (int)entry.CompressionMethod);
            using var stream = archive.GetInputStream(entry);
            using var restored = new MemoryStream();
            await stream.CopyToAsync(restored);
            Assert.Equal(payload, restored.ToArray());
            return new FileInfo(path).Length;
        }

        var deflated = await WriteAndVerifyAsync(output, 8);
        var stored = await WriteAndVerifyAsync(output with { CompressionMethod = ZipCompressionMethod.Store }, 0);
        Assert.True(deflated < stored, $"Default Deflate produced {deflated} bytes vs {stored} bytes for Store.");
    }

    [Theory]
    [InlineData(ZipCompressionMethod.Store, 0)]
    [InlineData(ZipCompressionMethod.Deflate, 8)]
    [InlineData(ZipCompressionMethod.BZip2, 12)]
    public async Task CreateArchiveAsync_WithCompressionMethod_ProducesExpectedMethodEntries(
        ZipCompressionMethod method, int expectedMethodCode)
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 2,
                Concurrency = 1,
                IncludeLoadFile = true,
                CompressionMethod = method,
            },
        };

        var testFiles = new List<FileData>
        {
            this.CreateZipTestFileData(1),
            this.CreateZipTestFileData(2),
        };

        var channel = Channel.CreateUnbounded<FileData>();
        foreach (var file in testFiles)
        {
            await channel.Writer.WriteAsync(file);
        }
        channel.Writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert
        Assert.True(File.Exists(zipPath));
        using (var sharpZip = new ICSharpCode.SharpZipLib.Zip.ZipFile(zipPath))
        {
            foreach (ICSharpCode.SharpZipLib.Zip.ZipEntry entry in sharpZip)
            {
                Assert.Equal(expectedMethodCode, (int)entry.CompressionMethod);
            }
        }

        // Clean up
        File.Delete(zipPath);
        if (File.Exists(loadPath))
        {
            File.Delete(loadPath);
        }
    }

    [Theory]
    [InlineData(ZipCompressionMethod.Deflate64)]
    [InlineData((ZipCompressionMethod)999)]
    public async Task CreateArchiveAsync_WithUnsupportedCompressionMethod_ThrowsArgumentOutOfRangeException(
        ZipCompressionMethod method)
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 2,
                Concurrency = 1,
                IncludeLoadFile = true,
                CompressionMethod = method,
            },
        };

        var testFiles = new List<FileData>
        {
            this.CreateZipTestFileData(1),
            this.CreateZipTestFileData(2),
        };

        var channel = Channel.CreateUnbounded<FileData>();
        foreach (var file in testFiles)
        {
            await channel.Writer.WriteAsync(file);
        }
        channel.Writer.Complete();

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader));
        Assert.Contains($"Unsupported compression method ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Supported values: store, deflate, bzip2.", ex.Message, StringComparison.Ordinal);

        // Clean up
        File.Delete(zipPath);
        File.Delete(loadPath);
    }

    [Fact]
    public async Task CreateArchiveAsync_WithTextFiles_CreatesTextFilesAlongsideMainFiles()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 3,
                Concurrency = 1,
                WithText = true,
            },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= 3; i++)
        {
            testFiles.Add(this.CreateZipTestFileData(i));
        }

        var channel = Channel.CreateUnbounded<FileData>();
        var writer = channel.Writer;
        foreach (var file in testFiles)
        {
            await writer.WriteAsync(file);
        }

        writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert
        ZipAssert.AssertValidZip(zipPath, 6, archive =>
        {
            var textEntries = archive.Entries.Where(e => e.FullName.EndsWith(".txt", StringComparison.Ordinal)).ToList();
            Assert.Equal(3, textEntries.Count);
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_WithEmlFilesAndAttachments_HandlesAttachmentsCorrectly()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "eml",
                FileCount = 2,
                Concurrency = 1,
                WithText = false,
            },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= 2; i++)
        {
            testFiles.Add(this.CreateTestEmlFileData(i));
        }

        var channel = Channel.CreateUnbounded<FileData>();
        var writer = channel.Writer;
        foreach (var file in testFiles)
        {
            await writer.WriteAsync(file);
        }

        writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert
        ZipAssert.AssertValidZip(zipPath, 4, archive =>
        {
            // Should have 2 EML files and 2 attachments
            var emlEntries = archive.Entries.Where(e => e.FullName.EndsWith(".eml", StringComparison.Ordinal)).ToList();
            var attachmentEntries = archive.Entries.Where(e => e.FullName.Contains("attachment", StringComparison.Ordinal)).ToList();

            Assert.Equal(2, emlEntries.Count);
            Assert.Equal(2, attachmentEntries.Count);
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_WithMixedOptions_HandlesAllCombinations()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 2,
                Concurrency = 1,
                WithText = true,
                IncludeLoadFile = true,
            },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= 2; i++)
        {
            testFiles.Add(this.CreateZipTestFileData(i));
        }

        var channel = Channel.CreateUnbounded<FileData>();
        var writer = channel.Writer;
        foreach (var file in testFiles)
        {
            await writer.WriteAsync(file);
        }

        writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert
        ZipAssert.AssertValidZip(zipPath, 6, archive =>
        {
            var pdfEntries = archive.Entries.Where(e => e.FullName.EndsWith(".pdf", StringComparison.Ordinal)).ToList();
            var textEntries = archive.Entries.Where(e => e.FullName.EndsWith(".txt", StringComparison.Ordinal)).ToList();
            var loadEntry = archive.GetEntry("load.dat");

            Assert.Equal(2, pdfEntries.Count);
            Assert.Equal(2, textEntries.Count);
            Assert.NotNull(loadEntry);
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_LoadFileIncluded_ReturnsLastFormatEntryName()
    {
        // Arrange
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "test.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    FileType = "pdf",
                    FileCount = 2,
                    Concurrency = 1,
                    IncludeLoadFile = true,
                },
                LoadFile = new LoadFileConfig { Formats = new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt } },
            };

            var channel = Channel.CreateUnbounded<FileData>();
            for (int i = 1; i <= 2; i++)
            {
                await channel.Writer.WriteAsync(this.CreateZipTestFileData(i));
            }

            channel.Writer.Complete();

            // Act
            var actualLoadFilePath = await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

            // Assert — in-ZIP mode returns the last format's entry name (not a full path)
            Assert.Equal("load.opt", actualLoadFilePath);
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
    public async Task CreateArchiveAsync_LoadFileToDisk_ReturnsLastFormatFullPath()
    {
        // Arrange
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "test.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    FileType = "pdf",
                    FileCount = 2,
                    Concurrency = 1,
                    IncludeLoadFile = false,
                },
                LoadFile = new LoadFileConfig { Formats = new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt } },
            };

            var channel = Channel.CreateUnbounded<FileData>();
            for (int i = 1; i <= 2; i++)
            {
                await channel.Writer.WriteAsync(this.CreateZipTestFileData(i));
            }

            channel.Writer.Complete();

            // Act
            var actualLoadFilePath = await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

            // Assert — disk mode returns the last format's full path
            Assert.Equal(Path.Combine(tempDir, "load.opt"), actualLoadFilePath);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private FileData CreateZipTestFileData(int index)
    {
        return new FileData
        {
            WorkItem = new FileWorkItem
            {
                Index = index,
                FileName = $"test{index}.pdf",
                FilePathInZip = $"folder{index % 5}/test{index}.pdf",
                FolderName = $"folder{index % 5}",
                FolderNumber = index % 5,
            },
            Data = System.Text.Encoding.UTF8.GetBytes($"Test content {index}"),
            MemoryOwner = null,
        };
    }

    private FileData CreateTestEmlFileData(int index)
    {
        return new FileData
        {
            WorkItem = new FileWorkItem
            {
                Index = index,
                FileName = $"test{index}.eml",
                FilePathInZip = $"folder{index % 3}/test{index}.eml",
                FolderName = $"folder{index % 3}",
                FolderNumber = index % 3,
            },
            Data = System.Text.Encoding.UTF8.GetBytes($"Test EML content {index}"),
            MemoryOwner = null,
            Attachment = ($"attachment{index}.pdf", System.Text.Encoding.UTF8.GetBytes($"Attachment content {index}")),
        };
    }

    [Fact]
    public async Task CreateArchiveAsync_WithEmlAttachmentsAndText_IncludesAttachmentTextFiles()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "eml",
                FileCount = 2,
                Concurrency = 1,
                WithText = true,
            },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= 2; i++)
        {
            testFiles.Add(this.CreateTestEmlFileData(i));
        }
        testFiles[0] = testFiles[0] with
        {
            AttachmentPayloads =
            [
                testFiles[0].Attachment!.Value,
                ("attachment1.jpg", System.Text.Encoding.UTF8.GetBytes("Second attachment content")),
            ],
        };

        var channel = Channel.CreateUnbounded<FileData>();
        var writer = channel.Writer;
        foreach (var file in testFiles)
        {
            await writer.WriteAsync(file);
        }

        writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert
        ZipAssert.AssertValidZip(zipPath, 10, archive =>
        {
            // Should have: 2 EML files + 2 EML text files + 3 Attachments + 3 Attachment text files = 10 total
            var emlEntries = archive.Entries.Where(e => e.FullName.EndsWith(".eml", StringComparison.Ordinal)).ToList();
            var emlTextEntries = archive.Entries.Where(e => e.FullName.EndsWith(".txt", StringComparison.Ordinal) && !e.FullName.Contains("attachment", StringComparison.Ordinal)).ToList();
            var attachmentEntries = archive.Entries.Where(e => e.FullName.Contains("attachment", StringComparison.Ordinal) && !e.FullName.EndsWith(".txt", StringComparison.Ordinal)).ToList();
            var attachmentTextEntries = archive.Entries.Where(e => e.FullName.Contains("attachment", StringComparison.Ordinal) && e.FullName.EndsWith(".txt", StringComparison.Ordinal)).ToList();

            Assert.Equal(2, emlEntries.Count);
            Assert.Equal(2, emlTextEntries.Count);
            Assert.Equal(3, attachmentEntries.Count);
            Assert.Equal(3, attachmentTextEntries.Count);
            Assert.Contains(attachmentTextEntries, entry => entry.FullName.EndsWith("attachment1.txt", StringComparison.Ordinal));
            Assert.Contains(attachmentTextEntries, entry => entry.FullName.EndsWith("attachment1_A002.txt", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_MultipleFormats_ProducesLoadFilesWithExpectedRows()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPathBase = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 3,
                Concurrency = 1,
                IncludeLoadFile = true,
            },
            LoadFile = new LoadFileConfig { Formats = new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Csv, LoadFileFormat.Opt } },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= 3; i++)
        {
            testFiles.Add(this.CreateZipTestFileData(i));
        }

        var channel = Channel.CreateUnbounded<FileData>();
        var writer = channel.Writer;
        foreach (var file in testFiles)
        {
            await writer.WriteAsync(file);
        }

        writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load", loadPathBase, request, channel.Reader);

        // Assert
        Assert.True(File.Exists(zipPath));
        using var archive = ZipFile.OpenRead(zipPath);

        var datEntry = archive.GetEntry("load.dat");
        var csvEntry = archive.GetEntry("load.csv");
        var optEntry = archive.GetEntry("load.opt");

        Assert.NotNull(datEntry);
        Assert.NotNull(csvEntry);
        Assert.NotNull(optEntry);

        // Verify row counts match expectations
        using var datStream = new StreamReader(datEntry.Open());
        var datLines = (await datStream.ReadToEndAsync()).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, datLines.Length); // Header + 3 rows

        using var csvStream = new StreamReader(csvEntry.Open());
        var csvLines = (await csvStream.ReadToEndAsync()).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, csvLines.Length); // Header + 3 rows

        using var optStream = new StreamReader(optEntry.Open());
        var optLines = (await optStream.ReadToEndAsync()).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, optLines.Length); // Opticon: no header, 3 rows
    }

    [Theory]
    [InlineData(false, "load.dat")]
    [InlineData(true, "load.concordance.dat")]
    public async Task CreateArchiveAsync_ConcordanceIncluded_UsesDistinctNameWhenDatIsAlsoRequested(bool includeDat, string expectedTarget)
    {
        var zipPath = this.GetTempFilePath();
        var loadPathBase = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 2,
                Concurrency = 1,
                IncludeLoadFile = true,
            },
            LoadFile = new LoadFileConfig
            {
                Formats = includeDat ? [LoadFileFormat.Dat, LoadFileFormat.Concordance] : [LoadFileFormat.Concordance],
            },
        };

        var channel = Channel.CreateUnbounded<FileData>();
        for (int i = 1; i <= 2; i++)
        {
            await channel.Writer.WriteAsync(this.CreateZipTestFileData(i));
        }

        channel.Writer.Complete();

        var actualTarget = await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load", loadPathBase, request, channel.Reader);

        Assert.Equal(expectedTarget, actualTarget);
        using var archive = ZipFile.OpenRead(zipPath);
        Assert.NotNull(archive.GetEntry(expectedTarget));
        Assert.NotNull(archive.GetEntry(expectedTarget + "_properties.json"));
        if (includeDat)
        {
            Assert.NotNull(archive.GetEntry("load.dat"));
            Assert.NotNull(archive.GetEntry("load.dat_properties.json"));
        }
    }

    [Fact]
    public async Task CreateArchiveAsync_AuditFile_TotalRecordsEqualsFileCount()
    {
        // Arrange
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        var zipPath = Path.Combine(tempDir, "test.zip");
        var loadPath = Path.Combine(tempDir, "load.dat");
        const int fileCount = 7;

        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = fileCount,
                Concurrency = 1,
                IncludeLoadFile = false,
            },
        };

        var testFiles = new List<FileData>();
        for (int i = 1; i <= fileCount; i++)
        {
            testFiles.Add(this.CreateZipTestFileData(i));
        }

        var channel = Channel.CreateUnbounded<FileData>();
        foreach (var file in testFiles)
        {
            await channel.Writer.WriteAsync(file);
        }

        channel.Writer.Complete();

        // Act
        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert — audit file totalRecords should equal fileCount, not fileCount+1
        var propertiesPath = loadPath + "_properties.json";
        Assert.True(File.Exists(propertiesPath));
        var json = await File.ReadAllTextAsync(propertiesPath);
        var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(fileCount, doc.RootElement.GetProperty("totalRecords").GetInt64());

        // Cleanup
        Directory.Delete(tempDir, true);
    }

    [Fact]
    public async Task CreateArchiveAsync_WhenProcessFileDataThrows_DisposesAllMemoryOwners()
    {
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "pdf", FileCount = 3, Concurrency = 1 }
        };

        var channel = Channel.CreateUnbounded<FileData>();

        var owner2 = new MockMemoryOwner();
        await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 2, FilePathInZip = "test2.pdf" }, MemoryOwner = owner2, Data = new byte[1] });

        var owner1 = new MockMemoryOwner();
        await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 1, FilePathInZip = null! }, MemoryOwner = owner1, Data = new byte[1] });

        var owner3 = new MockMemoryOwner();
        await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 3, FilePathInZip = "test3.pdf" }, MemoryOwner = owner3, Data = new byte[1] });

        channel.Writer.Complete();

        await Assert.ThrowsAnyAsync<Exception>(() => new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader));

        Assert.True(owner1.IsDisposed, "Current item memory owner should be disposed");
        Assert.True(owner2.IsDisposed, "Buffered item memory owner should be disposed");
        Assert.True(owner3.IsDisposed, "Unread item memory owner should be disposed");

        File.Delete(zipPath);
        File.Delete(loadPath);
    }

    [Fact]
    public async Task CreateArchiveAsync_DatColumnChaosOnStandardArchive_DoesNotMutateDatLines()
    {
        // Arrange
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "test.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            const int fileCount = 5;

            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    FileType = "pdf",
                    FileCount = fileCount,
                    Concurrency = 1,
                    IncludeLoadFile = false,
                },
                Chaos = new ChaosConfig
                {
                    ChaosMode = true,
                    ChaosAmount = "100%",
                    ChaosTypes = "columns",
                }
            };

            var testFiles = new List<FileData>();
            for (int i = 1; i <= fileCount; i++)
            {
                testFiles.Add(this.CreateZipTestFileData(i));
            }

            var channel = Channel.CreateUnbounded<FileData>();
            foreach (var file in testFiles)
            {
                await channel.Writer.WriteAsync(file);
            }
            channel.Writer.Complete();

            // Act
            await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

            // Assert — audit file totalRecords should equal fileCount
            var propertiesPath = loadPath + "_properties.json";
            Assert.True(File.Exists(propertiesPath));
            var json = await File.ReadAllTextAsync(propertiesPath);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var chaosModeElement = doc.RootElement.GetProperty("chaosMode");

            // Assert that chaos was NOT enabled in the audit properties
            Assert.Equal(0, chaosModeElement.GetProperty("totalAnomalies").GetInt32());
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
    public async Task CreateArchiveAsync_WhenWriteFailsOnPathCollision_DoesNotInvokeOnItemCommitted()
    {
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "pdf", FileCount = 2, Concurrency = 1 }
        };

        var channel = Channel.CreateUnbounded<FileData>();
        await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 1, FileName = "dup.pdf", FilePathInZip = "folder_001/dup.pdf" }, Data = new byte[] { 1 } });
        await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 2, FileName = "dup.pdf", FilePathInZip = "folder_001/dup.pdf" }, Data = new byte[] { 2 } });
        channel.Writer.Complete();

        var committedIndices = new List<long>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader, fd => committedIndices.Add(fd.WorkItem.Index)));

        Assert.Equal([1L], committedIndices);
    }

    [Fact]
    public async Task CreateArchiveAsync_WhenChannelEndsWithOutOfOrderGap_ThrowsInvalidOperationException()
    {
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "pdf", FileCount = 2, Concurrency = 1 }
        };

        var channel = Channel.CreateUnbounded<FileData>();
        await channel.Writer.WriteAsync(this.CreateZipTestFileData(2));
        channel.Writer.Complete();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader));
        Assert.Contains("out-of-order", ex.Message, StringComparison.Ordinal);
        Assert.Contains("index 1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateArchiveAsync_ReusingSinkAfterArchiveStream_ClearsDisposedStream()
    {
        var sink = new ZipArchiveSink();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "pdf", FileCount = 1, Concurrency = 1, IncludeLoadFile = true }
        };

        var zip1 = this.GetTempFilePath();
        var load1 = this.GetTempFilePath();
        sink.ArchiveStream = new MemoryStream();
        var ch1 = Channel.CreateUnbounded<FileData>();
        await ch1.Writer.WriteAsync(this.CreateZipTestFileData(1));
        ch1.Writer.Complete();
        await sink.CreateArchiveAsync(zip1, "load1.dat", load1, request, ch1.Reader);

        Assert.Null(sink.ArchiveStream);

        var zip2 = this.GetTempFilePath();
        var load2 = this.GetTempFilePath();
        var ch2 = Channel.CreateUnbounded<FileData>();
        await ch2.Writer.WriteAsync(this.CreateZipTestFileData(1));
        ch2.Writer.Complete();
        await sink.CreateArchiveAsync(zip2, "load2.dat", load2, request, ch2.Reader);

        Assert.True(File.Exists(zip2));
    }

    [Fact]
    public async Task CreateArchiveAsync_DuplicateNativeFilePath_ThrowsInvalidOperationException()
    {
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "test.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig { FileType = "pdf", FileCount = 2, Concurrency = 1 }
            };

            var channel = Channel.CreateUnbounded<FileData>();
            await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 1, FilePathInZip = "same.pdf" }, Data = new byte[10] });
            await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 2, FilePathInZip = "same.pdf" }, Data = new byte[10] });
            channel.Writer.Complete();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader));
            Assert.Contains("collision", ex.Message, StringComparison.OrdinalIgnoreCase);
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
    public async Task CreateArchiveAsync_AttachmentCollidesWithExistingNativeFile_ThrowsInvalidOperationException()
    {
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "test.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig { FileType = "pdf", FileCount = 2, Concurrency = 1 }
            };

            var channel = Channel.CreateUnbounded<FileData>();
            // Item 1 writes native file 2_attachment.jpg
            await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 1, FilePathInZip = "2_attachment.jpg" }, Data = new byte[10] });
            // Item 2 is an email that generates attachment.jpg -> 2_attachment.jpg
            await channel.Writer.WriteAsync(new FileData
            {
                WorkItem = new FileWorkItem { Index = 2, FilePathInZip = "mail.eml" },
                Data = new byte[10],
                Attachment = ("attachment.jpg", new byte[5])
            });
            channel.Writer.Complete();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader));
            Assert.Contains("collision", ex.Message, StringComparison.OrdinalIgnoreCase);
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
    public async Task CreateArchiveAsync_IncludedLoadFileCollidesWithNativeFile_ThrowsInvalidOperationException()
    {
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "test.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig { FileType = "pdf", FileCount = 1, Concurrency = 1, IncludeLoadFile = true }
            };

            var channel = Channel.CreateUnbounded<FileData>();
            // Native file has the same name as the included load file
            await channel.Writer.WriteAsync(new FileData { WorkItem = new FileWorkItem { Index = 1, FilePathInZip = "load.dat" }, Data = new byte[10] });
            channel.Writer.Complete();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader));
            Assert.Contains("collision", ex.Message, StringComparison.OrdinalIgnoreCase);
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
    public async Task CreateArchiveAsync_WithCancelledToken_TerminatesPromptlyAndCleansUpFileHandles()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 5,
                Concurrency = 1,
                IncludeLoadFile = false,
            },
        };

        var channel = Channel.CreateUnbounded<FileData>();
        for (int i = 1; i <= 5; i++)
        {
            await channel.Writer.WriteAsync(this.CreateZipTestFileData(i));
        }
        channel.Writer.Complete();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await new ZipArchiveSink().CreateArchiveAsync(
                zipPath, "load.dat", loadPath, request, channel.Reader, cancellationToken: cts.Token);
        });

        // Verify prompt termination and file handle cleanup
        using (var fs = new FileStream(zipPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.NotNull(fs);
        }
        File.Delete(zipPath);
    }

    [Fact]
    public async Task CreateArchiveAsync_WhenCancelledDuringProcessing_CleansUpFileHandles()
    {
        // Arrange
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 10,
                Concurrency = 1,
                IncludeLoadFile = false,
            },
        };

        var channel = Channel.CreateUnbounded<FileData>();
        using var cts = new CancellationTokenSource();

        // Cancel token after first item is committed
        Action<FileData> onItemCommitted = _ => cts.Cancel();

        for (int i = 1; i <= 10; i++)
        {
            await channel.Writer.WriteAsync(this.CreateZipTestFileData(i));
        }
        channel.Writer.Complete();

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await new ZipArchiveSink().CreateArchiveAsync(
                zipPath, "load.dat", loadPath, request, channel.Reader, onItemCommitted: onItemCommitted, cancellationToken: cts.Token);
        });

        // Verify file handle cleanup
        using (var fs = new FileStream(zipPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.NotNull(fs);
        }
        File.Delete(zipPath);
    }

    private class MockMemoryOwner : System.Buffers.IMemoryOwner<byte>
    {
        public bool IsDisposed { get; private set; }
        private readonly byte[] _buffer = new byte[10];
        public Memory<byte> Memory => _buffer;
        public void Dispose() { IsDisposed = true; }
    }

    [Fact]
    public async Task CreateArchiveAsync_EmlVsStandardTextContent_WritesCorrectPayloadBytes()
    {
        // Tests that EML and Standard file types write different extracted text payloads
        // (swapping EmlTextContent ⇄ StandardTextContent would be caught)
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "eml",
                FileCount = 1,
                Concurrency = 1,
                WithText = true,
            },
        };

        var testFile = this.CreateTestEmlFileData(1);

        var channel = Channel.CreateUnbounded<FileData>();
        await channel.Writer.WriteAsync(testFile);
        channel.Writer.Complete();

        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert - verify the EML text content was written (not standard text)
        ZipAssert.AssertValidZip(zipPath, 4, archive =>
        {
            var emlEntry = archive.GetEntry("folder1/test1.eml");
            Assert.NotNull(emlEntry);

            var textEntry = archive.GetEntry("folder1/test1.txt");
            Assert.NotNull(textEntry);

            // Read the text content and verify it's EML-specific (exact byte match)
            using var textStream = textEntry.Open();
            using var reader = new StreamReader(textStream);
            var textContent = reader.ReadToEnd();

            // EML extracted text should match the production constant exactly
            var expectedEmlText = System.Text.Encoding.UTF8.GetString(PlaceholderFiles.EmlExtractedText);
            Assert.Equal(expectedEmlText, textContent);
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_StandardTextContent_WritesPlaceholderExtractedText()
    {
        // Tests that standard file types (pdf, tiff, etc.) write placeholder extracted text
        var zipPath = this.GetTempFilePath();
        var loadPath = this.GetTempFilePath();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 1,
                Concurrency = 1,
                WithText = true,
            },
        };

        var testFile = this.CreateZipTestFileData(1);

        var channel = Channel.CreateUnbounded<FileData>();
        await channel.Writer.WriteAsync(testFile);
        channel.Writer.Complete();

        await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

        // Assert - verify the standard text content was written (exact byte match)
        ZipAssert.AssertValidZip(zipPath, 2, archive =>
        {
            var textEntry = archive.GetEntry("folder1/test1.txt");
            Assert.NotNull(textEntry);

            using var textStream = textEntry.Open();
            using var reader = new StreamReader(textStream);
            var textContent = reader.ReadToEnd();

            // Standard extracted text should match the production constant exactly
            var expectedStandardText = System.Text.Encoding.UTF8.GetString(PlaceholderFiles.ExtractedText);
            Assert.Equal(expectedStandardText, textContent);
        });
    }

    [Fact]
    public async Task CreateArchiveAsync_LoadFileWindow_NonCancellable_CleansUpSidecarsOnFailure()
    {
        // Tests the non-cancellable load-file window in ZipArchiveSink: the DAT sidecar is
        // created first, then the audit write fails, and the catch block must delete the
        // already-created sidecar instead of leaving a partial load file behind.
        var tempDir = Path.Combine(TempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "test.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    FileType = "pdf",
                    FileCount = 1,
                    Concurrency = 1,
                    IncludeLoadFile = false, // Load files written to disk as sidecars
                },
                LoadFile = new LoadFileConfig { Formats = new List<LoadFileFormat> { LoadFileFormat.Dat } },
            };

            var channel = Channel.CreateUnbounded<FileData>();
            await channel.Writer.WriteAsync(this.CreateZipTestFileData(1));
            channel.Writer.Complete();

            // DAT writes load.dat, then the audit target load.dat_properties.json. Make that
            // audit target a directory so opening it as a file fails after load.dat exists.
            var datSidecar = Path.Combine(tempDir, "load.dat");
            var auditTarget = Path.Combine(tempDir, "load.dat_properties.json");
            Directory.CreateDirectory(auditTarget);

            await Assert.ThrowsAnyAsync<Exception>(() =>
                new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader));

            Assert.False(File.Exists(datSidecar), "DAT sidecar must be cleaned up on failure.");
            Assert.True(Directory.Exists(auditTarget), "The pre-created audit directory should be untouched.");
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
    public async Task CreateArchiveAsync_EmptyLoadFileFormats_FallsBackToDatSidecar()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_emptyfmt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "archive.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig { FileCount = 1, FileType = "pdf", OutputPath = tempDir, IncludeLoadFile = false },
                LoadFile = new LoadFileConfig { Formats = [] },
            };

            var channel = Channel.CreateUnbounded<FileData>();
            await channel.Writer.WriteAsync(this.CreateZipTestFileData(1));
            channel.Writer.Complete();

            var actualLoadFile = await new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader);

            Assert.Equal(loadPath, actualLoadFile);
            Assert.True(File.Exists(loadPath));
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
    public async Task CreateArchiveAsync_StreamingModeDrainCancellation_ThrowsOperationCanceledException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_cancel_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "archive.zip");
            var loadPath = Path.Combine(tempDir, "load.dat");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig { FileCount = 1, FileType = "pdf", OutputPath = tempDir, IncludeLoadFile = false },
                LoadFile = new LoadFileConfig { Formats = [LoadFileFormat.Dat] },
            };

            var channel = Channel.CreateUnbounded<FileData>();
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new ZipArchiveSink().CreateArchiveAsync(zipPath, "load.dat", loadPath, request, channel.Reader, cancellationToken: cts.Token));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}


