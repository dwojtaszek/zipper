namespace Zipper.OverlaySequences;

/// <summary>
/// Validated Overlay Sequence request (REQ-289): Seed and a new output directory under
/// the working directory. Not a <see cref="FileGenerationRequest"/> and not a generation mode.
/// </summary>
internal sealed record OverlaySequenceRequest
{
    internal required int Seed { get; init; }

    internal required DirectoryInfo OutputDirectory { get; init; }

    internal static OverlaySequenceRequest Create(int seed, string outputPath)
    {
        if (seed < 0)
        {
            throw new ArgumentException("--seed must be a non-negative integer.");
        }

        var outputDirectory = PathValidator.ResolveSecurePath(outputPath, Directory.GetCurrentDirectory())
            ?? throw new ArgumentException($"Output path '{outputPath}' is invalid or outside the working directory.");
        if (outputDirectory.Exists || File.Exists(outputDirectory.FullName))
        {
            throw new InvalidOperationException(
                $"Output target '{outputDirectory.FullName}' already exists. Overlay Sequence publication never merges into or overwrites an existing directory, file, or link.");
        }

        return new OverlaySequenceRequest { Seed = seed, OutputDirectory = outputDirectory };
    }
}
