using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Zipper.RawCollections;

internal enum RawSource
{
    Mail,
    Chat,
    Documents,
}

/// <summary>Inclusive civil days in the reporting calendar.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RawDays(DateOnly First, DateOnly Last)
{
    internal int Count => Last.DayNumber - First.DayNumber + 1;
}

/// <summary>Missing days per owner and source, resolved before anything is rendered (FR-47).</summary>
internal sealed class RawGapPlan
{
    // No civil day outside these fits the ZIP timestamp window in any zone. The exact check needs the zone.
    private static readonly RawDays Representable = new(new DateOnly(1980, 1, 1), new DateOnly(2038, 1, 18));

    private readonly Dictionary<(int Owner, RawSource Source), IReadOnlyList<RawDays>> _missing;

    private readonly HashSet<(int Owner, RawSource? Source)> _targets;

    private RawGapPlan(
        RawDays period, Dictionary<(int, RawSource), IReadOnlyList<RawDays>> missing, HashSet<(int, RawSource?)> targets)
    {
        Period = period;
        _missing = missing;
        _targets = targets;
    }

    internal RawDays Period { get; }

    internal bool HasGaps => _targets.Count > 0;

    /// <summary>Whether a rule names this custodian's source, or with no source, the custodian as a whole.</summary>
    internal bool Targets(int owner, RawSource? source) => _targets.Contains((owner, source));

    internal IReadOnlyList<RawDays> Missing(int owner, RawSource source)
        => _missing.GetValueOrDefault((owner, source)) ?? [];

    /// <summary>Days on which every source the owner has is missing.</summary>
    internal IReadOnlyList<RawDays> MissingFromAll(int owner, IEnumerable<RawSource> represented)
    {
        IReadOnlyList<RawDays>? shared = null;
        foreach (var source in represented)
        {
            var own = Missing(owner, source);
            shared = shared is null
                ? own
                : (from a in shared
                   from b in own
                   let first = a.First > b.First ? a.First : b.First
                   let last = a.Last < b.Last ? a.Last : b.Last
                   where first <= last
                   select new RawDays(first, last)).ToList();
        }

        return shared ?? [];
    }

    /// <param name="ownerSources">The sources of each active owner, in owner order starting at owner 1.</param>
    internal static bool TryCreate(
        string? startDate,
        string? endDate,
        IReadOnlyList<string> gaps,
        IReadOnlyList<IReadOnlySet<RawSource>> ownerSources,
        long seed,
        [NotNullWhen(true)] out RawGapPlan? plan,
        [NotNullWhen(false)] out string? error)
    {
        plan = null;
        if (!TryDate(startDate, out var first) || !TryDate(endDate, out var last))
        {
            error = "--start-date and --end-date are required together as YYYY-MM-DD.";
            return false;
        }

        var period = new RawDays(first, last);
        if (first > last || first < Representable.First || last > Representable.Last)
        {
            error = FormattableString.Invariant(
                $"The period must run forward within {Representable.First:yyyy-MM-dd}..{Representable.Last:yyyy-MM-dd}.");
            return false;
        }

        var targets = new HashSet<(int, RawSource?)>();
        var reached = new Dictionary<(int Owner, RawSource Source), List<Rule>>();
        foreach (var text in gaps)
        {
            if (!Rule.TryParse(text, period, out var rule, out error))
            {
                return false;
            }

            if (rule.Owner > ownerSources.Count)
            {
                error = FormattableString.Invariant($"'{text}' targets an empty or unknown custodian.");
                return false;
            }

            int from = rule.Owner ?? 1;
            int to = rule.Owner ?? ownerSources.Count;
            for (int owner = from; owner <= to; owner++)
            {
                var represented = ownerSources[owner - 1];
                if (represented.Count == 0 || (rule.Source is { } wanted && !represented.Contains(wanted)))
                {
                    error = FormattableString.Invariant($"'{text}' targets a source that custodian {owner} does not have.");
                    return false;
                }

                targets.Add((owner, rule.Source));
                IEnumerable<RawSource> targeted = rule.Source is { } only ? new[] { only } : represented.Order();
                foreach (var source in targeted)
                {
                    if (!reached.TryGetValue((owner, source), out var rules))
                    {
                        reached.Add((owner, source), rules = []);
                    }

                    // Rejected before sampling, so that a lucky draw cannot hide the overlap.
                    if (rules.Count > 0 && (rule.IsAutomatic || rules[0].IsAutomatic))
                    {
                        error = $"'{rules[0].Text}' and '{text}' both apply to one custodian source, and one is random.";
                        return false;
                    }

                    rules.Add(rule);
                }
            }
        }

        var missing = new Dictionary<(int, RawSource), IReadOnlyList<RawDays>>();
        var drawn = new Dictionary<(Rule, int), IReadOnlyList<RawDays>>();
        foreach (var ((owner, source), rules) in reached)
        {
            IReadOnlyList<RawDays> days;
            if (rules[0].IsAutomatic)
            {
                if (!drawn.TryGetValue((rules[0], owner), out var draw))
                {
                    drawn.Add((rules[0], owner), draw = rules[0].Draw(period, seed, owner));
                }

                days = draw;
            }
            else
            {
                days = Merge(rules.Select(rule => rule.Named));
            }

            if (days.Sum(range => range.Count) == period.Count)
            {
                error = FormattableString.Invariant($"Custodian {owner} {source} would have no day left in the period.");
                return false;
            }

            missing.Add((owner, source), days);
        }

        plan = new RawGapPlan(period, missing, targets);
        error = null;
        return true;
    }

    private static bool TryDate(string? text, out DateOnly date)
        => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static List<RawDays> Merge(IEnumerable<RawDays> ranges)
    {
        var merged = new List<RawDays>();
        foreach (var range in ranges.OrderBy(range => range.First))
        {
            if (merged.Count > 0 && range.First.DayNumber <= merged[^1].Last.DayNumber + 1)
            {
                if (range.Last > merged[^1].Last)
                {
                    merged[^1] = merged[^1] with { Last = range.Last };
                }
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    private sealed record Rule(string Text, int? Owner, RawSource? Source, RawDays Named, int RandomDays, int BlockDays)
    {
        internal bool IsAutomatic => RandomDays + BlockDays > 0;

        internal static bool TryParse(
            string text, RawDays period, [NotNullWhen(true)] out Rule? rule, [NotNullWhen(false)] out string? error)
        {
            rule = null;
            error = $"Invalid --custodian-gap '{text}'. Expected OWNER[/SOURCE]:PATTERN.";
            var parts = text.Split(':');
            if (parts.Length != 2)
            {
                return false;
            }

            var target = parts[0].Split('/');
            int? owner = null;
            if (target[0] != "all")
            {
                if (!int.TryParse(target[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < 1)
                {
                    return false;
                }

                owner = number;
            }

            RawSource? source = (target.Length, target[^1]) switch
            {
                (2, "mail") => RawSource.Mail,
                (2, "chat") => RawSource.Chat,
                (2, "documents") => RawSource.Documents,
                _ => null,
            };
            if (target.Length != (source is null ? 1 : 2))
            {
                return false;
            }

            var range = parts[1].Split("..");
            if (range.Length == 2)
            {
                if (!TryDate(range[0], out var from) || !TryDate(range[1], out var to)
                    || from > to || from < period.First || to > period.Last)
                {
                    error = $"'{text}' must be a forward date range inside the period.";
                    return false;
                }

                rule = new Rule(text, owner, source, new RawDays(from, to), 0, 0);
            }
            else
            {
                var pattern = parts[1].Split('=');
                if (pattern.Length != 2 || pattern[0] is not ("random" or "block") || !pattern[1].EndsWith('%')
                    || !decimal.TryParse(pattern[1][..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent)
                    || percent >= 100)
                {
                    return false;
                }

                int days = (int)Math.Floor((period.Count * percent / 100) + 0.5m);
                if (days <= 0 || days >= period.Count)
                {
                    error = FormattableString.Invariant($"'{text}' selects {days} of {period.Count} days. Some, not all, must be missing.");
                    return false;
                }

                rule = pattern[0] == "random"
                    ? new Rule(text, owner, source, default, days, 0)
                    : new Rule(text, owner, source, default, 0, days);
            }

            error = null;
            return true;
        }

        // Keys depend only on the Seed, owner, scope and day, never on rule order or worker count.
        internal List<RawDays> Draw(RawDays period, long seed, int owner)
        {
            string scope = Source?.ToString() ?? "all";
            ulong Key(int value) => RawKey.Of(FormattableString.Invariant($"raw-gap|{seed}|{owner}|{scope}|{value}"));

            if (BlockDays > 0)
            {
                var start = period.First.AddDays((int)(Key(-1) % (ulong)(period.Count - BlockDays + 1)));
                return [new RawDays(start, start.AddDays(BlockDays - 1))];
            }

            return Merge(Enumerable.Range(0, period.Count)
                .OrderBy(Key)
                .Take(RandomDays)
                .Select(offset => new RawDays(period.First.AddDays(offset), period.First.AddDays(offset))));
        }
    }
}
