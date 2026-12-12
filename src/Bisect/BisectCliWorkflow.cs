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

    internal static async Task<int> RunAsync(string[] args)
    {
        if (!TryParseArgs(args, out var command, out var timeoutSeconds, out var maxSteps, out var baseArgs, out var initialCount, out var error))
        {
            await Console.Error.WriteLineAsync($"Error: {error}").ConfigureAwait(false);
            return 1;
        }

        Task<bool> ProbeAsync(IReadOnlyList<string> candidateArgs) =>
            RunProbeAsync(candidateArgs, command!, timeoutSeconds);

        if (!await ProbeAsync(baseArgs).ConfigureAwait(false))
        {
            await Console.Error.WriteLineAsync("Error: Initial run did not reproduce a failure (target command exited 0).").ConfigureAwait(false);
            return 1;
        }

        var indices = Enumerable.Range(1, initialCount).ToList();
        var (minimal, stepsUsed) = await DdminReducer.ReduceAsync(
            indices,
            subset => ProbeAsync(WithCount(baseArgs, subset.Count)),
            maxSteps).ConfigureAwait(false);

        var minimalArgs = WithCount(baseArgs, minimal.Count);
        List<string> stripped;
        (minimalArgs, stripped, stepsUsed) = await DdminReducer.StripOptionalFlagsAsync(
            minimalArgs,
            ProbeAsync,
            maxSteps,
            stepsUsed).ConfigureAwait(false);

        if (!await VerifyConsistentAsync(() => ProbeAsync(minimalArgs)).ConfigureAwait(false))
        {
            await Console.Error.WriteLineAsync("Error: Flaky predicate detected — minimal reproducer did not fail consistently across two verification runs.").ConfigureAwait(false);
            return 2;
        }

        Console.WriteLine($"Bisection complete: {initialCount} -> {minimal.Count} record(s) in {stepsUsed} step(s).");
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
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    error = "--bisect-cmd requires a command value.";
                    return false;
                }
                command = args[++i];
            }
            else if (string.Equals(arg, "--bisect-timeout", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out timeoutSeconds) || timeoutSeconds <= 0)
                {
                    error = "--bisect-timeout requires a positive integer (seconds).";
                    return false;
                }
            }
            else if (string.Equals(arg, "--bisect-max-steps", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out maxSteps) || maxSteps <= 0)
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

    internal static List<string> WithCount(IReadOnlyList<string> args, int count)
    {
        var result = new List<string>(args.Count + 2);
        bool replaced = false;
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--count", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                result.Add("--count");
                result.Add(count.ToString(CultureInfo.InvariantCulture));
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
            result.Add("--count");
            result.Add(count.ToString(CultureInfo.InvariantCulture));
        }

        return result;
    }

    internal static async Task<bool> RunProbeAsync(IReadOnlyList<string> generationArgs, string command, int timeoutSeconds)
    {
        string tempDir = Path.Combine(Directory.GetCurrentDirectory(), $".zipper-bisect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var probeArgs = ReplaceOutputPath(generationArgs, tempDir);
            int genExit = await Program.Main(probeArgs.ToArray()).ConfigureAwait(false);
            if (genExit != 0)
            {
                return false;
            }

            return ExecuteTargetCommand(command, tempDir, timeoutSeconds);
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
