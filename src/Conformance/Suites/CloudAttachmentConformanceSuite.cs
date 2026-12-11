using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Zipper.Emails;
using Zipper.LoadFiles;

namespace Zipper.Conformance;

internal static class CloudAttachmentConformanceSuite
{
    private const string BaseShareUrl = "https://contoso.sharepoint.com/sites/legal/Shared%20Documents/";
    private const string Alice = "alice@example.invalid";
    private const string Bob = "bob@example.invalid";
    private const string Charlie = "charlie@example.invalid";

    private static readonly DateTime FixedUtc = new(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly MimeRealismOptions HtmlRealism = new() { IsEnabled = true, MultipartAlternative = true };
    private static readonly string[] Columns = ["DOCID", "BEGATTACH", "ENDATTACH", "PARENTDOCID", "CUSTODIAN", "STORAGE_OWNER", "PATH"];

    internal static readonly string[] Keys =
    [
        "cloud-valid-html-v1-v2-drift",
        "cloud-plaintext-dropped",
        "cloud-links-50-vs-51",
        "cloud-url-2048-vs-2049",
        "cloud-body-100k-cutoff",
        "cloud-safelinks-vs-malformed",
        "cloud-quoted-reply-drop",
        "cloud-stale-404-403-moved",
        "cloud-three-party-custodian",
    ];

    internal static Dictionary<string, byte[]> Build(string key, int seed, out object expected)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var docId = string.Create(CultureInfo.InvariantCulture, $"CLD{(uint)seed:X8}");
        var v1Bytes = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"cloud-v1-payload-{seed}\n"));
        var v2Bytes = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"cloud-v2-payload-{seed}\n"));
        var v1Sha = Convert.ToHexStringLower(SHA256.HashData(v1Bytes));
        var v2Sha = Convert.ToHexStringLower(SHA256.HashData(v2Bytes));

        var (htmlBody, plainBody, from, to, custodian, storageOwner, extracted, dropped, reason, includeV1V2) =
            BuildScenario(key, seed);

        if (includeV1V2)
        {
            files["CLOUD_OBJECTS/doc_v1.txt"] = v1Bytes;
            files["CLOUD_OBJECTS/doc_v2.txt"] = v2Bytes;
        }
        else if (extracted > 0)
        {
            files["CLOUD_OBJECTS/doc_v1.txt"] = v1Bytes;
        }

#pragma warning disable S2245 // Synthetic conformance metadata and MIME boundaries consume only this replay seed.
        var random = new Random(seed);
#pragma warning restore S2245
        var email = new Email
        {
            From = from,
            To = to,
            Subject = $"Cloud attachment {key} ({seed})",
            SentDate = FixedUtc,
            Body = plainBody,
            HtmlBody = htmlBody,
        };
        files["message.eml"] = EmailSerializer.ToEml(email, null, random, htmlBody is not null ? HtmlRealism : null);

        var rows = BuildDatRows(docId, custodian, storageOwner, files.Keys);
        var serializer = new DatSerializer();
        var dat = new StringBuilder("\uFEFF").Append(serializer.RenderHeader(Columns)).Append("\r\n");
        foreach (var row in rows)
        {
            dat.Append(serializer.RenderRecord(new LoadFileRecord { Columns = Columns, Values = row })).Append("\r\n");
        }
        files["family.dat"] = Encoding.UTF8.GetBytes(dat.ToString());

        expected = new
        {
            extractedLinks = extracted,
            droppedLinks = dropped,
            reason,
            v1Sha256 = includeV1V2 ? v1Sha : string.Empty,
            v2Sha256 = includeV1V2 ? v2Sha : string.Empty,
            messageCustodian = custodian,
            storageOwner,
        };
        return files;
    }

    private static List<string[]> BuildDatRows(string docId, string custodian, string storageOwner, IEnumerable<string> keys)
    {
        var cloudFiles = keys.Where(k => k.StartsWith("CLOUD_OBJECTS/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        var endAttach = cloudFiles.Count > 0 ? $"{docId}-{cloudFiles.Count:D2}" : docId;
        var rows = new List<string[]> { new[] { docId, docId, endAttach, string.Empty, custodian, storageOwner, "message.eml" } };
        for (int i = 0; i < cloudFiles.Count; i++)
        {
            var childId = string.Create(CultureInfo.InvariantCulture, $"{docId}-{i + 1:D2}");
            rows.Add([childId, docId, endAttach, docId, custodian, storageOwner, cloudFiles[i]]);
        }
        return rows;
    }

    private static (
        string? HtmlBody,
        string PlainBody,
        string From,
        string To,
        string Custodian,
        string StorageOwner,
        int Extracted,
        int Dropped,
        string Reason,
        bool IncludeV1V2) BuildScenario(string key, int seed)
    {
        var link = $"{BaseShareUrl}doc_{seed}.txt";
        return key switch
        {
            "cloud-valid-html-v1-v2-drift" => (
                $"<html><body><p>Review <a href=\"{link}\">doc_v1.txt</a> (updated to v2).</p></body></html>",
                $"Review {link}",
                Alice, Bob, Bob, Alice, 1, 0, "v1-v2-drift", true),

            "cloud-plaintext-dropped" => (
                null,
                $"Plain text only link: {link}",
                Alice, Bob, Bob, Alice, 0, 1, "plaintext", false),

            "cloud-links-50-vs-51" => (
                BuildFiftyOneLinksHtml(seed),
                "51 cloud links attached.",
                Alice, Bob, Bob, Alice, 50, 1, "link-limit-50", false),

            "cloud-url-2048-vs-2049" => (
                BuildUrlLengthCliffHtml(seed),
                "URL length cliff 2048 vs 2049.",
                Alice, Bob, Bob, Alice, 1, 1, "url-length-2048", false),

            "cloud-body-100k-cutoff" => (
                BuildBody100kCutoffHtml(seed),
                "Body 100k cutoff.",
                Alice, Bob, Bob, Alice, 1, 1, "body-100k-cutoff", false),

            "cloud-safelinks-vs-malformed" => (
                $"<html><body><a href=\"https://nam01.safelinks.protection.outlook.com/?url={Uri.EscapeDataString(link)}\">safe</a> <a href=\"https://[malformed-host/doc\">bad</a></body></html>",
                "SafeLinks vs malformed.",
                Alice, Bob, Bob, Alice, 1, 1, "malformed-url", false),

            "cloud-quoted-reply-drop" => (
                $"<html><body><p>New reply: <a href=\"{link}\">active</a></p><blockquote class=\"quoted-reply\"><a href=\"{BaseShareUrl}quoted_{seed}.txt\">quoted</a></blockquote></body></html>",
                "Quoted reply drop.",
                Alice, Bob, Bob, Alice, 1, 1, "quoted-reply", false),

            "cloud-stale-404-403-moved" => (
                $"<html><body><a href=\"{BaseShareUrl}404-deleted.txt\">deleted</a> <a href=\"{BaseShareUrl}403-denied.txt\">denied</a> <a href=\"{BaseShareUrl}moved-renamed.txt\">moved</a></body></html>",
                "Stale cloud links.",
                Alice, Bob, Bob, Alice, 0, 3, "stale-links", false),

            "cloud-three-party-custodian" => (
                $"<html><body><p>Sharing Charlie's OneDrive file: <a href=\"https://contoso-my.sharepoint.com/personal/charlie_example_invalid/Documents/plan_{seed}.txt\">plan</a></p></body></html>",
                "Three-party custodian.",
                Alice, Bob, Bob, Charlie, 1, 0, "three-party-custodian", false),

            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
    }

    private static string BuildFiftyOneLinksHtml(int seed)
    {
        var sb = new StringBuilder("<html><body>");
        for (int i = 1; i <= 51; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<a href=\"{BaseShareUrl}item_{seed}_{i:D2}.txt\">item-{i}</a> ");
        }
        return sb.Append("</body></html>").ToString();
    }

    private static string BuildUrlLengthCliffHtml(int seed)
    {
        var prefix = $"{BaseShareUrl}len_{seed}?p=";
        var exact2048 = prefix + new string('a', 2048 - prefix.Length);
        var over2049 = prefix + new string('b', 2049 - prefix.Length);
        return $"<html><body><a href=\"{exact2048}\">ok</a> <a href=\"{over2049}\">too-long</a></body></html>";
    }

    private static string BuildBody100kCutoffHtml(int seed)
    {
        var before = $"<html><body><a href=\"{BaseShareUrl}before_{seed}.txt\">before</a><p>";
        var padding = new string('x', 100_000 - before.Length + 16);
        return $"{before}{padding}</p><a href=\"{BaseShareUrl}after_{seed}.txt\">after</a></body></html>";
    }
}
