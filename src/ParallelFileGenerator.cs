using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Zipper.Config;
using Zipper.Emails;

namespace Zipper;

/// <summary>
/// Generates files in parallel with controlled concurrency and memory pooling.
/// </summary>
public class ParallelFileGenerator
{
    private readonly PerformanceMonitor performanceMonitor = new PerformanceMonitor();
    private readonly IArchiveSink archiveSink;
    private readonly IReadOnlyDictionary<string, IFileGenerator>? customGenerators;
    private readonly int? maxInFlight;

    public ParallelFileGenerator() : this(new ZipArchiveSink())
    {
    }

    public ParallelFileGenerator(int maxInFlight) : this(new ZipArchiveSink(), maxInFlight: maxInFlight)
    {
    }

    internal ParallelFileGenerator(IArchiveSink archiveSink, int? maxInFlight = null)
        : this(archiveSink, customGenerators: null, maxInFlight: maxInFlight)
    {
    }

    internal ParallelFileGenerator(IArchiveSink archiveSink, IReadOnlyDictionary<string, IFileGenerator>? customGenerators, int? maxInFlight = null)
    {
        this.archiveSink = archiveSink ?? throw new ArgumentNullException(nameof(archiveSink));
        this.customGenerators = customGenerators;
        this.maxInFlight = maxInFlight;
    }

    public async Task<FileGenerationResult> GenerateFilesAsync(FileGenerationRequest request, CancellationToken cancellationToken = default)
    {
        string zipFilePath = string.Empty;
        string? loadFilePath = null;
        var createdFiles = new List<string>();
        FileStream? archiveStream = null;

        ArgumentNullException.ThrowIfNull(request);

        // Clone to avoid mutating the caller's request object
        request = request.Clone();

        this.performanceMonitor.Start(request.Output.FileCount);

        try
        {
            ValidateGenerationRequest(request);

            ChaosEngine? emailChaosEngine = ChaosEngineBuilder.BuildForStandardEmail(request);
            ChaosEngine? tiffChaosEngine = ChaosEngineBuilder.BuildForStandardTiff(request);

            var generators = this.customGenerators ?? BuildGenerators(request);

            Directory.CreateDirectory(request.Output.OutputPath);

            var (createdStream, baseFileName, createdZipPath) = CreateUniqueArchiveStream(request.Output.OutputPath, cancellationToken);
            archiveStream = createdStream;
            zipFilePath = createdZipPath;
            createdFiles.Add(zipFilePath);

            var loadFileName = $"{baseFileName}.dat";
            loadFilePath = Path.Combine(request.Output.OutputPath, loadFileName);

            long paddingPerFile = this.CalculateTargetPadding(request, generators);
            int inFlightBound = this.ResolveInFlightBound(request);

            var orderingWindow = new OrderingWindow(inFlightBound);
            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var (workChannelReader, workChannelWriter) = CreateWorkChannel(request, pipelineCts.Token);
            var resultChannel = Channel.CreateBounded<FileData>(new BoundedChannelOptions(Math.Max(inFlightBound, request.Output.Concurrency * 2))
            {
                FullMode = BoundedChannelFullMode.Wait,
            });

            Action<FileData> onItemCommitted = fileData => orderingWindow.OnItemCommitted(fileData.WorkItem.Index);

            var (consumerTask, remainingStream) = await this.StartArchiveConsumerAsync(
                archiveStream,
                zipFilePath,
                loadFileName,
                loadFilePath,
                request,
                resultChannel.Reader,
                onItemCommitted,
                emailChaosEngine,
                tiffChaosEngine,
                pipelineCts.Token).ConfigureAwait(false);
            archiveStream = remainingStream;

            try
            {
                var workerContext = new WorkerContext(
                    workChannelReader,
                    paddingPerFile,
                    resultChannel.Writer,
                    orderingWindow,
                    request,
                    generators,
                    pipelineCts,
                    emailChaosEngine,
                    tiffChaosEngine);

                var producerTasks = Enumerable.Range(0, request.Output.Concurrency)
                    .Select(i => Task.Run(() => this.ProcessFileWorkAsync(workerContext, cancellationToken), cancellationToken))
                    .ToList();

                var producerException = await AwaitProducersOrEarlyConsumerAsync(
                    producerTasks,
                    consumerTask,
                    pipelineCts,
                    orderingWindow,
                    resultChannel.Writer,
                    workChannelWriter,
                    cancellationToken).ConfigureAwait(false);

                string actualLoadFilePath = await AwaitConsumerAndRethrowAsync(consumerTask, producerException).ConfigureAwait(false);

                this.performanceMonitor.FinalizeProgress();
                var performanceMetrics = this.performanceMonitor.Stop();

                return BuildGenerationResult(zipFilePath, actualLoadFilePath, request, performanceMetrics);
            }
            finally
            {
                DrainChannels(resultChannel, workChannelWriter);
            }
        }
        catch
        {
            this.performanceMonitor.Stop();
            await CleanupFailedRunAsync(archiveStream, createdFiles).ConfigureAwait(false);
            throw;
        }
    }

    private static void ValidateGenerationRequest(FileGenerationRequest request)
    {
        bool hasEml = request.Output.HasFileType("eml");
        bool hasTiff = request.Output.HasFileType("tiff");
        if (!ChaosScenarios.IsGenerationChaosAllowed(
                chaosMode: request.Chaos.ChaosMode,
                loadfileOnly: request.LoadfileOnly,
                productionSetMode: false,
                hasEml: hasEml,
                hasTiff: hasTiff,
                scenario: request.Chaos.ChaosScenario))
        {
            throw new InvalidOperationException(ChaosScenarios.GenerationChaosRequirement);
        }

        if (!ChaosScenarios.IsNativeScenarioAllowed(
                scenario: request.Chaos.ChaosScenario,
                chaosMode: request.Chaos.ChaosMode,
                loadfileOnly: request.LoadfileOnly,
                hasEml: hasEml,
                hasTiff: hasTiff,
                productionSetMode: false))
        {
            throw new InvalidOperationException(ChaosScenarios.NativeScenarioRequirement);
        }

        if (request.Output.FileCount <= 0)
        {
            throw new ArgumentException("File count must be positive", nameof(request.Output.FileCount));
        }

        if (request.Output.Concurrency <= 0)
        {
            request.Output = request.Output with { Concurrency = PerformanceConstants.DefaultConcurrency };
        }
    }

    private static (FileStream Stream, string BaseFileName, string ZipFilePath) CreateUniqueArchiveStream(
        string outputPath,
        CancellationToken cancellationToken)
    {
        const int MaxArchiveCreationAttempts = 10_000;
        var baseTime = DateTime.UtcNow;
        int suffix = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (suffix >= MaxArchiveCreationAttempts)
            {
                throw new IOException($"Unable to create a unique archive file in '{outputPath}' after {MaxArchiveCreationAttempts} attempts.");
            }

            var baseFileName = suffix == 0
                ? $"archive_{baseTime:yyyyMMdd_HHmmss}"
                : $"archive_{baseTime:yyyyMMdd_HHmmss}_{suffix}";

            var candidateZip = Path.Combine(outputPath, $"{baseFileName}.zip");
            if (HasExistingRunFiles(outputPath, baseFileName))
            {
                suffix++;
                continue;
            }

            try
            {
                var stream = new FileStream(candidateZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: true);
                return (stream, baseFileName, candidateZip);
            }
            catch (IOException) when (File.Exists(candidateZip))
            {
                suffix++;
            }
        }
    }

    private long CalculateTargetPadding(FileGenerationRequest request, IReadOnlyDictionary<string, IFileGenerator> generators)
    {
        if (!request.Output.TargetZipSize.HasValue)
        {
            return 0;
        }

        // Baseline is the allocation-weighted average per-file content size across
        // participating types (placeholder content size, 1024 fallback for the rest).
        var plan = request.Output.FileTypePlan;
        Dictionary<string, long>? sourceTypeCounts = null;
        if (request.SourceRecords is not null)
        {
            sourceTypeCounts = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var row in request.SourceRecords)
            {
                sourceTypeCounts[row.FileType] = sourceTypeCounts.TryGetValue(row.FileType, out var c) ? c + 1 : 1;
            }
        }

        long weightedSize = 0;
        long weightedCount = 0;
        foreach (var (type, generator) in generators)
        {
            long typeCount = plan?.GetTypeCount(type)
                ?? (sourceTypeCounts is not null && sourceTypeCounts.TryGetValue(type, out var sc) ? sc : request.Output.FileCount);
            long perFileSize = generator.IsPlaceholderBased ? PlaceholderFiles.GetContent(type).Length : 1024;
            weightedSize += perFileSize * typeCount;
            weightedCount += typeCount;
        }

        var baseSize = weightedCount > 0
            ? (int)Math.Min(int.MaxValue, weightedSize / weightedCount)
            : 1024;

        return this.CalculatePaddingPerFile(request.Output.TargetZipSize.Value, baseSize, request.Output.FileCount, request.Output.WithText, request.Output.CompressionMethod);
    }

    private int ResolveInFlightBound(FileGenerationRequest request)
    {
        int inFlightBound = this.maxInFlight ?? request.Output.MaxInFlight ?? Math.Max(request.Output.Concurrency * 2, 2);
        return inFlightBound <= 0 ? Math.Max(request.Output.Concurrency * 2, 2) : inFlightBound;
    }

    private async Task<(Task<string> ConsumerTask, FileStream? RemainingStream)> StartArchiveConsumerAsync(
        FileStream archiveStream,
        string zipFilePath,
        string loadFileName,
        string loadFilePath,
        FileGenerationRequest request,
        ChannelReader<FileData> resultReader,
        Action<FileData> onItemCommitted,
        ChaosEngine? emailChaosEngine,
        ChaosEngine? tiffChaosEngine,
        CancellationToken cancellationToken)
    {
        // Start the consumer task to write the archive concurrently. The anomaly provider is read by the
        // consumer after the producers finish, so the audit sees every anomaly.
        Func<IReadOnlyList<ChaosAnomaly>>? anomalyProvider = emailChaosEngine is null && tiffChaosEngine is null
            ? null
            : () => ChaosEngine.NativeAnomalies(emailChaosEngine, tiffChaosEngine);

        if (this.archiveSink is ZipArchiveSink zipSink)
        {
            zipSink.ArchiveStream = archiveStream;
            var task = zipSink.CreateArchiveAsync(zipFilePath, loadFileName, loadFilePath, request, resultReader, onItemCommitted, cancellationToken, anomalyProvider);
            return (task, archiveStream);
        }

        await archiveStream.DisposeAsync().ConfigureAwait(false);
        var customTask = this.archiveSink.CreateArchiveAsync(zipFilePath, loadFileName, loadFilePath, request, resultReader, onItemCommitted, cancellationToken, anomalyProvider);
        return (customTask, null);
    }

    private static async Task<Exception?> AwaitProducersOrEarlyConsumerAsync(
        List<Task> producerTasks,
        Task<string> consumerTask,
        CancellationTokenSource pipelineCts,
        OrderingWindow orderingWindow,
        ChannelWriter<FileData> resultWriter,
        ChannelWriter<FileWorkItem> workWriter,
        CancellationToken cancellationToken)
    {
        var allProducersTask = Task.WhenAll(producerTasks);
        Exception? producerException = null;
        try
        {
            var completed = await Task.WhenAny(allProducersTask, consumerTask).ConfigureAwait(false);
            if (completed == consumerTask)
            {
                // Consumer exited before producers finished (faulted, canceled, or completed early) —
                // cancel pipeline CTS and complete channels to unblock producers and the feeder.
                await pipelineCts.CancelAsync().ConfigureAwait(false);
                var consumerFailure = (Exception?)consumerTask.Exception
                    ?? (consumerTask.IsCanceled ? new OperationCanceledException(cancellationToken) : null);
                orderingWindow.CancelAll(consumerFailure);
                resultWriter.TryComplete(consumerFailure);
                workWriter.TryComplete(consumerFailure);
                await Task.WhenAll(producerTasks).ContinueWith(_ => { }, CancellationToken.None).ConfigureAwait(false);
                if (!consumerTask.IsFaulted && allProducersTask.IsFaulted && allProducersTask.Exception is not null)
                {
                    producerException = SelectProducerException(allProducersTask.Exception, allProducersTask, cancellationToken);
                }
            }
            else
            {
                await allProducersTask.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            producerException = SelectProducerException(ex, allProducersTask, cancellationToken);
        }
        finally
        {
            // Signal production done so consumer can drain and exit
            resultWriter.TryComplete(producerException);
            workWriter.TryComplete(producerException);
        }

        return producerException;
    }

    private static Exception SelectProducerException(Exception caught, Task allProducersTask, CancellationToken cancellationToken)
    {
        if (allProducersTask.IsFaulted && allProducersTask.Exception is not null)
        {
            var nonCancellation = allProducersTask.Exception.Flatten().InnerExceptions
                .FirstOrDefault(e => e is not OperationCanceledException || cancellationToken.IsCancellationRequested);
            if (nonCancellation is not null)
            {
                return nonCancellation;
            }
        }

        return caught;
    }

    private static async Task<string> AwaitConsumerAndRethrowAsync(Task<string> consumerTask, Exception? producerException)
    {
        // Always wait for consumer (releases zip file handles)
        string actualLoadFilePath = string.Empty;
        try
        {
            actualLoadFilePath = await consumerTask.ConfigureAwait(false);
        }
        catch when (producerException is not null)
        {
            // If producers faulted first, suppress consumer cancellation/fault and rethrow producerException
        }

        RethrowIfNotNull(producerException);
        return actualLoadFilePath;
    }

    private static FileGenerationResult BuildGenerationResult(
        string? zipFilePath,
        string? actualLoadFilePath,
        FileGenerationRequest request,
        PerformanceMetrics performanceMetrics)
    {
        long actualZipSize = 0;
        ZipSizeVerificationResult? zipSizeVerification = null;

        if (zipFilePath is not null && File.Exists(zipFilePath))
        {
            actualZipSize = new FileInfo(zipFilePath).Length;
            if (request.Output.TargetZipSize.HasValue)
            {
                var (isWithinTolerance, deviation) = ZipSizeVerifier.Verify(request.Output.TargetZipSize.Value, actualZipSize);
                zipSizeVerification = new ZipSizeVerificationResult(isWithinTolerance, deviation);
            }
        }

        return new FileGenerationResult
        {
            ZipFilePath = zipFilePath ?? string.Empty,
            LoadFilePath = actualLoadFilePath ?? string.Empty,
            FilesGenerated = request.Output.FileCount,
            GenerationTime = TimeSpan.FromMilliseconds(performanceMetrics.ElapsedMilliseconds),
            FilesPerSecond = performanceMetrics.FilesPerSecond,
            ActualZipSize = actualZipSize,
            ZipSizeVerification = zipSizeVerification,
        };
    }

    private static void DrainChannels(Channel<FileData> resultChannel, ChannelWriter<FileWorkItem> workChannelWriter)
    {
        resultChannel.Writer.TryComplete();
        workChannelWriter.TryComplete();
        while (resultChannel.Reader.TryRead(out var fileData))
        {
            fileData.MemoryOwner?.Dispose();
        }
    }

    private static async Task CleanupFailedRunAsync(FileStream? archiveStream, List<string> createdFiles)
    {
        if (archiveStream is not null)
        {
            await archiveStream.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var file in createdFiles)
        {
            if (File.Exists(file))
            {
                try
                {
                    File.Delete(file);
                }
#pragma warning disable CA1031
#pragma warning disable RCS1075
                catch (Exception)
                {
                    // Best-effort cleanup; do not mask the original generation exception.
                }
#pragma warning restore RCS1075
#pragma warning restore CA1031
            }
        }
    }

    internal static bool HasExistingRunFiles(string outputPath, string baseFileName)
    {
        if (!Directory.Exists(outputPath))
        {
            return false;
        }

        try
        {
            var pattern = $"{baseFileName}*";
            foreach (var file in Directory.EnumerateFiles(outputPath, pattern))
            {
                var fileName = Path.GetFileName(file);
                if (string.Equals(fileName, baseFileName, StringComparison.OrdinalIgnoreCase) ||
                    fileName.StartsWith(baseFileName + ".", StringComparison.OrdinalIgnoreCase) ||
                    fileName.StartsWith(baseFileName + "_", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
#pragma warning disable CA1031
#pragma warning disable RCS1075
        catch (Exception)
        {
            // Best-effort check
        }
#pragma warning restore RCS1075
#pragma warning restore CA1031

        return false;
    }

    private static IReadOnlyDictionary<string, IFileGenerator> BuildGenerators(FileGenerationRequest request)
        => FileGeneratorFactory.CreateMap(request);

    private static (ChannelReader<FileWorkItem> Reader, ChannelWriter<FileWorkItem> Writer) CreateWorkChannel(FileGenerationRequest request, CancellationToken cancellationToken)
    {
        var output = request.Output;
        var fileCount = output.FileCount;
        var folders = output.Folders;
        var distribution = request.LoadFile.Distribution;
        var sourceRecords = request.SourceRecords;
        var channel = Channel.CreateBounded<FileWorkItem>(new BoundedChannelOptions(output.Concurrency * 2)
        {
            FullMode = BoundedChannelFullMode.Wait,
        });
        var writer = channel.Writer;

        _ = Task.Run(async () =>
        {
            try
            {
                if (sourceRecords is not null)
                {
                    // Source-Driven Generation: paths, File Types, and record identity come from
                    // Source Records; the distribution algorithm and folder numbering do not apply.
                    long sourceIndex = 0;
                    foreach (var row in sourceRecords)
                    {
                        sourceIndex++;
                        await writer.WriteAsync(row.ToWorkItem(sourceIndex), cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    for (long i = 1; i <= fileCount; i++)
                    {
                        var fileType = output.ResolveFileType(i);
                        var folderNumber = Distributions.GetFolderNumber(i, fileCount, folders, distribution);
                        var folderName = $"folder_{folderNumber:D3}";
                        var fileName = $"{i:D8}.{fileType}";
                        var filePathInZip = $"{folderName}/{fileName}";

                        await writer.WriteAsync(new FileWorkItem
                        {
                            Index = i,
                            FolderNumber = folderNumber,
                            FolderName = folderName,
                            FileName = fileName,
                            FilePathInZip = filePathInZip,
                            FileType = fileType,
                        }, cancellationToken).ConfigureAwait(false);
                    }
                }

                writer.Complete();
            }
            catch (Exception ex)
            {
                writer.Complete(ex);
            }
        }, cancellationToken);

        return (channel.Reader, writer);
    }

    private async Task ProcessFileWorkAsync(WorkerContext context, CancellationToken cancellationToken)
    {
        long filesProcessed = 0;

        try
        {
            await foreach (var workItem in context.Reader.ReadAllAsync(context.PipelineCts.Token).ConfigureAwait(false))
            {
                await context.OrderingWindow.WaitForPermitAsync(workItem.Index, context.PipelineCts.Token).ConfigureAwait(false);

                var fileGenerator = context.Generators[workItem.EffectiveFileType(context.Request)];
                var fileData = this.GenerateFileData(workItem, context.PaddingPerFile, context.Request, fileGenerator, context.EmailChaosEngine, context.TiffChaosEngine);
                try
                {
                    await context.Writer.WriteAsync(fileData, context.PipelineCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    fileData.MemoryOwner?.Dispose();
                    throw;
                }

                filesProcessed++;
                if (filesProcessed % PerformanceConstants.ProgressBatchSize == 0)
                {
                    this.performanceMonitor.ReportFilesCompleted(PerformanceConstants.ProgressBatchSize);
                }
            }

            // Report any remaining files
            if (filesProcessed % PerformanceConstants.ProgressBatchSize != 0)
            {
                var remainingFiles = filesProcessed % PerformanceConstants.ProgressBatchSize;
                this.performanceMonitor.ReportFilesCompleted(remainingFiles);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await context.PipelineCts.CancelAsync().ConfigureAwait(false);
            context.OrderingWindow.CancelAll(ex);
            throw;
        }
    }

    private sealed record WorkerContext(
        ChannelReader<FileWorkItem> Reader,
        long PaddingPerFile,
        ChannelWriter<FileData> Writer,
        OrderingWindow OrderingWindow,
        FileGenerationRequest Request,
        IReadOnlyDictionary<string, IFileGenerator> Generators,
        CancellationTokenSource PipelineCts,
        ChaosEngine? EmailChaosEngine = null,
        ChaosEngine? TiffChaosEngine = null);

    internal FileData GenerateFileData(
        FileWorkItem workItem,
        long paddingPerFile,
        FileGenerationRequest request,
        IFileGenerator fileGenerator,
        ChaosEngine? emailChaosEngine = null,
        ChaosEngine? tiffChaosEngine = null)
    {
        var generated = fileGenerator.Generate(workItem, request);
        if (emailChaosEngine is not null)
        {
            generated = emailChaosEngine.ApplyEmailChaos(workItem, generated);
        }

        if (tiffChaosEngine is not null)
        {
            generated = tiffChaosEngine.ApplyTiffChaos(workItem, generated);
        }
        var fileContent = generated.Content;
        var attachmentPayloads = generated.GetAttachments();
        var attachment = generated.Attachment
            ?? (attachmentPayloads.Count > 0 ? attachmentPayloads[0] : null);
        var attachmentMetadata = FileAttachmentMetadata.FromPayloads(attachmentPayloads, request, workItem);
        var pageCount = generated.PageCount;
        var email = generated.Email;

        var effectivePadding = paddingPerFile;

        // Cap the total size to the maximum allowed byte array size (2GB - 56 bytes) to prevent OutOfMemoryException
        const int maxByteArraySize = 2147483591;
        if (fileContent.Length + effectivePadding > maxByteArraySize)
        {
            effectivePadding = maxByteArraySize - fileContent.Length;
        }

        var totalSize = fileContent.Length + effectivePadding;

        var rentSize = (int)Math.Min(totalSize, PerformanceConstants.MaxPoolSize);
        var memoryOwner = totalSize > 0 && totalSize <= PerformanceConstants.MaxPoolSize
            ? MemoryPool<byte>.Shared.Rent(rentSize)
            : null;

        if (memoryOwner is null)
        {
            // Unpadded content already is the whole Archive entry, so reuse the generated buffer instead of
            // holding a second copy of a large file. The buffer is aliased, so generators must return a fresh array.
            var data = effectivePadding == 0 ? fileContent : new byte[(int)totalSize];

            if (effectivePadding > 0)
            {
                Buffer.BlockCopy(fileContent, 0, data, 0, fileContent.Length);

                if (request.Metadata.Seed.HasValue)
                {
                    var fileSeed = unchecked((int)(request.Metadata.Seed.Value + workItem.Index));
                    var rng = new DeterministicPaddingRng(fileSeed);
                    var paddingSpan = data.AsSpan(fileContent.Length, (int)effectivePadding);
                    rng.Fill(paddingSpan);
                }
                else
                {
                    var padding = new byte[Math.Min(effectivePadding, 1024 * 1024)];
                    RandomNumberGenerator.Fill(padding);

                    int offset = fileContent.Length;
                    long remaining = effectivePadding;
                    while (remaining > 0)
                    {
                        int toCopy = (int)Math.Min(remaining, padding.Length);
                        Buffer.BlockCopy(padding, 0, data, offset, toCopy);
                        offset += toCopy;
                        remaining -= toCopy;
                    }
                }
            }

            var hashes = HashComputer.ComputeHashes(data, request.Hash, workItem, request);
            var hash = hashes is not null && hashes.TryGetValue(Config.HashAlgorithm.MD5, out var md5Hash)
                ? md5Hash
                : string.Empty;

            return new FileData
            {
                WorkItem = workItem,
                Data = data,
                DataLength = (int)totalSize,
                Attachment = attachment,
                AttachmentPayloads = attachmentPayloads,
                AttachmentMetadata = attachmentMetadata,
                PageCount = pageCount,
                Email = email,
                Hash = hash,
                Hashes = hashes,
            };
        }

        try
        {
            fileContent.CopyTo(memoryOwner.Memory.Span);

            if (effectivePadding > 0)
            {
                var paddingSpan = memoryOwner.Memory.Span.Slice(fileContent.Length, (int)effectivePadding);
                if (request.Metadata.Seed.HasValue)
                {
                    var fileSeed = unchecked((int)(request.Metadata.Seed.Value + workItem.Index));
                    var rng = new DeterministicPaddingRng(fileSeed);
                    rng.Fill(paddingSpan);
                }
                else
                {
                    RandomNumberGenerator.Fill(paddingSpan);
                }
            }

            var finalMemory = memoryOwner.Memory[..(int)totalSize];
            var hashes = HashComputer.ComputeHashes(finalMemory.Span, request.Hash, workItem, request);
            var finalHash = hashes is not null && hashes.TryGetValue(Config.HashAlgorithm.MD5, out var md5Hash)
                ? md5Hash
                : string.Empty;

            return new FileData
            {
                WorkItem = workItem,
                Data = finalMemory,
                DataLength = (int)totalSize,
                MemoryOwner = memoryOwner,
                Attachment = attachment,
                AttachmentPayloads = attachmentPayloads,
                AttachmentMetadata = attachmentMetadata,
                PageCount = pageCount,
                Email = email,
                Hash = finalHash,
                Hashes = hashes,
            };
        }
        catch
        {
            memoryOwner.Dispose();
            throw;
        }
    }

    internal long CalculatePaddingPerFile(long targetSize, int baseSize, long fileCount, bool withText, ZipCompressionMethod compressionMethod = ZipCompressionMethod.Deflate)
    {
        var estimatedBaseSize = EstimateCompressedSize(baseSize, fileCount, withText, compressionMethod);
        if (estimatedBaseSize >= targetSize)
        {
            throw new InvalidOperationException(
                $"Estimated minimum compressed size ({estimatedBaseSize:N0} bytes) already exceeds " +
                $"the target ZIP size ({targetSize:N0} bytes). Cannot proceed — reduce --count, " +
                $"use smaller files, or increase --target-zip-size.");
        }

        var padding = (targetSize - estimatedBaseSize) / fileCount;
        return Math.Min(padding, PerformanceConstants.MaxPaddingPerFile);
    }

    private static double GetCompressionRatio(ZipCompressionMethod method) => method switch
    {
        ZipCompressionMethod.Store => 1.0,
        ZipCompressionMethod.Deflate => 0.5,
        ZipCompressionMethod.Deflate64 => 0.5,
        ZipCompressionMethod.BZip2 => 0.4,
        _ => 0.5,
    };

    private static long EstimateCompressedSize(int contentSize, long count, bool withText, ZipCompressionMethod compressionMethod = ZipCompressionMethod.Deflate)
    {
        var ratio = GetCompressionRatio(compressionMethod);
        var baseSize = ratio >= 1.0 ? (long)contentSize : (long)(contentSize * ratio);
        if (withText)
        {
            baseSize += 50; // Text file overhead
        }

        return baseSize * count;
    }

    private static void RethrowIfNotNull(Exception? ex)
    {
        if (ex is not null)
        {
            ExceptionDispatchInfo.Capture(ex).Throw();
        }
    }

    private struct DeterministicPaddingRng
    {
        private uint state;

        public DeterministicPaddingRng(int seed)
        {
            // Use a mixer to avoid poor randomness if seed is small
            uint s = (uint)seed;
            s ^= s >> 16;
            s *= 0x7feb352dU;
            s ^= s >> 15;
            s *= 0x846ca68bU;
            s ^= s >> 16;
            this.state = s == 0 ? 0x12345678U : s;
        }

        public void Fill(Span<byte> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                this.state = unchecked((this.state * 1664525U) + 1013904223U);
                buffer[i] = (byte)(this.state >> 24);
            }
        }
    }
}

internal record FileWorkItem
{
    public long Index { get; init; }

    public int FolderNumber { get; init; }

    public string FolderName { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public string FilePathInZip { get; init; } = string.Empty;

    /// <summary>
    /// Per-record File Type (lowercased) for mixed-type runs. Empty means the
    /// request-level File Type applies (single-type runs and legacy constructions).
    /// </summary>
    public string FileType { get; init; } = string.Empty;

    /// <summary>Control Number override from a Source Record, or null for the default DOC{index} identity.</summary>
    public string? ControlNumberOverride { get; init; }

    /// <summary>Bates Number override from a Source Record, or null for the configured Bates sequence value.</summary>
    public string? BatesNumberOverride { get; init; }

    /// <summary>Extra source columns from a Source Record, mapped into Load File Metadata through a Column Profile.</summary>
    public IReadOnlyDictionary<string, string>? SourceMetadata { get; init; }

    /// <summary>Folder portion of the in-archive path with a trailing separator, or empty for root-level entries.</summary>
    public string FolderPrefix => this.folderPrefix ??= this.FolderName.Length > 0 ? this.FolderName + "/" : string.Empty;

    private string? folderPrefix;

    /// <summary>Returns the per-record File Type, falling back to the request-level type.</summary>
    public string EffectiveFileType(FileGenerationRequest request)
        => string.IsNullOrEmpty(this.FileType) ? request.Output.FileTypeLower : this.FileType;
}

internal record FileData
{
    public FileWorkItem WorkItem { get; init; } = new FileWorkItem();

    public ReadOnlyMemory<byte> Data { get; init; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Length of Data, stored explicitly because MemoryOwner is disposed
    /// before load file generation. Access DataLength, not Data.Length,
    /// after MemoryOwner.Dispose().
    /// </summary>
    public int DataLength { get; init; }

    /// <summary>The primary (first) Attachment for existing single-Attachment metadata consumers.</summary>
    public (string filename, byte[] content)? Attachment { get; init; }

    /// <summary>
    /// Generated Attachment payloads, retained until Archive emission (and inspected via
    /// GetAttachmentPayloads() in ProductionSetOrchestratorTests).
    /// </summary>
    public IReadOnlyList<(string filename, byte[] content)> AttachmentPayloads { get; init; }
        = Array.Empty<(string filename, byte[] content)>();

    /// <summary>
    /// Attachment filenames, lengths, and optional child hashes used by downstream Document Family writers.
    /// Payload bytes are intentionally omitted when File Data is spooled.
    /// </summary>
    public IReadOnlyList<FileAttachmentMetadata> AttachmentMetadata { get; init; }
        = Array.Empty<FileAttachmentMetadata>();

    private int? attachmentLength;

    /// <summary>
    /// Byte length of the Attachment content, stored explicitly because attachment payloads
    /// are not spooled to disk or preserved in memory for load file generation.
    /// Access AttachmentLength rather than Attachment.Value.content.Length after spooling/deserialization.
    /// </summary>
    public int AttachmentLength
    {
        get => this.attachmentLength ?? this.Attachment?.content.Length ?? 0;
        init => this.attachmentLength = value;
    }

    /// <summary>Returns all Attachment filenames and lengths, falling back to the primary Attachment.</summary>
    public IReadOnlyList<FileAttachmentMetadata> GetAttachmentMetadata()
    {
        if (this.AttachmentMetadata.Count > 0)
        {
            return this.AttachmentMetadata;
        }

        return this.Attachment.HasValue
            ? new[] { new FileAttachmentMetadata(this.Attachment.Value.filename, this.AttachmentLength) }
            : Array.Empty<FileAttachmentMetadata>();
    }

    /// <summary>Returns retained Attachment payloads, falling back to the primary Attachment.</summary>
    public IReadOnlyList<(string filename, byte[] content)> GetAttachmentPayloads()
    {
        if (this.AttachmentPayloads.Count > 0)
        {
            return this.AttachmentPayloads;
        }

        return this.Attachment.HasValue
            ? new[] { this.Attachment.Value }
            : Array.Empty<(string filename, byte[] content)>();
    }

    public IMemoryOwner<byte>? MemoryOwner { get; init; }

    public int PageCount { get; init; } = 1;

    public Email? Email { get; init; }

    public string Hash { get; init; } = string.Empty;

    public IReadOnlyDictionary<Config.HashAlgorithm, string>? Hashes { get; init; }

    public string? RedactedImageRelPath { get; init; }

    public string? RedactedTextRelPath { get; init; }

    /// <summary>Production Set extracted-text path from the plan; null outside Production Set mode (composers derive it).</summary>
    public string? TextRelPath { get; init; }

    /// <summary>Production Set image path from the plan; null outside Production Set mode (composers derive it).</summary>
    public string? ImageRelPath { get; init; }

    public string? NativePathOverride { get; init; }

    public string? RedactionReason { get; init; }
}

internal readonly record struct FileAttachmentMetadata(
    string FileName,
    int Length,
    IReadOnlyDictionary<Config.HashAlgorithm, string>? Hashes = null)
{
    public static FileAttachmentMetadata[] FromPayloads(
        IReadOnlyList<(string filename, byte[] content)> attachmentPayloads,
        FileGenerationRequest request,
        FileWorkItem workItem)
    {
        if (attachmentPayloads.Count == 0)
        {
            return Array.Empty<FileAttachmentMetadata>();
        }

        bool calculateHashes = request.Metadata.WithFamilies
            && (request.Hash.IsEnabled || request.LoadFile.Formats.Contains(LoadFileFormat.EdrmXml));
        var metadata = new FileAttachmentMetadata[attachmentPayloads.Count];
        for (int attachmentIndex = 0; attachmentIndex < attachmentPayloads.Count; attachmentIndex++)
        {
            var payload = attachmentPayloads[attachmentIndex];
            IReadOnlyDictionary<Config.HashAlgorithm, string>? hashes = calculateHashes
                ? CreateHashes(payload.content, request, workItem, attachmentIndex)
                : null;
            metadata[attachmentIndex] = new FileAttachmentMetadata(payload.filename, payload.content.Length, hashes);
        }

        return metadata;
    }

    private static IReadOnlyDictionary<Config.HashAlgorithm, string> CreateHashes(
        byte[] content,
        FileGenerationRequest request,
        FileWorkItem workItem,
        int attachmentIndex)
    {
        if (request.Hash.IsEnabled)
        {
            if (request.Hash.Mode == Config.HashMode.Actual)
            {
                return HashComputer.ComputeActualHashes(content, request.Hash);
            }

            var random = Config.HashUtility.CreateSeededRandom(
                request, workItem.Index + 1_000_000L + (attachmentIndex * 1_000_000_000L));
            var hashes = new Dictionary<Config.HashAlgorithm, string>(request.Hash.Algorithms.Count);
            foreach (var algorithm in request.Hash.Algorithms)
            {
                hashes[algorithm] = Config.HashUtility.GenerateSimulatedHash(algorithm, random);
            }

            return hashes;
        }

        return new Dictionary<Config.HashAlgorithm, string>
        {
            [Config.HashAlgorithm.MD5] = Config.HashUtility.ComputeHashHex(content, Config.HashAlgorithm.MD5),
        };
    }
}

internal sealed class OrderingWindow
{
    private readonly object lockObj = new();
    private readonly int windowSize;
    private long committedIndex;
    private readonly List<(long index, TaskCompletionSource tcs)> waiters = new();

    public OrderingWindow(int windowSize)
    {
        if (windowSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowSize), "Window size must be positive.");
        }

        this.windowSize = windowSize;
        this.committedIndex = 0;
    }

    public Task WaitForPermitAsync(long itemIndex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        TaskCompletionSource? tcsToWait = null;

        lock (this.lockObj)
        {
            if (itemIndex <= this.committedIndex + this.windowSize)
            {
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            this.waiters.Add((itemIndex, tcs));
            tcsToWait = tcs;
        }

        if (cancellationToken.CanBeCanceled)
        {
            var reg = cancellationToken.Register(() =>
            {
                lock (this.lockObj)
                {
                    this.waiters.RemoveAll(w => w.tcs == tcsToWait);
                }
                tcsToWait.TrySetCanceled(cancellationToken);
            });

            _ = tcsToWait.Task.ContinueWith(_ => reg.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        return tcsToWait.Task;
    }

    public void OnItemCommitted(long index)
    {
        List<TaskCompletionSource>? toNotify = null;

        lock (this.lockObj)
        {
            if (index > this.committedIndex)
            {
                this.committedIndex = index;
            }

            long maxAllowed = this.committedIndex + this.windowSize;
            for (int i = this.waiters.Count - 1; i >= 0; i--)
            {
                if (this.waiters[i].index <= maxAllowed)
                {
                    toNotify ??= new List<TaskCompletionSource>();
                    toNotify.Add(this.waiters[i].tcs);
                    this.waiters.RemoveAt(i);
                }
            }
        }

        if (toNotify is not null)
        {
            foreach (var tcs in toNotify)
            {
                tcs.TrySetResult();
            }
        }
    }

    public void CancelAll(Exception? exception = null)
    {
        List<TaskCompletionSource> toNotify;
        lock (this.lockObj)
        {
            toNotify = this.waiters.Select(w => w.tcs).ToList();
            this.waiters.Clear();
        }

        foreach (var tcs in toNotify)
        {
            if (exception is not null)
            {
                tcs.TrySetException(exception);
            }
            else
            {
                tcs.TrySetCanceled();
            }
        }
    }
}
