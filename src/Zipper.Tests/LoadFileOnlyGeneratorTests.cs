using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;
using Zipper.Validation;

namespace Zipper.Tests;

// The streaming tests measure process-wide live memory.
[CollectionDefinition("Sequential", DisableParallelization = true)]
public class LoadFileOnlyGeneratorCollection
{
}

[Collection("Sequential")]
public class LoadFileOnlyGeneratorTests : IDisposable
{
    private readonly string tempDir;

    public LoadFileOnlyGeneratorTests()
    {
        this.tempDir = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(this.tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(this.tempDir))
        {
            Directory.Delete(this.tempDir, true);
        }
    }

    private FileGenerationRequest CreateRequest(LoadFileFormat format = LoadFileFormat.Dat, long count = 10)
    {
        return new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = this.tempDir,
                FileCount = count,
                FileType = "pdf",
            },
            LoadFile = new LoadFileConfig
            {
                Formats = new List<LoadFileFormat> { format },
                Encoding = "UTF-8",
            },
            Delimiters = new DelimiterConfig { EndOfLine = "CRLF" },
            Metadata = new MetadataConfig { Seed = 42 },
            LoadfileOnly = true,
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateAsync_MultipleFormats_WritesOneAuditPerLoadFile(bool withChaos)
    {
        var request = this.CreateRequest();
        request.LoadFile = request.LoadFile with { Formats = [LoadFileFormat.Dat, LoadFileFormat.Opt, LoadFileFormat.Csv, LoadFileFormat.Concordance] };
        request.Chaos = request.Chaos with { ChaosMode = withChaos, ChaosScenario = withChaos ? "full-chaos" : null, ChaosAmount = "1" };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var baseName = Path.ChangeExtension(result.LoadFilePath, null);
        Assert.Equal(baseName + "_properties.json", result.PropertiesFilePath);
        Assert.Equal(4, Directory.GetFiles(this.tempDir, "*_properties.json").Length);
        foreach (var (extension, auditSuffix, formatName) in new[]
        {
            (".dat", "", "DAT (Metadata)"),
            (".opt", ".opt", "OPT (Image)"),
            (".csv", ".csv", "CSV (Metadata)"),
            (".concordance.dat", ".concordance", "Concordance (Metadata)")
        })
        {
            var loadFilePath = baseName + extension;
            Assert.True(File.Exists(loadFilePath));
            using var audit = JsonDocument.Parse(await File.ReadAllTextAsync(baseName + auditSuffix + "_properties.json"));
            Assert.Equal(Path.GetFileName(loadFilePath), audit.RootElement.GetProperty("fileName").GetString());
            Assert.Equal(formatName, audit.RootElement.GetProperty("format").GetString());

            var sidecar = baseName + auditSuffix + "_chaos_expectations.json";
            Assert.Equal(withChaos, File.Exists(sidecar));
            if (withChaos)
            {
                using var expectation = JsonDocument.Parse(await File.ReadAllTextAsync(sidecar));
                Assert.Equal(Path.GetFileName(loadFilePath), expectation.RootElement.GetProperty("loadFile").GetString());
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_Dat_CreatesLoadFileWithCorrectLineCount()
    {
        var request = this.CreateRequest(count: 50);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.True(File.Exists(result.LoadFilePath));
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);

        // 1 header + 50 data rows
        Assert.Equal(51, lines.Length);
    }

    [Fact]
    public async Task GenerateAsync_Dat_HeaderContainsExpectedColumns()
    {
        var request = this.CreateRequest();
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var firstLine = (await File.ReadAllLinesAsync(result.LoadFilePath))[0];
        Assert.Contains("Control Number", firstLine, StringComparison.Ordinal);
        Assert.Contains("File Path", firstLine, StringComparison.Ordinal);
        Assert.Contains("Custodian", firstLine, StringComparison.Ordinal);
        Assert.Contains("EmailSubject", firstLine, StringComparison.Ordinal);
        Assert.Contains("ExtractedText", firstLine, StringComparison.Ordinal);
        Assert.DoesNotContain("MD5HASH", firstLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_Dat_LoadfileOnly_SimulatedHash_EmitsDeterministicHashColumns()
    {
        var request = this.CreateRequest(count: 3);
        request.Hash = new HashConfig
        {
            Mode = HashMode.Simulated,
            Algorithms = new HashSet<Config.HashAlgorithm>
            {
                Config.HashAlgorithm.MD5,
                Config.HashAlgorithm.SHA256,
            },
        };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);
        var header = DatLineParser.Parse(lines[0], '\u0014', '\u00fe');
        int pathIndex = header.IndexOf("File Path");
        int md5Index = header.IndexOf("MD5HASH");
        int sha256Index = header.IndexOf("SHA256HASH");

        Assert.True(pathIndex >= 0);
        Assert.True(md5Index >= 0, "MD5HASH column must be emitted without a Column Profile.");
        Assert.True(sha256Index >= 0, "SHA256HASH column must be emitted without a Column Profile.");
        Assert.DoesNotContain("SHA1HASH", header);
        Assert.Equal(new[] { "MD5HASH", "SHA256HASH" }, header.TakeLast(2));

        var md5Values = new List<string>();
        for (int lineIndex = 1; lineIndex < lines.Length; lineIndex++)
        {
            var record = DatLineParser.Parse(lines[lineIndex], '\u0014', '\u00fe');
            Assert.Matches(@"^NATIVES\\\d{3}\\DOC\d{8}\.pdf$", record[pathIndex]);
            Assert.Matches("^[0-9a-f]{32}$", record[md5Index]);
            Assert.Matches("^[0-9a-f]{64}$", record[sha256Index]);
            md5Values.Add(record[md5Index]);
        }

        Assert.Equal(md5Values.Count, md5Values.Distinct(StringComparer.Ordinal).Count());

        var secondRun = await LoadFileOnlyGenerator.GenerateAsync(request);
        Assert.Equal(
            await File.ReadAllTextAsync(result.LoadFilePath),
            await File.ReadAllTextAsync(secondRun.LoadFilePath));
    }

    [Fact]
    public async Task GenerateAsync_Dat_LoadfileOnly_SimulatedHash_WithFamilies_ChildRowsEmitEmptyHashColumns()
    {
        var request = this.CreateRequest(count: 4);
        request.Output = request.Output with { FileType = "eml" };
        request.Metadata = request.Metadata with { WithFamilies = true };
        request.LoadFile = request.LoadFile with { AttachmentRate = 100 };
        request.Hash = new HashConfig
        {
            Mode = HashMode.Simulated,
            Algorithms = new HashSet<Config.HashAlgorithm>
            {
                Config.HashAlgorithm.MD5,
                Config.HashAlgorithm.SHA256,
            },
        };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);
        var header = DatLineParser.Parse(lines[0], '\u0014', '\u00fe');
        int controlIndex = header.IndexOf("Control Number");
        int pathIndex = header.IndexOf("File Path");
        int md5Index = header.IndexOf("MD5HASH");
        int sha256Index = header.IndexOf("SHA256HASH");

        Assert.True(controlIndex >= 0);
        Assert.True(pathIndex >= 0);
        Assert.True(md5Index >= 0);
        Assert.True(sha256Index >= 0);

        int childCount = 0;
        for (int lineIndex = 1; lineIndex < lines.Length; lineIndex++)
        {
            var record = DatLineParser.Parse(lines[lineIndex], '\u0014', '\u00fe');
            Assert.Equal(header.Count, record.Count);
            // DatLoadfileOnlyComposer emits fixed .pdf synthetic paths regardless of FileType.
            Assert.Matches(@"^NATIVES\\\d{3}\\DOC\d{8}(_A001)?\.pdf$", record[pathIndex]);

            if (record[controlIndex].EndsWith("_A001", StringComparison.Ordinal))
            {
                childCount++;
                Assert.Equal(string.Empty, record[md5Index]);
                Assert.Equal(string.Empty, record[sha256Index]);
            }
            else
            {
                Assert.Matches("^[0-9a-f]{32}$", record[md5Index]);
                Assert.Matches("^[0-9a-f]{64}$", record[sha256Index]);
            }
        }

        Assert.True(childCount > 0, "Seeded family plan must produce at least one child row.");
    }

    [Fact]
    public async Task GenerateAsync_Dat_UsesSyntheticAuthorValuesWithoutChaos()
    {
        var request = this.CreateRequest(count: 1);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);
        var header = DatLineParser.Parse(lines[0], '\u0014', '\u00fe');
        var record = DatLineParser.Parse(lines[1], '\u0014', '\u00fe');
        int authorIndex = header.FindIndex(column => string.Equals(column, "Author", StringComparison.Ordinal));

        Assert.True(authorIndex >= 0);
        Assert.Matches(@"^Author \d{3}$", record[authorIndex]);
    }

    [Fact]
    public async Task GenerateAsync_Dat_UsesConfiguredDelimiters()
    {
        var request = this.CreateRequest();
        request.Delimiters = request.Delimiters with { ColumnDelimiter = "\u0014" };
        request.Delimiters = request.Delimiters with { QuoteDelimiter = "\u00fe" };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var content = await File.ReadAllTextAsync(result.LoadFilePath);

        Assert.Contains('\u0014', content);
        Assert.Contains('\u00fe', content);
    }

    [Fact]
    public async Task GenerateAsync_Dat_WithQuoteDelimNone_OmitsQuotes()
    {
        var request = this.CreateRequest();
        request.Delimiters = request.Delimiters with { QuoteDelimiter = string.Empty };
        request.Delimiters = request.Delimiters with { ColumnDelimiter = "|" };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var firstLine = (await File.ReadAllLinesAsync(result.LoadFilePath))[0];

        Assert.DoesNotContain('\u00fe', firstLine);
        Assert.Contains('|', firstLine);
    }

    [Fact]
    public async Task GenerateAsync_Opt_CreatesOpticonFormat()
    {
        var request = this.CreateRequest(LoadFileFormat.Opt, 20);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.True(File.Exists(result.LoadFilePath));
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);

        // OPT has no header, just data rows (20 documents expanded to page level)
        Assert.Equal(109, lines.Length);

        // Each line should have 7 comma-separated fields (6 commas)
        foreach (var line in lines)
        {
            int commaCount = line.Count(c => c == ',');
            Assert.Equal(6, commaCount);
        }
    }

    [Fact]
    public async Task GenerateAsync_Opt_ContainsExpectedFields()
    {
        var request = this.CreateRequest(LoadFileFormat.Opt, 5);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var firstLine = (await File.ReadAllLinesAsync(result.LoadFilePath))[0];
        var parts = firstLine.Split(',');

        Assert.Equal(7, parts.Length);
        Assert.StartsWith("IMG", parts[0], StringComparison.Ordinal); // Bates Number
        Assert.Equal("VOL001", parts[1]); // Volume
        Assert.Contains("IMAGES", parts[2], StringComparison.Ordinal); // ImagePath
        Assert.Equal("Y", parts[3]); // DocBreak
    }

    [Fact]
    public async Task GenerateAsync_CreatesPropertiesJson()
    {
        var request = this.CreateRequest(count: 5);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.True(File.Exists(result.PropertiesFilePath));
        var json = await File.ReadAllTextAsync(result.PropertiesFilePath);
        var doc = JsonDocument.Parse(json);

        Assert.Equal("DAT (Metadata)", doc.RootElement.GetProperty("format").GetString());
        Assert.Equal(5, doc.RootElement.GetProperty("totalRecords").GetInt64());
        Assert.False(doc.RootElement.GetProperty("chaosMode").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task GenerateAsync_WithChaos_PropertiesJsonContainsAnomalies()
    {
        var request = this.CreateRequest(count: 100);
        request.Chaos = request.Chaos with { ChaosMode = true };
        request.Chaos = request.Chaos with { ChaosAmount = "5" };
        request.Metadata = request.Metadata with { Seed = 42 };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var json = await File.ReadAllTextAsync(result.PropertiesFilePath);
        var doc = JsonDocument.Parse(json);

        Assert.True(doc.RootElement.GetProperty("chaosMode").GetProperty("enabled").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("chaosMode").GetProperty("totalAnomalies").GetInt32() > 0);
    }

    [Fact]
    public async Task GenerateAsync_EdrmXmlWithOneChaosTarget_AppliesAnomalyToTheDocument()
    {
        const int seed = 42;
        var request = this.CreateRequest(LoadFileFormat.EdrmXml, count: 1);
        request.Metadata = request.Metadata with { Seed = seed };
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosAmount = "1",
            ChaosTypes = "xml-bad-entity",
        };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        using var properties = JsonDocument.Parse(await File.ReadAllTextAsync(result.PropertiesFilePath));
        string content = await File.ReadAllTextAsync(result.LoadFilePath);

        Assert.Contains("&chaos;", content, StringComparison.Ordinal);
        var chaosMode = properties.RootElement.GetProperty("chaosMode");
        Assert.Equal(1, chaosMode.GetProperty("totalAnomalies").GetInt32());
        Assert.Equal(
            "xml-bad-entity",
            chaosMode.GetProperty("injectedAnomalies")[0].GetProperty("errorType").GetString());
    }

    [Fact]
    public async Task GenerateAsync_EdrmXmlWithTwoChaosTargets_AppliesAnomalyToEachDocument()
    {
        var request = this.CreateRequest(LoadFileFormat.EdrmXml, count: 2);
        request.Metadata = request.Metadata with { Seed = 42 };
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosAmount = "2",
            ChaosTypes = "xml-bad-entity",
        };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        using var properties = JsonDocument.Parse(await File.ReadAllTextAsync(result.PropertiesFilePath));
        string content = await File.ReadAllTextAsync(result.LoadFilePath);
        var chaosMode = properties.RootElement.GetProperty("chaosMode");

        Assert.Equal(2, chaosMode.GetProperty("totalAnomalies").GetInt32());
        Assert.Equal(2, chaosMode.GetProperty("injectedAnomalies").GetArrayLength());
        Assert.Equal(2, content.Split("&chaos;", StringSplitOptions.None).Length - 1);
    }

    [Theory]
    [InlineData(LoadFileFormat.Csv)]
    [InlineData(LoadFileFormat.Concordance)]
    [InlineData(LoadFileFormat.EdrmXml)]
    public async Task GenerateAsync_WithFamiliesForSyntheticRows_IncludesChildRecordsAndAuditsThem(LoadFileFormat format)
    {
        var request = this.CreateRequest(format, count: 10);
        request.Output = request.Output with { FileType = "eml" };
        request.Metadata = request.Metadata with { WithFamilies = true, Seed = 42 };
        request.LoadFile = request.LoadFile with { AttachmentRate = 100 };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        long childCount = Zipper.LoadFiles.FamilyPlan.GetSimulatedChildCount(request);
        using var properties = JsonDocument.Parse(await File.ReadAllTextAsync(result.PropertiesFilePath));

        Assert.Equal(10, childCount);
        Assert.Equal(20, properties.RootElement.GetProperty("totalRecords").GetInt64());
        Assert.Equal(20, result.TotalRecords);

        if (format == LoadFileFormat.EdrmXml)
        {
            var xml = System.Xml.Linq.XDocument.Load(result.LoadFilePath);
            Assert.Equal(20, xml.Descendants("Document").Count());
            Assert.Equal(10, xml.Descendants("Relationship").Count());
        }
        else
        {
            string[] lines = await File.ReadAllLinesAsync(result.LoadFilePath);
            Assert.Equal(21, lines.Length);
            Assert.Contains("_A001", string.Join(Environment.NewLine, lines), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GenerateAsync_Dat_WithLfEol_UsesCorrectLineEndings()
    {
        var request = this.CreateRequest(count: 5);
        request.Delimiters = request.Delimiters with { EndOfLine = "LF" };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var bytes = await File.ReadAllBytesAsync(result.LoadFilePath);
        var content = Encoding.UTF8.GetString(bytes);

        // Should contain LF but not CRLF
        Assert.Contains("\n", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_WithSeed_ProducesDeterministicOutput()
    {
        var request1 = this.CreateRequest(count: 10);
        request1.Metadata = request1.Metadata with { Seed = 123 };
        var result1 = await LoadFileOnlyGenerator.GenerateAsync(request1);
        var content1 = await File.ReadAllTextAsync(result1.LoadFilePath);

        // Reset temp dir
        var tempDir2 = Path.Combine(Path.GetTempPath(), $"zipper_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir2);
        try
        {
            var request2 = this.CreateRequest(count: 10);
            request2.Metadata = request2.Metadata with { Seed = 123 };
            request2.Output = request2.Output with { OutputPath = tempDir2 };
            var result2 = await LoadFileOnlyGenerator.GenerateAsync(request2);
            var content2 = await File.ReadAllTextAsync(result2.LoadFilePath);

            Assert.Equal(content1, content2);
        }
        finally
        {
            Directory.Delete(tempDir2, true);
        }
    }

    [Fact]
    public async Task GenerateAsync_ReturnsPerformanceMetrics()
    {
        var request = this.CreateRequest(count: 10);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.Equal(10, result.TotalRecords);
        Assert.True(result.GenerationTime > TimeSpan.Zero);
        Assert.False(string.IsNullOrEmpty(result.LoadFilePath));
        Assert.False(string.IsNullOrEmpty(result.PropertiesFilePath));
    }

    [Fact]
    public async Task GenerateAsync_OptWithPageRangeAndSeed_TotalRecordsEqualsActualLines()
    {
        var request = this.CreateRequest(format: LoadFileFormat.Opt, count: 5);
        request.Tiff = request.Tiff with { PageRange = (3, 5) };
        request.Metadata = request.Metadata with { Seed = 42 };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var propsJson = await File.ReadAllTextAsync(result.PropertiesFilePath);
        var propsDoc = JsonDocument.Parse(propsJson);
        long totalRecordsAudit = propsDoc.RootElement.GetProperty("totalRecords").GetInt64();

        var optLines = await File.ReadAllLinesAsync(result.LoadFilePath);
        long actualLinesCount = optLines.Length;

        Assert.Equal(actualLinesCount, totalRecordsAudit);
        Assert.Equal(actualLinesCount, result.TotalRecords);
    }

    [Fact]
    public async Task GenerateAsync_OptWithoutSeed_TotalRecordsEqualsActualLines()
    {
        var request = this.CreateRequest(format: LoadFileFormat.Opt, count: 5);
        request.Metadata = request.Metadata with { Seed = null };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var propsJson = await File.ReadAllTextAsync(result.PropertiesFilePath);
        var propsDoc = JsonDocument.Parse(propsJson);
        long totalRecordsAudit = propsDoc.RootElement.GetProperty("totalRecords").GetInt64();

        var optLines = await File.ReadAllLinesAsync(result.LoadFilePath);
        long actualLinesCount = optLines.Length;

        Assert.Equal(actualLinesCount, totalRecordsAudit);
        Assert.Equal(actualLinesCount, result.TotalRecords);
    }

    [Fact]
    public async Task GenerateAsync_Dat_FileCountOne_CreatesHeaderAndOneRow()
    {
        var request = this.CreateRequest(format: LoadFileFormat.Dat, count: 1);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.True(File.Exists(result.LoadFilePath));
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);

        Assert.Equal(2, lines.Length);
        Assert.Contains("Control Number", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_Opt_FileCountOne_CreatesPageExpandedRows()
    {
        var request = this.CreateRequest(format: LoadFileFormat.Opt, count: 1);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.True(File.Exists(result.LoadFilePath));
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);

        Assert.Equal(2, lines.Length);

        var parts1 = lines[0].Split(',');
        Assert.Equal(7, parts1.Length);
        Assert.StartsWith("IMG", parts1[0], StringComparison.Ordinal);
        Assert.Equal("VOL001", parts1[1]);
        Assert.Equal("Y", parts1[3]); // First page is doc break

        var parts2 = lines[1].Split(',');
        Assert.Equal(7, parts2.Length);
        Assert.StartsWith("IMG", parts2[0], StringComparison.Ordinal);
        Assert.Equal("VOL001", parts2[1]);
        Assert.Equal(string.Empty, parts2[3]); // Subsequent pages are not doc break
    }

    [Fact]
    public async Task GenerateAsync_Dat_WithCrEol_UsesCorrectLineEndings()
    {
        var request = this.CreateRequest(count: 5);
        request.Delimiters = request.Delimiters with { EndOfLine = "CR" };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var bytes = await File.ReadAllBytesAsync(result.LoadFilePath);
        var content = System.Text.Encoding.UTF8.GetString(bytes);

        Assert.Contains("\r", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_Dat_WithCrlfEol_Explicitly_UsesCrlf()
    {
        var request = this.CreateRequest(count: 5);
        request.Delimiters = request.Delimiters with { EndOfLine = "CRLF" };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var bytes = await File.ReadAllBytesAsync(result.LoadFilePath);
        var content = System.Text.Encoding.UTF8.GetString(bytes);

        Assert.Contains("\r\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_Opt_WithLfEol_UsesCorrectLineEndings()
    {
        var request = this.CreateRequest(format: LoadFileFormat.Opt, count: 5);
        request.Delimiters = request.Delimiters with { EndOfLine = "LF" };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var bytes = await File.ReadAllBytesAsync(result.LoadFilePath);
        var content = System.Text.Encoding.UTF8.GetString(bytes);

        Assert.Contains("\n", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_WithChaos_HundredPercent_AllLinesCorrupted()
    {
        var request = this.CreateRequest(count: 20);
        request.Chaos = request.Chaos with { ChaosMode = true };
        request.Chaos = request.Chaos with { ChaosAmount = "100%" };
        request.Metadata = request.Metadata with { Seed = 42 };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var json = await File.ReadAllTextAsync(result.PropertiesFilePath);
        var doc = System.Text.Json.JsonDocument.Parse(json);

        // With 100% chaos, every line should have an anomaly (header + 20 data rows = 21 lines)
        var totalAnomalies = doc.RootElement.GetProperty("chaosMode").GetProperty("totalAnomalies").GetInt32();
        Assert.Equal(1 + request.Output.FileCount, totalAnomalies);
    }

    [Fact]
    public async Task GenerateAsync_WithNullEol_FallsBackToCrlf()
    {
        var request = this.CreateRequest(count: 3);
        request.Delimiters = request.Delimiters with { EndOfLine = string.Empty };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);
        var bytes = await File.ReadAllBytesAsync(result.LoadFilePath);
        var content = System.Text.Encoding.UTF8.GetString(bytes);

        Assert.Contains("\r\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_PropertiesJson_ContainsFormatAndRecordCount()
    {
        var request = this.CreateRequest(format: LoadFileFormat.Opt, count: 25);
        request.Tiff = request.Tiff with { PageRange = (1, 1) };
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        var json = await File.ReadAllTextAsync(result.PropertiesFilePath);
        var doc = System.Text.Json.JsonDocument.Parse(json);

        Assert.Equal("OPT (Image)", doc.RootElement.GetProperty("format").GetString());
        Assert.Equal(25, doc.RootElement.GetProperty("totalRecords").GetInt64());
    }

    [Fact]
    public async Task GenerateAsync_WithSeed_LoadfileOnly_DatAndOpt_BothDeterministic()
    {
        var request1 = this.CreateRequest(format: LoadFileFormat.Dat, count: 5);
        request1.Metadata = request1.Metadata with { Seed = 42 };
        var result1 = await LoadFileOnlyGenerator.GenerateAsync(request1);
        var content1 = await File.ReadAllTextAsync(result1.LoadFilePath);

        var request2 = this.CreateRequest(format: LoadFileFormat.Opt, count: 5);
        request2.Metadata = request2.Metadata with { Seed = 42 };
        var result2 = await LoadFileOnlyGenerator.GenerateAsync(request2);
        var content2 = await File.ReadAllTextAsync(result2.LoadFilePath);

        // DAT should have header, OPT should not
        Assert.Contains("Control Number", content1, StringComparison.Ordinal);
        Assert.DoesNotContain("Control Number", content2, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that when encoding chaos is enabled in DAT loadfile-only mode, the encoding anomaly
    /// is successfully written after the header line and the last data line when targeted.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    [Fact]
    public async Task GenerateAsync_LoadfileOnly_Dat_EncodingChaos_HeaderAndLastLine_Injected()
    {
        var request = this.CreateRequest(format: LoadFileFormat.Dat, count: 5);
        request.Chaos = request.Chaos with
        {
            ChaosMode = true,
            ChaosAmount = "100%",
            ChaosTypes = "encoding",
        };
        request.Metadata = request.Metadata with { Seed = 42 };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        // Verify properties JSON audit has all expected anomalies
        var json = await File.ReadAllTextAsync(result.PropertiesFilePath);
        var doc = JsonDocument.Parse(json);
        var totalAnomalies = doc.RootElement.GetProperty("chaosMode").GetProperty("totalAnomalies").GetInt32();

        // Total lines = 1 header + 5 data lines = 6 lines.
        // Under 100% chaos, all 6 lines should have an anomaly.
        Assert.Equal(6, totalAnomalies);

        // Let's also read the load file bytes and verify the invalid bytes (0xFE, 0xFF for UTF-8) are present.
        var bytes = await File.ReadAllBytesAsync(result.LoadFilePath);

        // The encoding anomaly bytes for UTF-8 are 0xFE, 0xFF.
        // Let's verify how many times they appear in the file.
        int occurrences = 0;
        for (int i = 0; i < bytes.Length - 1; i++)
        {
            if (bytes[i] == 0xFE && bytes[i + 1] == 0xFF)
            {
                occurrences++;
            }
        }

        // 6 lines targeted -> 6 boundaries where we expect the encoding anomalies
        Assert.Equal(6, occurrences);
    }

    [Fact]
    public async Task GenerateAsync_Dat_LoadfileOnly_WritesInStreamingFashion()
    {
        var writer = LoadFileWriterFactory.CreateWriter(LoadFileFormat.Dat, WriterMode.LoadfileOnly);

        // Warm up to force JIT compilation of all writer code
        var warmupRequest = this.CreateRequest(format: LoadFileFormat.Dat, count: 5);
        using var warmupMs = new MemoryStream();
        await writer.WriteAsync(warmupMs, warmupRequest, new List<FileData>(), null);

        var request = this.CreateRequest(format: LoadFileFormat.Dat, count: 50000);
        using var assertionStream = new StreamingAssertionStream(Stream.Null, maxWriteSize: 16384);

        await writer.WriteAsync(assertionStream, request, new List<FileData>(), null);
        await assertionStream.FlushAsync();

        Assert.True(assertionStream.WriteSizes.Count >= 100, $"Expected incremental streaming writes (>=100), got {assertionStream.WriteSizes.Count}.");
        Assert.All(assertionStream.WriteSizes, size => Assert.True(size <= 16384, $"Write size {size} exceeds 16KB buffer limit."));
        Assert.True(assertionStream.PeakLiveMemoryBytes < 35 * 1024 * 1024, $"Peak live memory growth {assertionStream.PeakLiveMemoryBytes} bytes exceeded the 35MB streaming limit.");
    }

    [Fact]
    public async Task GenerateAsync_Opt_LoadfileOnly_WritesInStreamingFashion()
    {
        var writer = LoadFileWriterFactory.CreateWriter(LoadFileFormat.Opt, WriterMode.LoadfileOnly);

        // Warm up to force JIT compilation of all writer code
        var warmupRequest = this.CreateRequest(format: LoadFileFormat.Opt, count: 5);
        using var warmupMs = new MemoryStream();
        await writer.WriteAsync(warmupMs, warmupRequest, new List<FileData>(), null);

        var request = this.CreateRequest(format: LoadFileFormat.Opt, count: 50000);
        using var assertionStream = new StreamingAssertionStream(Stream.Null, maxWriteSize: 16384);

        await writer.WriteAsync(assertionStream, request, new List<FileData>(), null);
        await assertionStream.FlushAsync();

        Assert.True(assertionStream.WriteSizes.Count >= 100, $"Expected incremental streaming writes (>=100), got {assertionStream.WriteSizes.Count}.");
        Assert.All(assertionStream.WriteSizes, size => Assert.True(size <= 16384, $"Write size {size} exceeds 16KB buffer limit."));
        Assert.True(assertionStream.PeakLiveMemoryBytes < 35 * 1024 * 1024, $"Peak live memory growth {assertionStream.PeakLiveMemoryBytes} bytes exceeded the 35MB streaming limit.");
    }

    [Fact]
    public async Task GenerateAsync_TiffAndJpgWithoutExplicitFormat_CreatesBothDatAndOpt()
    {
        // TIFF
        var tiffRequest = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = this.tempDir,
                FileCount = 5,
                FileType = "tiff",
            },
            LoadFile = new LoadFileConfig
            {
                Formats = new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
                Encoding = "UTF-8",
            },
            Delimiters = new DelimiterConfig { EndOfLine = "CRLF" },
            Metadata = new MetadataConfig { Seed = 42 },
            LoadfileOnly = true,
        };

        var tiffResult = await LoadFileOnlyGenerator.GenerateAsync(tiffRequest);

        var datFiles = Directory.GetFiles(this.tempDir, "*.dat");
        var optFiles = Directory.GetFiles(this.tempDir, "*.opt");

        Assert.Single(datFiles);
        Assert.Single(optFiles);

        // Delete all files in tempDir
        foreach (var f in Directory.GetFiles(this.tempDir))
        {
            File.Delete(f);
        }

        // JPG
        var jpgRequest = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = this.tempDir,
                FileCount = 5,
                FileType = "jpg",
            },
            LoadFile = new LoadFileConfig
            {
                Formats = new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
                Encoding = "UTF-8",
            },
            Delimiters = new DelimiterConfig { EndOfLine = "CRLF" },
            Metadata = new MetadataConfig { Seed = 42 },
            LoadfileOnly = true,
        };

        var jpgResult = await LoadFileOnlyGenerator.GenerateAsync(jpgRequest);

        datFiles = Directory.GetFiles(this.tempDir, "*.dat");
        optFiles = Directory.GetFiles(this.tempDir, "*.opt");

        Assert.Single(datFiles);
        Assert.Single(optFiles);
    }

    [Fact]
    public async Task GenerateAsync_TiffWithBates_ProducesCorrectPageSuffixes()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = this.tempDir,
                FileCount = 2,
                FileType = "tiff",
            },
            LoadFile = new LoadFileConfig
            {
                Formats = new List<LoadFileFormat> { LoadFileFormat.Opt },
                Encoding = "UTF-8",
            },
            Delimiters = new DelimiterConfig { EndOfLine = "CRLF" },
            Metadata = new MetadataConfig { Seed = 42 },
            Bates = new BatesNumberConfig
            {
                Prefix = "ABC001_",
                Start = 1,
                Digits = 5,
            },
            LoadfileOnly = true,
        };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.True(File.Exists(result.LoadFilePath));
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);

        // Verify first page of first document
        var parts1 = lines[0].Split(',');
        Assert.StartsWith("ABC001_00001", parts1[0], StringComparison.Ordinal);
        if (parts1[0].Contains("_", StringComparison.Ordinal))
        {
            Assert.Equal("ABC001_00001_001", parts1[0]);
        }

        Assert.Equal("Y", parts1[3]); // doc break

        // If there's a second page for first document, verify no doc break
        if (lines.Length > 1 && lines[1].StartsWith("ABC001_00001", StringComparison.Ordinal))
        {
            var parts2 = lines[1].Split(',');
            Assert.Equal("ABC001_00001_002", parts2[0]);
            Assert.Equal(string.Empty, parts2[3]); // no doc break
        }
    }

    private class StreamingAssertionStream : Stream
    {
        private readonly Stream inner;
        private readonly int maxWriteSize;
        private readonly long startMemory;

        public StreamingAssertionStream(Stream inner, int maxWriteSize)
        {
            this.inner = inner;
            this.maxWriteSize = maxWriteSize;
            this.startMemory = GC.GetTotalMemory(forceFullCollection: true);
        }

        public List<int> WriteSizes { get; } = new List<int>();

        public long PeakLiveMemoryBytes { get; private set; }

        public override bool CanRead => this.inner.CanRead;

        public override bool CanSeek => this.inner.CanSeek;

        public override bool CanWrite => this.inner.CanWrite;

        public override long Length => this.inner.Length;

        public override long Position { get => this.inner.Position; set => this.inner.Position = value; }

        public override void Flush() => this.inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => this.inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => this.inner.Seek(offset, origin);

        public override void SetLength(long value) => this.inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            this.WriteSizes.Add(count);

            if (count > this.maxWriteSize)
            {
                throw new InvalidOperationException($"Write size of {count} bytes exceeds the maximum streaming write size of {this.maxWriteSize} bytes.");
            }

            this.TrackMemory();
            this.inner.Write(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            this.WriteSizes.Add(count);

            if (count > this.maxWriteSize)
            {
                throw new InvalidOperationException($"Write size of {count} bytes exceeds the maximum streaming write size of {this.maxWriteSize} bytes.");
            }

            this.TrackMemory();
            await inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            this.WriteSizes.Add(buffer.Length);

            if (buffer.Length > this.maxWriteSize)
            {
                throw new InvalidOperationException($"Write size of {buffer.Length} bytes exceeds the maximum streaming write size of {this.maxWriteSize} bytes.");
            }

            this.TrackMemory();
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        private void TrackMemory()
        {
            if (this.WriteSizes.Count == 1 || this.WriteSizes.Count % 100 == 0)
            {
                long liveMemoryGrowth = GC.GetTotalMemory(forceFullCollection: true) - this.startMemory;
                this.PeakLiveMemoryBytes = Math.Max(this.PeakLiveMemoryBytes, liveMemoryGrowth);
            }
        }
    }

    [Fact]
    public async Task GenerateAsync_WithFamilies_SimulatesFamilyDataset()
    {
        var request = this.CreateRequest(count: 10);
        request.Output = request.Output with { FileType = "eml" };
        request.Metadata = request.Metadata with { WithFamilies = true, Seed = 42 };
        request.LoadFile = request.LoadFile with { AttachmentRate = 50 };

        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.True(File.Exists(result.LoadFilePath));
        var lines = await File.ReadAllLinesAsync(result.LoadFilePath);

        // Header must contain family columns
        Assert.Contains("BEGATTACH", lines[0], StringComparison.Ordinal);
        Assert.Contains("ENDATTACH", lines[0], StringComparison.Ordinal);
        Assert.Contains("PARENTDOCID", lines[0], StringComparison.Ordinal);

        // Let's verify that the total number of lines in DAT is header + parent count + child count
        long childCount = 0;
        for (long i = 1; i <= 10; i++)
        {
            if (Zipper.LoadFiles.FamilyPlan.HasAttachment(request, i))
            {
                childCount++;
            }
        }

        Assert.True(childCount > 0, "Seeded random did not yield any attachments");
        Assert.Equal(1 + 10 + childCount, lines.Length);

        // Check companion properties audit file
        Assert.True(File.Exists(result.PropertiesFilePath));
        var jsonContent = await File.ReadAllTextAsync(result.PropertiesFilePath);
        using var doc = JsonDocument.Parse(jsonContent);
        var totalRecords = doc.RootElement.GetProperty("totalRecords").GetInt64();
        Assert.Equal(10 + childCount, totalRecords);
        Assert.Equal(10 + childCount, result.TotalRecords);
    }

    [Fact]
    public async Task GenerateAsync_SequentialSameSecondCalls_AllocateDistinctBasenamesAndPreserveFirstLoadFile()
    {
        var request1 = this.CreateRequest(count: 5);
        var result1 = await LoadFileOnlyGenerator.GenerateAsync(request1);

        var request2 = this.CreateRequest(count: 5);
        var result2 = await LoadFileOnlyGenerator.GenerateAsync(request2);

        Assert.NotEqual(result1.LoadFilePath, result2.LoadFilePath);
        Assert.True(File.Exists(result1.LoadFilePath));
        Assert.True(File.Exists(result2.LoadFilePath));
        Assert.True(File.Exists(result1.PropertiesFilePath));
        Assert.True(File.Exists(result2.PropertiesFilePath));
    }

    [Fact]
    public async Task GenerateAsync_PreExistingLoadFile_AllocatesNonCollidingBasenameAndPreservesSentinelFile()
    {
        var baseName = $"loadfile_{DateTime.UtcNow:yyyyMMdd_HHmmss}";
        var sentinelFile = Path.Combine(this.tempDir, $"{baseName}.dat");
        var sentinelBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        await File.WriteAllBytesAsync(sentinelFile, sentinelBytes);

        var request = this.CreateRequest(count: 5);
        var result = await LoadFileOnlyGenerator.GenerateAsync(request);

        Assert.NotEqual(sentinelFile, result.LoadFilePath);
        Assert.True(File.Exists(sentinelFile));
        var preservedBytes = await File.ReadAllBytesAsync(sentinelFile);
        Assert.Equal(sentinelBytes, preservedBytes);
        Assert.True(File.Exists(result.LoadFilePath));
    }

    [Fact]
    public async Task GenerateAsync_FaultDuringGeneration_PreservesPreExistingFiles()
    {
        var sentinelFile = Path.Combine(this.tempDir, "preexisting.dat");
        var sentinelBytes = new byte[] { 0xAA, 0xBB, 0xCC };
        await File.WriteAllBytesAsync(sentinelFile, sentinelBytes);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var request = this.CreateRequest(count: 5);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => LoadFileOnlyGenerator.GenerateAsync(request, cts.Token));

        Assert.True(File.Exists(sentinelFile));
        var preservedBytes = await File.ReadAllBytesAsync(sentinelFile);
        Assert.Equal(sentinelBytes, preservedBytes);
    }

    [Fact]
    public void BuildSyntheticShells_UnseededReEnumeration_ProducesIdenticalRecordsAcrossPasses()
    {
        var request = this.CreateRequest(count: 25);
        request.Output = request.Output with { FileType = "tiff" };
        request.Metadata = request.Metadata with { Seed = null };

        var shells = LoadFileOnlyGenerator.BuildSyntheticShells(request);
        var firstPass = shells.Select(f => (f.WorkItem.Index, f.WorkItem.FilePathInZip, f.DataLength, f.PageCount)).ToList();
        var secondPass = shells.Select(f => (f.WorkItem.Index, f.WorkItem.FilePathInZip, f.DataLength, f.PageCount)).ToList();

        Assert.Equal(firstPass, secondPass);
    }
}
