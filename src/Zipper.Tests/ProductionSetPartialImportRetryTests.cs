using System.Globalization;
using System.Security.Cryptography;
using Xunit;
using Xunit.Abstractions;
using Zipper.Tests.TestHelpers;

namespace Zipper.Tests;

/// <summary>
/// Synthetic partial-import retry fixture (#1549). Generates a seeded five-document
/// Production Set through the normal entry point, commits it into a local receiver stub,
/// interrupts after two documents, then retries the unchanged delivery under a
/// skip-existing policy. Everything stays in the test's owned temporary directory and
/// no network or credentials are used.
/// </summary>
[Collection("ConsoleTests")]
public class ProductionSetPartialImportRetryTests : WorkingDirectoryTestBase
{
    private const string BatesPrefix = "RETRY";
    private const string ProductionId = "PARTIAL_RETRY";

    private static readonly string[] ExpectedIdentities = Enumerable.Range(1, 5)
        .Select(index => $"{BatesPrefix}{index:D8}")
        .ToArray();

    private readonly ITestOutputHelper output;

    public ProductionSetPartialImportRetryTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task FirstAttemptCommitsTwoThenRetrySkipExistingLeavesExactExpectedSet()
    {
        var delivery = await this.GenerateDeliveryAsync();
        var receiver = new PartialImportRetryReceiver();

        var firstAttempt = receiver.Deliver(delivery, maxCommits: 2);

        Assert.Equal(2, firstAttempt.Committed);
        Assert.Equal(2, receiver.Committed.Count);
        Assert.Equal(ExpectedIdentities.Take(2), receiver.Committed.Select(record => record.Identity));

        var retry = receiver.Deliver(delivery);

        Assert.Equal(3, retry.Committed);
        Assert.Equal(2, retry.SkippedExisting);
        Assert.Equal(0, retry.Replaced);
        Assert.Equal(5, receiver.Committed.Count);

        var expectedEvidence = delivery.ToDictionary(
            record => record.Identity,
            record => record.Evidence,
            StringComparer.Ordinal);
        var findings = PartialImportRetryReceiver.Analyze(receiver.Committed, ExpectedIdentities, expectedEvidence);

        Assert.Empty(findings.Missing);
        Assert.Empty(findings.Duplicated);
        Assert.Empty(findings.Changed);
        Assert.Equal(
            ExpectedIdentities.Order(StringComparer.Ordinal),
            receiver.Committed.Select(record => record.Identity).Order(StringComparer.Ordinal));

        foreach (var identity in ExpectedIdentities.Take(2))
        {
            Assert.Equal(
                expectedEvidence[identity],
                receiver.Committed.Single(record => record.Identity == identity).Evidence);
        }
    }

    [Fact]
    public async Task AppendDuplicatesStubFailsWithDuplicateIdentityFinding()
    {
        var delivery = await this.GenerateDeliveryAsync();
        var receiver = new PartialImportRetryReceiver { AppendDuplicates = true };

        receiver.Deliver(delivery, maxCommits: 2);
        receiver.Deliver(delivery);

        Assert.Equal(7, receiver.Committed.Count);
        var findings = PartialImportRetryReceiver.Analyze(
            receiver.Committed,
            ExpectedIdentities,
            delivery.ToDictionary(record => record.Identity, record => record.Evidence, StringComparer.Ordinal));

        Assert.Empty(findings.Missing);
        Assert.Empty(findings.Changed);
        Assert.Equal(
            ExpectedIdentities.Take(2).Order(StringComparer.Ordinal),
            findings.Duplicated.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ReplaceCommittedPayloadStubFailsWithPreservationFinding()
    {
        var delivery = await this.GenerateDeliveryAsync();
        var receiver = new PartialImportRetryReceiver { ReplaceCommittedPayload = true };

        receiver.Deliver(delivery, maxCommits: 2);

        var changedIdentity = ExpectedIdentities[0];
        var replacementDelivery = delivery
            .Select(record => record.Identity == changedIdentity
                ? record with { Evidence = Convert.ToHexString(SHA256.HashData("replacement payload"u8)).ToLowerInvariant() }
                : record)
            .ToArray();

        var retry = receiver.Deliver(replacementDelivery);

        Assert.Equal(1, retry.Replaced);
        Assert.Equal(5, receiver.Committed.Count);
        Assert.Equal(
            ExpectedIdentities.Order(StringComparer.Ordinal),
            receiver.Committed.Select(record => record.Identity).Order(StringComparer.Ordinal));

        var findings = PartialImportRetryReceiver.Analyze(
            receiver.Committed,
            ExpectedIdentities,
            delivery.ToDictionary(record => record.Identity, record => record.Evidence, StringComparer.Ordinal));

        Assert.Empty(findings.Missing);
        Assert.Empty(findings.Duplicated);
        var changed = Assert.Single(findings.Changed);
        Assert.Equal(changedIdentity, changed.Identity);
        Assert.Equal(delivery.Single(record => record.Identity == changedIdentity).Evidence, changed.ExpectedEvidence);
    }

    private async Task<IReadOnlyList<PartialImportDeliveryRecord>> GenerateDeliveryAsync()
    {
        var outputPath = Path.Combine(this.TempDir, "partial-import");
        Directory.CreateDirectory(outputPath);
        var count = ExpectedIdentities.Length.ToString(CultureInfo.InvariantCulture);
        string[] args =
        [
            "--production-set",
            "--production-id", ProductionId,
            "--bates-prefix", BatesPrefix,
            "--bates-start", "1",
            "--bates-digits", "8",
            "--count", count,
            "--volume-size", count,
            "--type", "pdf",
            "--seed", "42",
            "--output-path", outputPath,
        ];

        var (exitCode, stdout, stderr) = await ConsoleOutputCapture.RunWithCapturedOutputAsync(() => Program.Main(args));
        Assert.True(exitCode == 0, $"Program.Main failed with exit code {exitCode}. Stderr: {stderr}, Stdout: {stdout}");

        var productionPath = Path.Combine(outputPath, ProductionId);
        Assert.True(Directory.Exists(productionPath), $"Production Set directory not found: {productionPath}");

        var delivery = ReadDelivery(productionPath);
        Assert.Equal(ExpectedIdentities, delivery.Select(record => record.Identity));
        foreach (var record in delivery)
        {
            this.output.WriteLine($"{record.Identity} {record.NativePath} SHA-256 {record.Evidence}");
        }

        return delivery;
    }

    private static IReadOnlyList<PartialImportDeliveryRecord> ReadDelivery(string productionPath)
    {
        var datPath = Path.Combine(productionPath, "DATA", "loadfile.dat");
        var lines = File.ReadAllLines(datPath);
        Assert.NotEmpty(lines);

        var headers = DelimitedTestParser.ParseLine(lines[0], '\x14', '\xfe');
        var docIdIndex = headers.IndexOf("DOCID");
        var batesIndex = headers.IndexOf("BATES_NUMBER");
        var nativePathIndex = headers.IndexOf("NATIVE_PATH");
        Assert.True(docIdIndex >= 0, "Generated DAT is missing the DOCID column.");
        Assert.True(batesIndex >= 0, "Generated DAT is missing the BATES_NUMBER column.");
        Assert.True(nativePathIndex >= 0, "Generated DAT is missing the NATIVE_PATH column.");

        var records = new List<PartialImportDeliveryRecord>();
        foreach (var line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var fields = DelimitedTestParser.ParseLine(line, '\x14', '\xfe');
            var identity = fields[docIdIndex];
            if (string.IsNullOrEmpty(identity))
            {
                identity = fields[batesIndex];
            }

            var nativeRelativePath = fields[nativePathIndex].Replace('\\', Path.DirectorySeparatorChar);
            var nativePath = Path.Combine(productionPath, nativeRelativePath);
            Assert.True(File.Exists(nativePath), $"Native File referenced by the DAT is missing: {nativePath}");

            var evidence = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(nativePath))).ToLowerInvariant();
            records.Add(new PartialImportDeliveryRecord(identity, nativeRelativePath, evidence));
        }

        return records;
    }
}
