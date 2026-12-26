using System.Buffers;
using System.Text;
using System.Text.Json;
using Zipper.LoadFiles;

namespace Zipper;

/// <summary>
/// Generates the companion _properties.json audit file emitted with every generated Load File in every generation mode.
/// The chaos anomaly manifest is populated whenever the run injects Anomalies (including Production Set and Standard Mode native-file chaos).
/// </summary>
internal static class LoadFileAuditWriter
{
    private const int WriterFlushThresholdBytes = 65536;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
    };

    /// <summary>
    /// Writes the properties JSON file.
    /// </summary>
    /// <param name="outputPath">Path to the generated load file.</param>
    /// <param name="request">File generation request.</param>
    /// <param name="composedRecords">The generated records.</param>
    /// <param name="anomalies">List of chaos anomalies (empty if chaos disabled).</param>
    /// <param name="format">The explicit load file format.</param>
    /// <returns>Path to the generated properties file.</returns>
    public static async Task<string> WriteAsync(
        string outputPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        IReadOnlyList<ChaosAnomaly>? anomalies = null,
        LoadFileFormat? format = null)
    {
        var propertiesPath = Path.ChangeExtension(outputPath, null) + "_properties.json";
        await EmitAsync(outputPath, propertiesPath, request, composedRecords,
            path => new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, PerformanceConstants.DefaultBufferSize, true),
            anomalies, format).ConfigureAwait(false);

        return propertiesPath;
    }

    /// <summary>
    /// Emits an Audit File and its eligible Chaos Expectation Sidecar to caller-owned targets.
    /// </summary>
    internal static async Task EmitAsync(
        string outputPath,
        string auditPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> records,
        Func<string, Stream> openTarget,
        IReadOnlyList<ChaosAnomaly>? anomalies = null,
        LoadFileFormat? format = null,
        long? totalRecordsOverride = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var auditStream = openTarget(auditPath);
        await using (auditStream.ConfigureAwait(false))
        {
            await WriteAuditJsonAsync(auditStream, outputPath, request, records, anomalies, format, totalRecordsOverride, cancellationToken).ConfigureAwait(false);
        }

        if (request.Chaos.ChaosMode && anomalies is not null
            && !ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sidecarStream = openTarget(ExpectationSidecarPath(auditPath));
            await using (sidecarStream.ConfigureAwait(false))
            {
                await WriteExpectationSidecarJsonAsync(sidecarStream, outputPath, request, records, anomalies, format, totalRecordsOverride, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Returns the Chaos expectation sidecar path for an Audit File path.
    /// Sidecars keep the Audit File's base name so DAT and OPT sidecars cannot collide.
    /// </summary>
    public static string ExpectationSidecarPath(string auditPath)
    {
        ArgumentNullException.ThrowIfNull(auditPath);
        const string suffix = "_properties.json";
        return auditPath.EndsWith(suffix, StringComparison.Ordinal)
            ? string.Concat(auditPath.AsSpan(0, auditPath.Length - suffix.Length), "_chaos_expectations.json")
            : auditPath + "_chaos_expectations.json";
    }

    /// <summary>
    /// Generates the schema-versioned Chaos expectation sidecar: per anomaly, the expected
    /// consumer outcome class, affected record and columns, and the invariants that must hold.
    /// </summary>
    /// <param name="outputPath">Path to the generated load file.</param>
    /// <param name="request">File generation request.</param>
    /// <param name="composedRecords">The generated records.</param>
    /// <param name="anomalies">List of chaos anomalies.</param>
    /// <param name="format">The explicit load file format.</param>
    /// <param name="expectedDataRecords">The produced data-record count when it differs from the clean count.</param>
    /// <returns>The expectation sidecar JSON string.</returns>
    public static string GenerateExpectationSidecarJson(
        string outputPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        IReadOnlyList<ChaosAnomaly>? anomalies,
        LoadFileFormat? format = null,
        long? expectedDataRecords = null)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using var writer = new Utf8JsonWriter(buffer, WriterOptions);
        WriteExpectationHeader(writer, outputPath, request, composedRecords, anomalies, format, expectedDataRecords);
        if (anomalies is not null)
        {
            for (int i = 0; i < anomalies.Count; i++)
            {
                WriteExpectationAnomaly(writer, anomalies[i]);
            }
        }

        WriteExpectationFooter(writer);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static async Task WriteExpectationSidecarJsonAsync(
        Stream stream,
        string outputPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        IReadOnlyList<ChaosAnomaly>? anomalies,
        LoadFileFormat? format,
        long? expectedDataRecords,
        CancellationToken cancellationToken)
    {
        await using var writer = new Utf8JsonWriter(stream, WriterOptions);
        WriteExpectationHeader(writer, outputPath, request, composedRecords, anomalies, format, expectedDataRecords);
        if (anomalies is not null)
        {
            for (int i = 0; i < anomalies.Count; i++)
            {
                WriteExpectationAnomaly(writer, anomalies[i]);
                if (writer.BytesPending >= WriterFlushThresholdBytes)
                {
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        WriteExpectationFooter(writer);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void WriteExpectationHeader(
        Utf8JsonWriter writer,
        string outputPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        IReadOnlyList<ChaosAnomaly>? anomalies,
        LoadFileFormat? format,
        long? expectedDataRecords)
    {
        var activeFormat = format ?? (request.LoadFile.Formats.Count > 0 ? request.LoadFile.Formats[0] : LoadFileFormat.Dat);
        long expectedRecords = expectedDataRecords ?? ComputeRecordCounts(request, composedRecords, activeFormat).TotalRecords;

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion"u8, 1);
        writer.WriteString("loadFile"u8, Path.GetFileName(outputPath));
        writer.WriteString("loadFileFormat"u8, FormatCode(activeFormat));
        writer.WriteNumber("totalAnomalies"u8, anomalies?.Count ?? 0);
        writer.WritePropertyName("invariants"u8);
        writer.WriteStartObject();
        writer.WriteNumber("expectedDataRecords"u8, expectedRecords);
        writer.WriteBoolean("remainingRecordsParseCleanly"u8, true);
        writer.WriteEndObject();
        writer.WritePropertyName("anomalies"u8);
        writer.WriteStartArray();
    }

    private static void WriteExpectationAnomaly(Utf8JsonWriter writer, ChaosAnomaly anomaly)
    {
        writer.WriteStartObject();
        if (anomaly.File is not null)
        {
            writer.WriteString("file"u8, anomaly.File);
        }

        if (anomaly.Location is not null)
        {
            writer.WriteString("location"u8, anomaly.Location);
        }

        if (anomaly.ErrorType is not null)
        {
            writer.WriteString("errorType"u8, anomaly.ErrorType);
        }

        string outcomeClass = ChaosExpectationOracle.ExpectedOutcomeClass(anomaly.ErrorType ?? string.Empty);
        if (outcomeClass is not null)
        {
            writer.WriteString("outcomeClass"u8, outcomeClass);
        }

        if (anomaly.LineNumber is not null)
        {
            writer.WriteString("lineNumber"u8, anomaly.LineNumber);
        }

        if (anomaly.RecordID is not null)
        {
            writer.WriteString("recordID"u8, anomaly.RecordID);
        }

        writer.WritePropertyName("columns"u8);
        writer.WriteStartArray();
        if (!string.IsNullOrEmpty(anomaly.Column) && !string.Equals(anomaly.Column, "N/A", StringComparison.Ordinal))
        {
            writer.WriteStringValue(anomaly.Column);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteExpectationFooter(Utf8JsonWriter writer)
    {
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Computes total lines and builds the ChaosEngine for the specified format.
    /// </summary>
    public static ChaosEngine? BuildChaosEngine(
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        LoadFileFormat format)
    {
        if (ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario))
        {
            return null;
        }

        var (_, totalLines) = ComputeRecordCounts(request, composedRecords, format);
        return ChaosEngineBuilder.Build(request, totalLines, format, composedRecords);
    }

    internal static (long TotalRecords, long TotalLines) ComputeRecordCounts(
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        LoadFileFormat format)
    {
        long totalRecords;
        if (composedRecords.Count == 0 && request.Output.FileCount > 0)
        {
            totalRecords = format == LoadFileFormat.Opt
                ? SimulateOptRecordCount(request)
                : SimulateNonOptRecordCount(request);
        }
        else
        {
            totalRecords = format switch
            {
                LoadFileFormat.Opt => ComputeOptRecordCount(request, composedRecords),
                _ => ComputeDatRecordCount(request, composedRecords)
            };
        }

        long totalLines = format switch
        {
            LoadFileFormat.Opt => totalRecords,
            LoadFileFormat.EdrmXml => Math.Max(1, totalRecords),
            _ => totalRecords + 1,
        };
        return (totalRecords, totalLines);
    }

    // Simulate* runs only for Loadfile-Only (no composed records); --types is rejected there,
    // so the request-level IsEml gate below is correct for the single-type runs that reach it.
    private static long SimulateOptRecordCount(FileGenerationRequest request)
    {
        long total = 0;
#pragma warning disable S2245
        var random = request.Metadata.Seed.HasValue ? new Random(request.Metadata.Seed.Value + 1) : new Random();
#pragma warning restore S2245
        bool withFamilies = request.Metadata.WithFamilies && request.Output.IsEml && request.LoadFile.AttachmentRate > 0;
        foreach (long i in request.EnumerateRecordIndexes())
        {
            int pageCount = request.Tiff.PageRange.HasValue
                ? TiffMultiPageGenerator.GetPageCount(request.Tiff.PageRange, request.Metadata.Seed, i)
                : random.Next(1, 11);
            total += pageCount;
            if (withFamilies && LoadFiles.FamilyPlan.HasAttachment(request, i))
            {
                total++;
            }
        }
        return total;
    }

    private static long SimulateNonOptRecordCount(FileGenerationRequest request)
    {
        long parentCount = request.SelectedRecordCount;
        if (request.Metadata.WithFamilies && request.Output.IsEml && request.LoadFile.AttachmentRate > 0)
        {
            long childCount = request.SimulatedFamilyChildCount
                ?? LoadFiles.FamilyPlan.GetSimulatedChildCount(request);
            if (request.Output.RecordIndexes is { Count: > 0 })
            {
                childCount = request.EnumerateRecordIndexes().Count(i => LoadFiles.FamilyPlan.HasAttachment(request, i));
            }

            return parentCount + childCount;
        }
        return parentCount;
    }

    private static long ComputeOptRecordCount(FileGenerationRequest request, IReadOnlyCollection<FileData> composedRecords)
    {
        long total = 0;
        bool pageCountEnabled = request.Tiff.ShouldIncludePageCount(request.Output)
            || (request.LoadfileOnly && request.SourceRecords is not null);
        bool withFamilies = request.Metadata.WithFamilies && request.Output.HasFileType("eml");

        foreach (var f in composedRecords)
        {
            // Page expansion applies only to TIFF records in a File Type mix.
            var recordIsTiff = string.Equals(f.WorkItem.EffectiveFileType(request), "tiff", StringComparison.Ordinal);
            total += (pageCountEnabled && recordIsTiff ? Math.Max(1, f.PageCount) : 1) +
                     (withFamilies ? f.GetAttachmentMetadata().Count : 0);
        }
        return total;
    }

    private static long ComputeDatRecordCount(FileGenerationRequest request, IReadOnlyCollection<FileData> composedRecords)
    {
        long total = composedRecords.Count;
        if (request.Metadata.WithFamilies && request.Output.HasFileType("eml"))
        {
            foreach (var f in composedRecords)
            {
                total += f.GetAttachmentMetadata().Count;
            }
        }
        return total;
    }

    /// <summary>
    /// Generates the properties JSON string without writing to disk.
    /// </summary>
    /// <param name="outputPath">Path to the generated load file.</param>
    /// <param name="request">File generation request.</param>
    /// <param name="composedRecords">The generated records.</param>
    /// <param name="anomalies">List of chaos anomalies.</param>
    /// <param name="format">The explicit load file format.</param>
    /// <param name="totalRecordsOverride">The emitted data-record count when output rows were mutated.</param>
    /// <returns>The properties JSON string.</returns>
    public static string GenerateAuditJson(
        string outputPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        IReadOnlyList<ChaosAnomaly>? anomalies = null,
        LoadFileFormat? format = null,
        long? totalRecordsOverride = null)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using var writer = new Utf8JsonWriter(buffer, WriterOptions);
        bool hasAnomalies = WriteAuditHeader(writer, outputPath, request, composedRecords, anomalies, format, totalRecordsOverride);
        if (hasAnomalies)
        {
            for (int i = 0; i < anomalies!.Count; i++)
            {
                WriteAuditAnomaly(writer, anomalies[i]);
            }
        }

        WriteAuditFooter(writer, hasAnomalies);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static async Task WriteAuditJsonAsync(
        Stream stream,
        string outputPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        IReadOnlyList<ChaosAnomaly>? anomalies,
        LoadFileFormat? format,
        long? totalRecordsOverride,
        CancellationToken cancellationToken)
    {
        await using var writer = new Utf8JsonWriter(stream, WriterOptions);
        bool hasAnomalies = WriteAuditHeader(writer, outputPath, request, composedRecords, anomalies, format, totalRecordsOverride);
        if (hasAnomalies)
        {
            for (int i = 0; i < anomalies!.Count; i++)
            {
                WriteAuditAnomaly(writer, anomalies[i]);
                if (writer.BytesPending >= WriterFlushThresholdBytes)
                {
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        WriteAuditFooter(writer, hasAnomalies);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool WriteAuditHeader(
        Utf8JsonWriter writer,
        string outputPath,
        FileGenerationRequest request,
        IReadOnlyCollection<FileData> composedRecords,
        IReadOnlyList<ChaosAnomaly>? anomalies,
        LoadFileFormat? format,
        long? totalRecordsOverride)
    {
        var activeFormat = format ?? (request.LoadFile.Formats.Count > 0 ? request.LoadFile.Formats[0] : LoadFileFormat.Dat);
        var (computedTotalRecords, _) = ComputeRecordCounts(request, composedRecords, activeFormat);
        long totalRecords = totalRecordsOverride ?? computedTotalRecords;
        var formatName = FormatDisplayName(activeFormat);

        string columnDelimiter;
        string quoteDelimiter;
        string newlineDelimiter;
        string multiValueDelimiter;
        string nestedValueDelimiter;
        if (activeFormat is LoadFileFormat.Opt or LoadFileFormat.Csv or LoadFileFormat.EdrmXml)
        {
            columnDelimiter = activeFormat == LoadFileFormat.EdrmXml ? "none" : "char:,";
            quoteDelimiter = activeFormat == LoadFileFormat.Csv ? "char:\"" : "none";
            newlineDelimiter = "none";
            multiValueDelimiter = "none";
            nestedValueDelimiter = "none";
        }
        else
        {
            columnDelimiter = FormatDelimiter(request.Delimiters.ColumnDelimiter);
            quoteDelimiter = string.IsNullOrEmpty(request.Delimiters.QuoteDelimiter) ? "none" : FormatDelimiter(request.Delimiters.QuoteDelimiter);
            newlineDelimiter = FormatDelimiter(request.Delimiters.NewlineDelimiter);
            multiValueDelimiter = FormatDelimiter(request.Delimiters.MultiValueDelimiter);
            nestedValueDelimiter = FormatDelimiter(request.Delimiters.NestedValueDelimiter);
        }

        var encodingName = activeFormat == LoadFileFormat.EdrmXml ? "UTF-8" : request.LoadFile.Encoding;
        if (activeFormat == LoadFileFormat.Opt)
        {
            if (!request.LoadFile.IsEncodingExplicit && string.Equals(request.LoadFile.Encoding, "UTF-8", StringComparison.Ordinal))
            {
                encodingName = "ANSI";
            }
        }

        bool adversarialValues = ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario);
        bool isEnabled = request.Chaos.ChaosMode && (anomalies is not null || adversarialValues);
        string? targetAmount = request.Chaos.ChaosAmount;
        if (string.IsNullOrEmpty(targetAmount) && request.Chaos.ChaosScenario is { } scenarioName)
        {
            targetAmount = ChaosScenarios.GetByName(scenarioName)?.DefaultAmount;
        }

        bool hasAnomalies = anomalies is not null && anomalies.Count > 0;

        writer.WriteStartObject();
        writer.WriteString("fileName"u8, Path.GetFileName(outputPath));
        writer.WriteString("format"u8, formatName);
        writer.WriteNumber("totalRecords"u8, totalRecords);

        writer.WritePropertyName("properties"u8);
        writer.WriteStartObject();
        if (encodingName is not null)
        {
            writer.WriteString("encoding"u8, encodingName);
        }

        writer.WriteString("lineEnding"u8, ResolveAuditLineEnding(request, activeFormat));
        writer.WritePropertyName("delimiters"u8);
        writer.WriteStartObject();
        writer.WriteString("column"u8, columnDelimiter);
        writer.WriteString("quote"u8, quoteDelimiter);
        writer.WriteString("newline"u8, newlineDelimiter);
        writer.WriteString("multiValue"u8, multiValueDelimiter);
        writer.WriteString("nestedValue"u8, nestedValueDelimiter);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WritePropertyName("chaosMode"u8);
        writer.WriteStartObject();
        writer.WriteBoolean("enabled"u8, isEnabled);
        if (isEnabled && targetAmount is not null)
        {
            writer.WriteString("targetAmount"u8, targetAmount);
        }

        writer.WriteNumber("totalAnomalies"u8, anomalies?.Count ?? 0);
        if (hasAnomalies)
        {
            writer.WritePropertyName("injectedAnomalies"u8);
            writer.WriteStartArray();
        }

        return hasAnomalies;
    }

    private static void WriteAuditAnomaly(Utf8JsonWriter writer, ChaosAnomaly anomaly)
    {
        writer.WriteStartObject();
        if (anomaly.File is not null)
        {
            writer.WriteString("file"u8, anomaly.File);
        }

        if (anomaly.LineNumber is not null)
        {
            writer.WriteString("lineNumber"u8, anomaly.LineNumber);
        }

        if (anomaly.RecordID is not null)
        {
            writer.WriteString("recordID"u8, anomaly.RecordID);
        }

        if (anomaly.Column is not null)
        {
            writer.WriteString("column"u8, anomaly.Column);
        }

        if (anomaly.ErrorType is not null)
        {
            writer.WriteString("errorType"u8, anomaly.ErrorType);
        }

        if (anomaly.Description is not null)
        {
            writer.WriteString("description"u8, anomaly.Description);
        }

        if (anomaly.Location is not null)
        {
            writer.WriteString("location"u8, anomaly.Location);
        }

        if (anomaly.Peer is not null)
        {
            writer.WritePropertyName("peer"u8);
            writer.WriteStartObject();
            if (anomaly.Peer.File is not null)
            {
                writer.WriteString("file"u8, anomaly.Peer.File);
            }

            if (anomaly.Peer.LineNumber is not null)
            {
                writer.WriteString("lineNumber"u8, anomaly.Peer.LineNumber);
            }

            if (anomaly.Peer.RecordID is not null)
            {
                writer.WriteString("recordID"u8, anomaly.Peer.RecordID);
            }

            if (anomaly.Peer.Column is not null)
            {
                writer.WriteString("column"u8, anomaly.Peer.Column);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void WriteAuditFooter(Utf8JsonWriter writer, bool hasAnomalies)
    {
        if (hasAnomalies)
        {
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static string FormatDisplayName(LoadFileFormat format) => format switch
    {
        LoadFileFormat.Opt => "OPT (Image)",
        LoadFileFormat.Csv => "CSV (Metadata)",
        LoadFileFormat.EdrmXml => "EDRM-XML (Metadata)",
        LoadFileFormat.Concordance => "Concordance (Metadata)",
        _ => "DAT (Metadata)",
    };

    private static string FormatCode(LoadFileFormat format) => format switch
    {
        LoadFileFormat.Opt => "opt",
        LoadFileFormat.Csv => "csv",
        LoadFileFormat.EdrmXml => "edrmxml",
        LoadFileFormat.Concordance => "concordance",
        _ => "dat",
    };

    private static string ResolveAuditLineEnding(FileGenerationRequest request, LoadFileFormat format)
    {
        if (format == LoadFileFormat.Opt)
        {
            return request.Delimiters.EndOfLine;
        }

        var mode = request switch
        {
            { LoadfileOnly: true } => WriterMode.LoadfileOnly,
            { Production.ProductionSet: true } => WriterMode.ProductionSet,
            _ => WriterMode.Standard,
        };
        // Standard Native File chaos does not change the Load File emitter's line endings.
        var lineEnding = TextOutputPolicy.ResolveEndOfLine(request, format, mode, hasChaos: false);
        return lineEnding switch
        {
            "\r\n" => "CRLF",
            "\n" => "LF",
            _ => "CR",
        };
    }

    private static string FormatDelimiter(string delimiter)
    {
        if (string.IsNullOrEmpty(delimiter))
        {
            return "none";
        }

        int code = delimiter[0];
        if (code < 32 || code > 126)
        {
            return $"ascii:{code}";
        }

        return $"char:{delimiter[0]}";
    }
}
