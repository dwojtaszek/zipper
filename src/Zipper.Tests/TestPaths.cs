namespace Zipper.Tests;

/// <summary>
/// Test-side path helpers that never consult the system under test.
/// </summary>
internal static class TestPaths
{
    private const int MaxSymbolicLinkHops = 32;

    /// <summary>
    /// True when a symlink fixture could not be created because the host does not provide
    /// symlink support: missing platform support, a denied symlink syscall (surfaced as
    /// <see cref="UnauthorizedAccessException"/> on Unix and Windows), or the Windows
    /// ERROR_PRIVILEGE_NOT_HELD (0x80070522) that .NET surfaces as an
    /// <see cref="IOException"/>. The fixtures create their own writable directories, so a
    /// permission denial here is a host capability limit, not a fixture defect. Other I/O
    /// failures are left to fail the test.
    /// </summary>
    public static bool IsSymlinkCreationUnsupported(Exception ex) =>
        ex is UnauthorizedAccessException
            or PlatformNotSupportedException
            or System.ComponentModel.Win32Exception
        || ex is IOException { HResult: unchecked((int)0x80070522) };

    /// <summary>
    /// Returns the symbolic-link-free absolute form of <paramref name="path"/> (the equivalent of
    /// POSIX realpath). Temp directory roots are canonicalized at creation so a raw expected path
    /// and a resolved actual path describe the same directory even when the system temporary
    /// directory itself sits below a symbolic link (macOS <c>/var</c> -&gt; <c>/private/var</c>),
    /// where <see cref="Path.GetTempPath"/> reports the unresolved form while
    /// <c>PathValidator.ResolveSecurePath</c> reports the resolved one.
    /// Deliberately independent of <see cref="PathValidator"/>: expectations derived from the
    /// system under test would hide a base-resolution regression.
    /// </summary>
    /// <param name="path">Absolute or relative path; the path need not exist, but its existing
    /// ancestors are the ones whose symbolic links get resolved.</param>
    public static string Canonicalize(string path)
    {
        return Canonicalize(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), 0);
    }

    private static string Canonicalize(string fullPath, int linkHops)
    {
        if (linkHops > MaxSymbolicLinkHops)
        {
            throw new IOException($"Too many levels of symbolic links while resolving '{fullPath}'.");
        }

        var parent = Path.GetDirectoryName(fullPath);

        // Resolved first: a filesystem root cannot be a symbolic link, and
        // ResolveLinkTarget throws DirectoryNotFoundException for one on
        // Windows (`C:\`), which the walk reaches on every temp path.
        if (string.IsNullOrEmpty(parent))
        {
            return fullPath;
        }

        if (Directory.Exists(fullPath) || File.Exists(fullPath))
        {
            FileSystemInfo entry = File.Exists(fullPath) ? new FileInfo(fullPath) : new DirectoryInfo(fullPath);
            var target = entry.ResolveLinkTarget(true);
            if (target is not null)
            {
                return Canonicalize(Path.TrimEndingDirectorySeparator(target.FullName), linkHops + 1);
            }
        }

        // Walking up resolves each ancestor that is itself a symbolic link; only link hops
        // consume the cycle guard, so arbitrarily deep temp directory paths stay in budget.
        return Path.Combine(Canonicalize(parent, linkHops), Path.GetFileName(fullPath));
    }
}
