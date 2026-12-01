using FsCheck;
using FsCheck.Fluent;
using Xunit;

namespace Zipper.Tests.Properties;

/// <summary>
/// Guards the bounded-value arbitraries used by the property suites: each generator draws from
/// the documented inclusive range instead of folding a wide primitive with a modulo, so FsCheck
/// shrinking stays inside the domain and every endpoint is reachable (Guideline §6).
/// </summary>
[Trait("Category", "Property")]
public sealed class ArbitraryBoundsTests
{
    [Fact]
    public void ChaosSamplerSelectionPropertyInput_ShouldReachBothEndsOfEachRange()
    {
        var samples = ZipperArbitraries.ChaosSamplerSelectionPropertyInputArb().Generator.Sample(10_000, new Rnd(42UL), 50);

        Assert.All(samples, sample => Assert.InRange(sample.TotalRecords, 1, 500));
        Assert.All(samples, sample => Assert.InRange(sample.Amount, 0, 100));
        Assert.Contains(samples, sample => sample.TotalRecords == 1);
        Assert.Contains(samples, sample => sample.TotalRecords == 500);
        Assert.Contains(samples, sample => sample.Amount == 0);
        Assert.Contains(samples, sample => sample.Amount == 100);
    }

    [Fact]
    public void ComparisonCountsPropertyInput_ShouldSpanEveryInclusiveCountRange()
    {
        var samples = ZipperArbitraries.ComparisonCountsPropertyInputArb().Generator.Sample(2_000, new Rnd(42UL), 50);
        Func<ComparisonCountsPropertyInput, int>[] counts =
        [
            sample => sample.Unchanged,
            sample => sample.Changed,
            sample => sample.Replaced,
            sample => sample.Removed,
            sample => sample.Added,
        ];

        foreach (var count in counts)
        {
            Assert.All(samples, sample => Assert.InRange(count(sample), 0, 14));
            Assert.Contains(samples, sample => count(sample) == 0);
            Assert.Contains(samples, sample => count(sample) == 14);
        }

        Assert.Contains(samples, sample => sample.EmptyIdentifierMode == 0);
        Assert.Contains(samples, sample => sample.EmptyIdentifierMode == 2);
    }

    [Fact]
    public void SupplementalComparisonPropertyInput_ShouldKeepOverlapBoundedByPriorCount()
    {
        var samples = ZipperArbitraries.SupplementalComparisonPropertyInputArb().Generator.Sample(2_000, new Rnd(42UL), 50);

        Assert.All(samples, sample => Assert.InRange(sample.PriorCount, 1, 25));
        Assert.All(samples, sample => Assert.InRange(sample.OverlapCount, 0, sample.PriorCount));
        Assert.All(samples, sample => Assert.InRange(sample.FreshCount, 1, 25));
        Assert.Contains(samples, sample => sample.OverlapCount == 0);
        Assert.Contains(samples, sample => sample.OverlapCount == sample.PriorCount);
    }

    [Fact]
    public void SourceCsvRoundTripPropertyInput_ShouldDrawIndexesInsideTheExtensionMappingTable()
    {
        var samples = ZipperArbitraries.SourceCsvRoundTripPropertyInputArb().Generator.Sample(2_000, new Rnd(42UL), 50);

        Assert.All(samples, sample => Assert.InRange(sample.RowCount, 1, 6));
        Assert.All(samples, sample => Assert.Equal(sample.RowCount, sample.TypeIndexes.Length));
        Assert.All(samples, sample => Assert.All(
            sample.TypeIndexes,
            index => Assert.InRange(index, 0, ZipperArbitraries.SupportedExtensionMappings.Count - 1)));
        Assert.Contains(samples, sample => sample.RowCount == 1);
        Assert.Contains(samples, sample => sample.RowCount == 6);
    }

    [Fact]
    public void NumberGeneratorPropertyInput_ShouldShrinkOnlyIntoBoundedRanges()
    {
        var arbitrary = ZipperArbitraries.NumberGeneratorPropertyInputArb();
        var samples = arbitrary.Generator.Sample(1_000, new Rnd(42UL), 50);

        foreach (var sample in samples)
        {
            foreach (var shrunk in arbitrary.Shrinker(sample))
            {
                Assert.InRange(shrunk.Min, -10_000, 10_000);
                Assert.InRange(shrunk.Max, -10_000, 10_000);
                Assert.True(shrunk.Min <= shrunk.Max, $"Shrunk range [{shrunk.Min}, {shrunk.Max}] is inverted.");
            }
        }
    }

    [Fact]
    public void CommaRunPropertyInput_ShouldReachBothCommaRunBounds()
    {
        var samples = ZipperArbitraries.CommaRunPropertyInputArb().Generator.Sample(2_000, new Rnd(42UL), 50);

        Assert.All(samples, sample => Assert.InRange(sample.CommaCount, 1, 20));
        Assert.Contains(samples, sample => sample.CommaCount == 1);
        Assert.Contains(samples, sample => sample.CommaCount == 20);
    }
}
