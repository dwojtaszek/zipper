using System.Threading.Channels;
using Xunit;
using Zipper.Config;

namespace Zipper.Tests;

/// <summary>
/// Regression tests for pipeline fault handling: #788 (a faulting ZIP consumer must not
/// block the feeder) and #1514 (non-collision open errors fail promptly, and a consumer
/// that exits early must unblock producers instead of deadlocking).
/// </summary>
public class ParallelFileGeneratorConsumerFaultTests
{
    [SkippableFact]
    public async Task GenerateFilesAsync_NonCollisionOpenError_PropagatesIOException()
    {
        // procfs allows opening the output directory but rejects creating regular files.
        Skip.IfNot(OperatingSystem.IsLinux() && Directory.Exists("/proc/self"), "This test requires Linux procfs.");

        var tempDirectory = Directory.CreateTempSubdirectory();
        var outputPath = Path.Combine(tempDirectory.FullName, "output");
        Task<FileGenerationResult>? generation = null;
        try
        {
            Directory.CreateSymbolicLink(outputPath, "/proc/self");
            var expected = Record.Exception(() =>
                File.OpenHandle(Path.Combine(outputPath, "probe.zip"), FileMode.CreateNew, FileAccess.ReadWrite).Dispose()) as IOException;
            Skip.If(expected is null, "This test requires procfs to reject regular file creation with an IOException.");
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig { OutputPath = outputPath, FileCount = 1, FileType = "pdf" },
            };
            generation = Task.Run(() => new ParallelFileGenerator().GenerateFilesAsync(request));
            var failure = await Assert.ThrowsAnyAsync<IOException>(() => generation.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(expected.HResult, failure.HResult);
        }
        finally
        {
            if (generation is { IsCompleted: false })
            {
                // Release a regressed retry loop by replacing the symlink with a writable directory.
                Directory.Delete(outputPath);
                Directory.CreateDirectory(outputPath);
                await Record.ExceptionAsync(() => generation.WaitAsync(TimeSpan.FromSeconds(5)));
            }

            tempDirectory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateFilesAsync_ConsumerExitsBeforeDraining_StopsProducers(bool canceled)
    {
        var outputPath = Directory.CreateTempSubdirectory().FullName;
        using var cleanup = new CancellationTokenSource();
        Task<FileGenerationResult>? generation = null;
        try
        {
            var generator = new ParallelFileGenerator(new EarlyExitSink(canceled), customGenerators: null, maxInFlight: 1);
            generation = generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 100,
                    FileType = "pdf",
                    Concurrency = 2,
                },
            }, cleanup.Token);

            var completion = generation.WaitAsync(TimeSpan.FromSeconds(5));
            if (canceled)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => completion);
            }

            Assert.Empty(Directory.GetFileSystemEntries(outputPath));
        }
        finally
        {
            await cleanup.CancelAsync();
            if (generation is not null)
            {
                await Record.ExceptionAsync(() => generation.WaitAsync(TimeSpan.FromSeconds(5)));
            }

            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GenerateFilesAsync_ProducersCancelFirst_PropagatesCancellation()
    {
        var outputDirectory = Directory.CreateTempSubdirectory();
        using var cancellation = new CancellationTokenSource();
        try
        {
            var generator = new ParallelFileGenerator(new CancelBeforeProductionSink(cancellation));
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputDirectory.FullName,
                    FileCount = 1,
                    FileType = "pdf",
                    Concurrency = 1,
                },
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                generator.GenerateFilesAsync(request, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(outputDirectory.GetFileSystemInfos());
        }
        finally
        {
            outputDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GenerateFilesAsync_CancellationAfterSinkFinalizes_PreservesArchiveAndLoadFile()
    {
        var outputDirectory = Directory.CreateTempSubdirectory();
        using var cancellation = new CancellationTokenSource();
        try
        {
            var generator = new ParallelFileGenerator(new CancelAfterFinalizationSink(cancellation));
            var result = await generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputDirectory.FullName,
                    FileCount = 1,
                    FileType = "pdf",
                    IncludeLoadFile = false,
                },
            }, cancellation.Token);

            Assert.True(cancellation.IsCancellationRequested);
            Assert.True(File.Exists(result.ZipFilePath));
            Assert.True(File.Exists(result.LoadFilePath));
        }
        finally
        {
            outputDirectory.Delete(recursive: true);
        }
    }

    [Fact(Timeout = 15000)]
    public async Task GenerateFilesAsync_ConsumerReturnsWithQueuedItems_FailsGeneration()
    {
        var outputPath = Directory.CreateTempSubdirectory().FullName;

        try
        {
            var generator = new ParallelFileGenerator(new PartialDrainSink(), customGenerators: null, maxInFlight: 10);

            var failure = await Assert.ThrowsAsync<IOException>(() => generator.GenerateFilesAsync(new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputPath,
                    FileCount = 5,
                    FileType = "pdf",
                    Concurrency = 2,
                },
            }).WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Contains("before draining", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, recursive: true);
            }
        }
    }

    [Fact(Timeout = 15000)]
    public async Task GenerateFilesAsync_ConsumerFaultsAfterOneItem_FeederDoesNotBlock()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var sink = new DelayedFaultSink(faultAfter: 1, delayBeforeFaultMs: 50);
            var generator = new ParallelFileGenerator(sink);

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

            var completed = await Task.WhenAny(generationTask, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(completed == generationTask, "GenerateFilesAsync did not fail within timeout (feeder likely blocked).");

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => generationTask);
            Assert.Equal("Simulated consumer fault after 1 entry", ex.Message);
        }
        finally
        {
            if (Directory.Exists(outputPath))
            {
                Directory.Delete(outputPath, true);
            }
        }
    }

    [Fact(Timeout = 15000)]
    public async Task GenerateFilesAsync_ConsumerFaultsImmediately_FeederDoesNotBlock()
    {
        var tempDir = Path.GetTempPath();
        var outputPath = Path.Combine(tempDir, Guid.NewGuid().ToString());
        Directory.CreateDirectory(outputPath);

        try
        {
            var sink = new ImmediateFaultSink();
            var generator = new ParallelFileGenerator(sink);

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

            var completed = await Task.WhenAny(generationTask, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(completed == generationTask, "GenerateFilesAsync did not fail within timeout (feeder likely blocked).");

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

    private sealed class EarlyExitSink(bool canceled) : IArchiveSink
    {
        public async Task<string> CreateArchiveAsync(string zipFilePath, string loadFileName, string loadFilePath, FileGenerationRequest request, ChannelReader<FileData> fileDataReader, Action<FileData>? onItemCommitted = null, CancellationToken cancellationToken = default)
        {
            var file = await fileDataReader.ReadAsync(cancellationToken);
            file.MemoryOwner?.Dispose();
            if (canceled)
            {
                throw new OperationCanceledException();
            }

            return loadFilePath;
        }
    }

    private sealed class CancelBeforeProductionSink(CancellationTokenSource cancellation) : IArchiveSink
    {
        public async Task<string> CreateArchiveAsync(string zipFilePath, string loadFileName, string loadFilePath, FileGenerationRequest request, ChannelReader<FileData> fileDataReader, Action<FileData>? onItemCommitted = null, CancellationToken cancellationToken = default)
        {
            // Cancel before the producers start and keep the consumer pending until they finish.
            cancellation.Cancel();
            await fileDataReader.Completion;
            return loadFilePath;
        }
    }

    private sealed class CancelAfterFinalizationSink(CancellationTokenSource cancellation) : IArchiveSink
    {
        public async Task<string> CreateArchiveAsync(string zipFilePath, string loadFileName, string loadFilePath, FileGenerationRequest request, ChannelReader<FileData> fileDataReader, Action<FileData>? onItemCommitted = null, CancellationToken cancellationToken = default)
        {
            var path = await new ZipArchiveSink().CreateArchiveAsync(
                zipFilePath, loadFileName, loadFilePath, request, fileDataReader, onItemCommitted, cancellationToken);
            await cancellation.CancelAsync();
            return path;
        }
    }

    private sealed class PartialDrainSink : IArchiveSink
    {
        public async Task<string> CreateArchiveAsync(string zipFilePath, string loadFileName, string loadFilePath, FileGenerationRequest request, ChannelReader<FileData> fileDataReader, Action<FileData>? onItemCommitted = null, CancellationToken cancellationToken = default)
        {
            var file = await fileDataReader.ReadAsync(cancellationToken);
            file.MemoryOwner?.Dispose();

            // Return with the remaining files queued instead of draining them. Wait for the
            // producers to finish so this exercises the completion-order race, not just the
            // consumer-wins race.
            while (fileDataReader.Count < request.Output.FileCount - 1)
            {
                await Task.Delay(1, cancellationToken);
            }
            await Task.Delay(50, cancellationToken);
            return loadFilePath;
        }
    }

    [Fact(Timeout = 15000)]
    public async Task GenerateFilesAsync_ProducerFaultsFirstThenConsumerFaultsOnCancel_SurfacesProducerFault()
    {
        var outputDirectory = Directory.CreateTempSubdirectory();
        try
        {
            using var consumerFaulted = new ManualResetEventSlim(false);
            var sink = new FaultOnCancelSink(consumerFaulted);
            var generators = new Dictionary<string, IFileGenerator>(StringComparer.OrdinalIgnoreCase)
            {
                ["pdf"] = new FirstItemFaultingSecondWaitingGenerator(consumerFaulted),
            };
            var generator = new ParallelFileGenerator(sink, generators);
            var request = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputDirectory.FullName,
                    FileCount = 2,
                    FileType = "pdf",
                    Concurrency = 2,
                },
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                generator.GenerateFilesAsync(request).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("Simulated producer root fault", ex.Message);
        }
        finally
        {
            outputDirectory.Delete(recursive: true);
        }
    }

    private sealed class ImmediateFaultSink : IArchiveSink
    {
        public Task<string> CreateArchiveAsync(string zipFilePath, string loadFileName, string loadFilePath, FileGenerationRequest request, ChannelReader<FileData> fileDataReader, Action<FileData>? onItemCommitted = null, CancellationToken cancellationToken = default)
        {
            throw new IOException("Simulated consumer fault");
        }
    }

    private sealed class FaultOnCancelSink(ManualResetEventSlim consumerFaulted) : IArchiveSink
    {
        public async Task<string> CreateArchiveAsync(string zipFilePath, string loadFileName, string loadFilePath, FileGenerationRequest request, ChannelReader<FileData> fileDataReader, Action<FileData>? onItemCommitted = null, CancellationToken cancellationToken = default)
        {
            try
            {
                await foreach (var _ in fileDataReader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                }
            }
            catch (OperationCanceledException ex)
            {
                consumerFaulted.Set();
                throw new IOException("Secondary consumer cleanup fault", ex);
            }

            return loadFilePath;
        }
    }

    private sealed class FirstItemFaultingSecondWaitingGenerator(ManualResetEventSlim consumerFaulted) : IFileGenerator
    {
        public string FileType => "pdf";

        public bool IsPlaceholderBased => false;

        public GeneratedFileContent Generate(FileWorkItem workItem, FileGenerationRequest request)
        {
            if (workItem.Index == 1)
            {
                throw new InvalidOperationException("Simulated producer root fault");
            }

            // Delay sibling producer until consumer has already faulted so Task.WhenAny picks consumerTask first.
            consumerFaulted.Wait(TimeSpan.FromSeconds(5));
            return new GeneratedFileContent { Content = [1, 2, 3] };
        }
    }
}
