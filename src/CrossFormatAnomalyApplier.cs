using System.Globalization;
using Zipper.LoadFiles;
using Zipper.Validation;

namespace Zipper;

/// <summary>
/// Result of applying coordinated cross-format anomalies across DAT and OPT load files.
/// </summary>
internal sealed record CrossFormatAnomalyResult
{
    /// <summary>
    /// Gets the mutated DAT load file lines.
    /// </summary>
    public required IReadOnlyList<string> DatLines { get; init; }

    /// <summary>
    /// Gets the mutated OPT load file lines.
    /// </summary>
    public required IReadOnlyList<string> OptLines { get; init; }

    /// <summary>
    /// Gets the audited anomalies injected into the DAT load file.
    /// </summary>
    public required IReadOnlyList<ChaosAnomaly> DatAnomalies { get; init; }

    /// <summary>
    /// Gets the audited anomalies injected into the OPT load file.
    /// </summary>
    public required IReadOnlyList<ChaosAnomaly> OptAnomalies { get; init; }

    /// <summary>
    /// Gets all audited cross-format anomalies across both load files.
    /// </summary>
    public IReadOnlyList<ChaosAnomaly> Anomalies => DatAnomalies.Concat(OptAnomalies).ToList();
}

/// <summary>
/// Coordinates anomalies that span multiple load files in Loadfile-Only or Production Set mode (DAT and OPT),
/// breaking cross-file invariants such as page count consistency, document sort order,
/// volume-relative image path alignment, and family relationships (orphaned attachments,
/// missing children, broken parent pointers).
/// </summary>
internal static class CrossFormatAnomalyApplier
{
    private sealed record DatRecordEntry(
        long LineNumber,
        List<string> Fields,
        string DocId,
        string Bates,
        string ImagePath)
    {
        public DatRecordEntry(
            long lineNumber,
            List<string> fields,
            string docId,
            string bates,
            string imagePath,
            string parentId)
            : this(lineNumber, fields, docId, bates, imagePath)
        {
            this.ParentId = parentId;
            this.IsFamilyCandidate = !string.IsNullOrEmpty(parentId);
        }

        public string OriginalLine { get; init; } = string.Empty;

        public string ParentId { get; set; } = string.Empty;

        public int ActiveIndex { get; set; } = -1;

        public int UntargetedIndex { get; set; } = -1;

        public int UntargetedMatchedOptIndex { get; set; } = -1;

        public bool IsFamilyCandidate { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether this record's fields were mutated and must be re-rendered.
        /// </summary>
        public bool IsDirty { get; set; }
    }

    private sealed class ActiveDatRecords
    {
        private readonly List<int> activeRecordIndexes;

        public ActiveDatRecords(List<DatRecordEntry> originalOrder)
        {
            this.OriginalOrder = originalOrder;
            this.activeRecordIndexes = new List<int>(originalOrder.Count);
            for (int i = 0; i < originalOrder.Count; i++)
            {
                originalOrder[i].ActiveIndex = i;
                this.activeRecordIndexes.Add(i);
            }
        }

        public List<DatRecordEntry> OriginalOrder { get; }

        public int Count => this.activeRecordIndexes.Count;

        public DatRecordEntry this[int index] => this.OriginalOrder[this.activeRecordIndexes[index]];

        public bool IsActive(DatRecordEntry record) => record.ActiveIndex >= 0;

        public int Remove(DatRecordEntry record)
        {
            int activeIndex = record.ActiveIndex;
            if (activeIndex < 0)
            {
                return -1;
            }

            int lastActiveIndex = this.activeRecordIndexes.Count - 1;
            int swappedRecordIndex = this.activeRecordIndexes[lastActiveIndex];
            this.activeRecordIndexes[activeIndex] = swappedRecordIndex;
            this.OriginalOrder[swappedRecordIndex].ActiveIndex = activeIndex;
            this.activeRecordIndexes.RemoveAt(lastActiveIndex);
            record.ActiveIndex = -1;
            return activeIndex;
        }
    }

    private sealed class OptDocEntry
    {
        public required string DocKey { get; init; }
        public required long BreakLineNumber { get; set; }
        public required string Volume { get; set; }
        public required string FirstImagePath { get; set; }
        public int UntargetedIndex { get; set; } = -1;
        public List<(long LineNumber, string Line, string[] Fields)> PageRows { get; } = [];
    }

    private sealed class CandidatePools
    {
        private readonly List<DatRecordEntry> untargetedDat;
        private readonly List<OptDocEntry> untargetedOptDocs;
        private List<DatRecordEntry>? untargetedMatchedDat;
        private List<int>? desyncOrderCandidatePairs;
        private int[]? desyncOrderPairPoolIndexes;

        public CandidatePools(ActiveDatRecords datRecords, List<OptDocEntry> optDocs)
        {
            this.DatRecords = datRecords;
            this.OptDocs = optDocs;
            this.TargetedRecords = new HashSet<DatRecordEntry>(ReferenceEqualityComparer.Instance);

            this.untargetedDat = new List<DatRecordEntry>(datRecords.OriginalOrder.Count);
            for (int i = 0; i < datRecords.OriginalOrder.Count; i++)
            {
                var record = datRecords.OriginalOrder[i];
                record.UntargetedIndex = i;
                this.untargetedDat.Add(record);
            }

            this.untargetedOptDocs = new List<OptDocEntry>(optDocs.Count);
            for (int i = 0; i < optDocs.Count; i++)
            {
                var optDoc = optDocs[i];
                optDoc.UntargetedIndex = i;
                this.untargetedOptDocs.Add(optDoc);
            }
        }

        public ActiveDatRecords DatRecords { get; }

        public List<OptDocEntry> OptDocs { get; }

        public HashSet<DatRecordEntry> TargetedRecords { get; }

        public void MarkDatTargeted(DatRecordEntry record)
        {
            if (this.TargetedRecords.Add(record))
            {
                this.RemoveFromUntargetedDat(record);
                this.RemoveFromUntargetedMatchedDat(record);
            }
        }

        public void MarkOptTargeted(OptDocEntry optDoc)
        {
            this.RemoveFromUntargetedOpt(optDoc);
        }

        public void RemoveDatRecord(DatRecordEntry record)
        {
            int replacedSlot = this.DatRecords.Remove(record);
            this.RemoveFromUntargetedDat(record);
            this.RemoveFromUntargetedMatchedDat(record);
            if (replacedSlot >= 0 && this.desyncOrderCandidatePairs is not null)
            {
                this.RequeueDesyncOrderPair(replacedSlot - 1);
                this.RequeueDesyncOrderPair(replacedSlot);
            }
        }

        public void SwapOptDocs(int idx1, int idx2)
        {
            (this.OptDocs[idx1], this.OptDocs[idx2]) = (this.OptDocs[idx2], this.OptDocs[idx1]);
            if (this.desyncOrderCandidatePairs is not null)
            {
                this.RequeueDesyncOrderPair(idx1 - 1);
                this.RequeueDesyncOrderPair(idx2);
            }
        }

        public DatRecordEntry? FindRandomUnprocessedDatRecord(Random random)
        {
            if (this.untargetedDat.Count == 0)
            {
                return null;
            }

            return this.untargetedDat[random.Next(this.untargetedDat.Count)];
        }

        public (DatRecordEntry DatRecord, OptDocEntry OptDoc)? FindRandomUnprocessedMatchedDatRecord(
            IReadOnlyDictionary<string, OptDocEntry> optDocsByKey,
            Random random)
        {
            if (this.untargetedMatchedDat is null)
            {
                this.untargetedMatchedDat = new List<DatRecordEntry>();
                for (int i = 0; i < this.untargetedDat.Count; i++)
                {
                    var record = this.untargetedDat[i];
                    if (FindMatchingOptForDat(optDocsByKey, record) is not null)
                    {
                        record.UntargetedMatchedOptIndex = this.untargetedMatchedDat.Count;
                        this.untargetedMatchedDat.Add(record);
                    }
                }
            }

            if (this.untargetedMatchedDat.Count == 0)
            {
                return null;
            }

            var chosen = this.untargetedMatchedDat[random.Next(this.untargetedMatchedDat.Count)];
            var optDoc = FindMatchingOptForDat(optDocsByKey, chosen);
            return optDoc is null ? null : (chosen, optDoc);
        }

        public (OptDocEntry OptDoc, DatRecordEntry DatDoc)? FindRandomUnprocessedOptDocument(
            IReadOnlyDictionary<string, DatRecordEntry> datRecordsByKey,
            Random random)
        {
            if (this.untargetedOptDocs.Count == 0 || this.untargetedDat.Count == 0)
            {
                return null;
            }

            while (this.untargetedOptDocs.Count > 0)
            {
                int index = random.Next(this.untargetedOptDocs.Count);
                var optDoc = this.untargetedOptDocs[index];

                if (DatOptDocumentMatcher.FindMatchingDatByOptKey(datRecordsByKey, optDoc.DocKey) is { } mappedRecord)
                {
                    if (!this.DatRecords.IsActive(mappedRecord) || this.TargetedRecords.Contains(mappedRecord))
                    {
                        this.RemoveFromUntargetedOpt(optDoc);
                        continue;
                    }

                    return (optDoc, mappedRecord);
                }

                var datDoc = this.FindRandomUnprocessedDatRecord(random);
                if (datDoc is null)
                {
                    return null;
                }

                return (optDoc, datDoc);
            }

            return null;
        }

        public (int PairIndex, DatRecordEntry DatDoc1, DatRecordEntry DatDoc2)? FindRandomDesyncOrderPair(
            IReadOnlyDictionary<string, DatRecordEntry> datRecordsByKey,
            Random random)
        {
            if (this.OptDocs.Count < 2 || this.DatRecords.Count < 2 || this.untargetedDat.Count < 2)
            {
                return null;
            }

            if (this.desyncOrderCandidatePairs is null)
            {
                int pairCount = this.OptDocs.Count - 1;
                this.desyncOrderCandidatePairs = new List<int>(pairCount);
                this.desyncOrderPairPoolIndexes = new int[pairCount];
                for (int i = 0; i < pairCount; i++)
                {
                    this.desyncOrderCandidatePairs.Add(i);
                    this.desyncOrderPairPoolIndexes[i] = i;
                }
            }

            while (this.desyncOrderCandidatePairs.Count > 0)
            {
                int poolIndex = random.Next(this.desyncOrderCandidatePairs.Count);
                int candidateIndex = this.desyncOrderCandidatePairs[poolIndex];
                this.RemoveDesyncOrderPairAt(poolIndex);

                var candidateDoc1 = this.OptDocs[candidateIndex];
                var candidateDoc2 = this.OptDocs[candidateIndex + 1];
                var candidateDat1 = FindDatForOptDocument(candidateDoc1, candidateIndex, datRecordsByKey, this.DatRecords);
                var candidateDat2 = FindDatForOptDocument(candidateDoc2, candidateIndex + 1, datRecordsByKey, this.DatRecords);
                if (candidateDat1 is null
                    || candidateDat2 is null
                    || ReferenceEquals(candidateDat1, candidateDat2)
                    || this.TargetedRecords.Contains(candidateDat1)
                    || this.TargetedRecords.Contains(candidateDat2))
                {
                    continue;
                }

                return (candidateIndex, candidateDat1, candidateDat2);
            }

            return null;
        }

        private void RemoveFromUntargetedDat(DatRecordEntry record)
        {
            int index = record.UntargetedIndex;
            if (index < 0)
            {
                return;
            }

            int lastIndex = this.untargetedDat.Count - 1;
            var swapped = this.untargetedDat[lastIndex];
            this.untargetedDat[index] = swapped;
            swapped.UntargetedIndex = index;
            this.untargetedDat.RemoveAt(lastIndex);
            record.UntargetedIndex = -1;
        }

        private void RemoveFromUntargetedMatchedDat(DatRecordEntry record)
        {
            if (this.untargetedMatchedDat is null)
            {
                return;
            }

            int index = record.UntargetedMatchedOptIndex;
            if (index < 0)
            {
                return;
            }

            int lastIndex = this.untargetedMatchedDat.Count - 1;
            var swapped = this.untargetedMatchedDat[lastIndex];
            this.untargetedMatchedDat[index] = swapped;
            swapped.UntargetedMatchedOptIndex = index;
            this.untargetedMatchedDat.RemoveAt(lastIndex);
            record.UntargetedMatchedOptIndex = -1;
        }

        private void RemoveFromUntargetedOpt(OptDocEntry optDoc)
        {
            int index = optDoc.UntargetedIndex;
            if (index < 0)
            {
                return;
            }

            int lastIndex = this.untargetedOptDocs.Count - 1;
            var swapped = this.untargetedOptDocs[lastIndex];
            this.untargetedOptDocs[index] = swapped;
            swapped.UntargetedIndex = index;
            this.untargetedOptDocs.RemoveAt(lastIndex);
            optDoc.UntargetedIndex = -1;
        }

        private void RemoveDesyncOrderPairAt(int poolIndex)
        {
            var pairs = this.desyncOrderCandidatePairs!;
            var indexMap = this.desyncOrderPairPoolIndexes!;
            int removedPair = pairs[poolIndex];
            int lastPoolIndex = pairs.Count - 1;
            int swappedPair = pairs[lastPoolIndex];
            pairs[poolIndex] = swappedPair;
            indexMap[swappedPair] = poolIndex;
            pairs.RemoveAt(lastPoolIndex);
            indexMap[removedPair] = -1;
        }

        private void RequeueDesyncOrderPair(int pairIndex)
        {
            var pairs = this.desyncOrderCandidatePairs!;
            var indexMap = this.desyncOrderPairPoolIndexes!;
            if (pairIndex < 0 || pairIndex >= indexMap.Length || indexMap[pairIndex] >= 0)
            {
                return;
            }

            indexMap[pairIndex] = pairs.Count;
            pairs.Add(pairIndex);
        }
    }

    /// <summary>
    /// Applies coordinated cross-format anomalies across DAT and OPT load file lines with an optional seed.
    /// </summary>
    public static CrossFormatAnomalyResult Apply(
        IReadOnlyList<string> datLines,
        IReadOnlyList<string> optLines,
        string? scenarioOrTypes,
        string? chaosAmount,
        int? seed = null,
        string columnDelimiter = "\u0014",
        string quoteDelimiter = "\u00fe",
        string datFileName = "loadfile.dat",
        string optFileName = "loadfile.opt",
        string newlineDelimiter = "\u00ae")
    {
#pragma warning disable S2245 // Pseudo-randomness is safe for mock load-file anomaly injection
        var random = seed.HasValue ? new Random(seed.Value) : new Random();
#pragma warning restore S2245
        return Apply(datLines, optLines, scenarioOrTypes, chaosAmount, random, columnDelimiter, quoteDelimiter, datFileName, optFileName, newlineDelimiter);
    }

    /// <summary>
    /// Applies coordinated cross-format anomalies across DAT and OPT load file lines.
    /// </summary>
    public static CrossFormatAnomalyResult Apply(
        IReadOnlyList<string> datLines,
        IReadOnlyList<string> optLines,
        string? scenarioOrTypes,
        string? chaosAmount,
        Random random,
        string columnDelimiter = "\u0014",
        string quoteDelimiter = "\u00fe",
        string datFileName = "loadfile.dat",
        string optFileName = "loadfile.opt",
        string newlineDelimiter = "\u00ae")
    {
        ArgumentNullException.ThrowIfNull(datLines);
        ArgumentNullException.ThrowIfNull(optLines);
        ArgumentNullException.ThrowIfNull(random);

        if (datLines.Count <= 1 || optLines.Count == 0)
        {
            return new CrossFormatAnomalyResult
            {
                DatLines = datLines,
                OptLines = optLines,
                DatAnomalies = Array.Empty<ChaosAnomaly>(),
                OptAnomalies = Array.Empty<ChaosAnomaly>(),
            };
        }

        var colDelimChar = string.IsNullOrEmpty(columnDelimiter) ? '\u0014' : columnDelimiter[0];
        var quoteDelimChar = string.IsNullOrEmpty(quoteDelimiter) ? '\0' : quoteDelimiter[0];

        var headerLine = datLines[0];
        var headers = DatLineParser.Parse(headerLine, colDelimChar, quoteDelimChar);
        int originalHeaderCount = headers.Count;

        var schema = DatOptDocumentMatcher.ResolveDatHeaderSchema(headers);
        int docIdIdx = schema.DocIdIndex;
        int batesIdx = schema.BatesColumnIndex;
        int batesIdentityIdx = schema.BatesIdentityIndex;
        int imageIdx = schema.ImagePathIndex;
        int pageCountIdx = schema.PageCountIndex;
        int parentIdIdx = schema.ParentDocIdIndex;
        int endAttachIdx = schema.EndAttachIndex;

        var parsedDatRecords = new List<DatRecordEntry>(datLines.Count - 1);
        for (int i = 1; i < datLines.Count; i++)
        {
            var line = datLines[i];
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var fields = DatLineParser.Parse(line, colDelimChar, quoteDelimChar);
            string docId = docIdIdx >= 0 && docIdIdx < fields.Count ? fields[docIdIdx] : string.Empty;
            string bates = batesIdentityIdx >= 0 && batesIdentityIdx < fields.Count ? fields[batesIdentityIdx] : string.Empty;
            string img = imageIdx >= 0 && imageIdx < fields.Count ? fields[imageIdx] : string.Empty;
            string parent = parentIdIdx >= 0 && parentIdIdx < fields.Count ? fields[parentIdIdx] : string.Empty;

            if (string.IsNullOrEmpty(docId) && !string.IsNullOrEmpty(bates))
            {
                docId = bates;
            }

            parsedDatRecords.Add(new DatRecordEntry(i + 1, fields, docId, bates, img, parent) { OriginalLine = line });
        }

        var datRecords = new ActiveDatRecords(parsedDatRecords);
        var optDocs = new List<OptDocEntry>();
        OptDocEntry? currentOptDoc = null;
        for (int j = 0; j < optLines.Count; j++)
        {
            var line = optLines[j];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var row = DatOptDocumentMatcher.ParseOptPageRow(line);
            var cols = row.Columns;
            string key = cols.Length > 0 ? cols[0].Trim() : string.Empty;
            string vol = cols.Length > 1 ? cols[1].Trim() : string.Empty;
            string img = cols.Length > 2 ? cols[2].Trim() : string.Empty;
            bool isBreak = row.IsDocumentBreak;

            if (isBreak || currentOptDoc is null)
            {
                currentOptDoc = new OptDocEntry
                {
                    DocKey = key,
                    BreakLineNumber = j + 1,
                    Volume = vol,
                    FirstImagePath = img,
                };
                optDocs.Add(currentOptDoc);
            }

            currentOptDoc.PageRows.Add((j + 1, line, cols));
        }

        var datRecordsByKey = DatOptDocumentMatcher.BuildDatIndex(datRecords.OriginalOrder, record => record.DocId, record => record.Bates, includeBates: true);
        var datRecordsByDocId = DatOptDocumentMatcher.BuildDatIndex(datRecords.OriginalOrder, record => record.DocId, record => record.Bates, includeBates: false);
        var datDocumentKeys = new HashSet<string>(
            datRecords.OriginalOrder.Select(record => string.IsNullOrEmpty(record.Bates) ? record.DocId : record.Bates),
            StringComparer.OrdinalIgnoreCase);
        var optDocsByKey = DatOptDocumentMatcher.BuildOptIndex(optDocs, document => document.DocKey);
        var familyCandidates = datRecords.OriginalOrder
            .Where(record => record.IsFamilyCandidate)
            .ToList();
        int familyCandidateIndex = 0;
        var candidateTypes = ResolveCandidateTypes(scenarioOrTypes);
        if (candidateTypes.Count == 0)
        {
            return new CrossFormatAnomalyResult
            {
                DatLines = datLines,
                OptLines = optLines,
                DatAnomalies = Array.Empty<ChaosAnomaly>(),
                OptAnomalies = Array.Empty<ChaosAnomaly>(),
            };
        }
        var scenario = string.IsNullOrEmpty(scenarioOrTypes) ? null : ChaosScenarios.GetByName(scenarioOrTypes);
        string? resolvedAmount = string.IsNullOrEmpty(chaosAmount) ? scenario?.DefaultAmount : chaosAmount;
        int totalDatDocs = datRecords.Count;
        int targetCount = ChaosSampler.ParseChaosAmount(resolvedAmount, totalDatDocs);
        if (targetCount <= 0)
        {
            return new CrossFormatAnomalyResult
            {
                DatLines = datLines,
                OptLines = optLines,
                DatAnomalies = Array.Empty<ChaosAnomaly>(),
                OptAnomalies = Array.Empty<ChaosAnomaly>(),
            };
        }

        var datAnomalies = new List<ChaosAnomaly>();
        var optAnomalies = new List<ChaosAnomaly>();
        var pools = new CandidatePools(datRecords, optDocs);

        int typeIndex = 0;
        for (int k = 0; k < targetCount; k++)
        {
            string chosenType = candidateTypes[typeIndex % candidateTypes.Count];
            typeIndex++;

            switch (chosenType)
            {
                case "desync-pagecount":
                    ApplyDesyncPagecount(
                        pools,
                        datRecordsByKey,
                        datDocumentKeys,
                        optDocsByKey,
                        random,
                        datAnomalies,
                        optAnomalies,
                        datFileName,
                        optFileName,
                        pageCountIdx >= 0 ? headers[pageCountIdx] : "PAGECOUNT");
                    break;
                case "desync-order":
                    ApplyDesyncOrder(
                        pools,
                        datRecordsByKey,
                        random,
                        datAnomalies,
                        optAnomalies,
                        datFileName,
                        optFileName,
                        batesIdx >= 0 ? headers[batesIdx] : (docIdIdx >= 0 ? headers[docIdIdx] : "DOCID"));
                    break;
                case "desync-path":
                    ApplyDesyncPath(
                        pools,
                        datRecordsByKey,
                        random,
                        datAnomalies,
                        optAnomalies,
                        datFileName,
                        optFileName,
                        imageIdx >= 0 ? headers[imageIdx] : "IMAGE_PATH");
                    break;
                case "orphan-attachment":
                    ApplyOrphanAttachment(
                        pools,
                        familyCandidates,
                        ref familyCandidateIndex,
                        datRecordsByDocId,
                        optDocsByKey,
                        random,
                        datAnomalies,
                        optAnomalies,
                        datFileName,
                        optFileName,
                        headers,
                        ref parentIdIdx);
                    break;
                case "missing-child":
                    ApplyMissingChild(
                        pools,
                        familyCandidates,
                        ref familyCandidateIndex,
                        datRecordsByDocId,
                        optDocsByKey,
                        random,
                        datAnomalies,
                        optAnomalies,
                        datFileName,
                        optFileName,
                        headers,
                        ref endAttachIdx);
                    break;
                case "broken-parent":
                    ApplyBrokenParent(
                        pools,
                        familyCandidates,
                        ref familyCandidateIndex,
                        datRecordsByDocId,
                        optDocsByKey,
                        random,
                        datAnomalies,
                        optAnomalies,
                        datFileName,
                        optFileName,
                        headers,
                        ref parentIdIdx);
                    break;
            }
        }

        // Reconstruct DAT lines, preserving the original bytes of untouched records.
        bool headerChanged = headers.Count != originalHeaderCount;
        var datSerializer = new DatSerializer(colDelimChar, quoteDelimChar, newlineDelimiter);
        var outDatLines = new List<string>(datRecords.Count + 1)
        {
            headerChanged ? datSerializer.RenderHeader(headers) : headerLine,
        };
        foreach (var rec in datRecords.OriginalOrder)
        {
            if (!datRecords.IsActive(rec))
            {
                continue;
            }

            outDatLines.Add(headerChanged || rec.IsDirty
                ? datSerializer.RenderRecord(new LoadFileRecord
                {
                    Columns = headers,
                    Values = rec.Fields,
                    RecordId = rec.DocId,
                })
                : rec.OriginalLine);
        }

        // Reconstruct OPT lines
        var outOptLines = new List<string>();
        foreach (var doc in optDocs)
        {
            foreach (var row in doc.PageRows)
            {
                outOptLines.Add(row.Line);
            }
        }

        if (datAnomalies.Count > 0 || optAnomalies.Count > 0)
        {
            long maxDatLineNumber = (long)outDatLines.Count + 1L;
            long maxOptLineNumber = (long)outOptLines.Count + 1L;
            var datLineNumbers = BuildDatLineNumbers(datRecords, docIdIdx, batesIdx, maxDatLineNumber);
            var optLineNumbers = BuildOptLineNumbers(optDocs, maxOptLineNumber);
            UpdateAnomalyLineNumbers(
                datAnomalies,
                datFileName,
                optFileName,
                datLineNumbers,
                optLineNumbers,
                maxDatLineNumber,
                maxOptLineNumber);
            UpdateAnomalyLineNumbers(
                optAnomalies,
                datFileName,
                optFileName,
                datLineNumbers,
                optLineNumbers,
                maxDatLineNumber,
                maxOptLineNumber);
        }

        return new CrossFormatAnomalyResult
        {
            DatLines = outDatLines,
            OptLines = outOptLines,
            DatAnomalies = datAnomalies,
            OptAnomalies = optAnomalies,
        };
    }

    private static Dictionary<string, long> BuildDatLineNumbers(
        ActiveDatRecords records,
        int docIdIndex,
        int batesIndex,
        long maxLineNumber)
    {
        var lineNumbers = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long lineNumber = 2;
        foreach (var record in records.OriginalOrder)
        {
            if (records.IsActive(record))
            {
                long effectiveLineNumber = Math.Min(lineNumber, maxLineNumber);
                AddLineNumber(lineNumbers, record.Fields, docIdIndex, effectiveLineNumber);
                AddLineNumber(lineNumbers, record.Fields, batesIndex, effectiveLineNumber);
                lineNumber++;
            }
        }

        return lineNumbers;
    }

    private static Dictionary<string, long> BuildOptLineNumbers(IReadOnlyList<OptDocEntry> documents, long maxLineNumber)
    {
        var lineNumbers = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long lineNumber = 1;
        foreach (var document in documents)
        {
            foreach (var row in document.PageRows)
            {
                if (row.Fields.Length > 0 && !string.IsNullOrEmpty(row.Fields[0]))
                {
                    long effectiveLineNumber = Math.Min(lineNumber, maxLineNumber);
                    lineNumbers.TryAdd(row.Fields[0].Trim(), effectiveLineNumber);
                }

                lineNumber++;
            }
        }

        return lineNumbers;
    }

    private static void AddLineNumber(Dictionary<string, long> lineNumbers, IReadOnlyList<string> fields, int fieldIndex, long lineNumber)
    {
        if (fieldIndex >= 0 && fieldIndex < fields.Count && !string.IsNullOrEmpty(fields[fieldIndex]))
        {
            lineNumbers.TryAdd(fields[fieldIndex], lineNumber);
        }
    }

    private static void UpdateAnomalyLineNumbers(
        List<ChaosAnomaly> anomalies,
        string datFileName,
        string optFileName,
        IReadOnlyDictionary<string, long> datLineNumbers,
        IReadOnlyDictionary<string, long> optLineNumbers,
        long datGapLineNumber,
        long optGapLineNumber)
    {
        for (int i = 0; i < anomalies.Count; i++)
        {
            var anomaly = anomalies[i];
            string? lineNumber = FindAuditLineNumber(
                anomaly.File,
                anomaly.RecordID,
                datFileName,
                optFileName,
                datLineNumbers,
                optLineNumbers);
            long anomalyGapLineNumber = string.Equals(anomaly.File, datFileName, StringComparison.OrdinalIgnoreCase)
                ? datGapLineNumber
                : optGapLineNumber;
            var peer = anomaly.Peer;
            if (peer is not null)
            {
                string? peerLineNumber = FindAuditLineNumber(
                    peer.File,
                    peer.RecordID,
                    datFileName,
                    optFileName,
                    datLineNumbers,
                    optLineNumbers);
                long peerGapLineNumber = string.Equals(peer.File, datFileName, StringComparison.OrdinalIgnoreCase)
                    ? datGapLineNumber
                    : optGapLineNumber;
                peer = peer with
                {
                    LineNumber = peerLineNumber ?? peerGapLineNumber.ToString(CultureInfo.InvariantCulture),
                };
            }

            anomalies[i] = anomaly with
            {
                LineNumber = lineNumber ?? anomalyGapLineNumber.ToString(CultureInfo.InvariantCulture),
                Peer = peer,
            };
        }
    }

    private static string? FindAuditLineNumber(
        string? file,
        string recordId,
        string datFileName,
        string optFileName,
        IReadOnlyDictionary<string, long> datLineNumbers,
        IReadOnlyDictionary<string, long> optLineNumbers)
    {
        IReadOnlyDictionary<string, long>? lineNumbers = string.Equals(file, datFileName, StringComparison.OrdinalIgnoreCase)
            ? datLineNumbers
            : string.Equals(file, optFileName, StringComparison.OrdinalIgnoreCase)
                ? optLineNumbers
                : null;
        return lineNumbers is not null && lineNumbers.TryGetValue(recordId, out long lineNumber)
            ? lineNumber.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static IReadOnlyList<string> ResolveCandidateTypes(string? scenarioOrTypes)
    {
        if (string.IsNullOrEmpty(scenarioOrTypes))
        {
            return ChaosAnomalyTypes.CrossFormat.All;
        }

        var scenario = ChaosScenarios.GetByName(scenarioOrTypes);
        string rawTypes = scenario is not null && !string.IsNullOrEmpty(scenario.ChaosTypes)
            ? scenario.ChaosTypes
            : scenarioOrTypes;

        var split = rawTypes.Split(',')
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => ChaosAnomalyTypes.CrossFormat.All.Contains(s, StringComparer.OrdinalIgnoreCase))
            .ToList();

        return split;
    }

    private static DatRecordEntry? FindDatForOptDocument(
        OptDocEntry optDoc,
        int optDocumentIndex,
        IReadOnlyDictionary<string, DatRecordEntry> datRecordsByKey,
        ActiveDatRecords datRecords)
    {
        if (DatOptDocumentMatcher.FindMatchingDatByOptKey(datRecordsByKey, optDoc.DocKey) is { } mappedRecord)
        {
            return datRecords.IsActive(mappedRecord) ? mappedRecord : null;
        }

        return datRecords.Count == 0
            ? null
            : datRecords[Math.Min(optDocumentIndex, datRecords.Count - 1)];
    }

    private static void ApplyDesyncPagecount(
        CandidatePools pools,
        IReadOnlyDictionary<string, DatRecordEntry> datRecordsByKey,
        IReadOnlySet<string> datDocumentKeys,
        IReadOnlyDictionary<string, OptDocEntry> optDocsByKey,
        Random random,
        List<ChaosAnomaly> datAnomalies,
        List<ChaosAnomaly> optAnomalies,
        string datFileName,
        string optFileName,
        string pageCountColumnName)
    {
        var target = pools.FindRandomUnprocessedOptDocument(datRecordsByKey, random);
        if (target is null)
        {
            return;
        }

        var (optDoc, datDoc) = target.Value;

        if (optDoc.PageRows.Count > 1)
        {
            // Drop continuation page row: page-count lie
            var droppedRow = optDoc.PageRows[^1];
            optDoc.PageRows.RemoveAt(optDoc.PageRows.Count - 1);

            datAnomalies.Add(new ChaosAnomaly
            {
                File = datFileName,
                LineNumber = datDoc.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = datDoc.DocId,
                Column = pageCountColumnName,
                ErrorType = "desync-pagecount",
                Description = $"Page count mismatch: OPT page row '{droppedRow.Fields[0]}' dropped, diverging from DAT page count declaration.",
                Peer = new ChaosAnomalyPeer
                {
                    File = optFileName,
                    LineNumber = optDoc.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = optDoc.DocKey,
                    Column = "PageCount",
                },
            });

            optAnomalies.Add(new ChaosAnomaly
            {
                File = optFileName,
                LineNumber = optDoc.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optDoc.DocKey,
                Column = "PageCount",
                ErrorType = "desync-pagecount",
                Description = $"Dropped OPT continuation page row '{droppedRow.Fields[0]}' for document '{optDoc.DocKey}', causing page-count lie against DAT.",
                Peer = new ChaosAnomalyPeer
                {
                    File = datFileName,
                    LineNumber = datDoc.LineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = datDoc.DocId,
                    Column = pageCountColumnName,
                },
            });
        }
        else
        {
            // Duplicate/add a continuation page row. The continuation extends the document Bates number,
            // not a page-suffixed first-page key (REQ-239).
            var documentKey = DocumentKeyOf(optDoc.DocKey, datDocumentKeys);
            int pageNumber = 2;
            string extraKey = $"{documentKey}_{pageNumber:D3}";
            while (optDocsByKey.ContainsKey(extraKey))
            {
                pageNumber++;
                extraKey = $"{documentKey}_{pageNumber:D3}";
            }

            string firstImg = optDoc.FirstImagePath;
            var ext = Path.GetExtension(firstImg);
            var imageStem = firstImg[..^ext.Length];
            if (documentKey != optDoc.DocKey && imageStem.EndsWith(DatOptDocumentMatcher.FirstPageSuffix, StringComparison.OrdinalIgnoreCase))
            {
                imageStem = imageStem[..^DatOptDocumentMatcher.FirstPageSuffix.Length];
            }

            string extraImg = $"{imageStem}_{pageNumber:D3}{ext}";

            string extraLine = $"{extraKey},{optDoc.Volume},{extraImg},,,,";
            var extraCols = extraLine.Split(',');
            optDoc.PageRows.Add((optDoc.BreakLineNumber + 1, extraLine, extraCols));

            datAnomalies.Add(new ChaosAnomaly
            {
                File = datFileName,
                LineNumber = datDoc.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = datDoc.DocId,
                Column = pageCountColumnName,
                ErrorType = "desync-pagecount",
                Description = $"Page count mismatch: OPT extra page row '{extraKey}' added, diverging from DAT page count declaration.",
                Peer = new ChaosAnomalyPeer
                {
                    File = optFileName,
                    LineNumber = optDoc.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = optDoc.DocKey,
                    Column = "PageCount",
                },
            });

            optAnomalies.Add(new ChaosAnomaly
            {
                File = optFileName,
                LineNumber = optDoc.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optDoc.DocKey,
                Column = "PageCount",
                ErrorType = "desync-pagecount",
                Description = $"Duplicated OPT page row '{extraKey}' for document '{optDoc.DocKey}', causing page-count lie against DAT.",
                Peer = new ChaosAnomalyPeer
                {
                    File = datFileName,
                    LineNumber = datDoc.LineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = datDoc.DocId,
                    Column = pageCountColumnName,
                },
            });
        }

        pools.MarkDatTargeted(datDoc);
        pools.MarkOptTargeted(optDoc);
    }

    private static void ApplyDesyncOrder(
        CandidatePools pools,
        IReadOnlyDictionary<string, DatRecordEntry> datRecordsByKey,
        Random random,
        List<ChaosAnomaly> datAnomalies,
        List<ChaosAnomaly> optAnomalies,
        string datFileName,
        string optFileName,
        string batesColumnName)
    {
        var target = pools.FindRandomDesyncOrderPair(datRecordsByKey, random);
        if (target is null)
        {
            return;
        }

        var (idx1, datDoc1, datDoc2) = target.Value;
        int idx2 = idx1 + 1;
        var optDocs = pools.OptDocs;
        var optDoc1 = optDocs[idx1];
        var optDoc2 = optDocs[idx2];

        // Swap documents in OPT
        pools.SwapOptDocs(idx1, idx2);

        long optDoc2LineNumber = optDoc2.BreakLineNumber;

        datAnomalies.Add(new ChaosAnomaly
        {
            File = datFileName,
            LineNumber = datDoc1.LineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = datDoc1.DocId,
            Column = batesColumnName,
            ErrorType = "desync-order",
            Description = $"Document sort order mismatch: DAT sequence maintains '{datDoc1.DocId}' before '{datDoc2.DocId}', but OPT order shifted.",
            Peer = new ChaosAnomalyPeer
            {
                File = optFileName,
                LineNumber = optDoc2LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optDoc2.DocKey,
                Column = "DocBreak",
            },
        });

        optAnomalies.Add(new ChaosAnomaly
        {
            File = optFileName,
            LineNumber = optDoc2LineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = optDoc2.DocKey,
            Column = "DocBreak",
            ErrorType = "desync-order",
            Description = $"Shifted OPT document '{optDoc2.DocKey}' ahead of '{optDoc1.DocKey}', breaking sort order alignment with DAT.",
            Peer = new ChaosAnomalyPeer
            {
                File = datFileName,
                LineNumber = datDoc1.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = datDoc1.DocId,
                Column = batesColumnName,
            },
        });

        pools.MarkDatTargeted(datDoc1);
        pools.MarkDatTargeted(datDoc2);
    }

    private static void ApplyDesyncPath(
        CandidatePools pools,
        IReadOnlyDictionary<string, DatRecordEntry> datRecordsByKey,
        Random random,
        List<ChaosAnomaly> datAnomalies,
        List<ChaosAnomaly> optAnomalies,
        string datFileName,
        string optFileName,
        string imageColumnName)
    {
        var target = pools.FindRandomUnprocessedOptDocument(datRecordsByKey, random);
        if (target is null)
        {
            return;
        }

        var (optDoc, datDoc) = target.Value;

        // Point OPT image path to different volume, e.g. VOL999
        string originalPath = optDoc.FirstImagePath;
        string corruptPath = ReplaceVolumeInPath(originalPath, "VOL999");

        // Modify first page row
        if (optDoc.PageRows.Count > 0)
        {
            var firstRow = optDoc.PageRows[0];
            var cols = firstRow.Fields;
            if (cols.Length > 2)
            {
                cols[1] = "VOL999";
                cols[2] = corruptPath;
                string newLine = string.Join(",", cols);
                optDoc.PageRows[0] = (firstRow.LineNumber, newLine, cols);
                optDoc.FirstImagePath = corruptPath;
                optDoc.Volume = "VOL999";
            }
        }

        datAnomalies.Add(new ChaosAnomaly
        {
            File = datFileName,
            LineNumber = datDoc.LineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = datDoc.DocId,
            Column = imageColumnName,
            ErrorType = "desync-path",
            Description = $"Image path volume divergence: DAT specifies '{datDoc.ImagePath}', but OPT references mismatched volume 'VOL999'.",
            Peer = new ChaosAnomalyPeer
            {
                File = optFileName,
                LineNumber = optDoc.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optDoc.DocKey,
                Column = "ImagePath",
            },
        });

        optAnomalies.Add(new ChaosAnomaly
        {
            File = optFileName,
            LineNumber = optDoc.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = optDoc.DocKey,
            Column = "ImagePath",
            ErrorType = "desync-path",
            Description = $"Pointed OPT image path for '{optDoc.DocKey}' to mismatched volume path '{corruptPath}'.",
            Peer = new ChaosAnomalyPeer
            {
                File = datFileName,
                LineNumber = datDoc.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = datDoc.DocId,
                Column = imageColumnName,
            },
        });

        pools.MarkDatTargeted(datDoc);
        pools.MarkOptTargeted(optDoc);
    }

    private static void ApplyOrphanAttachment(
        CandidatePools pools,
        List<DatRecordEntry> familyCandidates,
        ref int familyCandidateIndex,
        IReadOnlyDictionary<string, DatRecordEntry> datRecordsByDocId,
        IReadOnlyDictionary<string, OptDocEntry> optDocsByKey,
        Random random,
        List<ChaosAnomaly> datAnomalies,
        List<ChaosAnomaly> optAnomalies,
        string datFileName,
        string optFileName,
        List<string> headers,
        ref int parentIdIndex)
    {
        var datRecords = pools.DatRecords;
        var optDocs = pools.OptDocs;
        var targetedRecords = pools.TargetedRecords;
        if (datRecords.Count == 0 || optDocs.Count == 0)
        {
            return;
        }

        var childRec = FindFamilyCandidate(
            datRecords,
            familyCandidates,
            ref familyCandidateIndex,
            targetedRecords,
            datRecordsByDocId,
            requireActiveParent: true);
        if (childRec is not null
            && datRecordsByDocId.TryGetValue(childRec.ParentId, out var parentRec)
            && datRecords.IsActive(parentRec)
            && !targetedRecords.Contains(parentRec))
        {
            pools.RemoveDatRecord(parentRec);
            pools.MarkDatTargeted(childRec);
            pools.MarkDatTargeted(parentRec);

            var optParent = FindMatchingOptForDat(optDocsByKey, parentRec)
                ?? optDocs[Math.Min(Math.Max(childRec.ActiveIndex, 0), optDocs.Count - 1)];
            string parentIdColumnName = parentIdIndex >= 0 ? headers[parentIdIndex] : "PARENTDOCID";

            datAnomalies.Add(new ChaosAnomaly
            {
                File = datFileName,
                LineNumber = childRec.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = childRec.DocId,
                Column = parentIdColumnName,
                ErrorType = "orphan-attachment",
                Description = $"Attachment row '{childRec.DocId}' has no parent row in DAT (parent '{parentRec.DocId}' dropped).",
                Peer = new ChaosAnomalyPeer
                {
                    File = optFileName,
                    LineNumber = optParent.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = optParent.DocKey,
                    Column = "DocBreak",
                },
            });

            optAnomalies.Add(new ChaosAnomaly
            {
                File = optFileName,
                LineNumber = optParent.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optParent.DocKey,
                Column = "DocBreak",
                ErrorType = "orphan-attachment",
                Description = $"Parent document '{optParent.DocKey}' retained in OPT while dropped from DAT, orphaning attachment child '{childRec.DocId}'.",
                Peer = new ChaosAnomalyPeer
                {
                    File = datFileName,
                    LineNumber = childRec.LineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = childRec.DocId,
                    Column = parentIdColumnName,
                },
            });

            return;
        }

        var targetRec = pools.FindRandomUnprocessedDatRecord(random);
        if (targetRec is null)
        {
            return;
        }

        parentIdIndex = EnsureParentIdColumn(parentIdIndex, headers, datRecords);
        string orphanParentIdColumnName = headers[parentIdIndex];
        string missingParentId = "DOC_PARENT_MISSING";
        targetRec.ParentId = missingParentId;
        SetField(targetRec.Fields, parentIdIndex, missingParentId);
        targetRec.IsDirty = true;

        var optPeer = FindMatchingOptForDat(optDocsByKey, targetRec)
            ?? optDocs[Math.Min(Math.Max(targetRec.ActiveIndex, 0), optDocs.Count - 1)];

        datAnomalies.Add(new ChaosAnomaly
        {
            File = datFileName,
            LineNumber = targetRec.LineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = targetRec.DocId,
            Column = orphanParentIdColumnName,
            ErrorType = "orphan-attachment",
            Description = $"Attachment row '{targetRec.DocId}' references non-existent parent '{missingParentId}'.",
            Peer = new ChaosAnomalyPeer
            {
                File = optFileName,
                LineNumber = optPeer.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optPeer.DocKey,
                Column = "DocBreak",
            },
        });

        optAnomalies.Add(new ChaosAnomaly
        {
            File = optFileName,
            LineNumber = optPeer.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = optPeer.DocKey,
            Column = "DocBreak",
            ErrorType = "orphan-attachment",
            Description = $"Orphaned family anomaly coordinated with DAT record '{targetRec.DocId}'.",
            Peer = new ChaosAnomalyPeer
            {
                File = datFileName,
                LineNumber = targetRec.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = targetRec.DocId,
                Column = orphanParentIdColumnName,
            },
        });

        pools.MarkDatTargeted(targetRec);
    }

    private static void ApplyMissingChild(
        CandidatePools pools,
        List<DatRecordEntry> familyCandidates,
        ref int familyCandidateIndex,
        IReadOnlyDictionary<string, DatRecordEntry> datRecordsByDocId,
        IReadOnlyDictionary<string, OptDocEntry> optDocsByKey,
        Random random,
        List<ChaosAnomaly> datAnomalies,
        List<ChaosAnomaly> optAnomalies,
        string datFileName,
        string optFileName,
        List<string> headers,
        ref int endAttachIndex)
    {
        var datRecords = pools.DatRecords;
        var optDocs = pools.OptDocs;
        var targetedRecords = pools.TargetedRecords;
        if (datRecords.Count == 0 || optDocs.Count == 0)
        {
            return;
        }

        while (true)
        {
            var childRec = FindFamilyCandidate(
                datRecords,
                familyCandidates,
                ref familyCandidateIndex,
                targetedRecords,
                datRecordsByDocId,
                requireActiveParent: false);
            if (childRec is null)
            {
                break;
            }

            var optChild = FindMatchingOptForDat(optDocsByKey, childRec);
            if (optChild is null)
            {
                continue;
            }

            pools.RemoveDatRecord(childRec);
            string familyEndAttachColumnName = endAttachIndex >= 0 ? headers[endAttachIndex] : "ENDATTACH";

            datAnomalies.Add(new ChaosAnomaly
            {
                File = datFileName,
                LineNumber = childRec.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = childRec.DocId,
                Column = familyEndAttachColumnName,
                ErrorType = "missing-child",
                Description = $"Parent document '{childRec.ParentId}' missing child attachment '{childRec.DocId}' in DAT.",
                Peer = new ChaosAnomalyPeer
                {
                    File = optFileName,
                    LineNumber = optChild.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = optChild.DocKey,
                    Column = "DocBreak",
                },
            });

            optAnomalies.Add(new ChaosAnomaly
            {
                File = optFileName,
                LineNumber = optChild.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optChild.DocKey,
                Column = "DocBreak",
                ErrorType = "missing-child",
                Description = $"Child attachment '{optChild.DocKey}' missing from DAT but present in OPT.",
                Peer = new ChaosAnomalyPeer
                {
                    File = datFileName,
                    LineNumber = childRec.LineNumber.ToString(CultureInfo.InvariantCulture),
                    RecordID = childRec.DocId,
                    Column = familyEndAttachColumnName,
                },
            });

            pools.MarkDatTargeted(childRec);
            return;
        }

        if (datRecords.Count < 2 || optDocs.Count < 2)
        {
            return;
        }

        var matchedTarget = pools.FindRandomUnprocessedMatchedDatRecord(optDocsByKey, random);
        if (matchedTarget is null)
        {
            return;
        }

        var (childRecord, fallbackOptChild) = matchedTarget.Value;

        var parentRecord = datRecords[0];
        if (ReferenceEquals(parentRecord, childRecord))
        {
            parentRecord = datRecords[1];
        }

        endAttachIndex = EnsureEndAttachColumn(endAttachIndex, headers, datRecords);
        string endAttachColumnName = headers[endAttachIndex];

        string childEndId = string.IsNullOrEmpty(childRecord.Bates) ? childRecord.DocId : childRecord.Bates;
        SetField(parentRecord.Fields, endAttachIndex, childEndId);
        parentRecord.IsDirty = true;

        pools.RemoveDatRecord(childRecord);

        datAnomalies.Add(new ChaosAnomaly
        {
            File = datFileName,
            LineNumber = childRecord.LineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = childRecord.DocId,
            Column = endAttachColumnName,
            ErrorType = "missing-child",
            Description = $"Parent document '{parentRecord.DocId}' references missing DAT child '{childRecord.DocId}', which remains in OPT.",
            Peer = new ChaosAnomalyPeer
            {
                File = optFileName,
                LineNumber = fallbackOptChild.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = fallbackOptChild.DocKey,
                Column = "DocBreak",
            },
        });

        optAnomalies.Add(new ChaosAnomaly
        {
            File = optFileName,
            LineNumber = fallbackOptChild.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = fallbackOptChild.DocKey,
            Column = "DocBreak",
            ErrorType = "missing-child",
            Description = $"OPT child '{fallbackOptChild.DocKey}' remains present while its DAT record '{childRecord.DocId}' is missing.",
            Peer = new ChaosAnomalyPeer
            {
                File = datFileName,
                LineNumber = childRecord.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = childRecord.DocId,
                Column = endAttachColumnName,
            },
        });

        pools.MarkDatTargeted(childRecord);
    }

    private static void ApplyBrokenParent(
        CandidatePools pools,
        List<DatRecordEntry> familyCandidates,
        ref int familyCandidateIndex,
        IReadOnlyDictionary<string, DatRecordEntry> datRecordsByDocId,
        IReadOnlyDictionary<string, OptDocEntry> optDocsByKey,
        Random random,
        List<ChaosAnomaly> datAnomalies,
        List<ChaosAnomaly> optAnomalies,
        string datFileName,
        string optFileName,
        List<string> headers,
        ref int parentIdIndex)
    {
        var datRecords = pools.DatRecords;
        var optDocs = pools.OptDocs;
        var targetedRecords = pools.TargetedRecords;
        if (datRecords.Count == 0 || optDocs.Count == 0)
        {
            return;
        }

        var targetRec = FindFamilyCandidate(
            datRecords,
            familyCandidates,
            ref familyCandidateIndex,
            targetedRecords,
            datRecordsByDocId,
            requireActiveParent: false)
            ?? pools.FindRandomUnprocessedDatRecord(random);
        if (targetRec is null)
        {
            return;
        }
        parentIdIndex = EnsureParentIdColumn(parentIdIndex, headers, datRecords);
        string parentIdColumnName = headers[parentIdIndex];
        string corruptParent = "INVALID_PARENT_PTR";
        targetRec.ParentId = corruptParent;
        SetField(targetRec.Fields, parentIdIndex, corruptParent);
        targetRec.IsDirty = true;
        AddFamilyCandidate(targetRec, familyCandidates);

        var optPeer = FindMatchingOptForDat(optDocsByKey, targetRec)
            ?? optDocs[Math.Min(Math.Max(targetRec.ActiveIndex, 0), optDocs.Count - 1)];

        datAnomalies.Add(new ChaosAnomaly
        {
            File = datFileName,
            LineNumber = targetRec.LineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = targetRec.DocId,
            Column = parentIdColumnName,
            ErrorType = "broken-parent",
            Description = $"Broken parent pointer on child record '{targetRec.DocId}': PARENTDOCID corrupted to '{corruptParent}'.",
            Peer = new ChaosAnomalyPeer
            {
                File = optFileName,
                LineNumber = optPeer.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = optPeer.DocKey,
                Column = "DocBreak",
            },
        });

        optAnomalies.Add(new ChaosAnomaly
        {
            File = optFileName,
            LineNumber = optPeer.BreakLineNumber.ToString(CultureInfo.InvariantCulture),
            RecordID = optPeer.DocKey,
            Column = "DocBreak",
            ErrorType = "broken-parent",
            Description = $"Coordinated broken parent pointer for child record '{optPeer.DocKey}'.",
            Peer = new ChaosAnomalyPeer
            {
                File = datFileName,
                LineNumber = targetRec.LineNumber.ToString(CultureInfo.InvariantCulture),
                RecordID = targetRec.DocId,
                Column = parentIdColumnName,
            },
        });

        pools.MarkDatTargeted(targetRec);
    }

    private static DatRecordEntry? FindFamilyCandidate(
        ActiveDatRecords records,
        IReadOnlyList<DatRecordEntry> candidates,
        ref int candidateIndex,
        HashSet<DatRecordEntry> targetedRecords,
        IReadOnlyDictionary<string, DatRecordEntry> recordsByDocId,
        bool requireActiveParent)
    {
        while (candidateIndex < candidates.Count)
        {
            var candidate = candidates[candidateIndex];
            if (!records.IsActive(candidate)
                || targetedRecords.Contains(candidate)
                || string.IsNullOrEmpty(candidate.ParentId))
            {
                candidateIndex++;
                continue;
            }

            if (requireActiveParent
                && (!recordsByDocId.TryGetValue(candidate.ParentId, out var parent)
                    || !records.IsActive(parent)
                    || targetedRecords.Contains(parent)
                    || ReferenceEquals(candidate, parent)))
            {
                candidateIndex++;
                continue;
            }

            candidateIndex++;
            return candidate;
        }

        return null;
    }

    private static void AddFamilyCandidate(DatRecordEntry record, List<DatRecordEntry> familyCandidates)
    {
        if (!record.IsFamilyCandidate)
        {
            record.IsFamilyCandidate = true;
            familyCandidates.Add(record);
        }
    }

    private static void SetField(List<string> fields, int index, string value)
    {
        while (fields.Count <= index)
        {
            fields.Add(string.Empty);
        }

        fields[index] = value;
    }

    private static int EnsureColumn(
        int columnIndex,
        Func<IReadOnlyList<string>, int> findColumn,
        string columnName,
        List<string> headers,
        ActiveDatRecords records)
    {
        if (columnIndex >= 0)
        {
            return columnIndex;
        }

        columnIndex = findColumn(headers);
        if (columnIndex >= 0)
        {
            return columnIndex;
        }

        headers.Add(columnName);
        foreach (var record in records.OriginalOrder)
        {
            while (record.Fields.Count < headers.Count - 1)
            {
                record.Fields.Add(string.Empty);
            }

            record.Fields.Add(string.Empty);
        }

        return headers.Count - 1;
    }

    private static int EnsureParentIdColumn(int columnIndex, List<string> headers, ActiveDatRecords records) =>
        EnsureColumn(columnIndex, FindParentIdColumn, "PARENTDOCID", headers, records);

    private static int EnsureEndAttachColumn(int columnIndex, List<string> headers, ActiveDatRecords records) =>
        EnsureColumn(columnIndex, FindEndAttachColumn, "ENDATTACH", headers, records);

    private static int FindParentIdColumn(IReadOnlyList<string> headers) =>
        DatOptDocumentMatcher.FindColumnIndex(headers, "PARENTDOCID", "Parent Doc ID");

    private static int FindEndAttachColumn(IReadOnlyList<string> headers) =>
        DatOptDocumentMatcher.FindColumnIndex(headers, "ENDATTACH", "END_ATTACH", "END ATTACH");

    // Page-suffix mode keys a one-page document's first page as {Bates}_001 (REQ-239). A key that is a DAT
    // record's document identity, its Bates number or its DocId when the record has no Bates, is that
    // document's own key, so it is kept as is. A DocId such as ABC_001 on a record with Bates ABC is not an
    // identity, so it still names the first page of ABC.
    private static string DocumentKeyOf(string optDocKey, IReadOnlySet<string> datDocumentKeys)
    {
        if (!optDocKey.EndsWith(DatOptDocumentMatcher.FirstPageSuffix, StringComparison.OrdinalIgnoreCase) || datDocumentKeys.Contains(optDocKey))
        {
            return optDocKey;
        }

        return optDocKey[..^DatOptDocumentMatcher.FirstPageSuffix.Length];
    }

    private static OptDocEntry? FindMatchingOptForDat(
        IReadOnlyDictionary<string, OptDocEntry> documentsByKey,
        DatRecordEntry datRecord)
    {
        return DatOptDocumentMatcher.FindMatchingOptByKey(documentsByKey, datRecord.Bates)
            ?? DatOptDocumentMatcher.FindMatchingOptByKey(documentsByKey, datRecord.DocId);
    }

    private static string ReplaceVolumeInPath(string path, string newVolume)
    {
        var sep = path.Contains('/', StringComparison.Ordinal) ? '/' : '\\';
        var parts = path.Split(new[] { '/', '\\' }, StringSplitOptions.None);
        bool replaced = false;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].StartsWith("VOL", StringComparison.OrdinalIgnoreCase))
            {
                parts[i] = newVolume;
                replaced = true;
                break;
            }
        }

        if (!replaced)
        {
            return $"IMAGES{sep}{newVolume}{sep}{parts[^1]}";
        }

        return string.Join(sep.ToString(), parts);
    }
}
