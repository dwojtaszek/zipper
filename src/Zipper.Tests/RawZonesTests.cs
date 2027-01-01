using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawZonesTests
{
    private static string Auto(int owner, long seed, params (string Tag, int Count)[] primary)
        => RawZones.Auto(primary.ToDictionary(p => p.Tag, p => p.Count, StringComparer.Ordinal), "UTC", seed, "r1", owner);

    [Fact]
    public void MajorityWins_TiesUseOrdinalTag_AndEmptyOwnersUseReportingZone()
    {
        Assert.Equal("Asia/Tokyo", Auto(1, 42, ("en", 1), ("ja", 2)));
        Assert.Equal("Europe/Berlin", Auto(1, 42, ("en", 2), ("de", 2)));
        Assert.Equal("UTC", Auto(1, 42));
        Assert.Equal("UTC", Auto(1, 42, ("de", 0)));
    }

    [Fact]
    public void EnglishChoice_IsPinnedBySeedAndOwner()
    {
        string[] zones = [.. Enumerable.Range(1, 6).Select(owner => Auto(owner, 42, ("en", 1)))];

        Assert.Equal(zones, Enumerable.Range(1, 6).Reverse().Select(owner => Auto(owner, 42, ("en", 1))).Reverse());
        Assert.Equal(["America/New_York", "Europe/London"], zones.Distinct().Order(StringComparer.Ordinal));
        Assert.Equal("America/New_York,America/New_York,America/New_York,Europe/London,America/New_York,America/New_York", string.Join(',', zones));
    }

    [Fact]
    public void EveryRegistryLanguage_HasAZone()
    {
        var registry = RawQuotas.PrimaryLanguages(31, string.Join(',', RawZones.ByLanguage.Keys.Select(tag => tag + ":1")));

        Assert.Equal(31, registry.Count);
        Assert.All(RawZones.ByLanguage.Values, zones => Assert.NotEmpty(zones));
    }
}
