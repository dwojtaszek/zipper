using System.Text.Json;
using Xunit;
using Zipper.AnswerKey;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class AnswerKeyCollectionMetadataTests : TempDirectoryTestBase
{
    private const char DatCol = '\u0014';

    [Fact]
    public void AnswerKey_ReusedRequest_RefreshesGroupsAfterRateAndSelectionChanges()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { FileCount = 100, FileType = "eml" },
            Metadata = new MetadataConfig { Seed = 42, AnswerKey = true, DuplicateRate = 100 },
        };
        Assert.NotEmpty(AnswerKeyDedupe.GroupId(request, 1));
        request.Metadata = request.Metadata with { AnswerKey = false };
        Assert.Empty(AnswerKeyDedupe.GroupId(request, 1));
        request.Metadata = request.Metadata with { AnswerKey = true, Seed = null };
        Assert.Empty(AnswerKeyDedupe.GroupId(request, 1));
        request.Metadata = request.Metadata with { Seed = 42, DuplicateRate = 0 };
        Assert.Empty(AnswerKeyDedupe.GroupId(request, 1));
        request.Metadata = request.Metadata with { DuplicateRate = 100 };
        request.Output = request.Output with { RecordIndexes = [1] };
        Assert.Empty(AnswerKeyDedupe.GroupId(request, 1));
        request.Output = request.Output with { RecordIndexes = [1, 2] };
        Parallel.For(0, 32, i => Assert.NotEmpty(AnswerKeyDedupe.GroupId(request, (i % 2) + 1)));
    }

    [Fact]
    public async Task AnswerKey_CollectionMetadata_TrueGroupIds()
    {
        var generated = await GenerateAsync("groups", answerKey: true);
        using var document = JsonDocument.Parse(generated.AnswerKeyJson);
        var rows = ParseDat(generated.Dat);
        foreach (var group in document.RootElement.GetProperty("duplicateGroups").EnumerateArray())
        {
            string original = group.GetProperty("original").GetString()!;
            var members = group.GetProperty("copies").EnumerateArray()
                .Select(copy => copy.GetProperty("id").GetString()!)
                .Append(original)
                .ToList();
            foreach (var member in members)
            {
                Assert.Equal(original, rows[member].DedupeGroupId);
            }
        }
    }

    [Fact]
    public async Task AnswerKey_CollectionMetadata_BlankForUnique()
    {
        var generated = await GenerateAsync("unique", answerKey: true);
        using var document = JsonDocument.Parse(generated.AnswerKeyJson);
        var grouped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in document.RootElement.GetProperty("duplicateGroups").EnumerateArray())
        {
            grouped.Add(group.GetProperty("original").GetString()!);
            foreach (var copy in group.GetProperty("copies").EnumerateArray())
            {
                grouped.Add(copy.GetProperty("id").GetString()!);
            }
        }

        var rows = ParseDat(generated.Dat);
        Assert.Contains(rows.Values, row => string.IsNullOrEmpty(row.DedupeGroupId));
        foreach (var (controlNumber, row) in rows)
        {
            if (grouped.Contains(controlNumber))
            {
                Assert.False(string.IsNullOrEmpty(row.DedupeGroupId), controlNumber);
            }
            else
            {
                Assert.Equal(string.Empty, row.DedupeGroupId);
            }
        }
    }

    [Fact]
    public async Task AnswerKey_CollectionMetadata_DefaultRandomUnchanged()
    {
        var baseline = await GenerateAsync("baseline", answerKey: false);
        var answerKey = await GenerateAsync("answer-key", answerKey: true);
        var baselineRows = ParseDat(baseline.Dat);
        var answerRows = ParseDat(answerKey.Dat);
        Assert.Equal(baselineRows.Keys.Order(StringComparer.Ordinal), answerRows.Keys.Order(StringComparer.Ordinal));
        foreach (var (controlNumber, baselineRow) in baselineRows)
        {
            var answerRow = answerRows[controlNumber];
            Assert.Equal(baselineRow.DataSource, answerRow.DataSource);
            Assert.Equal(baselineRow.CollectionDate, answerRow.CollectionDate);
            Assert.Equal(baselineRow.DeNisted, answerRow.DeNisted);
            Assert.Equal(baselineRow.ProcessingStatus, answerRow.ProcessingStatus);
            Assert.StartsWith("GRP", baselineRow.DedupeGroupId, StringComparison.Ordinal);
            Assert.DoesNotContain("GRP", answerRow.DedupeGroupId, StringComparison.Ordinal);
        }
    }

    private async Task<(string Dat, string AnswerKeyJson)> GenerateAsync(string name, bool answerKey)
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
            },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = answerKey,
                DuplicateRate = answerKey ? 20 : 0,
                WithCollectionMetadata = true,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = 30 },
        };

        var mode = new StandardMode((req, ct) => new ParallelFileGenerator().GenerateFilesAsync(req, ct));
        await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        var datPath = Directory.GetFiles(output, "*.dat").Single();
        var answerPath = Directory.GetFiles(output, "*_answer_key.json");
        return (
            File.ReadAllText(datPath),
            answerKey ? File.ReadAllText(answerPath.Single()) : "{}");
    }

    private static Dictionary<string, DatCollectionRow> ParseDat(string dat)
    {
        var lines = dat.Split(["\r\n", "\n"], StringSplitOptions.None)
            .Where(line => line.Length > 0)
            .ToArray();
        var header = lines[0].Split(DatCol).Select(Unquote).ToArray();
        int control = IndexOf(header, "Control Number");
        int group = IndexOf(header, "Dedupe Group ID");
        int source = IndexOf(header, "Data Source");
        int date = IndexOf(header, "Collection Date");
        int nisted = IndexOf(header, "De-Nisted");
        int status = IndexOf(header, "Processing Status");
        var rows = new Dictionary<string, DatCollectionRow>(StringComparer.Ordinal);
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split(DatCol).Select(Unquote).ToArray();
            rows[cells[control]] = new DatCollectionRow(
                cells[source],
                cells[date],
                cells[nisted],
                cells[group],
                cells[status]);
        }

        return rows;
    }

    private static string Unquote(string cell) => cell.Trim('\u00fe');

    private static int IndexOf(string[] header, string name)
    {
        int index = Array.FindIndex(header, column => string.Equals(column, name, StringComparison.Ordinal));
        Assert.True(index >= 0, $"Missing column {name}");
        return index;
    }

    private sealed record DatCollectionRow(
        string DataSource,
        string CollectionDate,
        string DeNisted,
        string DedupeGroupId,
        string ProcessingStatus);
}
