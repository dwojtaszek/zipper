using Xunit;

namespace Zipper.Tests;

public class TiffFileGeneratorTests
{
    [Fact]
    public void Generate_WithPageRangeAndRealismOff_ReturnsPlaceholderBytesAndRequestedPageCount()
    {
        var request = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { PageRange = (3, 3) },
        };

        var result = new TiffFileGenerator(request).Generate(new FileWorkItem { Index = 1 }, request);

        Assert.Equal(PlaceholderFiles.GetContent("tiff"), result.Content);
        Assert.Equal(3, result.PageCount);
    }

    [Fact]
    public void Generate_WithRealismAndNoPageRange_EmitsSingleRealisticPage()
    {
        var request = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { RealismMode = "group4" },
        };

        var result = new TiffFileGenerator(request).Generate(new FileWorkItem { Index = 7 }, request);

        Assert.NotEqual(PlaceholderFiles.GetContent("tiff"), result.Content);
        Assert.Equal(1, result.PageCount);
        Assert.Equal(0x49, result.Content[0]);
        Assert.Equal(0x49, result.Content[1]);
        Assert.Equal(0x2A, result.Content[2]);
        Assert.Equal(0x00, result.Content[3]);
    }

    [Fact]
    public void Generate_WithRealismAndBatesOverrides_ProducesDistinctPageImages()
    {
        var request = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { RealismMode = "group4" },
        };
        var generator = new TiffFileGenerator(request);

        var first = generator.Generate(new FileWorkItem { Index = 1, BatesNumberOverride = "AAA0001" }, request);
        var second = generator.Generate(new FileWorkItem { Index = 2, BatesNumberOverride = "BBB0002" }, request);

        Assert.NotEqual(first.Content, second.Content);
    }

    [Fact]
    public void Generate_WithPageRangeAndRealismOff_DoesNotEvaluateBatesConfig()
    {
        // The endorsement label only feeds realistic emission, so an invalid Bates config must not
        // fail default placeholder output.
        var request = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { PageRange = (3, 3) },
            Bates = new Config.BatesNumberConfig { Digits = 0 },
        };

        var result = new TiffFileGenerator(request).Generate(new FileWorkItem { Index = 1 }, request);

        Assert.Equal(PlaceholderFiles.GetContent("tiff"), result.Content);
        Assert.Equal(3, result.PageCount);
    }

    [Fact]
    public void Generate_WithRealismAndBatesConfigOnly_LabelsPageFromBatesSequence()
    {
        // With no per-file override, the endorsement label comes from the request's Bates config
        // at the file's zero-based position.
        var request = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { RealismMode = "group4" },
            Bates = new Config.BatesNumberConfig { Prefix = "PROD", Digits = 8 },
        };
        var workItem = new FileWorkItem { Index = 1 };

        var result = new TiffFileGenerator(request).Generate(workItem, request);

        Assert.Equal(TiffMultiPageGenerator.Generate(1, workItem, request.Tiff, "PROD00000001"), result.Content);
    }

    [Fact]
    public void Generate_WithRealismPageSuffixAndSinglePage_EndorsesPageWithSuffixedBates()
    {
        // Page suffixes apply to one-page documents too, so the endorsement matches the OPT page key.
        var request = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { RealismMode = "group4" },
            Bates = new Config.BatesNumberConfig { Prefix = "PROD", Digits = 8, PageSuffix = true },
        };
        var workItem = new FileWorkItem { Index = 1 };

        var result = new TiffFileGenerator(request).Generate(workItem, request);

        Assert.Equal(TiffMultiPageGenerator.Generate(1, workItem, request.Tiff, "PROD00000001_001"), result.Content);
    }

    [Fact]
    public void UsesStaticPayload_MatchesRealismSetting()
    {
        var placeholderRequest = new FileGenerationRequest();
        var pagedPlaceholderRequest = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { PageRange = (2, 4) },
        };
        var realisticRequest = new FileGenerationRequest
        {
            Tiff = new Config.TiffConfig { RealismMode = "group4" },
        };

        Assert.True(new TiffFileGenerator(placeholderRequest).UsesStaticPayload(placeholderRequest));
        Assert.True(new TiffFileGenerator(pagedPlaceholderRequest).UsesStaticPayload(pagedPlaceholderRequest));
        Assert.False(new TiffFileGenerator(realisticRequest).UsesStaticPayload(realisticRequest));
    }
}
