using Zipper.Emails;

namespace Zipper.LoadFiles;

/// <summary>
/// Production Set mode composer for the DAT format. Builds Production Set header columns
/// (including redaction columns when enabled) and generates row values with Bates numbering,
/// native/image/text paths, custodian, and family-attachment expansion.
/// </summary>
internal sealed class DatProductionComposer
{
    private readonly FileGenerationRequest request;
    private readonly BatesSequence? batesSequence;
    private readonly IReadOnlyList<string> headerColumns;
    private readonly IReadOnlyList<string> hashColumnKeys;

    public DatProductionComposer(
        FileGenerationRequest request,
        BatesSequence? batesSequence,
        IReadOnlyList<string> headerColumns)
    {
        this.request = request;
        this.batesSequence = batesSequence;
        this.headerColumns = headerColumns;
        this.hashColumnKeys = StandardRowComposer.GetHashColumnKeys(request);
    }

    /// <summary>
    /// Builds the header columns for Production Set mode, including redaction, EML, and
    /// family columns when the corresponding request flags are set.
    /// </summary>
    public static List<string> BuildHeaders(FileGenerationRequest request, string? namingConvention)
    {
        if (request.Production.EsiProtocolProfile?.FieldContract is { } contract)
        {
            return contract.GetRequiredDatHeaders().ToList();
        }

        var headers = new List<string> { "DOCID", "BATES_NUMBER", "VOLUME", "NATIVE_PATH", "TEXT_PATH", "IMAGE_PATH", "CUSTODIAN", "DATE_CREATED", "FILE_SIZE", "FILE_TYPE" };
        if (request.Production.RedactedProduction)
        {
            headers.AddRange(new[] { "REDACTED_IMAGE_PATH", "REDACTED_TEXT_PATH", "NATIVE_WITHHELD", "REDACTION_REASON" });
        }

        if (request.Metadata.ShouldIncludeEmlColumns(request.Output))
        {
            headers.AddRange(new[] { "Attachment", "EmailSubject", "EmailFrom", "EmailTo", "EmailCC", "EmailSentDate" });
        }

        if (request.Metadata.WithFamilies)
        {
            headers.AddRange(new[] { "BEGATTACH", "ENDATTACH", "PARENTDOCID" });
        }

        if (request.Metadata.WithThreading)
        {
            headers.AddRange(new[] { "Thread ID", "Inclusive", "Thread Parent" });
        }

        headers.AddRange(StandardRowComposer.GetHashColumnKeys(request));

        return headers.Select(h => DatComposerShared.ApplyConvention(h, namingConvention)).ToList();
    }

    public IEnumerable<LoadFileRecord> Compose(IReadOnlyList<FileData> processedFiles)
    {
        var secContract = this.request.Production.EsiProtocolProfile?.FieldContract;
        Dictionary<string, string>? allCustodiansMap = secContract is not null
            ? Sec2026DatRowBuilder.BuildAllCustodiansMap(processedFiles, this.request)
            : null;

        foreach (var fileData in processedFiles)
        {
            var (parentId, childId, hasAttachment) = DatComposerShared.GetFamilyIdentifiers(
                fileData, this.request, this.batesSequence);
            var attachments = hasAttachment ? fileData.GetAttachmentMetadata() : Array.Empty<FileAttachmentMetadata>();
            string endAttach = attachments.Count > 0
                ? FamilyPlan.GetChildId(parentId, attachments.Count)
                : childId;

            var childBatesList = attachments.Count > 0
                ? Enumerable.Range(1, attachments.Count).Select(i => FamilyPlan.GetChildId(parentId, i)).ToList()
                : (IReadOnlyList<string>)Array.Empty<string>();

            var parentCtx = new DatRowContext { IdOverride = parentId, BegAttach = parentId, EndAttach = endAttach, ParentDocId = string.Empty };
            yield return DatComposerShared.MakeRecord(
                this.headerColumns,
                parentId,
                secContract is not null
                    ? Sec2026DatRowBuilder.BuildRow(fileData, parentCtx, this.request, secContract, allCustodiansMap!, childBatesList)
                    : this.ProductionRowValues(fileData, parentCtx));

            if (hasAttachment)
            {
                for (int attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
                {
                    var attach = attachments[attachmentIndex];
                    string attachmentId = FamilyPlan.GetChildId(parentId, attachmentIndex + 1);
                    var childFileData = fileData with
                    {
                        Attachment = (attach.FileName, Array.Empty<byte>()),
                        AttachmentLength = attach.Length,
                        Hashes = attach.Hashes,
                        NativeSha256 = attach.NativeSha256,
                    };
                    var childExt = Path.GetExtension(FamilyPlan.SanitizeAttachmentFilename(attach.FileName));
                    var childVolume = attachments[attachmentIndex].VolumeName ?? fileData.WorkItem.FolderName;
                    var childNativePath = Path.Combine("NATIVES", childVolume, $"{attachmentId}{childExt}").Replace('/', '\\');
                    var childTextPath = Path.Combine("TEXT", childVolume, $"{attachmentId}.txt").Replace('/', '\\');
                    var childImagePath = Path.Combine("IMAGES", childVolume, $"{attachmentId}.tif").Replace('/', '\\');

                    var childRedactedImageRelPath = this.request.Production.RedactedProduction
                        ? Path.Combine("REDACTED", "IMAGES", childVolume, $"{attachmentId}.tif").Replace('/', '\\')
                        : null;
                    var childRedactedTextRelPath = this.request.Production.RedactedProduction && this.request.Output.WithText
                        ? Path.Combine("REDACTED", "TEXT", childVolume, $"{attachmentId}.txt").Replace('/', '\\')
                        : null;

                    var childCtx = new DatRowContext
                    {
                        IdOverride = attachmentId,
                        VolumeOverride = childVolume,
                        NativePathOverride = childNativePath,
                        TextPathOverride = childTextPath,
                        ImagePathOverride = childImagePath,
                        FileSizeOverride = attach.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        IsChild = true,
                        BegAttach = parentId,
                        EndAttach = endAttach,
                        ParentDocId = parentId,
                        RedactedImageRelPathOverride = childRedactedImageRelPath,
                        RedactedTextRelPathOverride = childRedactedTextRelPath,
                        NativeWithheldOverride = "NO",
                        RedactionReasonOverride = fileData.RedactionReason,
                    };
                    yield return DatComposerShared.MakeRecord(
                        this.headerColumns,
                        attachmentId,
                        secContract is not null
                            ? Sec2026DatRowBuilder.BuildRow(childFileData, childCtx, this.request, secContract, allCustodiansMap!, Array.Empty<string>())
                            : this.ProductionRowValues(childFileData, childCtx));
                }
            }
        }
    }

    private List<string> ProductionRowValues(FileData fileData, DatRowContext ctx)
    {
        var wi = fileData.WorkItem;
        var batesNumber = ctx.IdOverride!;
        // Planned Text/Image paths win when present (Source-Driven path modes break the
        // NATIVES-rooted derivation from FilePathInZip); legacy derivation otherwise.
        var imagePath = ctx.ImagePathOverride ?? fileData.ImageRelPath?.Replace('/', '\\') ?? ImagePathHelper.GetImagePath(wi.FilePathInZip.Replace("NATIVES", "IMAGES", StringComparison.OrdinalIgnoreCase));
        // FilePathInZip always uses forward slashes (ZIP spec); replace '/' directly so the
        // backslash normalization also works on Windows (where DirectorySeparatorChar is '\').
        var nativePath = ctx.NativePathOverride ?? fileData.NativePathOverride ?? wi.FilePathInZip.Replace('/', '\\');
        // Derive text path from the original FilePathInZip (not the overridden nativePath) so
        // replace-with-placeholder policy doesn't produce wrong text paths in the DAT.
        var originalNativePath = wi.FilePathInZip.Replace('\\', '/');
        var textPathFallback = TextPathHelper.GetTextPath(originalNativePath.StartsWith("NATIVES/", StringComparison.OrdinalIgnoreCase) ? "TEXT/" + originalNativePath.Substring(8) : originalNativePath).Replace('/', '\\');
        var textPath = ctx.TextPathOverride ?? fileData.TextRelPath?.Replace('/', '\\') ?? textPathFallback;
        var imagesPath = imagePath.Replace('/', '\\');

#pragma warning disable S2245
        var random = this.request.Metadata.Seed.HasValue ? new Random(unchecked((int)(this.request.Metadata.Seed.Value + wi.Index))) : Random.Shared;
#pragma warning restore S2245
        var now = DatComposerShared.EffectiveNow(this.request);
        var maxCustodians = Math.Max(2, this.request.Metadata.CustodianCountOverride ?? 10);
        var custodianProd = $"Custodian {random.Next(1, maxCustodians + 1)}";
        var dateCreated = now.AddDays(-random.Next(1, 730)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var fileSize = ctx.FileSizeOverride ?? fileData.DataLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var fileType = ctx.IsChild ? Path.GetExtension(fileData.Attachment!.Value.filename).TrimStart('.').ToUpperInvariant() : wi.EffectiveFileType(this.request).ToUpperInvariant();

        var v = new List<string>(this.headerColumns.Count)
        {
            batesNumber,
            batesNumber,
            ctx.VolumeOverride ?? wi.FolderName,
            nativePath,
            textPath,
            imagesPath,
            custodianProd,
            dateCreated,
            fileSize,
            fileType,
        };

        if (this.request.Production.RedactedProduction)
        {
            var redactedImagePath = (ctx.RedactedImageRelPathOverride ?? fileData.RedactedImageRelPath)?.Replace('/', '\\') ?? string.Empty;
            // Only populate REDACTED_TEXT_PATH when text output is enabled; otherwise the file
            // on disk is not written and post-generation validation would flag the dangling reference.
            var redactedTextPath = (this.request.Output.WithText ? (ctx.RedactedTextRelPathOverride ?? fileData.RedactedTextRelPath) : null)?.Replace('/', '\\') ?? string.Empty;
            var nativeWithheld = ctx.NativeWithheldOverride ?? (fileData.NativePathOverride is not null ? "YES" : "NO");
            var redactionReason = ctx.RedactionReasonOverride ?? fileData.RedactionReason ?? string.Empty;
            v.Add(redactedImagePath);
            v.Add(redactedTextPath);
            v.Add(nativeWithheld);
            v.Add(redactionReason);
        }

        if (this.request.Metadata.ShouldIncludeEmlColumns(this.request.Output))
        {
            // In a File Type mix, Email Metadata appears only on Email records.
            var emlValues = !ctx.IsChild && string.Equals(wi.EffectiveFileType(this.request), "eml", StringComparison.Ordinal);
            var attachmentVal = emlValues && fileData.Attachment.HasValue ? fileData.Attachment.Value.filename : string.Empty;
            var subjectVal = !emlValues ? string.Empty : (fileData.Email?.Subject ?? $"Email Subject {wi.Index}");
            var fromVal = !emlValues ? string.Empty : (fileData.Email?.From ?? $"sender{wi.Index}@example.com");
            var toVal = !emlValues ? string.Empty : (fileData.Email?.To ?? $"recipient{wi.Index}@example.com");
            var ccVal = string.Empty;
            if (emlValues)
            {
                ccVal = fileData.Email is not null ? (fileData.Email.Cc ?? string.Empty) : $"cc{wi.Index}@example.com";
            }
            var sentDateVal = !emlValues
                ? string.Empty
                : (fileData.Email is { } email
                    ? Zipper.Emails.TimeZoneSpread.FormatLoadFile(email)
                    : now.AddDays(-random.Next(1, 30)).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            v.Add(attachmentVal);
            v.Add(subjectVal);
            v.Add(fromVal);
            v.Add(toVal);
            v.Add(ccVal);
            v.Add(sentDateVal);
        }

        if (this.request.Metadata.WithFamilies)
        {
            v.Add(ctx.BegAttach);
            v.Add(ctx.EndAttach);
            v.Add(ctx.ParentDocId);
        }

        if (this.request.Metadata.WithThreading)
        {
            var isEml = string.Equals(wi.EffectiveFileType(this.request), "eml", StringComparison.Ordinal) && !ctx.IsChild;
            var threadNode = EmailThreadPlan.ResolveFallbackNode(this.request, wi, fileData.Email, isEml);

            var threadId = isEml ? fileData.Email?.ThreadId ?? threadNode?.ThreadDocId ?? string.Empty : string.Empty;
            var isInclusive = fileData.Email?.IsInclusive ?? threadNode?.IsInclusive;
            var inclusive = isEml && isInclusive.HasValue ? (isInclusive.Value ? "Y" : "N") : string.Empty;
            var threadParent = isEml ? fileData.Email?.ThreadParentId ?? threadNode?.ThreadParentDocId ?? string.Empty : string.Empty;

            v.Add(threadId);
            v.Add(inclusive);
            v.Add(threadParent);
        }

        // replace-with-placeholder / omit-native-path only override the DAT NATIVE_PATH string
        // (no replacement file is written); fileData.Hashes still reflects the emitted Native
        // File bytes (or attach.Hashes for child rows) per REQ-165.
        DatComposerShared.AppendHashValues(v, fileData.Hashes, this.hashColumnKeys);

        return v;
    }
}
