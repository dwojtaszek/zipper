using System.Text.Json.Serialization;

namespace Zipper.Validation;

public class ProductionSetValidationReport
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = "passed";

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("warningCount")]
    public int WarningCount { get; set; }

    /// <summary>
    /// How many file references the validator examined, by kind.
    /// <para>
    /// For <c>native</c>, <c>text</c>, and <c>image</c> the unit is a reference examined, NOT a
    /// distinct file and NOT a file that was found. Read the two image-bearing Load Files
    /// together, because they do not describe the same population:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// The DAT Load File carries one IMAGE_PATH per row, which is one per Native File plus one
    /// per Attachment family child under <c>--with-families</c>. The OPT Load File carries one
    /// record per page, each naming an image path.
    /// </item>
    /// <item>
    /// For a single-page Native File, and for every non-TIFF File Type, those two name the
    /// <em>same</em> file, so <c>image</c> counts it twice. Only a multipage TIFF makes them
    /// diverge: the DAT names the base path while the OPT names each <c>_NNN</c> page.
    /// </item>
    /// <item>
    /// A count is a reference examined, not a reference found. For a multipage TIFF the DAT's
    /// base path does not exist on disk; it is resolved through the page-one fallback.
    /// </item>
    /// <item>
    /// Redacted Image and Redacted Text references are examined but counted in no key, per
    /// REQ-149.
    /// </item>
    /// </list>
    /// <para>
    /// <c>native</c> and <c>text</c> are DAT-only. <c>native</c> reports 0 when native path
    /// validation is skipped (<c>--withheld-native-policy replace-with-placeholder</c>) and also
    /// when NATIVE_PATH is left empty (<c>--withheld-native-policy omit-native-path</c>).
    /// <c>text</c> is still counted under the placeholder policy, which skips only the native
    /// path.
    /// </para>
    /// <para>
    /// <c>dat</c> and <c>opt</c> are presence flags (1 when that Load File was found, else 0),
    /// not reference or row counts. Record counts are reported separately in
    /// <see cref="CheckedLoadFileRowCounts"/>, where <c>dat</c> includes its header row and
    /// <c>opt</c> has none, so the two differ by one for equal record counts.
    /// </para>
    /// </summary>
    [JsonPropertyName("checkedFileCounts")]
    public Dictionary<string, int> CheckedFileCounts { get; set; } = new();

    /// <summary>How many Load File records were parsed, by Load File.</summary>
    [JsonPropertyName("checkedLoadFileRowCounts")]
    public Dictionary<string, int> CheckedLoadFileRowCounts { get; set; } = new();

    [JsonPropertyName("findings")]
    public List<ValidationReportFinding> Findings { get; set; } = new();
}

public class ValidationReportFinding
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("severity")]
    public string Severity { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("line")]
    public long? Line { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    public static ValidationReportFinding Error(string code, string? path, string message, long? line = null) =>
        new()
        {
            Code = code,
            Severity = "error",
            Path = path,
            Line = line,
            Message = message,
        };

    public static ValidationReportFinding Warning(string code, string? path, string message, long? line = null) =>
        new()
        {
            Code = code,
            Severity = "warning",
            Path = path,
            Line = line,
            Message = message,
        };
}

internal sealed class ProductionSetPostValidator
{
    internal const string DatRelativePath = "DATA/loadfile.dat";
    internal const string OptRelativePath = "DATA/loadfile.opt";

    // The caller owns productionPath and must not retarget it while validation runs:
    // these guards reject crafted references, not concurrent directory replacement.
    public static ProductionSetValidationReport Validate(string productionPath, FileGenerationRequest request)
    {
        var (productionRoot, resolvedProductionRoot) = ResolveProductionRoots(productionPath);
        if (string.IsNullOrEmpty(productionRoot) || string.IsNullOrEmpty(resolvedProductionRoot))
        {
            // Fail before artifact probes: the process CWD may contain another set.
            return new ProductionSetValidationReport
            {
                Status = "failed",
                ErrorCount = 1,
                Findings =
                [
                    ValidationReportFinding.Error(
                        "ProductionPath",
                        productionPath,
                        "Production path could not be resolved.")
                ],
                CheckedFileCounts = new Dictionary<string, int>
                {
                    ["dat"] = 0,
                    ["opt"] = 0,
                    ["native"] = 0,
                    ["text"] = 0,
                    ["image"] = 0,
                },
                CheckedLoadFileRowCounts = new Dictionary<string, int>
                {
                    ["dat"] = 0,
                    ["opt"] = 0,
                },
            };
        }

        var state = new ValidationState
        {
            Request = request,
            // Anchor every file access to the captured root so a working-directory
            // change cannot mix records from two production sets.
            ProductionPath = productionRoot,
            ProductionRoot = productionRoot,
            ResolvedProductionRoot = resolvedProductionRoot,
            SkipNativePathValidation = string.Equals(request.Production.WithheldNativePolicy, "replace-with-placeholder", StringComparison.OrdinalIgnoreCase),
        };

        ValidateDatLoadFile(state);
        ValidateManifest(state);
        ValidateBatesContinuity(state);
        ValidateOptLoadFile(state);
        ReconcileDatAndOpt(state);
        FinalizeReport(state);

        return state.Report;
    }

    // The production root is walked once; every referenced file compares against the
    // same resolved spelling. An untraversable root cannot be probed for artifacts, so
    // it fails as a ProductionPath error instead of reporting missing artifacts.
    private static (string Root, string ResolvedRoot) ResolveProductionRoots(string productionPath)
    {
        try
        {
            var root = Path.GetFullPath(productionPath);
            // Resolve with a trailing separator so the root must be an existing
            // searchable directory, not a regular file or unsearchable directory.
            var details = PathValidator.ResolvePathDetails(
                root.EndsWith(Path.DirectorySeparatorChar)
                    ? root
                    : root + Path.DirectorySeparatorChar);
            return details.IsUsable ? (root, details.Path) : (string.Empty, string.Empty);
        }
        catch (Exception ex) when (ex is ArgumentException
                                or NotSupportedException
                                or PathTooLongException
                                or IOException
                                or UnauthorizedAccessException)
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// The mutable per-run state shared by the per-concern validation steps.
    ///
    /// Kept as one flat bag on purpose (#1017): the fields are grouped by concern
    /// below rather than nested into per-concern records, because no group has a
    /// single owner. The prior-Manifest fields in particular are written by one step
    /// and read by two others (<see cref="ParentBatesList"/> is filled while reading
    /// the DAT and then consumed by both Manifest and Bates-continuity validation), so
    /// splitting the bag by concern would hide that coupling rather than remove it.
    ///
    /// The real constraint this bag imposes is that <see cref="Validate"/>'s step
    /// order is load-bearing: each step consumes state a later-listed step produced.
    /// Reordering those six calls compiles, passes review, and silently changes which
    /// findings are reported. Keep the order, and keep it in this comment.
    /// </summary>
    private sealed class ValidationState
    {
        // --- Inputs: the request and the resolved paths on disk ---

        public required FileGenerationRequest Request { get; init; }
        public required string ProductionPath { get; init; }
        public required string ProductionRoot { get; init; }
        public required string ResolvedProductionRoot { get; init; }
        public required bool SkipNativePathValidation { get; init; }

        public string DatPath => Path.Combine(ProductionPath, DatRelativePath);
        public string OptPath => Path.Combine(ProductionPath, OptRelativePath);

        // --- Output: the report being accumulated as the steps run ---
        public ProductionSetValidationReport Report { get; } = new();
        public List<ValidationReportFinding> Findings => Report.Findings;

        // --- Which Load File a finding is attributed to ---
        public string DatRelPath => DatRelativePath;
        public string OptRelPath => OptRelativePath;

        // --- Row counts, reported as checkedLoadFileRowCounts ---
        public int DatRowsChecked { get; set; }
        public int OptRowsChecked { get; set; }

        // --- Referenced-file counts, reported as checkedFileCounts ---
        public int CheckedNativesCount { get; set; }
        public int CheckedTextsCount { get; set; }
        public int CheckedImagesCount { get; set; }

        // --- Casing lookups reused for every reference in this validation run ---
        public PathValidator.PathCasingCache DirectoryCasingCache { get; } = new();

        // --- Uniqueness accumulators ---
        public HashSet<string> SeenDocIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> SeenBatesNumbers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> SeenOptBates { get; } = new(StringComparer.OrdinalIgnoreCase);

        // --- Bates continuity between this set's Load File and its Production Manifest ---
        public List<string> ParentBatesList { get; } = [];
        public string? ManifestStart { get; set; }
        public string? ManifestEnd { get; set; }
        public int? RollingSeqNum { get; set; }

        // --- DAT and OPT records for cross-format reconciliation ---
        public List<DatRecordInfo> DatRecords { get; } = [];
        public List<OptDocumentInfo> OptDocuments { get; } = [];
    }

    /// <summary>
    /// A reference from one Load File record to a file on disk: which Load File and line
    /// the reference appears on, what kind of file it names, and the path as the Load File
    /// spells it. Bundled so <see cref="AddReferencedFileFinding"/> takes one argument
    /// instead of a positional clump.
    ///
    /// Deliberately not called a Native File: the referenced file is a Native File only
    /// for the native call site. The others reference an Extracted Text companion, a
    /// redaction derivative, or an OPT image record.
    ///
    /// The resolved on-disk path is deliberately absent: it is always derived from
    /// <see cref="TryResolveProductionReference"/> against the Production Set root, so
    /// accepting it as a field would let a call site pass a path that disagrees with the
    /// one the Load File names and have the finding blame the wrong file.
    /// </summary>
    private readonly record struct ReferencedFile(
        string RelPath,
        long Line,
        string KindLabel,
        string ReferencedPath);

    private static void AddReferencedFileFinding(ValidationState state, ReferencedFile reference)
    {
        var resolution = TryResolveProductionReference(
            state, reference.ReferencedPath, out _, out _, out var exists);
        if (resolution != ReferenceResolution.Resolved)
        {
            state.Findings.Add(ValidationReportFinding.Error(
                "PathExistence",
                reference.RelPath,
                ReferenceFailureMessage(resolution, $"Referenced {reference.KindLabel} file '{reference.ReferencedPath}'"),
                reference.Line));
            return;
        }

        if (!exists)
        {
            state.Findings.Add(ValidationReportFinding.Error(
                "PathExistence",
                reference.RelPath,
                $"Referenced {reference.KindLabel} file '{reference.ReferencedPath}' does not exist.",
                reference.Line));
        }
    }

    private enum ReferenceResolution
    {
        Resolved,
        Outside,
        Unresolved,
    }

    private static string ReferenceFailureMessage(ReferenceResolution resolution, string subject) =>
        resolution == ReferenceResolution.Unresolved
            ? $"{subject} could not be resolved."
            : $"{subject} is outside the production set.";

    /// <summary>
    /// Resolves a Load File reference against the Production Set root, rejecting rooted
    /// paths and directory traversal segments. Reports resolution failures separately
    /// from successful resolutions that escape the root.
    /// </summary>
    private static ReferenceResolution TryResolveProductionReference(
        ValidationState state,
        string referencedPath,
        out string fullPath,
        out bool isTraversable,
        out bool exists)
    {
        fullPath = string.Empty;
        isTraversable = false;
        exists = false;
        var normalized = referencedPath.Replace('\\', '/');
        var directoryTerminated = normalized.EndsWith('/');

        if (Path.IsPathRooted(normalized)
            || normalized.StartsWith('/')
            || (normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '/'))
        {
            return ReferenceResolution.Outside;
        }

        if (normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(p => p == ".."))
        {
            return ReferenceResolution.Outside;
        }

        try
        {
            if (string.IsNullOrEmpty(state.ProductionRoot) || string.IsNullOrEmpty(state.ResolvedProductionRoot))
            {
                return ReferenceResolution.Unresolved;
            }

            var candidate = Path.GetFullPath(Path.Combine(state.ProductionRoot, normalized));
            // Resolve every row: a link named by two rows may retarget between them.
            var (resolvedCandidate, usable, resolvedExists) = PathValidator.ResolveAbsolutePathDetails(
                candidate, state.DirectoryCasingCache);
            if (string.IsNullOrEmpty(resolvedCandidate))
            {
                return ReferenceResolution.Unresolved;
            }

            if (!PathValidator.IsContainedInDirectory(
                state.ResolvedProductionRoot,
                resolvedCandidate,
                state.DirectoryCasingCache))
            {
                // A reference that resolves to the Production Set root names the
                // containing directory, not a file. Report it as resolved so callers
                // use their not-a-file diagnostic instead of claiming an escape.
                if (IsSameDirectory(resolvedCandidate, state.ResolvedProductionRoot, state))
                {
                    fullPath = resolvedCandidate;
                    isTraversable = usable;
                    exists = false;
                    return ReferenceResolution.Resolved;
                }

                return ReferenceResolution.Outside;
            }

            // Use the resolved path for existence checks so a later link retarget cannot
            // redirect the open. Directory-terminated and unusable references keep a
            // directory-shaped spelling that the platform's file probe rejects.
            if (usable && !directoryTerminated)
            {
                fullPath = resolvedCandidate;
            }
            else
            {
                fullPath = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
            }
            isTraversable = usable;
            exists = usable && !directoryTerminated && resolvedExists;
            return ReferenceResolution.Resolved;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ReferenceResolution.Unresolved;
        }
    }

    // On Linux the resolver already returns the filesystem spelling, so an ordinal
    // compare avoids re-enumerating a large parent for each distinct reference.
    // Windows and macOS adopt the stored casing so a case-different sibling stays distinct.
    private static bool IsSameDirectory(string left, string right, ValidationState state)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            left = PathValidator.CanonicalizeExistingCase(left, state.DirectoryCasingCache);
            right = PathValidator.CanonicalizeExistingCase(right, state.DirectoryCasingCache);
        }

        return string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.Ordinal);
    }

    private static void ValidateDatLoadFile(ValidationState state)
    {
        // 1. Verify DAT load file existence and contents
        if (!File.Exists(state.DatPath))
        {
            state.Findings.Add(ValidationReportFinding.Error("PathExistence", state.DatRelPath, "DAT load file does not exist."));
        }
        else
        {
            var encoding = EncodingHelper.GetEncodingOrDefault(state.Request.LoadFile?.Encoding);
            var datLines = File.ReadLines(state.DatPath, encoding);

            using (var enumerator = datLines.GetEnumerator())
            {
                if (enumerator.MoveNext())
                {
                    state.DatRowsChecked++;
                    var headerLine = enumerator.Current;
                    var colDelimChar = state.Request.Delimiters?.GetColumnChar() ?? '\x14';
                    var quoteDelimChar = state.Request.Delimiters?.GetQuoteChar() ?? '\xfe';

                    var headers = ParseDatLine(headerLine, colDelimChar, quoteDelimChar);
                    var columns = DatOptDocumentMatcher.ResolveDatHeaderSchema(headers);

                    int i = 0;
                    while (enumerator.MoveNext())
                    {
                        i++;
                        state.DatRowsChecked++;
                        var line = enumerator.Current;
                        if (string.IsNullOrEmpty(line))
                            continue;

                        var fields = ParseDatLine(line, colDelimChar, quoteDelimChar);
                        ValidateDatRow(state, columns, headers.Count, fields, i + 1);
                    }
                }
            }
        }
    }

    private static void ValidateDatRow(ValidationState state, DatHeaderSchema columns, int headerCount, List<string> fields, long lineNumber)
    {
        if (fields.Count != headerCount)
        {
            state.Findings.Add(ValidationReportFinding.Error(
                "ColumnCount",
                state.DatRelPath,
                $"Expected {headerCount} columns, got {fields.Count} on line {lineNumber}",
                lineNumber));
        }

        string docId = columns.DocIdIndex >= 0 && columns.DocIdIndex < fields.Count ? fields[columns.DocIdIndex] : string.Empty;
        string? bates = columns.BatesColumnIndex >= 0 && columns.BatesColumnIndex < fields.Count ? fields[columns.BatesColumnIndex] : null;
        string? volume = columns.VolumeIndex >= 0 && columns.VolumeIndex < fields.Count ? fields[columns.VolumeIndex] : null;
        string? imagePath = columns.ImagePathIndex >= 0 && columns.ImagePathIndex < fields.Count ? fields[columns.ImagePathIndex] : null;
        string? pageCountRaw = columns.PageCountIndex >= 0 && columns.PageCountIndex < fields.Count ? fields[columns.PageCountIndex] : null;

        if (string.IsNullOrEmpty(docId) && !string.IsNullOrEmpty(bates))
        {
            docId = bates;
        }

        state.DatRecords.Add(new DatRecordInfo(docId, bates, volume, imagePath, pageCountRaw, lineNumber));

        ValidateDatDocId(state, columns.DocIdIndex, fields, lineNumber);
        ValidateDatBates(state, columns, fields, lineNumber);
        ValidateDatNativePath(state, columns.NativePathIndex, fields, lineNumber);
        ValidateDatTextPath(state, columns.TextPathIndex, fields, lineNumber);
        ValidateDatImagePath(state, columns.ImagePathIndex, fields, lineNumber);
        ValidateDatRedactedPath(state, columns.RedactedImagePathIndex, fields, lineNumber, "redacted image");
        ValidateDatRedactedPath(state, columns.RedactedTextPathIndex, fields, lineNumber, "redacted text");
        ValidateDatNativeWithheld(state, columns.NativeWithheldIndex, fields, lineNumber);
    }

    private static void ValidateDatDocId(ValidationState state, int docIdIdx, List<string> fields, long lineNumber)
    {
        // DOCID uniqueness
        if (docIdIdx >= 0 && docIdIdx < fields.Count)
        {
            var docId = fields[docIdIdx];
            if (!string.IsNullOrEmpty(docId))
            {
                if (!state.SeenDocIds.Add(docId))
                {
                    state.Findings.Add(ValidationReportFinding.Error(
                        "UniqueId",
                        state.DatRelPath,
                        $"Duplicate DOCID: '{docId}'",
                        lineNumber));
                }
            }
        }
    }

    private static void ValidateDatBates(ValidationState state, DatHeaderSchema columns, List<string> fields, long lineNumber)
    {
        // BATES_NUMBER uniqueness and consistency
        string batesVal = string.Empty;
        if (columns.BatesColumnIndex >= 0 && columns.BatesColumnIndex < fields.Count)
        {
            batesVal = fields[columns.BatesColumnIndex];
            if (!string.IsNullOrEmpty(batesVal))
            {
                if (!state.SeenBatesNumbers.Add(batesVal))
                {
                    state.Findings.Add(ValidationReportFinding.Error(
                        "UniqueId",
                        state.DatRelPath,
                        $"Duplicate Bates Number: '{batesVal}'",
                        lineNumber));
                }
            }
        }

        // Parent/Child Bates range consistency check
        if (!string.IsNullOrEmpty(batesVal))
        {
            bool isParent = columns.ParentDocIdIndex == -1 || columns.ParentDocIdIndex >= fields.Count || string.IsNullOrEmpty(fields[columns.ParentDocIdIndex]);
            if (isParent)
            {
                state.ParentBatesList.Add(batesVal);
            }
            else
            {
                var parentDocId = fields[columns.ParentDocIdIndex];
                if (!batesVal.StartsWith(parentDocId, StringComparison.Ordinal))
                {
                    state.Findings.Add(ValidationReportFinding.Error(
                        "BatesConsistency",
                        state.DatRelPath,
                        $"Child Bates number '{batesVal}' does not start with parent Doc ID '{parentDocId}'",
                        lineNumber));
                }
            }
        }
    }

    private static void ValidateDatNativePath(ValidationState state, int nativeIdx, List<string> fields, long lineNumber)
    {
        // Native path existence
        if (nativeIdx >= 0 && nativeIdx < fields.Count && !state.SkipNativePathValidation)
        {
            var nativePath = fields[nativeIdx];
            if (!string.IsNullOrEmpty(nativePath))
            {
                state.CheckedNativesCount++;
                AddReferencedFileFinding(state, new ReferencedFile(state.DatRelPath, lineNumber, "native", nativePath));
            }
        }
    }

    private static void ValidateDatTextPath(ValidationState state, int textIdx, List<string> fields, long lineNumber)
    {
        // Text path existence
        if (textIdx >= 0 && textIdx < fields.Count)
        {
            var textPath = fields[textIdx];
            if (!string.IsNullOrEmpty(textPath))
            {
                state.CheckedTextsCount++;
                AddReferencedFileFinding(state, new ReferencedFile(state.DatRelPath, lineNumber, "text", textPath));
            }
        }
    }

    private static void ValidateDatImagePath(ValidationState state, int imageIdx, List<string> fields, long lineNumber)
    {
        // Image path existence
        if (imageIdx >= 0 && imageIdx < fields.Count)
        {
            var imagePath = fields[imageIdx];
            if (!string.IsNullOrEmpty(imagePath))
            {
                state.CheckedImagesCount++;
                var resolution = TryResolveProductionReference(
                    state, imagePath, out var imageFullPath, out var traversable, out var imageExists);
                if (resolution != ReferenceResolution.Resolved)
                {
                    state.Findings.Add(ValidationReportFinding.Error(
                        "PathExistence",
                        state.DatRelPath,
                        ReferenceFailureMessage(resolution, $"Referenced image file '{imagePath}'"),
                        lineNumber));
                    return;
                }

                if (!imageExists)
                {
                    // An existing directory is not an image, and it is not a missing
                    // multipage base whose page-one file can stand in.
                    if (Directory.Exists(imageFullPath))
                    {
                        state.Findings.Add(ValidationReportFinding.Error(
                            "PathExistence",
                            state.DatRelPath,
                            $"Referenced image file '{imagePath}' is not a file.",
                            lineNumber));
                        return;
                    }

                    ReportMissingDatImage(state, imagePath, lineNumber, traversable);
                }
            }
        }
    }

    private static void ReportMissingDatImage(
        ValidationState state,
        string imagePath,
        long lineNumber,
        bool isTraversable)
    {
        // The page-one convention follows the Load File's reference spelling,
        // not the resolved target of a link.
        var normalizedReference = imagePath.Replace('\\', '/');
        if (isTraversable && !normalizedReference.EndsWith('/'))
        {
            var referenceDir = Path.GetDirectoryName(normalizedReference) ?? string.Empty;
            var fileNameWithoutExt = Path.GetFileNameWithoutExtension(normalizedReference);
            var ext = Path.GetExtension(normalizedReference);
            var pageOneReference = Path.Combine(referenceDir, $"{fileNameWithoutExt}_001{ext}");

            if (TryResolveProductionReference(
                    state,
                    pageOneReference,
                    out _,
                    out var pageOneTraversable,
                    out var pageOneExists) == ReferenceResolution.Resolved
                && pageOneTraversable
                && pageOneExists)
            {
                return;
            }
        }

        state.Findings.Add(ValidationReportFinding.Error(
            "PathExistence",
            state.DatRelPath,
            $"Referenced image file '{imagePath}' does not exist.",
            lineNumber));
    }

    private static void ValidateDatRedactedPath(ValidationState state, int redactedIdx, List<string> fields, long lineNumber, string kindLabel)
    {
        // Redacted image/text path existence
        if (redactedIdx >= 0 && redactedIdx < fields.Count)
        {
            var redactedPath = fields[redactedIdx];
            if (!string.IsNullOrEmpty(redactedPath))
            {
                AddReferencedFileFinding(state, new ReferencedFile(state.DatRelPath, lineNumber, kindLabel, redactedPath));
            }
        }
    }

    private static void ValidateDatNativeWithheld(ValidationState state, int nativeWithheldIdx, List<string> fields, long lineNumber)
    {
        // NATIVE_WITHHELD value validation
        if (nativeWithheldIdx >= 0 && nativeWithheldIdx < fields.Count)
        {
            var withheldVal = fields[nativeWithheldIdx];
            if (string.IsNullOrEmpty(withheldVal) ||
                (!string.Equals(withheldVal, "YES", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(withheldVal, "NO", StringComparison.OrdinalIgnoreCase)))
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "InvalidValue",
                    state.DatRelPath,
                    $"NATIVE_WITHHELD must be 'YES' or 'NO', got '{withheldVal}'",
                    lineNumber));
            }
        }
    }

    private static void ValidateManifest(ValidationState state)
    {
        // Manifest Bates range consistency
        var manifestPath = Path.Combine(state.ProductionPath, "_manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (doc.RootElement.TryGetProperty("batesNumberStart", out var startElem))
                {
                    state.ManifestStart = startElem.GetString();
                }
                if (doc.RootElement.TryGetProperty("batesNumberEnd", out var endElem))
                {
                    state.ManifestEnd = endElem.GetString();
                }
                if (doc.RootElement.TryGetProperty("rollingSequenceNumber", out var seqElem) &&
                    seqElem.TryGetInt32(out var sNum))
                {
                    state.RollingSeqNum = sNum;
                }

                // Azure Blob custom metadata constraints (ticket #881, REQ-225/REQ-226)
                if (doc.RootElement.TryGetProperty("metadata", out var metadataElem))
                {
                    if (metadataElem.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        ValidateProductionMetadata(state, metadataElem);
                    }
                    else
                    {
                        // Present but not an object (e.g. hand-edited): report rather than silently skipping.
                        state.Findings.Add(ValidationReportFinding.Error(
                            "MetadataAzureConstraint",
                            "_manifest.json",
                            $"Manifest 'metadata' must be an object of string key/value pairs, but it is a {metadataElem.ValueKind}."));
                    }
                }

                if (state.ParentBatesList.Count > 0)
                {
                    if (!string.IsNullOrEmpty(state.ManifestStart) && !string.Equals(state.ParentBatesList[0], state.ManifestStart, StringComparison.Ordinal))
                    {
                        state.Findings.Add(ValidationReportFinding.Error(
                            "BatesConsistency",
                            state.DatRelPath,
                            $"DAT first Bates number '{state.ParentBatesList[0]}' does not match manifest start '{state.ManifestStart}'"));
                    }
                    if (!string.IsNullOrEmpty(state.ManifestEnd) && !string.Equals(state.ParentBatesList[^1], state.ManifestEnd, StringComparison.Ordinal))
                    {
                        state.Findings.Add(ValidationReportFinding.Error(
                            "BatesConsistency",
                            state.DatRelPath,
                            $"DAT last Bates number '{state.ParentBatesList[^1]}' does not match manifest end '{state.ManifestEnd}'"));
                    }
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or System.IO.IOException)
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "ManifestSyntax",
                    "_manifest.json",
                    $"Manifest file '_manifest.json' could not be read or parsed: {ex.Message}"));
            }
        }
    }

    /// <summary>Azure Blob metadata keys follow the C# identifier rule: start with a letter or underscore, then ASCII letters, digits, or underscores (ticket #881).</summary>
    private static bool IsAzureSafeKey(string key)
    {
        if (key.Length == 0 || !(char.IsAsciiLetter(key[0]) || key[0] == '_'))
        {
            return false;
        }

        for (var i = 1; i < key.Length; i++)
        {
            if (!(char.IsAsciiLetterOrDigit(key[i]) || key[i] == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Enforces the Azure Blob custom-metadata constraints on the manifest's
    /// <c>metadata</c> block (ticket #881, REQ-226): keys must match the Azure
    /// C#-identifier rule (start with a letter or underscore, then ASCII
    /// letters, digits, or underscores), values may contain only tab (U+0009)
    /// or ASCII characters U+0020 through U+007E (CR/LF are rejected as a
    /// subset: newlines in metadata values are an HTTP response-splitting
    /// hazard), and the combined size of all keys and values must stay within
    /// the 8,192-byte Azure metadata budget.
    /// The generator emits normalized values (REQ-225); this guards the
    /// artifact contract for pipeline-edited manifests and future metadata
    /// sources.
    /// </summary>
    private static void ValidateProductionMetadata(ValidationState state, System.Text.Json.JsonElement metadata)
    {
        long totalBytes = 0;
        foreach (var pair in metadata.EnumerateObject())
        {
            if (!IsAzureSafeKey(pair.Name))
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "MetadataAzureConstraint",
                    "_manifest.json",
                    $"Metadata key '{pair.Name}' violates the Azure Blob naming rule: keys must start with a letter or underscore and contain only ASCII letters, digits, or underscores."));
            }

            if (pair.Value.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "MetadataAzureConstraint",
                    "_manifest.json",
                    $"Metadata value for '{pair.Name}' must be a string."));

                // A non-string value is reported above, but its key still counts toward the
                // budget — the value simply measures as zero bytes.
                totalBytes += ProductionMetadataBudget.PairBytes(pair.Name, string.Empty);
                continue;
            }

            var value = pair.Value.GetString() ?? string.Empty;
            if (value.Any(c => c != '\t' && (c < '\u0020' || c > '\u007e')))
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "MetadataAzureConstraint",
                    "_manifest.json",
                    $"Metadata value for '{pair.Name}' contains a character outside the allowed Azure Blob metadata set: tab (U+0009) or U+0020 through U+007E."));
            }

            totalBytes += ProductionMetadataBudget.PairBytes(pair.Name, value);
        }

        if (totalBytes > ProductionMetadataBudget.MaxBytes)
        {
            state.Findings.Add(ValidationReportFinding.Error(
                "MetadataAzureConstraint",
                "_manifest.json",
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "Metadata block is {0} bytes across all keys and values; the Azure Blob metadata budget is {1:N0} bytes.",
                    totalBytes,
                    ProductionMetadataBudget.MaxBytes)));
        }
    }

    private static void ValidateBatesContinuity(ValidationState state)
    {
        // Bates range continuity/sequence check
        if (state.Request.Bates != null && state.ParentBatesList.Count > 0)
        {
            var effectiveBates = ResolveEffectiveBates(state.Request, state.RollingSeqNum, state.ManifestStart);
            var batesSequence = BatesSequence.FromConfig(effectiveBates);
            for (int i = 0; i < state.ParentBatesList.Count; i++)
            {
                var expectedBates = batesSequence.Format(i).ToString();
                var actualBates = state.ParentBatesList[i];
                if (!string.Equals(actualBates, expectedBates, StringComparison.Ordinal))
                {
                    state.Findings.Add(ValidationReportFinding.Error(
                        "BatesConsistency",
                        state.DatRelPath,
                        $"Bates range inconsistency: expected '{expectedBates}' at parent index {i}, but got '{actualBates}'"));
                }
            }
        }
    }

    private static void ValidateOptLoadFile(ValidationState state)
    {
        // 2. Verify OPT load file existence and contents
        if (!File.Exists(state.OptPath))
        {
            state.Findings.Add(ValidationReportFinding.Error("PathExistence", state.OptRelPath, "OPT load file does not exist."));
        }
        else
        {
            var optEncoding = EncodingHelper.GetEncodingOrDefault(state.Request.LoadFile?.Encoding);
            int i = -1;
            string? firstOptBates = null;
            string? lastOptBates = null;
            foreach (var line in File.ReadLines(state.OptPath, optEncoding))
            {
                i++;
                state.OptRowsChecked++;
                if (string.IsNullOrEmpty(line))
                    continue;

                ValidateOptRow(state, DatOptDocumentMatcher.ParseOptPageRow(line), i + 1, ref firstOptBates, ref lastOptBates);
            }

            ProductionSetDatOptReconciliationValidator.ValidateOptPageCounts(
                state.OptRelPath,
                state.OptDocuments,
                state.Findings);

            // OPT Bates boundaries consistency with manifest
            if (!string.IsNullOrEmpty(firstOptBates) && !string.IsNullOrEmpty(state.ManifestStart) && !firstOptBates.StartsWith(state.ManifestStart, StringComparison.Ordinal))
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "BatesConsistency",
                    state.OptRelPath,
                    $"OPT first Bates number '{firstOptBates}' does not match manifest start '{state.ManifestStart}'"));
            }
            if (!string.IsNullOrEmpty(lastOptBates) && !string.IsNullOrEmpty(state.ManifestEnd) && !lastOptBates.StartsWith(state.ManifestEnd, StringComparison.Ordinal))
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "BatesConsistency",
                    state.OptRelPath,
                    $"OPT last Bates number '{lastOptBates}' does not match manifest end '{state.ManifestEnd}'"));
            }
        }
    }

    private static void ValidateOptRow(ValidationState state, OptPageRow row, long lineNumber, ref string? firstOptBates, ref string? lastOptBates)
    {
        var columns = row.Columns;
        if (columns.Length != 7)
        {
            state.Findings.Add(ValidationReportFinding.Error(
                "OptBoundary",
                state.OptRelPath,
                $"OPT line {lineNumber} has {columns.Length} columns, expected 7",
                lineNumber));
        }

        var optBatesVal = columns.Length > 0 ? columns[0] : string.Empty;
        var volumeVal = columns.Length > 1 ? columns[1] : string.Empty;
        var imagePathVal = columns.Length > 2 ? columns[2] : string.Empty;
        var pageCountRaw = columns.Length > 6 ? columns[6].Trim() : string.Empty;

        // OPT Bates uniqueness
        if (!string.IsNullOrEmpty(optBatesVal))
        {
            firstOptBates ??= optBatesVal;
            lastOptBates = optBatesVal;
            if (!state.SeenOptBates.Add(optBatesVal))
            {
                state.Findings.Add(ValidationReportFinding.Error(
                    "UniqueId",
                    state.OptRelPath,
                    $"Duplicate Bates Number in OPT: '{optBatesVal}'",
                    lineNumber));
            }
        }

        // OPT Image path existence
        if (!string.IsNullOrEmpty(imagePathVal))
        {
            state.CheckedImagesCount++;
            AddReferencedFileFinding(state, new ReferencedFile(state.OptRelPath, lineNumber, "image", imagePathVal));
        }

        ProductionSetDatOptReconciliationValidator.ValidateOptImagePathForm(
            state.OptRelPath,
            imagePathVal,
            volumeVal,
            lineNumber,
            state.Findings);

        TrackOptDocumentRow(state, row.IsDocumentBreak, optBatesVal, imagePathVal, pageCountRaw, lineNumber);
    }

    private static void TrackOptDocumentRow(
        ValidationState state,
        bool isDocBreak,
        string optBatesVal,
        string imagePathVal,
        string pageCountRaw,
        long lineNumber)
    {
        if (isDocBreak)
        {
            state.OptDocuments.Add(new OptDocumentInfo
            {
                DocKey = optBatesVal,
                BreakLineNumber = lineNumber,
                DeclaredPageCountRaw = string.IsNullOrEmpty(pageCountRaw) ? null : pageCountRaw,
                FirstImagePath = imagePathVal,
            });
            return;
        }

        if (state.OptDocuments.Count > 0)
        {
            var currentOptDoc = state.OptDocuments[^1];
            currentOptDoc.PageCount++;
            ProductionSetDatOptReconciliationValidator.ValidateContinuationPage(
                state.OptRelPath,
                currentOptDoc,
                optBatesVal,
                imagePathVal,
                lineNumber,
                state.Findings);
        }
        else
        {
            state.Findings.Add(ValidationReportFinding.Error(
                "OptBoundary",
                state.OptRelPath,
                $"OPT line {lineNumber} is a page without a preceding document break.",
                lineNumber));
        }

        if (!string.IsNullOrEmpty(pageCountRaw))
        {
            state.Findings.Add(ValidationReportFinding.Error(
                "OptBoundary",
                state.OptRelPath,
                $"OPT page '{optBatesVal}' on line {lineNumber} is not a document break but specifies page count '{pageCountRaw}'.",
                lineNumber));
        }
    }

    private static void ReconcileDatAndOpt(ValidationState state)
    {
        ProductionSetDatOptReconciliationValidator.Reconcile(
            state.DatPath,
            state.OptPath,
            state.DatRelPath,
            state.OptRelPath,
            state.DatRecords,
            state.OptDocuments,
            state.Findings);
    }

    private static void FinalizeReport(ValidationState state)
    {
        var report = state.Report;
        var findings = state.Findings;

        // Set counts and status
        report.ErrorCount = findings.Count(f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        report.WarningCount = findings.Count(f => string.Equals(f.Severity, "warning", StringComparison.OrdinalIgnoreCase));
        report.Status = report.ErrorCount > 0 ? "failed" : "passed";

        report.CheckedFileCounts = new Dictionary<string, int>
        {
            ["dat"] = File.Exists(state.DatPath) ? 1 : 0,
            ["opt"] = File.Exists(state.OptPath) ? 1 : 0,
            ["native"] = state.CheckedNativesCount,
            ["text"] = state.CheckedTextsCount,
            ["image"] = state.CheckedImagesCount
        };

        report.CheckedLoadFileRowCounts = new Dictionary<string, int>
        {
            ["dat"] = state.DatRowsChecked,
            ["opt"] = state.OptRowsChecked
        };
    }

    private static Config.BatesNumberConfig ResolveEffectiveBates(FileGenerationRequest request, int? rollingSeqNum, string? manifestStart)
    {
        var bates = request.Bates!;
        if (rollingSeqNum.HasValue && rollingSeqNum.Value >= 1 && !string.IsNullOrEmpty(manifestStart))
        {
            // If request.Bates already formats index 0 to manifestStart, it is already effective
            if (string.Equals(BatesSequence.FromConfig(bates).Format(0).ToString(), manifestStart, StringComparison.Ordinal))
            {
                return bates;
            }

            int rollingIndex = rollingSeqNum.Value - 1;
            long start;
            if (request.Production.RollingBatesMode == Config.RollingBatesMode.Restart)
            {
                start = bates.Starts is not null && bates.Starts.Count > rollingIndex
                    ? bates.Starts[rollingIndex]
                    : bates.Start;
            }
            else
            {
                start = bates.Starts is not null && bates.Starts.Count > rollingIndex
                    ? bates.Starts[rollingIndex]
                    : bates.Start + (rollingIndex * request.Output.FileCount * bates.Increment);
            }

            string prefix = bates.Prefixes is not null && bates.Prefixes.Count > rollingIndex
                ? bates.Prefixes[rollingIndex]
                : bates.Prefix;

            return bates with
            {
                Prefix = prefix,
                Start = start,
                Prefixes = null,
                Starts = null,
            };
        }

        return bates;
    }

    public static List<string> ParseDatLine(string line, char colDelim, char quoteDelim)
        => DatLineParser.Parse(line, colDelim, quoteDelim);
}
