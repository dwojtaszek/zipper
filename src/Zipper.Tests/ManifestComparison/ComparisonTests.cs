using System.Text.Json;
using Xunit;
using Zipper.Config;

namespace Zipper.Tests;

[Collection("ConsoleTests")]
public class ComparisonTests
{
    private string CreateTempProductionSet(
        string tempDir,
        string productionId,
        string batesStart,
        string batesEnd,
        string batesPrefix,
        int batesDigits,
        List<(string Bates, string DocId, string Path, string Hash, string Volume)> records)
    {
        var prodDir = Path.Combine(tempDir, productionId);
        Directory.CreateDirectory(prodDir);
        Directory.CreateDirectory(Path.Combine(prodDir, "DATA"));

        var datPath = Path.Combine(prodDir, "DATA", "loadfile.dat");
        using (var sw = new StreamWriter(datPath, false, System.Text.Encoding.UTF8))
        {
            sw.Write('\xfe'); sw.Write("BATES_NUMBER"); sw.Write("\xfe\x14\xfe");
            sw.Write("DOCID"); sw.Write("\xfe\x14\xfe");
            sw.Write("NATIVE_PATH"); sw.Write("\xfe\x14\xfe");
            sw.Write("MD5HASH"); sw.Write("\xfe\x14\xfe");
            sw.Write("VOLUME"); sw.Write('\xfe');
            sw.Write("\r\n");

            foreach (var r in records)
            {
                sw.Write('\xfe'); sw.Write(r.Bates); sw.Write("\xfe\x14\xfe");
                sw.Write(r.DocId); sw.Write("\xfe\x14\xfe");
                sw.Write(r.Path); sw.Write("\xfe\x14\xfe");
                sw.Write(r.Hash); sw.Write("\xfe\x14\xfe");
                sw.Write(r.Volume); sw.Write('\xfe');
                sw.Write("\r\n");
            }
        }

        var manifest = new
        {
            productionDate = DateTime.UtcNow.ToString("o"),
            productionId = productionId,
            batesNumberStart = batesStart,
            batesNumberEnd = batesEnd,
            batesRangeMode = "continuous",
            batesRange = new
            {
                start = batesStart,
                end = batesEnd,
                prefix = batesPrefix,
                digits = batesDigits
            },
            nativeFileCount = (long)records.Count,
            volumeCount = 1,
            volumeSize = 1000,
            directories = new
            {
                data = "DATA",
                natives = "NATIVES"
            },
            loadFiles = new
            {
                dat = "DATA/loadfile.dat"
            },
            settings = new
            {
                encoding = "UTF-8",
                columnDelimiter = "ascii:20",
                quoteDelimiter = "ascii:254"
            }
        };

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(prodDir, "_manifest.json"), json);

        return Path.Combine(prodDir, "_manifest.json");
    }

    [Fact]
    public async Task Compare_ReplacementMode_IdentifiesChangesCorrectly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var oldRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"),
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2", "VOL001"),
                ("PR000003", "DOC003", "NATIVES/VOL001/doc3.pdf", "hash3", "VOL001")
            };

            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"), // Unchanged
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2_modified", "VOL001"), // Changed (hash changed)
                ("PR000004", "DOC003", "NATIVES/VOL001/doc3.pdf", "hash3", "VOL001"), // Replaced (same DOCID, different bates)
                ("PR000005", "DOC005", "NATIVES/VOL001/doc5.pdf", "hash5", "VOL001")  // Added
            };

            var oldManifest = CreateTempProductionSet(tempDir, "ProdOld", "PR000001", "PR000003", "PR", 6, oldRecords);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000001", "PR000005", "PR", 6, newRecords);

            var reportPath = Path.Combine(tempDir, "report.json");

            // Act
            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{oldManifest},{newManifest}",
                "replacement",
                reportPath);

            // Assert
            Assert.True(success);
            Assert.True(File.Exists(reportPath));

            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            Assert.Equal("replacement", root.GetProperty("comparisonMode").GetString());
            var summary = root.GetProperty("summary");
            Assert.Equal(3, summary.GetProperty("totalPriorRecords").GetInt32());
            Assert.Equal(4, summary.GetProperty("totalNewRecords").GetInt32());
            Assert.Equal(1, summary.GetProperty("addedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("removedCount").GetInt32()); // DOC003 is replaced, not removed
            Assert.Equal(1, summary.GetProperty("unchangedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("changedCount").GetInt32()); // DOC002 is changed
            Assert.Equal(1, summary.GetProperty("replacedCount").GetInt32()); // DOC003 is replaced
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_SupplementalMode_IdentifiesDuplicateBatesNumbers()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var oldRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"),
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2", "VOL001")
            };

            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000002", "DOC003", "NATIVES/VOL001/doc3.pdf", "hash3", "VOL001"), // Bates overlap
                ("PR000003", "DOC004", "NATIVES/VOL001/doc4.pdf", "hash4", "VOL001")
            };

            var oldManifest = CreateTempProductionSet(tempDir, "ProdOld", "PR000001", "PR000002", "PR", 6, oldRecords);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000002", "PR000003", "PR", 6, newRecords);

            var reportPath = Path.Combine(tempDir, "report.json");

            // Act
            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{oldManifest},{newManifest}",
                "supplemental",
                reportPath);

            // Assert
            // It should write the report even if there are duplicates/overlaps, but success could be false or true depending on policy.
            // Let's assert it completed and we got the details.
            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            var summary = root.GetProperty("summary");
            Assert.True(summary.GetProperty("duplicateCount").GetInt32() > 0);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_ReproductionMode_IdentifiesChangesAndBatesMatches()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var oldRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"),
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2", "VOL001")
            };

            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"),
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2_modified", "VOL001") // Changed
            };

            var oldManifest = CreateTempProductionSet(tempDir, "ProdOld", "PR000001", "PR000002", "PR", 6, oldRecords);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000001", "PR000002", "PR", 6, newRecords);

            var reportPath = Path.Combine(tempDir, "report.json");

            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{oldManifest},{newManifest}",
                "reproduction",
                reportPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            var summary = root.GetProperty("summary");
            Assert.Equal(1, summary.GetProperty("unchangedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("changedCount").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_SkippedBatesNumbers_IdentifiesGaps()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var oldRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"),
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2", "VOL001")
            };

            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000004", "DOC003", "NATIVES/VOL001/doc3.pdf", "hash3", "VOL001"), // PR000003 skipped
                ("PR000005", "DOC004", "NATIVES/VOL001/doc4.pdf", "hash4", "VOL001")
            };

            var oldManifest = CreateTempProductionSet(tempDir, "ProdOld", "PR000001", "PR000002", "PR", 6, oldRecords);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000004", "PR000005", "PR", 6, newRecords);

            var reportPath = Path.Combine(tempDir, "report.json");

            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{oldManifest},{newManifest}",
                "supplemental",
                reportPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            var batesAnalysis = root.GetProperty("batesAnalysis");
            var gaps = batesAnalysis.GetProperty("gaps");
            Assert.True(gaps.GetArrayLength() > 0);

            var gapStart = gaps[0].GetProperty("start").GetString();
            var gapEnd = gaps[0].GetProperty("end").GetString();
            Assert.Equal("PR000003", gapStart);
            Assert.Equal("PR000003", gapEnd);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_MissingHashBehavior_DoesNotThrow()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var oldRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "", "VOL001")
            };

            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "", "VOL001")
            };

            var oldManifest = CreateTempProductionSet(tempDir, "ProdOld", "PR000001", "PR000001", "PR", 6, oldRecords);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000001", "PR000001", "PR", 6, newRecords);

            var reportPath = Path.Combine(tempDir, "report.json");

            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{oldManifest},{newManifest}",
                "replacement",
                reportPath);

            Assert.True(success);
            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            var summary = root.GetProperty("summary");
            Assert.Equal(1, summary.GetProperty("unchangedCount").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_E2EGeneratedManifests_VerifiesSuccessfully()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var outputA = Path.Combine(tempDir, "SetA");
            Directory.CreateDirectory(outputA);
            var requestA = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputA,
                    FileCount = 3,
                    FileType = "pdf"
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                    VolumeSize = 100,
                    ProductionId = "PRODA"
                },
                Bates = new BatesNumberConfig
                {
                    Prefix = "PROD",
                    Start = 1,
                    Digits = 6
                }
            };
            var resultA = await ProductionSetGenerator.GenerateAsync(requestA);

            var outputB = Path.Combine(tempDir, "SetB");
            Directory.CreateDirectory(outputB);
            var requestB = new FileGenerationRequest
            {
                Output = new OutputConfig
                {
                    OutputPath = outputB,
                    FileCount = 4,
                    FileType = "pdf"
                },
                Production = new ProductionConfig
                {
                    ProductionSet = true,
                    VolumeSize = 100,
                    ProductionId = "PRODB"
                },
                Bates = new BatesNumberConfig
                {
                    Prefix = "PROD",
                    Start = 1,
                    Digits = 6
                }
            };
            var resultB = await ProductionSetGenerator.GenerateAsync(requestB);

            var reportPath = Path.Combine(tempDir, "report.json");
            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{resultA.ManifestPath},{resultB.ManifestPath}",
                "replacement",
                reportPath);

            Assert.True(success);
            Assert.True(File.Exists(reportPath));

            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;
            Assert.Equal("replacement", root.GetProperty("comparisonMode").GetString());
            var summary = root.GetProperty("summary");
            Assert.Equal(3, summary.GetProperty("totalPriorRecords").GetInt32());
            Assert.Equal(4, summary.GetProperty("totalNewRecords").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_CommandLineE2E_VerifiesSuccessfully()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var manifestA = await GenerateProductionSetAsync(tempDir, "SetA", 2, "PRODA");
            var manifestB = await GenerateProductionSetAsync(tempDir, "SetB", 2, "PRODB");
            var reportPath = Path.Combine(tempDir, "report_cli.json");

            var args = new[]
            {
                "--compare-production-manifests", $"{manifestA},{manifestB}",
                "--comparison-mode", "replacement",
                "--comparison-output", reportPath
            };

            var exitCode = await Program.Main(args);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(reportPath));

            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;
            Assert.Equal("replacement", root.GetProperty("comparisonMode").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private static async Task<string> GenerateProductionSetAsync(string tempDir, string name, int fileCount, string productionId)
    {
        var output = Path.Combine(tempDir, name);
        Directory.CreateDirectory(output);
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = output, FileCount = fileCount, FileType = "pdf" },
            Production = new ProductionConfig { ProductionSet = true, VolumeSize = 100, ProductionId = productionId },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 6 }
        };
        var result = await ProductionSetGenerator.GenerateAsync(request);
        return result.ManifestPath;
    }

    // REQ-157/REQ-176: with three or more manifests, the final resolved manifest
    // is the new input, every preceding manifest is prior input, and the report
    // preserves the supplied manifest order.
    [Fact]
    public async Task Compare_MultiManifest_LastIsNew_PriorsCombined_OrderPreserved()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var prior1Records = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"),
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2", "VOL001")
            };
            var prior2Records = new List<(string, string, string, string, string)>
            {
                ("PR000101", "DOC101", "NATIVES/VOL001/doc101.pdf", "hash101", "VOL001"),
                ("PR000102", "DOC102", "NATIVES/VOL001/doc102.pdf", "hash102", "VOL001")
            };
            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000201", "DOC201", "NATIVES/VOL001/doc201.pdf", "hash201", "VOL001"),
                ("PR000202", "DOC202", "NATIVES/VOL001/doc202.pdf", "hash202", "VOL001")
            };

            var prior1 = CreateTempProductionSet(tempDir, "ProdPrior1", "PR000001", "PR000002", "PR", 6, prior1Records);
            var prior2 = CreateTempProductionSet(tempDir, "ProdPrior2", "PR000101", "PR000102", "PR", 6, prior2Records);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000201", "PR000202", "PR", 6, newRecords);
            var reportPath = Path.Combine(tempDir, "report_multi.json");

            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{prior1},{prior2},{newManifest}",
                "replacement",
                reportPath);

            // Assert
            Assert.True(success);
            Assert.True(File.Exists(reportPath));

            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            // Report preserves normalized input order: prior1, prior2, new.
            var manifests = root.GetProperty("manifests");
            Assert.Equal(3, manifests.GetArrayLength());
            Assert.Equal(prior1, manifests[0].GetString());
            Assert.Equal(prior2, manifests[1].GetString());
            Assert.Equal(newManifest, manifests[2].GetString());

            // Both prior manifests feed prior totals; only the last feeds new.
            var summary = root.GetProperty("summary");
            Assert.Equal(4, summary.GetProperty("totalPriorRecords").GetInt32());
            Assert.Equal(2, summary.GetProperty("totalNewRecords").GetInt32());
            Assert.Equal(2, summary.GetProperty("addedCount").GetInt32());
            Assert.Equal(4, summary.GetProperty("removedCount").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_CommandLineE2E_SingleManifestPath_FailsBeforeOutput()
    {
        // REQ-176: fewer than two resolvable Production Manifest paths shall fail before output generation.
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var manifestA = await GenerateProductionSetAsync(tempDir, "SetA", 2, "PRODA");
            var reportPath = Path.Combine(tempDir, "report_single.json");

            var args = new[]
            {
                "--compare-production-manifests", manifestA,
                "--comparison-mode", "replacement",
                "--comparison-output", reportPath
            };

            var exitCode = await Program.Main(args);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(reportPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_CommandLineE2E_WhitespaceOnlyEntries_FailBeforeOutput()
    {
        // REQ-180: after trimming, whitespace-only comma-list entries normalize
        // to zero entries — the request fails as a non-zero exit before any
        // JSON or Markdown report is written.
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var reportPath = Path.Combine(tempDir, "report_ws.json");

            var args = new[]
            {
                "--compare-production-manifests", ", ,",
                "--comparison-mode", "replacement",
                "--comparison-output", reportPath
            };

            var exitCode = await Program.Main(args);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(reportPath));
            Assert.False(File.Exists(Path.ChangeExtension(reportPath, ".summary.md")));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_CommandLineE2E_SummaryPathCollision_FailsWithoutPartialReport()
    {
        // REQ-178: unrecoverable comparison errors shall propagate as a non-zero exit
        // code before a report is written — no lone JSON Comparison Report may remain.
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var manifestA = await GenerateProductionSetAsync(tempDir, "SetA", 2, "PRODA");
            var manifestB = await GenerateProductionSetAsync(tempDir, "SetB", 2, "PRODB");
            var reportPath = Path.Combine(tempDir, "report_cli.json");
            var summaryPath = Path.ChangeExtension(reportPath, ".summary.md");
            var sentinelPath = Path.Combine(summaryPath, "sentinel.txt");
            Directory.CreateDirectory(summaryPath);
            await File.WriteAllTextAsync(sentinelPath, "pre-existing");

            var args = new[]
            {
                "--compare-production-manifests", $"{manifestA},{manifestB}",
                "--comparison-mode", "replacement",
                "--comparison-output", reportPath
            };

            var exitCode = await Program.Main(args);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(reportPath), "No partial JSON Comparison Report may remain after summary publication failure.");
            Assert.True(Directory.Exists(summaryPath), "Pre-existing directory must remain untouched.");
            Assert.True(File.Exists(sentinelPath), "Pre-existing content must remain untouched.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // REQ-179: comparison short-circuits before --type/--count/--output-path and
    // Production Set argument validation — ignored args must not fail the run.
    [Fact]
    public async Task Compare_CommandLineE2E_InvalidGenerationValue_IsIgnoredAndComparisonSucceeds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var manifestA = await GenerateProductionSetAsync(tempDir, "SetA", 2, "PRODA");
            var manifestB = await GenerateProductionSetAsync(tempDir, "SetB", 2, "PRODB");
            var reportPath = Path.Combine(tempDir, "report_ignored.json");

            var args = new[]
            {
                "--compare-production-manifests", $"{manifestA},{manifestB}",
                "--comparison-mode", "replacement",
                "--comparison-output", reportPath,
                "--count", "not-a-number",
                "--type", "pdf",
                "--output-path", Path.Combine(tempDir, "never-generated"),
            };

            var exitCode = await Program.Main(args);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(reportPath));
            Assert.False(Directory.Exists(Path.Combine(tempDir, "never-generated")), "Comparison must not generate output.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // REQ-179: Rolling, supplemental, and redacted Production arguments must not be evaluated.
    [Fact]
    public async Task Compare_CommandLineE2E_ProductionArgs_AreIgnoredWithoutSideEffects()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var manifestA = await GenerateProductionSetAsync(tempDir, "SetA", 2, "PRODA");
            var manifestB = await GenerateProductionSetAsync(tempDir, "SetB", 2, "PRODB");
            var reportPath = Path.Combine(tempDir, "report_prod_ignored.json");

            var args = new[]
            {
                "--rolling-count", "not-a-number",
                "--supplemental-gap-policy", "bogus-policy",
                "--supplemental-production",
                "--redacted-production",
                "--compare-production-manifests", $"{manifestA},{manifestB}",
                "--comparison-mode", "supplemental",
                "--comparison-output", reportPath,
            };

            var exitCode = await Program.Main(args);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(reportPath));
            var manifests = Directory.GetFiles(tempDir, "_manifest.json", SearchOption.AllDirectories);
            Assert.Equal(2, manifests.Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // REQ-179: the comparison parse path must be selected from flag presence,
    // independent of argument order.
    [Fact]
    public async Task Compare_CommandLineE2E_IgnoredGenerationValues_BeforeComparisonAreOrderIndependent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var manifestA = await GenerateProductionSetAsync(tempDir, "SetA", 2, "PRODA");
            var manifestB = await GenerateProductionSetAsync(tempDir, "SetB", 2, "PRODB");
            var reportPath = Path.Combine(tempDir, "report_order.json");

            var args = new[]
            {
                "--count", "not-a-number",
                "--type", "pdf",
                "--compare-production-manifests", $"{manifestA},{manifestB}",
                "--comparison-mode", "replacement",
                "--comparison-output", reportPath,
            };

            var exitCode = await Program.Main(args);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(reportPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    // REQ-176/179: comparison flag validation stays strict even when generation args are ignored.
    [Fact]
    public async Task Compare_CommandLineE2E_InvalidMode_StillFailsWithIgnoredGenerationArgs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var manifestA = await GenerateProductionSetAsync(tempDir, "SetA", 2, "PRODA");
            var manifestB = await GenerateProductionSetAsync(tempDir, "SetB", 2, "PRODB");
            var reportPath = Path.Combine(tempDir, "report_bad_mode.json");

            var args = new[]
            {
                "--count", "not-a-number",
                "--compare-production-manifests", $"{manifestA},{manifestB}",
                "--comparison-mode", "bogus-mode",
                "--comparison-output", reportPath,
            };

            var exitCode = await Program.Main(args);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(reportPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_ReplacementMode_IndependentPathControlAndMissingHash_EmitsAccurateJsonReport()
    {
        // REQ-158/REQ-161/REQ-163: Integration test verifying that the emitted JSON Comparison Report
        // agrees with the ComparisonEngine on independent path-only, control-only, replaced, missing-hash,
        // added, and removed classifications.
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var oldRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001"),
                ("PR000002", "DOC002", "NATIVES/VOL001/doc2.pdf", "hash2", "VOL001"),
                ("PR000003", "DOC003", "NATIVES/VOL001/doc3.pdf", "hash3", "VOL001"),
                ("PR000004", "DOC004", "NATIVES/VOL001/doc4.pdf", "hash4", "VOL001"),
                ("PR000005", "DOC005", "NATIVES/VOL001/doc5.pdf", "hash5", "VOL001")
            };

            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1_moved.pdf", "hash1", "VOL001"), // Path-only changed
                ("PR000002", "DOC002_MOD", "NATIVES/VOL001/doc2.pdf", "hash2", "VOL001"), // Control-only changed
                ("PR000099", "DOC003", "NATIVES/VOL001/doc3.pdf", "hash3", "VOL001"),      // Replaced (DOC003 match, different Bates)
                ("PR000004", "DOC004", "NATIVES/VOL001/doc4.pdf", "", "VOL001"),           // Unchanged (missing new hash)
                ("PR000006", "DOC006", "NATIVES/VOL001/doc6.pdf", "hash6", "VOL001")       // Added
                // PR000005 omitted -> Removed
            };

            var oldManifest = CreateTempProductionSet(tempDir, "ProdOld", "PR000001", "PR000005", "PR", 6, oldRecords);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000001", "PR000099", "PR", 6, newRecords);

            var reportPath = Path.Combine(tempDir, "report_integration.json");

            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{oldManifest},{newManifest}",
                "replacement",
                reportPath);

            Assert.True(success);
            Assert.True(File.Exists(reportPath));

            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            Assert.Equal("replacement", root.GetProperty("comparisonMode").GetString());

            var summary = root.GetProperty("summary");
            Assert.Equal(5, summary.GetProperty("totalPriorRecords").GetInt32());
            Assert.Equal(5, summary.GetProperty("totalNewRecords").GetInt32());
            Assert.Equal(1, summary.GetProperty("addedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("removedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("unchangedCount").GetInt32());
            Assert.Equal(2, summary.GetProperty("changedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("replacedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("duplicateCount").GetInt32());

            var details = root.GetProperty("details");

            var unchanged = details.GetProperty("unchanged");
            Assert.Equal(1, unchanged.GetArrayLength());
            Assert.Equal("PR000004", unchanged[0].GetProperty("batesNumber").GetString());
            Assert.Equal("DOC004", unchanged[0].GetProperty("controlNumber").GetString());

            var changed = details.GetProperty("changed");
            Assert.Equal(2, changed.GetArrayLength());

            var pathChanged = changed[0];
            Assert.Equal("PR000001", pathChanged.GetProperty("batesNumber").GetString());
            Assert.Equal("DOC001", pathChanged.GetProperty("controlNumber").GetString());
            Assert.Equal("NATIVES/VOL001/doc1.pdf", pathChanged.GetProperty("priorPath").GetString());
            Assert.Equal("NATIVES/VOL001/doc1_moved.pdf", pathChanged.GetProperty("newPath").GetString());
            Assert.Equal("hash1", pathChanged.GetProperty("priorHash").GetString());
            Assert.Equal("hash1", pathChanged.GetProperty("newHash").GetString());

            var controlChanged = changed[1];
            Assert.Equal("PR000002", controlChanged.GetProperty("batesNumber").GetString());
            Assert.Equal("DOC002_MOD", controlChanged.GetProperty("controlNumber").GetString());
            Assert.Equal("NATIVES/VOL001/doc2.pdf", controlChanged.GetProperty("priorPath").GetString());
            Assert.Equal("NATIVES/VOL001/doc2.pdf", controlChanged.GetProperty("newPath").GetString());
            Assert.Equal("hash2", controlChanged.GetProperty("priorHash").GetString());
            Assert.Equal("hash2", controlChanged.GetProperty("newHash").GetString());

            var replaced = details.GetProperty("replaced");
            Assert.Equal(1, replaced.GetArrayLength());
            Assert.Equal("PR000003", replaced[0].GetProperty("priorBatesNumber").GetString());
            Assert.Equal("PR000099", replaced[0].GetProperty("newBatesNumber").GetString());
            Assert.Equal("DOC003", replaced[0].GetProperty("controlNumber").GetString());

            var added = details.GetProperty("added");
            Assert.Equal(1, added.GetArrayLength());
            Assert.Equal("PR000006", added[0].GetProperty("batesNumber").GetString());
            Assert.Equal("DOC006", added[0].GetProperty("controlNumber").GetString());

            var removed = details.GetProperty("removed");
            Assert.Equal(1, removed.GetArrayLength());
            Assert.Equal("PR000005", removed[0].GetProperty("batesNumber").GetString());
            Assert.Equal("DOC005", removed[0].GetProperty("controlNumber").GetString());

            var duplicates = details.GetProperty("duplicates");
            Assert.Equal(0, duplicates.GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task Compare_SupplementalMode_ControlOnlyOverlap_EmitsDuplicateAndAddedWithoutRemovalsInJsonReport()
    {
        // REQ-159/REQ-161/REQ-163: Integration test verifying that supplemental mode overlapping on
        // Control Number alone emits a duplicate warning and added record in the JSON Comparison Report
        // with zero removals.
        var tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var oldRecords = new List<(string, string, string, string, string)>
            {
                ("PR000001", "DOC001", "NATIVES/VOL001/doc1.pdf", "hash1", "VOL001")
            };

            var newRecords = new List<(string, string, string, string, string)>
            {
                ("PR000099", "DOC001", "NATIVES/VOL001/doc99.pdf", "hash99", "VOL001") // Distinct Bates, overlapping Control Number
            };

            var oldManifest = CreateTempProductionSet(tempDir, "ProdOld", "PR000001", "PR000001", "PR", 6, oldRecords);
            var newManifest = CreateTempProductionSet(tempDir, "ProdNew", "PR000099", "PR000099", "PR", 6, newRecords);

            var reportPath = Path.Combine(tempDir, "report_supplemental_ctrl.json");

            var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                $"{oldManifest},{newManifest}",
                "supplemental",
                reportPath);

            Assert.True(success);
            Assert.True(File.Exists(reportPath));

            var reportJson = await File.ReadAllTextAsync(reportPath);
            using var doc = JsonDocument.Parse(reportJson);
            var root = doc.RootElement;

            Assert.Equal("supplemental", root.GetProperty("comparisonMode").GetString());

            var summary = root.GetProperty("summary");
            Assert.Equal(1, summary.GetProperty("totalPriorRecords").GetInt32());
            Assert.Equal(1, summary.GetProperty("totalNewRecords").GetInt32());
            Assert.Equal(1, summary.GetProperty("addedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("removedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("unchangedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("changedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("replacedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("duplicateCount").GetInt32());

            var details = root.GetProperty("details");

            var duplicates = details.GetProperty("duplicates");
            Assert.Equal(1, duplicates.GetArrayLength());
            Assert.Equal("new", duplicates[0].GetProperty("set").GetString());
            Assert.Equal("PR000099", duplicates[0].GetProperty("batesNumber").GetString());
            Assert.Equal("DOC001", duplicates[0].GetProperty("controlNumber").GetString());
            Assert.Contains("Supplemental overlap", duplicates[0].GetProperty("message").GetString(), StringComparison.Ordinal);

            var added = details.GetProperty("added");
            Assert.Equal(1, added.GetArrayLength());
            Assert.Equal("PR000099", added[0].GetProperty("batesNumber").GetString());
            Assert.Equal("DOC001", added[0].GetProperty("controlNumber").GetString());

            var removed = details.GetProperty("removed");
            Assert.Equal(0, removed.GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}

