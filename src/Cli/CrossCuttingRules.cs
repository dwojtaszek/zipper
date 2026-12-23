using Zipper.Cli.Modules;

namespace Zipper.Cli;

/// <summary>
/// Cross-domain CLI validation that no single domain module owns: required-flag gates
/// (--type/--count) plus the Production Set and cross-domain conflict checks.
/// Runs after parse, before any TryBuild. Successor of CliValidator and the mode
/// validators it absorbed.
/// Comparison-mode validation lives in ComparisonModule — it short-circuits before this
/// ever runs (REQ-179).
/// </summary>
internal static class CrossCuttingRules
{
    public static bool Validate(CliModuleSet modules)
    {
        // Source-Driven Generation (--input-csv/--directory-template) supplies File Types and
        // the File Count from Source Records, so --type and --count are not required with it.
        bool hasSourceInput = modules.SourceInput.HasSourceInput;

        if (string.IsNullOrEmpty(modules.Output.FileType) && modules.Output.FileTypes is null && !modules.LoadFile.LoadfileOnly && !modules.Production.ProductionSet && !hasSourceInput)
        {
            Console.Error.WriteLine("Error: --type is required.");
            return false;
        }

        if (!modules.Output.Count.HasValue && !hasSourceInput)
        {
            Console.Error.WriteLine("Error: --count is required.");
            return false;
        }

        if (!ValidateProductionSet(modules) ||
            !ValidateAnswerKey(modules) ||
            !ValidateRoundTripIdentity(modules) ||
            !ValidateCrossCutting(modules) ||
            !ValidateChaosTypes(modules))
        {
            return false;
        }

        return true;
    }

    private static bool ValidateChaosTypes(CliModuleSet modules)
    {
        if (modules.Chaos.ChaosMode && !string.IsNullOrEmpty(modules.Chaos.ChaosTypes))
        {
            var formats = modules.LoadFile.Formats;
            if (formats is not null && formats.Count > 0)
            {
                var validTypesPerFormat = new Dictionary<LoadFileFormat, IReadOnlyList<string>>();
                foreach (var format in formats)
                {
                    validTypesPerFormat[format] = ChaosAnomalyTypes.ForFormat(format);
                }

                var requestedTypes = modules.Chaos.ChaosTypes.Split(',')
                    .Select(t => t.Trim().ToLowerInvariant())
                    .Where(t => !string.IsNullOrEmpty(t))
                    .ToList();

                // Email and TIFF types apply to generated native files and are validated by ChaosModule, not against load file formats.
                var loadFileTypes = requestedTypes.Where(t => !ChaosAnomalyTypes.IsEmail(t) && !ChaosAnomalyTypes.IsTiff(t)).ToList();
                if (requestedTypes.Count > 0 && loadFileTypes.Count == 0)
                {
                    return true;
                }

                // Reject any requested type that is not valid for ANY selected format
                foreach (var requestedType in loadFileTypes)
                {
                    if (!validTypesPerFormat.Values.Any(v => v.Contains(requestedType, StringComparer.OrdinalIgnoreCase)))
                    {
                        Console.Error.WriteLine($"Error: Chaos type '{requestedType}' is not valid for any selected load file format.");
                        return false;
                    }
                }

                // Reject any format whose valid type set matches none of the requested types
                foreach (var format in formats)
                {
                    var validTypes = validTypesPerFormat[format];
                    if (!loadFileTypes.Any(t => validTypes.Contains(t, StringComparer.OrdinalIgnoreCase)))
                    {
                        Console.Error.WriteLine($"Error: --chaos-types selects no valid type for load file format '{format.ToString().ToLowerInvariant()}'. Valid types: {string.Join(", ", validTypes)}");
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static bool ValidateProductionSet(CliModuleSet modules)
    {
        if (modules.Production.ProductionSet && modules.LoadFile.LoadfileOnly)
        {
            Console.Error.WriteLine("Error: --production-set conflicts with --loadfile-only.");
            return false;
        }

        if (modules.Production.ProductionSet && !modules.Bates.HasBatesPrefix)
        {
            Console.Error.WriteLine("Error: --production-set requires --bates-prefix.");
            return false;
        }

        if (modules.Production.RedactedProduction && modules.LoadFile.LoadfileOnly)
        {
            Console.Error.WriteLine("Error: --redacted-production conflicts with --loadfile-only.");
            return false;
        }

        return true;
    }

    private static bool ValidateCrossCutting(CliModuleSet modules)
    {
        var fileTypes = modules.Output.FileTypes;
        if (fileTypes is not null && modules.LoadFile.LoadfileOnly)
        {
            Console.Error.WriteLine("Error: --types is not supported with --loadfile-only.");
            return false;
        }

        if (fileTypes is not null && modules.Metadata.HasColumnProfile)
        {
            Console.Error.WriteLine("Error: --types is not supported with --column-profile. Use --type for profile-driven generation.");
            return false;
        }

        return ValidateSourcePathMode(modules) && ValidateSourceInput(modules) && ValidateColumnProfile(modules);
    }

    private static bool ValidateSourcePathMode(CliModuleSet modules)
    {
        if (modules.Production.SourcePathMode is null)
        {
            return true;
        }

        if (!modules.Production.ProductionSet)
        {
            Console.Error.WriteLine("Error: --source-path-mode requires --production-set.");
            return false;
        }

        if (!modules.SourceInput.HasSourceInput)
        {
            Console.Error.WriteLine("Error: --source-path-mode requires --input-csv or --directory-template.");
            return false;
        }

        return true;
    }

    private static bool ValidateSourceInput(CliModuleSet modules)
    {
        if (modules.SourceInput.HasSourceInput && !string.IsNullOrEmpty(modules.Output.FileType))
        {
            Console.Error.WriteLine("Error: --type cannot be used with --input-csv/--directory-template. File Types come from the Source Records.");
            return false;
        }

        if (modules.SourceInput.HasSourceInput && modules.Output.FileTypes is not null)
        {
            Console.Error.WriteLine("Error: --types cannot be used with --input-csv/--directory-template. File Types come from the Source Records.");
            return false;
        }

        return true;
    }

    private static bool ValidateColumnProfile(CliModuleSet modules)
    {
        if (modules.Metadata.HasColumnProfile && modules.Production.ProductionSet)
        {
            Console.Error.WriteLine("Error: --column-profile is not supported with --production-set.");
            return false;
        }

        return true;
    }

    private static bool ValidateAnswerKey(CliModuleSet modules)
    {
        // --time-zone-spread is compatible with --answer-key: copies share the
        // original's instant and zone; the SentSecond near miss still differs
        // by one second; duplicate groups are unchanged.
        if (!modules.Metadata.AnswerKey)
        {
            return true;
        }

        if (!modules.Metadata.Seed.HasValue)
        {
            Console.Error.WriteLine("Error: --answer-key requires --seed.");
            return false;
        }

        string? flag = AnswerKeyConflictFlags(modules).FirstOrDefault();
        if (flag is not null)
        {
            Console.Error.WriteLine($"Error: --answer-key conflicts with {flag}.");
            return false;
        }

        return RejectUnsupportedAnswerKeyFileTypes(modules);
    }

    private static IEnumerable<string> AnswerKeyConflictFlags(CliModuleSet modules)
    {
        if (modules.Production.ProductionSet && !modules.Metadata.RoundTripIdentity)
        {
            yield return "--production-set";
        }

        if (modules.LoadFile.LoadfileOnly)
        {
            yield return "--loadfile-only";
        }

        if (modules.Metadata.WithThreading)
        {
            yield return "--with-threading";
        }

        if (modules.Metadata.ThreadRealism is not null)
        {
            yield return "--thread-realism";
        }

        if (modules.Metadata.MimeRealism is not null)
        {
            yield return "--mime-realism";
        }

        if (modules.Chaos.ChaosMode)
        {
            yield return "--chaos-mode";
        }

        if (modules.SourceInput.HasSourceInput)
        {
            yield return modules.SourceInput.InputCsv is not null ? "--input-csv" : "--directory-template";
        }

        if (modules.Output.TargetZipSize is not null)
        {
            yield return "--target-zip-size";
        }

        if (modules.Metadata.HasColumnProfile)
        {
            yield return "--column-profile";
        }

        if (string.Equals(modules.Hash.Mode, "simulated", StringComparison.OrdinalIgnoreCase))
        {
            yield return "--hash-mode simulated";
        }

        var formats = modules.LoadFile.Formats;
        if (formats is not null && formats.Contains(LoadFileFormat.EdrmXml))
        {
            yield return "--load-file-format edrm-xml";
        }
    }

    private static bool ValidateRoundTripIdentity(CliModuleSet modules)
    {
        if (!modules.Metadata.RoundTripIdentity)
        {
            return true;
        }

        if (!modules.Metadata.AnswerKey)
        {
            Console.Error.WriteLine("Error: --round-trip-identity requires --answer-key.");
            return false;
        }

        if (!modules.Metadata.Seed.HasValue)
        {
            Console.Error.WriteLine("Error: --round-trip-identity requires --seed.");
            return false;
        }

        if (!modules.Production.ProductionSet)
        {
            Console.Error.WriteLine("Error: --round-trip-identity requires --production-set.");
            return false;
        }

        return true;
    }

    private static bool RejectUnsupportedAnswerKeyFileTypes(CliModuleSet modules)
    {
        foreach (var fileType in EnumerateRequestedFileTypes(modules))
        {
            if (string.Equals(fileType, "eml", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileType, "pdf", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string flag = string.IsNullOrEmpty(modules.Output.FileTypes) ? "--type" : "--types";
            Console.Error.WriteLine($"Error: --answer-key conflicts with {flag} {fileType}.");
            return false;
        }

        return true;
    }

    private static IEnumerable<string> EnumerateRequestedFileTypes(CliModuleSet modules)
    {
        if (!string.IsNullOrEmpty(modules.Output.FileType))
        {
            yield return modules.Output.FileType;
        }

        if (string.IsNullOrEmpty(modules.Output.FileTypes))
        {
            yield break;
        }

        foreach (var part in modules.Output.FileTypes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = part.IndexOf(':', StringComparison.Ordinal);
            yield return colon >= 0 ? part[..colon] : part;
        }
    }
}
