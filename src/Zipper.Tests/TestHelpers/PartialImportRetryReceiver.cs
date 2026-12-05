using Zipper.ManifestComparison;

namespace Zipper.Tests.TestHelpers;

/// <summary>One document in a consumer delivery, keyed by its DAT Control Number.</summary>
internal sealed record PartialImportDeliveryRecord(string Identity, string NativePath, string Evidence);

/// <summary>One record the receiver stub has committed, with the attempt that wrote it.</summary>
internal sealed record PartialImportCommittedRecord(string Identity, string NativePath, string Evidence, int Attempt);

/// <summary>Evidence observed for an identity that no longer matches the expected payload.</summary>
internal sealed record PartialImportEvidenceChange(
    string Identity,
    string ExpectedEvidence,
    IReadOnlyList<string> ActualEvidence);

/// <summary>Separate missing, duplicated, and changed findings for a final receiver state.</summary>
internal sealed record PartialImportFindings(
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Duplicated,
    IReadOnlyList<PartialImportEvidenceChange> Changed)
{
    public bool IsClean => this.Missing.Count == 0 && this.Duplicated.Count == 0 && this.Changed.Count == 0;
}

/// <summary>Outcome of one delivery attempt.</summary>
internal sealed record PartialImportAttemptResult(int Committed, int SkippedExisting, int Replaced);

/// <summary>
/// Deterministic local receiver stub for partial-import retry tests (#1549). It keeps
/// committed state in memory, so presenting the same delivery twice models a consumer
/// retrying an interrupted import. The default policy is skip-existing: an identity that
/// is already committed keeps its original evidence and is not written again.
/// </summary>
internal sealed class PartialImportRetryReceiver
{
    private readonly List<PartialImportCommittedRecord> committed = new();
    private int attempt;

    /// <summary>Gets or sets a value indicating whether existing identities are appended again.</summary>
    public bool AppendDuplicates { get; init; }

    /// <summary>Gets or sets a value indicating whether an existing identity's evidence is overwritten.</summary>
    public bool ReplaceCommittedPayload { get; init; }

    /// <summary>Gets the current committed records, including any duplicates.</summary>
    public IReadOnlyList<PartialImportCommittedRecord> Committed => this.committed;

    /// <summary>
    /// Presents a delivery to the receiver. <paramref name="maxCommits"/> models an
    /// interrupted first attempt that stops after committing that many records.
    /// </summary>
    public PartialImportAttemptResult Deliver(
        IReadOnlyList<PartialImportDeliveryRecord> delivery,
        int maxCommits = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCommits);

        this.attempt++;
        int committedThisAttempt = 0;
        int skippedExisting = 0;
        int replaced = 0;

        foreach (var record in delivery)
        {
            if (committedThisAttempt >= maxCommits)
            {
                break;
            }

            var existingIndex = this.committed.FindIndex(
                candidate => string.Equals(candidate.Identity, record.Identity, StringComparison.Ordinal));

            if (existingIndex >= 0)
            {
                if (this.AppendDuplicates)
                {
                    this.committed.Add(new PartialImportCommittedRecord(
                        record.Identity, record.NativePath, record.Evidence, this.attempt));
                    committedThisAttempt++;
                    continue;
                }

                if (this.ReplaceCommittedPayload)
                {
                    if (!string.Equals(this.committed[existingIndex].Evidence, record.Evidence, StringComparison.Ordinal))
                    {
                        this.committed[existingIndex] = this.committed[existingIndex] with
                        {
                            Evidence = record.Evidence,
                            Attempt = this.attempt,
                        };
                        replaced++;
                    }

                    continue;
                }

                skippedExisting++;
                continue;
            }

            this.committed.Add(new PartialImportCommittedRecord(
                record.Identity, record.NativePath, record.Evidence, this.attempt));
            committedThisAttempt++;
        }

        return new PartialImportAttemptResult(committedThisAttempt, skippedExisting, replaced);
    }

    /// <summary>
    /// Compares a final receiver state with the independently expected identity set and
    /// per-document evidence. Findings are reported by category, never merged.
    /// </summary>
    public static PartialImportFindings Analyze(
        IReadOnlyList<PartialImportCommittedRecord> committed,
        IReadOnlyList<string> expectedIdentities,
        IReadOnlyDictionary<string, string> expectedEvidence)
    {
        ArgumentNullException.ThrowIfNull(committed);
        ArgumentNullException.ThrowIfNull(expectedIdentities);
        ArgumentNullException.ThrowIfNull(expectedEvidence);

        // Reuse the Production Manifest comparison engine so missing (removed),
        // duplicated, and changed identities are classified the same way as a real
        // manifest comparison. The expected set is the prior manifest and the final
        // receiver state is the new manifest.
        var priorRecords = expectedIdentities
            .Select((identity, index) => new ComparisonRecord
            {
                BatesNumber = identity,
                ControlNumber = identity,
                Hash = expectedEvidence.TryGetValue(identity, out var evidence) ? evidence : string.Empty,
                SourceLine = index + 2,
            })
            .ToList();
        var newRecords = committed
            .Select((record, index) => new ComparisonRecord
            {
                BatesNumber = record.Identity,
                ControlNumber = record.Identity,
                Hash = record.Evidence,
                SourceLine = index + 2,
            })
            .ToList();

        var duplicates = ComparisonEngine.FindDuplicates(newRecords, "final");
        var result = ComparisonEngine.PerformComparison(
            priorRecords,
            newRecords,
            "replacement",
            new List<DuplicateDetail>(),
            duplicates,
            new List<string>(),
            "final");

        var missing = result.Details.Removed
            .Select(record => record.BatesNumber)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var duplicated = result.Details.Duplicates
            .Select(detail => string.IsNullOrEmpty(detail.BatesNumber) ? detail.ControlNumber : detail.BatesNumber)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var changed = result.Details.Changed
            .Select(detail => new PartialImportEvidenceChange(
                detail.BatesNumber,
                detail.PriorHash,
                new[] { detail.NewHash }))
            .OrderBy(detail => detail.Identity, StringComparer.Ordinal)
            .ToArray();

        return new PartialImportFindings(missing, duplicated, changed);
    }
}
