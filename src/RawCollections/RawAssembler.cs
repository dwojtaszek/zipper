using System.Runtime.ExceptionServices;
using System.Text;
using NodaTime;

namespace Zipper.RawCollections;

/// <summary>
/// Turns a validated request into Loose Files, one at a time (#1841). The story plan decides who holds
/// which evidence. Every other record is routine filler, resolved on demand.
/// </summary>
internal sealed class RawAssembler
{
    // A one-pixel grey PNG, the smallest real picture a mobile message can carry.
    private static readonly byte[] Photo = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGNoAAAAggCBd81ytgAAAABJRU5ErkJggg==");

    private static readonly DateTimeOffset MatterStart = new(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly RawCollectionRequest _request;
    private readonly bool _threading;
    private readonly RawRenderer _renderer;
    private readonly RawCalendar? _calendar;
    private readonly RawLanguagePlan _languages;
    private readonly Dictionary<RawSlot, RawPlacement> _placed;
    private readonly Dictionary<string, (string FileName, byte[] Content)> _revisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _revisionTypes;
    private readonly string? _soffice;
    private readonly CancellationToken _cancellationToken;

    internal RawAssembler(
        RawCollectionRequest request, RawCalendar? calendar, RawLanguagePlan languages, bool threading, string? soffice, CancellationToken cancellationToken)
    {
        _calendar = calendar;
        _request = request;
        _threading = threading;
        _soffice = soffice;
        _cancellationToken = cancellationToken;
        _renderer = new RawRenderer(request.Matter, request.Seed, request.OwnerZones);
        _languages = languages;
        var story = languages.Story;
        Omitted = story.Omitted;
        _placed = story.Placements.ToDictionary(p => p.Slot);

        // An attachment takes the format of the loose copy, so that both carry the same bytes.
        _revisionTypes = story.Placements
            .Where(p => request.Matter.Revisions.ContainsKey(p.Item))
            .ToDictionary(p => p.Item, p => p.Slot.Type, StringComparer.Ordinal);
    }

    /// <summary>Evidence the request had no slot for.</summary>
    internal IReadOnlyList<string> Omitted { get; }

    internal IReadOnlyList<string> Roots
        => [.. Enumerable.Range(1, _request.Owners.Count).Select(owner => _request.Matter.Person(owner).Address)];

    internal DateTimeOffset RootTime => _calendar?.Start ?? MatterStart;

    /// <summary>How many files are built at once. The output does not depend on it.</summary>
    internal int Workers { get; init; } = Environment.ProcessorCount;

    /// <summary>The files in their one order. Gap days and the office converter are sequential.</summary>
    internal IEnumerable<RawZipItem> Items()
        => Workers > 1 && _calendar is null && !_request.Owners.Any(owner => owner.Any(pair => pair.Value > 0 && RawLegacyConverter.IsLegacy(pair.Key)))
            ? InParallel()
            : InOrder();

    private IEnumerable<(RawSlot Slot, long Chat)> Slots()
    {
        long chats = 0;
        for (int owner = 1; owner <= _request.Owners.Count; owner++)
        {
            foreach (var (type, count) in _request.Owners[owner - 1].OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                for (int file = 0; file < count; file++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    yield return (new RawSlot(owner, type, file, 0), string.Equals(type, "rsmf", StringComparison.Ordinal) ? chats++ : 0);
                }
            }
        }
    }

    private RawZipItem Build(RawSlot slot, long chat)
    {
        var person = _request.Matter.Person(slot.Owner);
        switch (slot.Type)
        {
            case "eml":
                return Mail(person, slot);
            case "pst":
                return Mailbox(person, slot);
            case "rsmf":
                return Chat(person, slot, chat);
            default:
                var document = Loose(slot);
                return new RawZipItem(person.Address, LoosePath(document, slot.Type), document.Modified, Render(document, slot.Type));
        }
    }

    // A few files per worker at a time: memory stays bounded and a slow first file cannot be overtaken.
    private IEnumerable<RawZipItem> InParallel()
    {
        RenderRevisions();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = _cancellationToken };
        foreach (var batch in Slots().Chunk(Workers * 4))
        {
            var built = new RawZipItem[batch.Length];
            try
            {
                Parallel.For(0, batch.Length, options, i => built[i] = Build(batch[i].Slot, batch[i].Chat));
            }
            catch (AggregateException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
            }

            foreach (var item in built)
            {
                yield return item;
            }
        }
    }

    // A revision takes the language of its first copy, so they are rendered in file order before any
    // worker starts. Workers then only read them.
    private void RenderRevisions()
    {
        var copies = _placed.Values
            .OrderBy(p => p.Slot.Owner).ThenBy(p => p.Slot.Type, StringComparer.Ordinal).ThenBy(p => p.Slot.File).ThenBy(p => p.Slot.Record);
        foreach (var copy in copies)
        {
            if (copy.Slot.Type is "eml" or "pst"
                && _request.Matter.Activities.SingleOrDefault(a => a.Id == copy.Item) is { Attaches: { } revision }
                && Attached(copy.Item))
            {
                Revision(revision, _languages.Of(copy.Slot));
            }
        }
    }

    private IEnumerable<RawZipItem> InOrder()
    {
        var legacy = new List<(RawDocument Document, string Type, string Root, string Path)>();
        foreach (var (slot, chat) in Slots())
        {
            if (!RawLegacyConverter.IsLegacy(slot.Type))
            {
                yield return Build(slot, chat);
                continue;
            }

            var document = Loose(slot);
            legacy.Add((document, slot.Type, _request.Matter.Person(slot.Owner).Address, LoosePath(document, slot.Type)));
            if (legacy.Count == RawLegacyConverter.MaxBatch)
            {
                foreach (var item in Flush(legacy))
                {
                    yield return item;
                }
            }
        }

        foreach (var item in Flush(legacy))
        {
            yield return item;
        }
    }

    private static string LoosePath(RawDocument document, string type) => $"Documents/{Name(document.Title)}.{type}";

    private RawContent Routine(RawSlot slot)
    {
        var tongue = _languages.Of(slot);
        return _renderer.Routine(slot, tongue.Primary, _calendar?.Next(slot), tongue.Secondary);
    }

    private static string Name(string title) => title.Replace('/', '-').Replace('\\', '-');

    private IEnumerable<RawZipItem> Flush(List<(RawDocument Document, string Type, string Root, string Path)> batch)
    {
        if (batch.Count == 0)
        {
            yield break;
        }

        var files = RawLegacyConverter
            .Convert(_soffice!, [.. batch.Select(item => (item.Document, item.Type))], TimeSpan.FromMinutes(5), _cancellationToken);
        for (int i = 0; i < batch.Count; i++)
        {
            yield return new RawZipItem(batch[i].Root, batch[i].Path, batch[i].Document.Modified, files[i]);
        }

        batch.Clear();
    }

    private RawDocument Loose(RawSlot slot)
    {
        var document = _placed.TryGetValue(slot, out var placement)
            ? _renderer.Document(placement.Item, _languages.Of(slot).Primary, _languages.Of(slot).Secondary)
            : (RawDocument)Routine(slot);
        return document;
    }

    private byte[] Render(RawDocument document, string type)
        => type switch
        {
            "pdf" => RawPdfWriter.Write(document),
            _ when RawLegacyConverter.IsLegacy(type) => RawLegacyConverter
                .Convert(_soffice!, [(document, type)], TimeSpan.FromMinutes(5), _cancellationToken)[0],
            _ => RawOfficeWriter.Write(document, type),
        };

    /// <summary>One render per revision, so that every copy of it has the same bytes.</summary>
    private (string FileName, byte[] Content) Revision(string revisionId, RawTongue tongue)
    {
        if (!_revisions.TryGetValue(revisionId, out var file))
        {
            string type = _revisionTypes.GetValueOrDefault(revisionId) ?? _request.Matter.Revisions[revisionId].Kind switch
            {
                "spreadsheet" => "xlsx",
                "presentation" => "pptx",
                _ => "docx",
            };
            var document = _renderer.Document(revisionId, tongue.Primary, tongue.Secondary);
            _revisions[revisionId] = file = ($"{Name(document.Title)}.{type}", Render(document, type));
        }

        return file;
    }

    // Decided once per logical message, whoever holds a copy of it or quotes it.
    private bool Attached(string activityId)
    {
        var activity = _request.Matter.Activities.Single(a => a.Id == activityId);
        return activity.Attaches is not null
            ? RawKey.Of(FormattableString.Invariant($"raw-attach|{_request.Seed}|{activityId}")) % 100 < (ulong)_request.AttachmentRate
            : activity.ReplyTo is { } parent && Attached(parent);
    }

    private (RawMessage Message, IReadOnlyList<(string FileName, byte[] Content)> Attachments) Message(RawSlot slot)
    {
        if (!_placed.TryGetValue(slot, out var placement))
        {
            return RoutineMail(slot);
        }

        var message = _renderer.Message(placement.Item, Attached(placement.Item), _languages.Of(slot).Primary, _languages.Of(slot).Secondary);
        var activity = _request.Matter.Activities.Single(a => a.Id == placement.Item);
        if (message.Attachment is not { } enclosure)
        {
            return (message, []);
        }

        var revision = Revision(activity.Attaches!, _languages.Of(slot));
        if (!_request.Matter.Exhibits.TryGetValue(activity.Attaches!, out var exhibits))
        {
            return (message, [revision]);
        }

        // Source transcriptions keep their original language and the register's capture time.
        var files = new List<(string, byte[])> { revision };
        foreach (var exhibit in exhibits)
        {
            var copy = new RawDocument(exhibit.Kind, exhibit.Title, exhibit.Text.Split('\n'), [],
                enclosure.LastModifiedBy, enclosure.LastModifiedBy, enclosure.Modified, enclosure.Modified, _request.Matter.Language);
            files.Add(($"{Name(copy.Title)}.docx", Render(copy, "docx")));
        }

        return (message, files);
    }

    // Filler mail honours the attachment rate too. Its enclosure is the note the mail is about.
    private (RawMessage Message, IReadOnlyList<(string FileName, byte[] Content)> Attachments) RoutineMail(RawSlot slot)
    {
        var message = (RawMessage)Routine(slot);
        if (RawKey.Of(FormattableString.Invariant($"raw-attach|{_request.Seed}|{message.Id}")) % 100 >= (ulong)_request.AttachmentRate)
        {
            return (message, []);
        }

        var note = new RawDocument(
            "note", message.Subject, message.Body.ReplaceLineEndings("\n").Split("\n\n"), [],
            message.From.Name, message.From.Name, message.Sent, message.Sent, message.Language)
        { Secondary = _languages.Of(slot).Secondary };
        return (message with { Attachment = note }, [($"{Name(note.Title)}.docx", RawOfficeWriter.Write(note, "docx"))]);
    }

    private RawZipItem Mail(RawPerson owner, RawSlot slot)
    {
        var (message, attachments) = Message(slot);
        bool sent = string.Equals(message.From.Id, owner.Id, StringComparison.Ordinal);
        var offset = Instant.FromDateTimeOffset(message.Delivered)
            .InZone(RawZones.Zone(_request.OwnerZones[slot.Owner - 1])).ToDateTimeOffset().Offset;
        return new RawZipItem(
            owner.Address,
            $"Mail/{Name(message.Subject)}.eml",
            sent ? message.Sent : message.Delivered.ToOffset(offset),
            RawEmlWriter.Write(message, sent ? null : owner, offset, _threading, attachments, _request.MimeRealism));
    }

    private RawZipItem Mailbox(RawPerson owner, RawSlot slot)
    {
        var items = new List<RawPstItem>(500);
        for (int record = 0; record < 500; record++)
        {
            var (message, attachments) = Message(slot with { Record = record });
            items.Add(new RawPstItem(message, string.Equals(message.From.Id, owner.Id, StringComparison.Ordinal), attachments));
        }

        var newest = items.Max(item => item.Message.Delivered);
        ulong high = RawKey.Of(FormattableString.Invariant($"raw-store|{_request.Seed}|{slot.Owner}|{slot.File}"));
        var id = new Guid((int)(high >> 32), (short)(high >> 16), (short)high, BitConverter.GetBytes(high));
        using var store = new MemoryStream();
        RawPstWriter.Write(store, owner, id, newest.UtcDateTime, items.OrderBy(item => item.Message.Sent), _threading);
        // Several stores of one mailbox are told apart by the period they cover.
        string name = _request.Owners[slot.Owner - 1]["pst"] == 1 ? "Archive"
            : FormattableString.Invariant($"Archive {items.Min(item => item.Message.Delivered):yyyy-MM-dd} to {newest:yyyy-MM-dd}");
        return new RawZipItem(owner.Address, $"Mail/{name}.pst", newest, store.ToArray());
    }

    private RawZipItem Chat(RawPerson owner, RawSlot slot, long index)
    {
        var turns = new List<(RawTurn Turn, RawSlot Slot, bool Evidence)>(50);
        for (int record = 0; record < 50; record++)
        {
            var at = slot with { Record = record };
            turns.Add(_placed.TryGetValue(at, out var placement)
                ? (_renderer.Turn(placement.Item, _languages.Of(at).Primary, _languages.Of(at).Secondary), at, true)
                : ((RawTurn)Routine(at), at, false));
        }

        // What colleagues said about the matter never becomes part of a conversation with an assistant.
        string platform = RawRsmfWriter.Platform(index);
        if (platform.StartsWith("AI ", StringComparison.Ordinal) && turns.Any(turn => turn.Evidence))
        {
            platform = RawRsmfWriter.Platform(index % 5);
        }

        var events = Events(platform, owner, [.. turns.OrderBy(turn => turn.Turn.Sent).ThenBy(turn => turn.Turn.Id, StringComparer.Ordinal)]);
        string conversation = FormattableString.Invariant($"{_request.Matter.Id}.{slot.Owner}.{slot.File + 1}");
        return new RawZipItem(
            owner.Address,
            FormattableString.Invariant($"Chats/{Name(platform)} - {slot.File + 1}.rsmf"),
            events[^1].Turn.Sent,
            RawRsmfWriter.Write(platform, conversation, owner, events));
    }

    // Each source shows the behaviour that sets it apart. Only routine events change, never evidence.
    private List<RawChatEvent> Events(string platform, RawPerson owner, IReadOnlyList<(RawTurn Turn, RawSlot Slot, bool Evidence)> ordered)
    {
        var events = new List<RawChatEvent>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var (turn, slot, evidence) = ordered[i];
            var (primary, secondary) = _languages.Of(slot);
            if (platform.StartsWith("AI ", StringComparison.Ordinal))
            {
                var (assistant, line) = _renderer.AssistantLine(
                    platform.EndsWith("(Document Review)", StringComparison.Ordinal), i, primary, secondary);
                events.Add(new RawChatEvent(i % 2 == 0
                    ? turn with { From = owner, To = [assistant], Body = line }
                    : turn with { From = assistant, To = [owner], Body = line }));
                continue;
            }

            bool thread = platform is "Enterprise Channels" or "Workspace Spaces" or "Team Messaging"
                && i % 10 == 1 && !ordered[i - 1].Evidence && string.Equals(events[i - 1].Type, "message", StringComparison.Ordinal);
            var item = new RawChatEvent(
                turn,
                ParentId: thread ? events[i - 1].Turn.Id : null,
                Reactions: platform is "Team Messaging" or "Mobile Rich Messaging" && i % 13 == 5
                    ? [new RawChatReaction("thumbsup", [turn.To[0]])]
                    : null);
            // A filler reply never hangs off what was said about the matter.
            events.Add(evidence ? item with { ParentId = null } : Furnish(item, platform, i, ordered.Count, primary));
        }

        return events;
    }

    // What was typed first: two neighbouring characters the wrong way round.
    private static string Typo(string body)
    {
        var runes = body.EnumerateRunes().ToArray();
        for (int i = 1; i < runes.Length - 1; i++)
        {
            if (Rune.IsLetter(runes[i]) && Rune.IsLetter(runes[i + 1]) && runes[i] != runes[i + 1])
            {
                (runes[i], runes[i + 1]) = (runes[i + 1], runes[i]);
                return string.Concat(runes.Select(rune => rune.ToString()));
            }
        }

        return body + body[^1];
    }

    private RawChatEvent Furnish(RawChatEvent item, string platform, int i, int count, string language)
    {
        var turn = item.Turn;
        // First and last, so that nobody speaks before joining or after leaving.
        if (platform is "Workspace Spaces" && (i == 0 || i == count - 1))
        {
            return item with { Type = i == 0 ? "join" : "leave", ParentId = null };
        }

        if (platform is "Enterprise Channels" or "Team Messaging" && i % 17 == 3)
        {
            return item with { Edits = [new RawChatEdit(turn.Sent.AddSeconds(40), Typo(turn.Body), turn.Body)] };
        }

        if (platform.StartsWith("Mobile", StringComparison.Ordinal) && i % 19 == 7)
        {
            return item with { Attachments = [("photo.png", Photo)] };
        }

        return platform is "Team Messaging" && i % 23 == 11
            ? item with { Attachments = [(_renderer.Chat(language).File, Encoding.UTF8.GetBytes(_renderer.Chat(language).FileText))] }
            : item;
    }
}
