using System.Globalization;
using Zipper.Config;

namespace Zipper.Cli.Modules;

/// <summary>Owns --bates-prefix, --bates-start, --bates-digits, --bates-page-suffix: parse, validate, and build BatesNumberConfig.</summary>
public sealed class BatesModule : CliModule
{
    private const int MaxBatesPrefixBytes = 200;

    private string? _prefix;
    private long? _start;
    private int? _digits;
    private IReadOnlyList<string>? _prefixes;
    private IReadOnlyList<long>? _starts;
    private bool _pageSuffix;

    public override IReadOnlyCollection<string> OwnedFlags { get; } = new[] { "--bates-prefix", "--bates-start", "--bates-digits", "--bates-page-suffix" };

    public override bool TakesValue(string flag) => flag != "--bates-page-suffix";

    public override bool TryApply(string flag, string? value)
    {
        switch (flag)
        {
            case "--bates-page-suffix":
                _pageSuffix = true;
                return true;
            case "--bates-prefix":
                if (value is null)
                {
                    Console.Error.WriteLine("Error: --bates-prefix requires a value.");
                    return false;
                }
                var prefixes = value.Contains(',', StringComparison.Ordinal)
                    ? value.Split(',').Select(p => p.Trim()).ToList()
                    : new List<string> { value };
                // Each prefix reaches the Production Manifest metadata block as a
                // Bates Number value, so the limit applies per prefix, not to the
                // comma-joined flag value (REQ-225).
                if (prefixes.Any(p => System.Text.Encoding.UTF8.GetByteCount(p) > MaxBatesPrefixBytes))
                {
                    Console.Error.WriteLine($"Error: --bates-prefix must not exceed {MaxBatesPrefixBytes} UTF-8 bytes.");
                    return false;
                }
                _prefix = value;
                _prefixes = prefixes;
                return true;
            case "--bates-start":
                if (value is null)
                {
                    Console.Error.WriteLine("Error: --bates-start requires a value.");
                    return false;
                }
                if (value.Contains(',', StringComparison.Ordinal))
                {
                    var starts = new List<long>();
                    foreach (var part in value.Split(','))
                    {
                        if (long.TryParse(part.Trim(), CultureInfo.InvariantCulture, out var sVal))
                        {
                            starts.Add(sVal);
                        }
                        else
                        {
                            Console.Error.WriteLine($"Error: Invalid value for --bates-start: '{value}'");
                            return false;
                        }
                    }
                    _starts = starts;
                    _start = starts[0];
                }
                else if (long.TryParse(value, CultureInfo.InvariantCulture, out var batesStart))
                {
                    _start = batesStart;
                    _starts = new List<long> { batesStart };
                }
                else
                {
                    Console.Error.WriteLine($"Error: Invalid value for --bates-start: '{value}'");
                    return false;
                }
                return true;
            case "--bates-digits":
                if (value is null)
                {
                    Console.Error.WriteLine("Error: --bates-digits requires a value.");
                    return false;
                }
                if (int.TryParse(value, CultureInfo.InvariantCulture, out var digits))
                {
                    _digits = digits;
                    return true;
                }
                Console.Error.WriteLine($"Error: Invalid value for --bates-digits: '{value}'");
                return false;
            default:
                Console.Error.WriteLine($"Error: Unknown argument or unconsumed value '{flag}'");
                return false;
        }
    }

    public bool HasBatesPrefix => !string.IsNullOrEmpty(_prefix);

    // Sibling-channel + test-facing raw state. CrossCuttingRules and other modules read these getters.
    public string? BatesPrefix => _prefix;
    public long? BatesStart => _start;
    public int? BatesDigits => _digits;
    public IReadOnlyList<string>? BatesPrefixes => _prefixes;
    public IReadOnlyList<long>? BatesStarts => _starts;

    public bool TryBuild(bool productionSet, int rollingCount, string? rollingBatesMode, long? count, out BatesNumberConfig? config)
    {
        // rolling-count / rolling-bates-mode / count were bag fields pre-Phase-3; ProductionModule
        // and OutputModule now own them, so they are passed in as parameters.
        if (productionSet && !ValidateRollingBates(rollingCount, rollingBatesMode, count))
        {
            config = null;
            return false;
        }

        if (_pageSuffix && !HasBatesPrefix)
        {
            Console.Error.WriteLine("Error: --bates-page-suffix requires --bates-prefix.");
            config = null;
            return false;
        }

        if (_prefix is not null || _start is not null || _digits is not null)
        {
            var primaryPrefix = _prefixes is not null && _prefixes.Count > 0 ? _prefixes[0] : (_prefix ?? "DOC");
            var built = new BatesNumberConfig
            {
                Prefix = primaryPrefix,
                Start = _start ?? 1,
                Digits = _digits ?? 8,
                Prefixes = _prefixes,
                Starts = _starts,
                PageSuffix = _pageSuffix,
            };
            if (!BatesSequence.TryCreate(built, out _, out var error))
            {
                Console.Error.WriteLine($"Error: {error}");
                config = null;
                return false;
            }
            config = HasBatesPrefix ? built : null;
        }
        else
        {
            config = null;
        }

        return true;
    }

    /// <summary>
    /// Prints the advisory platform limit warnings (REQ-240) for a built Bates configuration. Call it once the
    /// Output count is known, so a source-driven run is checked against its Source Record count. Pass the
    /// largest page count a document can have (the --tiff-pages maximum) so the page suffix width is checked.
    /// </summary>
    public static void WarnPlatformLimits(BatesNumberConfig config, ProductionConfig production, long documentCount, int maxPagesPerDocument = 1)
    {
        ArgumentNullException.ThrowIfNull(production);

        // Only a Production Set generates its rolling sets; any other run numbers one sequence.
        var rollingCount = production.ProductionSet ? production.RollingCount : 1;
        foreach (var warning in BatesPlatformLimits.Evaluate(config, documentCount, rollingCount, production.RollingBatesMode, maxPagesPerDocument))
        {
            Console.Error.WriteLine($"Warning: {warning}");
        }
    }

    private bool ValidateRollingBates(int rollingCount, string? rollingBatesMode, long? count)
    {
        if (_prefixes is not null)
        {
            if (_prefixes.Count > 1 && _prefixes.Count != rollingCount)
            {
                Console.Error.WriteLine("Error: Number of bates prefixes must match rolling count.");
                return false;
            }
            if (_prefixes.Any(string.IsNullOrWhiteSpace))
            {
                Console.Error.WriteLine("Error: Bates prefix cannot be empty or whitespace.");
                return false;
            }
            foreach (var p in _prefixes)
            {
                if (!BatesSequence.ValidatePrefix(p, out var errorMessage))
                {
                    Console.Error.WriteLine($"Error: {errorMessage}");
                    return false;
                }
            }
        }

        if (_starts is not null && _starts.Count > 1 && _starts.Count != rollingCount)
        {
            Console.Error.WriteLine("Error: Number of bates starts must match rolling count.");
            return false;
        }

        var ranges = new List<(string Prefix, long Start, long End)>();
        long currentStart = _start ?? 1;
        long fileCount = count ?? 0;
        var mode = rollingBatesMode?.ToLowerInvariant() ?? "continuous";

        for (int i = 0; i < rollingCount; i++)
        {
            string prefix = _prefixes is not null && _prefixes.Count > i
                ? _prefixes[i]
                : _prefix ?? string.Empty;

            long start;
            if (mode == "restart")
            {
                start = _starts is not null && _starts.Count > i
                    ? _starts[i]
                    : _start ?? 1;
            }
            else // continuous
            {
                if (_starts is not null && _starts.Count > i)
                {
                    start = _starts[i];
                }
                else
                {
                    start = currentStart;
                }
            }

            if (!TryAddRangeOffset(start, (Int128)fileCount - 1, i + 1, out var end))
            {
                return false;
            }

            ranges.Add((prefix, start, end));

            // Only the next set's continuous start depends on this range, so compute it only
            // when a following set exists and does not supply its own start.
            if (NeedsContinuousNextStart(mode, i, rollingCount)
                && !TryAddRangeOffset(end, 1, i + 2, out currentStart))
            {
                return false;
            }
        }

        return ValidateNoOverlappingRanges(ranges, mode);
    }

    private bool NeedsContinuousNextStart(string mode, int index, int rollingCount) =>
        mode == "continuous" && index + 1 < rollingCount && (_starts is null || _starts.Count <= index + 1);

    private static bool TryAddRangeOffset(long value, Int128 offset, int setNumber, out long result)
    {
        Int128 sum = (Int128)value + offset;
        if (sum < long.MinValue || sum > long.MaxValue)
        {
            Console.Error.WriteLine($"Error: Bates Number range for set {setNumber} is outside the supported 64-bit range.");
            result = 0;
            return false;
        }

        result = (long)sum;
        return true;
    }

    private static bool ValidateNoOverlappingRanges(List<(string Prefix, long Start, long End)> ranges, string modeStr)
    {
        for (int i = 0; i < ranges.Count; i++)
        {
            for (int j = i + 1; j < ranges.Count; j++)
            {
                if (string.Equals(ranges[i].Prefix, ranges[j].Prefix, StringComparison.OrdinalIgnoreCase))
                {
                    long maxStart = Math.Max(ranges[i].Start, ranges[j].Start);
                    long minEnd = Math.Min(ranges[i].End, ranges[j].End);
                    if (maxStart <= minEnd && (modeStr != "restart" || ranges[i].Start != ranges[j].Start))
                    {
                        Console.Error.WriteLine(
                            $"Error: Bates ranges overlap for prefix '{ranges[i].Prefix}': " +
                            $"Set {i + 1} ({ranges[i].Start}-{ranges[i].End}) and " +
                            $"Set {j + 1} ({ranges[j].Start}-{ranges[j].End}).");
                        return false;
                    }
                }
            }
        }

        return true;
    }
}
