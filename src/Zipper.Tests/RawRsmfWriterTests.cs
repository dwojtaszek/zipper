using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawRsmfWriterTests
{
    private static readonly RawPerson A = new("maya", "Maya Chen", "maya@halvard.example", "UTC");
    private static readonly RawPerson B = new("omar", "Omar Bełl", "omar@halvard.example", "UTC");
    private static readonly DateTimeOffset Start = new(2024, 3, 10, 1, 59, 0, TimeSpan.FromHours(-5));

    private static RawChatEvent[] Events()
    {
        var first = new RawTurn("m1", A, [B], "Net is USD 92,000 東京", Start, "en");
        var reply = new RawTurn("m2", B, [A], "Agreed", new DateTimeOffset(2024, 3, 10, 12, 45, 0, TimeSpan.FromMinutes(330)), "en");
        return
        [
            new(first, Edits: [new(Start.AddSeconds(30), "Net is 88,000", first.Body)], Reactions: [new("thumbsup", [B])], Attachments: [("net.txt", "92000"u8.ToArray())]),
            new(reply, ParentId: "m1"),
        ];
    }

    private static (string Envelope, JsonDocument Manifest, string[] Entries) Read(byte[] bundle)
    {
        string text = Encoding.UTF8.GetString(bundle);
        int start = text.LastIndexOf("filename=\"rsmf.zip\"\r\n\r\n", StringComparison.Ordinal);
        Assert.True(start > 0);
        string base64 = text[(text.IndexOf("\r\n\r\n", start, StringComparison.Ordinal) + 4)..];
        base64 = base64[..base64.IndexOf("\r\n--", StringComparison.Ordinal)];
        using var zip = new ZipArchive(new MemoryStream(Convert.FromBase64String(base64)));
        using var manifest = zip.GetEntry("rsmf_manifest.json")!.Open();
        return (text, JsonDocument.Parse(manifest), [.. zip.Entries.Select(e => e.FullName)]);
    }

    [Fact]
    public void Bundle_HeadersMatchManifest_AndReplays()
    {
        var bundle = RawRsmfWriter.Write(RawRsmfWriter.Platform(3), "C1", A, Events());

        Assert.Equal(bundle, RawRsmfWriter.Write(RawRsmfWriter.Platform(3), "C1", A, Events()));
        var (envelope, manifest, entries) = Read(bundle);
        Assert.Contains("X-RSMF-EventCount: 2\r\n", envelope, StringComparison.Ordinal);
        Assert.Contains("X-RSMF-BeginDate: 2024-03-10T01:59:00-05:00\r\n", envelope, StringComparison.Ordinal);
        Assert.Contains("X-RSMF-EndDate: 2024-03-10T12:45:00+05:30\r\n", envelope, StringComparison.Ordinal);
        var people = manifest.RootElement.GetProperty("participants").EnumerateArray().Select(p => p.GetProperty("display").GetString());
        var encoded = System.Text.RegularExpressions.Regex.Match(envelope, "X-RSMF-Participants: =\\?utf-8\\?B\\?([^?]+)\\?=\r\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        Assert.Equal(string.Join(", ", people), System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Groups[1].Value)));
        Assert.Contains($"X-RSMF-AttachmentCount: {entries.Count() - 1}\r\n", envelope, StringComparison.Ordinal);
        Assert.Contains("X-RSMF-EventCollectionID: C1\r\n", envelope, StringComparison.Ordinal);
        var events = manifest.RootElement.GetProperty("events");
        Assert.Equal("outgoing", events[0].GetProperty("direction").GetString());
        Assert.Equal("incoming", events[1].GetProperty("direction").GetString());
        Assert.Equal("m1", events[1].GetProperty("parent").GetString());
        Assert.Equal("Net is USD 92,000 東京", events[0].GetProperty("body").GetString());
        Assert.Contains(events[0].GetProperty("attachments")[0].GetProperty("id").GetString(), entries);
    }

    [Fact]
    public void Platform_SevenSlotsCoverSevenSources()
        => Assert.Equal(7, Enumerable.Range(0, 7).Select(i => RawRsmfWriter.Platform(i)).Distinct().Count());

    [Theory]
    [InlineData("parent")]
    [InlineData("order")]
    [InlineData("edit")]
    public void BrokenEvents_Fail(string fault)
    {
        var events = Events();
        events = fault switch
        {
            "parent" => [events[0], events[1] with { ParentId = "m9" }],
            "order" => [events[1] with { ParentId = null }, events[0]],
            _ => [events[0] with { Edits = [new(Start.AddSeconds(-1), "x", events[0].Turn.Body)] }],
        };

        Assert.Throws<ArgumentException>(() => RawRsmfWriter.Write("Team Messaging", "C1", A, events));
    }
}
