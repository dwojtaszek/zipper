using System.Text.Json;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawRendererTests
{
    private static readonly RawMatter Matter = RawMatter.Load("corporate-discovery");

    private static RawRenderer Renderer(params string[] zones)
        => new(Matter, 42, zones.Length > 0 ? zones : ["America/New_York", "America/New_York", "Europe/London", "America/New_York"]);

    [Fact]
    public void Figures_MatchTheSealedKey()
    {
        using var key = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(RepoRootFinder.Find(), "tests", "raw-collections", "corporate-discovery.expected.json")));
        var answer = key.RootElement.GetProperty("answer");

        foreach (var (revision, rate, net) in new[] { ("forecast-r1", "draftRate", "draftNet"), ("forecast-r2", "approvedRate", "approvedNet") })
        {
            var rows = Renderer().Document(revision, "en").Rows;
            Assert.Equal(answer.GetProperty("base").GetDecimal(), rows[1][1].Number);
            Assert.Equal(answer.GetProperty(rate).GetDecimal() / 100, rows[2][1].Number);
            Assert.Equal(answer.GetProperty(net).GetDecimal(), rows[3][1].Number);
            Assert.NotNull(rows[3][1].Formula);
        }
    }

    [Fact]
    public void ReplyQuotesTheDraftMail_AndTheAttachmentIsTheSameContent()
    {
        var renderer = Renderer();
        var sent = renderer.Message("A02", true, "en");
        var reply = renderer.Message("A07", true, "en");

        Assert.Equal(sent.Body, reply.Quoted!.Body);
        Assert.Equal(renderer.Message("A02", true, "en", "de").Body, renderer.Message("A07", true, "en", "de").Quoted!.Body);
        Assert.Equal(sent.Id, reply.Quoted.Id);
        Assert.Equal(TimeSpan.FromHours(-5), reply.Quoted.Sent.Offset);
        Assert.Equal(TimeSpan.Zero, reply.Sent.Offset);
        Assert.True(sent.Delivered > sent.Sent);
        var loose = renderer.Document("renewal-r1", "en");
        Assert.Equal(loose.Paragraphs, sent.Attachment!.Paragraphs);
        Assert.Equal((loose.Author, loose.Modified), (sent.Attachment.Author, sent.Attachment.Modified));
        Assert.DoesNotContain("attached", renderer.Message("A02", false, "en").Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Metadata_FollowsTheRevisionChainAndTheAssignedZone()
    {
        var revised = Renderer("+05:30", "Asia/Kathmandu").Document("renewal-r2", "en");

        Assert.Equal(("Maya Chen", "Omar Bell"), (revised.Author, revised.LastModifiedBy));
        Assert.Equal(new TimeSpan(5, 30, 0), revised.Created.Offset);
        Assert.Equal(new TimeSpan(5, 45, 0), revised.Modified.Offset);
        Assert.Equal(new DateTimeOffset(2024, 3, 4, 14, 10, 0, TimeSpan.Zero), revised.Created.ToUniversalTime());

        // New York changes its clocks between these two turns and the draft.
        Assert.Equal(TimeSpan.FromHours(-4), Renderer().Turn("A05", "en").Sent.Offset);
        Assert.Equal(TimeSpan.FromHours(-5), Renderer().Message("A02", true, "en").Sent.Offset);
    }

    [Fact]
    public void Routine_IsStableAtBothEnds_AndLeavesNoTemplateTokens()
    {
        var renderer = Renderer([.. Enumerable.Repeat("UTC", 1000)]);
        RawSlot[] slots = [new(1, "eml", 0, 0), new(1000, "eml", 999_999, 0), new(5, "rsmf", 0, 49), new(6, "docx", 3, 0)];

        var first = slots.Select(slot => JsonSerializer.Serialize<object>(renderer.Routine(slot, "en"))).ToList();
        var reversed = Enumerable.Reverse(slots).Select(slot => JsonSerializer.Serialize<object>(renderer.Routine(slot, "en"))).Reverse();

        Assert.Equal(first, reversed);
        Assert.All(first, content => Assert.DoesNotContain("{weekday}", content, StringComparison.Ordinal));
        Assert.All(first, content => Assert.DoesNotContain("{colleague}", content, StringComparison.Ordinal));
        Assert.IsType<RawTurn>(renderer.Routine(slots[2], "en"));
        Assert.IsType<RawDocument>(renderer.Routine(slots[3], "en"));
        Assert.Equal(1000, Enumerable.Range(1, 1000).Select(owner => Matter.Person(owner).Address).Distinct().Count());
    }

    [Theory]
    [InlineData("eml")]
    [InlineData("docx")]
    public void Routine_DoesNotRepeatOneTextAcrossALargeSet(string type)
    {
        var renderer = Renderer([.. Enumerable.Repeat("UTC", 4)]);

        var texts = Enumerable.Range(0, 400)
            .Select(file => renderer.Routine(new RawSlot((file % 4) + 1, type, file, 0), "en"))
            .Select(content => content is RawMessage message ? message.Body : string.Join("\n", ((RawDocument)content).Paragraphs))
            .ToList();

        Assert.True(texts.GroupBy(text => text).Max(group => group.Count()) <= 20, "one filler text exceeds 5%");
        Assert.True(texts.Distinct().Count() >= 100, "fewer than 100 distinct filler texts in 400");
    }

    [Fact]
    public void MissingLanguage_NamesTheItem()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Renderer().Document("deck-r1", "xx"));

        Assert.Contains("deck-r1", error.Message, StringComparison.Ordinal);
    }
}
