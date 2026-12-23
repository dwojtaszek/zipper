using System.Globalization;
using System.Text;

namespace Zipper.ShapeCapture;

/// <summary>
/// Writes a synthetic delivery from a captured Shape File. Cells are a pure function of
/// Seed, record number, and column index. Source values never appear (REQ-288).
/// </summary>
internal static class ShapeRegenerator
{
    internal static string FileNameFor(string sourceFormat) => sourceFormat.ToLowerInvariant() switch
    {
        "csv" => "synthetic.csv",
        "opt" => "synthetic.opt",
        "concordance" => "synthetic.dat",
        _ => "synthetic.dat",
    };

    internal static async Task<string> WriteAsync(
        ShapeFile shape,
        int seed,
        string outputDirectory,
        IReadOnlyList<long>? recordIndexes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        Directory.CreateDirectory(outputDirectory);
        var destination = Path.Combine(outputDirectory, FileNameFor(shape.SourceFormat));
        var encoding = ResolveEncoding(shape);
        char column = (char)shape.Delimiters.ColumnAscii;
        char? quote = shape.Delimiters.QuoteAscii is int q and > 0 ? (char)q : null;
        string newline = shape.LineEnding switch
        {
            "lf" => "\n",
            "cr" => "\r",
            "mixed" => "\r\n",
            _ => "\r\n",
        };

        var records = EnumerateRecords(shape.RecordCount, recordIndexes);
        await using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, encoding) { NewLine = newline };

        if (shape.HasHeader)
        {
            await writer.WriteAsync(RenderRow(shape.Columns.Select(columnDef => columnDef.Name).ToArray(), column, quote)).ConfigureAwait(false);
            await writer.WriteAsync(newline).ConfigureAwait(false);
        }

        var errorSet = shape.ErrorClasses.Select(item => item.Class).ToHashSet(StringComparer.Ordinal);
        int written = 0;
        int total = records.Count;
        foreach (var recordNumber in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            written++;
            var fields = new string[shape.Columns.Count];
            for (int c = 0; c < shape.Columns.Count; c++)
            {
                bool forceEmpty = errorSet.Contains(ErrorClasses.EmptyRequiredIdentity)
                    && shape.Columns[c].Role == ColumnRole.Identity
                    && recordNumber == records[0];
                fields[c] = SyntheticCell.Create(seed, recordNumber, c, shape.Columns[c], forceEmpty);
            }

            if (errorSet.Contains(ErrorClasses.DuplicateIdentity)
                && written == 2
                && shape.Columns.Count > 0
                && shape.Columns[0].Role == ColumnRole.Identity)
            {
                fields[0] = SyntheticCell.Create(seed, records[0], 0, shape.Columns[0], forceEmpty: false);
            }

            if (errorSet.Contains(ErrorClasses.FamilyOrphan))
            {
                for (int c = 0; c < shape.Columns.Count; c++)
                {
                    if (shape.Columns[c].Role == ColumnRole.FamilyParent && fields[c].Length > 0)
                    {
                        fields[c] = "ORPHAN" + recordNumber.ToString("D8", CultureInfo.InvariantCulture);
                    }
                }
            }

            var row = RenderRow(fields, column, quote);

            if (errorSet.Contains(ErrorClasses.RaggedColumnCount) && written == total)
            {
                row += column.ToString();
            }
            else if (errorSet.Contains(ErrorClasses.TrailingDelimiter) && written == total)
            {
                row += column.ToString();
            }
            else if (errorSet.Contains(ErrorClasses.ExtraColumn) && written == total)
            {
                row += column + RenderField("X", quote);
            }

            if (errorSet.Contains(ErrorClasses.EmbeddedNul) && written == 1 && row.Length > 0)
            {
                row = row.Insert(Math.Min(1, row.Length), "\0");
            }

            if (errorSet.Contains(ErrorClasses.UnterminatedQuote) && written == total && quote.HasValue)
            {
                row += quote.Value;
            }

            await writer.WriteAsync(row).ConfigureAwait(false);

            bool last = written == total;
            if (last && errorSet.Contains(ErrorClasses.TruncatedRecord))
            {
                continue;
            }

            if (errorSet.Contains(ErrorClasses.MixedLineEndings) && written % 2 == 0)
            {
                await writer.WriteAsync('\n').ConfigureAwait(false);
            }
            else
            {
                await writer.WriteAsync(newline).ConfigureAwait(false);
            }
        }

        if (errorSet.Contains(ErrorClasses.InvalidUtf8))
        {
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.WriteByte(0xC3);
            stream.WriteByte(0x28);
        }

        return destination;
    }

    internal static IReadOnlyList<long> EnumerateRecords(long recordCount, IReadOnlyList<long>? recordIndexes)
    {
        if (recordIndexes is { Count: > 0 })
        {
            return recordIndexes.Where(index => index >= 1 && index <= Math.Max(1, recordCount)).ToArray();
        }

        long count = Math.Max(0, recordCount);
        if (count == 0)
        {
            return Array.Empty<long>();
        }

        var records = new long[count];
        for (long i = 1; i <= count; i++)
        {
            records[i - 1] = i;
        }

        return records;
    }

    private static string RenderRow(IReadOnlyList<string> fields, char column, char? quote)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < fields.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(column);
            }

            builder.Append(RenderField(fields[i], quote));
        }

        return builder.ToString();
    }

    private static string RenderField(string value, char? quote)
    {
        if (!quote.HasValue)
        {
            return value;
        }

        var escaped = value.Replace(quote.Value.ToString(), new string(quote.Value, 2), StringComparison.Ordinal);
        return quote.Value + escaped + quote.Value;
    }

    private static Encoding ResolveEncoding(ShapeFile shape)
    {
        var encoding = EncodingHelper.GetEncoding(shape.Encoding) ?? Encoding.UTF8;
        if (shape.Bom && encoding.CodePage == Encoding.UTF8.CodePage)
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        }

        return encoding;
    }
}
