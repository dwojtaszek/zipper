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
    private readonly string defaultSuffix;
    private readonly string? generatorName;
    private readonly string? generatorNameLower;
    private readonly string[]? dataSourceValues;
    private readonly int[]? distributionIndices;

    public TextGenerator(ColumnDefinition col, string[]? dataSourceValues, int[]? distributionIndices)
    {
        this.colName = col.Name;
        this.defaultSuffix = "_" + col.Name;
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

    public bool IsRngFree => this.mode is TextMode.FilePath or TextMode.FileName or TextMode.FileExt or TextMode.Default
        || (this.mode == TextMode.DataSource && this.distributionIndices is not null);

    public string Generate(ColumnGenerationContext context)
    {
        switch (this.mode)
        {
            case TextMode.FilePath:
                return context.FileData?.WorkItem.FilePathInZip ?? string.Empty;

            case TextMode.FileName:
                return ResolveFileName(context.FileData?.WorkItem);

            case TextMode.FileExt:
                return ResolveFileExt(context.FileData?.WorkItem);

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
                return FormatDefaultValue(context.DocumentIndex, this.defaultSuffix);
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

    private static string ResolveFileName(FileWorkItem? wi)
    {
        if (wi is null)
        {
            return string.Empty;
        }

        if (wi.FileName.Length > 0 && wi.FilePathInZip.EndsWith(wi.FileName, StringComparison.Ordinal))
        {
            int prefixLen = wi.FilePathInZip.Length - wi.FileName.Length;
            if (prefixLen == 0 || wi.FilePathInZip[prefixLen - 1] is '/' or '\\')
            {
                return wi.FileName;
            }
        }

        return Path.GetFileName(wi.FilePathInZip);
    }

    private static string FormatDefaultValue(int docIndex, string suffix)
    {
        Span<char> numBuf = stackalloc char[16];
        docIndex.TryFormat(numBuf, out int numLen, default, System.Globalization.CultureInfo.InvariantCulture);
        int totalLen = 6 + numLen + suffix.Length;
        return string.Create(totalLen, (docIndex, numLen, suffix), static (span, state) =>
        {
            "Value_".AsSpan().CopyTo(span);
            state.docIndex.TryFormat(span.Slice(6, state.numLen), out _, default, System.Globalization.CultureInfo.InvariantCulture);
            state.suffix.AsSpan().CopyTo(span.Slice(6 + state.numLen));
        });
    }

    private static string ResolveFileExt(FileWorkItem? wi)
    {
        if (wi is null)
        {
            return string.Empty;
        }

        var path = wi.FilePathInZip;
        var ft = wi.FileType;
        if (ft.Length > 0 && path.Length > ft.Length && path[path.Length - ft.Length - 1] == '.' && path.EndsWith(ft, StringComparison.Ordinal))
        {
            return ft;
        }

        var ext = Path.GetExtension(path.AsSpan());
        if (ext.IsEmpty)
        {
            return string.Empty;
        }

        var trimmed = ext[0] == '.' ? ext[1..] : ext;
        if (ft.Length == trimmed.Length && trimmed.SequenceEqual(ft.AsSpan()))
        {
            return ft;
        }

        return trimmed.ToString();
    }
}
