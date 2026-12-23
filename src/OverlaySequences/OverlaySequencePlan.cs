namespace Zipper.OverlaySequences;

internal static class OverlaySequenceModes
{
    internal const string Append = "append";
    internal const string Overlay = "overlay";
    internal const string AppendOverlay = "append-overlay";
}

internal static class OverlaySequenceMultiValue
{
    internal const string Replace = "replace";
    internal const string Merge = "merge";
}

internal static class OverlaySequenceErrorClasses
{
    internal const string SharedOverlayIdentifier = "shared-overlay-identifier";
    internal const string IdentifierNotInWorkspace = "identifier-not-in-workspace";
    internal const string IdentifierAlreadyExists = "identifier-already-exists";
    internal const string IdentifierEmpty = "identifier-empty";
    internal const string IdentifierDuplicateInFile = "identifier-duplicate-in-file";
}

internal sealed record OverlaySequenceRow(
    string ControlNumber,
    string Custodian,
    string Subject,
    string Tags,
    string Status,
    string BatesNumber,
    string OverlayKey)
{
    internal string Field(string column) => column switch
    {
        OverlaySequenceColumns.ControlNumber => this.ControlNumber,
        OverlaySequenceColumns.Custodian => this.Custodian,
        OverlaySequenceColumns.Subject => this.Subject,
        OverlaySequenceColumns.Tags => this.Tags,
        OverlaySequenceColumns.Status => this.Status,
        OverlaySequenceColumns.BatesNumber => this.BatesNumber,
        OverlaySequenceColumns.OverlayKey => this.OverlayKey,
        _ => throw new ArgumentOutOfRangeException(nameof(column), column, "Unknown Overlay Sequence column."),
    };

    internal string Identifier(string overlayIdentifierField) => this.Field(overlayIdentifierField);
}

internal sealed record OverlaySequenceStep(
    string Id,
    string FileName,
    string Mode,
    string? MultiValueOverlay,
    string OverlayIdentifierField,
    IReadOnlyList<OverlaySequenceRow> Rows,
    IReadOnlyDictionary<string, OverlaySequenceRow> DocumentsAfter);

internal sealed record OverlaySequenceErrorProbe(
    string Id,
    string FileName,
    string Mode,
    string OverlayIdentifierField,
    string Identifier,
    string ErrorClass,
    string Message,
    IReadOnlyList<OverlaySequenceRow> Rows);

internal sealed record OverlaySequencePlan(
    int Seed,
    IReadOnlyList<string> HeaderColumns,
    IReadOnlyList<OverlaySequenceStep> Steps,
    IReadOnlyList<OverlaySequenceErrorProbe> ErrorProbes);

internal static class OverlaySequenceColumns
{
    internal const string ControlNumber = "Control Number";
    internal const string Custodian = "Custodian";
    internal const string Subject = "Subject";
    internal const string Tags = "Tags";
    internal const string Status = "Status";
    internal const string BatesNumber = "Bates Number";
    internal const string OverlayKey = "Overlay Key";

    internal static readonly IReadOnlyList<string> Header =
    [
        ControlNumber,
        Custodian,
        Subject,
        Tags,
        Status,
        BatesNumber,
        OverlayKey,
    ];
}

internal static class OverlaySequenceMessages
{
    internal const string SharedOverlayIdentifier =
        "This record's Overlay Identifier is shared by multiple documents in the case, and cannot be imported.";

    internal const string IdentifierNotInWorkspace =
        "This document identifier does not exist in the system - no document to overwrite";

    internal static string IdentifierAlreadyExists(string identifier) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"A document with identifier {identifier} already exists in the system");

    internal const string IdentifierEmpty =
        "The identifier field for this row is either empty or unmapped";

    internal const string IdentifierDuplicateInFile =
        "The identifier specified on this line has been previously specified in the file";
}
