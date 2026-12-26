using Xunit;
using Zipper.ArchiveTests;

namespace Zipper.Tests;

public class DocsDriftTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void README_DocumentationIndex_LinksEveryTopLevelGuideAndAdrIndex()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot, "README.md"));
        var start = Array.IndexOf(lines, "## Documentation Index");
        Assert.True(start >= 0, "Missing README Documentation Index.");
        var index = string.Join('\n', lines.Skip(start + 1)
            .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal)));
        var guides = Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md")
            .Select(path => $"docs/{Path.GetFileName(path)}")
            .Append("CI.md")
            .Append("docs/adr/README.md");

        foreach (var guide in guides)
        {
            Assert.Contains($"]({guide})", index);
            Assert.True(File.Exists(Path.Combine(RepoRoot, guide)), $"Missing guide: {guide}");
        }

        foreach (System.Text.RegularExpressions.Match link in System.Text.RegularExpressions.Regex.Matches(
            index,
            @"\]\(([^)#]+?\.md)\)",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1)))
        {
            var target = link.Groups[1].Value;
            Assert.True(File.Exists(Path.Combine(RepoRoot, target)), $"Broken Documentation Index link: {target}");
        }
    }

    [Theory]
    [InlineData("FR-035: Production Manifest Comparison", 157, 163)]
    [InlineData("FR-036: Hash Generation", 165, 169)]
    public void Requirements_ComparisonAndHashRequirements_HaveOwnGroups(string heading, int first, int last)
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot, "Requirements.md"));
        var start = Array.IndexOf(lines, $"### {heading}");
        Assert.True(start >= 0, $"Missing requirement group: {heading}");
        var group = lines.Skip(start + 1).TakeWhile(line => !line.StartsWith("##", StringComparison.Ordinal)).ToArray();

        for (var id = first; id <= last; id++)
        {
            Assert.Contains(group, line => line.StartsWith($"- **REQ-{id}**:", StringComparison.Ordinal));
        }
    }

    private static string FindRepoRoot() => RepoRootFinder.Find();

    [Fact]
    public void README_LoadFileFormat_IncludesXmlAlias()
    {
        var readmePath = Path.Combine(RepoRoot, "README.md");
        var lines = File.ReadAllLines(readmePath);

        var loadFileFormatLine = lines
            .FirstOrDefault(l => l.TrimStart().StartsWith("| `--load-file-format`", StringComparison.Ordinal)
                              && l.IndexOf("dat", StringComparison.Ordinal) >= 0);

        Assert.NotNull(loadFileFormatLine);
        var line = loadFileFormatLine;
        Assert.True(line.IndexOf("xml", StringComparison.OrdinalIgnoreCase) >= 0, $"Expected 'xml' alias in README load-file-format line: {line}");
        Assert.True(line.IndexOf("edrm-xml", StringComparison.OrdinalIgnoreCase) >= 0, $"Expected 'edrm-xml' alias in README load-file-format line: {line}");
    }

    [Fact]
    public void Requirements_REQ186_CrossRef_DoesNotPointToPostGenerationValidation()
    {
        var reqPath = Path.Combine(RepoRoot, "Requirements.md");
        var lines = File.ReadAllLines(reqPath);

        var req186Line = lines.FirstOrDefault(l => l.StartsWith("- **REQ-186**:", StringComparison.Ordinal));
        Assert.NotNull(req186Line);

        Assert.True(req186Line.IndexOf("REQ-148", StringComparison.Ordinal) < 0, $"REQ-186 should not cite REQ-148: {req186Line}");
        Assert.True(req186Line.IndexOf("FR-023", StringComparison.Ordinal) >= 0, $"REQ-186 should cite FR-023: {req186Line}");
        Assert.True(req186Line.IndexOf("§8.2", StringComparison.Ordinal) >= 0, $"REQ-186 should cite §8.2: {req186Line}");
    }

    [Fact]
    public void README_CompressionRow_MarksDeflate64AsNotYetSupported()
    {
        var readmePath = Path.Combine(RepoRoot, "README.md");
        var lines = File.ReadAllLines(readmePath);

        // Anchor on the Quick Reference table-row format. Matching any line that mentions both
        // "--compression" and "store" would pick up a usage example elsewhere in the README,
        // which does not carry the argument's value list.
        var compressionLine = lines
            .FirstOrDefault(l => l.TrimStart().StartsWith("| `--compression`", StringComparison.Ordinal));

        Assert.NotNull(compressionLine);
        var line = compressionLine;
        Assert.True(line.IndexOf("deflate64", StringComparison.OrdinalIgnoreCase) >= 0, $"Expected 'deflate64' mentioned in README compression line: {line}");
        Assert.Contains("`store`, `deflate`, `bzip2` (`deflate64` planned", line, StringComparison.Ordinal);
        Assert.True(line.IndexOf("planned", StringComparison.OrdinalIgnoreCase) >= 0
            || line.IndexOf("not yet supported", StringComparison.OrdinalIgnoreCase) >= 0,
            $"Expected deflate64 marked planned/unsupported in README compression line: {line}");
    }

    [Fact]
    public void Architecture_ProductionSet_LoadFileDelegation_UsesOrchestrator()
    {
        var archPath = Path.Combine(RepoRoot, "docs", "architecture.md");
        var content = File.ReadAllText(archPath);

        Assert.True(content.IndexOf("ProductionSetOrchestrator", StringComparison.Ordinal) >= 0, "architecture.md should reference ProductionSetOrchestrator for Production Set load-file delegation.");
        Assert.True(content.IndexOf("PSG --> LFO", StringComparison.Ordinal) < 0, "architecture.md should not show PSG --> LFO; PSG is a thin facade.");
    }

    [Fact]
    public void ArchiveTestSuiteOptions_DocumentEverySupportedSuite()
    {
        var supported = ArchiveTestCatalog.SupportedSuites;
        Assert.NotEmpty(supported);
        var option = $"<{string.Join("|", supported)}>";
        var readmeRow = Assert.Single(File.ReadLines(Path.Combine(RepoRoot, "README.md")),
            line => line.StartsWith("| `--archive-test-suite`", StringComparison.Ordinal));
        Assert.Contains(string.Join(", ", supported.Select(suite => $"`{suite}`")), readmeRow);

        var requirement = Assert.Single(File.ReadLines(Path.Combine(RepoRoot, "Requirements.md")),
            line => line.StartsWith("- **REQ-208**:", StringComparison.Ordinal));
        Assert.Contains($"--archive-test-suite {option}", requirement);

        var docs = File.ReadAllText(Path.Combine(RepoRoot, "docs", "archive-test-suites.md"));
        Assert.Contains($"--archive-test-suite {option}", docs);
        foreach (var suite in supported)
        {
            Assert.Contains($"  - `{suite}` —", docs);
        }
    }

    [Fact]
    public void ArchiveTestSuites_ExpectationFileSchema_DocumentsCodecAndWireMethodFields()
    {
        var docs = File.ReadAllText(Path.Combine(RepoRoot, "docs", "archive-test-suites.md"));
        Assert.Contains("localHeaderMethod", docs);
        Assert.Contains("centralDirectoryMethod", docs);
        Assert.Contains("payloadCodec", docs);
        Assert.Contains("stored", docs);
        Assert.Contains("deflate", docs);
        Assert.Contains("deflate64", docs);
        Assert.Contains("bzip2", docs);
        Assert.Contains("unknown", docs);
        Assert.Contains("omitted for directories", docs);
    }

    [Fact]
    public void Requirements_Section8ColumnLists_IncludesCompressionMethod()
    {
        var reqPath = Path.Combine(RepoRoot, "Requirements.md");
        var content = File.ReadAllText(reqPath);

        Assert.Contains("Compression Method", content);
        Assert.Contains("COMPRESSION_METHOD", content);
        Assert.Contains("COMPRESSION METHOD", content);
    }

    [Fact]
    public void UbiquitousLanguage_RecentTerminology_ContainsNewTerms()
    {
        var langPath = Path.Combine(RepoRoot, "UBIQUITOUS_LANGUAGE.md");
        var content = File.ReadAllText(langPath);

        Assert.Contains("**Archive Test Suite**", content);
        Assert.Contains("**Mutation**", content);
        Assert.Contains("**Reader Profile**", content);
        Assert.Contains("**Capability Profile**", content);
        Assert.Contains("**Frozen Test Vector**", content);
        Assert.Contains("**Collection Metadata**", content);
        Assert.Contains("**Document Family**", content);
        Assert.Contains("**Compression Method**", content);
        Assert.Contains("**Local Header Method**", content);
        Assert.Contains("**Central Directory Method**", content);
        Assert.Contains("**Payload Codec**", content);
        Assert.Contains("**Field Naming Convention**", content);
        Assert.Contains("**New Production Manifest**", content);
        Assert.Contains("**Volume Membership**", content);
        Assert.Contains("**Production Metadata Budget**", content);
        Assert.Contains("**Validation Report**", content);
        Assert.Contains("**Shape File**", content);
        Assert.Contains("**Shape Review**", content);
    }

    [Fact]
    public void AuditFileDefinitions_CoverEveryGenerationMode()
    {
        var languageLines = File.ReadAllLines(Path.Combine(RepoRoot, "UBIQUITOUS_LANGUAGE.md"));
        var auditRow = Assert.Single(languageLines, l => l.StartsWith("| **Audit File**", StringComparison.Ordinal));
        Assert.Contains("every generation mode", auditRow);
        Assert.Contains("Standard Mode", auditRow);
        Assert.Contains("Loadfile-Only Mode", auditRow);
        Assert.Contains("Production Set", auditRow);

        var requirement = Assert.Single(File.ReadAllLines(Path.Combine(RepoRoot, "Requirements.md")),
            l => l.StartsWith("- **REQ-090**:", StringComparison.Ordinal));
        Assert.Contains("Every generation mode", requirement);
        Assert.Contains("When the Chaos Engine injects anomalies", requirement);
        Assert.Contains("chaos anomaly manifest", requirement);

        var auditWriterSource = File.ReadAllText(Path.Combine(RepoRoot, "src", "LoadFileAuditWriter.cs"));
        Assert.DoesNotContain("for loadfile-only mode", auditWriterSource, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("only in loadfile-only mode", auditWriterSource, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("every generation mode", auditWriterSource);

        var advancedGuide = File.ReadAllText(Path.Combine(RepoRoot, "docs", "advanced-guide.md"));
        Assert.DoesNotContain("Loadfile-Only Audit File", advancedGuide);
        Assert.Contains("Written with every generated Load File in every generation mode", advancedGuide);
    }

    [Fact]
    public void Architecture_ComponentMapAndOverview_DocumentsTwelveModulesAndValidationOrchestrator()
    {
        var archPath = Path.Combine(RepoRoot, "docs", "architecture.md");
        var content = File.ReadAllText(archPath);

        Assert.Contains("all fourteen", content);
        Assert.Contains("ValidationOrchestrator", content);
    }

    [Fact]
    public void TestsReadme_E2eScriptIndex_IsInSyncWithRunTestsSh()
    {
        var runTestsShPath = Path.Combine(RepoRoot, "tests", "run-tests.sh");
        var runTestsLines = File.ReadAllLines(runTestsShPath);

        var invokedWithBatParity = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in runTestsLines)
        {
            var line = rawLine.TrimStart();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var match = System.Text.RegularExpressions.Regex.Match(
                line,
                @"bash \./tests/(test-[a-zA-Z0-9._-]+)\.sh",
                System.Text.RegularExpressions.RegexOptions.None,
                TimeSpan.FromSeconds(1));

            if (match.Success)
            {
                var scriptName = match.Groups[1].Value;
                var batPath = Path.Combine(RepoRoot, "tests", $"{scriptName}.bat");
                if (File.Exists(batPath))
                {
                    invokedWithBatParity.Add(scriptName);
                }
            }
        }

        Assert.NotEmpty(invokedWithBatParity);

        var readmePath = Path.Combine(RepoRoot, "tests", "README.md");
        var readmeLines = File.ReadAllLines(readmePath);

        var indexedScripts = new SortedSet<string>(StringComparer.Ordinal);
        var inIndexSection = false;
        foreach (var rawLine in readmeLines)
        {
            var line = rawLine.TrimStart();
            if (line.StartsWith("## E2E Script Index", StringComparison.Ordinal))
            {
                inIndexSection = true;
                continue;
            }

            if (inIndexSection && line.StartsWith("## ", StringComparison.Ordinal))
            {
                break;
            }

            if (inIndexSection && line.StartsWith('|'))
            {
                if (line.StartsWith("| Script", StringComparison.OrdinalIgnoreCase) || line.StartsWith("|---", StringComparison.Ordinal))
                {
                    continue;
                }

                var match = System.Text.RegularExpressions.Regex.Match(
                    line,
                    @"^\|\s*`([^`]+)`\s*\|",
                    System.Text.RegularExpressions.RegexOptions.None,
                    TimeSpan.FromSeconds(1));
                if (match.Success)
                {
                    indexedScripts.Add(match.Groups[1].Value);
                }
            }
        }

        Assert.NotEmpty(indexedScripts);

        var missingInReadme = invokedWithBatParity.Except(indexedScripts).ToList();
        var extraInReadme = indexedScripts.Except(invokedWithBatParity).ToList();

        Assert.True(missingInReadme.Count == 0, $"Scripts called by run-tests.sh with .bat parity missing from tests/README.md: {string.Join(", ", missingInReadme)}");
        Assert.True(extraInReadme.Count == 0, $"Scripts listed in tests/README.md not called by run-tests.sh with .bat parity: {string.Join(", ", extraInReadme)}");
    }

    [Fact]
    public void Requirements_Section17_ContainsHelpTextGeneratorContractNote()
    {
        var reqPath = Path.Combine(RepoRoot, "Requirements.md");
        var content = File.ReadAllText(reqPath);
        Assert.Contains("HelpTextGenerator", content);
        Assert.Contains("CLI Help Text Contract", content);
    }

    [Fact]
    public void TraceabilityManifest_ContainsMappingsForReverseCoverageSeams()
    {
        var tsvPath = Path.Combine(RepoRoot, "tests", "req-traceability.tsv");
        var lines = File.ReadAllLines(tsvPath);

        string[] requiredSeams =
        [
            "ArchiveCombinedCaseTests.",
            "ArchiveCompatibilityCaseTests.",
            "ArchiveStructureCaseTests.",
            "ArchivePathPolicyCaseTests.",
            "ArchiveResourceCaseTests.",
            "ArchiveFixtureLayoutTests.",
            "ArchiveTestCodecTests.",
            "ArchiveTestJsonTests.",
            "Deflate64LongMatchTests.",
            "ColumnCountValidatorTests.",
            "LineEndingValidatorTests.",
            "OptBoundaryValidatorTests.",
            "StandardModeTests.",
            "ChaosEngineBuilderTests.",
            "EmailFactoryTests.",
            "ProductionSetOrchestratorTests.",
            "HelpTextGeneratorTests.",
        ];

        foreach (var seam in requiredSeams)
        {
            var matched = lines.Any(line =>
            {
                var parts = line.Split('\t');
                return parts.Length >= 3 && parts[1] == "unit" && parts[2].StartsWith(seam, StringComparison.Ordinal);
            });

            Assert.True(matched, $"req-traceability.tsv should contain unit test reference for seam: {seam}");
        }
    }

    [Fact]
    public void TraceabilityManifest_REQ030_MapsToLiveVersionTestsAndRetiresComputeVersion()
    {
        var tsvPath = Path.Combine(RepoRoot, "tests", "req-traceability.tsv");
        var lines = File.ReadAllLines(tsvPath);

        var req030Lines = lines.Where(l => l.StartsWith("REQ-030\t", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(req030Lines);
        Assert.DoesNotContain(req030Lines, l => l.Contains("test-compute-version.sh"));
        Assert.Contains(req030Lines, l => l.Contains("test-build-version.sh"));
        Assert.Contains(req030Lines, l => l.Contains("ci/test_release.py"));

        var computeVersionScript = Path.Combine(RepoRoot, ".github", "scripts", "compute-version.sh");
        var computeVersionTest = Path.Combine(RepoRoot, "tests", "test-compute-version.sh");
        Assert.False(File.Exists(computeVersionScript), ".github/scripts/compute-version.sh should be retired");
        Assert.False(File.Exists(computeVersionTest), "tests/test-compute-version.sh should be retired");

        var testsReadmePath = Path.Combine(RepoRoot, "tests", "README.md");
        var testsReadme = File.ReadAllText(testsReadmePath);
        Assert.DoesNotContain("test-compute-version.sh", testsReadme);
    }

    [Fact]
    public void RunTestsBat_HasExplicitEntryPointBeforeHelperSubroutines()
    {
        var runTestsBatPath = Path.Combine(RepoRoot, "tests", "run-tests.bat");
        var lines = File.ReadAllLines(runTestsBatPath);

        int firstLabelIndex = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith(':') && !trimmed.StartsWith("::", StringComparison.Ordinal))
            {
                firstLabelIndex = i;
                break;
            }
        }

        Assert.True(firstLabelIndex > 0, "run-tests.bat must have at least one subroutine label.");

        bool hasGotoMain = false;
        for (int i = 0; i < firstLabelIndex; i++)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(lines[i], @"^\s*goto\s+:?main\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                hasGotoMain = true;
                break;
            }
        }

        Assert.True(hasGotoMain, $"run-tests.bat must contain 'goto :main' before label '{lines[firstLabelIndex].Trim()}' at line {firstLabelIndex + 1} (#1405).");

        int mainLabelIndex = -1;
        int endOfTestsIndex = -1;
        int firstCaseIndex = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^:main\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                if (mainLabelIndex < 0)
                {
                    mainLabelIndex = i;
                }
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^:end_of_tests\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                if (endOfTestsIndex < 0)
                {
                    endOfTestsIndex = i;
                }
            }
            if (System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"call\s+:run_test_case\s+""Test Case 1:", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                if (firstCaseIndex < 0)
                {
                    firstCaseIndex = i;
                }
            }
        }

        Assert.True(mainLabelIndex >= 0, "run-tests.bat must contain a ':main' label.");
        Assert.True(endOfTestsIndex > mainLabelIndex, "run-tests.bat must contain ':end_of_tests' after ':main'.");
        Assert.True(firstCaseIndex >= 0, "run-tests.bat must contain 'Test Case 1'.");
        Assert.True(mainLabelIndex < firstCaseIndex, "':main' label must appear before Test Case 1 in run-tests.bat.");

        // Check that no helper subroutines terminating with goto :eof or exit /b are placed between :main and :end_of_tests
        var terminatingSubroutines = new List<string>();
        for (int i = mainLabelIndex + 1; i < endOfTestsIndex; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith(':') && !trimmed.StartsWith("::", StringComparison.Ordinal))
            {
                for (int j = i + 1; j < endOfTestsIndex; j++)
                {
                    var forwardTrimmed = lines[j].TrimStart();
                    if (forwardTrimmed.StartsWith(':') && !forwardTrimmed.StartsWith("::", StringComparison.Ordinal))
                    {
                        break;
                    }
                    if (System.Text.RegularExpressions.Regex.IsMatch(forwardTrimmed, @"^(goto\s*:?eof|exit\s*/b|exit\s+[0-9]+)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                    {
                        terminatingSubroutines.Add(trimmed);
                        break;
                    }
                }
            }
        }

        Assert.Empty(terminatingSubroutines);
    }

    [Fact]
    public void Markdown_RelativeLinksAndAnchors_ExpectedAllResolve()
    {
        var markdownFiles = new List<string>
        {
            Path.Combine(RepoRoot, "AGENTS.md"),
            Path.Combine(RepoRoot, "CLAUDE.md"),
            Path.Combine(RepoRoot, "REVIEW.md"),
            Path.Combine(RepoRoot, "README.md"),
            Path.Combine(RepoRoot, "CI.md"),
            Path.Combine(RepoRoot, "Requirements.md"),
            Path.Combine(RepoRoot, "UBIQUITOUS_LANGUAGE.md"),
        };
        markdownFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md"));
        markdownFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs", "adr"), "*.md"));
        foreach (var skillsRel in new[]
        {
            Path.Combine(".factory", "skills"),
            Path.Combine(".agents", "skills"),
            Path.Combine(".claude", "skills"),
        })
        {
            var skillsRoot = Path.Combine(RepoRoot, skillsRel);
            if (Directory.Exists(skillsRoot))
            {
                markdownFiles.AddRange(Directory.GetFiles(skillsRoot, "SKILL.md", SearchOption.AllDirectories));
            }
        }

        var anchorsByFile = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        HashSet<string> GetAnchors(string path)
        {
            if (!anchorsByFile.TryGetValue(path, out var anchors))
            {
                anchors = new HashSet<string>(StringComparer.Ordinal);
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                var inFence = false;
                foreach (var line in File.ReadLines(path))
                {
                    if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                    {
                        inFence = !inFence;
                        continue;
                    }
                    if (inFence)
                    {
                        continue;
                    }

                    var headingMatch = System.Text.RegularExpressions.Regex.Match(
                        line,
                        @"^#{1,6}\s+(.+?)\s*$",
                        System.Text.RegularExpressions.RegexOptions.None,
                        TimeSpan.FromSeconds(1));
                    if (!headingMatch.Success)
                    {
                        continue;
                    }

                    var heading = headingMatch.Groups[1].Value;
                    heading = System.Text.RegularExpressions.Regex.Replace(
                        heading,
                        @"\[([^\]]+)\]\([^)]+\)",
                        "$1",
                        System.Text.RegularExpressions.RegexOptions.None,
                        TimeSpan.FromSeconds(1));
                    heading = heading.Replace("`", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
                    var slug = System.Text.RegularExpressions.Regex.Replace(
                        heading,
                        @"[^\p{L}\p{N} _-]",
                        string.Empty,
                        System.Text.RegularExpressions.RegexOptions.None,
                        TimeSpan.FromSeconds(1)).Replace(' ', '-');

                    if (counts.TryGetValue(slug, out var seen))
                    {
                        counts[slug] = seen + 1;
                        anchors.Add($"{slug}-{seen}");
                    }
                    else
                    {
                        counts[slug] = 1;
                        anchors.Add(slug);
                    }
                }

                anchorsByFile[path] = anchors;
            }

            return anchors;
        }

        var failures = new List<string>();
        foreach (var file in markdownFiles)
        {
            var raw = File.ReadAllText(file);
            var stripped = System.Text.RegularExpressions.Regex.Replace(
                raw,
                @"```.*?```",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline,
                TimeSpan.FromSeconds(2));
            var codeSpans = System.Text.RegularExpressions.Regex.Matches(
                    stripped,
                    @"`[^`\r\n]+`",
                    System.Text.RegularExpressions.RegexOptions.None,
                    TimeSpan.FromSeconds(1))
                .Select(m => (Start: m.Index, End: m.Index + m.Length))
                .ToList();

            foreach (System.Text.RegularExpressions.Match link in System.Text.RegularExpressions.Regex.Matches(
                stripped,
                @"\[[^\]]+\]\(([^)\s]+)\)",
                System.Text.RegularExpressions.RegexOptions.None,
                TimeSpan.FromSeconds(1)))
            {
                var linkStart = link.Index;
                var linkEnd = link.Index + link.Length;
                if (codeSpans.Any(span => span.Start <= linkStart && span.End >= linkEnd))
                {
                    continue;
                }
                var target = link.Groups[1].Value;
                if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var hashIndex = target.IndexOf('#', StringComparison.Ordinal);
                var filePart = hashIndex >= 0 ? target[..hashIndex] : target;
                var fragment = hashIndex >= 0 ? target[(hashIndex + 1)..] : string.Empty;

                var targetPath = string.IsNullOrEmpty(filePart)
                    ? Path.GetFullPath(file)
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, filePart));

                var relSource = Path.GetRelativePath(RepoRoot, file);
                if (!File.Exists(targetPath) && !Directory.Exists(targetPath))
                {
                    failures.Add($"{relSource}: missing link target '{target}'");
                    continue;
                }

                if (!string.IsNullOrEmpty(fragment)
                    && string.Equals(Path.GetExtension(targetPath), ".md", StringComparison.OrdinalIgnoreCase)
                    && !GetAnchors(targetPath).Contains(fragment))
                {
                    failures.Add($"{relSource}: missing anchor '#{fragment}' in '{target}'");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void MarkdownAndSkills_WorkflowAndScriptReferences_AllExistOnDisk()
    {
        var files = new List<string>
        {
            Path.Combine(RepoRoot, "AGENTS.md"),
            Path.Combine(RepoRoot, "CLAUDE.md"),
            Path.Combine(RepoRoot, "REVIEW.md"),
            Path.Combine(RepoRoot, "README.md"),
            Path.Combine(RepoRoot, "CI.md"),
        };
        files.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md", SearchOption.AllDirectories));
        foreach (var skillsRel in new[]
        {
            Path.Combine(".factory", "skills"),
            Path.Combine(".agents", "skills"),
            Path.Combine(".claude", "skills"),
        })
        {
            var skillsRoot = Path.Combine(RepoRoot, skillsRel);
            if (Directory.Exists(skillsRoot))
            {
                files.AddRange(Directory.GetFiles(skillsRoot, "SKILL.md", SearchOption.AllDirectories));
            }
        }

        var failures = FindMissingWorkflowAndScriptReferences(RepoRoot, files);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void FindMissingWorkflowAndScriptReferences_MissingScriptInNestedDoc_ReportsFailure()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zipper-doc-ref-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRoot, "docs", "nested"));
        try
        {
            var nestedDoc = Path.Combine(tempRoot, "docs", "nested", "guide.md");
            File.WriteAllText(nestedDoc, "Run `tests/missing-script.sh` and `.github/workflows/missing.yml`.");
            var docsFiles = Directory.GetFiles(Path.Combine(tempRoot, "docs"), "*.md", SearchOption.AllDirectories);
            var failures = FindMissingWorkflowAndScriptReferences(tempRoot, docsFiles);
            Assert.Equal(2, failures.Count);
            Assert.Contains(failures, f => f.Contains("docs/nested/guide.md") && f.Contains("tests/missing-script.sh"));
            Assert.Contains(failures, f => f.Contains("docs/nested/guide.md") && f.Contains(".github/workflows/missing.yml"));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static List<string> FindMissingWorkflowAndScriptReferences(string repoRoot, IEnumerable<string> files)
    {
        var failures = new List<string>();
        var refPattern = new System.Text.RegularExpressions.Regex(
            @"(?<![A-Za-z0-9_./-])(\.github/workflows/[A-Za-z0-9_.-]+\.yml|tests/[A-Za-z0-9_./-]+\.(?:sh|bat|py)|tools/typesafe-audit/[A-Za-z0-9_./-]+\.py)\b",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1));

        foreach (var file in files)
        {
            var relSource = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match match in refPattern.Matches(text))
            {
                var relTarget = match.Groups[1].Value;
                if (!File.Exists(Path.Combine(repoRoot, relTarget)))
                {
                    failures.Add($"{relSource}: missing referenced workflow/script '{relTarget}'");
                }
            }
        }

        return failures;
    }

    [Fact]
    public void DocsScriptsAndConfig_RepoPathReferences_AllExistOnDisk()
    {
        var markdownFiles = new List<string>
        {
            Path.Combine(RepoRoot, "AGENTS.md"),
            Path.Combine(RepoRoot, "CLAUDE.md"),
            Path.Combine(RepoRoot, "REVIEW.md"),
            Path.Combine(RepoRoot, "README.md"),
            Path.Combine(RepoRoot, "CI.md"),
            Path.Combine(RepoRoot, "Requirements.md"),
            Path.Combine(RepoRoot, "UBIQUITOUS_LANGUAGE.md"),
            Path.Combine(RepoRoot, "tests", "README.md"),
            Path.Combine(RepoRoot, ".zipper-runner", "README.md"),
        };
        markdownFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "docs"), "*.md", SearchOption.AllDirectories));

        var operationalFiles = new List<string>
        {
            Path.Combine(RepoRoot, "ruff.toml"),
            Path.Combine(RepoRoot, ".zipper-runner", "runner.py"),
        };
        operationalFiles.AddRange(Directory.GetFiles(Path.Combine(RepoRoot, "tests"), "*.sh", SearchOption.TopDirectoryOnly));

        var failures = FindMissingRepoPathReferences(RepoRoot, markdownFiles, operationalFiles);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void FindMissingRepoPathReferences_ReportsDanglingSkillDocAndScriptPaths()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zipper-repo-ref-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRoot, "docs"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "tests"));
        try
        {
            var doc = Path.Combine(tempRoot, "docs", "guide.md");
            var script = Path.Combine(tempRoot, "tests", "run.sh");
            var ruff = Path.Combine(tempRoot, "ruff.toml");
            File.WriteAllText(doc, "See `.claude/skills/foo/SKILL.md` and `src/Zipper.Tests/MissingTests.cs`.");
            File.WriteAllText(script, "# Spec: docs/superpowers/specs/missing.md\n./.agents/skills/autoreview/validators/line-validator.sh\n");
            File.WriteAllText(ruff, "include = [\".agents/**/*.py\"]\n");

            var failures = FindMissingRepoPathReferences(tempRoot, [doc], [script, ruff]);

            Assert.Equal(5, failures.Count);
            Assert.Contains(failures, f => f.Contains("docs/guide.md") && f.Contains(".claude/skills/foo/SKILL.md"));
            Assert.Contains(failures, f => f.Contains("docs/guide.md") && f.Contains("src/Zipper.Tests/MissingTests.cs"));
            Assert.Contains(failures, f => f.Contains("tests/run.sh") && f.Contains("docs/superpowers/specs/missing.md"));
            Assert.Contains(failures, f => f.Contains("tests/run.sh") && f.Contains(".agents/skills/autoreview/validators/line-validator.sh"));
            Assert.Contains(failures, f => f.Contains("ruff.toml") && f.Contains(".agents/**/*.py"));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static List<string> FindMissingRepoPathReferences(
        string repoRoot,
        IEnumerable<string> markdownFiles,
        IEnumerable<string> operationalFiles)
    {
        var failures = new List<string>();
        var backtickedPathPattern = new System.Text.RegularExpressions.Regex(
            @"`((?:\.agents|\.claude|\.factory|\.github|\.ratchet|docs|specs|src|tests|tools)/[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*\.[A-Za-z0-9]+)`",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1));
        var retiredTreePattern = new System.Text.RegularExpressions.Regex(
            @"(?<![A-Za-z0-9_-])(?:\./)?((?:\.agents|\.claude|\.factory|docs/superpowers)/[A-Za-z0-9_.*-]+(?:/[A-Za-z0-9_.*-]+)*)",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1));

        foreach (var file in markdownFiles)
        {
            if (!File.Exists(file))
            {
                continue;
            }

            var relSource = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var sourceDir = Path.GetDirectoryName(file)!;
            var stripped = System.Text.RegularExpressions.Regex.Replace(
                File.ReadAllText(file),
                @"```.*?```",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline,
                TimeSpan.FromSeconds(2));

            foreach (System.Text.RegularExpressions.Match match in backtickedPathPattern.Matches(stripped))
            {
                var relTarget = match.Groups[1].Value;
                if (relTarget.Contains("..", StringComparison.Ordinal))
                {
                    continue;
                }

                var repoCandidate = Path.Combine(repoRoot, relTarget);
                var localCandidate = Path.Combine(sourceDir, relTarget);
                if (!File.Exists(repoCandidate) && !Directory.Exists(repoCandidate)
                    && !File.Exists(localCandidate) && !Directory.Exists(localCandidate))
                {
                    failures.Add($"{relSource}: missing referenced path '{relTarget}'");
                }
            }
        }

        foreach (var file in operationalFiles)
        {
            if (!File.Exists(file))
            {
                continue;
            }

            var relSource = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match match in retiredTreePattern.Matches(text))
            {
                var relTarget = match.Groups[1].Value;
                var concretePrefix = relTarget.Split('*')[0].TrimEnd('/');
                var candidate = Path.Combine(repoRoot, concretePrefix);
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    failures.Add($"{relSource}: missing referenced path '{relTarget}'");
                }
            }
        }

        return failures;
    }
}

