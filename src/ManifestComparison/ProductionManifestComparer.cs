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

        // Normalize paths and load manifests
        var loadedManifests = new List<(string ResolvedPath, LoadedManifest Manifest)>();
        foreach (var path in paths)
        {
            var resolvedPath = path;
            if (Directory.Exists(path))
            {
                resolvedPath = Path.Combine(path, "_manifest.json");
            }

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

    private static async Task<List<ComparisonRecord>> LoadRecordsAsync(string manifestPath, LoadedManifest manifest)
    {
        var records = new List<ComparisonRecord>();
        var datPath = ResolveContainedDatPath(manifestPath, manifest);
        var encoding = ResolveDatEncoding(manifest.Settings?.Encoding);
        var colDelim = ParseDelimiter(manifest.Settings?.ColumnDelimiter, '\x14');
        var quoteDelim = ParseDelimiter(manifest.Settings?.QuoteDelimiter, '\xfe');

        var lines = File.ReadLines(datPath, encoding);
        using var enumerator = lines.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return records;
        }

        var headers = DatLineParser.Parse(enumerator.Current, colDelim, quoteDelim);
        var colMap = ResolveDatColumnMap(headers);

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

            records.Add(BuildComparisonRecord(fields, colMap, manifestPath, lineNum));
        }

        return records;
    }

    private static string ResolveContainedDatPath(string manifestPath, LoadedManifest manifest)
    {
        var fullManifestPath = Path.GetFullPath(manifestPath);
        var manifestDir = Path.GetDirectoryName(fullManifestPath) ?? string.Empty;
        var datRelPath = manifest.LoadFiles?.Dat ?? "DATA/loadfile.dat";

        // Prevent path traversal and rooted paths
        var normalizedDatRelPath = datRelPath.Replace('\\', '/');
        if (Path.IsPathRooted(normalizedDatRelPath) || normalizedDatRelPath.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Invalid DAT load file path: {datRelPath}");
        }

        var datPath = Path.Combine(manifestDir, normalizedDatRelPath);
        var fullDatPath = Path.GetFullPath(datPath);
        var fullManifestDir = manifestDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!fullDatPath.StartsWith(fullManifestDir, comparison))
        {
            throw new InvalidOperationException($"DAT load file path '{datRelPath}' escapes the manifest directory '{manifestDir}'.");
        }

        if (!File.Exists(datPath))
        {
            throw new FileNotFoundException($"DAT load file not found: {datPath}", datPath);
        }

        return datPath;
    }

    private static System.Text.Encoding ResolveDatEncoding(string? encodingSetting)
    {
        var encodingStr = encodingSetting ?? "UTF-8";
        var resolvedEncoding = EncodingHelper.GetEncoding(encodingStr);
        if (resolvedEncoding is null)
        {
            Console.Error.WriteLine($"Warning: Encoding {JsonSerializer.Serialize(encodingStr)} not recognized, falling back to UTF-8.");
            return System.Text.Encoding.UTF8;
        }

        return resolvedEncoding;
    }

    private sealed record DatColumnMap(int Bates, int DocId, int Path, int Volume, int Md5, int Sha1, int Sha256);

    private static DatColumnMap ResolveDatColumnMap(List<string> headers)
    {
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

        return new DatColumnMap(batesIdx, docIdIdx, pathIdx, volumeIdx, md5Idx, sha1Idx, sha256Idx);
    }

    private static ComparisonRecord BuildComparisonRecord(List<string> fields, DatColumnMap colMap, string manifestPath, int lineNum)
    {
        var bates = GetTrimmedField(fields, colMap.Bates);
        var docId = GetTrimmedField(fields, colMap.DocId);
        var filePath = GetTrimmedField(fields, colMap.Path);
        var volume = GetTrimmedField(fields, colMap.Volume);
        var hash = SelectHashField(fields, colMap);

        if (string.IsNullOrEmpty(volume) && !string.IsNullOrEmpty(filePath))
        {
            volume = InferVolumeFromPath(filePath);
        }

        return new ComparisonRecord
        {
            BatesNumber = bates,
            ControlNumber = string.IsNullOrEmpty(docId) ? bates : docId, // fallback to bates number as control key
            FilePath = filePath,
            Hash = hash,
            Volume = volume,
            ManifestPath = manifestPath,
            SourceLine = lineNum
        };
    }

    private static string GetTrimmedField(List<string> fields, int index) =>
        index >= 0 && index < fields.Count ? fields[index].Trim() : string.Empty;

    private static string SelectHashField(List<string> fields, DatColumnMap colMap)
    {
        foreach (var idx in new[] { colMap.Md5, colMap.Sha256, colMap.Sha1 })
        {
            var value = GetTrimmedField(fields, idx);
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static string InferVolumeFromPath(string filePath)
    {
        var normalizedPath = filePath.Replace('\\', '/');
        var parts = normalizedPath.Split('/');
        var volPart = parts.FirstOrDefault(p => p.StartsWith("VOL", StringComparison.OrdinalIgnoreCase) || p.Contains("volume", StringComparison.OrdinalIgnoreCase));
        return volPart ?? (parts.Length > 1 ? parts[parts.Length - 2] : "VOL001");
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
