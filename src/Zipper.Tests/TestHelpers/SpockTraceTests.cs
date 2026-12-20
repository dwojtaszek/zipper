using Xunit;

namespace Zipper.Tests.TestHelpers;

public sealed class SpockTraceTests
{
    private const string Spec = "specs/formal/LoadFileBackgroundWriter.spock";

    private const string Init = """
        {"state":{"enqueued":0,"queue_len":0,"queue_closed":false,"abort_writes":false,"rented":0,"returned":0,"written":0,"producer":"Running","writer":"Running","writer_error":false,"producer_read_while_writer_active":false,"surfaced":"None"}}
        """;

    [Fact]
    public async Task RunAsync_HappyBoundedTrace_ShouldExitZero()
    {
        var ndjson = string.Join('\n',
            Init,
            """{"action":"producer_enqueue","state":{"enqueued":1,"queue_len":1,"rented":1}}""",
            """{"action":"producer_enqueue","state":{"enqueued":2,"queue_len":2,"rented":2}}""",
            """{"action":"producer_complete","state":{"producer":"Done","queue_closed":true}}""",
            """{"action":"writer_consume","state":{"queue_len":1,"returned":1,"written":1}}""",
            """{"action":"writer_consume","state":{"queue_len":0,"returned":2,"written":2}}""",
            """{"action":"writer_finish","state":{"writer":"Done"}}""",
            """{"action":"coordinator_finish","state":{"surfaced":"Ok"}}""");

        var result = await SpockTrace.RunAsync(Spec, ndjson, "bounded");
        Assert.True(result.ExitCode == 0, $"Expected exit 0, got {result.ExitCode}.{Environment.NewLine}{result.Stdout}{result.Stderr}");
    }

    [Fact]
    public async Task RunAsync_QueueOverCapacityTrace_ShouldExitFourteen()
    {
        var ndjson = string.Join('\n',
            Init,
            """{"action":"producer_enqueue","state":{"enqueued":1,"queue_len":1,"rented":1}}""",
            """{"action":"producer_enqueue","state":{"enqueued":2,"queue_len":3,"rented":2}}""");

        var result = await SpockTrace.RunAsync(Spec, ndjson, "bounded");
        Assert.True(result.ExitCode == 14, $"Expected exit 14, got {result.ExitCode}.{Environment.NewLine}{result.Stdout}{result.Stderr}");
    }

    [Fact]
    public void ResolveCommand_ShouldTargetTraceStdinAndPinnedCli()
    {
        var (fileName, arguments) = SpockTrace.ResolveCommand("/tmp/spec.spock", "bounded");
        Assert.Equal(new[] { "trace", "/tmp/spec.spock", "-", "--json", "--model", "bounded" }, arguments[^6..]);
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPOCK_BIN")))
        {
            Assert.Contains("--package=" + SpockTrace.CliPackage, arguments);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal("cmd.exe", fileName);
                Assert.Equal("/c", arguments[0]);
                Assert.Equal("npx", arguments[1]);
            }
            else
            {
                Assert.Equal("npx", fileName);
            }
        }
    }
}
