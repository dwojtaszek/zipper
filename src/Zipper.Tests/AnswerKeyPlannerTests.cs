using Xunit;
using Zipper.AnswerKey;

namespace Zipper.Tests;

public class AnswerKeyPlannerTests
{
    [Fact]
    public void ForRequest_ReplayWithoutOriginal_PromotesFirstCopyAndDropsDanglingReferences()
    {
        var request = new FileGenerationRequest
        {
            Output = new() { FileCount = 100, RecordIndexes = [1, 2] },
            Metadata = new() { Seed = 42, AnswerKey = true, DuplicateRate = 100 },
        };
        var plan = AnswerKeyPlanner.ForRequest(request);
        Assert.False(plan[1].IsCopy);
        Assert.True(plan[2].IsCopy);
        Assert.Equal(1, plan[2].OriginalRecordNumber);
        request.Metadata = request.Metadata with { DuplicateRate = 20 };
        var full = AnswerKeyPlanner.Create(42, 100, 20);
        var miss = full.Records.First(record => record.IsNearMiss);
        request.Output = request.Output with { RecordIndexes = [miss.RecordNumber] };
        Assert.Null(Assert.Single(AnswerKeyPlanner.ForRequest(request).Records).ResemblesRecordNumber);
        request.Output = request.Output with { RecordIndexes = [miss.RecordNumber, miss.ContentIndex] };
        Assert.Equal(miss.ContentIndex, AnswerKeyPlanner.ForRequest(request)[miss.RecordNumber].ResemblesRecordNumber);
    }

    [Fact]
    public void ForRequest_SparseReplay_IndexesByRecordNumber()
    {
        var request = new FileGenerationRequest
        {
            Output = new() { FileCount = 100, RecordIndexes = [2, 3] },
            Metadata = new() { Seed = 42, AnswerKey = true },
        };
        var plan = AnswerKeyPlanner.ForRequest(request);
        Assert.Equal(2, plan[2].RecordNumber);
        Assert.Equal(3, plan[3].RecordNumber);
        Assert.Throws<InvalidOperationException>(() => plan[1]);
    }

    [Fact]
    public void PlanRecord_MatchesFullPlan_ForAnyRecord()
    {
        const int seed = 42;
        const int count = 250;
        const int rate = 20;
        var plan = AnswerKeyPlanner.Create(seed, count, rate);

        for (long record = 1; record <= count; record++)
        {
            Assert.Equal(plan[record], AnswerKeyPlanner.PlanRecord(seed, count, rate, record));
        }
    }

    [Fact]
    public void Create_RateTwenty_OnFullBlock_PlantsTwentyCopies()
    {
        var plan = AnswerKeyPlanner.Create(seed: 42, documentCount: 100, duplicateRate: 20);

        Assert.Equal(20, plan.Records.Count(record => record.IsCopy));
        Assert.Equal(6, plan.Records.Count(record => record.IsNearMiss));
        Assert.Equal(74, plan.Records.Count(record => !record.IsCopy && !record.IsNearMiss));
        Assert.All(plan.Records.Where(record => record.IsCopy), record =>
        {
            Assert.True(record.OriginalRecordNumber is >= 1 and <= 100);
            Assert.Equal(record.OriginalRecordNumber, record.ContentIndex);
            Assert.NotEqual(record.RecordNumber, record.ContentIndex);
            Assert.False(record.IsNearMiss);
        });
        Assert.All(plan.Records.Where(record => record.IsNearMiss), record =>
        {
            Assert.Equal(record.ResemblesRecordNumber, record.ContentIndex);
            Assert.NotEqual(record.RecordNumber, record.ContentIndex);
            Assert.Null(record.CopyKind);
            Assert.Null(record.OriginalRecordNumber);
        });
        Assert.All(plan.Records.Where(record => !record.IsCopy && !record.IsNearMiss), record =>
        {
            Assert.Equal(record.RecordNumber, record.ContentIndex);
            Assert.Null(record.CopyKind);
            Assert.Null(record.OriginalRecordNumber);
            Assert.Null(record.NearMissKind);
        });
    }

    [Fact]
    public void Create_RateZero_ProducesNoCopies()
    {
        var plan = AnswerKeyPlanner.Create(seed: 7, documentCount: 50, duplicateRate: 0);
        Assert.DoesNotContain(plan.Records, record => record.IsCopy);
    }

    [Fact]
    public void Create_RateOneHundred_KeepsOneOriginalPerBlock()
    {
        var plan = AnswerKeyPlanner.Create(seed: 3, documentCount: 100, duplicateRate: 100);
        Assert.Equal(99, plan.Records.Count(record => record.IsCopy));
        Assert.Equal(1, plan.Records.Count(record => !record.IsCopy && !record.IsNearMiss));
        Assert.DoesNotContain(plan.Records, record => record.IsNearMiss);
    }

    [Fact]
    public void CopyKinds_CycleExactThenTransportThenBodySpacing()
    {
        var plan = AnswerKeyPlanner.Create(seed: 42, documentCount: 100, duplicateRate: 20);
        var copies = plan.Records.Where(record => record.IsCopy).OrderBy(record => record.RecordNumber).ToList();
        var kinds = copies.Select(copy => copy.CopyKind).ToArray();
        Assert.Contains(AnswerKeyCopyKind.ExactCopy, kinds);
        Assert.Contains(AnswerKeyCopyKind.TransportHeader, kinds);
        Assert.Contains(AnswerKeyCopyKind.BodySpacing, kinds);

        var byRank = copies
            .Select(copy => AnswerKeyPlanner.PlanRecord(42, 100, 20, copy.RecordNumber))
            .OrderBy(copy => copy.RecordNumber)
            .ToList();
        Assert.Equal(20, byRank.Count);
    }

    [Fact]
    public void FormatMessageId_UsesContentIndexAndSeed()
    {
        Assert.Equal("<doc00000012.42@mail.example.com>", AnswerKeyPlanner.FormatMessageId(12, 42));
        Assert.Equal("DOC00000012", AnswerKeyPlanner.FormatDocumentId(12));
    }

    [Fact]
    public void Create_RateTwenty_OnFullBlock_PlantsAllSixNearMissKinds()
    {
        var plan = AnswerKeyPlanner.Create(seed: 42, documentCount: 100, duplicateRate: 20);
        var kinds = plan.Records
            .Where(record => record.IsNearMiss)
            .Select(record => record.NearMissKind!.Value)
            .ToHashSet();
        Assert.Equal(Enum.GetValues<AnswerKeyNearMissKind>().ToHashSet(), kinds);
    }

    [Fact]
    public void SameSeed_ProducesIdenticalPlans()
    {
        var first = AnswerKeyPlanner.Create(99, 130, 25);
        var second = AnswerKeyPlanner.Create(99, 130, 25);
        Assert.Equal(first.Records, second.Records);
    }
}
