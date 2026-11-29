using System.Text;

namespace Zipper.Tests;

public static class ConsoleOutputCapture
{
    private static readonly AsyncLocal<TextWriter?> CurrentOut = new();
    private static readonly AsyncLocal<TextWriter?> CurrentError = new();
    private static readonly object InitLock = new();
    private static bool initialized;

    private static void EnsureInitialized()
    {
        if (Volatile.Read(ref initialized))
        {
            return;
        }

        lock (InitLock)
        {
            if (initialized)
            {
                return;
            }

            Console.SetOut(new AsyncLocalTextWriter(Console.Out, CurrentOut));
            Console.SetError(new AsyncLocalTextWriter(Console.Error, CurrentError));
            Volatile.Write(ref initialized, true);
        }
    }

    public static (string stdout, string stderr) RunWithCapturedOutput(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var (_, stdout, stderr) = RunWithCapturedOutput(() =>
        {
            action();
            return true;
        });
        return (stdout, stderr);
    }

    public static (T result, string stdout, string stderr) RunWithCapturedOutput<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnsureInitialized();
        var previousOut = CurrentOut.Value;
        var previousError = CurrentError.Value;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            CurrentOut.Value = TextWriter.Synchronized(stdout);
            CurrentError.Value = TextWriter.Synchronized(stderr);
            var result = action();
            return (result, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            CurrentOut.Value = previousOut;
            CurrentError.Value = previousError;
        }
    }

    public static async Task<(string stdout, string stderr)> RunWithCapturedOutputAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var (_, stdout, stderr) = await RunWithCapturedOutputAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        return (stdout, stderr);
    }

    public static async Task<(T result, string stdout, string stderr)> RunWithCapturedOutputAsync<T>(Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnsureInitialized();
        var previousOut = CurrentOut.Value;
        var previousError = CurrentError.Value;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            CurrentOut.Value = TextWriter.Synchronized(stdout);
            CurrentError.Value = TextWriter.Synchronized(stderr);
            var result = await action().ConfigureAwait(false);
            return (result, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            CurrentOut.Value = previousOut;
            CurrentError.Value = previousError;
        }
    }

    private sealed class AsyncLocalTextWriter(TextWriter fallback, AsyncLocal<TextWriter?> active) : TextWriter
    {
        private TextWriter Target => active.Value ?? fallback;

        public override Encoding Encoding => this.Target.Encoding;

        public override void Write(char value) => this.Target.Write(value);

        public override void Write(string? value) => this.Target.Write(value);

        public override void Write(char[] buffer, int index, int count) => this.Target.Write(buffer, index, count);

        public override void WriteLine(string? value) => this.Target.WriteLine(value);

        public override void WriteLine() => this.Target.WriteLine();

        public override void Flush() => this.Target.Flush();
    }
}
