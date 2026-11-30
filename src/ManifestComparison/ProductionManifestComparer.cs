using System.Text.Json;
using System.Text.Json.Serialization;
using Zipper.Validation;

namespace Zipper.ManifestComparison;

public static class ProductionManifestComparer
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ManifestParserOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Compares Production Manifests. The supplied manifest paths and the directories
    /// they name are caller-owned inputs and must not be modified while the comparison
    /// runs: the containment guards reject crafted paths, not concurrent mutation.
    /// </summary>
    public static async Task<bool> CompareAndReportAsync(
        string manifestPaths,
        string mode,
        string outputPath)
    {
        ArgumentNullException.ThrowIfNull(mode);
        ArgumentNullException.ThrowIfNull(outputPath);

        if (string.IsNullOrEmpty(manifestPaths))
        {
            throw new ArgumentException("Manifest paths are required.", nameof(manifestPaths));
        }

        var paths = manifestPaths.Split(',')
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        if (paths.Count < 2)
        {
            throw new ArgumentException("At least two Production Manifest paths must be provided for comparison.", nameof(manifestPaths));
        }

        var resolvedPaths = ResolveManifestPaths(paths);

        // Load manifests
        var loadedManifests = new List<(string ResolvedPath, LoadedManifest Manifest)>();
        foreach (var resolvedPath in resolvedPaths)
        {
            if (!File.Exists(resolvedPath))
            {
                throw new FileNotFoundException($"Production Manifest file not found: {resolvedPath}", resolvedPath);
            }

            var json = await File.ReadAllTextAsync(resolvedPath).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<LoadedManifest>(json, ManifestParserOptions)
                ?? throw new InvalidDataException($"Failed to deserialize manifest at {resolvedPath}");

            loadedManifests.Add((resolvedPath, manifest));
        }

        // Last is New, others are Prior
        var priorManifests = loadedManifests.Take(loadedManifests.Count - 1).ToList();
        var newManifest = loadedManifests[^1];

        // Load records
        var priorRecords = new List<ComparisonRecord>();
        foreach (var pm in priorManifests)
        {
            var recs = await LoadRecordsAsync(pm.ResolvedPath, pm.Manifest).ConfigureAwait(false);
            foreach (var r in recs)
            {
                r.ProductionId = pm.Manifest.ProductionId;
            }
            priorRecords.AddRange(recs);
        }
        var priorDuplicates = ComparisonEngine.FindDuplicates(priorRecords, "prior");

        var newRecords = await LoadRecordsAsync(newManifest.ResolvedPath, newManifest.Manifest).ConfigureAwait(false);
        foreach (var r in newRecords)
        {
            r.ProductionId = newManifest.Manifest.ProductionId;
        }
        var newDuplicates = ComparisonEngine.FindDuplicates(newRecords, "new");

        // Normalize comparison and run matching logic
        var result = ComparisonEngine.PerformComparison(priorRecords, newRecords, mode, priorDuplicates, newDuplicates, priorManifests.Select(pm => pm.ResolvedPath).ToList(), newManifest.ResolvedPath);

        // Populate ranges
        result.BatesAnalysis.PriorRange = priorRecords.Count > 0
            ? $"{priorRecords.Min(r => r.BatesNumber)} - {priorRecords.Max(r => r.BatesNumber)}"
            : string.Empty;
        result.BatesAnalysis.NewRange = newRecords.Count > 0
            ? $"{newRecords.Min(r => r.BatesNumber)} - {newRecords.Max(r => r.BatesNumber)}"
            : string.Empty;

        // Populate per-production set prior ranges
        foreach (var grp in priorRecords.GroupBy(r => r.ProductionId, StringComparer.OrdinalIgnoreCase))
        {
            if (grp.Any() && !string.IsNullOrEmpty(grp.Key))
            {
                result.BatesAnalysis.PriorRangesByProductionSet[grp.Key] = $"{grp.Min(r => r.BatesNumber)} - {grp.Max(r => r.BatesNumber)}";
            }
        }

        // Perform Bates range analysis and gap/overlap detection
        BatesRangeAnalyzer.AnalyzeBatesRanges(priorRecords, newRecords, mode, result.BatesAnalysis, result.Details);

        // Perform Volume analysis
        VolumeAnalyzer.AnalyzeVolumes(priorRecords, newRecords, result.VolumeAnalysis);

        // Write report (REQ-178: unrecoverable errors must propagate before a report is written).
        // Validate both destinations up front, stage both outputs in uniquely named sibling
        // files, then publish with rollback. This is not a two-file filesystem transaction:
        // a destination can still change between validation and publication, so the second
        // publication failure rolls back the first — but only artifacts created by this run.
        var jsonReport = JsonSerializer.Serialize(result, SerializerOptions);
        var summaryPath = Path.ChangeExtension(outputPath, ".summary.md");
        var summaryMarkdown = ComparisonReportWriter.GenerateMarkdownSummary(result, mode);

        foreach (var destination in new[] { outputPath, summaryPath })
        {
            if (Directory.Exists(destination))
            {
                throw new InvalidOperationException($"Comparison report destination is a directory: {destination}");
            }
        }

        var outputStagingPath = $"{outputPath}.{Guid.NewGuid():N}.staging";
        var summaryStagingPath = $"{summaryPath}.{Guid.NewGuid():N}.staging";
        var outputBackupPath = $"{outputPath}.{Guid.NewGuid():N}.backup";
        try
        {
            await File.WriteAllTextAsync(outputStagingPath, jsonReport).ConfigureAwait(false);
            await File.WriteAllTextAsync(summaryStagingPath, summaryMarkdown).ConfigureAwait(false);

            var outputPreExisted = File.Exists(outputPath);
            if (outputPreExisted)
            {
                // Preserve the user's pre-existing report so a failed summary publication
                // can restore it instead of leaving fresh JSON paired with a stale summary.
                File.Move(outputPath, outputBackupPath);
            }

            try
            {
                File.Move(outputStagingPath, outputPath, overwrite: true);
                File.Move(summaryStagingPath, summaryPath, overwrite: true);
            }
            catch (Exception publishEx)
            {
                try
                {
                    if (outputPreExisted)
                    {
                        File.Move(outputBackupPath, outputPath, overwrite: true);
                    }
                    else
                    {
                        File.Delete(outputPath);
                    }
                }
                catch (Exception rollbackEx)
                {
                    throw new AggregateException(
                        $"Comparison report rollback failed after a publication error; partial report may remain at '{outputPath}'.",
                        publishEx, rollbackEx);
                }
                throw;
            }
        }
        finally
        {
            // Cleanup removes staging/current-run artifacts only, never pre-existing user content.
            try
            {
                if (File.Exists(outputStagingPath))
                {
                    File.Delete(outputStagingPath);
                }
                if (File.Exists(summaryStagingPath))
                {
                    File.Delete(summaryStagingPath);
                }
                if (File.Exists(outputBackupPath))
                {
                    File.Delete(outputBackupPath);
                }
            }
            catch
            {
                // Best effort: a leftover staging/backup artifact is preferable to
                // masking a successful publication or the original failure.
            }
        }

        // Print human-readable summary to console
        Console.WriteLine(ComparisonReportWriter.GenerateConsoleSummary(result, mode));

        return true;
    }

    /// <summary>
    /// Qualifies every manifest input before the first await. Reading the base directory
    /// lazily keeps fully qualified inputs usable when the process working directory is
    /// gone; capturing it once keeps relative entries anchored to the directory the
    /// caller named, even if the working directory changes while a manifest is read.
    /// </summary>
    private static List<string> ResolveManifestPaths(IReadOnlyList<string> paths)
    {
        string? baseDirectory = null;
        var resolvedPaths = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            var qualified = Path.IsPathFullyQualified(path)
                ? Path.GetFullPath(path)
                : QualifyManifestPath(path, baseDirectory ??= Directory.GetCurrentDirectory());
            resolvedPaths.Add(Path.GetFullPath(Directory.Exists(qualified)
                ? Path.Combine(qualified, "_manifest.json")
                : qualified));
        }
        return resolvedPaths;
    }

    /// <summary>
    /// Qualifies one manifest input against the captured base directory.
    /// </summary>
    internal static string QualifyManifestPath(string path, string baseDirectory)
    {
        // Windows keeps a separate current directory for each drive. A two-character
        // path root ("D:") marks a drive-relative input, which only the single-argument
        // overload resolves against that drive's remembered directory.
        if (Path.GetPathRoot(path)?.Length == 2)
        {
            return Path.GetFullPath(path);
        }

        // The two-argument overload anchors a rooted-but-not-qualified input
        // (for example "\reports\manifest.json") to the captured drive.
        return Path.GetFullPath(path, baseDirectory);
    }

    private static string ResolveDatPath(string manifestPath, LoadedManifest manifest)
    {
        // Resolve the manifest first: a bare filename has an empty Path.GetDirectoryName,
        // and Path.GetFullPath("") throws ArgumentException.
        var fullManifestPath = Path.GetFullPath(manifestPath);
        var manifestDir = Path.GetDirectoryName(fullManifestPath) ?? Directory.GetCurrentDirectory();

        var configuredDatPath = manifest.LoadFiles?.Dat;
        var datRelPath = string.IsNullOrWhiteSpace(configuredDatPath)
            ? "DATA/loadfile.dat"
            : configuredDatPath;
        var normalizedDatRelPath = datRelPath.Replace('\\', '/');

        // Prevent path traversal and rooted paths before probing the filesystem.
        if (IsUnsafeDatRelativePath(normalizedDatRelPath))
        {
            throw new InvalidOperationException($"DAT load file path '{datRelPath}' escapes the manifest directory '{manifestDir}'.");
        }

        var fullDatPath = Path.GetFullPath(Path.Combine(manifestDir, normalizedDatRelPath));
        var fullManifestDir = Path.GetFullPath(manifestDir);
        var (resolvedDatPath, datPathUsable) = PathValidator.ResolvePathDetails(fullDatPath);
        var (resolvedManifestDir, _) = PathValidator.ResolvePathDetails(fullManifestDir);
        if (string.IsNullOrEmpty(resolvedDatPath) || string.IsNullOrEmpty(resolvedManifestDir))
        {
            throw new InvalidOperationException($"DAT load file path '{datRelPath}' cannot be resolved from '{manifestDir}'.");
        }

        if (!PathValidator.IsContainedInDirectory(resolvedManifestDir, resolvedDatPath))
        {
            throw new InvalidOperationException($"DAT load file path '{datRelPath}' escapes the manifest directory '{manifestDir}'.");
        }

        // Read the resolved target so retargeting the original link cannot redirect the
        // open. Directory replacement between this check and the open is outside the
        // caller-owned input contract documented on CompareAndReportAsync.
        if (!datPathUsable || !File.Exists(resolvedDatPath))
        {
            throw new FileNotFoundException($"DAT load file not found: {fullDatPath}", fullDatPath);
        }

        return resolvedDatPath;
    }

    private static bool IsUnsafeDatRelativePath(string normalizedDatRelPath)
    {
        if (Path.IsPathRooted(normalizedDatRelPath))
        {
            return true;
        }

        if (normalizedDatRelPath.Length >= 3
            && char.IsAsciiLetter(normalizedDatRelPath[0])
            && normalizedDatRelPath[1] == ':'
            && normalizedDatRelPath[2] == '/')
        {
            return true;
        }

        return normalizedDatRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(p => p == "..");
    }

    private static async Task<List<ComparisonRecord>> LoadRecordsAsync(string manifestPath, LoadedManifest manifest)
    {
        var records = new List<ComparisonRecord>();
        var fullDatPath = ResolveDatPath(manifestPath, manifest);

        var encodingStr = manifest.Settings?.Encoding ?? "UTF-8";
        System.Text.Encoding encoding;
        var resolvedEncoding = EncodingHelper.GetEncoding(encodingStr);
        if (resolvedEncoding is null)
        {
            Console.Error.WriteLine($"Warning: Encoding {JsonSerializer.Serialize(encodingStr)} not recognized, falling back to UTF-8.");
            encoding = System.Text.Encoding.UTF8;
        }
        else
        {
            encoding = resolvedEncoding;
        }

        var colDelim = ParseDelimiter(manifest.Settings?.ColumnDelimiter, '\x14');
        var quoteDelim = ParseDelimiter(manifest.Settings?.QuoteDelimiter, '\xfe');

        var lines = File.ReadLines(fullDatPath, encoding);
        using var enumerator = lines.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return records;
        }

        var headerLine = enumerator.Current;
        var headers = DatLineParser.Parse(headerLine, colDelim, quoteDelim);

        int batesIdx = headers.FindIndex(h => string.Equals(h, "BATES_NUMBER", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "BATES", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "BEGDOC", StringComparison.OrdinalIgnoreCase));
        if (batesIdx < 0)
        {
            throw new InvalidDataException("DAT load file is missing a required Bates number column (BATES_NUMBER, BATES, or BEGDOC).");
        }

        int docIdIdx = headers.FindIndex(h => string.Equals(h, "DOCID", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "CONTROL", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "CONTROL_NUMBER", StringComparison.OrdinalIgnoreCase));
        int pathIdx = headers.FindIndex(h => string.Equals(h, "NATIVE_PATH", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "PATH", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "FILE_PATH", StringComparison.OrdinalIgnoreCase));
        int volumeIdx = headers.FindIndex(h => string.Equals(h, "VOLUME", StringComparison.OrdinalIgnoreCase));

        int md5Idx = headers.FindIndex(h => string.Equals(h, "MD5HASH", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "MD5", StringComparison.OrdinalIgnoreCase));
        int sha1Idx = headers.FindIndex(h => string.Equals(h, "SHA1HASH", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "SHA1", StringComparison.OrdinalIgnoreCase));
        int sha256Idx = headers.FindIndex(h => string.Equals(h, "SHA256HASH", StringComparison.OrdinalIgnoreCase) || string.Equals(h, "SHA256", StringComparison.OrdinalIgnoreCase));

        int lineNum = 1;
        while (enumerator.MoveNext())
        {
            lineNum++;
            var line = enumerator.Current;
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            var fields = DatLineParser.Parse(line, colDelim, quoteDelim);
            if (fields.Count == 0)
            {
                continue;
            }

            var bates = batesIdx >= 0 && batesIdx < fields.Count ? fields[batesIdx].Trim() : string.Empty;
            var docId = docIdIdx >= 0 && docIdIdx < fields.Count ? fields[docIdIdx].Trim() : string.Empty;
            var filePath = pathIdx >= 0 && pathIdx < fields.Count ? fields[pathIdx].Trim() : string.Empty;
            var volume = volumeIdx >= 0 && volumeIdx < fields.Count ? fields[volumeIdx].Trim() : string.Empty;

            var hash = string.Empty;
            if (md5Idx >= 0 && md5Idx < fields.Count && !string.IsNullOrEmpty(fields[md5Idx]))
                hash = fields[md5Idx].Trim();
            else if (sha256Idx >= 0 && sha256Idx < fields.Count && !string.IsNullOrEmpty(fields[sha256Idx]))
                hash = fields[sha256Idx].Trim();
            else if (sha1Idx >= 0 && sha1Idx < fields.Count && !string.IsNullOrEmpty(fields[sha1Idx]))
                hash = fields[sha1Idx].Trim();

            if (string.IsNullOrEmpty(volume) && !string.IsNullOrEmpty(filePath))
            {
                // Infer volume from file path segment
                var normalizedPath = filePath.Replace('\\', '/');
                var parts = normalizedPath.Split('/');
                var volPart = parts.FirstOrDefault(p => p.StartsWith("VOL", StringComparison.OrdinalIgnoreCase) || p.Contains("volume", StringComparison.OrdinalIgnoreCase));
                volume = volPart ?? (parts.Length > 1 ? parts[parts.Length - 2] : "VOL001");
            }

            records.Add(new ComparisonRecord
            {
                BatesNumber = bates,
                ControlNumber = string.IsNullOrEmpty(docId) ? bates : docId, // fallback to bates number as control key
                FilePath = filePath,
                Hash = hash,
                Volume = volume,
                ManifestPath = manifestPath,
                SourceLine = lineNum
            });
        }

        return records;
    }

    private static char ParseDelimiter(string? formatted, char fallback)
    {
        if (string.IsNullOrEmpty(formatted)) return fallback;
        if (string.Equals(formatted, "none", StringComparison.OrdinalIgnoreCase)) return '\x00';
        if (formatted.StartsWith("ascii:", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(formatted.Substring(6), System.Globalization.CultureInfo.InvariantCulture, out int asciiVal))
            {
                return (char)asciiVal;
            }
        }
        else if (formatted.StartsWith("char:", StringComparison.OrdinalIgnoreCase))
        {
            var chars = formatted.Substring(5);
            if (chars.Length > 0) return chars[0];
        }
        return fallback;
    }

}
