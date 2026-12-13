using System.Xml.Linq;
using Xunit;
using Zipper.Tests.TestHelpers;

namespace Zipper.Tests.LoadFiles;

[Collection("ConsoleTests")]
public sealed class LoadfileOnlyIdentityTests : WorkingDirectoryTestBase
{
    [Theory]
    [InlineData("tiff", false, true)]
    [InlineData("tiff", false, false)]
    [InlineData("tiff", true, true)]
    [InlineData("pdf", false, false)]
    public async Task BatesLinksFiveSyntheticFormats(string type, bool profile, bool explicitPages)
    {
        List<string> args = ["--loadfile-only", "--count", "9", "--seed", "42", "--type", type,
            "--bates-prefix", "T", "--load-file-formats", "dat,csv,concordance,edrm-xml,opt", "--output-path", TempDir];
        if (explicitPages)
        {
            args.AddRange(["--tiff-pages", "3-3", "--bates-page-suffix"]);
        }

        if (profile)
        {
            args.AddRange(["--column-profile", "full"]);
        }

        var (exit, _, error) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main([.. args]));
        Assert.True(exit == 0, error);
        string stem = Path.ChangeExtension(Assert.Single(Directory.GetFiles(TempDir, "*.csv")), null);
        var dat = Rows(stem + ".dat", '\u0014', 'þ');
        var csv = Rows(stem + ".csv", ',', '"');
        var concordance = Rows(stem + ".concordance.dat", '\u0014', 'þ');
        var xml = XDocument.Load(stem + ".xml").Descendants("Document").ToList();
        var opt = File.ReadAllLines(stem + ".opt").Select(line => DelimitedTestParser.ParseLine(line, ',')).ToList();
        Assert.Equal(9, xml.Count);
        int page = 0;
        for (int i = 0; i < 9; i++)
        {
            string bates = $"T{i + 1:D8}";
            string control = $"DOC{i + 1:D8}";
            string path = $"folder_001/{i + 1:D8}.{type}";
            Assert.Equal(bates, dat[i][profile ? "CONTROLNUMBER" : "Control Number"]);
            if (profile)
            {
                Assert.Equal(bates, dat[i]["BEGBATES"]);
                Assert.Equal($"NATIVES/{i + 1:000}/{control}.tiff", dat[i]["FILEPATH"]);
                Assert.Equal("3", dat[i]["PAGECOUNT"]);
            }
            else
            {
                Assert.Equal($"NATIVES\\{i + 2:D3}\\{bates}.pdf", dat[i]["File Path"]);
                Assert.False(dat[i].ContainsKey("Page Count"));
                Assert.False(dat[i].ContainsKey("Bates Number"));
            }

            Assert.Equal(control, csv[i]["CONTROL NUMBER"]);
            Assert.Equal(control, concordance[i]["CONTROLNUMBER"]);
            Assert.Equal(path, csv[i]["FILE PATH"]);
            Assert.Equal(path, concordance[i]["PATH"]);
            Assert.Equal(bates, csv[i]["BATES NUMBER"]);
            Assert.Equal(bates, concordance[i]["BATES"]);
            Assert.Equal(bates, (string?)xml[i].Attribute("DocID"));
            Assert.Equal(path, (string?)xml[i].Descendants("ExternalFile").Single().Attribute("FilePath"));
            var tags = xml[i].Descendants("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);
            Assert.Equal(bates, tags[profile ? "BATESNUMBER" : "BatesNumber"]);
            Assert.Equal(explicitPages ? "3" : null, csv[i].GetValueOrDefault("PAGE COUNT"));
            Assert.Equal(explicitPages ? "3" : null, concordance[i].GetValueOrDefault("PAGECOUNT"));
            Assert.Equal(explicitPages ? "3" : null, tags.GetValueOrDefault(profile ? "PAGECOUNT" : "PageCount"));
            int count = int.Parse(opt[page][6], System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(count, 1, 10);
            if (explicitPages)
            {
                Assert.Equal(3, count);
            }

            for (int j = 1; j <= count; j++)
            {
                Assert.Equal(count == 1 ? bates : $"{bates}_{j:D3}", opt[page][0]);
                Assert.Equal(j == 1 ? "Y" : "", opt[page][3]);
                page++;
            }
        }

        Assert.Equal(page, opt.Count);
    }

    private static List<Dictionary<string, string>> Rows(string file, char delimiter, char quote)
    {
        var lines = File.ReadAllLines(file);
        Assert.Equal(10, lines.Length);
        var headers = DelimitedTestParser.ParseLine(lines[0], delimiter, quote);
        return lines.Skip(1).Select(line =>
        {
            var fields = DelimitedTestParser.ParseLine(line, delimiter, quote);
            Assert.Equal(headers.Count, fields.Count);
            return headers.Zip(fields).ToDictionary(pair => pair.First, pair => pair.Second);
        }).ToList();
    }
}
