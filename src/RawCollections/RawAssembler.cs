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

    internal IEnumerable<RawZipItem> Items()
    {
        var legacy = new List<(RawDocument Document, string Type, string Root, string Path)>();
        long chats = 0;
        for (int owner = 1; owner <= _request.Owners.Count; owner++)
        {
            var person = _request.Matter.Person(owner);
            foreach (var (type, count) in _request.Owners[owner - 1].OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                for (int file = 0; file < count; file++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var slot = new RawSlot(owner, type, file, 0);
                    switch (type)
                    {
                        case "eml":
                            yield return Mail(person, slot);
                            break;
                        case "pst":
                            yield return Mailbox(person, slot);
                            break;
                        case "rsmf":
                            yield return Chat(person, slot, chats++);
                            break;
                        default:
                            var document = Loose(slot);
                            string path = $"Documents/{Name(document.Title)}.{type}";
                            if (!RawLegacyConverter.IsLegacy(type))
                            {
                                yield return new RawZipItem(person.Address, path, document.Modified, Render(document, type));
                                break;
                            }

                            legacy.Add((document, type, person.Address, path));
                            if (legacy.Count == RawLegacyConverter.MaxBatch)
                            {
                                foreach (var item in Flush(legacy))
                                {
                                    yield return item;
                                }
                            }

                            break;
                    }
                }
            }
        }

        foreach (var item in Flush(legacy))
        {
            yield return item;
        }
    }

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
        return (message, message.Attachment is null ? [] : [Revision(activity.Attaches!, _languages.Of(slot))]);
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
