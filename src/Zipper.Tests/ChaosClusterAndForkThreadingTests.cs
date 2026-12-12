using Xunit;
using Zipper.Cli.Modules;
using Zipper.Config;
using Zipper.Emails;

namespace Zipper.Tests;

public sealed class ChaosClusterAndForkThreadingTests
{
    [Fact]
    public void ChaosSampler_TailCluster_ConcentratesTargetsInTailSlice()
    {
        var sampler = new ChaosSampler(1000, "10", new Random(42), "tail:10");
        Assert.Equal(10, sampler.TargetLines.Count);
        Assert.All(sampler.TargetLines, line => Assert.InRange(line, 901, 1000));
    }

    [Fact]
    public void ChaosSampler_CustodianCluster_ConcentratesTargetsInSinglePartition()
    {
        var sampler = new ChaosSampler(1000, "10", new Random(42), "custodian:2");
        Assert.Equal(10, sampler.TargetLines.Count);
        Assert.All(sampler.TargetLines, line => Assert.InRange(line, 101, 200));
    }

    [Fact]
    public void ChaosSampler_UniformCluster_MatchesDefaultExactly()
    {
        Assert.True(ChaosSampler.TryValidateCluster("uniform", false, out _));
        Assert.True(ChaosSampler.TryValidateCluster(null, false, out _));
        var defaultSampler = new ChaosSampler(500, "20", new Random(42));
        var uniformSampler = new ChaosSampler(500, "20", new Random(42), "uniform");
        Assert.Equal(defaultSampler.TargetLines.Order(), uniformSampler.TargetLines.Order());
    }

    [Theory]
    [InlineData("tail:0", false)]
    [InlineData("tail:101", false)]
    [InlineData("volume:1", false)]
    [InlineData("unknown:5", true)]
    [InlineData("badformat", true)]
    public void ChaosSampler_TryValidateCluster_RejectsInvalidSpecs(string spec, bool productionSet)
    {
        Assert.False(ChaosSampler.TryValidateCluster(spec, productionSet, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void ChaosModule_RejectsClusterWithoutChaosModeAndVolumeWithoutProductionSet()
    {
        var mod1 = new ChaosModule();
        Assert.True(mod1.TryApply("--chaos-cluster", "tail:10"));
        Assert.False(mod1.TryBuild(loadfileOnly: true, [LoadFileFormat.Dat], out _));

        var mod2 = new ChaosModule();
        Assert.True(mod2.TryApply("--chaos-mode", null));
        Assert.True(mod2.TryApply("--chaos-cluster", "volume:1"));
        Assert.False(mod2.TryBuild(loadfileOnly: true, [LoadFileFormat.Dat], out _, productionSet: false));

        var mod3 = new ChaosModule();
        Assert.True(mod3.TryApply("--chaos-mode", null));
        Assert.True(mod3.TryApply("--chaos-cluster", "tail:20"));
        Assert.True(mod3.TryBuild(loadfileOnly: true, [LoadFileFormat.Dat], out var cfg));
        Assert.Equal("tail:20", cfg.ChaosCluster);
    }

    [Fact]
    public void MetadataModule_ValidatesThreadRealismFlag()
    {
        var bad = new MetadataModule();
        Assert.False(bad.TryApply("--thread-realism", "invalid"));

        var noThreading = new MetadataModule();
        Assert.True(noThreading.TryApply("--thread-realism", "forks"));
        Assert.False(noThreading.TryBuild(includesEml: true, hasSourceInput: false, out _));

        var ok = new MetadataModule();
        Assert.True(ok.TryApply("--with-threading", null));
        Assert.True(ok.TryApply("--thread-realism", "forks"));
        Assert.True(ok.TryBuild(includesEml: true, hasSourceInput: false, out var cfg));
        Assert.Equal("forks", cfg.ThreadRealism);
    }

    [Fact]
    public void EmailThreadPlan_ForkRealism_EmitsQuotedBodiesAndMultipleInclusiveLeaves()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 10, FileType = "eml", OutputPath = "out" },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true, ThreadRealism = "forks" },
        };

        var plan = new EmailThreadPlan(request);
        var nodes = Enumerable.Range(1, 5).Select(i => plan.GetNode(i)).ToList();

        Assert.True(nodes.Count(n => n.IsInclusive) >= 2);
        Assert.Contains(nodes, n => n.Body.Contains("/O=CORP/OU=EXCHANGE/CN=USER", StringComparison.Ordinal) && n.Body.Contains("\r\n> ", StringComparison.Ordinal));
    }
}
