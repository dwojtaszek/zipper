using System.Collections.Concurrent;
using NodaTime;

namespace Zipper.RawCollections;

internal abstract record RawContent(string Language);

/// <summary>A typed cell. Only the generator sets <see cref="Formula"/>, so writers must store <see cref="Text"/> literally.</summary>
internal sealed record RawCell(string? Text, decimal? Number, string? Formula)
{
    /// <summary>ISO 4217 code of <see cref="Number"/> when it is money.</summary>
    internal string? Currency { get; init; }

    internal DateOnly? Date { get; init; }
}

internal sealed record RawDocument(
    string Kind,
    string Title,
    IReadOnlyList<string> Paragraphs,
    IReadOnlyList<IReadOnlyList<RawCell>> Rows,
    string Author,
    string LastModifiedBy,
    DateTimeOffset Created,
    DateTimeOffset Modified,
    string Language) : RawContent(Language)
{
    /// <summary>Language of the appended last paragraph, if this is a mixed-language document.</summary>
    internal string? Secondary { get; init; }

    internal string LanguageOf(string text)
        => Secondary is { } other && Paragraphs.Count > 0 && string.Equals(text, Paragraphs[^1], StringComparison.Ordinal) ? other : Language;
}

/// <param name="Id">One logical message: every copy shares it, the times and the attachment.</param>
internal sealed record RawMessage(
    string Id,
    RawPerson From,
    IReadOnlyList<RawPerson> To,
    string Subject,
    string Body,
    RawMessage? Quoted,
    DateTimeOffset Sent,
    DateTimeOffset Delivered,
    RawDocument? Attachment,
    string Language) : RawContent(Language);

internal sealed record RawTurn(
    string Id, RawPerson From, IReadOnlyList<RawPerson> To, string Body, DateTimeOffset Sent, string Language) : RawContent(Language);

/// <summary>Turns planned facts into what a writer needs (#1836). Story decisions stay in <see cref="RawStory"/>.</summary>
internal sealed class RawRenderer
{
    private readonly RawMatter _matter;
    private readonly long _seed;
    private readonly IReadOnlyList<string> _ownerZones;
    private readonly ConcurrentDictionary<string, RawChatPack> _chat = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RawMatter> _localized = new(StringComparer.Ordinal);

    /// <param name="ownerZones">Display zone per Custodian Root, in owner order.</param>
    internal RawRenderer(RawMatter matter, long seed, IReadOnlyList<string> ownerZones)
    {
        _matter = matter;
        _seed = seed;
        _ownerZones = ownerZones;
    }

    /// <summary>The same revision renders the same content for a loose copy and for an attachment.</summary>
    internal RawDocument Document(string revisionId, string language, string? secondary = null)
    {
        var matter = In(language, revisionId);
        var revision = matter.Revisions[revisionId];
        var last = Maker(revisionId);
        var first = last;
        while (first.Uses is { } earlier)
        {
            first = Maker(earlier);
        }

        return new RawDocument(
            revision.Kind,
            revision.Title,
            With([revision.Text], secondary),
            revision.Figures is { } figures ? Forecast(figures, matter.Labels, DateOnly.FromDateTime(At(last.At, last.Actor).DateTime)) : [],
            Person(first.Actor).Name,
            Person(last.Actor).Name,
            At(first.At, first.Actor),
            At(last.At, last.Actor),
            language)
        { Secondary = secondary };
    }

    internal RawMessage Message(string activityId, bool attachments, string language, string? secondary = null)
    {
        var activity = In(language, activityId).Activities.Single(a => a.Id == activityId);
        bool attached = attachments && activity.Attaches is not null;
        var sent = At(activity.At, activity.Actor);

        // A quote keeps the original words, language and offset.
        var quoted = activity.ReplyTo is { } parent ? Message(parent, attachments, language, secondary) with { Attachment = null } : null;
        return new RawMessage(
            MessageId(activity.Id),
            Person(activity.Actor),
            [.. activity.To.Select(Person)],
            activity.Subject!,
            Appended(attached ? activity.Body! : activity.BodyWithoutAttachment ?? activity.Body!, secondary),
            quoted,
            sent,
            sent.AddSeconds(1 + (long)(Key($"delivery|{activity.Id}") % 59)),
            attached ? Document(activity.Attaches!, language, secondary) : null,
            language);
    }

    internal RawTurn Turn(string activityId, string language, string? secondary = null)
    {
        var activity = In(language, activityId).Activities.Single(a => a.Id == activityId);
        return new RawTurn(
            MessageId(activity.Id), Person(activity.Actor), [.. activity.To.Select(Person)],
            Appended(activity.Body!, secondary), At(activity.At, activity.Actor), language);
    }

    /// <summary>Background content for a slot without evidence. Resolved on demand, with nothing kept.</summary>
    /// <param name="day">When this custodian collects the record, if a period was requested.</param>
    internal RawContent Routine(RawSlot slot, string language, RawRoutineDay? day = null, string? secondary = null)
    {
        var matter = In(language, "routine");
        var routine = RawStory.Routine(_matter, _seed, _ownerZones.Count, slot);
        var template = matter.Routine.Single(t => t.Id == routine.Template);
        var owner = _matter.Person(slot.Owner);
        int forced = day?.Colleague ?? routine.Colleague;
        var colleague = forced > 0
            ? _matter.Person(forced)
            : _matter.People.First(person => person.Id != owner.Id);
        // Every other mailbox or chat record is one the colleague wrote.
        bool inbound = slot.Type is "pst" or "rsmf" && slot.Record % 2 == 1;
        if (inbound)
        {
            (owner, colleague) = (colleague, owner);
        }

        var at = day is { } planned ? At(planned.At, _ownerZones[slot.Owner - 1]) : OfficeHours(routine.At, _ownerZones[slot.Owner - 1]);
        int dayOfWeek = at.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
            ? _matter.Weekdays.TakeWhile(name => name != routine.Weekday).Count()
            : at.DayOfWeek - DayOfWeek.Monday;
        string weekday = matter.Weekdays[dayOfWeek];

        // A message that opens with the name greets its recipient. Any other mention is of a third person.
        bool greets = _matter.Routine.Single(t => t.Id == routine.Template).Body.StartsWith("{colleague}", StringComparison.Ordinal);
        bool mail = slot.Type is "eml" or "pst";
        string named = !mail || greets ? colleague.Name : _matter.People.First(person => person.Id != owner.Id && person.Id != colleague.Id).Name;

        string Fill(string text) => text
            .Replace("{weekday}", weekday, StringComparison.Ordinal)
            .Replace("{colleague}", named, StringComparison.Ordinal);

        // Besides the matter's own filler, every office has the same everyday noise.
        var generic = Chat(language);
        string subject = template.Subject ?? string.Empty;
        string text = template.Body;
        string pick = FormattableString.Invariant($"{slot.Owner}.{slot.Type}.{slot.File}.{slot.Record}");
        if (slot.Type == "rsmf")
        {
            // A colleague mostly answers.
            var lines = inbound ? generic.Replies : generic.Openers;
            ulong line = Key($"chat|{pick}") % (ulong)(lines.Count + (inbound ? 0 : 2));
            text = line < (ulong)lines.Count ? lines[(int)line] : text;
        }
        else if (Key($"mail|{pick}") % 3 != 0)
        {
            (subject, text) = generic.Mail[(int)(Key($"which|{pick}") % (ulong)generic.Mail.Count)];
        }

        // A second, unrelated remark keeps a large set from repeating the same few texts.
        string[] paragraphs = slot.Type switch
        {
            "rsmf" => [Fill(text)],
            "eml" or "pst" => [Fill(text), Fill(generic.Openers[(int)(Key($"also|{pick}") % (ulong)generic.Openers.Count)])],
            _ => [Fill(text), Fill(generic.Mail[(int)(Key($"also|{pick}") % (ulong)generic.Mail.Count)].Body)],
        };
        string body = Appended(string.Join("\n\n", paragraphs), secondary);
        string id = MessageId(FormattableString.Invariant($"{slot.Owner}.{slot.Type}.{slot.File}.{slot.Record}"));
        long delay = 1 + (long)(Key($"delivery|{id}") % 59);

        // A received message counts on the day it arrives.
        var sent = inbound && day is not null ? at.AddSeconds(-delay) : at;
        return slot.Type switch
        {
            "rsmf" => new RawTurn(id, owner, [colleague], body, at, language),
            "eml" or "pst" => new RawMessage(
                id, owner, [colleague], Fill(subject), body, null,
                sent, sent.AddSeconds(delay), null, language),
            _ => new RawDocument(
                "note", Fill(subject), With(paragraphs, secondary), [], owner.Name, owner.Name, at, at, language)
            { Secondary = secondary },
        };
    }

    // Without a requested date range, filler keeps to working days and hours where its owner sits.
    private DateTimeOffset OfficeHours(DateTimeOffset instant, string zone)
    {
        var local = At(instant, zone);
        var date = local.Date.AddDays(local.DayOfWeek switch { DayOfWeek.Saturday => -1, DayOfWeek.Sunday => 1, _ => 0 });
        var time = TimeSpan.FromSeconds((9 * 3600) + (local.TimeOfDay.Ticks % TimeSpan.FromHours(8).Ticks / TimeSpan.TicksPerSecond));
        return At(new DateTimeOffset(date + time, local.Offset), zone);
    }

    private static IReadOnlyList<IReadOnlyList<RawCell>> Forecast(RawFigures figures, IReadOnlyList<string> labels, DateOnly prepared)
    {
        static RawCell Text(string text) => new(text, null, null);
        static RawCell Number(decimal number) => new(null, number, null);
        RawCell Money(decimal number, string? formula = null) => new(null, number, formula) { Currency = figures.Currency };
        decimal rate = figures.DiscountPercent / 100;
        return
        [
            [Text(labels[0]), Text(figures.Currency)],
            [Text(labels[1]), Money(figures.Base)],
            [Text(labels[2]), Number(rate)],
            [Text(labels[3]), Money(figures.Base * (1 - rate), "B2*(1-B3)")],
            [Text(labels[4]), new RawCell(null, null, null) { Date = prepared }],
        ];
    }

    private RawActivity Maker(string revisionId) => _matter.Activities.Single(a => a.Creates == revisionId);

    private RawPerson Person(string id) => _matter.People.Single(person => person.Id == id);

    // A person who is also a Custodian writes in the zone assigned to that root.
    private DateTimeOffset At(DateTimeOffset instant, string personOrZone)
    {
        int index = _matter.People.TakeWhile(person => person.Id != personOrZone).Count();
        string zone = index == _matter.People.Count ? personOrZone
            : index < _ownerZones.Count ? _ownerZones[index]
            : _matter.People[index].Zone;
        return Instant.FromDateTimeOffset(instant).InZone(RawZones.Zone(zone)).ToDateTimeOffset();
    }

    private string MessageId(string item) => FormattableString.Invariant($"{_matter.Id}.{item}.{_seed}@{_matter.Domain}");

    private ulong Key(string purpose) => RawKey.Of(FormattableString.Invariant($"raw-render|{_seed}|{_matter.Id}|{purpose}"));

    private RawMatter In(string language, string item)
        => _localized.TryGetValue(language, out var matter) ? matter
            : RawMatter.HasLanguage(_matter.Id, language) ? _localized.GetOrAdd(language, _matter.In)
            : throw new InvalidOperationException($"Raw Matter '{_matter.Id}' has no '{language}' text for '{item}'.");

    /// <summary>One line of an assistant conversation. Even lines are prompts, odd lines answer them.</summary>
    internal (RawPerson Assistant, string Body) AssistantLine(bool documentReview, int line, string language, string? secondary)
    {
        var pack = Chat(language);
        var lines = documentReview ? pack.Document : pack.General;
        var weekdays = In(language, "chat").Weekdays;
        string body = lines[line % lines.Count].Replace("{weekday}", weekdays[line / lines.Count % weekdays.Count], StringComparison.Ordinal);
        return (new RawPerson("assistant", pack.Assistant, $"assistant@{_matter.Domain}", "UTC"), Appended(body, secondary));
    }

    internal RawChatPack Chat(string language)
        => _chat.GetOrAdd(language, RawChatPack.Load);

    // The secondary passage comes from the other language's pack, so it never changes a fact.
    private string Appended(string body, string? secondary)
        => secondary is null ? body : $"{body}\n\n{In(secondary, "appendix").Appendix}";

    private IReadOnlyList<string> With(IReadOnlyList<string> paragraphs, string? secondary)
        => secondary is null ? paragraphs : [.. paragraphs, In(secondary, "appendix").Appendix];
}
