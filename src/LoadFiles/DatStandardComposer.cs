using Zipper.Profiles;
using Zipper.Profiles.Generation;

namespace Zipper.LoadFiles;

/// <summary>
/// Standard mode and profile-path composer for the DAT format. Builds Standard mode header
/// columns (flag-driven) and generates row values for both the Standard path (real files)
/// and the profile path (synthetic data via <see cref="DataGenerator"/>).
/// </summary>
internal sealed class DatStandardComposer
{
    private readonly FileGenerationRequest request;
    private readonly BatesSequence? batesSequence;
    private readonly IReadOnlyList<string> headerColumns;
    private readonly DataGenerator? profileGenerator;
    private readonly List<string>? profileColumnNames;
    private enum StandardSlotKind : byte
    {
        ProfileOnly,
        ControlNumber,
        BatesNumber,
        NativePath,
        FileSize,
        ProfileUnlessChild,
        PageCount,
        TextPath,
        OtherStandard,
    }

    private readonly (string Name, string UpperName, IColumnValueGenerator? StandardGenerator, StandardSlotKind Kind, bool IsHash)[]? profileColumnSlots;
    private readonly bool[]? profileSkipMask;
    private readonly IReadOnlyList<string> hashColumnKeys;
    private readonly bool hasTextPathColumn;
    private readonly DateTime effectiveNow;

    public DatStandardComposer(
        FileGenerationRequest request,
        BatesSequence? batesSequence,
        IReadOnlyList<string> headerColumns,
        DataGenerator? profileGenerator = null,
        List<string>? profileColumnNames = null)
    {
        this.request = request;
        this.batesSequence = batesSequence;
        this.headerColumns = headerColumns;
        this.profileGenerator = profileGenerator;
        this.profileColumnNames = profileColumnNames;
        this.hashColumnKeys = StandardRowComposer.GetHashColumnKeys(request);
        this.effectiveNow = DatComposerShared.EffectiveNow(request);
        if (profileColumnNames is not null)
        {
            this.profileColumnSlots = new (string, string, IColumnValueGenerator?, StandardSlotKind, bool)[profileColumnNames.Count];
            this.profileSkipMask = new bool[profileColumnNames.Count];
            for (int i = 0; i < profileColumnNames.Count; i++)
            {
                var name = profileColumnNames[i];
                var upper = name.ToUpperInvariant();
                StandardRowValueGenerators.ByName.TryGetValue(name, out var gen);
                var kind = gen switch
                {
                    null => StandardSlotKind.ProfileOnly,
                    ControlNumberGenerator => StandardSlotKind.ControlNumber,
                    BatesNumberGenerator => StandardSlotKind.BatesNumber,
                    NativePathGenerator => StandardSlotKind.NativePath,
                    FileSizeGenerator => StandardSlotKind.FileSize,
                    ProfileValueUnlessChildGenerator => StandardSlotKind.ProfileUnlessChild,
                    PageCountGenerator => StandardSlotKind.PageCount,
                    TextPathGenerator => StandardSlotKind.TextPath,
                    _ => StandardSlotKind.OtherStandard,
                };
                bool isHash = Config.HashUtility.GetColumnAlgorithm(upper) is not null;
                this.profileColumnSlots[i] = (name, upper, gen, kind, isHash);
                this.profileSkipMask[i] = kind is StandardSlotKind.ControlNumber or StandardSlotKind.BatesNumber or StandardSlotKind.NativePath or StandardSlotKind.PageCount or StandardSlotKind.FileSize;
                if (kind == StandardSlotKind.TextPath)
                {
                    this.hasTextPathColumn = true;
                }
            }
        }
    }

    /// <summary>
    /// Builds the header columns for Standard mode (non-profile). Columns depend on request flags:
    /// metadata, EML, collection metadata, Bates, TIFF page count, text, and families.
    /// </summary>
    public static List<string> BuildHeaders(FileGenerationRequest request, string? namingConvention)
    {
        var cols = new List<string> { "Control Number", "File Path" };
        if (request.Output.IsMixedFileTypes)
        {
            cols.Add("File Type");
        }

        if (request.Metadata.ShouldIncludeMetadataColumns(request.Output))
        {
            cols.AddRange(new[] { "Custodian", "Date Sent", "Author", "File Size" });
        }

        if (request.Metadata.ShouldIncludeCompressionColumn(request.Output))
        {
            cols.Add("Compression Method");
        }

        if (request.Metadata.ShouldIncludeEmlColumns(request.Output))
        {
            cols.AddRange(new[] { "To", "From", "CC", "Subject", "Sent Date", "Attachment" });
        }

        if (request.Metadata.ShouldIncludeCollectionMetadataColumns())
        {
            cols.AddRange(new[] { "Data Source", "Collection Date", "De-Nisted", "Dedupe Group ID", "Processing Status" });
        }

        if (request.Bates != null)
        {
            cols.Add("Bates Number");
        }

        if (request.Tiff.ShouldIncludePageCount(request.Output))
        {
            cols.Add("Page Count");
        }

        if (request.Output.WithText)
        {
            cols.Add("Extracted Text");
        }

        if (request.Metadata.WithFamilies)
        {
            cols.AddRange(new[] { "BEGATTACH", "ENDATTACH", "PARENTDOCID" });
        }

        if (request.Metadata.WithThreading)
        {
            cols.AddRange(new[] { "Thread ID", "Inclusive", "Thread Parent" });
        }

        cols.AddRange(StandardRowComposer.GetHashColumnKeys(request));

        return cols.Select(c => DatComposerShared.ApplyConvention(c, namingConvention)).ToList();
    }

    /// <summary>
    /// Composes rows for Standard mode using real processed files.
    /// </summary>
    public IEnumerable<LoadFileRecord> ComposeStandard(IReadOnlyList<FileData> processedFiles)
    {
        var generator = this.profileGenerator ?? DatComposerShared.GetEffectiveProfileGenerator(
            this.request, DatComposerShared.EffectiveNow(this.request));

        foreach (var fileData in processedFiles)
        {
            var profileValues = generator?.GenerateRow(fileData.WorkItem, fileData);
            if (this.request.Metadata.ColumnProfile is not null)
            {
                // Source Metadata surfaces only through an explicit Column Profile (REQ-203);
                // built-in fallback profiles (LegacyEml/LegacyWithMetadata) never merge.
                DatComposerShared.MergeSourceMetadata(profileValues, fileData.WorkItem.SourceMetadata);
            }
            var (parentId, childId, hasAttachment) = DatComposerShared.GetFamilyIdentifiers(
                fileData, this.request, this.batesSequence);

            yield return DatComposerShared.MakeRecord(
                this.headerColumns,
                parentId,
                this.StandardRowValues(fileData, profileValues, new DatRowContext { IdOverride = parentId, BegAttach = parentId, EndAttach = childId, ParentDocId = string.Empty }));

            if (hasAttachment)
            {
                var attachments = fileData.GetAttachmentMetadata();
                List<string>? attachmentNames = attachments.Count > 1 ? attachments.Select(a => a.FileName).ToList() : null;
                for (int attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
                {
                    var attach = attachments[attachmentIndex];
                    int attachmentNumber = attachmentIndex + 1;
                    bool isDuplicate = attachmentNames is not null && FamilyPlan.IsDuplicateAttachmentName(attachmentNames, attachmentIndex);
                    string attachmentId = FamilyPlan.GetChildId(parentId, attachmentNumber);
                    var childFileData = fileData with
                    {
                        Attachment = (attach.FileName, Array.Empty<byte>()),
                        AttachmentLength = attach.Length,
                        Hashes = attach.Hashes,
                    };
                    var attachmentPath = FamilyPlan.GetAttachmentPath(fileData.WorkItem, attach.FileName, attachmentNumber, isDuplicate);
                    yield return DatComposerShared.MakeRecord(
                        this.headerColumns,
                        attachmentId,
                        this.StandardRowValues(childFileData, profileValues, new DatRowContext
                        {
                            IdOverride = attachmentId,
                            ControlOverride = this.batesSequence is null
                                ? attachmentId
                                : FamilyPlan.GetChildId($"DOC{fileData.WorkItem.Index:D8}", attachmentIndex + 1),
                            FilePathOverride = attachmentPath,
                            TextPathOverride = FamilyPlan.GetAttachmentTextPath(
                                fileData.WorkItem, attach.FileName, attachmentIndex + 1),
                            FileSizeOverride = attach.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            IsChild = true,
                            BegAttach = parentId,
                            EndAttach = childId,
                            ParentDocId = parentId,
                        }));
                }
            }
        }
    }

    /// <summary>
    /// Composes rows for the profile path (Loadfile-Only mode with an explicit ColumnProfile).
    /// Generates synthetic file data and renders rows using <see cref="StandardRowValues"/>.
    /// </summary>
    public IEnumerable<LoadFileRecord> ComposeProfile(bool reuseRecordBuffer = false)
    {
        var generator = this.profileGenerator!;
        var slots = this.profileColumnSlots!;

#pragma warning disable S2245
        var rowRandom = this.request.Metadata.Seed.HasValue ? new Random(this.request.Metadata.Seed.Value + 17) : new Random();
#pragma warning restore S2245

        var fileTypeLower = this.request.Output.FileTypeLower;
        string dotFileType = "." + fileTypeLower;
        bool includePageCount = this.request.Tiff.ShouldIncludePageCount(this.request.Output);
        bool hashEnabled = this.request.Hash.IsEnabled && this.request.Hash.Mode == Config.HashMode.Simulated;
        var profileValues = new string[generator.ColumnCount];
        var folderNames = new string[51];
        var nativeFolderPrefixes = new string[51];
        for (int f = 1; f <= 50; f++)
        {
            folderNames[f] = $"{f:D3}";
            nativeFolderPrefixes[f] = $"NATIVES/{folderNames[f]}/";
        }

        var reusableWorkItem = new FileWorkItem { FileType = fileTypeLower };
        var reusableFileData = new FileData { WorkItem = reusableWorkItem };
        var reusableStandard = new StandardRowResolution
        {
            ControlIdentity = string.Empty,
            BatesIdentity = string.Empty,
            NativePath = string.Empty,
            TextPath = string.Empty,
            PageCount = 1,
            IsChild = false,
            WithFamilies = this.request.Metadata.WithFamilies,
            WithText = this.request.Output.WithText,
            BegAttach = string.Empty,
            EndAttach = string.Empty,
            ParentDocId = string.Empty,
        };
#pragma warning disable S2245
        var reusableBaseCtx = new ColumnGenerationContext
        {
            NativeFileIndex = 0,
            FolderNumber = 0,
            DocumentIndex = 0,
            Seeded = Random.Shared,
            Now = this.effectiveNow,
            FileData = reusableFileData,
            StandardRow = reusableStandard,
        };
#pragma warning restore S2245
        var reusableRowValues = reuseRecordBuffer ? new string[slots.Length] : null;
        var reusableRecord = reuseRecordBuffer
            ? new LoadFileRecord { Columns = this.headerColumns, Values = reusableRowValues!, RecordId = string.Empty }
            : null;

        for (long i = 1; i <= this.request.Output.FileCount; i++)
        {
            var folderNum = (int)((i - 1) % 50) + 1;
            string folderStr = folderNames[folderNum];
            string docId = FormatDocId(i);
            string fileName = string.Concat(docId, dotFileType);
            string nativePath = string.Concat(nativeFolderPrefixes[folderNum], fileName);

            reusableWorkItem.Index = i;
            reusableWorkItem.FolderNumber = folderNum;
            reusableWorkItem.FolderName = folderStr;
            reusableWorkItem.FileName = fileName;
            reusableWorkItem.FilePathInZip = nativePath;

            reusableFileData.DataLength = rowRandom.Next(1024, 10_485_760);
            reusableFileData.PageCount = includePageCount
                ? TiffMultiPageGenerator.GetPageCount(this.request.Tiff.PageRange, this.request.Metadata.Seed, i)
                : rowRandom.Next(1, 11);
            reusableFileData.Hashes = hashEnabled ? HashComputer.ComputeSimulatedHashesIfEnabled(reusableWorkItem, this.request) : null;

            bool hasAttachment = FamilyPlan.HasAttachment(this.request, i);
            string parentId = this.batesSequence is not null
                ? this.batesSequence.Format(i - 1).ToString()
                : docId;
            string childId = hasAttachment ? string.Concat(parentId, "_A001") : parentId;

            generator.GenerateRowInto(reusableWorkItem, reusableFileData, profileValues, this.profileSkipMask);

            var parentCtx = new DatRowContext { IdOverride = parentId, BegAttach = parentId, EndAttach = childId, ParentDocId = string.Empty };
            if (reuseRecordBuffer)
            {
                this.FillStandardRowValuesFromArray(reusableFileData, profileValues, parentCtx, reusableStandard, reusableBaseCtx, reusableRowValues!);
                reusableRecord!.RecordId = parentId;
                yield return reusableRecord;
            }
            else
            {
                var rowValues = new string[slots.Length];
                this.FillStandardRowValuesFromArray(reusableFileData, profileValues, parentCtx, reusableStandard, reusableBaseCtx, rowValues);
                yield return new LoadFileRecord { Columns = this.headerColumns, Values = rowValues, RecordId = parentId };
            }

            if (hasAttachment)
            {
                var childPath = string.Concat(nativeFolderPrefixes[folderNum], childId, ".pdf");
                var childCtx = new DatRowContext
                {
                    IdOverride = childId,
                    ControlOverride = string.Concat(docId, "_A001"),
                    FilePathOverride = childPath,
                    FileSizeOverride = rowRandom.Next(1024, 10_485_760).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    IsChild = true,
                    BegAttach = parentId,
                    EndAttach = childId,
                    ParentDocId = parentId,
                };
                if (reuseRecordBuffer)
                {
                    this.FillStandardRowValuesFromArray(reusableFileData, profileValues, childCtx, reusableStandard, reusableBaseCtx, reusableRowValues!);
                    reusableRecord!.RecordId = childId;
                    yield return reusableRecord;
                }
                else
                {
                    var rowValues = new string[slots.Length];
                    this.FillStandardRowValuesFromArray(reusableFileData, profileValues, childCtx, reusableStandard, reusableBaseCtx, rowValues);
                    yield return new LoadFileRecord { Columns = this.headerColumns, Values = rowValues, RecordId = childId };
                }
            }
        }
    }

    private static string FormatDocId(long index)
    {
        if ((ulong)index < 100_000_000UL)
        {
            return string.Create(11, index, static (span, val) =>
            {
                span[0] = 'D';
                span[1] = 'O';
                span[2] = 'C';
                long n = val;
                for (int pos = 10; pos >= 3; pos--)
                {
                    (n, long rem) = Math.DivRem(n, 10);
                    span[pos] = (char)('0' + rem);
                }
            });
        }

        return $"DOC{index:D8}";
    }

    private void FillStandardRowValuesFromArray(
        FileData fileData,
        string[] profileValues,
        DatRowContext ctx,
        StandardRowResolution standard,
        ColumnGenerationContext baseCtx,
        string[] destination)
    {
        var wi = fileData.WorkItem;
        string batesIdentity = ctx.IdOverride ?? (this.batesSequence is not null ? this.batesSequence.Format(wi.Index - 1).ToString() : FormatDocId(wi.Index));
        string controlIdentity = (!ctx.IsChild && wi.ControlNumberOverride is not null) ? wi.ControlNumberOverride : batesIdentity;
        var fileSize = ctx.FileSizeOverride ?? (ctx.IsChild ? null : fileData.DataLength.ToString(System.Globalization.CultureInfo.InvariantCulture));

        standard.ControlIdentity = controlIdentity;
        standard.BatesIdentity = batesIdentity;
        standard.NativePath = ctx.FilePathOverride ?? wi.FilePathInZip;
        standard.FileSize = fileSize;
        standard.TextPath = this.request.Output.WithText && this.hasTextPathColumn ? this.StandardTextPath(fileData, ctx) : string.Empty;
        standard.PageCount = fileData.PageCount;
        standard.IsChild = ctx.IsChild;
        standard.BegAttach = ctx.BegAttach;
        standard.EndAttach = ctx.EndAttach;
        standard.ParentDocId = ctx.ParentDocId;

        baseCtx.NativeFileIndex = wi.Index;
        baseCtx.FolderNumber = wi.FolderNumber;
        baseCtx.FileData = fileData;

        var slots = this.profileColumnSlots!;
        bool hasHashes = fileData.Hashes is not null;
        for (int i = 0; i < slots.Length; i++)
        {
            ref readonly var slot = ref slots[i];
            destination[i] = slot.Kind switch
            {
                StandardSlotKind.ProfileOnly => (hasHashes && slot.IsHash) ? (DatComposerShared.ResolveHashColumn(slot.UpperName, fileData) ?? profileValues[i]) : profileValues[i],
                StandardSlotKind.ControlNumber => controlIdentity,
                StandardSlotKind.BatesNumber => batesIdentity,
                StandardSlotKind.NativePath => standard.NativePath,
                StandardSlotKind.FileSize => fileSize ?? profileValues[i],
                StandardSlotKind.ProfileUnlessChild => ctx.IsChild ? string.Empty : profileValues[i],
                StandardSlotKind.PageCount => ctx.IsChild ? "1" : fileData.PageCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StandardSlotKind.TextPath => standard.WithText ? standard.TextPath : profileValues[i],
                _ => this.InvokeStandardGenerator(slot.StandardGenerator!, baseCtx, profileValues[i]),
            };
        }
    }

    private string InvokeStandardGenerator(IColumnValueGenerator gen, ColumnGenerationContext baseCtx, string profileValue)
    {
        baseCtx.ProfileValue = profileValue;
        return gen.Generate(baseCtx);
    }

    private List<string> StandardRowValues(FileData fileData, Dictionary<string, string>? profileValues, DatRowContext ctx)
    {
        var wi = fileData.WorkItem;

        if (this.profileColumnNames is not null && profileValues is not null)
        {
            string batesIdentity = ctx.IdOverride ?? (this.batesSequence is not null ? this.batesSequence.Format(wi.Index - 1).ToString() : $"DOC{wi.Index:D8}");
            string controlIdentity = (!ctx.IsChild && wi.ControlNumberOverride is not null) ? wi.ControlNumberOverride : batesIdentity;
            var fileSize = ctx.FileSizeOverride ?? (ctx.IsChild ? null : fileData.DataLength.ToString(System.Globalization.CultureInfo.InvariantCulture));

            var standard = new StandardRowResolution
            {
                ControlIdentity = controlIdentity,
                BatesIdentity = batesIdentity,
                NativePath = ctx.FilePathOverride ?? wi.FilePathInZip,
                FileSize = fileSize,
                TextPath = this.request.Output.WithText && this.hasTextPathColumn ? this.StandardTextPath(fileData, ctx) : string.Empty,
                PageCount = fileData.PageCount,
                IsChild = ctx.IsChild,
                WithFamilies = this.request.Metadata.WithFamilies,
                WithText = this.request.Output.WithText,
                BegAttach = ctx.BegAttach,
                EndAttach = ctx.EndAttach,
                ParentDocId = ctx.ParentDocId,
            };

#pragma warning disable S2245
            var baseCtx = new ColumnGenerationContext
            {
                NativeFileIndex = wi.Index,
                FolderNumber = wi.FolderNumber,
                DocumentIndex = 0,
                Seeded = Random.Shared,
                Now = DatComposerShared.EffectiveNow(this.request),
                FileData = fileData,
            };
#pragma warning restore S2245

            baseCtx.StandardRow = standard;
            var slots = this.profileColumnSlots!;
            var result = new List<string>(slots.Length);
            for (int i = 0; i < slots.Length; i++)
            {
                ref readonly var slot = ref slots[i];
                if (slot.StandardGenerator is not null)
                {
                    baseCtx.ProfileValue = profileValues.TryGetValue(slot.Name, out var profileValue) ? profileValue : null;
                    result.Add(slot.StandardGenerator.Generate(baseCtx));
                }
                else
                {
                    result.Add(DatComposerShared.ResolveHashColumn(slot.UpperName, fileData) ?? (profileValues.TryGetValue(slot.Name, out var x) ? x : string.Empty));
                }
            }

            return result;
        }

        var recordType = wi.EffectiveFileType(this.request);
        var recordIsEml = string.Equals(recordType, "eml", StringComparison.Ordinal);
        var recordIsTiff = string.Equals(recordType, "tiff", StringComparison.Ordinal);
        var threadNode = Emails.EmailThreadPlan.ResolveFallbackNode(this.request, wi, fileData.Email, recordIsEml && !ctx.IsChild);

        var v = new List<string>(this.headerColumns.Count)
        {
            ctx.ControlOverride ?? wi.ControlNumberOverride ?? $"DOC{wi.Index:D8}",
            ctx.FilePathOverride ?? wi.FilePathInZip,
        };

        if (this.request.Output.IsMixedFileTypes)
        {
            v.Add(ctx.IsChild && fileData.Attachment.HasValue
                ? System.IO.Path.GetExtension(fileData.Attachment.Value.filename).TrimStart('.').ToUpperInvariant()
                : recordType.ToUpperInvariant());
        }

        if (this.request.Metadata.ShouldIncludeMetadataColumns(this.request.Output))
        {
            v.Add(profileValues?.GetValueOrDefault("CUSTODIAN") ?? string.Empty);
            v.Add(ctx.IsChild ? string.Empty : (profileValues?.GetValueOrDefault("DATESENT") ?? string.Empty));
            v.Add(ctx.IsChild ? string.Empty : (profileValues?.GetValueOrDefault("AUTHOR") ?? string.Empty));
            v.Add(ctx.FileSizeOverride ?? (profileValues?.GetValueOrDefault("FILESIZE") ?? fileData.DataLength.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        if (this.request.Metadata.ShouldIncludeCompressionColumn(this.request.Output))
        {
            v.Add(SyntheticRowValues.CompressionMethod(this.request));
        }

        if (this.request.Metadata.ShouldIncludeEmlColumns(this.request.Output))
        {
            // In a File Type mix, Email Metadata appears only on Email records.
            var emlValues = !ctx.IsChild && recordIsEml;
            var emailCc = string.Empty;
            if (emlValues)
            {
                emailCc = profileValues?.GetValueOrDefault("EMAILCC") ?? (fileData.Email?.Cc ?? (fileData.Email != null ? string.Empty : $"cc{wi.Index}@example.com"));
            }

            v.Add(emlValues ? (profileValues?.GetValueOrDefault("EMAILTO") ?? $"recipient{wi.Index}@example.com") : string.Empty);
            v.Add(emlValues ? (profileValues?.GetValueOrDefault("EMAILFROM") ?? $"sender{wi.Index}@example.com") : string.Empty);
            v.Add(emailCc);
            v.Add(emlValues ? (profileValues?.GetValueOrDefault("EMAILSUBJECT") ?? $"Email Subject {wi.Index}") : string.Empty);
            v.Add(emlValues ? (profileValues?.GetValueOrDefault("EMAILSENTDATE") ?? string.Empty) : string.Empty);
            v.Add(emlValues ? (profileValues?.GetValueOrDefault("EMAILATTACHMENT") ?? string.Empty) : string.Empty);
        }

        if (this.request.Metadata.ShouldIncludeCollectionMetadataColumns())
        {
#pragma warning disable S2245
            var colRandom = this.request.Metadata.Seed.HasValue ? new Random(unchecked((int)(this.request.Metadata.Seed.Value + wi.Index))) : Random.Shared;
#pragma warning restore S2245
            var now = DatComposerShared.EffectiveNow(this.request);
            v.Add(profileValues?.GetValueOrDefault("DATA_SOURCE") ?? CollectionMetadataValues.DataSources[colRandom.Next(CollectionMetadataValues.DataSources.Length)]);
            v.Add(profileValues?.GetValueOrDefault("COLLECTION_DATE") ?? now.AddDays(-colRandom.Next(1, 30)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            v.Add(profileValues?.GetValueOrDefault("DENISTED") ?? (colRandom.Next(100) < 85 ? "YES" : "NO"));
            v.Add(profileValues?.GetValueOrDefault("DEDUPE_GROUP_ID") ?? $"GRP{colRandom.Next(1, 1000):D6}");
            v.Add(profileValues?.GetValueOrDefault("PROCESSING_STATUS") ?? CollectionMetadataValues.ProcessingStatuses[colRandom.Next(CollectionMetadataValues.ProcessingStatuses.Length)]);
        }

        if (this.request.Bates != null)
        {
            v.Add(ctx.IdOverride ?? this.batesSequence!.Format(wi.Index - 1).ToString());
        }

        if (this.request.Tiff.ShouldIncludePageCount(this.request.Output))
        {
            // In a File Type mix, Page Count appears only on TIFF records.
            var pageCount = string.Empty;
            if (ctx.IsChild)
            {
                pageCount = "1";
            }
            else if (recordIsTiff)
            {
                pageCount = fileData.PageCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            v.Add(pageCount);
        }

        if (this.request.Output.WithText)
        {
            v.Add(this.StandardTextPath(fileData, ctx));
        }

        if (this.request.Metadata.WithFamilies)
        {
            v.Add(ctx.BegAttach);
            v.Add(ctx.EndAttach);
            v.Add(ctx.ParentDocId);
        }

        if (this.request.Metadata.WithThreading)
        {
            var isEml = recordIsEml && !ctx.IsChild;
            var threadId = isEml ? fileData.Email?.ThreadId ?? threadNode?.ThreadDocId ?? string.Empty : string.Empty;
            var isInclusive = fileData.Email?.IsInclusive ?? threadNode?.IsInclusive;
            var inclusive = isEml && isInclusive.HasValue ? (isInclusive.Value ? "Y" : "N") : string.Empty;
            var threadParent = isEml ? fileData.Email?.ThreadParentId ?? threadNode?.ThreadParentDocId ?? string.Empty : string.Empty;

            v.Add(threadId);
            v.Add(inclusive);
            v.Add(threadParent);
        }

        DatComposerShared.AppendHashValues(v, fileData.Hashes, this.hashColumnKeys);

        return v;
    }

    private string StandardTextPath(FileData fileData, DatRowContext ctx)
    {
        if (ctx.TextPathOverride is not null)
        {
            return ctx.TextPathOverride;
        }

        var wi = fileData.WorkItem;
        if (ctx.IsChild)
        {
            string filename;
            if (fileData.Attachment.HasValue)
            {
                filename = fileData.Attachment.Value.filename;
            }
            else if (ctx.FilePathOverride is not null)
            {
                filename = Path.GetFileName(ctx.FilePathOverride);
            }
            else
            {
                filename = $"{ctx.IdOverride ?? $"{wi.Index}_A001"}.pdf";
            }
            var attachmentTextFileName = $"{Path.GetFileNameWithoutExtension(FamilyPlan.SanitizeAttachmentFilename(filename))}.txt";
            return $"{wi.FolderPrefix}{wi.Index}_{attachmentTextFileName}";
        }

        return TextPathHelper.GetTextPath(wi.FilePathInZip);
    }
}
