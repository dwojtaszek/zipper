namespace Zipper.LoadFiles;

/// <summary>
/// Column authority for the OPT (Opticon) format across Standard, Loadfile-Only, and
/// Production Set modes. OPT has no header row; each record is one page-level entry expanded
/// from a Native File (multipage Native Files, Native File break markers, and child Attachment rows).
/// </summary>
internal sealed class OptComposer : ILoadFileComposer
{
    // Fixed positional Opticon fields: Bates, Volume, ImagePath, DocBreak, two reserved
    // (always empty) columns, and the page count.
    private static readonly string[] OptColumns =
    {
        "Bates", "Volume", "ImagePath", "DocBreak", "Reserved1", "Reserved2", "PageCount",
    };

    private readonly FileGenerationRequest request;
    private readonly WriterMode mode;
    private readonly BatesSequence? batesSequence;
    private readonly bool pageSuffix;

    public OptComposer(FileGenerationRequest request, WriterMode mode)
    {
        this.request = request;
        this.mode = mode;
        this.batesSequence = request.Bates != null ? BatesSequence.FromConfig(request.Bates) : null;
        this.pageSuffix = this.batesSequence?.PageSuffix == true;
    }

    public IReadOnlyList<string> HeaderColumns => Array.Empty<string>();

    private static readonly string[] SmallPageCounts =
    {
        "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "10",
    };

    public IEnumerable<LoadFileRecord> Compose(IReadOnlyList<FileData> processedFiles)
        => this.ComposeCore(processedFiles, reuseRecordBuffer: false);

    internal IEnumerable<LoadFileRecord> ComposeForStreaming(IReadOnlyList<FileData> processedFiles)
        => this.ComposeCore(processedFiles, reuseRecordBuffer: true);

    private IEnumerable<LoadFileRecord> ComposeCore(IReadOnlyList<FileData> processedFiles, bool reuseRecordBuffer)
        => this.mode == WriterMode.LoadfileOnly
            ? this.ComposeLoadfileOnly(reuseRecordBuffer)
            : this.ComposeFromFiles(processedFiles, isProductionSet: this.mode == WriterMode.ProductionSet);

    private static LoadFileRecord MakeRecord(string bates, string volume, string imagePath, string docBreak, string pageCountStr)
        => new()
        {
            Columns = OptColumns,
            Values = new[] { bates, volume, imagePath, docBreak, string.Empty, string.Empty, pageCountStr },
            RecordId = bates,
        };

    private static string FormatPageCount(int pageCount)
        => (uint)pageCount < (uint)SmallPageCounts.Length
            ? SmallPageCounts[pageCount]
            : pageCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private IEnumerable<LoadFileRecord> ComposeLoadfileOnly(bool reuseRecordBuffer)
    {
#pragma warning disable S2245
        var random = this.request.Metadata.Seed.HasValue ? new Random(this.request.Metadata.Seed.Value + 1) : new Random();
#pragma warning restore S2245

        const string volume = "VOL001";
        string[]? reusableValues = reuseRecordBuffer
            ? new[] { string.Empty, volume, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty }
            : null;
        LoadFileRecord? reusableRecord = reuseRecordBuffer
            ? new LoadFileRecord { Columns = OptColumns, Values = reusableValues!, RecordId = string.Empty }
            : null;

        bool hasPageRange = this.request.Tiff.PageRange.HasValue;
        foreach (long i in this.request.EnumerateRecordIndexes())
        {
            string batesNumber = this.batesSequence is not null
                ? this.batesSequence.Format(i - 1).ToString()
                : $"IMG{i:D8}";

            int pageCount = hasPageRange
                ? TiffMultiPageGenerator.GetPageCount(this.request.Tiff.PageRange, this.request.Metadata.Seed, i)
                : random.Next(1, 11);

            if (pageCount > 1 || this.pageSuffix)
            {
                string pageCountStr = FormatPageCount(pageCount);
                for (int pageIdx = 1; pageIdx <= pageCount; pageIdx++)
                {
                    string pageBates = BatesSequence.FormatPageBates(batesNumber, pageIdx);
                    string pageImagePath = $"IMAGES\\{batesNumber}_{pageIdx:D3}.tif";
                    string docBreak = pageIdx == 1 ? "Y" : string.Empty;
                    string countCol = pageIdx == 1 ? pageCountStr : string.Empty;

                    if (reuseRecordBuffer)
                    {
                        reusableValues![0] = pageBates;
                        reusableValues[2] = pageImagePath;
                        reusableValues[3] = docBreak;
                        reusableValues[6] = countCol;
                        reusableRecord!.RecordId = pageBates;
                        yield return reusableRecord;
                    }
                    else
                    {
                        yield return MakeRecord(pageBates, volume, pageImagePath, docBreak, countCol);
                    }
                }
            }
            else
            {
                string imagePath = $"IMAGES\\{batesNumber}.tif";
                if (reuseRecordBuffer)
                {
                    reusableValues![0] = batesNumber;
                    reusableValues[2] = imagePath;
                    reusableValues[3] = "Y";
                    reusableValues[6] = "1";
                    reusableRecord!.RecordId = batesNumber;
                    yield return reusableRecord;
                }
                else
                {
                    yield return MakeRecord(batesNumber, volume, imagePath, "Y", "1");
                }
            }

            if (FamilyPlan.HasAttachment(this.request, i))
            {
                string childBates = $"{batesNumber}_A001";
                string childImagePath = $"IMAGES\\{childBates}.tif";
                if (reuseRecordBuffer)
                {
                    reusableValues![0] = childBates;
                    reusableValues[2] = childImagePath;
                    reusableValues[3] = "Y";
                    reusableValues[6] = "1";
                    reusableRecord!.RecordId = childBates;
                    yield return reusableRecord;
                }
                else
                {
                    yield return MakeRecord(childBates, volume, childImagePath, "Y", "1");
                }
            }
        }
    }

    private IEnumerable<LoadFileRecord> ComposeFromFiles(IReadOnlyList<FileData> processedFiles, bool isProductionSet)
    {
        foreach (var fileData in processedFiles)
        {
            var workItem = fileData.WorkItem;
            string baseBatesNumber = workItem.BatesNumberOverride
                ?? (this.batesSequence is not null
                    ? this.batesSequence.Format(workItem.Index - 1).ToString()
                    : $"DOC{workItem.Index:D8}");

            string volume = isProductionSet ? workItem.FolderName : "VOL001";
            // Planned image path wins when present (Source-Driven path modes break the
            // NATIVES-rooted derivation from FilePathInZip); legacy derivation otherwise.
            string baseImagePath = isProductionSet
                ? fileData.ImageRelPath?.Replace('/', '\\')
                    ?? workItem.FilePathInZip.Replace("NATIVES", "IMAGES", StringComparison.OrdinalIgnoreCase)
                        .Replace(
                            Path.GetExtension(workItem.FilePathInZip) ?? string.Empty,
                            ProductionSetPlanner.GetImageExtension(this.request, workItem.EffectiveFileType(this.request)),
                            StringComparison.Ordinal)
                        .Replace('/', '\\') // FilePathInZip uses '/' (ZIP spec); normalize on all platforms incl. Windows
                : $"IMAGES\\{baseBatesNumber}.tif";

            var recordType = workItem.EffectiveFileType(this.request);
            var recordIsTiff = string.Equals(recordType, "tiff", StringComparison.Ordinal);

            // Source-driven Loadfile-Only shells carry synthetic page counts; expand them like
            // the legacy loadfile-only path (random 1-10 pages), even without --tiff-pages.
            var expandPages = recordIsTiff
                && (this.request.Tiff.ShouldIncludePageCount(this.request.Output)
                    || (this.request.LoadfileOnly && this.request.SourceRecords is not null));
            int actualPages = expandPages ? Math.Max(1, fileData.PageCount) : 1;
            bool hasAttachment = this.request.Metadata.WithFamilies
                && string.Equals(recordType, "eml", StringComparison.Ordinal)
                && fileData.GetAttachmentMetadata().Count > 0;
            var attachments = hasAttachment ? fileData.GetAttachmentMetadata() : Array.Empty<FileAttachmentMetadata>();

            foreach (var entry in GeneratePageEntries(baseBatesNumber, baseImagePath, actualPages, this.pageSuffix))
            {
                yield return MakeRecord(entry.Bates, volume, entry.ImagePath, entry.DocBreak, entry.PageCountStr);
            }

            if (hasAttachment)
            {
                for (int attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
                {
                    string childBates = FamilyPlan.GetChildId(baseBatesNumber, attachmentIndex + 1);
                    string childVolume = attachments[attachmentIndex].VolumeName ?? volume;
                    var childImageExt = ProductionSetPlanner.GetImageExtension(this.request, Path.GetExtension(attachments[attachmentIndex].FileName));
                    string childImagePath = isProductionSet
                        ? Path.Combine("IMAGES", childVolume, $"{childBates}{childImageExt}").Replace('/', '\\')
                        : $"IMAGES\\{childBates}{childImageExt}";
                    yield return MakeRecord(childBates, childVolume, childImagePath, "Y", "1");
                }
            }
        }
    }

    private static IEnumerable<(string Bates, string ImagePath, string DocBreak, string PageCountStr)> GeneratePageEntries(
        string baseBates,
        string baseImagePath,
        int actualPages,
        bool pageSuffix)
    {
        if (actualPages > 1 || pageSuffix)
        {
            var ext = Path.GetExtension(baseImagePath) ?? string.Empty;
            var pathWithoutExt = baseImagePath[..^ext.Length];

            for (int pageIdx = 1; pageIdx <= actualPages; pageIdx++)
            {
                var pageBates = BatesSequence.FormatPageBates(baseBates, pageIdx);
                var pageImagePath = $"{pathWithoutExt}_{pageIdx:D3}{ext}";
                var docBreak = pageIdx == 1 ? "Y" : string.Empty;
                var pageCountStr = pageIdx == 1 ? actualPages.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;

                yield return (pageBates, pageImagePath, docBreak, pageCountStr);
            }
        }
        else
        {
            yield return (baseBates, baseImagePath, "Y", "1");
        }
    }
}
