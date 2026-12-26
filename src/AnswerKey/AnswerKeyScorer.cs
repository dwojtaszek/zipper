using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zipper.AnswerKey;

internal sealed record AnswerKeySnapshot(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("seed")] int Seed,
    [property: JsonPropertyName("documents")] long Documents,
    [property: JsonPropertyName("duplicateGroups")] IReadOnlyList<AnswerKeySnapshotGroup> DuplicateGroups,
    [property: JsonPropertyName("nearMisses")] IReadOnlyList<AnswerKeySnapshotNearMiss> NearMisses,
    [property: JsonPropertyName("searchTerms")] IReadOnlyList<AnswerKeySnapshotSearchTerm> SearchTerms);

internal sealed record AnswerKeySnapshotGroup(
    [property: JsonPropertyName("original")] string Original,
    [property: JsonPropertyName("copies")] IReadOnlyList<AnswerKeySnapshotCopy> Copies);

internal sealed record AnswerKeySnapshotCopy(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind);

internal sealed record AnswerKeySnapshotNearMiss(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("resembles")] string Resembles,
    [property: JsonPropertyName("difference")] string Difference);

internal sealed record AnswerKeySnapshotSearchTerm(
    [property: JsonPropertyName("term")] string Term,
    [property: JsonPropertyName("documents")] IReadOnlyList<string> Documents);

internal sealed record AnswerKeyScoreResult(
    long TotalDocuments,
    int TruePositives,
    int FalsePositives,
    int FalseNegatives,
    long TrueNegatives,
    double Precision,
    double Recall,
    double F1,
    double ElusionRate,
    int NearMissFalsePositives,
    int SplitDuplicateGroups,
    IReadOnlyList<string> FalsePositiveIds,
    IReadOnlyList<string> FalseNegativeIds,
    IReadOnlyList<string> NearMissFalsePositiveIds,
    IReadOnlyList<string> SplitGroupOriginals,
    IReadOnlyList<string> ExpectedSplitGroupOriginals);

/// <summary>
/// Scores a downstream review, search, or AI prediction set against a generated
/// Answer Key sidecar (precision, recall, F1, elusion rate, near-miss FPs, duplicate-group splits).
/// </summary>
internal static class AnswerKeyScorer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static AnswerKeySnapshot LoadAnswerKey(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<AnswerKeySnapshot>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to parse answer key '{path}'.");
    }

    internal static HashSet<string> ReadPredictedIds(string resultsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resultsPath);
        var predicted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = File.OpenText(resultsPath);
        if (reader.ReadLine() is not string firstLine)
        {
            return predicted;
        }

        string first = firstLine.TrimStart('\uFEFF').Trim();
        char? sep = first.Contains('\t', StringComparison.Ordinal) ? '\t'
            : first.Contains(',', StringComparison.Ordinal) ? ','
            : null;

        int idCol = 0;
        int? predCol = null;
        bool hasHeader = false;

        if (sep is { } delimiter)
        {
            var header = ParseDelimitedLine(first, delimiter);
            if (IsHeaderRow(header))
            {
                hasHeader = true;
                idCol = FindHeaderIndex(header, "docid", "id", "documentid", "controlnumber", "bates");
                if (idCol < 0)
                {
                    idCol = 0;
                }

                int pIdx = FindHeaderIndex(header, "predicted", "responsive", "decision", "hit", "flagged", "label");
                if (pIdx >= 0)
                {
                    predCol = pIdx;
                }
            }
        }
        else if (IsHeaderRow([first.Trim('"')]))
        {
            hasHeader = true;
        }

        int row = hasHeader ? 1 : 0;
        for (string? raw = hasHeader ? reader.ReadLine() : firstLine; raw is not null; raw = reader.ReadLine())
        {
            row++;
            string line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (sep is { } rowDelimiter)
            {
                var cols = ParseDelimitedLine(line, rowDelimiter);
                if (idCol >= cols.Length)
                {
                    throw new InvalidOperationException($"Row {row} in '{resultsPath}' is missing required ID column index {idCol}.");
                }

                string id = cols[idCol].Trim();
                if (id.Length == 0)
                {
                    continue;
                }

                if (predCol is { } p)
                {
                    if (p >= cols.Length)
                    {
                        throw new InvalidOperationException($"Row {row} in '{resultsPath}' is missing required prediction column index {p}.");
                    }

                    if (IsTruthy(cols[p].Trim()))
                    {
                        predicted.Add(id);
                    }
                }
                else
                {
                    predicted.Add(id);
                }
            }
            else
            {
                predicted.Add(line.Trim('"'));
            }
        }

        return predicted;
    }

    internal static AnswerKeyScoreResult Score(
        AnswerKeySnapshot answerKey,
        IReadOnlySet<string> predictedIds,
        string? searchTerm = null)
    {
        ArgumentNullException.ThrowIfNull(answerKey);
        ArgumentNullException.ThrowIfNull(predictedIds);

        var groundTruth = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var match = answerKey.SearchTerms.FirstOrDefault(
                t => string.Equals(t.Term, searchTerm, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Search term '{searchTerm}' was not found in the answer key.");

            foreach (var doc in match.Documents)
            {
                groundTruth.Add(doc);
            }
        }
        else
        {
            foreach (var term in answerKey.SearchTerms)
            {
                foreach (var doc in term.Documents)
                {
                    groundTruth.Add(doc);
                }
            }
        }

        var predicted = new HashSet<string>(predictedIds, StringComparer.OrdinalIgnoreCase);
        int tp = 0;
        var fps = new List<string>();
        var fns = new List<string>();

        foreach (var doc in predicted.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (groundTruth.Contains(doc))
            {
                tp++;
            }
            else
            {
                fps.Add(doc);
            }
        }

        foreach (var doc in groundTruth.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!predicted.Contains(doc))
            {
                fns.Add(doc);
            }
        }

        long total = Math.Max(answerKey.Documents, tp + fps.Count + fns.Count);
        long tn = Math.Max(0, total - tp - fps.Count - fns.Count);

        double precision = (tp + fps.Count) == 0 ? 1.0 : (double)tp / (tp + fps.Count);
        double recall = (tp + fns.Count) == 0 ? 1.0 : (double)tp / (tp + fns.Count);
        double f1 = (precision + recall) == 0.0 ? 0.0 : 2.0 * precision * recall / (precision + recall);
        double elusion = (fns.Count + tn) == 0 ? 0.0 : (double)fns.Count / (fns.Count + tn);

        var nearMissIds = answerKey.NearMisses
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nearMissFps = fps
            .Where(nearMissIds.Contains)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var splitGroups = new List<string>();
        var expectedSplitGroups = new List<string>();
        foreach (var group in answerKey.DuplicateGroups)
        {
            int members = 1 + group.Copies.Count;
            int hits = (predicted.Contains(group.Original) ? 1 : 0)
                + group.Copies.Count(c => predicted.Contains(c.Id));
            if (hits > 0 && hits < members)
            {
                int truthHits = (groundTruth.Contains(group.Original) ? 1 : 0)
                    + group.Copies.Count(c => groundTruth.Contains(c.Id));
                if (truthHits > 0 && truthHits < members)
                {
                    expectedSplitGroups.Add(group.Original);
                }
                else
                {
                    splitGroups.Add(group.Original);
                }
            }
        }

        return new AnswerKeyScoreResult(
            TotalDocuments: total,
            TruePositives: tp,
            FalsePositives: fps.Count,
            FalseNegatives: fns.Count,
            TrueNegatives: tn,
            Precision: precision,
            Recall: recall,
            F1: f1,
            ElusionRate: elusion,
            NearMissFalsePositives: nearMissFps.Count,
            SplitDuplicateGroups: splitGroups.Count,
            FalsePositiveIds: fps,
            FalseNegativeIds: fns,
            NearMissFalsePositiveIds: nearMissFps,
            SplitGroupOriginals: splitGroups,
            ExpectedSplitGroupOriginals: expectedSplitGroups);
    }

    private static string[] ParseDelimitedLine(string line, char delimiter)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"' && current.Length == 0)
            {
                inQuotes = true;
            }
            else if (ch == delimiter)
            {
                fields.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        fields.Add(current.ToString().Trim());
        return fields.ToArray();
    }

    private static bool IsHeaderRow(string[] header)
    {
        return FindHeaderIndex(header, "docid", "id", "documentid", "controlnumber", "bates") >= 0
            || FindHeaderIndex(header, "predicted", "responsive", "decision", "hit", "flagged", "label") >= 0;
    }

    private static int FindHeaderIndex(string[] header, params string[] names)
    {
        for (int i = 0; i < header.Length; i++)
        {
            string normalized = header[i].Replace("_", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace(" ", string.Empty, StringComparison.Ordinal);
            foreach (var name in names)
            {
                if (string.Equals(normalized, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static bool IsTruthy(string value)
        => value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("y", StringComparison.OrdinalIgnoreCase)
            || value.Equals("responsive", StringComparison.OrdinalIgnoreCase)
            || value.Equals("hit", StringComparison.OrdinalIgnoreCase)
            || value.Equals("positive", StringComparison.OrdinalIgnoreCase);
}
