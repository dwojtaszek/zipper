using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;

namespace Zipper.Tests;

public sealed class StandardLoadFileMetadataConsistencyTests
{
    [Fact]
    public void DatCsvAndConcordance_ShareIdenticalCollectionMetadataPerControlNumber()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                FileType = "pdf",
                FileCount = 3,
                Folders = 1,
            },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                WithCollectionMetadata = true,
            },
            LoadFile = new LoadFileConfig
            {
                Formats = [LoadFileFormat.Dat, LoadFileFormat.Csv, LoadFileFormat.Concordance],
            },
        };

        var files = Enumerable.Range(1, 3)
            .Select(i => new FileData
            {
                WorkItem = new FileWorkItem { Index = i, FileName = $"doc{i}.pdf", FilePathInZip = $"001/doc{i}.pdf" },
                Data = "%PDF-1.4"u8.ToArray(),
            })
            .ToList();

        var datRows = new DatComposer(request, WriterMode.Standard).Compose(files).ToList();
        var csvRows = new CsvComposer(request).Compose(files).ToList();
        var concRows = new ConcordanceComposer(request).Compose(files).ToList();

        Assert.Equal(3, datRows.Count);
        Assert.Equal(3, csvRows.Count);
        Assert.Equal(3, concRows.Count);

        string[] sharedKeys = ["DATA_SOURCE", "COLLECTION_DATE", "DENISTED", "DEDUPE_GROUP_ID", "PROCESSING_STATUS"];
        for (int i = 0; i < 3; i++)
        {
            foreach (var key in sharedKeys)
            {
                string datVal = GetCol(datRows[i], key);
                string csvVal = GetCol(csvRows[i], key);
                string concVal = GetCol(concRows[i], key);
                Assert.Equal(datVal, csvVal);
                Assert.Equal(datVal, concVal);
            }
        }
    }

    private sealed class FixedClock(DateTimeOffset utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utc;
    }

    [Theory]
    [InlineData(42)]
    [InlineData(null)]
    public void CollectionDates_RespectUtcWindowAndSeededReplay(int? seed)
    {
        const int count = 1024;
        var files = Enumerable.Range(1, count).Select(i => new FileData
        {
            WorkItem = new FileWorkItem { Index = i, FileName = $"doc{i}.pdf", FilePathInZip = $"001/doc{i}.pdf" },
            Data = "%PDF"u8.ToArray(),
        }).ToList();
        List<DateOnly>? replay = null;
        foreach (var day in new[] { new DateOnly(2024, 3, 1), new DateOnly(2031, 1, 2) })
        {
            var request = new FileGenerationRequest
            {
                Clock = new FixedClock(new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))),
                Output = new OutputConfig { FileType = "pdf", FileCount = count, Folders = 1 },
                Metadata = new MetadataConfig { Seed = seed, WithCollectionMetadata = true },
            };
            var reference = seed.HasValue ? new DateOnly(2025, 1, 1) : day;
            ILoadFileComposer[] formats = [new DatComposer(request, WriterMode.Standard), new CsvComposer(request), new ConcordanceComposer(request)];
            foreach (var composer in formats)
            {
                var dates = composer.Compose(files).Select(row => DateOnly.ParseExact(
                    GetCol(row, "COLLECTION_DATE"), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToList();
                Assert.Equal(count, dates.Count);
                Assert.All(dates, date => Assert.InRange(date, reference.AddDays(-29), reference.AddDays(-1)));
                if (seed.HasValue)
                {
                    Assert.Contains(reference.AddDays(-29), dates);
                    Assert.Contains(reference.AddDays(-1), dates);
                    replay ??= dates;
                    Assert.Equal(replay, dates);
                }
            }
        }
    }

    private static string GetCol(LoadFileRecord row, string key)
    {
        for (int i = 0; i < row.Columns.Count; i++)
        {
            string normCol = row.Columns[i].Replace(" ", string.Empty).Replace("-", string.Empty).Replace("_", string.Empty);
            string normKey = key.Replace(" ", string.Empty).Replace("-", string.Empty).Replace("_", string.Empty);
            if (string.Equals(normCol, normKey, StringComparison.OrdinalIgnoreCase))
            {
                return row.Values[i];
            }
        }

        throw new InvalidOperationException($"Column '{key}' not found in [{string.Join(", ", row.Columns)}].");
    }
}
