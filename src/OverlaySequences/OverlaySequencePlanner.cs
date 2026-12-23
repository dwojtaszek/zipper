using System.Globalization;

namespace Zipper.OverlaySequences;

/// <summary>
/// Pure Seed-driven Overlay Sequence plan (REQ-289). Same Seed always yields the same
/// rows, correction files, and expected end states.
/// </summary>
internal static class OverlaySequencePlanner
{
    internal const string BatesPrefix = "SEQ";
    internal const string SharedOverlayKey = "SHAREDKEY";
    internal const char MultiValueDelimiter = ';';
    internal const char NestedValueDelimiter = '\\';
    internal const string BlankValueRule = "overlay-writes-cell";
    internal const string Platform = "relativity-rdc";
    internal const int SchemaVersion = 1;

    private static readonly string[] Custodians = ["CUSTODIAN_A", "CUSTODIAN_B", "CUSTODIAN_C", "CUSTODIAN_D"];
    private static readonly string[] Statuses = ["Active", "Inactive", "Hold"];

    internal static OverlaySequencePlan Create(int seed)
    {
        var docs = new Dictionary<string, OverlaySequenceRow>(StringComparer.Ordinal);
        var steps = new List<OverlaySequenceStep>(5);

        var firstLoad = new OverlaySequenceRow[]
        {
            Row(seed, 1, "Hot;Urgent", Statuses[0], OverlayKeyFor(1)),
            Row(seed, 2, "Review", Statuses[0], OverlayKeyFor(2)),
            Row(seed, 3, string.Empty, Statuses[0], OverlayKeyFor(3)),
            Row(seed, 4, "Privilege", Statuses[1], SharedOverlayKey),
            Row(seed, 5, "Review;Privilege", Statuses[0], SharedOverlayKey),
        };
        ApplyAppend(docs, firstLoad);
        steps.Add(Step("00-first-load", "00-first-load.dat", OverlaySequenceModes.Append, multiValueOverlay: null, firstLoad, docs));

        var appendRows = new OverlaySequenceRow[]
        {
            Row(seed, 6, "Hot", Statuses[0], OverlayKeyFor(6)),
            Row(seed, 7, "Confidential", Statuses[2], OverlayKeyFor(7)),
        };
        ApplyAppend(docs, appendRows);
        steps.Add(Step("01-append", "01-append.dat", OverlaySequenceModes.Append, multiValueOverlay: null, appendRows, docs));

        var overlayReplace = new OverlaySequenceRow[]
        {
            OverlayIncoming(docs["DOC00000001"], subject: OverlaySubject(seed, 1), tags: "Confidential"),
            OverlayIncoming(docs["DOC00000002"], custodian: string.Empty),
        };
        ApplyOverlay(docs, overlayReplace, OverlaySequenceMultiValue.Replace);
        steps.Add(Step("02-overlay", "02-overlay.dat", OverlaySequenceModes.Overlay, OverlaySequenceMultiValue.Replace, overlayReplace, docs));

        var overlayMerge = new OverlaySequenceRow[]
        {
            OverlayIncoming(docs["DOC00000003"], tags: "Hot"),
            OverlayIncoming(docs["DOC00000001"], tags: "Urgent"),
        };
        ApplyOverlay(docs, overlayMerge, OverlaySequenceMultiValue.Merge);
        steps.Add(Step("03-overlay-merge", "03-overlay-merge.dat", OverlaySequenceModes.Overlay, OverlaySequenceMultiValue.Merge, overlayMerge, docs));

        var appendOverlay = new OverlaySequenceRow[]
        {
            OverlayIncoming(docs["DOC00000001"], status: Statuses[2]),
            Row(seed, 8, "Review", Statuses[0], OverlayKeyFor(8)),
        };
        ApplyAppendOverlay(docs, appendOverlay, OverlaySequenceMultiValue.Replace);
        steps.Add(Step("04-append-overlay", "04-append-overlay.dat", OverlaySequenceModes.AppendOverlay, OverlaySequenceMultiValue.Replace, appendOverlay, docs));

        OverlaySequenceErrorProbe[] probes =
        [
            new(
                Id: OverlaySequenceErrorClasses.SharedOverlayIdentifier,
                FileName: "05-shared-overlay-identifier.dat",
                Mode: OverlaySequenceModes.Overlay,
                OverlayIdentifierField: OverlaySequenceColumns.OverlayKey,
                Identifier: SharedOverlayKey,
                ErrorClass: OverlaySequenceErrorClasses.SharedOverlayIdentifier,
                Message: OverlaySequenceMessages.SharedOverlayIdentifier,
                Rows:
                [
                    OverlayIncoming(docs["DOC00000004"], tags: "Fail") with { OverlayKey = SharedOverlayKey },
                ]),
            new(
                Id: OverlaySequenceErrorClasses.IdentifierNotInWorkspace,
                FileName: "06-identifier-not-in-workspace.dat",
                Mode: OverlaySequenceModes.Overlay,
                OverlayIdentifierField: OverlaySequenceColumns.ControlNumber,
                Identifier: "DOC99999999",
                ErrorClass: OverlaySequenceErrorClasses.IdentifierNotInWorkspace,
                Message: OverlaySequenceMessages.IdentifierNotInWorkspace,
                Rows:
                [
                    Row(seed, 99999999, "Review", Statuses[0], OverlayKeyFor(99)),
                ]),
            new(
                Id: OverlaySequenceErrorClasses.IdentifierAlreadyExists,
                FileName: "07-identifier-already-exists.dat",
                Mode: OverlaySequenceModes.Append,
                OverlayIdentifierField: OverlaySequenceColumns.ControlNumber,
                Identifier: "DOC00000001",
                ErrorClass: OverlaySequenceErrorClasses.IdentifierAlreadyExists,
                Message: OverlaySequenceMessages.IdentifierAlreadyExists("DOC00000001"),
                Rows:
                [
                    OverlayIncoming(docs["DOC00000001"], subject: "ShouldNotLoad"),
                ]),
            new(
                Id: OverlaySequenceErrorClasses.IdentifierEmpty,
                FileName: "08-identifier-empty.dat",
                Mode: OverlaySequenceModes.Overlay,
                OverlayIdentifierField: OverlaySequenceColumns.ControlNumber,
                Identifier: string.Empty,
                ErrorClass: OverlaySequenceErrorClasses.IdentifierEmpty,
                Message: OverlaySequenceMessages.IdentifierEmpty,
                Rows:
                [
                    OverlayIncoming(docs["DOC00000002"], subject: "EmptyId") with { ControlNumber = string.Empty },
                ]),
            new(
                Id: OverlaySequenceErrorClasses.IdentifierDuplicateInFile,
                FileName: "09-identifier-duplicate-in-file.dat",
                Mode: OverlaySequenceModes.Overlay,
                OverlayIdentifierField: OverlaySequenceColumns.ControlNumber,
                Identifier: "DOC00000002",
                ErrorClass: OverlaySequenceErrorClasses.IdentifierDuplicateInFile,
                Message: OverlaySequenceMessages.IdentifierDuplicateInFile,
                Rows:
                [
                    OverlayIncoming(docs["DOC00000002"], subject: "FirstDuplicate"),
                    OverlayIncoming(docs["DOC00000002"], subject: "SecondDuplicate"),
                ]),
        ];

        return new OverlaySequencePlan(seed, OverlaySequenceColumns.Header, steps, probes);
    }

    internal static string MergeTags(string existing, string incoming)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in SplitTags(existing).Concat(SplitTags(incoming)))
        {
            if (part.Length == 0)
            {
                continue;
            }

            if (seen.Add(part))
            {
                result.Add(part);
            }
        }

        return string.Join(MultiValueDelimiter, result);
    }

    internal static IEnumerable<string> SplitTags(string tags)
    {
        if (string.IsNullOrEmpty(tags))
        {
            yield break;
        }

        foreach (var part in tags.Split(MultiValueDelimiter, StringSplitOptions.None))
        {
            yield return part;
        }
    }

    private static OverlaySequenceStep Step(
        string id,
        string fileName,
        string mode,
        string? multiValueOverlay,
        IReadOnlyList<OverlaySequenceRow> rows,
        Dictionary<string, OverlaySequenceRow> docs) =>
        new(
            id,
            fileName,
            mode,
            multiValueOverlay,
            OverlaySequenceColumns.ControlNumber,
            rows,
            Snapshot(docs));

    private static IReadOnlyDictionary<string, OverlaySequenceRow> Snapshot(Dictionary<string, OverlaySequenceRow> docs)
    {
        var snapshot = new SortedDictionary<string, OverlaySequenceRow>(StringComparer.Ordinal);
        foreach (var pair in docs)
        {
            snapshot[pair.Key] = pair.Value;
        }

        return snapshot;
    }

    private static void ApplyAppend(Dictionary<string, OverlaySequenceRow> docs, IReadOnlyList<OverlaySequenceRow> rows)
    {
        foreach (var row in rows)
        {
            docs.Add(row.ControlNumber, row);
        }
    }

    private static void ApplyOverlay(Dictionary<string, OverlaySequenceRow> docs, IReadOnlyList<OverlaySequenceRow> rows, string multiValueOverlay)
    {
        foreach (var row in rows)
        {
            docs[row.ControlNumber] = OverlayRow(docs[row.ControlNumber], row, multiValueOverlay);
        }
    }

    private static void ApplyAppendOverlay(Dictionary<string, OverlaySequenceRow> docs, IReadOnlyList<OverlaySequenceRow> rows, string multiValueOverlay)
    {
        foreach (var row in rows)
        {
            if (docs.TryGetValue(row.ControlNumber, out var existing))
            {
                docs[row.ControlNumber] = OverlayRow(existing, row, multiValueOverlay);
            }
            else
            {
                docs.Add(row.ControlNumber, row);
            }
        }
    }

    internal static OverlaySequenceRow OverlayRow(OverlaySequenceRow existing, OverlaySequenceRow incoming, string multiValueOverlay)
    {
        // Relativity RDC overlays every mapped cell, including blanks. Multi-choice Tags
        // follow the job-level Merge Values / Replace Values option (not a fourth import mode).
        var tags = string.Equals(multiValueOverlay, OverlaySequenceMultiValue.Merge, StringComparison.Ordinal)
            ? MergeTags(existing.Tags, incoming.Tags)
            : incoming.Tags;
        return incoming with { Tags = tags };
    }

    private static OverlaySequenceRow OverlayIncoming(
        OverlaySequenceRow current,
        string? custodian = null,
        string? subject = null,
        string? tags = null,
        string? status = null) =>
        current with
        {
            Custodian = custodian ?? current.Custodian,
            Subject = subject ?? current.Subject,
            Tags = tags ?? current.Tags,
            Status = status ?? current.Status,
        };

    private static OverlaySequenceRow Row(int seed, int number, string tags, string status, string overlayKey)
    {
        var controlNumber = ControlNumber(number);
        return new OverlaySequenceRow(
            ControlNumber: controlNumber,
            Custodian: Custodians[Mix(seed, number, "custodian") % Custodians.Length],
            Subject: OverlaySubject(seed, number),
            Tags: tags,
            Status: status,
            BatesNumber: BatesNumber(number),
            OverlayKey: overlayKey);
    }

    internal static string ControlNumber(int number) =>
        string.Create(CultureInfo.InvariantCulture, $"DOC{number:D8}");

    internal static string BatesNumber(int number) =>
        string.Create(CultureInfo.InvariantCulture, $"{BatesPrefix}{number:D8}");

    internal static string OverlayKeyFor(int number) =>
        string.Create(CultureInfo.InvariantCulture, $"KEY{number:D8}");

    internal static string OverlaySubject(int seed, int number) =>
        string.Create(CultureInfo.InvariantCulture, $"SUBJ-{seed}-{number}");

    private static int Mix(int seed, int doc, ReadOnlySpan<char> salt)
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + seed;
            hash = (hash * 31) + doc;
            foreach (var ch in salt)
            {
                hash = (hash * 31) + ch;
            }

            return hash & int.MaxValue;
        }
    }
}
