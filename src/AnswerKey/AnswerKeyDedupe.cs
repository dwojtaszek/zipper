namespace Zipper.AnswerKey;

internal static class AnswerKeyDedupe
{
    private static readonly object Gate = new();
    private static AnswerKeyPlan? cachedPlan;
    private static HashSet<long>? cachedOriginalsWithCopies;

    internal static string GroupId(FileGenerationRequest request, long recordNumber)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Metadata.AnswerKey || request.Metadata.Seed is not { } seed)
        {
            return string.Empty;
        }

        var (plan, originalsWithCopies) = Plan(seed, request.Output.FileCount, request.Metadata.DuplicateRate);
        var record = plan[recordNumber];
        if (record.IsCopy && record.OriginalRecordNumber is { } original)
        {
            return AnswerKeyPlanner.FormatDocumentId(original);
        }

        if (record.IsNearMiss)
        {
            return string.Empty;
        }

        return originalsWithCopies.Contains(record.RecordNumber)
            ? AnswerKeyPlanner.FormatDocumentId(record.RecordNumber)
            : string.Empty;
    }

    private static (AnswerKeyPlan Plan, HashSet<long> OriginalsWithCopies) Plan(
        int seed,
        long documentCount,
        int duplicateRate)
    {
        lock (Gate)
        {
            if (cachedPlan is { } plan
                && plan.Seed == seed
                && plan.DocumentCount == documentCount
                && plan.DuplicateRate == duplicateRate
                && cachedOriginalsWithCopies is not null)
            {
                return (plan, cachedOriginalsWithCopies);
            }

            plan = AnswerKeyPlanner.Create(seed, documentCount, duplicateRate);
            var originals = new HashSet<long>();
            foreach (var record in plan.Records)
            {
                if (record.IsCopy && record.OriginalRecordNumber is { } original)
                {
                    originals.Add(original);
                }
            }

            cachedPlan = plan;
            cachedOriginalsWithCopies = originals;
            return (plan, originals);
        }
    }
}
