using Zipper.LoadFiles;

namespace Zipper.OverlaySequences;

/// <summary>
/// Column authority for Overlay Sequence Concordance DAT files. Pure: no I/O, no
/// escaping, no chaos. <see cref="DatSerializer"/> renders each record; <see cref="LoadFileEmitter"/>
/// writes the lines.
/// </summary>
internal sealed class OverlaySequenceComposer
{
    private readonly IReadOnlyList<string> headerColumns;
    private readonly IReadOnlyList<OverlaySequenceRow> rows;

    internal OverlaySequenceComposer(IReadOnlyList<string> headerColumns, IReadOnlyList<OverlaySequenceRow> rows)
    {
        this.headerColumns = headerColumns;
        this.rows = rows;
    }

    internal IReadOnlyList<string> HeaderColumns => this.headerColumns;

    internal IEnumerable<LoadFileRecord> Compose()
    {
        foreach (var row in this.rows)
        {
            string[] values =
            [
                row.ControlNumber,
                row.Custodian,
                row.Subject,
                row.Tags,
                row.Status,
                row.BatesNumber,
                row.OverlayKey,
            ];
            yield return LoadFileRecordBuilder.Build(this.headerColumns, values, row.ControlNumber);
        }
    }
}
