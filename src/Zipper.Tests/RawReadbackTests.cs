using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

/// <summary>
/// Reads a finished Raw Collection with no writer code and reports the first broken invariant (#1842).
/// The inventory is written here by hand, not taken from the planner.
/// </summary>
[Collection("ConsoleTests")]
public class RawReadbackTests
{
    private static readonly string[] Roots =
    [
        "lena.ortiz@halvard.example", "maya.chen@halvard.example", "omar.bell@halvard.example", "priya.nair@halvard.example",
    ];

    private static readonly string[] NineTypes = ["docx", "eml", "odp", "ods", "odt", "pdf", "pptx", "rsmf", "xlsx"];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private static readonly Lazy<byte[]> NineFiles = new(() => Generate(
        "--count 9 --custodian-count 4 --attachment-rate 100 --types " + string.Join(',', NineTypes.Select(type => type + ":1"))));

    internal sealed record Member(string Name, DateTimeOffset Modified, byte[] Content);

    [Fact]
    public void NineFileMix_MatchesTheHandWrittenInventory()
    {
        var members = Read(NineFiles.Value);

        Verify(members, Roots, NineTypes.ToDictionary(type => type, _ => 1, StringComparer.Ordinal));
    }

    [Fact]
    public void SevenBundles_CoverEverySourceOnce()
    {
        var members = Read(Generate("--count 7 --custodian-count 4 --types rsmf:1"));

        Verify(members, Roots, new Dictionary<string, int>(StringComparer.Ordinal) { ["rsmf"] = 7 });
        var platforms = members.Where(m => !m.Name.EndsWith('/'))
            .Select(m => Regex.Match(Encoding.UTF8.GetString(m.Content), "X-RSMF-Application: (.*)\r", RegexOptions.None, Timeout).Groups[1].Value)
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            ["AI Assistant (Document Review)", "AI Assistant (General)", "Enterprise Channels", "Mobile Rich Messaging", "Mobile SMS/MMS", "Team Messaging", "Workspace Spaces"],
            platforms);
    }

    [Fact]
    public void SevenBundles_ShowWhatSetsEachSourceApart()
    {
        var marks = Read(Generate("--count 7 --custodian-count 4 --types rsmf:1"))
            .Where(m => !m.Name.EndsWith('/'))
            .Select(m => Encoding.UTF8.GetString(m.Content))
            .ToDictionary(
                envelope => Regex.Match(envelope, "X-RSMF-Application: (.*)\r", RegexOptions.None, Timeout).Groups[1].Value,
                envelope => Part(BundleZip(envelope), "rsmf_manifest.json"),
                StringComparer.Ordinal);

        foreach (var (platform, expected) in new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Enterprise Channels"] = "edits,parent",
            ["Workspace Spaces"] = "join,leave,parent",
            ["Team Messaging"] = "attachments,edits,parent,reactions",
            ["Mobile SMS/MMS"] = "attachments,direction",
            ["Mobile Rich Messaging"] = "attachments,direction,reactions",
            ["AI Assistant (General)"] = "assistant",
            ["AI Assistant (Document Review)"] = "assistant",
        })
        {
            using var manifest = JsonDocument.Parse(marks[platform]);
            var events = manifest.RootElement.GetProperty("events").EnumerateArray().ToList();
            var seen = events.SelectMany(e => e.EnumerateObject().Select(p => p.Name)
                    .Append(e.GetProperty("type").GetString()!)
                    .Append(string.Equals(e.GetProperty("participant").GetString(), "assistant", StringComparison.Ordinal) ? "assistant" : string.Empty))
                .Where(name => name is "edits" or "parent" or "join" or "leave" or "attachments" or "reactions" or "direction" or "assistant")
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);
            Assert.Equal((platform, expected), (platform, string.Join(',', seen)));
            Assert.Equal(50, events.Count);
        }
    }

    public static TheoryData<string, string> Mutations => new()
    {
        { "load file", "unexpected type .dat" },
        { "swapped root", "unknown root" },
        { "renamed extension", "content is not .doc" },
        { "entry time", "internal modified" },
        { "lost offset", "timestamp has no offset" },
        { "orphan event", "unknown participant" },
        { "event total", "X-RSMF-EventCount" },
        { "broken encoding", "not UTF-8" },
        { "missing file", "expected 1 .pdf" },
        { "swapped custodians", "is neither from nor to" },
        { "internal date", "internal modified" },
        { "blank creator", "missing creator" },
        { "orphan reply", "unknown parent event" },
    };

    [Theory]
    [MemberData(nameof(Mutations))]
    public void OneBrokenInvariant_IsNamed(string mutation, string expected)
    {
        var members = Read(NineFiles.Value);
        Member Find(string extension) => members.Single(m => m.Name.EndsWith(extension, StringComparison.Ordinal));
        void Replace(Member old, Member changed) => members[members.IndexOf(old)] = changed;
        void Bundle(Func<string, string> change)
        {
            var rsmf = Find(".rsmf");
            Replace(rsmf, rsmf with { Content = RewriteBundle(rsmf.Content, change) });
        }

        switch (mutation)
        {
            case "load file":
                members.Add(new Member(Roots[0] + "/loadfile.dat", Find(".pdf").Modified, [1]));
                break;
            case "swapped root":
                Replace(Find(".pdf"), Find(".pdf") with { Name = "nobody@halvard.example/x.pdf" });
                break;
            case "renamed extension":
                Replace(Find(".docx"), Find(".docx") with { Name = Find(".docx").Name[..^1] });
                break;
            case "entry time":
                Replace(Find(".xlsx"), Find(".xlsx") with { Modified = Find(".xlsx").Modified.AddHours(1) });
                break;
            case "lost offset":
                Bundle(json => Regex.Replace(json, @"(""timestamp"":""[^""]*?)\\u002B00:00", "$1", RegexOptions.None, Timeout));
                break;
            case "orphan event":
                Bundle(json => new Regex(@"""participant"":""[^""]*""", RegexOptions.None, Timeout).Replace(json, @"""participant"":""ghost""", 1));
                break;
            case "event total":
                var bundle = Find(".rsmf");
                Replace(bundle, bundle with { Content = ReplaceAscii(bundle.Content, "X-RSMF-EventCount: 50", "X-RSMF-EventCount: 49") });
                break;
            case "broken encoding":
                Replace(Find(".eml"), Find(".eml") with { Content = [.. Find(".eml").Content, 0xC3, 0x28] });
                break;
            case "swapped custodians":
                var mail = Find(".eml");
                string other = Roots.First(root => !Encoding.UTF8.GetString(mail.Content).Contains("<" + root + ">", StringComparison.Ordinal));
                Replace(mail, mail with { Name = other + mail.Name[mail.Name.IndexOf('/')..] });
                break;
            case "internal date":
                Replace(Find(".xlsx"), Find(".xlsx") with { Content = RewritePart(Find(".xlsx").Content, "docProps/core.xml", xml => Regex.Replace(xml, @"(<dcterms:modified[^>]*>)\d{4}", "${1}2019", RegexOptions.None, Timeout)) });
                break;
            case "blank creator":
                Replace(Find(".docx"), Find(".docx") with { Content = RewritePart(Find(".docx").Content, "docProps/core.xml", xml => Regex.Replace(xml, "<dc:creator>[^<]*</dc:creator>", "<dc:creator />", RegexOptions.None, Timeout)) });
                break;
            case "orphan reply":
                Bundle(json => new Regex(@"""participant"":", RegexOptions.None, Timeout).Replace(json, @"""parent"":""ghost"",""participant"":", 1));
                break;
            default:
                members.Remove(Find(".pdf"));
                break;
        }

        var failure = Assert.ThrowsAny<Exception>(() => Verify(members, Roots, NineTypes.ToDictionary(type => type, _ => 1, StringComparer.Ordinal)));
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReplacedAttachment_MatchesNoLooseFile()
    {
        var members = Read(Generate("--count 4 --custodian-count 2 --types eml:1,xlsx:1 --attachment-rate 100"));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["eml"] = 2, ["xlsx"] = 2 };
        Verify(members, Roots[1..3], counts);

        var mail = members.First(m => m.Name.EndsWith(".eml", StringComparison.Ordinal));
        var text = Encoding.UTF8.GetString(mail.Content);
        int body = text.IndexOf("\r\n\r\n", text.IndexOf("Content-Disposition: attachment", StringComparison.Ordinal), StringComparison.Ordinal) + 4;
        members[members.IndexOf(mail)] = mail with { Content = Encoding.UTF8.GetBytes(text[..body] + "AAAA" + text[(body + 4)..]) };

        var failure = Assert.Throws<InvalidDataException>(() => Verify(members, Roots[1..3], counts));
        Assert.Contains("matches no loose file", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DamagedContainer_IsUnreadable()
    {
        var zip = NineFiles.Value;

        Assert.Throws<InvalidDataException>(() => Read(zip[..^30]));

        // Ten bytes lost from the directory while the end record survives.
        var failure = Assert.Throws<InvalidDataException>(() => Read([.. zip[..^32], .. zip[^22..]]));
        Assert.Contains("central directory is truncated", failure.Message, StringComparison.Ordinal);

        var wrongCrc = (byte[])zip.Clone();
        wrongCrc[(int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(zip.Length - 6)) + 16] ^= 0xFF;
        failure = Assert.Throws<InvalidDataException>(() => Read(wrongCrc));
        Assert.Contains("CRC mismatch", failure.Message, StringComparison.Ordinal);
        var corrupt = (byte[])zip.Clone();
        int payload = 30 + BinaryPrimitives.ReadUInt16LittleEndian(corrupt.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(corrupt.AsSpan(28));
        corrupt[payload + 20] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => Read(corrupt));
    }

    [Theory]
    [InlineData("corporate-discovery", "halvard.example", "lena.ortiz,maya.chen,omar.bell,priya.nair")]
    [InlineData("criminal-prosecution", "orrinfield.example", "dana.reyes,ruth.adeyemi,sam.ilic,theo.marsh")]
    [InlineData("drug-discovery", "veltrane.example", "helen.duarte,ivan.rao,kofi.mensah,nora.lindqvist")]
    public void TenFileMix_IncludesOneMailboxForEveryMatter(string matter, string domain, string cast)
    {
        ArgumentNullException.ThrowIfNull(cast);
        var types = NineTypes.Append("pst").ToArray();
        var members = Read(Generate("--count 10 --custodian-count 4 --types " + string.Join(',', types.Select(type => type + ":1")), matter));
        Verify(members, [.. cast.Split(',').Select(name => $"{name}@{domain}")], types.ToDictionary(type => type, _ => 1, StringComparer.Ordinal));
        var store = Assert.Single(members, member => member.Name.EndsWith(".pst", StringComparison.Ordinal));
        Assert.Equal(500, RawContainerWalk.Walk(store.Name, store.Content, 4, 200_000_000).Count(item => item.Kind == "message"));
    }

    [SkippableTheory]
    [InlineData("corporate-discovery", "halvard.example", "lena.ortiz,maya.chen,omar.bell,priya.nair")]
    [InlineData("criminal-prosecution", "orrinfield.example", "dana.reyes,ruth.adeyemi,sam.ilic,theo.marsh")]
    [InlineData("drug-discovery", "veltrane.example", "helen.duarte,ivan.rao,kofi.mensah,nora.lindqvist")]
    public void FiftySixFileExample_HoldsEveryTypeForEveryMatter(string matter, string domain, string cast)
    {
        Skip.If(RawLegacyConverter.Find() is null, "LibreOffice is not installed.");
        ArgumentNullException.ThrowIfNull(cast);
        string[] once = ["pst", "odt", "ods", "odp", "doc", "docx", "pdf", "ppt", "pptx", "xls", "xlsx"];
        var members = Read(Generate(
            "--count 56 --folders 4 --languages de:25%,ja:15%,zh-Hans:10% --mixed-language-rate 25 --timezones auto"
            + $" --types {string.Join(',', once.Select(type => type + ":1"))},rsmf:3",
            matter));
        var counts = once.ToDictionary(type => type, _ => 4, StringComparer.Ordinal);
        counts["rsmf"] = 12;

        Verify(members, [.. cast.Split(',').Select(name => $"{name}@{domain}")], counts);

        var items = members.Where(m => !m.Name.EndsWith('/'))
            .SelectMany(m => RawContainerWalk.Walk(m.Name, m.Content, maxDepth: 4, maxBytes: 200_000_000))
            .ToList();
        Assert.Equal(2000, items.Count(i => i.Kind == "message"));
        Assert.Equal(600, items.Count(i => i.Kind == "event"));
    }

    internal static byte[] Generate(string arguments, string matter = "corporate-discovery")
    {
        string target = $"raw-readback-{Guid.NewGuid():N}";
        try
        {
            var (exit, _, errors) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
            {
                var modules = CliModules.Create();
                Assert.True(modules.Parse($"--raw-matter {matter} --seed 42 --output-path {target} {arguments}".Split(' ')));
                return RawCollectionCliWorkflow.Run(modules);
            });
            Assert.True(exit == 0, errors);
            return File.ReadAllBytes(Path.Combine(target, $"raw_{matter}_42.zip"));
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
    }

    /// <summary>Walks the central directory and checks each CRC and UT time, which ZipArchive does not.</summary>
    internal static List<Member> Read(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        var stamps = new List<DateTimeOffset>();
        int end = zip.Length - 22;
        int at = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(end + 16));
        if (at + BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(end + 12)) != end)
        {
            throw new InvalidDataException("central directory is truncated");
        }

        for (int i = 0; i < BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(end + 10)); i++)
        {
            int name = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 28));
            int extra = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 30));
            var field = zip.AsSpan(at + 46 + name, extra);
            while (BinaryPrimitives.ReadUInt16LittleEndian(field) != 0x5455)
            {
                field = field[(4 + BinaryPrimitives.ReadUInt16LittleEndian(field[2..]))..];
            }

            stamps.Add(DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt32LittleEndian(field[5..])));
            at += 46 + name + extra + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 32));
        }

        return archive.Entries.Select((entry, i) =>
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var content = buffer.ToArray();
            var crc = new ICSharpCode.SharpZipLib.Checksum.Crc32();
            crc.Update(content);
            if ((uint)crc.Value != entry.Crc32)
            {
                throw new InvalidDataException($"{entry.FullName}: CRC mismatch");
            }

            return new Member(entry.FullName, stamps[i], content);
        }).ToList();
    }

    private static void Verify(IReadOnlyList<Member> members, IReadOnlyList<string> roots, IReadOnlyDictionary<string, int> counts)
    {
        var files = members.Where(m => !m.Name.EndsWith('/')).ToList();
        Check(members.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == members.Count, "archive", "duplicate path");
        foreach (var member in members)
        {
            Check(roots.Contains(member.Name.Split('/')[0], StringComparer.Ordinal), member.Name, "unknown root");
        }

        Check(roots.All(root => members.Any(m => m.Name.StartsWith(root + "/", StringComparison.Ordinal))), "archive", "missing root");
        foreach (var file in files)
        {
            string type = Path.GetExtension(file.Name).TrimStart('.');
            Check(counts.ContainsKey(type) || type == "doc", file.Name, $"unexpected type .{type}");
            Check(Matches(type, file.Content), file.Name, $"content is not .{type}");
        }

        foreach (var (type, count) in counts)
        {
            int found = files.Count(f => f.Name.EndsWith("." + type, StringComparison.Ordinal));
            Check(found == count, "archive", $"expected {count} .{type}, found {found}");
        }

        var digests = files.Select(f => Convert.ToHexString(SHA256.HashData(f.Content))).ToHashSet(StringComparer.Ordinal);
        foreach (var file in files)
        {
            switch (Path.GetExtension(file.Name))
            {
                case ".docx" or ".xlsx" or ".pptx":
                    CheckModified(file, "docProps/core.xml", XName.Get("modified", "http://purl.org/dc/terms/"));
                    CheckNamed(file, "docProps/core.xml", "creator", "lastModifiedBy");
                    break;
                case ".odt" or ".ods" or ".odp":
                    CheckModified(file, "meta.xml", XName.Get("date", "http://purl.org/dc/elements/1.1/"));
                    CheckNamed(file, "meta.xml", "initial-creator", "creator");
                    break;
                case ".pdf":
                    CheckPdfModified(file);
                    break;
                case ".eml":
                    CheckMail(file, digests);
                    break;
                case ".rsmf":
                    CheckBundle(file);
                    break;
                default:
                    break;
            }
        }
    }

    private static void Check(bool ok, string member, string failure)
    {
        if (!ok)
        {
            throw new InvalidDataException($"{member}: {failure}");
        }
    }

    private static bool Matches(string type, byte[] content)
    {
        var head = Encoding.Latin1.GetString(content, 0, Math.Min(content.Length, 400));
        return type switch
        {
            "eml" => head.Contains("Message-ID:", StringComparison.Ordinal) && !head.StartsWith("X-RSMF", StringComparison.Ordinal),
            "rsmf" => head.StartsWith("X-RSMF-Version: 2.0.0\r\n", StringComparison.Ordinal),
            "pdf" => head.StartsWith("%PDF-", StringComparison.Ordinal),
            "pst" => head.StartsWith("!BDN", StringComparison.Ordinal),
            "docx" => Parts(content).Contains("word/document.xml"),
            "xlsx" => Parts(content).Contains("xl/workbook.xml"),
            "pptx" => Parts(content).Contains("ppt/presentation.xml"),
            "odt" => head.Contains("opendocument.text", StringComparison.Ordinal),
            "ods" => head.Contains("opendocument.spreadsheet", StringComparison.Ordinal),
            "odp" => head.Contains("opendocument.presentation", StringComparison.Ordinal),
            _ => head.StartsWith("\u00D0\u00CF\u0011\u00E0", StringComparison.Ordinal),
        };
    }

    private static HashSet<string> Parts(byte[] content)
    {
        using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        return archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
    }

    internal static string Part(byte[] content, string name)
    {
        using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.GetEntry(name)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void CheckModified(Member file, string part, XName element)
    {
        var stamp = XDocument.Parse(Part(file.Content, part)).Descendants(element).Single().Value;
        var modified = DateTimeOffset.Parse(stamp, System.Globalization.CultureInfo.InvariantCulture);
        Check(modified == file.Modified, file.Name, $"internal modified {modified:O}, entry {file.Modified:O}");
    }

    private static void CheckPdfModified(Member file)
    {
        var info = Regex.Match(Encoding.Latin1.GetString(file.Content), @"/ModDate \(D:(\d{14})([+-]\d\d)'(\d\d)'\)", RegexOptions.None, Timeout);
        Check(info.Success, file.Name, "ModDate has no offset");
        var modified = DateTimeOffset.ParseExact(
            $"{info.Groups[1].Value}{info.Groups[2].Value}:{info.Groups[3].Value}", "yyyyMMddHHmmsszzz", System.Globalization.CultureInfo.InvariantCulture);
        Check(modified == file.Modified, file.Name, $"internal modified {modified:O}, entry {file.Modified:O}");
    }

    private static void CheckNamed(Member file, string part, params string[] fields)
    {
        var elements = XDocument.Parse(Part(file.Content, part)).Descendants().ToList();
        foreach (string field in fields)
        {
            Check(elements.Any(e => e.Name.LocalName == field && e.Value.Length > 0), file.Name, $"missing {field}");
        }
    }

    private static string Utf8(Member file, byte[] content)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(content);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException($"{file.Name}: not UTF-8", error);
        }
    }

    private static void CheckMail(Member file, HashSet<string> digests)
    {
        var mail = Utf8(file, file.Content);
        string root = file.Name.Split('/')[0];
        var addressed = Regex.Matches(mail, "^(?:From|To|Cc): .*(?:\r\n[ \t].*)*", RegexOptions.Multiline, Timeout);
        Check(addressed.Any(m => m.Value.Contains("<" + root + ">", StringComparison.Ordinal)), file.Name, $"{root} is neither from nor to");
        Check(Regex.IsMatch(mail, "^Date: .* [+-]\\d{4}\r$", RegexOptions.Multiline, Timeout), file.Name, "Date has no offset");
        foreach (Match match in Regex.Matches(mail, "Content-Disposition: attachment.*?\r\n\r\n(.*?)\r\n--", RegexOptions.Singleline, Timeout))
        {
            var digest = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(match.Groups[1].Value)));
            Check(digests.Contains(digest), file.Name, "attachment matches no loose file");
        }
    }

    internal static byte[] BundleZip(string envelope)
    {
        var match = Regex.Match(envelope, "filename=\"?rsmf\\.zip.*?\r\n\r\n(.*?)\r\n--", RegexOptions.Singleline, Timeout);
        return Convert.FromBase64String(match.Groups[1].Value);
    }

    private static void CheckBundle(Member file)
    {
        var envelope = Utf8(file, file.Content);
        using var manifest = JsonDocument.Parse(Part(BundleZip(envelope), "rsmf_manifest.json"));
        var root = manifest.RootElement;
        var people = root.GetProperty("participants").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string?>(StringComparer.Ordinal);
        var last = DateTimeOffset.MinValue;
        foreach (var item in root.GetProperty("events").EnumerateArray())
        {
            var stamp = item.GetProperty("timestamp").GetString()!;
            Check(Regex.IsMatch(stamp, @"[+-]\d\d:\d\d$", RegexOptions.None, Timeout), file.Name, "timestamp has no offset");
            Check(people.Contains(item.GetProperty("participant").GetString()), file.Name, "unknown participant");
            Check(!item.TryGetProperty("parent", out var parent) || seen.Contains(parent.GetString()), file.Name, "unknown parent event");
            seen.Add(item.GetProperty("id").GetString());
            last = DateTimeOffset.Parse(stamp, System.Globalization.CultureInfo.InvariantCulture);
        }

        Check(envelope.Contains(FormattableString.Invariant($"X-RSMF-EventCount: {seen.Count}\r\n"), StringComparison.Ordinal), file.Name, "X-RSMF-EventCount disagrees with the manifest");
        Check(last == file.Modified, file.Name, "internal modified disagrees with the entry time");
    }

    private static byte[] ReplaceAscii(byte[] content, string from, string to)
        => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).Replace(from, to, StringComparison.Ordinal));

    private static byte[] RewritePart(byte[] content, string name, Func<string, string> change)
    {
        var buffer = new MemoryStream();
        buffer.Write(content);
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            var text = change(Part(content, name));
            archive.GetEntry(name)!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }

        return buffer.ToArray();
    }

    private static byte[] RewriteBundle(byte[] content, Func<string, string> change)
    {
        var envelope = Encoding.UTF8.GetString(content);
        var old = BundleZip(envelope);
        var manifest = change(Part(old, "rsmf_manifest.json"));
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("rsmf_manifest.json").Open());
            writer.Write(manifest);
        }

        var match = Regex.Match(envelope, "filename=\"?rsmf\\.zip.*?\r\n\r\n(.*?)\r\n--", RegexOptions.Singleline, Timeout).Groups[1];
        return Encoding.UTF8.GetBytes(envelope[..match.Index] + Convert.ToBase64String(buffer.ToArray(), Base64FormattingOptions.InsertLineBreaks) + envelope[(match.Index + match.Length)..]);
    }
}
