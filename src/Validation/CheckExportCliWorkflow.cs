using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zipper.Config;
using Zipper.RoundTrip;

namespace Zipper.Validation;

/// <summary>
/// Pre-dispatch CLI short-circuit for <c>--check-export</c> (REQ-284).
/// </summary>
internal static class CheckExportCliWorkflow
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    internal static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (!TryParse(args, out var options, out var error))
        {
            Console.Error.WriteLine($"Error: {error}");
            return 1;
        }

        CheckExportReport report;
        try
        {
            report = await CheckAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        string json = JsonSerializer.Serialize(report, JsonOptions);
        Console.WriteLine(json);
        if (!string.IsNullOrEmpty(options.OutputPath))
        {
            await File.WriteAllTextAsync(options.OutputPath, json, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(options.OracleReportPath))
        {
            var oracle = OracleReport.FromCheckExport(report, options.Directory);
            string oracleJson = JsonSerializer.Serialize(oracle, JsonOptions);
            await File.WriteAllTextAsync(options.OracleReportPath, oracleJson, cancellationToken).ConfigureAwait(false);
        }

        return string.Equals(report.Status, "passed", StringComparison.Ordinal) ? 0 : 1;
    }

    internal static bool TryParse(string[] args, out CheckExportOptions options, out string error)
    {
        options = new CheckExportOptions();
        error = string.Empty;
        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            if (string.Equals(flag, "--check-export", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                options.Directory = args[++i];
            }
            else if (string.Equals(flag, "--seed", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
                {
                    error = $"Invalid value for --seed: '{args[i]}'.";
                    return false;
                }

                options.Seed = seed;
            }
            else if (string.Equals(flag, "--count", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!long.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long count))
                {
                    error = $"Invalid value for --count: '{args[i]}'.";
                    return false;
                }

                options.Count = count;
            }
            else if (string.Equals(flag, "--duplicate-rate", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dup))
                {
                    error = $"Invalid value for --duplicate-rate: '{args[i]}'.";
                    return false;
                }

                options.DuplicateRate = dup;
            }
            else if (string.Equals(flag, "--attachment-rate", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int att))
                {
                    error = $"Invalid value for --attachment-rate: '{args[i]}'.";
                    return false;
                }

                options.AttachmentRate = att;
            }
            else if ((string.Equals(flag, "--type", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(flag, "--output", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(flag, "--oracle-report", StringComparison.OrdinalIgnoreCase))
                && i + 1 < args.Length)
            {
                string value = args[++i];
                if (string.Equals(flag, "--type", StringComparison.OrdinalIgnoreCase))
                {
                    options.FileType = value;
                }
                else if (string.Equals(flag, "--oracle-report", StringComparison.OrdinalIgnoreCase))
                {
                    options.OracleReportPath = value;
                }
                else
                {
                    options.OutputPath = value;
                }
            }
            else
            {
                error = $"--check-export accepts only --check-export <dir>, --seed, --count, --duplicate-rate, --attachment-rate, --type, --output, and --oracle-report. Unexpected: '{flag}'.";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(options.Directory))
        {
            error = "--check-export requires a directory path.";
            return false;
        }

        return true;
    }

    internal static async Task<CheckExportReport> CheckAsync(CheckExportOptions options, CancellationToken cancellationToken)
    {
        var report = new CheckExportReport();
        string exportRoot = Path.GetFullPath(options.Directory);
        if (!Directory.Exists(exportRoot))
        {
            report.Add("identity-unread", "unverified", record: null, exportRoot, "Export directory does not exist.");
            return report.FinalizeStatus();
        }

        var exportRows = ReadDatRows(exportRoot);
        var identities = CollectIdentities(exportRoot, exportRows);
        if (!TryResolvePlan(options, identities, exportRows, out var plan, out var planError))
        {
            report.Add("identity-unread", "unverified", record: null, exportRoot, planError);
            return report.FinalizeStatus();
        }

        report.Seed = plan.Seed;
        foreach (var identity in identities)
        {
            if (identity.Payload.Seed != plan.Seed)
            {
                report.Add(
                    "identity-seed-mismatch",
                    "error",
                    FormatDoc(identity.RecordNumber),
                    identity.Path,
                    $"Identity seed {identity.Payload.Seed} does not match {plan.Seed}.");
            }
        }

        string expectedRoot = await GenerateExpectedAsync(plan, exportRows, cancellationToken).ConfigureAwait(false);
        try
        {
            Compare(report, plan, exportRoot, expectedRoot, exportRows);
        }
        finally
        {
            try
            {
                Directory.Delete(Path.GetDirectoryName(expectedRoot)!, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        var nativeErrors = ProductionSetPostValidator.FindNativePathErrors(exportRoot, AuditRequest());
        Dictionary<string, string>? nativePathToRecord = null;
        foreach (var finding in nativeErrors)
        {
            if (finding.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            {
                report.Add(
                    "native-deleted",
                    "error",
                    RecordFromMessage(finding.Message, finding.ReferencedPath, exportRows, ref nativePathToRecord),
                    finding.ReferencedPath ?? finding.Path,
                    finding.Message);
            }
        }

        return report.FinalizeStatus();
    }

    private static FileGenerationRequest AuditRequest()
        => new()
        {
            LoadFile = new LoadFileConfig(),
            Delimiters = new DelimiterConfig(),
        };

    private static bool TryResolvePlan(
        CheckExportOptions options,
        List<ReadIdentity> identities,
        List<DatRow> exportRows,
        out ResolvedPlan plan,
        out string error)
    {
        plan = default;
        error = string.Empty;
        int? seed = options.Seed;
        long? count = options.Count;
        int? dup = options.DuplicateRate;
        int? att = options.AttachmentRate;
        string? fileType = options.FileType;
        foreach (var identity in identities)
        {
            seed ??= identity.Payload.Seed;
            count ??= identity.Payload.Count;
            dup ??= identity.Payload.DuplicateRate;
            att ??= identity.Payload.AttachmentRate;
        }

        if (seed is null)
        {
            error = "--seed is required when no identity could be read.";
            return false;
        }

        if (count is null)
        {
            if (exportRows.Count == 0)
            {
                error = "--count is required when no identity could be read.";
                return false;
            }

            count = exportRows.Count;
        }

        dup ??= 0;
        att ??= 0;
        fileType ??= InferFileType(options.Directory, exportRows) ?? "eml";
        plan = new ResolvedPlan(seed.Value, count.Value, dup.Value, att.Value, fileType);
        return true;
    }

    private static string? InferFileType(string root, List<DatRow> exportRows)
    {
        foreach (var row in exportRows)
        {
            if (row.ParentDocId.Length > 0)
            {
                continue;
            }

            string ext = Path.GetExtension(NormalizeRelativePath(row.NativePath)).TrimStart('.');
            if (ext.Length > 0)
            {
                return ext.ToLowerInvariant();
            }
        }

        foreach (var row in exportRows)
        {
            string ext = Path.GetExtension(NormalizeRelativePath(row.NativePath)).TrimStart('.');
            if (ext.Length > 0)
            {
                return ext.ToLowerInvariant();
            }
        }

        foreach (var path in EnumerateFiles(root, "NATIVES"))
        {
            var ext = Path.GetExtension(path).TrimStart('.');
            if (ext.Length > 0)
            {
                return ext.ToLowerInvariant();
            }
        }

        return null;
    }

    private static async Task<string> GenerateExpectedAsync(
        ResolvedPlan plan,
        List<DatRow> exportRows,
        CancellationToken cancellationToken)
    {
        var (prefix, digits) = InferBates(exportRows);
        string work = Path.Combine(Path.GetTempPath(), "zipper_check_export_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = plan.Count,
                FileType = plan.FileType,
                OutputPath = work,
                WithText = true,
            },
            Bates = new BatesNumberConfig { Prefix = prefix, Start = 1, Digits = digits },
            Metadata = new MetadataConfig
            {
                Seed = plan.Seed,
                AnswerKey = true,
                DuplicateRate = plan.DuplicateRate,
                RoundTripIdentity = true,
                WithFamilies = exportRows.Any(row => row.BegAttach.Length > 0 || row.ParentDocId.Length > 0),
            },
            LoadFile = new LoadFileConfig { AttachmentRate = plan.AttachmentRate },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "CHK",
                VolumeSize = Math.Max(10, (int)Math.Min(plan.Count, int.MaxValue)),
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), cancellationToken).ConfigureAwait(false);
        return result.ProductionPath;
    }

    private static (string Prefix, int Digits) InferBates(List<DatRow> rows)
    {
        string? sample = rows.Select(row => row.Bates).FirstOrDefault(value => !string.IsNullOrEmpty(value));
        if (string.IsNullOrEmpty(sample))
        {
            return ("DOC", 8);
        }

        int digitStart = sample.Length;
        while (digitStart > 0 && char.IsDigit(sample[digitStart - 1]))
        {
            digitStart--;
        }

        string prefix = sample[..digitStart];
        int digits = sample.Length - digitStart;
        return (string.IsNullOrEmpty(prefix) ? "DOC" : prefix, digits == 0 ? 8 : digits);
    }

    private static void Compare(
        CheckExportReport report,
        ResolvedPlan plan,
        string exportRoot,
        string expectedRoot,
        List<DatRow> exportRows)
    {
        var expectedRows = ReadDatRows(expectedRoot);
        report.Checked.DatRows = exportRows.Count;
        var exportByBates = exportRows
            .Where(row => row.Bates.Length > 0)
            .GroupBy(row => row.Bates, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var expectedNativeHashes = new Lazy<Dictionary<string, string>>(() => IndexArtifactHashes(expectedRoot, "NATIVES"));
        var expectedTextHashes = new Lazy<Dictionary<string, string>>(() => IndexTextHashes(expectedRoot, "TEXT"));
        var expectedImageHashes = new Lazy<Dictionary<string, string>>(() => IndexArtifactHashes(expectedRoot, "IMAGES"));
        var exportByIdentity = new Lazy<Dictionary<(char Kind, long Index), DatRow>>(() => BuildExportIdentityIndex(exportRows));

        var expectedRecordNumbers = expectedRows.Select((_, index) => index + 1L).ToList();
        var exportRecordOrder = new List<long>();
        for (int i = 0; i < expectedRows.Count; i++)
        {
            long recordNumber = i + 1;
            string doc = FormatDoc(recordNumber);
            var expected = expectedRows[i];
            if (!exportByBates.TryGetValue(expected.Bates, out var export))
            {
                var renamed = MatchByIdentity(expectedRoot, expected, exportByIdentity);
                if (renamed is not null)
                {
                    export = renamed;
                    report.Add("renumbered", "info", doc, export.NativePath, "Record identity matches after Bates/filename renumbering.");
                }
                else
                {
                    report.Add("dat-row-dropped", "error", doc, ProductionSetPostValidator.DatRelativePath, $"DAT row for {doc} is missing.");
                    continue;
                }
            }

            exportRecordOrder.Add(recordNumber);
            report.Checked.Natives += CompareArtifact(report, "native-content-swapped", "native-truncated", doc, export.NativePath, Lookup(exportRoot, export.NativePath), Lookup(expectedRoot, expected.NativePath), expectedNativeHashes, truncated: true, identityReadable: actual => actual is not null && TryReadNativeIdentity(actual, out _));
            report.Checked.TextFiles += CompareText(report, doc, export.TextPath, Lookup(exportRoot, export.TextPath), Lookup(expectedRoot, expected.TextPath), expectedTextHashes);
            report.Checked.PageImages += CompareArtifact(report, "page-image-swapped", "page-image-swapped", doc, export.ImagePath, Lookup(exportRoot, export.ImagePath), Lookup(expectedRoot, expected.ImagePath), expectedImageHashes, truncated: false, identityReadable: _ => false);
            CompareDatFields(report, doc, expected, export);
        }

        if (exportRecordOrder.Count == expectedRecordNumbers.Count
            && !exportRecordOrder.SequenceEqual(expectedRecordNumbers)
            && new HashSet<long>(exportRecordOrder).SetEquals(expectedRecordNumbers))
        {
            report.Add("reordered", "info", record: null, ProductionSetPostValidator.DatRelativePath, "DAT row order differs from generation order.");
        }

        if (exportRows.Count == 0)
        {
            var exportNatives = IndexFiles(exportRoot, "NATIVES");
            if (exportNatives.Count > 0)
            {
                ReportLooseCopies(report, exportNatives, plan);
            }
        }
    }

    private static void ReportLooseCopies(CheckExportReport report, Dictionary<string, byte[]> natives, ResolvedPlan plan)
    {
        var groups = new Dictionary<long, List<string>>();
        foreach (var (path, bytes) in natives)
        {
            if (!TryReadNativeIdentity(bytes, out var payload))
            {
                report.Add("identity-unread", "unverified", record: null, path, "Native identity could not be read.");
                continue;
            }

            if (payload.Kind != RoundTripIdentity.KindContent)
            {
                continue;
            }

            if (!groups.TryGetValue(payload.Index, out var members))
            {
                members = [];
                groups[payload.Index] = members;
            }

            members.Add(path);
        }

        foreach (var (contentIndex, members) in groups)
        {
            if (members.Count > 1)
            {
                report.Add(
                    "copy-indistinguishable",
                    "info",
                    FormatDoc(contentIndex),
                    members[0],
                    "ExactCopy natives share a content key and cannot be distinguished without a record key.");
            }
        }

        _ = plan;
    }

    private static int CompareArtifact(
        CheckExportReport report,
        string swapClass,
        string truncateClass,
        string doc,
        string relativePath,
        byte[]? actual,
        byte[]? expected,
        Lazy<Dictionary<string, string>> expectedHashes,
        bool truncated,
        Func<byte[]?, bool> identityReadable)
    {
        if (expected is null)
        {
            return 0;
        }
        if (actual is null)
        {
            report.Add(swapClass == "native-content-swapped" ? "native-deleted" : swapClass, "error", doc, relativePath, "Artifact is missing from the export.");
            return 1;
        }

        if (actual.AsSpan().SequenceEqual(expected))
        {
            report.Counts.Passed++;
            return 1;
        }

        string actualHash = HashBytes(actual);
        if (expectedHashes.Value.TryGetValue(actualHash, out var matchedPath)
            && File.ReadAllBytes(matchedPath).AsSpan().SequenceEqual(actual))
        {
            report.Add(swapClass, "error", doc, relativePath, "Artifact bytes match a different regenerated record.");
            return 1;
        }

        if (truncated && actual.Length < expected.Length)
        {
            report.Add(truncateClass, "error", doc, relativePath, "Native is shorter than the regenerated file.");
            return 1;
        }

        if (!identityReadable(actual))
        {
            report.Add("identity-unread", "unverified", doc, relativePath, "Identity could not be read from the artifact.");
            return 1;
        }

        report.Add(swapClass, "error", doc, relativePath, "Artifact bytes differ from the regenerated record.");
        return 1;
    }

    private static int CompareText(
        CheckExportReport report,
        string doc,
        string relativePath,
        byte[]? actualBytes,
        byte[]? expectedBytes,
        Lazy<Dictionary<string, string>> expectedTextHashes)
    {
        if (expectedBytes is null)
        {
            return 0;
        }
        string expected = NormalizeText(Encoding.UTF8.GetString(expectedBytes));
        if (actualBytes is null)
        {
            report.Add("extracted-text-emptied", "error", doc, relativePath, "Extracted Text is missing.");
            return 1;
        }

        string actual = NormalizeText(Encoding.UTF8.GetString(actualBytes));
        if (actual == expected)
        {
            report.Counts.Passed++;
            return 1;
        }

        if (string.IsNullOrWhiteSpace(actual))
        {
            report.Add("extracted-text-emptied", "error", doc, relativePath, "Extracted Text is empty after stripping identity.");
            return 1;
        }

        string actualHash = HashText(actual);
        if (expectedTextHashes.Value.TryGetValue(actualHash, out var matchedPath)
            && string.Equals(NormalizeText(Encoding.UTF8.GetString(File.ReadAllBytes(matchedPath))), actual, StringComparison.Ordinal))
        {
            report.Add("extracted-text-swapped", "error", doc, relativePath, "Extracted Text matches a different regenerated record.");
            return 1;
        }

        report.Add("extracted-text-swapped", "error", doc, relativePath, "Extracted Text differs from the regenerated record.");
        return 1;
    }

    private static void CompareDatFields(CheckExportReport report, string doc, DatRow expected, DatRow export)
    {
        if (!string.Equals(expected.Custodian, export.Custodian, StringComparison.Ordinal)
            || string.IsNullOrEmpty(export.Custodian))
        {
            if (expected.Custodian.Length > 0)
            {
                report.Add("custodian-blanked", "error", doc, ProductionSetPostValidator.DatRelativePath, "CUSTODIAN differs from the regenerated value.");
            }
        }

        if (!string.Equals(expected.EmailSentDate, export.EmailSentDate, StringComparison.Ordinal)
            && (expected.EmailSentDate.Length > 0 || export.EmailSentDate.Length > 0))
        {
            report.Add("sent-time-shifted", "error", doc, ProductionSetPostValidator.DatRelativePath, "EmailSentDate/DATE differs from the regenerated value.");
        }

        if (!string.Equals(expected.BegAttach, export.BegAttach, StringComparison.Ordinal)
            || !string.Equals(expected.ParentDocId, export.ParentDocId, StringComparison.Ordinal))
        {
            if (expected.BegAttach.Length > 0 || expected.ParentDocId.Length > 0 || export.BegAttach.Length > 0 || export.ParentDocId.Length > 0)
            {
                report.Add("attachment-reparented", "error", doc, ProductionSetPostValidator.DatRelativePath, "Family parent/BEGATTACH differs from the planner.");
            }
        }
    }

    private static DatRow? MatchByIdentity(
        string expectedRoot,
        DatRow expected,
        Lazy<Dictionary<(char Kind, long Index), DatRow>> exportByIdentity)
    {
        var expectedText = Lookup(expectedRoot, expected.TextPath);
        if (expectedText is null || !TryReadTextIdentity(Encoding.UTF8.GetString(expectedText), out var expectedPayload))
        {
            return null;
        }

        return exportByIdentity.Value.TryGetValue((expectedPayload.Kind, expectedPayload.Index), out var export)
            ? export
            : null;
    }

    private static Dictionary<(char Kind, long Index), DatRow> BuildExportIdentityIndex(List<DatRow> exportRows)
    {
        var index = new Dictionary<(char Kind, long Index), DatRow>();
        foreach (var export in exportRows)
        {
            var bytes = Lookup(export.SourceRoot, export.TextPath);
            if (bytes is not null && TryReadTextIdentity(Encoding.UTF8.GetString(bytes), out var payload))
            {
                index.TryAdd((payload.Kind, payload.Index), export);
            }
        }

        return index;
    }

    private static List<ReadIdentity> CollectIdentities(string root, List<DatRow> rows)
    {
        var found = new List<ReadIdentity>();
        foreach (var row in rows)
        {
            TryAdd(found, Lookup(root, row.NativePath), row.NativePath, TryReadNativeIdentity);
            var textBytes = Lookup(root, row.TextPath);
            if (textBytes is not null && TryReadTextIdentity(Encoding.UTF8.GetString(textBytes), out var textPayload))
            {
                found.Add(new ReadIdentity(row.TextPath, textPayload.Index, textPayload));
            }
        }

        if (found.Count == 0)
        {
            foreach (var path in EnumerateFiles(root, "NATIVES"))
            {
                TryAdd(found, File.ReadAllBytes(path), path, TryReadNativeIdentity);
            }

            foreach (var path in EnumerateFiles(root, "TEXT"))
            {
                if (TryReadTextIdentity(File.ReadAllText(path), out var payload))
                {
                    found.Add(new ReadIdentity(path, payload.Index, payload));
                }
            }
        }

        return found;
    }

    private static void TryAdd(
        List<ReadIdentity> found,
        byte[]? bytes,
        string path,
        TryReadNative reader)
    {
        if (bytes is not null && reader(bytes, out var payload))
        {
            found.Add(new ReadIdentity(path, payload.Index, payload));
        }
    }

    private delegate bool TryReadNative(byte[] bytes, out RoundTripPayload payload);

    private static bool TryReadNativeIdentity(byte[] bytes, out RoundTripPayload payload)
    {
        payload = default;
        if (bytes.AsSpan().StartsWith("X-Zipper-RoundTrip:"u8))
        {
            string text = Encoding.ASCII.GetString(bytes);
            int end = text.IndexOf('\n', StringComparison.Ordinal);
            string line = end < 0 ? text : text[..end];
            string value = line["X-Zipper-RoundTrip:".Length..].Trim();
            return RoundTripIdentity.TryParse(value, out payload);
        }

        return false;
    }

    private static bool TryReadTextIdentity(string text, out RoundTripPayload payload)
    {
        payload = default;
        if (!text.StartsWith(RoundTripIdentity.TextPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        int end = text.IndexOf('\n', StringComparison.Ordinal);
        string line = (end < 0 ? text : text[..end]).TrimEnd('\r');
        return RoundTripIdentity.TryParse(line[RoundTripIdentity.TextPrefix.Length..], out payload);
    }

    private static List<DatRow> ReadDatRows(string root)
    {
        string path = Path.Combine(root, ProductionSetPostValidator.DatRelativePath);
        var rows = new List<DatRow>();
        if (!File.Exists(path))
        {
            return rows;
        }

        var encoding = EncodingHelper.GetEncodingOrDefault(null);
        using var reader = new StreamReader(path, encoding);
        if (reader.ReadLine() is not string header)
        {
            return rows;
        }

        char col = '\x14';
        char quote = '\xfe';
        var headers = DatLineParser.Parse(StripBom(header), col, quote);
        var schema = DatOptDocumentMatcher.ResolveDatHeaderSchema(headers);
        int custodian = DatOptDocumentMatcher.FindColumnIndex(headers, "CUSTODIAN", "Custodian");
        int sent = DatOptDocumentMatcher.FindColumnIndex(headers, "EmailSentDate", "Date Sent");
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var fields = DatLineParser.Parse(line, col, quote);
            rows.Add(new DatRow(
                root,
                Field(fields, schema.DocIdIndex),
                Field(fields, schema.BatesIdentityIndex),
                Field(fields, schema.NativePathIndex),
                Field(fields, schema.TextPathIndex),
                Field(fields, schema.ImagePathIndex),
                Field(fields, custodian),
                Field(fields, sent),
                Field(fields, schema.BegAttachIndex),
                Field(fields, schema.ParentDocIdIndex)));
        }

        return rows;
    }

    private static string Field(List<string> fields, int index)
        => index >= 0 && index < fields.Count ? fields[index] : string.Empty;

    private static string StripBom(string line)
        => line.Length > 0 && line[0] == '\uFEFF' ? line[1..] : line;

    private static string NormalizeText(string text)
    {
        if (text.StartsWith('\uFEFF'))
        {
            text = text[1..];
        }

        return RoundTripIdentity.StripExtractedTextStamp(text).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static Dictionary<string, string> IndexArtifactHashes(string root, string folder)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in EnumerateFiles(root, folder))
        {
            map.TryAdd(HashBytes(File.ReadAllBytes(path)), path);
        }

        return map;
    }

    private static Dictionary<string, string> IndexTextHashes(string root, string folder)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in EnumerateFiles(root, folder))
        {
            string normalized = NormalizeText(Encoding.UTF8.GetString(File.ReadAllBytes(path)));
            map.TryAdd(HashText(normalized), path);
        }

        return map;
    }

    private static string HashBytes(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes));

    private static string HashText(string normalized)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

    private static Dictionary<string, byte[]> IndexFiles(string root, string folder)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in EnumerateFiles(root, folder))
        {
            map[path] = File.ReadAllBytes(path);
        }

        return map;
    }

    private static IEnumerable<string> EnumerateFiles(string root, string folder)
    {
        string dir = Path.Combine(root, folder);
        return Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : [];
    }

    private static string NormalizeRelativePath(string relative)
        => relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static byte[]? Lookup(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative))
        {
            return null;
        }

        string path = Path.Combine(root, NormalizeRelativePath(relative));
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private static string FormatDoc(long recordNumber)
        => string.Create(CultureInfo.InvariantCulture, $"DOC{recordNumber:D8}");

    private static string? RecordFromMessage(
        string message,
        string? referencedPath,
        List<DatRow> rows,
        ref Dictionary<string, string>? nativePathToRecord)
    {
        if (rows.Count == 0)
        {
            return null;
        }

        nativePathToRecord ??= BuildNativePathRecordIndex(rows);
        if (!string.IsNullOrEmpty(referencedPath) && nativePathToRecord.TryGetValue(referencedPath, out var byRef))
        {
            return byRef;
        }

        int firstQuote = message.IndexOf('\'', StringComparison.Ordinal);
        int lastQuote = message.LastIndexOf('\'');
        if (firstQuote >= 0 && lastQuote > firstQuote)
        {
            string quoted = message[(firstQuote + 1)..lastQuote];
            if (nativePathToRecord.TryGetValue(quoted, out var byQuoted))
            {
                return byQuoted;
            }
        }

        foreach (var row in rows)
        {
            if (row.NativePath.Length > 0 && message.Contains(row.NativePath, StringComparison.Ordinal))
            {
                return row.DocId.Length > 0 ? row.DocId : row.Bates;
            }
        }

        return null;
    }

    private static Dictionary<string, string> BuildNativePathRecordIndex(List<DatRow> rows)
    {
        var map = new Dictionary<string, string>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.NativePath.Length > 0)
            {
                map.TryAdd(row.NativePath, row.DocId.Length > 0 ? row.DocId : row.Bates);
            }
        }

        return map;
    }

    internal sealed class CheckExportOptions
    {
        public string Directory { get; set; } = string.Empty;

        public int? Seed { get; set; }

        public long? Count { get; set; }

        public int? DuplicateRate { get; set; }

        public int? AttachmentRate { get; set; }

        public string? FileType { get; set; }

        public string? OutputPath { get; set; }

        public string? OracleReportPath { get; set; }
    }

    private readonly record struct ResolvedPlan(int Seed, long Count, int DuplicateRate, int AttachmentRate, string FileType);

    private readonly record struct ReadIdentity(string Path, long RecordNumber, RoundTripPayload Payload);

    private sealed record DatRow(
        string SourceRoot,
        string DocId,
        string Bates,
        string NativePath,
        string TextPath,
        string ImagePath,
        string Custodian,
        string EmailSentDate,
        string BegAttach,
        string ParentDocId);
}

internal sealed class CheckExportReport
{
    public int SchemaVersion { get; init; } = 1;

    public string Status { get; set; } = "passed";

    public int? Seed { get; set; }

    [JsonPropertyName("checked")]
    public CheckExportChecked Checked { get; init; } = new();

    public CheckExportCounts Counts { get; init; } = new();

    public List<CheckExportFinding> Findings { get; } = [];

    internal void Add(string className, string severity, string? record, string? path, string detail)
    {
        this.Findings.Add(new CheckExportFinding
        {
            Class = className,
            Severity = severity,
            Record = record,
            Path = path,
            Detail = detail,
        });
        if (string.Equals(severity, "error", StringComparison.Ordinal))
        {
            this.Counts.Failed++;
        }
        else if (string.Equals(severity, "unverified", StringComparison.Ordinal))
        {
            this.Counts.Unverified++;
        }
        else
        {
            this.Counts.Info++;
        }
    }

    internal CheckExportReport FinalizeStatus()
    {
        this.Status = this.Counts.Failed > 0 || this.Counts.Unverified > 0 ? "failed" : "passed";
        return this;
    }
}

internal sealed class CheckExportChecked
{
    public int Natives { get; set; }

    public int TextFiles { get; set; }

    public int PageImages { get; set; }

    public int DatRows { get; set; }
}

internal sealed class CheckExportCounts
{
    public int Passed { get; set; }

    public int Failed { get; set; }

    public int Unverified { get; set; }

    public int Info { get; set; }
}

internal sealed class CheckExportFinding
{
    public string Class { get; init; } = string.Empty;

    public string Severity { get; init; } = string.Empty;

    public string? Record { get; init; }

    public string? Path { get; init; }

    public string Detail { get; init; } = string.Empty;
}
