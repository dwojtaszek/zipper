using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using Zipper.Config;
using Zipper.Emails;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class TimeZoneSpreadTests : TempDirectoryTestBase
{
    private const char DatCol = '\u0014';
    private const int SpreadCount = 24;
    private const int AnswerKeyCount = 80;
    private static readonly Regex DateHeaderPattern = new(
        @"^Date: (.+)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    [Fact]
    public async Task TimeZoneSpread_TwelveOffsetsIncludingHalfAndQuarterHour()
    {
        var generated = await GenerateAsync("twelve", timeZoneSpread: true, count: SpreadCount);
        var offsets = new HashSet<string>(StringComparer.Ordinal);
        var table = TimeZoneSpread.Offsets.Select(TimeZoneSpread.FormatOffset).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, bytes) in generated.Entries)
        {
            if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var header = ParseDateHeader(bytes);
            string offset = TimeZoneSpread.FormatOffset(header.Offset);
            Assert.Contains(offset, table);
            offsets.Add(offset);

            long recordNumber = RecordNumberFromEntry(name);
            string datLocal = generated.DatSentDates[recordNumber];
            Assert.Equal(header.ToString(TimeZoneSpread.LoadFileFormat, CultureInfo.InvariantCulture), datLocal);
        }

        Assert.True(offsets.Count >= 12, $"Expected at least 12 offsets, found {offsets.Count}: {string.Join(", ", offsets.Order(StringComparer.Ordinal))}");
        Assert.True(
            offsets.Contains("+05:30") || offsets.Contains("-03:30"),
            "Expected a half-hour offset.");
        Assert.Contains("+05:45", offsets);
    }

    [Fact]
    public async Task TimeZoneSpread_DaylightSavingPair()
    {
        var generated = await GenerateAsync("dst", timeZoneSpread: true, count: SpreadCount);
        string before = TimeZoneSpread.NewYorkBeforeDst.ToString(TimeZoneSpread.Rfc5322Format, CultureInfo.InvariantCulture);
        string after = TimeZoneSpread.NewYorkAfterDst.ToString(TimeZoneSpread.Rfc5322Format, CultureInfo.InvariantCulture);
        var headers = generated.Entries
            .Where(entry => entry.Key.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
            .Select(entry => ParseDateHeaderText(entry.Value))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains(before, headers);
        Assert.Contains(after, headers);

        var beforeOffset = TimeZoneSpread.NewYorkBeforeDst.Offset;
        var afterOffset = TimeZoneSpread.NewYorkAfterDst.Offset;
        Assert.Equal(new TimeSpan(-5, 0, 0), beforeOffset);
        Assert.Equal(new TimeSpan(-4, 0, 0), afterOffset);
        Assert.True(TimeZoneSpread.NewYorkBeforeDst.UtcDateTime < new DateTime(2024, 3, 10, 7, 0, 0, DateTimeKind.Utc));
        Assert.True(TimeZoneSpread.NewYorkAfterDst.UtcDateTime > new DateTime(2024, 3, 10, 7, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task TimeZoneSpread_RecordIndexesReplayMatches()
    {
        long[] indexes = [1, 5, 12, 18, 24];
        var full = await GenerateAsync("full", timeZoneSpread: true, count: SpreadCount);
        var replay = await GenerateAsync("replay", timeZoneSpread: true, count: SpreadCount, recordIndexes: indexes);

        var expectedNames = full.Entries.Keys
            .Where(name => indexes.Any(index => Path.GetFileName(name).StartsWith(index.ToString("D8", CultureInfo.InvariantCulture), StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(expectedNames);

        foreach (var name in expectedNames)
        {
            Assert.True(replay.Entries.ContainsKey(name), $"Replay is missing {name}.");
            Assert.True(full.Entries[name].AsSpan().SequenceEqual(replay.Entries[name]), $"{name} differs from the full run.");
        }

        foreach (long index in indexes)
        {
            Assert.Equal(full.DatSentDates[index], replay.DatSentDates[index]);
        }
    }

    [Fact]
    public async Task TimeZoneSpread_DefaultUnchanged()
    {
        var first = await GenerateAsync("default-a", timeZoneSpread: false, count: SpreadCount);
        var second = await GenerateAsync("default-b", timeZoneSpread: false, count: SpreadCount);
        Assert.Equal(first.Entries.Keys.Order(StringComparer.Ordinal), second.Entries.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, bytes) in first.Entries)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(second.Entries[name]), $"{name} differs across same-seed default runs.");
        }

        foreach (var (name, bytes) in first.Entries)
        {
            if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var header = ParseDateHeader(bytes);
            Assert.Equal(TimeSpan.Zero, header.Offset);
            Assert.EndsWith("+00:00", ParseDateHeaderText(bytes), StringComparison.Ordinal);
        }

        var spread = await GenerateAsync("spread", timeZoneSpread: true, count: SpreadCount);
        Assert.Contains(
            spread.Entries,
            entry => entry.Key.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)
                && ParseDateHeader(entry.Value).Offset != TimeSpan.Zero);
    }

    [Fact]
    public async Task TimeZoneSpread_AnswerKeyGroupsUnchanged()
    {
        var baseline = await GenerateAsync(
            "ak-baseline",
            timeZoneSpread: false,
            count: AnswerKeyCount,
            answerKey: true,
            duplicateRate: 20);
        var spread = await GenerateAsync(
            "ak-spread",
            timeZoneSpread: true,
            count: AnswerKeyCount,
            answerKey: true,
            duplicateRate: 20);

        using var baselineDocument = JsonDocument.Parse(baseline.AnswerKeyJson);
        using var spreadDocument = JsonDocument.Parse(spread.AnswerKeyJson);
        Assert.Equal(
            baselineDocument.RootElement.GetProperty("duplicateGroups").GetRawText(),
            spreadDocument.RootElement.GetProperty("duplicateGroups").GetRawText());
        Assert.Equal(
            baselineDocument.RootElement.GetProperty("nearMisses").GetRawText(),
            spreadDocument.RootElement.GetProperty("nearMisses").GetRawText());

        foreach (var group in spreadDocument.RootElement.GetProperty("duplicateGroups").EnumerateArray())
        {
            string originalId = group.GetProperty("original").GetString()!;
            var originalDate = DateOf(spread.Entries, originalId);
            foreach (var copy in group.GetProperty("copies").EnumerateArray())
            {
                string copyId = copy.GetProperty("id").GetString()!;
                Assert.Equal(originalDate, DateOf(spread.Entries, copyId));
            }
        }

        int sentSecondCount = 0;
        foreach (var miss in spreadDocument.RootElement.GetProperty("nearMisses").EnumerateArray())
        {
            if (!string.Equals(miss.GetProperty("difference").GetString(), "SentSecond", StringComparison.Ordinal))
            {
                continue;
            }

            sentSecondCount++;
            var missDate = ParseDateHeader(BytesOf(spread.Entries, miss.GetProperty("id").GetString()!));
            var originalDate = ParseDateHeader(BytesOf(spread.Entries, miss.GetProperty("resembles").GetString()!));
            Assert.Equal(originalDate.Offset, missDate.Offset);
            Assert.Equal(originalDate.UtcDateTime.AddSeconds(1), missDate.UtcDateTime);
        }

        Assert.True(sentSecondCount > 0, "Expected a SentSecond near miss.");
    }

    private async Task<GeneratedRun> GenerateAsync(
        string name,
        bool timeZoneSpread,
        int count,
        IReadOnlyList<long>? recordIndexes = null,
        bool answerKey = false,
        int duplicateRate = 0)
    {
        var output = Path.Combine(this.TempDir, name);
        Directory.CreateDirectory(output);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = output,
                FileCount = count,
                FileType = "eml",
                Folders = 1,
                Concurrency = 1,
                WithText = true,
                RecordIndexes = recordIndexes,
            },
            Metadata = new MetadataConfig
            {
                Seed = answerKey ? 42 : 7,
                TimeZoneSpread = timeZoneSpread,
                AnswerKey = answerKey,
                DuplicateRate = duplicateRate,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = answerKey ? 30 : 0 },
        };

        var mode = new StandardMode((req, ct) => new ParallelFileGenerator().GenerateFilesAsync(req, ct));
        await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        var zipPath = Directory.GetFiles(output, "*.zip").Single();
        var datPath = Directory.GetFiles(output, "*.dat").Single();
        var answerPath = Directory.GetFiles(output, "*_answer_key.json");
        return new GeneratedRun(
            ReadZipEntries(zipPath),
            ParseDatSentDates(File.ReadAllText(datPath)),
            answerKey ? File.ReadAllText(answerPath.Single()) : "{}");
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

    private static Dictionary<long, string> ParseDatSentDates(string dat)
    {
        var lines = dat.Split(["\r\n", "\n"], StringSplitOptions.None)
            .Where(line => line.Length > 0)
            .ToArray();
        var header = lines[0].Split(DatCol).Select(Unquote).ToArray();
        int sent = IndexOf(header, "Sent Date");
        int control = IndexOf(header, "Control Number");
        var rows = new Dictionary<long, string>();
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split(DatCol).Select(Unquote).ToArray();
            string controlNumber = cells[control];
            if (!controlNumber.StartsWith("DOC", StringComparison.Ordinal)
                || !long.TryParse(controlNumber.AsSpan(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out long recordNumber))
            {
                continue;
            }

            rows[recordNumber] = cells[sent];
        }

        return rows;
    }

    private static DateTimeOffset ParseDateHeader(byte[] emlBytes)
        => DateTimeOffset.Parse(ParseDateHeaderText(emlBytes), CultureInfo.InvariantCulture);

    private static string ParseDateHeaderText(byte[] emlBytes)
    {
        string text = Encoding.UTF8.GetString(emlBytes);
        var match = DateHeaderPattern.Match(text);
        Assert.True(match.Success, "Missing Date header.");
        return match.Groups[1].Value.TrimEnd('\r');
    }

    private static long RecordNumberFromEntry(string name)
    {
        string fileName = Path.GetFileName(name);
        Assert.True(fileName.Length >= 8, name);
        return long.Parse(fileName.AsSpan(0, 8), NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static string DateOf(Dictionary<string, byte[]> entries, string documentId)
        => ParseDateHeaderText(BytesOf(entries, documentId));

    private static byte[] BytesOf(Dictionary<string, byte[]> entries, string documentId)
    {
        string prefix = documentId["DOC".Length..];
        var match = entries.FirstOrDefault(entry =>
            entry.Key.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(entry.Key).StartsWith(prefix, StringComparison.Ordinal));
        Assert.False(string.IsNullOrEmpty(match.Key), $"Missing Email for {documentId}.");
        return match.Value;
    }

    private static string Unquote(string cell) => cell.Trim('\u00fe');

    private static int IndexOf(string[] header, string name)
    {
        int index = Array.FindIndex(header, column => string.Equals(column, name, StringComparison.Ordinal));
        Assert.True(index >= 0, $"Missing column {name}");
        return index;
    }

    private sealed record GeneratedRun(
        Dictionary<string, byte[]> Entries,
        Dictionary<long, string> DatSentDates,
        string AnswerKeyJson);
}
