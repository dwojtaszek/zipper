using System.IO.Compression;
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

    internal IReadOnlyList<string>? LastArchiveEntryPaths { get; private set; }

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
            await using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                using var processedFiles = new DiskBackedFileDataList();
                var usedEntryPaths = new HashSet<string>(
                    (int)Math.Min(Math.Max(request.Output.FileCount, 16), 200_000),
                    StringComparer.OrdinalIgnoreCase);

                // Cached per-type text payloads; the per-record File Type selects which one is written.
                var standardTextContent = request.Output.WithText ? PlaceholderFiles.ExtractedText : Array.Empty<byte>();
                var emlTextContent = request.Output.WithText ? PlaceholderFiles.EmlExtractedText : Array.Empty<byte>();

                var outOfOrderBuffer = new Dictionary<long, FileData>();
                var resolvedLevel = ResolveCompressionLevel(request.Output.CompressionMethod);
                var compressionLevel = resolvedLevel == CompressionLevel.Optimal && !request.Output.TargetZipSize.HasValue
                    ? CompressionLevel.Fastest
                    : resolvedLevel;
                var processingContext = new ZipProcessingContext(
                    archive,
                    request,
                    standardTextContent,
                    emlTextContent,
                    usedEntryPaths,
                    processedFiles,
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

                var formatsToGenerate = (request.LoadFile.Formats is not null && request.LoadFile.Formats.Count > 0)
                    ? request.LoadFile.Formats
                    : new List<LoadFileFormat> { LoadFileFormat.Dat };

                var baseFileName = Path.GetFileNameWithoutExtension(loadFileName);
                var baseFilePath = Path.GetDirectoryName(loadFilePath) ?? string.Empty;

                // Load Files land inside the ZIP (IncludeLoadFile) or next to it on disk; the
                // orchestrator owns the per-format write + audit loop in either case.
                // CancellationToken.None: prior behavior, this phase was non-cancellable, so a
                // cancellation cannot leave partial DAT/OPT sidecars behind in the output dir.
                Func<string, Stream> openTarget = request.Output.IncludeLoadFile
                    ? target => CreateTrackedEntry(archive, target, usedEntryPaths, compressionLevel).Open()
                    : target =>
                    {
                        var fullPath = Path.Combine(baseFilePath, target);
                        var stream = new FileStream(fullPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: true);
                        createdSidecars.Add(fullPath);
                        return stream;
                    };

                bool disambiguateConcordance = formatsToGenerate.Contains(LoadFileFormat.Dat)
                    && formatsToGenerate.Contains(LoadFileFormat.Concordance);
                var actualLoadFileTarget = await LoadFileOrchestrator.EmitAllAsync(
                    request,
                    processedFiles,
                    formatsToGenerate,
                    WriterMode.Standard,
                    (format, writer) =>
                    {
                        var extension = disambiguateConcordance && format == LoadFileFormat.Concordance
                            ? ".concordance.dat"
                            : writer.FileExtension;
                        var actualLoadFileName = baseFileName + extension;
                        return (actualLoadFileName, actualLoadFileName + "_properties.json");
                    },
                    openTarget,
                    CancellationToken.None,
                    anomalies: anomalyProvider?.Invoke()).ConfigureAwait(false);

                this.LastArchiveEntryPaths = usedEntryPaths.ToArray();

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
#pragma warning disable CA1031
#pragma warning disable RCS1075
                catch (Exception)
                {
                    // Suppress cleanup exceptions to preserve original error
                }
#pragma warning restore RCS1075
#pragma warning restore CA1031
            }
        }
    }

    private static async Task DrainReaderAndOrderFilesAsync(
        ZipProcessingContext context,
        ChannelReader<FileData> fileDataReader,
        Dictionary<long, FileData> outOfOrderBuffer,
        CancellationToken cancellationToken)
    {
        long nextExpectedIndex = 1;

        await foreach (var incomingFileData in fileDataReader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (incomingFileData.WorkItem.Index == nextExpectedIndex)
            {
                ProcessFileData(context, incomingFileData);
                nextExpectedIndex++;

                while (outOfOrderBuffer.Remove(nextExpectedIndex, out var buffered))
                {
                    ProcessFileData(context, buffered);
                    nextExpectedIndex++;
                }
            }
            else
            {
                outOfOrderBuffer[incomingFileData.WorkItem.Index] = incomingFileData;
            }
        }

        if (outOfOrderBuffer.Count > 0)
        {
            throw new InvalidOperationException(
                $"Archive stream ended with {outOfOrderBuffer.Count} out-of-order item(s) waiting for index {nextExpectedIndex}.");
        }
    }

    private static void CleanupOperations(Dictionary<long, FileData> outOfOrderBuffer, ChannelReader<FileData> fileDataReader)
    {
        foreach (var buffered in outOfOrderBuffer.Values)
        {
            buffered.MemoryOwner?.Dispose();
        }
        outOfOrderBuffer.Clear();

        while (fileDataReader.TryRead(out var leftover))
        {
            leftover.MemoryOwner?.Dispose();
        }
    }

    private static void ProcessFileData(ZipProcessingContext context, FileData fileData)
    {
        try
        {
            WriteFileToArchive(context.Archive, fileData, context.UsedEntryPaths, context.CompressionLevel);

            if (context.Request.Output.WithText)
            {
                var textContent = string.Equals(fileData.WorkItem.EffectiveFileType(context.Request), "eml", StringComparison.Ordinal)
                    ? context.EmlTextContent
                    : context.StandardTextContent;
                WriteExtractedTextToArchive(context.Archive, fileData, context.Request, textContent, context.UsedEntryPaths, context.CompressionLevel);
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
                            context.CompressionLevel);
                    }
                }
            }

            context.ProcessedFiles.Add(fileData);
            context.OnItemCommitted?.Invoke(fileData);
        }
        finally
        {
            fileData.MemoryOwner?.Dispose();
        }
    }

    internal static CompressionLevel ResolveCompressionLevel(Config.ZipCompressionMethod method) => method switch
    {
        Config.ZipCompressionMethod.Store => CompressionLevel.NoCompression,
        Config.ZipCompressionMethod.Deflate => CompressionLevel.Optimal,
        // No wildcard fallback: an unsupported method is a programming error (a new codec or a
        // value the CLI failed to reject), not a silent downgrade to the wrong compression.
        // REQ-223: fail loudly with the supported values instead of silently writing Optimal.
        _ => throw new ArgumentOutOfRangeException(
            nameof(method),
            method,
            $"Unsupported compression method '{method}'. Supported values: store, deflate."),
    };

    private sealed record ZipProcessingContext(
        ZipArchive Archive,
        FileGenerationRequest Request,
        byte[] StandardTextContent,
        byte[] EmlTextContent,
        HashSet<string> UsedEntryPaths,
        DiskBackedFileDataList ProcessedFiles,
        Action<FileData>? OnItemCommitted,
        CompressionLevel CompressionLevel);

    private static void WriteFileToArchive(ZipArchive archive, FileData fileData, HashSet<string> usedEntryPaths, CompressionLevel compressionLevel)
    {
        var entry = CreateTrackedEntry(archive, fileData.WorkItem.FilePathInZip, usedEntryPaths, compressionLevel);
        using var entryStream = entry.Open();
        entryStream.Write(fileData.Data.Span);
    }

    /// <summary>
    /// Writes an Attachment to the Archive. Fails if the entry path already exists.
    /// </summary>
    private static void WriteAttachmentToArchive(
        ZipArchive archive,
        FileData fileData,
        (string filename, byte[] content) attachment,
        int attachmentNumber,
        bool isDuplicate,
        HashSet<string> usedEntryPaths,
        CompressionLevel compressionLevel)
    {
        var rawEntryPath = FamilyPlan.GetAttachmentPath(fileData.WorkItem, attachment.filename, attachmentNumber, isDuplicate);
        var attachmentEntry = CreateTrackedEntry(archive, rawEntryPath, usedEntryPaths, compressionLevel);
        using var attachmentStream = attachmentEntry.Open();
        attachmentStream.Write(attachment.content);
    }

    /// <summary>
    /// Writes the extracted text for an Attachment to the Archive. Fails if the entry path already exists.
    /// </summary>
    private static void WriteAttachmentTextToArchive(
        ZipArchive archive,
        FileData fileData,
        (string filename, byte[] content) attachment,
        int attachmentNumber,
        HashSet<string> usedEntryPaths,
        CompressionLevel compressionLevel)
    {
        var rawEntryPath = FamilyPlan.GetAttachmentTextPath(fileData.WorkItem, attachment.filename, attachmentNumber);
        var attachmentTextEntry = CreateTrackedEntry(archive, rawEntryPath, usedEntryPaths, compressionLevel);
        using var attachmentTextStream = attachmentTextEntry.Open();
        attachmentTextStream.Write(PlaceholderFiles.ExtractedText);
    }

    /// <summary>
    /// Writes an extracted text version of a Native File to the Archive. Fails if the entry path already exists.
    /// </summary>
    private static void WriteExtractedTextToArchive(ZipArchive archive, FileData fileData, FileGenerationRequest request, byte[] textContent, HashSet<string> usedEntryPaths, CompressionLevel compressionLevel)
    {
        System.Diagnostics.Debug.Assert(request.Output.WithText, "Should only be called when WithText is true");

        var textFileName = LoadFiles.TextPathHelper.GetTextPath(fileData.WorkItem.FileName);
        var rawEntryPath = $"{fileData.WorkItem.FolderPrefix}{textFileName}";
        var textEntry = CreateTrackedEntry(archive, rawEntryPath, usedEntryPaths, compressionLevel);
        using var textEntryStream = textEntry.Open();

        // O(1): write pre-computed byte[] directly, no string round-trip
        textEntryStream.Write(textContent);
    }

    private static ZipArchiveEntry CreateTrackedEntry(ZipArchive archive, string rawPath, HashSet<string> usedEntryPaths, CompressionLevel compressionLevel)
    {
        var entryPath = rawPath.Contains('\\', StringComparison.Ordinal) ? rawPath.Replace('\\', '/') : rawPath;
        if (!usedEntryPaths.Add(entryPath))
        {
            throw new InvalidOperationException($"Archive entry path collision: '{entryPath}' conflicts with an existing entry.");
        }

        return archive.CreateEntry(entryPath, compressionLevel);
    }
}
