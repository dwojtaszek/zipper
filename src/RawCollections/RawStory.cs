namespace Zipper.RawCollections;

/// <summary>A place inside one planned Loose File. Containers hold more than one record.</summary>
internal readonly record struct RawSlot(int Owner, string Type, int File, int Record);

/// <param name="Item">An activity or revision id of the matter.</param>
/// <param name="Attachment">The revision whose bytes travel with this mail copy.</param>
internal sealed record RawPlacement(string Item, RawSlot Slot, string? Attachment, string? ReplyTo);

internal sealed record RawRoutine(string Template, string Weekday, int Colleague, DateTimeOffset At);

/// <summary>Who holds which evidence, decided before any writer runs (FR-50).</summary>
internal sealed class RawStory
{
    private static readonly Dictionary<string, string[]> TypesByKind = new(StringComparer.Ordinal)
    {
        ["document"] = ["docx", "pdf", "odt", "doc"],
        ["spreadsheet"] = ["xlsx", "ods", "xls"],
        ["presentation"] = ["pptx", "odp", "ppt"],
        ["mail"] = ["eml", "pst"],
        ["chat"] = ["rsmf"],
    };

    private static readonly string[] Weekdays = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"];

    private RawStory(IReadOnlyList<RawPlacement> placements, IReadOnlyList<string> omitted)
    {
        Placements = placements;
        Omitted = omitted;
    }

    internal IReadOnlyList<RawPlacement> Placements { get; }

    /// <summary>Evidence the request has no eligible slot for. It is never added as an extra file.</summary>
    internal IReadOnlyList<string> Omitted { get; }

    internal RawStory Without(IReadOnlySet<string> items)
        => items.Count == 0 ? this : new RawStory(
            [.. Placements.Where(p => !items.Contains(p.Item))
                .Select(p => p.ReplyTo is { } parent && items.Contains(parent) ? p with { ReplyTo = null } : p)],
            [.. Omitted, .. items.Order(StringComparer.Ordinal)]);

    /// <param name="owners">Loose Files per type for each owner. Owner n is the nth person of the matter.</param>
    /// <param name="collects">Whether an owner can have collected an item in a file of a type, by date.</param>
    internal static RawStory Plan(
        RawMatter matter,
        IReadOnlyList<IReadOnlyDictionary<string, int>> owners,
        bool attachments,
        Func<string, int, string, bool>? collects = null)
    {
        var activities = matter.Activities.ToDictionary(activity => activity.Id, StringComparer.Ordinal);
        var used = new Dictionary<(int Owner, string Type), int>();
        var placements = new List<RawPlacement>();
        var omitted = new List<string>();

        int Owner(string person) => matter.People.TakeWhile(someone => someone.Id != person).Count() + 1;

        // One loose copy, with the creator if possible, else with someone it was shared with.
        IEnumerable<string> Holders(string revisionId) => matter.Activities.Where(a => a.Creates == revisionId).Select(a => a.Actor)
            .Concat(matter.Activities.Where(a => a.Attaches == revisionId).SelectMany(a => a.To));

        // Mail whose enclosure no holder can keep loose yields its slot to evidence that stays whole.
        // Only the first transmittal counts: a copy attached again adds nothing to keep.
        var ordered = matter.Placement.OrderBy(item => activities.GetValueOrDefault(item)?.Attaches is { } enclosure
            && matter.Activities.First(a => a.Attaches == enclosure).Id == item
            && !Holders(enclosure).Select(Owner).Any(owner => owner <= owners.Count
                && TypesByKind[matter.Revisions[enclosure].Kind].Any(type => owners[owner - 1].GetValueOrDefault(type) > 0)));

        foreach (string item in ordered)
        {
            bool any = false;
            if (matter.Revisions.TryGetValue(item, out var revision))
            {
                any = Holders(item).Any(person => TryPlace(person, revision.Kind, null));
            }
            else
            {
                var activity = activities[item];
                string? attachment = attachments ? activity.Attaches : null;
                var people = activity.To.Prepend(activity.Actor);

                // Mail is a physical copy per participant. A chat event is collected once.
                foreach (string person in people)
                {
                    any |= TryPlace(person, activity.Channel!, attachment);
                    if (any && activity.Channel == "chat")
                    {
                        break;
                    }
                }
            }

            if (!any)
            {
                omitted.Add(item);
            }

            bool TryPlace(string person, string kind, string? attachment)
            {
                int owner = Owner(person);
                if (owner > owners.Count || collects?.Invoke(item, owner, TypesByKind[kind][0]) == false)
                {
                    return false;
                }

                foreach (string type in TypesByKind[kind])
                {
                    int capacity = type switch { "pst" => 500, "rsmf" => 50, _ => 1 };
                    int next = used.GetValueOrDefault((owner, type));
                    if (next < (long)owners[owner - 1].GetValueOrDefault(type) * capacity)
                    {
                        used[(owner, type)] = next + 1;
                        placements.Add(new RawPlacement(item, new RawSlot(owner, type, next / capacity, next % capacity), attachment, null));
                        return true;
                    }
                }

                return false;
            }
        }

        // Linked last, so that a reply never names a parent that found no slot anywhere.
        var placed = placements.Select(p => p.Item).ToHashSet(StringComparer.Ordinal);
        var linked = placements.Select(p =>
            activities.GetValueOrDefault(p.Item)?.ReplyTo is { } parent && placed.Contains(parent) ? p with { ReplyTo = parent } : p);
        return new RawStory([.. linked], omitted);
    }

    /// <summary>Background activity for one record, independent of every other record and of worker order.</summary>
    internal static RawRoutine Routine(RawMatter matter, long seed, int owners, RawSlot slot)
    {
        var templates = matter.Routine.Where(t => t.Channel == (slot.Type == "rsmf" ? "chat" : "mail")).ToList();
        ulong Key(string purpose) => RawKey.Of(FormattableString.Invariant(
            $"raw-routine|{seed}|{matter.Id}|{matter.Revision}|{slot.Owner}|{slot.Type}|{slot.File}|{slot.Record}|{purpose}"));

        int colleague = owners == 1 ? 0 : (int)(Key("colleague") % (ulong)(owners - 1)) + 1;
        if (colleague >= slot.Owner)
        {
            colleague++;
        }

        // The matter's own month. A requested date range replaces this when delivery routing lands.
        var start = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
        return new RawRoutine(
            templates[(int)(Key("template") % (ulong)templates.Count)].Id,
            Weekdays[Key("weekday") % (ulong)Weekdays.Length],
            owners == 1 ? 0 : colleague,
            start.AddSeconds((long)(Key("at") % (29 * 86400UL))));
    }
}
