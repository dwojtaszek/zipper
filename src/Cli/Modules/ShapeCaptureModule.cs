namespace Zipper.Cli.Modules;

/// <summary>
/// Owns the Shape Capture workflow flags. Parse and raw state only; the typed work
/// is built by <see cref="Zipper.ShapeCapture.ShapeCaptureCliWorkflow"/> — never via
/// OutputModule.TryBuild, which imposes Native File requirements. Not a generation mode.
/// </summary>
public sealed class ShapeCaptureModule : CliModule
{
    private string? _capturePath;
    private string? _shapeOutput;
    private string? _regeneratePath;
    private bool _reviewed;

    public override IReadOnlyCollection<string> OwnedFlags { get; } =
        ["--capture-shape", "--shape-output", "--regenerate-from-shape", "--shape-reviewed"];

    public override bool TakesValue(string flag) => flag is not "--shape-reviewed";

    public override bool TryApply(string flag, string? value)
    {
        switch (flag)
        {
            case "--capture-shape":
                if (value is null)
                {
                    Console.Error.WriteLine("Error: --capture-shape requires a value.");
                    return false;
                }

                _capturePath = value;
                return true;
            case "--shape-output":
                if (value is null)
                {
                    Console.Error.WriteLine("Error: --shape-output requires a value.");
                    return false;
                }

                _shapeOutput = value;
                return true;
            case "--regenerate-from-shape":
                if (value is null)
                {
                    Console.Error.WriteLine("Error: --regenerate-from-shape requires a value.");
                    return false;
                }

                _regeneratePath = value;
                return true;
            case "--shape-reviewed":
                _reviewed = true;
                return true;
            default:
                Console.Error.WriteLine($"Error: Unknown argument or unconsumed value '{flag}'");
                return false;
        }
    }

    public string? RawCapturePath => _capturePath;

    public string? RawShapeOutput => _shapeOutput;

    public string? RawRegeneratePath => _regeneratePath;

    public bool ShapeReviewed => _reviewed;

    public bool IsRequested => _capturePath is not null || _regeneratePath is not null || _shapeOutput is not null || _reviewed;
}
