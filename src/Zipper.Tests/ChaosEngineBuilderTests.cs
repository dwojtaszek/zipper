using System.Reflection;
using System.Text;
using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;
using Zipper.Profiles;
using Zipper.SourceInput;
using Zipper.Validation;

namespace Zipper.Tests;

public class ChaosEngineBuilderTests
{
    private static object? GetPrivateField(object obj, string fieldName)
    {
        var field = obj.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
        return field?.GetValue(obj);
    }

    [Fact]
    public void Build_WhenChaosModeIsDisabled_ReturnsNull()
    {
        // Arrange
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with { ChaosMode = false };

        // Act
        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Dat);

        // Assert
        Assert.Null(engine);
    }

    [Fact]
    public void Build_WhenChaosModeIsEnabled_ReturnsEngineWithSpecifiedSettings()
    {
        // Arrange
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosAmount = "5%",
            ChaosTypes = "mixed-delimiters,quotes"
        };
        request.Delimiters = request.Delimiters with
        {
            ColumnDelimiter = "|",
            QuoteDelimiter = "\"",
            EndOfLine = "CRLF"
        };
        request.Metadata = request.Metadata with { Seed = 123 };

        // Act
        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Dat);

        // Assert
        Assert.NotNull(engine);

        var applier = GetPrivateField(engine, "applier");
        Assert.NotNull(applier);
        Assert.IsType<DatAnomalyApplier>(applier);

        var colDelim = GetPrivateField(applier, "columnDelimiter") as string;
        var quoteDelim = GetPrivateField(applier, "quoteDelimiter") as string;
        var eol = GetPrivateField(applier, "eol") as string;

        var enabledTypes = GetPrivateField(engine, "enabledTypes") as HashSet<string>;

        Assert.Equal("|", colDelim);
        Assert.Equal("\"", quoteDelim);
        Assert.Equal("\r\n", eol);

        Assert.NotNull(enabledTypes);
        Assert.Contains("mixed-delimiters", enabledTypes);
        Assert.Contains("quotes", enabledTypes);
        Assert.Equal(2, enabledTypes.Count);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("datetime")]
    [InlineData("legacydatesent")]
    [InlineData("legacydatecreated")]
    [InlineData("emailsentdate")]
    [InlineData("syntheticemailsentdate")]
    public void Build_DateFormat_UsesProfileTypesWithoutNameHeuristics(string dateType)
    {
        var request = new FileGenerationRequest { LoadfileOnly = true };
        request.Metadata = request.Metadata with
        {
            Seed = 42,
            ColumnProfile = new ColumnProfile
            {
                Columns =
                [
                    new ColumnDefinition { Name = "Updated By", Type = "text" },
                    new ColumnDefinition { Name = "ReviewStamp", Type = dateType },
                ],
            },
        };
        request.Delimiters = request.Delimiters with { ColumnDelimiter = "|", QuoteDelimiter = "\"", EndOfLine = "CRLF" };
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosAmount = "1", ChaosTypes = "date-format" };
        var record = new LoadFileRecord
        {
            Columns = ["Updated By", "ReviewStamp"],
            Values = ["jdoe", "2024-01-15"],
            RecordId = "DOC00000001",
        };
        var serializer = new DatSerializer('|', '"', "~");
        string line = serializer.RenderRecord(record);
        var engine = ChaosEngineBuilder.Build(request, 2, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.True(engine.ShouldIntercept(2));

        string result = engine.Intercept(2, line, record.RecordId, record, serializer);

        var fields = DatLineParser.Parse(result, '|', '"');
        Assert.Equal("jdoe", fields[0]);
        Assert.Contains(fields[1], new[] { "00/00/0000", "2018-01-15 a.m.", "2018-044-09" });
        Assert.Equal("ReviewStamp", Assert.Single(engine.Anomalies).Column);
    }

    [Fact]
    public void Build_DateFormat_DoesNotTargetTextTypedBuiltInColumn()
    {
        var request = new FileGenerationRequest
        {
            LoadfileOnly = true,
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
        };
        request.Metadata = request.Metadata with
        {
            Seed = 42,
            ColumnProfile = new ColumnProfile
            {
                Columns = [new ColumnDefinition { Name = "Sent Date", Type = "text" }],
            },
        };
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosAmount = "1", ChaosTypes = "date-format" };

        var record = new LoadFileRecord
        {
            Columns = ["Sent Date"],
            Values = ["Jane Doe"],
            RecordId = "DOC00000001",
        };
        var serializer = new DatSerializer('|', '"', "~");
        string line = serializer.RenderRecord(record);
        var engine = ChaosEngineBuilder.Build(request, 2, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.True(engine.ShouldIntercept(2));

        string result = engine.Intercept(2, line, record.RecordId, record, serializer);

        Assert.Equal(line, result);
        Assert.Empty(engine.Anomalies);
    }

    [Fact]
    public void Build_DateFormat_UsesProfileDateColumnByIndex_WhenNamesNormalizeTheSame()
    {
        var profile = new ColumnProfile
        {
            Name = "punctuation-distinct-columns",
            Columns =
            [
                new ColumnDefinition { Name = "Control Number", Type = "identifier" },
                new ColumnDefinition { Name = "Review-Stamp", Type = "text" },
                new ColumnDefinition { Name = "Review Stamp", Type = "date" },
            ],
        };
        ColumnProfileLoader.Validate(profile);

        var request = new FileGenerationRequest { LoadfileOnly = true };
        request.Metadata = request.Metadata with { Seed = 42, ColumnProfile = profile };
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosAmount = "1", ChaosTypes = "date-format" };
        var record = new LoadFileRecord
        {
            Columns = ["Control Number", "Review-Stamp", "Review Stamp"],
            Values = ["DOC00000001", "review value", "2024-01-15"],
            RecordId = "DOC00000001",
        };
        var serializer = new DatSerializer('|', '"', "~");
        string line = serializer.RenderRecord(record);
        var engine = ChaosEngineBuilder.Build(request, 2, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.True(engine.ShouldIntercept(2));

        string result = engine.Intercept(2, line, record.RecordId, record, serializer);

        var fields = DatLineParser.Parse(result, '|', '"');
        Assert.Equal("review value", fields[1]);
        Assert.Contains(fields[2], new[] { "00/00/0000", "2018-01-15 a.m.", "2018-044-09" });
        Assert.Equal("Review Stamp", Assert.Single(engine.Anomalies).Column);
    }

    [Fact]
    public void Build_DateFormat_UsesLoadfileOnlyDefaultDateColumn_WhenProfileIsAbsent()
    {
        var request = new FileGenerationRequest { LoadfileOnly = true };
        request.Metadata = request.Metadata with { Seed = 42 };
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosAmount = "1", ChaosTypes = "date-format" };
        var record = new LoadFileRecord
        {
            Columns = ["Date Sent", "Author"],
            Values = ["2024-01-15", "Jane Doe"],
            RecordId = "DOC00000001",
        };
        var serializer = new DatSerializer('|', '"', "~");
        string line = serializer.RenderRecord(record);
        var engine = ChaosEngineBuilder.Build(request, 2, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.True(engine.ShouldIntercept(2));

        string result = engine.Intercept(2, line, record.RecordId, record, serializer);

        var fields = DatLineParser.Parse(result, '|', '"');
        Assert.Contains(fields[0], new[] { "00/00/0000", "2018-01-15 a.m.", "2018-044-09" });
        Assert.Equal("Jane Doe", fields[1]);
        Assert.Equal("Date Sent", Assert.Single(engine.Anomalies).Column);
    }

    [Fact]
    public void Build_PathPointer_AvoidsExistingSourcePaths()
    {
        var sourceRecords = new[]
        {
            new SourceRecord { RelativePath = "folder/doc.pdf", FileType = "pdf" },
            new SourceRecord { RelativePath = "folder/doc_MISSING.docx", FileType = "docx" },
        };
        var request = new FileGenerationRequest
        {
            LoadfileOnly = true,
            SourceRecords = sourceRecords,
            SourcePaths = new HashSet<string>(
                sourceRecords.Select(sourceRecord => sourceRecord.RelativePath),
                StringComparer.OrdinalIgnoreCase),
        };
        request.Chaos = request.Chaos with { ChaosMode = true, ChaosAmount = "2", ChaosTypes = "path-pointer" };
        request.Delimiters = request.Delimiters with { ColumnDelimiter = "|", QuoteDelimiter = "\"", EndOfLine = "CRLF" };
        request.Metadata = request.Metadata with { Seed = 42 };

        var engine = ChaosEngineBuilder.Build(request, 3, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.False(engine.ShouldIntercept(1));
        Assert.True(engine.ShouldIntercept(2));

        var record = new LoadFileRecord
        {
            Columns = ["File Path"],
            Values = [sourceRecords[0].RelativePath],
            RecordId = "DOC00000001",
        };
        var serializer = new DatSerializer('|', '"', "~");
        string line = serializer.RenderRecord(record);

        string result = engine.Intercept(2, line, record.RecordId, record, serializer);
        string mutatedPath = DatLineParser.Parse(result, '|', '"')[0];

        Assert.Equal("folder/doc_MISSING_1.pdf", mutatedPath);
        Assert.DoesNotContain(sourceRecords, sourceRecord =>
            string.Equals(sourceRecord.RelativePath, mutatedPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("path-pointer", Assert.Single(engine.Anomalies).ErrorType);
    }

    [Fact]
    public void Build_CustodianCluster_DefaultDatTypes_SkipHeaderAndUseRecordLines()
    {
        var request = CustodianClusterRequest(seed: 42, fileCount: 4, chaosTypes: "mixed-delimiters");
        int target = CustodianIdentity.NumberFor(request, 1);
        request.Chaos = request.Chaos with { ChaosCluster = $"custodian:{target}" };
        var engine = ChaosEngineBuilder.Build(request, 5, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.False(engine.ShouldIntercept(1));
        for (long index = 1; index <= 4; index++)
        {
            Assert.Equal(
                CustodianIdentity.NumberFor(request, index) == target,
                engine.ShouldIntercept(index + 1));
        }
    }

    [Fact]
    public void Build_CustodianCluster_CsvTypes_SkipHeaderAndUseRecordLines()
    {
        var request = CustodianClusterRequest(seed: 42, fileCount: 4, chaosTypes: "csv-embedded-newline");
        int target = CustodianIdentity.NumberFor(request, 1);
        request.Chaos = request.Chaos with { ChaosCluster = $"custodian:{target}" };
        var engine = ChaosEngineBuilder.Build(request, 5, LoadFileFormat.Csv);
        Assert.NotNull(engine);
        Assert.False(engine.ShouldIntercept(1));
        for (long index = 1; index <= 4; index++)
        {
            Assert.Equal(
                CustodianIdentity.NumberFor(request, index) == target,
                engine.ShouldIntercept(index + 1));
        }
    }

    [Fact]
    public void Build_CustodianCluster_DatRecordOnlyTypes_MapWorkItemIndexes()
    {
        var request = CustodianClusterRequest(seed: 42, fileCount: 4, chaosTypes: "path-pointer");
        int target = CustodianIdentity.NumberFor(request, 1);
        request.Chaos = request.Chaos with { ChaosCluster = $"custodian:{target}" };
        var engine = ChaosEngineBuilder.Build(request, 5, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.False(engine.ShouldIntercept(1));
        for (long index = 1; index <= 4; index++)
        {
            Assert.Equal(
                CustodianIdentity.NumberFor(request, index) == target,
                engine.ShouldIntercept(index + 1));
        }
    }

    [Fact]
    public void Build_CustodianCluster_RecordIndexes_UseCompactedDatLines()
    {
        var request = CustodianClusterRequest(seed: 42, fileCount: 4, chaosTypes: "mixed-delimiters");
        request.Output = request.Output with { RecordIndexes = [2L] };
        int target = CustodianIdentity.NumberFor(request, 2);
        request.Chaos = request.Chaos with { ChaosCluster = $"custodian:{target}", ChaosAmount = "100%" };
        var engine = ChaosEngineBuilder.Build(request, 2, LoadFileFormat.Dat);
        Assert.NotNull(engine);
        Assert.False(engine.ShouldIntercept(1));
        Assert.True(engine.ShouldIntercept(2));
    }

    [Fact]
    public void Build_CustodianCluster_ComposedMultiAttachment_ShiftsLaterParentLines()
    {
        var request = CustodianClusterRequest(seed: 42, fileCount: 2, chaosTypes: "mixed-delimiters");
        request.Output = request.Output with { FileType = "eml" };
        request.Metadata = request.Metadata with { WithFamilies = true };
        int target = CustodianIdentity.NumberFor(request, 2);
        request.Chaos = request.Chaos with { ChaosCluster = $"custodian:{target}", ChaosAmount = "100%" };
        var composed = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileType = "eml" },
                AttachmentMetadata =
                [
                    new FileAttachmentMetadata("a.pdf", 1),
                    new FileAttachmentMetadata("b.pdf", 1),
                ],
            },
            new FileData { WorkItem = new FileWorkItem { Index = 2, FileType = "eml" } },
        };
        var engine = ChaosEngineBuilder.Build(request, 5, LoadFileFormat.Dat, composed);
        Assert.NotNull(engine);
        Assert.False(engine.ShouldIntercept(1));
        Assert.False(engine.ShouldIntercept(2));
        Assert.False(engine.ShouldIntercept(3));
        Assert.False(engine.ShouldIntercept(4));
        Assert.True(engine.ShouldIntercept(5));
    }

    [Fact]
    public void BuildForStandardTiff_RecordIndexes_SamplesOnlySelectedWorkItems()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 4, FileType = "tiff", RecordIndexes = [2L] },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "tiff-dimension-lie" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var engine = ChaosEngineBuilder.BuildForStandardTiff(request);
        Assert.NotNull(engine);
        for (long index = 1; index <= 4; index++)
        {
            var content = TiffContent();
            var item = new FileWorkItem { Index = index, FileType = "tiff", FileName = $"{index:D8}.tiff" };
            var result = engine!.ApplyTiffChaos(item, content);
            if (index == 2)
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Single(engine!.Anomalies);
    }

    [Fact]
    public void BuildForProductionTiff_CustodianCluster_SkipsUnselectedRecordIndexes()
    {
        var request = CustodianClusterRequest(seed: 42, fileCount: 4, chaosTypes: "tiff-dimension-lie");
        request.Output = request.Output with { FileType = "tiff", RecordIndexes = [2L] };
        int target = CustodianIdentity.NumberFor(request, 2);
        request.Chaos = request.Chaos with { ChaosCluster = $"custodian:{target}", ChaosAmount = "100%" };
        var plans = Enumerable.Range(0, 4)
            .Select(i => new ProductionNativeFilePlan
            {
                Index = i,
                VolumeIndex = 1,
                VolumeName = "VOL001",
                BatesNumber = $"TEST{i + 1:D8}",
                FileType = "tiff",
                NativeRelPath = $"NATIVES/VOL001/TEST{i + 1:D8}.tif",
                TextRelPath = $"TEXT/VOL001/TEST{i + 1:D8}.txt",
                ImageRelPath = $"IMAGES/VOL001/TEST{i + 1:D8}.tif",
            })
            .ToList();
        var engine = ChaosEngineBuilder.BuildForProductionTiff(request, plans);
        Assert.NotNull(engine);
        foreach (var plan in plans)
        {
            var content = TiffContent();
            var item = new FileWorkItem { Index = plan.Index + 1, FileType = "tiff", FileName = $"{plan.Index + 1:D8}.tiff" };
            var result = engine!.ApplyTiffChaos(item, content);
            if (plan.Index + 1 == 2)
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Single(engine!.Anomalies);
    }

    private static FileGenerationRequest CustodianClusterRequest(int seed, int fileCount, string chaosTypes)
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = fileCount, FileType = "pdf" },
            Production = new ProductionConfig { ProductionSet = true },
        };
        request.Metadata = request.Metadata with { Seed = seed, CustodianCountOverride = 10 };
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosAmount = "100%",
            ChaosTypes = chaosTypes,
            ChaosCluster = "custodian:1",
        };
        return request;
    }

    [Fact]
    public void Build_WithScenario_ResolvesTypesAndAmountFromScenario()
    {
        // Arrange
        var scenarioName = "structured-import-failures";
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosScenario = scenarioName,
            ChaosAmount = null // Fall back to scenario default
        };

        // Act
        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Dat);

        // Assert
        Assert.NotNull(engine);
        var enabledTypes = GetPrivateField(engine, "enabledTypes") as HashSet<string>;
        var sampler = GetPrivateField(engine, "sampler");
        Assert.NotNull(sampler);
        var targetLines = GetPrivateField(sampler, "targetLines") as HashSet<long>;

        var scenario = ChaosScenarios.GetByName(scenarioName);
        Assert.NotNull(scenario);

        var expectedTypes = new HashSet<string>(
            scenario.ChaosTypes.Split(',').Select(t => t.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        Assert.NotNull(enabledTypes);
        Assert.Equal(expectedTypes, enabledTypes);

        var pct = double.Parse(scenario.DefaultAmount.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture);
        var expectedCount = Math.Max(1, (int)(100 * pct / 100.0));

        Assert.NotNull(targetLines);
        Assert.Equal(expectedCount, targetLines.Count);
    }

    [Fact]
    public void Build_WithScenarioAndExplicitAmount_ScenarioResolvesTypesButKeepsExplicitAmount()
    {
        // Arrange
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosScenario = "structured-import-failures",
            ChaosAmount = "20" // Explicit exact count
        };

        // Act
        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Dat);

        // Assert
        Assert.NotNull(engine);
        var sampler = GetPrivateField(engine, "sampler");
        Assert.NotNull(sampler);
        var targetLines = GetPrivateField(sampler, "targetLines") as HashSet<long>;

        Assert.NotNull(targetLines);
        Assert.Equal(20, targetLines.Count);
    }

    [Fact]
    public void Build_WithAdversarialValuesScenario_DoesNotCreateCorruptionEngine()
    {
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosScenario = "adversarial-values",
        };

        var engine = ChaosEngineBuilder.Build(request, 7, LoadFileFormat.Dat);

        Assert.Null(engine);
    }

    [Fact]
    public void Build_WithFullChaosScenario_IncludesOptEncoding()
    {
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosScenario = "full-chaos",
        };

        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Opt);

        Assert.NotNull(engine);
        var enabledTypes = GetPrivateField(engine, "enabledTypes") as HashSet<string>;
        Assert.NotNull(enabledTypes);
        Assert.Contains("opt-encoding", enabledTypes);
    }

    [Fact]
    public void Build_WithInvalidScenario_IgnoresScenarioAndUsesRequestSettings()
    {
        // Arrange
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosScenario = "nonexistent-scenario",
            ChaosAmount = "15",
            ChaosTypes = "mixed-delimiters"
        };

        // Act
        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Dat);

        // Assert
        Assert.NotNull(engine);
        var enabledTypes = GetPrivateField(engine, "enabledTypes") as HashSet<string>;
        var sampler = GetPrivateField(engine, "sampler");
        Assert.NotNull(sampler);
        var targetLines = GetPrivateField(sampler, "targetLines") as HashSet<long>;

        Assert.NotNull(enabledTypes);
        Assert.Contains("mixed-delimiters", enabledTypes);
        Assert.Single(enabledTypes);

        Assert.NotNull(targetLines);
        Assert.Equal(15, targetLines.Count);
    }

    [Fact]
    public void Build_FormatOpt_ForcesOptDelimiters()
    {
        // Arrange
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with { ChaosMode = true };
        request.Delimiters = request.Delimiters with
        {
            ColumnDelimiter = "|",
            QuoteDelimiter = "\""
        };

        // Act
        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Opt);

        // Assert
        Assert.NotNull(engine);
        var applier = GetPrivateField(engine, "applier");

        Assert.NotNull(applier);
        Assert.IsType<OptAnomalyApplier>(applier);
    }

    [Fact]
    public void Build_FormatDat_NullRequestDelimiters_FallbackToDefaultDelimiters()
    {
        // Arrange
        var request = new FileGenerationRequest();
        request.Chaos = request.Chaos with { ChaosMode = true };
        request.Delimiters = request.Delimiters with
        {
            ColumnDelimiter = null!, // Should default to thorn or similar
            QuoteDelimiter = null!
        };

        // Act
        var engine = ChaosEngineBuilder.Build(request, 100, LoadFileFormat.Dat);

        // Assert
        Assert.NotNull(engine);
        var applier = GetPrivateField(engine, "applier");
        Assert.NotNull(applier);
        Assert.IsType<DatAnomalyApplier>(applier);

        var colDelim = GetPrivateField(applier, "columnDelimiter") as string;
        var quoteDelim = GetPrivateField(applier, "quoteDelimiter") as string;

        Assert.Equal("\u0014", colDelim); // Defaults to Device Control 4 (Thorn-like delimiter in Concordance)
        Assert.Equal("\u00fe", quoteDelim); // Defaults to thorn quote
    }

    [Fact]
    public void BuildForStandardEmail_WhenChaosModeIsDisabled_ReturnsNull()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 3, FileType = "eml" },
        };

        Assert.Null(ChaosEngineBuilder.BuildForStandardEmail(request));
    }

    [Fact]
    public void BuildForStandardEmail_WithoutEmlFileType_ReturnsNull()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 3, FileType = "pdf" },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "encoded-word" },
        };

        Assert.Null(ChaosEngineBuilder.BuildForStandardEmail(request));
    }

    [Fact]
    public void BuildForStandardEmail_WithMixedFileTypes_SamplesOnlyEmlWorkItems()
    {
        // Arrange
        var ratios = new[]
        {
            new FileTypeRatio { Type = "eml", Weight = 1 },
            new FileTypeRatio { Type = "pdf", Weight = 1 },
        };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 12,
                FileType = "pdf",
                FileTypeRatios = ratios,
                FileTypePlan = new FileTypePlan(ratios, 12),
            },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "encoded-word" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var emlCount = Enumerable.Range(1, 12).Count(i => request.Output.ResolveFileType(i) == "eml");
        Assert.InRange(emlCount, 1, 11);

        // Act
        var engine = ChaosEngineBuilder.BuildForStandardEmail(request);

        // Assert
        Assert.NotNull(engine);
        for (long index = 1; index <= 12; index++)
        {
            var content = EmlContent();
            var item = new FileWorkItem { Index = index, FileType = request.Output.ResolveFileType(index), FileName = $"{index:D8}.eml" };
            var result = engine!.ApplyEmailChaos(item, content);

            if (item.FileType == "eml")
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Equal(emlCount, engine!.Anomalies.Count);
    }

    [Fact]
    public void BuildForStandardEmail_WithBatesConfig_AuditsBatesNumberAsRecordId()
    {
        // Arrange: the Load File names each eml by its Bates Number, so the audit must name it the same way.
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 2, FileType = "eml" },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 8 },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "encoded-word" },
            Metadata = new MetadataConfig { Seed = 42 },
        };

        // Act
        var engine = ChaosEngineBuilder.BuildForStandardEmail(request);
        Assert.NotNull(engine);
        engine.ApplyEmailChaos(new FileWorkItem { Index = 1, FileType = "eml", FileName = "00000001.eml" }, EmlContent());
        engine.ApplyEmailChaos(new FileWorkItem { Index = 2, FileType = "eml", FileName = "00000002.eml" }, EmlContent());

        // Assert
        Assert.Equal(new[] { "PROD00000001", "PROD00000002" }, engine.Anomalies.Select(anomaly => anomaly.RecordID));
    }

    [Fact]
    public void BuildForStandardEmail_WithSourceRecords_UsesRecordFileTypeAndRequestFallback()
    {
        // Arrange: the empty File Type on the third record falls back to the request-level eml type.
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 3, FileType = "eml" },
            SourceRecords = new List<SourceRecord>
            {
                new() { RelativePath = "a.pdf", FileType = "pdf" },
                new() { RelativePath = "b.eml", FileType = "eml" },
                new() { RelativePath = "c", FileType = string.Empty },
            },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "encoded-word" },
            Metadata = new MetadataConfig { Seed = 42 },
        };

        // Act
        var engine = ChaosEngineBuilder.BuildForStandardEmail(request);

        // Assert
        Assert.NotNull(engine);
        for (int i = 0; i < request.SourceRecords!.Count; i++)
        {
            var content = EmlContent();
            var item = new FileWorkItem { Index = i + 1, FileType = request.SourceRecords[i].FileType, FileName = $"{i + 1:D8}.eml" };
            var result = engine!.ApplyEmailChaos(item, content);

            if (item.EffectiveFileType(request) == "eml")
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Equal(2, engine!.Anomalies.Count);
    }

    [Fact]
    public void BuildForProductionEmail_WithMixedFileTypes_SamplesOnlyEmlPlans()
    {
        // Arrange
        var ratios = new[]
        {
            new FileTypeRatio { Type = "eml", Weight = 1 },
            new FileTypeRatio { Type = "pdf", Weight = 1 },
        };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 8,
                FileType = "pdf",
                FileTypeRatios = ratios,
                FileTypePlan = new FileTypePlan(ratios, 8),
            },
            Production = new ProductionConfig { ProductionSet = true },
            Bates = new BatesNumberConfig { Prefix = "PLAN", Start = 1, Digits = 8 },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "encoded-word" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var plans = ProductionSetPlanner.Plan(request);
        var emlCount = plans.Count(plan => plan.FileType == "eml");
        Assert.InRange(emlCount, 1, plans.Count - 1);

        // Act
        var engine = ChaosEngineBuilder.BuildForProductionEmail(request, plans);

        // Assert
        Assert.NotNull(engine);
        foreach (var plan in plans)
        {
            // Production plans are 0-based; work item indexes are 1-based.
            var content = EmlContent();
            var item = new FileWorkItem { Index = plan.Index + 1, FileType = plan.FileType, FileName = $"{plan.Index + 1:D8}.{plan.FileType}" };
            var result = engine!.ApplyEmailChaos(item, content);

            if (plan.FileType == "eml")
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Equal(emlCount, engine!.Anomalies.Count);
    }

    [Fact]
    public void BuildForStandardEmail_WithTiffFileType_ReturnsNull()
    {
        // Email types never sample .tif work items, so a TIFF run builds no email engine.
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 3, FileType = "tiff" },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%" },
        };

        Assert.Null(ChaosEngineBuilder.BuildForStandardEmail(request));
    }

    [Fact]
    public void BuildForStandardTiff_WhenChaosModeIsDisabled_ReturnsNull()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 3, FileType = "tiff" },
        };

        Assert.Null(ChaosEngineBuilder.BuildForStandardTiff(request));
    }

    [Fact]
    public void BuildForStandardTiff_WithoutTiffFileType_ReturnsNull()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 3, FileType = "pdf" },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "tiff-strip-offset" },
        };

        Assert.Null(ChaosEngineBuilder.BuildForStandardTiff(request));
    }

    [Fact]
    public void BuildForStandardTiff_WithMixedFileTypes_SamplesOnlyTiffWorkItems()
    {
        // Arrange
        var ratios = new[]
        {
            new FileTypeRatio { Type = "tiff", Weight = 1 },
            new FileTypeRatio { Type = "pdf", Weight = 1 },
        };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 12,
                FileType = "pdf",
                FileTypeRatios = ratios,
                FileTypePlan = new FileTypePlan(ratios, 12),
            },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var tiffCount = Enumerable.Range(1, 12).Count(i => request.Output.ResolveFileType(i) == "tiff");
        Assert.InRange(tiffCount, 1, 11);

        // Act
        var engine = ChaosEngineBuilder.BuildForStandardTiff(request);

        // Assert
        Assert.NotNull(engine);
        for (long index = 1; index <= 12; index++)
        {
            string fileType = request.Output.ResolveFileType(index);
            var content = TiffContent();
            var item = new FileWorkItem { Index = index, FileType = fileType, FileName = $"{index:D8}.{fileType}" };
            var result = engine!.ApplyTiffChaos(item, content);

            if (fileType == "tiff")
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Equal(tiffCount, engine!.Anomalies.Count);
        Assert.All(engine.Anomalies, anomaly => Assert.Contains(anomaly.ErrorType, ChaosAnomalyTypes.Tiff));
    }

    [Fact]
    public void BuildForStandardTiff_WithEmailChaosType_SamplesNoWorkItems()
    {
        // An email type matches no TIFF anomaly, so the engine is built but samples nothing.
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 2, FileType = "tiff" },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "encoded-word" },
            Metadata = new MetadataConfig { Seed = 42 },
        };

        var engine = ChaosEngineBuilder.BuildForStandardTiff(request);
        Assert.NotNull(engine);

        var content = TiffContent();
        var result = engine!.ApplyTiffChaos(new FileWorkItem { Index = 1, FileType = "tiff", FileName = "00000001.tif" }, content);

        Assert.Same(content, result);
        Assert.Empty(engine.Anomalies);
    }

    [Fact]
    public void BuildForProductionTiff_WithMixedFileTypes_SamplesOnlyTiffPlans()
    {
        // Arrange
        var ratios = new[]
        {
            new FileTypeRatio { Type = "tiff", Weight = 1 },
            new FileTypeRatio { Type = "pdf", Weight = 1 },
        };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 8,
                FileType = "pdf",
                FileTypeRatios = ratios,
                FileTypePlan = new FileTypePlan(ratios, 8),
            },
            Production = new ProductionConfig { ProductionSet = true },
            Bates = new BatesNumberConfig { Prefix = "PLAN", Start = 1, Digits = 8 },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var plans = ProductionSetPlanner.Plan(request);
        var tiffCount = plans.Count(plan => plan.FileType == "tiff");
        Assert.InRange(tiffCount, 1, plans.Count - 1);

        // Act
        var engine = ChaosEngineBuilder.BuildForProductionTiff(request, plans);

        // Assert
        Assert.NotNull(engine);
        foreach (var plan in plans)
        {
            // Production plans are 0-based; work item indexes are 1-based.
            var content = TiffContent();
            var item = new FileWorkItem { Index = plan.Index + 1, FileType = plan.FileType, FileName = $"{plan.Index + 1:D8}.{plan.FileType}" };
            var result = engine!.ApplyTiffChaos(item, content);

            if (plan.FileType == "tiff")
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Equal(tiffCount, engine!.Anomalies.Count);
    }

    [Fact]
    public void BuildForProductionTiff_WithInterleavedFileTypes_SamplesEachTiffPlanAtItsOwnIndex()
    {
        // The planner packs tiff plans into a prefix, so this layout puts them at indexes 2, 4 and 6 to show that
        // each one is sampled at its own work item index rather than at a position in the tiff subset.
        string[] fileTypes = ["pdf", "tiff", "pdf", "tiff", "pdf", "tiff"];
        var plans = fileTypes.Select((type, i) => new ProductionNativeFilePlan
        {
            Index = i,
            VolumeIndex = 0,
            VolumeName = "VOL001",
            BatesNumber = $"PLAN{i + 1:D8}",
            FileType = type,
            NativeRelPath = $"NATIVES/{i + 1:D8}.{type}",
            TextRelPath = $"TEXT/{i + 1:D8}.txt",
            ImageRelPath = $"IMAGES/{i + 1:D8}.tif",
        }).ToList();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = fileTypes.Length, FileType = "pdf" },
            Production = new ProductionConfig { ProductionSet = true },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%" },
            Metadata = new MetadataConfig { Seed = 42 },
        };

        // Act
        var engine = ChaosEngineBuilder.BuildForProductionTiff(request, plans);

        // Assert
        Assert.NotNull(engine);
        foreach (var plan in plans)
        {
            var content = TiffContent();
            var item = new FileWorkItem { Index = plan.Index + 1, FileType = plan.FileType, FileName = $"{plan.Index + 1:D8}.{plan.FileType}" };
            var result = engine!.ApplyTiffChaos(item, content);

            if (plan.FileType == "tiff")
            {
                Assert.False(content.Content.AsSpan().SequenceEqual(result.Content));
            }
            else
            {
                Assert.Same(content, result);
            }
        }

        Assert.Equal(3, engine!.Anomalies.Count);
    }

    [Fact]
    public void BuildForStandardNativeEngines_WithCombinedEmailAndTiffTypes_ApplyOnlyFamilyTypes()
    {
        var ratios = new[]
        {
            new FileTypeRatio { Type = "eml", Weight = 1 },
            new FileTypeRatio { Type = "tiff", Weight = 1 },
        };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 8,
                FileType = "eml",
                FileTypeRatios = ratios,
                FileTypePlan = new FileTypePlan(ratios, 8),
            },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "mime-boundary,tiff-strip-offset" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var emailEngine = ChaosEngineBuilder.BuildForStandardEmail(request);
        var tiffEngine = ChaosEngineBuilder.BuildForStandardTiff(request);
        Assert.NotNull(emailEngine);
        Assert.NotNull(tiffEngine);
        AssertEnabledWorkItemTypes(emailEngine, "mime-boundary");
        AssertEnabledWorkItemTypes(tiffEngine, "tiff-strip-offset");

        var emlCount = Enumerable.Range(1, (int)request.Output.FileCount).Count(i => request.Output.ResolveFileType(i) == "eml");
        Assert.InRange(emlCount, 1, (int)request.Output.FileCount - 1);

        for (long index = 1; index <= request.Output.FileCount; index++)
        {
            string fileType = request.Output.ResolveFileType(index);
            var input = fileType == "eml" ? MultipartEmlContent() : TiffContent();
            var item = new FileWorkItem { Index = index, FileType = fileType, FileName = $"{index:D8}.{fileType}" };

            var afterEmail = emailEngine!.ApplyEmailChaos(item, input);
            var afterTiff = tiffEngine!.ApplyTiffChaos(item, afterEmail);

            if (fileType == "eml")
            {
                Assert.False(input.Content.AsSpan().SequenceEqual(afterEmail.Content));
                Assert.Same(afterEmail, afterTiff);
            }
            else
            {
                Assert.Same(input, afterEmail);
                Assert.False(afterEmail.Content.AsSpan().SequenceEqual(afterTiff.Content));
            }
        }

        Assert.Equal(emlCount, emailEngine.Anomalies.Count);
        Assert.Equal((int)request.Output.FileCount - emlCount, tiffEngine.Anomalies.Count);
        Assert.All(emailEngine.Anomalies, anomaly => Assert.Equal("mime-boundary", anomaly.ErrorType));
        Assert.All(tiffEngine.Anomalies, anomaly => Assert.Equal("tiff-strip-offset", anomaly.ErrorType));
    }

    [Fact]
    public void BuildForProductionNativeEngines_WithCombinedEmailAndTiffTypes_ApplyOnlyFamilyTypes()
    {
        var ratios = new[]
        {
            new FileTypeRatio { Type = "eml", Weight = 1 },
            new FileTypeRatio { Type = "tiff", Weight = 1 },
        };
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 8,
                FileType = "eml",
                FileTypeRatios = ratios,
                FileTypePlan = new FileTypePlan(ratios, 8),
            },
            Production = new ProductionConfig { ProductionSet = true },
            Bates = new BatesNumberConfig { Prefix = "PLAN", Start = 1, Digits = 8 },
            Chaos = new ChaosConfig { ChaosMode = true, ChaosAmount = "100%", ChaosTypes = "mime-boundary,tiff-strip-offset" },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var plans = ProductionSetPlanner.Plan(request);
        var emailEngine = ChaosEngineBuilder.BuildForProductionEmail(request, plans);
        var tiffEngine = ChaosEngineBuilder.BuildForProductionTiff(request, plans);
        Assert.NotNull(emailEngine);
        Assert.NotNull(tiffEngine);
        AssertEnabledWorkItemTypes(emailEngine, "mime-boundary");
        AssertEnabledWorkItemTypes(tiffEngine, "tiff-strip-offset");

        var emlCount = plans.Count(plan => plan.FileType == "eml");
        Assert.InRange(emlCount, 1, plans.Count - 1);

        foreach (var plan in plans)
        {
            var input = plan.FileType == "eml" ? MultipartEmlContent() : TiffContent();
            // Production plans are 0-based; work item indexes are 1-based.
            var item = new FileWorkItem { Index = plan.Index + 1, FileType = plan.FileType, FileName = $"{plan.Index + 1:D8}.{plan.FileType}" };

            var afterEmail = emailEngine!.ApplyEmailChaos(item, input);
            var afterTiff = tiffEngine!.ApplyTiffChaos(item, afterEmail);

            if (plan.FileType == "eml")
            {
                Assert.False(input.Content.AsSpan().SequenceEqual(afterEmail.Content));
                Assert.Same(afterEmail, afterTiff);
            }
            else
            {
                Assert.Same(input, afterEmail);
                Assert.False(afterEmail.Content.AsSpan().SequenceEqual(afterTiff.Content));
            }
        }

        Assert.Equal(emlCount, emailEngine.Anomalies.Count);
        Assert.Equal(plans.Count - emlCount, tiffEngine.Anomalies.Count);
        Assert.All(emailEngine.Anomalies, anomaly => Assert.Equal("mime-boundary", anomaly.ErrorType));
        Assert.All(tiffEngine.Anomalies, anomaly => Assert.Equal("tiff-strip-offset", anomaly.ErrorType));
    }

    [Fact]
    public void BuildForStandardNativeEngines_WithSourceRecordsAndCombinedTypes_ApplyOnlyFamilyTypes()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 2,
                FileType = "eml",
                SourceFileTypes = new[] { "eml", "tiff" },
            },
            SourceRecords = new List<SourceRecord>
            {
                new() { RelativePath = "a.eml", FileType = "eml" },
                new() { RelativePath = "b.tiff", FileType = "tiff" },
            },
            Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "mime-boundary,tiff-strip-offset",
            },
            Metadata = new MetadataConfig { Seed = 42 },
        };

        var emailEngine = ChaosEngineBuilder.BuildForStandardEmail(request);
        var tiffEngine = ChaosEngineBuilder.BuildForStandardTiff(request);
        Assert.NotNull(emailEngine);
        Assert.NotNull(tiffEngine);
        AssertEnabledWorkItemTypes(emailEngine, "mime-boundary");
        AssertEnabledWorkItemTypes(tiffEngine, "tiff-strip-offset");

        var emlInput = MultipartEmlContent();
        var emlResult = emailEngine.ApplyEmailChaos(
            new FileWorkItem { Index = 1, FileType = "eml", FileName = "00000001.eml" }, emlInput);
        Assert.False(emlInput.Content.AsSpan().SequenceEqual(emlResult.Content));
        Assert.Equal("mime-boundary", Assert.Single(emailEngine.Anomalies).ErrorType);

        var tiffInput = TiffContent();
        var tiffResult = tiffEngine.ApplyTiffChaos(
            new FileWorkItem { Index = 2, FileType = "tiff", FileName = "00000002.tiff" }, tiffInput);
        Assert.False(tiffInput.Content.AsSpan().SequenceEqual(tiffResult.Content));
        Assert.Equal("tiff-strip-offset", Assert.Single(tiffEngine.Anomalies).ErrorType);
    }

    [Fact]
    public void BuildForProductionNativeEngines_WithSourceRecordsAndCombinedTypes_ApplyOnlyFamilyTypes()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileCount = 2,
                FileType = "eml",
                SourceFileTypes = new[] { "eml", "tiff" },
            },
            SourceRecords = new List<SourceRecord>
            {
                new() { RelativePath = "a.eml", FileType = "eml" },
                new() { RelativePath = "b.tiff", FileType = "tiff" },
            },
            Production = new ProductionConfig { ProductionSet = true },
            Bates = new BatesNumberConfig { Prefix = "SRC", Start = 1, Digits = 8 },
            Chaos = new ChaosConfig
            {
                ChaosMode = true,
                ChaosAmount = "100%",
                ChaosTypes = "mime-boundary,tiff-strip-offset",
            },
            Metadata = new MetadataConfig { Seed = 42 },
        };
        var plans = ProductionSetPlanner.Plan(request);

        var emailEngine = ChaosEngineBuilder.BuildForProductionEmail(request, plans);
        var tiffEngine = ChaosEngineBuilder.BuildForProductionTiff(request, plans);
        Assert.NotNull(emailEngine);
        Assert.NotNull(tiffEngine);
        AssertEnabledWorkItemTypes(emailEngine, "mime-boundary");
        AssertEnabledWorkItemTypes(tiffEngine, "tiff-strip-offset");

        var emlPlan = Assert.Single(plans, plan => plan.FileType == "eml");
        var tiffPlan = Assert.Single(plans, plan => plan.FileType == "tiff");

        var emlInput = MultipartEmlContent();
        var emlResult = emailEngine.ApplyEmailChaos(
            new FileWorkItem { Index = emlPlan.Index + 1, FileType = "eml", FileName = "00000001.eml" }, emlInput);
        Assert.False(emlInput.Content.AsSpan().SequenceEqual(emlResult.Content));
        Assert.Equal("mime-boundary", Assert.Single(emailEngine.Anomalies).ErrorType);

        var tiffInput = TiffContent();
        var tiffResult = tiffEngine.ApplyTiffChaos(
            new FileWorkItem { Index = tiffPlan.Index + 1, FileType = "tiff", FileName = "00000002.tiff" }, tiffInput);
        Assert.False(tiffInput.Content.AsSpan().SequenceEqual(tiffResult.Content));
        Assert.Equal("tiff-strip-offset", Assert.Single(tiffEngine.Anomalies).ErrorType);
    }

    private static void AssertEnabledWorkItemTypes(ChaosEngine engine, params string[] expected)
    {
        var enabledTypes = Assert.IsAssignableFrom<IEnumerable<string>>(GetPrivateField(engine, "enabledTypes"));
        Assert.Equal(expected.OrderBy(type => type), enabledTypes.OrderBy(type => type));
    }

    private static GeneratedFileContent TiffContent() => new()
    {
        Content = PlaceholderFiles.GetContent("tiff"),
    };

    private static GeneratedFileContent EmlContent() => new()
    {
        Content = Encoding.ASCII.GetBytes(
            "From: sender@example.com\r\n" +
            "To: recipient@example.com\r\n" +
            "Subject: Hello\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: text/plain; charset=us-ascii\r\n" +
            "\r\n" +
            "Body\r\n"),
    };

    // mime-boundary rewrites an existing multipart delimiter, so this fixture gives it a real boundary to mutate.
    private static GeneratedFileContent MultipartEmlContent() => new()
    {
        Content = Encoding.ASCII.GetBytes(
            "From: sender@example.com\r\n" +
            "To: recipient@example.com\r\n" +
            "Subject: Hello\r\n" +
            "MIME-Version: 1.0\r\n" +
            "Content-Type: multipart/mixed; boundary=\"----=_Boundary\"\r\n" +
            "\r\n" +
            "------=_Boundary\r\n" +
            "Content-Type: text/plain; charset=us-ascii\r\n" +
            "\r\n" +
            "Body\r\n" +
            "------=_Boundary--\r\n"),
    };
}
