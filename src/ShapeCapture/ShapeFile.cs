namespace Zipper.ShapeCapture;

/// <summary>
/// Privacy-preserving delivery shape (REQ-287). Header names are captured for Shape Review;
/// cell values are never stored.
/// </summary>
internal sealed class ShapeFile
{
    public const int CurrentSchemaVersion = 1;
    public const string CurrentKind = "delivery-shape";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public string Kind { get; init; } = CurrentKind;

    public required string ZipperVersion { get; init; }

    public required string SourceFormat { get; init; }

    public required string Encoding { get; init; }

    public bool Bom { get; init; }

    public required string LineEnding { get; init; }

    public required ShapeDelimiters Delimiters { get; init; }

    public bool HasHeader { get; init; } = true;

    public required IReadOnlyList<ShapeColumn> Columns { get; init; }

    public long RecordCount { get; init; }

    public long FamilyCount { get; init; }

    public required IReadOnlyList<ShapeErrorClass> ErrorClasses { get; init; }

    public bool Reviewed { get; init; }
}

internal sealed class ShapeDelimiters
{
    public int ColumnAscii { get; init; }

    public int? QuoteAscii { get; init; }

    public int? NewlineReplacementAscii { get; init; }
}

internal sealed class ShapeColumn
{
    public required string Name { get; init; }

    public string? Role { get; init; }

    public int LengthMin { get; init; }

    public int LengthMax { get; init; }

    public double LengthMean { get; init; }

    public double EmptyRate { get; init; }

    public required IReadOnlyList<ShapePattern> Shapes { get; init; }
}

internal sealed class ShapePattern
{
    public required string Pattern { get; init; }

    public long Count { get; init; }
}

internal sealed class ShapeErrorClass
{
    public required string Class { get; init; }

    public long Count { get; init; }
}
