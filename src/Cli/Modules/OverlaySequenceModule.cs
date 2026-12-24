namespace Zipper.Cli.Modules;

/// <summary>
/// Owns the Overlay Sequence workflow flag (--overlay-sequence): parse and raw state
/// only. The typed request is built by
/// <see cref="Zipper.OverlaySequences.OverlaySequenceCliWorkflow"/> from raw module
/// values — never via OutputModule.TryBuild or MetadataModule.TryBuild (no
/// FileGenerationRequest fields, no fourth IGenerationMode).
/// </summary>
public sealed class OverlaySequenceModule : CliModule
{
    private bool _requested;

    public override IReadOnlyCollection<string> OwnedFlags { get; } = ["--overlay-sequence"];

    public override bool TakesValue(string flag) => false;

    public override bool TryApply(string flag, string? value)
    {
        switch (flag)
        {
            case "--overlay-sequence":
                _requested = true;
                return true;
            default:
                Console.Error.WriteLine($"Error: Unknown argument or unconsumed value '{flag}'");
                return false;
        }
    }

    /// <summary>True when --overlay-sequence was supplied.</summary>
    public bool IsRequested => _requested;
}
