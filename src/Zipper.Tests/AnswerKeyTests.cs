using System.IO.Compression;
using System.Text.Json;
using Xunit;
using Zipper.AnswerKey;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class AnswerKeyTests : TempDirectoryTestBase
{
    [Fact]
    public async Task AnswerKey_CancelledPublication_PreservesPriorKeyAndAllowsRetry()
    {
        string path = Path.Combine(this.TempDir, "answer.json");
        var plan = AnswerKeyPlanner.Create(42, 100, 20);
        await File.WriteAllTextAsync(path, "previous");
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AnswerKeyWriter.WriteAsync(path, plan, _ =>
            {
                cancellation.Cancel();
                return false;
            }, cancellation.Token));
        Assert.Equal("previous", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(this.TempDir));
        await AnswerKeyWriter.WriteAsync(path, plan, null, CancellationToken.None);
        using var key = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(100, key.RootElement.GetProperty("documents").GetInt32());
        Assert.Single(Directory.GetFiles(this.TempDir));
    }

    [Fact]
    public async Task AnswerKey_FailedRename_RemovesStagingFileAndAllowsRetry()
    {
        string path = Path.Combine(this.TempDir, "blocked.json");
        Directory.CreateDirectory(path);
        var plan = AnswerKeyPlanner.Create(42, 7, 0);
        var expected = OperatingSystem.IsWindows() ? typeof(UnauthorizedAccessException) : typeof(IOException);
        await Assert.ThrowsAsync(expected, () => AnswerKeyWriter.WriteAsync(path, plan, null, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(this.TempDir));
        Directory.Delete(path);
        await AnswerKeyWriter.WriteAsync(path, plan, null, CancellationToken.None);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task AnswerKey_SameSeed_ProducesIdenticalArchive()
    {
        var first = await GenerateAsync("run-a", recordIndexes: null);
        var second = await GenerateAsync("run-b", recordIndexes: null);

        Assert.Equal(first.Entries.Keys.Order(StringComparer.Ordinal), second.Entries.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, bytes) in first.Entries)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(second.Entries[name]), $"{name} differs across same-seed runs.");
        }

        Assert.Equal(first.AnswerKeyJson, second.AnswerKeyJson);
    }

    [Fact]
    public async Task AnswerKey_RecordIndexes_ReplayMatchesFullRun()
    {
        long[] indexes = [9, 25, 30, 42, 77];
        var full = await GenerateAsync("full", recordIndexes: null);
        var replay = await GenerateAsync("replay", indexes);

        var expectedNames = full.Entries.Keys
            .Where(name => indexes.Any(index => Path.GetFileName(name).StartsWith(index.ToString("D8", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(expectedNames);

        foreach (var name in expectedNames)
        {
            Assert.True(replay.Entries.ContainsKey(name), $"Replay is missing {name}.");
            Assert.True(full.Entries[name].AsSpan().SequenceEqual(replay.Entries[name]), $"{name} differs from the full run.");
        }
    }

    [Fact]
    public async Task AnswerKey_LeavesDefaultOutputUnchanged()
    {
        var output = Path.Combine(this.TempDir, "default");
        Directory.CreateDirectory(output);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = output,
                FileCount = 12,
                FileType = "eml",
                Folders = 1,
                Concurrency = 1,
                WithText = true,
            },
            Metadata = new MetadataConfig { Seed = 42 },
            LoadFile = new LoadFileConfig { AttachmentRate = 30 },
        };
        var mode = new StandardMode((req, ct) => new ParallelFileGenerator().GenerateFilesAsync(req, ct));
        await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));
        string zip = Assert.Single(Directory.GetFiles(output, "*.zip"));
        Assert.False(File.Exists(AnswerKeyWriter.PathForArchive(zip)));
        using var archive = ZipFile.OpenRead(zip);
        var textEntries = archive.Entries.Where(entry => entry.FullName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(textEntries);
        foreach (var entry in textEntries)
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var expected = entry.FullName.Contains("_attachment", StringComparison.OrdinalIgnoreCase)
                ? PlaceholderFiles.ExtractedText
                : PlaceholderFiles.EmlExtractedText;
            Assert.True(expected.AsSpan().SequenceEqual(memory.ToArray()), $"{entry.FullName} left the static payload path.");
        }
    }

    [Fact]
    public async Task AnswerKey_WritesSchemaVersionOneSidecar()
    {
        var generated = await GenerateAsync("sidecar", recordIndexes: null);
        using var document = JsonDocument.Parse(generated.AnswerKeyJson);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(42, root.GetProperty("seed").GetInt32());
        Assert.Equal(AnswerKeyPlanner.DuplicateRule, root.GetProperty("duplicateRule").GetString());
        Assert.Equal(80, root.GetProperty("documents").GetInt64());
        Assert.True(root.GetProperty("duplicateGroups").GetArrayLength() > 0);
        Assert.Equal(6, root.GetProperty("nearMisses").GetArrayLength());
        Assert.Equal(2, root.GetProperty("searchTerms").GetArrayLength());
    }

    [Fact]
    public async Task AnswerKey_NoAttachments_NearMissHasSeparateText()
    {
        var (entries, _) = await GenerateAsync("no-attachments", null, attachmentRate: 0);
        var native = Assert.Single(entries.Keys, name => name.EndsWith("_nearmiss.text", StringComparison.Ordinal));
        Assert.Contains(Path.ChangeExtension(native, ".txt"), entries.Keys);
    }

    private async Task<(Dictionary<string, byte[]> Entries, string AnswerKeyJson)> GenerateAsync(
        string name,
        IReadOnlyList<long>? recordIndexes,
        int attachmentRate = 30)
    {
        var output = Path.Combine(this.TempDir, name);
        Directory.CreateDirectory(output);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = output,
                FileCount = 80,
                FileType = "eml",
                Folders = 1,
                Concurrency = 1,
                WithText = true,
                RecordIndexes = recordIndexes,
            },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = true,
                DuplicateRate = 20,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = attachmentRate },
        };

        var mode = new StandardMode((req, ct) => new ParallelFileGenerator().GenerateFilesAsync(req, ct));
        await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        var zipPath = Directory.GetFiles(output, "*.zip").Single();
        var answerPath = Directory.GetFiles(output, "*_answer_key.json").Single();
        return (ReadZipEntries(zipPath), File.ReadAllText(answerPath));
    }

    private static Dictionary<string, byte[]> ReadZipEntries(string zipPath)
    {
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

        return entries;
    }
}
