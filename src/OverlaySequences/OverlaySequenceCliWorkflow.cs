using Zipper.Cli.Modules;

namespace Zipper.OverlaySequences;

/// <summary>
/// Overlay Sequence CLI workflow (REQ-289): a Program short-circuit, not a generation
/// mode. Builds the typed <see cref="OverlaySequenceRequest"/> from raw module values —
/// never OutputModule.TryBuild or MetadataModule.TryBuild — enforces the closed flag set,
/// and publishes the sequence folder. Exit codes: 0 published, 1 validation or generation
/// failure (no partial publication), 130 cancellation.
/// </summary>
internal static class OverlaySequenceCliWorkflow
{
    /// <summary>The closed flag set of this workflow: nothing else may be combined with
    /// --overlay-sequence, even a flag explicitly set to its default.</summary>
    private static readonly string[] AllowedFlags =
    [
        "--overlay-sequence", "--seed", "--output-path",
    ];

    public static async Task<int> RunAsync(CliModuleSet modules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(modules);

        var disallowed = modules.ConsumedFlags
            .Where(flag => !AllowedFlags.Contains(flag, StringComparer.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (disallowed.Count > 0)
        {
            Console.Error.WriteLine(
                $"Error: --overlay-sequence accepts only --overlay-sequence, --seed, and --output-path. Disallowed flag{(disallowed.Count == 1 ? string.Empty : "s")}: {string.Join(", ", disallowed)}.");
            return 1;
        }

        if (!modules.Metadata.Seed.HasValue)
        {
            Console.Error.WriteLine("Error: --overlay-sequence requires --seed.");
            return 1;
        }

        var seed = modules.Metadata.Seed.Value;
        if (seed < 0)
        {
            Console.Error.WriteLine("Error: --seed must be a non-negative integer.");
            return 1;
        }

        var outputPath = modules.Output.RawOutputPath;
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            Console.Error.WriteLine("Error: --output-path is required for --overlay-sequence.");
            return 1;
        }

        OverlaySequenceRequest request;
        try
        {
            request = OverlaySequenceRequest.Create(seed, outputPath);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var published = await OverlaySequencePublisher.PublishAsync(request, cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"Published Overlay Sequence to {published}.");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("\nOperation cancelled.").ConfigureAwait(false);
            return 130;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"\nAn error occurred: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }
}
