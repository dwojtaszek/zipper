using System.Globalization;
using Zipper.Config;

namespace Zipper.AnswerKey;

internal enum AnswerKeyCopyKind
{
    ExactCopy,
    TransportHeader,
    BodySpacing,
}

internal enum AnswerKeyNearMissKind
{
    BodyWord,
    SubjectCase,
    SentSecond,
    Recipient,
    Bcc,
    Attachment,
}

internal readonly record struct AnswerKeyRecordPlan(
    long RecordNumber,
    long ContentIndex,
    bool IsCopy,
    AnswerKeyCopyKind? CopyKind,
    long? OriginalRecordNumber,
    AnswerKeyNearMissKind? NearMissKind = null,
    long? ResemblesRecordNumber = null,
    int SearchOrdinal = 0)
{
    internal bool IsNearMiss => this.NearMissKind is not null;
}

internal sealed class AnswerKeyPlan
{
    public required int Seed { get; init; }

    public long DocumentCount => this.Records.Count;

    public required int DuplicateRate { get; init; }

    public required IReadOnlyList<AnswerKeyRecordPlan> Records { get; init; }

    public AnswerKeyRecordPlan this[long recordNumber] =>
        recordNumber > 0 && recordNumber <= this.Records.Count && this.Records[(int)recordNumber - 1].RecordNumber == recordNumber
            ? this.Records[(int)recordNumber - 1]
            : this.Records.First(record => record.RecordNumber == recordNumber);
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
internal readonly record struct AnswerKeyBlockLayout(int CopyCount, int NearMissCount, int OriginalCount);

internal static class AnswerKeyPlanner
{
    internal const int BlockSize = 100;
    internal const int NearMissKindCount = 6;
    internal const string DuplicateRule = "relativity-processing-2026";

    internal static AnswerKeyPlan ForRequest(FileGenerationRequest request)
    {
        var output = request.Output;
        int seed = request.Metadata.Seed ?? throw new InvalidOperationException("Answer Key mode requires a Seed.");
        int rate = request.Metadata.DuplicateRate;
        if (output.RecordIndexes is not { Count: > 0 } indexes)
        {
            return Create(seed, output.FileCount, rate, output.FileTypePlan);
        }

        var selected = indexes.ToHashSet();
        var representatives = new Dictionary<long, long>();
        var records = new List<AnswerKeyRecordPlan>(selected.Count);
        foreach (long index in selected.Order())
        {
            var record = PlanRecord(seed, output.FileCount, rate, index, output.FileTypePlan);
            if (record.OriginalRecordNumber is { } original && !selected.Contains(original))
            {
                // Copies can survive replay without their original. Keep their content identity unchanged.
                record = representatives.TryGetValue(original, out long representative)
                    ? record with { OriginalRecordNumber = representative }
                    : record with { IsCopy = false, OriginalRecordNumber = null };
                representatives.TryAdd(original, index);
            }
            else if (record.ResemblesRecordNumber is { } resembles && !selected.Contains(resembles))
            {
                record = record with { ResemblesRecordNumber = null };
            }

            records.Add(record);
        }

        return new AnswerKeyPlan { Seed = seed, DuplicateRate = rate, Records = records };
    }

    internal static AnswerKeyPlan Create(int seed, long documentCount, int duplicateRate, FileTypePlan? mix = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(documentCount);
        ArgumentOutOfRangeException.ThrowIfNegative(duplicateRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(duplicateRate, 100);

        var records = new AnswerKeyRecordPlan[documentCount];
        for (long recordNumber = 1; recordNumber <= documentCount; recordNumber++)
        {
            records[recordNumber - 1] = PlanRecord(seed, documentCount, duplicateRate, recordNumber, mix);
        }

        return new AnswerKeyPlan
        {
            Seed = seed,
            DuplicateRate = duplicateRate,
            Records = records,
        };
    }

    internal static AnswerKeyRecordPlan PlanRecord(int seed, long documentCount, int duplicateRate, long recordNumber, FileTypePlan? mix = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(documentCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordNumber);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(recordNumber, documentCount);

        long blockIndex = (recordNumber - 1) / BlockSize;
        int offsetInBlock = (int)((recordNumber - 1) % BlockSize);
        int thisBlockSize = (int)Math.Min(BlockSize, documentCount - (blockIndex * BlockSize));
        var layout = LayoutForBlock(thisBlockSize, duplicateRate);

        int[] order = ShuffleBlock(seed, blockIndex, thisBlockSize);
        if (mix is not null)
        {
            long first = (blockIndex * BlockSize) + 1;
            string type = mix.GetFileType(recordNumber);
            int[] sameType = Array.FindAll(order, offset => mix.GetFileType(first + offset) == type);
            if (sameType.Length != thisBlockSize)
            {
                // Split the block's copy budget, reserving one original per represented type.
                int firstCount = mix.GetFileType(first) == type ? sameType.Length : thisBlockSize - sameType.Length;
                int total = Math.Min(layout.CopyCount, thisBlockSize - 2);
                int firstCopies = Math.Clamp(firstCount * duplicateRate / 100,
                    Math.Max(0, total - (thisBlockSize - firstCount - 1)), Math.Min(total, firstCount - 1));
                int copies = mix.GetFileType(first) == type ? firstCopies : total - firstCopies;
                layout = LayoutForCopies(sameType.Length, copies);
                order = sameType;
            }
        }

        int rank = Array.IndexOf(order, offsetInBlock);
        if (rank < 0)
        {
            throw new InvalidOperationException($"Record {recordNumber} is missing from the Answer Key block shuffle.");
        }

        if (rank < layout.CopyCount)
        {
            long originalRecordNumber = OriginalRecordAt(order, blockIndex, layout, rank % layout.OriginalCount);
            var kind = (AnswerKeyCopyKind)(rank % 3);
            return new AnswerKeyRecordPlan(
                recordNumber,
                originalRecordNumber,
                IsCopy: true,
                kind,
                originalRecordNumber,
                SearchOrdinal: rank % layout.OriginalCount);
        }

        int nearMissIndex = rank - layout.CopyCount;
        if (nearMissIndex < layout.NearMissCount)
        {
            long originalRecordNumber = OriginalRecordAt(order, blockIndex, layout, nearMissIndex % layout.OriginalCount);
            var kind = (AnswerKeyNearMissKind)(nearMissIndex % NearMissKindCount);
            return new AnswerKeyRecordPlan(
                recordNumber,
                originalRecordNumber,
                IsCopy: false,
                CopyKind: null,
                OriginalRecordNumber: null,
                kind,
                originalRecordNumber,
                nearMissIndex % layout.OriginalCount);
        }

        return new AnswerKeyRecordPlan(recordNumber, recordNumber, IsCopy: false, CopyKind: null, OriginalRecordNumber: null,
            SearchOrdinal: rank - layout.CopyCount - layout.NearMissCount);
    }

    internal static AnswerKeyBlockLayout LayoutForBlock(int blockSize, int duplicateRate)
    {
        int copyCount = Math.Min(blockSize * duplicateRate / 100, Math.Max(0, blockSize - 1));
        return LayoutForCopies(blockSize, copyCount);
    }

    private static AnswerKeyBlockLayout LayoutForCopies(int blockSize, int copyCount)
    {
        int remaining = blockSize - copyCount;
        int nearMissCount = Math.Min(NearMissKindCount, Math.Max(0, remaining - 1));
        int originalCount = remaining - nearMissCount;
        return new AnswerKeyBlockLayout(copyCount, nearMissCount, originalCount);
    }

    internal static string FormatDocumentId(long recordNumber)
        => string.Create(CultureInfo.InvariantCulture, $"DOC{recordNumber:D8}");

    internal static string FormatMessageId(long contentIndex, int seed)
        => string.Create(CultureInfo.InvariantCulture, $"<doc{contentIndex:D8}.{seed}@mail.example.com>");

    private static long OriginalRecordAt(int[] order, long blockIndex, in AnswerKeyBlockLayout layout, int originalOrdinal)
    {
        int originalRank = layout.CopyCount + layout.NearMissCount + originalOrdinal;
        int originalOffset = order[originalRank];
        return (blockIndex * BlockSize) + originalOffset + 1;
    }

    private static int[] ShuffleBlock(int seed, long blockIndex, int blockSize)
    {
        var order = new int[blockSize];
        for (int i = 0; i < blockSize; i++)
        {
            order[i] = i;
        }

#pragma warning disable S2245 // Seeded replay, not cryptographic randomness.
        var random = new Random(unchecked(seed + (397 * (int)blockIndex)));
#pragma warning restore S2245
        for (int i = blockSize - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        return order;
    }
}
