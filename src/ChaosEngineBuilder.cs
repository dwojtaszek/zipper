namespace Zipper;

/// <summary>
/// Factory for constructing a <see cref="ChaosEngine"/> from a request's chaos configuration.
/// A fresh instance must be created per format because <see cref="ChaosEngine"/> is stateful.
/// </summary>
internal static class ChaosEngineBuilder
{
    private static readonly HashSet<string> DateColumnTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "date", "datetime", "legacydatesent", "legacydatecreated", "emailsentdate", "syntheticemailsentdate",
    };

    /// <summary>
    /// Builds a <see cref="ChaosEngine"/> for the specified request and format,
    /// or returns <c>null</c> when chaos is disabled.
    /// </summary>
    /// <param name="request">The file generation request.</param>
    /// <param name="totalLines">Total line count used by the engine (including header if applicable).</param>
    /// <param name="format">The load file format being written.</param>
    /// <returns>A configured <see cref="ChaosEngine"/>, or <c>null</c> when chaos is not enabled.</returns>
    internal static ChaosEngine? Build(
        FileGenerationRequest request,
        long totalLines,
        LoadFileFormat format,
        IReadOnlyCollection<FileData>? composedRecords = null)
    {
        if (!request.Chaos.ChaosMode)
        {
            return null;
        }

        if (ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario)
            || ChaosScenarios.IsCrossFormat(request.Chaos.ChaosScenario))
        {
            return null;
        }

        string? resolvedTypes = request.Chaos.ChaosTypes;
        string? resolvedAmount = request.Chaos.ChaosAmount;

        if (!string.IsNullOrEmpty(request.Chaos.ChaosScenario))
        {
            var scenario = ChaosScenarios.GetByName(request.Chaos.ChaosScenario);
            if (scenario != null)
            {
                resolvedTypes = string.Join(",", ChaosScenarios.ResolveTypes(scenario, format));
                if (string.IsNullOrEmpty(resolvedAmount))
                {
                    resolvedAmount = scenario.DefaultAmount;
                }
            }
        }

        var eolString = LoadFiles.LoadFileEmitter.GetEolString(request.Delimiters.EndOfLine);
        string chaosColDelim = format == LoadFileFormat.Opt ? "," : request.Delimiters.ColumnDelimiter ?? "\u0014";
        string chaosQuoteDelim = format == LoadFileFormat.Opt ? string.Empty : request.Delimiters.QuoteDelimiter ?? "\u00fe";

        string? cluster = request.Chaos.ChaosCluster;
        int? sliceSize = request.Production.ProductionSet ? request.Production.VolumeSize : null;
        IReadOnlyList<long>? eligibleLines = null;
        if (CustodianIdentity.TryGetClusterNumber(cluster, out int lineCustodian))
        {
            CustodianIdentity.EnsureSeededForCluster(request);
            cluster = null;
            sliceSize = null;
            eligibleLines = EligibleCustodianLines(request, lineCustodian, format, resolvedTypes, composedRecords);
        }

        return new ChaosEngine(
            totalLines,
            resolvedAmount,
            resolvedTypes,
            format,
            chaosColDelim,
            chaosQuoteDelim,
            eolString,
            request.Metadata.Seed,
            GetDateColumnNames(request),
            format == LoadFileFormat.Dat ? request.SourcePaths : null,
            GetDateColumnIndexes(request),
            cluster,
            sliceSize,
            eligibleLines);
    }

    private static List<long> EligibleCustodianLines(
        FileGenerationRequest request,
        int custodianNumber,
        LoadFileFormat format,
        string? chaosTypes,
        IReadOnlyCollection<FileData>? composedRecords)
    {
        bool datRecordCoordinates = UsesDatRecordLineCoordinates(format, chaosTypes);
        var childCounts = ChildCountsByIndex(request, composedRecords);
        var lines = new List<long>();
        long recordRow = 0;
        foreach (long index in request.EnumerateRecordIndexes())
        {
            int rows = FamilyRowCount(request, index, childCounts);
            bool match = CustodianIdentity.NumberFor(request, index) == custodianNumber;
            for (int i = 0; i < rows; i++)
            {
                recordRow++;
                if (match)
                {
                    bool headerInclusive = format is LoadFileFormat.Dat or LoadFileFormat.Csv or LoadFileFormat.Concordance;
                    lines.Add(datRecordCoordinates || !headerInclusive ? recordRow : recordRow + 1);
                }
            }
        }

        return lines;
    }

    private static bool UsesDatRecordLineCoordinates(LoadFileFormat format, string? chaosTypes)
    {
        if (format != LoadFileFormat.Dat)
        {
            return false;
        }

        if (string.IsNullOrEmpty(chaosTypes))
        {
            return chaosTypes is not null;
        }

        return chaosTypes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(type => ChaosAnomalyTypes.DatRecordOnly.Contains(type, StringComparer.OrdinalIgnoreCase));
    }

    private static IReadOnlyDictionary<long, int>? ChildCountsByIndex(
        FileGenerationRequest request,
        IReadOnlyCollection<FileData>? composedRecords)
    {
        if (composedRecords is not { Count: > 0 } || !request.Metadata.WithFamilies)
        {
            return null;
        }

        return composedRecords.ToDictionary(
            file => file.WorkItem.Index,
            file => string.Equals(file.WorkItem.EffectiveFileType(request), "eml", StringComparison.Ordinal)
                ? file.GetAttachmentMetadata().Count
                : 0);
    }

    private static int FamilyRowCount(
        FileGenerationRequest request,
        long index,
        IReadOnlyDictionary<long, int>? childCounts)
    {
        if (childCounts is not null)
        {
            return 1 + childCounts.GetValueOrDefault(index);
        }

        return 1 + (LoadFiles.FamilyPlan.HasAttachment(request, index) ? 1 : 0);
    }

    /// <summary>
    /// Builds a <see cref="ChaosEngine"/> that samples the eml work items of a Standard run,
    /// or returns <c>null</c> when chaos is disabled or no work item is an eml.
    /// </summary>
    internal static ChaosEngine? BuildForStandardEmail(FileGenerationRequest request) =>
        BuildForStandardWorkItems(request, "eml", ChaosAnomalyTypes.Email);

    /// <summary>
    /// Builds a <see cref="ChaosEngine"/> that samples the tiff work items of a Standard run,
    /// or returns <c>null</c> when chaos is disabled or no work item is a tiff.
    /// </summary>
    internal static ChaosEngine? BuildForStandardTiff(FileGenerationRequest request) =>
        BuildForStandardWorkItems(request, "tiff", ChaosAnomalyTypes.Tiff);

    /// <summary>
    /// Builds a <see cref="ChaosEngine"/> that samples the eml work items of a Production Set,
    /// or returns <c>null</c> when chaos is disabled or no work item is an eml.
    /// </summary>
    internal static ChaosEngine? BuildForProductionEmail(FileGenerationRequest request, IReadOnlyList<ProductionNativeFilePlan> plans) =>
        BuildForProductionWorkItems(request, plans, "eml", ChaosAnomalyTypes.Email);

    /// <summary>
    /// Builds a <see cref="ChaosEngine"/> that samples the tiff work items of a Production Set,
    /// or returns <c>null</c> when chaos is disabled or no work item is a tiff.
    /// </summary>
    internal static ChaosEngine? BuildForProductionTiff(FileGenerationRequest request, IReadOnlyList<ProductionNativeFilePlan> plans) =>
        BuildForProductionWorkItems(request, plans, "tiff", ChaosAnomalyTypes.Tiff);

    private static ChaosEngine? BuildForStandardWorkItems(FileGenerationRequest request, string fileType, IReadOnlyList<string> workItemTypes)
    {
        if (!request.Chaos.ChaosMode)
        {
            return null;
        }

        var output = request.Output;
        var sourceRecords = request.SourceRecords;
        if (sourceRecords is null && output.FileTypePlan is null)
        {
            if (!IsFileType(output.FileTypeLower, fileType))
            {
                return null;
            }

            bool soleCluster = CustodianIdentity.TryGetClusterNumber(request.Chaos.ChaosCluster, out int soleTypeCustodian);
            var soleTypeIndexes = EligibleIndexes(
                request, output.FileCount, _ => fileType, fileType, soleCluster, soleTypeCustodian);
            return BuildForWorkItems(
                request,
                soleTypeIndexes.Count,
                soleTypeIndexes,
                workItemTypes,
                clusterOverride: soleCluster ? null : "");
        }

        // Source Records carry their own File Type; an empty one falls back to the request-level type.
        string FileTypeAt(long index) => sourceRecords is null
            ? output.ResolveFileType(index)
            : string.IsNullOrEmpty(sourceRecords[(int)(index - 1)].FileType)
                ? output.FileTypeLower
                : sourceRecords[(int)(index - 1)].FileType;

        bool clusterCustodian = CustodianIdentity.TryGetClusterNumber(request.Chaos.ChaosCluster, out int custodianNumber);
        var indexes = EligibleIndexes(request, output.FileCount, FileTypeAt, fileType, clusterCustodian, custodianNumber);
        return BuildForWorkItems(request, indexes.Count, indexes, workItemTypes, clusterOverride: clusterCustodian ? null : "");
    }

    private static List<long> EligibleIndexes(
        FileGenerationRequest request,
        long fileCount,
        Func<long, string> fileTypeAt,
        string fileType,
        bool clusterCustodian,
        int custodianNumber)
    {
        var indexes = new List<long>();
        for (long index = 1; index <= fileCount; index++)
        {
            if (IsSelectedIndex(request, index)
                && IsFileType(fileTypeAt(index), fileType)
                && (!clusterCustodian || CustodianIdentity.NumberFor(request, index) == custodianNumber))
            {
                indexes.Add(index);
            }
        }

        return indexes;
    }

    private static ChaosEngine? BuildForProductionWorkItems(
        FileGenerationRequest request,
        IReadOnlyList<ProductionNativeFilePlan> plans,
        string fileType,
        IReadOnlyList<string> workItemTypes)
    {
        if (!request.Chaos.ChaosMode)
        {
            return null;
        }

        if (TryGetVolumeNumber(request.Chaos.ChaosCluster, out int volumeNumber))
        {
            var volumeIndexes = ProductionSetOrchestrator.EligibleWorkItemIndexesInVolume(request, plans, volumeNumber, fileType)
                .Where(index => IsSelectedIndex(request, index))
                .ToList();
            return BuildForWorkItems(request, volumeIndexes.Count, volumeIndexes, workItemTypes, clusterOverride: null);
        }

        if (CustodianIdentity.TryGetClusterNumber(request.Chaos.ChaosCluster, out int custodianNumber))
        {
            CustodianIdentity.EnsureSeededForCluster(request);
            var custodianIndexes = plans
                .Where(plan => IsSelectedIndex(request, plan.Index + 1)
                    && IsFileType(plan.FileType, fileType)
                    && CustodianIdentity.NumberFor(request, plan.Index + 1) == custodianNumber)
                .Select(plan => plan.Index + 1)
                .ToList();
            return BuildForWorkItems(request, custodianIndexes.Count, custodianIndexes, workItemTypes, clusterOverride: null);
        }

        // Production plans are 0-based; work item indexes are 1-based.
        var indexes = plans
            .Where(plan => IsSelectedIndex(request, plan.Index + 1) && IsFileType(plan.FileType, fileType))
            .Select(plan => plan.Index + 1)
            .ToList();
        return BuildForWorkItems(request, indexes.Count, indexes, workItemTypes);
    }

    private static bool TryGetVolumeNumber(string? chaosCluster, out int volumeNumber)
    {
        volumeNumber = 0;
        if (string.IsNullOrWhiteSpace(chaosCluster))
        {
            return false;
        }

        string trimmed = chaosCluster.Trim();
        int sep = trimmed.IndexOf(':', StringComparison.Ordinal);
        if (sep <= 0)
        {
            return false;
        }

        if (!string.Equals(trimmed[..sep], "volume", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return int.TryParse(trimmed[(sep + 1)..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out volumeNumber)
            && volumeNumber > 0;
    }

    private static ChaosEngine? BuildForWorkItems(
        FileGenerationRequest request,
        long totalItems,
        IReadOnlyList<long>? itemIndexes,
        IReadOnlyList<string> workItemTypes,
        string? clusterOverride = "")
    {
        if (totalItems <= 0)
        {
            return null;
        }

        if (ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario)
            || ChaosScenarios.IsCrossFormat(request.Chaos.ChaosScenario))
        {
            return null;
        }

        string? cluster = clusterOverride == "" ? request.Chaos.ChaosCluster : clusterOverride;
        return new ChaosEngine(
            totalItems,
            request.Chaos.ChaosAmount,
            request.Chaos.ChaosTypes,
            workItemTypes,
            request.Metadata.Seed,
            itemIndexes,
            request.Bates is null ? null : BatesSequence.FromConfig(request.Bates),
            cluster);
    }

    private static bool IsSelectedIndex(FileGenerationRequest request, long workItemIndex) =>
        request.Output.RecordIndexes is not { Count: > 0 } selected || selected.Contains(workItemIndex);

    private static bool IsFileType(string? fileType, string expected) =>
        string.Equals(fileType, expected, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyCollection<string> GetDateColumnNames(FileGenerationRequest request)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (request.Metadata.ColumnProfile is not null)
        {
            return columns;
        }

        if (request.LoadfileOnly && request.SourceRecords is null)
        {
            columns.Add("Date Sent");
            columns.Add("EmailSentDate");
        }
        else
        {
            if (request.Metadata.ShouldIncludeMetadataColumns(request.Output))
            {
                columns.Add("Date Sent");
            }

            if (request.Metadata.ShouldIncludeEmlColumns(request.Output))
            {
                columns.Add("Sent Date");
                columns.Add("EmailSentDate");
            }

            if (request.Metadata.ShouldIncludeCollectionMetadataColumns())
            {
                columns.Add("Collection Date");
            }
        }

        return columns;
    }

    private static IReadOnlySet<int>? GetDateColumnIndexes(FileGenerationRequest request)
    {
        if (request.Metadata.ColumnProfile is not { } profile)
        {
            return null;
        }

        return profile.Columns
            .Select((column, index) => (Column: column, Index: index))
            .Where(column => DateColumnTypes.Contains(column.Column.Type))
            .Select(column => column.Index)
            .ToHashSet();
    }
}
