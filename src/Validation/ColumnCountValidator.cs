namespace Zipper.Validation;

public sealed class ColumnCountValidator
{
    public void ValidateCsv(string content, int expectedColumns, string filePath, ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(result);
        var reader = new StringReader(content);
        string? line;
        int lineNum = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNum++;
            if (line.Length == 0) continue;
            int count = CountCsvColumns(line.AsSpan());
            if (count != expectedColumns)
            {
                result.Add(new ValidationFinding(
                    ValidationSeverity.Error,
                    "ColumnCount",
                    $"Expected {expectedColumns} columns, got {count} on line {lineNum}",
                    filePath, lineNum));
            }
        }
    }

    // Legacy overloads use the DAT/Concordance quote sentinel; callers with a configured
    // quote delimiter use the overload below.
    public void ValidateDat(string content, int expectedColumns, char columnDelimiter, string filePath, ValidationResult result)
        => this.ValidateDat(content, expectedColumns, columnDelimiter, '\xfe', filePath, result);

    public void ValidateDat(string content, int expectedColumns, char columnDelimiter, char quoteDelimiter, string filePath, ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(result);
        var reader = new StringReader(content);
        string? line;
        int lineNum = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNum++;
            if (line.Length == 0) continue;
            int count = CountDatColumns(line.AsSpan(), columnDelimiter, quoteDelimiter);
            if (count != expectedColumns)
            {
                result.Add(new ValidationFinding(
                    ValidationSeverity.Error,
                    "ColumnCount",
                    $"Expected {expectedColumns} columns, got {count} on line {lineNum}",
                    filePath, lineNum));
            }
        }
    }

    public void ValidateConcordance(string content, char columnDelimiter, string filePath, ValidationResult result)
        => this.ValidateConcordance(content, columnDelimiter, '\xfe', filePath, result);

    public void ValidateConcordance(string content, char columnDelimiter, char quoteDelimiter, string filePath, ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(result);
        var reader = new StringReader(content);
        var firstLine = reader.ReadLine();
        if (firstLine is null) return;
        int firstLineCount = CountConcordanceColumns(firstLine.AsSpan(), columnDelimiter, quoteDelimiter);

        string? line;
        int lineNum = 1;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNum++;
            if (line.Length == 0) continue;
            int count = CountConcordanceColumns(line.AsSpan(), columnDelimiter, quoteDelimiter);
            if (count != firstLineCount)
            {
                result.Add(new ValidationFinding(
                    ValidationSeverity.Error,
                    "ColumnCount",
                    $"Expected {firstLineCount} columns, got {count} on line {lineNum}",
                    filePath, lineNum));
            }
        }
    }

    internal static int CountCsvColumns(ReadOnlySpan<char> line) =>
        CountDelimitedColumns(line, ',', '"');

    internal static int CountDatColumns(ReadOnlySpan<char> line, char columnDelimiter, char quoteDelimiter = '\xfe') =>
        CountDelimitedColumns(line, columnDelimiter, quoteDelimiter);

    internal static int CountConcordanceColumns(ReadOnlySpan<char> line, char columnDelimiter, char quoteDelimiter = '\xfe') =>
        CountDelimitedColumns(line, columnDelimiter, quoteDelimiter);

    private static int CountDelimitedColumns(ReadOnlySpan<char> line, char columnDelimiter, char quoteDelimiter)
    {
        int count = 1;
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoteDelimiter != '\0' && c == quoteDelimiter)
            {
                inQuotes = !inQuotes;
            }
            else if (c == columnDelimiter && !inQuotes)
            {
                count++;
            }
        }
        return count;
    }
}
