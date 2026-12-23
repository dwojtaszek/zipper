using System.Globalization;

namespace Zipper.AnswerKey;

internal enum AnswerKeyCopyKind
{
    ExactCopy,
    TransportHeader,
    BodySpacing,
}

internal readonly record struct AnswerKeyRecordPlan(
    long RecordNumber,
    long ContentIndex,
    bool IsCopy,
    AnswerKeyCopyKind? CopyKind,
    long? OriginalRecordNumber);

internal sealed class AnswerKeyPlan
{
    public required int Seed { get; init; }

    public required long DocumentCount { get; init; }

    public required int DuplicateRate { get; init; }

    public required IReadOnlyList<AnswerKeyRecordPlan> Records { get; init; }

    public AnswerKeyRecordPlan this[long recordNumber] => this.Records[checked((int)recordNumber - 1)];
}

internal static class AnswerKeyPlanner
{
    internal const int BlockSize = 100;
    internal const string DuplicateRule = "relativity-processing-2026";

    internal static AnswerKeyPlan Create(int seed, long documentCount, int duplicateRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(documentCount);
        ArgumentOutOfRangeException.ThrowIfNegative(duplicateRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(duplicateRate, 100);

        var records = new AnswerKeyRecordPlan[documentCount];
        for (long recordNumber = 1; recordNumber <= documentCount; recordNumber++)
        {
            records[recordNumber - 1] = PlanRecord(seed, documentCount, duplicateRate, recordNumber);
        }

        return new AnswerKeyPlan
        {
            Seed = seed,
            DocumentCount = documentCount,
            DuplicateRate = duplicateRate,
            Records = records,
        };
    }

    internal static AnswerKeyRecordPlan PlanRecord(int seed, long documentCount, int duplicateRate, long recordNumber)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(documentCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordNumber);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(recordNumber, documentCount);

        long blockIndex = (recordNumber - 1) / BlockSize;
        int offsetInBlock = (int)((recordNumber - 1) % BlockSize);
        int thisBlockSize = (int)Math.Min(BlockSize, documentCount - (blockIndex * BlockSize));
        int copyCount = Math.Min(thisBlockSize * duplicateRate / 100, Math.Max(0, thisBlockSize - 1));

        int[] order = ShuffleBlock(seed, blockIndex, thisBlockSize);
        int rank = Array.IndexOf(order, offsetInBlock);
        if (rank < 0)
        {
            throw new InvalidOperationException($"Record {recordNumber} is missing from the Answer Key block shuffle.");
        }

        if (rank < copyCount)
        {
            int originalCount = thisBlockSize - copyCount;
            int originalRank = copyCount + (rank % originalCount);
            int originalOffset = order[originalRank];
            long originalRecordNumber = (blockIndex * BlockSize) + originalOffset + 1;
            var kind = (AnswerKeyCopyKind)(rank % 3);
            return new AnswerKeyRecordPlan(recordNumber, originalRecordNumber, IsCopy: true, kind, originalRecordNumber);
        }

        return new AnswerKeyRecordPlan(recordNumber, recordNumber, IsCopy: false, CopyKind: null, OriginalRecordNumber: null);
    }

    internal static string FormatDocumentId(long recordNumber)
        => string.Create(CultureInfo.InvariantCulture, $"DOC{recordNumber:D8}");

    internal static string FormatMessageId(long contentIndex, int seed)
        => string.Create(CultureInfo.InvariantCulture, $"<doc{contentIndex:D8}.{seed}@mail.example.com>");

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
