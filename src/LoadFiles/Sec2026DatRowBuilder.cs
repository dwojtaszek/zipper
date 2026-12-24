using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Zipper.Protocols;

namespace Zipper.LoadFiles;

/// <summary>
/// Builds Concordance DAT row values matching the SEC Data Delivery Standards (Rev 08/2026)
/// Addendum A field contract plus <c>ALLCUSTODIANS</c>.
/// </summary>
internal static class Sec2026DatRowBuilder
{
    private const string DateFormat = "MM/dd/yyyy";
    private const string TimeFormat = "hh:mm tt";

    /// <summary>
    /// Pre-computes <c>ALLCUSTODIANS</c> per duplicate group (keyed by DedupeGroupId or SHA-256
    /// hash) so every custodian who possessed a duplicated document is listed.
    /// </summary>
    public static Dictionary<string, string> BuildAllCustodiansMap(
        IReadOnlyList<FileData> processedFiles,
        FileGenerationRequest request)
    {
        var groupCustodians = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var perIndexCustodian = new Dictionary<long, string>();

        foreach (var fileData in processedFiles)
        {
            string custodian = ResolveCustodian(fileData, request);
            perIndexCustodian[fileData.WorkItem.Index] = custodian;

            string? key = ResolveDuplicateKey(fileData);
            if (key is null)
            {
                continue;
            }

            if (!groupCustodians.TryGetValue(key, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                groupCustodians[key] = set;
            }

            set.Add(custodian);
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, custodians) in groupCustodians)
        {
            result[key] = string.Join("; ", custodians.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
        }

        return result;
    }

    public static List<string> BuildRow(
        FileData fileData,
        DatRowContext ctx,
        FileGenerationRequest request,
        Sec2026FieldContract contract,
        IReadOnlyDictionary<string, string> allCustodiansMap,
        IReadOnlyList<string> childBatesList)
    {
        var wi = fileData.WorkItem;
        var batesNumber = ctx.IdOverride!;
        var nativePath = ctx.NativePathOverride ?? fileData.NativePathOverride ?? wi.FilePathInZip.Replace('/', '\\');
        var originalNativePath = wi.FilePathInZip.Replace('\\', '/');
        var textPathFallback = TextPathHelper.GetTextPath(
            originalNativePath.StartsWith("NATIVES/", StringComparison.OrdinalIgnoreCase)
                ? "TEXT/" + originalNativePath.Substring(8)
                : originalNativePath).Replace('/', '\\');
        var textPath = request.Output.WithText
            ? (ctx.TextPathOverride ?? fileData.TextRelPath?.Replace('/', '\\') ?? textPathFallback)
            : string.Empty;

        var custodian = ResolveCustodian(fileData, request);
        string? dupKey = ResolveDuplicateKey(fileData);
        string allCustodians = dupKey is not null && allCustodiansMap.TryGetValue(dupKey, out var groupList) && !string.IsNullOrWhiteSpace(groupList)
            ? groupList
            : custodian;

#pragma warning disable S2245
        var random = request.Metadata.Seed.HasValue
            ? new Random(unchecked((int)(request.Metadata.Seed.Value + wi.Index)))
            : Random.Shared;
#pragma warning restore S2245

        var now = DatComposerShared.EffectiveNow(request);
        var createdDt = now.AddDays(-random.Next(1, 730));
        var modifiedDt = createdDt.AddHours(random.Next(1, 48));
        var accessedDt = modifiedDt.AddHours(random.Next(1, 24));
        var printedDt = modifiedDt;

        bool isEml = !ctx.IsChild && string.Equals(wi.EffectiveFileType(request), "eml", StringComparison.OrdinalIgnoreCase);
        DateTimeOffset sentDto = isEml && fileData.Email is { } em
            ? new DateTimeOffset(em.SentDate, TimeSpan.Zero)
            : new DateTimeOffset(createdDt, TimeSpan.Zero);
        string sentTimeZone = isEml && fileData.Email is { } emTz
            ? FormatTimeZone(TimeSpan.Zero)
            : "GMT";

        string fileExt = ctx.IsChild
            ? Path.GetExtension(fileData.Attachment!.Value.filename).TrimStart('.').ToUpperInvariant()
            : wi.EffectiveFileType(request).ToUpperInvariant();
        string fileName = ctx.IsChild
            ? FamilyPlan.SanitizeAttachmentFilename(fileData.Attachment!.Value.filename)
            : Path.GetFileName(nativePath.Replace('\\', '/'));
        string fileSize = ctx.FileSizeOverride ?? fileData.DataLength.ToString(CultureInfo.InvariantCulture);
        int pageCount = Math.Max(1, fileData.PageCount > 0 ? fileData.PageCount : 1);

        string attachRange = !string.IsNullOrEmpty(ctx.BegAttach) && !string.IsNullOrEmpty(ctx.EndAttach)
            && !string.Equals(ctx.BegAttach, ctx.EndAttach, StringComparison.Ordinal)
            ? $"{ctx.BegAttach} - {ctx.EndAttach}"
            : string.Empty;
        string childBates = childBatesList.Count > 0 ? string.Join("; ", childBatesList) : string.Empty;

        string sha256 = ResolveSha256(fileData, batesNumber);
        string mimeType = ResolveMimeType(fileExt);
        string fromVal = isEml ? (fileData.Email?.From ?? $"sender{wi.Index}@example.com") : string.Empty;
        string toVal = isEml ? (fileData.Email?.To ?? $"recipient{wi.Index}@example.com") : string.Empty;
        string ccVal = isEml ? (fileData.Email?.Cc ?? string.Empty) : string.Empty;
        string bccVal = string.Empty;
        string subjectVal = isEml ? (fileData.Email?.Subject ?? $"Email Subject {wi.Index}") : string.Empty;
        string intMsgId = isEml ? (fileData.Email?.MessageId ?? $"<msg-{wi.Index}@example.com>") : string.Empty;
        string headerSummary = isEml ? $"From: {fromVal}; To: {toVal}; Subject: {subjectVal}" : string.Empty;

        var valuesByHeader = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["FIRSTBATES"] = batesNumber,
            ["LASTBATES"] = batesNumber,
            ["ATTACHRANGE"] = attachRange,
            ["BEGATTACH"] = ctx.BegAttach,
            ["ENDATTACH"] = ctx.EndAttach,
            ["PARENT_BATES"] = ctx.ParentDocId,
            ["CHILD_BATES"] = childBates,
            ["CUSTODIAN"] = custodian,
            ["FROM"] = fromVal,
            ["TO"] = toVal,
            ["CC"] = ccVal,
            ["BCC"] = bccVal,
            ["SUBJECT"] = subjectVal,
            ["FILE_NAME"] = fileName,
            ["DATE_SENT"] = isEml ? sentDto.ToString(DateFormat, CultureInfo.InvariantCulture) : string.Empty,
            ["TIME_SENT"] = isEml ? sentDto.ToString(TimeFormat, CultureInfo.InvariantCulture) : string.Empty,
            ["TIME_ZONE_SENT"] = isEml ? sentTimeZone : string.Empty,
            ["LINK"] = nativePath,
            ["MIME_TYPE"] = mimeType,
            ["FILE_EXTEN"] = fileExt,
            ["AUTHOR"] = custodian,
            ["LAST_AUTHOR"] = custodian,
            ["DATE_CREATED"] = createdDt.ToString(DateFormat, CultureInfo.InvariantCulture),
            ["TIME_CREATED"] = createdDt.ToString(TimeFormat, CultureInfo.InvariantCulture),
            ["TIME_ZONE_CREATED"] = "GMT",
            ["DATE_MOD"] = modifiedDt.ToString(DateFormat, CultureInfo.InvariantCulture),
            ["TIME_MOD"] = modifiedDt.ToString(TimeFormat, CultureInfo.InvariantCulture),
            ["TIME_ZONE_MOD"] = "GMT",
            ["DATE_ACCESSD"] = accessedDt.ToString(DateFormat, CultureInfo.InvariantCulture),
            ["TIME_ACCESSD"] = accessedDt.ToString(TimeFormat, CultureInfo.InvariantCulture),
            ["TIME_ZONE_ACCESSED"] = "GMT",
            ["PRINTED_DATE"] = printedDt.ToString(DateFormat, CultureInfo.InvariantCulture),
            ["FILE_SIZE"] = fileSize,
            ["PGCOUNT"] = pageCount.ToString(CultureInfo.InvariantCulture),
            ["PATH"] = $"J:\\Shared\\{custodian.Replace(" ", string.Empty, StringComparison.Ordinal)}\\{fileName}",
            ["INTFILEPATH"] = isEml ? $"Personal Folders\\Inbox\\{fileName}" : string.Empty,
            ["INTMSGID"] = intMsgId,
            ["EMAIL_IMPORTANCE"] = isEml ? "1" : string.Empty,
            ["OFFICE_FLAGS"] = "False",
            ["HEADER"] = headerSummary,
            ["SHA256"] = sha256,
            ["TEXTPATH"] = textPath,
            ["ALLCUSTODIANS"] = allCustodians,
        };

        var headers = contract.GetRequiredDatHeaders();
        var row = new List<string>(headers.Count);
        foreach (var header in headers)
        {
            row.Add(valuesByHeader.TryGetValue(header, out var value) ? value : string.Empty);
        }

        return row;
    }

    private static string ResolveCustodian(FileData fileData, FileGenerationRequest request)
    {
#pragma warning disable S2245
        var random = request.Metadata.Seed.HasValue
            ? new Random(unchecked((int)(request.Metadata.Seed.Value + fileData.WorkItem.Index)))
            : Random.Shared;
#pragma warning restore S2245
        var maxCustodians = Math.Max(2, request.Metadata.CustodianCountOverride ?? 10);
        return $"Custodian {random.Next(1, maxCustodians + 1)}";
    }

    private static string? ResolveDuplicateKey(FileData fileData)
    {
        if (fileData.Hashes is not null
            && fileData.Hashes.TryGetValue(Zipper.Config.HashAlgorithm.SHA256, out var sha)
            && !string.IsNullOrWhiteSpace(sha))
        {
            return $"sha256:{sha}";
        }

        if (fileData.Email is { } email && !string.IsNullOrWhiteSpace(email.MessageId))
        {
            return $"msgid:{email.MessageId}";
        }

        return null;
    }

    private static string ResolveSha256(FileData fileData, string batesNumber)
    {
        if (fileData.Hashes is not null
            && fileData.Hashes.TryGetValue(Zipper.Config.HashAlgorithm.SHA256, out var sha)
            && !string.IsNullOrWhiteSpace(sha))
        {
            return sha.ToUpperInvariant();
        }

        byte[] fallback = SHA256.HashData(Encoding.UTF8.GetBytes(batesNumber));
        return Convert.ToHexString(fallback);
    }

    private static string FormatTimeZone(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
        {
            return "GMT";
        }

        string sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return $"UTC{sign}{abs.Hours:D2}:{abs.Minutes:D2}";
    }

    private static string ResolveMimeType(string fileExt) => fileExt.ToUpperInvariant() switch
    {
        "EML" => "message/rfc822",
        "MSG" => "application/vnd.ms-outlook",
        "PDF" => "application/pdf",
        "DOC" => "application/msword",
        "DOCX" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        "XLS" => "application/vnd.ms-excel",
        "XLSX" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        "CSV" => "text/csv",
        "PPT" => "application/vnd.ms-powerpoint",
        "PPTX" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        "JPG" or "JPEG" => "image/jpeg",
        "PNG" => "image/png",
        "TIF" or "TIFF" => "image/tiff",
        "TXT" => "text/plain",
        _ => "application/octet-stream",
    };
}
