using System.Diagnostics;
using Zipper.LoadFiles;

namespace Zipper;

/// <summary>
/// Generates standalone Load Files (DAT or OPT) without creating Native Files or Archives.
/// Used when --loadfile-only flag is specified.
/// </summary>
internal static class LoadFileOnlyGenerator
{
    /// <summary>
    /// Generates a standalone Load File and its companion properties JSON.
    /// </summary>
    /// <param name="request">File generation request with loadfile-only settings.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing generated file paths and performance metrics.</returns>
    public static Task<LoadFileOnlyResult> GenerateAsync(FileGenerationRequest request, CancellationToken cancellationToken = default)
        => GenerateAsync(request, LoadFileWriterFactory.CreateWriter, cancellationToken);

    internal static async Task<LoadFileOnlyResult> GenerateAsync(
        FileGenerationRequest request,
        Func<LoadFileFormat, WriterMode, ILoadFileWriter> createWriter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(createWriter);
        request = request.Clone();

        var stopwatch = Stopwatch.StartNew();

        Directory.CreateDirectory(request.Output.OutputPath);

        var baseTime = DateTime.UtcNow;
        int suffix = 0;
        string baseFileName = string.Empty;
        while (true)
        {
            baseFileName = suffix == 0
                ? $"loadfile_{baseTime:yyyyMMdd_HHmmss}"
                : $"loadfile_{baseTime:yyyyMMdd_HHmmss}_{suffix}";

            if (ParallelFileGenerator.HasExistingRunFiles(request.Output.OutputPath, baseFileName))
            {
                suffix++;
                continue;
            }
            break;
        }

        var createdFiles = new List<string>();

        try
        {
            var (primaryLoadFilePath, primaryPropertiesPath, totalRecords) = await GenerateLoadFilesAsync(
                request, baseFileName, createWriter, createdFiles, cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();

            return new LoadFileOnlyResult
            {
                LoadFilePath = primaryLoadFilePath,
                PropertiesFilePath = primaryPropertiesPath,
                TotalRecords = totalRecords,
                GenerationTime = stopwatch.Elapsed,
            };
        }
        catch
        {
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

    private static async Task<(string LoadFilePath, string PropertiesFilePath, long TotalRecords)> GenerateLoadFilesAsync(
        FileGenerationRequest request,
        string baseFileName,
        Func<LoadFileFormat, WriterMode, ILoadFileWriter> createWriter,
        List<string> createdFiles,
        CancellationToken cancellationToken)
    {
        var formatsToGenerate = (request.LoadFile.Formats is not null && request.LoadFile.Formats.Count > 0)
            ? request.LoadFile.Formats
            : new List<LoadFileFormat> { LoadFileFormat.Dat };

        if (ChaosScenarios.IsCrossFormat(request.Chaos.ChaosScenario))
        {
            var crossFormatResult = await GenerateCrossFormatLoadFilesAsync(request, baseFileName, createdFiles, cancellationToken).ConfigureAwait(false);
            var otherFormats = formatsToGenerate
                .Where(format => format is not LoadFileFormat.Dat and not LoadFileFormat.Opt)
                .ToList();
            foreach (var format in otherFormats)
            {
                var otherFormatRequest = request.Clone();
                otherFormatRequest.LoadFile = otherFormatRequest.LoadFile with { Formats = [format] };
                otherFormatRequest.Chaos = otherFormatRequest.Chaos with
                {
                    ChaosMode = false,
                    ChaosAmount = null,
                    ChaosTypes = null,
                    ChaosScenario = null,
                };
                string formatBaseFileName = $"{baseFileName}_{format.ToString().ToLowerInvariant()}";
                await GenerateLoadFilesAsync(otherFormatRequest, formatBaseFileName, createWriter, createdFiles, cancellationToken).ConfigureAwait(false);
            }

            return crossFormatResult;
        }

        string primaryLoadFilePath = string.Empty;
        string primaryPropertiesPath = string.Empty;
        long totalRecords = 0;

        foreach (var format in formatsToGenerate)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var formatRequest = EnsureStableOptPageCounts(request, format);
            var extension = format switch
            {
                LoadFileFormat.Opt => ".opt",
                LoadFileFormat.Csv => ".csv",
                LoadFileFormat.EdrmXml => ".xml",
                LoadFileFormat.Concordance => ".concordance.dat",
                _ => ".dat",
            };
            var loadFilePath = Path.Combine(request.Output.OutputPath, $"{baseFileName}{extension}");

            // Source-Driven Generation: rows become FileData shells (no Native File bytes)
            // and flow through the Standard composers so every Load File Format reflects
            // source paths, File Types, and record identity.
            var sourceDriven = formatRequest.SourceRecords is not null;
            IReadOnlyList<FileData> records = sourceDriven
                ? BuildSourceShells(formatRequest)
                : format is LoadFileFormat.Csv or LoadFileFormat.Concordance or LoadFileFormat.EdrmXml
                    ? BuildSyntheticShells(formatRequest)
                    : Array.Empty<FileData>();
            var writerMode = sourceDriven ? WriterMode.Standard : WriterMode.LoadfileOnly;

            string propertiesBase = formatsToGenerate.Count == 1 || format is LoadFileFormat.Dat or LoadFileFormat.Concordance
                ? Path.ChangeExtension(loadFilePath, null)
                : loadFilePath;
            string propertiesPath = propertiesBase + "_properties.json";
            await LoadFileOrchestrator.EmitAllAsync(
                formatRequest, records, [format], writerMode,
                (_, _) => (loadFilePath, propertiesPath), OpenTarget, cancellationToken,
                chaosEngineFactory: LoadFileAuditWriter.BuildChaosEngine,
                writerFactory: createWriter).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (format == formatsToGenerate[0] || string.IsNullOrEmpty(primaryLoadFilePath))
            {
                primaryLoadFilePath = loadFilePath;
                primaryPropertiesPath = propertiesPath;
                var (total, _) = LoadFileAuditWriter.ComputeRecordCounts(formatRequest, records, format);
                totalRecords = total;
            }
        }

        return (primaryLoadFilePath, primaryPropertiesPath, totalRecords);

        Stream OpenTarget(string path)
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: false);
            createdFiles.Add(path);
            return stream;
        }
    }

    private static async Task<(string LoadFilePath, string PropertiesFilePath, long TotalRecords)> GenerateCrossFormatLoadFilesAsync(
        FileGenerationRequest request,
        string baseFileName,
        List<string> createdFiles,
        CancellationToken cancellationToken)
    {
#pragma warning disable S2245 // Pseudo-randomness is safe for mock load-file anomaly injection
        var sharedSeed = request.Metadata.Seed ?? Random.Shared.Next();
#pragma warning restore S2245
        var seededRequest = request.Clone();
        seededRequest.Metadata = request.Metadata with { Seed = sharedSeed };
        var datRequest = EnsureStableOptPageCounts(seededRequest, LoadFileFormat.Dat);
        var optRequest = EnsureStableOptPageCounts(seededRequest, LoadFileFormat.Opt);

        var datPath = Path.Combine(request.Output.OutputPath, $"{baseFileName}.dat");
        var optPath = Path.Combine(request.Output.OutputPath, $"{baseFileName}.opt");

        var sourceDriven = datRequest.SourceRecords is not null;
        IReadOnlyList<FileData> records = sourceDriven
            ? BuildSourceShells(datRequest)
            : Array.Empty<FileData>();
        var writerMode = sourceDriven ? WriterMode.Standard : WriterMode.LoadfileOnly;

        string datPropertiesPath = Path.ChangeExtension(datPath, null) + "_properties.json";
        var result = await LoadFileOrchestrator.EmitCrossFormatAsync(
            datRequest, optRequest, records, writerMode,
            datPath, optPath, datPropertiesPath, optPath + "_properties.json",
            OpenTarget, cancellationToken).ConfigureAwait(false);

        Stream OpenTarget(string path)
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: false);
            createdFiles.Add(path);
            return stream;
        }

        return (datPath, datPropertiesPath, result.DatLines.Count - 1L);
    }

    /// <summary>
    /// Builds in-memory <see cref="FileData"/> shells from Source Records for Loadfile-Only
    /// mode: real paths, File Types, and record identity; synthetic sizes, page counts, and
    /// (when enabled) simulated hashes. No Native File bytes are produced.
    /// </summary>
    private static IReadOnlyList<FileData> BuildSourceShells(FileGenerationRequest request)
    {
        var sourceRecords = request.SourceRecords!;
        var random = request.Metadata.Seed.HasValue
#pragma warning disable S2245
            ? new Random(request.Metadata.Seed.Value + 1)
            : new Random();
#pragma warning restore S2245

        var selected = request.Output.RecordIndexes is { Count: > 0 } indexes
            ? indexes.ToHashSet()
            : null;
        var shells = new List<FileData>(selected?.Count ?? sourceRecords.Count);
        long index = 0;
        foreach (var row in sourceRecords)
        {
            index++;
            if (selected is not null && !selected.Contains(index))
            {
                continue;
            }

            var workItem = row.ToWorkItem(index);
            var pageCount = request.Tiff.PageRange.HasValue
                ? TiffMultiPageGenerator.GetPageCount(request.Tiff.PageRange, request.Metadata.Seed, index)
                : random.Next(1, 11);

            shells.Add(new FileData
            {
                WorkItem = workItem,
                DataLength = random.Next(1024, 10_485_760),
                PageCount = pageCount,
                Hashes = HashComputer.ComputeSimulatedHashesIfEnabled(workItem, request),
            });
        }

        return shells;
    }

    /// <summary>
    /// Builds in-memory <see cref="FileData"/> shells for Loadfile-Only mode when the format's
    /// composer needs records (CSV, Concordance, EDRM-XML) but no Source Records were supplied.
    /// Mirrors the Standard work-item naming and folder distribution without generating bytes.
    /// </summary>
    internal static IReadOnlyList<FileData> BuildSyntheticShells(FileGenerationRequest request)
        => new SyntheticShellList(request);

    /// <summary>
    /// Lazy sequential view of synthetic <see cref="FileData"/> shells for Loadfile-Only
    /// CSV/Concordance/EDRM-XML generation, avoiding O(N) heap materialization on large counts.
    /// </summary>
    private sealed class SyntheticShellList(FileGenerationRequest request) : IReadOnlyList<FileData>
    {
#pragma warning disable S2245
        private readonly int effectiveSeed = request.Metadata.Seed.HasValue
            ? unchecked(request.Metadata.Seed.Value + 1)
            : Random.Shared.Next();
#pragma warning restore S2245

        public int Count => request.Output.RecordIndexes is { Count: > 0 } selected
            ? selected.Count
            : (int)Math.Min(request.Output.FileCount, int.MaxValue);

        public FileData this[int index] => throw new NotSupportedException("SyntheticShellList only supports sequential enumeration.");

        public IEnumerator<FileData> GetEnumerator()
        {
            var output = request.Output;
#pragma warning disable S2245
            var random = new Random(this.effectiveSeed);
#pragma warning restore S2245

            string[]? folderCache = output.Folders is > 0 and <= 1024 ? new string[output.Folders + 1] : null;
            if (folderCache is not null)
            {
                for (int f = 1; f <= output.Folders; f++)
                {
                    folderCache[f] = $"folder_{f:D3}";
                }
            }

            bool hasPageRange = request.Tiff.PageRange.HasValue;
            bool hashEnabled = request.Hash.IsEnabled && request.Hash.Mode == Config.HashMode.Simulated;
            foreach (long index in request.EnumerateRecordIndexes())
            {
                var fileType = output.ResolveFileType(index);
                var folderNumber = Distributions.GetFolderNumber(index, output.FileCount, output.Folders, request.LoadFile.Distribution);
                var folderName = folderCache is not null && (uint)folderNumber < (uint)folderCache.Length
                    ? folderCache[folderNumber]
                    : $"folder_{folderNumber:D3}";
                var fileName = $"{index:D8}.{fileType}";
                var workItem = new FileWorkItem
                {
                    Index = index,
                    FolderNumber = folderNumber,
                    FolderName = folderName,
                    FileName = fileName,
                    FilePathInZip = $"{folderName}/{fileName}",
                    FileType = fileType,
                };
                var pageCount = hasPageRange
                    ? TiffMultiPageGenerator.GetPageCount(request.Tiff.PageRange, request.Metadata.Seed, index)
                    : random.Next(1, 11);
                bool hasAttachment = FamilyPlan.HasAttachment(request, index);

                yield return new FileData
                {
                    WorkItem = workItem,
                    DataLength = random.Next(1024, 10_485_760),
                    PageCount = pageCount,
                    Attachment = hasAttachment ? ("attachment.pdf", Array.Empty<byte>()) : null,
                    Hashes = hashEnabled ? HashComputer.ComputeSimulatedHashesIfEnabled(workItem, request) : null,
                };
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
    }

    private static FileGenerationRequest EnsureStableOptPageCounts(FileGenerationRequest request, LoadFileFormat format)
    {
        if (format != LoadFileFormat.Opt || request.Tiff.PageRange.HasValue || request.Metadata.Seed.HasValue)
        {
            return request;
        }

        var stableRequest = request.Clone();
        stableRequest.Metadata = request.Metadata with { Seed = Random.Shared.Next() };
        return stableRequest;
    }
}

/// <summary>
/// Result of a loadfile-only generation operation.
/// </summary>
internal sealed class LoadFileOnlyResult
{
    /// <summary>
    /// Gets or sets the path to the generated load file.
    /// </summary>
    public string LoadFilePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path to the properties JSON file.
    /// </summary>
    public string PropertiesFilePath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the total records written.
    /// </summary>
    public long TotalRecords { get; set; }

    /// <summary>
    /// Gets or sets the generation time.
    /// </summary>
    public TimeSpan GenerationTime { get; set; }
}
