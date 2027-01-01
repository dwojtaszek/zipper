using FsCheck.Xunit;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests.Properties;

[Trait("Category", "Property")]
[Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)]
public sealed class RawFilePlanPropertyTests
{
    [Property]
    public void Defaults_AllValidSizes_ShouldConserveLooseFilesAndRespectMailboxCap(uint size, ushort owners, bool pstAvailable)
    {
        long count = 1 + (size % 1_000_000);
        int custodians = 1 + (owners % 1000);
        Assert.True(RawFilePlan.TryCreate(count, custodians, null, null, null, pstAvailable, false, out var plan, out var error), error);
        long rounded = (long)decimal.Round(count / 1000m, MidpointRounding.AwayFromZero);
        long expectedPst = pstAvailable ? Math.Min(custodians, rounded) : 0;
        Assert.Equal(expectedPst, plan.Types.GetTypeCount("pst"));
        Assert.Equal(count, plan.Types.Types.Sum(plan.Types.GetTypeCount));
        Assert.Equal(Math.Min(count, custodians), custodians - plan.EmptyRoots);
        Assert.Equal(expectedPst * 500, plan.MailboxMessages);
        Assert.Equal(plan.Types.GetTypeCount("rsmf") * 50, plan.ChatEvents);
    }
}
