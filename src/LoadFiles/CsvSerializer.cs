namespace Zipper.LoadFiles;

/// <summary>
/// Renders <see cref="LoadFileRecord"/> instances to CSV (RFC 4180): comma-separated, with
/// header and field values quoted only when they contain a comma, quote, or newline.
/// </summary>
internal sealed class CsvSerializer : ILoadFileSerializer
{
    public string FormatName => "CSV";

    public string FileExtension => ".csv";

    public string RenderHeader(IReadOnlyList<string> columns) => string.Join(",", columns.Select(EscapeCsvField));

    public string RenderRecord(LoadFileRecord record) =>
        string.Join(",", record.Columns.Select((_, i) => EscapeCsvField(i < record.Values.Count ? record.Values[i] : string.Empty)));

    private static string EscapeCsvField(string field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }

        if (field.Contains(',', StringComparison.Ordinal) || field.Contains('"', StringComparison.Ordinal) || field.Contains('\n', StringComparison.Ordinal) || field.Contains('\r', StringComparison.Ordinal))
        {
            return $"\"{field.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }

        return field;
    }
}
