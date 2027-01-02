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

    [Theory]
    [InlineData("criminal-prosecution", "Pellmont memo draft")]
    [InlineData("drug-discovery", "VT-214 selection minutes draft")]
    public void DecisionPair_ChangesOnlyTheDecisionAndItsQuotes(string matter, string subject)
    {
        bool invoice = matter == "criminal-prosecution";
        var deadline = new DateTimeOffset(2024, 3, 12, 11, 30, 0, TimeSpan.FromHours(-4));
        RawMatter Side(RawMatter source, bool after)
        {
            var decision = source.Activities.Single(a => a.Id == "A07");
            var changed = invoice
                ? decision with
                {
                    At = deadline.ToUniversalTime().AddSeconds(after ? 1 : -1),
                    Body = decision.Body + " Filing deadline: 12 March 2024 at 11:30 New York time.",
                    BodyWithoutAttachment = decision.BodyWithoutAttachment + " Filing deadline: 12 March 2024 at 11:30 New York time.",
                }
                : decision with
                {
                    Body = decision.Body!.Replace("19 April", after ? "26 April" : "19 April", StringComparison.Ordinal),
                    BodyWithoutAttachment = decision.BodyWithoutAttachment!.Replace("19 April", after ? "26 April" : "19 April", StringComparison.Ordinal),
                };
            return source with { Activities = [.. source.Activities.Select(a => a == decision ? changed : a)] };
        }

        using var left = Items(m => Side(m, false), matter).GetEnumerator();
        using var right = Items(m => Side(m, true), matter).GetEnumerator();
        int count = 0, decisions = 0, quotes = 0, summaries = 0;
        while (left.MoveNext())
        {
            Assert.True(right.MoveNext());
            var (a, b) = (left.Current, right.Current);
            count++;
            Assert.Equal((a.Root, a.Path), (b.Root, b.Path));
            bool quote = a.Path == $"Mail/Fwd: Re: {subject}.eml";
            if (!quote && a.Path != $"Mail/Re: {subject}.eml")
            {
                Assert.Equal(a.Modified, b.Modified);
                Assert.True(a.Content.Span.SequenceEqual(b.Content.Span), a.Path);
                if (!invoice && a.Path.EndsWith(".pptx", StringComparison.Ordinal)
                    && Texts(a.Content.ToArray()).Any(t => t.Contains("19 April", StringComparison.Ordinal) && t.Contains("VT-214", StringComparison.Ordinal)))
                {
                    summaries++;
                }

                continue;
            }

            if (quote)
            {
                quotes++;
            }
            else
            {
                decisions++;
            }

            string before = Decoded(a);
            string after = Decoded(b);
            if (invoice)
            {
                Assert.Contains("11:30 New York time", before, StringComparison.Ordinal);
                Assert.Contains("15:29:59", before, StringComparison.Ordinal);
                Assert.Contains("15:30:01", after, StringComparison.Ordinal);
                Assert.Contains("25% unsupported", after, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("review date of 19 April", before, StringComparison.Ordinal);
                Assert.Equal(before.Replace("review date of 19 April", "review date of 26 April", StringComparison.Ordinal), after);
            }
        }

        Assert.False(right.MoveNext());
        Assert.Equal((100, 3, 2, invoice ? 0 : 1), (count, decisions, quotes, summaries));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void RegisterSources_ReconcileTheInvoiceInBothMailboxes(int rate)
    {
        var copies = Items(m => m, "criminal-prosecution", rate).Where(item => item.Path == "Mail/Fwd: Re: Pellmont memo draft.eml").ToList();
        Assert.Equal(2, copies.Count);
        foreach (var copy in copies)
        {
            var parts = Texts(copy.Content.ToArray()).Where(t => t.Contains("OP-71", StringComparison.Ordinal)).ToArray();
            if (rate == 0)
            {
                Assert.Empty(parts);
                continue;
            }

            var bill = Assert.Single(parts, t => t.Contains("Invoice 2207", StringComparison.Ordinal));
            Assert.Contains("400 t at USD 120/t", bill, StringComparison.Ordinal);
            Assert.Contains("USD 48,000", bill, StringComparison.Ordinal);
            var tickets = parts.Where(t => t.Contains("Received and accepted", StringComparison.Ordinal)).ToArray();
            Assert.Equal(6, tickets.Length);
            int tonnes = 0;
            foreach (int number in Enumerable.Range(7101, 6))
            {
                var ticket = Assert.Single(tickets, t => t.Contains($"Ticket {number}", StringComparison.Ordinal));
                tonnes += int.Parse(Regex.Match(ticket, @"Net (\d+) t", RegexOptions.None, TimeSpan.FromSeconds(1)).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            Assert.Equal(36000, tonnes * 120);
            Assert.Equal(25, (400 - tonnes) * 100 / 400);
        }
    }

    [Fact]
    public void PackagedPair_OnlyFiveMessagesChange()
    {
        int count = Environment.GetEnvironmentVariable("ZIPPER_PAIR_SCALE") switch
        {
            "million" => 1_000_000,
            "pilot" => 100_000,
            _ => 100,
        };
        int owners = Math.Min(1000, count / 25);
        string line = FormattableString.Invariant($"--raw-matter corporate-discovery --count {count} --custodian-count {owners} --type eml --attachment-rate 0 --seed 1847 --output-path raw-pair");
        string directory = Path.GetFullPath($"raw-pair-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string Write(string name, string instruction)
            {
                var assembler = Assemble(line, new MatterIntervention("A07", instruction).Apply);
                string path = Path.Combine(directory, name);
                Assert.Equal(count, RawZipPackager.Write(path, assembler.Roots, assembler.RootTime, assembler.Items(), default, CancellationToken.None));
                return path;
            }

            string left = Write("a.zip", Correct);
            string right = Write("b.zip", Conceal);
            Console.WriteLine(FormattableString.Invariant($"Pair disk bytes: {new FileInfo(left).Length + new FileInfo(right).Length}"));
            using var a = new ICSharpCode.SharpZipLib.Zip.ZipInputStream(File.OpenRead(left));
            using var b = new ICSharpCode.SharpZipLib.Zip.ZipInputStream(File.OpenRead(right));
            var roots = new HashSet<string>(StringComparer.Ordinal);
            var changed = new List<string>();
            using var first = new MemoryStream();
            using var second = new MemoryStream();
            int files = 0;
            while (a.GetNextEntry() is { } entry)
            {
                var other = b.GetNextEntry();
                Assert.NotNull(other);
                Assert.Equal(entry.Name, other.Name);
                Assert.Equal(entry.DateTime, other.DateTime);
                Assert.True(entry.IsFile);
                roots.Add(entry.Name.Split('/')[0]);
                files++;
                first.SetLength(0);
                second.SetLength(0);
                a.CopyTo(first);
                b.CopyTo(second);
                if (!first.GetBuffer().AsSpan(0, (int)first.Length).SequenceEqual(second.GetBuffer().AsSpan(0, (int)second.Length)))
                {
                    string before = Decoded(new RawZipItem("", "", default, first.ToArray()));
                    string after = Decoded(new RawZipItem("", "", default, second.ToArray()));
                    Assert.Contains(Correct, before, StringComparison.Ordinal);
                    Assert.Equal(before.Replace(Correct, Conceal, StringComparison.Ordinal), after);
                    changed.Add(entry.Name);
                }
            }

            Assert.Null(b.GetNextEntry());
            Assert.Equal((count, owners), (files, roots.Count));
            const string reply = "@halvard.example/Mail/Re_ Brackenmoor renewal draft.eml";
            const string forward = "@halvard.example/Mail/Fwd_ Re_ Brackenmoor renewal draft.eml";
            Assert.Equal(["maya.chen" + forward, "maya.chen" + reply, "omar.bell" + forward, "omar.bell" + reply, "priya.nair" + reply], changed.Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static IEnumerable<RawZipItem> Items(Func<RawMatter, RawMatter> intervene, string matter = "corporate-discovery", int? rate = null)
    {
        string line = $"--raw-matter {matter} --count 100 --custodian-count 4 --types eml:4,docx:2,xlsx:2,pptx:2,rsmf:2 --seed 1847 --output-path raw-pair";
        if (rate is not null)
        {
            line += $" --attachment-rate {rate}";
        }
        return Assemble(line, intervene).Items();
    }

    private static RawAssembler Assemble(string line, Func<RawMatter, RawMatter> intervene)
    {
        var modules = CliModules.Create();
        Assert.True(modules.Parse(line.Split(' ')));
        Assert.True(RawCollectionRequest.TryCreate(modules, out var request, out var error), error);
        request = request with { Matter = intervene(request.Matter) };
        var story = RawStory.Plan(request.Matter, request.Owners, request.AttachmentRate > 0);
        Assert.True(RawLanguagePlan.TryCreate(request, story, out var languages, out error), error);
        return new RawAssembler(request, null, languages, false, null, CancellationToken.None);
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
