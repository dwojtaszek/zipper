using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawStoryTests
{
    private static readonly RawMatter Matter = RawMatter.Load("corporate-discovery");

    private static RawStory Plan(long count, int owners, string types, bool attachments = true)
    {
        Assert.True(RawFilePlan.TryCreate(count, owners, null, null, types, true, false, out var plan, out var error), error);
        return RawStory.Plan(Matter, plan.PerCustodian(DistributionType.Proportional), attachments);
    }

    [Fact]
    public void AmpleRequest_PlacesEveryItem_AndTheDraftTravelsUnchanged()
    {
        var story = Plan(200, 4, "eml:5,docx:2,xlsx:2,pptx:2,rsmf:1");

        Assert.Empty(story.Omitted);
        var sent = story.Placements.Where(p => p.Item == "A02").ToList();
        Assert.Equal([1, 2, 3], sent.Select(p => p.Slot.Owner));
        Assert.All(sent, copy => Assert.Equal("renewal-r1", copy.Attachment));
        Assert.Equal(1, Assert.Single(story.Placements, p => p.Item == "renewal-r1").Slot.Owner);
        Assert.All(story.Placements.Where(p => p.Item == "A07"), reply => Assert.Equal("A02", reply.ReplyTo));
        Assert.Equal(story.Placements.Count, story.Placements.Select(p => p.Slot).Distinct().Count());
    }

    [Fact]
    public void SingleTypeAndSingleOwner_GiveAnExcerptWithoutExtraFilesOrPhantoms()
    {
        var one = Plan(1, 1, "eml:1");
        var reply = Assert.Single(one.Placements);
        Assert.Equal("A07", reply.Item);
        Assert.Null(reply.ReplyTo);
        Assert.Contains("renewal-r1", one.Omitted);

        // The near duplicate never left its author, so the first custodian cannot hold it.
        var documents = Plan(3, 1, "docx:1");
        Assert.Equal("renewal-r1", Assert.Single(documents.Placements).Item);
        Assert.Contains("renewal-r2", documents.Omitted);
        Assert.Equal(["renewal-r1", "renewal-r2"], Plan(4, 2, "docx:1").Placements.Select(p => p.Item));
    }

    [Fact]
    public void WithoutAttachments_NoCopyCarriesOne()
    {
        var story = Plan(200, 4, "eml:5,docx:2,xlsx:2,pptx:2,rsmf:1", attachments: false);

        Assert.Empty(story.Omitted);
        Assert.All(story.Placements, p => Assert.Null(p.Attachment));
    }

    [Fact]
    public void Containers_HoldManyRecordsInOneLooseFile()
    {
        var story = Plan(2, 1, "pst:1,rsmf:1");

        var mail = story.Placements.Where(p => p.Slot.Type == "pst").ToList();
        Assert.True(mail.Count > 1);
        Assert.All(mail, p => Assert.Equal(0, p.Slot.File));
        Assert.Equal(mail.Count, mail.Select(p => p.Slot.Record).Distinct().Count());
        Assert.Equal(["A05", "A06"], story.Placements.Where(p => p.Slot.Type == "rsmf").Select(p => p.Item));
    }

    [Fact]
    public void Routine_ReplaysByKey_AndNeverNamesTheOwnerAsColleague()
    {
        var slots = Enumerable.Range(0, 200).Select(i => new RawSlot((i % 4) + 1, "eml", i, 0)).ToList();
        var first = slots.Select(slot => RawStory.Routine(Matter, 42, 4, slot)).ToList();

        var reversed = Enumerable.Reverse(slots).Select(slot => RawStory.Routine(Matter, 42, 4, slot)).Reverse();
        Assert.Equal(first, reversed);
        Assert.NotEqual(first, slots.Select(slot => RawStory.Routine(Matter, 43, 4, slot)));
        Assert.All(first.Zip(slots), pair => Assert.NotEqual(pair.Second.Owner, pair.First.Colleague));
        Assert.All(first, routine => Assert.InRange(routine.Colleague, 1, 4));
        Assert.Equal(0, RawStory.Routine(Matter, 42, 1, slots[0]).Colleague);
    }
}
