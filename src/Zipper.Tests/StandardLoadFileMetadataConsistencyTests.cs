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
