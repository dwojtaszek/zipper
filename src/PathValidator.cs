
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
            string fullPath = GetRealPath(path);

            if (baseDirectory is not null)
            {
                // Determine the base directory to restrict access to
                string restrictToBase = GetRealPath(baseDirectory);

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
            string fullPath = GetRealPath(path);

            if (baseDirectory is not null)
            {
                string restrictToBase = GetRealPath(baseDirectory);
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
    /// Returns the filesystem-order-resolved path, or null when it cannot be resolved.
    /// </summary>
    internal static string? ResolveRealPath(string path)
    {
        try
        {
            return GetRealPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static string GetRealPath(string path)
    {
        return ResolvePathInFilesystemOrder(Path.GetFullPath(path), 0);
    }

    private static string ResolvePathInFilesystemOrder(string path, int depth)
    {
        if (depth > 32)
        {
            throw new System.IO.IOException("Too many levels of symbolic links (possible circular reference).");
        }

        var root = Path.GetPathRoot(path) ?? string.Empty;
        var current = root;
        var components = path[root.Length..].Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var component in components)
        {
            if (component == ".")
            {
                continue;
            }

            // Parent segments must apply to the already-resolved path. Resolving them
            // lexically first would treat a symlink's target as its parent directory.
            if (component == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var candidate = Path.Combine(current, component);
            FileSystemInfo info = File.Exists(candidate) ? new FileInfo(candidate) : new DirectoryInfo(candidate);
            var linkTarget = info.LinkTarget;

            if (linkTarget is null)
            {
                current = candidate;
                continue;
            }

            var targetPath = Path.IsPathRooted(linkTarget)
                ? linkTarget
                : Path.Combine(current, linkTarget);
            current = ResolvePathInFilesystemOrder(targetPath, depth + 1);
        }

        return current;
    }
}
