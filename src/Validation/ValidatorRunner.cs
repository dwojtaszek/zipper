using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Zipper.Config;

namespace Zipper.Validation;

public sealed class ValidatorRunner
{
    [StructLayout(LayoutKind.Auto)]
    private readonly struct ColumnPlan
    {
        public string OriginalName { get; init; }
        public bool IsId { get; init; }
        public bool IsBates { get; init; }
        public bool IsPath { get; init; }
        public HashSet<string>? SeenIds { get; init; }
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
        public required Dictionary<string, HashSet<string>> Ids { get; init; }
        public HashSet<string>? ExpectedPathSet { get; init; }
        public HashSet<string>? ExpectedSidecarSet { get; set; }
        public BatesNumberConfig? Bates { get; init; }
        public ColumnPlan[]? ColumnPlans { get; set; }
        public long? PreviousBates { get; set; }
        public long LineNumber { get; set; }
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
        var normalizedFormat = format.ToLowerInvariant();

        if (normalizedFormat != "csv" && normalizedFormat != "opt")
        {
            var state = CreateState(loadFilePath, headerColumns, expectedPaths, bates, columnDelimiter, quoteDelimiter);
            ValidateDelimitedFileSinglePass(state, expectedEol, enc);
            return state.Result;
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
        var ids = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        return new DelimitedValidationState
        {
            LoadFilePath = loadFilePath,
            ColumnDelimiter = columnDelimiter,
            QuoteDelimiter = quoteDelimiter,
            Result = new ValidationResult(),
            Ids = ids,
            ExpectedPathSet = expectedPaths is null ? null : new HashSet<string>(expectedPaths, StringComparer.OrdinalIgnoreCase),
            Bates = bates,
            ColumnPlans = headerColumns is not null ? BuildColumnPlans(headerColumns, ids) : null,
        };
    }

    private static void ValidateDelimitedFileSinglePass(
        DelimitedValidationState state,
        string? expectedEol,
        Encoding encoding)
    {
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
            state.ColumnPlans = BuildColumnPlans(columns, state.Ids);
            return;
        }

        ValidateDelimitedLine(lineSpan, state);
    }

    private static ColumnPlan[] BuildColumnPlans(IReadOnlyList<string> columns, Dictionary<string, HashSet<string>> ids)
    {
        var plans = new ColumnPlan[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            var normalized = NormalizeColumn(columns[i]);
            bool isId = normalized is "CONTROLNUMBER" or "DOCID" or "BATESNUMBER" or "BATES";
            bool isBates = normalized is "BATESNUMBER" or "BATES";
            bool isPath = normalized is "FILEPATH" or "PATH" or "NATIVEPATH" or "TEXTPATH" or "IMAGEPATH";
            HashSet<string>? seen = null;
            if (isId && !ids.TryGetValue(normalized, out seen))
            {
                seen = new HashSet<string>(StringComparer.Ordinal);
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
        var normalizedFormat = format.ToLowerInvariant();
        char effectiveDelim = normalizedFormat == "csv" ? ',' : columnDelimiter;
        char effectiveQuote = normalizedFormat == "csv" ? '"' : quoteDelimiter;
        var state = CreateState(loadFilePath, headerColumns, expectedPaths, bates, effectiveDelim, effectiveQuote);
        var csvRecord = new StringBuilder();

        foreach (var line in lines)
        {
            state.LineNumber++;
            var record = line;
            if (normalizedFormat == "csv")
            {
                if (csvRecord.Length > 0)
                    csvRecord.Append('\n');
                csvRecord.Append(line);
                if (HasOpenCsvQuote(csvRecord))
                    continue;
                record = csvRecord.ToString();
                csvRecord.Clear();
            }

            if (record.Length == 0)
                continue;

            if (normalizedFormat == "opt")
            {
                ValidateOptLine(record, loadFilePath, state.LineNumber, state.Result);
                continue;
            }

            ProcessDelimitedSpan(record.AsSpan(), state);
        }

        if (normalizedFormat == "csv" && csvRecord.Length > 0)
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
        List<string>? fallbackFields = anyComplex
            ? DatLineParser.Parse(span.ToString(), state.ColumnDelimiter, state.QuoteDelimiter)
            : null;

        for (int colIdx = 0; colIdx < plans.Length; colIdx++)
        {
            ref readonly var plan = ref plans[colIdx];
            bool checkPath = plan.IsPath && state.ExpectedPathSet is not null;
            if (!plan.IsId && !checkPath)
            {
                continue;
            }

            int fieldLen = colLengths[colIdx];
            if (fieldLen == 0)
            {
                continue;
            }

            string value = fieldLen > 0
                ? span.Slice(colStarts[colIdx], fieldLen).ToString()
                : fallbackFields![colIdx];
            if (value.Length == 0)
            {
                continue;
            }

            ValidateFieldValue(in plan, value, checkPath, state);
        }
    }

    private static void ValidateFieldValue(
        in ColumnPlan plan,
        string value,
        bool checkPath,
        DelimitedValidationState state)
    {
        if (plan.IsId)
        {
            if (!plan.SeenIds!.Add(value))
            {
                state.Result.Add(new ValidationFinding(ValidationSeverity.Error, "UniqueId", $"Duplicate {plan.OriginalName}: '{value}'", state.LoadFilePath, state.LineNumber));
            }

            if (state.Bates is not null && plan.IsBates)
            {
                long? prev = state.PreviousBates;
                ValidateBates(value, state.Bates, ref prev, state.LoadFilePath, state.LineNumber, state.Result);
                state.PreviousBates = prev;
            }
        }

        if (checkPath)
        {
            HashSet<string>? sidecarSet = state.ExpectedSidecarSet;
            ValidatePath(value, state.ExpectedPathSet!, ref sidecarSet, state.LoadFilePath, state.LineNumber, state.Result);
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
        => new string(column.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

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
            int charsRead;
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
