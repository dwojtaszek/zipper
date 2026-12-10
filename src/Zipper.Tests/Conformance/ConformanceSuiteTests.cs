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
    public async Task Suite_ReplaysAllCases(string suite, int count)
    {
        foreach (var output in new[] { "first", "second" })
            Assert.Equal(0, await Program.Main(["--conformance-suite", suite, "--seed", "-7", "--output-path", output]));
        Assert.Equal(count, Directory.GetFiles("first", "*.json").Length);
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
}
