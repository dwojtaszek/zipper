using Xunit;
using Zipper.Cli.Modules;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ProductionModuleTests
{
    private const int MaxProductionIdBytes = 250;
    private static readonly string ProductionIdTooLongError = $"Error: --production-id must not exceed {MaxProductionIdBytes} UTF-8 bytes.";

    private static bool TryBuild(string?[] apply, out ProductionConfig config)
    {
        var module = new ProductionModule();
        for (int i = 0; i < apply.Length; i += 2)
        {
            Assert.True(module.TryApply(apply[i]!, apply[i + 1]));
        }
        return module.TryBuild(out config);
    }

    private static string CaptureError(Action action) =>
        ConsoleOutputCapture.RunWithCapturedOutput(action).stderr;

    // --- TryApply raw storage ---

    [Fact]
    public void TryApply_VolumeSize_StoresValue()
    {
        var module = new ProductionModule();
        Assert.True(module.TryApply("--volume-size", "1000"));
        Assert.Equal(1000, module.VolumeSize);
    }

    [Fact]
    public void TryApply_RollingCount_StoresValue()
    {
        var module = new ProductionModule();
        Assert.True(module.TryApply("--rolling-count", "3"));
        Assert.Equal(3, module.RollingCount);
    }

    [Fact]
    public void TryApply_InvalidVolumeSize_ReturnsFalse()
    {
        var error = CaptureError(() => Assert.False(new ProductionModule().TryApply("--volume-size", "notanumber")));
        Assert.Contains("Error: Invalid value for --volume-size: 'notanumber'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryApply_InvalidRollingCount_ReturnsFalse()
    {
        var error = CaptureError(() => Assert.False(new ProductionModule().TryApply("--rolling-count", "notanumber")));
        Assert.Contains("Error: Invalid value for --rolling-count: 'notanumber'", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("TryApply_MissingVolumeSizeValue_ReturnsFalse", "--volume-size", "Error: --volume-size requires a value.")]
    [InlineData("TryApply_MissingRollingCountValue_ReturnsFalse", "--rolling-count", "Error: --rolling-count requires a value.")]
    [InlineData("TryApply_MissingPriorManifestValue_ReturnsFalse", "--prior-manifest", "Error: --prior-manifest requires a value.")]
    [InlineData("TryApply_MissingSupplementalGapPolicyValue_ReturnsFalse", "--supplemental-gap-policy", "Error: --supplemental-gap-policy requires a value.")]
    [InlineData("TryApply_MissingProductionIdValue_ReturnsFalse", "--production-id", "Error: --production-id requires a value.")]
    [InlineData("TryApply_MissingRollingBatesModeValue_ReturnsFalse", "--rolling-bates-mode", "Error: --rolling-bates-mode requires a value.")]
    [InlineData("TryApply_MissingWithheldNativePolicyValue_ReturnsFalse", "--withheld-native-policy", "Error: --withheld-native-policy requires a value.")]
    [InlineData("TryApply_MissingSourcePathModeValue_ReturnsFalse", "--source-path-mode", "Error: --source-path-mode requires a value.")]
    public void TryApply_MissingValue_ReturnsFalse(string scenario, string flag, string expectedError)
    {
        var error = CaptureError(() => Assert.False(new ProductionModule().TryApply(flag, null)));
        Assert.True(error.Contains(expectedError, StringComparison.Ordinal), $"{scenario}: expected <{expectedError}> but got <{error}>.");
    }

    [Fact]
    public void TryApply_ProductionSetFlag_StoresTrue()
    {
        var module = new ProductionModule();
        Assert.True(module.TryApply("--production-set", null));
        Assert.True(module.ProductionSet);
    }

    [Fact]
    public void TryApply_RedactedProductionFlag_StoresTrue()
    {
        var module = new ProductionModule();
        Assert.True(module.TryApply("--redacted-production", null));
        Assert.True(module.RedactedProduction);
    }

    [Fact]
    public void TryApply_UnknownFlag_ReturnsFalse()
    {
        Assert.False(new ProductionModule().TryApply("--unknown-flag", "x"));
    }

    [Fact]
    public void TakesValue_FlaglessFlags_ReturnsFalse()
    {
        var module = new ProductionModule();
        Assert.False(module.TakesValue("--production-set"));
        Assert.False(module.TakesValue("--production-zip"));
        Assert.False(module.TakesValue("--supplemental-production"));
        Assert.False(module.TakesValue("--redacted-production"));
        Assert.True(module.TakesValue("--volume-size"));
    }

    // --- Pure-domain dependency checks ---

    [Fact]
    public void TryBuild_ProductionZipWithoutSet_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-zip", null }, out _));
        });
        Assert.Contains("Error: --production-zip requires --production-set.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_VolumeSizeWithoutSet_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--volume-size", "100" }, out _));
        });
        Assert.Contains("Error: --volume-size requires --production-set.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_VolumeSizeZeroWithSet_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--volume-size", "0" }, out _));
        });
        Assert.Contains("Error: --volume-size must be at least 1.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_VolumeSizeOneWithSet_ReturnsTrue()
    {
        Assert.True(TryBuild(new[] { "--production-set", null, "--volume-size", "1" }, out var config));
        Assert.Equal(1, config.VolumeSize);
    }

    [Theory]
    [InlineData("NaNMB")]
    [InlineData("InfinityGB")]
    [InlineData("-InfinityMB")]
    [InlineData("9999999999999GB")]
    [InlineData("9999999999999")]
    public void TryApply_VolumeSizeInvalidValues_ReturnsFalse(string invalidValue)
    {
        var module = new ProductionModule();
        var error = CaptureError(() =>
        {
            Assert.False(module.TryApply("--volume-size", invalidValue));
        });
        Assert.Contains($"Error: Invalid value for --volume-size: '{invalidValue}'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_SupplementalWithoutSet_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--supplemental-production", null }, out _));
        });
        Assert.Contains("Error: --supplemental-production requires --production-set.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_SupplementalWithoutManifest_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--supplemental-production", null }, out _));
        });
        Assert.Contains("Error: --supplemental-production requires --prior-manifest.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_PriorManifestWithoutSupplemental_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--prior-manifest", "/tmp/prior_manifest.json" }, out _));
        });
        Assert.Contains("Error: --prior-manifest requires --supplemental-production.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_GapPolicyWithoutSupplemental_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--supplemental-gap-policy", "reject" }, out _));
        });
        Assert.Contains("Error: --supplemental-gap-policy requires --supplemental-production.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_GapPolicyInvalid_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--supplemental-production", null, "--prior-manifest", "/tmp/prior_manifest.json", "--supplemental-gap-policy", "skip" }, out _));
        });
        Assert.Contains("Error: --supplemental-gap-policy must be 'reject' or 'allow'.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_RedactedWithoutSet_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--redacted-production", null }, out _));
        });
        Assert.Contains("Error: --redacted-production requires --production-set.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_WithheldWithoutRedacted_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--withheld-native-policy", "keep-native" }, out _));
        });
        Assert.Contains("Error: --withheld-native-policy requires --redacted-production.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_WithheldInvalid_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--redacted-production", null, "--withheld-native-policy", "invalid" }, out _));
        });
        Assert.Contains("Error: --withheld-native-policy must be 'keep-native', 'omit-native-path', or 'replace-with-placeholder'.", error, StringComparison.Ordinal);
    }

    // --- Rolling config checks ---

    [Fact]
    public void TryBuild_RollingCountZero_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--rolling-count", "0" }, out _));
        });
        Assert.Contains("Error: --rolling-count must be a positive number.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_RollingBatesModeInvalid_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--rolling-bates-mode", "invalid" }, out _));
        });
        Assert.Contains("Error: --rolling-bates-mode must be 'continuous' or 'restart'.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_RollingCountWithoutProductionSet_ReturnsFalseAndEmitsError()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--rolling-count", "2" }, out _));
        });
        Assert.Contains("Error: --rolling-count requires --production-set.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_RollingBatesModeWithoutProductionSet_ReturnsFalseAndEmitsError()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--rolling-bates-mode", "restart" }, out _));
        });
        Assert.Contains("Error: --rolling-bates-mode requires --production-set.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionIdWithExcessiveRollingCountWithoutProductionSet_RejectsWithoutDerivingIds()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-id", "PROD", "--rolling-count", "2147483647" }, out _));
        });
        Assert.Contains("Error: --production-id requires --production-set.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_SourcePathModeInvalid_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--source-path-mode", "invalid" }, out _));
        });
        Assert.Contains("Error: --source-path-mode must be 'bates', 'preserve', or 'originals'.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionIdCountMismatch_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--rolling-count", "2", "--production-id", "A,B,C" }, out _));
        });
        Assert.Contains("Error: Number of production IDs must match rolling count.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionIdDuplicate_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--rolling-count", "2", "--production-id", "PROD001,PROD001" }, out _));
        });
        Assert.Contains("Error: Duplicate production IDs are not allowed.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionIdDuplicate_CaseInsensitive()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--rolling-count", "2", "--production-id", "PROD001,prod001" }, out _));
        });
        Assert.Contains("Error: Duplicate production IDs are not allowed.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionIdEmpty_ReturnsFalse()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--rolling-count", "2", "--production-id", "PROD001," }, out _));
        });
        Assert.Contains("Error: Production ID cannot be empty.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionIdExceedingMaximumLength_ShouldReturnFalseAndEmitError()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--production-id", new string('P', MaxProductionIdBytes + 1) }, out _));
        });

        Assert.Equal(
            ProductionIdTooLongError,
            error.TrimEnd(Environment.NewLine.ToCharArray()));
    }

    [Fact]
    public void TryBuild_ProductionIdAtMaximumLength_ShouldReturnTrue()
    {
        Assert.True(TryBuild(new[] { "--production-set", null, "--production-id", new string('P', MaxProductionIdBytes) }, out _));
    }

    [Fact]
    public void TryBuild_CommaSeparatedProductionIdsEachWithinLimit_ShouldReturnTrue()
    {
        var firstId = new string('P', MaxProductionIdBytes);
        var secondId = new string('Q', MaxProductionIdBytes);

        Assert.True(TryBuild(
            new[] { "--production-set", null, "--rolling-count", "2", "--production-id", $"{firstId},{secondId}" },
            out _));
    }

    [Fact]
    public void TryBuild_MultibyteProductionIdAtByteLimit_ShouldReturnTrue()
    {
        var productionId = new string('é', MaxProductionIdBytes / 2);

        Assert.True(TryBuild(new[] { "--production-set", null, "--production-id", productionId }, out _));
    }

    [Fact]
    public void TryBuild_MultibyteProductionIdExceedingByteLimit_ShouldReturnFalseAndEmitError()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--production-id", new string('é', MaxProductionIdBytes / 2 + 1) }, out _));
        });

        Assert.Equal(
            ProductionIdTooLongError,
            error.TrimEnd(Environment.NewLine.ToCharArray()));
    }

    [Fact]
    public void TryBuild_ProductionIdExceedingMaximumLengthOutsideProductionSet_ShouldReturnFalseAndEmitError()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-id", new string('P', MaxProductionIdBytes + 1) }, out _));
        });

        Assert.Equal(
            ProductionIdTooLongError,
            error.TrimEnd(Environment.NewLine.ToCharArray()));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("nested/id")]
    [InlineData("..\\escape")]
    [InlineData("nested\\id")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("id/../..")]
    [InlineData("id with:colon")]
    [InlineData("id*star")]
    [InlineData("id?query")]
    [InlineData("id\"quote")]
    [InlineData("id<lt")]
    [InlineData("id>gt")]
    [InlineData("id|pipe")]
    [InlineData("id\u0007bell")]
    [InlineData(".. ")]
    [InlineData("...")]
    [InlineData("PROD ")]
    [InlineData("PROD.")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("PRN")]
    [InlineData("AUX")]
    [InlineData("COM1")]
    [InlineData("com9")]
    [InlineData("LPT1")]
    [InlineData("lpt9")]
    [InlineData("CON.txt")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("COM\u00b9")]
    [InlineData("LPT\u00b2")]
    [InlineData("com\u00b3.txt")]
    public void TryBuild_ProductionIdThatIsNotASafePathSegment_ShouldReturnFalseAndEmitError(string productionId)
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--production-id", productionId }, out _));
        });

        Assert.Contains(
            "Error: --production-id must be a Safe Path Segment",
            error,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GOOD1,bad/id")]
    [InlineData("../escape,GOOD1")]
    public void TryBuild_CommaSeparatedProductionIdsContainingInvalidPathSegment_ShouldReturnFalseAndEmitError(string productionId)
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(
                new[] { "--production-set", null, "--rolling-count", "2", "--production-id", productionId },
                out _));
        });

        Assert.Contains(
            "Error: --production-id must be a Safe Path Segment",
            error,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PROD_001")]
    [InlineData("PROD-001_20250101")]
    [InlineData("custodian 1 (legal hold)")]
    [InlineData("PROD.001")]
    [InlineData("élan-2025")]
    [InlineData("CONSOLE")]
    [InlineData("CONSOLE.txt")]
    [InlineData("COM10")]
    [InlineData("LPT0")]
    [InlineData("NULL")]
    [InlineData("AUXILIARY")]
    [InlineData("COM")]
    [InlineData("COM\u00b0")]
    public void TryBuild_ProductionIdThatIsASafePathSegment_ShouldReturnTrueAndUseValueVerbatim(string productionId)
    {
        Assert.True(TryBuild(new[] { "--production-set", null, "--production-id", productionId }, out var config));

        Assert.Equal(productionId, config.ProductionId);
    }

    [Fact]
    public void TryBuild_EmptyProductionId_ShouldReturnFalseAndEmitError()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-set", null, "--production-id", string.Empty }, out _));
        });

        Assert.Contains(
            "Error: --production-id cannot be empty; omit the flag to auto-generate the Production ID.",
            error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TryBuild_ProductionIdWithoutProductionSet_ShouldReturnFalseAndEmitError()
    {
        var error = CaptureError(() =>
        {
            Assert.False(TryBuild(new[] { "--production-id", "PROD_001" }, out _));
        });

        Assert.Contains(
            "Error: --production-id requires --production-set.",
            error,
            StringComparison.Ordinal);
    }

    // --- Config assembly ---

    [Fact]
    public void TryBuild_NoFlags_BuildsDefaults()
    {
        Assert.True(TryBuild(Array.Empty<string>(), out var config));

        Assert.False(config.ProductionSet);
        Assert.False(config.ProductionZip);
        Assert.Equal(5000, config.VolumeSize);
        Assert.False(config.SupplementalProduction);
        Assert.Empty(config.PriorManifests);
        Assert.Equal("reject", config.SupplementalGapPolicy);
        Assert.Null(config.ProductionId);
        Assert.Equal(1, config.RollingCount);
        Assert.Equal(RollingBatesMode.Continuous, config.RollingBatesMode);
        Assert.False(config.RedactedProduction);
        Assert.Equal("keep-native", config.WithheldNativePolicy);
        Assert.Equal(SourcePathMode.Bates, config.SourcePathMode);
    }

    [Fact]
    public void TryBuild_ValidFlags_MatchesRequestBuilderAssembly()
    {
        var apply = new[]
        {
            "--production-set", null,
            "--production-zip", null,
            "--volume-size", "1000",
            "--supplemental-production", null,
            "--prior-manifest", "/tmp/a.json, /tmp/b.json",
            "--supplemental-gap-policy", "allow",
            "--production-id", "PROD001",
            "--rolling-count", "2",
            "--rolling-bates-mode", "restart",
            "--redacted-production", null,
            "--withheld-native-policy", "keep-native",
            "--source-path-mode", "preserve",
        };
        Assert.True(TryBuild(apply, out var config));

        Assert.True(config.ProductionSet);
        Assert.True(config.ProductionZip);
        Assert.Equal(1000, config.VolumeSize);
        Assert.True(config.SupplementalProduction);
        Assert.Equal(new[] { "/tmp/a.json", "/tmp/b.json" }, config.PriorManifests);
        Assert.Equal("allow", config.SupplementalGapPolicy);
        Assert.Equal("PROD001", config.ProductionId);
        Assert.Equal(2, config.RollingCount);
        Assert.Equal(RollingBatesMode.Restart, config.RollingBatesMode);
        Assert.True(config.RedactedProduction);
        Assert.Equal("keep-native", config.WithheldNativePolicy);
        Assert.Equal(SourcePathMode.PreserveSubdirs, config.SourcePathMode);
    }

    [Fact]
    public void TryBuild_SourcePathModeOriginals_MapsToEnum()
    {
        Assert.True(TryBuild(new[] { "--production-set", null, "--source-path-mode", "originals" }, out var config));
        Assert.Equal(SourcePathMode.Originals, config.SourcePathMode);
    }

    [Fact]
    public void TryBuild_WithheldPolicyCase_MapsToLowerInvariant()
    {
        Assert.True(TryBuild(new[] { "--production-set", null, "--redacted-production", null, "--withheld-native-policy", "OMIT-NATIVE-PATH" }, out var config));
        Assert.Equal("omit-native-path", config.WithheldNativePolicy);
    }

    // --- GenerateProductionIds ---

    [Fact]
    public void GenerateProductionIds_CommaList_SplitsTrimmed()
    {
        Assert.Equal(new[] { "A", "B", "C" }, ProductionModule.GenerateProductionIds("A, B, C", 2));
    }

    [Fact]
    public void GenerateProductionIds_TrailingDigit_IncrementsWithWidth()
    {
        Assert.Equal(new[] { "PROD001", "PROD002", "PROD003" }, ProductionModule.GenerateProductionIds("PROD001", 3));
        Assert.Equal(new[] { "001", "002", "003" }, ProductionModule.GenerateProductionIds("001", 3));
    }

    [Fact]
    public void GenerateProductionIds_UnderscoreSuffix_AppendsNumber()
    {
        Assert.Equal(new[] { "PROD", "PROD_2", "PROD_3" }, ProductionModule.GenerateProductionIds("PROD", 3));
    }

    [Fact]
    public void GenerateProductionIds_TrailingDigitsOverflowLong_FallsBackToSuffix()
    {
        var baseId = "99999999999999999999";
        Assert.Equal(new[] { baseId, $"{baseId}_2", $"{baseId}_3" }, ProductionModule.GenerateProductionIds(baseId, 3));
    }

    [Fact]
    public void GenerateProductionIds_TrailingDigitsNearLongMax_FallsBackToSuffix()
    {
        const string BaseId = "9223372036854775806"; // long.MaxValue - 1

        Assert.Equal(new[] { BaseId, $"{BaseId}_2", $"{BaseId}_3" }, ProductionModule.GenerateProductionIds(BaseId, 3));
    }

    [Fact]
    public void GenerateProductionIds_DefaultTimestamp_MatchesShape()
    {
        var single = ProductionModule.GenerateProductionIds(null, 1);
        Assert.Single(single);
        Assert.Matches("^PRODUCTION_\\d{8}_\\d{6}$", single[0]);

        var multi = ProductionModule.GenerateProductionIds(null, 2);
        Assert.Equal(2, multi.Count);
        Assert.Matches("^PRODUCTION_\\d{8}_\\d{6}_001$", multi[0]);
        Assert.Matches("^PRODUCTION_\\d{8}_\\d{6}_002$", multi[1]);
    }
}
