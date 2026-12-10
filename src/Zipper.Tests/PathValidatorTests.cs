
using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class PathValidatorTests
{
    // Expected values for resolved paths are derived from Path.GetFullPath rather than from
    // PathValidator itself: ResolveSecurePath_ValidPath_ReturnsDirectoryInfo pins
    // ResolveSecurePath(currentDirectory) == Path.GetFullPath(currentDirectory), which is green
    // on every CI runner, so no runner's checkout sits under an unresolved symbolic link. Using
    // the system under test to build expectations would hide a base-resolution regression. The
    // one exception is temp directory roots below Path.GetTempPath(): those are canonicalized with
    // TestPaths.Canonicalize, an independent test-side symlink resolver, because the system
    // temporary directory itself sits below a symbolic link on macOS (/var -> /private/var).

    [Fact]
    public void ResolveSecurePath_ValidPath_ReturnsDirectoryInfo()
    {
        // Arrange
        string validPath = Directory.GetCurrentDirectory();

        // Act
        var result = PathValidator.ResolveSecurePath(validPath);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(Path.GetFullPath(validPath), result.FullName);
    }

    [Fact]
    public void ResolveSecurePath_NullOrEmptyPath_ReturnsNull()
    {
        // Arrange & Act & Assert
        var (nullResult, _, nullErr) = ConsoleOutputCapture.RunWithCapturedOutput(() => PathValidator.ResolveSecurePath(null!));
        Assert.Null(nullResult);
        Assert.Contains("Error: Output path cannot be null or empty.", nullErr, StringComparison.Ordinal);

        Assert.Null(PathValidator.ResolveSecurePath(string.Empty));
        Assert.Null(PathValidator.ResolveSecurePath("   "));
    }

    [Fact]
    public void ResolvePathDetails_WithWhitespacePath_IsNotUsable()
    {
        var details = PathValidator.ResolvePathDetails("   ");

        Assert.False(details.IsUsable);
        Assert.Equal(string.Empty, details.Path);
    }

    [Fact]
    public void ResolveSecurePath_WithExcessivePath_ReturnsNull()
    {
        Assert.Null(PathValidator.ResolveSecurePath(new string('x', 10_000)));
    }

    [Fact]
    public void ToExtendedWindowsPath_WithLocalDeviceDrive_PreservesDrive()
    {
        Assert.Equal(
            @"\\?\C:\production\DATA\loadfile.dat",
            PathValidator.ToExtendedWindowsPath(@"\\.\C:\production\DATA\loadfile.dat"));
    }

    [Theory]
    [InlineData(@"\\server\share", true)]
    [InlineData(@"\\server\share\", true)]
    [InlineData(@"\\server", false)]
    [InlineData(@"\\server\share\DATA", false)]
    [InlineData(@"\\?\UNC\server\share", true)]
    [InlineData(@"\\?\UNC\server\share\", true)]
    [InlineData(@"\\?\UNC\server\share\DATA", false)]
    [InlineData(@"\\?\C:\", false)]
    [InlineData(@"\\.\C:\", false)]
    [InlineData(@"/tmp/production", false)]
    public void IsUncShareRoot_ClassifiesShareRootSpelling(string path, bool expected)
    {
        Assert.Equal(expected, PathValidator.IsUncShareRoot(path));
    }

    [SkippableFact]
    public void ResolvePathDetails_WithReadableAdminShareRoot_IsUsable()
    {
        Skip.If(!OperatingSystem.IsWindows(), "UNC share roots only exist on Windows.");
        var shareRoot = @"\\localhost\C$\";
        Skip.If(!Directory.Exists(Path.Combine(shareRoot, "Windows", "System32")),
            "The local admin share is not readable.");

        var rootDetails = PathValidator.ResolvePathDetails(shareRoot);
        var childDetails = PathValidator.ResolvePathDetails(
            Path.Combine(shareRoot, "Windows") + Path.DirectorySeparatorChar);

        // Both the share root and a subdirectory must reach the artifact checks.
        Assert.True(rootDetails.IsUsable);
        Assert.True(childDetails.IsUsable);
    }

    [SkippableFact]
    public void ResolvePathDetails_ReadableAdminShareRoot_KeepsCachedWalkAcrossReferences()
    {
        Skip.If(!OperatingSystem.IsWindows(), "UNC share roots only exist on Windows.");
        var shareRoot = @"\\localhost\C$\";
        var dir = Path.Combine(shareRoot, "Windows", "System32");
        Skip.If(!Directory.Exists(dir), "The local admin share is not readable.");

        var dirFile = Path.Combine(dir, "kernel32.dll");
        var secondFile = Path.Combine(dir, "notepad.exe");
        var cache = new PathValidator.PathCasingCache();

        var first = PathValidator.ResolvePathDetails(dirFile, cache);
        Assert.True(first.IsUsable);
        var cachedParentKey = Path.GetDirectoryName(dirFile)!;
        Assert.True(cache.StableParentDirectories.ContainsKey(cachedParentKey),
            "The share did not produce a reusable walk cache.");

        // The sentinel survives only if the ancestor check on the second reference
        // accepts the share root instead of clearing the walk caches.
        cache.StableParentDirectories["zipper-sentinel"] = (shareRoot, true);

        var second = PathValidator.ResolvePathDetails(secondFile, cache);

        Assert.True(second.IsUsable);
        Assert.True(cache.StableParentDirectories.ContainsKey("zipper-sentinel"));
    }

    [Fact]
    public void ToExtendedWindowsPath_WithUncPath_UsesUncPrefix()
    {
        Assert.Equal(
            @"\\?\UNC\server\share\DATA\loadfile.dat",
            PathValidator.ToExtendedWindowsPath(@"\\server\share\DATA\loadfile.dat"));
    }

    [SkippableFact]
    public void CanonicalizeExistingCase_WithCaseSensitiveSiblings_UsesExactSpelling()
    {
        Skip.If(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            "Case-sensitive sibling names are fixture-specific.");

        var root = Path.Combine(
            Path.GetTempPath(),
            "ZipperCaseSensitive_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Production"));
            Directory.CreateDirectory(Path.Combine(root, "production"));
            Skip.If(Directory.EnumerateDirectories(root).Take(2).Count() < 2,
                "The temp volume does not support distinct case-sensitive sibling names.");

            var candidate = Path.Combine(root, "production", "loadfile.dat");
            var cache = new PathValidator.PathCasingCache();

            Assert.Equal(Path.GetFullPath(candidate), PathValidator.CanonicalizeExistingCase(candidate, cache));
            Assert.Equal(Path.GetFullPath(candidate), PathValidator.CanonicalizeExistingCase(candidate, cache));
            Assert.Equal(
                Path.Combine(root, "production"),
                cache.EntryNames[root + "\0production"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [SkippableFact]
    public void CanonicalizeExistingCase_ReusesParentIndexAcrossDistinctNames()
    {
        Skip.If(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            "Native canonicalization bypasses parent listings on these platforms.");

        var root = Path.Combine(
            Path.GetTempPath(),
            "ZipperCacheReuse_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "first"));
            Directory.CreateDirectory(Path.Combine(root, "second"));
            var cache = new PathValidator.PathCasingCache();

            PathValidator.CanonicalizeExistingCase(Path.Combine(root, "first"), cache);
            Assert.True(cache.ParentIndexes.TryGetValue(root, out var firstIndex));
            PathValidator.CanonicalizeExistingCase(Path.Combine(root, "second"), cache);

            Assert.True(cache.ParentIndexes.TryGetValue(root, out var secondIndex));
            Assert.Same(firstIndex, secondIndex);
            Assert.Equal(2, secondIndex.EntryCount);
            Assert.NotNull(cache.EntryNames[root + "\0first"]);
            Assert.NotNull(cache.EntryNames[root + "\0second"]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [SkippableFact]
    public void CanonicalizeExistingCase_EvictsOldestParentWhenEntryBudgetExceeded()
    {
        Skip.If(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            "Native canonicalization bypasses parent listings on these platforms.");

        var filler = new PathValidator.ParentIndex(
            Enumerable.Range(0, PathValidator.MaxCachedParentEntries)
                .Select(i => "/filler/entry" + i)
                .ToArray());
        var cache = new PathValidator.PathCasingCache();
        cache.ParentIndexes["/filler"] = filler;
        cache.ParentIndexRecency.AddLast("/filler");
        cache.CachedParentEntryCount = filler.EntryCount;

        var root = Path.Combine(
            Path.GetTempPath(),
            "ZipperCacheEviction_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "child"));

            PathValidator.CanonicalizeExistingCase(Path.Combine(root, "child"), cache);

            Assert.False(cache.ParentIndexes.ContainsKey("/filler"));
            Assert.True(cache.ParentIndexes.ContainsKey(root));
            Assert.True(cache.CachedParentEntryCount <= PathValidator.MaxCachedParentEntries);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void CacheParentIndex_RejectsOversizedIndexWithoutEvictingCachedParents()
    {
        var filler = new PathValidator.ParentIndex(
            Enumerable.Range(0, PathValidator.MaxCachedParentEntries)
                .Select(i => "/filler/entry" + i)
                .ToArray());
        var cache = new PathValidator.PathCasingCache();
        cache.ParentIndexes["/filler"] = filler;
        cache.ParentIndexRecency.AddLast("/filler");
        cache.CachedParentEntryCount = filler.EntryCount;

        var oversized = new PathValidator.ParentIndex(
            Enumerable.Range(0, PathValidator.MaxCachedParentEntries + 1)
                .Select(i => "/oversized/entry" + i)
                .ToArray());

        Assert.False(PathValidator.CacheParentIndex(cache, "/oversized", oversized));
        Assert.True(cache.ParentIndexes.ContainsKey("/filler"));
        Assert.Equal(PathValidator.MaxCachedParentEntries, cache.CachedParentEntryCount);
    }

    [Fact]
    public void CacheParentIndex_RejectsEmptyIndexWithoutRetainingRecency()
    {
        // A denied listing yields an index with no entries. It must not consume the
        // recency queue, which has no entry-count bound of its own.
        var cache = new PathValidator.PathCasingCache();
        var empty = new PathValidator.ParentIndex([]);

        Assert.False(PathValidator.CacheParentIndex(cache, "/empty", empty));
        Assert.False(cache.ParentIndexes.ContainsKey("/empty"));
        Assert.Empty(cache.ParentIndexRecency);
        Assert.Equal(0, cache.CachedParentEntryCount);
    }

    [Fact]
    public void TryGetParentIndex_EmptyParentIsNotCachedOrMarkedOversized()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "ZipperEmptyParent_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var cache = new PathValidator.PathCasingCache();

            var index = PathValidator.TryGetParentIndex(root, cache);

            Assert.NotNull(index);
            Assert.Equal(0, index.EntryCount);
            Assert.False(cache.ParentIndexes.ContainsKey(root));
            Assert.False(cache.OversizedParents.ContainsKey(root));
            Assert.Empty(cache.ParentIndexRecency);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TryGetParentIndex_StopsAtEntryBudget()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "ZipperParentBudget_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            for (var i = 0; i < PathValidator.MaxCachedParentEntries; i++)
            {
                File.WriteAllText(Path.Combine(root, "entry" + i), string.Empty);
            }

            var cache = new PathValidator.PathCasingCache();
            var index = PathValidator.TryGetParentIndex(root, cache);
            Assert.NotNull(index);
            Assert.Equal(PathValidator.MaxCachedParentEntries, index.EntryCount);
            Assert.False(cache.OversizedParents.ContainsKey(root));

            File.WriteAllText(Path.Combine(root, "one-too-many"), string.Empty);
            var oversizedCache = new PathValidator.PathCasingCache();
            Assert.Null(PathValidator.TryGetParentIndex(root, oversizedCache));
            Assert.True(oversizedCache.OversizedParents.ContainsKey(root));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ResolveSecurePath_PathWithTraversal_ReturnsNull()
    {
        // Arrange
        string baseDir = Directory.GetCurrentDirectory();
        string[] traversalPaths =
        {
            "../",
            "folder/../../folder",
            "..".PadRight(3, Path.DirectorySeparatorChar),
            $"folder{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}folder",
        };

        // Act & Assert
        foreach (string path in traversalPaths)
        {
            var result = PathValidator.ResolveSecurePath(path, baseDir);
            Assert.Null(result); // Traversal escaping base directory should be blocked
        }
    }

    [Fact]
    public void ResolveSecurePath_RelativePathWithTraversal_ReturnsNull()
    {
        // Arrange
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperBase_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(baseDir);

            string[] relativePaths =
            {
                "../../../etc",
                "test/../../../etc/passwd",
                "folder/subfolder/../../../sensitive",
            };

            // Act & Assert
            foreach (string path in relativePaths)
            {
                var result = PathValidator.ResolveSecurePath(path, baseDir);
                Assert.Null(result);
            }
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void ResolveSecurePath_MixedSlashesWithTraversal_ReturnsNull()
    {
        // Arrange
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperBase_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(baseDir);

            string[] mixedPaths =
            {
                $"folder{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}etc",
                $"folder/../..{Path.DirectorySeparatorChar}etc",
                $"folder{Path.DirectorySeparatorChar}../etc/passwd",
            };

            // Act & Assert
            foreach (string path in mixedPaths)
            {
                var result = PathValidator.ResolveSecurePath(path, baseDir);
                Assert.Null(result);
            }
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void ResolveSecurePath_DotPaths_Valid()
    {
        // Arrange - These are safe paths (no traversal)
        string[] dotPaths =
        {
            ".",
            "./",
            "./folder",
            "folder/.",
            "folder/./subfolder",
        };

        // Act & Assert
        foreach (string path in dotPaths)
        {
            var result = PathValidator.ResolveSecurePath(path);
            Assert.NotNull(result); // Dot paths without traversal are valid
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("folder/../../file")]
    [InlineData("/absolute/path/with/../../traversal")]
    public void IsPathSafe_InvalidPaths_ReturnsFalse(string path)
    {
        // Arrange
        string baseDir = Directory.GetCurrentDirectory();

        // Act
        bool result = PathValidator.IsPathSafe(path, baseDir);

        // Assert
        Assert.False(result);
    }

    [Theory]
    [InlineData("./valid/path")]
    [InlineData("valid/path")]
    [InlineData("simple-folder")]
    public void IsPathSafe_ValidPaths_ReturnsTrue(string path)
    {
        // Arrange
        string baseDir = Environment.CurrentDirectory;

        // Act
        bool result = PathValidator.IsPathSafe(path, baseDir);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void ResolveSecurePath_WithEmbeddedNullCharacter_ReturnsNull()
    {
        // Arrange - an embedded NUL is rejected by path resolution on every platform, so
        // PathValidator must report it as invalid rather than hand back a usable DirectoryInfo.
        string path = "folder\0test";

        // Act
        var result = PathValidator.ResolveSecurePath(path);

        // Assert
        Assert.Null(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveSecurePath_WithOverlongPath_ResolvesOnEveryPlatform(bool rooted)
    {
        // Arrange - use a total path past MAX_PATH with legal components. A single
        // 500-character component is invalid on NTFS, so it cannot exercise long-path
        // support on Windows. A prior "returns null on Windows" expectation had to be
        // relaxed, so the contract asserted here is uniform: the path resolves. Each leg
        // pins an exact expected value, because a hedged "null or contained" disjunction
        // would pass for an implementation that simply always returned null.
        var currentDir = Directory.GetCurrentDirectory();
        var longRelativePath = string.Join(
            Path.DirectorySeparatorChar,
            Enumerable.Repeat(new string('x', 30), 20));
        var path = rooted ? Path.Combine(currentDir, longRelativePath) : longRelativePath;

        // Act
        var result = PathValidator.ResolveSecurePath(path);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(Path.GetFullPath(path), result.FullName);
    }

    [Fact]
    public void ResolveSecurePath_WithComplexTraversalAttempts_ReturnsNull()
    {
        // Arrange - Complex traversal attack patterns
        string baseDir = Directory.GetCurrentDirectory();
        string[] complexTraversals =
        {
            "../../../../../../../etc/passwd",
            $"..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}..{Path.DirectorySeparatorChar}windows{Path.DirectorySeparatorChar}system32",
            "test/../../sensitive/../../../data",
            "/folder/../../etc/shadow",
            OperatingSystem.IsWindows() ? "C:\\folder\\..\\..\\sensitive" : "/folder/../../sensitive",
        };

        // Act & Assert
        foreach (string path in complexTraversals)
        {
            var result = PathValidator.ResolveSecurePath(path, baseDir);
            Assert.Null(result); // Complex traversal attacks should be blocked
        }
    }

    [Fact]
    public void ResolveSecurePath_WithoutBaseDirectory_ResolvesTraversalInsteadOfRejectingIt()
    {
        // Arrange - containment only applies when a base directory is supplied. Blank paths are
        // already covered by ResolveSecurePath_NullOrEmptyPath_ReturnsNull; these must resolve.
        string[] traversalPaths =
        {
            "../etc/passwd",
            "test/../../../data",
        };

        // Act & Assert
        foreach (string path in traversalPaths)
        {
            var result = PathValidator.ResolveSecurePath(path);

            Assert.NotNull(result);
            Assert.Equal(Path.GetFullPath(path), result.FullName);
        }
    }

    [Theory]
    [InlineData("relative/path", true)] // Relative path without traversal
    [InlineData("../traversal", false)] // Traversal attempt outside current dir
    [InlineData("", false)] // Empty path
    public void IsPathSafe_VariousPathTypes_ReturnsExpectedResult(string path, bool expectedSafe)
    {
        // Arrange
        string baseDir = Environment.CurrentDirectory;

        // Act
        bool result = PathValidator.IsPathSafe(path, baseDir);

        // Assert
        Assert.Equal(expectedSafe, result);
    }

    [Fact]
    public void ResolveSecurePath_CanonicalTraversalAttempt_ReturnsNull()
    {
        // Arrange
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperBase_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(baseDir);

            // A path that technically starts with the base dir name but canonically resolves outside it
            string escapePath = Path.Combine(baseDir, "..", "..", "etc", "passwd");

            // Act
            var result = PathValidator.ResolveSecurePath(escapePath, baseDir);

            // Assert
            Assert.Null(result); // Canonical path escapes baseDir, should be rejected
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void ResolveSecurePath_WithUncPath_IsRejectedAsOutsideTheBaseDirectory()
    {
        // A UNC root cannot sit under a freshly created sibling directory on any platform:
        // Windows resolves it to \\server\share, and Unix treats the backslashes as ordinary
        // characters and resolves it under the current directory - outside this base either way.
        // Using a sibling base (not the current directory itself) is what makes the expected
        // outcome null everywhere instead of only on Windows.
        var baseDir = Path.Combine(Path.GetTempPath(), "ZipperUncBase_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);

        try
        {
            var result = PathValidator.ResolveSecurePath(@"\\server\share\folder", baseDir);

            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }

    [Fact]
    public void ResolveSecurePath_WithUnicodeCharacters_ReturnsDirectoryInfo()
    {
        var tempPath = Directory.GetCurrentDirectory();
        var unicodePath = Path.Combine(tempPath, "über-cool_文件_パス");
        var result = PathValidator.ResolveSecurePath(unicodePath);
        Assert.NotNull(result);
    }

    [Fact]
    public void ResolveSecurePath_WithTrailingSeparator_NormalizesPath()
    {
        var tempPath = Directory.GetCurrentDirectory().TrimEnd(Path.DirectorySeparatorChar);
        var pathWithTrailing = tempPath + Path.DirectorySeparatorChar;
        var result = PathValidator.ResolveSecurePath(pathWithTrailing);
        Assert.NotNull(result);
        Assert.Equal(tempPath, result.FullName.TrimEnd(Path.DirectorySeparatorChar));
    }

    [Fact]
    public void IsPathSafe_WithUncPath_ReturnsTrueOnlyWhereThePathStaysUnderBaseDirectory()
    {
        var baseDir = Directory.GetCurrentDirectory();
        var uncPath = @"\\server\share\folder";

        // Windows resolves the UNC root outside the base directory (false); Unix resolves it to a
        // name under the base directory (true).
        Assert.Equal(!OperatingSystem.IsWindows(), PathValidator.IsPathSafe(uncPath, baseDir));
    }

    [Theory]
    [InlineData("über-cool")]
    [InlineData("文件")]
    [InlineData("パス")]
    public void IsPathSafe_UnicodePath_ReturnsTrue(string pathComponent)
    {
        var result = PathValidator.IsPathSafe(pathComponent);
        Assert.True(result);
    }

    [Fact]
    public void IsPathSafe_TrailingSeparator_ReturnsTrue()
    {
        var safePath = Path.Combine(Environment.CurrentDirectory, "folder") + Path.DirectorySeparatorChar;
        var result = PathValidator.IsPathSafe(safePath);
        Assert.True(result);
    }

    [Fact]
    public void ResolveSecurePath_SymlinkEscapingBase_ReturnsNull()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperBaseSymlinkTest_" + Guid.NewGuid().ToString("N"));
        string targetDir = Path.Combine(Path.GetTempPath(), "ZipperTargetSymlinkTest_" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(targetDir);

            string linkPath = Path.Combine(baseDir, "symlink");
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetDir);
            }
            catch (UnauthorizedAccessException)
            {
                // Ignore if symlink creation is not permitted (e.g. Windows non-admin)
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
            catch (System.IO.IOException ex) when (ex.Message.Contains("privilege", StringComparison.Ordinal) || ex.HResult == -2147024564)
            {
                return;
            }

            var result = PathValidator.ResolveSecurePath(linkPath, baseDir);
            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true);
        }
    }

    [Fact]
    public void IsPathSafe_PathWithEmbeddedNull_ReturnsFalse()
    {
        var baseDir = Directory.GetCurrentDirectory();

        Assert.False(PathValidator.IsPathSafe("folder\0name", baseDir));
        Assert.False(PathValidator.IsPathSafe("\0invalid_start", baseDir));
        Assert.Null(PathValidator.ResolveSecurePath("\0invalid_start", baseDir));
    }

    [Fact]
    public void ResolveSecurePath_SymlinkWithChildSuffix_EscapingBase_ReturnsNull()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperBaseSuffixTest_" + Guid.NewGuid().ToString("N"));
        string targetDir = Path.Combine(Path.GetTempPath(), "ZipperTargetSuffixTest_" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(targetDir);

        string linkPath = Path.Combine(baseDir, "symlink");
        try
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetDir);
            }
            catch (UnauthorizedAccessException)
            {
                // Symlink creation is not permitted (e.g. Windows non-admin); skip.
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
            catch (System.IO.IOException)
            {
                return;
            }

            // The child segment does not exist on disk, so resolution must walk up to the
            // symlink and rebuild the path from the resolved target plus the child suffix.
            var escapePath = Path.Combine(linkPath, "child");
            var result = PathValidator.ResolveSecurePath(escapePath, baseDir);
            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true);
        }
    }

    [Fact]
    public void ResolveSecurePath_SymlinkWithChildSuffix_InsideBase_ReturnsDirectoryInfo()
    {
        // Canonicalize the fixture root: the resolved result below is symlink-free, while
        // Path.GetTempPath() is reached through the /var -> /private/var link on macOS.
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperBaseInsideTest_" + Guid.NewGuid().ToString("N")));
        string targetDir = Path.Combine(baseDir, "real");

        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(targetDir);

        string linkPath = Path.Combine(baseDir, "symlink");
        try
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetDir);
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
            catch (System.IO.IOException)
            {
                return;
            }

            var insidePath = Path.Combine(linkPath, "child");
            var result = PathValidator.ResolveSecurePath(insidePath, baseDir);

            Assert.NotNull(result);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            Assert.StartsWith(baseDir, result.FullName, comparison);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void ResolveSecurePath_CircularSymlinkDepthGuard_ReturnsNull()
    {
        // Revisiting a 34-link cycle exhausts the platform link-expansion budget in
        // ResolveSymlinkTarget. ResolveSecurePath catches that IOException and returns null.
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperCycleTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);

        try
        {
            const int chainLength = 34;
            var linkPaths = new string[chainLength];

            // Create the chain: link0 -> link1 -> link2 -> ... -> link33 -> link0 (cycle)
            for (int i = 0; i < chainLength; i++)
            {
                linkPaths[i] = Path.Combine(baseDir, $"link{i}");
            }

            // Create the cycle
            for (int i = 0; i < chainLength; i++)
            {
                try
                {
                    Directory.CreateSymbolicLink(linkPaths[i], linkPaths[(i + 1) % chainLength]);
                }
                catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
                {
                    // Symlink traversal safety cannot be exercised without symlink support; fail loudly
                    // rather than self-skipping so this guard cannot silently disappear.
                    throw new InvalidOperationException(
                        $"Symbolic link creation is required for this test but failed on this platform/environment: {ex.Message}",
                        ex);
                }
            }

            // Act & Assert - resolving any link in the cycle should hit the depth guard
            var result = PathValidator.ResolveSecurePath(linkPaths[0], baseDir);

            // The guard throws IOException, so ResolveSecurePath catches it and returns null
            Assert.Null(result);
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                try
                {
                    Directory.Delete(baseDir, true);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }
    }

    [SkippableFact]
    public void ResolveSecurePath_DanglingSymlinkEscapingBase_ReturnsNull()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperBaseDanglingTest_" + Guid.NewGuid().ToString("N"));
        string outsideTarget = Path.Combine(Path.GetTempPath(), "ZipperDanglingTarget_" + Guid.NewGuid().ToString("N"), "missing");

        try
        {
            Directory.CreateDirectory(baseDir);
            string linkPath = Path.Combine(baseDir, "out");

            try
            {
                Directory.CreateSymbolicLink(linkPath, outsideTarget);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            Assert.Null(PathValidator.ResolveSecurePath(linkPath, baseDir));
            Assert.False(PathValidator.IsPathSafe(linkPath, baseDir));
            Assert.Null(PathValidator.ResolveSecurePath(Path.Combine(linkPath, "child"), baseDir));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void ResolveSecurePath_DanglingSymlinkInsideBase_ReturnsDirectoryInfo()
    {
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperBaseDanglingInsideTest_" + Guid.NewGuid().ToString("N")));
        string insideTarget = Path.Combine(baseDir, "missing");

        try
        {
            Directory.CreateDirectory(baseDir);
            string linkPath = Path.Combine(baseDir, "out");

            try
            {
                Directory.CreateSymbolicLink(linkPath, insideTarget);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            var result = PathValidator.ResolveSecurePath(linkPath, baseDir);

            Assert.NotNull(result);
            Assert.Equal(insideTarget, result.FullName);
            Assert.True(PathValidator.IsPathSafe(linkPath, baseDir));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void IsPathSafe_LinkTargetParentSegmentAfterSymlink_EscapingBase_ReturnsFalse()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows normalizes parent segments lexically before following the link.");
        // The link target is ../pivot/../secret.dat from DATA. Filesystem order resolves
        // pivot first, so the parent segment lands outside baseDir even though a lexical
        // normalization of the target string would land inside baseDir.
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperPivotBase_" + Guid.NewGuid().ToString("N")));
        string privateDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperPivotPrivate_" + Guid.NewGuid().ToString("N")));
        string subDir = Path.Combine(privateDir, "sub");
        string dataDir = Path.Combine(baseDir, "DATA");
        string pivotPath = Path.Combine(baseDir, "pivot");
        string datPath = Path.Combine(dataDir, "loadfile.dat");
        string secretPath = Path.Combine(privateDir, "secret.dat");

        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(subDir);
        File.WriteAllText(secretPath, "outside");

        try
        {
            try
            {
                Directory.CreateSymbolicLink(pivotPath, subDir);
                File.CreateSymbolicLink(datPath, "../pivot/../secret.dat");
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            Assert.Contains("outside", File.ReadAllText(datPath), StringComparison.Ordinal);
            Assert.Equal(secretPath, PathValidator.ResolveRealPath(datPath));
            Assert.False(PathValidator.IsPathSafe(datPath, baseDir));
            Assert.Null(PathValidator.ResolveSecurePath(datPath, baseDir));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            if (Directory.Exists(privateDir)) Directory.Delete(privateDir, true);
        }
    }

    [SkippableFact]
    public void IsPathSafe_RawPathParentSegmentAfterSymlink_MatchesDotNetResolution()
    {
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperRawPivotBase_" + Guid.NewGuid().ToString("N")));
        string privateDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperRawPivotPrivate_" + Guid.NewGuid().ToString("N")));
        string subDir = Path.Combine(privateDir, "sub");
        string pivotPath = Path.Combine(baseDir, "pivot");
        string rawPath = Path.Combine(baseDir, "pivot", "..", "secret.dat");
        string insideSecret = Path.Combine(baseDir, "secret.dat");
        string outsideSecret = Path.Combine(privateDir, "secret.dat");

        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(subDir);
        File.WriteAllText(insideSecret, "inside");
        File.WriteAllText(outsideSecret, "outside");

        try
        {
            try
            {
                Directory.CreateSymbolicLink(pivotPath, subDir);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            // .NET normalizes the parent segment before opening the path, so the raw
            // spelling lands on the sibling inside baseDir, not on the link target.
            Assert.Equal("inside", File.ReadAllText(rawPath));
            Assert.Equal(insideSecret, PathValidator.ResolveRealPath(rawPath));
            Assert.True(PathValidator.IsPathSafe(rawPath, baseDir));
            Assert.NotNull(PathValidator.ResolveSecurePath(rawPath, baseDir));

            var escapingPath = Path.Combine(baseDir, "pivot", "..", "..", "secret.dat");
            Assert.False(PathValidator.IsPathSafe(escapingPath, baseDir));
            Assert.Null(PathValidator.ResolveSecurePath(escapingPath, baseDir));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            if (Directory.Exists(privateDir)) Directory.Delete(privateDir, true);
        }
    }

    [SkippableFact]
    public void ResolvePathDetails_ParentSegmentThroughRegularFile_IsNotUsable()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows normalizes the parent segment before it checks the intermediate component.");
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperBrokenPivot_" + Guid.NewGuid().ToString("N")));
        string dataDir = Path.Combine(baseDir, "DATA");
        string linkPath = Path.Combine(dataDir, "loadfile.dat");
        string regularFile = Path.Combine(baseDir, "not-a-directory");
        string alternate = Path.Combine(baseDir, "alternate.dat");

        Directory.CreateDirectory(dataDir);
        File.WriteAllText(regularFile, "not a directory");
        File.WriteAllText(alternate, "wrong DAT");

        try
        {
            try
            {
                File.CreateSymbolicLink(linkPath, "../not-a-directory/../alternate.dat");
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            var details = PathValidator.ResolvePathDetails(linkPath);
            Assert.False(details.IsUsable);
            Assert.Null(PathValidator.ResolveRealPath(linkPath));
            Assert.ThrowsAny<System.IO.IOException>(() => File.ReadAllText(linkPath));

            // The projection names an existing file, but the reference cannot reach it.
            var unreachable = PathValidator.ResolvePathDetailsWithExistence(linkPath);
            Assert.False(unreachable.IsUsable);
            Assert.False(unreachable.FileExists);

            var direct = PathValidator.ResolvePathDetailsWithExistence(alternate);
            Assert.True(direct.IsUsable);
            Assert.True(direct.FileExists);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void ResolvePathDetails_RegularFileAsIntermediateComponent_IsNotUsable()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperFileParent_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(baseDir);
        var regularFile = Path.Combine(baseDir, "not-a-directory");
        File.WriteAllText(regularFile, "not a directory");

        try
        {
            var childPath = Path.Combine(regularFile, "child.dat");
            var details = PathValidator.ResolvePathDetails(childPath);

            Assert.False(details.IsUsable);
            Assert.Null(PathValidator.ResolveRealPath(childPath));
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void ResolvePathDetailsWithExistence_DirectoryTerminatedRegularFile_ReportsNoFile()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperDirTerminatedFile_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(baseDir);
        var filePath = Path.Combine(baseDir, "report.dat");
        File.WriteAllText(filePath, "data");

        try
        {
            var plain = PathValidator.ResolvePathDetailsWithExistence(filePath);
            Assert.True(plain.IsUsable);
            Assert.True(plain.FileExists);

            var terminated = PathValidator.ResolvePathDetailsWithExistence(
                filePath + Path.DirectorySeparatorChar);
            Assert.False(terminated.IsUsable);
            Assert.False(terminated.FileExists);
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [SkippableTheory]
    [InlineData("../real.pdf/")]
    [InlineData("../real.pdf/.")]
    public void ResolvePathDetails_LinkTargetRequiresDirectory_ThroughRegularFile_IsNotUsable(string linkTarget)
    {
        Skip.If(OperatingSystem.IsWindows(), "Link-target spelling follows Unix kernel resolution.");
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperDirectoryTarget_" + Guid.NewGuid().ToString("N")));
        string dataDir = Path.Combine(baseDir, "DATA");
        string linkPath = Path.Combine(dataDir, "loadfile.dat");
        string regularFile = Path.Combine(baseDir, "real.pdf");

        Directory.CreateDirectory(dataDir);
        File.WriteAllText(regularFile, "not a directory");

        try
        {
            try
            {
                File.CreateSymbolicLink(linkPath, linkTarget);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            var details = PathValidator.ResolvePathDetails(linkPath);
            Assert.False(details.IsUsable);
            Assert.Null(PathValidator.ResolveRealPath(linkPath));
            Assert.ThrowsAny<System.IO.IOException>(() => File.ReadAllText(linkPath));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void QualifyLinkTarget_RelativeTarget_IsCombinedWithCurrentDirectory()
    {
        var current = Path.Combine(Path.GetTempPath(), "zipper-link-current");
        Assert.Equal(
            Path.Combine(current, "child"),
            PathValidator.QualifyLinkTarget(current, "child"));
    }

    [SkippableFact]
    public void QualifyLinkTarget_RootRelativeTarget_UsesLinkVolumeRoot()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Root-relative Windows target spelling is the trigger.");

        Assert.Equal(
            @"C:\Windows",
            PathValidator.QualifyLinkTarget(@"C:\production\link", @"\Windows"));
        Assert.Equal(
            @"\\server\share\Windows",
            PathValidator.QualifyLinkTarget(@"\\server\share\folder\link", @"\Windows"));
        Assert.Equal(
            @"\\?\C:\production\folder.\DATA\loadfile.dat",
            PathValidator.QualifyLinkTarget(
                @"C:\production\link",
                @"C:\production\folder.\DATA\loadfile.dat"));
    }

    [SkippableFact]
    public void QualifyLinkTarget_VolumeGuidMountTarget_IsVolumeRooted()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Windows mount-point targets use volume GUIDs.");

        const string target = @"Volume{00000000-0000-0000-0000-000000000000}\Folder";
        Assert.Equal(
            @"\\?\" + target,
            PathValidator.QualifyLinkTarget(@"C:\production\mount", target));
    }

    [SkippableFact]
    public void ResolvePathDetails_RelativeTargetWithVolumeGuidName_ResolvesToTarget()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Windows relative target spelling is the trigger.");
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperVolumeName_" + Guid.NewGuid().ToString("N")));
        var relativeTarget = Path.Combine("Volume{00000000-0000-0000-0000-000000000000}", "Folder");
        var targetDir = Path.Combine(baseDir, relativeTarget);
        var linkPath = Path.Combine(baseDir, "link");

        try
        {
            Directory.CreateDirectory(targetDir);
            try
            {
                Directory.CreateSymbolicLink(linkPath, relativeTarget);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            var details = PathValidator.ResolvePathDetails(linkPath);
            Assert.True(details.IsUsable);
            Assert.True(
                string.Equals(details.Path, targetDir, StringComparison.OrdinalIgnoreCase),
                details.Path);
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void ParentIndex_WithAmbiguousCaseFold_DoesNotResolveAlias()
    {
        var first = Path.Combine(Path.GetTempPath(), "Production");
        var second = Path.Combine(Path.GetTempPath(), "PRODUCTION");
        var index = new PathValidator.ParentIndex([first, second]);

        Assert.Equal(first, index.Find("Production"));
        Assert.Equal(second, index.Find("PRODUCTION"));
        Assert.Null(index.Find("production"));
    }

    [Fact]
    public void ResolvePathDetails_WithCache_ReusesStableDirectoryPrefix()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperPrefixCache_" + Guid.NewGuid().ToString("N")));
        var stableDir = Path.Combine(baseDir, "IMAGES", "VOL001");

        try
        {
            Directory.CreateDirectory(stableDir);
            File.WriteAllText(Path.Combine(stableDir, "first.dat"), "first");
            File.WriteAllText(Path.Combine(stableDir, "second.dat"), "second");
            var cache = new PathValidator.PathCasingCache();

            var first = PathValidator.ResolvePathDetails(Path.Combine(stableDir, "first.dat"), cache);
            var second = PathValidator.ResolvePathDetails(Path.Combine(stableDir, "second.dat"), cache);

            Assert.True(first.IsUsable);
            Assert.True(second.IsUsable);
            Assert.Equal(Path.Combine(stableDir, "first.dat"), first.Path);
            Assert.Equal(Path.Combine(stableDir, "second.dat"), second.Path);
            Assert.Contains(Path.Combine(baseDir, "IMAGES", "VOL001"), cache.DirectoryPrefixes.Keys);
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }

    [SkippableFact]
    public void ResolvePathDetails_WithCache_ReResolvesFinalLinkAfterRetarget()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperRetargetCache_" + Guid.NewGuid().ToString("N")));
        var stableDir = Path.Combine(baseDir, "IMAGES");
        var firstDir = Path.Combine(baseDir, "first");
        var secondDir = Path.Combine(baseDir, "second");
        var linkPath = Path.Combine(stableDir, "loadfile.dat");

        try
        {
            Directory.CreateDirectory(stableDir);
            Directory.CreateDirectory(firstDir);
            Directory.CreateDirectory(secondDir);
            File.WriteAllText(Path.Combine(firstDir, "loadfile.dat"), "first");
            File.WriteAllText(Path.Combine(secondDir, "loadfile.dat"), "second");

            try
            {
                File.CreateSymbolicLink(linkPath, Path.Combine(firstDir, "loadfile.dat"));
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
            }

            var cache = new PathValidator.PathCasingCache();
            var first = PathValidator.ResolvePathDetails(linkPath, cache);
            Assert.Equal("first", File.ReadAllText(first.Path));

            File.Delete(linkPath);
            File.CreateSymbolicLink(linkPath, Path.Combine(secondDir, "loadfile.dat"));
            var second = PathValidator.ResolvePathDetails(linkPath, cache);
            Assert.Equal("second", File.ReadAllText(second.Path));
        }
        finally
        {
            if (File.Exists(linkPath)) File.Delete(linkPath);
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void ResolvePathDetails_WithCache_ReResolvesIntermediateLinkAfterRetarget()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperDirRetargetCache_" + Guid.NewGuid().ToString("N")));
        var stableDir = Path.Combine(baseDir, "IMAGES");
        var firstDir = Path.Combine(baseDir, "first");
        var secondDir = Path.Combine(baseDir, "second");
        var linkPath = Path.Combine(stableDir, "link");

        try
        {
            Directory.CreateDirectory(stableDir);
            Directory.CreateDirectory(firstDir);
            Directory.CreateDirectory(secondDir);
            File.WriteAllText(Path.Combine(firstDir, "loadfile.dat"), "first");
            File.WriteAllText(Path.Combine(secondDir, "loadfile.dat"), "second");

            try
            {
                Directory.CreateSymbolicLink(linkPath, firstDir);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
            }

            var cache = new PathValidator.PathCasingCache();
            var first = PathValidator.ResolvePathDetails(Path.Combine(linkPath, "loadfile.dat"), cache);
            Assert.Equal("first", File.ReadAllText(first.Path));

            Directory.Delete(linkPath);
            Directory.CreateSymbolicLink(linkPath, secondDir);
            var second = PathValidator.ResolvePathDetails(Path.Combine(linkPath, "loadfile.dat"), cache);
            Assert.Equal("second", File.ReadAllText(second.Path));
        }
        finally
        {
            if (Directory.Exists(linkPath)) Directory.Delete(linkPath);
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void ResolvePathDetails_WithCache_ReResolvesReplacedAncestor()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperAncestorCache_" + Guid.NewGuid().ToString("N")));
        var outsideDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperAncestorOutside_" + Guid.NewGuid().ToString("N")));
        var originalParent = Path.Combine(baseDir, "IMAGES");
        var movedParent = Path.Combine(baseDir, "IMAGES_moved");
        const string fileName = "loadfile.dat";

        var movedAncestor = false;
        var linkCreated = false;
        try
        {
            Directory.CreateDirectory(Path.Combine(originalParent, "VOL001"));
            Directory.CreateDirectory(Path.Combine(outsideDir, "VOL001"));
            File.WriteAllText(Path.Combine(originalParent, "VOL001", fileName), "inside");
            File.WriteAllText(Path.Combine(outsideDir, "VOL001", fileName), "outside");
            var path = Path.Combine(originalParent, "VOL001", fileName);
            var cache = new PathValidator.PathCasingCache();

            var first = PathValidator.ResolvePathDetails(path, cache);
            Assert.Equal("inside", File.ReadAllText(first.Path));

            Directory.Move(originalParent, movedParent);
            movedAncestor = true;
            try
            {
                Directory.CreateSymbolicLink(originalParent, outsideDir);
                linkCreated = true;
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
            }

            var second = PathValidator.ResolvePathDetails(path, cache);

            Assert.Equal(Path.Combine(outsideDir, "VOL001", fileName), second.Path);
            Assert.Equal("outside", File.ReadAllText(second.Path));
            Assert.False(PathValidator.IsContainedInDirectory(baseDir, second.Path));
        }
        finally
        {
            // Remove the replacement link on its own; a link left in place is not
            // part of the ordinary fixture tree below.
            if (linkCreated && Directory.Exists(originalParent)) Directory.Delete(originalParent);
            if (!movedAncestor && Directory.Exists(originalParent)) Directory.Delete(originalParent, true);
            if (Directory.Exists(movedParent)) Directory.Delete(movedParent, true);
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            if (Directory.Exists(outsideDir)) Directory.Delete(outsideDir, true);
        }
    }

    [Fact]
    public void PathCasingCache_CasingEntries_AreBounded()
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i <= PathValidator.MaxCachedCasingEntries; i++)
        {
            PathValidator.CacheCasingEntry(entries, "key" + i, "value" + i);
        }

        Assert.True(entries.Count <= PathValidator.MaxCachedCasingEntries);
        Assert.Equal(
            "value" + PathValidator.MaxCachedCasingEntries,
            entries["key" + PathValidator.MaxCachedCasingEntries]);
    }

    [SkippableFact]
    public void ResolvePathDetails_JunctionTarget_ResolvesToItsContainment()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Windows junctions store volume GUID targets.");
        Skip.If(IsNetworkDrive(Path.GetTempPath()), "Junctions require a local volume.");
        Skip.If(!SupportsJunctions(Path.GetTempPath()), "Junctions require an NTFS or ReFS volume.");
        var baseDir = Path.Combine(Path.GetTempPath(), "ZipperJunctionBase_" + Guid.NewGuid().ToString("N"));
        var targetDir = Path.Combine(baseDir, "target");
        var insideLink = Path.Combine(baseDir, "inside");
        var outsideDir = Path.Combine(Path.GetTempPath(), "ZipperJunctionOutside_" + Guid.NewGuid().ToString("N"));
        var outsideLink = Path.Combine(baseDir, "outside");

        try
        {
            Directory.CreateDirectory(targetDir);
            Directory.CreateDirectory(outsideDir);

            var (insideCreated, insideError) = TryCreateJunction(insideLink, targetDir);
            Assert.True(insideCreated, $"Junction creation failed: {insideError}");
            var (outsideCreated, outsideError) = TryCreateJunction(outsideLink, outsideDir);
            Assert.True(outsideCreated, $"Junction creation failed: {outsideError}");

            var inside = PathValidator.ResolvePathDetails(insideLink);
            Assert.True(inside.IsUsable);
            Assert.True(PathValidator.IsContainedInDirectory(baseDir, inside.Path), inside.Path);

            var outside = PathValidator.ResolvePathDetails(outsideLink);
            Assert.True(outside.IsUsable);
            Assert.False(PathValidator.IsContainedInDirectory(baseDir, outside.Path), outside.Path);
        }
        finally
        {
            if (Directory.Exists(insideLink)) Directory.Delete(insideLink);
            if (Directory.Exists(outsideLink)) Directory.Delete(outsideLink);
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            if (Directory.Exists(outsideDir)) Directory.Delete(outsideDir, true);
        }
    }

    [SkippableFact]
    public void ResolveSecurePath_WithCaseAliasBase_AcceptsEquivalentSpelling()
    {
        var root = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperGuardCaseAlias_" + Guid.NewGuid().ToString("N")));
        var storedBase = Path.Combine(root, "Production");
        var aliasBase = Path.Combine(root, "production");
        Directory.CreateDirectory(storedBase);

        try
        {
            if (!Directory.Exists(aliasBase))
            {
                Skip.If(true, "The fixture volume is case-sensitive.");
                return;
            }

            var destination = Path.Combine(aliasBase, "new-output");

            Assert.True(PathValidator.IsPathSafe(destination, storedBase));
            Assert.NotNull(PathValidator.ResolveSecurePath(destination, storedBase));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [SkippableFact]
    public void FindEntryByListing_RecoversStoredSpellingAndRejectsAmbiguousFold()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "ZipperTargetedLookup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Production"));
        Directory.CreateDirectory(Path.Combine(root, "production"));

        try
        {
            // Default NTFS and APFS volumes fold both names onto one directory, so
            // the fixture cannot produce a distinct second spelling there.
            Skip.If(Directory.EnumerateDirectories(root).Take(2).Count() < 2,
                "The temp volume does not support distinct case-sensitive sibling names.");

            Assert.Equal(
                Path.Combine(root, "Production"),
                PathValidator.FindEntryByListing(root, "Production"));
            Assert.Equal(
                Path.Combine(root, "production"),
                PathValidator.FindEntryByListing(root, "production"));
            Assert.Null(PathValidator.FindEntryByListing(root, "PRODUCTION"));
            Assert.Null(PathValidator.FindEntryByListing(root, "missing"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [SkippableFact]
    public void FindEntryByStreamingListing_RecoversStoredSpellingAndRejectsAmbiguousFold()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "ZipperStreamedLookup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Production"));
        Directory.CreateDirectory(Path.Combine(root, "production"));

        try
        {
            Skip.If(Directory.EnumerateDirectories(root).Take(2).Count() < 2,
                "The temp volume does not support distinct case-sensitive sibling names.");

            Assert.Equal(
                Path.Combine(root, "Production"),
                PathValidator.FindEntryByStreamingListing(root, "Production"));
            Assert.Equal(
                Path.Combine(root, "production"),
                PathValidator.FindEntryByStreamingListing(root, "production"));
            Assert.Null(PathValidator.FindEntryByStreamingListing(root, "PRODUCTION"));
            Assert.Null(PathValidator.FindEntryByStreamingListing(root, "missing"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void IsContainedInDirectory_WithEmptyRoot_ReturnsFalse()
    {
        var candidate = Path.Combine(Path.GetTempPath(), "ZipperEmptyRoot", "loadfile.dat");

        Assert.False(PathValidator.IsContainedInDirectory(string.Empty, candidate));
        Assert.False(PathValidator.IsContainedInDirectory("   ", candidate));
    }

    [SkippableFact]
    public void IsContainedInDirectory_WithVolumeGuidRootAndDosCandidate_ReturnsTrue()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Volume GUID paths only exist on Windows.");
        var baseDir = Path.Combine(Path.GetTempPath(), "ZipperVolumeRoot_" + Guid.NewGuid().ToString("N"));
        var productionDir = Path.Combine(baseDir, "Production");
        Directory.CreateDirectory(productionDir);

        try
        {
            Skip.If(IsNetworkDrive(baseDir), "Volume GUID paths require a local volume.");
            var mountPoint = GetVolumeMountPoint(baseDir);
            Skip.If(mountPoint is null, "The temp volume mount point is unavailable.");
            var volumeRoot = GetVolumeGuid(mountPoint!);
            Skip.If(volumeRoot is null, "The temp volume has no volume GUID.");
            var guidRoot = Path.Combine(
                volumeRoot!,
                Path.GetRelativePath(mountPoint!, baseDir),
                "Production");
            Assert.True(Directory.Exists(guidRoot), $"Volume GUID path is not addressable: {guidRoot}");

            Assert.True(PathValidator.IsContainedInDirectory(
                guidRoot,
                Path.Combine(productionDir, "loadfile.dat")));
            Assert.False(PathValidator.IsContainedInDirectory(
                guidRoot,
                Path.Combine(baseDir, "Other", "loadfile.dat")));

            // A missing child directly below the volume root has no handle to
            // canonicalize; the containing volume root still supplies the DOS
            // spelling for both sides of the comparison.
            var missingChild = Path.Combine(volumeRoot!, $"missing-{Guid.NewGuid():N}.dat");
            Assert.False(File.Exists(missingChild) || Directory.Exists(missingChild));
            Assert.True(PathValidator.IsContainedInDirectory(volumeRoot!, missingChild));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    // The volume that contains the fixture, not the containing drive: TEMP can sit
    // below a directory-mounted volume, whose format and GUID differ from the drive's.
    private static string? GetVolumeMountPoint(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var buffer = new char[MaxVolumePathLength];
        if (!GetVolumePathNameW(fullPath, buffer, (uint)buffer.Length))
        {
            return null;
        }

        var length = Array.IndexOf(buffer, '\0');
        return length >= 0 ? new string(buffer, 0, length) : null;
    }

    private static string? GetVolumeGuid(string volumeMountPoint)
    {
        var buffer = new char[MaxVolumePathLength];
        if (!GetVolumeNameForVolumeMountPointW(
                volumeMountPoint,
                buffer,
                (uint)buffer.Length))
        {
            return null;
        }

        var length = Array.IndexOf(buffer, '\0');
        return length >= 0 ? new string(buffer, 0, length) : null;
    }

    private static bool IsNetworkDrive(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? string.Empty;
        var mountPoint = GetVolumeMountPoint(path);
        return root.StartsWith(@"\\", StringComparison.Ordinal)
            || (mountPoint is not null && GetDriveTypeW(mountPoint) == DriveRemote);
    }

    private static bool SupportsJunctions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var mountPoint = GetVolumeMountPoint(path);
        if (mountPoint is null || GetDriveTypeW(mountPoint) == DriveRemote)
        {
            return false;
        }

        var fileSystemName = new System.Text.StringBuilder(64);
        if (!GetVolumeInformationW(
                mountPoint,
                null,
                0,
                out _,
                out _,
                out _,
                fileSystemName,
                (uint)fileSystemName.Capacity))
        {
            return false;
        }

        var format = fileSystemName.ToString();
        return string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase)
            || string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase);
    }

    private const int MaxVolumePathLength = 1024;
    private const uint DriveRemote = 4;

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(
        string fileName,
        [Out] char[] volumePathName,
        uint bufferLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string volumeMountPoint,
        [Out] char[] volumeName,
        uint bufferLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDriveTypeW(string rootPathName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string rootPathName,
        System.Text.StringBuilder? volumeNameBuffer,
        uint volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        System.Text.StringBuilder fileSystemNameBuffer,
        uint fileSystemNameSize);

    private static (bool Success, string StdErr) TryCreateJunction(string linkPath, string targetPath)
    {
        // Percent signs in the paths are literal; expand them from the environment so
        // cmd does not interpret a path component such as %USERNAME%.
        var (success, _, error) = RunCommand(
            "mklink /J \"%ZIPPER_JUNCTION_LINK%\" \"%ZIPPER_JUNCTION_TARGET%\"",
            new Dictionary<string, string>
            {
                ["ZIPPER_JUNCTION_LINK"] = linkPath,
                ["ZIPPER_JUNCTION_TARGET"] = targetPath,
            });
        return (success, error);
    }

    private static (bool Success, string StdOut, string StdErr) RunCommand(
        string command,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            // cmd parses this as shell text, so ArgumentList escaping would alter it.
            // Disable delayed expansion so literal ! characters in fixture paths survive.
            Arguments = $"/d /v:off /c {command}",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        using var process = Process.Start(startInfo)!;
        var standardError = process.StandardError.ReadToEndAsync();
        var standardOutput = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode == 0, standardOutput, standardError.GetAwaiter().GetResult());
    }

    [SkippableFact]
    public void ResolvePathDetails_ParentSegmentThroughUnsearchableDirectory_IsNotUsable()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix directory search permission is the trigger.");
        Skip.If(Environment.UserName == "root", "root bypasses directory search permission.");
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperUnsearchablePivot_" + Guid.NewGuid().ToString("N")));
        string dataDir = Path.Combine(baseDir, "DATA");
        string linkPath = Path.Combine(dataDir, "loadfile.dat");
        string unsearchableDir = Path.Combine(baseDir, "no-search");
        string alternate = Path.Combine(baseDir, "alternate.dat");

        var originalMode = default(UnixFileMode);
        var modeCaptured = false;

        try
        {
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(unsearchableDir);
            File.WriteAllText(Path.Combine(unsearchableDir, "probe.txt"), "probe");
            File.WriteAllText(alternate, "wrong DAT");
            if (!OperatingSystem.IsWindows())
            {
                originalMode = File.GetUnixFileMode(unsearchableDir);
                modeCaptured = true;
            }

            try
            {
                File.CreateSymbolicLink(linkPath, "../no-search/../alternate.dat");
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(unsearchableDir, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            // A process with CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH still searches
            // the directory; the fixture cannot deny access there.
            Skip.If(
                File.Exists(Path.Combine(unsearchableDir, "probe.txt")),
                "Process still has directory search permission.");

            Assert.True(Directory.Exists(unsearchableDir));

            var details = PathValidator.ResolvePathDetails(linkPath);
            Assert.False(details.IsUsable);
            Assert.Null(PathValidator.ResolveRealPath(linkPath));
        }
        finally
        {
            if (modeCaptured && !OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(unsearchableDir, originalMode);
                }
                catch
                {
                    // Best effort: deletion below is the remaining cleanup path.
                }
            }

            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void ResolvePathDetails_DirectChildOfUnsearchableDirectory_IsNotUsable()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix directory search permission is the trigger.");
        Skip.If(Environment.UserName == "root", "root bypasses directory search permission.");
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperUnsearchableChild_" + Guid.NewGuid().ToString("N")));
        string unsearchableDir = Path.Combine(baseDir, "no-search");
        string child = Path.Combine(unsearchableDir, "loadfile.dat");
        var originalMode = default(UnixFileMode);
        var modeCaptured = false;

        try
        {
            Directory.CreateDirectory(unsearchableDir);
            File.WriteAllText(Path.Combine(unsearchableDir, "probe.txt"), "probe");
            if (!OperatingSystem.IsWindows())
            {
                originalMode = File.GetUnixFileMode(unsearchableDir);
                modeCaptured = true;
                File.SetUnixFileMode(unsearchableDir, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            // A process with CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH still searches
            // the directory; the fixture cannot deny access there.
            Skip.If(
                File.Exists(Path.Combine(unsearchableDir, "probe.txt")),
                "Process still has directory search permission.");

            Assert.True(Directory.Exists(unsearchableDir));

            var details = PathValidator.ResolvePathDetails(child);
            Assert.False(details.IsUsable);
            Assert.Null(PathValidator.ResolveRealPath(child));
        }
        finally
        {
            if (modeCaptured && !OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(unsearchableDir, originalMode);
                }
                catch
                {
                    // Best effort: deletion below is the remaining cleanup path.
                }
            }

            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void IsPathSafe_BranchingSymlinkExpansionBudget_ReturnsFalse()
    {
        string baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperBranchLinks_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(baseDir);
        const int chainLength = 18;

        try
        {
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(baseDir, "L0"), ".");
                for (var i = 1; i <= chainLength; i++)
                {
                    Directory.CreateSymbolicLink(
                        Path.Combine(baseDir, $"L{i}"),
                        $"L{i - 1}/L{i - 1}");
                }
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            var path = Path.Combine(baseDir, $"L{chainLength}", "DATA", "loadfile.dat");
            Assert.False(PathValidator.IsPathSafe(path, baseDir));
            Assert.Null(PathValidator.ResolveRealPath(path));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void IsPathSafe_CircularSymlinkDepthGuard_ReturnsFalse()
    {
        // Same setup as above but testing IsPathSafe which swallows exceptions
        string baseDir = Path.Combine(Path.GetTempPath(), "ZipperCycleSafeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);

        try
        {
            const int chainLength = 34;
            var linkPaths = new string[chainLength];

            for (int i = 0; i < chainLength; i++)
            {
                linkPaths[i] = Path.Combine(baseDir, $"link{i}");
            }

            for (int i = 0; i < chainLength; i++)
            {
                try
                {
                    Directory.CreateSymbolicLink(linkPaths[i], linkPaths[(i + 1) % chainLength]);
                }
                catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
                {
                    // Symlink traversal safety cannot be exercised without symlink support; fail loudly
                    // rather than self-skipping so this guard cannot silently disappear.
                    throw new InvalidOperationException(
                        $"Symbolic link creation is required for this test but failed on this platform/environment: {ex.Message}",
                        ex);
                }
            }

            // Act & Assert - IsPathSafe should return false for cyclic symlinks
            Assert.False(PathValidator.IsPathSafe(linkPaths[0], baseDir));
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                try
                {
                    Directory.Delete(baseDir, true);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }
    }

    [SkippableTheory]
    [InlineData(33)]
    [InlineData(40)]
    [InlineData(41)]
    public void ResolvePathDetails_LinkChain_RespectsFilesystemLimit(int chainLength)
    {
        Skip.If(!OperatingSystem.IsLinux(), "The 40-link pathname limit under test is Linux-specific.");

        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperChainLimit_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(baseDir);
        var finalPath = Path.Combine(baseDir, "final.dat");
        File.WriteAllText(finalPath, "payload");

        try
        {
            try
            {
                for (var i = 0; i < chainLength; i++)
                {
                    File.CreateSymbolicLink(
                        Path.Combine(baseDir, $"L{i}"),
                        i == chainLength - 1 ? "final.dat" : $"L{i + 1}");
                }
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            var first = Path.Combine(baseDir, "L0");
            var details = PathValidator.ResolvePathDetails(first);

            if (chainLength <= 40)
            {
                Assert.True(details.IsUsable);
                Assert.Equal(finalPath, details.Path);
                Assert.Equal("payload", File.ReadAllText(first));
            }
            else
            {
                Assert.False(details.IsUsable);
                Assert.Null(PathValidator.ResolveRealPath(first));
                Assert.ThrowsAny<System.IO.IOException>(() => File.ReadAllText(first));
            }
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void IsPathSafe_DriveRelativeRoot_IsQualifiedBeforeContainmentCheck()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Drive-relative roots only exist on Windows.");
        var currentRoot = Path.GetPathRoot(Directory.GetCurrentDirectory())!;
        Skip.If(currentRoot.Length < 2 || currentRoot[1] != ':',
            "A drive-letter working directory is required for a drive-less rooted path.");

        var baseDir = Path.Combine(Directory.GetCurrentDirectory(), "zipper_drive_relative_" + Guid.NewGuid().ToString("N"));
        var rootRelativePath = Path.DirectorySeparatorChar + baseDir[currentRoot.Length..];

        // "\dir\child" has no drive letter but names the same location as "C:\dir\child".
        Assert.True(PathValidator.IsPathSafe(rootRelativePath, baseDir));
    }

    [SkippableFact]
    public void IsPathSafe_WindowsLexicalParentSegmentAfterSymlink_EscapingBase_ReturnsFalse()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Windows normalizes parent segments lexically before opening.");

        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperWindowsPivotBase_" + Guid.NewGuid().ToString("N")));
        var deepDir = Path.Combine(baseDir, "deep", "sub");
        var linkPath = Path.Combine(baseDir, "link");
        var secretPath = Path.Combine(Path.GetDirectoryName(baseDir)!, "secret_" + Guid.NewGuid().ToString("N") + ".dat");
        Directory.CreateDirectory(deepDir);
        File.WriteAllText(secretPath, "outside");

        try
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, deepDir);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
                return;
            }

            // Windows removes these parent segments before it follows the link, so the
            // path opens the secret beside baseDir, not one inside baseDir.
            var rawPath = Path.Combine(linkPath, "..", "..", Path.GetFileName(secretPath));
            Assert.False(PathValidator.IsPathSafe(rawPath, baseDir));
            Assert.Null(PathValidator.ResolveSecurePath(rawPath, baseDir));
        }
        finally
        {
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            if (File.Exists(secretPath)) File.Delete(secretPath);
        }
    }

    [Fact]
    public void IsContainedInDirectory_WithSiblingPrefix_ReturnsFalse()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperContain_" + Guid.NewGuid().ToString("N")));
        var siblingDir = baseDir + "_other";
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(siblingDir);

        try
        {
            Assert.False(PathValidator.IsContainedInDirectory(
                baseDir,
                Path.Combine(siblingDir, "loadfile.dat")));
            Assert.True(PathValidator.IsContainedInDirectory(
                baseDir,
                Path.Combine(baseDir, "DATA", "loadfile.dat")));
        }
        finally
        {
            Directory.Delete(siblingDir, true);
            Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void ClassifyDirectoryRelation_WithCaseFoldedDirectoryAlias_ReturnsDescendant()
    {
        // ext4 can enable case folding for one directory; APFS and Windows resolve
        // the alias too. A case-sensitive volume cannot produce this fixture, and
        // ordinary CI runners are case-sensitive, so this test cannot kill a deleted
        // Linux fallback; the missing-alias fixture below pins the fail-closed half.
        var root = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperCaseFold_" + Guid.NewGuid().ToString("N")));
        var storedDir = Path.Combine(root, "Production");
        var aliasDir = Path.Combine(root, "production");

        try
        {
            Directory.CreateDirectory(storedDir);
            if (!Directory.Exists(aliasDir))
            {
                Skip.If(true, "The fixture volume is case-sensitive.");
                return;
            }

            Assert.Equal(
                PathValidator.DirectoryRelation.Descendant,
                PathValidator.ClassifyDirectoryRelation(
                    storedDir,
                    Path.Combine(aliasDir, "loadfile.dat")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [SkippableFact]
    public void ClassifyDirectoryRelation_WithMissingCaseAlias_ReturnsOutside()
    {
        var root = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperCaseMissing_" + Guid.NewGuid().ToString("N")));
        var storedDir = Path.Combine(root, "Production");
        var aliasDir = Path.Combine(root, "production");

        try
        {
            Directory.CreateDirectory(storedDir);
            if (Directory.Exists(aliasDir))
            {
                Skip.If(true, "The fixture volume resolves the alias.");
                return;
            }

            // Canonicalization folds only an existing component, so a spelling the
            // kernel would not resolve stays distinct.
            Assert.Equal(
                PathValidator.DirectoryRelation.Outside,
                PathValidator.ClassifyDirectoryRelation(
                    storedDir,
                    Path.Combine(aliasDir, "loadfile.dat")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ClassifyDirectoryRelation_WithRelativeInput_ReturnsOutside()
    {
        var relative = Path.Combine("production", "DATA");

        Assert.Equal(
            PathValidator.DirectoryRelation.Outside,
            PathValidator.ClassifyDirectoryRelation(
                relative,
                Path.Combine(relative, "loadfile.dat")));
    }

    [SkippableFact]
    public void ClassifyDirectoryRelation_CaseDistinctSiblingCreatedAfterCachedLookup_ReturnsOutside()
    {
        Skip.If(!OperatingSystem.IsLinux(), "The folded-name fallback only runs on Linux.");
        var root = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperStaleCase_" + Guid.NewGuid().ToString("N")));
        var storedDir = Path.Combine(root, "Production");
        var siblingDir = Path.Combine(root, "production");

        try
        {
            Directory.CreateDirectory(storedDir);
            var cache = new PathValidator.PathCasingCache();

            // Prime the cache while the case-distinct sibling does not exist yet.
            PathValidator.CanonicalizeExistingCase(storedDir, cache);

            Directory.CreateDirectory(siblingDir);
            Skip.If(Directory.EnumerateDirectories(root).Take(2).Count() < 2,
                "The temp volume does not support distinct case-sensitive sibling names.");

            // The cached folded name must not make the new sibling look like the root.
            Assert.Equal(
                PathValidator.DirectoryRelation.Outside,
                PathValidator.ClassifyDirectoryRelation(
                    storedDir,
                    Path.Combine(siblingDir, "loadfile.dat"),
                    cache));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [SkippableFact]
    public void ClassifyDirectoryRelation_WithCaseDistinctSiblings_ReturnsOutside()
    {
        var root = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperCaseSiblings_" + Guid.NewGuid().ToString("N")));
        var storedDir = Path.Combine(root, "Production");
        var siblingDir = Path.Combine(root, "production");

        try
        {
            Directory.CreateDirectory(storedDir);
            Directory.CreateDirectory(siblingDir);
            Skip.If(Directory.EnumerateDirectories(root).Take(2).Count() < 2,
                "The temp volume does not support distinct case-sensitive sibling names.");

            Assert.Equal(
                PathValidator.DirectoryRelation.Descendant,
                PathValidator.ClassifyDirectoryRelation(
                    storedDir,
                    Path.Combine(storedDir, "loadfile.dat")));
            Assert.Equal(
                PathValidator.DirectoryRelation.Outside,
                PathValidator.ClassifyDirectoryRelation(
                    storedDir,
                    Path.Combine(siblingDir, "loadfile.dat")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void IsContainedInDirectory_WithRootItself_ReturnsFalse()
    {
        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperContainRoot_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(baseDir);

        try
        {
            Assert.False(PathValidator.IsContainedInDirectory(baseDir, baseDir));
            Assert.False(PathValidator.IsContainedInDirectory(
                baseDir,
                baseDir + Path.DirectorySeparatorChar));
            Assert.True(PathValidator.IsContainedInDirectory(
                baseDir,
                Path.Combine(baseDir, "DATA")));
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void ResolvePathDetails_DirectoryLinkToExtendedTarget_KeepsTrailingPeriodDirectory()
    {
        Skip.If(!OperatingSystem.IsWindows(),
            "The extended namespace preserves trailing periods only on Windows.");
        Skip.If(IsNetworkDrive(Path.GetTempPath()),
            "An extended drive path is not valid on a network temp root.");

        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperLinkTrailing_" + Guid.NewGuid().ToString("N")));
        var plainDir = Path.Combine(baseDir, "folder");
        var dottedDir = @"\\?\" + Path.Combine(baseDir, "folder.");
        var linkPath = Path.Combine(baseDir, "link");

        try
        {
            Directory.CreateDirectory(plainDir);
            File.WriteAllText(Path.Combine(plainDir, "loadfile.dat"), "plain");
            Directory.CreateDirectory(dottedDir);
            File.WriteAllText(Path.Combine(dottedDir, "loadfile.dat"), "dotted");

            try
            {
                Directory.CreateSymbolicLink(linkPath, dottedDir);
            }
            catch (Exception ex) when (TestPaths.IsSymlinkCreationUnsupported(ex))
            {
                Skip.If(true, $"Symlink creation is not supported: {ex.Message}");
            }

            var details = PathValidator.ResolvePathDetails(Path.Combine(linkPath, "loadfile.dat"));
            var guarded = Path.Combine(linkPath, "loadfile.dat");

            Assert.True(details.IsUsable);
            Assert.Contains("folder.", details.Path, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("dotted", File.ReadAllText(details.Path));
            Assert.NotNull(PathValidator.ResolveSecurePath(guarded, baseDir));
            Assert.True(PathValidator.IsPathSafe(guarded, baseDir));
            Assert.Null(PathValidator.ResolveSecurePath(guarded, plainDir));
            Assert.False(PathValidator.IsPathSafe(guarded, plainDir));
        }
        finally
        {
            if (Directory.Exists(linkPath)) Directory.Delete(linkPath);
            if (Directory.Exists(dottedDir)) Directory.Delete(dottedDir, true);
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void IsContainedInDirectory_WithTrailingPeriodDirectory_PreservesIdentity()
    {
        Skip.If(!OperatingSystem.IsWindows(),
            "The extended namespace preserves trailing periods only on Windows.");
        Skip.If(IsNetworkDrive(Path.GetTempPath()),
            "An extended drive path is not valid on a network temp root.");

        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperTrailingPeriod_" + Guid.NewGuid().ToString("N")));
        var plainDir = Path.Combine(baseDir, "folder");
        var dottedDir = @"\\?\" + Path.Combine(baseDir, "folder.");

        try
        {
            Directory.CreateDirectory(plainDir);
            Directory.CreateDirectory(dottedDir);

            Assert.False(PathValidator.IsContainedInDirectory(
                dottedDir,
                Path.Combine(plainDir, "loadfile.dat")));
            Assert.True(PathValidator.IsContainedInDirectory(
                dottedDir,
                Path.Combine(dottedDir, "loadfile.dat")));
        }
        finally
        {
            if (Directory.Exists(dottedDir)) Directory.Delete(dottedDir);
            if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void IsContainedInDirectory_WithExtendedPrefixRoot_MatchesDosSpelling()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Extended-length path prefixes only exist on Windows.");

        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperExtended_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(Path.Combine(baseDir, "DATA"));

        try
        {
            var extendedRoot = baseDir.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + baseDir[2..]
                : @"\\?\" + baseDir;

            Assert.True(PathValidator.IsContainedInDirectory(
                extendedRoot,
                Path.Combine(baseDir, "DATA", "loadfile.dat")));
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [SkippableFact]
    public void ClassifyDirectoryRelation_WithExtendedDriveRoot_ReturnsSame()
    {
        Skip.If(!OperatingSystem.IsWindows(), "Extended-length path prefixes only exist on Windows.");
        var driveRoot = Path.GetPathRoot(Path.GetTempPath())!;
        Skip.If(driveRoot.Length != 3, "The temp path is not on a drive-letter volume.");
        var extendedRoot = @"\\?\" + driveRoot;

        Assert.Equal(
            PathValidator.DirectoryRelation.Same,
            PathValidator.ClassifyDirectoryRelation(driveRoot, extendedRoot));
        Assert.Equal(
            PathValidator.DirectoryRelation.Descendant,
            PathValidator.ClassifyDirectoryRelation(
                driveRoot,
                Path.Combine(extendedRoot, $"ZipperMissing-{Guid.NewGuid():N}")));
    }

    [SkippableFact]
    public void IsContainedInDirectory_WithUnicodeEquivalentDirectoryNames_ReturnsTrue()
    {
        Skip.If(!OperatingSystem.IsMacOS(), "APFS compares Unicode-normalized names during lookup.");

        const string Composed = "Caf\u00e9";
        const string Decomposed = "Cafe\u0301";
        var root = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperUnicodeAlias_" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(Path.Combine(root, Decomposed));

        try
        {
            var storedName = new DirectoryInfo(root).EnumerateFileSystemInfos().Single().Name;
            Assert.True(storedName == Composed || storedName == Decomposed, $"Unexpected stored name: {storedName}");
            var otherSpelling = storedName == Composed ? Decomposed : Composed;

            if (!Directory.Exists(Path.Combine(root, otherSpelling)))
            {
                Skip.If(true, "The fixture volume does not resolve Unicode-equivalent names.");
                return;
            }

            // APFS resolves either spelling to the stored directory, but raw name
            // comparison does not, so the alias pass must normalize the names.
            Assert.True(PathValidator.IsContainedInDirectory(
                Path.Combine(root, otherSpelling),
                Path.Combine(root, storedName, "loadfile.dat")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [SkippableFact]
    public void IsContainedInDirectory_WithCaseAliasAndUnlistableParent_ReturnsTrue()
    {
        Skip.If(!OperatingSystem.IsMacOS(), "Only case-insensitive APFS resolves both spellings.");

        var baseDir = TestPaths.Canonicalize(
            Path.Combine(Path.GetTempPath(), "ZipperCaseAlias_" + Guid.NewGuid().ToString("N")));
        var storedPath = Path.Combine(baseDir, "Production");
        var aliasPath = Path.Combine(baseDir, "production");
        Directory.CreateDirectory(storedPath);

        var originalMode = default(UnixFileMode);
        var modeCaptured = false;

        try
        {
            if (!Directory.Exists(aliasPath))
            {
                Skip.If(true, "The fixture volume is case-sensitive.");
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                originalMode = File.GetUnixFileMode(baseDir);
                modeCaptured = true;
                File.SetUnixFileMode(baseDir, UnixFileMode.UserExecute);
            }

            Assert.True(Directory.Exists(aliasPath), "Search permission must still resolve the alias.");

            var listingDenied = false;
            try
            {
                _ = Directory.EnumerateFileSystemEntries(baseDir).ToArray();
            }
            catch (UnauthorizedAccessException)
            {
                listingDenied = true;
            }

            if (!listingDenied)
            {
                Skip.If(true, "Host still permits listing the base directory.");
                return;
            }

            Assert.True(PathValidator.IsContainedInDirectory(
                storedPath,
                Path.Combine(aliasPath, "loadfile.dat")));
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && modeCaptured)
            {
                File.SetUnixFileMode(baseDir, originalMode);
            }

            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }

    [Theory]
    [InlineData("", "/tmp/a")]
    [InlineData("   ", "/tmp/a")]
    [InlineData("/tmp/a", "")]
    [InlineData("/tmp/a", "   ")]
    [InlineData("relative/root", "/tmp/a")]
    [InlineData("/tmp/a", "relative/candidate")]
    public void ClassifyDirectoryRelation_BlankOrRelativeInputs_ReturnsOutside(string root, string candidate)
    {
        Assert.Equal(PathValidator.DirectoryRelation.Outside, PathValidator.ClassifyDirectoryRelation(root, candidate));
    }

    [Fact]
    public void ClassifyDirectoryRelation_OnLinuxCaseDiffers_ReturnsOutside()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "zipper_case_root");
        var candidate = Path.Combine(Path.GetTempPath(), "ZIPPER_CASE_ROOT", "child.dat");
        Assert.Equal(PathValidator.DirectoryRelation.Outside, PathValidator.ClassifyDirectoryRelation(root, candidate));
    }

    [Fact]
    public void ResolveSecurePath_PathTraversal_WritesErrorToStderr()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), $"zipper_pv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(baseDir);
        try
        {
            var outside = Path.GetFullPath(Path.Combine(baseDir, "..", "escaped"));
            DirectoryInfo? result = null;
            var (_, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() =>
            {
                result = PathValidator.ResolveSecurePath(outside, baseDir);
            });
            Assert.Null(result);
            Assert.Contains("Path traversal detected", stderr, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, true);
            }
        }
    }
}
