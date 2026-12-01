using System.Buffers;
using System.Text;
using Zipper.Config;

namespace Zipper.Validation;

public sealed class ValidatorRunner
{
    private readonly struct ColumnPlan
    {
        public string OriginalName { get; init; }
        public bool IsId { get; init; }
        public bool IsBates { get; init; }
        public bool IsPath { get; init; }
        public HashSet<string>? SeenIds { get; init; }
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

        // Single-pass buffered span reader for DAT / Concordance: validates lines and EOL in one read
        // with zero per-line string allocations.
        if (normalizedFormat != "csv" && normalizedFormat != "opt")
        {
            return ValidateDelimitedFileSinglePass(
                loadFilePath,
                headerColumns,
                expectedEol,
                expectedPaths,
                bates,
                enc,
                columnDelimiter,
                quoteDelimiter);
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

    private static ValidationResult ValidateDelimitedFileSinglePass(
        string loadFilePath,
        IReadOnlyList<string>? headerColumns,
        string? expectedEol,
        IEnumerable<string>? expectedPaths,
        BatesNumberConfig? bates,
        Encoding encoding,
        char columnDelimiter,
        char quoteDelimiter)
    {
        var result = new ValidationResult();
        var ids = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        ColumnPlan[]? columnPlans = headerColumns is not null ? BuildColumnPlans(headerColumns, ids) : null;
        var expectedPathSet = expectedPaths is null ? null : new HashSet<string>(expectedPaths, StringComparer.OrdinalIgnoreCase);
        HashSet<string>? expectedSidecarSet = null;
        long? previousBates = null;
        long lineNumber = 0;

        bool checkEol = !string.IsNullOrEmpty(expectedEol);
        bool expectCrLf = expectedEol == "\r\n";
        bool expectLf = expectedEol == "\n";
        bool expectCr = expectedEol == "\r";
        bool eolFailed = false;
        long eolFailedLine = 0;

        using var reader = new StreamReader(loadFilePath, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: PerformanceConstants.DefaultBufferSize);
        char[] readBuf = ArrayPool<char>.Shared.Rent(PerformanceConstants.DefaultBufferSize);
        char[]? lineBuf = null;
        int lineBufLen = 0;
        bool pendingCr = false;

        try
        {
            int charsRead;
            while ((charsRead = reader.Read(readBuf, 0, readBuf.Length)) > 0)
            {
                int pos = 0;
                if (pendingCr)
                {
                    pendingCr = false;
                    if (readBuf[0] == '\n')
                    {
                        pos = 1;
                        if (checkEol && !eolFailed && !expectCrLf)
                        {
                            eolFailed = true;
                            eolFailedLine = lineNumber;
                        }
                    }
                    else if (checkEol && !eolFailed && !expectCr)
                    {
                        eolFailed = true;
                        eolFailedLine = lineNumber;
                    }
                }

                while (pos < charsRead)
                {
                    int nlOffset = readBuf.AsSpan(pos, charsRead - pos).IndexOfAny('\r', '\n');
                    if (nlOffset < 0)
                    {
                        AppendToLineBuffer(ref lineBuf, ref lineBufLen, readBuf.AsSpan(pos, charsRead - pos));
                        pos = charsRead;
                        break;
                    }

                    int nlPos = pos + nlOffset;
                    lineNumber++;

                    ReadOnlySpan<char> lineSpan;
                    if (lineBufLen == 0)
                    {
                        lineSpan = readBuf.AsSpan(pos, nlOffset);
                    }
                    else
                    {
                        AppendToLineBuffer(ref lineBuf, ref lineBufLen, readBuf.AsSpan(pos, nlOffset));
                        lineSpan = lineBuf.AsSpan(0, lineBufLen);
                        lineBufLen = 0;
                    }

                    if (lineSpan.Length > 0)
                    {
                        ProcessDelimitedSpan(
                            lineSpan,
                            columnDelimiter,
                            quoteDelimiter,
                            ref columnPlans,
                            ids,
                            expectedPathSet,
                            ref expectedSidecarSet,
                            bates,
                            ref previousBates,
                            loadFilePath,
                            lineNumber,
                            result);
                    }

                    char nlChar = readBuf[nlPos];
                    if (nlChar == '\r')
                    {
                        if (nlPos + 1 < charsRead)
                        {
                            if (readBuf[nlPos + 1] == '\n')
                            {
                                if (checkEol && !eolFailed && !expectCrLf)
                                {
                                    eolFailed = true;
                                    eolFailedLine = lineNumber;
                                }

                                pos = nlPos + 2;
                            }
                            else
                            {
                                if (checkEol && !eolFailed && !expectCr)
                                {
                                    eolFailed = true;
                                    eolFailedLine = lineNumber;
                                }

                                pos = nlPos + 1;
                            }
                        }
                        else
                        {
                            pendingCr = true;
                            pos = charsRead;
                        }
                    }
                    else
                    {
                        if (checkEol && !eolFailed && !expectLf)
                        {
                            eolFailed = true;
                            eolFailedLine = lineNumber;
                        }

                        pos = nlPos + 1;
                    }
                }
            }

            if (pendingCr && checkEol && !eolFailed && !expectCr)
            {
                eolFailed = true;
                eolFailedLine = lineNumber;
            }

            if (lineBufLen > 0)
            {
                lineNumber++;
                ProcessDelimitedSpan(
                    lineBuf.AsSpan(0, lineBufLen),
                    columnDelimiter,
                    quoteDelimiter,
                    ref columnPlans,
                    ids,
                    expectedPathSet,
                    ref expectedSidecarSet,
                    bates,
                    ref previousBates,
                    loadFilePath,
                    lineNumber,
                    result);
            }

            if (eolFailed)
            {
                result.Add(new ValidationFinding(
                    ValidationSeverity.Error,
                    "LineEnding",
                    $"Inconsistent line ending on or before line {eolFailedLine}.",
                    loadFilePath,
                    eolFailedLine));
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

        return result;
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

    private static void ProcessDelimitedSpan(
        ReadOnlySpan<char> lineSpan,
        char colDelim,
        char quoteDelim,
        ref ColumnPlan[]? columnPlans,
        Dictionary<string, HashSet<string>> ids,
        HashSet<string>? expectedPathSet,
        ref HashSet<string>? expectedSidecarSet,
        BatesNumberConfig? bates,
        ref long? previousBates,
        string loadFilePath,
        long lineNumber,
        ValidationResult result)
    {
        if (columnPlans is null)
        {
            var columns = DatLineParser.Parse(lineSpan.ToString(), colDelim, quoteDelim);
            columnPlans = BuildColumnPlans(columns, ids);
            return;
        }

        ValidateDelimitedLine(
            lineSpan,
            colDelim,
            quoteDelim,
            columnPlans,
            expectedPathSet,
            ref expectedSidecarSet,
            bates,
            ref previousBates,
            loadFilePath,
            lineNumber,
            result);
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
            if (isId)
            {
                if (!ids.TryGetValue(normalized, out seen))
                {
                    seen = new HashSet<string>(StringComparer.Ordinal);
                    ids[normalized] = seen;
                }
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
        var result = new ValidationResult();
        var normalizedFormat = format.ToLowerInvariant();
        var columns = headerColumns;
        var ids = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        ColumnPlan[]? columnPlans = columns is not null ? BuildColumnPlans(columns, ids) : null;
        var expectedPathSet = expectedPaths is null ? null : new HashSet<string>(expectedPaths, StringComparer.OrdinalIgnoreCase);
        HashSet<string>? expectedSidecarSet = null;
        long? previousBates = null;
        long lineNumber = 0;
        var csvRecord = new StringBuilder();
        char effectiveDelim = normalizedFormat == "csv" ? ',' : columnDelimiter;
        char effectiveQuote = normalizedFormat == "csv" ? '"' : quoteDelimiter;

        foreach (var line in lines)
        {
            lineNumber++;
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
                ValidateOptLine(record, loadFilePath, lineNumber, result);
                continue;
            }

            if (columnPlans is null)
            {
                columns = DatLineParser.Parse(record, effectiveDelim, effectiveQuote);
                columnPlans = BuildColumnPlans(columns, ids);
                continue;
            }

            ValidateDelimitedLine(
                record.AsSpan(),
                effectiveDelim,
                effectiveQuote,
                columnPlans,
                expectedPathSet,
                ref expectedSidecarSet,
                bates,
                ref previousBates,
                loadFilePath,
                lineNumber,
                result);
        }

        if (normalizedFormat == "csv" && csvRecord.Length > 0)
        {
            result.Add(new ValidationFinding(
                ValidationSeverity.Error,
                "MalformedCsv",
                "Unclosed quote at the end of the CSV file.",
                loadFilePath,
                lineNumber));
        }

        return result;
    }

    private static void ValidateDelimitedLine(
        ReadOnlySpan<char> span,
        char colDelim,
        char quoteDelim,
        ColumnPlan[] plans,
        HashSet<string>? expectedPathSet,
        ref HashSet<string>? expectedSidecarSet,
        BatesNumberConfig? bates,
        ref long? previousBates,
        string loadFilePath,
        long lineNumber,
        ValidationResult result)
    {
        // Fast pass: count fields and capture only needed column values.
        // We must verify exact column count before recording ID/path findings (matches original behavior).
        int expectedCount = plans.Length;
        int len = span.Length;
        int fieldIndex = 0;
        int i = 0;

        Span<int> colStarts = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];
        Span<int> colLengths = expectedCount <= 64 ? stackalloc int[expectedCount] : new int[expectedCount];
        bool anyComplex = false;

        while (true)
        {
            bool needValue = fieldIndex < expectedCount && (plans[fieldIndex].IsId || (plans[fieldIndex].IsPath && expectedPathSet is not null));

            if (quoteDelim != '\0' && i < len && span[i] == quoteDelim)
            {
                int start = i + 1;
                int cur = start;
                bool hasEscaped = false;
                bool closed = false;

                while (cur < len)
                {
                    if (span[cur] == quoteDelim)
                    {
                        if (cur + 1 < len && span[cur + 1] == quoteDelim)
                        {
                            hasEscaped = true;
                            cur += 2;
                            continue;
                        }

                        closed = true;
                        break;
                    }

                    cur++;
                }

                if (closed && !hasEscaped && (cur + 1 == len || span[cur + 1] == colDelim))
                {
                    if (fieldIndex < expectedCount)
                    {
                        colStarts[fieldIndex] = start;
                        colLengths[fieldIndex] = cur - start;
                    }

                    fieldIndex++;
                    if (cur + 1 == len)
                    {
                        break;
                    }

                    i = cur + 2;
                    continue;
                }
            }

            // General scan for this field
            bool inQuotes = false;
            int fieldStart = i;
            bool simpleUnquoted = true;
            while (i < len)
            {
                char c = span[i];
                if (quoteDelim != '\0' && c == quoteDelim)
                {
                    simpleUnquoted = false;
                    if (inQuotes && i + 1 < len && span[i + 1] == quoteDelim)
                    {
                        i += 2;
                        continue;
                    }

                    inQuotes = !inQuotes;
                    i++;
                }
                else if (c == colDelim && !inQuotes)
                {
                    break;
                }
                else
                {
                    i++;
                }
            }

            if (fieldIndex < expectedCount)
            {
                if (simpleUnquoted)
                {
                    colStarts[fieldIndex] = fieldStart;
                    colLengths[fieldIndex] = i - fieldStart;
                }
                else
                {
                    colStarts[fieldIndex] = fieldStart;
                    colLengths[fieldIndex] = -1;
                    if (needValue)
                    {
                        anyComplex = true;
                    }
                }
            }

            fieldIndex++;
            if (i >= len)
            {
                break;
            }

            i++;
        }

        if (fieldIndex != expectedCount)
        {
            result.Add(new ValidationFinding(
                ValidationSeverity.Error,
                "ColumnCount",
                $"Expected {expectedCount} columns, got {fieldIndex} on line {lineNumber}",
                loadFilePath,
                lineNumber));
            return;
        }

        List<string>? fallbackFields = anyComplex ? DatLineParser.Parse(span.ToString(), colDelim, quoteDelim) : null;

        for (int colIdx = 0; colIdx < expectedCount; colIdx++)
        {
            ref readonly var plan = ref plans[colIdx];
            if (!plan.IsId && !(plan.IsPath && expectedPathSet is not null))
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

            if (plan.IsId)
            {
                if (!plan.SeenIds!.Add(value))
                {
                    result.Add(new ValidationFinding(ValidationSeverity.Error, "UniqueId", $"Duplicate {plan.OriginalName}: '{value}'", loadFilePath, lineNumber));
                }

                if (bates is not null && plan.IsBates)
                {
                    ValidateBates(value, bates, ref previousBates, loadFilePath, lineNumber, result);
                }
            }

            if (plan.IsPath && expectedPathSet is not null)
            {
                ValidatePath(value, expectedPathSet, ref expectedSidecarSet, loadFilePath, lineNumber, result);
            }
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
        bool expectCrLf = expectedEol == "\r\n";
        bool expectLf = expectedEol == "\n";
        bool expectCr = expectedEol == "\r";

        using var reader = new StreamReader(loadFilePath, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: PerformanceConstants.DefaultBufferSize);
        char[] buffer = ArrayPool<char>.Shared.Rent(PerformanceConstants.DefaultBufferSize);
        try
        {
            long lineNumber = 1;
            bool pendingCr = false;
            bool failed = false;
            int charsRead;

            while (!failed && (charsRead = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                var span = buffer.AsSpan(0, charsRead);
                int idx = 0;

                if (pendingCr)
                {
                    pendingCr = false;
                    if (span[0] == '\n')
                    {
                        idx = 1;
                        if (!expectCrLf)
                        {
                            failed = true;
                            break;
                        }
                    }
                    else if (!expectCr)
                    {
                        failed = true;
                        break;
                    }

                    lineNumber++;
                }

                while (idx < span.Length)
                {
                    int next = span.Slice(idx).IndexOfAny('\r', '\n');
                    if (next < 0)
                    {
                        break;
                    }

                    idx += next;
                    char c = span[idx];
                    if (c == '\r')
                    {
                        if (idx + 1 < span.Length)
                        {
                            if (span[idx + 1] == '\n')
                            {
                                if (!expectCrLf)
                                {
                                    failed = true;
                                    break;
                                }

                                idx += 2;
                            }
                            else
                            {
                                if (!expectCr)
                                {
                                    failed = true;
                                    break;
                                }

                                idx++;
                            }

                            lineNumber++;
                        }
                        else
                        {
                            pendingCr = true;
                            idx++;
                        }
                    }
                    else
                    {
                        if (!expectLf)
                        {
                            failed = true;
                            break;
                        }

                        lineNumber++;
                        idx++;
                    }
                }
            }

            if (!failed && pendingCr && !expectCr)
            {
                failed = true;
            }

            if (failed)
            {
                result.Add(new ValidationFinding(ValidationSeverity.Error, "LineEnding", $"Inconsistent line ending on or before line {lineNumber}.", loadFilePath, lineNumber));
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
