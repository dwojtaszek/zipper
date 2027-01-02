using Xunit;
using Zipper.Cli;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class RawCollectionCliTests
{
    private static (RawCollectionRequest? Request, string? Error) Create(string extra, string count = "57")
    {
        var modules = CliModules.Create();
        string line = $"--raw-matter corporate-discovery --output-path raw-out --count {count} {extra}";
        Assert.True(modules.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        RawCollectionRequest.TryCreate(modules, out var request, out var error);
        return (request, error);
    }

    [Fact]
    public void RawFlagsWithoutAValueOrFromAnotherModule_AreNotApplied()
    {
        var module = new RawCollectionModule();
        Assert.False(module.TryApply("--raw-matter", null));
        Assert.False(module.TryApply("--count", "57"));
        Assert.False(module.IsRequested);
        Assert.Empty(module.Gaps);

    }

    [Theory]
    [InlineData("--target-zip-size 1MB", "--target-zip-size")]
    [InlineData("--time-zone-spread", "--timezones")]
    [InlineData("--with-text", "--with-text")]
    [InlineData("--duplicate-rate 5", "--duplicate-rate")]
    [InlineData("--bates-prefix A", "no Load File")]
    [InlineData("--chaos-mode", "Chaos")]
    [InlineData("--production-set", "Production Set")]
    [InlineData("--input-csv a.csv", "own activities")]
    [InlineData("--type tiff", "tiff")]
    [InlineData("--type pdf --types eml:1", "--types")]
    [InlineData("--types eml:1,eml:2", "eml")]
    [InlineData("--folders 2 --custodian-count 3", "agree")]
    [InlineData("--custodian-count 1001", "1000")]
    [InlineData("--languages de:80%,fr:30%", "exceed")]
    [InlineData("--languages xx:1", "Unsupported language")]
    [InlineData("--languages de:1 --mixed-language-rate 101", "0 to 100")]
    [InlineData("--mixed-language-rate 10", "two allocated")]
    [InlineData("--timezone Mars/Base", "Unknown time zone")]
    [InlineData("--timezone +15:00", "Unknown time zone")]
    [InlineData("--timezones Europe/Berlin:60%,Asia/Tokyo:60%", "exceed")]
    [InlineData("--attachment-rate 101", "--attachment-rate")]
    [InlineData("--thread-realism forks", "--with-threading")]
    [InlineData("--mime-realism non-rfc", "non-rfc")]
    [InlineData("--mime-realism full", "non-rfc")]
    [InlineData("--compression deflate64", "deflate64")]
    [InlineData("--start-date 2024-03-01", "--end-date")]
    [InlineData("--custodian-gap 1:block=10%", "--start-date")]
    [InlineData("--expected-gap-report gaps.json", "--start-date")]
    [InlineData("--start-date 2024-03-01 --end-date 2024-03-31 --expected-gap-report raw-out/gaps.json", "outside")]
    [InlineData("--start-date 2024-03-01 --end-date 2024-03-31 --expected-gap-report ../gaps.json", "inside the working directory")]
    public void IncompatibleRequest_IsRejectedNamingTheReason(string extra, string expected)
    {
        var (request, error) = Create(extra);

        Assert.Null(request);
        Assert.Contains(expected, error, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public void GapReport_IsCheckedAgainstTheRealPathOfTheIntake()
    {
        Skip.If(OperatingSystem.IsWindows(), "Creating a symbolic link needs a privilege on Windows.");
        string stem = $"raw-alias-{Guid.NewGuid():N}";
        const string Period = "--start-date 2024-03-01 --end-date 2024-03-31";
        Directory.CreateDirectory(stem);
        Directory.CreateSymbolicLink(stem + "-link", Path.GetFullPath(stem));
        try
        {
            var modules = CliModules.Create();
            Assert.True(modules.Parse($"--raw-matter corporate-discovery --count 57 {Period} --output-path {stem} --expected-gap-report {stem}-link/gaps.json".Split(' ')));
            Assert.False(RawCollectionRequest.TryCreate(modules, out _, out var error));
            Assert.Contains("outside --output-path", error, StringComparison.Ordinal);

            // A sibling whose name only starts like the intake is not inside it.
            var (request, accepted) = Create($"{Period} --expected-gap-report raw-outside/gaps.json");
            Assert.True(request is not null, accepted);
        }
        finally
        {
            Directory.Delete(stem + "-link");
            Directory.Delete(stem);
        }
    }

    [Theory]
    [InlineData(1, 999)]
    [InlineData(1000, 0)]
    public void ThousandRoots_HoldTheFilesAndTheRemainingEmptyDirectories(int count, int empty)
    {
        var members = RawReadbackTests.Read(RawReadbackTests.Generate($"--count {count} --custodian-count 1000 --types eml:1"));

        var files = members.Where(m => !m.Name.EndsWith('/')).ToList();
        var directories = members.Where(m => m.Name.EndsWith('/')).Select(m => m.Name.TrimEnd('/')).ToList();
        Assert.Equal(count, files.Count);
        Assert.Equal(empty, directories.Count);
        var roots = files.Select(f => f.Name.Split('/')[0]).Distinct(StringComparer.Ordinal).Concat(directories).ToList();
        Assert.Equal(1000, roots.Count);
        Assert.Equal(1000, roots.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("1000000", 1)]
    [InlineData("1", 1000)]
    [InlineData("999999", 999)]
    public void CountAndCustodians_AreIndependent(string count, int custodians)
    {
        var (request, error) = Create($"--custodian-count {custodians} --seed 1", count);

        Assert.Null(error);
        Assert.Equal(long.Parse(count, System.Globalization.CultureInfo.InvariantCulture), request!.Owners.Sum(o => o.Values.Sum(v => (long)v)));
        Assert.Equal(custodians, request.OwnerZones.Count);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1000001")]
    public void CountOutsideTheLimit_IsRejected(string count)
        => Assert.Contains("1000000", Create(string.Empty, count).Error, StringComparison.Ordinal);

    [Fact]
    public void ValidRequest_ResolvesSeedZonesAndLanguagesOnce()
    {
        var (request, error) = Create(
            "--seed 7 --custodian-count 3 --languages de:25% --timezone asia/kolkata --timezones Europe/Berlin:1,+05:45:1");

        Assert.Null(error);
        Assert.Equal(7, request!.Seed);
        Assert.False(request.SeedGenerated);
        Assert.Equal("Asia/Kolkata", request.ReportingZone);
        Assert.Equal(["Europe/Berlin", "+05:45", "Asia/Kolkata"], request.OwnerZones);
        Assert.Equal(14, request.Languages["de"]);
        Assert.Equal(43, request.Languages["en"]);
    }

    private static (int Exit, string Output) Run(string line)
    {
        var (exit, written, errors) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
        {
            var modules = CliModules.Create();
            Assert.True(modules.Parse(line.Split(' ')));
            return RawCollectionCliWorkflow.Run(modules);
        });
        return (exit, written + errors);
    }

    [Fact]
    public void Explanation_WritesNothing()
    {
        string target = $"raw-cli-{Guid.NewGuid():N}";

        var (exit, output) = Run($"--raw-matter corporate-discovery --count 3 --seed 5 --output-path {target} --explain-request");

        Assert.Equal(0, exit);
        Assert.False(Directory.Exists(target));
        Assert.Contains("File Types: docx:1, eml:1, pdf:1", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Explanation_PlansEvidenceAndWarnsAboutRealismWithoutEml()
    {
        var (exit, output) = Run("--raw-matter corporate-discovery --count 2 --types pst:1 --seed 5 --mime-realism standard --output-path raw-unused --explain-request");

        Assert.Equal(0, exit);
        Assert.Contains("shapes EML only", output, StringComparison.Ordinal);
        Assert.Contains("Mixed-language files: 0", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 60)]
    public void AttachmentRate_AppliesToRoutineMail(int rate, int atLeast)
    {
        string target = $"raw-cli-{Guid.NewGuid():N}";
        try
        {
            var (exit, output) = Run($"--raw-matter corporate-discovery --count 60 --types eml:1 --custodian-count 2 --attachment-rate {rate} --seed 5 --output-path {target}");

            Assert.True(exit == 0, output);
            using var archive = System.IO.Compression.ZipFile.OpenRead(Path.Combine(target, "raw_corporate-discovery_5.zip"));
            int attached = archive.Entries.Where(entry => entry.Name.EndsWith(".eml", StringComparison.Ordinal)).Count(entry =>
            {
                using var reader = new StreamReader(entry.Open());
                return reader.ReadToEnd().Contains("Content-Disposition: attachment", StringComparison.Ordinal);
            });

            // Evidence mail without an enclosure is the only mail that stays plain at 100 percent.
            Assert.InRange(attached, atLeast - 10, atLeast);
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
    }

    [Fact]
    public void Generation_WritesExactLooseFilesUnderCustodianRoots_AndReplays()
    {
        string target = $"raw-cli-{Guid.NewGuid():N}";
        string line = $"--raw-matter corporate-discovery --count 12 --custodian-count 5 --types eml:3,pst:1,rsmf:2,docx:2,xlsx:2,pdf:2 --attachment-rate 100 --with-threading --seed 5 --output-path {target}";
        string zip = Path.Combine(target, "raw_corporate-discovery_5.zip");
        try
        {
            Assert.Equal(0, Run(line).Exit);
            var first = File.ReadAllBytes(zip);
            File.Delete(zip);
            Assert.Equal(0, Run(line).Exit);

            Assert.Equal(first, File.ReadAllBytes(zip));
            using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
            var files = archive.Entries.Where(entry => !entry.FullName.EndsWith('/')).ToList();
            Assert.Equal(12, files.Count);
            Assert.Equal(5, archive.Entries.Select(entry => entry.FullName.Split('/')[0]).Distinct().Count());
            Assert.Single(files, entry => entry.Name.EndsWith(".pst", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }

    [Theory]
    [InlineData("--raw-matter corporate-discovery")]
    [InlineData("--languages de:1")]
    [InlineData("--expected-gap-report gaps.json")]
    public void OrdinaryBuilder_RejectsRawArguments(string raw)
        => Assert.Null(Pipeline.Build($"--type pdf --count 1 --output-path raw-out {raw}".Split(' ')));

    [Theory]
    [InlineData("--benchmark --raw-matter corporate-discovery")]
    [InlineData("--raw-matter corporate-discovery --zip-workload")]
    [InlineData("--start-date 2024-03-01 --chaos-list")]
    public async Task StandaloneCommands_RejectRawArgumentsInEitherOrder(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Assert.Equal(1, await Program.Main(line.Split(' ')));
    }

    [Fact]
    public void Comparison_ConsumesRawValuesWithoutValidatingThem()
    {
        var modules = CliModules.Create();

        Assert.True(modules.Parse(["--raw-matter", "nonsense", "--compare-production-manifests", "a.json,b.json", "--timezone", "nonsense"]));
        Assert.False(modules.RawCollection.IsRequested);
    }

    [Theory]
    [InlineData("--raw-matter corporate-discovery --bisect-cmd true --type pdf --count 2 --output-path raw-out")]
    [InlineData("--bisect-cmd true --type pdf --count 2 --output-path raw-out --start-date 2024-03-01")]
    public void Bisect_RejectsRawArguments(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Assert.False(Bisect.BisectCliWorkflow.TryParseArgs(line.Split(' '), out _, out _, out _, out _, out _, out var error));
        Assert.Contains("cannot be combined with --", error, StringComparison.Ordinal);
    }
}
