using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Zipper.RawCollections;

/// <summary>Primary and embedded secondary language of one Loose File.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RawTongue(string Primary, string? Secondary);

/// <summary>
/// Gives every Loose File one primary language with exact quotas (#1849). Files that share evidence share a
/// language, so that copies of one item stay identical.
/// </summary>
internal sealed class RawLanguagePlan
{
    // The vendored font has no glyphs or shaping for these, so a PDF cannot hold them yet.
    internal static readonly string[] NotInPdf = ["zh-Hans", "zh-Hant", "ja", "ko", "th", "hi", "bn", "ta"];

    private readonly Dictionary<(int Owner, string Type, int File), RawTongue> _files;

    private RawLanguagePlan(RawStory story, Dictionary<(int, string, int), RawTongue> files)
    {
        Story = story;
        _files = files;
    }

    /// <summary>The story without evidence that no language quota could hold together.</summary>
    internal RawStory Story { get; }

    internal RawTongue Of(RawSlot slot) => _files[(slot.Owner, slot.Type, slot.File)];

    /// <summary>
    /// One tag per Loose File in owner order. Equal tags are adjacent, which gives custodians regional
    /// affinity while the counts stay exact.
    /// </summary>
    internal static string[] Slots(IReadOnlyDictionary<string, int> languages, long seed)
        => [.. languages
            .OrderBy(share => RawKey.Of(FormattableString.Invariant($"raw-language|{seed}|{share.Key}")))
            .SelectMany(share => Enumerable.Repeat(share.Key, share.Value))];

    internal static bool TryCreate(
        RawCollectionRequest request,
        RawStory story,
        [NotNullWhen(true)] out RawLanguagePlan? plan,
        [NotNullWhen(false)] out string? error)
    {
        plan = null;
        var used = request.Languages.Where(share => share.Value > 0).Select(share => share.Key).Order(StringComparer.Ordinal).ToList();
        var missing = used.Where(tag => !RawMatter.HasLanguage(request.Matter.Id, tag)).ToList();
        if (missing.Count > 0)
        {
            error = $"There is no content for {string.Join(", ", missing)} yet. Use --explain-request to see the language plan.";
            return false;
        }

        var files = new List<(int Owner, string Type, int File)>();
        for (int owner = 1; owner <= request.Owners.Count; owner++)
        {
            foreach (var (type, count) in request.Owners[owner - 1].OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                files.AddRange(Enumerable.Range(0, count).Select(file => (owner, type, file)));
            }
        }

        var slots = Slots(request.Languages, request.Seed);
        var preferred = files.Select((file, i) => (file, slots[i])).ToDictionary(pair => pair.file, pair => pair.Item2);
        var remaining = used.ToDictionary(tag => tag, tag => request.Languages[tag], StringComparer.Ordinal);
        var primary = new Dictionary<(int, string, int), string>();
        var groups = new List<List<(int Owner, string Type, int File)>>();
        var omitted = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (members, items) in Linked(request, story).OrderByDescending(group => group.Files.Count))
        {
            var wish = members.GroupBy(file => preferred[file], StringComparer.Ordinal)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .First().Key;
            var tag = remaining[wish] >= members.Count ? wish
                : used.Where(t => remaining[t] >= members.Count).OrderByDescending(t => remaining[t]).FirstOrDefault();
            if (tag is null)
            {
                omitted.UnionWith(items);
                continue;
            }

            remaining[tag] -= members.Count;
            members.ForEach(file => primary.Add(file, tag));
            groups.Add(members);
        }

        var rest = files.Where(file => !primary.ContainsKey(file)).ToList();
        foreach (var file in rest.Where(file => remaining[preferred[file]] > 0))
        {
            primary.Add(file, preferred[file]);
            remaining[preferred[file]]--;
        }

        var left = new Queue<string>(used.SelectMany(tag => Enumerable.Repeat(tag, remaining[tag])));
        foreach (var file in rest.Where(file => !primary.ContainsKey(file)))
        {
            primary.Add(file, left.Dequeue());
        }

        // Single files first: they reach any exact target that linked evidence would overshoot.
        var secondary = new Dictionary<(int, string, int), string>();
        int wanted = request.MixedFiles;
        ulong Key((int Owner, string Type, int File) file, string purpose) => RawKey.Of(
            FormattableString.Invariant($"{purpose}|{request.Seed}|{file.Owner}|{file.Type}|{file.File}"));
        var units = rest.OrderBy(file => Key(file, "raw-mixed")).Select(file => new List<(int Owner, string Type, int File)> { file })
            .Concat(groups.OrderBy(group => Key(group[0], "raw-mixed")));
        foreach (var unit in units)
        {
            if (unit.Count > wanted)
            {
                continue;
            }

            var others = used.Where(tag => !string.Equals(tag, primary[unit[0]], StringComparison.Ordinal)).ToList();
            var second = others[(int)(Key(unit[0], "raw-second") % (ulong)others.Count)];
            unit.ForEach(file => secondary.Add(file, second));
            wanted -= unit.Count;
        }

        if (wanted > 0)
        {
            error = FormattableString.Invariant(
                $"--mixed-language-rate asks for {request.MixedFiles} files, but linked evidence leaves {wanted} that cannot be mixed exactly.");
            return false;
        }

        var tongues = files.ToDictionary(file => file, file => new RawTongue(primary[file], secondary.GetValueOrDefault(file)));
        var unshaped = tongues.Where(pair => string.Equals(pair.Key.Type, "pdf", StringComparison.Ordinal))
            .SelectMany(pair => new[] { pair.Value.Primary, pair.Value.Secondary })
            .Where(tag => NotInPdf.Contains(tag, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unshaped.Count > 0)
        {
            error = $"PDF cannot render {string.Join(", ", unshaped.Order(StringComparer.Ordinal))} yet. Remove pdf from --types for this language mix.";
            return false;
        }

        plan = new RawLanguagePlan(story.Without(omitted), tongues);
        error = null;
        return true;
    }

    /// <summary>Files that hold copies, replies or enclosures of each other, with the items they hold.</summary>
    private static List<(List<(int Owner, string Type, int File)> Files, List<string> Items)> Linked(
        RawCollectionRequest request, RawStory story)
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Find(string node) => parent.TryGetValue(node, out var up) ? parent[node] = Find(up) : node;
        void Join(string a, string b)
        {
            var (left, right) = (Find(a), Find(b));
            if (!string.Equals(left, right, StringComparison.Ordinal))
            {
                parent[left] = right;
            }
        }

        foreach (var placement in story.Placements)
        {
            var slot = placement.Slot;
            Join(placement.Item, FormattableString.Invariant($"file {slot.Owner} {slot.Type} {slot.File}"));
        }

        foreach (var activity in request.Matter.Activities)
        {
            if (activity.ReplyTo is { } reply)
            {
                Join(activity.Id, reply);
            }

            if (activity.Attaches is { } revision && request.AttachmentRate > 0)
            {
                Join(activity.Id, revision);
            }
        }

        return [.. story.Placements
            .GroupBy(placement => Find(placement.Item), StringComparer.Ordinal)
            .Select(group => (
                group.Select(p => (p.Slot.Owner, p.Slot.Type, p.Slot.File)).Distinct().ToList(),
                group.Select(p => p.Item).Distinct(StringComparer.Ordinal).ToList()))];
    }
}
