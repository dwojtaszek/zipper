using System.Globalization;
using Zipper.Config;
using Zipper.Profiles;

namespace Zipper.Cli.Modules;

/// <summary>Owns the metadata flags (profile, seed, dates, families, collection metadata, attachment rate): parse, validate, and build MetadataConfig.</summary>
public sealed class MetadataModule : CliModule
{
    private bool _withMetadata;
    private bool _withCollectionMetadata;
    private bool _withFamilies;
    private bool _withThreading;
    private string? _threadRealism;
    private string? _mimeRealism;
    private string? _columnProfile;
    private int? _seed;
    private bool _answerKey;
    private bool _roundTripIdentity;
    private int _duplicateRate;
    private bool _timeZoneSpread;
    private string? _dateFormat;
    private int? _emptyPercentage;
    private int? _custodianCount;
    private int _attachmentRate;

    public override IReadOnlyCollection<string> OwnedFlags { get; } = new[]
    {
        "--with-metadata", "--with-collection-metadata", "--with-families", "--with-threading", "--with-email-threading", "--thread-realism",
        "--mime-realism", "--email-mime-realism", "--with-mime-realism",
        "--column-profile", "--seed", "--answer-key", "--round-trip-identity", "--duplicate-rate", "--time-zone-spread", "--date-format", "--empty-percentage", "--custodian-count",
        "--attachment-rate",
    };

    public override bool TakesValue(string flag) => flag is not "--with-metadata" and not "--with-collection-metadata" and not "--with-families" and not "--with-threading" and not "--with-email-threading" and not "--with-mime-realism" and not "--answer-key" and not "--round-trip-identity" and not "--time-zone-spread";

    public override bool TryApply(string flag, string? value)
    {
        switch (flag)
        {
            case "--with-metadata": _withMetadata = true; return true;
            case "--with-collection-metadata": _withCollectionMetadata = true; return true;
            case "--with-families": _withFamilies = true; return true;
            case "--with-threading":
            case "--with-email-threading": _withThreading = true; return true;
            case "--thread-realism":
                if (value is null)
                {
                    Console.Error.WriteLine("Error: --thread-realism requires a value ('default' or 'forks').");
                    return false;
                }
                if (!string.Equals(value, "default", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(value, "forks", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine($"Error: Invalid value for --thread-realism: '{value}'. Expected 'default' or 'forks'.");
                    return false;
                }
                _threadRealism = value.ToLowerInvariant();
                return true;
            case "--mime-realism":
            case "--email-mime-realism":
                if (value is null)
                {
                    Console.Error.WriteLine($"Error: {flag} requires a value.");
                    return false;
                }
                if (!Emails.MimeRealismOptions.TryValidate(value, out var mimeErr))
                {
                    Console.Error.WriteLine($"Error: {mimeErr}");
                    return false;
                }
                _mimeRealism = value;
                return true;
            case "--with-mime-realism":
                _mimeRealism = "standard";
                return true;
            case "--column-profile": _columnProfile = value; return true;
            case "--date-format": _dateFormat = value; return true;
            case "--seed":
                if (value is null) { Console.Error.WriteLine("Error: --seed requires a value."); return false; }
                if (int.TryParse(value, CultureInfo.InvariantCulture, out var seed)) { _seed = seed; return true; }
                Console.Error.WriteLine($"Error: Invalid value for --seed: '{value}'");
                return false;
            case "--answer-key":
                _answerKey = true;
                return true;
            case "--round-trip-identity":
                _roundTripIdentity = true;
                return true;
            case "--duplicate-rate":
                if (value is null) { Console.Error.WriteLine("Error: --duplicate-rate requires a value."); return false; }
                if (int.TryParse(value, CultureInfo.InvariantCulture, out var duplicateRate)) { _duplicateRate = duplicateRate; return true; }
                Console.Error.WriteLine($"Error: Invalid value for --duplicate-rate: '{value}'");
                return false;
            case "--time-zone-spread":
                _timeZoneSpread = true;
                return true;
            case "--empty-percentage":
                if (value is null) { Console.Error.WriteLine("Error: --empty-percentage requires a value."); return false; }
                if (int.TryParse(value, CultureInfo.InvariantCulture, out var emptyPct)) { _emptyPercentage = emptyPct; return true; }
                Console.Error.WriteLine($"Error: Invalid value for --empty-percentage: '{value}'");
                return false;
            case "--custodian-count":
                if (value is null) { Console.Error.WriteLine("Error: --custodian-count requires a value."); return false; }
                if (int.TryParse(value, CultureInfo.InvariantCulture, out var custCount)) { _custodianCount = custCount; return true; }
                Console.Error.WriteLine($"Error: Invalid value for --custodian-count: '{value}'");
                return false;
            case "--attachment-rate":
                if (value is null) { Console.Error.WriteLine("Error: --attachment-rate requires a value."); return false; }
                if (int.TryParse(value, CultureInfo.InvariantCulture, out var attachmentRate)) { _attachmentRate = attachmentRate; return true; }
                Console.Error.WriteLine($"Error: Invalid value for --attachment-rate: '{value}'");
                return false;
            default:
                Console.Error.WriteLine($"Error: Unknown argument or unconsumed value '{flag}'");
                return false;
        }
    }

    public bool HasColumnProfile => !string.IsNullOrEmpty(_columnProfile);

    // Sibling-channel + test-facing raw state. CrossCuttingRules and other modules read these getters.
    public bool WithMetadata => _withMetadata;
    public bool WithCollectionMetadata => _withCollectionMetadata;
    public bool WithFamilies => _withFamilies;
    public bool WithThreading => _withThreading;
    public string? MimeRealism => _mimeRealism;
    public int AttachmentRate => _attachmentRate;
    public string? ColumnProfile => _columnProfile;
    public int? Seed => _seed;
    public bool AnswerKey => _answerKey;
    public bool RoundTripIdentity => _roundTripIdentity;
    public int DuplicateRate => _duplicateRate;
    public bool TimeZoneSpread => _timeZoneSpread;
    public string? ThreadRealism => _threadRealism;
    public string? DateFormat => _dateFormat;
    public int? EmptyPercentage => _emptyPercentage;
    public int? CustodianCount => _custodianCount;

    public bool TryBuild(bool includesEml, bool hasSourceInput, out MetadataConfig config)
    {
        // The eml-participation and source-input flags are owned by OutputModule and
        // SourceInputModule respectively, so they are passed in as parameters.
        if (_attachmentRate < 0 || _attachmentRate > 100)
        {
            Console.Error.WriteLine("Error: Attachment rate must be between 0 and 100.");
            config = default!;
            return false;
        }

        if (_duplicateRate < 0 || _duplicateRate > 100)
        {
            Console.Error.WriteLine("Error: Duplicate rate must be between 0 and 100.");
            config = default!;
            return false;
        }

        if (_emptyPercentage.HasValue && (_emptyPercentage.Value < 0 || _emptyPercentage.Value > 100))
        {
            Console.Error.WriteLine("Error: Empty percentage must be between 0 and 100.");
            config = default!;
            return false;
        }

        if (_custodianCount.HasValue && (_custodianCount.Value < 1 || _custodianCount.Value > 1000))
        {
            Console.Error.WriteLine("Error: Custodian count must be between 1 and 1000.");
            config = default!;
            return false;
        }

        if (_withFamilies && !hasSourceInput && (!includesEml || _attachmentRate <= 0))
        {
            Console.Error.WriteLine("Warning: --with-families is only meaningful when --type eml (or eml participates in --types) and --attachment-rate > 0 are specified.");
        }

        if (_threadRealism is not null && !_withThreading)
        {
            Console.Error.WriteLine("Error: --thread-realism requires --with-threading.");
            config = default!;
            return false;
        }

        if (_withThreading && !includesEml)
        {
            Console.Error.WriteLine("Warning: --with-threading is only meaningful when --type eml (or eml participates in --types) is specified.");
        }

        if (_mimeRealism is not null && !includesEml)
        {
            Console.Error.WriteLine("Warning: --mime-realism is only meaningful when --type eml (or eml participates in --types) is specified.");
        }

        if (HasColumnProfile && !ColumnProfileLoader.IsBuiltInProfile(_columnProfile!))
        {
            if (!PathValidator.IsPathSafe(_columnProfile!, Directory.GetCurrentDirectory()))
            {
                Console.Error.WriteLine($"Error: Path traversal detected in column profile path '{_columnProfile}'. Profile file must reside within working directory.");
                config = default!;
                return false;
            }

            if (!File.Exists(_columnProfile))
            {
                Console.Error.WriteLine($"Error: Column profile '{_columnProfile}' is not a valid built-in profile or file path.\n       Built-in profiles: {string.Join(", ", BuiltInProfiles.ProfileNames)}");
                config = default!;
                return false;
            }
        }

        var withMetadata = _withMetadata;
        if (withMetadata && HasColumnProfile)
        {
            Console.Error.WriteLine("Warning: --column-profile takes precedence over --with-metadata. --with-metadata will be ignored.");
            withMetadata = false;
        }

        ColumnProfile? profile = null;
        if (HasColumnProfile)
        {
            try
            {
                profile = ColumnProfileLoader.Load(_columnProfile!);
            }
            catch (InvalidOperationException ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                config = default!;
                return false;
            }

            if (profile is null)
            {
                Console.Error.WriteLine($"Warning: Failed to load column profile '{_columnProfile}'.");
            }
            else if (_withCollectionMetadata)
            {
                profile = BuiltInProfiles.MergeWithCollectionMetadata(profile);
            }
        }

        config = new MetadataConfig
        {
            WithMetadata = withMetadata,
            ColumnProfile = profile,
            Seed = _seed,
            AnswerKey = _answerKey,
            RoundTripIdentity = _roundTripIdentity,
            DuplicateRate = _duplicateRate,
            TimeZoneSpread = _timeZoneSpread,
            DateFormatOverride = _dateFormat,
            EmptyPercentageOverride = _emptyPercentage,
            CustodianCountOverride = _custodianCount,
            WithFamilies = _withFamilies,
            WithCollectionMetadata = _withCollectionMetadata,
            WithThreading = _withThreading,
            ThreadRealism = _threadRealism,
            MimeRealism = _mimeRealism,
        };
        return true;
    }
}
