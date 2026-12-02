namespace Zipper.Profiles.Generation;

/// <summary>Folder-number-based custodian: "Custodian {folderNumber}".</summary>
internal sealed class LegacyFolderCustodianGenerator : IColumnValueGenerator
{
    private static readonly string[] CachedCustodians = BuildCachedCustodians(64);

    private static string[] BuildCachedCustodians(int count)
    {
        var arr = new string[count + 1];
        for (int i = 0; i <= count; i++)
        {
            arr[i] = $"Custodian {i}";
        }

        return arr;
    }

    public string Generate(ColumnGenerationContext context)
    {
        int f = context.FolderNumber;
        return (uint)f < (uint)CachedCustodians.Length ? CachedCustodians[f] : $"Custodian {f}";
    }
}

/// <summary>Index-based custodian: "Custodian {(index % 10) + 1}".</summary>
internal sealed class LegacyIndexCustodianGenerator : IColumnValueGenerator
{
    private static readonly string[] CachedCustodians =
    [
        "Custodian 1", "Custodian 2", "Custodian 3", "Custodian 4", "Custodian 5",
        "Custodian 6", "Custodian 7", "Custodian 8", "Custodian 9", "Custodian 10",
    ];

    public string Generate(ColumnGenerationContext context) => CachedCustodians[context.NativeFileIndex % 10];
}

/// <summary>Legacy DateSent: random date within 365 days before Now.</summary>
internal sealed class LegacyDateSentGenerator : IColumnValueGenerator
{
    private DateTime cachedDay;
    private string?[]? cache;

    public string Generate(ColumnGenerationContext context)
    {
        int offset = context.Seeded.Next(1, 365);
        var day = context.Now.Date;
        if (this.cache is null || this.cachedDay != day)
        {
            this.cachedDay = day;
            this.cache = new string?[365];
        }

        return this.cache[offset] ??= context.Now.AddDays(-offset).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>Legacy DateCreated: random date within 730 days before Now.</summary>
internal sealed class LegacyDateCreatedGenerator : IColumnValueGenerator
{
    private DateTime cachedDay;
    private string?[]? cache;

    public string Generate(ColumnGenerationContext context)
    {
        int offset = context.Seeded.Next(1, 730);
        var day = context.Now.Date;
        if (this.cache is null || this.cachedDay != day)
        {
            this.cachedDay = day;
            this.cache = new string?[730];
        }

        return this.cache[offset] ??= context.Now.AddDays(-offset).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>Legacy Author: "Author NNN" from random 1-99.</summary>
internal sealed class LegacyAuthorGenerator : IColumnValueGenerator
{
    private static readonly string[] CachedAuthors = BuildCachedAuthors();

    private static string[] BuildCachedAuthors()
    {
        var arr = new string[100];
        for (int i = 1; i < 100; i++)
        {
            arr[i] = $"Author {i:D3}";
        }

        return arr;
    }

    public string Generate(ColumnGenerationContext context) => CachedAuthors[context.Seeded.Next(1, 100)];
}

/// <summary>FileSize from actual FileData.DataLength.</summary>
internal sealed class LegacyFileSizeFromDataGenerator : IColumnValueGenerator
{
    private int lastLength = -1;
    private string lastFormatted = "0";

    public string Generate(ColumnGenerationContext context)
    {
        int len = context.FileData?.DataLength ?? 0;
        if (len == this.lastLength)
        {
            return this.lastFormatted;
        }

        this.lastLength = len;
        this.lastFormatted = len.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return this.lastFormatted;
    }
}

/// <summary>Random FileSize in [1024, 10485760] (loadfile-only mode).</summary>
internal sealed class LegacyRandomFileSizeGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) => context.Seeded.Next(1024, 10485760).ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>EmailTo column: reads fileData.Email.To; falls back to synthetic.</summary>
internal sealed class LegacyEmailToGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) =>
        context.FileData?.Email?.To ?? $"recipient{context.NativeFileIndex}@example.com";
}

/// <summary>EmailFrom column: reads fileData.Email.From; falls back to synthetic.</summary>
internal sealed class LegacyEmailFromGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) =>
        context.FileData?.Email?.From ?? $"sender{context.NativeFileIndex}@example.com";
}

/// <summary>EmailCc column: reads fileData.Email.Cc; falls back to synthetic or empty.</summary>
internal sealed class LegacyEmailCcGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) =>
        context.FileData?.Email is not null
            ? (context.FileData.Email.Cc ?? string.Empty)
            : $"cc{context.NativeFileIndex}@example.com";
}

/// <summary>EmailSubject column: reads fileData.Email.Subject; falls back to synthetic.</summary>
internal sealed class LegacyEmailSubjectGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) =>
        context.FileData?.Email?.Subject ?? $"Email Subject {context.NativeFileIndex}";
}

/// <summary>EmailSentDate column: reads fileData.Email.SentDate; falls back to random.</summary>
internal sealed class LegacyEmailSentDateGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) =>
        context.FileData?.Email?.SentDate.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
            ?? context.Now.AddDays(-context.Seeded.Next(1, 30)).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>EmailAttachment column: reads fileData.Attachment filename.</summary>
internal sealed class LegacyEmailAttachmentGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) =>
        context.FileData?.Attachment.HasValue == true ? context.FileData.Attachment.Value.filename : string.Empty;
}

/// <summary>Synthetic EmailTo: index-based for loadfile-only mode.</summary>
internal sealed class LegacySyntheticEmailToGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) => $"recipient{context.NativeFileIndex}@example.com";
}

/// <summary>Synthetic EmailFrom: index-based for loadfile-only mode.</summary>
internal sealed class LegacySyntheticEmailFromGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) => $"sender{context.NativeFileIndex}@example.com";
}

/// <summary>Synthetic EmailCc: index-based for loadfile-only mode.</summary>
internal sealed class LegacySyntheticEmailCcGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) => $"cc{context.NativeFileIndex}@example.com";
}

/// <summary>Synthetic EmailSubject: index-based for loadfile-only mode.</summary>
internal sealed class LegacySyntheticEmailSubjectGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) => $"Email Subject {context.NativeFileIndex}";
}

/// <summary>Synthetic EmailSentDate: random within 30 days of Now.</summary>
internal sealed class LegacySyntheticEmailSentDateGenerator : IColumnValueGenerator
{
    public string Generate(ColumnGenerationContext context) =>
        context.Now.AddDays(-context.Seeded.Next(1, 30)).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
}
