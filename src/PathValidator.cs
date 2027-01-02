
using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Zipper;

/// <summary>
/// Provides secure path validation to prevent directory traversal attacks.
/// </summary>
public static class PathValidator
{
    /// <summary>
    /// Validates and creates a secure DirectoryInfo, preventing path traversal attacks outside a base directory.
    /// The returned path is the contained projection of the input. Callers that open a file or
    /// traverse a path must use <see cref="ResolvePathDetails"/> and reject
    /// <c>IsUsable == false</c>; this guard's contract is containment, so a destination
    /// directory that does not exist yet still resolves.
    /// </summary>
    /// <param name="path">The path to validate and create DirectoryInfo from.</param>
    /// <param name="baseDirectory">The allowed base directory. When null, no containment check is applied.</param>
    /// <returns>Validated DirectoryInfo if safe, null if path is invalid.</returns>
    public static DirectoryInfo? ResolveSecurePath(string? path, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.Error.WriteLine("Error: Output path cannot be null or empty.");
            return null;
        }

        try
        {
            // Let the OS resolve the full canonical path, resolving any ".." or "." components
            string fullPath = GetRealPath(path).Path;
            if (string.IsNullOrEmpty(fullPath))
            {
                Console.Error.WriteLine("Error: Output path could not be resolved.");
                return null;
            }

            if (baseDirectory is not null)
            {
                // Determine the base directory to restrict access to
                string restrictToBase = GetRealPath(baseDirectory).Path;
                if (string.IsNullOrEmpty(restrictToBase))
                {
                    Console.Error.WriteLine("Error: Base directory could not be resolved.");
                    return null;
                }

                if (!IsContainedByBase(fullPath, restrictToBase))
                {
                    Console.Error.WriteLine($"Error: Path traversal detected. Destination '{fullPath}' is outside the allowed base directory.");
                    return null;
                }
            }

            // Create and return the DirectoryInfo (Path.GetFullPath inherently prevents directory traversal
            // outside of the resolved canonical root, returning a valid, normalized absolute path).
            return new DirectoryInfo(fullPath);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: Invalid path format. {ex.Message}");
            return null;
        }
        catch (PathTooLongException ex)
        {
            Console.Error.WriteLine($"Error: Path too long. {ex.Message}");
            return null;
        }
        catch (NotSupportedException ex)
        {
            Console.Error.WriteLine($"Error: Path format not supported. {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: Unable to validate path. {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Validates if a path is safe (without creating DirectoryInfo or writing to console).
    /// </summary>
    /// <param name="path">The path to validate.</param>
    /// <param name="baseDirectory">The allowed base directory. When null, every resolvable path is considered safe.</param>
    /// <returns>True if path is safe, false otherwise.</returns>
    public static bool IsPathSafe(string path, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string fullPath = GetRealPath(path).Path;
            if (string.IsNullOrEmpty(fullPath))
            {
                return false;
            }

            if (baseDirectory is not null)
            {
                string restrictToBase = GetRealPath(baseDirectory).Path;
                if (string.IsNullOrEmpty(restrictToBase))
                {
                    return false;
                }

                return IsContainedByBase(fullPath, restrictToBase);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Caches stable ancestor directory lookups for one validation run. Parent listings
    /// share one entry budget; oversized parents keep only the names references request.
    /// Final file components and reparse targets are never cached, so a link named by
    /// two references is resolved again for each reference.
    /// </summary>
    internal sealed class PathCasingCache
    {
        internal Dictionary<string, string> ComponentPaths { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, ParentIndex> ParentIndexes { get; } = new(StringComparer.Ordinal);
        internal LinkedList<string> ParentIndexRecency { get; } = new();
        internal int CachedParentEntryCount { get; set; }
        internal Dictionary<string, string?> EntryNames { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> FinalPaths { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, (string Path, bool IsUsable)> DirectoryPrefixes { get; } = new(StringComparer.Ordinal);
        internal Queue<string> DirectoryPrefixOrder { get; } = new();
        internal Dictionary<string, (string Path, bool IsUsable)> StableParentDirectories { get; } = new(StringComparer.Ordinal);
        internal Queue<string> StableParentOrder { get; } = new();

        // Parents too large to cache a full listing. A distinct lookup streams the
        // parent for the requested name instead of indexing it.
        internal Dictionary<string, bool> OversizedParents { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Indexes one parent listing for exact, normalization-preserving, and case-folded
    /// lookups. An ambiguous case-folded name is not evidence of directory identity.
    /// Canonical-equivalent aliases only resolve here when the runtime provides Unicode
    /// normalization; realpath is the primary macOS canonicalizer.
    /// </summary>
    internal sealed class ParentIndex
    {
        internal ParentIndex(string[] entries)
        {
            EntryCount = entries.Length;
            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                ByName[name] = entry;

                var normalized = OperatingSystem.IsMacOS()
                    ? name.Normalize(System.Text.NormalizationForm.FormC)
                    : name;
                if (OperatingSystem.IsMacOS())
                {
                    NormalizedNames.TryAdd(normalized, entry);
                }

                if (!FoldedNames.TryAdd(normalized, entry))
                {
                    AmbiguousFoldedNames.Add(normalized);
                }
            }
        }

        internal int EntryCount { get; }
        internal Dictionary<string, string> ByName { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> NormalizedNames { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> FoldedNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal HashSet<string> AmbiguousFoldedNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal string? Find(string name)
        {
            if (ByName.TryGetValue(name, out var exact))
            {
                return exact;
            }

            var normalized = OperatingSystem.IsMacOS()
                ? name.Normalize(System.Text.NormalizationForm.FormC)
                : name;
            if (OperatingSystem.IsMacOS()
                && NormalizedNames.TryGetValue(normalized, out var normalizationMatch))
            {
                return normalizationMatch;
            }

            return AmbiguousFoldedNames.Contains(normalized)
                ? null
                : FoldedNames.GetValueOrDefault(normalized);
        }
    }

    /// <summary>
    /// Whether a candidate path is the root itself, below it, or outside it.
    /// </summary>
    internal enum DirectoryRelation
    {
        Same,
        Descendant,
        Outside,
    }

    /// <summary>
    /// Classifies <paramref name="candidate"/> against <paramref name="root"/> using one
    /// canonical comparison. Both inputs must be fully qualified: a relative spelling
    /// would silently depend on the process working directory. Existing components are
    /// compared by filesystem casing on platforms and volumes that can resolve case
    /// aliases, so a sibling is not mistaken for an alias.
    /// </summary>
    internal static DirectoryRelation ClassifyDirectoryRelation(
        string root,
        string candidate,
        PathCasingCache? casingCache = null)
    {
        if (string.IsNullOrWhiteSpace(root)
            || string.IsNullOrWhiteSpace(candidate)
            || !Path.IsPathFullyQualified(root)
            || !Path.IsPathFullyQualified(candidate))
        {
            return DirectoryRelation.Outside;
        }

        var compareFilesystemCasing = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        var comparison = compareFilesystemCasing
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (compareFilesystemCasing)
        {
            if (OperatingSystem.IsWindows())
            {
                // A final path is independent of the parent listing and maps a volume
                // device spelling to the volume's DOS spelling when one exists.
                root = TryResolveWindowsCanonicalPath(root, casingCache) ?? root;
                candidate = TryResolveWindowsCanonicalPath(candidate) ?? candidate;
            }

            var rootCase = CanonicalizeExistingCase(root, casingCache);
            var candidateCase = CanonicalizeExistingCase(candidate, casingCache);
            root = WithoutExtendedPrefix(rootCase);
            candidate = WithoutExtendedPrefix(candidateCase);

            // UNC server and share names are case-insensitive and sit above the path
            // root, so canonicalization cannot rewrite them. Compare the roots
            // case-insensitively, then use the root spelling for the ordinal tail.
            var rootPath = Path.GetPathRoot(root) ?? string.Empty;
            var candidatePath = Path.GetPathRoot(candidate) ?? string.Empty;
            if (!string.Equals(rootPath, candidatePath, StringComparison.OrdinalIgnoreCase))
            {
                return DirectoryRelation.Outside;
            }
            candidate = rootPath + candidate[candidatePath.Length..];

            comparison = StringComparison.Ordinal;
        }

        var relation = ClassifyTrimmed(root, candidate, comparison);

        // ext4 can enable case folding for one directory without changing the rest
        // of the volume. The kernel then resolves an alias spelling to the stored
        // directory, so the resolver keeps the alias. Adopt the stored spelling
        // only after the ordinal fast path fails; a folded name that matches two
        // distinct case-sensitive siblings stays unmatched and outside the root.
        if (relation != DirectoryRelation.Outside || !OperatingSystem.IsLinux())
        {
            return relation;
        }

        return ClassifyLinuxCaseAlias(root, candidate);
    }

    // Canonicalizes the candidate's root prefix alone: directories below the root
    // never change containment.
    private static DirectoryRelation ClassifyLinuxCaseAlias(
        string root,
        string candidate)
    {
        root = Path.GetFullPath(root);
        candidate = Path.GetFullPath(candidate);

        // The alias lookup matches a stored component by ordinal-ignore-case
        // equality only, so canonicalization can rewrite casing but never move a
        // component across a separator. A path outside that shape cannot become
        // contained, so reject it before the walks enumerate parents.
        if (ClassifyTrimmed(root, candidate, StringComparison.OrdinalIgnoreCase)
            == DirectoryRelation.Outside)
        {
            return DirectoryRelation.Outside;
        }

        // Only the candidate's root prefix decides containment; directories below
        // the root never change it. Canonicalize that prefix alone so a wide
        // Production Set does not pay one listing scan per child directory. Both
        // walks share the prefix, so one parent listing serves both.
        // This classification must prove identity from the current listing: a cached
        // folded name can predate a case-distinct sibling, which would make that
        // sibling look like the root. The shared cache is not used here for that
        // reason, so each fallback classification lists the root prefix again; the
        // ordinal comparison keeps the fallback off the common path.
        var fallbackCache = new PathCasingCache();
        var canonicalRoot = CanonicalizeExistingCase(root, fallbackCache);
        var rootComponentCount = ComponentCount(canonicalRoot);
        var candidatePrefix = TruncateToComponentCount(candidate, rootComponentCount);
        if (candidatePrefix is null)
        {
            return DirectoryRelation.Outside;
        }

        var canonicalPrefix = CanonicalizeExistingCase(candidatePrefix, fallbackCache);
        if (ClassifyTrimmed(canonicalRoot, canonicalPrefix, StringComparison.Ordinal)
            != DirectoryRelation.Same)
        {
            return DirectoryRelation.Outside;
        }

        return ComponentCount(candidate) == rootComponentCount
            ? DirectoryRelation.Same
            : DirectoryRelation.Descendant;
    }

    private static int ComponentCount(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        return path[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries).Length;
    }

    // Returns the path truncated to its first count components, or null when it
    // has fewer.
    private static string? TruncateToComponentCount(string path, int count)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        var components = path[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (components.Length < count)
        {
            return null;
        }

        return Path.Combine(
            root,
            string.Join(Path.DirectorySeparatorChar, components[..count]));
    }

    private static DirectoryRelation ClassifyTrimmed(
        string root,
        string candidate,
        StringComparison comparison)
    {
        var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var trimmedCandidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(trimmedCandidate, trimmedRoot, comparison))
        {
            return DirectoryRelation.Same;
        }

        return trimmedCandidate.StartsWith(
            trimmedRoot + Path.DirectorySeparatorChar,
            comparison)
            ? DirectoryRelation.Descendant
            : DirectoryRelation.Outside;
    }

    /// <summary>
    /// Returns true when <paramref name="candidate"/> is below <paramref name="root"/>.
    /// The root itself is not below the root, even when spelled with a trailing separator.
    /// </summary>
    internal static bool IsContainedInDirectory(
        string root,
        string candidate,
        PathCasingCache? casingCache = null) =>
        ClassifyDirectoryRelation(root, candidate, casingCache) == DirectoryRelation.Descendant;

    internal static string CanonicalizeExistingCase(string path, PathCasingCache? casingCache)
    {
        var fullPath = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()
            && fullPath.Length >= 2
            && char.IsAsciiLetter(fullPath[0])
            && fullPath[1] == ':')
        {
            // Windows may preserve either drive-letter casing for the same volume.
            fullPath = char.ToUpperInvariant(fullPath[0]) + fullPath[1..];
        }

        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        var current = root;
        var components = fullPath[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var component in components)
        {
            var candidate = Path.Combine(current, component);
            if (!Directory.Exists(candidate))
            {
                // The deepest existing ancestor still resolves volume aliases such as
                // substituted drives; map it before appending the missing suffix.
                current = TryResolveWindowsCanonicalPath(current, casingCache) ?? current;
                current = Path.Combine(current, component);
                continue;
            }

            var cacheKey = current + "\0" + component;
            if (casingCache is not null
                && casingCache.ComponentPaths.TryGetValue(cacheKey, out var cached))
            {
                current = cached;
                continue;
            }

            current = TryResolveWindowsCanonicalPath(candidate, casingCache)
                ?? TryResolveMacOsCanonicalPath(candidate)
                ?? FindActualEntry(current, component, casingCache)
                ?? candidate;
            if (casingCache is not null)
            {
                CacheCasingEntry(casingCache.ComponentPaths, cacheKey, current);
            }
        }

        return current;
    }

    // Casing lookups are per-path, so a large Production Set with many distinct
    // directories would grow these dictionaries without limit. Cleared wholesale
    // when full; a cleared hint is recomputed on the next lookup.
    internal static void CacheCasingEntry<T>(Dictionary<string, T> entries, string key, T value)
    {
        if (entries.Count >= MaxCachedCasingEntries)
        {
            entries.Clear();
        }
        entries[key] = value;
    }

    // A parent can be searchable but not listable, so the alias index cannot see the
    // stored spelling. Darwin's realpath reads the real name without a directory listing.
    private static string? TryResolveMacOsCanonicalPath(string path)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal(4096);
        try
        {
            return MacOsRealPath(path, buffer) == IntPtr.Zero
                ? null
                : Marshal.PtrToStringUTF8(buffer);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // A parent can be searchable but not listable on Windows too. The final path
    // reads the stored spelling from a handle without enumerating the parent.
    private static string? TryResolveWindowsCanonicalPath(string path, PathCasingCache? casingCache = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (casingCache is not null && casingCache.FinalPaths.TryGetValue(path, out var cached))
        {
            return cached;
        }

        using var handle = CreateFileW(
            ToExtendedWindowsPath(path),
            desiredAccess: 0,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        // A final path is independent of the parent listing and maps a volume
        // device spelling to the volume's DOS spelling when one exists. A volume
        // mounted only as a folder has no DOS name, so retry with its GUID.
        var finalPath = GetWindowsFinalPath(handle, FileNameNormalized)
            ?? GetWindowsFinalPath(handle, VolumeNameGuid);
        if (finalPath is null)
        {
            return null;
        }

        finalPath = NormalizeWindowsFinalPath(finalPath);
        if (casingCache is not null && Directory.Exists(path))
        {
            CacheCasingEntry(casingCache.FinalPaths, path, finalPath);
        }

        return finalPath;
    }

    internal static string? OpenFilePath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            return GetWindowsFinalPath(handle, FileNameNormalized);
        }

        if (OperatingSystem.IsMacOS())
        {
            const int GetPath = 50;
            byte[] buffer = new byte[1024];
            // Darwin arm64 passes variadic arguments on the stack, after eight argument registers.
            int result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? MacArmFileControl(handle, GetPath, 0, 0, 0, 0, 0, 0, buffer)
                : MacFileControl(handle, GetPath, buffer);
            return result == 0
                ? System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0')
                : null;
        }

        return OperatingSystem.IsLinux() ? new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget : null;
    }

    private static string? GetWindowsFinalPath(SafeFileHandle handle, uint flags)
    {
        var buffer = ArrayPool<char>.Shared.Rent(InitialWindowsFinalPathLength);
        try
        {
            var length = GetFinalPathNameByHandleW(
                handle,
                buffer,
                (uint)buffer.Length,
                flags);
            if (length > buffer.Length && length <= MaxWindowsFinalPathLength)
            {
                var larger = ArrayPool<char>.Shared.Rent((int)length);
                ArrayPool<char>.Shared.Return(buffer);
                buffer = larger;
                length = GetFinalPathNameByHandleW(
                    handle,
                    buffer,
                    (uint)buffer.Length,
                    flags);
            }

            return length == 0 || length > buffer.Length
                ? null
                : new string(buffer, 0, (int)length);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    // Keep the extended prefix through filesystem lookups. DOS normalization trims
    // trailing periods, so stripping it here can make distinct directories compare
    // equal. ClassifyDirectoryRelation removes it only after canonicalization finishes.
    private static string NormalizeWindowsFinalPath(string finalPath) => finalPath;

    private static string? FindActualEntry(string parent, string name, PathCasingCache? casingCache)
    {
        var cacheKey = parent + "\0" + name;
        if (casingCache is not null && casingCache.EntryNames.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        string? found;
        try
        {
            if (casingCache is not null && casingCache.OversizedParents.ContainsKey(parent))
            {
                found = FindEntryInUnindexedParent(parent, name);
            }
            else if (TryGetParentIndex(parent, casingCache) is { } index)
            {
                found = index.Find(name);
            }
            else
            {
                found = FindEntryInUnindexedParent(parent, name);
            }
        }
        catch (Exception ex) when (ex is IOException
                                or UnauthorizedAccessException
                                or ArgumentException
                                or NotSupportedException)
        {
            return null;
        }

        if (casingCache is not null)
        {
            CacheCasingEntry(casingCache.EntryNames, cacheKey, found);
        }
        return found;
    }

    // A parent with more entries than the shared budget cannot cache its full index.
    // The pattern narrows the result to matching names, preserving the exact and
    // folded alias checks and the ambiguous-fold rejection. Enumeration still walks
    // the parent, so each distinct name costs one scan; EntryNames caches repeats.
    // Windows file names cannot contain wildcards, so the component is a literal
    // search pattern.
    internal static string? FindEntryByListing(string parent, string name)
    {
        var matches = Directory.EnumerateFileSystemEntries(parent, name, TargetedEntryLookup).ToArray();
        return new ParentIndex(matches).Find(name);
    }

    // A parent outside the shared entry budget uses a one-name lookup: Windows
    // narrows enumeration with a literal pattern, while Unix names may contain
    // wildcard characters and are matched while streaming.
    private static string? FindEntryInUnindexedParent(string parent, string name) =>
        OperatingSystem.IsWindows()
            ? FindEntryByListing(parent, name)
            : FindEntryByStreamingListing(parent, name);

    // The Unix lookup for parents too large to index. Streaming keeps memory
    // bounded while preserving the index's rules: exact spelling wins, a unique
    // folded alias resolves, and two distinct folded candidates stay unmatched.
    internal static string? FindEntryByStreamingListing(string parent, string name)
    {
        string? folded = null;
        var ambiguous = false;
        foreach (var entry in Directory.EnumerateFileSystemEntries(parent, "*", AllEntriesLookup))
        {
            var entryName = Path.GetFileName(entry);
            if (string.Equals(entryName, name, StringComparison.Ordinal))
            {
                return entry;
            }

            if (string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase))
            {
                ambiguous |= folded is not null;
                folded ??= entry;
            }
        }
        return ambiguous ? null : folded;
    }

    // Returns null when the parent exceeds the shared budget. The build stops at
    // the first entry over budget, so an oversized parent never materializes its
    // whole listing.
    internal static ParentIndex? TryGetParentIndex(string parent, PathCasingCache? casingCache)
    {
        if (casingCache is not null
            && casingCache.ParentIndexes.TryGetValue(parent, out var cachedIndex))
        {
            casingCache.ParentIndexRecency.Remove(parent);
            casingCache.ParentIndexRecency.AddLast(parent);
            return cachedIndex;
        }

        var entries = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(parent, "*", AllEntriesLookup))
        {
            entries.Add(entry);
            if (entries.Count > MaxCachedParentEntries)
            {
                if (casingCache is not null)
                {
                    CacheCasingEntry(casingCache.OversizedParents, parent, true);
                }
                return null;
            }
        }

        var index = new ParentIndex(entries.ToArray());
        if (casingCache is not null)
        {
            if (CacheParentIndex(casingCache, parent, index))
            {
                casingCache.OversizedParents.Remove(parent);
            }
            else if (index.EntryCount > 0)
            {
                CacheCasingEntry(casingCache.OversizedParents, parent, true);
            }
        }
        return index;
    }

    internal static bool CacheParentIndex(PathCasingCache cache, string parent, ParentIndex index)
    {
        // An index larger than the whole budget can never be cached. Reject it
        // before evicting, so one oversized parent does not discard every index
        // that could still be reused.
        if (index.EntryCount > MaxCachedParentEntries)
        {
            return false;
        }

        // An unlistable parent yields an empty index because AllEntriesLookup ignores
        // inaccessible listings. It charges no entry budget, so retaining it would let
        // distinct parents grow the index and recency maps without bound; each lookup
        // simply re-enumerates instead.
        if (index.EntryCount == 0)
        {
            return false;
        }

        while (cache.CachedParentEntryCount + index.EntryCount > MaxCachedParentEntries
               && cache.ParentIndexRecency.First is { } oldest)
        {
            cache.ParentIndexRecency.RemoveFirst();
            if (cache.ParentIndexes.Remove(oldest.Value, out var removed))
            {
                cache.CachedParentEntryCount -= removed.EntryCount;
            }
        }

        if (cache.CachedParentEntryCount + index.EntryCount > MaxCachedParentEntries)
        {
            return false;
        }

        cache.ParentIndexes[parent] = index;
        cache.ParentIndexRecency.AddLast(parent);
        cache.CachedParentEntryCount += index.EntryCount;
        return true;
    }

    // Native probes bypass .NET's long-path handling, so qualify UNC and drive paths
    // with the extended prefix before calling them.
    internal static string ToExtendedWindowsPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            // A local DOS device path names the same drive as its extended spelling.
            return path.Length >= 6 && char.IsAsciiLetter(path[4]) && path[5] == ':'
                ? @"\\?\" + path[4..]
                : path;
        }
        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    // Windows cannot read attributes for a share root itself; only a path inside the
    // share is inspectable. Recognize the share-root spelling so that a traversal
    // probe of its child decides searchability.
    internal static bool IsUncShareRoot(string path)
    {
        var spelling = path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            ? @"\\" + path[8..]
            : path;
        if (!spelling.StartsWith(@"\\", StringComparison.Ordinal)
            || spelling.StartsWith(@"\\?\", StringComparison.Ordinal)
            || spelling.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return false;
        }

        return spelling[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length == 2;
    }

    // The containment guard shares the classifier so an alias is accepted or rejected
    // by the same canonical comparison on every platform.
    private static bool IsContainedByBase(string path, string baseDirectory) =>
        ClassifyDirectoryRelation(baseDirectory, path) != DirectoryRelation.Outside;

    // Extended-length spellings ("\\?\C:\...") name the same directory as their DOS
    // spelling, so comparison strips the prefix. I/O keeps the caller's spelling.
    private static string WithoutExtendedPrefix(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + path[8..];
            }
            // A volume without a drive letter keeps its device root so two volume
            // spellings still compare as the same namespace.
            if (path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
            if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            {
                return path[4..];
            }
        }
        return path;
    }

    /// <summary>
    /// Resolves a path in filesystem order. IsUsable is false when a parent segment
    /// crosses a component that is not a traversable directory.
    /// </summary>
    internal static (string Path, bool IsUsable) ResolvePathDetails(
        string path,
        PathCasingCache? casingCache = null)
    {
        var details = ResolvePathDetailsWithExistence(path, casingCache);
        return (details.Path, details.IsUsable);
    }

    /// <summary>
    /// Resolves a path and reports whether its final component exists as a file. A
    /// directory returns false, matching the file probe callers need. The result comes
    /// from the same probe that resolved the final component, so callers that open a
    /// file need no second stat.
    /// </summary>
    internal static (string Path, bool IsUsable, bool FileExists) ResolvePathDetailsWithExistence(
        string path,
        PathCasingCache? casingCache = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (string.Empty, false, false);
        }

        try
        {
            return GetRealPath(path, casingCache);
        }
        catch
        {
            return (string.Empty, false, false);
        }
    }

    /// <summary>
    /// Returns the filesystem-order-resolved path, or null when it cannot be resolved.
    /// </summary>
    internal static string? ResolveRealPath(string path)
    {
        var details = ResolvePathDetails(path);
        return details.IsUsable ? details.Path : null;
    }

    // Platform pathname limits: Linux allows 40 symlink traversals, Windows 63, and
    // macOS 32. Matching each keeps readable chains usable and marks chains the
    // platform itself rejects as unusable.
    private static int MaxLinkExpansions
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return 63;
            }
            if (OperatingSystem.IsMacOS())
            {
                return 32;
            }
            return 40;
        }
    }

    // Bound the whole cache, not each parent: one large parent must not evict the
    // ability to reuse it for its many distinct references.
    internal const int MaxCachedParentEntries = 8192;
    internal const int MaxCachedDirectoryPrefixes = 8192;
    internal const int MaxCachedCasingEntries = 8192;

    private static readonly EnumerationOptions AllEntriesLookup = new()
    {
        MatchCasing = MatchCasing.CaseSensitive,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = (FileAttributes)0,
    };

    // One-name lookup for parents that cannot cache a full index. The pattern match
    // must follow the filesystem's case rules to recover a stored spelling.
    private static readonly EnumerationOptions TargetedEntryLookup = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = (FileAttributes)0,
    };

    private static (string Path, bool IsUsable, bool Exists) GetRealPath(
        string path,
        PathCasingCache? casingCache = null)
    {
        // .NET file APIs normalize "." and ".." lexically before they open a path,
        // on every platform. Match that normalization, then resolve links. Link
        // targets keep their spelling on Unix, where the kernel applies parent
        // segments after following the link.
        return ResolveAbsolutePathDetails(Path.GetFullPath(path), casingCache);
    }

    /// <summary>
    /// Resolves an already-qualified path. Production Set references arrive qualified,
    /// so validation avoids a second lexical normalization on every row.
    /// </summary>
    internal static (string Path, bool IsUsable, bool Exists) ResolveAbsolutePathDetails(
        string absolutePath,
        PathCasingCache? casingCache)
    {
        try
        {
            var budget = MaxLinkExpansions;
            return ResolvePathInFilesystemOrder(absolutePath, ref budget, casingCache);
        }
        catch
        {
            return (string.Empty, false, false);
        }
    }

    // Mutable position of the component walk, grouped so the per-component helpers
    // take one state slot instead of forwarding every piece separately.
    private struct PathWalkState
    {
        public PathWalkState(string root)
        {
            Current = root;
            LiteralPrefix = root;
            CacheKey = string.Empty;
            StablePrefix = true;
            Usable = true;
            Exists = false;
        }

        public string Current { get; set; }
        public string LiteralPrefix { get; set; }
        public string CacheKey { get; set; }
        public bool StablePrefix { get; set; }
        public bool Usable { get; set; }
        public bool Exists { get; set; }
    }

    private static (string Path, bool IsUsable, bool Exists) ResolvePathInFilesystemOrder(
        string path,
        ref int budget,
        PathCasingCache? casingCache)
    {
        var requiresDirectory = path.Length > 0 && IsDirectorySeparator(path[^1]);
        // Ancestor stability checked once per resolution: the prefix walk revisits the
        // same ancestors, and a second probe in one resolution adds no safety. The set
        // is per-resolution so a retarget between references is still observed.
        var verifiedAncestors = casingCache is null ? null : new HashSet<string>(StringComparer.Ordinal);
        if (TryResolveStableParent(
            path,
            requiresDirectory,
            ref budget,
            casingCache,
            verifiedAncestors,
            out var stableResult))
        {
            return stableResult;
        }

        var root = Path.GetPathRoot(path) ?? string.Empty;
        var components = path[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        var state = new PathWalkState(root);

        for (var i = 0; i < components.Length; i++)
        {
            var isFinal = i == components.Length - 1;
            if (TryUseCachedDirectoryPrefix(
                casingCache,
                isFinal,
                components[i],
                verifiedAncestors,
                ref state))
            {
                state.Exists = false;
                continue;
            }

            if (!ResolvePathComponent(
                casingCache,
                isFinal,
                components[i],
                ref budget,
                ref state))
            {
                return (string.Empty, false, false);
            }
        }

        if (requiresDirectory && !CanTraverseDirectory(state.Current))
        {
            // A directory-terminated spelling of a regular file is not a usable
            // directory and does not name an existing file either.
            state.Usable = false;
        }

        // An untraversable reference cannot reach the file its projection names,
        // so existence never survives unusability.
        return (state.Current, state.Usable, state.Usable && state.Exists);
    }

    private static bool TryResolveStableParent(
        string path,
        bool requiresDirectory,
        ref int budget,
        PathCasingCache? casingCache,
        HashSet<string>? verifiedAncestors,
        out (string Path, bool IsUsable, bool Exists) result)
    {
        result = default;
        if (casingCache is null || requiresDirectory)
        {
            return false;
        }

        var parent = Path.GetDirectoryName(path);
        var finalComponent = parent is null ? string.Empty : Path.GetFileName(path);
        if (parent is null
            || finalComponent.Length == 0
            || !casingCache.StableParentDirectories.TryGetValue(parent, out var cachedParent))
        {
            return false;
        }

        if (!HasStableAncestorChain(parent, verifiedAncestors))
        {
            verifiedAncestors?.Clear();
            InvalidateDirectoryCaches(casingCache);
            return false;
        }

        var (resolvedFinal, finalUsable, finalExists, _) = ResolveComponent(
            cachedParent.Path, finalComponent, ref budget, casingCache);
        var usable = cachedParent.IsUsable && finalUsable;
        result = resolvedFinal.Length == 0
            ? (string.Empty, false, false)
            : (resolvedFinal, usable, usable && finalExists);
        return true;
    }

    private static bool TryUseCachedDirectoryPrefix(
        PathCasingCache? casingCache,
        bool isFinal,
        string component,
        HashSet<string>? verifiedAncestors,
        ref PathWalkState state)
    {
        state.CacheKey = casingCache is not null && state.StablePrefix && !isFinal
            ? Path.Combine(state.LiteralPrefix, component)
            : string.Empty;
        if (state.CacheKey.Length == 0
            || !casingCache!.DirectoryPrefixes.TryGetValue(state.CacheKey, out var cached))
        {
            return false;
        }

        if (!HasStableAncestorChain(state.CacheKey, verifiedAncestors))
        {
            verifiedAncestors?.Clear();
            InvalidateDirectoryCaches(casingCache!);
            return false;
        }

        state.Current = cached.Path;
        state.Usable &= cached.IsUsable;
        state.LiteralPrefix = state.CacheKey;
        return true;
    }

    private static bool ResolvePathComponent(
        PathCasingCache? casingCache,
        bool isFinal,
        string component,
        ref int budget,
        ref PathWalkState state)
    {
        var (next, componentUsable, existsNow, cacheableDirectory) = ResolveComponent(
            state.Current, component, ref budget, casingCache);
        if (next.Length == 0)
        {
            return false;
        }

        state.LiteralPrefix = Path.Combine(state.LiteralPrefix, component);
        state.StablePrefix &= cacheableDirectory;
        state.Current = next;
        state.Usable &= componentUsable;
        state.Exists = existsNow;
        if (isFinal)
        {
            return true;
        }

        var traversable = IsTraversableIntermediate(state.Current);
        state.Usable &= traversable;
        if (casingCache is not null && state.CacheKey.Length > 0 && cacheableDirectory && traversable)
        {
            CacheDirectoryPrefix(
                casingCache.DirectoryPrefixes,
                casingCache.DirectoryPrefixOrder,
                state.CacheKey,
                (state.Current, true));
            if (state.StablePrefix)
            {
                CacheDirectoryPrefix(
                    casingCache.StableParentDirectories,
                    casingCache.StableParentOrder,
                    state.LiteralPrefix,
                    (state.Current, true));
            }
        }

        return true;
    }

    private static void CacheDirectoryPrefix(
        Dictionary<string, (string Path, bool IsUsable)> entries,
        Queue<string> order,
        string key,
        (string Path, bool IsUsable) value)
    {
        if (entries.TryAdd(key, value))
        {
            order.Enqueue(key);
        }
        else
        {
            entries[key] = value;
            return;
        }

        while (entries.Count > MaxCachedDirectoryPrefixes
               && order.TryDequeue(out var oldest))
        {
            entries.Remove(oldest);
        }
    }

    // A retargeted ancestor invalidates every cached spelling, not just the entry that
    // tripped the check. Clear both maps and their eviction queues together so a stale
    // queue entry cannot evict a newer value for the same key, and a re-added key does
    // not leave a duplicate behind. Recomputing is the safe cost on this rare path.
    private static void InvalidateDirectoryCaches(PathCasingCache casingCache)
    {
        casingCache.DirectoryPrefixes.Clear();
        casingCache.DirectoryPrefixOrder.Clear();
        casingCache.StableParentDirectories.Clear();
        casingCache.StableParentOrder.Clear();
    }

    // A cached prefix is reusable only while every ancestor still resolves to a
    // plain directory. Checking the final directory alone misses an ancestor that
    // was replaced by a link: the final entry can still be a directory while the
    // cached spelling now points outside the tree it was cached from.
    private static bool HasStableAncestorChain(
        string path,
        HashSet<string>? verifiedAncestors)
    {
        for (var current = path; !string.IsNullOrEmpty(current);)
        {
            if (verifiedAncestors?.Contains(current) == true)
            {
                // This path and every ancestor above it passed in this resolution.
                return true;
            }

            if (!IsStillStableDirectory(current))
            {
                return false;
            }
            verifiedAncestors?.Add(current);

            var parent = Path.GetDirectoryName(current);
            if (parent is null || parent.Length >= current.Length)
            {
                return true;
            }
            current = parent;
        }
        return true;
    }

    private static bool IsStillStableDirectory(string path)
    {
        // A share root answers no attribute query directly (GetFileAttributesEx fails
        // with ERROR_BAD_NETPATH even for a readable share), and a share root cannot
        // be a reparse point, so the child traversal probe is the whole check there.
        // Without this branch a readable share would invalidate its cached walk on
        // every later reference.
        if (OperatingSystem.IsWindows() && IsUncShareRoot(path))
        {
            return CanTraverseDirectory(path);
        }

        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.Directory) != FileAttributes.None
                && (attributes & FileAttributes.ReparsePoint) == FileAttributes.None;
        }
        catch (Exception ex) when (ex is IOException
                                or UnauthorizedAccessException
                                or ArgumentException
                                or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsTraversableIntermediate(string path)
    {
        if (Directory.Exists(path))
        {
            return CanTraverseDirectory(path);
        }
        return !File.Exists(path);
    }

    // Directory.Exists only proves a directory node exists. Probing a child also
    // requires search permission, which a file open needs before a parent segment.
    private static bool CanTraverseDirectory(string directory)
    {
        // GetFileAttributesEx (which backs Directory.Exists) fails on the root of a
        // network share even when the share is searchable. The child probe below is
        // the traversal evidence for that shape. A host that reports a missing share
        // with the same not-found error would let the probe through; such a root
        // then fails at the artifact checks instead of the root guard.
        if (!Directory.Exists(directory)
            && !(OperatingSystem.IsWindows() && IsUncShareRoot(directory)))
        {
            return false;
        }

        var probe = Path.Combine(directory, ".zipper-traversal-probe");
        return TryNativeTraversalProbe(directory, probe) ?? ManagedTraversalProbe(probe);
    }

    private static bool? TryNativeTraversalProbe(string directory, string probe)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return GetFileAttributesW(ToExtendedWindowsPath(probe)) != InvalidFileAttributes
                    || Marshal.GetLastPInvokeError() is ErrorFileNotFound or ErrorPathNotFound;
            }
            if (OperatingSystem.IsLinux())
            {
                // access(2) checks the real IDs. Every supported launcher runs the CLI
                // (dotnet, dev.sh, E2E scripts) with real and effective IDs equal, so
                // this matches the identity that opens the DAT file. A launcher that
                // splits the IDs would need faccessat(AT_EACCESS); none is supported.
                return UnixAccess(directory, ExecuteAccess) == 0
                    || Marshal.GetLastPInvokeError() == UnixEnoent;
            }
            if (OperatingSystem.IsMacOS())
            {
                return MacOsAccess(directory, ExecuteAccess) == 0
                    || Marshal.GetLastPInvokeError() == UnixEnoent;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Fall through to the managed probe when the native library is unavailable.
        }
        return null;
    }

    private static bool ManagedTraversalProbe(string probe)
    {
        try
        {
            File.GetAttributes(probe);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static (string Path, bool IsUsable, bool Exists, bool CacheableDirectory) ResolveComponent(
        string current,
        string component,
        ref int budget,
        PathCasingCache? casingCache)
    {
        if (component == ".")
        {
            // A dot segment requires the preceding component to be searchable.
            return (current, CanTraverseDirectory(current), false, false);
        }

        // Parent segments must apply to the already-resolved path. Resolving them
        // lexically first would treat a symlink's target as its parent directory.
        if (component == "..")
        {
            // Keep projecting for containment, but an unsearchable component means
            // the original reference cannot reach whatever the projection names.
            return (Path.GetDirectoryName(current) ?? current, CanTraverseDirectory(current), false, false);
        }

        var candidate = Path.Combine(current, component);
        if (!TryGetEntryAttributes(candidate, out var attributes, out var usable))
        {
            // Missing components stay usable so destination guards can project paths
            // not created yet.
            return (usable ? candidate : string.Empty, usable, false, false);
        }

        if ((attributes & FileAttributes.ReparsePoint) == FileAttributes.None)
        {
            var isDirectory = (attributes & FileAttributes.Directory) != FileAttributes.None;
            return (candidate, true, !isDirectory, isDirectory);
        }

        FileSystemInfo info = File.Exists(candidate) ? new FileInfo(candidate) : new DirectoryInfo(candidate);
        var linkTarget = info.LinkTarget;
        if (linkTarget is null)
        {
            var unknown = ResolveUnknownReparsePoint(info, candidate);
            return (unknown.Path, unknown.IsUsable, unknown.Exists, false);
        }

        var resolved = OperatingSystem.IsWindows() && IsWindowsVolumeGuidTarget(linkTarget)
            ? ResolveWindowsVolumeLinkTarget(info, linkTarget, current, ref budget, casingCache)
            : ResolveSymlinkTarget(current, linkTarget, ref budget, casingCache);
        return (resolved.Path, resolved.IsUsable, resolved.Exists, false);
    }

    private static (string Path, bool IsUsable, bool Exists) ResolveUnknownReparsePoint(
        FileSystemInfo info,
        string candidate)
    {
        // .NET reports a target only for known link tags. Use the handle's final
        // path for other readable reparse points so a name surrogate cannot hide
        // a redirect; an unreadable final path still fails closed.
        if (info.ResolveLinkTarget(returnFinalTarget: false) is not null)
        {
            return (string.Empty, false, false);
        }
        if (!OperatingSystem.IsWindows())
        {
            return (candidate, true, File.Exists(candidate));
        }
        var finalPath = TryResolveWindowsCanonicalPath(candidate);
        return finalPath is null
            ? (string.Empty, false, false)
            : (finalPath, true, File.Exists(finalPath));
    }

    private static bool TryGetEntryAttributes(
        string candidate,
        out FileAttributes attributes,
        out bool usable)
    {
        try
        {
            attributes = File.GetAttributes(candidate);
            usable = true;
            return true;
        }
        catch (PathTooLongException)
        {
            // An over-limit component cannot be created later, so it is not a
            // missing destination. Do not project it as a usable path.
            attributes = FileAttributes.None;
            usable = false;
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException
                                or DirectoryNotFoundException)
        {
            attributes = FileAttributes.None;
            usable = true;
            return false;
        }
        catch (Exception ex) when (ex is IOException
                                or UnauthorizedAccessException
                                or ArgumentException
                                or NotSupportedException)
        {
            // An unreadable entry could redirect through a reparse point; fail closed.
            attributes = FileAttributes.None;
            usable = false;
            return false;
        }
    }

    private static (string Path, bool IsUsable, bool Exists) ResolveWindowsVolumeLinkTarget(
        FileSystemInfo info,
        string linkTarget,
        string current,
        ref int budget,
        PathCasingCache? casingCache)
    {
        // A relative link target can also be spelled "Volume{GUID}\...". .NET
        // qualifies relative targets, so a fully qualified immediate target proves
        // the GUID-shaped text was relative rather than a mount-point target.
        var immediateTarget = TryResolveLinkTarget(info, returnFinalTarget: false);
        if (immediateTarget is not null && Path.IsPathFullyQualified(immediateTarget))
        {
            return ResolveSymlinkTarget(current, immediateTarget, ref budget, casingCache);
        }

        // Walk the qualified volume spelling with the bounded resolver. A final-target
        // query can follow several links before returning, so it cannot charge this
        // link's expansion itself. Canonicalize afterwards for DOS-volume comparison.
        var resolved = ResolveSymlinkTarget(current, linkTarget, ref budget, casingCache);
        if (!resolved.IsUsable)
        {
            return resolved;
        }
        return (TryResolveWindowsCanonicalPath(resolved.Path) ?? resolved.Path, true, resolved.Exists);
    }

    private static string? TryResolveLinkTarget(FileSystemInfo info, bool returnFinalTarget)
    {
        try
        {
            return info.ResolveLinkTarget(returnFinalTarget)?.ToString();
        }
        catch (Exception ex) when (ex is IOException
                                or UnauthorizedAccessException
                                or ArgumentException
                                or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsDirectorySeparator(char value) =>
        value == Path.DirectorySeparatorChar || value == Path.AltDirectorySeparatorChar;

    private static (string Path, bool IsUsable, bool Exists) ResolveSymlinkTarget(
        string current,
        string linkTarget,
        ref int budget,
        PathCasingCache? casingCache)
    {
        if (budget-- <= 0)
        {
            throw new System.IO.IOException("Too many symbolic link expansions.");
        }

        var targetPath = QualifyLinkTarget(current, linkTarget);
        if (OperatingSystem.IsWindows())
        {
            // QualifyLinkTarget keeps trailing-dot components in the extended
            // namespace, which GetFullPath returns unchanged.
            targetPath = Path.GetFullPath(targetPath);
        }
        return ResolvePathInFilesystemOrder(targetPath, ref budget, casingCache);
    }

    internal static string QualifyLinkTarget(string current, string linkTarget)
    {
        string targetPath;
        if (IsWindowsVolumeGuidTarget(linkTarget))
        {
            // Mount-point targets lose the NT prefix in FileSystemInfo.LinkTarget, leaving
            // "Volume{GUID}\...". Prefixing the device namespace keeps that target absolute
            // instead of resolving it against the mount point's parent.
            targetPath = @"\\?\" + linkTarget;
        }
        else if (OperatingSystem.IsWindows()
            && Path.IsPathRooted(linkTarget)
            && !Path.IsPathFullyQualified(linkTarget)
            && IsDirectorySeparator(linkTarget[0])
            && Path.GetPathRoot(current) is { Length: > 0 } volumeRoot)
        {
            // A root-relative target belongs to the link's volume. Leaving it rooted
            // would let the later GetFullPath qualify it on the process working drive.
            targetPath = Path.Combine(
                volumeRoot,
                linkTarget.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        else
        {
            targetPath = Path.IsPathRooted(linkTarget)
                ? linkTarget
                : Path.Combine(current, linkTarget);
        }

        // LinkTarget drops the NT prefix from an absolute target, so a component
        // ending in a period or space would be trimmed by DOS normalization. Keep
        // such targets addressable through the extended namespace.
        return OperatingSystem.IsWindows() && NeedsExtendedWindowsPath(targetPath)
            ? ToExtendedWindowsPath(targetPath)
            : targetPath;
    }

    private static bool NeedsExtendedWindowsPath(string path)
    {
        foreach (var segment in path.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
            {
                continue;
            }
            if (segment[^1] is '.' or ' ')
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsWindowsVolumeGuidTarget(string target)
    {
        if (!OperatingSystem.IsWindows()
            || !target.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var close = target.IndexOf('}', StringComparison.Ordinal);
        return close > 7
            && (close + 1 == target.Length || IsDirectorySeparator(target[close + 1]));
    }

    private const uint FileShareReadWriteDelete = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileNameNormalized = 0;
    private const uint VolumeNameGuid = 0x1;
    private const int InitialWindowsFinalPathLength = 260;
    private const int MaxWindowsFinalPathLength = 32768;
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ExecuteAccess = 1;
    private const int UnixEnoent = 2;

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(
        [MarshalAs(UnmanagedType.LPWStr)] string fileName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "access", SetLastError = true)]
    private static extern int UnixAccess(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libSystem.dylib", EntryPoint = "access", SetLastError = true)]
    private static extern int MacOsAccess(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        [MarshalAs(UnmanagedType.LPWStr)] string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 2)]
        char[] filePath,
        uint filePathLength,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libSystem.dylib", EntryPoint = "fcntl")]
    private static extern int MacFileControl(SafeFileHandle handle, int command, [Out] byte[] buffer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libSystem.dylib", EntryPoint = "fcntl")]
    private static extern int MacArmFileControl(SafeFileHandle handle, int command, int a, int b, int c, int d, int e, int f, [Out] byte[] buffer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libSystem.dylib", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr MacOsRealPath(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr resolvedPath);
}
