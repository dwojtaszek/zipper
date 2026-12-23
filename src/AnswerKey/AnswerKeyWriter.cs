using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zipper.AnswerKey;

internal static class AnswerKeyWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static string PathForArchive(string zipFilePath)
        => Path.Combine(
            Path.GetDirectoryName(zipFilePath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(zipFilePath) + "_answer_key.json");

    internal static void Write(string destinationPath, AnswerKeyPlan plan, Func<long, bool>? exactCopyForRecord = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(plan);

        var groups = new List<AnswerKeyDuplicateGroupJson>();
        var copiesByOriginal = new Dictionary<long, List<AnswerKeyCopyJson>>();
        foreach (var record in plan.Records)
        {
            if (!record.IsCopy
                || record.OriginalRecordNumber is not { } original
                || record.CopyKind is not { } kind)
            {
                continue;
            }

            if (!copiesByOriginal.TryGetValue(original, out var copies))
            {
                copies = [];
                copiesByOriginal[original] = copies;
            }

            var kind = exactCopyForRecord?.Invoke(record.RecordNumber) == true
                ? AnswerKeyCopyKind.ExactCopy
                : record.CopyKind!.Value;
            copies.Add(new AnswerKeyCopyJson(
                AnswerKeyPlanner.FormatDocumentId(record.RecordNumber),
                kind.ToString()));
        }

        foreach (var (original, copies) in copiesByOriginal.OrderBy(pair => pair.Key))
        {
            groups.Add(new AnswerKeyDuplicateGroupJson(
                AnswerKeyPlanner.FormatDocumentId(original),
                copies));
        }

        var document = new AnswerKeyFileJson(
            SchemaVersion: 1,
            Seed: plan.Seed,
            DuplicateRule: AnswerKeyPlanner.DuplicateRule,
            Documents: plan.DocumentCount,
            DuplicateGroups: groups);

        File.WriteAllText(destinationPath, JsonSerializer.Serialize(document, JsonOptions));
    }

    private sealed record AnswerKeyFileJson(
        int SchemaVersion,
        int Seed,
        string DuplicateRule,
        long Documents,
        IReadOnlyList<AnswerKeyDuplicateGroupJson> DuplicateGroups);

    private sealed record AnswerKeyDuplicateGroupJson(
        string Original,
        IReadOnlyList<AnswerKeyCopyJson> Copies);

    private sealed record AnswerKeyCopyJson(string Id, string Kind);
}
