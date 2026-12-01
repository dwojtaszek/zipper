namespace Zipper.Profiles.Generation;

using Zipper.Profiles.Data;

internal sealed class TextGenerator : IColumnValueGenerator
{
    private enum TextMode
    {
        Default,
        FilePath,
        FileName,
        FileExt,
        DataSource,
        Named,
    }

    private readonly TextMode mode;
    private readonly string colName;
    private readonly string? generatorName;
    private readonly string? generatorNameLower;
    private readonly string[]? dataSourceValues;
    private readonly int[]? distributionIndices;

    public TextGenerator(ColumnDefinition col, string[]? dataSourceValues, int[]? distributionIndices)
    {
        this.colName = col.Name;
        this.generatorName = col.Generator;
        this.generatorNameLower = col.Generator?.ToLowerInvariant();
        this.dataSourceValues = dataSourceValues;
        this.distributionIndices = distributionIndices;

        if (this.colName.Equals("FILEPATH", StringComparison.OrdinalIgnoreCase))
        {
            this.mode = TextMode.FilePath;
        }
        else if (this.colName.Equals("FILENAME", StringComparison.OrdinalIgnoreCase))
        {
            this.mode = TextMode.FileName;
        }
        else if (this.colName.Equals("FILEEXT", StringComparison.OrdinalIgnoreCase))
        {
            this.mode = TextMode.FileExt;
        }
        else if (this.dataSourceValues is not null)
        {
            this.mode = TextMode.DataSource;
        }
        else if (!string.IsNullOrEmpty(this.generatorName))
        {
            this.mode = TextMode.Named;
        }
        else
        {
            this.mode = TextMode.Default;
        }
    }

    public string Generate(ColumnGenerationContext context)
    {
        switch (this.mode)
        {
            case TextMode.FilePath:
                return context.FileData?.WorkItem.FilePathInZip ?? string.Empty;

            case TextMode.FileName:
                return Path.GetFileName(context.FileData?.WorkItem.FilePathInZip ?? string.Empty);

            case TextMode.FileExt:
                return Path.GetExtension(context.FileData?.WorkItem.FilePathInZip ?? string.Empty).TrimStart('.');

            case TextMode.DataSource:
                if (this.dataSourceValues!.Length == 0)
                {
                    return string.Empty;
                }

                if (this.distributionIndices is not null)
                {
                    var idx = this.distributionIndices[context.DocumentIndex % this.distributionIndices.Length];
                    return this.dataSourceValues[idx % this.dataSourceValues.Length];
                }

                return this.dataSourceValues[context.Seeded.Next(this.dataSourceValues.Length)];

            case TextMode.Named:
                return this.GenerateFromNamed(context);

            default:
                return $"Value_{context.DocumentIndex}_{this.colName}";
        }
    }

    private string GenerateFromNamed(ColumnGenerationContext context) =>
        this.generatorNameLower switch
        {
            "emailsubject" => EmailSubjects.GetRandom(context.Seeded),
            "md5hash" => GenerateHash(32, context.Seeded),
            "sha1hash" => GenerateHash(40, context.Seeded),
            "sha256hash" => GenerateHash(64, context.Seeded),
            "reviewnote" => ReviewNotes.GetRandomNote(context.Seeded),
            "encoding" => Encodings.GetRandom(context.Seeded),
            "timezone" => TimeZones.GetRandom(context.Seeded),
            _ => $"Generated_{this.generatorName}_{context.DocumentIndex}",
        };

    private static string GenerateHash(int length, Random random)
    {
        const string chars = "0123456789abcdef";
        Span<char> buffer = stackalloc char[length];
        for (int i = 0; i < length; i++)
        {
            buffer[i] = chars[random.Next(chars.Length)];
        }

        return new string(buffer);
    }
}
