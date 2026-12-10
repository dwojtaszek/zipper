using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Zipper.Validation;

/// <summary>
/// Verifies a Chaos run's produced Load File against its schema-versioned expectation sidecar.
/// The sidecar records, per anomaly, the expected consumer outcome class plus the invariants that
/// must still hold: the produced record count and that every remaining record parses cleanly.
/// This is the local dogfood consumer; downstream pipelines can apply the same oracle.
/// </summary>
public sealed class ChaosExpectationValidator
{
    private const string Category = "ChaosExpectation";
    private const string AuditSuffix = "_properties.json";
    private const string SidecarSuffix = "_chaos_expectations.json";

    /// <summary>
    /// Validates a Load File against its Chaos expectation sidecar.
    /// </summary>
    /// <param name="loadFilePath">The produced Load File.</param>
    /// <param name="sidecarPath">The expectation sidecar next to the Audit File.</param>
    /// <param name="request">The generation request (delimiter and encoding configuration).</param>
    /// <returns>Findings; any error means the sidecar did not validate against the produced output.</returns>
    public ValidationResult Validate(string loadFilePath, string sidecarPath, FileGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(loadFilePath);
        ArgumentNullException.ThrowIfNull(sidecarPath);
        ArgumentNullException.ThrowIfNull(request);

        var result = new ValidationResult();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(sidecarPath));
        }
        catch (JsonException exception)
        {
            result.Add(new ValidationFinding(ValidationSeverity.Error, Category, $"Expectation sidecar is not valid JSON: {exception.Message}", sidecarPath));
            return result;
        }

        using (document)
        {
            try
            {
                ValidateDocument(document.RootElement, loadFilePath, sidecarPath, request, result);
            }
            catch (InvalidOperationException)
            {
                // A syntactically valid sidecar with wrong-typed fields (a numeric errorType, for
                // example) must become a finding instead of aborting generation.
                AddError(result, sidecarPath, "Expectation sidecar contains a field with an unexpected JSON type.");
            }
        }

        return result;
    }

    private static void ValidateDocument(
        JsonElement root,
        string loadFilePath,
        string sidecarPath,
        FileGenerationRequest request,
        ValidationResult result)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            AddError(result, sidecarPath, "Expectation sidecar root must be a JSON object.");
            return;
        }

        if (!root.TryGetProperty("schemaVersion", out var schemaElement)
            || !schemaElement.TryGetInt32(out int schemaVersion)
            || schemaVersion != 1)
        {
            AddError(result, sidecarPath, "Expectation sidecar schemaVersion must be 1.");
        }

        string loadFile = root.TryGetProperty("loadFile", out var loadFileElement) ? loadFileElement.GetString() ?? string.Empty : string.Empty;
        if (!string.Equals(loadFile, Path.GetFileName(loadFilePath), StringComparison.Ordinal))
        {
            AddError(result, sidecarPath, $"Expectation sidecar loadFile '{loadFile}' does not match produced Load File '{Path.GetFileName(loadFilePath)}'.");
        }

        if (!TryParseFormat(root, out var format))
        {
            AddError(result, sidecarPath, "Expectation sidecar loadFileFormat is missing or unknown.");
            return;
        }

        if (!root.TryGetProperty("anomalies", out var anomaliesElement) || anomaliesElement.ValueKind != JsonValueKind.Array)
        {
            AddError(result, sidecarPath, "Expectation sidecar anomalies must be an array.");
            return;
        }

        var anomalies = new List<SidecarAnomaly>();
        foreach (var element in anomaliesElement.EnumerateArray())
        {
            var anomaly = ReadAnomaly(element, sidecarPath, result);
            if (anomaly is not null)
            {
                anomalies.Add(anomaly);
            }
        }

        if (!root.TryGetProperty("totalAnomalies", out var totalElement)
            || !totalElement.TryGetInt32(out int totalAnomalies)
            || totalAnomalies != anomaliesElement.GetArrayLength())
        {
            AddError(result, sidecarPath, "Expectation sidecar totalAnomalies must equal the anomalies array length.");
        }

        if (!TryReadInvariants(root, out long expectedDataRecords, out bool remainingRecordsParseCleanly))
        {
            AddError(result, sidecarPath, "Expectation sidecar invariants.expectedDataRecords is missing or invalid.");
            return;
        }

        ValidateAgainstAudit(sidecarPath, anomalies, anomaliesElement.GetArrayLength(), result);

        if (format == LoadFileFormat.EdrmXml)
        {
            ValidateProducedXml(loadFilePath, expectedDataRecords, result);
            return;
        }

        if (format is LoadFileFormat.Dat or LoadFileFormat.Opt or LoadFileFormat.Csv or LoadFileFormat.Concordance)
        {
            var loadFileAnomalies = anomalies.Where(a =>
                !ChaosAnomalyTypes.IsEmail(a.ErrorType) && !ChaosAnomalyTypes.IsTiff(a.ErrorType)
                && (string.IsNullOrEmpty(a.File) || string.Equals(a.File, Path.GetFileName(loadFilePath), StringComparison.Ordinal))).ToArray();
            ValidateProducedRows(loadFilePath, format, request, expectedDataRecords, remainingRecordsParseCleanly, loadFileAnomalies, result);
        }
    }

    private static SidecarAnomaly? ReadAnomaly(JsonElement element, string sidecarPath, ValidationResult result)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            AddError(result, sidecarPath, "Expectation sidecar anomaly entries must be objects.");
            return null;
        }

        string errorType = element.TryGetProperty("errorType", out var errorTypeElement) ? errorTypeElement.GetString() ?? string.Empty : string.Empty;
        string outcomeClass = element.TryGetProperty("outcomeClass", out var outcomeElement) ? outcomeElement.GetString() ?? string.Empty : string.Empty;
        string lineNumber = element.TryGetProperty("lineNumber", out var lineElement) ? lineElement.GetString() ?? string.Empty : string.Empty;
        string recordId = element.TryGetProperty("recordID", out var recordElement) ? recordElement.GetString() ?? string.Empty : string.Empty;

        if (!ChaosOutcomeClasses.All.Contains(outcomeClass, StringComparer.Ordinal))
        {
            AddError(result, sidecarPath, $"Anomaly '{errorType}' records unknown outcome class '{outcomeClass}'.");
        }

        string? file = element.TryGetProperty("file", out var fileElement) ? fileElement.GetString() : null;
        string? location = null;
        if (element.TryGetProperty("location", out var locationElement)
            && locationElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            AddError(result, sidecarPath, "Expectation sidecar anomaly location must be a string or null.");
        }
        else if (locationElement.ValueKind == JsonValueKind.String)
        {
            location = locationElement.GetString();
        }
        return new SidecarAnomaly(errorType, outcomeClass, lineNumber, recordId, file, location);
    }

    private static bool TryParseFormat(JsonElement root, out LoadFileFormat format)
    {
        format = LoadFileFormat.Dat;
        if (!root.TryGetProperty("loadFileFormat", out var formatElement))
        {
            return false;
        }

        switch (formatElement.GetString())
        {
            case "dat":
                format = LoadFileFormat.Dat;
                return true;
            case "opt":
                format = LoadFileFormat.Opt;
                return true;
            case "csv":
                format = LoadFileFormat.Csv;
                return true;
            case "concordance":
                format = LoadFileFormat.Concordance;
                return true;
            case "edrmxml":
                format = LoadFileFormat.EdrmXml;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadInvariants(JsonElement root, out long expectedDataRecords, out bool remainingRecordsParseCleanly)
    {
        expectedDataRecords = 0;
        remainingRecordsParseCleanly = true;
        if (!root.TryGetProperty("invariants", out var invariants)
            || invariants.ValueKind != JsonValueKind.Object
            || !invariants.TryGetProperty("expectedDataRecords", out var expectedElement)
            || !expectedElement.TryGetInt64(out expectedDataRecords)
            || expectedDataRecords < 0)
        {
            return false;
        }

        if (invariants.TryGetProperty("remainingRecordsParseCleanly", out var remainingElement))
        {
            remainingRecordsParseCleanly = remainingElement.ValueKind != JsonValueKind.False;
        }

        return true;
    }

    /// <summary>
    /// Cross-checks the sidecar against the produced Audit File so a sidecar cannot drift from the run that produced it.
    /// </summary>
    private static void ValidateAgainstAudit(string sidecarPath, IReadOnlyList<SidecarAnomaly> anomalies, int sidecarCount, ValidationResult result)
    {
        if (!sidecarPath.EndsWith(SidecarSuffix, StringComparison.Ordinal))
        {
            return;
        }

        string auditPath = string.Concat(sidecarPath.AsSpan(0, sidecarPath.Length - SidecarSuffix.Length), AuditSuffix);
        if (!File.Exists(auditPath))
        {
            return;
        }

        JsonDocument auditDocument;
        try
        {
            auditDocument = JsonDocument.Parse(File.ReadAllText(auditPath));
        }
        catch (JsonException exception)
        {
            AddError(result, auditPath, $"Audit File is not valid JSON: {exception.Message}");
            return;
        }

        using (auditDocument)
        {
            var root = auditDocument.RootElement;
            if (!root.TryGetProperty("chaosMode", out var chaosMode) || chaosMode.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            int auditCount = chaosMode.TryGetProperty("totalAnomalies", out var totalElement) && totalElement.TryGetInt32(out int total)
                ? total
                : 0;
            if (auditCount != sidecarCount)
            {
                AddError(result, auditPath, $"Expectation sidecar lists {sidecarCount} anomalies but the Audit File records {auditCount}.");
            }

            if (!chaosMode.TryGetProperty("injectedAnomalies", out var injected) || injected.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var missing = FindFirstUnmatchedAnomaly(anomalies, injected);
            if (missing is not null)
            {
                AddError(result, auditPath, $"Expectation sidecar anomaly '{missing.ErrorType}' on record '{missing.RecordId}' is not recorded in the produced Audit File.");
            }
        }
    }

    private static SidecarAnomaly? FindFirstUnmatchedAnomaly(IReadOnlyList<SidecarAnomaly> anomalies, JsonElement injected)
    {
        if (anomalies.Count == 0)
        {
            return null;
        }

        var index = AuditAnomalyIndex.Build(anomalies);
        var entries = new List<AuditAnomaly>();
        int remaining = anomalies.Count;
        foreach (var element in injected.EnumerateArray())
        {
            if (remaining == 0)
            {
                break;
            }

            var entry = AuditAnomaly.From(element);
            entries.Add(entry);
            if (index.TryConsume(entry))
            {
                remaining--;
            }
        }

        if (remaining == 0)
        {
            return null;
        }

        // The specific-first fast path is optimal unless file-only and location-only scopes
        // compete for the same both-specified entries. Confirm an impossible assignment
        // before failing in that case; generator-produced sidecars never carry a location
        // without a file, so this slower path stays off the normal audit-check path.
        return index.HasPartialScopeOverlap
            ? FindFirstUnassignedAnomaly(anomalies, entries)
            : anomalies[index.GetFirstRemainingIndex()];
    }

    private static SidecarAnomaly? FindFirstUnassignedAnomaly(
        IReadOnlyList<SidecarAnomaly> anomalies,
        IReadOnlyList<AuditAnomaly> entries)
    {
        if (anomalies.Count > entries.Count)
        {
            return anomalies[0];
        }

        var entriesByKey = new Dictionary<(string ErrorType, string LineNumber, string RecordId), List<int>>();
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var key = (entry.ErrorType, entry.LineNumber, entry.RecordId);
            if (!entriesByKey.TryGetValue(key, out var candidates))
            {
                candidates = new List<int>();
                entriesByKey[key] = candidates;
            }

            candidates.Add(i);
        }

        var owners = new int[entries.Count];
        Array.Fill(owners, -1);
        for (int i = 0; i < anomalies.Count; i++)
        {
            if (!TryAssignAnomaly(i, anomalies, entries, entriesByKey, owners, new HashSet<int>()))
            {
                return anomalies[i];
            }
        }

        return null;
    }

    private static bool TryAssignAnomaly(
        int anomalyIndex,
        IReadOnlyList<SidecarAnomaly> anomalies,
        IReadOnlyList<AuditAnomaly> entries,
        Dictionary<(string ErrorType, string LineNumber, string RecordId), List<int>> entriesByKey,
        int[] owners,
        HashSet<int> visitedEntries)
    {
        var anomaly = anomalies[anomalyIndex];
        if (!entriesByKey.TryGetValue((anomaly.ErrorType, anomaly.LineNumber, anomaly.RecordId), out var candidates))
        {
            return false;
        }

        foreach (int entryIndex in candidates)
        {
            if (!IsMatch(anomaly, entries[entryIndex]) || !visitedEntries.Add(entryIndex))
            {
                continue;
            }

            if (owners[entryIndex] < 0
                || TryAssignAnomaly(owners[entryIndex], anomalies, entries, entriesByKey, owners, visitedEntries))
            {
                owners[entryIndex] = anomalyIndex;
                return true;
            }
        }

        return false;
    }

    private static bool IsMatch(SidecarAnomaly anomaly, AuditAnomaly entry) =>
        string.Equals(anomaly.ErrorType, entry.ErrorType, StringComparison.Ordinal)
        && string.Equals(anomaly.LineNumber, entry.LineNumber, StringComparison.Ordinal)
        && string.Equals(anomaly.RecordId, entry.RecordId, StringComparison.Ordinal)
        && (anomaly.File is null || string.Equals(anomaly.File, entry.File, StringComparison.Ordinal))
        && (anomaly.Location is null || string.Equals(anomaly.Location, entry.Location, StringComparison.Ordinal));

    private static void ValidateProducedRows(
        string loadFilePath,
        LoadFileFormat format,
        FileGenerationRequest request,
        long expectedDataRecords,
        bool remainingRecordsParseCleanly,
        IReadOnlyList<SidecarAnomaly> anomalies,
        ValidationResult result)
    {
        if (!File.Exists(loadFilePath))
        {
            AddError(result, loadFilePath, "Produced Load File is missing.");
            return;
        }

        var encoding = ResolveEncoding(format, request);
        var (lineCount, firstLine) = CountLinesAndFirst(loadFilePath, encoding);

        int dataStartIndex = format == LoadFileFormat.Opt ? 0 : 1;
        if (format != LoadFileFormat.Opt && lineCount == 0)
        {
            AddError(result, loadFilePath, "Produced Load File is empty.");
            return;
        }

        // Record-splitting anomalies insert one physical newline each, so every later anomaly's
        // logical line number shifts by the number of splits recorded before it.
        var splitLines = anomalies
            .Where(anomaly => ChaosExpectationOracle.RecordSplittingTypes.Contains(anomaly.ErrorType)
                && TryParseLineNumber(anomaly.LineNumber, out _))
            .Select(anomaly => long.Parse(anomaly.LineNumber, CultureInfo.InvariantCulture))
            .OrderBy(lineNumber => lineNumber)
            .ToList();
        long PhysicalLine(long logicalLine) => logicalLine + CountLessThan(splitLines, logicalLine);

        // Byte-injection anomalies record their position as "Boundary N-N+1": invalid bytes are
        // written after line N's EOL. After the final EOL they decode as one non-record fragment
        // rather than an extra data record.
        long lastLogicalLine = expectedDataRecords + dataStartIndex;
        int trailingFragments = anomalies.Count(anomaly =>
            TryParseBoundaryStart(anomaly.LineNumber, out long boundaryLine) && boundaryLine == lastLogicalLine);

        var damagedLines = new HashSet<long>();
        foreach (var anomaly in anomalies)
        {
            if (!TryParseLineNumber(anomaly.LineNumber, out long logicalLine))
            {
                continue;
            }

            long physicalLine = PhysicalLine(logicalLine);
            damagedLines.Add(physicalLine);
            if (ChaosExpectationOracle.RecordSplittingTypes.Contains(anomaly.ErrorType))
            {
                damagedLines.Add(physicalLine + 1);
            }
        }

        // Independent invariant: the produced row count must match the sidecar even when the
        // header is damaged and the column-count oracle is unreliable.
        long expectedPhysicalRows = expectedDataRecords + splitLines.Count;
        long actualPhysicalRows = Math.Max(0, lineCount - dataStartIndex - trailingFragments);
        if (actualPhysicalRows != expectedPhysicalRows)
        {
            AddError(result, loadFilePath, $"Produced record count {actualPhysicalRows} does not match the expectation sidecar's {expectedPhysicalRows} ({expectedDataRecords} expected data records plus {splitLines.Count} record splits).");
        }

        // A damaged header removes the column-count oracle for the whole file; the Audit File
        // cross-check still validates the sidecar, so skip the remaining row checks instead of
        // guessing the header's column count.
        if (format != LoadFileFormat.Opt && damagedLines.Contains(1))
        {
            return;
        }

        int expectedFieldCount = format == LoadFileFormat.Opt ? 7 : ParseFieldCount(firstLine!, format, request);

        long lastRecordIndex = Math.Max(dataStartIndex, lineCount - trailingFragments);
        var anomalyFieldCounts = new Dictionary<long, int>();
        long lineNumber = dataStartIndex;
        foreach (var line in File.ReadLines(loadFilePath, encoding).Skip(dataStartIndex))
        {
            lineNumber++;
            int fieldCount = ParseFieldCount(line, format, request);
            if (damagedLines.Contains(lineNumber))
                anomalyFieldCounts[lineNumber] = fieldCount;
            if (lineNumber > lastRecordIndex)
                continue;
            if (remainingRecordsParseCleanly
                && !damagedLines.Contains(lineNumber)
                && fieldCount != expectedFieldCount)
            {
                AddError(result, loadFilePath, $"Record on line {lineNumber} does not parse cleanly into {expectedFieldCount} columns.", lineNumber);
            }
        }

        if (!remainingRecordsParseCleanly)
        {
            return;
        }

        foreach (var anomaly in anomalies)
        {
            long logicalLine = 0;
            if (!TryParseLineNumber(anomaly.LineNumber, out logicalLine)
                || ChaosExpectationOracle.RecordSplittingTypes.Contains(anomaly.ErrorType))
            {
                continue;
            }

            long anomalyLine = PhysicalLine(logicalLine);
            int fieldCount = 0;
            if (anomalyLine <= dataStartIndex || !anomalyFieldCounts.TryGetValue(anomalyLine, out fieldCount))
            {
                continue;
            }

            if (ChaosExpectationOracle.StructuralCountTypes.Contains(anomaly.ErrorType)
                && string.Equals(anomaly.OutcomeClass, ChaosOutcomeClasses.ParseFails, StringComparison.Ordinal)
                && fieldCount == expectedFieldCount)
            {
                AddError(result, loadFilePath, $"Anomaly '{anomaly.ErrorType}' declares parse-fails but record on line {anomalyLine} parses cleanly into {expectedFieldCount} columns.", anomalyLine);
            }
            else if (ChaosExpectationOracle.ValueLevelTypes.Contains(anomaly.ErrorType)
                && string.Equals(anomaly.OutcomeClass, ChaosOutcomeClasses.ParseSucceedsWithLoss, StringComparison.Ordinal)
                && fieldCount != expectedFieldCount)
            {
                AddError(result, loadFilePath, $"Anomaly '{anomaly.ErrorType}' declares parse-succeeds-with-loss but record on line {anomalyLine} does not parse cleanly.", anomalyLine);
            }
        }
    }

    /// <summary>
    /// Verifies an EDRM-XML Load File against its sidecar. The document tree is not line
    /// based, so the row oracle is replaced by the document-count invariant.
    /// </summary>
    private static void ValidateProducedXml(string loadFilePath, long expectedDataRecords, ValidationResult result)
    {
        if (!File.Exists(loadFilePath))
        {
            AddError(result, loadFilePath, "Produced Load File is missing.");
            return;
        }

        string xml = File.ReadAllText(loadFilePath);
        if (xml.Length == 0)
        {
            AddError(result, loadFilePath, "Produced Load File is empty.");
            return;
        }

        int documentCount = CountOccurrences(xml, "<Document");
        if (documentCount != expectedDataRecords)
        {
            AddError(result, loadFilePath, $"Produced EDRM-XML document count {documentCount} does not match the expectation sidecar's {expectedDataRecords} expected data records.");
        }
    }

    private static int CountOccurrences(string text, string needle)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static int ParseFieldCount(string line, LoadFileFormat format, FileGenerationRequest request)
    {
        if (format == LoadFileFormat.Opt)
        {
            return line.Count(character => character == ',') + 1;
        }

        if (format == LoadFileFormat.Csv)
        {
            return DatLineParser.Parse(line, ',', '"').Count;
        }

        return DatLineParser.Parse(line, request.Delimiters.GetColumnChar(), request.Delimiters.GetQuoteChar()).Count;
    }

    private static Encoding ResolveEncoding(LoadFileFormat format, FileGenerationRequest request)
    {
        // OPT implicitly emits ANSI when UTF-8 was not requested explicitly; mirrors the Audit File.
        if (format == LoadFileFormat.Opt
            && !request.LoadFile.IsEncodingExplicit
            && string.Equals(request.LoadFile.Encoding, "UTF-8", StringComparison.Ordinal))
        {
            return EncodingHelper.GetEncodingOrDefault("ANSI");
        }

        return EncodingHelper.GetEncodingOrDefault(request.LoadFile.Encoding);
    }

    private static int CountLessThan(List<long> sortedValues, long target)
    {
        int low = 0;
        int high = sortedValues.Count;
        while (low < high)
        {
            int mid = low + ((high - low) >> 1);
            if (sortedValues[mid] < target)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private static bool TryParseLineNumber(string value, out long lineNumber) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out lineNumber) && lineNumber > 0;

    private static bool TryParseBoundaryStart(string value, out long startLine)
    {
        startLine = 0;
        const string prefix = "Boundary ";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        int dash = value.IndexOf('-', prefix.Length);
        return dash > prefix.Length
            && long.TryParse(value.AsSpan(prefix.Length, dash - prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out startLine);
    }

    private static (long LineCount, string? FirstLine) CountLinesAndFirst(string path, Encoding encoding)
    {
        long count = 0;
        string? first = null;
        foreach (var line in File.ReadLines(path, encoding))
        {
            first ??= line;
            count++;
        }

        return (count, first);
    }

    private static void AddError(ValidationResult result, string path, string message, long? lineNumber = null) =>
        result.Add(new ValidationFinding(ValidationSeverity.Error, Category, message, path, lineNumber));

    private sealed record SidecarAnomaly(string ErrorType, string OutcomeClass, string LineNumber, string RecordId, string? File, string? Location);

    private sealed record AuditAnomaly(string ErrorType, string LineNumber, string RecordId, string? File, string? Location)
    {
        public static AuditAnomaly From(JsonElement entry) =>
            new(
                ReadStringOrEmpty(entry, "errorType"),
                ReadStringOrEmpty(entry, "lineNumber"),
                ReadStringOrEmpty(entry, "recordID"),
                ReadOptionalString(entry, "file"),
                ReadOptionalString(entry, "location"));

        private static string ReadStringOrEmpty(JsonElement entry, string propertyName) =>
            entry.TryGetProperty(propertyName, out var element) ? element.GetString() ?? string.Empty : string.Empty;

        private static string? ReadOptionalString(JsonElement entry, string propertyName) =>
            entry.TryGetProperty(propertyName, out var element) ? element.GetString() : null;
    }

    private sealed class AuditAnomalyIndex
    {
        private Dictionary<(string ErrorType, string LineNumber, string RecordId, string File, string Location), Queue<int>>? bothSpecified;
        private Dictionary<(string ErrorType, string LineNumber, string RecordId, string File), Queue<int>>? fileOnly;
        private Dictionary<(string ErrorType, string LineNumber, string RecordId, string Location), Queue<int>>? locationOnly;
        private Dictionary<(string ErrorType, string LineNumber, string RecordId), Queue<int>>? neither;

        public static AuditAnomalyIndex Build(IReadOnlyList<SidecarAnomaly> anomalies)
        {
            var result = new AuditAnomalyIndex();
            for (int i = 0; i < anomalies.Count; i++)
            {
                result.Add(anomalies[i], i);
            }

            return result;
        }

        private void Add(SidecarAnomaly anomaly, int index)
        {
            if (anomaly.File is not null && anomaly.Location is not null)
            {
                Enqueue(ref this.bothSpecified, (anomaly.ErrorType, anomaly.LineNumber, anomaly.RecordId, anomaly.File, anomaly.Location), index);
            }
            else if (anomaly.File is not null)
            {
                Enqueue(ref this.fileOnly, (anomaly.ErrorType, anomaly.LineNumber, anomaly.RecordId, anomaly.File), index);
            }
            else if (anomaly.Location is not null)
            {
                Enqueue(ref this.locationOnly, (anomaly.ErrorType, anomaly.LineNumber, anomaly.RecordId, anomaly.Location), index);
            }
            else
            {
                Enqueue(ref this.neither, (anomaly.ErrorType, anomaly.LineNumber, anomaly.RecordId), index);
            }
        }

        public bool HasPartialScopeOverlap => this.fileOnly is not null && this.locationOnly is not null;

        public bool TryConsume(AuditAnomaly entry) =>
            (entry.File is not null && entry.Location is not null && TryDequeue(this.bothSpecified, (entry.ErrorType, entry.LineNumber, entry.RecordId, entry.File, entry.Location)))
            || (entry.File is not null && TryDequeue(this.fileOnly, (entry.ErrorType, entry.LineNumber, entry.RecordId, entry.File)))
            || (entry.Location is not null && TryDequeue(this.locationOnly, (entry.ErrorType, entry.LineNumber, entry.RecordId, entry.Location)))
            || TryDequeue(this.neither, (entry.ErrorType, entry.LineNumber, entry.RecordId));

        public int GetFirstRemainingIndex()
        {
            int minIndex = int.MaxValue;
            TrackMin(this.bothSpecified, ref minIndex);
            TrackMin(this.fileOnly, ref minIndex);
            TrackMin(this.locationOnly, ref minIndex);
            TrackMin(this.neither, ref minIndex);
            return minIndex;
        }

        private static void Enqueue<TKey>(ref Dictionary<TKey, Queue<int>>? map, TKey key, int index)
            where TKey : notnull
        {
            map ??= new Dictionary<TKey, Queue<int>>();
            if (!map.TryGetValue(key, out var queue))
            {
                queue = new Queue<int>();
                map[key] = queue;
            }

            queue.Enqueue(index);
        }

        private static bool TryDequeue<TKey>(Dictionary<TKey, Queue<int>>? map, TKey key)
            where TKey : notnull
        {
            if (map is null || !map.TryGetValue(key, out var queue))
            {
                return false;
            }

            queue.Dequeue();
            if (queue.Count == 0)
            {
                map.Remove(key);
            }

            return true;
        }

        private static void TrackMin<TKey>(Dictionary<TKey, Queue<int>>? map, ref int min)
            where TKey : notnull
        {
            if (map is null)
            {
                return;
            }

            foreach (var queue in map.Values)
            {
                int idx = queue.Peek();
                if (idx < min)
                {
                    min = idx;
                }
            }
        }
    }
}
