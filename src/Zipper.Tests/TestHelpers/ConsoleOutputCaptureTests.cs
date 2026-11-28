using Xunit;

namespace Zipper.Tests;

public class ConsoleOutputCaptureTests
{
    [Fact]
    public async Task RunWithCapturedOutputAsync_ConcurrentFlows_IsolatesStdoutAndStderr()
    {
        var taskA = ConsoleOutputCapture.RunWithCapturedOutputAsync(async () =>
        {
            Console.WriteLine("out-A-1");
            await Task.Delay(25).ConfigureAwait(false);
            await Console.Error.WriteLineAsync("err-A-1").ConfigureAwait(false);
            await Task.Run(() => Console.WriteLine("out-A-2")).ConfigureAwait(false);
        });

        var taskB = ConsoleOutputCapture.RunWithCapturedOutputAsync(async () =>
        {
            Console.WriteLine("out-B-1");
            await Task.Delay(10).ConfigureAwait(false);
            await Console.Error.WriteLineAsync("err-B-1").ConfigureAwait(false);
            await Task.Run(() => Console.WriteLine("out-B-2")).ConfigureAwait(false);
        });

        var (stdoutA, stderrA) = await taskA;
        var (stdoutB, stderrB) = await taskB;

        Assert.Contains("out-A-1", stdoutA, StringComparison.Ordinal);
        Assert.Contains("out-A-2", stdoutA, StringComparison.Ordinal);
        Assert.DoesNotContain("out-B", stdoutA, StringComparison.Ordinal);
        Assert.Contains("err-A-1", stderrA, StringComparison.Ordinal);
        Assert.DoesNotContain("err-B", stderrA, StringComparison.Ordinal);

        Assert.Contains("out-B-1", stdoutB, StringComparison.Ordinal);
        Assert.Contains("out-B-2", stdoutB, StringComparison.Ordinal);
        Assert.DoesNotContain("out-A", stdoutB, StringComparison.Ordinal);
        Assert.Contains("err-B-1", stderrB, StringComparison.Ordinal);
        Assert.DoesNotContain("err-A", stderrB, StringComparison.Ordinal);
    }
}
