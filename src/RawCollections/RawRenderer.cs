using NodaTime;

namespace Zipper.RawCollections;

internal abstract record RawContent(string Language);

/// <summary>A typed cell. Only the generator sets <see cref="Formula"/>, so writers must store <see cref="Text"/> literally.</summary>
internal sealed record RawCell(string? Text, decimal? Number, string? Formula);

internal sealed record RawDocument(
    string Kind,
    string Title,
    IReadOnlyList<string> Paragraphs,
    IReadOnlyList<IReadOnlyList<RawCell>> Rows,
    string Author,
    string LastModifiedBy,
    DateTimeOffset Created,
    DateTimeOffset Modified,
    string Language) : RawContent(Language);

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

    /// <param name="ownerZones">Display zone per Custodian Root, in owner order.</param>
    internal RawRenderer(RawMatter matter, long seed, IReadOnlyList<string> ownerZones)
    {
        _matter = matter;
        _seed = seed;
        _ownerZones = ownerZones;
    }

    /// <summary>The same revision renders the same content for a loose copy and for an attachment.</summary>
    internal RawDocument Document(string revisionId, string language)
    {
        Require(revisionId, language);
        var revision = _matter.Revisions[revisionId];
        var last = Maker(revisionId);
        var first = last;
        while (first.Uses is { } earlier)
        {
            first = Maker(earlier);
        }

        return new RawDocument(
            revision.Kind,
            revision.Title,
            [revision.Text],
            revision.Figures is { } figures ? Forecast(figures) : [],
            Person(first.Actor).Name,
            Person(last.Actor).Name,
            At(first.At, first.Actor),
            At(last.At, last.Actor),
            language);
    }

    internal RawMessage Message(string activityId, bool attachments, string language)
    {
        Require(activityId, language);
        var activity = _matter.Activities.Single(a => a.Id == activityId);
        bool attached = attachments && activity.Attaches is not null;
        var sent = At(activity.At, activity.Actor);

        // A quote keeps the original words, language and offset.
        var quoted = activity.ReplyTo is { } parent ? Message(parent, attachments, language) with { Attachment = null } : null;
        return new RawMessage(
            MessageId(activity.Id),
            Person(activity.Actor),
            [.. activity.To.Select(Person)],
            activity.Subject!,
            attached ? activity.Body! : activity.BodyWithoutAttachment ?? activity.Body!,
            quoted,
            sent,
            sent.AddSeconds(1 + (long)(Key($"delivery|{activity.Id}") % 59)),
            attached ? Document(activity.Attaches!, language) : null,
            language);
    }

    internal RawTurn Turn(string activityId, string language)
    {
        Require(activityId, language);
        var activity = _matter.Activities.Single(a => a.Id == activityId);
        return new RawTurn(
            MessageId(activity.Id), Person(activity.Actor), [.. activity.To.Select(Person)], activity.Body!, At(activity.At, activity.Actor), language);
    }

    /// <summary>Background content for a slot without evidence. Resolved on demand, with nothing kept.</summary>
    /// <param name="day">When this custodian collects the record, if a period was requested.</param>
    internal RawContent Routine(RawSlot slot, string language, RawRoutineDay? day = null)
    {
        Require("routine", language);
        var routine = RawStory.Routine(_matter, _seed, _ownerZones.Count, slot);
        var template = _matter.Routine.Single(t => t.Id == routine.Template);
        var owner = _matter.Person(slot.Owner);
        int forced = day?.Colleague ?? routine.Colleague;
        var colleague = forced > 0
            ? _matter.Person(forced)
            : _matter.People.First(person => person.Id != owner.Id);
        // Every other mailbox record is one the owner received.
        bool inbound = slot.Type == "pst" && slot.Record % 2 == 1;
        if (inbound)
        {
            (owner, colleague) = (colleague, owner);
        }

        string Fill(string text) => text
            .Replace("{weekday}", routine.Weekday, StringComparison.Ordinal)
            .Replace("{colleague}", colleague.Name, StringComparison.Ordinal);

        string body = Fill(template.Body);
        var at = At(day?.At ?? routine.At, _ownerZones[slot.Owner - 1]);
        string id = MessageId(FormattableString.Invariant($"{slot.Owner}.{slot.Type}.{slot.File}.{slot.Record}"));
        long delay = 1 + (long)(Key($"delivery|{id}") % 59);

        // A received message counts on the day it arrives.
        var sent = inbound && day is not null ? at.AddSeconds(-delay) : at;
        return slot.Type switch
        {
            "rsmf" => new RawTurn(id, owner, [colleague], body, at, language),
            "eml" or "pst" => new RawMessage(
                id, owner, [colleague], Fill(template.Subject!), body, null,
                sent, sent.AddSeconds(delay), null, language),
            _ => new RawDocument(
                "note", Fill(template.Subject!), [body], [], owner.Name, owner.Name, at, at, language),
        };
    }

    private static IReadOnlyList<IReadOnlyList<RawCell>> Forecast(RawFigures figures)
    {
        static RawCell Text(string text) => new(text, null, null);
        static RawCell Number(decimal number) => new(null, number, null);
        decimal rate = figures.DiscountPercent / 100;
        return
        [
            [Text("Item"), Text(figures.Currency)],
            [Text("Base"), Number(figures.Base)],
            [Text("Discount"), Number(rate)],
            [Text("Net"), new RawCell(null, figures.Base * (1 - rate), "B2*(1-B3)")],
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

    private string MessageId(string item) => FormattableString.Invariant($"{_matter.Id}.{item}.{_seed}@halvard.example");

    private ulong Key(string purpose) => RawKey.Of(FormattableString.Invariant($"raw-render|{_seed}|{_matter.Id}|{purpose}"));

    private void Require(string item, string language)
    {
        if (!string.Equals(language, _matter.Language, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Raw Matter '{_matter.Id}' has no '{language}' text for '{item}'.");
        }
    }
}
