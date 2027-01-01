using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Meziantou.Framework.Email.Storage;
using Xunit;

namespace Zipper.Tests;

/// <summary>Gap days read back from the delivered containers, not from the planner (#1850).</summary>
[Collection("ConsoleTests")]
public class RawGapReadbackTests
{
    private const string Maya = "maya.chen@halvard.example";

    private sealed record Observation(string Owner, string Type, DateTime Utc, bool InvolvesMaya);

    [Theory]
    [InlineData(" --custodian-gap 1:2024-03-09..2024-03-14")]
    [InlineData("")]
    public void PstAndRsmf_HoldNothingInsideAPlantedGap(string gap)
    {
        ArgumentNullException.ThrowIfNull(gap);
        var observations = Observe($"--count 6 --custodian-count 3 --types pst:3,rsmf:3 --start-date 2024-03-01 --end-date 2024-03-30{gap}");
        int[] planted = gap.Length == 0 ? [] : [9, 10, 11, 12, 13, 14];

        foreach (string type in (string[])["pst", "rsmf"])
        {
            Assert.Equal(planted, Absent(observations.Where(o => o.Owner == Maya && o.Type == type)));
            Assert.Empty(Absent(observations.Where(o => o.Owner != Maya && o.Type == type)));
        }

        Assert.Contains(observations, o => o.Owner != Maya && o.Type == "pst" && o.InvolvesMaya && o.Utc.Day is >= 9 and <= 14);
    }

    // Documents miss 16-30 March too when their five files fall on five days, which no rule forbids.
    [Fact]
    public void ThreeSourceUnion_LeavesEachSourceItsOwnAbsentDays()
    {
        var observations = Observe("--count 26 --custodian-count 1 --types eml:20,docx:5,rsmf:1 --start-date 2025-03-01 --end-date 2025-03-30"
            + " --custodian-gap 1:2025-03-01..2025-03-10 --custodian-gap 1/mail:2025-03-05..2025-03-15");

        Assert.Equal(Enumerable.Range(1, 15), Absent(observations.Where(o => o.Type == "eml")));
        Assert.Equal(Enumerable.Range(1, 10), Absent(observations.Where(o => o.Type == "rsmf")));
        Assert.Equal(Enumerable.Range(1, 10), Absent(observations));
        var documents = Absent(observations.Where(o => o.Type == "docx"));
        Assert.Equal(Enumerable.Range(1, 10), documents.Take(10));
        Assert.Equal(25, documents.Count);
    }

    // 3 November 2024 lasts 25 hours in New York.
    [Fact]
    public void FallBackDay_IsOneReportingDay()
    {
        var zone = NodaTime.DateTimeZoneProviders.Tzdb["America/New_York"];
        var days = Observe("--count 30 --custodian-count 1 --type eml --timezone America/New_York --start-date 2024-11-02 --end-date 2024-11-04 --custodian-gap 1:2024-11-03..2024-11-03")
            .Select(o => NodaTime.Instant.FromDateTimeUtc(o.Utc).InZone(zone).Date.Day);

        Assert.Equal([2, 4], days.Distinct().Order());
    }

    private static List<int> Absent(IEnumerable<Observation> observations)
        => [.. Enumerable.Range(1, 30).Except(observations.Select(o => o.Utc.Day))];

    private static List<Observation> Observe(string arguments)
    {
        var observations = new List<Observation>();
        foreach (var member in RawReadbackTests.Read(RawReadbackTests.Generate(arguments)))
        {
            string owner = member.Name.Split('/')[0];
            string type = Path.GetExtension(member.Name).TrimStart('.');
            void Add(DateTimeOffset at, bool maya = false) => observations.Add(new Observation(owner, type, at.UtcDateTime, maya));
            switch (type)
            {
                case "pst":
                    using (var file = PstFile.Open(member.Content))
                    {
                        foreach (var folder in file.Store.IpmSubtree!.Folders)
                        {
                            foreach (var item in folder.EnumerateItems())
                            {
                                var at = folder.DisplayName == "Inbox" ? item.MessageDeliveryTime : item.ClientSubmitTime;
                                Add(
                                    new DateTimeOffset(at!.Value.Ticks, TimeSpan.Zero),
                                    item.SenderEmailAddress == Maya || item.Recipients.Any(r => r.EmailAddress == Maya));
                            }
                        }
                    }

                    break;
                case "rsmf":
                    using (var manifest = JsonDocument.Parse(RawReadbackTests.Part(
                        RawReadbackTests.BundleZip(System.Text.Encoding.UTF8.GetString(member.Content)), "rsmf_manifest.json")))
                    {
                        foreach (var item in manifest.RootElement.GetProperty("events").EnumerateArray())
                        {
                            Add(item.GetProperty("timestamp").GetDateTimeOffset());
                        }
                    }

                    break;
                case "eml":
                    string mail = System.Text.Encoding.UTF8.GetString(member.Content);
                    bool sent = Header(mail, "From").Contains(owner, StringComparison.Ordinal);
                    Add(DateTimeOffset.Parse(
                        (sent ? Header(mail, "Date") : Header(mail, "Received").Split(';')[^1]).Trim(), CultureInfo.InvariantCulture));
                    break;
                case "docx":
                    Add(DateTimeOffset.Parse(
                        XDocument.Parse(RawReadbackTests.Part(member.Content, "docProps/core.xml"))
                            .Descendants(XName.Get("modified", "http://purl.org/dc/terms/")).Single().Value,
                        CultureInfo.InvariantCulture));
                    break;
                default:
                    break;
            }
        }

        return observations;
    }

    private static string Header(string mail, string name)
        => Regex.Match(mail, $"^{name}: (.*(?:\r\n[ \t].*)*)", RegexOptions.Multiline, TimeSpan.FromSeconds(1)).Groups[1].Value;
}
