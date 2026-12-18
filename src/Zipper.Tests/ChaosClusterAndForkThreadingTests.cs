using System.Text.Json;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.Config;
using Zipper.Emails;
using Zipper.Tests.TestHelpers;

namespace Zipper.Tests;

public sealed class ChaosClusterAndForkThreadingTests : TempDirectoryTestBase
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

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(9)]
    public void EmailThreadPlan_ForkRealism_Count5_HasForkedParent(int seed)
    {
        var nodes = PlanForkNodes(fileCount: 5, seed, "eml");
        Assert.True(nodes.Count(n => n.IsInclusive) >= 2);
        Assert.Contains(
            nodes.Where(n => n.ParentIndex.HasValue).GroupBy(n => n.ParentIndex!.Value),
            group => group.Count() >= 2);
    }

    [Fact]
    public void EmailThreadPlan_ForkRealism_Count2_IsLinearThread()
    {
        var nodes = PlanForkNodes(fileCount: 2, seed: 1, "eml");
        Assert.Equal(2, nodes.Count);
        Assert.Equal(1, nodes.Count(n => n.IsInclusive));
    }

    [Fact]
    public void EmailThreadPlan_ForkRealism_MixedTypes_ForksOnEmailRecords()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 5,
                FileType = "pdf",
                FileTypeRatios = [new FileTypeRatio { Type = "pdf", Weight = 2 }, new FileTypeRatio { Type = "eml", Weight = 3 }],
                FileTypePlan = new FileTypePlan(
                    [new FileTypeRatio { Type = "pdf", Weight = 2 }, new FileTypeRatio { Type = "eml", Weight = 3 }],
                    5),
                OutputPath = "out",
            },
            Metadata = new MetadataConfig { Seed = 1, WithThreading = true, ThreadRealism = "forks" },
        };

        var plan = new EmailThreadPlan(request);
        var nodes = Enumerable.Range(3, 3).Select(i => plan.GetNode(i)).ToList();
        Assert.Equal(3, nodes.Count);
        Assert.Contains(
            nodes.Where(n => n.ParentIndex.HasValue).GroupBy(n => n.ParentIndex!.Value),
            group => group.Count() >= 2);
    }

    [Fact]
    public async Task GenerateAsync_CustodianCluster1_TargetsSeededCustodianRecords()
    {
        var result = await GenerateTiffChaosAsync("custodian:1", seed: 42);
        var recordIds = AnomalyRecordIds(result.DatFilePath);
        Assert.Equal(["TEST00000016", "TEST00000018"], recordIds);
        Assert.All(recordIds, id => Assert.Equal("Custodian 1", DatCustodian(result.DatFilePath, id)));
    }

    [Fact]
    public async Task GenerateAsync_AbsentCustodian_EmitsZeroAnomalies()
    {
        var result = await GenerateTiffChaosAsync("custodian:99", seed: 42);
        string sidecar = Path.Combine(Path.GetDirectoryName(result.DatFilePath)!, "loadfile_properties.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecar));
        Assert.Equal(0, doc.RootElement.GetProperty("chaosMode").GetProperty("totalAnomalies").GetInt32());
    }

    [Fact]
    public async Task GenerateAsync_UnseededCustodianCluster_MatchesDeliveredDat()
    {
        var result = await GenerateTiffChaosAsync("custodian:1", seed: null);
        var recordIds = AnomalyRecordIds(result.DatFilePath);
        Assert.All(recordIds, id => Assert.Equal("Custodian 1", DatCustodian(result.DatFilePath, id)));
        Assert.Equal(DatRecordIdsWithCustodian(result.DatFilePath, "Custodian 1"), recordIds);
    }

    private static List<EmailThreadNode> PlanForkNodes(int fileCount, int seed, string fileType)
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = fileCount, FileType = fileType, OutputPath = "out" },
            Metadata = new MetadataConfig { Seed = seed, WithThreading = true, ThreadRealism = "forks" },
        };
        var plan = new EmailThreadPlan(request);
        return Enumerable.Range(1, fileCount).Select(i => plan.GetNode(i)).ToList();
    }

    private async Task<ProductionSetResult> GenerateTiffChaosAsync(string cluster, int? seed)
    {
        var workDir = Path.Combine(this.TempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 20, FileType = "tiff", OutputPath = workDir },
            Bates = new BatesNumberConfig { Prefix = "TEST", Start = 1, Digits = 8 },
            Metadata = new MetadataConfig { Seed = seed },
            Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "tiff-dimension-lie",
                ChaosCluster = cluster,
            },
            Production = new ProductionConfig { ProductionSet = true, ProductionId = "C", VolumeSize = 20 },
        };
        return await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);
    }

    private static string[] AnomalyRecordIds(string datPath)
    {
        string sidecar = Path.Combine(Path.GetDirectoryName(datPath)!, "loadfile_properties.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
        if (!doc.RootElement.GetProperty("chaosMode").TryGetProperty("injectedAnomalies", out var injected))
        {
            return Array.Empty<string>();
        }

        return injected
            .EnumerateArray()
            .Select(a => a.GetProperty("recordID").GetString())
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
    }

    private static string DatCustodian(string datPath, string recordId)
    {
        string dat = File.ReadAllText(datPath);
        var lines = dat.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        var header = DelimitedTestParser.ParseLine(lines[0], '\u0014', '\u00fe');
        int idIdx = header.FindIndex(h => h.Equals("DOCID", StringComparison.OrdinalIgnoreCase));
        int custodianIdx = header.FindIndex(h => h.Equals("CUSTODIAN", StringComparison.OrdinalIgnoreCase));
        foreach (var line in lines.Skip(1))
        {
            var fields = DelimitedTestParser.ParseLine(line, '\u0014', '\u00fe');
            if (fields[idIdx] == recordId)
            {
                return fields[custodianIdx];
            }
        }

        throw new InvalidOperationException($"Record {recordId} missing from DAT.");
    }

    private static string[] DatRecordIdsWithCustodian(string datPath, string custodian)
    {
        string dat = File.ReadAllText(datPath);
        var lines = dat.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        var header = DelimitedTestParser.ParseLine(lines[0], '\u0014', '\u00fe');
        int idIdx = header.FindIndex(h => h.Equals("DOCID", StringComparison.OrdinalIgnoreCase));
        int custodianIdx = header.FindIndex(h => h.Equals("CUSTODIAN", StringComparison.OrdinalIgnoreCase));
        return lines.Skip(1)
            .Select(line => DelimitedTestParser.ParseLine(line, '\u0014', '\u00fe'))
            .Where(fields => fields[custodianIdx] == custodian)
            .Select(fields => fields[idIdx])
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
    }
}
