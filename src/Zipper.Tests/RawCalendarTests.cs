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
            Assert.Equal(expected, predicted.RootElement.GetProperty("custodians").EnumerateArray().Sum(c => c.GetProperty("observedDays").GetArrayLength()));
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

        var holders = story.Placements.Where(p => p.Item == "A02").Select(p => p.Slot.Owner).ToList();
        Assert.Contains(1, holders);
        Assert.Equal(recipientCopy, holders.Contains(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedDelivery_RemovesOnlyItsOwnReport(bool replaced)
    {
        string report = Path.GetFullPath($"raw-report-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Throws<IOException>(() => RawCollectionCliWorkflow.Publish(report, () => [1, 2], () =>
            {
                if (replaced)
                {
                    File.WriteAllBytes(report, [3]);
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

    private static string Header(string mail, string name)
        => Regex.Match(mail, $"^{name}: (.*(?:\r\n[ \t].*)*)", RegexOptions.Multiline, TimeSpan.FromSeconds(1)).Groups[1].Value;
}
