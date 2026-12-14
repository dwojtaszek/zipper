using System.Diagnostics;

namespace Zipper.Tests.TestHelpers;

/// <summary>
/// Pipes NDJSON protocol traces to <c>spock trace</c> without a NuGet Spock SDK.
/// Override the binary with <c>SPOCK_BIN</c>; otherwise uses pinned <c>npx --package=spock-cli@0.16.0</c>.
/// </summary>
public static class SpockTrace
{
    public const string CliPackage = "spock-cli@0.16.0";
    private const int TimeoutMs = 60_000;

    public static int Run(string specRelativePath, string ndjson, string? model = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(specRelativePath);
        ArgumentNullException.ThrowIfNull(ndjson);

        var repoRoot = RepoRootFinder.Find();
        var specPath = Path.Combine(repoRoot, specRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(specPath))
        {
            throw new FileNotFoundException($"Spock spec not found: {specRelativePath}", specPath);
        }

        var (fileName, arguments) = ResolveCommand(specPath, model);
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = repoRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {fileName} for spock trace.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(ndjson);
        if (!ndjson.EndsWith('\n'))
        {
            process.StandardInput.Write('\n');
        }

        process.StandardInput.Close();
        if (!process.WaitForExit(TimeoutMs))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"spock trace timed out after {TimeoutMs} ms on {specRelativePath}.");
        }

        Task.WaitAll(stdoutTask, stderrTask);
        return process.ExitCode;
    }

    internal static (string FileName, string[] Arguments) ResolveCommand(string specPath, string? model)
    {
        var traceArgs = new List<string> { "trace", specPath, "-", "--json" };
        if (!string.IsNullOrWhiteSpace(model))
        {
            traceArgs.Add("--model");
            traceArgs.Add(model);
        }

        var spockBin = Environment.GetEnvironmentVariable("SPOCK_BIN");
        if (!string.IsNullOrWhiteSpace(spockBin))
        {
            return (spockBin, traceArgs.ToArray());
        }

        var pin = new[] { "--yes", $"--package={CliPackage}", "spock" };
        if (OperatingSystem.IsWindows())
        {
            return ("cmd.exe", new[] { "/c", "npx" }.Concat(pin).Concat(traceArgs).ToArray());
        }

        return ("npx", pin.Concat(traceArgs).ToArray());
    }
}
