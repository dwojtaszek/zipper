using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Zipper;

/// <summary>
/// Real filesystem-backed <see cref="IFileMaterializer"/> implementation.
/// </summary>
internal sealed class ProductionFileMaterializer : IFileMaterializer
{
    internal const long MaxPrecompressFileBytes = 4 * 1024 * 1024;
    private const int MaxBatchFiles = 1024;
    private const long MaxBatchBytes = 32 * 1024 * 1024;

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Directory.CreateDirectory(path);
        return Task.CompletedTask;
    }

    public Task WriteBytesAsync(string path, byte[] content, CancellationToken cancellationToken = default)
    {
        return File.WriteAllBytesAsync(path, content, cancellationToken);
    }

    public Task WriteTextAsync(string path, string text, Encoding encoding, CancellationToken cancellationToken = default)
    {
        return File.WriteAllTextAsync(path, text, encoding, cancellationToken);
    }

    public Stream OpenWriteStream(string path)
    {
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: true);
    }

    public Task DeleteDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }

        return Task.CompletedTask;
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    public Task<bool> DirectoryExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Directory.Exists(path));
    }

    public Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(File.Exists(path));
    }

    public Task CreateZipAsync(string sourceDir, string zipPath, CancellationToken cancellationToken = default)
        => this.CreateZipAsync(sourceDir, zipPath, Config.ZipCompressionMethod.Deflate, cancellationToken);

    public Task CreateZipAsync(string sourceDir, string zipPath, Config.ZipCompressionMethod method, CancellationToken cancellationToken = default)
    {
        try
        {
            CreateZipCore(sourceDir, zipPath, method, MaxPrecompressFileBytes, cancellationToken);
            return Task.CompletedTask;
        }
        catch (OperationCanceledException ex)
        {
            return Task.FromCanceled(ex.CancellationToken.IsCancellationRequested ? ex.CancellationToken : cancellationToken);
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    internal static void CreateZipCore(
        string sourceDir,
        string zipPath,
        Config.ZipCompressionMethod method,
        long maxPrecompressFileBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var baseLevel = ZipArchiveSink.ResolveCompressionLevel(method);
        var level = baseLevel.Method == Config.ZipCompressionMethod.Deflate
            ? new ZipEntryCompression(Config.ZipCompressionMethod.Deflate, CompressionLevel.Fastest)
            : baseLevel;

        var fullSource = Path.GetFullPath(sourceDir);
        var sourceInfo = new DirectoryInfo(fullSource);
        if (!sourceInfo.Exists)
        {
            throw new DirectoryNotFoundException($"Source directory not found: '{sourceDir}'");
        }

        var parent = sourceInfo.Parent;
        var basePath = parent?.FullName ?? fullSource;
        var entries = CollectEntries(sourceInfo, fullSource, basePath, cancellationToken);

        bool zipOwned = false;
        var emptyPayload = PrecompressedZipPayload.Compress(ReadOnlySpan<byte>.Empty, level);
        try
        {
            using (var zipStream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, PerformanceConstants.DefaultBufferSize, useAsync: false))
            {
                zipOwned = true;
                using var writer = new FastZipWriter(zipStream, leaveOpen: true);
                WriteEntries(writer, entries, level, in emptyPayload, maxPrecompressFileBytes, cancellationToken);
            }
        }
        catch
        {
            if (zipOwned)
            {
                try
                {
                    if (File.Exists(zipPath))
                    {
                        File.Delete(zipPath);
                    }
                }
                catch
                {
                    // Preserve original exception
                }
            }

            throw;
        }
        finally
        {
            emptyPayload.Owner?.Dispose();
        }
    }

    private static List<ZipSourceEntry> CollectEntries(
        DirectoryInfo sourceInfo,
        string fullSource,
        string basePath,
        CancellationToken cancellationToken)
    {
        var entries = new List<ZipSourceEntry>();
        bool hasEntries = false;

        foreach (var item in sourceInfo.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            hasEntries = true;

            var relativePath = Path.GetRelativePath(basePath, item.FullName).Replace('\\', '/');
            if (item is FileInfo fileInfo)
            {
                // ZIP timestamps store local wall time, including on non-UTC hosts.
                entries.Add(new ZipSourceEntry(
                    relativePath,
                    fileInfo.FullName,
                    fileInfo.Length,
                    fileInfo.LastWriteTimeUtc.ToLocalTime(),
                    IsDirectory: false));
            }
            else if (item is DirectoryInfo subDir && !subDir.EnumerateFileSystemInfos().Any())
            {
                entries.Add(new ZipSourceEntry(
                    relativePath + "/",
                    FullPath: null,
                    Length: 0,
                    LastWriteTime: null,
                    IsDirectory: true));
            }
        }

        if (!hasEntries)
        {
            var relativePath = Path.GetRelativePath(basePath, fullSource).Replace('\\', '/');
            entries.Add(new ZipSourceEntry(
                relativePath + "/",
                FullPath: null,
                Length: 0,
                LastWriteTime: null,
                IsDirectory: true));
        }

        entries.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return entries;
    }

    private static void WriteEntries(
        FastZipWriter writer,
        List<ZipSourceEntry> entries,
        ZipEntryCompression level,
        in PrecompressedZipPayload emptyPayload,
        long maxPrecompressFileBytes,
        CancellationToken cancellationToken)
    {
        PrecompressedZipPayload[]? batchPayloads = null;
        bool[]? ownsPayload = null;
        bool[]? needsStreaming = null;

        int index = 0;
        while (index < entries.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = entries[index];

            if (current.IsDirectory)
            {
                // ZIP directory entries carry zero payload bytes and must use Store (method 0)
                // so independent readers (e.g. SharpZipLib TestArchive) accept BZip2 archives with empty dirs.
                var directoryPayload = new PrecompressedZipPayload(ReadOnlyMemory<byte>.Empty, 0, 0, Method: 0);
                writer.WritePrecompressedEntry(current.RelativePath, in directoryPayload, lastWriteTime: null);
                index++;
                continue;
            }

            if (current.Length > maxPrecompressFileBytes)
            {
                StreamLargeFileEntry(writer, current, level, cancellationToken);
                index++;
                continue;
            }

            int batchStart = index;
            int batchCount = 0;
            long batchBytes = 0;
            while (index < entries.Count && batchCount < MaxBatchFiles)
            {
                var candidate = entries[index];
                if (candidate.IsDirectory || candidate.Length > maxPrecompressFileBytes)
                {
                    break;
                }

                if (batchCount > 0 && batchBytes + candidate.Length > MaxBatchBytes)
                {
                    break;
                }

                batchBytes += candidate.Length;
                batchCount++;
                index++;
            }

            batchPayloads ??= new PrecompressedZipPayload[MaxBatchFiles];
            ownsPayload ??= new bool[MaxBatchFiles];
            needsStreaming ??= new bool[MaxBatchFiles];

            var sharedEmpty = emptyPayload;
            try
            {
                if (batchCount > 1 && Environment.ProcessorCount > 1)
                {
                    var parallelOptions = new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = level.Method == Config.ZipCompressionMethod.BZip2
                            ? Math.Min(Environment.ProcessorCount, 8)
                            : Environment.ProcessorCount,
                    };
                    Parallel.For(0, batchCount, parallelOptions, i =>
                    {
                        CompressFileEntry(
                            entries[batchStart + i],
                            level,
                            in sharedEmpty,
                            maxPrecompressFileBytes,
                            out batchPayloads[i],
                            out ownsPayload[i],
                            out needsStreaming[i]);
                    });
                }
                else
                {
                    for (int i = 0; i < batchCount; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CompressFileEntry(
                            entries[batchStart + i],
                            level,
                            in sharedEmpty,
                            maxPrecompressFileBytes,
                            out batchPayloads[i],
                            out ownsPayload[i],
                            out needsStreaming[i]);
                    }
                }

                for (int i = 0; i < batchCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[batchStart + i];
                    if (needsStreaming[i])
                    {
                        StreamLargeFileEntry(writer, entry, level, cancellationToken);
                    }
                    else
                    {
                        writer.WritePrecompressedEntry(entry.RelativePath, in batchPayloads[i], entry.LastWriteTime);
                    }
                }
            }
            finally
            {
                for (int i = 0; i < batchCount; i++)
                {
                    if (ownsPayload[i])
                    {
                        batchPayloads[i].Owner?.Dispose();
                    }

                    batchPayloads[i] = default;
                    ownsPayload[i] = false;
                    needsStreaming[i] = false;
                }
            }
        }
    }

    private static void CompressFileEntry(
        in ZipSourceEntry entry,
        ZipEntryCompression level,
        in PrecompressedZipPayload emptyPayload,
        long maxPrecompressFileBytes,
        out PrecompressedZipPayload payload,
        out bool ownsPayload,
        out bool needsStreaming)
    {
        using var handle = File.OpenHandle(entry.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
        int expectedLength = (int)entry.Length;
        int probeLength = expectedLength < maxPrecompressFileBytes ? expectedLength + 1 : (int)maxPrecompressFileBytes + 1;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(probeLength);
        try
        {
            int totalRead = 0;
            while (totalRead < probeLength)
            {
                int read = RandomAccess.Read(handle, buffer.AsSpan(totalRead, probeLength - totalRead), totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead == 0)
            {
                payload = emptyPayload;
                ownsPayload = false;
                needsStreaming = false;
                return;
            }

            if (totalRead > maxPrecompressFileBytes)
            {
                payload = default;
                ownsPayload = false;
                needsStreaming = true;
                return;
            }

            if (totalRead == probeLength)
            {
                // File grew since enumeration; fall back to streaming so we never truncate.
                payload = default;
                ownsPayload = false;
                needsStreaming = true;
                return;
            }

            payload = PrecompressedZipPayload.Compress(buffer.AsSpan(0, totalRead), level);
            ownsPayload = true;
            needsStreaming = false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void StreamLargeFileEntry(
        FastZipWriter writer,
        in ZipSourceEntry entry,
        ZipEntryCompression level,
        CancellationToken cancellationToken)
    {
        using var entryStream = writer.OpenEntryStream(entry.RelativePath, level, entry.LastWriteTime);
        using var fileStream = new FileStream(entry.FullPath!, FileMode.Open, FileAccess.Read, FileShare.Read, PerformanceConstants.DefaultBufferSize, useAsync: false);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(PerformanceConstants.DefaultBufferSize);
        try
        {
            int read;
            while ((read = fileStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entryStream.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void AddFileData(FileData data)
    {
    }

    public Task WriteChildAttachmentAsync(string childNativePath, (string filename, byte[] content) attach, CancellationToken cancellationToken = default)
    {
        return File.WriteAllBytesAsync(childNativePath, attach.content, cancellationToken);
    }

    public bool ShouldValidate => true;

    public bool SupportsParallelWrites => true;

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct ZipSourceEntry(
        string RelativePath,
        string? FullPath,
        long Length,
        DateTime? LastWriteTime,
        bool IsDirectory);
}
