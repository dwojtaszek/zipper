using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Zipper.Config;

namespace Zipper.Validation;

public sealed class ValidatorRunner
{
    /// <summary>
    /// Open-addressed ordinal set over UTF-8 byte spans backed by chunked byte slabs.
    /// Avoids per-ID string allocations, UTF-16 transcoding, and GC pointer scanning on large load files.
    /// </summary>
    private sealed class SpanIdSet
    {
        private const int SlabShift = 16; // 64 KB per slab
        private const int SlabSize = 1 << SlabShift;
        private const int SlabMask = SlabSize - 1;

        [StructLayout(LayoutKind.Auto)]
        private struct Entry
        {
            public int Hash;
            public int Offset; // global byte offset across slabs, +1 (0 = empty)
            public int Length;
        }

        private readonly List<byte[]> slabs = new();
        private byte[] currentSlab;
        private int currentSlabPos;
        private Entry[] buckets;
        private int mask;
        private int count;
        private int resizeThreshold;

        public SpanIdSet(int initialCapacity = 1024)
        {
            int size = 16;
            while (size < initialCapacity * 2)
            {
                size <<= 1;
            }

            this.buckets = new Entry[size];
            this.mask = size - 1;
            this.resizeThreshold = (size * 3) / 4;
            this.currentSlab = new byte[SlabSize];
            this.slabs.Add(this.currentSlab);
        }

        public bool Add(ReadOnlySpan<char> value)
        {
            int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
            if (maxBytes <= 256)
            {
                Span<byte> buf = stackalloc byte[256];
                int len = Encoding.UTF8.GetBytes(value, buf);
                return this.AddUtf8(buf.Slice(0, len));
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                int len = Encoding.UTF8.GetBytes(value, rented);
                return this.AddUtf8(rented.AsSpan(0, len));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public bool AddUtf8(ReadOnlySpan<byte> value)
            => this.AddUtf8Prehashed(value, ComputeHash(value));

        public bool AddUtf8Prehashed(ReadOnlySpan<byte> value, int hash)
        {
            var entries = this.buckets;
            int idx = hash & this.mask;

            while (true)
            {
                ref var entry = ref entries[idx];
                if (entry.Offset == 0)
                {
                    if (this.count >= this.resizeThreshold)
                    {
                        this.Grow();
                        entries = this.buckets;
                        idx = hash & this.mask;
                        while (entries[idx].Offset != 0)
                        {
                            idx = (idx + 1) & this.mask;
                        }
                    }

                    int storedOffset = this.Store(value);
                    entries[idx] = new Entry
                    {
                        Hash = hash,
                        Offset = storedOffset + 1,
                        Length = value.Length,
                    };
                    this.count++;
                    return true;
                }

                if (entry.Hash == hash && entry.Length == value.Length && this.EqualsStored(entry.Offset - 1, entry.Length, value))
                {
                    return false;
                }

                idx = (idx + 1) & this.mask;
            }
        }

        public static int ComputeHash(ReadOnlySpan<byte> value)
        {
            unchecked
            {
                uint h = 2166136261u;
                int i = 0;
                int len = value.Length;
                while (i + 4 <= len)
                {
                    h ^= MemoryMarshal.Read<uint>(value.Slice(i));
                    h *= 16777619u;
                    i += 4;
                }

                while (i < len)
                {
                    h ^= value[i++];
                    h *= 16777619u;
                }

                h ^= h >> 16;
                return (int)h;
            }
        }

        private int Store(ReadOnlySpan<byte> value)
        {
            if (value.Length > SlabSize)
            {
                var dedicated = new byte[value.Length];
                value.CopyTo(dedicated);
                int slabIndex = this.slabs.Count;
                this.slabs.Add(dedicated);
                this.currentSlab = new byte[SlabSize];
                this.slabs.Add(this.currentSlab);
                this.currentSlabPos = 0;
                return slabIndex << SlabShift;
            }

            if (this.currentSlabPos + value.Length > SlabSize)
            {
                this.currentSlab = new byte[SlabSize];
                this.slabs.Add(this.currentSlab);
                this.currentSlabPos = 0;
            }

            int pos = this.currentSlabPos;
            value.CopyTo(this.currentSlab.AsSpan(pos, value.Length));
            this.currentSlabPos = pos + value.Length;
            return ((this.slabs.Count - 1) << SlabShift) | pos;
        }

        private bool EqualsStored(int globalOffset, int length, ReadOnlySpan<byte> value)
        {
            int slabIndex = globalOffset >> SlabShift;
            int pos = globalOffset & SlabMask;
            return this.slabs[slabIndex].AsSpan(pos, length).SequenceEqual(value);
        }

        public int Count => this.count;

        public void EnsureCapacity(int minCapacity)
        {
            if (minCapacity <= this.resizeThreshold)
            {
                return;
            }

            int newSize = this.buckets.Length;
            while ((newSize * 3) / 4 < minCapacity)
            {
                newSize <<= 1;
            }

            this.ResizeTo(newSize);
        }

        public bool MergeFrom(SpanIdSet other)
        {
            if (other.count == 0)
            {
                return true;
            }

            this.EnsureCapacity(this.count + other.count);
            int slabBase = this.slabs.Count;
            this.slabs.AddRange(other.slabs);
            int offsetDelta = slabBase << SlabShift;

            var entries = this.buckets;
            int localMask = this.mask;
            var otherBuckets = other.buckets;
            for (int i = 0; i < otherBuckets.Length; i++)
            {
                ref readonly var src = ref otherBuckets[i];
                if (src.Offset == 0)
                {
                    continue;
                }

                int newGlobalOffset = (src.Offset - 1) + offsetDelta;
                var span = this.slabs[newGlobalOffset >> SlabShift].AsSpan(newGlobalOffset & SlabMask, src.Length);
                int idx = src.Hash & localMask;
                while (true)
                {
                    ref var dst = ref entries[idx];
                    if (dst.Offset == 0)
                    {
                        dst = new Entry
                        {
                            Hash = src.Hash,
                            Offset = newGlobalOffset + 1,
                            Length = src.Length,
                        };
                        this.count++;
                        break;
                    }

                    if (dst.Hash == src.Hash && dst.Length == src.Length && this.EqualsStored(dst.Offset - 1, dst.Length, span))
                    {
                        return false;
                    }

                    idx = (idx + 1) & localMask;
                }
            }

            return true;
        }


        private void Grow() => this.ResizeTo(this.buckets.Length * 2);

        private void ResizeTo(int newSize)
        {
            var oldBuckets = this.buckets;
            var newBuckets = new Entry[newSize];
            int newMask = newSize - 1;

            for (int i = 0; i < oldBuckets.Length; i++)
            {
                ref readonly var entry = ref oldBuckets[i];
                if (entry.Offset == 0)
                {
                    continue;
                }

                int idx = entry.Hash & newMask;
                while (newBuckets[idx].Offset != 0)
                {
                    idx = (idx + 1) & newMask;
                }

                newBuckets[idx] = entry;
            }

            this.buckets = newBuckets;
            this.mask = newMask;
            this.resizeThreshold = (newSize * 3) / 4;
        }
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly struct ColumnPlan
    {
        public string OriginalName { get; init; }
        public bool IsId { get; init; }
        public bool IsBates { get; init; }
        public bool IsPath { get; init; }
        public SpanIdSet? SeenIds { get; init; }
    }

    [StructLayout(LayoutKind.Auto)]
    private struct LineEndingTracker
    {
        private readonly bool enabled;
        private readonly bool expectCrLf;
        private readonly bool expectLf;
        private readonly bool expectCr;

        public bool PendingCr;
        public bool Failed;
        public long FailedLine;

        public LineEndingTracker(string? expectedEol)
        {
            this.enabled = !string.IsNullOrEmpty(expectedEol);
            this.expectCrLf = expectedEol == "\r\n";
            this.expectLf = expectedEol == "\n";
            this.expectCr = expectedEol == "\r";
            this.PendingCr = false;
            this.Failed = false;
            this.FailedLine = 0;
        }

        public void RecordCrLf(long lineNumber)
        {
            if (this.enabled && !this.Failed && !this.expectCrLf)
            {
                this.Failed = true;
                this.FailedLine = lineNumber;
            }
        }

        public void RecordCr(long lineNumber)
        {
            if (this.enabled && !this.Failed && !this.expectCr)
            {
                this.Failed = true;
                this.FailedLine = lineNumber;
            }
        }

        public void RecordLf(long lineNumber)
        {
            if (this.enabled && !this.Failed && !this.expectLf)
            {
                this.Failed = true;
                this.FailedLine = lineNumber;
            }
        }

        public int ConsumePendingCr(ReadOnlySpan<char> chunk, long lineNumber)
        {
            if (!this.PendingCr)
            {
                return 0;
            }

            this.PendingCr = false;
            if (chunk[0] == '\n')
            {
                this.RecordCrLf(lineNumber);
                return 1;
            }

            this.RecordCr(lineNumber);
            return 0;
        }

        public int AdvanceNewline(ReadOnlySpan<char> chunk, int nlPos, long lineNumber)
        {
            if (chunk[nlPos] == '\n')
            {
                this.RecordLf(lineNumber);
                return nlPos + 1;
            }

            if (nlPos + 1 >= chunk.Length)
            {
                this.PendingCr = true;
                return chunk.Length;
            }

            if (chunk[nlPos + 1] == '\n')
            {
                this.RecordCrLf(lineNumber);
                return nlPos + 2;
            }

            this.RecordCr(lineNumber);
            return nlPos + 1;
        }

        public int ConsumePendingCr(ReadOnlySpan<byte> chunk, long lineNumber)
        {
            if (!this.PendingCr)
            {
                return 0;
            }

            this.PendingCr = false;
            if (chunk[0] == (byte)'\n')
            {
                this.RecordCrLf(lineNumber);
                return 1;
            }

            this.RecordCr(lineNumber);
            return 0;
        }

        public int AdvanceNewline(ReadOnlySpan<byte> chunk, int nlPos, long lineNumber)
        {
            if (chunk[nlPos] == (byte)'\n')
            {
                this.RecordLf(lineNumber);
                return nlPos + 1;
            }

            if (nlPos + 1 >= chunk.Length)
            {
                this.PendingCr = true;
                return chunk.Length;
            }

            if (chunk[nlPos + 1] == (byte)'\n')
            {
                this.RecordCrLf(lineNumber);
                return nlPos + 2;
            }

            this.RecordCr(lineNumber);
            return nlPos + 1;
        }

        public void Complete(long lineNumber)
        {
            if (this.PendingCr)
            {
                this.RecordCr(lineNumber);
            }
        }
    }

    private sealed class DelimitedValidationState
    {
        public required string LoadFilePath { get; init; }
        public required char ColumnDelimiter { get; init; }
        public required char QuoteDelimiter { get; init; }
        public required ValidationResult Result { get; init; }
        public required Dictionary<string, SpanIdSet> Ids { get; init; }
        public HashSet<string>? ExpectedPathSet { get; init; }
        public HashSet<string>? ExpectedSidecarSet { get; set; }
        public BatesNumberConfig? Bates { get; init; }
        public ColumnPlan[]? ColumnPlans { get; set; }
        public int[]? ActiveColumnIndices { get; set; }
        public long? PreviousBates { get; set; }
        public long LineNumber { get; set; }
        public int EstimatedRowCount { get; set; } = 1024;
    }

    public ValidationResult ValidateLoadFile(
        string loadFilePath,
        string format,
        IReadOnlyList<string>? headerColumns,
        string? expectedEol,
        IEnumerable<string>? expectedPaths = null,
        BatesNumberConfig? bates = null,
        Encoding? encoding = null,
        char columnDelimiter = '\x14',
        char quoteDelimiter = '\xfe')
    {
        ArgumentNullException.ThrowIfNull(loadFilePath);
        ArgumentNullException.ThrowIfNull(format);
        var enc = encoding ?? Encoding.UTF8;
        bool isCsv = format.Equals("csv", StringComparison.OrdinalIgnoreCase);
        bool isOpt = !isCsv && format.Equals("opt", StringComparison.OrdinalIgnoreCase);

        if (!isCsv && !isOpt)
        {
            var state = CreateState(loadFilePath, headerColumns, expectedPaths, bates, columnDelimiter, quoteDelimiter);
            ValidateDelimitedFileSinglePass(state, expectedEol, enc);
            return state.Result;
        }

        if (isCsv && enc.CodePage == 65001 && bates is null && expectedPaths is null)
        {
            var csvState = CreateState(loadFilePath, headerColumns, expectedPaths: null, bates: null, columnDelimiter: ',', quoteDelimiter: '"');
            if (TryValidateSimpleUtf8CsvFile(csvState, expectedEol))
            {
                return csvState.Result;
            }
        }

        ValidationResult result;
        using (var reader = new StreamReader(loadFilePath, enc, detectEncodingFromByteOrderMarks: true, bufferSize: PerformanceConstants.DefaultBufferSize))
        {
            result = ValidateLines(ReadLines(reader), loadFilePath, format, headerColumns, expectedPaths, bates, columnDelimiter, quoteDelimiter);
        }

        if (!string.IsNullOrEmpty(expectedEol))
            ValidateLineEndings(loadFilePath, expectedEol, enc, result);

        return result;
    }

    public ValidationResult ValidateLoadFile(
        TextReader reader,
        string displayPath,
        string format,
        IReadOnlyList<string>? headerColumns,
        IEnumerable<string>? expectedPaths = null,
        BatesNumberConfig? bates = null,
        char columnDelimiter = '\x14',
        char quoteDelimiter = '\xfe')
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(displayPath);
        return ValidateLines(ReadLines(reader), displayPath, format, headerColumns, expectedPaths, bates, columnDelimiter, quoteDelimiter);
    }

    private static DelimitedValidationState CreateState(
        string loadFilePath,
        IReadOnlyList<string>? headerColumns,
        IEnumerable<string>? expectedPaths,
        BatesNumberConfig? bates,
        char columnDelimiter,
        char quoteDelimiter)
    {
        var ids = new Dictionary<string, SpanIdSet>(StringComparer.Ordinal);
        HashSet<string>? expectedPathSet = expectedPaths switch
        {
            null => null,
            HashSet<string> existing when existing.Comparer == StringComparer.OrdinalIgnoreCase => existing,
            _ => new HashSet<string>(expectedPaths, StringComparer.OrdinalIgnoreCase),
        };
        var plans = headerColumns is not null ? BuildColumnPlans(headerColumns, ids) : null;
        return new DelimitedValidationState
        {
            LoadFilePath = loadFilePath,
            ColumnDelimiter = columnDelimiter,
            QuoteDelimiter = quoteDelimiter,
            Result = new ValidationResult(),
            Ids = ids,
            ExpectedPathSet = expectedPathSet,
            Bates = bates,
            ColumnPlans = plans,
            ActiveColumnIndices = plans is not null ? BuildActiveColumnIndices(plans, expectedPathSet is not null) : null,
        };
    }

    private static void ValidateDelimitedFileSinglePass(
        DelimitedValidationState state,
        string? expectedEol,
        Encoding encoding)
    {
        if (encoding.CodePage == 65001 && state.ColumnDelimiter < 128 && state.QuoteDelimiter != '\0'
            && TryValidateUtf8DelimitedFileSinglePass(state, expectedEol))
        {
            return;
        }

        var eol = new LineEndingTracker(expectedEol);
        using var reader = new StreamReader(state.LoadFilePath, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: PerformanceConstants.DefaultBufferSize);
        char[] readBuf = ArrayPool<char>.Shared.Rent(PerformanceConstants.DefaultBufferSize);
        char[]? lineBuf = null;
        int lineBufLen = 0;

        try
        {
            int charsRead;
            while ((charsRead = reader.Read(readBuf, 0, readBuf.Length)) > 0)
            {
                ProcessFileChunk(readBuf.AsSpan(0, charsRead), state, ref eol, ref lineBuf, ref lineBufLen);
            }

            eol.Complete(state.LineNumber);
            if (lineBufLen > 0)
            {
                state.LineNumber++;
                ProcessDelimitedSpan(lineBuf.AsSpan(0, lineBufLen), state);
            }

            if (eol.Failed)
            {
                state.Result.Add(new ValidationFinding(
                    ValidationSeverity.Error,
                    "LineEnding",
                    $"Inconsistent line ending on or before line {eol.FailedLine}.",
                    state.LoadFilePath,
                    eol.FailedLine));
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(readBuf);
            if (lineBuf is not null)
            {
                ArrayPool<char>.Shared.Return(lineBuf);
            }
        }
    }

    private static bool TryValidateUtf8DelimitedFileSinglePass(
        DelimitedValidationState state,
        string? expectedEol)
    {
        Span<byte> quoteBytesBuf = stackalloc byte[4];
        char quoteChar = state.QuoteDelimiter;
        int quoteLen = Encoding.UTF8.GetBytes(MemoryMarshal.CreateReadOnlySpan(ref quoteChar, 1), quoteBytesBuf);
        ReadOnlySpan<byte> quoteBytes = quoteBytesBuf.Slice(0, quoteLen);
        byte colDelimByte = (byte)state.ColumnDelimiter;

        using var fs = new FileStream(state.LoadFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 131072, FileOptions.SequentialScan);
        state.EstimatedRowCount = (int)Math.Clamp(fs.Length / 420, 1024, 524288);
        byte[] readBuf = ArrayPool<byte>.Shared.Rent(131072);
        byte[]? lineBuf = null;
        int lineBufLen = 0;

        try
        {
            int bytesRead = fs.Read(readBuf, 0, readBuf.Length);
            if (bytesRead == 0)
            {
                return true;
            }

            int startOffset = 0;
            // Detect non-UTF8 BOMs (UTF-16 LE/BE, UTF-32) and fall back to StreamReader.
            if (bytesRead >= 2 && ((readBuf[0] == 0xFF && readBuf[1] == 0xFE) || (readBuf[0] == 0xFE && readBuf[1] == 0xFF)))
            {
                return false;
            }

            if (bytesRead >= 3 && readBuf[0] == 0xEF && readBuf[1] == 0xBB && readBuf[2] == 0xBF)
            {
                startOffset = 3;
            }

            if (fs.Length >= 4 * 1024 * 1024 && state.ColumnPlans is null && state.Bates is null && expectedEol != "\r"
                && TryValidateUtf8FileParallel(fs, readBuf.AsSpan(0, bytesRead), startOffset, state, expectedEol, colDelimByte, quoteBytes))
            {
                return true;
            }

            var eol = new LineEndingTracker(expectedEol);
            if (bytesRead > startOffset)
            {
                ProcessUtf8Chunk(readBuf.AsSpan(startOffset, bytesRead - startOffset), state, colDelimByte, quoteBytes, ref eol, ref lineBuf, ref lineBufLen);
            }

            while ((bytesRead = fs.Read(readBuf, 0, readBuf.Length)) > 0)
            {
                ProcessUtf8Chunk(readBuf.AsSpan(0, bytesRead), state, colDelimByte, quoteBytes, ref eol, ref lineBuf, ref lineBufLen);
            }

            eol.Complete(state.LineNumber);
            if (lineBufLen > 0)
            {
                state.LineNumber++;
                ProcessUtf8DelimitedLine(lineBuf.AsSpan(0, lineBufLen), state, colDelimByte, quoteBytes);
            }

            if (eol.Failed)
            {
                state.Result.Add(new ValidationFinding(
                    ValidationSeverity.Error,
                    "LineEnding",
                    $"Inconsistent line ending on or before line {eol.FailedLine}.",
                    state.LoadFilePath,
                    eol.FailedLine));
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuf);
            if (lineBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(lineBuf);
            }
        }
    }

    private static bool TryValidateUtf8FileParallel(
        FileStream fs,
        ReadOnlySpan<byte> firstChunk,
        int startOffset,
        DelimitedValidationState state,
        string? expectedEol,
        byte colDelimByte,
        ReadOnlySpan<byte> quoteBytes)
    {
        var headerSlice = firstChunk.Slice(startOffset);
        int headerNl = headerSlice.IndexOfAny((byte)'\r', (byte)'\n');
        if (headerNl <= 0)
        {
            return false;
        }

        var headerEol = new LineEndingTracker(expectedEol);
        int afterHeaderRel = headerEol.AdvanceNewline(headerSlice, headerNl, 1);
        if (headerEol.Failed || headerEol.PendingCr)
        {
            return false;
        }

        long dataStart = startOffset + afterHeaderRel;
        long fileLen = fs.Length;
        if (dataStart >= fileLen)
        {
            return false;
        }

        // Parse header locally without mutating state until parallel pass succeeds.
        ColumnPlan[] plans;
        int[] activeIndices;
        if (state.ColumnPlans is not null)
        {
            plans = state.ColumnPlans;
            activeIndices = state.ActiveColumnIndices!;
        }
        else
        {
            var headerLine = Encoding.UTF8.GetString(headerSlice.Slice(0, headerNl));
            var columns = DatLineParser.Parse(headerLine, state.ColumnDelimiter, state.QuoteDelimiter);
            var dummyIds = new Dictionary<string, SpanIdSet>(StringComparer.Ordinal);
            plans = BuildColumnPlans(columns, dummyIds, 16);
            activeIndices = BuildActiveColumnIndices(plans, checkPaths: state.ExpectedPathSet is not null);
        }

        if (Environment.ProcessorCount < 2)
        {
            return false;
        }

        int expectedCount = plans.Length;
        int workerCount = Math.Clamp((int)((fileLen - dataStart) / (8 * 1024 * 1024)), 2, Math.Min(12, Environment.ProcessorCount));
        long chunkSpan = (fileLen - dataStart) / workerCount;

        // Compute newline-aligned byte ranges.
        var boundaries = new long[workerCount + 1];
        boundaries[0] = dataStart;
        boundaries[workerCount] = fileLen;
        byte[] probe = new byte[4096];
        var handle = fs.SafeFileHandle;
        for (int w = 1; w < workerCount; w++)
        {
            long approx = dataStart + (w * chunkSpan);
            if (approx <= boundaries[w - 1])
            {
                boundaries[w] = boundaries[w - 1];
                continue;
            }

            long aligned = FindNextLineStart(handle, approx, fileLen, probe);
            boundaries[w] = aligned;
        }

        // Collect unique ID column indices and optional path column indices.
        // Fall back to sequential validation if multiple columns share the same SeenIds set (e.g., normalized aliases).
        var idColList = new List<int>(activeIndices.Length);
        var pathColList = state.ExpectedPathSet is not null ? new List<int>(2) : null;
        var seenSetRefs = new HashSet<SpanIdSet>(ReferenceEqualityComparer.Instance);
        for (int a = 0; a < activeIndices.Length; a++)
        {
            var plan = plans[activeIndices[a]];
            if (plan.IsId)
            {
                if (plan.SeenIds is not null && !seenSetRefs.Add(plan.SeenIds))
                {
                    return false;
                }

                idColList.Add(activeIndices[a]);
            }

            if (pathColList is not null && plan.IsPath)
            {
                pathColList.Add(activeIndices[a]);
            }
        }

        const int shardBits = 3;
        const int shardCount = 1 << shardBits; // 8 hash shards per ID column so scan + merge stay cache-resident & parallel
        int[] idCols = idColList.ToArray();
        int[] pathCols = pathColList is { Count: > 0 } ? pathColList.ToArray() : Array.Empty<int>();
        var expectedPathSet = pathCols.Length > 0 ? state.ExpectedPathSet : null;
        int estimatedRows = (int)Math.Clamp((fileLen - dataStart) / 380, 1024, 4_194_304);
        int perShardCap = Math.Max(128, (estimatedRows / (workerCount * shardCount)) + 64);
        var workerIdSets = new SpanIdSet[workerCount][];
        var quoteArr = quoteBytes.ToArray();
        int anyIssue = 0;

        Parallel.For(0, workerCount, w =>
        {
            long start = boundaries[w];
            long end = boundaries[w + 1];
            if (start >= end || Volatile.Read(ref anyIssue) != 0)
            {
                return;
            }

            var localSets = new SpanIdSet[idCols.Length * shardCount];
            for (int i = 0; i < localSets.Length; i++)
            {
                localSets[i] = new SpanIdSet(perShardCap);
            }

            workerIdSets[w] = localSets;
            if (!ValidateUtf8ByteRangeWorker(handle, start, end, expectedEol, colDelimByte, quoteArr, expectedCount, idCols, localSets, shardCount, pathCols, expectedPathSet))
            {
                Volatile.Write(ref anyIssue, 1);
            }
        });

        if (Volatile.Read(ref anyIssue) != 0)
        {
            return false;
        }

        // Merge ID shards across workers in parallel across all CPUs (idCols.Length * shardCount independent shards).
        int totalShards = idCols.Length * shardCount;
        if (totalShards > 0)
        {
            Parallel.For(0, totalShards, slot =>
            {
                if (Volatile.Read(ref anyIssue) != 0)
                {
                    return;
                }

                int totalCount = 0;
                SpanIdSet? merged = null;
                for (int w = 0; w < workerCount; w++)
                {
                    var sets = workerIdSets[w];
                    if (sets is not null)
                    {
                        totalCount += sets[slot].Count;
                        merged ??= sets[slot];
                    }
                }

                if (merged is null)
                {
                    return;
                }

                merged.EnsureCapacity(totalCount);
                for (int w = 0; w < workerCount; w++)
                {
                    var sets = workerIdSets[w];
                    if (sets is null || ReferenceEquals(sets[slot], merged))
                    {
                        continue;
                    }

                    if (!merged.MergeFrom(sets[slot]))
                    {
                        Volatile.Write(ref anyIssue, 1);
                        return;
                    }
                }
            });
        }

        return anyIssue == 0;
    }

    private static long FindNextLineStart(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, long fileLen, byte[] probe)
    {
        long pos = offset;
        while (pos < fileLen)
        {
            int toRead = (int)Math.Min(probe.Length, fileLen - pos);
            int read = RandomAccess.Read(handle, probe.AsSpan(0, toRead), pos);
            if (read <= 0)
            {
                return fileLen;
            }

            int lf = probe.AsSpan(0, read).IndexOf((byte)'\n');
            if (lf >= 0)
            {
                return pos + lf + 1;
            }

            pos += read;
        }

        return fileLen;
    }

    private static bool ValidateUtf8ByteRangeWorker(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        long rangeStart,
        long rangeEnd,
        string? expectedEol,
        byte colDelimByte,
        byte[] quoteBytesArr,
        int expectedCount,
        int[] idCols,
        SpanIdSet[] localSets,
        int shardCount,
        int[] pathCols,
        HashSet<string>? expectedPathSet)
    {
        ReadOnlySpan<byte> quoteBytes = quoteBytesArr;
        var eol = new LineEndingTracker(expectedEol);
        byte[] readBuf = ArrayPool<byte>.Shared.Rent(131072);
        byte[]? lineBuf = null;
        int lineBufLen = 0;
        long lineNum = 0;

        Span<int> colStarts = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];
        Span<int> colLengths = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];
        Span<char> pathCharBuf = pathCols.Length > 0 ? stackalloc char[512] : default;

        try
        {
            long filePos = rangeStart;
            while (filePos < rangeEnd)
            {
                int toRead = (int)Math.Min(readBuf.Length, rangeEnd - filePos);
                int bytesRead = RandomAccess.Read(handle, readBuf.AsSpan(0, toRead), filePos);
                if (bytesRead <= 0)
                {
                    break;
                }

                filePos += bytesRead;
                var chunk = readBuf.AsSpan(0, bytesRead);
                int pos = eol.ConsumePendingCr(chunk, lineNum);
                if (eol.Failed)
                {
                    return false;
                }

                while (pos < chunk.Length)
                {
                    int nlOffset = chunk.Slice(pos).IndexOfAny((byte)'\r', (byte)'\n');
                    if (nlOffset < 0)
                    {
                        AppendToByteLineBuffer(ref lineBuf, ref lineBufLen, chunk.Slice(pos));
                        break;
                    }

                    lineNum++;
                    var line = ExtractByteLineSpan(chunk, pos, nlOffset, ref lineBuf, ref lineBufLen);
                    if (!line.IsEmpty && !ValidateWorkerLine(line, colDelimByte, quoteBytes, expectedCount, colStarts, colLengths, idCols, localSets, shardCount, pathCols, expectedPathSet, pathCharBuf))
                    {
                        return false;
                    }

                    pos = eol.AdvanceNewline(chunk, pos + nlOffset, lineNum);
                    if (eol.Failed)
                    {
                        return false;
                    }
                }
            }

            eol.Complete(lineNum);
            if (eol.Failed)
            {
                return false;
            }

            if (lineBufLen > 0)
            {
                if (!ValidateWorkerLine(lineBuf.AsSpan(0, lineBufLen), colDelimByte, quoteBytes, expectedCount, colStarts, colLengths, idCols, localSets, shardCount, pathCols, expectedPathSet, pathCharBuf))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuf);
            if (lineBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(lineBuf);
            }
        }
    }

    private static bool ValidateWorkerLine(
        ReadOnlySpan<byte> line,
        byte colDelimByte,
        ReadOnlySpan<byte> quoteBytes,
        int expectedCount,
        Span<int> colStarts,
        Span<int> colLengths,
        int[] idCols,
        SpanIdSet[] localSets,
        int shardCount,
        int[] pathCols,
        HashSet<string>? expectedPathSet,
        Span<char> pathCharBuf)
    {
        if (!TryScanSimpleQuotedUtf8Line(line, colDelimByte, quoteBytes, expectedCount, colStarts, colLengths, out int fieldCount)
            || fieldCount != expectedCount)
        {
            return false;
        }

        int shardMask = shardCount - 1;
        for (int c = 0; c < idCols.Length; c++)
        {
            int colIdx = idCols[c];
            int len = colLengths[colIdx];
            if (len > 0)
            {
                var idSpan = line.Slice(colStarts[colIdx], len);
                int hash = SpanIdSet.ComputeHash(idSpan);
                int shard = (int)(((uint)hash >> 24) & (uint)shardMask);
                if (!localSets[(c * shardCount) + shard].AddUtf8Prehashed(idSpan, hash))
                {
                    return false;
                }
            }
        }

        if (expectedPathSet is not null)
        {
            var lookup = expectedPathSet.GetAlternateLookup<ReadOnlySpan<char>>();
            for (int p = 0; p < pathCols.Length; p++)
            {
                int colIdx = pathCols[p];
                int len = colLengths[colIdx];
                if (len <= 0)
                {
                    continue;
                }

                if (len > pathCharBuf.Length)
                {
                    return false;
                }

                var rawPath = line.Slice(colStarts[colIdx], len);
                if (rawPath.IndexOf((byte)'\\') >= 0
                    || Ascii.ToUtf16(rawPath, pathCharBuf.Slice(0, len), out int charsWritten) != OperationStatus.Done
                    || !lookup.Contains(pathCharBuf.Slice(0, charsWritten)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryValidateSimpleUtf8CsvFile(DelimitedValidationState state, string? expectedEol)
    {
        using var fs = new FileStream(state.LoadFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
        byte[] readBuf = ArrayPool<byte>.Shared.Rent(131072);
        byte[]? lineBuf = null;
        int lineBufLen = 0;
        var eol = new LineEndingTracker(expectedEol);
        long lineNum = 0;
        int expectedCount = state.ColumnPlans?.Length ?? -1;
        int[]? idCols = null;
        SpanIdSet[]? idSets = null;

        if (state.ColumnPlans is not null)
        {
            var list = new List<int>(2);
            var setList = new List<SpanIdSet>(2);
            for (int i = 0; i < state.ColumnPlans.Length; i++)
            {
                if (state.ColumnPlans[i].IsId && state.ColumnPlans[i].SeenIds is not null)
                {
                    list.Add(i);
                    setList.Add(state.ColumnPlans[i].SeenIds!);
                }
            }

            idCols = list.ToArray();
            idSets = setList.ToArray();
        }

        try
        {
            int bytesRead = fs.Read(readBuf, 0, readBuf.Length);
            if (bytesRead == 0)
            {
                return true;
            }

            int startOffset = 0;
            if (bytesRead >= 3 && readBuf[0] == 0xEF && readBuf[1] == 0xBB && readBuf[2] == 0xBF)
            {
                startOffset = 3;
            }
            else if ((bytesRead >= 2 && ((readBuf[0] == 0xFF && readBuf[1] == 0xFE) || (readBuf[0] == 0xFE && readBuf[1] == 0xFF)))
                || (bytesRead >= 4 && readBuf[0] == 0x00 && readBuf[1] == 0x00 && readBuf[2] == 0xFE && readBuf[3] == 0xFF))
            {
                // Non-UTF-8 BOM (UTF-16/UTF-32): fall back to StreamReader BOM detection.
                return false;
            }

            bool firstChunk = true;

            while (bytesRead > 0)
            {
                var chunk = readBuf.AsSpan(firstChunk ? startOffset : 0, bytesRead - (firstChunk ? startOffset : 0));
                firstChunk = false;

                // Any quote byte falls back to full RFC-4180 multi-line/escaped CSV validator.
                if (chunk.IndexOf((byte)'"') >= 0)
                {
                    return false;
                }

                int pos = eol.ConsumePendingCr(chunk, lineNum);
                if (eol.Failed)
                {
                    return false;
                }

                while (pos < chunk.Length)
                {
                    int nlOffset = chunk.Slice(pos).IndexOfAny((byte)'\r', (byte)'\n');
                    if (nlOffset < 0)
                    {
                        AppendToByteLineBuffer(ref lineBuf, ref lineBufLen, chunk.Slice(pos));
                        break;
                    }

                    int nlPos = pos + nlOffset;
                    lineNum++;
                    var line = ExtractByteLineSpan(chunk, pos, nlOffset, ref lineBuf, ref lineBufLen);

                    if (!line.IsEmpty)
                    {
                        if (!System.Text.Unicode.Utf8.IsValid(line))
                        {
                            return false;
                        }

                        if (expectedCount < 0)
                        {
                            var headerLine = Encoding.UTF8.GetString(line);
                            var cols = headerLine.Split(',');
                            expectedCount = cols.Length;
                            int estRows = (int)Math.Clamp(fs.Length / 256, 1024, 65_536);
                            var plans = BuildColumnPlans(cols, state.Ids, estRows);
                            state.ColumnPlans = plans;
                            var list = new List<int>(2);
                            var setList = new List<SpanIdSet>(2);
                            for (int i = 0; i < plans.Length; i++)
                            {
                                if (plans[i].IsId && plans[i].SeenIds is not null)
                                {
                                    list.Add(i);
                                    setList.Add(plans[i].SeenIds!);
                                }
                            }

                            idCols = list.ToArray();
                            idSets = setList.ToArray();
                        }
                        else if (!ValidateSimpleCsvLine(line, expectedCount, idCols!, idSets!))
                        {
                            return false;
                        }
                    }

                    pos = eol.AdvanceNewline(chunk, nlPos, lineNum);
                    if (eol.Failed)
                    {
                        return false;
                    }
                }

                bytesRead = fs.Read(readBuf, 0, readBuf.Length);
            }

            eol.Complete(lineNum);
            if (eol.Failed)
            {
                return false;
            }

            if (lineBufLen > 0)
            {
                var tail = lineBuf.AsSpan(0, lineBufLen);
                if (expectedCount < 0 || !System.Text.Unicode.Utf8.IsValid(tail) || !ValidateSimpleCsvLine(tail, expectedCount, idCols!, idSets!))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuf);
            if (lineBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(lineBuf);
            }
        }
    }

    private static bool ValidateSimpleCsvLine(ReadOnlySpan<byte> line, int expectedCount, int[] idCols, SpanIdSet[] idSets)
    {
        int col = 0;
        int start = 0;
        int idPos = 0;
        int nextIdCol = idCols.Length > 0 ? idCols[0] : -1;

        while (true)
        {
            int rel = line.Slice(start).IndexOf((byte)',');
            int fieldLen = rel >= 0 ? rel : (line.Length - start);

            if (col == nextIdCol)
            {
                if (fieldLen > 0 && !idSets[idPos].AddUtf8(line.Slice(start, fieldLen)))
                {
                    return false;
                }

                idPos++;
                nextIdCol = idPos < idCols.Length ? idCols[idPos] : -1;
            }

            col++;
            if (rel < 0)
            {
                return col == expectedCount;
            }

            start += rel + 1;
        }
    }

    private static void ProcessUtf8Chunk(
        ReadOnlySpan<byte> chunk,
        DelimitedValidationState state,
        byte colDelimByte,
        ReadOnlySpan<byte> quoteBytes,
        ref LineEndingTracker eol,
        ref byte[]? lineBuf,
        ref int lineBufLen)
    {
        int pos = eol.ConsumePendingCr(chunk, state.LineNumber);
        while (pos < chunk.Length)
        {
            int nlOffset = chunk.Slice(pos).IndexOfAny((byte)'\r', (byte)'\n');
            if (nlOffset < 0)
            {
                AppendToByteLineBuffer(ref lineBuf, ref lineBufLen, chunk.Slice(pos));
                break;
            }

            int nlPos = pos + nlOffset;
            state.LineNumber++;
            if (lineBufLen == 0)
            {
                if (nlOffset > 0)
                {
                    ProcessUtf8DelimitedLine(chunk.Slice(pos, nlOffset), state, colDelimByte, quoteBytes);
                }
            }
            else
            {
                AppendToByteLineBuffer(ref lineBuf, ref lineBufLen, chunk.Slice(pos, nlOffset));
                ProcessUtf8DelimitedLine(lineBuf.AsSpan(0, lineBufLen), state, colDelimByte, quoteBytes);
                lineBufLen = 0;
            }

            pos = eol.AdvanceNewline(chunk, nlPos, state.LineNumber);
        }
    }

    private static ReadOnlySpan<byte> ExtractByteLineSpan(ReadOnlySpan<byte> chunk, int pos, int nlOffset, ref byte[]? lineBuf, ref int lineBufLen)
    {
        if (lineBufLen == 0)
        {
            return chunk.Slice(pos, nlOffset);
        }

        AppendToByteLineBuffer(ref lineBuf, ref lineBufLen, chunk.Slice(pos, nlOffset));
        var line = lineBuf.AsSpan(0, lineBufLen);
        lineBufLen = 0;
        return line;
    }

    private static void AppendToByteLineBuffer(ref byte[]? lineBuf, ref int lineBufLen, ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length == 0)
        {
            return;
        }

        int needed = lineBufLen + chunk.Length;
        if (lineBuf is null)
        {
            lineBuf = ArrayPool<byte>.Shared.Rent(Math.Max(needed, 4096));
        }
        else if (needed > lineBuf.Length)
        {
            var grown = ArrayPool<byte>.Shared.Rent(Math.Max(needed, lineBuf.Length * 2));
            lineBuf.AsSpan(0, lineBufLen).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(lineBuf);
            lineBuf = grown;
        }

        chunk.CopyTo(lineBuf.AsSpan(lineBufLen));
        lineBufLen = needed;
    }

    private static void ProcessUtf8DelimitedLine(
        ReadOnlySpan<byte> lineBytes,
        DelimitedValidationState state,
        byte colDelimByte,
        ReadOnlySpan<byte> quoteBytes)
    {
        if (state.ColumnPlans is null)
        {
            var headerLine = Encoding.UTF8.GetString(lineBytes);
            var columns = DatLineParser.Parse(headerLine, state.ColumnDelimiter, state.QuoteDelimiter);
            state.ColumnPlans = BuildColumnPlans(columns, state.Ids, state.EstimatedRowCount);
            state.ActiveColumnIndices = BuildActiveColumnIndices(state.ColumnPlans, state.ExpectedPathSet is not null);
            return;
        }

        var plans = state.ColumnPlans;
        int expectedCount = plans.Length;
        Span<int> colStarts = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];
        Span<int> colLengths = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];

        if (!TryScanSimpleQuotedUtf8Line(lineBytes, colDelimByte, quoteBytes, expectedCount, colStarts, colLengths, out int fieldCount))
        {
            // Fallback for unquoted fields, escaped quotes, or edge cases: decode only this line.
            char[] rented = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(lineBytes.Length));
            try
            {
                int charLen = Encoding.UTF8.GetChars(lineBytes, rented);
                ValidateDelimitedLine(rented.AsSpan(0, charLen), state);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }

            return;
        }

        if (fieldCount != expectedCount)
        {
            state.Result.Add(new ValidationFinding(
                ValidationSeverity.Error,
                "ColumnCount",
                $"Expected {expectedCount} columns, got {fieldCount} on line {state.LineNumber}",
                state.LoadFilePath,
                state.LineNumber));
            return;
        }

        ValidateUtf8ActiveFields(lineBytes, state, colStarts, colLengths);
    }

    private static bool TryScanSimpleQuotedUtf8Line(
        ReadOnlySpan<byte> span,
        byte colDelimByte,
        ReadOnlySpan<byte> quoteBytes,
        int expectedCount,
        Span<int> colStarts,
        Span<int> colLengths,
        out int fieldCount)
    {
        int qLen = quoteBytes.Length;
        byte q0 = quoteBytes[0];
        byte q1 = qLen == 2 ? quoteBytes[1] : (byte)0;
        int len = span.Length;
        int pos = 0;
        int count = 0;

        while (true)
        {
            if (pos + qLen > len || span[pos] != q0 || (qLen == 2 && span[pos + 1] != q1) || (qLen > 2 && !span.Slice(pos, qLen).SequenceEqual(quoteBytes)))
            {
                fieldCount = 0;
                return false;
            }

            int contentStart = pos + qLen;
            int relClose;
            if (qLen == 1)
            {
                relClose = span.Slice(contentStart).IndexOf(q0);
            }
            else if (qLen == 2)
            {
                relClose = FindTwoByteQuote(span.Slice(contentStart), q0, q1);
            }
            else
            {
                relClose = span.Slice(contentStart).IndexOf(quoteBytes);
            }

            if (relClose < 0)
            {
                fieldCount = 0;
                return false;
            }

            int afterClose = contentStart + relClose + qLen;
            if (afterClose < len && span[afterClose] != colDelimByte)
            {
                fieldCount = 0;
                return false;
            }

            if (count < expectedCount)
            {
                colStarts[count] = contentStart;
                colLengths[count] = relClose;
            }

            count++;
            if (afterClose >= len)
            {
                fieldCount = count;
                return true;
            }

            pos = afterClose + 1;
        }
    }

    private static int FindTwoByteQuote(ReadOnlySpan<byte> slice, byte q0, byte q1)
    {
        int offset = 0;
        while (offset < slice.Length)
        {
            int rel = slice.Slice(offset).IndexOf(q0);
            if (rel < 0)
            {
                return -1;
            }

            int idx = offset + rel;
            if (idx + 1 < slice.Length && slice[idx + 1] == q1)
            {
                return idx;
            }

            offset = idx + 1;
        }

        return -1;
    }

    private static void ValidateUtf8ActiveFields(
        ReadOnlySpan<byte> lineBytes,
        DelimitedValidationState state,
        ReadOnlySpan<int> colStarts,
        ReadOnlySpan<int> colLengths)
    {
        var plans = state.ColumnPlans!;
        var activeIndices = state.ActiveColumnIndices!;
        if (activeIndices.Length == 0)
        {
            return;
        }

        bool checkPathsGlobal = state.ExpectedPathSet is not null;
        Span<char> charScratch = stackalloc char[256];

        for (int a = 0; a < activeIndices.Length; a++)
        {
            int colIdx = activeIndices[a];
            ref readonly var plan = ref plans[colIdx];
            int fieldLen = colLengths[colIdx];
            if (fieldLen == 0)
            {
                continue;
            }

            var valueBytes = lineBytes.Slice(colStarts[colIdx], fieldLen);
            if (plan.IsId)
            {
                if (!plan.SeenIds!.AddUtf8(valueBytes))
                {
                    state.Result.Add(new ValidationFinding(ValidationSeverity.Error, "UniqueId", $"Duplicate {plan.OriginalName}: '{Encoding.UTF8.GetString(valueBytes)}'", state.LoadFilePath, state.LineNumber));
                }

                if (state.Bates is not null && plan.IsBates)
                {
                    long? prev = state.PreviousBates;
                    ValidateBates(Encoding.UTF8.GetString(valueBytes), state.Bates, ref prev, state.LoadFilePath, state.LineNumber, state.Result);
                    state.PreviousBates = prev;
                }
            }

            if (checkPathsGlobal && plan.IsPath)
            {
                if (fieldLen <= charScratch.Length)
                {
                    int cLen = Encoding.UTF8.GetChars(valueBytes, charScratch);
                    var valueSpan = charScratch.Slice(0, cLen);
                    if (!valueSpan.Contains('\\') && state.ExpectedPathSet!.GetAlternateLookup<ReadOnlySpan<char>>().Contains(valueSpan))
                    {
                        continue;
                    }

                    HashSet<string>? sidecarSet = state.ExpectedSidecarSet;
                    ValidatePath(valueSpan.ToString(), state.ExpectedPathSet!, ref sidecarSet, state.LoadFilePath, state.LineNumber, state.Result);
                    state.ExpectedSidecarSet = sidecarSet;
                }
                else
                {
                    var pathStr = Encoding.UTF8.GetString(valueBytes);
                    HashSet<string>? sidecarSet = state.ExpectedSidecarSet;
                    ValidatePath(pathStr, state.ExpectedPathSet!, ref sidecarSet, state.LoadFilePath, state.LineNumber, state.Result);
                    state.ExpectedSidecarSet = sidecarSet;
                }
            }
        }
    }

    private static void ProcessFileChunk(
        ReadOnlySpan<char> chunk,
        DelimitedValidationState state,
        ref LineEndingTracker eol,
        ref char[]? lineBuf,
        ref int lineBufLen)
    {
        int pos = eol.ConsumePendingCr(chunk, state.LineNumber);
        while (pos < chunk.Length)
        {
            int nlOffset = chunk.Slice(pos).IndexOfAny('\r', '\n');
            if (nlOffset < 0)
            {
                AppendToLineBuffer(ref lineBuf, ref lineBufLen, chunk.Slice(pos));
                break;
            }

            int nlPos = pos + nlOffset;
            state.LineNumber++;
            EmitBufferedLine(chunk.Slice(pos, nlOffset), state, ref lineBuf, ref lineBufLen);
            pos = eol.AdvanceNewline(chunk, nlPos, state.LineNumber);
        }
    }

    private static void EmitBufferedLine(
        ReadOnlySpan<char> segment,
        DelimitedValidationState state,
        ref char[]? lineBuf,
        ref int lineBufLen)
    {
        if (lineBufLen == 0)
        {
            if (segment.Length > 0)
            {
                ProcessDelimitedSpan(segment, state);
            }

            return;
        }

        AppendToLineBuffer(ref lineBuf, ref lineBufLen, segment);
        ProcessDelimitedSpan(lineBuf.AsSpan(0, lineBufLen), state);
        lineBufLen = 0;
    }

    private static void AppendToLineBuffer(ref char[]? lineBuf, ref int lineBufLen, ReadOnlySpan<char> chunk)
    {
        if (chunk.Length == 0)
        {
            return;
        }

        int needed = lineBufLen + chunk.Length;
        if (lineBuf is null)
        {
            lineBuf = ArrayPool<char>.Shared.Rent(Math.Max(needed, 4096));
        }
        else if (needed > lineBuf.Length)
        {
            var grown = ArrayPool<char>.Shared.Rent(Math.Max(needed, lineBuf.Length * 2));
            lineBuf.AsSpan(0, lineBufLen).CopyTo(grown);
            ArrayPool<char>.Shared.Return(lineBuf);
            lineBuf = grown;
        }

        chunk.CopyTo(lineBuf.AsSpan(lineBufLen));
        lineBufLen = needed;
    }

    private static void ProcessDelimitedSpan(ReadOnlySpan<char> lineSpan, DelimitedValidationState state)
    {
        if (state.ColumnPlans is null)
        {
            var columns = DatLineParser.Parse(lineSpan.ToString(), state.ColumnDelimiter, state.QuoteDelimiter);
            state.ColumnPlans = BuildColumnPlans(columns, state.Ids, state.EstimatedRowCount);
            state.ActiveColumnIndices = BuildActiveColumnIndices(state.ColumnPlans, state.ExpectedPathSet is not null);
            return;
        }

        ValidateDelimitedLine(lineSpan, state);
    }

    private static int[] BuildActiveColumnIndices(ColumnPlan[] plans, bool checkPaths)
    {
        var active = new List<int>(plans.Length);
        for (int i = 0; i < plans.Length; i++)
        {
            if (plans[i].IsId || (plans[i].IsPath && checkPaths))
            {
                active.Add(i);
            }
        }

        return active.ToArray();
    }

    private static ColumnPlan[] BuildColumnPlans(IReadOnlyList<string> columns, Dictionary<string, SpanIdSet> ids, int initialCapacity = 1024)
    {
        var plans = new ColumnPlan[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            var normalized = NormalizeColumn(columns[i]);
            bool isId = normalized is "CONTROLNUMBER" or "DOCID" or "BATESNUMBER" or "BATES";
            bool isBates = normalized is "BATESNUMBER" or "BATES";
            bool isPath = normalized is "FILEPATH" or "PATH" or "NATIVEPATH" or "TEXTPATH" or "IMAGEPATH";
            SpanIdSet? seen = null;
            if (isId && !ids.TryGetValue(normalized, out seen))
            {
                seen = new SpanIdSet(initialCapacity);
                ids[normalized] = seen;
            }

            plans[i] = new ColumnPlan
            {
                OriginalName = columns[i],
                IsId = isId,
                IsBates = isBates,
                IsPath = isPath,
                SeenIds = seen,
            };
        }

        return plans;
    }

    private static ValidationResult ValidateLines(
        IEnumerable<string> lines,
        string loadFilePath,
        string format,
        IReadOnlyList<string>? headerColumns,
        IEnumerable<string>? expectedPaths,
        BatesNumberConfig? bates,
        char columnDelimiter,
        char quoteDelimiter)
    {
        ArgumentNullException.ThrowIfNull(format);
        bool isCsv = format.Equals("csv", StringComparison.OrdinalIgnoreCase);
        bool isOpt = !isCsv && format.Equals("opt", StringComparison.OrdinalIgnoreCase);
        char effectiveDelim = isCsv ? ',' : columnDelimiter;
        char effectiveQuote = isCsv ? '"' : quoteDelimiter;
        var state = CreateState(loadFilePath, headerColumns, expectedPaths, bates, effectiveDelim, effectiveQuote);
        var csvRecord = new StringBuilder();

        foreach (var line in lines)
        {
            state.LineNumber++;
            if (!TryCompleteRecordLine(line, isCsv, csvRecord, out var record) || record.Length == 0)
            {
                continue;
            }

            if (isOpt)
            {
                ValidateOptLine(record, loadFilePath, state.LineNumber, state.Result);
            }
            else
            {
                ProcessDelimitedSpan(record.AsSpan(), state);
            }
        }

        if (isCsv && csvRecord.Length > 0)
        {
            state.Result.Add(new ValidationFinding(
                ValidationSeverity.Error,
                "MalformedCsv",
                "Unclosed quote at the end of the CSV file.",
                loadFilePath,
                state.LineNumber));
        }

        return state.Result;
    }

    private static bool TryCompleteRecordLine(string line, bool isCsv, StringBuilder csvRecord, out string record)
    {
        if (!isCsv)
        {
            record = line;
            return true;
        }

        if (csvRecord.Length > 0)
        {
            csvRecord.Append('\n');
        }

        csvRecord.Append(line);
        if (HasOpenCsvQuote(csvRecord))
        {
            record = string.Empty;
            return false;
        }

        record = csvRecord.ToString();
        csvRecord.Clear();
        return true;
    }

    private static void ValidateDelimitedLine(ReadOnlySpan<char> span, DelimitedValidationState state)
    {
        var plans = state.ColumnPlans!;
        int expectedCount = plans.Length;
        Span<int> colStarts = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];
        Span<int> colLengths = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];

        int fieldCount = ScanDelimitedFields(span, state, colStarts, colLengths, out bool anyComplex);
        if (fieldCount != expectedCount)
        {
            state.Result.Add(new ValidationFinding(
                ValidationSeverity.Error,
                "ColumnCount",
                $"Expected {expectedCount} columns, got {fieldCount} on line {state.LineNumber}",
                state.LoadFilePath,
                state.LineNumber));
            return;
        }

        ValidateScannedFields(span, state, colStarts, colLengths, anyComplex);
    }

    private static int ScanDelimitedFields(
        ReadOnlySpan<char> span,
        DelimitedValidationState state,
        Span<int> colStarts,
        Span<int> colLengths,
        out bool anyComplex)
    {
        var plans = state.ColumnPlans!;
        int expectedCount = plans.Length;
        int fieldIndex = 0;
        int i = 0;
        anyComplex = false;

        while (true)
        {
            if (DatLineParser.TryScanSimpleQuotedField(
                span, i, state.ColumnDelimiter, state.QuoteDelimiter,
                out int start, out int length, out int nextIndex))
            {
                if (fieldIndex < expectedCount)
                {
                    colStarts[fieldIndex] = start;
                    colLengths[fieldIndex] = length;
                }

                fieldIndex++;
                if (nextIndex < 0)
                {
                    break;
                }

                i = nextIndex;
                continue;
            }

            int fieldStart = i;
            bool simpleUnquoted = DatLineParser.ScanFallbackField(span, ref i, state.ColumnDelimiter, state.QuoteDelimiter);
            if (fieldIndex < expectedCount)
            {
                RecordFallbackField(plans[fieldIndex], state.ExpectedPathSet is not null, fieldStart, i, simpleUnquoted, fieldIndex, colStarts, colLengths, ref anyComplex);
            }

            fieldIndex++;
            if (i >= span.Length)
            {
                break;
            }

            i++;
        }

        return fieldIndex;
    }

    private static void RecordFallbackField(
        in ColumnPlan plan,
        bool checkPaths,
        int fieldStart,
        int fieldEnd,
        bool simpleUnquoted,
        int fieldIndex,
        Span<int> colStarts,
        Span<int> colLengths,
        ref bool anyComplex)
    {
        colStarts[fieldIndex] = fieldStart;
        if (simpleUnquoted)
        {
            colLengths[fieldIndex] = fieldEnd - fieldStart;
            return;
        }

        colLengths[fieldIndex] = -1;
        if (plan.IsId || (plan.IsPath && checkPaths))
        {
            anyComplex = true;
        }
    }

    private static void ValidateScannedFields(
        ReadOnlySpan<char> span,
        DelimitedValidationState state,
        ReadOnlySpan<int> colStarts,
        ReadOnlySpan<int> colLengths,
        bool anyComplex)
    {
        var plans = state.ColumnPlans!;
        var activeIndices = state.ActiveColumnIndices!;
        if (activeIndices.Length == 0)
        {
            return;
        }

        List<string>? fallbackFields = anyComplex
            ? DatLineParser.Parse(span.ToString(), state.ColumnDelimiter, state.QuoteDelimiter)
            : null;

        for (int a = 0; a < activeIndices.Length; a++)
        {
            int colIdx = activeIndices[a];
            ref readonly var plan = ref plans[colIdx];
            int fieldLen = colLengths[colIdx];
            if (fieldLen == 0)
            {
                continue;
            }

            ReadOnlySpan<char> valueSpan = fieldLen > 0
                ? span.Slice(colStarts[colIdx], fieldLen)
                : fallbackFields![colIdx].AsSpan();
            if (valueSpan.Length == 0)
            {
                continue;
            }

            ValidateFieldSpan(in plan, valueSpan, plan.IsPath && state.ExpectedPathSet is not null, state);
        }
    }

    private static void ValidateFieldSpan(
        in ColumnPlan plan,
        ReadOnlySpan<char> valueSpan,
        bool checkPath,
        DelimitedValidationState state)
    {
        if (plan.IsId)
        {
            if (!plan.SeenIds!.Add(valueSpan))
            {
                state.Result.Add(new ValidationFinding(ValidationSeverity.Error, "UniqueId", $"Duplicate {plan.OriginalName}: '{valueSpan.ToString()}'", state.LoadFilePath, state.LineNumber));
            }

            if (state.Bates is not null && plan.IsBates)
            {
                long? prev = state.PreviousBates;
                ValidateBates(valueSpan.ToString(), state.Bates, ref prev, state.LoadFilePath, state.LineNumber, state.Result);
                state.PreviousBates = prev;
            }
        }

        if (checkPath)
        {
            if (!valueSpan.Contains('\\') && state.ExpectedPathSet!.GetAlternateLookup<ReadOnlySpan<char>>().Contains(valueSpan))
            {
                return;
            }

            HashSet<string>? sidecarSet = state.ExpectedSidecarSet;
            ValidatePath(valueSpan.ToString(), state.ExpectedPathSet!, ref sidecarSet, state.LoadFilePath, state.LineNumber, state.Result);
            state.ExpectedSidecarSet = sidecarSet;
        }
    }

    private static bool HasOpenCsvQuote(StringBuilder record)
    {
        bool quoted = false;
        for (int i = 0; i < record.Length; i++)
        {
            if (record[i] != '"')
                continue;

            if (quoted && i + 1 < record.Length && record[i + 1] == '"')
            {
                i++;
                continue;
            }

            quoted = !quoted;
        }

        return quoted;
    }

    private static IEnumerable<string> ReadLines(TextReader reader)
    {
        string? line;
        while ((line = reader.ReadLine()) is not null)
            yield return line;
    }

    private static void ValidatePath(string value, HashSet<string> expectedPathSet, ref HashSet<string>? expectedSidecarSet, string loadFilePath, long lineNumber, ValidationResult result)
    {
        var normalized = value.Contains('\\', StringComparison.Ordinal) ? value.Replace('\\', '/') : value;
        if (expectedPathSet.Contains(normalized))
            return;

        expectedSidecarSet ??= BuildSidecarSet(expectedPathSet);
        if (expectedSidecarSet.Contains(GetSidecarKey(normalized)))
            return;

        result.Add(new ValidationFinding(
            ValidationSeverity.Error,
            "PathReconciliation",
            $"Load file path '{value}' does not resolve to any archive entry or sidecar file.",
            loadFilePath,
            lineNumber));
    }

    private static HashSet<string> BuildSidecarSet(HashSet<string> expectedPathSet)
    {
        var set = new HashSet<string>(expectedPathSet.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var path in expectedPathSet)
        {
            set.Add(GetSidecarKey(path));
        }

        return set;
    }

    private static string GetSidecarKey(string path)
        => $"{Path.GetDirectoryName(path)?.Replace('\\', '/') ?? string.Empty}|{Path.GetFileNameWithoutExtension(path)}";

    private static void ValidateBates(string value, BatesNumberConfig bates, ref long? previousBates, string loadFilePath, long lineNumber, ValidationResult result)
    {
        long current = 0;
        if (!value.StartsWith(bates.Prefix, StringComparison.Ordinal) ||
            !long.TryParse(value.AsSpan(bates.Prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out current))
            return;

        if (previousBates.HasValue && current != previousBates.Value + bates.Increment)
        {
            var expected = bates.Prefix + (previousBates.Value + bates.Increment).ToString($"D{bates.Digits}", System.Globalization.CultureInfo.InvariantCulture);
            result.Add(new ValidationFinding(ValidationSeverity.Error, "BatesContinuity", $"Expected Bates number {expected}, got '{value}'", loadFilePath, lineNumber));
        }

        previousBates = current;
    }

    private static void ValidateOptLine(string line, string loadFilePath, long lineNumber, ValidationResult result)
    {
        int count = line.AsSpan().Count(',') + 1;
        if (count != 7)
            result.Add(new ValidationFinding(ValidationSeverity.Error, "OptBoundary", $"OPT line {lineNumber} has {count} columns, expected 7", loadFilePath, lineNumber));
    }

    private static string NormalizeColumn(string column)
    {
        if (column.Length == 0)
        {
            return string.Empty;
        }

        Span<char> buf = column.Length <= 128 ? stackalloc char[column.Length] : new char[column.Length];
        int len = 0;
        for (int i = 0; i < column.Length; i++)
        {
            char c = column[i];
            if (char.IsLetterOrDigit(c))
            {
                buf[len++] = char.ToUpperInvariant(c);
            }
        }

        return new string(buf[..len]);
    }

    public ValidationResult ValidateLineEndings(string loadFilePath, string expectedEol, Encoding? encoding = null)
    {
        var result = new ValidationResult();
        ValidateLineEndings(loadFilePath, expectedEol, encoding ?? Encoding.UTF8, result);
        return result;
    }

    private static void ValidateLineEndings(string loadFilePath, string expectedEol, Encoding encoding, ValidationResult result)
    {
        var eol = new LineEndingTracker(expectedEol);
        using var reader = new StreamReader(loadFilePath, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: PerformanceConstants.DefaultBufferSize);
        char[] buffer = ArrayPool<char>.Shared.Rent(PerformanceConstants.DefaultBufferSize);
        try
        {
            long lineNumber = 1;
            int charsRead = 0;
            while (!eol.Failed && (charsRead = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                var span = buffer.AsSpan(0, charsRead);
                int idx = eol.ConsumePendingCr(span, lineNumber);
                if (idx > 0 || (eol.Failed))
                {
                    lineNumber++;
                }

                while (!eol.Failed && idx < span.Length)
                {
                    int next = span.Slice(idx).IndexOfAny('\r', '\n');
                    if (next < 0)
                    {
                        break;
                    }

                    idx = eol.AdvanceNewline(span, idx + next, lineNumber);
                    if (!eol.PendingCr)
                    {
                        lineNumber++;
                    }
                }
            }

            eol.Complete(lineNumber);
            if (eol.Failed)
            {
                result.Add(new ValidationFinding(ValidationSeverity.Error, "LineEnding", $"Inconsistent line ending on or before line {eol.FailedLine}.", loadFilePath, eol.FailedLine));
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
