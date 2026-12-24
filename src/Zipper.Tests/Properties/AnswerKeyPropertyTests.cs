using FsCheck.Xunit;
using Xunit;
using Zipper.AnswerKey;
using Zipper.Config;

namespace Zipper.Tests.Properties;

[Trait("Category", "Property")]
[Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)]
public sealed class AnswerKeyPropertyTests
{
    [Property(MaxTest = 150)]
    public void PlanRecord_MixedBlocks_ShouldKeepRelationshipsWithinTypeAndPreserveCopyBudget(
        int seed, byte size, byte percentage, byte weight)
    {
        int count = size + 1;
        int rate = percentage % 101;
        var mix = new FileTypePlan(
            [new FileTypeRatio { Type = "pdf", Weight = weight + 1 },
             new FileTypeRatio { Type = "eml", Weight = 256 - weight }], count);
        var plan = AnswerKeyPlanner.Create(seed, count, rate, mix);
        foreach (var block in plan.Records.Chunk(100))
        {
            int types = block.Select(record => mix.GetFileType(record.RecordNumber)).Distinct().Count();
            Assert.Equal(Math.Min(block.Length * rate / 100, block.Length - types), block.Count(record => record.IsCopy));
            foreach (var record in block)
            {
                var original = plan[record.ContentIndex];
                Assert.False(original.IsCopy || original.IsNearMiss);
                Assert.Equal(mix.GetFileType(record.RecordNumber), mix.GetFileType(original.RecordNumber));
                Assert.Equal(original.SearchOrdinal, record.SearchOrdinal);
            }
        }
    }
}
