using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawAllocationTests
{
    private static RawFilePlan Plan(long count, int owners, string? types = null)
    {
        Assert.True(RawFilePlan.TryCreate(count, owners, null, null, types, true, false, out var plan, out var error), error);
        return plan!;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 1000)]
    [InlineData(999, 1000)]
    [InlineData(1000, 1000)]
    [InlineData(1_000_000, 1)]
    [InlineData(1_000_000, 1000)]
    public void EveryDistribution_KeepsExactTotalsAndActiveOwners(int count, int owners)
    {
        var plan = Plan(count, owners);
        foreach (var distribution in Enum.GetValues<DistributionType>())
        {
            var allocation = plan.PerCustodian(distribution);

            Assert.Equal(owners, allocation.Count);
            Assert.Equal(count, allocation.Sum(owner => owner.Values.Sum()));
            Assert.Equal(Math.Min(count, owners), allocation.Count(owner => owner.Values.Sum() > 0));
            Assert.All(allocation.Take(Math.Min(count, owners)), owner => Assert.NotEmpty(owner));
            Assert.All(allocation, owner => Assert.InRange(owner.GetValueOrDefault("pst"), 0, 1));
            Assert.Equal(plan.Types.GetTypeCount("pst"), allocation.Sum(owner => owner.GetValueOrDefault("pst")));
        }
    }

    [Fact]
    public void Skew_ChangesOwnerTotals_WithoutPilingOneTypeOnOneOwner()
    {
        var plan = Plan(400, 4, "eml:1,pdf:1");
        static int[] Totals(IReadOnlyList<IReadOnlyDictionary<string, int>> owners) => [.. owners.Select(o => o.Values.Sum())];

        Assert.Equal([100, 100, 100, 100], Totals(plan.PerCustodian(DistributionType.Proportional)));

        var exponential = Totals(plan.PerCustodian(DistributionType.Exponential));
        Assert.Equal(exponential.OrderDescending(), exponential);
        Assert.True(exponential[0] > 2 * exponential[3]);

        var gaussian = plan.PerCustodian(DistributionType.Gaussian);
        Assert.True(Totals(gaussian)[1] > Totals(gaussian)[0]);
        Assert.All(gaussian, owner => Assert.Equal(2, owner.Count));
    }
}
