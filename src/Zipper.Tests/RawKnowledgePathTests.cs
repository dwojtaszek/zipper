using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

/// <summary>
/// Traces in delivered evidence how each author came to know what they answered (#1857). Expected figures
/// come from the sealed key, never from the planner.
/// </summary>
[Collection("ConsoleTests")]
public class RawKnowledgePathTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private sealed record Mail(
        string Root, string Id, string Parent, string From, string Subject, DateTimeOffset Sent, string Body, IReadOnlyList<decimal> Nets);

    [Theory]
    [InlineData("corporate-discovery")]
    [InlineData("criminal-prosecution")]
    [InlineData("drug-discovery")]
    public void DeliveredMail_ShowsHowTheApproverKnew(string matter)
    {
        var (mails, key) = Collect(matter);

        Check(mails, key);
    }

    [Theory]
    [InlineData("premature", "answers mail sent later")]
    [InlineData("wrong recipient", "never received")]
    [InlineData("unrelated challenge", "answers another matter")]
    [InlineData("contradiction", "does not state the approved figures")]
    [InlineData("stale workbook", "carries a stale total")]
    public void OneBrokenRelationship_IsNamed(string defect, string expected)
    {
        var (mails, key) = Collect("corporate-discovery");
        var reply = mails.First(m => m.Subject.StartsWith("Re: ", StringComparison.Ordinal));
        List<Mail> Change(Func<Mail, bool> which, Func<Mail, Mail> change) => [.. mails.Select(m => which(m) ? change(m) : m)];

        var broken = defect switch
        {
            "premature" => Change(m => m.Id == reply.Id, m => m with { Sent = m.Sent.AddDays(-30) }),
            "wrong recipient" => [.. mails.Where(m => m.Id != reply.Parent || m.Root != reply.From)],
            "unrelated challenge" => Change(m => m.Id == reply.Parent, m => m with { Subject = "Kestrel Foods renewal" }),
            "contradiction" => Change(m => m.Id == reply.Id, m => m with { Body = "Approved at 10%. That is USD 90,000." }),
            _ => Change(m => m.Sent > reply.Sent && m.Nets.Count > 0, m => m with { Nets = [key.DraftNet] }),
        };

        var failure = Assert.Throws<InvalidDataException>(() => Check(broken, key));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("corporate-discovery")]
    [InlineData("criminal-prosecution")]
    [InlineData("drug-discovery")]
    public void SealedClaims_FirstAppearWhenAndWhereTheChronologySays(string matter)
    {
        var (statements, claims) = Statements(matter);

        CheckChronology(statements, claims);

        // The same records fail once one of them states its claim a day early.
        var early = statements.First(s => s.Text.Contains(claims[0].Marker, StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => CheckChronology([.. statements, early with { Sent = early.Sent.AddDays(-1) }], claims));
    }

    private sealed record Statement(string Root, DateTimeOffset Sent, string Text);

    private sealed record Claim(string Name, string Marker, DateTimeOffset First, IReadOnlyList<string> Knowers);

    private static void CheckChronology(IReadOnlyList<Statement> statements, IReadOnlyList<Claim> claims)
    {
        foreach (var claim in claims)
        {
            var holding = statements.Where(s => s.Text.Contains(claim.Marker, StringComparison.Ordinal)).ToList();
            if (holding.Count == 0 || holding.Min(s => s.Sent) != claim.First)
            {
                throw new InvalidDataException($"'{claim.Name}' is not first stated at {claim.First:O}.");
            }

            var stranger = holding.FirstOrDefault(s => !claim.Knowers.Contains(s.Root.Split('.')[0], StringComparer.Ordinal));
            if (stranger is not null)
            {
                throw new InvalidDataException($"'{claim.Name}' reached {stranger.Root}.");
            }
        }
    }

    // Every mail body and chat message, with the Custodian Root that holds it.
    private static (IReadOnlyList<Statement> Statements, IReadOnlyList<Claim> Claims) Statements(string matter)
    {
        using var sealedKey = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(RepoRootFinder.Find(), "tests", "raw-collections", matter + ".expected.json")));
        var claims = sealedKey.RootElement.GetProperty("chronology").EnumerateArray()
            .Select(c => new Claim(
                c.GetProperty("claim").GetString()!,
                c.GetProperty("marker").GetString()!,
                c.GetProperty("first").GetDateTimeOffset(),
                [.. c.GetProperty("knowers").EnumerateArray().Select(k => k.GetString()!)]))
            .ToList();

        var statements = new List<Statement>();
        Generate(matter, "eml:3,rsmf:1", archive =>
        {
            foreach (var entry in archive.Entries.Where(e => e.Name.EndsWith(".eml", StringComparison.Ordinal)))
            {
                var mail = Parse(entry);
                statements.Add(new Statement(mail.Root, mail.Sent, mail.Body));
            }

            foreach (var entry in archive.Entries.Where(e => e.Name.EndsWith(".rsmf", StringComparison.Ordinal)))
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                string package = Regex.Match(
                    reader.ReadToEnd(), "filename=\"rsmf.zip\"\r\n\r\n([A-Za-z0-9+/=\r\n]+)", RegexOptions.None, Timeout).Groups[1].Value;
                using var chat = new ZipArchive(new MemoryStream(Convert.FromBase64String(package)), ZipArchiveMode.Read);
                using var manifest = JsonDocument.Parse(chat.GetEntry("rsmf_manifest.json")!.Open());
                foreach (var e in manifest.RootElement.GetProperty("events").EnumerateArray())
                {
                    if (e.TryGetProperty("body", out var body))
                    {
                        statements.Add(new Statement(entry.FullName.Split('/')[0], e.GetProperty("timestamp").GetDateTimeOffset(), body.GetString()!));
                    }
                }
            }
        });
        return (statements, claims);
    }

    private static void Generate(string matter, string types, Action<ZipArchive> read)
    {
        string target = $"raw-knowledge-{Guid.NewGuid():N}";
        try
        {
            var (exit, _, errors) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
            {
                var modules = CliModules.Create();
                Assert.True(modules.Parse(
                    $"--raw-matter {matter} --count 40 --custodian-count 4 --types {types} --attachment-rate 100 --with-threading --seed 42 --output-path {target}".Split(' ')));
                return RawCollectionCliWorkflow.Run(modules);
            });
            Assert.True(exit == 0, errors);
            using var archive = ZipFile.OpenRead(Path.Combine(target, $"raw_{matter}_42.zip"));
            read(archive);
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
    }

    private static void Check(IReadOnlyList<Mail> mails, Key key)
    {
        static void Require(bool ok, Mail mail, string failure)
        {
            if (!ok)
            {
                throw new InvalidDataException($"{mail.Root} {mail.Id}: {failure}");
            }
        }

        var answers = mails.Where(m => m.Parent.Length > 0).ToList();
        var replies = answers.Where(m => !m.Subject.StartsWith("Fwd: ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(replies);
        foreach (var reply in answers)
        {
            var held = mails.FirstOrDefault(m => m.Id == reply.Parent && m.Root == reply.From);
            Require(held is not null, reply, $"{reply.From} never received the mail answered");
            Require(held!.Sent < reply.Sent, reply, "answers mail sent later");
            Require(reply.Subject == "Re: " + held.Subject || reply.Subject == "Fwd: " + held.Subject, reply, "answers another matter");
            Require(
                !replies.Contains(reply)
                    || reply.Body.Contains($"{key.ApprovedRate}%", StringComparison.Ordinal)
                    && reply.Body.Contains(key.ApprovedNet.ToString("N0", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal),
                reply,
                "does not state the approved figures");
        }

        var approved = replies.Min(m => m.Sent);
        foreach (var mail in mails.Where(m => m.Nets.Count > 0))
        {
            var net = mail.Sent < approved ? key.DraftNet : key.ApprovedNet;
            Require(mail.Nets.All(n => n == net), mail, "carries a stale total");
        }

        Assert.Contains(mails, m => m.Sent > approved && m.Nets.Count > 0);
    }

    private sealed record Key(int ApprovedRate, decimal DraftNet, decimal ApprovedNet);

    private static (IReadOnlyList<Mail> Mails, Key Key) Collect(string matter)
    {
        var path = Path.Combine(RepoRootFinder.Find(), "tests", "raw-collections", matter + ".expected.json");
        using var sealedKey = JsonDocument.Parse(File.ReadAllText(path));
        var answer = sealedKey.RootElement.GetProperty("answer");
        var key = new Key(
            answer.GetProperty("approvedRate").GetInt32(), answer.GetProperty("draftNet").GetDecimal(), answer.GetProperty("approvedNet").GetDecimal());

        var mails = new List<Mail>();
        Generate(matter, "eml:3,xlsx:1", archive => mails.AddRange(archive.Entries.Where(e => e.Name.EndsWith(".eml", StringComparison.Ordinal)).Select(Parse)));
        return (mails, key);
    }

    private static Mail Parse(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        string text = reader.ReadToEnd().Replace("\r\n ", " ", StringComparison.Ordinal);
        string Header(string name) => Regex.Match(text, $"^{name}: (.*)\r$", RegexOptions.Multiline, Timeout).Groups[1].Value;
        string from = Regex.Match(Header("From"), "<(.*)>", RegexOptions.None, Timeout).Groups[1].Value;

        var parts = Regex.Matches(
            text, "Content-Transfer-Encoding: base64\r\n(?:Content-Disposition: (attachment)[^\r]*\r\n)?\r\n([A-Za-z0-9+/=\r\n]+)", RegexOptions.None, Timeout);
        string body = Encoding.UTF8.GetString(Convert.FromBase64String(parts.First(p => !p.Groups[1].Success).Groups[2].Value));
        var nets = parts.Where(p => p.Groups[1].Success)
            .Select(p => Net(Convert.FromBase64String(p.Groups[2].Value)))
            .OfType<decimal>()
            .ToList();

        // The quoted history of a reply is not something its author states.
        body = body.Split("\r\nOn ")[0];
        return new Mail(
            entry.FullName.Split('/')[0],
            Header("Message-ID"),
            Header("In-Reply-To"),
            from,
            Header("Subject"),
            DateTimeOffset.Parse(Header("Date"), System.Globalization.CultureInfo.InvariantCulture),
            body,
            nets);
    }

    // The last row of a forecast sheet is the net figure; other attachments have none.
    private static decimal? Net(byte[] attachment)
    {
        using var archive = new ZipArchive(new MemoryStream(attachment), ZipArchiveMode.Read);
        if (archive.GetEntry("xl/workbook.xml") is null)
        {
            return null;
        }

        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(attachment));
        var cell = book.Worksheets.First().Cell("B4");
        return cell.HasFormula ? (decimal)cell.Value.GetNumber() : null;
    }
}
