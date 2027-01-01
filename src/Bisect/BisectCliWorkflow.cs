using System.Diagnostics;
using System.Globalization;

namespace Zipper.Bisect;

/// <summary>
/// Pre-dispatch CLI short-circuit for deterministic failure bisection (--bisect-cmd / ddmin).
/// </summary>
internal static class BisectCliWorkflow
{
    private const int DefaultTimeoutSeconds = 30;
    private const int DefaultMaxSteps = 64;
    internal const int MaxTimeoutSeconds = int.MaxValue / 1000;

    private enum ProbeOutcome
    {
        TargetFailed,
        TargetPassed,
        GenerationFailed,
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (!TryParseArgs(args, out var command, out var timeoutSeconds, out var maxSteps, out var baseArgs, out _, out var error))
        {
            await Console.Error.WriteLineAsync($"Error: {error}").ConfigureAwait(false);
            return 1;
        }

        var validationArgs = ReplaceOutputPath(baseArgs, Path.Combine(Directory.GetCurrentDirectory(), $".zipper-bisect-validate-{Guid.NewGuid():N}"));
        var request = Cli.Pipeline.Build(validationArgs.ToArray());
        if (request is null)
        {
            await Console.Error.WriteLineAsync("Error: Initial generation request is invalid.").ConfigureAwait(false);
            return 1;
        }

        int initialCount = request.Output.FileCount > int.MaxValue
            ? int.MaxValue
            : (int)request.Output.FileCount;

        async Task<ProbeOutcome> ProbeAsync(IReadOnlyList<string> candidateArgs) =>
            await RunProbeOutcomeAsync(candidateArgs, command!, timeoutSeconds).ConfigureAwait(false);

        async Task<bool> FailedAsync(IReadOnlyList<string> candidateArgs) =>
            await ProbeAsync(candidateArgs).ConfigureAwait(false) == ProbeOutcome.TargetFailed;

        var initialOutcome = await ProbeAsync(baseArgs).ConfigureAwait(false);
        if (initialOutcome == ProbeOutcome.GenerationFailed)
        {
            await Console.Error.WriteLineAsync("Error: Initial generation failed before the target command ran.").ConfigureAwait(false);
            return 1;
        }

        if (initialOutcome != ProbeOutcome.TargetFailed)
        {
            await Console.Error.WriteLineAsync("Error: Initial run did not reproduce a failure (target command exited 0).").ConfigureAwait(false);
            return 1;
        }

        var indices = request.Output.RecordIndexes is { Count: > 0 } selected
            ? selected.ToList()
            : Enumerable.Range(1, initialCount).Select(i => (long)i).ToList();
        var (minimal, stepsUsed) = await DdminReducer.ReduceAsync(
            indices,
            subset => FailedAsync(WithRecordIndexes(baseArgs, subset)),
            maxSteps).ConfigureAwait(false);

        var minimalArgs = WithRecordIndexes(baseArgs, minimal);
        List<string> stripped;
        (minimalArgs, stripped, stepsUsed) = await DdminReducer.StripOptionalFlagsAsync(
            minimalArgs,
            FailedAsync,
            maxSteps,
            stepsUsed).ConfigureAwait(false);

        if (!await VerifyConsistentAsync(() => FailedAsync(minimalArgs)).ConfigureAwait(false))
        {
            await Console.Error.WriteLineAsync("Error: Flaky predicate detected — minimal reproducer did not fail consistently across two verification runs.").ConfigureAwait(false);
            return 2;
        }

        Console.WriteLine($"Bisection complete: {indices.Count} -> {minimal.Count} record(s) in {stepsUsed} step(s).");
        if (stripped.Count > 0)
        {
            Console.WriteLine($"Stripped flags: {string.Join(", ", stripped)}");
        }
        Console.WriteLine($"Minimal args: {string.Join(" ", minimalArgs)}");
        return 0;
    }

    internal static async Task<bool> VerifyConsistentAsync(Func<Task<bool>> probeAsync)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!await probeAsync().ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TryParseArgs(
        string[] args,
        out string? command,
        out int timeoutSeconds,
        out int maxSteps,
        out List<string> baseArgs,
        out int initialCount,
        out string? error)
    {
        command = null;
        timeoutSeconds = DefaultTimeoutSeconds;
        maxSteps = DefaultMaxSteps;
        baseArgs = [];
        initialCount = 1;
        error = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--bisect-cmd", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadNextArg(args, ref i, out command) || string.IsNullOrWhiteSpace(command))
                {
                    error = "--bisect-cmd requires a command value.";
                    return false;
                }
            }
            else if (string.Equals(arg, "--bisect-timeout", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadBoundedInt(args, ref i, MaxTimeoutSeconds, out timeoutSeconds))
                {
                    error = $"--bisect-timeout requires a positive integer (seconds) no greater than {MaxTimeoutSeconds}.";
                    return false;
                }
            }
            else if (string.Equals(arg, "--bisect-max-steps", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadBoundedInt(args, ref i, int.MaxValue, out maxSteps))
                {
                    error = "--bisect-max-steps requires a positive integer.";
                    return false;
                }
            }
            else
            {
                baseArgs.Add(arg);
            }
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            error = "--bisect-cmd is required for bisection.";
            return false;
        }

        string[] disallowed = ["--archive-test-suite", "--archive-test-cases", "--conformance-suite", "--conformance-cases", "--benchmark", "--chaos-list", "--zip-workload", "--explain-request"];
        if (baseArgs.Any(a => disallowed.Contains(a, StringComparer.OrdinalIgnoreCase)))
        {
            error = "--bisect-cmd cannot be combined with standalone commands.";
            return false;
        }

        var rawFlag = baseArgs.Find(a => Cli.Modules.RawCollectionModule.Flags.Contains(a, StringComparer.OrdinalIgnoreCase));
        if (rawFlag is not null)
        {
            error = $"--bisect-cmd cannot be combined with {rawFlag}.";
            return false;
        }

        for (int i = 0; i < baseArgs.Count - 1; i++)
        {
            if (string.Equals(baseArgs[i], "--count", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(baseArgs[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                && parsed > 0)
            {
                initialCount = parsed;
                break;
            }
        }

        return true;
    }

    private static bool TryReadNextArg(string[] args, ref int i, out string? token)
    {
        if (i + 1 >= args.Length)
        {
            token = null;
            return false;
        }

        token = args[i + 1];
        i++;
        return true;
    }

    private static bool TryReadBoundedInt(string[] args, ref int i, int maxInclusive, out int value)
    {
        value = 0;
        return TryReadNextArg(args, ref i, out var token)
            && int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            && value > 0
            && value <= maxInclusive;
    }

    internal static List<string> WithRecordIndexes(IReadOnlyList<string> args, IReadOnlyList<long> indexes)
    {
        var result = new List<string>(args.Count + 2);
        bool replaced = false;
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--record-indexes", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                result.Add("--record-indexes");
                result.Add(string.Join(',', indexes));
                i++;
                replaced = true;
            }
            else
            {
                result.Add(args[i]);
            }
        }

        if (!replaced)
        {
            result.Add("--record-indexes");
            result.Add(string.Join(',', indexes));
        }

        return result;
    }

    internal static async Task<bool> RunProbeAsync(IReadOnlyList<string> generationArgs, string command, int timeoutSeconds)
        => await RunProbeOutcomeAsync(generationArgs, command, timeoutSeconds).ConfigureAwait(false) == ProbeOutcome.TargetFailed;

    private static async Task<ProbeOutcome> RunProbeOutcomeAsync(IReadOnlyList<string> generationArgs, string command, int timeoutSeconds)
    {
        string tempDir = Path.Combine(Directory.GetCurrentDirectory(), $".zipper-bisect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var probeArgs = ReplaceOutputPath(generationArgs, tempDir);
            int genExit = await Program.Main(probeArgs.ToArray()).ConfigureAwait(false);
            if (genExit != 0)
            {
                return ProbeOutcome.GenerationFailed;
            }

            return ExecuteTargetCommand(command, tempDir, timeoutSeconds)
                ? ProbeOutcome.TargetFailed
                : ProbeOutcome.TargetPassed;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    internal static bool ExecuteTargetCommand(string command, string candidatePath, int timeoutSeconds)
    {
        bool isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(isWindows ? "/c" : "-c");
        psi.ArgumentList.Add(command);
        psi.Environment["ZIPPER_BISECT_PATH"] = candidatePath;

        using var process = Process.Start(psi);
        if (process is null)
        {
            return false;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!process.WaitForExit(timeoutSeconds * 1000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Process exited between WaitForExit and Kill.
            }

            return true;
        }

        return process.ExitCode != 0;
    }

    private static List<string> ReplaceOutputPath(IReadOnlyList<string> args, string outputPath)
    {
        var result = new List<string>(args.Count + 2);
        bool replaced = false;
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--output-path", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                result.Add("--output-path");
                result.Add(outputPath);
                i++;
                replaced = true;
            }
            else
            {
                result.Add(args[i]);
            }
        }

        if (!replaced)
        {
            result.Add("--output-path");
            result.Add(outputPath);
        }

        return result;
    }
}
