using FsCheck.Xunit;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests.Properties;

[Trait("Category", "Property")]
[Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)]
public sealed class RawQuotasPropertyTests
{
    [Property]
    public void Percentage_AllSizes_ShouldRoundTiesToFirstAndConserveTotal(uint size, byte share)
    {
        int count = 1 + (int)(size % 1_000_000);
        int percent = 1 + (share % 99);
        var counts = RawQuotas.PrimaryLanguages(count, FormattableString.Invariant($"de:{percent}%"));
        int expected = (int)decimal.Round(count * percent / 100m, MidpointRounding.AwayFromZero);
        Assert.Equal(expected, counts["de"]);
        Assert.Equal(count - expected, counts["en"]);
    }
}
