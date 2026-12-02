using Xunit;
using Zipper.Config;
using Zipper.Emails;
using Zipper.LoadFiles;

namespace Zipper.Tests.LoadFiles;

public class ThreadMetadataColumnTests
{
    [Fact]
    public void DatStandardComposer_WithoutThreading_OmitsThreadColumns()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 2 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = false },
        };

        var composer = new DatComposer(request, WriterMode.Standard);
        var headers = composer.HeaderColumns;

        Assert.DoesNotContain("Thread ID", headers);
        Assert.DoesNotContain("Inclusive", headers);
        Assert.DoesNotContain("Thread Parent", headers);
    }

    [Fact]
    public void DatStandardComposer_WithThreading_IncludesThreadColumnsAndValues()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 3 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };

        var composer = new DatComposer(request, WriterMode.Standard);
        var headers = composer.HeaderColumns;

        Assert.Contains("Thread ID", headers);
        Assert.Contains("Inclusive", headers);
        Assert.Contains("Thread Parent", headers);

        int threadIdIdx = headers.ToList().IndexOf("Thread ID");
        int inclusiveIdx = headers.ToList().IndexOf("Inclusive");
        int threadParentIdx = headers.ToList().IndexOf("Thread Parent");

        var plan = EmailThreadPlan.GetOrCreate(request);
        var files = new List<FileData>();
        for (long i = 1; i <= 3; i++)
        {
            var node = plan.GetNode(i);
            files.Add(new FileData
            {
                WorkItem = new FileWorkItem { Index = i, FileName = $"{i:D8}.eml", FilePathInZip = $"NATIVES/{i:D8}.eml" },
                Email = plan.CreateEmail(node),
            });
        }

        var records = composer.Compose(files).ToList();
        Assert.Equal(3, records.Count);

        var firstRecord = records[0];
        Assert.Equal("DOC00000001", firstRecord.Values[threadIdIdx]);
        Assert.Equal(string.Empty, firstRecord.Values[threadParentIdx]);
        Assert.Contains(firstRecord.Values[inclusiveIdx], new[] { "Y", "N" });
    }

    [Fact]
    public void DatStandardComposer_WithThreadingAndFamilies_ChildAttachmentRowsHaveEmptyThreadFields()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true, WithFamilies = true },
            LoadFile = new LoadFileConfig { AttachmentRate = 100 },
        };

        var composer = new DatComposer(request, WriterMode.Standard);
        var headers = composer.HeaderColumns;

        int threadIdIdx = headers.ToList().IndexOf("Thread ID");
        int inclusiveIdx = headers.ToList().IndexOf("Inclusive");
        int threadParentIdx = headers.ToList().IndexOf("Thread Parent");

        var plan = EmailThreadPlan.GetOrCreate(request);
        var node = plan.GetNode(1);
        var email = plan.CreateEmail(node);

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileName = "00000001.eml", FilePathInZip = "NATIVES/00000001.eml" },
                Attachment = ("attachment.pdf", new byte[] { 1, 2, 3 }),
                AttachmentLength = 3,
                Email = email,
            }
        };

        var records = composer.Compose(files).ToList();
        Assert.Equal(2, records.Count);

        var parentRecord = records[0];
        Assert.Equal("DOC00000001", parentRecord.Values[threadIdIdx]);

        var childRecord = records[1];
        Assert.Equal(string.Empty, childRecord.Values[threadIdIdx]);
        Assert.Equal(string.Empty, childRecord.Values[inclusiveIdx]);
        Assert.Equal(string.Empty, childRecord.Values[threadParentIdx]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DatComposer_WithThreadingFamiliesAndNullEmail_LeavesChildThreadFieldsEmpty(bool isProductionSet)
    {
        var mode = isProductionSet ? WriterMode.ProductionSet : WriterMode.Standard;
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true, WithFamilies = true },
            Bates = isProductionSet ? new BatesNumberConfig { Prefix = "PROD", Start = 1 } : null,
            LoadFile = new LoadFileConfig { AttachmentRate = 100 },
        };

        var composer = new DatComposer(request, mode);
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("Thread ID");
        int inclusiveIdx = headers.IndexOf("Inclusive");
        int threadParentIdx = headers.IndexOf("Thread Parent");

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = 1,
                    FileName = "00000001.eml",
                    FilePathInZip = "NATIVES/00000001.eml",
                    BatesNumberOverride = isProductionSet ? "PROD00000001" : null,
                },
                Attachment = ("attachment.pdf", new byte[] { 1, 2, 3 }),
                AttachmentLength = 3,
                Email = null,
            },
        };

        var records = composer.Compose(files).ToList();
        Assert.Equal(2, records.Count);

        var parentRecord = records[0];
        var expectedThreadId = isProductionSet ? "PROD00000001" : "DOC00000001";
        Assert.Equal(expectedThreadId, parentRecord.Values[threadIdIdx]);

        var childRecord = records[1];
        Assert.Equal(string.Empty, childRecord.Values[threadIdIdx]);
        Assert.Equal(string.Empty, childRecord.Values[inclusiveIdx]);
        Assert.Equal(string.Empty, childRecord.Values[threadParentIdx]);
    }

    [Fact]
    public void CsvComposer_WithThreading_EmitsUppercaseHeaders()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };

        var composer = new CsvComposer(request);
        var headers = composer.HeaderColumns;

        Assert.Contains("THREAD ID", headers);
        Assert.Contains("INCLUSIVE", headers);
        Assert.Contains("THREAD PARENT", headers);
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("concordance")]
    public void StandardRowComposer_WithThreadingAndSyntheticEmailRows_PopulatesThreadMetadata(string format)
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 20 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };
        ILoadFileComposer composer = format == "csv"
            ? new CsvComposer(request)
            : new ConcordanceComposer(request);
        var files = Enumerable.Range(1, 20)
            .Select(index => new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = index,
                    FileType = "eml",
                    FilePathInZip = $"folder/{index:D8}.eml",
                },
            })
            .ToList();
        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns;
        int threadIdIdx = headers.ToList().IndexOf(format == "csv" ? "THREAD ID" : "THREAD_ID");
        int inclusiveIdx = headers.ToList().IndexOf("INCLUSIVE");
        int threadParentIdx = headers.ToList().IndexOf(format == "csv" ? "THREAD PARENT" : "THREAD_PARENT");

        Assert.Equal(20, records.Count);
        Assert.All(records, record => Assert.NotEmpty(record.Values[threadIdIdx]));
        Assert.Equal(string.Empty, records[0].Values[threadParentIdx]);
        Assert.Contains(records, record => !string.IsNullOrEmpty(record.Values[threadParentIdx]));
        Assert.All(records, record => Assert.Contains(record.Values[inclusiveIdx], new[] { "Y", "N" }));
    }

    [Fact]
    public void ConcordanceComposer_WithThreading_EmitsConcordanceHeaders()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };

        var composer = new ConcordanceComposer(request);
        var headers = composer.HeaderColumns;

        Assert.Contains("THREAD_ID", headers);
        Assert.Contains("INCLUSIVE", headers);
        Assert.Contains("THREAD_PARENT", headers);
    }

    [Fact]
    public void DatStandardComposer_WithThreadingAndSourceEmailRows_PopulatesOnlyEmailMetadata()
    {
        var request = CreateMixedSourceRequest();
        var composer = new DatComposer(request, WriterMode.Standard);
        var records = composer.Compose(BuildMixedSourceFileData(request)).ToList();
        var headers = composer.HeaderColumns;
        int threadIdIdx = headers.ToList().IndexOf("Thread ID");

        Assert.NotEmpty(records[0].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[1].Values[threadIdIdx]);
        Assert.NotEmpty(records[2].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[3].Values[threadIdIdx]);
    }

    [Fact]
    public void StandardRowComposer_WithThreadingAndSourceEmailRows_PopulatesOnlyEmailMetadata()
    {
        var request = CreateMixedSourceRequest();
        var composer = new CsvComposer(request);
        var records = composer.Compose(BuildMixedSourceFileData(request)).ToList();
        var headers = composer.HeaderColumns;
        int threadIdIdx = headers.ToList().IndexOf("THREAD ID");

        Assert.NotEmpty(records[0].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[1].Values[threadIdIdx]);
        Assert.NotEmpty(records[2].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[3].Values[threadIdIdx]);
    }

    [Fact]
    public void DatLoadfileOnlyComposer_WithThreading_EmitsThreadColumns()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 3 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
            LoadfileOnly = true,
        };

        var composer = new DatComposer(request, WriterMode.LoadfileOnly);
        var headers = composer.HeaderColumns;

        Assert.Contains("Thread ID", headers);
        Assert.Contains("Inclusive", headers);
        Assert.Contains("Thread Parent", headers);

        var records = composer.Compose(Array.Empty<FileData>()).ToList();
        Assert.Equal(3, records.Count);
        int threadIdIdx = headers.ToList().IndexOf("Thread ID");
        Assert.Equal("DOC00000001", records[0].Values[threadIdIdx]);
    }

    [Fact]
    public void DatLoadfileOnlyComposer_WithThreadingWithoutEml_LeavesThreadValuesEmpty()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "pdf", FileCount = 2 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
            LoadfileOnly = true,
        };

        var composer = new DatComposer(request, WriterMode.LoadfileOnly);
        var headers = composer.HeaderColumns;
        var records = composer.Compose(Array.Empty<FileData>()).ToList();

        foreach (string column in new[] { "Thread ID", "Inclusive", "Thread Parent" })
        {
            int columnIndex = headers.ToList().IndexOf(column);
            Assert.All(records, record => Assert.Equal(string.Empty, record.Values[columnIndex]));
        }
    }

    [Fact]
    public void DatProductionComposer_WithThreading_EmitsThreadColumns()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
            Production = new ProductionConfig { ProductionSet = true },
        };

        var composer = new DatComposer(request, WriterMode.ProductionSet);
        var headers = composer.HeaderColumns;

        Assert.Contains("Thread ID", headers);
        Assert.Contains("Inclusive", headers);
        Assert.Contains("Thread Parent", headers);
    }

    [Fact]
    public void DatProductionComposer_WithThreadingAndNullEmailObject_FallsBackToThreadPlan()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 2 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
            Production = new ProductionConfig { ProductionSet = true },
        };

        var composer = new DatComposer(request, WriterMode.ProductionSet);
        var files = new[]
        {
            new FileData { WorkItem = new FileWorkItem { Index = 1, FileName = "00000001.eml" }, Email = null },
            new FileData { WorkItem = new FileWorkItem { Index = 2, FileName = "00000002.eml" }, Email = null },
        };

        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("Thread ID");
        int inclusiveIdx = headers.IndexOf("Inclusive");

        Assert.NotEmpty(records[0].Values[threadIdIdx]);
        Assert.Contains(records[0].Values[inclusiveIdx], new[] { "Y", "N" });
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(2, "DOC00000001")]
    public void DatProductionComposer_WithPartialThreadMetadataMatchingPlan_FillsMissingFieldsFromPlan(
        int index, string expectedParent)
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 2 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
            Production = new ProductionConfig { ProductionSet = true },
        };

        var planNode = EmailThreadPlan.GetOrCreate(request).GetNode(index);
        var composer = new DatComposer(request, WriterMode.ProductionSet);
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = index, FileName = $"{index:D8}.eml" },
                Email = new Email
                {
                    To = "to@example.com",
                    From = "from@example.com",
                    Subject = "Test",
                    SentDate = DateTime.UtcNow,
                    ThreadId = planNode.ThreadDocId, // Matches plan
                    IsInclusive = null, // Missing
                    ThreadParentId = null, // Missing
                },
            },
        };

        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("Thread ID");
        int inclusiveIdx = headers.IndexOf("Inclusive");
        int parentIdx = headers.IndexOf("Thread Parent");

        Assert.Equal(planNode.ThreadDocId, records[0].Values[threadIdIdx]);
        Assert.Equal(planNode.IsInclusive ? "Y" : "N", records[0].Values[inclusiveIdx]);
        Assert.Equal(expectedParent, records[0].Values[parentIdx]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("EXPLICIT_PARENT")]
    public void DatProductionComposer_WithPartialThreadMetadataMismatchedPlan_DoesNotUseMismatchedNode(string? explicitParent)
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
            Production = new ProductionConfig { ProductionSet = true },
        };

        var composer = new DatComposer(request, WriterMode.ProductionSet);
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileName = "00000001.eml" },
                Email = new Email
                {
                    To = "to@example.com",
                    From = "from@example.com",
                    Subject = "Test",
                    SentDate = DateTime.UtcNow,
                    ThreadId = "MISMATCHED_THREAD_ID", // Does NOT match plan
                    IsInclusive = null,
                    ThreadParentId = explicitParent,
                },
            },
        };

        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("Thread ID");
        int inclusiveIdx = headers.IndexOf("Inclusive");
        int parentIdx = headers.IndexOf("Thread Parent");

        Assert.Equal("MISMATCHED_THREAD_ID", records[0].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[0].Values[inclusiveIdx]);
        Assert.Equal(explicitParent ?? string.Empty, records[0].Values[parentIdx]);
    }

    [Fact]
    public void DatStandardComposer_WithPartialThreadMetadataMatchingPlan_FillsMissingFieldsFromPlan()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };

        var planNode = EmailThreadPlan.GetOrCreate(request).GetNode(1);
        var composer = new DatComposer(request, WriterMode.Standard);
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileName = "00000001.eml", FilePathInZip = "NATIVES/00000001.eml" },
                Email = new Email
                {
                    To = "to@example.com",
                    From = "from@example.com",
                    Subject = "Test",
                    SentDate = DateTime.UtcNow,
                    ThreadId = planNode.ThreadDocId,
                    IsInclusive = null,
                    ThreadParentId = null,
                },
            },
        };

        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("Thread ID");
        int inclusiveIdx = headers.IndexOf("Inclusive");
        int parentIdx = headers.IndexOf("Thread Parent");

        Assert.Equal(planNode.ThreadDocId, records[0].Values[threadIdIdx]);
        Assert.Equal(planNode.IsInclusive ? "Y" : "N", records[0].Values[inclusiveIdx]);
        Assert.Equal(planNode.ThreadParentDocId, records[0].Values[parentIdx]);
    }

    [Fact]
    public void DatStandardComposer_WithPartialThreadMetadataMismatchedPlan_DoesNotUseMismatchedNode()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };

        var composer = new DatComposer(request, WriterMode.Standard);
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileName = "00000001.eml", FilePathInZip = "NATIVES/00000001.eml" },
                Email = new Email
                {
                    To = "to@example.com",
                    From = "from@example.com",
                    Subject = "Test",
                    SentDate = DateTime.UtcNow,
                    ThreadId = "MISMATCHED_THREAD_ID",
                    IsInclusive = null,
                    ThreadParentId = null,
                },
            },
        };

        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("Thread ID");
        int inclusiveIdx = headers.IndexOf("Inclusive");
        int parentIdx = headers.IndexOf("Thread Parent");

        Assert.Equal("MISMATCHED_THREAD_ID", records[0].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[0].Values[inclusiveIdx]);
        Assert.Equal(string.Empty, records[0].Values[parentIdx]);
    }

    [Fact]
    public void CsvComposer_WithPartialThreadMetadataMatchingPlan_FillsMissingFieldsFromPlan()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };

        var planNode = EmailThreadPlan.GetOrCreate(request).GetNode(1);
        var composer = new CsvComposer(request);
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileName = "00000001.eml", FilePathInZip = "folder/00000001.eml", FileType = "eml" },
                Email = new Email
                {
                    To = "to@example.com",
                    From = "from@example.com",
                    Subject = "Test",
                    SentDate = DateTime.UtcNow,
                    ThreadId = planNode.ThreadDocId,
                    IsInclusive = null,
                    ThreadParentId = null,
                },
            },
        };

        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("THREAD ID");
        int inclusiveIdx = headers.IndexOf("INCLUSIVE");
        int parentIdx = headers.IndexOf("THREAD PARENT");

        Assert.Equal(planNode.ThreadDocId, records[0].Values[threadIdIdx]);
        Assert.Equal(planNode.IsInclusive ? "Y" : "N", records[0].Values[inclusiveIdx]);
        Assert.Equal(planNode.ThreadParentDocId, records[0].Values[parentIdx]);
    }

    [Fact]
    public void CsvComposer_WithPartialThreadMetadataMismatchedPlan_DoesNotUseMismatchedNode()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
        };

        var composer = new CsvComposer(request);
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FileName = "00000001.eml", FilePathInZip = "folder/00000001.eml", FileType = "eml" },
                Email = new Email
                {
                    To = "to@example.com",
                    From = "from@example.com",
                    Subject = "Test",
                    SentDate = DateTime.UtcNow,
                    ThreadId = "MISMATCHED_THREAD_ID",
                    IsInclusive = null,
                    ThreadParentId = null,
                },
            },
        };

        var records = composer.Compose(files).ToList();
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("THREAD ID");
        int inclusiveIdx = headers.IndexOf("INCLUSIVE");
        int parentIdx = headers.IndexOf("THREAD PARENT");

        Assert.Equal("MISMATCHED_THREAD_ID", records[0].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[0].Values[inclusiveIdx]);
        Assert.Equal(string.Empty, records[0].Values[parentIdx]);
    }

    private static FileGenerationRequest CreateMixedSourceRequest()
    {
        var sourceRecords = new[]
        {
            new Zipper.SourceInput.SourceRecord { RelativePath = "one.eml", FileType = "eml" },
            new Zipper.SourceInput.SourceRecord { RelativePath = "two.pdf", FileType = "pdf" },
            new Zipper.SourceInput.SourceRecord { RelativePath = "three.eml", FileType = "eml" },
            new Zipper.SourceInput.SourceRecord { RelativePath = "four.pdf", FileType = "pdf" },
        };
        return new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "eml",
                FileCount = sourceRecords.Length,
                SourceFileTypes = ["eml", "pdf"],
            },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true },
            SourceRecords = sourceRecords,
        };
    }

    [Fact]
    public void DatProductionComposer_WithThreading_EmailIsInclusiveOverridesFallbackAndChildClearsThreadParent()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithThreading = true, WithFamilies = true },
            LoadFile = new LoadFileConfig { AttachmentRate = 100 },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 6 },
        };

        var fallbackNode = EmailThreadPlan.GetOrCreate(request).GetNode(1);
        bool explicitInclusive = !fallbackNode.IsInclusive;

        var composer = new DatComposer(request, WriterMode.ProductionSet);
        var headers = composer.HeaderColumns.ToList();
        int threadIdIdx = headers.IndexOf("Thread ID");
        int inclusiveIdx = headers.IndexOf("Inclusive");
        int threadParentIdx = headers.IndexOf("Thread Parent");

        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderName = "VOL001", FileName = "PROD000001.eml", FilePathInZip = "NATIVES/VOL001/PROD000001.eml", FileType = "eml" },
                Email = new Email
                {
                    To = "to@example.com",
                    From = "from@example.com",
                    Subject = "Thread override test",
                    SentDate = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    ThreadId = "THREAD_EXPLICIT",
                    IsInclusive = explicitInclusive,
                    ThreadParentId = "PARENT_EXPLICIT",
                },
                AttachmentMetadata = new[] { new FileAttachmentMetadata("report.pdf", 128) },
            },
        };

        var records = composer.Compose(files).ToList();
        Assert.Equal(2, records.Count);
        Assert.Equal("THREAD_EXPLICIT", records[0].Values[threadIdIdx]);
        Assert.Equal(explicitInclusive ? "Y" : "N", records[0].Values[inclusiveIdx]);
        Assert.Equal("PARENT_EXPLICIT", records[0].Values[threadParentIdx]);

        // Child attachment row must not inherit parent email threading metadata.
        Assert.Equal(string.Empty, records[1].Values[threadIdIdx]);
        Assert.Equal(string.Empty, records[1].Values[inclusiveIdx]);
        Assert.Equal(string.Empty, records[1].Values[threadParentIdx]);
    }

    [Fact]
    public void DatStandardComposer_WithBatesAndAttachments_UsesDocIdBasedControlNumberForChild()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "eml", FileCount = 1 },
            Metadata = new MetadataConfig { Seed = 42, WithFamilies = true },
            LoadFile = new LoadFileConfig { AttachmentRate = 100 },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 6 },
        };

        var composer = new DatComposer(request, WriterMode.Standard);
        var headers = composer.HeaderColumns.ToList();
        int controlIdx = headers.IndexOf("Control Number");
        int batesIdx = headers.IndexOf("Bates Number");

        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderName = "folder_001", FileName = "00000001.eml", FilePathInZip = "folder_001/00000001.eml", FileType = "eml" },
                AttachmentMetadata = new[] { new FileAttachmentMetadata("memo.pdf", 64) },
            },
        };

        var records = composer.Compose(files).ToList();
        Assert.Equal(2, records.Count);
        Assert.Equal(FamilyPlan.GetChildId("DOC00000001", 1), records[1].Values[controlIdx]);
        Assert.Equal(FamilyPlan.GetChildId("PROD000001", 1), records[1].Values[batesIdx]);
    }

    [Fact]
    public void DatStandardComposer_ComposeProfile_SeededRowRandomAndWorkItemPathsAreDeterministic()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileType = "pdf", FileCount = 2, WithText = true },
            Metadata = new MetadataConfig { Seed = 42, ColumnProfile = Zipper.Profiles.BuiltInProfiles.Standard },
        };

        var firstComposer = new DatComposer(request, WriterMode.LoadfileOnly);
        var secondComposer = new DatComposer(request, WriterMode.LoadfileOnly);
        var firstRecords = firstComposer.Compose(Array.Empty<FileData>()).ToList();
        var secondRecords = secondComposer.Compose(Array.Empty<FileData>()).ToList();

        Assert.Equal(2, firstRecords.Count);
        var headers = firstComposer.HeaderColumns.ToList();
        int fileSizeIdx = headers.IndexOf("FILESIZE");
        int filePathIdx = headers.IndexOf("FILEPATH");
        int textPathIdx = headers.IndexOf("TEXTPATH");
        int fileNameIdx = headers.IndexOf("FILENAME");

        // Kills Seed.HasValue -> false and Seed.Value + 17 -> Seed.Value - 17 mutations.
        var expectedFirstFileSize = new Random(42 + 17).Next(1024, 10_485_760).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expectedFirstFileSize, firstRecords[0].Values[fileSizeIdx]);
        Assert.Equal(firstRecords[0].Values[fileSizeIdx], secondRecords[0].Values[fileSizeIdx]);

        // Kills FolderName and FileName string-emptying mutations.
        Assert.Equal("NATIVES/001/DOC00000001.pdf", firstRecords[0].Values[filePathIdx]);
        Assert.Equal("NATIVES/001/DOC00000001.txt", firstRecords[0].Values[textPathIdx]);
        Assert.Equal("DOC00000001.pdf", firstRecords[0].Values[fileNameIdx]);
        Assert.Equal("NATIVES/002/DOC00000002.pdf", firstRecords[1].Values[filePathIdx]);
    }

    private static List<FileData> BuildMixedSourceFileData(FileGenerationRequest request)
    {
        return request.SourceRecords!
            .Select((sourceRecord, index) => new FileData
            {
                WorkItem = sourceRecord.ToWorkItem(index + 1),
            })
            .ToList();
    }
}
