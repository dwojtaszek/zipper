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
            // Validate inputs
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

            ChaosEngine? emailChaosEngine = ChaosEngineBuilder.BuildForStandardEmail(request);
            ChaosEngine? tiffChaosEngine = ChaosEngineBuilder.BuildForStandardTiff(request);

            var generators = this.customGenerators ?? BuildGenerators(request);

            Directory.CreateDirectory(request.Output.OutputPath);

            string baseFileName;
            (archiveStream, zipFilePath, baseFileName) = ReserveArchive(request.Output.OutputPath, cancellationToken);
            createdFiles.Add(zipFilePath);

            var loadFileName = $"{baseFileName}.dat";
            loadFilePath = Path.Combine(request.Output.OutputPath, loadFileName);

            long paddingPerFile = 0;
            if (request.Output.TargetZipSize.HasValue)
            {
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

                paddingPerFile = this.CalculatePaddingPerFile(request.Output.TargetZipSize.Value, baseSize, request.Output.FileCount, request.Output.WithText, request.Output.CompressionMethod);
            }

            bool hasLargeNativePayloads = HasLargeNativePayloads(paddingPerFile, hasTiff, request.Tiff.IsRealistic);
            int defaultInFlight = !hasLargeNativePayloads
                ? Math.Max(request.Output.Concurrency * 32, 64)
                : Math.Max(request.Output.Concurrency * 2, 2);
            int inFlightBound = this.maxInFlight ?? request.Output.MaxInFlight ?? defaultInFlight;
            if (inFlightBound <= 0)
            {
                inFlightBound = defaultInFlight;
            }

            var orderingWindow = new OrderingWindow(inFlightBound);
            var faultTracker = new PipelineFaultTracker();
            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var resultChannel = Channel.CreateBounded<FileData>(new BoundedChannelOptions(Math.Max(inFlightBound, request.Output.Concurrency * 2))
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
            });

            Action<FileData> onItemCommitted = fileData =>
            {
                orderingWindow.OnItemCommitted(fileData.WorkItem.PipelineOrder);
            };

            // Start the consumer task to write the archive concurrently. The anomaly provider is read by the
            // consumer after the producers finish, so the audit sees every anomaly.
            Func<IReadOnlyList<ChaosAnomaly>>? anomalyProvider = emailChaosEngine is null && tiffChaosEngine is null
                ? null
                : () => ChaosEngine.NativeAnomalies(emailChaosEngine, tiffChaosEngine);
            Task<string> consumerTask;
            if (this.archiveSink is ZipArchiveSink zipSink)
            {
                zipSink.ArchiveStream = archiveStream;
                consumerTask = zipSink.CreateArchiveAsync(zipFilePath, loadFileName, loadFilePath, request, resultChannel.Reader, onItemCommitted, pipelineCts.Token, anomalyProvider);
            }
            else
            {
                await archiveStream.DisposeAsync();
                archiveStream = null;
                consumerTask = this.archiveSink.CreateArchiveAsync(zipFilePath, loadFileName, loadFilePath, request, resultChannel.Reader, onItemCommitted, pipelineCts.Token, anomalyProvider);
            }

            // Generate files in parallel (producers).
            // For synthetic runs (no SourceRecords), workers claim index batches lock-free instead of
            // hopping 500k+ individual FileWorkItem objects through a work channel.
            bool useSyntheticBatches = request.SourceRecords is null;
            ChannelReader<FileWorkItem>? workChannelReader = null;
            ChannelWriter<FileWorkItem>? workChannelWriter = null;
            if (request.SourceRecords is { } sourceRecords)
            {
                (workChannelReader, workChannelWriter) = CreateSourceWorkChannel(
                    sourceRecords,
                    request.Output.Concurrency,
                    pipelineCts.Token,
                    request.Output.RecordIndexes);
            }

            try
            {
                ZipEntryCompression? precompressLevel = this.archiveSink is ZipArchiveSink
                    ? ZipArchiveSink.ResolveEffectiveCompressionLevel(request)
                    : null;
                Dictionary<string, CachedStaticPayload>? staticPayloads = null;
                bool canCacheStaticHashes = CanCacheStaticActualHashes(request.Hash);
                if ((precompressLevel.HasValue || canCacheStaticHashes) && paddingPerFile == 0 && emailChaosEngine is null && tiffChaosEngine is null)
                {
                    foreach (var (type, generator) in generators)
                    {
                        if (generator.UsesStaticPayload(request))
                        {
                            staticPayloads ??= new Dictionary<string, CachedStaticPayload>(StringComparer.Ordinal);
                            var content = generator.IsPlaceholderBased
                                ? PlaceholderFiles.GetContent(type)
                                : generator.Generate(new FileWorkItem { Index = 1 }, request).Content;
                            var precompressed = precompressLevel.HasValue
                                ? PrecompressedZipPayload.GetOrCompressStatic(content, precompressLevel.Value)
                                : (PrecompressedZipPayload?)null;
                            var actualHashes = canCacheStaticHashes
                                ? HashComputer.GetOrComputeStaticActualHashes(content, request.Hash)
                                : null;
                            staticPayloads[type] = new CachedStaticPayload(content, precompressed, actualHashes);
                        }
                    }
                }

                int maxFairBatch = (int)Math.Max(1, request.Output.FileCount / Math.Max(1, request.Output.Concurrency * 2));
                int syntheticBatchSize = inFlightBound >= request.Output.Concurrency * 8
                    ? Math.Clamp(maxFairBatch, 1, paddingPerFile == 0 ? 32 : 4)
                    : 1;
                var syntheticCursor = useSyntheticBatches
                    ? new SyntheticWorkCursor(request.Output, request.LoadFile.Distribution, syntheticBatchSize)
                    : null;

                var workerContext = new WorkerContext(
                    workChannelReader,
                    paddingPerFile,
                    resultChannel.Writer,
                    orderingWindow,
                    request,
                    generators,
                    pipelineCts,
                    faultTracker,
                    emailChaosEngine,
                    tiffChaosEngine,
                    precompressLevel,
                    staticPayloads,
                    syntheticCursor);

                var producerTasks = Enumerable.Range(0, request.Output.Concurrency)
                    .Select(i => Task.Run(() => this.ProcessFileWorkAsync(workerContext, cancellationToken), cancellationToken))
                    .ToList();

                // Wait for all producers to complete, wrapped in a task that ensures completion
                var allProducersTask = Task.WhenAll(producerTasks);

                // The consumer normally drains the result channel after production ends.
                var completed = await Task.WhenAny(allProducersTask, consumerTask).ConfigureAwait(false);
                bool consumerExitedEarly = completed == consumerTask;
                Exception? producerException = null;
                try
                {
                    if (consumerExitedEarly)
                    {
                        faultTracker.TryClaimConsumerExit();
                        await pipelineCts.CancelAsync().ConfigureAwait(false);
                        orderingWindow.CancelAll(consumerTask.Exception);
                    }

                    await allProducersTask.ConfigureAwait(false);
                }
                catch when (consumerExitedEarly && !faultTracker.IsProducerFirst && (consumerTask.IsFaulted || allProducersTask.IsCanceled))
                {
                    // Preserve the consumer fault and ignore worker cancellation caused by shutdown.
                }
                catch (Exception ex)
                {
                    producerException = ex;
                    if (allProducersTask.IsFaulted && allProducersTask.Exception is not null)
                    {
                        var nonCancellation = allProducersTask.Exception.Flatten().InnerExceptions
                            .FirstOrDefault(e => e is not OperationCanceledException || cancellationToken.IsCancellationRequested);
                        if (nonCancellation is not null)
                        {
                            producerException = nonCancellation;
                        }
                    }
                }
                finally
                {
                    // Signal production done so consumer can drain and exit
                    resultChannel.Writer.TryComplete(producerException);
                    workChannelWriter?.TryComplete(producerException);
                }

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
                // Preserve successful output when cancellation arrives during Load File finalization.
                if (consumerExitedEarly || resultChannel.Reader.TryPeek(out _))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new IOException("The Archive consumer exited before draining the generated files.");
                }

                this.performanceMonitor.FinalizeProgress();
                var performanceMetrics = this.performanceMonitor.Stop();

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
                    ArchiveEntryPaths = (this.archiveSink as ZipArchiveSink)?.LastArchiveEntryPaths,
                    FilesGenerated = request.SelectedRecordCount,
                    GenerationTime = TimeSpan.FromMilliseconds(performanceMetrics.ElapsedMilliseconds),
                    FilesPerSecond = performanceMetrics.FilesPerSecond,
                    ActualZipSize = actualZipSize,
                    ZipSizeVerification = zipSizeVerification,
                };
            }
            finally
            {
                resultChannel.Writer.TryComplete();
                workChannelWriter?.TryComplete();
                while (resultChannel.Reader.TryRead(out var fileData))
                {
                    fileData.MemoryOwner?.Dispose();
                    fileData.PrecompressedEntry?.Owner?.Dispose();
                }
            }
        }
        catch
        {
            this.performanceMonitor.Stop();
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
                    catch (IOException ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Best-effort cleanup failed for {file}: {ex.Message}");
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Best-effort cleanup failed for {file}: {ex.Message}");
                    }
                }
            }

            throw;
        }
    }

    private static (FileStream Stream, string Path, string BaseName) ReserveArchive(string outputPath, CancellationToken cancellationToken)
    {
        const int maxArchiveNameAttempts = 1000;
        var baseTime = DateTime.UtcNow;
        IOException? lastCollision = null;
        foreach (int suffix in Enumerable.Range(0, maxArchiveNameAttempts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string baseFileName = suffix == 0
                ? $"archive_{baseTime:yyyyMMdd_HHmmss}"
                : $"archive_{baseTime:yyyyMMdd_HHmmss}_{suffix}";

            if (HasExistingRunFiles(outputPath, baseFileName))
            {
                continue;
            }

            var candidateZip = Path.Combine(outputPath, $"{baseFileName}.zip");
            try
            {
                var stream = new FileStream(candidateZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: false);
                return (stream, candidateZip, baseFileName);
            }
            catch (IOException ex) when (File.Exists(candidateZip) || Directory.Exists(candidateZip))
            {
                lastCollision = ex;
            }
        }

        throw new IOException(
            $"Could not reserve an Archive filename in '{outputPath}' after {maxArchiveNameAttempts} attempts.",
            lastCollision);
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
        catch (IOException ex)
        {
            System.Diagnostics.Debug.WriteLine($"Best-effort output-file probe failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            System.Diagnostics.Debug.WriteLine($"Best-effort output-file probe failed: {ex.Message}");
        }

        return false;
    }

    private static IReadOnlyDictionary<string, IFileGenerator> BuildGenerators(FileGenerationRequest request)
        => FileGeneratorFactory.CreateMap(request);

    private static (ChannelReader<FileWorkItem> Reader, ChannelWriter<FileWorkItem> Writer) CreateSourceWorkChannel(
        IReadOnlyList<SourceInput.SourceRecord> sourceRecords,
        int concurrency,
        CancellationToken cancellationToken,
        IReadOnlyList<long>? recordIndexes)
    {
        var channel = Channel.CreateBounded<FileWorkItem>(new BoundedChannelOptions(Math.Max(concurrency * 32, 256))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
        });
        var writer = channel.Writer;
        var selected = recordIndexes is { Count: > 0 } indexes ? indexes.ToHashSet() : null;

        _ = Task.Run(async () =>
        {
            try
            {
                // Source-Driven Generation: paths, File Types, and record identity come from
                // Source Records; the distribution algorithm and folder numbering do not apply.
                long sourceIndex = 0;
                long orderIndex = 0;
                foreach (var row in sourceRecords)
                {
                    sourceIndex++;
                    if (selected is not null && !selected.Contains(sourceIndex))
                    {
                        continue;
                    }

                    orderIndex++;
                    var workItem = row.ToWorkItem(sourceIndex);
                    workItem.OrderIndex = orderIndex;
                    await writer.WriteAsync(workItem, cancellationToken).ConfigureAwait(false);
                }

                writer.TryComplete();
            }
            catch (Exception ex)
            {
                writer.TryComplete(ex);
            }
        }, cancellationToken);

        return (channel.Reader, writer);
    }

    private static string[]? BuildFolderCache(int folders)
    {
        if (folders <= 0 || folders > 1024)
        {
            return null;
        }

        var cache = new string[folders + 1];
        for (int f = 1; f <= folders; f++)
        {
            cache[f] = $"folder_{f:D3}";
        }

        return cache;
    }

    private async ValueTask ProcessSingleWorkItemAsync(WorkerContext context, FileWorkItem workItem, CancellationToken token)
    {
        var permitTask = context.OrderingWindow.WaitForPermitAsync(workItem.PipelineOrder, token);
        if (!permitTask.IsCompletedSuccessfully)
        {
            await permitTask.ConfigureAwait(false);
        }

        var effectiveType = workItem.EffectiveFileType(context.Request);
        var fileGenerator = context.Generators[effectiveType];
        CachedStaticPayload? cachedStatic = null;
        if (context.StaticPayloads is not null && context.StaticPayloads.TryGetValue(effectiveType, out var sp))
        {
            cachedStatic = sp;
        }

        var fileData = this.GenerateFileData(workItem, context.PaddingPerFile, context.Request, fileGenerator, context.EmailChaosEngine, context.TiffChaosEngine, context.PrecompressLevel, cachedStatic);
        try
        {
            if (!context.Writer.TryWrite(fileData))
            {
                await context.Writer.WriteAsync(fileData, token).ConfigureAwait(false);
            }
        }
        catch
        {
            fileData.MemoryOwner?.Dispose();
            fileData.PrecompressedEntry?.Owner?.Dispose();
            throw;
        }
    }

    private async Task ProcessFileWorkAsync(WorkerContext context, CancellationToken cancellationToken)
    {
        long filesProcessed = 0;

        try
        {
            var token = context.PipelineCts.Token;
            if (context.SyntheticCursor is not null)
            {
                var cursor = context.SyntheticCursor;
                while (cursor.TryClaimBatch(out long startIdx, out long endIdx))
                {
                    token.ThrowIfCancellationRequested();
                    for (long idx = startIdx; idx <= endIdx; idx++)
                    {
                        await this.ProcessSingleWorkItemAsync(context, cursor.CreateWorkItem(idx), token).ConfigureAwait(false);
                        filesProcessed++;
                        if (filesProcessed % PerformanceConstants.ProgressBatchSize == 0)
                        {
                            this.performanceMonitor.ReportFilesCompleted(PerformanceConstants.ProgressBatchSize);
                        }
                    }
                }
            }
            else
            {
                while (await context.Reader!.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    while (context.Reader.TryRead(out var workItem))
                    {
                        await this.ProcessSingleWorkItemAsync(context, workItem, token).ConfigureAwait(false);
                        filesProcessed++;
                        if (filesProcessed % PerformanceConstants.ProgressBatchSize == 0)
                        {
                            this.performanceMonitor.ReportFilesCompleted(PerformanceConstants.ProgressBatchSize);
                        }
                    }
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
            if (ex is not OperationCanceledException)
            {
                context.FaultTracker.TryClaimProducerFault();
            }

            await context.PipelineCts.CancelAsync().ConfigureAwait(false);
            context.OrderingWindow.CancelAll(ex);
            throw;
        }
    }

    private sealed class PipelineFaultTracker
    {
        private int _firstFaultSource; // 0 = none, 1 = producer, 2 = consumer

        public bool IsProducerFirst => Volatile.Read(ref _firstFaultSource) == 1;

        public void TryClaimProducerFault() => Interlocked.CompareExchange(ref _firstFaultSource, 1, 0);

        public void TryClaimConsumerExit() => Interlocked.CompareExchange(ref _firstFaultSource, 2, 0);
    }

    private sealed class SyntheticWorkCursor
    {
        private readonly OutputConfig output;
        private readonly DistributionType distribution;
        private readonly long fileCount;
        private readonly long claimCount;
        private readonly IReadOnlyList<long>? selectedIndexes;
        private readonly int folders;
        private readonly int batchSize;
        private readonly string[]? folderCache;
        private readonly string[]? folderPrefixCache;
        private long nextIndex;

        public SyntheticWorkCursor(OutputConfig output, DistributionType distribution, int batchSize)
        {
            this.output = output;
            this.distribution = distribution;
            this.fileCount = output.FileCount;
            this.selectedIndexes = output.RecordIndexes is { Count: > 0 } indexes ? indexes : null;
            this.claimCount = this.selectedIndexes?.Count ?? this.fileCount;
            this.folders = output.Folders;
            this.batchSize = Math.Max(1, batchSize);
            this.folderCache = BuildFolderCache(this.folders);
            if (this.folderCache is not null)
            {
                this.folderPrefixCache = new string[this.folderCache.Length];
                for (int f = 1; f < this.folderCache.Length; f++)
                {
                    this.folderPrefixCache[f] = this.folderCache[f] + "/";
                }
            }
        }

        public bool TryClaimBatch(out long start, out long end)
        {
            long claimedEnd = Interlocked.Add(ref this.nextIndex, this.batchSize);
            start = claimedEnd - this.batchSize + 1;
            if (start > this.claimCount)
            {
                end = 0;
                return false;
            }

            end = Math.Min(claimedEnd, this.claimCount);
            return true;
        }

        public FileWorkItem CreateWorkItem(long claimPosition)
        {
            long i = this.selectedIndexes is null ? claimPosition : this.selectedIndexes[(int)claimPosition - 1];
            var fileType = this.output.ResolveFileType(i);
            var folderNumber = Distributions.GetFolderNumber(i, this.fileCount, this.folders, this.distribution);
            string folderName;
            string folderPrefix;
            if (this.folderCache is not null && (uint)folderNumber < (uint)this.folderCache.Length)
            {
                folderName = this.folderCache[folderNumber];
                folderPrefix = this.folderPrefixCache![folderNumber];
            }
            else
            {
                folderName = $"folder_{folderNumber:D3}";
                folderPrefix = folderName + "/";
            }

            var fileName = $"{i:D8}.{fileType}";
            return new FileWorkItem
            {
                Index = i,
                OrderIndex = claimPosition,
                FolderNumber = folderNumber,
                FolderName = folderName,
                FileName = fileName,
                FilePathInZip = string.Concat(folderPrefix, fileName),
                FileType = fileType,
            };
        }
    }

    internal readonly record struct CachedStaticPayload(
        byte[] SourceContent,
        PrecompressedZipPayload? Precompressed,
        IReadOnlyDictionary<Config.HashAlgorithm, string>? ActualHashes);

    private sealed record WorkerContext(
        ChannelReader<FileWorkItem>? Reader,
        long PaddingPerFile,
        ChannelWriter<FileData> Writer,
        OrderingWindow OrderingWindow,
        FileGenerationRequest Request,
        IReadOnlyDictionary<string, IFileGenerator> Generators,
        CancellationTokenSource PipelineCts,
        PipelineFaultTracker FaultTracker,
        ChaosEngine? EmailChaosEngine = null,
        ChaosEngine? TiffChaosEngine = null,
        ZipEntryCompression? PrecompressLevel = null,
        IReadOnlyDictionary<string, CachedStaticPayload>? StaticPayloads = null,
        SyntheticWorkCursor? SyntheticCursor = null);

    internal FileData GenerateFileData(
        FileWorkItem workItem,
        long paddingPerFile,
        FileGenerationRequest request,
        IFileGenerator fileGenerator,
        ChaosEngine? emailChaosEngine = null,
        ChaosEngine? tiffChaosEngine = null,
        ZipEntryCompression? precompressLevel = null,
        CachedStaticPayload? cachedStaticPayload = null)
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

        // Keep the entry below the runtime byte array limit even for very large size requests.
        int padding = (int)Math.Min(paddingPerFile, 2147483591 - fileContent.Length);
        int totalSize = fileContent.Length + padding;
        var memoryOwner = padding > 0 && totalSize <= PerformanceConstants.MaxPoolSize
            ? MemoryPool<byte>.Shared.Rent(totalSize)
            : null;

        try
        {
            // Unpadded entries can reuse the generator's array, including cached placeholders.
            Memory<byte> data = fileContent;
            if (padding > 0)
            {
                data = memoryOwner is null ? new byte[totalSize] : memoryOwner.Memory[..totalSize];
                fileContent.CopyTo(data.Span);
                FillPadding(data.Span[fileContent.Length..], request.Metadata.Seed, workItem.Index, memoryOwner is null);
            }

            var isStaticPayload = fileGenerator.UsesStaticPayload(request) && emailChaosEngine is null && tiffChaosEngine is null;
            IReadOnlyDictionary<Config.HashAlgorithm, string>? hashes;
            if (isStaticPayload && padding == 0 && CanCacheStaticActualHashes(request.Hash))
            {
                hashes = cachedStaticPayload is { ActualHashes: { } cachedHashes } && ReferenceEquals(fileContent, cachedStaticPayload.Value.SourceContent)
                    ? cachedHashes
                    : HashComputer.GetOrComputeStaticActualHashes(fileContent, request.Hash);
            }
            else
            {
                hashes = HashComputer.ComputeHashes(data.Span, request.Hash, workItem, request);
            }

            var precompressed = precompressLevel.HasValue
                ? Precompress(data.Span, fileContent, precompressLevel.Value, isStaticPayload, cachedStaticPayload)
                : (PrecompressedZipPayload?)null;

            return new FileData
            {
                WorkItem = workItem,
                Data = data,
                DataLength = totalSize,
                MemoryOwner = memoryOwner,
                PrecompressedEntry = precompressed,
                Attachment = attachment,
                AttachmentPayloads = attachmentPayloads,
                AttachmentMetadata = attachmentMetadata,
                PageCount = pageCount,
                Email = email,
                ExtractedText = generated.ExtractedText,
                AttachmentExtractedTexts = generated.AttachmentExtractedTexts,
                Hash = hashes is not null && hashes.TryGetValue(Config.HashAlgorithm.MD5, out var md5Hash)
                    ? md5Hash
                    : string.Empty,
                Hashes = hashes,
            };
        }
        catch
        {
            memoryOwner?.Dispose();
            throw;
        }
    }

    private static void FillPadding(Span<byte> padding, int? seed, long index, bool unpooled)
    {
        if (seed.HasValue)
        {
            var rng = new DeterministicPaddingRng(unchecked((int)(seed.Value + index)));
            rng.Fill(padding);
            return;
        }

        // Preserve the repeating random block used for oversized unpooled entries.
        var block = unpooled ? padding[..Math.Min(padding.Length, 1024 * 1024)] : padding;
        RandomNumberGenerator.Fill(block);
        padding = padding[block.Length..];
        while (!padding.IsEmpty)
        {
            int length = Math.Min(block.Length, padding.Length);
            block[..length].CopyTo(padding);
            padding = padding[length..];
        }
    }

    private static PrecompressedZipPayload Precompress(
        ReadOnlySpan<byte> data,
        byte[] content,
        ZipEntryCompression level,
        bool isStaticPayload,
        CachedStaticPayload? cachedStaticPayload)
    {
        if (data.Length > content.Length)
        {
            return PrecompressedZipPayload.CompressWithRandomPadding(content, data[content.Length..], level);
        }

        if (!isStaticPayload)
        {
            return PrecompressedZipPayload.Compress(content, level);
        }

        return cachedStaticPayload is { Precompressed: { } cachedPayload } && ReferenceEquals(content, cachedStaticPayload.Value.SourceContent)
            ? cachedPayload
            : PrecompressedZipPayload.GetOrCompressStatic(content, level);
    }

    internal static bool CanCacheStaticActualHashes(Config.HashConfig hashConfig) =>
        hashConfig.IsEnabled && hashConfig.Mode == Config.HashMode.Actual;

    internal static bool HasLargeNativePayloads(long paddingPerFile, bool hasTiff, bool isRealisticTiff) =>
        paddingPerFile > 0 || (hasTiff && isRealisticTiff);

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
            uint s = this.state;
            int i = 0;
            int limit = buffer.Length - 3;
            for (; i < limit; i += 4)
            {
                s = unchecked((s * 1664525U) + 1013904223U);
                buffer[i] = (byte)(s >> 24);
                s = unchecked((s * 1664525U) + 1013904223U);
                buffer[i + 1] = (byte)(s >> 24);
                s = unchecked((s * 1664525U) + 1013904223U);
                buffer[i + 2] = (byte)(s >> 24);
                s = unchecked((s * 1664525U) + 1013904223U);
                buffer[i + 3] = (byte)(s >> 24);
            }

            for (; i < buffer.Length; i++)
            {
                s = unchecked((s * 1664525U) + 1013904223U);
                buffer[i] = (byte)(s >> 24);
            }

            this.state = s;
        }
    }
}

internal record FileWorkItem
{
    private string folderName = string.Empty;
    private string? folderPrefix;

    public long Index { get; set; }

    /// <summary>1-based position in the emit sequence. Used by the in-flight window; <see cref="Index"/> stays the original record identity.</summary>
    public long OrderIndex { get; set; }

    public long PipelineOrder => this.OrderIndex > 0 ? this.OrderIndex : this.Index;

    public int FolderNumber { get; set; }

    public string FolderName
    {
        get => this.folderName;
        set
        {
            this.folderName = value;
            this.folderPrefix = null;
        }
    }

    public string FileName { get; set; } = string.Empty;

    public string FilePathInZip { get; set; } = string.Empty;

    /// <summary>
    /// Per-record File Type (lowercased) for mixed-type runs. Empty means the
    /// request-level File Type applies (single-type runs and legacy constructions).
    /// </summary>
    public string FileType { get; set; } = string.Empty;

    /// <summary>Control Number override from a Source Record, or null for the default DOC{index} identity.</summary>
    public string? ControlNumberOverride { get; init; }

    /// <summary>Bates Number override from a Source Record, or null for the configured Bates sequence value.</summary>
    public string? BatesNumberOverride { get; init; }

    /// <summary>Extra source columns from a Source Record, mapped into Load File Metadata through a Column Profile.</summary>
    public IReadOnlyDictionary<string, string>? SourceMetadata { get; init; }

    /// <summary>Folder portion of the in-archive path with a trailing separator, or empty for root-level entries.</summary>
    public string FolderPrefix => this.folderPrefix ??= this.folderName.Length > 0 ? this.folderName + "/" : string.Empty;

    /// <summary>Returns the per-record File Type, falling back to the request-level type.</summary>
    public string EffectiveFileType(FileGenerationRequest request)
        => string.IsNullOrEmpty(this.FileType) ? request.Output.FileTypeLower : this.FileType;
}

internal record FileData
{
    public FileWorkItem WorkItem { get; set; } = new FileWorkItem();

    public ReadOnlyMemory<byte> Data { get; init; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Length of Data, stored explicitly because MemoryOwner is disposed
    /// before load file generation. Access DataLength, not Data.Length,
    /// after MemoryOwner.Dispose().
    /// </summary>
    public int DataLength { get; set; }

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

    public PrecompressedZipPayload? PrecompressedEntry { get; init; }

    public int PageCount { get; set; } = 1;

    public Email? Email { get; init; }

    /// <summary>Per-record Extracted Text used by Answer Key mode; null keeps the static placeholder path.</summary>
    public string? ExtractedText { get; init; }

    /// <summary>Per-attachment Extracted Text aligned with <see cref="GetAttachmentPayloads"/> in Answer Key mode.</summary>
    public IReadOnlyList<string> AttachmentExtractedTexts { get; init; } = Array.Empty<string>();

    public string Hash { get; init; } = string.Empty;

    public IReadOnlyDictionary<Config.HashAlgorithm, string>? Hashes { get; set; }

    public string? NativeSha256 { get; init; }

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
    IReadOnlyDictionary<Config.HashAlgorithm, string>? Hashes = null,
    string? VolumeName = null,
    string? NativeSha256 = null)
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
        bool requireNativeSha256 = request.Production.EsiProtocolProfile?.FieldContract is not null;
        var metadata = new FileAttachmentMetadata[attachmentPayloads.Count];
        for (int attachmentIndex = 0; attachmentIndex < attachmentPayloads.Count; attachmentIndex++)
        {
            var payload = attachmentPayloads[attachmentIndex];
            IReadOnlyDictionary<Config.HashAlgorithm, string>? hashes = calculateHashes
                ? CreateHashes(payload.content, request, workItem, attachmentIndex)
                : null;
            string? nativeSha256 = requireNativeSha256
                ? Config.HashUtility.ComputeHashHex(payload.content, Config.HashAlgorithm.SHA256)
                : null;
            metadata[attachmentIndex] = new FileAttachmentMetadata(
                payload.filename, payload.content.Length, hashes, NativeSha256: nativeSha256);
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

        if (itemIndex <= Volatile.Read(ref this.committedIndex) + this.windowSize)
        {
            return Task.CompletedTask;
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
                Volatile.Write(ref this.committedIndex, index);
            }

            if (this.waiters.Count > 0)
            {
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
