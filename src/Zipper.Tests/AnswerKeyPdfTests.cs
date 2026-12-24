using System.IO.Compression;
using System.Text;
using Xunit;
using Zipper.AnswerKey;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class AnswerKeyPdfTests : TempDirectoryTestBase
{
    [Fact]
    public async Task AnswerKeyPdf_EveryDocumentHasUniqueText()
    {
        var generated = await GeneratePdfAsync("unique", duplicateRate: 0);
        var texts = generated.Entries
            .Where(entry => entry.Key.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .Select(entry => Encoding.UTF8.GetString(entry.Value))
            .ToList();
        Assert.Equal(12, texts.Count);
        Assert.Equal(texts.Count, texts.Distinct(StringComparer.Ordinal).Count());
        Assert.All(texts, text => Assert.Contains("DOC", text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnswerKeyPdf_CopiesAreByteIdentical()
    {
        var generated = await GeneratePdfAsync("copies", duplicateRate: 20);
        using var document = System.Text.Json.JsonDocument.Parse(generated.AnswerKeyJson);
        foreach (var group in document.RootElement.GetProperty("duplicateGroups").EnumerateArray())
        {
            Assert.Equal("DOC", group.GetProperty("original").GetString()![..3]);
            var originalName = generated.Entries.Keys.Single(name =>
                name.EndsWith(group.GetProperty("original").GetString()![3..] + ".pdf", StringComparison.Ordinal));
            foreach (var copy in group.GetProperty("copies").EnumerateArray())
            {
                Assert.Equal("ExactCopy", copy.GetProperty("kind").GetString());
                var copyName = generated.Entries.Keys.Single(name =>
                    name.EndsWith(copy.GetProperty("id").GetString()![3..] + ".pdf", StringComparison.Ordinal));
                Assert.True(
                    generated.Entries[originalName].AsSpan().SequenceEqual(generated.Entries[copyName]),
                    $"{copyName} is not byte-identical to {originalName}.");
            }
        }
    }

    [Fact]
    public async Task AnswerKeyPdf_DefaultOutputUnchanged()
    {
        var output = Path.Combine(this.TempDir, "default-pdf");
        Directory.CreateDirectory(output);
        var result = await new ParallelFileGenerator().GenerateFilesAsync(new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = output,
                FileCount = 5,
                FileType = "pdf",
                Folders = 1,
                Concurrency = 1,
                WithText = true,
            },
            Metadata = new MetadataConfig { Seed = 42 },
        });

        Assert.False(File.Exists(AnswerKeyWriter.PathForArchive(result.ZipFilePath)));
        using var archive = ZipFile.OpenRead(result.ZipFilePath);
        foreach (var entry in archive.Entries.Where(e => e.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            Assert.Equal(PlaceholderFiles.GetContent("pdf"), memory.ToArray());
        }
    }

    private async Task<(Dictionary<string, byte[]> Entries, string AnswerKeyJson)> GeneratePdfAsync(
        string name,
        int duplicateRate)
    {
        var output = Path.Combine(this.TempDir, name);
        Directory.CreateDirectory(output);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = output,
                FileCount = 12,
                FileType = "pdf",
                Folders = 1,
                Concurrency = 1,
                WithText = true,
            },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = true,
                DuplicateRate = duplicateRate,
            },
        };

        var mode = new StandardMode((req, ct) => new ParallelFileGenerator().GenerateFilesAsync(req, ct));
        await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        var zipPath = Directory.GetFiles(output, "*.zip").Single();
        var answerPath = Directory.GetFiles(output, "*_answer_key.json").Single();
        using var archive = ZipFile.OpenRead(zipPath);
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            entries[entry.FullName.Replace('\\', '/')] = memory.ToArray();
        }

        return (entries, File.ReadAllText(answerPath));
    }
}
