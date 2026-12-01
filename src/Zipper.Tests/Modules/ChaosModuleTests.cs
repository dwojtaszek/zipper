using Xunit;
using Zipper.Cli.Modules;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ChaosModuleTests
{
    private static bool TryBuildWithValues(
        ChaosConfigSpec spec,
        out ChaosConfig config,
        bool loadfileOnly = true,
        IReadOnlyList<LoadFileFormat>? formats = null,
        bool hasEml = false,
        bool hasTiff = false)
    {
        var module = new ChaosModule();
        if (spec.Mode)
        {
            Assert.True(module.TryApply("--chaos-mode", null));
        }
        if (spec.Amount is not null)
        {
            Assert.True(module.TryApply("--chaos-amount", spec.Amount));
        }
        if (spec.Types is not null)
        {
            Assert.True(module.TryApply("--chaos-types", spec.Types));
        }
        if (spec.Scenario is not null)
        {
            Assert.True(module.TryApply("--chaos-scenario", spec.Scenario));
        }
        return module.TryBuild(
            loadfileOnly,
            formats ?? new List<LoadFileFormat> { LoadFileFormat.Dat },
            out config,
            hasEml: hasEml,
            hasTiff: hasTiff);
    }

    private sealed record ChaosConfigSpec(string? Amount, string? Types, string? Scenario)
    {
        public bool Mode { get; init; }
    }

    [Fact]
    public void TryBuild_ChaosMode_SetsChaosProperties()
    {
        var spec = new ChaosConfigSpec(Amount: "5%", Types: "quotes,columns", Scenario: null) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out var config));

        Assert.True(config.ChaosMode);
        Assert.Equal("5%", config.ChaosAmount);
        Assert.Equal("quotes,columns", config.ChaosTypes);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", null, true)]
    [InlineData("mixed-delimiters", null, false)]
    [InlineData("path-pointer", null, true)]
    [InlineData(null, "structured-import-failures", false)]
    [InlineData(null, "realistic-import-failures", true)]
    [InlineData(null, "full-chaos", true)]
    [InlineData("", "structured-import-failures", false)]
    [InlineData("", "full-chaos", true)]
    public void RequiresSourcePaths_UsesEffectiveDatAnomalyTypes(
        string? chaosTypes,
        string? scenario,
        bool expected)
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        if (chaosTypes is not null)
        {
            Assert.True(module.TryApply("--chaos-types", chaosTypes));
        }
        if (scenario is not null)
        {
            Assert.True(module.TryApply("--chaos-scenario", scenario));
        }

        Assert.Equal(expected, module.RequiresSourcePaths([LoadFileFormat.Dat]));
        Assert.False(module.RequiresSourcePaths([LoadFileFormat.Opt]));
    }

    [Fact]
    public void TryBuild_ChaosTypesWithWhitespace_StoresTrimmedNames()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "quotes, columns", Scenario: null) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out var config));

        Assert.Equal("quotes,columns", config.ChaosTypes);
    }

    [Fact]
    public void TryBuild_ChaosTypesWithWhitespace_AppliesEveryValidatedType()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "quotes, columns", Scenario: null) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out var config));

        var engine = new ChaosEngine(
            totalLines: 20,
            chaosAmount: "20",
            chaosTypes: config.ChaosTypes,
            format: LoadFileFormat.Dat,
            columnDelimiter: "\u0014",
            quoteDelimiter: "\u00fe",
            eol: "\r\n",
            seed: 1234);

        var appliedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i <= 20; i++)
        {
            if (engine.ShouldIntercept(i))
            {
                engine.Intercept(i, "\u00feValue\u00fe\u0014Other", $"DOC{i:D8}");
            }
        }

        foreach (var anomaly in engine.Anomalies)
        {
            appliedTypes.Add(anomaly.ErrorType);
        }

        Assert.Contains("quotes", appliedTypes);
        Assert.Contains("columns", appliedTypes);
    }

    [Fact]
    public void TryBuild_ChaosModeWithoutLoadfileOnlyOrNativeType_ReturnsFalse()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: null) { Mode = true };
        Assert.False(TryBuildWithValues(spec, out _, loadfileOnly: false));
    }
    [Fact]
    public void TryBuild_ChaosAmountWithoutChaosMode_ReturnsFalse()
    {
        var spec = new ChaosConfigSpec(Amount: "5%", Types: null, Scenario: null);
        Assert.False(TryBuildWithValues(spec, out _));
    }

    [Fact]
    public void TryBuild_ChaosTypesWithoutChaosMode_ReturnsFalse()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "quotes", Scenario: null);
        Assert.False(TryBuildWithValues(spec, out _));
    }

    [Fact]
    public void TryBuild_ChaosScenarioWithoutChaosMode_ReturnsFalse()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: "basic");
        Assert.False(TryBuildWithValues(spec, out _));
    }

    [Fact]
    public void TryBuild_ChaosScenarioWithTypes_ReturnsFalse()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "quotes", Scenario: "basic") { Mode = true };
        Assert.False(TryBuildWithValues(spec, out _));
    }

    [Fact]
    public void TryBuild_InvalidChaosAmount_ReturnsFalse()
    {
        var spec = new ChaosConfigSpec(Amount: "abc", Types: null, Scenario: null) { Mode = true };
        Assert.False(TryBuildWithValues(spec, out _));

        var spec2 = new ChaosConfigSpec(Amount: "10.5x%", Types: null, Scenario: null) { Mode = true };
        Assert.False(TryBuildWithValues(spec2, out _));
    }

    [Fact]
    public void IsValidChaosAmount_ValidPercentage_ReturnsTrue()
    {
        Assert.True(ChaosModule.IsValidChaosAmount("1%"));
        Assert.True(ChaosModule.IsValidChaosAmount("100%"));
        Assert.True(ChaosModule.IsValidChaosAmount("0.5%"));
    }

    [Fact]
    public void IsValidChaosAmount_ValidExact_ReturnsTrue()
    {
        Assert.True(ChaosModule.IsValidChaosAmount("500"));
        Assert.True(ChaosModule.IsValidChaosAmount("1"));
    }

    [Fact]
    public void IsValidChaosAmount_Invalid_ReturnsFalse()
    {
        Assert.False(ChaosModule.IsValidChaosAmount("abc"));
        Assert.False(ChaosModule.IsValidChaosAmount("0%"));
        Assert.False(ChaosModule.IsValidChaosAmount("-5"));
    }

    [Theory]
    [InlineData("1%%")]
    [InlineData("Infinity%")]
    [InlineData("-Infinity%")]
    [InlineData("NaN%")]
    public void IsValidChaosAmount_WithMalformedOrNonFinitePercentage_ReturnsFalse(string value)
    {
        Assert.False(ChaosModule.IsValidChaosAmount(value));
    }

    [Fact]
    public void TryBuild_ValidScenario_BuildsConfig()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: "structured-import-failures") { Mode = true };
        Assert.True(TryBuildWithValues(spec, out var config));

        Assert.Equal("structured-import-failures", config.ChaosScenario);
    }

    [Fact]
    public void TryBuild_ScenarioRequiringDifferentFormat_ReturnsFalse()
    {
        // 'broken-boundaries' requires the OPT format; asking for DAT is a mismatch.
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: "broken-boundaries") { Mode = true };
        Assert.False(TryBuildWithValues(spec, out _, formats: new List<LoadFileFormat> { LoadFileFormat.Dat }));
    }

    [Fact]
    public void TryBuild_ScenarioRequiringMatchingFormat_BuildsConfig()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: "broken-boundaries") { Mode = true };
        Assert.True(TryBuildWithValues(spec, out var config, formats: new List<LoadFileFormat> { LoadFileFormat.Opt }));

        Assert.Equal("broken-boundaries", config.ChaosScenario);
    }

    [Fact]
    public void TryBuild_LoadfileOnlyTiffWithOptScenario_BuildsConfig()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: "broken-boundaries") { Mode = true };

        Assert.True(TryBuildWithValues(
            spec,
            out var config,
            formats: new List<LoadFileFormat> { LoadFileFormat.Opt },
            hasTiff: true));

        Assert.Equal("broken-boundaries", config.ChaosScenario);
    }

    [Fact]
    public void TryBuild_LoadfileOnlyEmailWithDatScenario_BuildsConfig()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: "structured-import-failures") { Mode = true };

        Assert.True(TryBuildWithValues(spec, out var config, hasEml: true));

        Assert.Equal("structured-import-failures", config.ChaosScenario);
    }

    [Fact]
    public void TryBuild_OptEncodingTypeForOptFormat_BuildsConfig()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "opt-encoding", Scenario: null) { Mode = true };

        Assert.True(TryBuildWithValues(spec, out var config, formats: new List<LoadFileFormat> { LoadFileFormat.Opt }));

        Assert.Equal("opt-encoding", config.ChaosTypes);
    }

    [Fact]
    public void TryBuild_ChaosModeWithCsvFormat_UsesCsvDefaults()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: null) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out var config, formats: new List<LoadFileFormat> { LoadFileFormat.Csv }));
        Assert.Null(config.ChaosTypes);
    }

    [Fact]
    public void TryBuild_ChaosModeWithCsvFormat_ReturnsTrue_WhenCsvChaosTypesSpecified()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "csv-quote-escape", Scenario: null) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out _, formats: new List<LoadFileFormat> { LoadFileFormat.Csv }));
    }

    [Fact]
    public void TryBuild_ChaosModeWithConcordanceFormat_ReturnsTrue_WhenConcordanceTypesSpecified()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "concordance-delimiter", Scenario: null) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out _, formats: new List<LoadFileFormat> { LoadFileFormat.Concordance }));
    }

    [Fact]
    public void TryBuild_ChaosModeWithEdrmXmlFormat_ReturnsTrue_WhenXmlTypesSpecified()
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: "xml-unclosed-tag", Scenario: null) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out _, formats: new List<LoadFileFormat> { LoadFileFormat.EdrmXml }));
    }

    [Fact]
    public void TryApply_ChaosArgs_ParsesCorrectly()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-amount", "5%"));
        Assert.True(module.TryApply("--chaos-types", "quotes,columns"));
        Assert.True(module.TryApply("--chaos-scenario", "test"));

        Assert.False(module.TryBuild(true, new List<LoadFileFormat> { LoadFileFormat.Dat }, out _));
    }

    [Fact]
    public void TryApply_UnknownFlag_ReturnsFalse()
    {
        Assert.False(new ChaosModule().TryApply("--unknown-flag", "x"));
    }

    [Theory]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    public void TryBuild_CrossFormatScenario_WithDatAndOpt_BuildsConfig(string scenario)
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: scenario) { Mode = true };
        Assert.True(TryBuildWithValues(spec, out var config, loadfileOnly: true, formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt }));
        Assert.Equal(scenario, config.ChaosScenario);
    }

    [Theory]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    public void TryBuild_CrossFormatScenario_WithSingleFormat_Fails(string scenario)
    {
        var spec = new ChaosConfigSpec(Amount: null, Types: null, Scenario: scenario) { Mode = true };
        Assert.False(TryBuildWithValues(spec, out _, loadfileOnly: true, formats: new List<LoadFileFormat> { LoadFileFormat.Dat }));
    }

    [Fact]
    public void TryBuild_NonCrossFormatScenario_WithProductionSet_Fails()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", "structured-import-failures"));

        var (built, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out _,
            productionSet: true));

        Assert.False(built);
        Assert.Contains("Error: --chaos-mode with --production-set requires a cross-format chaos scenario ('cross-format-desync' or 'broken-families') or email (.eml) or TIFF (.tiff) generation.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionSetWithChaosModeWithoutScenario_Fails()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));

        var (built, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out _,
            productionSet: true));

        Assert.False(built);
        Assert.Contains("Error: --chaos-mode with --production-set requires a cross-format chaos scenario ('cross-format-desync' or 'broken-families') or email (.eml) or TIFF (.tiff) generation.", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    public void TryBuild_CrossFormatScenario_WithProductionSet_BuildsConfig(string scenario)
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", scenario));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out var config,
            productionSet: true));

        Assert.True(config.ChaosMode);
        Assert.Equal(scenario, config.ChaosScenario);
    }

    [Fact]
    public void TryBuild_StandardMode_WithEmail_AllowsChaosMode()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "mime-boundary,rfc822-depth"));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out var config,
            productionSet: false,
            hasEml: true));

        Assert.True(config.ChaosMode);
        // Note: rfc822-depth alias is normalized to rf822-depth
        Assert.Equal("mime-boundary,rf822-depth", config.ChaosTypes);
    }

    [Fact]
    public void TryBuild_ProductionSet_WithEmail_AllowsChaosMode()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "encoded-word,header-fold"));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out var config,
            productionSet: true,
            hasEml: true));

        Assert.True(config.ChaosMode);
        Assert.Equal("encoded-word,header-fold", config.ChaosTypes);
    }

    [Theory]
    [InlineData("cross-format-desync")]
    [InlineData("broken-families")]
    public void TryBuild_ProductionSet_WithEmailAndCrossFormatScenario_BuildsConfig(string scenario)
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", scenario));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out var config,
            productionSet: true,
            hasEml: true));

        Assert.Equal(scenario, config.ChaosScenario);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryBuild_EmailRunWithNonCrossFormatScenario_ReturnsFalseWithMessage(bool productionSet)
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", "structured-import-failures"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out _,
            productionSet: productionSet,
            hasEml: true));

        Assert.False(result);
        Assert.Contains("Error: --chaos-scenario does not apply to email (.eml) chaos. Use --chaos-types with email types.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_StandardEmailRunWithCrossFormatScenario_ReturnsFalseWithMessage()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", "cross-format-desync"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out _,
            productionSet: false,
            hasEml: true));

        Assert.False(result);
        Assert.Contains("Error: --chaos-scenario does not apply to email (.eml) chaos.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_EmailRunWithLoadFileChaosType_ReturnsFalseWithEmailScope()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "mime-boundary,unclosed-quote"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out _,
            productionSet: false,
            hasEml: true));

        Assert.False(result);
        Assert.Contains(
            "Error: Invalid chaos type 'unclosed-quote'. Valid types for email (.eml) generation: encoded-word, header-fold, mime-boundary, rf822-depth",
            stderr,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_LoadfileOnlyWithEmailType_ReturnsFalseWithMessage()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "mime-boundary"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: true,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out _,
            productionSet: false,
            hasEml: true));

        Assert.False(result);
        Assert.Contains("Error: Chaos type 'mime-boundary' applies only to email (.eml) generation, not to load file output.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_StandardTiffRun_AllowsChaosMode()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "tiff-dimension-lie,tiff-strip-offset"));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out var config,
            productionSet: false,
            hasEml: false,
            hasTiff: true));

        Assert.True(config.ChaosMode);
        Assert.Equal("tiff-dimension-lie,tiff-strip-offset", config.ChaosTypes);
    }

    [Fact]
    public void TryBuild_ProductionSetTiffRun_AllowsChaosModeWithoutTypes()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out var config,
            productionSet: true,
            hasEml: false,
            hasTiff: true));

        Assert.True(config.ChaosMode);
        Assert.Null(config.ChaosTypes);
    }

    [Fact]
    public void TryBuild_MixedEmailAndTiffRun_AcceptsTypesOfBothFamilies()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "mime-boundary,tiff-strip-offset"));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out var config,
            productionSet: false,
            hasEml: true,
            hasTiff: true));

        Assert.Equal("mime-boundary,tiff-strip-offset", config.ChaosTypes);
    }

    [Fact]
    public void TryBuild_TiffRunWithDatType_ReturnsFalseWithTiffScope()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "path-pointer"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out _,
            productionSet: false,
            hasEml: false,
            hasTiff: true));

        Assert.False(result);
        Assert.Contains(
            "Error: Invalid chaos type 'path-pointer'. Valid types for TIFF (.tiff) generation: tiff-dimension-lie, tiff-strip-offset, tiff-tag-count-lie, tiff-truncated-ifd",
            stderr,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_TiffRunWithEmailType_ReturnsFalseWithTiffTarget()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "mime-boundary"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out _,
            productionSet: false,
            hasEml: false,
            hasTiff: true));

        Assert.False(result);
        Assert.Contains("Error: Chaos type 'mime-boundary' applies only to email (.eml) generation, not to TIFF (.tiff) generation.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_EmailRunWithTiffType_ReturnsFalseWithEmailTarget()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "tiff-strip-offset"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out _,
            productionSet: false,
            hasEml: true,
            hasTiff: false));

        Assert.False(result);
        Assert.Contains("Error: Chaos type 'tiff-strip-offset' applies only to TIFF (.tiff) generation, not to email (.eml) generation.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_LoadfileOnlyWithTiffType_ReturnsFalseWithMessage()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-types", "tiff-strip-offset"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: true,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat },
            out _,
            productionSet: false,
            hasEml: false,
            hasTiff: true));

        Assert.False(result);
        Assert.Contains("Error: Chaos type 'tiff-strip-offset' applies only to TIFF (.tiff) generation, not to load file output.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_StandardTiffRunWithCrossFormatScenario_ReturnsFalseWithTiffMessage()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", "cross-format-desync"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out _,
            productionSet: false,
            hasEml: false,
            hasTiff: true));

        Assert.False(result);
        Assert.Contains("Error: --chaos-scenario does not apply to TIFF (.tiff) chaos.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_MixedEmailAndTiffRunWithCrossFormatScenario_ReturnsFalseWithNativeMessage()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", "cross-format-desync"));

        var (result, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out _,
            productionSet: false,
            hasEml: true,
            hasTiff: true));

        Assert.False(result);
        Assert.Contains("Error: --chaos-scenario does not apply to email (.eml) or TIFF (.tiff) chaos.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionSetTiffRunWithCrossFormatScenario_BuildsConfig()
    {
        var module = new ChaosModule();
        Assert.True(module.TryApply("--chaos-mode", null));
        Assert.True(module.TryApply("--chaos-scenario", "cross-format-desync"));

        Assert.True(module.TryBuild(
            loadfileOnly: false,
            formats: new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            out var config,
            productionSet: true,
            hasEml: false,
            hasTiff: true));

        Assert.Equal("cross-format-desync", config.ChaosScenario);
    }
}
