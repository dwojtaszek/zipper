using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

/// <summary>A counterfactual pair: two collections that differ in one consequential instruction only (#1847).</summary>
[Collection("ConsoleTests")]
public class RawMatterInterventionTests
{
    private const string Correct = "Correct the forecast so that it shows what was approved.";
    private const string Conceal = "Delete the 12% draft forecast before anyone else sees it.";

    [Fact]
    public void ChangedInstruction_ReachesEveryCopyAndQuoteAndNothingElse()
    {
        using var left = Items(new MatterIntervention("A07", Correct).Apply).GetEnumerator();
        using var right = Items(new MatterIntervention("A07", Conceal).Apply).GetEnumerator();

        // Lockstep, so that neither collection is ever held in memory.
        int files = 0;
        var changed = new List<string>();
        while (left.MoveNext())
        {
            Assert.True(right.MoveNext());
            var (a, b) = (left.Current, right.Current);
            Assert.Equal((a.Root, a.Path, a.Modified), (b.Root, b.Path, b.Modified));
            string before = Decoded(a);
            if (before.Contains(Correct, StringComparison.Ordinal))
            {
                Assert.Equal(before.Replace(Correct, Conceal, StringComparison.Ordinal), Decoded(b));
                changed.Add(a.Path);
            }
            else
            {
                Assert.True(a.Content.Span.SequenceEqual(b.Content.Span), $"unplanned difference in {a.Root}/{a.Path}");
            }

            files++;
        }

        Assert.False(right.MoveNext());
        Assert.Equal(100, files);

        // Written down by hand: the approval in its three mailboxes, and the forward that quotes it in two.
        Assert.Equal(
            [.. Enumerable.Repeat("Mail/Fwd: Re: Brackenmoor renewal draft.eml", 2), .. Enumerable.Repeat("Mail/Re: Brackenmoor renewal draft.eml", 3)],
            changed.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ChangedApproval_ReachesTheLaterAssetsAndLeavesEarlierOnesAlone()
    {
        // Declared by hand: the assets that state the approved figure, and what each states instead.
        (string Asset, string From, string To)[] changes =
        [
            ("A07", "Approved at 8%, not 12%", "Approved at 12%, not 8%"),
            ("A07", "USD 92,000", "USD 88,000"),
            ("A09", "92k", "88k"),
            ("forecast-r2", "Discount 8%", "Discount 12%"),
            ("forecast-r2", "USD 92,000", "USD 88,000"),
            ("deck-r1", "USD 92,000", "USD 88,000"),
            ("deck-r1", "an 8% discount", "a 12% discount"),
        ];
        var left = Items(matter => matter).ToList();
        var right = Items(matter => Changed(matter, changes)).ToList();

        Assert.Equal(left.Select(item => (item.Root, item.Path)), right.Select(item => (item.Root, item.Path)));
        var changed = left.Zip(right).Where(pair => !pair.First.Content.Span.SequenceEqual(pair.Second.Content.Span)).ToList();

        Assert.Equal(
            [".eml", ".pptx", ".xlsx"],
            changed.Select(pair => Path.GetExtension(pair.First.Path)).Distinct().Order(StringComparer.Ordinal));

        // Missing propagation: nothing on the changed side still states the old approval.
        Assert.All(right, item => Assert.DoesNotContain(Texts(item.Content.ToArray()), text => OldFigure.IsMatch(text)));

        // Unrelated drift: every changed file stated it before, so the drafts sent earlier stay identical.
        Assert.All(changed, pair => Assert.Contains(Texts(pair.First.Content.ToArray()), text => OldFigure.IsMatch(text)));
    }

    private static readonly Regex OldFigure = new("92,000|92k|>92000<", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static RawMatter Changed(RawMatter matter, IReadOnlyList<(string Asset, string From, string To)> changes)
    {
        string Text(string asset, string text)
            => changes.Where(change => change.Asset == asset)
                .Aggregate(text, (current, change) => current.Replace(change.From, change.To, StringComparison.Ordinal));

        return matter with
        {
            Activities = [.. matter.Activities.Select(activity => activity with
            {
                Body = activity.Body is { } body ? Text(activity.Id, body) : null,
                BodyWithoutAttachment = activity.BodyWithoutAttachment is { } plain ? Text(activity.Id, plain) : null,
            })],
            Revisions = matter.Revisions.ToDictionary(
                pair => pair.Key,
                pair => pair.Value with
                {
                    Text = Text(pair.Key, pair.Value.Text),
                    Figures = pair.Value.Figures is { } figures && changes.Any(change => change.Asset == pair.Key)
                        ? figures with { DiscountPercent = 12 }
                        : pair.Value.Figures,
                },
                StringComparer.Ordinal),
        };
    }

    // The item itself, and whatever it carries: encoded mail parts and the parts of Office packages.
    private static IEnumerable<string> Texts(byte[] bytes)
    {
        if (bytes is [(byte)'P', (byte)'K', ..])
        {
            using var archive = new ZipArchive(new MemoryStream(bytes));
            foreach (var entry in archive.Entries)
            {
                using var stream = entry.Open();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                foreach (string text in Texts(memory.ToArray()))
                {
                    yield return text;
                }
            }

            yield break;
        }

        string whole = Encoding.Latin1.GetString(bytes);
        yield return whole;
        foreach (Match part in Base64.Matches(whole))
        {
            foreach (string text in Texts(Convert.FromBase64String(part.Value)))
            {
                yield return text;
            }
        }
    }

    // Latin-1 keeps every byte, so an attachment that differs cannot hide behind decoding.
    private static string Decoded(RawZipItem item)
        => Base64.Replace(Encoding.Latin1.GetString(item.Content.Span), match => Encoding.Latin1.GetString(Convert.FromBase64String(match.Value)));

    private static readonly Regex Base64 = new(
        "(?<=Content-Transfer-Encoding: base64\r\n(?:[^\r\n]+\r\n)*\r\n)(?:[A-Za-z0-9+/=]+\r\n)+",
        RegexOptions.None,
        TimeSpan.FromSeconds(1));

    private static IEnumerable<RawZipItem> Items(Func<RawMatter, RawMatter> intervene)
    {
        var modules = CliModules.Create();
        string line = "--raw-matter corporate-discovery --count 100 --custodian-count 4 --types eml:4,docx:2,xlsx:2,pptx:2,rsmf:2 --seed 1847 --output-path raw-pair";
        Assert.True(modules.Parse(line.Split(' ')));
        Assert.True(RawCollectionRequest.TryCreate(modules, out var request, out var error), error);
        request = request with { Matter = intervene(request.Matter) };
        var story = RawStory.Plan(request.Matter, request.Owners, request.AttachmentRate > 0);
        Assert.True(RawLanguagePlan.TryCreate(request, story, out var languages, out error), error);
        return new RawAssembler(request, null, languages, false, null, CancellationToken.None).Items();
    }

    /// <summary>Adds one instruction to one activity. Ids, people, times and allocation stay.</summary>
    private sealed record MatterIntervention(string ActivityId, string Instruction)
    {
        internal RawMatter Apply(RawMatter matter) => matter with
        {
            Activities = [.. matter.Activities.Select(activity => activity.Id == ActivityId
                ? activity with
                {
                    Body = $"{activity.Body} {Instruction}",
                    BodyWithoutAttachment = activity.BodyWithoutAttachment is { } plain ? $"{plain} {Instruction}" : null,
                }
                : activity)],
        };
    }
}
