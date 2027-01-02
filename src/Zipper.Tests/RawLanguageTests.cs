using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

/// <summary>Reads primary language from the delivered text, by script and by words no other pack has.</summary>
[Collection("ConsoleTests")]
public class RawLanguageTests
{
    [Fact]
    public void TwoMixedFiles_CanUseTheLinkedPairInsteadOfTheSingleton()
    {
        var modules = CliModules.Create();
        const string line = "--raw-matter corporate-discovery --count 3 --custodian-count 2 --types eml:2,xlsx:1 --languages en:2,de:1 --mixed-language-rate 67 --attachment-rate 0 --seed 42 --output-path raw-check";
        Assert.True(modules.Parse(line.Split(' ')));
        Assert.True(RawCollectionRequest.TryCreate(modules, out var request, out var error), error);
        var story = RawStory.Plan(request.Matter, request.Owners, false);
        Assert.True(RawLanguagePlan.TryCreate(request, story, out var plan, out error), error);
        Assert.Equal(2, story.Placements.Count(p => plan.Of(p.Slot).Secondary is not null));
    }

    private const string Arguments =
        "--raw-matter corporate-discovery --seed 42 --count 56 --custodian-count 4 --attachment-rate 100 --with-threading "
        + "--types eml:4,rsmf:3,docx:2,odt:2,ods:2,odp:2,pptx:2,xlsx:2 --languages de:25%,ja:15%,zh-Hans:10%";

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    public void LooseFiles_MeetExactLanguageAndMixedCounts(int mixedRate)
    {
        var files = Generate($"--mixed-language-rate {mixedRate}");
        var appendices = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Note for the file: amounts, rates and dates in this item stay as written.",
            ["de"] = "Hinweis zur Akte: Beträge, Sätze und Daten in diesem Dokument bleiben wie angegeben.",
            ["ja"] = "記録用の注記：この資料の金額、料率、日付は記載のとおりです。",
            ["zh-Hans"] = "归档说明：本材料中的金额、费率和日期以原文为准。",
        };

        Assert.Equal(56, files.Count);
        var mixed = 0;
        var primary = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, text) in files)
        {
            var found = appendices.Where(pair => text.Contains(pair.Value, StringComparison.Ordinal)).Select(pair => pair.Key).ToList();
            Assert.True(found.Count <= 1, $"{name}: {string.Join(", ", found)}");
            mixed += found.Count;

            var body = found.Aggregate(text, (rest, tag) => rest.Replace(appendices[tag], string.Empty, StringComparison.Ordinal));
            var tag = Detect(body);
            primary[tag] = primary.GetValueOrDefault(tag) + 1;
        }

        Assert.Equal(mixedRate == 0 ? 0 : 14, mixed);
        Assert.Equal(28, primary["en"]);
        Assert.Equal(14, primary["de"]);
        Assert.Equal(8, primary["ja"]);
        Assert.Equal(6, primary["zh-Hans"]);
    }

    [Fact]
    public void EnglishUnderAGermanTag_IsDetected_ApartFromAChangedRate()
    {
        const string Word = "{http://schemas.openxmlformats.org/wordprocessingml/2006/main}";
        var document = RawReadbackTests.Read(RawReadbackTests.Generate("--count 1 --custodian-count 1 --types docx:1 --languages de:100%"))
            .Single(m => m.Name.EndsWith(".docx", StringComparison.Ordinal));
        var xml = System.Xml.Linq.XDocument.Parse(RawReadbackTests.Part(document.Content, "word/document.xml"));

        static void Check(System.Xml.Linq.XDocument part, string rate)
        {
            Assert.All(part.Descendants(Word + "lang"), lang => Assert.Equal("de", lang.Attribute(Word + "val")!.Value));
            string text = part.Root!.Value;
            if (Detect(text) != "de")
            {
                throw new InvalidDataException("body is not German");
            }

            if (!text.Contains(rate, StringComparison.Ordinal))
            {
                throw new InvalidDataException("rate changed");
            }
        }

        string rate = Regex.Match(xml.Root!.Value, @"\d+ ?%", RegexOptions.None, TimeSpan.FromSeconds(1)).Value;
        Assert.NotEmpty(rate);
        Check(xml, rate);

        var changed = new System.Xml.Linq.XDocument(xml);
        foreach (var run in changed.Descendants(Word + "t"))
        {
            run.Value = run.Value.Replace(rate, "99%", StringComparison.Ordinal);
        }

        Assert.Equal("rate changed", Assert.Throws<InvalidDataException>(() => Check(changed, rate)).Message);

        foreach (var run in xml.Descendants(Word + "t"))
        {
            run.Value = $"The discount is not final for the renewal. {rate}";
        }

        Assert.Equal("body is not German", Assert.Throws<InvalidDataException>(() => Check(xml, rate)).Message);
    }

    [Fact]
    public void EverySupportedLanguage_HasAPack_ThatPdfCanDraw()
    {
        var english = RawMatter.Load("corporate-discovery");
        var document = new RawRenderer(english, 42, ["UTC", "UTC", "UTC", "UTC"]).Document("deck-r1", "en");
        foreach (string tag in RawQuotas.Languages)
        {
            Assert.True(RawMatter.HasLanguage(english.Id, tag), tag);
            var matter = english.In(tag);
            var texts = matter.Revisions.Values.SelectMany(r => new[] { r.Title, r.Text })
                .Concat(matter.Activities.SelectMany(a => new[] { a.Subject, a.Body, a.BodyWithoutAttachment }))
                .Concat(matter.Routine.SelectMany(r => new[] { r.Subject, r.Body }))
                .Concat(matter.Labels).Append(matter.Appendix)
                .OfType<string>()
                .SelectMany(text => matter.Weekdays.Select(day => text.Replace("{weekday}", day, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal);

            // The writer fails on a missing glyph or a run that was never shaped.
            var pdf = RawPdfWriter.Write(document with { Paragraphs = [.. texts], Language = tag });

            Assert.NotEmpty(pdf);
        }
    }

    // Kana marks Japanese and Han without kana marks Chinese. The two Latin packs differ in common words.
    private static string Detect(string text)
    {
        if (text.Any(c => c is >= '\u3040' and <= '\u30ff'))
        {
            return "ja";
        }

        if (text.Any(c => c is >= '\u4e00' and <= '\u9fff'))
        {
            return "zh-Hans";
        }

        int Hits(params string[] words) => words.Sum(word => text.Split(word).Length - 1);
        return Hits(" der ", " die ", " ist ", " nicht ", " zur ", " von ", " am ", "ü", "ä", "Verlänger", "Netto", "Rabatt", "Beleg")
            > Hits(" the ", " is ", " not ", " of ", " for ", " on ", "Net ", "Discount", "renewal", "week") ? "de" : "en";
    }

    private static List<(string Name, string Text)> Generate(string extra)
    {
        string target = $"raw-language-{Guid.NewGuid():N}";
        try
        {
            var (exit, _, errors) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
            {
                var modules = CliModules.Create();
                Assert.True(modules.Parse($"{Arguments} {extra} --output-path {target}".Split(' ')));
                return RawCollectionCliWorkflow.Run(modules);
            });
            Assert.True(exit == 0, errors);
            using var archive = ZipFile.OpenRead(Path.Combine(target, "raw_corporate-discovery_42.zip"));
            return archive.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e => (e.FullName, Text(e))).ToList();
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
    }

    private static string Text(ZipArchiveEntry entry)
    {
        using var buffer = new MemoryStream();
        using (var stream = entry.Open())
        {
            stream.CopyTo(buffer);
        }

        var bytes = buffer.ToArray();
        switch (Path.GetExtension(entry.Name))
        {
            case ".eml":
                return Mail(bytes);
            case ".rsmf":
                return Manifest(bytes);
            default:
                using (var package = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
                {
                    return string.Concat(package.Entries.Where(e => e.Name is "document.xml" or "content.xml" or "sharedStrings.xml"
                        || e.FullName.StartsWith("ppt/slides/slide", StringComparison.Ordinal) || e.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal))
                        .Select(e =>
                        {
                            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
                            return System.Xml.Linq.XDocument.Parse(reader.ReadToEnd()).Root!.Value + " ";
                        }));
                }
        }
    }

    private static string Mail(byte[] bytes)
    {
        return Encoding.UTF8.GetString(Part(bytes, "Content-Type: text/plain"));
    }

    private static byte[] Part(byte[] mail, string type)
    {
        var match = Regex.Match(
            Encoding.UTF8.GetString(mail),
            $"{type}.*?\r\n\r\n([A-Za-z0-9+/=\r\n]+)",
            RegexOptions.Singleline,
            TimeSpan.FromSeconds(1));
        return Convert.FromBase64String(match.Groups[1].Value);
    }

    private static string Manifest(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(Part(bytes, "filename=\"rsmf")), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("rsmf_manifest.json")!.Open(), Encoding.UTF8);
        using var manifest = System.Text.Json.JsonDocument.Parse(reader.ReadToEnd());
        return string.Join(' ', manifest.RootElement.GetProperty("events").EnumerateArray().Select(e => e.TryGetProperty("body", out var body) ? body.GetString() : string.Empty));
    }
}
