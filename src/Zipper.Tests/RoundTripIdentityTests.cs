using System.Text;
using Xunit;
using Zipper.AnswerKey;
using Zipper.Cli;
using Zipper.Cli.Modules;
using Zipper.Config;
using Zipper.Emails;
using Zipper.RoundTrip;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class RoundTripIdentityTests : TempDirectoryTestBase
{
    [Fact]
    public void Format_RoundTripsThroughParse()
    {
        var payload = RoundTripIdentity.Format(42, 100000, 20, 30, RoundTripIdentity.KindRecord, 123, RoundTripIdentity.ArtifactImage, 1);
        Assert.Equal("ZPR1/42/100000/20/30/R00000123/I/001", payload);
        Assert.True(RoundTripIdentity.TryParse(payload, out var parsed));
        Assert.Equal(42, parsed.Seed);
        Assert.Equal(100000, parsed.Count);
        Assert.Equal(20, parsed.DuplicateRate);
        Assert.Equal(30, parsed.AttachmentRate);
        Assert.Equal(RoundTripIdentity.KindRecord, parsed.Kind);
        Assert.Equal(123, parsed.Index);
        Assert.Equal(RoundTripIdentity.ArtifactImage, parsed.Artifact);
        Assert.Equal(1, parsed.Page);
    }

    [Fact]
    public void StampEmail_PrependsHeader()
    {
        var eml = Encoding.ASCII.GetBytes("From: a@b.com\r\n\r\nbody");
        var stamped = RoundTripIdentity.StampEmail(eml, "ZPR1/1/2/0/0/C00000001/N/000");
        var text = Encoding.ASCII.GetString(stamped);
        Assert.StartsWith("X-Zipper-RoundTrip: ZPR1/1/2/0/0/C00000001/N/000\r\nFrom:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void StampExtractedText_StripsBackToBody()
    {
        const string body = "From: a\r\n\r\nhello";
        var stamped = RoundTripIdentity.StampExtractedText(body, "ZPR1/1/2/0/0/R00000001/T/000");
        Assert.StartsWith("ZIPPER-ROUNDTRIP: ZPR1/1/2/0/0/R00000001/T/000\r\n", stamped, StringComparison.Ordinal);
        Assert.Equal(body, RoundTripIdentity.StripExtractedTextStamp(stamped));
    }

    [Fact]
    public void ExactCopyNatives_RemainByteIdentical()
    {
        var request = AnswerKeyRequest();
        request.Metadata = request.Metadata with { RoundTripIdentity = true };
        var plan = AnswerKeyPlanner.Create(42, 100, 20);
        var copy = plan.Records.First(record => record.CopyKind == AnswerKeyCopyKind.ExactCopy);
        var original = plan[copy.OriginalRecordNumber!.Value];
        var generator = new EmlFileGenerator();
        var originalBytes = generator.Generate(WorkItem(original.RecordNumber), request).Content;
        var copyBytes = generator.Generate(WorkItem(copy.RecordNumber), request).Content;
        Assert.True(originalBytes.AsSpan().SequenceEqual(copyBytes));
        Assert.True(originalBytes.AsSpan().StartsWith("X-Zipper-RoundTrip:"u8));
    }

    [Fact]
    public void ExtraEmailHeader_DoesNotChangeRelativityComponentHashes()
    {
        var request = AnswerKeyRequest();
        var record = AnswerKeyPlanner.PlanRecord(42, 100, 20, 1);
        var generated = AnswerKeyEmailBuilder.Create(42, 100, 20, record, 30);
        var without = EmailSerializer.ToEml(generated.Email, generated.Attachment, seeded: null);
        var with = RoundTripIdentity.StampEmail(without, RoundTripIdentity.ForNative(request, record.ContentIndex));
        Assert.NotEqual(without, with);
        Assert.Equal(HeaderLine(without, "Subject:"), HeaderLine(with, "Subject:"));
        Assert.Equal(HeaderLine(without, "From:"), HeaderLine(with, "From:"));
        Assert.Equal(HeaderLine(without, "Date:"), HeaderLine(with, "Date:"));
        Assert.Contains("X-Zipper-RoundTrip:", Encoding.ASCII.GetString(with), StringComparison.Ordinal);
        Assert.DoesNotContain("X-Zipper-RoundTrip:", Encoding.ASCII.GetString(without), StringComparison.Ordinal);
    }

    [Fact]
    public void AnswerKey_StillRejectsProductionSet_WithoutIdentityFlag()
    {
        var modules = CliModules.Create();
        modules.Output.TryApply("--type", "eml");
        modules.Output.TryApply("--count", "10");
        modules.Output.TryApply("--output-path", Directory.GetCurrentDirectory());
        modules.Metadata.TryApply("--seed", "1");
        modules.Metadata.TryApply("--answer-key", null);
        modules.Production.TryApply("--production-set", null);
        modules.Bates.TryApply("--bates-prefix", "PREFIX");
        var (_, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => CrossCuttingRules.Validate(modules));
        Assert.Contains("Error: --answer-key conflicts with --production-set.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AnswerKey_WithRoundTripIdentity_AllowsProductionSet()
    {
        var modules = CliModules.Create();
        modules.Output.TryApply("--type", "eml");
        modules.Output.TryApply("--count", "10");
        modules.Output.TryApply("--output-path", Directory.GetCurrentDirectory());
        modules.Metadata.TryApply("--seed", "1");
        modules.Metadata.TryApply("--answer-key", null);
        modules.Metadata.TryApply("--round-trip-identity", null);
        modules.Production.TryApply("--production-set", null);
        modules.Bates.TryApply("--bates-prefix", "PREFIX");
        Assert.True(CrossCuttingRules.Validate(modules));
    }

    [Fact]
    public void RoundTripIdentity_RequiresAnswerKey()
    {
        var modules = CliModules.Create();
        modules.Output.TryApply("--type", "eml");
        modules.Output.TryApply("--count", "10");
        modules.Output.TryApply("--output-path", Directory.GetCurrentDirectory());
        modules.Metadata.TryApply("--seed", "1");
        modules.Metadata.TryApply("--round-trip-identity", null);
        modules.Production.TryApply("--production-set", null);
        modules.Bates.TryApply("--bates-prefix", "PREFIX");
        var (_, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => CrossCuttingRules.Validate(modules));
        Assert.Contains("Error: --round-trip-identity requires --answer-key.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionSet_StampsTextAndPageIdentity()
    {
        var workDir = Path.Combine(this.TempDir, "round-trip");
        Directory.CreateDirectory(workDir);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 2,
                FileType = "eml",
                OutputPath = workDir,
                WithText = true,
            },
            Bates = new BatesNumberConfig { Prefix = "RT", Start = 1, Digits = 8 },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = true,
                DuplicateRate = 20,
                RoundTripIdentity = true,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = 0 },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "RT1",
                VolumeSize = 10,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        var native = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.eml", SearchOption.AllDirectories);
        var texts = Directory.GetFiles(Path.Combine(result.ProductionPath, "TEXT"), "*.txt", SearchOption.AllDirectories);
        var images = Directory.GetFiles(Path.Combine(result.ProductionPath, "IMAGES"), "*.tif", SearchOption.AllDirectories);
        Assert.Equal(2, native.Length);
        Assert.Equal(2, texts.Length);
        Assert.Equal(2, images.Length);

        foreach (var path in native)
        {
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.True(bytes.AsSpan().StartsWith("X-Zipper-RoundTrip:"u8));
        }

        foreach (var path in texts)
        {
            var text = await File.ReadAllTextAsync(path);
            Assert.StartsWith("ZIPPER-ROUNDTRIP: ZPR1/", text, StringComparison.Ordinal);
            var line = text.Split('\n')[0].TrimEnd('\r');
            var payload = line["ZIPPER-ROUNDTRIP: ".Length..];
            Assert.True(RoundTripIdentity.TryParse(payload, out var parsed));
            Assert.Equal(42, parsed.Seed);
            Assert.Equal(2, parsed.Count);
            Assert.Equal(RoundTripIdentity.KindRecord, parsed.Kind);
            Assert.Equal(RoundTripIdentity.ArtifactText, parsed.Artifact);
        }

        var firstImage = images.OrderBy(path => path, StringComparer.Ordinal).First();
        var tiff = await File.ReadAllBytesAsync(firstImage);
        Assert.True(tiff.Length > 1000);
        Assert.Equal((byte)'I', tiff[0]);
    }

    [Fact]
    public async Task ProductionSet_WithFamilies_StampsChildPageImages()
    {
        var workDir = Path.Combine(this.TempDir, "round-trip-families");
        Directory.CreateDirectory(workDir);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 5,
                FileType = "eml",
                OutputPath = workDir,
                WithText = true,
            },
            Bates = new BatesNumberConfig { Prefix = "RT", Start = 1, Digits = 8 },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = true,
                DuplicateRate = 0,
                RoundTripIdentity = true,
                WithFamilies = true,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = 100 },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "RTF",
                VolumeSize = 10,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        var childImages = Directory.GetFiles(
            Path.Combine(result.ProductionPath, "IMAGES"),
            "*_A001.tif",
            SearchOption.AllDirectories);
        Assert.NotEmpty(childImages);
        int placeholderLength = PlaceholderFiles.GetContent("tiff").Length;
        foreach (var path in childImages)
        {
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.True(bytes.Length > placeholderLength, path);
            Assert.Equal((byte)'I', bytes[0]);
        }
    }

    [Fact]
    public async Task ProductionSet_WithoutIdentityFlag_DoesNotStamp()
    {
        var workDir = Path.Combine(this.TempDir, "no-round-trip");
        Directory.CreateDirectory(workDir);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 1,
                FileType = "eml",
                OutputPath = workDir,
                WithText = true,
            },
            Bates = new BatesNumberConfig { Prefix = "RT", Start = 1, Digits = 8 },
            Metadata = new MetadataConfig { Seed = 42 },
            Production = new ProductionConfig
            {
                ProductionSet = true,
                ProductionId = "RT0",
                VolumeSize = 10,
            },
        };

        var result = await ProductionSetOrchestrator.GenerateAsync(
            request, new ProductionFileMaterializer(), new HashComputer(), CancellationToken.None);

        var native = Directory.GetFiles(Path.Combine(result.ProductionPath, "NATIVES"), "*.eml", SearchOption.AllDirectories);
        var texts = Directory.GetFiles(Path.Combine(result.ProductionPath, "TEXT"), "*.txt", SearchOption.AllDirectories);
        Assert.Single(native);
        Assert.Single(texts);
        Assert.False((await File.ReadAllBytesAsync(native[0])).AsSpan().StartsWith("X-Zipper-RoundTrip:"u8));
        Assert.DoesNotContain("ZIPPER-ROUNDTRIP:", await File.ReadAllTextAsync(texts[0]), StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultRaster_WithoutIdentity_StaysBottomBandOnly()
    {
        var raster = TiffRenderer.CreatePageRaster("PROD00000001", TiffRenderer.DefaultWidth, TiffRenderer.DefaultHeight);
        int bytesPerRow = (TiffRenderer.DefaultWidth + 7) / 8;
        bool anyInkOutsideBand = false;
        for (int y = 0; y < TiffRenderer.DefaultHeight - 300; y++)
        {
            for (int x = 0; x < bytesPerRow; x++)
            {
                anyInkOutsideBand |= raster[(y * bytesPerRow) + x] != 0;
            }
        }

        Assert.False(anyInkOutsideBand);
    }

    private static FileGenerationRequest AnswerKeyRequest()
        => new()
        {
            Output = new OutputConfig
            {
                FileCount = 100,
                FileType = "eml",
                Folders = 1,
                Concurrency = 1,
                WithText = true,
            },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = true,
                DuplicateRate = 20,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = 30 },
        };

    private static FileWorkItem WorkItem(long recordNumber)
        => new()
        {
            Index = recordNumber,
            FileName = $"{recordNumber:D8}.eml",
            FileType = "eml",
        };

    private static string HeaderLine(byte[] eml, string name)
    {
        using var reader = new StringReader(Encoding.ASCII.GetString(eml));
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.StartsWith(name, StringComparison.Ordinal))
            {
                return line;
            }
        }

        return string.Empty;
    }
}
