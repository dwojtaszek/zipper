using System.IO.Compression;
using System.Text;

namespace Zipper.RawCollections;

/// <summary>One Loose File. <paramref name="Path"/> is relative to its Custodian Root, with '/' separators.</summary>
internal sealed record RawZipItem(string Root, string Path, DateTimeOffset Modified, ReadOnlyMemory<byte> Content);

/// <summary>
/// The Raw Collection ZIP (#1841): Custodian Roots only, safe names, event times, and no file at the
/// destination until the whole archive is written.
/// </summary>
internal static class RawZipPackager
{
    private const int MaxSegment = 120;

    // Linux file systems hold 255 bytes per name; the rest is room for a number.
    private const int MaxSegmentBytes = 240;
    private const uint DirectoryAttributes = 0x41ED0010;

    private static readonly DateTimeOffset Earliest = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Latest = new(2038, 1, 19, 3, 14, 8, TimeSpan.Zero);

    /// <param name="roots">Every Custodian Root, including those that stay empty.</param>
    /// <param name="items">Enumerated once and in order, so only one payload is held at a time.</param>
    /// <returns>The number of Loose Files. Directory entries are not counted.</returns>
    internal static long Write(
        string destination,
        IReadOnlyList<string> roots,
        DateTimeOffset rootTime,
        IEnumerable<RawZipItem> items,
        ZipEntryCompression compression,
        CancellationToken cancellationToken,
        long? expectedFiles = null,
        Func<Func<long>, long>? publish = null)
    {
        // One set of used names per root keeps collision checks small and roots independent.
        var folders = new Dictionary<string, (string Name, HashSet<string> Used, Dictionary<string, int> Next)>(StringComparer.Ordinal);
        var rootNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots)
        {
            string name = Segment(root);
            if (!rootNames.Add(name))
            {
                throw new InvalidOperationException($"Two Custodians would share the root '{name}'.");
            }

            folders.Add(root, (name, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)));
        }

        if (File.Exists(destination))
        {
            throw new IOException($"'{destination}' already exists.");
        }

        string staging = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string? validated = publish is null ? null : PathValidator.ResolveRealPath(destination);
        long count = 0;
        bool staged = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                staged = true;
                using var zip = new FastZipWriter(stream, leaveOpen: true);
                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (root, used, next) = folders[item.Root];
                    string path = Unique(used, next, [.. item.Path.Split('/', '\\').Select(Segment)]);
                    Add(zip, $"{root}/{path}", item.Content.Span, item.Modified, compression, attributes: 0);
                    count++;
                }

                foreach (var (root, used, _) in roots.Select(root => folders[root]))
                {
                    if (used.Count == 0)
                    {
                        Add(zip, root + "/", [], rootTime, CompressionLevel.NoCompression, DirectoryAttributes);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (expectedFiles.HasValue && count != expectedFiles.Value)
            {
                throw new InvalidOperationException($"Expected {expectedFiles} Loose Files, staged {count}.");
            }

            long Commit()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (publish is not null)
                {
                    RawCollectionCliWorkflow.CheckDestination(destination, validated);
                }

                File.Move(staging, destination, overwrite: false);
                staged = false;
                return count;
            }

            return publish is null ? Commit() : publish(Commit);
        }
        finally
        {
            if (staged)
            {
                File.Delete(staging);
            }
        }
    }

    /// <summary>One portable path segment. Names arrive in NFC: this build cannot normalize at run time.</summary>
    internal static string Segment(string value)
    {
        var safe = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            bool unsafeRune = Rune.IsControl(rune) || (rune.IsBmp && "/\\:*?\"<>|".Contains((char)rune.Value, StringComparison.Ordinal));
            safe.Append(unsafeRune ? "_" : rune.ToString());
        }

        string name = safe.ToString().TrimEnd('.', ' ');
        if (name.Length == 0)
        {
            return "_";
        }

        string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is (>= '1' and <= '9') or '¹' or '²' or '³'))
        {
            name = "_" + name;
        }

        return Shorten(name, string.Empty);
    }

    // The suffix goes before the extension, which stays readable.
    private static string Shorten(string name, string suffix)
    {
        string extension = System.IO.Path.GetExtension(name);
        extension = extension.Length is > 1 and <= 16 ? extension : string.Empty;
        string stem = name[..^extension.Length];
        int keep = Math.Min(stem.Length, MaxSegment - extension.Length - suffix.Length);
        while (keep > 1 && Encoding.UTF8.GetByteCount(stem.AsSpan(0, keep)) + Encoding.UTF8.GetByteCount(extension) + suffix.Length > MaxSegmentBytes)
        {
            keep--;
        }

        if (keep < stem.Length && char.IsHighSurrogate(stem[keep - 1]))
        {
            keep--;
        }

        return stem[..keep].TrimEnd('.', ' ') + suffix + extension;
    }

    // A name is taken by a file or by a folder, whatever its letter case.
    private static string Unique(HashSet<string> used, Dictionary<string, int> next, string[] segments)
    {
        // A folder may not share its name with a file, or the archive cannot be extracted.
        string folder = string.Empty;
        foreach (string segment in segments[..^1])
        {
            string name = segment;
            for (int copy = 2; used.Contains(folder + name); copy++)
            {
                name = Shorten(segment, FormattableString.Invariant($" ({copy})"));
            }

            folder += name + "/";
            used.Add(folder);
        }

        string wanted = folder + segments[^1];
        string path = wanted;
        // Continuing from the last number keeps a million equal names linear.
        int number = next.GetValueOrDefault(wanted, 2);
        while (used.Contains(path + "/") || !used.Add(path))
        {
            path = folder + Shorten(segments[^1], FormattableString.Invariant($" ({number++})"));
        }

        next[wanted] = number;
        return path;
    }

    private static void Add(FastZipWriter zip, string name, ReadOnlySpan<byte> content, DateTimeOffset modified, ZipEntryCompression compression, uint attributes)
    {
        if (modified < Earliest || modified >= Latest)
        {
            throw new InvalidOperationException(FormattableString.Invariant($"'{name}' has a time that a ZIP cannot hold: {modified:O}."));
        }

        var payload = PrecompressedZipPayload.Compress(content, compression);
        try
        {
            zip.WritePrecompressedEntry(name, in payload, modified.UtcDateTime, new ZipEntryMetadata(attributes, (int)modified.ToUnixTimeSeconds()));
        }
        finally
        {
            payload.Owner?.Dispose();
        }
    }
}
