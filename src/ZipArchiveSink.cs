using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Threading.Channels;
using Zipper.LoadFiles;

namespace Zipper;

/// <summary>
/// Handles Archive creation and Native File writing operations
/// Extracted from ParallelFileGenerator to follow single responsibility principle.
/// </summary>
internal class ZipArchiveSink : IArchiveSink
{
    /// <summary>
    /// Gets or sets an existing archive stream to use, if provided.
    /// </summary>
    public Stream? ArchiveStream { get; set; }

    internal IReadOnlyCollection<string>? LastArchiveEntryPaths { get; private set; }

    /// <summary>
    /// Creates an Archive containing the generated Native Files and optionally a Load File.
    /// </summary>
    /// <param name="zipFilePath">Path where the Archive should be created.</param>
    /// <param name="loadFileName">Name of the Load File (if included).</param>
    /// <param name="loadFilePath">Path where Load File should be saved separately (if not included in Archive).</param>
    /// <param name="request">File generation request parameters.</param>
    /// <param name="fileDataReader">Channel reader for receiving generated file data.</param>
    /// <param name="onItemCommitted">Callback invoked when an item is committed and disposed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The actual Load File path that was created (or original if included in Archive).</returns>
    public Task<string> CreateArchiveAsync(
        string zipFilePath,
        string loadFileName,
        string loadFilePath,
        FileGenerationRequest request,
        ChannelReader<FileData> fileDataReader,
        Action<FileData>? onItemCommitted = null,
        CancellationToken cancellationToken = default)
        => CreateArchiveAsync(zipFilePath, loadFileName, loadFilePath, request, fileDataReader, onItemCommitted, cancellationToken, anomalyProvider: null);

    /// <summary>
    /// Creates a ZIP archive and streams files into it concurrently, auditing the anomalies returned by
    /// <paramref name="anomalyProvider"/> once every item has been drained.
    /// </summary>
    public async Task<string> CreateArchiveAsync(
        string zipFilePath,
        string loadFileName,
        string loadFilePath,
        FileGenerationRequest request,
        ChannelReader<FileData> fileDataReader,
        Action<FileData>? onItemCommitted,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<ChaosAnomaly>>? anomalyProvider)
    {
        var archiveStream = this.ArchiveStream;
        this.ArchiveStream = null;
        if (archiveStream is null)
        {
            archiveStream = new FileStream(zipFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: false);
        }

        var createdSidecars = new List<string>();

        try
        {
            await using (archiveStream.ConfigureAwait(false))
            await using (var archive = new FastZipWriter(archiveStream, leaveOpen: false))
            {
                var formatsToGenerate = (request.LoadFile.Formats is not null && request.LoadFile.Formats.Count > 0)
                    ? request.LoadFile.Formats
                    : new List<LoadFileFormat> { LoadFileFormat.Dat };

                var baseFileName = Path.GetFileNameWithoutExtension(loadFileName);
                var baseFilePath = Path.GetDirectoryName(loadFilePath) ?? string.Empty;

                var usedEntryPaths = new HashSet<string>(
                    (int)Math.Min(Math.Max(request.Output.FileCount, 16), 1_000_000),
                    StringComparer.OrdinalIgnoreCase);

                var outOfOrderBuffer = new Dictionary<long, FileData>();
                var compressionLevel = ResolveEffectiveCompressionLevel(request);

                // Pre-compressed per-type text payloads; computed once per run.
                var standardTextPayload = request.Output.WithText
                    ? PrecompressedZipPayload.GetOrCompressStatic(PlaceholderFiles.ExtractedText, compressionLevel)
                    : default;
                var emlTextPayload = request.Output.WithText
                    ? PrecompressedZipPayload.GetOrCompressStatic(PlaceholderFiles.EmlExtractedText, compressionLevel)
                    : default;

                // Load Files land inside the ZIP (IncludeLoadFile) or next to it on disk; the
                // orchestrator owns the per-format write + audit loop in either case.
                // CancellationToken.None: prior behavior, this phase was non-cancellable, so a
                // cancellation cannot leave partial DAT/OPT sidecars behind in the output dir.
                Func<string, Stream> openTarget = request.Output.IncludeLoadFile
                    ? target => OpenTrackedEntryStream(archive, target, usedEntryPaths, compressionLevel)
                    : target =>
                    {
                        var fullPath = Path.Combine(baseFilePath, target);
                        var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: false);
                        lock (createdSidecars)
                        {
                            createdSidecars.Add(fullPath);
                        }

                        return stream;
                    };

                bool disambiguateConcordance = formatsToGenerate.Contains(LoadFileFormat.Dat)
                    && formatsToGenerate.Contains(LoadFileFormat.Concordance);

                (string LoadFileTarget, string AuditTarget) ResolveTargets(LoadFileFormat format, ILoadFileWriter writer)
                {
                    var extension = disambiguateConcordance && format == LoadFileFormat.Concordance
                        ? ".concordance.dat"
                        : writer.FileExtension;
                    var actualLoadFileName = baseFileName + extension;
                    return (actualLoadFileName, actualLoadFileName + "_properties.json");
                }

                // Stream committed FileData directly into LoadFileOrchestrator on a background task when
                // emitting a single non-embedded, non-chaos Load File whose audit does not re-enumerate
                // records (OPT and WithFamilies re-enumerate for page/attachment counts).
                bool canStreamLoadFile = !request.Output.IncludeLoadFile
                    && anomalyProvider is null
                    && !request.Metadata.WithFamilies
                    && formatsToGenerate.Count == 1
                    && formatsToGenerate[0] is LoadFileFormat.Dat or LoadFileFormat.Csv or LoadFileFormat.Concordance;

                string actualLoadFileTarget;
                if (canStreamLoadFile)
                {
                    using var loadFileQueue = new BlockingCollection<FileData>(boundedCapacity: 1024);
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var streamingFiles = new StreamingFileDataList(loadFileQueue);
                    Exception? writerError = null;
                    var loadFileTask = Task.Run(async () =>
                    {
                        try
                        {
                            return await LoadFileOrchestrator.EmitAllAsync(
                                request,
                                streamingFiles,
                                formatsToGenerate,
                                WriterMode.Standard,
                                ResolveTargets,
                                openTarget,
                                CancellationToken.None,
                                anomalies: null).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Volatile.Write(ref writerError, ex);
                            await drainCts.CancelAsync().ConfigureAwait(false);
                            throw;
                        }
                    }, CancellationToken.None);

                    var processingContext = new ZipProcessingContext(
                        archive,
                        request,
                        standardTextPayload,
                        emlTextPayload,
                        usedEntryPaths,
                        processedFiles: null,
                        loadFileQueue: loadFileQueue,
                        onItemCommitted,
                        compressionLevel);

                    Exception? drainError = null;
                    try
                    {
                        await DrainReaderAndOrderFilesAsync(processingContext, fileDataReader, outOfOrderBuffer, drainCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (Volatile.Read(ref writerError) is not null && !cancellationToken.IsCancellationRequested)
                    {
                        // Unblocked because the sidecar writer faulted; propagate the writer's exception below.
                    }
                    catch (Exception ex)
                    {
                        drainError = ex;
                        throw;
                    }
                    finally
                    {
                        loadFileQueue.CompleteAdding();
                        CleanupOperations(outOfOrderBuffer, fileDataReader);
                        if (drainError is not null)
                        {
                            try
                            {
                                await loadFileTask.ConfigureAwait(false);
                            }
#pragma warning disable CA1031
#pragma warning disable RCS1075
                            catch (Exception)
                            {
                                // Preserve the primary drain error while ensuring the background file stream closes.
                            }
#pragma warning restore RCS1075
#pragma warning restore CA1031
                        }
                    }

                    actualLoadFileTarget = await loadFileTask.ConfigureAwait(false);
                }
                else
                {
                    using var processedFiles = new DiskBackedFileDataList();
                    var processingContext = new ZipProcessingContext(
                        archive,
                        request,
                        standardTextPayload,
                        emlTextPayload,
                        usedEntryPaths,
                        processedFiles,
                        loadFileQueue: null,
                        onItemCommitted,
                        compressionLevel);

                    try
                    {
                        await DrainReaderAndOrderFilesAsync(processingContext, fileDataReader, outOfOrderBuffer, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        CleanupOperations(outOfOrderBuffer, fileDataReader);
                    }

                    actualLoadFileTarget = await LoadFileOrchestrator.EmitAllAsync(
                        request,
                        processedFiles,
                        formatsToGenerate,
                        WriterMode.Standard,
                        ResolveTargets,
                        openTarget,
                        CancellationToken.None,
                        anomalies: anomalyProvider?.Invoke()).ConfigureAwait(false);
                }

                this.LastArchiveEntryPaths = usedEntryPaths;

                return request.Output.IncludeLoadFile
                    ? actualLoadFileTarget
                    : Path.Combine(baseFilePath, actualLoadFileTarget);
            }
        }
        catch
        {
            DeleteCreatedSidecars(createdSidecars);
            throw;
        }
    }

    private static void DeleteCreatedSidecars(List<string> createdSidecars)
    {
        foreach (var sidecar in createdSidecars)
        {
            if (File.Exists(sidecar))
            {
                try
                {
                    File.Delete(sidecar);
                }
                catch (IOException ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Best-effort sidecar cleanup failed for {sidecar}: {ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Best-effort sidecar cleanup failed for {sidecar}: {ex.Message}");
                }
            }
        }
    }

    private static async Task DrainReaderAndOrderFilesAsync(
        ZipProcessingContext context,
        ChannelReader<FileData> fileDataReader,
        Dictionary<long, FileData> outOfOrderBuffer,
        CancellationToken cancellationToken)
    {
        var expected = new ExpectedIndexWalker(context.Request.Output.RecordIndexes);
        while (await fileDataReader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (fileDataReader.TryRead(out var incomingFileData))
            {
                if (incomingFileData.WorkItem.Index == expected.Next)
                {
                    await ProcessFileDataAsync(context, incomingFileData, cancellationToken).ConfigureAwait(false);
                    expected.Advance();

                    while (outOfOrderBuffer.Remove(expected.Next, out var buffered))
                    {
                        await ProcessFileDataAsync(context, buffered, cancellationToken).ConfigureAwait(false);
                        expected.Advance();
                    }
                }
                else
                {
                    outOfOrderBuffer[incomingFileData.WorkItem.Index] = incomingFileData;
                }
            }
        }

        if (outOfOrderBuffer.Count > 0)
        {
            throw new InvalidOperationException(
                $"Archive stream ended with {outOfOrderBuffer.Count} out-of-order item(s) waiting for index {expected.Next}.");
        }
    }

    private sealed class ExpectedIndexWalker
    {
        private readonly IReadOnlyList<long>? _selected;
        private int _selectedPos;

        public ExpectedIndexWalker(IReadOnlyList<long>? recordIndexes)
        {
            _selected = recordIndexes is { Count: > 0 } ? recordIndexes : null;
            _selectedPos = 0;
            this.Next = _selected is null ? 1 : _selected[0];
        }

        public long Next { get; private set; }

        public void Advance()
        {
            if (_selected is null)
            {
                this.Next++;
                return;
            }

            _selectedPos++;
            this.Next = _selectedPos < _selected.Count ? _selected[_selectedPos] : long.MaxValue;
        }
    }

    private static void CleanupOperations(Dictionary<long, FileData> outOfOrderBuffer, ChannelReader<FileData> fileDataReader)
    {
        foreach (var buffered in outOfOrderBuffer.Values)
        {
            buffered.MemoryOwner?.Dispose();
            buffered.PrecompressedEntry?.Owner?.Dispose();
        }
        outOfOrderBuffer.Clear();

        while (fileDataReader.TryRead(out var leftover))
        {
            leftover.MemoryOwner?.Dispose();
            leftover.PrecompressedEntry?.Owner?.Dispose();
        }
    }

    private static ValueTask ProcessFileDataAsync(ZipProcessingContext context, FileData fileData, CancellationToken cancellationToken)
    {
        try
        {
            WriteFileToArchive(context.Archive, fileData, context.UsedEntryPaths, context.CompressionLevel);

            if (context.Request.Output.WithText)
            {
                var textPayload = string.Equals(fileData.WorkItem.EffectiveFileType(context.Request), "eml", StringComparison.Ordinal)
                    ? context.EmlTextPayload
                    : context.StandardTextPayload;
                WriteExtractedTextToArchive(
                    context.Archive, fileData, context.Request, in textPayload, context.UsedEntryPaths, context.CompressionLevel);
            }

            var attachments = fileData.GetAttachmentPayloads();
            if (attachments.Count > 0)
            {
                List<string>? attachmentNames = attachments.Count > 1
                    ? attachments.Select(a => a.filename).ToList()
                    : null;
                for (int attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
                {
                    var attachment = attachments[attachmentIndex];
                    int attachmentNumber = attachmentIndex + 1;
                    bool isDuplicate = attachmentNames is not null && FamilyPlan.IsDuplicateAttachmentName(attachmentNames, attachmentIndex);
                    WriteAttachmentToArchive(
                        context.Archive, fileData, attachment, attachmentNumber, isDuplicate, context.UsedEntryPaths, context.CompressionLevel);
                }

                if (context.Request.Output.WithText)
                {
                    for (int attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
                    {
                        WriteAttachmentTextToArchive(
                            context.Archive,
                            fileData,
                            attachments[attachmentIndex],
                            attachmentIndex + 1,
                            context.UsedEntryPaths,
                            in context.StandardTextPayload,
                            context.CompressionLevel);
                    }
                }
            }

            context.OnItemCommitted?.Invoke(fileData);
        }
        finally
        {
            fileData.MemoryOwner?.Dispose();
            fileData.PrecompressedEntry?.Owner?.Dispose();
        }

        if (context.LoadFileQueue is not null)
        {
            // Enqueue a metadata-only projection so the queue never retains unpooled native/attachment byte arrays.
            var metadataOnly = fileData with
            {
                Data = default,
                MemoryOwner = null,
                PrecompressedEntry = null,
                Attachment = fileData.Attachment is { } att ? (att.filename, Array.Empty<byte>()) : null,
                AttachmentPayloads = Array.Empty<(string filename, byte[] content)>(),
                Email = fileData.Email is null
                    ? null
                    : fileData.Email with { Body = string.Empty, HtmlBody = null },
            };
            context.LoadFileQueue.Add(metadataOnly, cancellationToken);
            return ValueTask.CompletedTask;
        }

        context.ProcessedFiles!.Add(fileData);
        return ValueTask.CompletedTask;
    }

    internal static ZipEntryCompression ResolveEffectiveCompressionLevel(FileGenerationRequest request)
    {
        var resolvedLevel = ResolveCompressionLevel(request.Output.CompressionMethod);
        return resolvedLevel.Method == Config.ZipCompressionMethod.Deflate && !request.Output.TargetZipSize.HasValue
            ? CompressionLevel.Fastest
            : resolvedLevel;
    }

    internal static ZipEntryCompression ResolveCompressionLevel(Config.ZipCompressionMethod method) => method switch
    {
        Config.ZipCompressionMethod.Store => CompressionLevel.NoCompression,
        Config.ZipCompressionMethod.Deflate => CompressionLevel.Optimal,
        Config.ZipCompressionMethod.BZip2 => new ZipEntryCompression(method),
        // No wildcard fallback: an unsupported method is a programming error (a new codec or a
        // value the CLI failed to reject), not a silent downgrade to the wrong compression.
        // REQ-223: fail loudly with the supported values instead of silently writing Optimal.
        _ => throw new ArgumentOutOfRangeException(
            nameof(method),
            method,
            $"Unsupported compression method '{method}'. Supported values: store, deflate, bzip2."),
    };

    private sealed class ZipProcessingContext(
        FastZipWriter archive,
        FileGenerationRequest request,
        PrecompressedZipPayload standardTextPayload,
        PrecompressedZipPayload emlTextPayload,
        HashSet<string> usedEntryPaths,
        DiskBackedFileDataList? processedFiles,
        BlockingCollection<FileData>? loadFileQueue,
        Action<FileData>? onItemCommitted,
        ZipEntryCompression compressionLevel)
    {
        public FastZipWriter Archive { get; } = archive;
        public FileGenerationRequest Request { get; } = request;
        public PrecompressedZipPayload StandardTextPayload = standardTextPayload;
        public PrecompressedZipPayload EmlTextPayload = emlTextPayload;
        public HashSet<string> UsedEntryPaths { get; } = usedEntryPaths;
        public DiskBackedFileDataList? ProcessedFiles { get; } = processedFiles;
        public BlockingCollection<FileData>? LoadFileQueue { get; } = loadFileQueue;
        public Action<FileData>? OnItemCommitted { get; } = onItemCommitted;
        public ZipEntryCompression CompressionLevel { get; } = compressionLevel;
    }

    private sealed class StreamingFileDataList(BlockingCollection<FileData> queue) : IReadOnlyList<FileData>
    {
        private int count;

        public int Count => Volatile.Read(ref this.count);

        public FileData this[int index] => throw new NotSupportedException("StreamingFileDataList only supports sequential enumeration.");

        public IEnumerator<FileData> GetEnumerator()
        {
            foreach (var item in queue.GetConsumingEnumerable())
            {
                this.count++;
                yield return item;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private static void WriteFileToArchive(FastZipWriter archive, FileData fileData, HashSet<string> usedEntryPaths, ZipEntryCompression compressionLevel)
    {
        var entryPath = TrackEntryPath(fileData.WorkItem.FilePathInZip, usedEntryPaths);
        if (fileData.PrecompressedEntry.HasValue)
        {
            var precompressed = fileData.PrecompressedEntry.Value;
            archive.WritePrecompressedEntry(entryPath, in precompressed);
            return;
        }

        archive.WriteRawEntry(entryPath, fileData.Data.Span, compressionLevel);
    }

    /// <summary>
    /// Writes an Attachment to the Archive. Fails if the entry path already exists.
    /// </summary>
    private static void WriteAttachmentToArchive(
        FastZipWriter archive,
        FileData fileData,
        (string filename, byte[] content) attachment,
        int attachmentNumber,
        bool isDuplicate,
        HashSet<string> usedEntryPaths,
        ZipEntryCompression compressionLevel)
    {
        var rawEntryPath = FamilyPlan.GetAttachmentPath(fileData.WorkItem, attachment.filename, attachmentNumber, isDuplicate);
        var entryPath = TrackEntryPath(rawEntryPath, usedEntryPaths);
        var payload = PrecompressedZipPayload.GetOrCompressStatic(attachment.content, compressionLevel);
        try
        {
            archive.WritePrecompressedEntry(entryPath, in payload);
        }
        finally
        {
            payload.Owner?.Dispose();
        }
    }

    /// <summary>
    /// Writes the extracted text for an Attachment to the Archive. Fails if the entry path already exists.
    /// </summary>
    private static void WriteAttachmentTextToArchive(
        FastZipWriter archive,
        FileData fileData,
        (string filename, byte[] content) attachment,
        int attachmentNumber,
        HashSet<string> usedEntryPaths,
        in PrecompressedZipPayload textPayload,
        ZipEntryCompression compressionLevel)
    {
        var rawEntryPath = FamilyPlan.GetAttachmentTextPath(fileData.WorkItem, attachment.filename, attachmentNumber);
        var entryPath = TrackEntryPath(rawEntryPath, usedEntryPaths);
        int textIndex = attachmentNumber - 1;
        if (textIndex >= 0 && textIndex < fileData.AttachmentExtractedTexts.Count)
        {
            archive.WriteRawEntry(entryPath, Encoding.UTF8.GetBytes(fileData.AttachmentExtractedTexts[textIndex]), compressionLevel);
            return;
        }

        archive.WritePrecompressedEntry(entryPath, in textPayload);
    }

    /// <summary>
    /// Writes an extracted text version of a Native File to the Archive. Fails if the entry path already exists.
    /// </summary>
    private static void WriteExtractedTextToArchive(
        FastZipWriter archive,
        FileData fileData,
        FileGenerationRequest request,
        in PrecompressedZipPayload textPayload,
        HashSet<string> usedEntryPaths,
        ZipEntryCompression compressionLevel)
    {
        System.Diagnostics.Debug.Assert(request.Output.WithText, "Should only be called when WithText is true");

        var textFileName = LoadFiles.TextPathHelper.GetTextPath(fileData.WorkItem.FileName);
        var rawEntryPath = $"{fileData.WorkItem.FolderPrefix}{textFileName}";
        var entryPath = TrackEntryPath(rawEntryPath, usedEntryPaths);
        if (fileData.ExtractedText is not null)
        {
            archive.WriteRawEntry(entryPath, Encoding.UTF8.GetBytes(fileData.ExtractedText), compressionLevel);
            return;
        }

        archive.WritePrecompressedEntry(entryPath, in textPayload);
    }

    private static Stream OpenTrackedEntryStream(FastZipWriter archive, string rawPath, HashSet<string> usedEntryPaths, ZipEntryCompression compressionLevel)
    {
        var entryPath = TrackEntryPath(rawPath, usedEntryPaths);
        return archive.OpenEntryStream(entryPath, compressionLevel);
    }

    private static string TrackEntryPath(string rawPath, HashSet<string> usedEntryPaths)
    {
        var entryPath = rawPath.Contains('\\', StringComparison.Ordinal) ? rawPath.Replace('\\', '/') : rawPath;
        if (!usedEntryPaths.Add(entryPath))
        {
            throw new InvalidOperationException($"Archive entry path collision: '{entryPath}' conflicts with an existing entry.");
        }

        return entryPath;
    }
}
