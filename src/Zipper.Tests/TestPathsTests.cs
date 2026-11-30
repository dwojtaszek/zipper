using Xunit;

namespace Zipper.Tests;

public class TestPathsTests
{
    [Fact]
    public void IsSymlinkCreationUnsupported_SkipsOnlyMissingPlatformOrWindowsPrivilege()
    {
        // A permission denial is a fixture defect, not a missing capability, so it must
        // fail the test rather than silently skip its symlink assertions.
        Assert.False(TestPaths.IsSymlinkCreationUnsupported(new UnauthorizedAccessException()));
        Assert.True(TestPaths.IsSymlinkCreationUnsupported(new PlatformNotSupportedException()));

        var privilegeNotHeld = new IOException(
            "A required privilege is not held by the client.",
            unchecked((int)0x80070522));
        Assert.Equal(
            OperatingSystem.IsWindows(),
            TestPaths.IsSymlinkCreationUnsupported(privilegeNotHeld));
    }

    [Fact]
    public void Canonicalize_PathBelowSymbolicLinkRoot_ResolvesToRealTargetDirectory()
    {
        // Mirrors the macOS layout (system temporary directory below /var -> /private/var):
        // a temp directory reached through a symbolic-link root must canonicalize to the
        // real directory, which is the form PathValidator.ResolveSecurePath reports back.
        var realRoot = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "zipper_realroot_" + Guid.NewGuid().ToString("N")));
        var linkRoot = Path.Combine(Path.GetTempPath(), "zipper_linkroot_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(realRoot, "nested"));
            try
            {
                Directory.CreateSymbolicLink(linkRoot, realRoot);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            catch (PlatformNotSupportedException)
            {
                return;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return;
            }
            catch (IOException ex) when (ex.Message.Contains("privilege", StringComparison.Ordinal) || ex.HResult == -2147024564)
            {
                return;
            }

            var canonical = TestPaths.Canonicalize(Path.Combine(linkRoot, "nested"));

            Assert.Equal(Path.Combine(realRoot, "nested"), canonical);
        }
        finally
        {
            if (Directory.Exists(linkRoot)) Directory.Delete(linkRoot, true);
            if (Directory.Exists(realRoot)) Directory.Delete(realRoot, true);
        }
    }

    [Fact]
    public void Canonicalize_ExistingDirectory_ReturnsIdempotentPathForSameDirectory()
    {
        // Canonical paths are fixed points: re-canonicalizing must be a no-op, and the result
        // must name the same directory. That is what makes a raw temp path and the system's
        // resolved form of it interchangeable in assertions.
        var dir = Path.Combine(Path.GetTempPath(), "zipper_canonical_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(dir);

            var canonical = TestPaths.Canonicalize(dir);

            Assert.True(Directory.Exists(canonical));
            Assert.Equal(Path.GetFileName(dir), Path.GetFileName(canonical));
            Assert.Equal(canonical, TestPaths.Canonicalize(canonical));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Canonicalize_NotYetCreatedDirectory_ResolvesExistingAncestorsAndKeepsLeafName()
    {
        // TempDirectoryTestBase canonicalizes a path before creating it, so a leaf that does
        // not exist yet must still resolve every existing ancestor and keep its own name.
        var parent = Path.Combine(Path.GetTempPath(), "zipper_pending_" + Guid.NewGuid().ToString("N"));
        var notCreated = Path.Combine(parent, "child");

        try
        {
            Directory.CreateDirectory(parent);

            var canonical = TestPaths.Canonicalize(notCreated);

            Assert.Equal(Path.Combine(TestPaths.Canonicalize(parent), "child"), canonical);
            Assert.False(Directory.Exists(canonical));
        }
        finally
        {
            if (Directory.Exists(parent)) Directory.Delete(parent, true);
        }
    }
}
