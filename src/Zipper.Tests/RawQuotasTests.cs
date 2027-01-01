using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public sealed class RawQuotasTests
{
    [Fact]
    public void Default_MergesBeforeRoundingAndRetainsPosition()
    {
        var counts = RawQuotas.PrimaryLanguages(10, "de:16%,fr:16%,en:16%");
        Assert.Equal(2, counts["de"]);
        Assert.Equal(1, counts["fr"]);
        Assert.Equal(7, counts["en"]);
        Assert.Equal(1, RawQuotas.PrimaryLanguages(1, "EN:20%,fr:50%")["en"]);
        Assert.Equal(1, RawQuotas.PrimaryLanguages(1, "fr:50%")["fr"]);
    }

    [Fact]
    public void Registry_ResolvesAliasesAndKeepsScriptsDistinct()
    {
        var counts = RawQuotas.PrimaryLanguages(56, "de:25%,ja:15%,ZH:10%", "zh-hant");
        Assert.Equal(14, counts["de"]);
        Assert.Equal(8, counts["ja"]);
        Assert.Equal(6, counts["zh-Hans"]);
        Assert.Equal(28, counts["zh-Hant"]);
        Assert.Equal(56, RawQuotas.PrimaryLanguages(56, null)["en"]);
    }

    [Theory]
    [InlineData("de:20%,DE:10%")]
    [InlineData("de:20%,de:10")]
    [InlineData("zh-Hans:10%,zh-hans:20%")]
    [InlineData("zh:1,ZH-Hans:2")]
    public void Duplicate_NamesBothEntries(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var error = Assert.Throws<ArgumentException>(() => RawQuotas.PrimaryLanguages(10, input));
        Assert.All(input.Split(','), entry => Assert.Contains(entry, error.Message));
    }

    [Theory]
    [InlineData("ja:4,de:60.00000000000000000000000000001%")]
    [InlineData("fr:101%")]
    [InlineData("en:11")]
    [InlineData("de:0")]
    [InlineData("fr:0%")]
    [InlineData("fr:1.5")]
    [InlineData("fr:1.2.3%")]
    [InlineData("fr:-5%")]
    [InlineData("xx:1")]
    [InlineData("")]
    public void InvalidShares_FailBeforeRounding(string input)
    {
        Assert.Throws<ArgumentException>(() => RawQuotas.PrimaryLanguages(10, input));
    }

    [Fact]
    public void Hybrid_PercentageUsesTotalAndMixedUsesEligible()
    {
        var counts = RawQuotas.PrimaryLanguages(10, "ja:4,de:25.0%");
        Assert.Equal(4, counts["ja"]);
        Assert.Equal(3, counts["de"]);
        Assert.Equal(3, counts["en"]);
        Assert.Equal(2, RawQuotas.MixedCount(counts, 6, 25));
        Assert.Equal(6, RawQuotas.MixedCount(counts, 6, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => RawQuotas.MixedCount(counts, 6, 101));
        Assert.Throws<ArgumentException>(() => RawQuotas.MixedCount(RawQuotas.PrimaryLanguages(1, "de:1%"), 1, 1));
    }

    [Fact]
    public void ZoneShares_PreserveOffsetColonAndMergeDefault()
    {
        var counts = RawQuotas.Allocate(10, "+05:30:16%,Europe/Paris:16%,UTC:16%", "UTC", zone => zone);
        Assert.Equal(2, counts["+05:30"]);
        Assert.Equal(1, counts["Europe/Paris"]);
        Assert.Equal(7, counts["UTC"]);
    }
}
