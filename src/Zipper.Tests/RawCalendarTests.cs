using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

/// <summary>The hand-written March key of #1850: 90 owner-days, six of them missing for custodian 1.</summary>
[Collection("ConsoleTests")]
public class RawCalendarTests
{
    private const string March = "--count 300 --custodian-count 3 --type eml --seed 42 --timezone America/New_York --start-date 2024-03-01 --end-date 2024-03-30";

    private static (int Exit, string Output) Run(string arguments)
    {
        var (exit, written, errors) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
        {
            var modules = CliModules.Create();
            Assert.True(modules.Parse($"--raw-matter corporate-discovery {arguments}".Split(' ')));
            return RawCollectionCliWorkflow.Run(modules);
        });
        return (exit, written + errors);
    }

    [Theory]
    [InlineData(" --custodian-gap 1:2024-03-09..2024-03-14", 84)]
    [InlineData("", 90)]
    public void MarchCase_MissesExactlyTheRequestedOwnerDays(string gap, int expected)
    {
        ArgumentNullException.ThrowIfNull(gap);
        string target = $"raw-march-{Guid.NewGuid():N}";
        string report = target + ".json";
        try
        {
            var (exit, output) = Run($"{March} --output-path {target} --expected-gap-report {report}{gap}");
            Assert.True(exit == 0, output);

            var days = new HashSet<(string Owner, int Day)>();
            var wrongZone = new HashSet<(string Owner, int Day)>();
            var witnesses = 0;
            using var archive = ZipFile.OpenRead(Path.Combine(target, "raw_corporate-discovery_42.zip"));
            Assert.Equal(300, archive.Entries.Count);
            var zone = NodaTime.DateTimeZoneProviders.Tzdb["America/New_York"];
            foreach (var entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                string mail = reader.ReadToEnd();
                string owner = entry.FullName.Split('/')[0];

                // A sender counts the day it sent, a recipient the day of final delivery.
                bool sent = Header(mail, "From").Contains(owner, StringComparison.Ordinal);
                string stamp = sent ? Header(mail, "Date") : Header(mail, "Received").Split(';')[^1];
                var instant = DateTimeOffset.Parse(stamp.Trim(), System.Globalization.CultureInfo.InvariantCulture);
                var local = NodaTime.Instant.FromDateTimeOffset(instant).InZone(zone).Date;
                Assert.Equal((2024, 3), (local.Year, local.Month));
                days.Add((owner, local.Day));
                var elsewhere = NodaTime.Instant.FromDateTimeOffset(instant).InZone(NodaTime.DateTimeZoneProviders.Tzdb["Asia/Tokyo"]).Date;
                wrongZone.Add((owner, elsewhere.Day));
                if (owner.StartsWith("omar", StringComparison.Ordinal) && local.Day is >= 9 and <= 14 && mail.Contains("maya.chen@", StringComparison.Ordinal))
                {
                    witnesses++;
                }
            }

            Assert.Equal(expected, days.Count);
            var missing = Enumerable.Range(1, 30).Where(day => !days.Contains(("maya.chen@halvard.example", day))).ToList();
            Assert.Equal(gap.Length == 0 ? [] : [9, 10, 11, 12, 13, 14], missing);
            Assert.True(gap.Length == 0 || witnesses > 0);

            using var predicted = JsonDocument.Parse(File.ReadAllText(report));
            var prediction = predicted.RootElement.GetProperty("custodians").EnumerateArray()
                .SelectMany(c => c.GetProperty("observedDays").EnumerateArray()
                    .Select(d => (Owner: c.GetProperty("address").GetString()!, DateOnly.Parse(d.GetString()!, System.Globalization.CultureInfo.InvariantCulture).Day)))
                .ToHashSet();
            var key = days.Select(d => d.Owner).Distinct(StringComparer.Ordinal)
                .SelectMany(owner => Enumerable.Range(1, 30).Select(day => (Owner: owner, Day: day)))
                .Where(d => gap.Length == 0 || d.Owner != "maya.chen@halvard.example" || d.Day is < 9 or > 14)
                .ToHashSet();
            Assert.Equal(expected, key.Count);
            Assert.True(Agrees(key, prediction, days));

            // A report, the evidence, or both together may not drift from the key.
            var lastGapDay = ("maya.chen@halvard.example", 14);
            HashSet<(string, int)> Flip(HashSet<(string Owner, int Day)> from)
            {
                var changed = new HashSet<(string, int)>(from);
                if (!changed.Remove(lastGapDay))
                {
                    changed.Add(lastGapDay);
                }

                return changed;
            }

            Assert.False(Agrees(key, Flip(prediction), days));
            Assert.False(Agrees(key, prediction, Flip(days)));
            Assert.False(Agrees(key, Flip(prediction), Flip(days)));
            Assert.False(Agrees(key, prediction, wrongZone));
        }
        finally
        {
            File.Delete(report);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
    }

    private static bool Agrees(HashSet<(string Owner, int Day)> key, HashSet<(string Owner, int Day)> report, HashSet<(string Owner, int Day)> evidence)
        => key.SetEquals(report) && key.SetEquals(evidence);

    // Mail may not cover 1-15 March and everything may not cover 1-10 March for custodian 1.
    [Theory]
    [InlineData("eml:20,docx:5,rsmf:1", 26, null)]
    [InlineData("eml:20,docx:3", 23, "cannot cover the period")]
    public void OverlappingRules_NeedEveryRemainingDayCovered(string types, int count, string? error)
    {
        var (exit, output) = Run($"--count {count} --custodian-count 1 --types {types} --seed 3 --start-date 2025-03-01 --end-date 2025-03-30 --custodian-gap 1:2025-03-01..2025-03-10 --custodian-gap 1/mail:2025-03-05..2025-03-15 --explain-request --output-path raw-out");

        Assert.Equal(error is null ? 0 : 1, exit);
        Assert.Contains(error ?? "Gap: custodian 1 mail, 15 of 30 days observed", output, StringComparison.Ordinal);
    }

    // Sent in the last second of 8 March, so the recipient's copy is delivered on 9 March.
    [Theory]
    [InlineData("", true)]
    [InlineData(" --custodian-gap 2/mail:2024-03-09..2024-03-09", false)]
    public void MidnightPair_ScoresEachCopyOnItsOwnDay(string gap, bool recipientCopy)
    {
        ArgumentNullException.ThrowIfNull(gap);
        var modules = CliModules.Create();
        Assert.True(modules.Parse($"--raw-matter corporate-discovery --count 120 --custodian-count 2 --type eml --seed 42 --start-date 2024-03-01 --end-date 2024-03-30 --output-path raw-out{gap}".Split(' ')));
        Assert.True(RawCollectionRequest.TryCreate(modules, out var request, out var error), error);
        var late = new DateTimeOffset(2024, 3, 8, 23, 59, 59, TimeSpan.Zero);
        var matter = request.Matter with
        {
            Activities = [.. request.Matter.Activities.Select(a => a.Id == "A02" ? a with { At = late } : a)],
        };
        request = request with { Matter = matter };

        RawStory story;
        if (request.Gaps is { HasGaps: true })
        {
            Assert.True(RawCalendar.TryCreate(request, out var calendar, out error), error);
            story = calendar.Story;
        }
        else
        {
            story = RawStory.Plan(matter, request.Owners, attachments: false);
        }

        Assert.True(RawLanguagePlan.TryCreate(request, story, out var languages, out error), error);
        var assembler = new RawAssembler(request, null, languages, false, null, default);
        var sentAt = assembler.Items()
            .Select(item => Encoding.UTF8.GetString(item.Content.Span))
            .Where(mail => DateTimeOffset.Parse(Header(mail, "Date"), System.Globalization.CultureInfo.InvariantCulture) == late)
            .ToList();
        if (gap.Length == 0)
        {
            // The top-most Received is the final hop, so it dates the recipient's copy.
            var delivered = Assert.Single(sentAt, mail => mail.StartsWith("Received:", StringComparison.Ordinal));
            var arrived = DateTimeOffset.Parse(
                Header(delivered, "Received").Split(';')[^1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(9, arrived.UtcDateTime.Day);
        }

        var holders = story.Placements.Where(p => p.Item == "A02").Select(p => p.Slot.Owner).ToList();
        Assert.Contains(1, holders);
        Assert.Equal(recipientCopy, holders.Contains(2));
    }

    // Creation 5, approval 10, forward 15 and payment 18 March. Custodian 3, the approver, misses 8-12 March.
    [Fact]
    public void ApproverGap_OmitsOnlyTheApproversCopy()
    {
        var baseline = Chronology(gap: false, approvalPrerequisite: Day(5, 9), forward: Day(15, 9));
        var treatment = Chronology(gap: true, approvalPrerequisite: Day(5, 9), forward: Day(15, 9));
        Assert.True(RawCalendar.TryCreate(baseline, out var before, out var error), error);
        Assert.True(RawCalendar.TryCreate(treatment, out var after, out error), error);

        static List<(string Item, int Owner)> Evidence(RawCalendar calendar)
            => [.. calendar.Story.Placements.Select(p => (p.Item, p.Slot.Owner)).Order()];

        Assert.Contains(("A07", 3), Evidence(before));
        Assert.Equal(Evidence(before).Where(copy => copy != ("A07", 3)), Evidence(after));
        Assert.Contains(("A07", 1), Evidence(after));
        Assert.Contains(("A09", 1), Evidence(after));
        Assert.Contains(("P01", 1), Evidence(after));
    }

    // The prerequisite is the last second before the gap and the forward the first second after it.
    [Fact]
    public void RequiredApprovalInsideTheGap_IsRejectedNamingItsDependencies()
    {
        var prerequisite = Day(7, 23).AddMinutes(59).AddSeconds(59);
        var baseline = Chronology(gap: false, prerequisite, Day(13, 0));
        var treatment = Chronology(gap: true, prerequisite, Day(13, 0));

        Assert.True(RawCalendar.TryCreate(baseline, out _, out var error, ("A07", 3)), error);
        Assert.False(RawCalendar.TryCreate(treatment, out var calendar, out error, ("A07", 3)));

        Assert.Null(calendar);
        Assert.Contains("collect A07", error, StringComparison.Ordinal);
        Assert.Contains("depends on A02 and A09 depends on it", error, StringComparison.Ordinal);
    }

    private static DateTimeOffset Day(int day, int hour) => new(2024, 3, day, hour, 0, 0, TimeSpan.Zero);

    private static RawCollectionRequest Chronology(bool gap, DateTimeOffset approvalPrerequisite, DateTimeOffset forward)
    {
        var modules = CliModules.Create();
        string rule = gap ? " --custodian-gap 3:2024-03-08..2024-03-12" : string.Empty;
        Assert.True(modules.Parse($"--raw-matter corporate-discovery --count 300 --custodian-count 3 --type eml --seed 42 --start-date 2024-03-01 --end-date 2024-03-30 --output-path raw-out{rule}".Split(' ')));
        Assert.True(RawCollectionRequest.TryCreate(modules, out var request, out var error), error);

        var matter = request.Matter;
        var payment = matter.Activities.Single(a => a.Id == "A09") with { Id = "P01", At = Day(18, 9), ReplyTo = null, Attaches = null };
        return request with
        {
            Matter = matter with
            {
                Activities = [.. matter.Activities.Select(a => a.Id switch
                {
                    "A01" => a with { At = Day(5, 8) },
                    "A02" => a with { At = approvalPrerequisite },
                    "A07" => a with { At = Day(10, 12) },
                    "A09" => a with { At = forward },
                    _ => a,
                }), payment],
                Placement = [.. matter.Placement, "P01"],
            },
        };
    }

    [Fact]
    public void CancelledDelivery_RemovesItsReport_AndAFreshRunSucceeds()
    {
        string report = Path.GetFullPath($"raw-report-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Throws<OperationCanceledException>(() => RawCollectionCliWorkflow.Publish(
                report, () => [1, 2], () => throw new OperationCanceledException()));
            Assert.False(File.Exists(report));

            Assert.Equal(1, RawCollectionCliWorkflow.Publish(report, () => [1, 2], () => 1));
            Assert.Throws<IOException>(() => RawCollectionCliWorkflow.Publish(report, () => [3], () => 1));
            Assert.Equal([1, 2], File.ReadAllBytes(report));
        }
        finally
        {
            File.Delete(report);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public void FailedDelivery_RemovesOnlyItsOwnReport(bool replaced, bool identical = false)
    {
        string report = Path.GetFullPath($"raw-report-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Throws<IOException>(() => RawCollectionCliWorkflow.Publish(report, () => [1, 2], () =>
            {
                if (replaced)
                {
                    if (identical)
                    {
                        File.Delete(report);
                    }

                    File.WriteAllBytes(report, identical ? [1, 2] : [3]);
                }

                throw new IOException("disk full");
            }));

            Assert.Equal(replaced, File.Exists(report));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(report)!, Path.GetFileName(report) + ".*.tmp"));
        }
        finally
        {
            File.Delete(report);
        }
    }

    [SkippableFact]
    public void RedirectedReportParent_NeverReceivesThePrediction()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating a symbolic link needs a privilege on Windows.");
        string parent = Path.GetFullPath($"raw-parent-{Guid.NewGuid():N}");
        string intake = parent + "-intake";
        Directory.CreateDirectory(parent);
        Directory.CreateDirectory(intake);
        try
        {
            Assert.Throws<IOException>(() => RawCollectionCliWorkflow.Publish(Path.Combine(parent, "report.json"), () =>
            {
                Directory.Delete(parent);
                Directory.CreateSymbolicLink(parent, intake);
                return [1];
            }, () => 1));
            Assert.Empty(Directory.GetFileSystemEntries(intake));
        }
        finally
        {
            Directory.Delete(parent);
            Directory.Delete(intake);
        }
    }

    private static string Header(string mail, string name)
        => Regex.Match(mail, $"^{name}: (.*(?:\r\n[ \t].*)*)", RegexOptions.Multiline, TimeSpan.FromSeconds(1)).Groups[1].Value;
}
