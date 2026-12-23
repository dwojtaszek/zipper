using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using Zipper.AnswerKey;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class AnswerKeyNearMissTests : TempDirectoryTestBase
{
    [Fact]
    public void AnswerKey_NearMiss_DiffersInOneComponent()
    {
        const int seed = 42;
        const int count = 100;
        const int rate = 20;
        const double attachmentRate = 30;
        var plan = AnswerKeyPlanner.Create(seed, count, rate);
        var seen = new HashSet<AnswerKeyNearMissKind>();

        foreach (var record in plan.Records.Where(item => item.IsNearMiss))
        {
            var kind = record.NearMissKind!.Value;
            seen.Add(kind);
            var miss = AnswerKeyEmailBuilder.Create(seed, count, rate, record, attachmentRate);
            var original = AnswerKeyEmailBuilder.Create(
                seed, count, rate, plan[record.ResemblesRecordNumber!.Value], attachmentRate);
            var missKey = RelativityTestHashes.Key(miss);
            var originalKey = RelativityTestHashes.Key(original);
            Assert.Equal(ExpectedComponent(kind), DifferingComponent(originalKey, missKey));
        }

        Assert.Equal(Enum.GetValues<AnswerKeyNearMissKind>().ToHashSet(), seen);
    }

    [Fact]
    public void AnswerKey_NearMiss_HasOwnMessageId()
    {
        const int seed = 42;
        const int count = 100;
        const int rate = 20;
        var plan = AnswerKeyPlanner.Create(seed, count, rate);

        foreach (var record in plan.Records.Where(item => item.IsNearMiss))
        {
            var miss = AnswerKeyEmailBuilder.Create(seed, count, rate, record, attachmentRate: 30);
            var original = AnswerKeyEmailBuilder.Create(
                seed, count, rate, plan[record.ResemblesRecordNumber!.Value], attachmentRate: 30);
            Assert.Equal(AnswerKeyPlanner.FormatMessageId(record.RecordNumber, seed), miss.Email.MessageId);
            Assert.Equal(
                AnswerKeyPlanner.FormatMessageId(record.ResemblesRecordNumber!.Value, seed),
                original.Email.MessageId);
            Assert.NotEqual(original.Email.MessageId, miss.Email.MessageId);
        }
    }

    [Fact]
    public async Task AnswerKey_SearchTerms_ExactHitList()
    {
        var generated = await GenerateAsync("terms");
        using var document = JsonDocument.Parse(generated.AnswerKeyJson);
        foreach (var termEntry in document.RootElement.GetProperty("searchTerms").EnumerateArray())
        {
            string term = termEntry.GetProperty("term").GetString()!.Trim('"');
            var expected = termEntry.GetProperty("documents").EnumerateArray()
                .Select(item => item.GetString()!)
                .ToHashSet(StringComparer.Ordinal);
            var pattern = new Regex(@"\b" + Regex.Escape(term) + @"\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            var found = generated.Texts
                .Where(pair => pattern.IsMatch(pair.Value))
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
            Assert.Equal(expected, found);
        }
    }

    [Fact]
    public async Task AnswerKey_SearchTerm_DecoyNotListed()
    {
        var generated = await GenerateAsync("decoy");
        using var document = JsonDocument.Parse(generated.AnswerKeyJson);
        var heliotrope = document.RootElement.GetProperty("searchTerms").EnumerateArray()
            .Single(entry => entry.GetProperty("term").GetString() == AnswerKeyContent.WordTerm);
        var listed = heliotrope.GetProperty("documents").EnumerateArray()
            .Select(item => item.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        var decoyPattern = new Regex(@"\b" + Regex.Escape(AnswerKeyContent.WordDecoy) + @"\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var decoys = generated.Texts
            .Where(pair => decoyPattern.IsMatch(pair.Value))
            .Select(pair => pair.Key)
            .ToList();
        Assert.NotEmpty(decoys);
        Assert.DoesNotContain(decoys, listed.Contains);
    }

    private async Task<(string AnswerKeyJson, Dictionary<string, string> Texts)> GenerateAsync(string name)
    {
        var output = Path.Combine(this.TempDir, name);
        Directory.CreateDirectory(output);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = output,
                FileCount = 100,
                FileType = "eml",
                Folders = 1,
                Concurrency = 1,
                WithText = true,
            },
            Metadata = new MetadataConfig
            {
                Seed = 42,
                AnswerKey = true,
                DuplicateRate = 20,
            },
            LoadFile = new LoadFileConfig { AttachmentRate = 30 },
        };

        var mode = new StandardMode((req, ct) => new ParallelFileGenerator().GenerateFilesAsync(req, ct));
        await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => mode.RunAsync(request, CancellationToken.None));

        var zipPath = Directory.GetFiles(output, "*.zip").Single();
        var answerPath = Directory.GetFiles(output, "*_answer_key.json").Single();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var nameOnly = entry.FullName.Replace('\\', '/');
            if (!nameOnly.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                || nameOnly.Contains("_attachment", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fileName = Path.GetFileNameWithoutExtension(nameOnly);
            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            texts["DOC" + fileName] = reader.ReadToEnd();
        }

        return (File.ReadAllText(answerPath), texts);
    }

    private static string ExpectedComponent(AnswerKeyNearMissKind kind) => kind switch
    {
        AnswerKeyNearMissKind.BodyWord => "body",
        AnswerKeyNearMissKind.SubjectCase or AnswerKeyNearMissKind.SentSecond => "header",
        AnswerKeyNearMissKind.Recipient or AnswerKeyNearMissKind.Bcc => "recipient",
        AnswerKeyNearMissKind.Attachment => "attachment",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static string DifferingComponent(
        (string Body, string Header, string Recipient, string Attachment) original,
        (string Body, string Header, string Recipient, string Attachment) miss)
    {
        var differences = new List<string>();
        if (original.Body != miss.Body)
        {
            differences.Add("body");
        }

        if (original.Header != miss.Header)
        {
            differences.Add("header");
        }

        if (original.Recipient != miss.Recipient)
        {
            differences.Add("recipient");
        }

        if (original.Attachment != miss.Attachment)
        {
            differences.Add("attachment");
        }

        return Assert.Single(differences);
    }

    private static class RelativityTestHashes
    {
        internal static (string Body, string Header, string Recipient, string Attachment) Key(
            AnswerKeyGeneratedEmail generated)
        {
            var email = generated.Email;
            var body = UnicodeSha256(StripBody(email.Body));
            var (senderName, senderEmail) = ParseMailbox(email.From);
            var header = UnicodeSha256(string.Join(
                "\r\n",
                email.Subject,
                senderName,
                senderEmail,
                ClientSubmitTime(email.SentDate)));
            var recipientParts = new StringBuilder();
            foreach (var headerName in new[] { email.To, email.Cc, email.Bcc })
            {
                foreach (var address in SplitAddresses(headerName))
                {
                    var (name, mailbox) = ParseMailbox(address);
                    recipientParts.Append(name).Append("\r\n").Append(mailbox).Append("\r\n");
                }
            }

            var recipient = UnicodeSha256(recipientParts.ToString());
            var attachment = AttachmentHash(generated.Attachment?.Content);
            return (body, header, recipient, attachment);
        }

        private static string StripBody(string body)
            => string.IsNullOrEmpty(body) ? string.Empty : body.Replace("\r", "", StringComparison.Ordinal)
                .Replace("\n", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal)
                .Replace("\t", "", StringComparison.Ordinal);

        private static string ClientSubmitTime(DateTime sent)
            => sent.ToString("M/d/yyyy hh:mm:ss tt", CultureInfo.InvariantCulture);

        private static IEnumerable<string> SplitAddresses(string? header)
        {
            if (string.IsNullOrWhiteSpace(header))
            {
                yield break;
            }

            foreach (var part in header.Split(','))
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0)
                {
                    yield return trimmed;
                }
            }
        }

        private static (string Name, string Email) ParseMailbox(string value)
        {
            value = value.Trim();
            int lt = value.IndexOf('<', StringComparison.Ordinal);
            int gt = value.IndexOf('>', StringComparison.Ordinal);
            if (lt >= 0 && gt > lt)
            {
                return (value[..lt].Trim().Trim('"'), value[(lt + 1)..gt].Trim());
            }

            return (string.Empty, value);
        }

        private static string AttachmentHash(byte[]? blob)
        {
            if (blob is null || blob.Length == 0)
            {
                return UnicodeSha256(string.Empty);
            }

            return UnicodeSha256(Convert.ToHexString(SHA256.HashData(blob)).ToLowerInvariant());
        }

        private static string UnicodeSha256(string text)
            => Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(text))).ToLowerInvariant();
    }
}
