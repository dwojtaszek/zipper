using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using NodaTime;

namespace Zipper.RawCollections;

/// <summary>A record without evidence: when it is collected, and whom it involves if that is forced.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
internal readonly record struct RawRoutineDay(DateTimeOffset At, int? Colleague);

/// <summary>
/// Which days each custodian source covers in a requested period (#1850). Evidence outside the period or
/// inside a gap is not collected. Routine records fill the days that remain, and nothing is rendered unless
/// every targeted day can be covered.
/// </summary>
internal sealed class RawCalendar
{
    private readonly RawCollectionRequest _request;
    private readonly RawGapPlan _plan;
    private readonly DateTimeZone _zone;
    private readonly RawRenderer _renderer;
    private readonly Dictionary<(int Owner, RawSource Source), DateOnly[]> _order = [];
    private readonly Dictionary<(int Owner, RawSource Source), long> _next = [];
    private readonly Dictionary<(int Owner, RawSource Source, long Ordinal), int> _witnesses = [];
    private readonly List<(int Owner, int HeldBy, DateOnly Day)> _witnessed = [];
    private readonly List<SortedSet<DateOnly>> _observed = [];
    private readonly List<string> _sparse = [];

    private RawCalendar(RawCollectionRequest request, RawGapPlan plan)
    {
        _request = request;
        _plan = plan;
        _zone = RawZones.Zone(request.ReportingZone);
        _renderer = new RawRenderer(request.Matter, request.Seed, request.OwnerZones);
    }

    internal RawStory Story => Languages.Story;

    internal RawLanguagePlan Languages { get; private set; } = null!;

    /// <summary>Custodians without a gap whose files are too few to cover every day.</summary>
    internal IReadOnlyList<string> Sparse => _sparse;

    /// <summary>The first instant of the period, used for entries that have no event of their own.</summary>
    internal DateTimeOffset Start => Boundary(_plan.Period.First);

    internal static RawSource SourceOf(string type) => type switch
    {
        "eml" or "pst" => RawSource.Mail,
        "rsmf" => RawSource.Chat,
        _ => RawSource.Documents,
    };

    /// <param name="mustCollect">A mail record that a custodian has to hold. No matter or option requires one yet (#1850).</param>
    internal static bool TryCreate(
        RawCollectionRequest request,
        [NotNullWhen(true)] out RawCalendar? calendar,
        [NotNullWhen(false)] out string? error,
        (string Item, int Owner)? mustCollect = null)
    {
        var candidate = new RawCalendar(request, request.Gaps!);
        if (mustCollect is var (item, holder) && !candidate.Collects(item, holder, "eml"))
        {
            calendar = null;
            error = candidate.Blocked(item, holder);
            return false;
        }

        var story = RawStory.Plan(request.Matter, request.Owners, request.AttachmentRate > 0, candidate.Collects);
        if (!RawLanguagePlan.TryCreate(request, story, out var languages, out error))
        {
            calendar = null;
            return false;
        }

        candidate.Languages = languages;
        for (int owner = 1; owner <= request.Owners.Count; owner++)
        {
            if (!candidate.TryCover(owner, out error))
            {
                calendar = null;
                return false;
            }
        }

        candidate.PlantWitnesses();
        calendar = candidate;
        error = null;
        return true;
    }

    /// <summary>The next routine record of a custodian source. Call once per record, in slot order.</summary>
    internal RawRoutineDay Next(RawSlot slot)
    {
        var key = (slot.Owner, SourceOf(slot.Type));
        long ordinal = _next.GetValueOrDefault(key);
        _next[key] = ordinal + 1;
        var days = _order[key];
        var day = days[ordinal % days.Length];

        // Office hours keep a delivery a few seconds later on the same day.
        ulong second = RawKey.Of(FormattableString.Invariant(
            $"raw-day|{_request.Seed}|{slot.Owner}|{slot.Type}|{slot.File}|{slot.Record}")) % (10 * 3600);
        var at = Boundary(day).AddHours(8).AddSeconds((long)second);
        return new RawRoutineDay(
            at, _witnesses.TryGetValue((key.Owner, key.Item2, ordinal), out int colleague) ? colleague : null);
    }

    /// <summary>The prediction that <c>--expected-gap-report</c> writes, outside the collection.</summary>
    internal string Report()
    {
        static JsonValue Day(DateOnly day) => JsonValue.Create(day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))!;

        var owners = new JsonArray();
        for (int owner = 1; owner <= _observed.Count; owner++)
        {
            var gaps = new JsonObject();
            foreach (var source in Enum.GetValues<RawSource>())
            {
                var missing = _plan.Missing(owner, source).SelectMany(Days).ToList();
                if (missing.Count > 0)
                {
                    gaps[source.ToString().ToLowerInvariant()] = new JsonArray([.. missing.Select(Day)]);
                }
            }

            owners.Add((JsonNode)new JsonObject
            {
                ["custodian"] = owner,
                ["address"] = _request.Matter.Person(owner).Address,
                ["observedDays"] = new JsonArray([.. _observed[owner - 1].Select(Day)]),
                ["missingDays"] = gaps,
            });
        }

        return new JsonObject
        {
            ["startDate"] = Day(_plan.Period.First),
            ["endDate"] = Day(_plan.Period.Last),
            ["reportingZone"] = _request.ReportingZone,
            ["seed"] = _request.Seed,
            ["custodians"] = owners,
            ["witnesses"] = new JsonArray([.. _witnessed.Select(w => new JsonObject
            {
                ["custodian"] = w.Owner,
                ["heldBy"] = w.HeldBy,
                ["date"] = Day(w.Day),
            })]),
        }.ToJsonString();
    }

    private static IEnumerable<DateOnly> Days(RawDays range)
        => Enumerable.Range(0, range.Count).Select(offset => range.First.AddDays(offset));

    private DateTimeOffset Boundary(DateOnly day)
        => _zone.AtStartOfDay(new LocalDate(day.Year, day.Month, day.Day)).ToDateTimeOffset();

    private DateOnly DayOf(DateTimeOffset instant)
    {
        var date = Instant.FromDateTimeOffset(instant).InZone(_zone).Date;
        return new DateOnly(date.Year, date.Month, date.Day);
    }

    private bool Missed(int owner, RawSource source, DateOnly day)
        => _plan.Missing(owner, source).Any(range => range.First <= day && day <= range.Last);

    // Whether one custodian can have collected a piece of evidence at its true time.
    private bool Collects(string item, int owner, string type)
    {
        var matter = _request.Matter;
        DateTimeOffset observed;
        DateTimeOffset earliest;
        if (matter.Revisions.ContainsKey(item))
        {
            var document = _renderer.Document(item, matter.Language);
            (observed, earliest) = (document.Modified, document.Created);
        }
        else
        {
            var activity = matter.Activities.Single(a => a.Id == item);
            observed = earliest = activity.At;
            if (string.Equals(activity.Channel, "mail", StringComparison.Ordinal))
            {
                var message = _renderer.Message(item, _request.AttachmentRate > 0, matter.Language);
                if (!string.Equals(message.From.Id, matter.Person(owner).Id, StringComparison.Ordinal))
                {
                    observed = message.Delivered;
                }

                // A quote and an enclosure bring their own, older dates with them.
                earliest = new[] { message.Quoted?.Sent, message.Attachment?.Created }
                    .Aggregate(message.Sent, (low, other) => other < low ? other.Value : low);
            }
        }

        return earliest >= Start
            && observed < Boundary(_plan.Period.Last.AddDays(1))
            && !Missed(owner, SourceOf(type), DayOf(observed));
    }

    // Matter times never move, so a record that cannot be collected at its own time has no other placement.
    private string Blocked(string item, int owner)
    {
        var activity = _request.Matter.Activities.Single(a => a.Id == item);
        var dependents = _request.Matter.Activities.Where(a => a.ReplyTo == item).Select(a => a.Id);
        return FormattableString.Invariant(
            $"Custodian {owner} must collect {item} of {activity.At:yyyy-MM-dd HH:mm:ssK}, which this period and its gaps exclude. It depends on {activity.ReplyTo ?? "nothing"} and {string.Join(", ", dependents.DefaultIfEmpty("nothing"))} depends on it.");
    }

    private bool TryCover(int owner, [NotNullWhen(false)] out string? error)
    {
        var slots = new Dictionary<RawSource, long>();
        foreach (var (type, count) in _request.Owners[owner - 1])
        {
            long records = count * (long)(type switch { "pst" => 500, "rsmf" => 50, _ => 1 });
            slots[SourceOf(type)] = slots.GetValueOrDefault(SourceOf(type)) + records;
        }

        var covered = new Dictionary<RawSource, HashSet<DateOnly>>();
        foreach (var placement in Story.Placements.Where(p => p.Slot.Owner == owner))
        {
            var source = SourceOf(placement.Slot.Type);
            slots[source]--;
            if (!covered.TryGetValue(source, out var days))
            {
                covered.Add(source, days = []);
            }

            days.Add(DayOf(ObservedAt(placement.Item, owner)));
        }

        var period = Days(_plan.Period).ToList();
        var observed = new SortedSet<DateOnly>(covered.Values.SelectMany(days => days));
        var required = new HashSet<DateOnly>();

        // The source with the fewest open days chooses first, and each takes the least covered days.
        var sources = slots.Keys
            .Select(source => (Source: source, Open: period.Where(day => !Missed(owner, source, day)).ToList()))
            .OrderBy(pair => pair.Open.Count)
            .ThenBy(pair => slots[pair.Source])
            .ThenBy(pair => pair.Source)
            .ToList();
        foreach (var (source, open) in sources)
        {
            required.UnionWith(open);
            var own = covered.GetValueOrDefault(source) ?? [];
            bool named = _plan.Targets(owner, source);
            var order = open
                .OrderBy(day => named ? own.Contains(day) : observed.Contains(day))
                .ThenBy(day => observed.Contains(day))
                .ThenBy(day => RawKey.Of(FormattableString.Invariant($"raw-cover|{_request.Seed}|{owner}|{source}|{day.DayNumber}")))
                .Take((int)Math.Min(slots[source], open.Count))
                .ToArray();
            _order[(owner, source)] = order;
            observed.UnionWith(order);

            if (named && open.Except(own).Except(order).Order().ToList() is { Count: > 0 } blocked)
            {
                error = Shortfall(owner, source.ToString().ToLowerInvariant(), open.Count - own.Count, slots[source], blocked[0]);
                return false;
            }
        }

        _observed.Add(observed);
        if (required.Except(observed).Order().ToList() is { Count: > 0 } open2)
        {
            if (_plan.Targets(owner, null))
            {
                error = Shortfall(owner, "all sources", required.Count, slots.Values.Sum(), open2[0]);
                return false;
            }

            if (_request.Gaps!.HasGaps)
            {
                _sparse.Add(FormattableString.Invariant($"custodian {owner} covers {observed.Count} of {required.Count} days"));
            }
        }

        error = null;
        return true;
    }

    private static string Shortfall(int owner, string source, long required, long available, DateOnly day)
        => FormattableString.Invariant(
            $"Custodian {owner} {source} cannot cover the period: {required} days required, {available} files or records available, first uncovered day {day:yyyy-MM-dd}. Raise --count or shorten the period.");

    private DateTimeOffset ObservedAt(string item, int owner)
    {
        var matter = _request.Matter;
        if (matter.Revisions.ContainsKey(item))
        {
            return _renderer.Document(item, matter.Language).Modified;
        }

        var activity = matter.Activities.Single(a => a.Id == item);
        if (!string.Equals(activity.Channel, "mail", StringComparison.Ordinal))
        {
            return activity.At;
        }

        var message = _renderer.Message(item, false, matter.Language);
        return string.Equals(message.From.Id, matter.Person(owner).Id, StringComparison.Ordinal) ? message.Sent : message.Delivered;
    }

    // Another mailbox shows that mail went on while this custodian's is missing.
    private void PlantWitnesses()
    {
        for (int owner = 1; owner <= _request.Owners.Count; owner++)
        {
            var missing = _plan.Missing(owner, RawSource.Mail).SelectMany(Days).ToHashSet();
            if (missing.Count == 0)
            {
                continue;
            }

            for (int other = 1; other <= _request.Owners.Count; other++)
            {
                if (other == owner || !_order.TryGetValue((other, RawSource.Mail), out var days))
                {
                    continue;
                }

                int ordinal = Array.FindIndex(days, missing.Contains);
                if (ordinal >= 0 && _witnesses.TryAdd((other, RawSource.Mail, ordinal), owner))
                {
                    _witnessed.Add((owner, other, days[ordinal]));
                    break;
                }
            }
        }
    }
}
