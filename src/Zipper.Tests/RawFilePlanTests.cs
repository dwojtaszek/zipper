using Xunit;
using Zipper.Config;
using Zipper.RawCollections;

namespace Zipper.Tests;

public sealed class RawFilePlanTests
{
    [Theory]
    [InlineData(1, 1000, 0, 999)]
    [InlineData(499, 2, 0, 0)]
    [InlineData(500, 2, 1, 0)]
    [InlineData(1499, 2, 1, 0)]
    [InlineData(1500, 2, 2, 0)]
    [InlineData(1500, 1, 1, 0)]
    [InlineData(999, 1000, 1, 1)]
    [InlineData(1000, 1000, 1, 0)]
    public void Defaults_ReserveMailboxesAtHalfThousandsAndKeepEmptyRoots(int count, int owners, int pst, int empty)
    {
        Assert.True(RawFilePlan.TryCreate(count, owners, null, null, null, true, false, out var plan, out var error), error);
        Assert.Equal(pst, plan.Types.GetTypeCount("pst"));
        Assert.Equal(empty, plan.EmptyRoots);
        Assert.Equal(count, plan.Types.Types.Sum(plan.Types.GetTypeCount));
        Assert.False(plan.MultipleMailboxesPerOwner);
    }

    [Theory]
    [InlineData(0, null, null, "--count")]
    [InlineData(1000001, null, null, "--count")]
    [InlineData(1, 0, null, "--custodian-count")]
    [InlineData(1, 1001, null, "--custodian-count")]
    [InlineData(1, null, 0, "--folders")]
    [InlineData(1, null, 101, "--folders")]
    [InlineData(1, 2, 3, "must agree")]
    public void InvalidBounds_ReturnDiagnosticBeforePlanning(int count, int? owners, int? folders, string expected)
    {
        Assert.False(RawFilePlan.TryCreate(count, owners, folders, null, null, true, false, out var plan, out var error));
        Assert.Null(plan);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1000, 1000, 1000, 500000, 6450000)]
    [InlineData(1, 1, 1001, 500, 6456450)]
    public void MillionFiles_HaveExactDefaultAndExpansionCounts(int owners, int pst, int factor, long messages, long events)
    {
        Assert.True(RawFilePlan.TryCreate(1_000_000, owners, null, null, null, true, true, out var plan, out var error), error);
        Assert.Equal(1_000_000, plan.LooseFiles);
        Assert.Equal(pst, plan.Types.GetTypeCount("pst"));
        Assert.Equal(messages, plan.MailboxMessages);
        Assert.Equal(events, plan.ChatEvents);
        string[] names = ["eml", "docx", "xlsx", "pptx", "pdf", "odt", "ods", "odp", "rsmf"];
        long[] weights = [200, 200, 120, 60, 200, 40, 30, 20, 129];
        Assert.Equal(weights.Select(w => w * factor), names.Select(plan.Types.GetTypeCount));
        Assert.Equal(10, plan.Types.Types.Count);
    }

    [Fact]
    public void ExplicitMix_UsesOnlyRequestedTypesAndCanExceedOwnerCount()
    {
        const string mix = "PST:2,rsmf:3,odt:1";
        Assert.True(RawFilePlan.TryCreate(6, null, null, null, mix, true, false, out var plan, out var error), error);
        Assert.Equal(1, plan.Custodians);
        Assert.True(plan.MultipleMailboxesPerOwner);
        Assert.Equal(2, plan.Types.GetTypeCount("pst"));
        Assert.Equal(3, plan.Types.GetTypeCount("rsmf"));
        Assert.Equal(1, plan.Types.GetTypeCount("odt"));
        Assert.Equal(0, plan.Types.GetTypeCount("pdf"));
        Assert.False(FileTypeRatioParser.TryParse(mix, out _, out _));
        Assert.True(RawFilePlan.TryCreate(1_000_000, null, null, "PST", null, true, false, out var only, out error), error);
        Assert.Equal(500_000_000, only.MailboxMessages);
    }

    [Fact]
    public void CoreOnly_OmitsPstAndBreaksTiesInDeclaredOrder()
    {
        Assert.True(RawFilePlan.TryCreate(1, null, 100, null, null, false, false, out var plan, out var error), error);
        Assert.Equal("eml", plan.Types.GetFileType(1));
        Assert.Equal(99, plan.EmptyRoots);
        Assert.True(RawFilePlan.TryCreate(999, 100, 100, null, null, false, false, out var core, out error), error);
        Assert.Equal(200, core.Types.GetTypeCount("eml"));
        Assert.Equal(0, core.MailboxMessages);
    }

    [Fact]
    public void LegacyExample_PreservesLooseAndExpandedTotals()
    {
        const string mix = "pst:1,odt:1,ods:1,odp:1,doc:1,docx:1,pdf:1,ppt:1,pptx:1,xls:1,xlsx:1,rsmf:3";
        Assert.True(RawFilePlan.TryCreate(56, null, 4, null, mix, true, true, out var plan, out var error), error);
        Assert.Equal(4, plan.Custodians);
        Assert.Equal(12, plan.Types.Types.Count);
        Assert.All(plan.Types.Types, name => Assert.Equal(name == "rsmf" ? 12 : 4, plan.Types.GetTypeCount(name)));
        Assert.Equal(2000, plan.MailboxMessages);
        Assert.Equal(600, plan.ChatEvents);
    }

    [Theory]
    [InlineData("pst")]
    [InlineData("xls")]
    [InlineData("doc")]
    [InlineData("ppt")]
    [InlineData("tiff")]
    [InlineData("jpg")]
    [InlineData("unknown")]
    public void UnavailableNames_FailForSingleAndMixedTypes(string name)
    {
        Assert.False(RawFilePlan.TryCreate(1, null, null, name, null, false, false, out _, out var single));
        Assert.False(RawFilePlan.TryCreate(1, null, null, null, name + ":1", false, false, out _, out var mix));
        Assert.Contains(name, single, StringComparison.Ordinal);
        Assert.Contains(name, mix, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pdf", "pdf:1")]
    [InlineData("pdf:1", null)]
    [InlineData(null, "")]
    [InlineData(null, "rsmf:0")]
    [InlineData(null, "odt:1000001")]
    [InlineData(null, "pst:1,PST:2")]
    public void InvalidSelections_DoNotFallBackToDefaults(string? type, string? types)
    {
        Assert.False(RawFilePlan.TryCreate(10, null, null, type, types, true, true, out var plan, out var error));
        Assert.Null(plan);
        Assert.NotEmpty(error);
    }
}
