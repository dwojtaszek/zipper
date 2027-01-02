using System.Globalization;
using NodaTime;
using Zipper.Cli.Modules;

namespace Zipper.RawCollections;

/// <summary>Raw Collection dispatch. It explains a request and generates it.</summary>
internal static class RawCollectionCliWorkflow
{
    internal static int Run(CliModuleSet modules)
    {
        if (!RawCollectionRequest.TryCreate(modules, out var request, out var error))
        {
            Console.Error.WriteLine($"Error: {error}");
            return 1;
        }

        Console.Error.WriteLine(FormattableString.Invariant(
            $"Seed: {request.Seed} ({(request.SeedGenerated ? "generated" : "explicit")})"));
        if (request.Files.MultipleMailboxesPerOwner)
        {
            Console.Error.WriteLine("Warning: some Custodians receive more than one PST.");
        }

        if (request.Files.EmptyRoots > 0)
        {
            Console.Error.WriteLine(FormattableString.Invariant($"Warning: {request.Files.EmptyRoots} Custodian Roots stay empty."));
        }

        RawCalendar? calendar = null;
        if (request.Gaps is not null && !RawCalendar.TryCreate(request, out calendar, out error))
        {
            Console.Error.WriteLine($"Error: {error}");
            return 1;
        }

        if (calendar?.Sparse.Count > 0)
        {
            Console.Error.WriteLine($"Warning: sparse without a gap: {string.Join(", ", calendar.Sparse)}.");
        }

        // Explanation plans the languages too, so that it never accepts a request that generation rejects.
        var languages = calendar?.Languages;
        if (languages is null && !RawLanguagePlan.TryCreate(
            request, RawStory.Plan(request.Matter, request.Owners, request.AttachmentRate > 0), out languages, out error))
        {
            Console.Error.WriteLine($"Error: {error}");
            return 1;
        }

        if (modules.Output.ExplainRequest)
        {
            Explain(request, languages.Story);
            return 0;
        }

        return Generate(request, calendar, languages, modules.Metadata.WithThreading);
    }

    private static int Generate(RawCollectionRequest request, RawCalendar? calendar, RawLanguagePlan languages, bool threading)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            Directory.CreateDirectory(request.OutputPath);
            string zip = Path.Combine(request.OutputPath, FormattableString.Invariant($"raw_{request.Matter.Id}_{request.Seed}.zip"));
            var assembler = new RawAssembler(request, calendar, languages, threading, RawLegacyConverter.Find(), cancellation.Token);
            if (assembler.Omitted.Count > 0)
            {
                Console.Error.WriteLine($"Warning: this request has no slot for evidence {string.Join(", ", assembler.Omitted)}.");
            }

            long files = RawZipPackager.Write(
                zip, assembler.Roots, assembler.RootTime, assembler.Items(), request.Compression, cancellation.Token,
                request.Files.LooseFiles,
                commit => Publish(request.GapReportPath, () => System.Text.Encoding.UTF8.GetBytes(calendar!.Report()), commit));
            Console.WriteLine(FormattableString.Invariant($"Raw Collection: {zip} ({files} Loose Files)"));
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Error: cancelled. No archive was written.");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException
            or ArgumentOutOfRangeException { ParamName: "value" })
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    // The report comes first, so that a delivered collection never lacks the prediction asked for.
    internal static long Publish(string? reportPath, Func<byte[]> report, Func<long> deliver)
    {
        if (reportPath is null)
        {
            return deliver();
        }

        // The real path the request validated, captured before any callback runs.
        string? validated = PathValidator.ResolveRealPath(reportPath);
        byte[] bytes = report();
        CheckDestination(reportPath, validated);
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        string staging = reportPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var writer = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        FileStream original;
        try
        {
            writer.Write(bytes);
            writer.Flush();
            original = new FileStream(staging, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }

        using var stream = original;
        writer.Dispose();
        bool published = false;
        try
        {
            CheckDestination(reportPath, validated);
            File.Move(staging, reportPath, overwrite: false);
            published = true;
            return deliver();
        }
        catch
        {
            if (!published)
            {
                File.Delete(staging);
            }
            else if (File.Exists(reportPath))
            {
                Rollback(reportPath, stream, bytes);
            }

            throw;
        }
    }

    internal static void CheckDestination(string path, string? validated)
    {
        // GetFullPath never resolves symlinks, so a macOS /var temp path always differs from its
        // real /private/var spelling; only a change against the validated real path is a redirect.
        if (validated is null
            || new FileInfo(path).LinkTarget is not null
            || !string.Equals(PathValidator.ResolveRealPath(path), validated, StringComparison.Ordinal))
        {
            throw new IOException($"Destination '{path}' is no longer its validated path.");
        }
    }

    private static void Rollback(string report, FileStream original, byte[] bytes)
    {
        // Move first: never unlink a public name after checking it.
        string candidate = report + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.Move(report, candidate, overwrite: false);
        bool owned = false;
        try
        {
            string? path = PathValidator.OpenFilePath(original.SafeFileHandle);
            owned = Path.GetFileName(path) == Path.GetFileName(candidate)
                && original.Length == bytes.Length && File.ReadAllBytes(candidate).AsSpan().SequenceEqual(bytes);
        }
        finally
        {
            if (owned)
            {
                File.Delete(candidate);
            }
            else
            {
                try
                {
                    File.Move(candidate, report, overwrite: false);
                }
                catch (IOException ex)
                {
                    throw new IOException($"Could not restore '{report}'. Retained '{candidate}'.", ex);
                }
                Console.Error.WriteLine($"Warning: could not verify ownership of '{report}'; left in place.");
            }
        }
    }

    private static void Explain(RawCollectionRequest request, RawStory story)
    {
        static void Line(FormattableString text) => Console.WriteLine(FormattableString.Invariant(text));

        var files = request.Files;
        Line($"Raw Matter: {request.Matter.Id}, content revision {request.Matter.Revision}");
        Line($"Seed: {request.Seed} ({(request.SeedGenerated ? "generated" : "explicit")})");
        Line($"Loose Files: {files.LooseFiles}");
        var types = request.Owners.SelectMany(owner => owner)
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(group => FormattableString.Invariant($"{group.Key}:{group.Sum(pair => (long)pair.Value)}"))
            .Order(StringComparer.Ordinal);
        Line($"File Types: {string.Join(", ", types)}");
        Line($"Custodians: {files.Custodians - files.EmptyRoots} active, {files.EmptyRoots} empty ({request.Distribution.ToString().ToLowerInvariant()} distribution)");
        Line($"Languages: {string.Join(", ", request.Languages.Select(share => FormattableString.Invariant($"{share.Key}:{share.Value}")))}");
        Line($"Mixed-language files: {request.MixedFiles}");
        if (story.Omitted.Count > 0)
        {
            Line($"Evidence without a slot: {string.Join(", ", story.Omitted)}");
        }
        Line($"Reporting zone: {request.ReportingZone}");
        Line($"Custodian zones: {string.Join(", ", Runs(request.OwnerZones))}");
        Line($"Container limits: 500 messages per PST, 50 events per RSMF Bundle; planned {files.MailboxMessages} mailbox messages, {files.ChatEvents} chat events");
        Line($"Attachment rate: {request.AttachmentRate}% of eligible logical messages; physical copies {(request.AttachmentRate == 0 ? "0" : "unavailable until mail is rendered")}");
        Line($"ZIP and staging bytes: unavailable, no writer is calibrated");
        Line($"Writers: languages with a localization pack");
        Line($"Excluded outputs: Load File, Audit File, Bates numbers, hashes, extracted text, Answer Key");
        if (request.Gaps is { } gaps)
        {
            Explain(request, gaps);
        }
    }

    private static void Explain(RawCollectionRequest request, RawGapPlan gaps)
    {
        var zone = RawZones.Zone(request.ReportingZone);
        string Utc(DateOnly day) => zone.AtStartOfDay(new LocalDate(day.Year, day.Month, day.Day))
            .ToInstant().ToString("uuuu-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
        string Range(RawDays days) => FormattableString.Invariant(
            $"{days.First:yyyy-MM-dd}..{days.Last:yyyy-MM-dd} [{Utc(days.First)}, {Utc(days.Last.AddDays(1))})");

        Console.WriteLine($"Period: {Range(gaps.Period)}");
        for (int owner = 1; owner <= request.Owners.Count; owner++)
        {
            foreach (var source in Enum.GetValues<RawSource>())
            {
                var missing = gaps.Missing(owner, source);
                if (missing.Count > 0)
                {
                    Console.WriteLine(FormattableString.Invariant(
                        $"Gap: custodian {owner} {source.ToString().ToLowerInvariant()}, {gaps.Period.Count - missing.Sum(days => days.Count)} of {gaps.Period.Count} days observed, missing {string.Join(", ", missing.Select(Range))}"));
                }
            }
        }

        if (request.GapReportPath is { } report)
        {
            Console.WriteLine($"Expected gap report: {report} (not written by explanation)");
        }
    }

    // One entry per run of equal zones keeps a thousand owners readable.
    private static IEnumerable<string> Runs(IReadOnlyList<string> zones)
    {
        int first = 0;
        for (int i = 1; i <= zones.Count; i++)
        {
            if (i == zones.Count || !string.Equals(zones[i], zones[first], StringComparison.Ordinal))
            {
                yield return FormattableString.Invariant(
                    $"{(i - first == 1 ? $"{i}" : FormattableString.Invariant($"{first + 1}-{i}"))} {zones[first]}");
                first = i;
            }
        }
    }
}
