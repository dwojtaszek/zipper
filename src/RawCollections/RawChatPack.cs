using System.Text.Json;

namespace Zipper.RawCollections;

/// <summary>Chat wording that no matter owns: assistant exchanges and message furniture (#1840).</summary>
internal sealed record RawChatPack(
    string Assistant,
    string File,
    string FileText,
    IReadOnlyList<string> General,
    IReadOnlyList<string> Document,
    IReadOnlyList<string> Openers,
    IReadOnlyList<string> Replies,
    IReadOnlyList<(string Subject, string Body)> Mail)
{
    internal static RawChatPack Load(string language)
    {
        using var stream = typeof(RawChatPack).Assembly.GetManifestResourceStream($"raw-packs/chat.{language}.json")
            ?? throw new InvalidOperationException($"There is no '{language}' chat text.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        string Text(string name) => root.GetProperty(name).GetString()!;
        IReadOnlyList<string> Lines(string name) => [.. root.GetProperty(name).EnumerateArray().Select(item => item.GetString()!)];
        return new RawChatPack(
            Text("assistant"), Text("file"), Text("fileText"), Lines("general"), Lines("document"), Lines("openers"), Lines("replies"),
            [.. root.GetProperty("mail").EnumerateArray().Select(item => (item.GetProperty("subject").GetString()!, item.GetProperty("body").GetString()!))]);
    }
}
