using System.Text.Json;
using System.Text.Json.Serialization;
using Zipper.Redaction;
using Zipper.Validation;

namespace Zipper.AnswerKey;

/// <summary>
/// Pre-dispatch CLI short-circuit for <c>--score-answer-key</c>: evaluates downstream
/// review/search/AI output against an Answer Key sidecar (and optional Rule 502(b)
/// redaction sidecar) and emits a unified <see cref="OracleReport"/>.
/// </summary>
internal static class AnswerKeyScorerCliWorkflow
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    internal static int Run(string[] args)
    {
        string? answerKeyPath = null;
        string? resultsPath = null;
        string? searchTerm = null;
        string? redactionKeyPath = null;
        string? exportDir = null;
        string? outputPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            if (string.Equals(flag, "--score-answer-key", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                answerKeyPath = args[++i];
            }
            else if (string.Equals(flag, "--results", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                resultsPath = args[++i];
            }
            else if (string.Equals(flag, "--search-term", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                searchTerm = args[++i];
            }
            else if (string.Equals(flag, "--redaction-key", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                redactionKeyPath = args[++i];
            }
            else if (string.Equals(flag, "--export-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                exportDir = args[++i];
            }
            else if (string.Equals(flag, "--output", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                outputPath = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Error: --score-answer-key accepts only --score-answer-key <path>, --results <path>, --search-term <term>, --redaction-key <path>, --export-dir <dir>, and --output <path>. Unexpected: '{flag}'.");
                return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(answerKeyPath))
        {
            Console.Error.WriteLine("Error: --score-answer-key requires an answer key JSON path.");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(resultsPath))
        {
            Console.Error.WriteLine("Error: --score-answer-key requires --results <path>.");
            return 1;
        }

        if (!string.IsNullOrWhiteSpace(redactionKeyPath) && string.IsNullOrWhiteSpace(exportDir))
        {
            Console.Error.WriteLine("Error: --redaction-key requires --export-dir <dir>.");
            return 1;
        }

        try
        {
            var answerKey = AnswerKeyScorer.LoadAnswerKey(answerKeyPath);
            var predicted = AnswerKeyScorer.ReadPredictedIds(resultsPath);
            var score = AnswerKeyScorer.Score(answerKey, predicted, searchTerm);

            var metrics = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["totalDocuments"] = score.TotalDocuments,
                ["truePositives"] = score.TruePositives,
                ["falsePositives"] = score.FalsePositives,
                ["falseNegatives"] = score.FalseNegatives,
                ["trueNegatives"] = score.TrueNegatives,
                ["precision"] = Math.Round(score.Precision, 6, MidpointRounding.AwayFromZero),
                ["recall"] = Math.Round(score.Recall, 6, MidpointRounding.AwayFromZero),
                ["f1"] = Math.Round(score.F1, 6, MidpointRounding.AwayFromZero),
                ["elusionRate"] = Math.Round(score.ElusionRate, 6, MidpointRounding.AwayFromZero),
                ["nearMissFalsePositives"] = score.NearMissFalsePositives,
                ["splitDuplicateGroups"] = score.SplitDuplicateGroups,
            };

            var report = new OracleReport
            {
                Workflow = "score-answer-key",
                Subject = resultsPath,
                Metrics = metrics,
            };
            report.Counts.Passed = score.TruePositives;

            foreach (var doc in score.FalsePositiveIds)
            {
                report.Add("false-positive", "error", doc, resultsPath, $"Document '{doc}' was predicted responsive but is not in the Answer Key ground truth.");
            }

            foreach (var doc in score.FalseNegativeIds)
            {
                report.Add("false-negative", "error", doc, resultsPath, $"Document '{doc}' is in the Answer Key ground truth but was missed.");
            }

            foreach (var doc in score.NearMissFalsePositiveIds)
            {
                report.Add("near-miss-false-positive", "info", doc, resultsPath, $"Planted near-miss '{doc}' was flagged as responsive.");
            }

            foreach (var original in score.SplitGroupOriginals)
            {
                report.Add("duplicate-group-split", "error", original, resultsPath, $"Duplicate group '{original}' received inconsistent predictions across its copies.");
            }

            foreach (var original in score.ExpectedSplitGroupOriginals)
            {
                report.Add("duplicate-group-expected-split", "info", original, resultsPath, $"Duplicate group '{original}' has differing ground-truth labels (e.g. phrase-breaking copy).");
            }

            if (!string.IsNullOrWhiteSpace(redactionKeyPath) && !string.IsNullOrWhiteSpace(exportDir))
            {
                var redactionKey = RedactionLeakVerifier.LoadAnswerKey(redactionKeyPath);
                var leakResult = RedactionLeakVerifier.Verify(exportDir, redactionKey, redactionKeyPath);
                metrics["leaksExpected"] = leakResult.LeaksExpected;
                metrics["leaksDetected"] = leakResult.LeaksDetected;
                metrics["leaksMissed"] = leakResult.LeaksMissed;
                metrics["cleanSpilled"] = leakResult.CleanSpilled;
                metrics["leakDetectionRate"] = Math.Round(leakResult.LeakDetectionRate, 6, MidpointRounding.AwayFromZero);

                foreach (var finding in leakResult.Findings)
                {
                    string severity = finding.Outcome switch
                    {
                        "spilled" => "error",
                        "missed" => "error",
                        _ => "info",
                    };
                    report.Add($"redaction-{finding.Outcome}", severity, finding.Bates, finding.FoundInPath, $"Redaction check ({finding.Kind}) for '{finding.Bates}': {finding.Outcome}.");
                }
            }

            report.FinalizeStatus();
            string json = JsonSerializer.Serialize(report, JsonOptions);
            Console.WriteLine(json);
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                File.WriteAllText(outputPath, json);
            }

            return string.Equals(report.Status, "passed", StringComparison.Ordinal) ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }
}
