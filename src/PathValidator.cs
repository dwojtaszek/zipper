
namespace Zipper;

/// <summary>
/// Provides secure path validation to prevent directory traversal attacks.
/// </summary>
public static class PathValidator
{
    /// <summary>
    /// Validates and creates a secure DirectoryInfo, preventing path traversal attacks outside a base directory.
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

            if (baseDirectory is not null)
            {
                // Determine the base directory to restrict access to
                string restrictToBase = GetRealPath(baseDirectory).Path;

                // Ensure the resolved canonical path starts with the allowed base directory
                // We add a trailing separator to ensure /var/www doesn't allow /var/www-backup
                string fullPathWithTrailing = fullPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string baseDirWithTrailing = restrictToBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (!fullPathWithTrailing.StartsWith(baseDirWithTrailing, comparison))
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

            if (baseDirectory is not null)
            {
                string restrictToBase = GetRealPath(baseDirectory).Path;
                string fullPathWithTrailing = fullPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string baseDirWithTrailing = restrictToBase.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                StringComparison comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                return fullPathWithTrailing.StartsWith(baseDirWithTrailing, comparison);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves a path in filesystem order. IsUsable is false when a parent segment
    /// crosses a component that is not a traversable directory.
    /// </summary>
    internal static (string Path, bool IsUsable) ResolvePathDetails(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (string.Empty, false);
        }

        try
        {
            return GetRealPath(path);
        }
        catch
        {
            return (string.Empty, false);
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

    private const int MaxLinkExpansions = 256;

    private static (string Path, bool IsUsable) GetRealPath(string path)
    {
        // .NET file APIs normalize "." and ".." lexically before they open a path,
        // on every platform. Match that normalization, then resolve links. Link
        // targets keep their spelling on Unix, where the kernel applies parent
        // segments after following the link.
        var absolutePath = Path.GetFullPath(path);
        var budget = MaxLinkExpansions;
        return ResolvePathInFilesystemOrder(absolutePath, 0, ref budget);
    }

    private static (string Path, bool IsUsable) ResolvePathInFilesystemOrder(string path, int depth, ref int budget)
    {
        if (depth > 32)
        {
            throw new System.IO.IOException("Too many levels of symbolic links (possible circular reference).");
        }

        var root = Path.GetPathRoot(path) ?? string.Empty;
        var current = root;
        var usable = true;
        var requiresDirectory = path.Length > 0 && IsDirectorySeparator(path[^1]);
        var components = path[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var component in components)
        {
            if (component == ".")
            {
                // A dot segment requires the preceding component to be a directory.
                if (!Directory.Exists(current))
                {
                    usable = false;
                }
                continue;
            }

            // Parent segments must apply to the already-resolved path. Resolving them
            // lexically first would treat a symlink's target as its parent directory.
            if (component == "..")
            {
                // Keep projecting for containment, but an untraversable component means
                // the original reference cannot reach whatever the projection names.
                if (!Directory.Exists(current))
                {
                    usable = false;
                }
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var candidate = Path.Combine(current, component);
            FileSystemInfo info = File.Exists(candidate) ? new FileInfo(candidate) : new DirectoryInfo(candidate);
            var linkTarget = info.LinkTarget;

            if (linkTarget is not null)
            {
                var (target, targetUsable) = ResolveSymlinkTarget(current, linkTarget, depth, ref budget);
                current = target;
                usable &= targetUsable;
                continue;
            }

            current = candidate;
        }

        if (requiresDirectory && !Directory.Exists(current))
        {
            usable = false;
        }

        return (current, usable);
    }

    private static bool IsDirectorySeparator(char value) =>
        value == Path.DirectorySeparatorChar || value == Path.AltDirectorySeparatorChar;

    private static (string Path, bool IsUsable) ResolveSymlinkTarget(
        string current,
        string linkTarget,
        int depth,
        ref int budget)
    {
        // Depth alone does not bound branching links, so share an expansion budget.
        if (budget-- <= 0)
        {
            throw new System.IO.IOException("Too many symbolic link expansions.");
        }

        var targetPath = Path.IsPathRooted(linkTarget)
            ? linkTarget
            : Path.Combine(current, linkTarget);
        if (OperatingSystem.IsWindows())
        {
            targetPath = Path.GetFullPath(targetPath);
        }
        return ResolvePathInFilesystemOrder(targetPath, depth + 1, ref budget);
    }
}
