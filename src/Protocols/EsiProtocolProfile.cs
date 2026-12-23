using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Zipper.Protocols;

/// <summary>
/// Declarative regulatory ESI Protocol contract (e.g. sec-2026, doj-atr).
/// </summary>
public sealed record EsiProtocolProfile
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("version")]
    public string Version { get; init; } = "1.0";

    [JsonPropertyName("maxFilesPerFolder")]
    public int MaxFilesPerFolder { get; init; } = 2000;

    [JsonPropertyName("filenamePattern")]
    public string FilenamePattern { get; init; } = "^[A-Za-z0-9_.\\-]+$";

    [JsonPropertyName("requireDatBom")]
    public bool RequireDatBom { get; init; } = true;

    [JsonPropertyName("archiveReader")]
    public string? ArchiveReader { get; init; } = "7zip";

    [JsonPropertyName("contractSourceDate")]
    public string? ContractSourceDate { get; init; }

    [JsonIgnore]
    public Sec2026FieldContract? FieldContract { get; init; }

    private static readonly Lazy<Sec2026FieldContract> EmbeddedSec2026Contract = new(Sec2026FieldContract.LoadEmbedded);

    public static readonly EsiProtocolProfile Sec2026 = new()
    {
        Id = "sec-2026",
        Version = "2026-08",
        ContractSourceDate = "August 2026",
        MaxFilesPerFolder = 2000,
        FilenamePattern = "^[A-Za-z0-9_.\\-]+$",
        RequireDatBom = true,
        ArchiveReader = "7zip",
        FieldContract = EmbeddedSec2026Contract.Value,
    };

    public static readonly EsiProtocolProfile DojAtr = new()
    {
        Id = "doj-atr",
        Version = "2026-01",
        MaxFilesPerFolder = 5000,
        FilenamePattern = "^[A-Za-z0-9_.\\-]+$",
        RequireDatBom = true,
        ArchiveReader = "7zip",
    };

    public static bool TryResolve(string? id, string? filePath, out EsiProtocolProfile? profile, out string? error)
    {
        profile = null;
        error = null;

        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(filePath))
        {
            error = "Specify either --esi-protocol or --esi-protocol-file, not both.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(id))
        {
            if (string.Equals(id, "sec-2026", StringComparison.OrdinalIgnoreCase))
            {
                profile = Sec2026;
                return true;
            }

            if (string.Equals(id, "doj-atr", StringComparison.OrdinalIgnoreCase))
            {
                profile = DojAtr;
                return true;
            }

            error = $"Unknown --esi-protocol '{id}'. Expected 'sec-2026' or 'doj-atr'.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            return TryLoadCustomFile(filePath, out profile, out error);
        }

        return true;
    }

    private static bool TryLoadCustomFile(string filePath, out EsiProtocolProfile? profile, out string? error)
    {
        profile = null;
        error = null;
        if (!File.Exists(filePath))
        {
            error = $"ESI protocol file not found: '{filePath}'.";
            return false;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<EsiProtocolProfile>(File.ReadAllText(filePath));
            if (loaded is null || string.IsNullOrWhiteSpace(loaded.Id) || loaded.MaxFilesPerFolder <= 0)
            {
                error = $"Invalid ESI protocol file '{filePath}': requires non-empty 'id' and positive 'maxFilesPerFolder'.";
                return false;
            }

            if (!TryValidateFilenamePattern(loaded.FilenamePattern, out error))
            {
                return false;
            }

            profile = loaded;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Failed to parse ESI protocol file '{filePath}': {ex.Message}";
            return false;
        }
    }

    internal static readonly TimeSpan FilenamePatternTimeout = TimeSpan.FromSeconds(1);

    private static readonly ConcurrentDictionary<string, Regex> CompiledPatternCache = new(StringComparer.Ordinal);

    internal Regex GetCompiledFilenameRegex() => GetOrCompileFilenamePattern(this.FilenamePattern);

    internal static Regex GetOrCompileFilenamePattern(string pattern) =>
        CompiledPatternCache.GetOrAdd(
            pattern,
            static p => new Regex(p, RegexOptions.Compiled | RegexOptions.CultureInvariant, FilenamePatternTimeout));

    internal static bool TryValidateFilenamePattern(string? pattern, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "ESI protocol 'filenamePattern' must be a non-empty regular expression.";
            return false;
        }

        try
        {
            _ = GetOrCompileFilenamePattern(pattern);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = $"ESI protocol 'filenamePattern' is not a valid regular expression: {ex.Message}";
            return false;
        }
    }
}
