using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using NodaTime;
using NodaTime.Text;
using Zipper.Cli;
using Zipper.Cli.Modules;
using Zipper.Config;

namespace Zipper.RawCollections;

/// <summary>The one validated input of both explanation and generation (ADR-0011).</summary>
internal sealed record RawCollectionRequest
{
    // Everything else that Standard generation accepts has no meaning for native-file intake.
    private static readonly HashSet<string> SharedFlags = new(StringComparer.Ordinal)
    {
        "--type", "--types", "--count", "--folders", "--custodian-count", "--distribution", "--output-path",
        "--compression", "--seed", "--explain-request", "--attachment-rate", "--with-threading",
        "--with-email-threading", "--thread-realism", "--mime-realism", "--email-mime-realism", "--with-mime-realism",
    };

    private RawCollectionRequest()
    {
    }

    internal required RawMatter Matter { get; init; }
    internal required RawFilePlan Files { get; init; }
    internal required IReadOnlyList<IReadOnlyDictionary<string, int>> Owners { get; init; }
    internal required DistributionType Distribution { get; init; }
    internal required long Seed { get; init; }
    internal required bool SeedGenerated { get; init; }
    internal required string OutputPath { get; init; }
    internal required int AttachmentRate { get; init; }
    internal required ZipEntryCompression Compression { get; init; }
    internal required IReadOnlyDictionary<string, int> Languages { get; init; }
    internal required int MixedFiles { get; init; }
    internal required string ReportingZone { get; init; }

    /// <summary>Display zone per Custodian Root, in owner order.</summary>
    internal required IReadOnlyList<string> OwnerZones { get; init; }

    internal required Emails.MimeRealismOptions MimeRealism { get; init; }

    internal required RawGapPlan? Gaps { get; init; }
    internal required string? GapReportPath { get; init; }

    internal static bool TryCreate(
        CliModuleSet modules, [NotNullWhen(true)] out RawCollectionRequest? request, [NotNullWhen(false)] out string? error)
    {
        request = null;
        var raw = modules.RawCollection;
        var output = modules.Output;

        foreach (string flag in modules.ConsumedFlags.Where(f => !SharedFlags.Contains(f) && !RawCollectionModule.Flags.Contains(f, StringComparer.Ordinal)))
        {
            error = $"{flag} is not available with --raw-matter: {Reason(modules, flag)}.";
            return false;
        }

        RawMatter matter;
        try
        {
            matter = RawMatter.Load(raw.Value("--raw-matter")!);
        }
        catch (ArgumentException)
        {
            error = $"Unknown --raw-matter '{raw.Value("--raw-matter")}'. Supported: corporate-discovery, criminal-prosecution, drug-discovery.";
            return false;
        }

        if (output.Count is not { } count)
        {
            error = "--count is required.";
            return false;
        }

        if (ArgumentHelpers.GetDistributionFromName(output.Distribution) is not { } distribution)
        {
            error = $"Invalid --distribution '{output.Distribution}'. Supported: proportional, gaussian, exponential.";
            return false;
        }

        if (!RawFilePlan.TryCreate(
            count,
            modules.Metadata.CustodianCount,
            modules.ConsumedFlags.Contains("--folders") ? output.Folders : null,
            output.FileType,
            output.FileTypes,
            pstAvailable: true,
            legacyAvailable: true,
            out var files,
            out error))
        {
            return false;
        }

        var legacy = files.Types.Types
            .Where(type => RawLegacyConverter.IsLegacy(type) && files.Types.GetTypeCount(type) > 0)
            .ToList();
        if (legacy.Count > 0 && RawLegacyConverter.Find() is null)
        {
            error = RawLegacyConverter.MissingConverter(legacy);
            return false;
        }

        if (output.Compression is { } compression
            && ArgumentHelpers.GetCompressionMethodFromName(compression) is null or ZipCompressionMethod.Deflate64)
        {
            error = $"Invalid --compression '{compression}'. Supported: store, deflate, bzip2.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(output.RawOutputPath))
        {
            error = "--output-path is required.";
            return false;
        }

        if (!PathValidator.ResolvePathDetails(output.RawOutputPath).IsUsable
            || PathValidator.ResolveSecurePath(output.RawOutputPath, Directory.GetCurrentDirectory()) is not { } outputPath
            || File.Exists(outputPath.FullName))
        {
            error = $"--output-path '{output.RawOutputPath}' must be a directory inside the working directory.";
            return false;
        }

        int attachmentRate = modules.Metadata.AttachmentRate;
        if (attachmentRate is < 0 or > 100)
        {
            error = "--attachment-rate must be between 0 and 100.";
            return false;
        }

        bool mail = files.Types.GetTypeCount("eml") + files.Types.GetTypeCount("pst") > 0;
        if (modules.Metadata.ThreadRealism is not null && !modules.Metadata.WithThreading)
        {
            error = "--thread-realism requires --with-threading.";
            return false;
        }

        if (modules.Metadata.ThreadRealism is { } threads && string.Equals(threads, "forks", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Warning: --thread-realism forks changes nothing, because a Raw Matter's threads are authored and never forked.");
        }

        var realism = Emails.MimeRealismOptions.Parse(modules.Metadata.MimeRealism);
        if (realism.DeliberatelyNonRfc || realism.NestedRfc822)
        {
            error = $"--mime-realism {modules.Metadata.MimeRealism} is not available with --raw-matter: it adds non-rfc or nested mail, and native mail must be well formed.";
            return false;
        }

        if (mail && modules.Metadata.MimeRealism is not null && files.Types.GetTypeCount("eml") == 0)
        {
            Console.Error.WriteLine("Warning: --mime-realism shapes EML only, and this request has no EML.");
        }

        if (!mail && (modules.Metadata.WithThreading || modules.Metadata.MimeRealism is not null || attachmentRate > 0))
        {
            Console.Error.WriteLine("Warning: threading, MIME realism and attachment options have no effect without mail types.");
        }

        var owners = files.PerCustodian(distribution);
        bool seedGenerated = modules.Metadata.Seed is null;
        long seed = modules.Metadata.Seed ?? Random.Shared.Next();

        IReadOnlyDictionary<string, int> languages;
        int mixed = 0;
        try
        {
            languages = RawQuotas.PrimaryLanguages((int)count, raw.Value("--languages"), raw.Value("--default-language") ?? "en");
            if (raw.Value("--mixed-language-rate") is { } rateText)
            {
                if (!int.TryParse(rateText, NumberStyles.None, CultureInfo.InvariantCulture, out int rate) || rate > 100)
                {
                    error = "--mixed-language-rate must be an integer from 0 to 100.";
                    return false;
                }

                mixed = RawQuotas.MixedCount(languages, (int)count, rate);
            }
        }
        catch (ArgumentException ex)
        {
            error = $"--languages: {ex.Message}";
            return false;
        }

        string reportingZone;
        IReadOnlyList<string> ownerZones;
        try
        {
            reportingZone = CanonicalZone(raw.Value("--timezone") ?? "UTC");
            ownerZones = ZonesByOwner(raw.Value("--timezones"), reportingZone, owners, languages, seed, matter);
        }
        catch (ArgumentException ex)
        {
            error = $"--timezone/--timezones: {ex.Message}";
            return false;
        }

        if (!TryPlanGaps(raw, owners, seed, out var gaps, out error)
            || !TryResolveReport(raw.Value("--expected-gap-report"), outputPath.FullName, gaps, out var report, out error))
        {
            return false;
        }

        request = new RawCollectionRequest
        {
            Matter = matter,
            Files = files,
            Owners = owners,
            Distribution = distribution,
            Seed = seed,
            SeedGenerated = seedGenerated,
            OutputPath = outputPath.FullName,
            AttachmentRate = attachmentRate,
            Compression = ArgumentHelpers.GetCompressionMethodFromName(output.Compression ?? "deflate") switch
            {
                ZipCompressionMethod.Store => CompressionLevel.NoCompression,
                ZipCompressionMethod.BZip2 => new ZipEntryCompression(ZipCompressionMethod.BZip2),
                _ => CompressionLevel.Optimal,
            },
            Languages = languages,
            MixedFiles = mixed,
            ReportingZone = reportingZone,
            OwnerZones = ownerZones,
            MimeRealism = realism,
            Gaps = gaps,
            GapReportPath = report,
        };
        error = null;
        return true;
    }

    private static string CanonicalZone(string text)
    {
        if (string.Equals(text, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return "UTC";
        }

        var offset = OffsetPattern.CreateWithInvariantCulture("+HH:mm").Parse(text);
        if (offset.Success && Math.Abs(offset.Value.Seconds) <= 14 * 3600)
        {
            return text;
        }

        return DateTimeZoneProviders.Tzdb.Ids.FirstOrDefault(id => string.Equals(id, text, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown time zone '{text}'. Use an IANA name, UTC or an offset such as +05:30.");
    }

    private static IReadOnlyList<string> ZonesByOwner(
        string? specification,
        string reportingZone,
        IReadOnlyList<IReadOnlyDictionary<string, int>> owners,
        IReadOnlyDictionary<string, int> languages,
        long seed,
        RawMatter matter)
    {
        if (specification is null)
        {
            return [.. owners.Select(_ => reportingZone)];
        }

        if (!string.Equals(specification, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return [.. RawQuotas.Allocate(owners.Count, specification, reportingZone, CanonicalZone)
                .SelectMany(share => Enumerable.Repeat(share.Key, share.Value))];
        }

        // Which slot gets which primary language depends on the Seed and counts only, never on zones.
        var slots = RawLanguagePlan.Slots(languages, seed);

        var zones = new string[owners.Count];
        int next = 0;
        for (int owner = 0; owner < owners.Count; owner++)
        {
            int total = owners[owner].Values.Sum();
            var primary = slots.Skip(next).Take(total)
                .GroupBy(tag => tag, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            next += total;
            zones[owner] = RawZones.Auto(
                primary, reportingZone, seed, FormattableString.Invariant($"{matter.Id}@{matter.Revision}"), owner + 1);
        }

        return zones;
    }

    private static bool TryPlanGaps(
        RawCollectionModule raw,
        IReadOnlyList<IReadOnlyDictionary<string, int>> owners,
        long seed,
        out RawGapPlan? gaps,
        [NotNullWhen(false)] out string? error)
    {
        gaps = null;
        error = null;
        string? start = raw.Value("--start-date");
        string? end = raw.Value("--end-date");
        if (start is null && end is null && raw.Gaps.Count == 0)
        {
            return true;
        }

        var sources = owners.Where(types => types.Count > 0)
            .Select(types => (IReadOnlySet<RawSource>)types.Keys.Select(RawCalendar.SourceOf).ToHashSet())
            .ToList();
        return RawGapPlan.TryCreate(start, end, raw.Gaps, sources, seed, out gaps, out error);
    }

    private static bool TryResolveReport(
        string? path, string outputPath, RawGapPlan? gaps, out string? report, [NotNullWhen(false)] out string? error)
    {
        report = null;
        error = null;
        if (path is null)
        {
            return true;
        }

        if (gaps is null)
        {
            error = "--expected-gap-report requires --start-date and --end-date.";
            return false;
        }

        if (!PathValidator.ResolvePathDetails(path).IsUsable || new FileInfo(path).LinkTarget is not null
            || PathValidator.ResolveSecurePath(path, Directory.GetCurrentDirectory()) is not { } resolved
            || File.Exists(resolved.FullName) || Directory.Exists(resolved.FullName))
        {
            error = $"--expected-gap-report '{path}' must be a new file inside the working directory.";
            return false;
        }

        // Case-insensitive on purpose: on Windows and macOS two spellings name one directory.
        var relative = Path.GetRelativePath(outputPath.ToUpperInvariant(), resolved.FullName.ToUpperInvariant());
        if (relative == "." || (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative)))
        {
            error = "--expected-gap-report must be outside --output-path, which is the intake.";
            return false;
        }

        report = resolved.FullName;
        return true;
    }

    private static string Reason(CliModuleSet modules, string flag) => flag switch
    {
        "--target-zip-size" => "padding corrupts structured evidence, use --count and --types",
        "--time-zone-spread" => "use --timezones",
        _ => modules.All.First(module => module.Owns(flag)) switch
        {
            LoadFileModule or DelimiterModule or HashModule or BatesModule => "raw intake has no Load File",
            ChaosModule => "Chaos and its sidecars are not available",
            ProductionModule => "Production Set needs a separate request",
            SourceInputModule => "a Raw Matter supplies its own activities",
            TiffModule => "raw intake has no TIFF writer",
            ArchiveTestModule or OverlaySequenceModule or ShapeCaptureModule or ComparisonModule => "it belongs to a standalone command",
            _ => "raw intake holds native files only, without derived rows or answer material",
        },
    };
}
