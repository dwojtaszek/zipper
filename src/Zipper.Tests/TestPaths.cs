namespace Zipper.Tests;

/// <summary>
/// Test-side path helpers that never consult the system under test.
/// </summary>
internal static class TestPaths
{
    private const int MaxSymbolicLinkHops = 32;

    // Probed at most once per test process: creating a link is the only way to tell a
    // filesystem that cannot store links from an ordinary access denial.
    private static readonly Lazy<bool> SymlinkCreationProbe = new(ProbeSymlinkCreation);

    /// <summary>
    /// True when a symlink fixture could not be created because the host does not provide
    /// symlink support: missing platform support, Windows rejecting the symlink syscall
    /// without Developer Mode or SeCreateSymbolicLinkPrivilege (ERROR_PRIVILEGE_NOT_HELD
    /// 0x80070522 surfaces as an <see cref="IOException"/>), or a Linux filesystem that
    /// rejects symlink creation with EPERM (surfaces as an
    /// <see cref="UnauthorizedAccessException"/>). The Linux case asks a capability probe
    /// so an ordinary access denial inside a fixture directory still fails the test.
    /// </summary>
    public static bool IsSymlinkCreationUnsupported(Exception ex) =>
        ex is PlatformNotSupportedException
        || (OperatingSystem.IsWindows()
            && ex is IOException { HResult: unchecked((int)0x80070522) })
        || (OperatingSystem.IsLinux()
            && ex is UnauthorizedAccessException
            && !SymlinkCreationProbe.Value);

    // The probe directory is created by this method, so a link created inside it proves
    // the filesystem supports links. A probe that cannot even set up its directory
    // reports support, keeping the original fixture failure visible.
    private static bool ProbeSymlinkCreation()
    {
        var probeDir = Path.Combine(
            Path.GetTempPath(),
            "zipper_symlink_probe_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(probeDir);
        }
        catch
        {
            return true;
        }

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(probeDir, "link"), probeDir);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch
        {
            return true;
        }
        finally
        {
            try
            {
                if (Directory.Exists(probeDir)) Directory.Delete(probeDir, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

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
