using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

/// <summary>Reads the finished archive with readers that share no code with the writers (#1842).</summary>
[Collection("ConsoleTests")]
public class RawCorporateFixtureTests
{
    [Theory]
    [InlineData("criminal-prosecution", "orrinfield.example", "24000.00", "36000.00", "Supported")]
    [InlineData("drug-discovery", "veltrane.example", "150000.00", "200000.00", "Released")]
    public void OtherMatters_HoldTheirOwnFiguresAndMailDomain(string matter, string domain, string draftNet, string approvedNet, string label)
    {
        string target = $"raw-fixture-{Guid.NewGuid():N}";
        string line = $"--raw-matter {matter} --count 12 --custodian-count 6 --types eml:1,xlsx:1 --seed 42 --output-path {target}";
        try
        {
            var (exit, _, _) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
            {
                var modules = CliModules.Create();
                Assert.True(modules.Parse(line.Split(' ')));
                return RawCollectionCliWorkflow.Run(modules);
            });
            Assert.Equal(0, exit);

            using var archive = ZipFile.OpenRead(Path.Combine(target, $"raw_{matter}_42.zip"));
            var nets = archive.Entries.Where(entry => entry.Name.EndsWith(".xlsx", StringComparison.Ordinal))
                .Select(entry => Bytes(entry)).Where(book => Holds(book, label))
                .Select(book => Net(book, label)).ToHashSet(StringComparer.Ordinal);
            Assert.Subset(nets, new HashSet<string>([draftNet, approvedNet], StringComparer.Ordinal));
            Assert.Contains(approvedNet, nets);

            var mails = archive.Entries.Where(entry => entry.Name.EndsWith(".eml", StringComparison.Ordinal))
                .Select(entry => System.Text.Encoding.ASCII.GetString(Bytes(entry))).ToList();
            Assert.All(mails, mail =>
            {
                Assert.Contains($"@{domain}>", mail, StringComparison.Ordinal);
                Assert.DoesNotContain("halvard", mail, StringComparison.OrdinalIgnoreCase);
            });
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    public void TwoCustodians_HoldTheDraftChainAndTheEditedWorkbook(int attachmentRate)
    {
        string target = $"raw-fixture-{Guid.NewGuid():N}";
        string line = $"--raw-matter corporate-discovery --count 4 --custodian-count 2 --types eml:1,xlsx:1 --attachment-rate {attachmentRate} --seed 42 --output-path {target}";
        try
        {
            var (exit, _, _) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
            {
                var modules = CliModules.Create();
                Assert.True(modules.Parse(line.Split(' ')));
                return RawCollectionCliWorkflow.Run(modules);
            });
            Assert.Equal(0, exit);

            using var archive = ZipFile.OpenRead(Path.Combine(target, "raw_corporate-discovery_42.zip"));
            var books = archive.Entries.Where(entry => entry.Name.EndsWith(".xlsx", StringComparison.Ordinal))
                .Select(entry => Bytes(entry)).ToDictionary(book => Net(book));
            var mails = archive.Entries.Where(entry => entry.Name.EndsWith(".eml", StringComparison.Ordinal))
                .Select(entry => System.Text.Encoding.ASCII.GetString(Bytes(entry))).ToList();

            Assert.Equal(["88000.00", "92000.00"], books.Keys.Order(StringComparer.Ordinal));
            Assert.Equal([0.12, 0.08], new[] { books["88000.00"], books["92000.00"] }.Select(book =>
            {
                using var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(book));
                return workbook.Worksheets.First().Cell("B3").Value.GetNumber();
            }));
            Assert.Equal(2, mails.Count);
            Assert.Single(mails.Select(mail => Header(mail, "Message-ID")).Distinct(StringComparer.Ordinal));
            Assert.Single(mails, mail => mail.Contains("\r\nReceived:", StringComparison.Ordinal) || mail.StartsWith("Received:", StringComparison.Ordinal));
            var attached = mails.SelectMany(Attachments).ToList();
            Assert.Equal(attachmentRate == 0 ? 0 : 2, attached.Count);
            Assert.All(attached, bytes => Assert.Equal(SHA256.HashData(books["88000.00"]), SHA256.HashData(bytes)));
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }

    private static byte[] Bytes(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string Net(byte[] workbook, string label = "Net")
    {
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(workbook));
        return book.Worksheets.First().CellsUsed().First(cell => cell.GetString() == label)
            .CellRight().GetDouble().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool Holds(byte[] workbook, string label)
    {
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(workbook));
        return book.Worksheets.First().CellsUsed().Any(cell => cell.GetString() == label);
    }

    private static string Header(string mail, string name)
        => Regex.Match(mail, $"^{name}: (.*)\r$", RegexOptions.Multiline, TimeSpan.FromSeconds(1)).Groups[1].Value;

    private static IEnumerable<byte[]> Attachments(string mail)
        => Regex.Matches(mail, "Content-Disposition: attachment.*?\r\n\r\n(.*?)\r\n--", RegexOptions.Singleline, TimeSpan.FromSeconds(1))
            .Select(match => Convert.FromBase64String(match.Groups[1].Value));
}
