using Xunit;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ProgramTests : WorkingDirectoryTestBase
{
    private static async Task<int> RunWithRedirectedConsole(Func<Task<int>> action)
    {
        var (exitCode, _, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(action).ConfigureAwait(false);
        return exitCode;
    }

    [Fact]
    public async Task Main_ExplainRequest_IdentifiesExplicitColumnProfile()
    {
        var (exitCode, stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main(["--explain-request", "--type", "pdf", "--column-profile", "standard", "--count", "1", "--output-path", TempDir]));
        Assert.Equal(0, exitCode);
        Assert.Contains("Metadata Columns: selected by explicit Column Profile", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_ExplainRequest_PrintsEffectiveDefaultsWithoutCreatingDestination()
    {
        var destination = Path.Combine(TempDir, "explain");
        var (exitCode, stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main(["--explain-request", "--loadfile-only", "--count", "1", "--output-path", destination]));
        Assert.Equal(0, exitCode);
        Assert.Contains("File Type: pdf (defaulted)", stdout, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Main_WithUnknownHelpFlag_ReturnsErrorCode()
    {
        string[] args = { "--help" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Unknown argument or unconsumed value '--help'", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithInvalidArguments_ReturnsErrorCode()
    {
        string[] args = Array.Empty<string>();

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Missing required arguments.", stderr, StringComparison.Ordinal);
        Assert.Contains("Usage:", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_StandardEol_ReturnsFocusedDiagnostic()
    {
        var (exitCode, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() =>
            Program.Main(["--type", "pdf", "--count", "1", "--output-path", TempDir, "--eol", "LF"]));
        Assert.Equal(1, exitCode);
        Assert.Empty(stdout);
        Assert.Contains("--eol requires --loadfile-only or --production-set", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithMissingOutputPath_ReturnsErrorCode()
    {
        string[] args = { "--count", "10", "--type", "pdf" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Output path is required.", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithInvalidFileType_ReturnsErrorCode()
    {
        // Arrange
        string tempPath = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");
        string[] args =
        {
            "--output-path", tempPath,
            "--count", "1",
            "--type", "invalid_type",
        };

        try
        {
            var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

            Assert.Equal(1, exitCode);
            Assert.Contains("Error: Unsupported file type 'invalid_type'", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("Unknown argument or unconsumed value", stderr, StringComparison.Ordinal);
            Assert.False(Directory.Exists(tempPath));
        }
        finally
        {
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, true);
            }
        }
    }

    [Fact]
    public async Task Main_WithInvalidCount_ReturnsErrorCode()
    {
        // Arrange
        string tempPath = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");
        string[] args =
        {
            "--output-path", tempPath,
            "--count", "-1",  // Invalid count
            "--type", "pdf",
        };

        try
        {
            var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

            Assert.Equal(1, exitCode);
            Assert.Contains("Error: --count must be a positive number.", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("Unknown argument or unconsumed value", stderr, StringComparison.Ordinal);
            Assert.False(Directory.Exists(tempPath));
        }
        finally
        {
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, true);
            }
        }
    }

    [Fact]
    public async Task Main_WithInvalidNumericArgument_ReturnsErrorCode()
    {
        // Arrange
        string tempPath = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");
        string[] args =
        {
            "--output-path", tempPath,
            "--count", "abc",  // Invalid count (must be integer string)
            "--type", "pdf",
        };

        try
        {
            var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

            Assert.Equal(1, exitCode);
            Assert.Contains("Error: Invalid value for --count: 'abc'", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("Unknown argument or unconsumed value", stderr, StringComparison.Ordinal);
            Assert.False(Directory.Exists(tempPath));
        }
        finally
        {
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, true);
            }
        }
    }

    private const string BenchmarkPassVerdictMarker = "=== Overall Benchmark Status: ✓ PASS ===";
    private const string BenchmarkFailVerdictMarker = "=== Overall Benchmark Status: ✗ FAIL ===";
    private const string BenchmarkSuiteCompleteMarker = "=== Benchmark Suite Complete ===";
    private const string BenchmarkHeadingMarker = "=== Performance Benchmark Suite ===";
    private const string BenchmarkErrorMarker = "Benchmark error:";

    private static void AssertBenchmarkExecutionContract(int exitCode, string stdout, string stderr)
    {
        Assert.Contains(BenchmarkHeadingMarker, stdout, StringComparison.Ordinal);
        Assert.Contains(BenchmarkSuiteCompleteMarker, stdout, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(stdout, BenchmarkSuiteCompleteMarker));

        int passVerdictCount = CountOccurrences(stdout, BenchmarkPassVerdictMarker);
        int failVerdictCount = CountOccurrences(stdout, BenchmarkFailVerdictMarker);
        Assert.Equal(1, passVerdictCount + failVerdictCount);

        int headingIndex = stdout.IndexOf(BenchmarkHeadingMarker, StringComparison.Ordinal);
        int verdictIndex = passVerdictCount == 1
            ? stdout.IndexOf(BenchmarkPassVerdictMarker, StringComparison.Ordinal)
            : stdout.IndexOf(BenchmarkFailVerdictMarker, StringComparison.Ordinal);
        int completeIndex = stdout.IndexOf(BenchmarkSuiteCompleteMarker, StringComparison.Ordinal);

        Assert.True(headingIndex >= 0 && headingIndex < verdictIndex && verdictIndex < completeIndex,
            "Expected benchmark markers in sequential order: heading -> overall verdict -> suite complete.");

        int expectedExitCode = passVerdictCount == 1 ? 0 : 1;
        Assert.Equal(expectedExitCode, exitCode);

        Assert.DoesNotContain(BenchmarkErrorMarker, stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(BenchmarkErrorMarker, stderr, StringComparison.Ordinal);
        Assert.Empty(stderr);
    }

    private static int CountOccurrences(string text, string pattern)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(pattern, index, StringComparison.Ordinal)) != -1)
        {
            count++;
            index += pattern.Length;
        }

        return count;
    }

    [Theory]
    [InlineData(0, BenchmarkPassVerdictMarker)]
    [InlineData(1, BenchmarkFailVerdictMarker)]
    public void AssertBenchmarkExecutionContract_WithLegitimateCompletedVerdict_Succeeds(int exitCode, string verdictMarker)
    {
        string stdout = $"{BenchmarkHeadingMarker}\n{verdictMarker}\n{BenchmarkSuiteCompleteMarker}\n";
        string stderr = string.Empty;

        AssertBenchmarkExecutionContract(exitCode, stdout, stderr);
    }

    [Theory]
    [InlineData(1, BenchmarkPassVerdictMarker)]
    [InlineData(0, BenchmarkFailVerdictMarker)]
    public void AssertBenchmarkExecutionContract_WithContradictoryExitCode_Throws(int exitCode, string verdictMarker)
    {
        string stdout = $"{BenchmarkHeadingMarker}\n{verdictMarker}\n{BenchmarkSuiteCompleteMarker}\n";
        string stderr = string.Empty;

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertBenchmarkExecutionContract(exitCode, stdout, stderr));
    }

    [Fact]
    public void AssertBenchmarkExecutionContract_WithExceptionAfterHeading_Throws()
    {
        string stdout = $"{BenchmarkHeadingMarker}\n";
        string stderr = "\nBenchmark error: System.InvalidOperationException: benchmark failure\n";

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertBenchmarkExecutionContract(1, stdout, stderr));
    }

    [Fact]
    public void AssertBenchmarkExecutionContract_WithoutCompletionMarker_Throws()
    {
        string stdout = $"{BenchmarkHeadingMarker}\n{BenchmarkPassVerdictMarker}\n";
        string stderr = string.Empty;

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertBenchmarkExecutionContract(0, stdout, stderr));
    }

    [Fact]
    public void AssertBenchmarkExecutionContract_WithMultipleVerdicts_Throws()
    {
        string stdout = $"{BenchmarkHeadingMarker}\n{BenchmarkPassVerdictMarker}\n{BenchmarkFailVerdictMarker}\n{BenchmarkSuiteCompleteMarker}\n";
        string stderr = string.Empty;

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertBenchmarkExecutionContract(0, stdout, stderr));
    }

    [Fact]
    public void AssertBenchmarkExecutionContract_WithUnexpectedStderr_Throws()
    {
        string stdout = $"{BenchmarkHeadingMarker}\n{BenchmarkPassVerdictMarker}\n{BenchmarkSuiteCompleteMarker}\n";
        string stderr = "Warning: unexpected diagnostic\n";

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertBenchmarkExecutionContract(0, stdout, stderr));
    }

    [Fact]
    public void AssertBenchmarkExecutionContract_WithOutOfOrderMarkers_Throws()
    {
        string stdout = $"{BenchmarkSuiteCompleteMarker}\n{BenchmarkHeadingMarker}\n{BenchmarkPassVerdictMarker}\n";
        string stderr = string.Empty;

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertBenchmarkExecutionContract(0, stdout, stderr));
    }

    [Fact]
    public async Task Main_WithBenchmarkFlag_RunsAndReturnsValidExitCode()
    {
        // Arrange
        string[] args = ["--benchmark"];

        // Act
        var (exitCode, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        // Assert: 0 = all metrics passed, 1 = some metrics failed (timing-dependent on CI runners).
        // Require benchmark suite completion without errors and exit code agreement with the overall verdict.
        AssertBenchmarkExecutionContract(exitCode, stdout, stderr);
    }

    [Fact]
    public async Task Main_WithUnknownFlag_ReturnsErrorCode()
    {
        string[] args = { "--type", "pdf", "--count", "10", "--output-path", Directory.GetCurrentDirectory(), "--unknown-flag" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Unknown argument or unconsumed value '--unknown-flag'", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithUnknownPositionalValue_ReturnsErrorCode()
    {
        string[] args = { "--type", "pdf", "--count", "10", "--output-path", Directory.GetCurrentDirectory(), "extra_value" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Unknown argument or unconsumed value 'extra_value'", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithUnknownFlagInValuePosition_ReturnsErrorCode()
    {
        string[] args = { "--type", "pdf", "--count", "10", "--output-path", "--unknown-flag" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: --output-path requires a value.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithBenchmarkAndUnknownFlag_BypassesValidationAndRunsBenchmark()
    {
        string[] args = ["--benchmark", "--unknown-flag"];
        var (exitCode, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));
        AssertBenchmarkExecutionContract(exitCode, stdout, stderr);
    }

    [Fact]
    public async Task Main_WithChaosListAndUnknownFlag_BypassesValidationAndReturnsZero()
    {
        string[] args = { "--chaos-list", "--unknown-flag" };
        var (exitCode, stdout, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(0, exitCode);
        Assert.Contains("structured-import-failures", stdout, StringComparison.Ordinal);
        Assert.Contains("All anomaly types enabled at high density for stress testing", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithZipWorkloadAndBenchmarkFlag_ReturnsStandaloneCommandError()
    {
        string[] args = { "--zip-workload", "--benchmark" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: --zip-workload must be a standalone command.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithVersionFlag_PrintsVersionAndReturnsZero()
    {
        // Arrange
        string[] args = { "--version" };
        var (exitCode, output, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(0, exitCode);
        Assert.Contains("Zipper v", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithVersionAndUnknownFlag_ReturnsErrorCode()
    {
        string[] args = { "--version", "--unknown-flag" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Unknown argument or unconsumed value '--version'", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithoutVersionFlag_DoesNotPrintStartupBanner()
    {
        // Arrange — any invocation other than --version must not emit the
        // version banner (REQ-034). Empty args fail fast to the help path,
        // proving banner suppression without touching the filesystem.
        string[] args = [];
        var (_, output, _) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.DoesNotContain("https://github.com/dwojtaszek/zipper/", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithSameSeed_ProducesIdenticalOutputSizes()
    {
        // Arrange
        string tempPath1 = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");
        string tempPath2 = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");

        try
        {
            string[] args1 =
            {
                "--output-path", tempPath1,
                "--count", "10",
                "--type", "pdf",
                "--seed", "42",
                "--with-metadata",
                "--with-text"
            };

            string[] args2 =
            {
                "--output-path", tempPath2,
                "--count", "10",
                "--type", "pdf",
                "--seed", "42",
                "--with-metadata",
                "--with-text"
            };

            // Act
            int exitCode1 = await RunWithRedirectedConsole(() => Program.Main(args1));
            int exitCode2 = await RunWithRedirectedConsole(() => Program.Main(args2));

            // Assert exit codes
            Assert.Equal(0, exitCode1);
            Assert.Equal(0, exitCode2);

            var files1 = Directory.GetFiles(tempPath1, "*.*", SearchOption.AllDirectories)
                                  .Select(f => Path.GetRelativePath(tempPath1, f))
                                  .Where(f => !f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                              !f.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) &&
                                              !f.Contains("_properties.json", StringComparison.OrdinalIgnoreCase))
                                  .OrderBy(n => n, StringComparer.Ordinal).ToList();
            var files2 = Directory.GetFiles(tempPath2, "*.*", SearchOption.AllDirectories)
                                  .Select(f => Path.GetRelativePath(tempPath2, f))
                                  .Where(f => !f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                              !f.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) &&
                                              !f.Contains("_properties.json", StringComparison.OrdinalIgnoreCase))
                                  .OrderBy(n => n, StringComparer.Ordinal).ToList();

            Assert.Equal(files1, files2);

            using var sha256 = System.Security.Cryptography.SHA256.Create();

            foreach (var relFile in files1)
            {
                var file1Path = Path.Combine(tempPath1, relFile);
                var file2Path = Path.Combine(tempPath2, relFile);

                using var fs1 = File.OpenRead(file1Path);
                using var fs2 = File.OpenRead(file2Path);

                // 1. Compare header length
                Assert.Equal(fs1.Length, fs2.Length);

                // 2. Compare first 16 bytes
                var header1 = new byte[Math.Min(16, fs1.Length)];
                var header2 = new byte[Math.Min(16, fs2.Length)];

                _ = fs1.Read(header1, 0, header1.Length);
                _ = fs2.Read(header2, 0, header2.Length);

                Assert.Equal(header1, header2);

                // 3. Compare full file hash
                fs1.Position = 0;
                fs2.Position = 0;

                var hash1 = sha256.ComputeHash(fs1);
                var hash2 = sha256.ComputeHash(fs2);

                Assert.Equal(hash1, hash2);
            }
        }
        finally
        {
            // Cleanup
            if (Directory.Exists(tempPath1))
            {
                Directory.Delete(tempPath1, true);
            }

            if (Directory.Exists(tempPath2))
            {
                Directory.Delete(tempPath2, true);
            }
        }
    }

    [Fact]
    public async Task Main_WithSeedAndTargetZipSize_ProducesIdenticalOutputAndHashes()
    {
        // Arrange
        string tempPath1 = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");
        string tempPath2 = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");

        try
        {
            string[] args1 =
            {
                "--output-path", tempPath1,
                "--count", "5",
                "--type", "pdf",
                "--seed", "123",
                "--target-zip-size", "1MB",
                "--with-metadata"
            };

            string[] args2 =
            {
                "--output-path", tempPath2,
                "--count", "5",
                "--type", "pdf",
                "--seed", "123",
                "--target-zip-size", "1MB",
                "--with-metadata"
            };

            // Act
            int exitCode1 = await RunWithRedirectedConsole(() => Program.Main(args1));
            int exitCode2 = await RunWithRedirectedConsole(() => Program.Main(args2));

            // Assert
            Assert.Equal(0, exitCode1);
            Assert.Equal(0, exitCode2);

            // Find the load file in both outputs
            var datFile1 = Directory.GetFiles(tempPath1, "*.dat").FirstOrDefault();
            var datFile2 = Directory.GetFiles(tempPath2, "*.dat").FirstOrDefault();

            Assert.NotNull(datFile1);
            Assert.NotNull(datFile2);

            var content1 = await File.ReadAllTextAsync(datFile1);
            var content2 = await File.ReadAllTextAsync(datFile2);

            // Entire load file contents must be identical, including columns
            Assert.Equal(content1, content2);

            var zipFile1 = Directory.GetFiles(tempPath1, "*.zip").FirstOrDefault();
            var zipFile2 = Directory.GetFiles(tempPath2, "*.zip").FirstOrDefault();

            Assert.NotNull(zipFile1);
            Assert.NotNull(zipFile2);

            using (var archive1 = System.IO.Compression.ZipFile.OpenRead(zipFile1))
            using (var archive2 = System.IO.Compression.ZipFile.OpenRead(zipFile2))
            {
                var entries1 = archive1.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal).ToList();
                var entries2 = archive2.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal).ToList();

                Assert.Equal(entries1.Count, entries2.Count);
                for (int i = 0; i < entries1.Count; i++)
                {
                    var entry1 = entries1[i];
                    var entry2 = entries2[i];

                    Assert.Equal(entry1.FullName, entry2.FullName);
                    Assert.Equal(entry1.Length, entry2.Length);

                    using var stream1 = entry1.Open();
                    using var stream2 = entry2.Open();

                    var hash1 = System.Security.Cryptography.MD5.HashData(stream1);
                    var hash2 = System.Security.Cryptography.MD5.HashData(stream2);

                    Assert.Equal(hash1, hash2);
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempPath1))
            {
                Directory.Delete(tempPath1, true);
            }

            if (Directory.Exists(tempPath2))
            {
                Directory.Delete(tempPath2, true);
            }
        }
    }

    // -----------------------------------------------------------------------
    // Archive Test workflow dispatch (ticket #844, ADR-0008)
    // -----------------------------------------------------------------------

    private static readonly System.Text.RegularExpressions.Regex FixturePairPattern =
        new("^atc-[0-9a-f]{64}\\.(zip|json)$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));

    [Fact]
    public async Task Main_WithArchiveTestSuite_PublishesPairsAndReturnsZero()
    {
        string tempPath = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");
        try
        {
            string[] args = { "--archive-test-suite", "smoke", "--seed", "42", "--output-path", tempPath };

            int exitCode = await RunWithRedirectedConsole(() => Program.Main(args));
            Assert.Equal(0, exitCode);

            // Flat fixture pairs only: no outer Archive, no subfolders. The smoke suite
            // is the five frozen Case Keys (#834), so exactly ten flat files publish.
            string[] files = Directory.GetFiles(tempPath);
            Assert.Equal(10, files.Length);
            Assert.All(files, file => Assert.Matches(FixturePairPattern, Path.GetFileName(file)));

            // JSON identity and filenames agree.
            foreach (string jsonPath in Directory.GetFiles(tempPath, "*.json"))
            {
                var testCase = ArchiveTests.ArchiveTestJson.Parse(File.ReadAllBytes(jsonPath));
                Assert.Equal(Path.GetFileNameWithoutExtension(jsonPath), testCase.FixtureId);
                Assert.Equal(testCase.FixtureId + ".zip", testCase.Archive.FileName);
                Assert.True(File.Exists(Path.Combine(tempPath, testCase.Archive.FileName)));
            }
        }
        finally
        {
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, true);
            }
        }
    }

    [Fact]
    public async Task Main_WithArchiveTestSuiteAndGenerationFlag_ReturnsOne()
    {
        string[] args = { "--archive-test-suite", "smoke", "--folders", "1", "--output-path", Path.Combine(Directory.GetCurrentDirectory(), $"zipper_{Guid.NewGuid():N}") };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("--archive-test-suite accepts only --archive-test-suite, --archive-test-cases, --seed, and --output-path. Disallowed flag: --folders.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithArchiveTestSuiteAndBenchmarkFlag_ReturnsOne()
    {
        string[] args = { "--archive-test-suite", "smoke", "--benchmark" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("--archive-test-suite cannot be combined with --benchmark or --chaos-list.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithArchiveTestSuiteAndVersionFlag_ReturnsOne()
    {
        // --version only short-circuits as a single argument; combined with the
        // Archive Test workflow it is an unowned flag and the closed set rejects it.
        string[] args = { "--archive-test-suite", "smoke", "--version" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: Unknown argument or unconsumed value '--version'", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithArchiveTestSuiteAndChaosListFlag_ReturnsOne()
    {
        string[] args = { "--archive-test-suite", "smoke", "--chaos-list" };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("--archive-test-suite cannot be combined with --benchmark or --chaos-list.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithArchiveTestCasesWithoutSuite_ReturnsOne()
    {
        string[] args = { "--archive-test-cases", "valid-empty", "--output-path", Path.Combine(Directory.GetCurrentDirectory(), $"zipper_{Guid.NewGuid():N}") };

        var (exitCode, _, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));

        Assert.Equal(1, exitCode);
        Assert.Contains("Error: --archive-test-cases requires --archive-test-suite.", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_WithArchiveTestSuiteRepeatedRunIntoSameDirectory_ReturnsOneAndPreservesFirstRun()
    {
        string tempPath = Path.Combine(TempDir, $"zipper_{Guid.NewGuid():N}");
        try
        {
            string[] args = { "--archive-test-suite", "smoke", "--output-path", tempPath };

            Assert.Equal(0, await RunWithRedirectedConsole(() => Program.Main(args)));
            string[] before = Directory.GetFiles(tempPath).Order(StringComparer.Ordinal).ToArray();
            var beforeBytes = before.Select(File.ReadAllBytes).ToList();

            Assert.Equal(1, await RunWithRedirectedConsole(() => Program.Main(args)));

            string[] after = Directory.GetFiles(tempPath).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(before, after);
            Assert.Equal(beforeBytes, after.Select(File.ReadAllBytes).ToList());
        }
        finally
        {
            if (Directory.Exists(tempPath))
            {
                Directory.Delete(tempPath, true);
            }
        }
    }
}
