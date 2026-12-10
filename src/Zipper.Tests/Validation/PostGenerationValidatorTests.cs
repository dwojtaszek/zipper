using System.IO.Compression;
using Xunit;
using Zipper.Config;
using Zipper.Validation;

namespace Zipper.Tests;

public class PostGenerationValidatorTests : TempDirectoryTestBase
{
    [Fact]
    public void Validate_DatOnlyLoadfileOnly_ReportsOptInapplicable()
    {
        var result = new PostGenerationValidator().Validate(new ValidationContext
        {
            Request = new FileGenerationRequest { LoadfileOnly = true },
        });

        var json = System.Text.Json.JsonSerializer.SerializeToElement(result);
        Assert.Equal("inapplicable", json.GetProperty("Checks").GetProperty("loadfile.opt").GetString());
        Assert.False(result.HasErrors);
    }

    [Fact]
    public void Validate_StaleProductionSetReport_ShouldRevalidateCurrentFiles()
    {
        var context = new ValidationContext
        {
            ProductionSetPath = Path.Combine(this.TempDir, "not-on-disk"),
            ProductionSetReport = new ProductionSetValidationReport(),
        };
        var savedReport = context.ProductionSetReport;
        var result = new PostGenerationValidator().Validate(context);
        Assert.True(result.HasErrors);
        Assert.NotSame(savedReport, context.ProductionSetReport);
        Assert.Equal("failed", context.ProductionSetReport!.Status);
        foreach (var source in context.ProductionSetReport.Findings)
        {
            Assert.Contains(result.Findings, finding => finding.Category == source.Code
                && finding.Message == source.Message && finding.FilePath == source.Path
                && finding.LineNumber == source.Line
                && finding.Severity == (source.Severity == "error" ? ValidationSeverity.Error : ValidationSeverity.Warning));
        }
    }

    [Fact]
    public void Validate_NullContext_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new PostGenerationValidator().Validate(null!));
    }

    [Fact]
    public void Validate_OptRequestedButMissing_ReportsMissingEvidenceFinding()
    {
        var missingOpt = Path.Combine(this.TempDir, "missing.opt");
        var result = new PostGenerationValidator().Validate(new ValidationContext
        {
            Request = new FileGenerationRequest
            {
                LoadFile = new LoadFileConfig { Formats = [LoadFileFormat.Opt] },
            },
            LoadFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["opt"] = missingOpt,
                ["edrmxml"] = Path.Combine(this.TempDir, "ignored.xml"),
            },
        });

        Assert.Equal(CheckDisposition.MissingEvidence, result.Checks[PostGenerationValidator.OptCheck]);
        Assert.Contains(result.Findings, f => f.Severity == ValidationSeverity.Error
            && f.Category == "PathExistence"
            && f.Message == "OPT load file does not exist."
            && f.FilePath == missingOpt);
    }

    [Fact]
    public void Validate_OnlyExtraCrossFormatLoadFilesWithOptInFormats_ReportsOptInapplicable()
    {
        var edrmPath = Path.Combine(this.TempDir, "sample.xml");
        File.WriteAllText(edrmPath, "<not-validated-by-runner/>");

        var result = new PostGenerationValidator().Validate(new ValidationContext
        {
            Request = new FileGenerationRequest
            {
                LoadFile = new LoadFileConfig { Formats = [LoadFileFormat.Opt] },
            },
            OnlyExtraCrossFormatLoadFiles = true,
            LoadFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["edrmxml"] = edrmPath,
            },
        });

        Assert.Equal(CheckDisposition.Inapplicable, result.Checks[PostGenerationValidator.OptCheck]);
        Assert.False(result.HasErrors);
    }

    [Fact]
    public void Validate_ChaosModeProductionSet_FiltersAuditedOptImagePathAndKeepsNonAuditedErrors()
    {
        var prodDir = Path.Combine(this.TempDir, "prod-chaos");
        var dataDir = Path.Combine(prodDir, "DATA");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(prodDir, "_manifest.json"), "{ invalid-json");
        File.WriteAllText(Path.Combine(dataDir, "loadfile.opt"), "DOC001,VOL001,IMAGES/001/missing.tif,Y,,,1\r\n");
        File.WriteAllText(Path.Combine(dataDir, "loadfile.opt_properties.json"), "{\"chaosMode\":{\"injectedAnomalies\":[{\"file\":\"loadfile.opt\",\"lineNumber\":\"1\",\"errorType\":\"desync-path\"}]}}");

        var result = new PostGenerationValidator().Validate(new ValidationContext
        {
            ProductionSetPath = prodDir,
            IsChaosMode = true,
            Request = new FileGenerationRequest(),
        });

        Assert.True(result.HasErrors);
        Assert.Contains(result.Findings, f => f.Category is "ManifestSyntax" or "PathExistence" or "InvalidValue");
        Assert.DoesNotContain(result.Findings, f => f.Category == "PathExistence"
            && f.FilePath == "DATA/loadfile.opt"
            && f.LineNumber == 1
            && f.Message.StartsWith("Referenced image file", StringComparison.Ordinal));
    }

    // ---- ValidationFinding tests ----

    [Fact]
    public void Finding_HasExpectedProperties()
    {
        var finding = new ValidationFinding(ValidationSeverity.Error, "ColumnCount", "Mismatch", "file.dat", 5);

        Assert.Equal(ValidationSeverity.Error, finding.Severity);
        Assert.Equal("ColumnCount", finding.Category);
        Assert.Equal("Mismatch", finding.Message);
        Assert.Equal("file.dat", finding.FilePath);
        Assert.Equal(5, finding.LineNumber);
    }

    // ---- UniqueIdValidator tests ----

    [Theory]
    [InlineData(new[] { "DOC001", "DOC002", "DOC003" }, true)]
    [InlineData(new[] { "DOC001", "DOC002", "DOC001" }, false)]
    [InlineData(new string[] { }, true)]
    public void UniqueIdValidator_DetectsDuplicates(string[] ids, bool shouldPass)
    {
        var result = new ValidationResult();
        var validator = new UniqueIdValidator();

        validator.ValidateIds(ids, "ControlNumber", "test.dat", result);

        Assert.Equal(shouldPass, !result.HasErrors);
    }

    // ---- PathReconciliationValidator tests ----

    [Fact]
    public void PathReconciliationValidator_MissingPath_Fails()
    {
        var result = new ValidationResult();
        var validator = new PathReconciliationValidator();
        var archiveEntries = new[] { "folder_001/file_00000001.pdf", "folder_001/file_00000002.pdf" };
        var loadFilePaths = new[] { "folder_001/file_00000001.pdf", "folder_001/file_00000003.pdf" };

        validator.Validate(loadFilePaths, archiveEntries, "test.dat", result);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Findings, f => f.Message.Contains("file_00000003.pdf", StringComparison.Ordinal));
    }

    [Fact]
    public void PathReconciliationValidator_AllPathsPresent_Passes()
    {
        var result = new ValidationResult();
        var validator = new PathReconciliationValidator();
        var archiveEntries = new[] { "folder_001/file_00000001.pdf", "folder_001/file_00000002.pdf" };
        var loadFilePaths = new[] { "folder_001/file_00000001.pdf", "folder_001/file_00000002.pdf" };

        validator.Validate(loadFilePaths, archiveEntries, "test.dat", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void PathReconciliationValidator_WithSidecarAndTextPaths_Passes()
    {
        var result = new ValidationResult();
        var validator = new PathReconciliationValidator();
        var archiveEntries = new[] { "folder_001/file_00000001.pdf", "folder_001/file_00000002.pdf" };
        var loadFilePaths = new[] { "folder_001/file_00000001.pdf", "folder_001/file_00000002.txt" };

        validator.Validate(loadFilePaths, archiveEntries, "test.dat", result);

        Assert.False(result.HasErrors);
    }

    // ---- FileGenerationResult.LoadFilePaths tests ----

    [Fact]
    public void FileGenerationResult_LoadFilePaths_DefaultsEmpty()
    {
        var result = new FileGenerationResult();

        Assert.NotNull(result.LoadFilePaths);
        Assert.Empty(result.LoadFilePaths);
    }

    [Fact]
    public void FileGenerationResult_LoadFilePaths_PopulatesCorrectly()
    {
        var paths = new Dictionary<string, string>
        {
            ["dat"] = "/tmp/output.dat",
            ["opt"] = "/tmp/output.opt",
        };
        var result = new FileGenerationResult { LoadFilePaths = paths };

        Assert.Equal(2, result.LoadFilePaths.Count);
        Assert.Equal("/tmp/output.dat", result.LoadFilePaths["dat"]);
        Assert.Equal("/tmp/output.opt", result.LoadFilePaths["opt"]);
    }

    // ---- ValidationContext tests ----

    [Fact]
    public void ValidationContext_AllProperties_SetAndGet()
    {
        var request = new FileGenerationRequest();
        var ctx = new ValidationContext
        {
            ArchiveFilePath = "/tmp/test.zip",
            LoadFiles = new Dictionary<string, string> { ["dat"] = "/tmp/test.dat" },
            ArchiveEntryPaths = new[] { "folder/file.pdf" },
            Request = request,
            SkipEolValidation = true,
            IsChaosMode = false,
        };

        Assert.Equal("/tmp/test.zip", ctx.ArchiveFilePath);
        Assert.Equal("/tmp/test.dat", ctx.LoadFiles["dat"]);
        Assert.True(ctx.SkipEolValidation);
        Assert.False(ctx.IsChaosMode);
    }

    // Note: Vacuous ValidatorRunner_AllValidators_RunsAllCategories was replaced by
    // independent malformed fixtures and complete live-pipeline matrices in ValidatorRunnerTests.cs.


    [Fact]
    public void ValidateLoadFile_WithDuplicateIdentifierAndMissingPath_ReportsBothFindings()
    {
        var loadFilePath = this.GetTempFilePath();
        try
        {
            File.WriteAllText(loadFilePath, "Control Number,File Path,Bates Number\nDOC001,folder/one.pdf,ABC0001\nDOC001,folder/missing.pdf,ABC0003\n");

            var result = new ValidatorRunner().ValidateLoadFile(
                loadFilePath,
                "csv",
                null,
                null,
                new[] { "folder/one.pdf" },
                new BatesNumberConfig { Prefix = "ABC", Start = 1, Digits = 4 });

            Assert.Contains(result.Findings, finding =>
                finding.Severity == ValidationSeverity.Error && finding.Category == "UniqueId");
            Assert.Contains(result.Findings, finding =>
                finding.Severity == ValidationSeverity.Error && finding.Category == "PathReconciliation");
            Assert.Contains(result.Findings, finding =>
                finding.Severity == ValidationSeverity.Error && finding.Category == "BatesContinuity");
        }
        finally
        {
            File.Delete(loadFilePath);
        }
    }

    [Fact]
    public void ValidateLoadFile_WithQuotedCsvNewline_DoesNotReportColumnCountError()
    {
        var loadFilePath = this.GetTempFilePath();
        try
        {
            File.WriteAllText(loadFilePath, "Control Number,Note\nDOC001,\"first line\nsecond line\"\n");

            var result = new ValidatorRunner().ValidateLoadFile(loadFilePath, "csv", null, null);

            Assert.DoesNotContain(result.Findings, finding => finding.Category == "ColumnCount");
        }
        finally
        {
            File.Delete(loadFilePath);
        }
    }

    // ---- PostGenerationValidator tests ----

    [Fact]
    public void Validate_ValidCsvFromDisk_Passes()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempFile, "a,b,c\nd,e,f\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.False(result.HasErrors);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_ColumnCountMismatch_ReportsError()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempFile, "a,b,c\nd,e\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.True(result.HasErrors);
            Assert.Contains(result.Findings, finding =>
                finding.Severity == ValidationSeverity.Error && finding.Category == "ColumnCount");
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_OptBoundaryMismatch_ReportsError()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempFile, "a,b,c,d,e,f\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["opt"] = tempFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            var result = new PostGenerationValidator().Validate(ctx);

            Assert.True(result.HasErrors);
            Assert.Contains(result.Findings, finding =>
                finding.Severity == ValidationSeverity.Error && finding.Category == "OptBoundary");
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_InconsistentLineEnding_ReportsError()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempFile, "a,b\r\nc,d\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
            };

            var result = new PostGenerationValidator().Validate(ctx);

            Assert.True(result.HasErrors);
            Assert.Contains(result.Findings, finding =>
                finding.Severity == ValidationSeverity.Error && finding.Category == "LineEnding");
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_ConsistentCrlfLineEnding_NoLineEndingFinding()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempFile, "a,b\r\nc,d\r\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
            };

            var result = new PostGenerationValidator().Validate(ctx);

            Assert.DoesNotContain(result.Findings, finding => finding.Category == "LineEnding");
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_ChaosMode_ReturnsEmptyResult()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            // A column-count mismatch would normally report an error; chaos mode must short-circuit it.
            File.WriteAllText(tempFile, "a,b\nc\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
                IsChaosMode = true,
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.False(result.HasErrors);
            Assert.Empty(result.Findings);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_ValidArchiveFromDisk_Passes()
    {
        var tempDir = Path.Combine(TempDir, $"archive_test_{Guid.NewGuid():N}");
        var zipPath = tempDir + ".zip";
        try
        {
            Directory.CreateDirectory(tempDir);

            File.WriteAllText(Path.Combine(tempDir, "loadfile.dat"),
                "DOCID\u0014FILEPATH\nDOC001\u0014folder_001/file_00000001.pdf\nDOC002\u0014folder_001/file_00000002.pdf\n");

            var nativesDir = Path.Combine(tempDir, "folder_001");
            Directory.CreateDirectory(nativesDir);
            File.WriteAllBytes(Path.Combine(nativesDir, "file_00000001.pdf"), [0x25, 0x50, 0x44, 0x46]);
            File.WriteAllBytes(Path.Combine(nativesDir, "file_00000002.pdf"), [0x25, 0x50, 0x44, 0x46]);

            ZipFile.CreateFromDirectory(tempDir, zipPath);

            var entryPaths = new[]
            {
                "folder_001/file_00000001.pdf",
                "folder_001/file_00000002.pdf",
            };
            var loadFiles = new Dictionary<string, string> { ["dat"] = Path.Combine(tempDir, "loadfile.dat") };

            var ctx = new ValidationContext
            {
                ArchiveFilePath = zipPath,
                LoadFiles = loadFiles,
                ArchiveEntryPaths = entryPaths,
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.False(result.HasErrors);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
            if (File.Exists(zipPath))
                File.Delete(zipPath);
        }
    }

    [Fact]
    public void Validate_ConcordanceQuoteWrappedRecords_NoFalsePositive()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            var line1 = "\xfeDOCID\xfe\x14\xfeFILEPATH\xfe";
            var line2 = "\xfeDOC001\xfe\x14\xfefield1\xfe";
            File.WriteAllText(tempFile, line1 + "\n" + line2 + "\n");

            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["concordance"] = tempFile },
                Request = new FileGenerationRequest(),
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.DoesNotContain(result.Findings, f => f.Category == "ColumnCount");
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_LargeFile_NoOomCorrectFindings()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("a,b,c");
            for (int i = 0; i < 15000; i++)
            {
                sb.Append("d").Append(i)
                  .Append(",e").Append(i)
                  .AppendLine(",f" + i);
            }
            File.WriteAllText(tempFile, sb.ToString());

            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.False(result.HasErrors);
            Assert.Empty(result.Findings);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void Validate_MultipleFormats_ValidatesAll()
    {
        var tempDat = this.GetTempFilePath();
        var tempOpt = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempDat, "a\u0014b\u0014c\nd\u0014e\u0014f\n");
            File.WriteAllText(tempOpt, "a,b,c,d,e,f,g\n");

            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string>
                {
                    ["dat"] = tempDat,
                    ["opt"] = tempOpt,
                },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.False(result.HasErrors);
        }
        finally
        {
            File.Delete(tempDat);
            File.Delete(tempOpt);
        }
    }

    [Fact]
    public void Validate_ProductionSet_DelegatesAndMergesFindings()
    {
        var tempDir = Path.Combine(TempDir, $"validator_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dataDir = Path.Combine(tempDir, "DATA");
            Directory.CreateDirectory(dataDir);
            var nativesDir = Path.Combine(tempDir, "NATIVES");
            Directory.CreateDirectory(nativesDir);
            var imagesDir = Path.Combine(tempDir, "IMAGES", "VOL001");
            Directory.CreateDirectory(imagesDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            File.WriteAllText(datPath, "DOCID\u0014BATES_NUMBER\u0014VOLUME\u0014IMAGE_PATH\u0014NATIVE_PATH\nDOC001\u0014TEST00000001\u0014VOL001\u0014IMAGES/VOL001/TEST00000001.tif\u0014NATIVES/file1.pdf\n");

            var optPath = Path.Combine(dataDir, "loadfile.opt");
            File.WriteAllText(optPath, "TEST00000001,VOL001,IMAGES/VOL001/TEST00000001.tif,Y,,,1\n");

            File.WriteAllBytes(Path.Combine(nativesDir, "file1.pdf"), [0x25, 0x50, 0x44, 0x46]);
            File.WriteAllBytes(Path.Combine(imagesDir, "TEST00000001.tif"), [0x49, 0x49, 0x2A, 0x00]);

            var request = new FileGenerationRequest
            {
                Bates = new Config.BatesNumberConfig { Prefix = "TEST", Start = 1, Digits = 8 },
            };
            var ctx = new ValidationContext
            {
                ProductionSetPath = tempDir,
                Request = request,
            };

            var validator = new PostGenerationValidator();
            var result = validator.Validate(ctx);

            Assert.False(result.HasErrors);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void Validate_ProductionSet_WithMismatchedLineEnding_ReportsLineEndingError()
    {
        var tempDir = Path.Combine(TempDir, $"validator_eol_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dataDir = Path.Combine(tempDir, "DATA");
            Directory.CreateDirectory(dataDir);
            var nativesDir = Path.Combine(tempDir, "NATIVES");
            Directory.CreateDirectory(nativesDir);
            var imagesDir = Path.Combine(tempDir, "IMAGES", "VOL001");
            Directory.CreateDirectory(imagesDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            File.WriteAllText(datPath, "DOCID\u0014BATES_NUMBER\u0014VOLUME\u0014IMAGE_PATH\u0014NATIVE_PATH\r\nDOC001\u0014TEST00000001\u0014VOL001\u0014IMAGES/VOL001/TEST00000001.tif\u0014NATIVES/file1.pdf\r\n");

            var optPath = Path.Combine(dataDir, "loadfile.opt");
            File.WriteAllText(optPath, "TEST00000001,VOL001,IMAGES/VOL001/TEST00000001.tif,Y,,,1\n");

            File.WriteAllBytes(Path.Combine(nativesDir, "file1.pdf"), [0x25, 0x50, 0x44, 0x46]);
            File.WriteAllBytes(Path.Combine(imagesDir, "TEST00000001.tif"), [0x49, 0x49, 0x2A, 0x00]);

            var request = new FileGenerationRequest
            {
                Bates = new Config.BatesNumberConfig { Prefix = "TEST", Start = 1, Digits = 8 },
                Delimiters = new DelimiterConfig { EndOfLine = "LF" },
            };
            var ctx = new ValidationContext
            {
                ProductionSetPath = tempDir,
                LoadFiles = new Dictionary<string, string> { ["dat"] = datPath },
                Request = request,
            };

            var result = new PostGenerationValidator().Validate(ctx);

            Assert.Contains(result.Findings, finding =>
                finding.Severity == ValidationSeverity.Error
                && finding.Category == "LineEnding"
                && finding.FilePath == datPath);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void Validate_ProductionSet_WithMatchingLineEnding_NoLineEndingError()
    {
        var tempDir = Path.Combine(TempDir, $"validator_eol_ok_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dataDir = Path.Combine(tempDir, "DATA");
            Directory.CreateDirectory(dataDir);
            var nativesDir = Path.Combine(tempDir, "NATIVES");
            Directory.CreateDirectory(nativesDir);
            var imagesDir = Path.Combine(tempDir, "IMAGES", "VOL001");
            Directory.CreateDirectory(imagesDir);

            var datPath = Path.Combine(dataDir, "loadfile.dat");
            File.WriteAllText(datPath, "DOCID\u0014BATES_NUMBER\u0014VOLUME\u0014IMAGE_PATH\u0014NATIVE_PATH\nDOC001\u0014TEST00000001\u0014VOL001\u0014IMAGES/VOL001/TEST00000001.tif\u0014NATIVES/file1.pdf\n");

            var optPath = Path.Combine(dataDir, "loadfile.opt");
            File.WriteAllText(optPath, "TEST00000001,VOL001,IMAGES/VOL001/TEST00000001.tif,Y,,,1\n");

            File.WriteAllBytes(Path.Combine(nativesDir, "file1.pdf"), [0x25, 0x50, 0x44, 0x46]);
            File.WriteAllBytes(Path.Combine(imagesDir, "TEST00000001.tif"), [0x49, 0x49, 0x2A, 0x00]);

            var request = new FileGenerationRequest
            {
                Bates = new Config.BatesNumberConfig { Prefix = "TEST", Start = 1, Digits = 8 },
                Delimiters = new DelimiterConfig { EndOfLine = "LF" },
            };
            var ctx = new ValidationContext
            {
                ProductionSetPath = tempDir,
                LoadFiles = new Dictionary<string, string> { ["dat"] = datPath },
                Request = request,
            };

            var result = new PostGenerationValidator().Validate(ctx);

            Assert.DoesNotContain(result.Findings, finding => finding.Category == "LineEnding");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    // ---- DatLineParser tests ----

    [Theory]
    [InlineData("a,b,c", ',', '"', 3)]
    [InlineData("a,b", ',', '"', 2)]
    [InlineData("a", ',', '"', 1)]
    [InlineData("\"a,b\",c", ',', '"', 2)]
    [InlineData("a,\"b,c\",d", ',', '"', 3)]
    [InlineData("a,\"b\"\"c\",d", ',', '"', 3)]
    [InlineData("a\u0014b\u0014c", '\x14', '\xfe', 3)]
    [InlineData("\u0014a\u0014b\u0014c\u0014", '\x14', '\xfe', 5)]
    public void DatLineParser_Parse_SplitsFieldsCorrectly(string line, char colDelim, char quoteDelim, int expectedCount)
    {
        var fields = DatLineParser.Parse(line, colDelim, quoteDelim);
        Assert.Equal(expectedCount, fields.Count);
    }

    [Fact]
    public void DatLineParser_Parse_WithEmptyLine_ReturnsSingleEmptyField()
    {
        var fields = DatLineParser.Parse(string.Empty, ',', '"');
        Assert.Single(fields);
        Assert.Empty(fields[0]);
    }

    [Fact]
    public void DatLineParser_Parse_WithEmbeddedDoubledQuote_UnescapesQuoteCharacter()
    {
        var csvFields = DatLineParser.Parse("\"val\"\"1\",val2", ',', '"');
        Assert.Equal(new[] { "val\"1", "val2" }, csvFields);

        var datFields = DatLineParser.Parse("\u00FEa\u00FE\u00FEb\u00FE", '\u0014', '\u00FE');
        Assert.Equal(new[] { "a\u00FEb" }, datFields);

        var middleFields = DatLineParser.Parse("a,\"b\"\"c\",d", ',', '"');
        Assert.Equal(new[] { "a", "b\"c", "d" }, middleFields);
    }

    // ---- ValidationOrchestrator tests ----

    [Fact]
    public void ValidationOrchestrator_RunAfterGeneration_WithValidContext_DoesNotThrow()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempFile, "a,b,c\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            ValidationOrchestrator.RunAfterGeneration(ctx);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void ValidationOrchestrator_RunAfterGeneration_WithInvalidContext_Throws()
    {
        var tempFile = this.GetTempFilePath();
        try
        {
            File.WriteAllText(tempFile, "a,b,c\nd,e\n");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["csv"] = tempFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
            };

            Assert.Throws<InvalidOperationException>(() => ValidationOrchestrator.RunAfterGeneration(ctx));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void ValidationOrchestrator_RunAfterGeneration_NonChaosContextIgnoresStaleSidecar()
    {
        // A sidecar left beside a reused output path must not fail a run that is not a Chaos run.
        var loadFile = Path.Combine(this.TempDir, $"loadfile_{Guid.NewGuid():N}.dat");
        var sidecar = Path.Combine(this.TempDir, $"{Path.GetFileNameWithoutExtension(loadFile)}_chaos_expectations.json");
        try
        {
            File.WriteAllText(loadFile, "DOCID\u0014AUTHOR\r\nDOC1\u0014Alice\r\n");
            File.WriteAllText(
                sidecar,
                $$"""{"schemaVersion":1,"loadFile":"{{Path.GetFileName(loadFile)}}","loadFileFormat":"dat","totalAnomalies":0,"invariants":{"expectedDataRecords":5,"remainingRecordsParseCleanly":true},"anomalies":[]}""");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["dat"] = loadFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
                IsChaosMode = false,
            };

            ValidationOrchestrator.RunAfterGeneration(ctx);
        }
        finally
        {
            File.Delete(loadFile);
            File.Delete(sidecar);
        }
    }

    [Fact]
    public void ValidationOrchestrator_RunAfterGeneration_ChaosContextValidatesSidecar()
    {
        // The same stale sidecar is validated (and fails) when the run is a Chaos run.
        var loadFile = Path.Combine(this.TempDir, $"loadfile_{Guid.NewGuid():N}.dat");
        var sidecar = Path.Combine(this.TempDir, $"{Path.GetFileNameWithoutExtension(loadFile)}_chaos_expectations.json");
        try
        {
            File.WriteAllText(loadFile, "DOCID\u0014AUTHOR\r\nDOC1\u0014Alice\r\n");
            File.WriteAllText(
                sidecar,
                $$"""{"schemaVersion":1,"loadFile":"{{Path.GetFileName(loadFile)}}","loadFileFormat":"dat","totalAnomalies":0,"invariants":{"expectedDataRecords":5,"remainingRecordsParseCleanly":true},"anomalies":[]}""");
            var ctx = new ValidationContext
            {
                LoadFiles = new Dictionary<string, string> { ["dat"] = loadFile },
                Request = new FileGenerationRequest(),
                SkipEolValidation = true,
                IsChaosMode = true,
            };

            Assert.Throws<InvalidOperationException>(() => ValidationOrchestrator.RunAfterGeneration(ctx));
        }
        finally
        {
            File.Delete(loadFile);
            File.Delete(sidecar);
        }
    }
}
