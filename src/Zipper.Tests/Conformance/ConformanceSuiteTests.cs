using Xunit;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public sealed class ConformanceSuiteTests : WorkingDirectoryTestBase
{
    [Fact]
    public async Task Smoke_ReplaysTheFrozenFixtureWithoutOverwriting()
    {
        const string id = "cfc-e4468f9bd8c8d4f928e5be514df7293beccfe38492d0f8ee9823a7bcfd2496ba";
        Assert.Equal(0, await Program.Main(["--conformance-suite", "smoke", "--output-path", "first"]));
        Assert.Equal(0, await Program.Main(["--conformance-cases", "smoke-text", "--seed", "42", "--output-path", "second", "--conformance-suite", "smoke"]));
        Assert.Equal(1, await Program.Main(["--conformance-suite", "smoke", "--output-path", "first"]));
        foreach (var file in new[] { id + ".json", Path.Combine(id, "sample.txt") })
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine("first", file)), await File.ReadAllBytesAsync(Path.Combine("second", file)));
    }

    [Theory]
    [InlineData("metamorphic-bom,metamorphic-bom")]
    [InlineData("smoke-text")]
    public async Task InvalidCaseSelection_RejectsBeforeWriting(string selection)
    {
        Assert.Equal(1, await Program.Main(["--conformance-suite", "metamorphic", "--conformance-cases", selection, "--output-path", "invalid"]));
        Assert.False(Directory.Exists("invalid"));
    }

    [Theory]
    [InlineData("metamorphic", 6)]
    [InlineData("paradox", 4)]
    [InlineData("containers", 4)]
    [InlineData("rsmf", 7)]
    [InlineData("cloud", 9)]
    [InlineData("genai", 4)]
    public async Task Suite_ReplaysAllCases(string suite, int count)
    {
        foreach (var output in new[] { "first", "second" })
            Assert.Equal(0, await Program.Main(["--conformance-suite", suite, "--seed", "-7", "--output-path", output]));
        Assert.Equal(count, Directory.GetFiles("first", "*.json").Length);
        foreach (var path in Directory.GetFiles("first", "*.json"))
        {
            using var manifest = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            var root = manifest.RootElement;
            var expected = root.GetProperty("claims")[0].GetProperty("expected");
            if (suite is not ("containers" or "rsmf" or "cloud" or "genai"))
                Assert.True(expected.GetBoolean());
            else if (suite == "cloud")
            {
                var caseKey = root.GetProperty("caseKey").GetString()!;
                var eml = await File.ReadAllTextAsync(Path.Combine("first", Path.GetFileNameWithoutExtension(path), "message.eml"));
                Assert.Equal(caseKey != "cloud-plaintext-dropped", eml.Contains("text/html", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(caseKey == "cloud-valid-html-v1-v2-drift", !string.IsNullOrEmpty(expected.GetProperty("v1Sha256").GetString()));
                Assert.True(expected.GetProperty("extractedLinks").GetInt32() >= 0);
                Assert.True(expected.GetProperty("droppedLinks").GetInt32() >= 0);
            }
            else if (suite == "genai")
            {
                var caseKey = root.GetProperty("caseKey").GetString()!;
                var dir = Path.Combine("first", Path.GetFileNameWithoutExtension(path));
                Assert.False(string.IsNullOrEmpty(expected.GetProperty("itemClass").GetString()));
                Assert.Equal(caseKey == "genai-privilege-spillage-purge-10-cap", expected.GetProperty("exceedsPurgeCap").GetBoolean());
                Assert.Equal(caseKey == "genai-privilege-spillage-purge-10-cap", File.Exists(Path.Combine(dir, "GROUNDING", "privileged_memo.txt")));
                int expectedEmls = caseKey == "genai-privilege-spillage-purge-10-cap" ? 12 : (caseKey == "genai-chatgpt-enterprise-connectors" ? 2 : 1);
                Assert.Equal(expectedEmls, Directory.GetFiles(dir, "interaction_*.eml").Length);
                if (caseKey == "genai-chatgpt-enterprise-connectors")
                {
                    Assert.Contains("CloudAIApp.SaaS.ChatGPT", await File.ReadAllTextAsync(Path.Combine(dir, "interaction_02.eml")), StringComparison.Ordinal);
                }
            }
            else if (suite == "rsmf")
            {
                var caseKey = root.GetProperty("caseKey").GetString()!;
                var isValid = caseKey.StartsWith("rsmf-valid-", StringComparison.Ordinal);
                Assert.Equal(isValid, expected.GetProperty("valid").GetBoolean());
                Assert.True(expected.GetProperty("eventCount").GetInt32() >= 1);
            }
            else if (root.GetProperty("caseKey").GetString() == "containers-password-bank-partial")
            {
                // Seed -7 starts at slot 4: slots 4, 0, 1 resolve, 2 is lowercase, 3 absent.
                var bank = Path.Combine("first", Path.GetFileNameWithoutExtension(path), "passwords.txt");
                Assert.Equal(new[] { "Fixture-Bank-4", "Fixture-Bank-0", "Fixture-Bank-1", "fixture-bank-2" }, await File.ReadAllLinesAsync(bank));
                var exceptions = expected.GetProperty("exceptions");
                Assert.Equal("wrong-case", exceptions.GetProperty("root.zip!/bank-2.zip").GetString());
                Assert.Equal("omitted", exceptions.GetProperty("root.zip!/bank-3.zip").GetString());
            }
        }
        foreach (var file in Directory.EnumerateFiles("first", "*", SearchOption.AllDirectories))
            Assert.Equal(await File.ReadAllBytesAsync(file), await File.ReadAllBytesAsync(Path.Combine("second", Path.GetRelativePath("first", file))));
    }

    [Theory]
    [InlineData("--benchmark")]
    [InlineData("--chaos-list")]
    [InlineData("--with-metadata")]
    public async Task MixedWorkflow_RejectsBeforeWriting(string flag)
    {
        Assert.Equal(1, await Program.Main([flag, "--conformance-suite", "smoke", "--output-path", "mixed"]));
        Assert.False(Directory.Exists("mixed"));
    }

    [Fact]
    public void RecursiveContainerBudget_EnforcesDepthAndRecordLimits()
    {
        var leaf = new Zipper.Conformance.RecursiveContainerConformanceSuite.Node("leaf.txt", []);
        var rows = new List<(string path, string id, string parent)>();
        Assert.Throws<InvalidDataException>(() => Zipper.Conformance.RecursiveContainerConformanceSuite.Visit(leaf, "leaf.txt", "", 7, rows));
        Assert.Equal(6, Zipper.Conformance.RecursiveContainerConformanceSuite.Visit(leaf, "leaf.txt", "", 6, rows));
        var full = Enumerable.Range(0, 32).Select(i => ($"p{i}", $"DOC{i + 1:D4}", "")).ToList();
        Assert.Throws<InvalidDataException>(() => Zipper.Conformance.RecursiveContainerConformanceSuite.Visit(leaf, "leaf.txt", "", 1, full));
    }
}
