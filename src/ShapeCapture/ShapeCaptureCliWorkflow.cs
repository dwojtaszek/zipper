using System.Reflection;
using System.Text.Json;
using Zipper.Cli;
using Zipper.Cli.Modules;

namespace Zipper.ShapeCapture;

/// <summary>
/// Shape Capture CLI workflow (REQ-287/REQ-288): a Program short-circuit, not a
/// generation mode. Capture writes a Shape File; regeneration writes a synthetic
/// delivery. Default generation is unchanged when these flags are off.
/// </summary>
internal static class ShapeCaptureCliWorkflow
{
    internal const string ShapeReviewReminder =
        "Shape Review: inspect this Shape File before it leaves this machine. Rare column names, lengths, and counts can identify a client. Values are never captured.";

    private static readonly string[] CaptureAllowedFlags =
        ["--capture-shape", "--shape-output"];

    private static readonly string[] RegenerateAllowedFlags =
        ["--regenerate-from-shape", "--seed", "--output-path", "--shape-reviewed", "--record-indexes"];

    public static async Task<int> RunAsync(CliModuleSet modules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(modules);

        var capture = modules.ShapeCapture.RawCapturePath is not null;
        var regenerate = modules.ShapeCapture.RawRegeneratePath is not null;
        if (capture && regenerate)
        {
            Console.Error.WriteLine("Error: --capture-shape and --regenerate-from-shape cannot be combined.");
            return 1;
        }

        if (!capture && !regenerate)
        {
            Console.Error.WriteLine("Error: --shape-output and --shape-reviewed require --capture-shape or --regenerate-from-shape.");
            return 1;
        }

        var allowed = capture ? CaptureAllowedFlags : RegenerateAllowedFlags;
        var disallowed = modules.ConsumedFlags
            .Where(flag => !allowed.Contains(flag, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (disallowed.Count > 0)
        {
            var accepted = string.Join(", ", allowed);
            Console.Error.WriteLine(
                $"Error: {(capture ? "--capture-shape" : "--regenerate-from-shape")} accepts only {accepted}. Disallowed flag{(disallowed.Count == 1 ? string.Empty : "s")}: {string.Join(", ", disallowed)}.");
            return 1;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return capture
                ? await CaptureAsync(modules, cancellationToken).ConfigureAwait(false)
                : await RegenerateAsync(modules, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("\nOperation cancelled.").ConfigureAwait(false);
            return 130;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> CaptureAsync(CliModuleSet modules, CancellationToken cancellationToken)
    {
        var source = modules.ShapeCapture.RawCapturePath!;
        if (!PathValidator.IsPathSafe(source, Directory.GetCurrentDirectory()))
        {
            Console.Error.WriteLine($"Error: Path traversal detected in --capture-shape '{ArgumentHelpers.SanitizeForEcho(source)}'. The delivery must reside within the working directory.");
            return 1;
        }

        if (!File.Exists(source) && !Directory.Exists(source))
        {
            Console.Error.WriteLine($"Error: Delivery '{ArgumentHelpers.SanitizeForEcho(source)}' does not exist.");
            return 1;
        }

        var output = modules.ShapeCapture.RawShapeOutput;
        if (string.IsNullOrWhiteSpace(output))
        {
            var stem = Directory.Exists(source) ? Path.GetFileName(Path.GetFullPath(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))) : Path.GetFileNameWithoutExtension(source);
            output = stem + ".shape.json";
        }

        if (!PathValidator.IsPathSafe(output, Directory.GetCurrentDirectory()))
        {
            Console.Error.WriteLine($"Error: Path traversal detected in --shape-output '{ArgumentHelpers.SanitizeForEcho(output)}'. The Shape File must reside within the working directory.");
            return 1;
        }

        var resolvedOutput = Path.GetFullPath(output);
        if (File.Exists(resolvedOutput) || Directory.Exists(resolvedOutput))
        {
            Console.Error.WriteLine($"Error: Shape File target '{resolvedOutput}' already exists. Capture never overwrites an existing file.");
            return 1;
        }

        if (!DeliveryShapeReader.TryCapture(source, ToolVersion(), out var shape, out var error) || shape is null)
        {
            Console.Error.WriteLine($"Error: {error}");
            return 1;
        }

        var parent = Path.GetDirectoryName(resolvedOutput);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        await File.WriteAllBytesAsync(resolvedOutput, ShapeCaptureJson.Serialize(shape), cancellationToken).ConfigureAwait(false);
        Console.WriteLine($"Wrote Shape File {resolvedOutput}.");
        Console.WriteLine(ShapeReviewReminder);
        return 0;
    }

    private static async Task<int> RegenerateAsync(CliModuleSet modules, CancellationToken cancellationToken)
    {
        var shapePath = modules.ShapeCapture.RawRegeneratePath!;
        if (!PathValidator.IsPathSafe(shapePath, Directory.GetCurrentDirectory()))
        {
            Console.Error.WriteLine($"Error: Path traversal detected in --regenerate-from-shape '{ArgumentHelpers.SanitizeForEcho(shapePath)}'. The Shape File must reside within the working directory.");
            return 1;
        }

        if (!File.Exists(shapePath))
        {
            Console.Error.WriteLine($"Error: Shape File '{ArgumentHelpers.SanitizeForEcho(shapePath)}' does not exist.");
            return 1;
        }

        ShapeFile shape;
        try
        {
            shape = ShapeCaptureJson.Parse(await File.ReadAllBytesAsync(shapePath, cancellationToken).ConfigureAwait(false));
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"Error: Invalid Shape File. {ex.Message}");
            return 1;
        }

        if (!shape.Reviewed && !modules.ShapeCapture.ShapeReviewed)
        {
            Console.Error.WriteLine("Error: Shape Review is required before regeneration. Pass --shape-reviewed after a human inspects the Shape File, or set reviewed to true in the file.");
            return 1;
        }

        if (modules.Metadata.Seed is not { } seed)
        {
            Console.Error.WriteLine("Error: --regenerate-from-shape requires --seed.");
            return 1;
        }

        if (seed < 0)
        {
            Console.Error.WriteLine("Error: --seed must be a non-negative integer.");
            return 1;
        }

        var outputPath = modules.Output.RawOutputPath;
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Console.Error.WriteLine("Error: --output-path is required for --regenerate-from-shape.");
            return 1;
        }

        var outputDirectory = PathValidator.ResolveSecurePath(outputPath, Directory.GetCurrentDirectory())
            ?? throw new InvalidOperationException($"Output path '{outputPath}' is invalid or outside the working directory.");
        if (outputDirectory.Exists || File.Exists(outputDirectory.FullName))
        {
            Console.Error.WriteLine($"Error: Output target '{outputDirectory.FullName}' already exists. Regeneration never merges into or overwrites an existing directory.");
            return 1;
        }

        IReadOnlyList<long>? recordIndexes = null;
        if (modules.Output.RecordIndexes is { Count: > 0 } indexes)
        {
            recordIndexes = indexes;
        }

        var written = await ShapeRegenerator.WriteAsync(shape, seed, outputDirectory.FullName, recordIndexes, cancellationToken).ConfigureAwait(false);
        Console.WriteLine($"Wrote synthetic delivery {written}.");
        return 0;
    }

    internal static string ToolVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(Program).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
        {
            return info;
        }

        return asm.GetName().Version?.ToString() ?? "2.0.0";
    }
}
