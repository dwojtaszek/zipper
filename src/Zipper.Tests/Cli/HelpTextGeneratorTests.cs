using Xunit;
using Zipper.ArchiveTests;
using Zipper.Cli;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class HelpTextGeneratorTests
{
    [Fact]
    public void Show_DisplaysUsageInformation()
    {
        var (_, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(HelpTextGenerator.Show);

        Assert.Contains("Error: Missing required arguments.", stderr, StringComparison.Ordinal);
        Assert.Contains("Usage:", stderr, StringComparison.Ordinal);
        Assert.Contains("--type <pdf|jpg|tiff|eml|docx|xlsx>", stderr, StringComparison.Ordinal);
        Assert.Contains("--count <number>", stderr, StringComparison.Ordinal);
        Assert.Contains("--output-path <path>", stderr, StringComparison.Ordinal);
        Assert.Contains("Optional Arguments:", stderr, StringComparison.Ordinal);
        Assert.Contains("Required Arguments:", stderr, StringComparison.Ordinal);
        Assert.Contains("Load File Options:", stderr, StringComparison.Ordinal);
        Assert.Contains("Loadfile-Only Options:", stderr, StringComparison.Ordinal);
        Assert.Contains("Chaos Engine Options:", stderr, StringComparison.Ordinal);
        var normalizedHelpLines = stderr
            .Split(Environment.NewLine)
            .Select(line => string.Join(" ", line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .ToArray();
        Assert.Contains("--chaos-mode Enable Chaos Engine processing", normalizedHelpLines);
        Assert.Contains("--chaos-amount <value> Target count: percentage (1%) or exact (500)", normalizedHelpLines);
        Assert.Contains("EML (--type eml): mime-boundary,encoded-word,header-fold,rf822-depth", normalizedHelpLines);
        Assert.Contains("TIFF (--type tiff): tiff-dimension-lie,tiff-truncated-ifd,tiff-tag-count-lie,tiff-strip-offset", normalizedHelpLines);
        Assert.Contains("--chaos-scenario <name> Predefined scenario; conflicts with --chaos-types; adversarial-values emits valid DAT values", normalizedHelpLines);
        Assert.Contains(string.Join(", ", ArchiveTestCatalog.SupportedSuites), stderr, StringComparison.Ordinal);
        Assert.Contains("Production Set Options:", stderr, StringComparison.Ordinal);
        Assert.Contains("--with-email-threading", stderr, StringComparison.Ordinal);
        Assert.Contains("--email-mime-realism", stderr, StringComparison.Ordinal);
        Assert.Contains("--with-mime-realism", stderr, StringComparison.Ordinal);
        Assert.Contains("Loadfile-Only or Production Set", stderr, StringComparison.Ordinal);
        Assert.Contains("default: md5 when hashes are enabled", stderr, StringComparison.Ordinal);
        Assert.Contains("Encoding: UTF-8, UTF-16, UTF-16LE, UNICODE, ANSI, WINDOWS-1252, WESTERN EUROPEAN (WINDOWS), ASCII (default: UTF-8, OPT: ANSI when omitted)", stderr, StringComparison.Ordinal);
        Assert.Contains("--redacted-production", stderr, StringComparison.Ordinal);
        Assert.Contains("--withheld-native-policy", stderr, StringComparison.Ordinal);
        Assert.Contains(
            "  --production-id <string> Configurable production ID (requires --production-set; non-empty; supports lists, defaults to auto-incrementing/timestamp), max 250 UTF-8 bytes per generated element, single safe path segment per element",
            stderr,
            StringComparison.Ordinal);
        Assert.Contains("Bates Numbering:", stderr, StringComparison.Ordinal);
        Assert.Contains(
            "  --bates-prefix <string>  Bates Number prefix, max 200 UTF-8 bytes per list element (e.g., CLIENT001)",
            stderr,
            StringComparison.Ordinal);
        Assert.Contains(
            "  --bates-page-suffix      Page-level Bates numbers (<prefix><number>_NNN) for every document, including one-page",
            stderr,
            StringComparison.Ordinal);
        Assert.Contains("TIFF Options:", stderr, StringComparison.Ordinal);
        Assert.Contains("Column Profile Options:", stderr, StringComparison.Ordinal);
        Assert.Contains("Utility Options:", stderr, StringComparison.Ordinal);
        Assert.Contains("--record-indexes <list>", stderr, StringComparison.Ordinal);
        Assert.Contains("--bisect-timeout <sec>", stderr, StringComparison.Ordinal);
        Assert.Contains("--answer-key", stderr, StringComparison.Ordinal);
        Assert.Contains("--round-trip-identity", stderr, StringComparison.Ordinal);
        Assert.Contains("--check-export <dir>", stderr, StringComparison.Ordinal);
        Assert.Contains("--duplicate-rate <n>", stderr, StringComparison.Ordinal);
        Assert.Contains("--time-zone-spread", stderr, StringComparison.Ordinal);
        Assert.Contains("--capture-shape <path>", stderr, StringComparison.Ordinal);
        Assert.Contains("--regenerate-from-shape <path>", stderr, StringComparison.Ordinal);
        Assert.Contains("--shape-reviewed", stderr, StringComparison.Ordinal);
        Assert.Contains("Shape Review", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_MarksDeflate64AsNotYetSupported()
    {
        var (_, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(HelpTextGenerator.Show);

        var compressionLine = stderr
            .Split('\n')
            .FirstOrDefault(line => line.IndexOf("--compression", StringComparison.Ordinal) >= 0);

        Assert.NotNull(compressionLine);
        Assert.Contains("store, deflate, bzip2 (default: deflate; deflate64 not yet supported)", compressionLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_IncludesAllCanonicalChaosAnomalyTypes_ExpectedCompleteHelpText()
    {
        var (_, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(HelpTextGenerator.Show);

        var allAnomalyTypes = ChaosAnomalyTypes.Dat
            .Concat(ChaosAnomalyTypes.Opt)
            .Concat(ChaosAnomalyTypes.Csv)
            .Concat(ChaosAnomalyTypes.Concordance)
            .Concat(ChaosAnomalyTypes.EdrmXml)
            .Concat(ChaosAnomalyTypes.Email)
            .Concat(ChaosAnomalyTypes.Tiff);

        foreach (var anomalyType in allAnomalyTypes)
        {
            Assert.Contains(anomalyType, stderr, StringComparison.Ordinal);
        }
    }
}
