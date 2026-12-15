using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;
using Zipper.Profiles;
using Zipper.Profiles.Generation;
using Zipper.SourceInput;

namespace Zipper.Tests;

public class DatComposerTests
{
    [Fact]
    public void LoadfileOnly_AdversarialValues_ReplacesAuthorAndReportsTrailingEmptyRows()
    {
        var request = AdversarialLoadfileRequest();
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);

        Assert.Equal(AdversarialValueTailPlan.TrailingEmptyRowCount, composer.TrailingEmptyRows);
        Assert.Equal(request.Output.FileCount, request.SimulatedFamilyChildCount);

        int authorIndex = composer.HeaderColumns.ToList().IndexOf("Author");
        Assert.True(authorIndex >= 0);
        var authors = composer.Compose([]).Select(record => record.Values[authorIndex]).ToList();
        Assert.Equal(4, authors.Count);
        Assert.All(authors, IsAdversarialTail);
    }

    [Fact]
    public void LoadfileOnly_WithoutChaos_LeavesAuthorSyntheticAndChildCountUnset()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 2, FileType = "pdf" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);

        Assert.Null(request.SimulatedFamilyChildCount);
        Assert.Equal(0, composer.TrailingEmptyRows);

        int authorIndex = composer.HeaderColumns.ToList().IndexOf("Author");
        var records = composer.Compose([]).ToList();
        Assert.Equal(2, records.Count);
        Assert.All(records, record =>
            Assert.StartsWith("Author ", record.Values[authorIndex], StringComparison.Ordinal));
    }

    [Fact]
    public void ChaosMode_WithoutAdversarialScenario_DoesNotApplyTail()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 2, FileType = "pdf" },
            Metadata = new MetadataConfig { Seed = 42 },
            Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosScenario = "broken-families",
            },
        };
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);

        Assert.Null(request.SimulatedFamilyChildCount);
        Assert.Equal(0, composer.TrailingEmptyRows);

        int authorIndex = composer.HeaderColumns.ToList().IndexOf("Author");
        var records = composer.Compose([]).ToList();
        Assert.Equal(2, records.Count);
        Assert.All(records, record =>
            Assert.StartsWith("Author ", record.Values[authorIndex], StringComparison.Ordinal));
    }

    [Fact]
    public void StandardMode_AdversarialValues_DoesNotSetSimulatedFamilyChildCount()
    {
        var request = AdversarialLoadfileRequest();
        _ = new DatComposer(request, WriterMode.Standard);
        Assert.Null(request.SimulatedFamilyChildCount);
    }

    [Fact]
    public void LoadfileOnly_AdversarialValues_WithSourceRecords_DoesNotExpandSimulatedChildCount()
    {
        var request = AdversarialLoadfileRequest();
        request.SourceRecords =
        [
            new SourceRecord { RelativePath = "a.pdf", FileType = "pdf" },
        ];
        _ = new DatComposer(request, WriterMode.LoadfileOnly);
        Assert.Null(request.SimulatedFamilyChildCount);
    }

    [Fact]
    public void LoadfileOnly_AdversarialValues_UnknownColumn_ThrowsOnCompose()
    {
        var request = AdversarialLoadfileRequest();
        request.AdversarialValueColumnName = "MissingColumn";
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);

        var ex = Assert.Throws<InvalidOperationException>(() => composer.Compose([]).ToList());
        Assert.Contains("eligible DAT value column", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadfileOnly_AdversarialValues_NamedCustodianColumn_ReplacesCustodianOnly()
    {
        var request = AdversarialLoadfileRequest();
        request.Metadata = request.Metadata with { WithFamilies = false };
        request.AdversarialValueColumnName = "Custodian";
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);

        int custodianIndex = composer.HeaderColumns.ToList().IndexOf("Custodian");
        int authorIndex = composer.HeaderColumns.ToList().IndexOf("Author");
        var records = composer.Compose([]).ToList();
        Assert.Equal(2, records.Count);
        Assert.All(records, record => IsAdversarialTail(record.Values[custodianIndex]));
        Assert.All(records, record =>
            Assert.StartsWith("Author ", record.Values[authorIndex], StringComparison.Ordinal));
    }

    [Fact]
    public void LoadfileOnly_AdversarialValues_ReplacesFirstHeaderColumn()
    {
        var request = AdversarialLoadfileRequest();
        request.Metadata = request.Metadata with { WithFamilies = false };
        request.AdversarialValueColumnName = "Control Number";
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);

        Assert.Equal(0, composer.HeaderColumns.ToList().IndexOf("Control Number"));
        var records = composer.Compose([]).ToList();
        Assert.Equal(2, records.Count);
        Assert.All(records, record => IsAdversarialTail(record.Values[0]));
    }

    [Fact]
    public void LoadfileOnly_WithBates_UsesBatesControlNumber()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 1, FileType = "pdf" },
            Metadata = new MetadataConfig { Seed = 42 },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
        };
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);
        int controlIndex = composer.HeaderColumns.ToList().IndexOf("Control Number");
        Assert.Equal("PROD00000001", composer.Compose([]).Single().Values[controlIndex]);
    }

    [Fact]
    public void LoadfileOnly_WithColumnProfile_ComposesProfileColumns()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 1, FileType = "pdf" },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                ColumnProfile = new ColumnProfile
                {
                    Name = "minimal",
                    Settings = new ProfileSettings { EmptyValuePercentage = 0 },
                    Columns =
                    [
                        new ColumnDefinition { Name = "DOCID", Type = "identifier", Required = true },
                        new ColumnDefinition { Name = "FILEPATH", Type = "text", Required = true },
                    ],
                },
            },
        };
        var composer = new DatComposer(request, WriterMode.LoadfileOnly);
        Assert.Equal(new[] { "DOCID", "FILEPATH" }, composer.HeaderColumns);
        var record = Assert.Single(composer.Compose([]));
        Assert.Equal(2, record.Values.Count);
        Assert.False(string.IsNullOrEmpty(record.Values[0]));
    }

    private static FileGenerationRequest AdversarialLoadfileRequest() => new()
    {
        Output = new OutputConfig { FileCount = 2, FileType = "eml" },
        LoadFile = new LoadFileConfig { AttachmentRate = 100 },
        Metadata = new MetadataConfig { Seed = 42, WithFamilies = true },
        Chaos = new ChaosConfig
        {
            ChaosMode = true,
            ChaosAmount = "200%",
            ChaosScenario = "adversarial-values",
        },
    };

    private static void IsAdversarialTail(string value) =>
        Assert.True(
            value.StartsWith("Escaped delimiters:", StringComparison.Ordinal)
            || value.StartsWith("Quote lookalike:", StringComparison.Ordinal)
            || value.Length == AdversarialValueTailPlan.PlatformFieldLength,
            $"expected adversarial tail, got <{value}>");
}
