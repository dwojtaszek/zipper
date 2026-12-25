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

    internal static async Task WriteAsync(string destinationPath, AnswerKeyPlan plan, Func<long, bool>? exactCopyForRecord, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();

        var groups = new List<AnswerKeyDuplicateGroupJson>();
        var copiesByOriginal = new Dictionary<long, List<AnswerKeyCopyJson>>();
        foreach (var record in plan.Records)
        {
            if (!record.IsCopy
                || record.OriginalRecordNumber is not { } original
                || record.CopyKind is not { } plannedKind)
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
                : plannedKind;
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
            DuplicateGroups: groups,
            NearMisses: NearMisses(plan),
            SearchTerms: SearchTerms(plan, exactCopyForRecord));

        string staging = destinationPath + "." + Path.GetRandomFileName();
        var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, destinationPath, overwrite: true);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }
    }

    private static IReadOnlyList<AnswerKeyNearMissJson> NearMisses(AnswerKeyPlan plan)
    {
        var nearMisses = new List<AnswerKeyNearMissJson>();
        foreach (var record in plan.Records)
        {
            if (record.NearMissKind is not { } kind || record.ResemblesRecordNumber is not { } resembles)
            {
                continue;
            }

            nearMisses.Add(new AnswerKeyNearMissJson(
                AnswerKeyPlanner.FormatDocumentId(record.RecordNumber),
                AnswerKeyPlanner.FormatDocumentId(resembles),
                kind.ToString()));
        }

        return nearMisses;
    }

    private static IReadOnlyList<AnswerKeySearchTermJson> SearchTerms(
        AnswerKeyPlan plan,
        Func<long, bool>? exactCopyForRecord)
    {
        return
        [
            new AnswerKeySearchTermJson(
                AnswerKeyContent.WordTerm,
                Hits(plan, AnswerKeyContent.WordTerm, exactCopyForRecord)),
            new AnswerKeySearchTermJson(
                AnswerKeyContent.PhraseTermJson,
                Hits(plan, AnswerKeyContent.PhraseTerm, exactCopyForRecord)),
        ];
    }

    private static IReadOnlyList<string> Hits(
        AnswerKeyPlan plan,
        string fragment,
        Func<long, bool>? exactCopyForRecord)
    {
        var hits = new List<string>();
        foreach (var record in plan.Records)
        {
            if (!ContainsFragment(record, fragment, exactCopyForRecord))
            {
                continue;
            }

            hits.Add(AnswerKeyPlanner.FormatDocumentId(record.RecordNumber));
        }

        return hits;
    }

    private static bool ContainsFragment(
        AnswerKeyRecordPlan record,
        string fragment,
        Func<long, bool>? exactCopyForRecord)
    {
        var planted = AnswerKeyContent.PlantedBodyFragment(record.SearchOrdinal);
        if (!string.Equals(planted, fragment, StringComparison.Ordinal))
        {
            return false;
        }

        bool phrase = string.Equals(fragment, AnswerKeyContent.PhraseTerm, StringComparison.Ordinal)
            || string.Equals(fragment, AnswerKeyContent.PhraseDecoy, StringComparison.Ordinal);
        bool spacingBreaksPhrase = phrase
            && record.CopyKind == AnswerKeyCopyKind.BodySpacing
            && exactCopyForRecord?.Invoke(record.RecordNumber) != true;
        return !spacingBreaksPhrase;
    }

    private sealed record AnswerKeyFileJson(
        int SchemaVersion,
        int Seed,
        string DuplicateRule,
        long Documents,
        IReadOnlyList<AnswerKeyDuplicateGroupJson> DuplicateGroups,
        IReadOnlyList<AnswerKeyNearMissJson> NearMisses,
        IReadOnlyList<AnswerKeySearchTermJson> SearchTerms);

    private sealed record AnswerKeyNearMissJson(string Id, string Resembles, string Difference);

    private sealed record AnswerKeySearchTermJson(string Term, IReadOnlyList<string> Documents);

    private sealed record AnswerKeyDuplicateGroupJson(
        string Original,
        IReadOnlyList<AnswerKeyCopyJson> Copies);

    private sealed record AnswerKeyCopyJson(string Id, string Kind);
}
