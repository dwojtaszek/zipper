using System.Text.Json;

namespace Zipper.RawCollections;

internal sealed record RawFigures(string Currency, decimal Base, decimal DiscountPercent);

internal sealed record RawRevision(string Id, string Kind, string Title, string Text, RawFigures? Figures);

internal sealed record RawPerson(string Id, string Name, string Address, string Zone);

internal sealed record RawActivity(
    string Id,
    string Action,
    string Actor,
    DateTimeOffset At,
    IReadOnlyList<string> To,
    string? Channel,
    string? Uses,
    string? Creates,
    string? Attaches,
    string? ReplyTo,
    string? Subject,
    string? Body,
    string? BodyWithoutAttachment);

internal sealed record RawRoutineTemplate(string Id, string Channel, string? Subject, string Body);

/// <summary>One authored Raw Matter. Content rules are checked offline in tests/conformance.</summary>
internal sealed record RawMatter(
    string Id,
    int Revision,
    string Language,
    IReadOnlyList<RawPerson> People,
    IReadOnlyDictionary<string, RawRevision> Revisions,
    IReadOnlyList<RawActivity> Activities,
    IReadOnlyList<RawRoutineTemplate> Routine,
    IReadOnlyList<string> Placement)
{
    private static readonly string[] FirstNames =
    [
        "Ada", "Ben", "Cara", "Dev", "Elin", "Finn", "Gita", "Hugo", "Ines", "Jonas", "Kira", "Luis", "Mira", "Noor", "Otto",
        "Pia", "Ravi", "Sara", "Teo", "Uma", "Vera", "Wim", "Xia", "Yara", "Zane", "Anil", "Bea", "Cem", "Dina", "Emil",
        "Faye", "Goran", "Hana", "Ivo", "Juno", "Kofi", "Lea", "Marek", "Nia", "Oren",
    ];

    private static readonly string[] LastNames =
    [
        "Abbott", "Barros", "Castell", "Dunmore", "Eklund", "Farrow", "Grieve", "Hollis", "Ibarra", "Jansen", "Kovac",
        "Lindgren", "Moreau", "Novak", "Okafor", "Petrov", "Quist", "Rahman", "Santos", "Tanaka", "Ulrich", "Vasquez",
        "Walsh", "Yilmaz", "Zielinski",
    ];

    /// <summary>The person behind a Custodian Root. Roots beyond the authored cast get a fixed, distinct name.</summary>
    internal RawPerson Person(int owner)
    {
        if (owner <= People.Count)
        {
            return People[owner - 1];
        }

        int extra = owner - People.Count - 1;
        string first = FirstNames[extra % FirstNames.Length];
        string last = LastNames[extra / FirstNames.Length % LastNames.Length];
        return new RawPerson(
            FormattableString.Invariant($"custodian-{owner}"),
            $"{first} {last}",
            FormattableString.Invariant($"{first}.{last}.{owner}@halvard.example").ToLowerInvariant(),
            People[(owner - 1) % People.Count].Zone);
    }

    internal static RawMatter Load(string matterId)
    {
        using var stream = typeof(RawMatter).Assembly.GetManifestResourceStream($"raw-matters/{matterId}.json")
            ?? throw new ArgumentException($"Unknown Raw Matter '{matterId}'.", nameof(matterId));
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;

        static string Text(JsonElement element, string name) => element.GetProperty(name).GetString()!;
        static string? Optional(JsonElement element, string name)
            => element.TryGetProperty(name, out var value) ? value.GetString() : null;
        static IReadOnlyList<string> Strings(JsonElement element)
            => [.. element.EnumerateArray().Select(item => item.GetString()!)];

        var documents = root.GetProperty("documents").EnumerateArray()
            .ToDictionary(item => Text(item, "id"), item => (Kind: Text(item, "kind"), Title: Text(item, "title")), StringComparer.Ordinal);
        return new RawMatter(
            Text(root, "matterId"),
            root.GetProperty("revision").GetInt32(),
            Text(root, "language"),
            [.. root.GetProperty("people").EnumerateArray().Select(item => new RawPerson(Text(item, "id"), Text(item, "name"), Text(item, "address"), Text(item, "zone")))],
            root.GetProperty("revisions").EnumerateArray().ToDictionary(
                item => Text(item, "id"),
                item => new RawRevision(
                    Text(item, "id"),
                    documents[Text(item, "document")].Kind,
                    documents[Text(item, "document")].Title,
                    Text(item, "text"),
                    item.TryGetProperty("figures", out var figures)
                        ? new RawFigures(Text(figures, "currency"), figures.GetProperty("base").GetDecimal(), figures.GetProperty("discountPercent").GetDecimal())
                        : null),
                StringComparer.Ordinal),
            [.. root.GetProperty("activities").EnumerateArray().Select(item => new RawActivity(
                Text(item, "id"),
                Text(item, "action"),
                Text(item, "actor"),
                item.GetProperty("at").GetDateTimeOffset(),
                item.TryGetProperty("to", out var to) ? Strings(to) : [],
                Optional(item, "channel"),
                Optional(item, "uses"),
                Optional(item, "creates"),
                Optional(item, "attaches"),
                Optional(item, "replyTo"),
                Optional(item, "subject"),
                Optional(item, "body"),
                Optional(item, "bodyWithoutAttachment")))],
            [.. root.GetProperty("routine").EnumerateArray().Select(item => new RawRoutineTemplate(
                Text(item, "id"), Text(item, "channel"), Optional(item, "subject"), Text(item, "body")))],
            Strings(root.GetProperty("placement")));
    }
}
