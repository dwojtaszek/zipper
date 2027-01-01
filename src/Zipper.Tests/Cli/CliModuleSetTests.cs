using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class CliModuleSetTests
{
    [Theory]
    [InlineData("--type", "pst", 6)]
    [InlineData("--types", "pst:2,rsmf:3,odt:1", 2)]
    public void RawCollectionTypes_UseParsedValuesWithoutExtendingStandard(string flag, string value, int mailboxes)
    {
        var (parsed, modules) = PipelineTestHelper.Parse([flag, value, "--count", "6", "--output-path", "parser-proof"]);
        Assert.True(parsed);
        var output = modules.Output;
        Assert.Equal(6, output.Count);
        Assert.False(RawFilePlan.TryCreate(output.Count.GetValueOrDefault(), null, null, output.FileType, output.FileTypes,
            false, false, out _, out var unavailable));
        Assert.Contains("pst", unavailable, StringComparison.OrdinalIgnoreCase);
        Assert.True(RawFilePlan.TryCreate(output.Count.GetValueOrDefault(), null, null, output.FileType, output.FileTypes,
            true, false, out var plan, out var error), error);
        Assert.Equal(mailboxes, plan.Types.GetTypeCount("pst"));
        Assert.Equal(mailboxes == 2 ? 3 : 0, plan.Types.GetTypeCount("rsmf"));
        Assert.Equal(mailboxes == 2 ? 1 : 0, plan.Types.GetTypeCount("odt"));

        var (standard, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => PipelineTestHelper.Build(modules));
        Assert.Null(standard);
        Assert.Contains("Unsupported file type 'pst'", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RawCollectionTypes_ComparisonIgnoresGenerationValuesInEitherOrder(bool comparisonFirst)
    {
        string[] comparison = ["--compare-production-manifests", "a.json,b.json"];
        string[] generation = ["--types", "pst:0,rsmf:3", "--count", "invalid"];
        var (parsed, modules) = PipelineTestHelper.Parse(comparisonFirst
            ? [.. comparison, .. generation]
            : [.. generation, .. comparison]);
        Assert.True(parsed);
        Assert.True(modules.Comparison.HasComparisonRequest);
        Assert.Null(modules.Output.FileTypes);
        Assert.Null(modules.Output.Count);
    }

    [Fact]
    public void RawCollectionContract_CoversEachRegisteredOptionExactlyOnce()
    {
        string path = Path.Combine(RepoRootFinder.Find(), "docs", "raw-collections", "contract.md");
        var rows = File.ReadLines(path)
            .Where(line => line.StartsWith("| ", StringComparison.Ordinal) && line.Contains("| --", StringComparison.Ordinal))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .ToArray();
        Assert.All(rows, row =>
        {
            Assert.Equal(6, row.Length);
            Assert.NotEmpty(row[1]);
            Assert.True(row[3] is "applies" or "scoped" or "error" or "warning", row[1]);
            Assert.NotEmpty(row[4]);
        });

        var registered = CliModules.Create().All.SelectMany(module => module.OwnedFlags);
        var documented = rows.SelectMany(row => row[2].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(registered.Order(StringComparer.Ordinal), documented.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Parse_RequiredArgs_ParsesCorrectly()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[] { "--type", "pdf", "--count", "100", "--output-path", Path.Combine(Directory.GetCurrentDirectory(), "test") });
        Assert.True(ok);
        Assert.Equal("pdf", modules.Output.FileType);
        Assert.Equal(100, modules.Output.Count);
    }

    [Fact]
    public void Parse_MissingTypeValue_ReturnsFalse()
    {
        Assert.False(CliModules.Create().Parse(new[] { "--type" }));
    }

    public static TheoryData<string> ValueTakingFlags => new()
    {
        "--type",
        "--count",
        "--output-path",
        "--delimiter-column",
        "--delimiter-quote",
        "--delimiter-newline",
        "--folders",
        "--encoding",
        "--distribution",
        "--attachment-rate",
        "--target-zip-size",
        "--load-file-format",
        "--bates-prefix",
        "--bates-start",
        "--bates-digits",
        "--tiff-pages",
        "--column-profile",
        "--seed",
        "--date-format",
        "--empty-percentage",
        "--custodian-count",
        "--load-file-formats",
        "--dat-delimiters",
        "--loadfile-format",
        "--eol",
        "--col-delim",
        "--quote-delim",
        "--newline-delim",
        "--multi-delim",
        "--nested-delim",
        "--chaos-amount",
        "--chaos-types",
        "--chaos-scenario",
        "--volume-size",
        "--hash-mode",
        "--hash-algorithms",
        "--compare-production-manifests",
        "--comparison-mode",
        "--comparison-output",
        "--types",
        "--input-csv",
        "--directory-template",
        "--source-path-mode",
        "--archive-test-suite",
        "--archive-test-cases",
        "--capture-shape",
        "--shape-output",
        "--regenerate-from-shape",
    };

    [Theory]
    [MemberData(nameof(ValueTakingFlags))]
    public void Parse_MissingValueForValueTakingFlags_ReturnsFalse(string flag)
    {
        Assert.False(CliModules.Create().Parse(new[] { flag }), $"Expected false when {flag} is missing a value");
    }

    [Fact]
    public void Parse_UnknownFlag_ReturnsFalse()
    {
        var ok = CliModules.Create().Parse(new[] { "--type", "pdf", "--count", "10", "--output-path", Directory.GetCurrentDirectory(), "--unknown-flag" });
        Assert.False(ok);
    }

    [Fact]
    public void Parse_UnknownPositionalValue_ReturnsFalse()
    {
        var ok = CliModules.Create().Parse(new[] { "--type", "pdf", "--count", "10", "--output-path", Directory.GetCurrentDirectory(), "extra_value" });
        Assert.False(ok);
    }

    [Fact]
    public void Parse_UnknownFlagInValuePosition_ReturnsFalse()
    {
        var ok = CliModules.Create().Parse(new[] { "--type", "pdf", "--count", "10", "--output-path", "--unknown-flag" });
        Assert.False(ok);
    }

    [Fact]
    public void Parse_WithNullArgs_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => CliModules.Create().Parse(null!));
    }

    [Fact]
    public void Parse_ChaosListNotConsumedAsValueForPrecedingArg_ReturnsFalse()
    {
        Assert.False(CliModules.Create().Parse(new[] { "--type", "--chaos-list" }));
    }

    [Fact]
    public void Parse_BenchmarkNotConsumedAsValueForPrecedingArg_ReturnsFalse()
    {
        Assert.False(CliModules.Create().Parse(new[] { "--type", "--benchmark" }));
    }

    [Theory]
    [InlineData("Parse_InvalidCount_ReturnsFalse", "--count", "not-a-number")]
    [InlineData("Parse_InvalidFolders_ReturnsFalse", "--folders", "notanumber")]
    [InlineData("Parse_InvalidAttachmentRate_ReturnsFalse", "--attachment-rate", "notanumber")]
    [InlineData("Parse_InvalidBatesStart_ReturnsFalse", "--bates-start", "notanumber")]
    [InlineData("Parse_InvalidBatesDigits_ReturnsFalse", "--bates-digits", "notanumber")]
    [InlineData("Parse_InvalidSeed_ReturnsFalse", "--seed", "notanumber")]
    [InlineData("Parse_InvalidEmptyPercentage_ReturnsFalse", "--empty-percentage", "notanumber")]
    [InlineData("Parse_InvalidCustodianCount_ReturnsFalse", "--custodian-count", "notanumber")]
    [InlineData("Parse_InvalidVolumeSize_ReturnsFalse", "--volume-size", "notanumber")]
    public void Parse_InvalidValueForOption_ReturnsFalse(string scenario, string flag, string value)
    {
        string[] args = flag switch
        {
            "--count" => new[] { "--type", "pdf", flag, value, "--output-path", Directory.GetCurrentDirectory() },
            "--bates-start" or "--bates-digits" or "--volume-size" => new[] { "--production-set", "--bates-prefix", "CL001", "--count", "5", "--output-path", Directory.GetCurrentDirectory(), flag, value },
            _ => new[] { "--type", "pdf", "--count", "10", "--output-path", Directory.GetCurrentDirectory(), flag, value },
        };

        Assert.False(CliModules.Create().Parse(args), $"{scenario}: expected {flag} to reject '{value}'");
    }

    [Fact]
    public void Parse_AllBooleanFlags_SetCorrectly()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[] { "--type", "pdf", "--count", "5", "--output-path", Directory.GetCurrentDirectory(), "--with-metadata", "--with-text", "--include-load-file", "--with-families", "--loadfile-only", "--production-set", "--production-zip" });
        Assert.True(ok);
        Assert.True(modules.Metadata.WithMetadata);
        Assert.True(modules.Output.WithText);
        Assert.True(modules.Output.IncludeLoadFile);
        Assert.True(modules.Metadata.WithFamilies);
        Assert.True(modules.LoadFile.LoadfileOnly);
        Assert.True(modules.Production.ProductionSet);
        Assert.True(modules.Production.ProductionZip);
    }

    [Fact]
    public void Parse_LoadfileOnlyArgs_ParsesCorrectly()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[] { "--loadfile-only", "--count", "10", "--output-path", Directory.GetCurrentDirectory(), "--loadfile-format", "opt" });
        Assert.True(ok);
        Assert.True(modules.LoadFile.LoadfileOnly);
        Assert.True(modules.LoadFile.IsLoadFileFormatExplicit);
        Assert.Equal(LoadFileFormat.Opt, modules.LoadFile.CurrentFormat);
    }

    [Fact]
    public void Parse_ProductionSetArgs_ParsesCorrectly()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[] { "--production-set", "--bates-prefix", "CL001", "--bates-start", "100", "--bates-digits", "6", "--volume-size", "1000", "--count", "20", "--output-path", Directory.GetCurrentDirectory() });
        Assert.True(ok);
        Assert.True(modules.Production.ProductionSet);
        Assert.Equal("CL001", modules.Bates.BatesPrefix);
        Assert.Equal(100, modules.Bates.BatesStart);
        Assert.Equal(6, modules.Bates.BatesDigits);
        Assert.Equal(1000, modules.Production.VolumeSize);
    }

    [Fact]
    public void Parse_ColumnProfileArgs_ParsesCorrectly()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[] { "--type", "pdf", "--count", "10", "--output-path", Directory.GetCurrentDirectory(), "--column-profile", "standard", "--seed", "42", "--date-format", "yyyy-MM-dd", "--empty-percentage", "15", "--custodian-count", "50" });
        Assert.True(ok);
        Assert.Equal("standard", modules.Metadata.ColumnProfile);
        Assert.Equal(42, modules.Metadata.Seed);
        Assert.Equal("yyyy-MM-dd", modules.Metadata.DateFormat);
        Assert.Equal(15, modules.Metadata.EmptyPercentage);
        Assert.Equal(50, modules.Metadata.CustodianCount);
    }

    [Fact]
    public void Parse_ArchiveTestArgs_ParsesCorrectly()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[] { "--archive-test-suite", "smoke", "--archive-test-cases", "valid-empty,valid-stored", "--seed", "42", "--output-path", Path.Combine(Directory.GetCurrentDirectory(), "archive-cases") });
        Assert.True(ok);
        Assert.Equal("smoke", modules.ArchiveTest.RawSuite);
        Assert.Equal("valid-empty,valid-stored", modules.ArchiveTest.RawCases);
        Assert.Equal(42, modules.Metadata.Seed);
        Assert.NotNull(modules.Output.RawOutputPath);
    }

    [Fact]
    public void Parse_ConsumedFlags_TrackSuccessfullyAppliedFlagsOnly()
    {
        var modules = CliModules.Create();
        Assert.True(modules.Parse(new[] { "--archive-test-suite", "smoke", "--seed", "7" }));
        Assert.Equal(new[] { "--archive-test-suite", "--seed" }, modules.ConsumedFlags.Order(StringComparer.Ordinal));

        // Within one failed parse, flags applied before the failing token stay
        // recorded — but Program returns 1 on a failed parse, so the Archive Test
        // workflow never observes a half-applied set.
        Assert.False(modules.Parse(new[] { "--archive-test-suite", "smoke", "--bogus-flag" }));
        Assert.Equal(new[] { "--archive-test-suite" }, modules.ConsumedFlags.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void All_EachRegisteredFlag_HasExactlyOneOwningModule()
    {
        // ADR-0008 closed flag set: --seed is owned only by MetadataModule, so the
        // Archive Test workflow can combine it without double registration.
        var owners = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var module in CliModules.Create().All)
        {
            foreach (var flag in module.OwnedFlags)
            {
                owners.TryGetValue(flag, out var count);
                owners[flag] = count + 1;
            }
        }

        Assert.All(owners, pair => Assert.Equal(1, pair.Value));
    }

    // REQ-179: with --compare-production-manifests present, generation/Production
    // arguments are syntactically consumed but never value-validated.
    [Fact]
    public void Parse_WithComparisonTrigger_IgnoresInvalidGenerationValues()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[]
        {
            "--count", "not-a-number", "--folders", "notanumber", "--seed", "notanumber",
            "--compare-production-manifests", "a.json,b.json",
            "--comparison-mode", "replacement",
            "--comparison-output", "report.json",
        });

        Assert.True(ok);
        Assert.True(modules.Comparison.HasComparisonRequest);
    }

    [Fact]
    public void Parse_WithComparisonTrigger_DoesNotConsumeFollowingFlagAsIgnoredValue()
    {
        var modules = CliModules.Create();
        var ok = modules.Parse(new[]
        {
            "--compare-production-manifests", "a.json,b.json",
            "--count", "--comparison-mode", "replacement",
            "--comparison-output", "report.json",
        });

        Assert.True(ok);
        Assert.True(modules.Comparison.HasComparisonRequest);
    }

    [Fact]
    public void Parse_WithComparisonTrigger_UnknownFlagStillFails()
    {
        Assert.False(CliModules.Create().Parse(new[]
        {
            "--compare-production-manifests", "a.json,b.json",
            "--comparison-mode", "replacement",
            "--comparison-output", "report.json",
            "--bogus-flag",
        }));
    }

    [Fact]
    public void Parse_WithComparisonTrigger_ArchiveTestFlagsStayStrict()
    {
        Assert.False(CliModules.Create().Parse(new[]
        {
            "--compare-production-manifests", "a.json,b.json",
            "--comparison-mode", "replacement",
            "--comparison-output", "report.json",
            "--archive-test-suite",
        }));
    }

    [Fact]
    public void Parse_WithoutComparisonTrigger_StillValidatesAllValues()
    {
        Assert.False(CliModules.Create().Parse(new[]
        {
            "--type", "pdf", "--count", "not-a-number", "--output-path", Directory.GetCurrentDirectory(),
        }));
    }
}
