namespace Zipper.Cli.Modules;

/// <summary>Holds the raw-only flags. Values are validated by the Raw Collection workflow, which owns dispatch (ADR-0011).</summary>
public sealed class RawCollectionModule : CliModule
{
    internal static readonly IReadOnlyList<string> Flags =
    [
        "--raw-matter", "--languages", "--default-language", "--mixed-language-rate", "--timezone", "--timezones",
        "--start-date", "--end-date", "--custodian-gap", "--expected-gap-report",
    ];

    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly List<string> _gaps = [];

    public override IReadOnlyCollection<string> OwnedFlags => Flags;

    public bool IsRequested => _values.ContainsKey("--raw-matter");

    internal IReadOnlyList<string> Gaps => _gaps;

    internal string? Value(string flag) => _values.GetValueOrDefault(flag);

    public override bool TryApply(string flag, string? value)
    {
        if (value is null || !Owns(flag))
        {
            Console.Error.WriteLine($"Error: {flag} requires a value.");
            return false;
        }

        if (string.Equals(flag, "--custodian-gap", StringComparison.Ordinal))
        {
            _gaps.Add(value);
        }
        else
        {
            _values[flag] = value;
        }

        return true;
    }
}
