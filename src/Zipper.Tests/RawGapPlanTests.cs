using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawGapPlanTests
{
    private static readonly IReadOnlySet<RawSource> AllSources = new HashSet<RawSource>(Enum.GetValues<RawSource>());

    private static RawGapPlan Plan(string[] gaps, long seed = 42, string start = "2025-03-01", string end = "2025-03-30")
    {
        Assert.True(
            RawGapPlan.TryCreate(start, end, gaps, [AllSources, AllSources, AllSources], seed, out var plan, out var error),
            error);
        return plan!;
    }

    private static int[] Days(IReadOnlyList<RawDays> ranges)
        => [.. ranges.SelectMany(range => Enumerable.Range(range.First.Day, range.Count))];

    [Fact]
    public void NamedRules_UnionPerSource_AndIntersectAcrossSources()
    {
        var plan = Plan(["1:2025-03-01..2025-03-10", "1/mail:2025-03-05..2025-03-15"]);

        Assert.Equal(Enumerable.Range(1, 15), Days(plan.Missing(1, RawSource.Mail)));
        Assert.Equal(Enumerable.Range(1, 10), Days(plan.Missing(1, RawSource.Chat)));
        Assert.Equal(Enumerable.Range(1, 10), Days(plan.Missing(1, RawSource.Documents)));
        Assert.Equal(Enumerable.Range(1, 10), Days(plan.MissingFromAll(1, AllSources)));
        Assert.Empty(plan.Missing(2, RawSource.Mail));
    }

    [Fact]
    public void Percentages_SelectRoundedDayCounts_AndOneBlock()
    {
        var plan = Plan(["1:random=20%", "2/mail:block=20%"]);

        var random = Days(plan.Missing(1, RawSource.Mail));
        Assert.Equal(6, random.Distinct().Count());
        Assert.Equal(random, Days(plan.Missing(1, RawSource.Chat)));
        var block = Assert.Single(plan.Missing(2, RawSource.Mail));
        Assert.Equal(6, block.Count);
        Assert.Empty(plan.Missing(2, RawSource.Chat));

        // Half a day rounds up: 5 days at 30 percent is 1.5.
        var half = Plan(["1:random=30%"], end: "2025-03-05");
        Assert.Equal(2, half.Missing(1, RawSource.Mail).Sum(range => range.Count));
    }

    [Fact]
    public void AdjacentRanges_MergeAcrossALeapDay()
    {
        var plan = Plan(["1:2024-02-28..2024-02-29", "1:2024-03-01..2024-03-01"], start: "2024-02-27", end: "2024-03-02");

        var merged = Assert.Single(plan.Missing(1, RawSource.Mail));
        Assert.Equal(new RawDays(new DateOnly(2024, 2, 28), new DateOnly(2024, 3, 1)), merged);
        Assert.Equal(3, merged.Count);
    }

    [Fact]
    public void OneDayPeriod_IsValidWithoutAGapOnly()
    {
        Assert.Equal(1, Plan([], start: "2025-03-01", end: "2025-03-01").Period.Count);
        Rejected("2025-03-01", "2025-03-01", "1:2025-03-01..2025-03-01");
    }

    [Fact]
    public void Draws_ReplayForSeedAndOwner_RegardlessOfRuleOrder()
    {
        var first = Plan(["1:random=20%", "2:random=20%"]);
        var reordered = Plan(["2:random=20%", "1:random=20%"]);

        Assert.Equal(first.Missing(1, RawSource.Mail), reordered.Missing(1, RawSource.Mail));
        Assert.Equal(first.Missing(2, RawSource.Mail), reordered.Missing(2, RawSource.Mail));
        Assert.NotEqual(first.Missing(1, RawSource.Mail), first.Missing(2, RawSource.Mail));
        Assert.NotEqual(first.Missing(1, RawSource.Mail), Plan(["1:random=20%"], seed: 43).Missing(1, RawSource.Mail));
    }

    [Theory]
    [InlineData("all:random=20%", "1/mail:block=30%")]
    [InlineData("1/mail:block=30%", "all:random=20%")]
    [InlineData("1:2025-03-02..2025-03-03", "1/chat:random=20%")]
    public void AutomaticOverlap_IsRejected(string first, string second)
        => Rejected("2025-03-01", "2025-03-30", first, second);

    [Theory]
    [InlineData("2025-03-01", null)]
    [InlineData("2025-3-01", "2025-03-30")]
    [InlineData("2025-03-30", "2025-03-01")]
    [InlineData("1979-12-31", "1980-01-02")]
    [InlineData("2038-01-18", "2038-01-19")]
    public void InvalidPeriod_IsRejected(string start, string? end) => Rejected(start, end);

    [Theory]
    [InlineData("0:random=20%")]
    [InlineData("4:random=20%")]
    [InlineData("1/audio:random=20%")]
    [InlineData("1/mail/chat:random=20%")]
    [InlineData("1:random=20")]
    [InlineData("1:random=100%")]
    [InlineData("1:random=1%")]
    [InlineData("1:block=99%")]
    [InlineData("1:2025-03-14..2025-03-09")]
    [InlineData("1:2025-02-28..2025-03-02")]
    [InlineData("1:2025-03-01..2025-03-30")]
    public void InvalidGap_IsRejected(string gap) => Rejected("2025-03-01", "2025-03-30", gap);

    [Fact]
    public void NamedSource_MustExistForEveryTargetedOwner()
    {
        IReadOnlySet<RawSource> mailOnly = new HashSet<RawSource> { RawSource.Mail };

        Assert.False(RawGapPlan.TryCreate(
            "2025-03-01", "2025-03-30", ["all/chat:2025-03-02..2025-03-03"], [AllSources, mailOnly], 42, out _, out var error));
        Assert.Contains("custodian 2", error, StringComparison.Ordinal);
    }

    private static void Rejected(string start, string? end, params string[] gaps)
    {
        Assert.False(RawGapPlan.TryCreate(start, end, gaps, [AllSources, AllSources, AllSources], 42, out var plan, out var error));
        Assert.Null(plan);
        Assert.NotEmpty(error!);
    }
}
