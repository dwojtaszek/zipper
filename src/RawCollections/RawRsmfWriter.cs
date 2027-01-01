using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Zipper.Conformance;
using Zipper.Emails;

namespace Zipper.RawCollections;

internal sealed record RawChatEdit(DateTimeOffset At, string Previous, string New);

internal sealed record RawChatReaction(string Value, IReadOnlyList<RawPerson> By);

/// <summary>One chat event. <see cref="RawTurn.Body"/> is the current text, after any edit.</summary>
internal sealed record RawChatEvent(
    RawTurn Turn,
    string? ParentId = null,
    IReadOnlyList<RawChatEdit>? Edits = null,
    IReadOnlyList<RawChatReaction>? Reactions = null,
    IReadOnlyList<(string FileName, byte[] Content)>? Attachments = null,
    string Type = "message");

/// <summary>An RSMF 2.0.0 Bundle: an RFC 5322 envelope around <c>rsmf.zip</c> (#1840).</summary>
internal static class RawRsmfWriter
{
    private static readonly string[] Platforms =
    [
        "Enterprise Channels", "Workspace Spaces", "Team Messaging", "Mobile SMS/MMS",
        "Mobile Rich Messaging", "AI Assistant (General)", "AI Assistant (Document Review)",
    ];

    /// <summary>Seven consecutive slots cover each source once.</summary>
    internal static string Platform(long slot) => Platforms[slot % Platforms.Length];

    /// <param name="conversationId">Shared by every slice of one conversation.</param>
    /// <param name="events">In event time order. A parent comes before its replies.</param>
    internal static byte[] Write(string platform, string conversationId, RawPerson custodian, IReadOnlyList<RawChatEvent> events)
    {
        Validate(platform, events);
        bool mobile = platform.StartsWith("Mobile", StringComparison.Ordinal);
        var people = events
            .SelectMany(e => e.Turn.To.Prepend(e.Turn.From).Concat(e.Reactions?.SelectMany(r => r.By) ?? []))
            .Prepend(custodian)
            .DistinctBy(person => person.Id)
            .OrderBy(person => person.Id, StringComparer.Ordinal)
            .ToList();
        var media = new List<(string Name, byte[] Bytes)>();

        var items = new JsonArray();
        foreach (var e in events)
        {
            var item = new JsonObject
            {
                ["id"] = e.Turn.Id,
                ["type"] = e.Type,
                ["conversation"] = conversationId,
                ["participant"] = e.Turn.From.Id,
                ["timestamp"] = Stamp(e.Turn.Sent),
            };
            if (string.Equals(e.Type, "message", StringComparison.Ordinal))
            {
                item["body"] = e.Turn.Body;
            }


            if (e.ParentId is not null)
            {
                item["parent"] = e.ParentId;
            }

            if (mobile)
            {
                item["direction"] = string.Equals(e.Turn.From.Id, custodian.Id, StringComparison.Ordinal) ? "outgoing" : "incoming";
            }

            if (e.Edits is { Count: > 0 } edits)
            {
                // Newest first, as the RSMF conformance fixtures define it.
                item["edits"] = Array(edits.OrderByDescending(edit => edit.At).Select(edit => new JsonObject
                {
                    ["participant"] = e.Turn.From.Id,
                    ["timestamp"] = Stamp(edit.At),
                    ["previous"] = edit.Previous,
                    ["new"] = edit.New,
                }));
            }

            if (e.Reactions is { Count: > 0 } reactions)
            {
                item["reactions"] = Array(reactions.Select(reaction => new JsonObject
                {
                    ["value"] = reaction.Value,
                    ["count"] = reaction.By.Count,
                    ["participants"] = Array(reaction.By.Select(person => (JsonNode)person.Id)),
                }));
            }

            if (e.Attachments is { Count: > 0 } attachments)
            {
                var entries = new List<JsonNode>();
                foreach (var (name, content) in attachments)
                {
                    // The same name in two events must not collide inside the zip.
                    string file = FormattableString.Invariant($"ATT{media.Count + 1:D3}{Path.GetExtension(name)}");
                    media.Add((file, content));
                    entries.Add(new JsonObject { ["id"] = file, ["display"] = name, ["size"] = content.Length });
                }

                item["attachments"] = Array(entries);
            }

            items.Add(item);
        }

        var manifest = new JsonObject
        {
            ["version"] = "2.0.0",
            ["participants"] = Array(people.Select(person => new JsonObject
            {
                ["id"] = person.Id,
                ["display"] = person.Name,
                ["email"] = person.Address,
                ["account_id"] = person.Address,
            })),
            ["conversations"] = Array([new JsonObject
            {
                ["id"] = conversationId,
                ["display"] = string.Join(", ", people.Select(person => person.Name)),
                ["platform"] = platform,
                ["type"] = people.Count == 2 ? "direct" : "channel",
                ["custodian"] = custodian.Id,
                ["participants"] = Array(people.Select(person => (JsonNode)person.Id)),
            }]),
            ["events"] = items,
            ["eventcollectionid"] = conversationId,
        };

        var begin = events[0].Turn.Sent;
        var end = events[^1].Turn.Sent;
        byte[] zip = StructuredEventEmlBuilder.BuildZip(
            [("rsmf_manifest.json", Encoding.UTF8.GetBytes(manifest.ToJsonString())), .. media], end);
        string id = FormattableString.Invariant($"{conversationId}.{begin.UtcTicks}.{custodian.Id}@{custodian.Address[(custodian.Address.IndexOf('@', StringComparison.Ordinal) + 1)..]}");
        var envelope = new RawMessage(
            id, custodian, [.. people.Where(person => person.Id != custodian.Id).DefaultIfEmpty(custodian)],
            $"{platform}: {conversationId}", FormattableString.Invariant($"{events.Count} events from {platform}."),
            null, end, end, null, events[0].Turn.Language);
        string names = string.Join(", ", people.Select(person => person.Name));
        var headers = FormattableString.Invariant(
            $"X-RSMF-Version: 2.0.0\r\nX-RSMF-Generator: Zipper\r\nX-RSMF-EventCount: {events.Count}\r\nX-RSMF-BeginDate: {Stamp(begin)}\r\nX-RSMF-EndDate: {Stamp(end)}\r\nX-RSMF-Application: {platform}\r\nX-RSMF-Custodian: {custodian.Address}\r\nX-RSMF-Participants: {Rfc2047Helper.EncodeSubject(names)}\r\nX-RSMF-AttachmentCount: {media.Count}\r\nX-RSMF-EventCollectionID: {conversationId}\r\n");
        return [.. Encoding.ASCII.GetBytes(headers), .. RawEmlWriter.Write(envelope, null, TimeSpan.Zero, threading: false, [("rsmf.zip", zip)])];
    }

    private static void Validate(string platform, IReadOnlyList<RawChatEvent> events)
    {
        if (!Platforms.Contains(platform, StringComparer.Ordinal) || events.Count == 0)
        {
            throw new ArgumentException($"An RSMF Bundle needs a known source and events, not '{platform}'.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var last = DateTimeOffset.MinValue;
        foreach (var e in events)
        {
            if (e.ParentId is not null && !seen.Contains(e.ParentId))
            {
                throw new ArgumentException($"Event '{e.Turn.Id}' replies to an event that is not before it.");
            }

            var newest = e.Edits?.MaxBy(edit => edit.At);
            if (newest is not null && (e.Edits!.Any(edit => edit.At <= e.Turn.Sent) || !string.Equals(newest.New, e.Turn.Body, StringComparison.Ordinal)))
            {
                throw new ArgumentException($"Event '{e.Turn.Id}' has an edit before the message, or its body is not the last edit.");
            }

            if (e.Turn.Sent < last || !seen.Add(e.Turn.Id))
            {
                throw new ArgumentException($"Event '{e.Turn.Id}' is out of order or repeated.");
            }

            last = e.Turn.Sent;
        }
    }

    private static JsonArray Array(IEnumerable<JsonNode> items) => new([.. items]);

    private static string Stamp(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
}
