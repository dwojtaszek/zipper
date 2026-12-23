using System.Text;

namespace Zipper.ShapeCapture;

/// <summary>
/// Thin I/O shell: splits a delivery into rows and hands each row to <see cref="ShapeIntake"/>.
/// One row of field text is live at a time; values are dropped after the intake observes them.
/// </summary>
internal static class DelimitedDeliveryParser
{
    internal static void Parse(TextReader reader, char columnDelimiter, char? quoteDelimiter, ShapeIntake intake)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(intake);

        var field = new StringBuilder();
        var row = new List<(string Value, bool Quoted)>();
        bool inQuotes = false;
        bool fieldWasQuoted = false;
        bool afterClosingQuote = false;
        bool sawCr = false;
        char quote = quoteDelimiter ?? '\0';
        bool hasQuote = quoteDelimiter.HasValue && quote != '\0';

        void EndField()
        {
            row.Add((field.ToString(), fieldWasQuoted));
            field.Clear();
            fieldWasQuoted = false;
            afterClosingQuote = false;
        }

        void EndRow(bool hadNewline)
        {
            if (row.Count == 0 && field.Length == 0 && !fieldWasQuoted)
            {
                return;
            }

            if (field.Length > 0 || fieldWasQuoted || row.Count > 0)
            {
                EndField();
            }

            intake.ConsumeRow(row, lastRowWithoutNewline: !hadNewline);
            row.Clear();
        }

        while (true)
        {
            int next = reader.Read();
            if (next < 0)
            {
                if (inQuotes)
                {
                    intake.NoteUnterminatedQuote();
                }

                if (field.Length > 0 || fieldWasQuoted || row.Count > 0)
                {
                    EndRow(hadNewline: false);
                }

                return;
            }

            char c = (char)next;

            if (inQuotes)
            {
                if (hasQuote && c == quote)
                {
                    if (reader.Peek() == quote)
                    {
                        _ = reader.Read();
                        field.Append(quote);
                    }
                    else
                    {
                        inQuotes = false;
                        afterClosingQuote = true;
                    }
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            if (afterClosingQuote && c != columnDelimiter && c != '\r' && c != '\n')
            {
                if (char.IsWhiteSpace(c) && c is not '\t')
                {
                    continue;
                }

                field.Append(c);
                afterClosingQuote = false;
                continue;
            }

            if (hasQuote && c == quote && field.Length == 0 && !fieldWasQuoted)
            {
                inQuotes = true;
                fieldWasQuoted = true;
                continue;
            }

            if (c == columnDelimiter)
            {
                EndField();
                continue;
            }

            if (c == '\r')
            {
                sawCr = true;
                if (reader.Peek() == '\n')
                {
                    _ = reader.Read();
                    intake.NoteLineEnding(crlf: true);
                }
                else
                {
                    intake.NoteLineEnding(crlf: false);
                }

                EndRow(hadNewline: true);
                sawCr = false;
                continue;
            }

            if (c == '\n')
            {
                if (!sawCr)
                {
                    intake.NoteLineEnding(crlf: false);
                }

                EndRow(hadNewline: true);
                continue;
            }

            field.Append(c);
        }
    }
}
