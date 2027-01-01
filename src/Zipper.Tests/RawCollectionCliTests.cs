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

    [Theory]
    [InlineData("--target-zip-size 1MB", "--target-zip-size")]
    [InlineData("--time-zone-spread", "--timezones")]
    [InlineData("--with-text", "--with-text")]
    [InlineData("--duplicate-rate 5", "--duplicate-rate")]
    [InlineData("--bates-prefix A", "no Load File")]
    [InlineData("--chaos-mode", "Chaos")]
    [InlineData("--production-set", "Production Set")]
    [InlineData("--input-csv a.csv", "own activities")]
    [InlineData("--types pst:1", "pst")]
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

    [Fact]
    public void Generation_FailsClosed_AndExplanationWritesNothing()
    {
        string target = $"raw-cli-{Guid.NewGuid():N}";
        string line = $"--raw-matter corporate-discovery --count 3 --seed 5 --output-path {target}";

        var (exits, written, _) = ConsoleOutputCapture.RunWithCapturedOutput(() => new[] { line, line + " --explain-request" }
            .Select(command =>
            {
                var modules = CliModules.Create();
                Assert.True(modules.Parse(command.Split(' ')));
                return RawCollectionCliWorkflow.Run(modules);
            })
            .ToArray());

        Assert.Equal([1, 0], exits);
        Assert.False(Directory.Exists(target));
        Assert.Contains("File Types: docx:1, eml:1, pdf:1", written, StringComparison.Ordinal);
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
