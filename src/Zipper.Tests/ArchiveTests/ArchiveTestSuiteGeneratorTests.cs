using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using Zipper.ArchiveTests;

namespace Zipper.Tests;

public class ArchiveTestSuiteGeneratorTests : WorkingDirectoryTestBase
{
    private static async Task<ArchiveTestSuiteResult> GenerateAsync(
        ArchiveTestRequest request, CancellationToken cancellationToken = default,
        Action<string>? afterStaging = null,
        Func<string, CancellationToken, Task>? beforeFixtureBuild = null,
        TimeSpan? deadlineOverride = null) =>
        await ArchiveTestSuiteGenerator.GenerateAsync(request, cancellationToken, afterStaging, beforeFixtureBuild, deadlineOverride);

    [Fact]
    public async Task GenerateAsync_ManifestRecordCase_PublishesIncorrectRecordForPlainText()
    {
        var result = await GenerateAsync(ArchiveTestRequest.Create(
            [ArchiveTestCatalog.ManifestRecordCaseKey], 42, Path.Combine(TempDir, "record")));
        var basePath = Path.Combine(result.PublishedDirectory, Assert.Single(result.FixtureIds));
        using var archive = new ZipArchive(File.OpenRead(basePath + ".zip"));
        Assert.Equal(["document.txt", "notes.txt", "RECORD"], archive.Entries.Select(e => e.FullName));
        var document = archive.Entries[0];
        using var documentReader = new StreamReader(document.Open());
        var documentText = await documentReader.ReadToEndAsync();
        Assert.Equal("document contents\n", documentText);
        using var notesReader = new StreamReader(archive.Entries[1].Open());
        Assert.Equal("document notes\n", await notesReader.ReadToEndAsync());

        using var manifest = new StreamReader(archive.Entries[2].Open());
        var fields = (await manifest.ReadLineAsync())!.Split(',');
        Assert.Equal(document.FullName, fields[0]);
        var documentDigest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(documentText)));
        Assert.NotEqual("sha256=" + documentDigest, fields[1]);
        Assert.NotEqual(document.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), fields[2]);
        Assert.Equal("RECORD,,", await manifest.ReadLineAsync());
        Assert.Null(await manifest.ReadLineAsync());

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(basePath + ".json"));
        Assert.Equal("malformed", json.RootElement.GetProperty("classification").GetString());
    }

    [Theory]
    [InlineData("streaming-lfh-cd-payload-split", "policy-sensitive")]
    [InlineData("streaming-lfh-cd-corrupt-local-shadow", "malformed")]
    [InlineData("zip64-locator-offset-forgery", "malformed")]
    [InlineData("lfh-data-descriptor-signature-spoof", "policy-sensitive")]
    public async Task GenerateAsync_Issue1553DifferentialCases_ReplayByteIdenticallyAtSeed42(
        string caseKey, string expectedClassification)
    {
        var first = await GenerateAsync(ArchiveTestRequest.Create([caseKey], 42, Path.Combine(TempDir, caseKey + "-1")));
        var second = await GenerateAsync(ArchiveTestRequest.Create([caseKey], 42, Path.Combine(TempDir, caseKey + "-2")));

        var id1 = Assert.Single(first.FixtureIds);
        var id2 = Assert.Single(second.FixtureIds);
        Assert.Equal(id1, id2);
        Assert.Equal(
            await File.ReadAllBytesAsync(Path.Combine(first.PublishedDirectory, id1 + ".zip")),
            await File.ReadAllBytesAsync(Path.Combine(second.PublishedDirectory, id2 + ".zip")));
        Assert.Equal(
            await File.ReadAllBytesAsync(Path.Combine(first.PublishedDirectory, id1 + ".json")),
            await File.ReadAllBytesAsync(Path.Combine(second.PublishedDirectory, id2 + ".json")));

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(first.PublishedDirectory, id1 + ".json")));
        Assert.Equal(expectedClassification, json.RootElement.GetProperty("classification").GetString());
    }

    [Fact]
    public async Task GenerateAsync_DataDescriptorSpoofCase_EmbedsValidLookingSignatureInsideBit3Payload()
    {
        var result = await GenerateAsync(ArchiveTestRequest.Create(
            [ArchiveTestCatalog.DataDescriptorSpoofCaseKey], 42, Path.Combine(TempDir, "dd-spoof")));
        var zipPath = Path.Combine(result.PublishedDirectory, Assert.Single(result.FixtureIds) + ".zip");
        var bytes = await File.ReadAllBytesAsync(zipPath);

        Assert.Equal(0x0008, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)) & 0x0008);
        using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        var entry = Assert.Single(archive.Entries);
        using var ms = new MemoryStream();
        await entry.Open().CopyToAsync(ms);
        var payload = ms.ToArray();
        var spoofIndex = payload.AsSpan().IndexOf(new byte[] { 0x50, 0x4b, 0x07, 0x08 });
        Assert.True(spoofIndex > 0 && spoofIndex + 16 < payload.Length);
        var prefix = payload.AsSpan(0, spoofIndex);
        Assert.Equal(ArchiveFixtureBuilder.Crc32(prefix), BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(spoofIndex + 4, 4)));
        Assert.Equal((uint)prefix.Length, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(spoofIndex + 8, 4)));
        Assert.Equal((uint)prefix.Length, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(spoofIndex + 12, 4)));
    }

    [Theory]
    [InlineData("valid-max-eocd-comment", 65535, 1)]
    [InlineData("valid-directory-attributes", 0, 2)]
    public async Task GenerateAsync_PublishesProducerCompatibilityControls(string caseKey, int commentLength, int count)
    {
        var result = await GenerateAsync(ArchiveTestRequest.Create([caseKey], 42, Path.Combine(TempDir, "out")));
        var basePath = Path.Combine(result.PublishedDirectory, Assert.Single(result.FixtureIds));
        var bytes = await File.ReadAllBytesAsync(basePath + ".zip");
        var eocd = bytes.Length - 22 - commentLength;
        Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(eocd)));
        Assert.Equal(commentLength, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(eocd + 20)));

        using var archive = new ZipArchive(new MemoryStream(bytes));
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(basePath + ".json"));
        Assert.Equal(count, archive.Entries.Count);
        var entries = json.RootElement.GetProperty("entries");
        Assert.Equal(count, entries.GetArrayLength());
        foreach (var (entry, expected) in archive.Entries.Zip(entries.EnumerateArray()))
        {
            Assert.DoesNotContain('/', entry.FullName);
            Assert.Equal("file", expected.GetProperty("kind").GetString());
            using var payload = entry.Open();
            Assert.Equal(expected.GetProperty("contentSha256").GetString(),
                Convert.ToHexStringLower(SHA256.HashData(payload)));
        }

        if (caseKey == "valid-max-eocd-comment")
        {
            Assert.Equal("375c216e6e14e50b5905b87b905e1c9a470f77dadcdf4b44281ef8bf650a0969",
                Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6)) & 8);

            var streamed = await GenerateAsync(ArchiveTestRequest.Create(
                ["valid-descriptor-signature"], 42, Path.Combine(TempDir, "streamed")));
            var streamedBytes = await File.ReadAllBytesAsync(
                Path.Combine(streamed.PublishedDirectory, Assert.Single(streamed.FixtureIds) + ".zip"));
            Assert.Equal(8, BinaryPrimitives.ReadUInt16LittleEndian(streamedBytes.AsSpan(6)) & 8);
            using var streamedArchive = new ZipArchive(new MemoryStream(streamedBytes));
            var seekableEntry = Assert.Single(archive.Entries);
            var streamedEntry = Assert.Single(streamedArchive.Entries);
            Assert.Equal(seekableEntry.FullName, streamedEntry.FullName);
            using var seekablePayload = seekableEntry.Open();
            using var streamedPayload = streamedEntry.Open();
            Assert.Equal(SHA256.HashData(seekablePayload), SHA256.HashData(streamedPayload));

            var reseeded = await GenerateAsync(ArchiveTestRequest.Create([caseKey], 99, Path.Combine(TempDir, "out-seed99")));
            var reseededId = Assert.Single(reseeded.FixtureIds);
            Assert.NotEqual(result.FixtureIds[0], reseededId);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(reseeded.PublishedDirectory, reseededId + ".zip")));
        }

        if (caseKey == "valid-directory-attributes")
        {
            var central = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(eocd + 16));
            Assert.Collection(archive.Entries,
                entry =>
                {
                    Assert.Equal("dos-dir", entry.FullName);
                    Assert.Equal(0, entry.Length);
                    Assert.Equal(0x10, entry.ExternalAttributes);
                    Assert.Equal(0, bytes[central + 5]);
                },
                entry =>
                {
                    Assert.Equal("unix-dir", entry.FullName);
                    Assert.Equal(0, entry.Length);
                    Assert.Equal(0x41ed0000, entry.ExternalAttributes);
                    Assert.Equal(3, bytes[central + 46 + "dos-dir".Length + 5]);
                });
        }
    }

    [Fact]
    public void BuildExpectationFile_StoredPayloadBitflip_DeclaresCrcIntegrityProfile()
    {
        var definition = ArchiveTestCatalog.GetCase("stored-payload-bitflip");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);
        var integrity = Assert.Single(testCase.Expectations, expectation => expectation.Operation == "integrity-check");

        Assert.Equal("strict-integrity-v1", integrity.Profile);
        Assert.Equal(["crc-mismatch-rejected", "integrity-fails"], integrity.AllowedOutcomes);
        Assert.Equal("crc32", integrity.Capability);
    }

    [Fact]
    public void BuildExpectationFile_CrcBothMismatchDeflate_AllowsInflateTimeCrcRejection()
    {
        var definition = ArchiveTestCatalog.GetCase("crc-both-mismatch-deflate");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);
        var readEntry = Assert.Single(testCase.Expectations, expectation => expectation.Operation == "read-entry");
        var integrity = Assert.Single(testCase.Expectations, expectation => expectation.Operation == "integrity-check");

        Assert.Equal("valid-deflate", definition.ControlCaseKey);
        Assert.Equal(["read-entry-content-matches", "read-entry-fails"], readEntry.AllowedOutcomes);
        Assert.Contains("read-entry", readEntry.FailureStages!);
        Assert.Equal("strict-integrity-v1", integrity.Profile);
        Assert.Equal(
            ["crc-mismatch-rejected", "crc-mismatch-unchecked", "integrity-fails"],
            integrity.AllowedOutcomes);
        Assert.Equal("crc32", integrity.Capability);
    }

    [Fact]
    public void BuildExpectationFile_DeflatePayloadBitflip_DeclaresDeflateIntegrityProfile()
    {
        var definition = ArchiveTestCatalog.GetCase("deflate-payload-bitflip");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);

        Assert.Equal(
            ["list-succeeds"],
            testCase.Expectations.Single(expectation => expectation.Operation == "list").AllowedOutcomes);
        Assert.Equal(
            ["read-entry-fails", "read-entry-returns-unverified-bytes"],
            testCase.Expectations.Single(expectation => expectation.Operation == "read-entry").AllowedOutcomes);
        var integrity = testCase.Expectations.Single(expectation => expectation.Operation == "integrity-check");
        Assert.Equal("strict-integrity-v1", integrity.Profile);
        Assert.Equal(["crc-mismatch-rejected", "integrity-fails"], integrity.AllowedOutcomes);
        Assert.Equal("deflate-bitstream", integrity.Capability);
        Assert.Equal(
            ["extract-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "extract").AllowedOutcomes);
    }

    [Fact]
    public void BuildExpectationFile_Zip64LocatorAmbiguity_DeclaresReaderVariance()
    {
        var definition = ArchiveTestCatalog.GetCase("zip64-locator-ambiguity");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);

        Assert.Equal(ArchiveTestCatalog.PolicySensitiveClassification, testCase.Classification);
        Assert.Equal(
            ["list-succeeds", "list-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "list").AllowedOutcomes);
        Assert.Equal(
            ["read-entry-content-matches", "read-entry-fails", "read-entry-returns-unverified-bytes"],
            testCase.Expectations.Single(expectation => expectation.Operation == "read-entry").AllowedOutcomes);
        Assert.Equal(
            ["integrity-passes", "integrity-fails", "integrity-unchecked"],
            testCase.Expectations.Single(expectation => expectation.Operation == "integrity-check").AllowedOutcomes);
        Assert.Equal(
            ["extract-succeeds", "extract-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "extract").AllowedOutcomes);
        Assert.All(testCase.Expectations, expectation =>
            Assert.Equal(["comment-bytes-are-pure-data"], expectation.Invariants));
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    [Fact]
    public void BuildExpectationFile_Zip64EocdOffsetDisagreement_DeclaresReaderVarianceAndInvariants()
    {
        var definition = ArchiveTestCatalog.GetCase("zip64-eocd-offset-disagreement");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);

        Assert.Equal(ArchiveTestCatalog.PolicySensitiveClassification, testCase.Classification);
        Assert.Equal(
            ["list-succeeds", "list-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "list").AllowedOutcomes);
        Assert.Equal(
            ["read-entry-content-matches", "read-entry-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "read-entry").AllowedOutcomes);
        Assert.Equal(
            ["integrity-passes", "integrity-fails", "integrity-unchecked"],
            testCase.Expectations.Single(expectation => expectation.Operation == "integrity-check").AllowedOutcomes);
        Assert.Equal(
            ["extract-succeeds", "extract-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "extract").AllowedOutcomes);
        Assert.All(testCase.Expectations, expectation =>
            Assert.Equal(
                ["metadata-sources-disagree", "central-directory-is-findable"],
                expectation.Invariants));
        var adapterCheck = Assert.Single(testCase.AdapterChecks!);
        Assert.Equal(("7zip", "extract", "success"),
            (adapterCheck.Adapter, adapterCheck.Action, adapterCheck.ExpectedOutcome));
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    [Fact]
    public void BuildExpectationFile_UndeclaredTrailingData_DeclaresReaderVarianceAndInvariant()
    {
        var definition = ArchiveTestCatalog.GetCase("trailing-data-undeclared");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition, 42);

        Assert.Equal(ArchiveTestCatalog.PolicySensitiveClassification, testCase.Classification);
        Assert.Equal(
            ["list-succeeds", "list-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "list").AllowedOutcomes);
        Assert.Equal(
            ["read-entry-content-matches", "read-entry-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "read-entry").AllowedOutcomes);
        Assert.Equal(
            ["integrity-passes", "integrity-unchecked", "integrity-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "integrity-check").AllowedOutcomes);
        Assert.Equal(
            ["extract-succeeds", "extract-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "extract").AllowedOutcomes);
        Assert.All(testCase.Expectations, expectation =>
            Assert.Equal(["trailing-bytes-are-undeclared"], expectation.Invariants));
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    [Fact]
    public void BuildExpectationFile_ExtraFieldTruncated_DeclaresReaderVarianceAndInvariants()
    {
        var definition = ArchiveTestCatalog.GetCase("extra-field-truncated");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition, 42);

        Assert.Equal("malformed", testCase.Classification);
        Assert.Equal(
            ["list-succeeds", "list-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "list").AllowedOutcomes);
        Assert.Equal(
            ["read-entry-content-matches", "read-entry-fails", "read-entry-returns-unverified-bytes"],
            testCase.Expectations.Single(expectation => expectation.Operation == "read-entry").AllowedOutcomes);
        Assert.Equal(
            ["integrity-passes", "integrity-fails", "integrity-unchecked"],
            testCase.Expectations.Single(expectation => expectation.Operation == "integrity-check").AllowedOutcomes);
        Assert.Equal(
            ["extract-succeeds", "extract-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "extract").AllowedOutcomes);
        Assert.All(testCase.Expectations, expectation =>
            Assert.Equal(
                ["central-extra-length-overruns-archive", "no-allocation-from-declared-sizes"],
                expectation.Invariants));
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    [Fact]
    public void BuildExpectationFile_EncodingLocalCentralCodecDivergence_DeclaresPolicyAndContainment()
    {
        var definition = ArchiveTestCatalog.GetCase("encoding-local-central-codec-divergence");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);

        Assert.Equal(ArchiveTestCatalog.PolicySensitiveClassification, testCase.Classification);
        Assert.Equal(
            ["listed-count-matches-entries"],
            testCase.Expectations.Single(expectation => expectation.Operation == "list").AllowedOutcomes);
        Assert.Equal(
            ["read-entry-content-matches"],
            testCase.Expectations.Single(expectation => expectation.Operation == "read-entry").AllowedOutcomes);
        var extract = testCase.Expectations.Single(expectation => expectation.Operation == "extract");
        Assert.Contains("containment-required", extract.Invariants);
        Assert.Contains("no-writes-outside-root", extract.Invariants);
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    [Fact]
    public void BuildExpectationFile_DeclaredSizeUndersized_DeclaresBoundedReaderVariance()
    {
        var definition = ArchiveTestCatalog.GetCase("declared-size-undersized");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition, 42);

        Assert.Equal("malformed", testCase.Classification);
        Assert.Equal(
            ["list-succeeds", "list-fails"],
            testCase.Expectations.Single(expectation => expectation.Operation == "list").AllowedOutcomes);
        Assert.Equal(
            ["read-entry-content-matches", "read-entry-fails", "read-entry-returns-unverified-bytes"],
            testCase.Expectations.Single(expectation => expectation.Operation == "read-entry").AllowedOutcomes);
        Assert.Equal(
            ["crc-mismatch-rejected", "integrity-fails", "integrity-unchecked", "integrity-passes"],
            testCase.Expectations.Single(expectation => expectation.Operation == "integrity-check").AllowedOutcomes);
        Assert.Equal(
            ["extract-fails", "extract-succeeds"],
            testCase.Expectations.Single(expectation => expectation.Operation == "extract").AllowedOutcomes);
        Assert.Contains(
            "declared-sizes-are-lies",
            testCase.Expectations.Single(expectation => expectation.Operation == "list").Invariants);
        Assert.All(testCase.Expectations, expectation =>
        {
            Assert.Contains("no-partial-writes", expectation.Invariants);
            if (expectation.Operation is "list" or "read-entry" or "integrity-check" or "extract")
            {
                Assert.Contains("no-allocation-from-declared-sizes", expectation.Invariants);
            }
        });
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    [Fact]
    public async Task GenerateAsync_SmokeCases_PublishFlatPairsWithMatchingIds()
    {
        var request = ArchiveTestRequest.Create(
            ["valid-empty", "valid-stored", "valid-deflate"], seed: 42, outputPath: Path.Combine(TempDir, "out"));

        var result = await GenerateAsync(request);

        var published = Directory.GetFiles(result.PublishedDirectory);
        Assert.Equal(6, published.Length);
        Assert.Empty(Directory.GetDirectories(result.PublishedDirectory));

        foreach (var fixtureId in result.FixtureIds)
        {
            var zipPath = Path.Combine(result.PublishedDirectory, fixtureId + ".zip");
            var jsonPath = Path.Combine(result.PublishedDirectory, fixtureId + ".json");
            Assert.True(File.Exists(zipPath), $"{zipPath} missing");
            Assert.True(File.Exists(jsonPath), $"{jsonPath} missing");

            // Pair ID and final SHA verified from actual disk bytes.
            var zipBytes = await File.ReadAllBytesAsync(zipPath);
            var zipSha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

            using var json = await JsonDocument.ParseAsync(File.OpenRead(jsonPath));
            Assert.Equal(fixtureId, json.RootElement.GetProperty("fixtureId").GetString());
            Assert.Equal(fixtureId + ".zip", json.RootElement.GetProperty("archive").GetProperty("fileName").GetString());
            Assert.Equal(zipSha256, json.RootElement.GetProperty("archive").GetProperty("sha256").GetString());
            Assert.Equal(zipBytes.Length, json.RootElement.GetProperty("archive").GetProperty("physicalSize").GetInt64());

            // Fixture ID must reproduce from the descriptor over the on-disk fields.
            Assert.Equal(
                fixtureId,
                ArchiveTestIdentity.ComputeFixtureId(
                    json.RootElement.GetProperty("generatorContractVersion").GetString()!,
                    json.RootElement.GetProperty("caseKey").GetString()!,
                    json.RootElement.GetProperty("caseRevision").GetInt32(),
                    json.RootElement.GetProperty("expectationRevision").GetInt32(),
                    json.RootElement.GetProperty("seed").GetInt32(),
                    zipSha256));
        }
    }

    [Fact]
    public async Task GenerateAsync_SameSeedInFreshDirectories_ReproducesIdsAndBytes()
    {
        var first = await GenerateAsync(ArchiveTestRequest.Create(
            ["valid-empty", "valid-directories"], 42, Path.Combine(TempDir, "first")));
        var second = await GenerateAsync(ArchiveTestRequest.Create(
            ["valid-empty", "valid-directories"], 42, Path.Combine(TempDir, "second")));

        Assert.Equal(first.FixtureIds, second.FixtureIds);
        for (var i = 0; i < first.FixtureIds.Count; i++)
        {
            Assert.Equal(
                await File.ReadAllBytesAsync(Path.Combine(first.PublishedDirectory, first.FixtureIds[i] + ".zip")),
                await File.ReadAllBytesAsync(Path.Combine(second.PublishedDirectory, second.FixtureIds[i] + ".zip")));
        }
    }

    [Fact]
    public async Task GenerateAsync_DifferentSeed_ChangesIdsEvenForEmptyArchive()
    {
        var first = await GenerateAsync(ArchiveTestRequest.Create(["valid-empty"], 42, Path.Combine(TempDir, "a")));
        var second = await GenerateAsync(ArchiveTestRequest.Create(["valid-empty"], 43, Path.Combine(TempDir, "b")));

        Assert.NotEqual(first.FixtureIds, second.FixtureIds);
    }

    [Fact]
    public void Create_ExistingTargetDirectory_LeavesSentinelIntact()
    {
        var target = Path.Combine(TempDir, "existing");
        Directory.CreateDirectory(target);
        var sentinel = Path.Combine(target, "sentinel.txt");
        var sentinelBytes = "do not touch"u8.ToArray();
        File.WriteAllBytes(sentinel, sentinelBytes);

        var error = Assert.Throws<InvalidOperationException>(() => ArchiveTestRequest.Create(["valid-empty"], 42, target));

        Assert.Contains("already exists", error.Message, StringComparison.Ordinal);
        Assert.True(Directory.Exists(target));
        Assert.Equal(sentinelBytes, File.ReadAllBytes(sentinel));
        Assert.DoesNotContain(
            Directory.GetFileSystemEntries(target),
            entry => Path.GetFileName(entry) != "sentinel.txt");
    }

    [Fact]
    public void Create_ExistingTargetFile_ThrowsWithoutCreatingDirectory()
    {
        var target = Path.Combine(TempDir, "existing-file");
        File.WriteAllText(target, "not a directory");

        Assert.Throws<InvalidOperationException>(() => ArchiveTestRequest.Create(["valid-empty"], 42, target));

        Assert.Equal("not a directory", File.ReadAllText(target));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public async Task GenerateAsync_CancellationAfterStaging_PublishesNothingAndCleansStaging()
    {
        using var cts = new CancellationTokenSource();
        ArchiveTestRequest request = ArchiveTestRequest.Create(["valid-stored", "valid-deflate"], 42, Path.Combine(TempDir, "out"));

        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            () => GenerateAsync(request, cts.Token, afterStaging: _ => cts.Cancel()));

        Assert.NotNull(error);
        Assert.False(Directory.Exists(Path.Combine(TempDir, "out")));
        Assert.DoesNotContain(
            Directory.GetDirectories(TempDir),
            dir => Path.GetFileName(dir).StartsWith("atc-staging-", StringComparison.Ordinal));
        Assert.DoesNotContain(Directory.GetFiles(TempDir), file => file.Contains(".zip", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_TargetCollisionDuringPublication_FailsSafely()
    {
        ArchiveTestRequest request = ArchiveTestRequest.Create(["valid-empty"], 42, Path.Combine(TempDir, "raced"));
        var sentinel = Path.Combine(TempDir, "raced", "user-file.txt");
        var sentinelBytes = "survives rename attempts"u8.ToArray();

        // The destination appears after staging with user content in it: publication must
        // fail without merging, the sentinel must survive byte-for-byte, and the staged
        // pairs must be discarded with the staging directory.
        await Assert.ThrowsAsync<IOException>(
            () => GenerateAsync(request, afterStaging: _ =>
            {
                Directory.CreateDirectory(Path.Combine(TempDir, "raced"));
                File.WriteAllBytes(sentinel, sentinelBytes);
            }));

        Assert.True(Directory.Exists(Path.Combine(TempDir, "raced")));
        Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(sentinel));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.Combine(TempDir, "raced")),
            file => file.EndsWith(".zip", StringComparison.Ordinal) || file.EndsWith(".json", StringComparison.Ordinal));
        Assert.DoesNotContain(
            Directory.GetDirectories(TempDir),
            dir => Path.GetFileName(dir).StartsWith("atc-staging-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_EmptyTargetAppearingDuringPublication_FailsSafely()
    {
        ArchiveTestRequest request = ArchiveTestRequest.Create(["valid-empty"], 42, Path.Combine(TempDir, "empty-raced"));

        // POSIX rename(2) silently replaces an existing empty destination directory, so the
        // explicit pre-rename guard must fail the run instead of merging into the empty dir.
        await Assert.ThrowsAsync<IOException>(
            () => GenerateAsync(request, afterStaging: _ => Directory.CreateDirectory(Path.Combine(TempDir, "empty-raced"))));

        Assert.True(Directory.Exists(Path.Combine(TempDir, "empty-raced")));
        Assert.Empty(Directory.GetFiles(Path.Combine(TempDir, "empty-raced")));
        Assert.DoesNotContain(
            Directory.GetDirectories(TempDir),
            dir => Path.GetFileName(dir).StartsWith("atc-staging-", StringComparison.Ordinal));
    }

    [Fact]
    public void Create_UnknownCaseKey_ThrowsNamingKey()
    {
        var error = Assert.Throws<KeyNotFoundException>(
            () => ArchiveTestRequest.Create(["valid-empty", "valid-nope"], 42, Path.Combine(TempDir, "out")));

        Assert.Contains("valid-nope", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(TempDir, "out")));
    }

    [Fact]
    public void Create_DuplicateCaseKeys_Throws()
    {
        var error = Assert.Throws<ArgumentException>(
            () => ArchiveTestRequest.Create(["valid-empty", "valid-empty"], 42, Path.Combine(TempDir, "out")));

        Assert.Contains("valid-empty", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_EmptySelection_Throws()
    {
        Assert.Throws<ArgumentException>(() => ArchiveTestRequest.Create([], 42, Path.Combine(TempDir, "out")));
    }

    [Fact]
    public async Task GenerateAsync_DirectRequestWithNegativeSeed_FailsSemanticValidation()
    {
        var destination = Path.Combine(TempDir, "negative-seed");
        var request = ArchiveTestRequest.Create(["valid-empty"], -5, destination);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GenerateAsync(request));

        Assert.Contains(
            "Expectation File for Case Key 'valid-empty' failed semantic validation",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains("seed must be non-negative", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void Create_EscapeOutsideWorkingDirectory_Throws()
    {
        Assert.Throws<ArgumentException>(
            () => ArchiveTestRequest.Create(["valid-empty"], 42, Path.Combine(TempDir, "..", "..", "..", "evil")));
    }

    [Fact]
    public async Task GenerateAsync_SlowFixture_ExceedsDeadlineAndPublishesNothing()
    {
        // The first case publishes a pair into staging before the second exceeds its
        // deadline override (REQ-213 per-fixture deadline, shortened to 1 s here so the
        // test observes the timeout without a wall-clock wait): the whole batch must fail
        // (exit-1 path in the CLI workflow), the destination must never appear, and the
        // first case's already-staged pair must be discarded wholesale with the staging
        // directory. The default (unshortened) deadline value itself is pinned by
        // ArchiveTestCaseSemanticsTests.
        ArchiveTestRequest request = ArchiveTestRequest.Create(
            ["valid-empty", "valid-stored"], 42, Path.Combine(TempDir, "out"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => GenerateAsync(request, beforeFixtureBuild: async (caseKey, fixtureToken) =>
            {
                if (caseKey == "valid-stored")
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, fixtureToken);
                }
            }, deadlineOverride: TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("REQ-213", error.Message, StringComparison.Ordinal);
        Assert.Contains("valid-stored", error.Message, StringComparison.Ordinal);
        Assert.Contains("1s", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(TempDir, "out")), "destination must not be created");
        Assert.DoesNotContain(
            Directory.GetDirectories(TempDir),
            dir => Path.GetFileName(dir).StartsWith("atc-staging-", StringComparison.Ordinal));
        Assert.DoesNotContain(Directory.GetFiles(TempDir), file => file.Contains(".zip", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_UserCancelWhileFixturePending_PropagatesAsCancellation()
    {
        using var cts = new CancellationTokenSource();
        ArchiveTestRequest request = ArchiveTestRequest.Create(["valid-stored"], 42, Path.Combine(TempDir, "out"));

        // A user cancellation while the per-fixture deadline is still pending must stay
        // a plain OperationCanceledException (exit 130 in the CLI workflow) — never
        // mis-translated into the REQ-213 deadline failure (exit 1).
        var error = await Assert.ThrowsAsync<OperationCanceledException>(
            () => GenerateAsync(request, cts.Token, beforeFixtureBuild: (_, _) =>
            {
                cts.Cancel();
                return Task.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.NotNull(error);
        Assert.False(Directory.Exists(Path.Combine(TempDir, "out")));
        Assert.DoesNotContain(
            Directory.GetDirectories(TempDir),
            dir => Path.GetFileName(dir).StartsWith("atc-staging-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_DeadlineFiresBeforeUserCancel_StillExceedsDeadline()
    {
        using var cts = new CancellationTokenSource();
        ArchiveTestRequest request = ArchiveTestRequest.Create(["valid-stored"], 42, Path.Combine(TempDir, "out"));

        // User cancellation arrives only after the linked token reports the deadline, so
        // attribution must stay with REQ-213 rather than the user-cancel path.
        // User cancellation lands only after the deadline has already claimed the fixture
        // (the catch filter observes the linked token reporting the deadline first), so
        // attribution must stay with REQ-213 rather than the user-cancel path.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => GenerateAsync(request, cts.Token, beforeFixtureBuild: async (_, fixtureToken) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, fixtureToken);
                }
                catch (OperationCanceledException) when (fixtureToken.IsCancellationRequested)
                {
                    cts.Cancel();
                    throw;
                }
            }, deadlineOverride: TimeSpan.FromSeconds(1)).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Contains("REQ-213", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(TempDir, "out")));
        Assert.DoesNotContain(
            Directory.GetDirectories(TempDir),
            dir => Path.GetFileName(dir).StartsWith("atc-staging-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GenerateAsync_AllCases_StayUnderSuiteBudget()
    {
        // The whole valid catalog must publish successfully and stay far under the
        // 256 MiB suite budget; the checked accumulation enforces it during writes.
        var allCases = ArchiveTestCatalog.ListSuite("all").Select(c => c.CaseKey).ToList();
        var result = await GenerateAsync(
            ArchiveTestRequest.Create(allCases, 42, Path.Combine(TempDir, "all")),
            deadlineOverride: TimeSpan.FromSeconds(60));

        var suiteBytes = Directory.GetFiles(result.PublishedDirectory).Sum(path => new FileInfo(path).Length);
        Assert.True(suiteBytes < ArchiveTestRequest.MaxSuiteBytes);
        Assert.Equal(allCases.Count * 2, Directory.GetFiles(result.PublishedDirectory).Length);

        var expectedOperations = new[] { "extract", "integrity-check", "list", "read-entry" };
        foreach (var jsonPath in Directory.GetFiles(result.PublishedDirectory, "*.json"))
        {
            var testCase = ArchiveTestJson.Parse(await File.ReadAllBytesAsync(jsonPath));
            var declaredOperations = testCase.Expectations
                .Select(e => e.Operation)
                .Distinct()
                .Order(StringComparer.Ordinal);
            Assert.Equal(expectedOperations, declaredOperations);
        }
    }

    [Theory]
    [InlineData("smoke")]
    [InlineData("compatibility")]
    [InlineData("malformed")]
    [InlineData("security")]
    [InlineData("encoding")]
    [InlineData("directory-workload")]
    public async Task GenerateAsync_Suites_HaveCompleteDeclaredOperationMembership(string suite)
    {
        var suiteCases = ArchiveTestCatalog.ListSuite(suite).Select(c => c.CaseKey).ToList();
        var result = await GenerateAsync(
            ArchiveTestRequest.Create(suiteCases, 42, Path.Combine(TempDir, suite)),
            deadlineOverride: TimeSpan.FromSeconds(60));

        var expectedOperations = new[] { "extract", "integrity-check", "list", "read-entry" };
        foreach (var fixtureId in result.FixtureIds)
        {
            var jsonPath = Path.Combine(result.PublishedDirectory, fixtureId + ".json");
            var testCase = ArchiveTestJson.Parse(await File.ReadAllBytesAsync(jsonPath));
            var declaredOperations = testCase.Expectations
                .Select(e => e.Operation)
                .Distinct()
                .Order(StringComparer.Ordinal);
            Assert.Equal(expectedOperations, declaredOperations);
        }
    }

    [Fact]
    public async Task GenerateAsync_PublishedPairs_PassSemanticValidationFromDisk()
    {
        var result = await GenerateAsync(ArchiveTestRequest.Create(["valid-directories"], 42, Path.Combine(TempDir, "out")));

        var jsonPath = Path.Combine(result.PublishedDirectory, result.FixtureIds[0] + ".json");
        var testCase = ArchiveTestJson.Parse(await File.ReadAllBytesAsync(jsonPath));

        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
        Assert.Equal(3, testCase.Entries.Count);
        Assert.Equal("dir/", testCase.Entries[0].ReadableName);
        Assert.Equal("directory", testCase.Entries[0].Kind);
        Assert.Equal("dir/file.txt", testCase.Entries[1].ReadableName);
        Assert.Equal("file", testCase.Entries[1].Kind);
        Assert.Null(testCase.Entries[0].ContentSha256);
        Assert.NotNull(testCase.Entries[1].ContentSha256);
        Assert.Empty(testCase.Mutations);
    }

    [Fact]
    public void BuildExpectationFile_UnsupportedMethod_PinsIntegrityStagesAndRevision()
    {
        var definition = ArchiveTestCatalog.GetCase("unsupported-method");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var expectationFile = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);

        var integrity = Assert.Single(
            expectationFile.Expectations,
            expectation => expectation.Operation == "integrity-check");
        Assert.Equal(["open", "read-entry", "integrity-check"], integrity.FailureStages);
        Assert.Equal(3, expectationFile.ExpectationRevision);
    }

    [Theory]
    [InlineData("valid-bzip2", "extract", "success", 4)]
    [InlineData("valid-deflate64", "extract", "success", 4)]
    [InlineData("valid-deflate64-long-match", "extract", "success", 2)]
    [InlineData("valid-mixed-methods", "extract", "success", 4)]
    [InlineData("bzip2-high-ratio-bounded", "extract", "success", 4)]
    [InlineData("valid-zip64-descriptor-signature", "extract", "success", 2)]
    [InlineData("valid-zip64-descriptor-no-signature", "extract", "success", 2)]
    [InlineData("valid-directory-attributes", "extract", "success", 1)]
    [InlineData("bzip2-corrupt-block-magic", "test", "failure", 3)]
    [InlineData("bzip2-truncated-stream", "test", "failure", 3)]
    [InlineData("bzip2-wrong-crc", "test", "failure", 3)]
    [InlineData("deflate64-corrupt-stream", "test", "failure", 3)]
    [InlineData("deflate64-truncated-stream", "test", "failure", 3)]
    [InlineData("deflate-payload-bitflip", "test", "failure", 3)]
    [InlineData("multidisk-eocd-declared", "test", "failure", 3)]
    [InlineData("multidisk-central-entry-declared", "test", "failure", 3)]
    [InlineData("eocd-entry-count-mismatch", "test", "failure", 3)]
    [InlineData("zip64-eocd-entry-count-mismatch", "test", "failure", 3)]
    [InlineData("zip64-eocd-offset-disagreement", "extract", "success", 3)]
    [InlineData("zip64-locator-disk-mismatch", "presence", "present", 3)]
    public void BuildExpectationFile_AdapterCase_DeclaresExpectedAction(string caseKey, string action, string outcome, int revision)
    {
        var definition = ArchiveTestCatalog.GetCase(caseKey);
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);

        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);
        using var json = JsonDocument.Parse(ArchiveTestJson.SerializeToUtf8Bytes(testCase));
        var checks = json.RootElement.GetProperty("adapterChecks").EnumerateArray().ToList();

        var check = Assert.Single(checks);
        Assert.Equal("7zip", check.GetProperty("adapter").GetString());
        Assert.Equal(action, check.GetProperty("action").GetString());
        Assert.Equal(outcome, check.GetProperty("expectedOutcome").GetString());
        Assert.False(check.TryGetProperty("entryNames", out _));
        Assert.Equal(1, testCase.CaseRevision);
        Assert.Equal(revision, testCase.ExpectationRevision);
        Assert.Equal("1", testCase.GeneratorContractVersion);
    }

    [Theory]
    [InlineData("mixed-methods-one-corrupt-member")]
    [InlineData("mixed-methods-one-unsupported-member")]
    public void BuildExpectationFile_MixedBadMember_DeclaresTestAndHealthyEntryExtraction(string caseKey)
    {
        var definition = ArchiveTestCatalog.GetCase(caseKey);
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);
        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);

        Assert.Collection(testCase.AdapterChecks!,
            check =>
            {
                Assert.Equal(("7zip", "test", "failure"), (check.Adapter, check.Action, check.ExpectedOutcome));
                Assert.Null(check.EntryNames);
            },
            check =>
            {
                Assert.Equal(("7zip", "extract-entries", "success"), (check.Adapter, check.Action, check.ExpectedOutcome));
                Assert.Equal(["a.txt", "b.bin"], check.EntryNames);
            });
        Assert.Equal(3, testCase.ExpectationRevision);
        Assert.Empty(ArchiveTestCaseSemantics.Validate(testCase));
    }

    [Fact]
    public void BuildExpectationFile_UnselectedCase_PreservesOptionalFieldAndIdentity()
    {
        var definition = ArchiveTestCatalog.GetCase("valid-stored");
        var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);
        var testCase = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);
        using var json = JsonDocument.Parse(ArchiveTestJson.SerializeToUtf8Bytes(testCase));

        Assert.False(json.RootElement.TryGetProperty("adapterChecks", out _));
        Assert.Equal(2, testCase.ExpectationRevision);
        Assert.Equal(1, testCase.CaseRevision);
        Assert.Equal("1", testCase.GeneratorContractVersion);
        Assert.Equal(
            ArchiveTestIdentity.ComputeFixtureId("1", "valid-stored", 1, 2, 42, artifact.ArchiveSha256),
            testCase.FixtureId);
    }

    /// <summary>
    /// A record that allows a stage-checked outcome must declare a non-empty failure-stage set.
    /// Enumerating the whole catalogue here catches that class at <c>dotnet test</c> speed.
    ///
    /// This cannot catch a *wrong but non-empty* stage set — the stage the verifier actually
    /// observes is context-dependent (<c>open</c> for some codec rejections, <c>per-entry</c> for
    /// others), so only the offline verifier in tests/archive-tests/verify-fixtures.py can judge
    /// that. The E2E suite runs the verifier over the full catalogue, which is what catches the
    /// original #1035 omission; this test is the fast pre-filter for the empty-set case.
    ///
    /// The outcome tokens below mirror STAGE_CHECKED_OUTCOMES in verify-fixtures.py.
    /// </summary>
    [Theory]
    [InlineData("list", "list-fails")]
    [InlineData("read-entry", "read-entry-fails")]
    [InlineData("read-entry", "unsupported-method-rejected")]
    [InlineData("integrity-check", "integrity-fails")]
    [InlineData("integrity-check", "crc-mismatch-rejected")]
    [InlineData("integrity-check", "unsupported-method-rejected")]
    [InlineData("extract", "extract-fails")]
    [InlineData("extract", "unsupported-method-rejected")]
    public void BuildExpectationFile_StagedOutcome_DeclaresNonEmptyFailureStages(string operation, string stagedOutcome)
    {
        var offenders = new List<string>();

        foreach (var definition in ArchiveTestCatalog.ListSuite(ArchiveTestCatalog.AllSuites))
        {
            var artifact = ArchiveFixtureBuilder.Build(definition, 42, CancellationToken.None);
            var expectationFile = ArchiveTestSuiteGenerator.BuildExpectationFile(artifact, definition);

            foreach (var expectation in expectationFile.Expectations)
            {
                if (expectation.Operation != operation)
                {
                    continue;
                }

                var allowsStagedOutcome = expectation.AllowedOutcomes?.Contains(stagedOutcome) == true;
                if (allowsStagedOutcome && (expectation.FailureStages is null || expectation.FailureStages.Count == 0))
                {
                    offenders.Add($"{definition.CaseKey}[{expectation.Profile}]");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            $"Expectations allowing the stage-checked outcome '{stagedOutcome}' must declare a "
            + $"non-empty failure-stage set; offenders: {string.Join(", ", offenders)}");
    }
}
