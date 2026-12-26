using System.IO.Compression;

namespace Zipper;

/// <summary>
/// Generates Microsoft Office format Native Files (DOCX, XLSX).
/// Implements <see cref="IFileGenerator"/> directly for pipeline use.
/// Pre-computes minimal valid Office files at static init for O(1) generation.
/// </summary>
internal sealed class OfficeFileGenerator : IFileGenerator
{
    private static readonly DateTimeOffset FixedTimestamp = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Pre-computed minimal valid DOCX Native File.
    /// </summary>
    private static readonly Lazy<byte[]> PrecomputedDocx = new(CreateMinimalDocx);

    /// <summary>
    /// Pre-computed minimal valid XLSX spreadsheet.
    /// </summary>
    private static readonly Lazy<byte[]> PrecomputedXlsx = new(CreateMinimalXlsx);

    public OfficeFileGenerator(string fileType)
    {
        this.FileType = fileType;
    }

    public string FileType { get; }

    public bool IsPlaceholderBased => false;

    public bool UsesStaticPayload(FileGenerationRequest request) => true;

    public GeneratedFileContent Generate(FileWorkItem workItem, FileGenerationRequest request)
    {
        return new GeneratedFileContent
        {
            Content = GenerateContent(this.FileType, workItem),
        };
    }

    /// <summary>
    /// Returns a pre-computed minimal DOCX Native File.
    /// </summary>
    /// <param name="workItem">File work item containing index and metadata.</param>
    /// <returns>Byte array containing a valid DOCX Native File.</returns>
    public static byte[] GenerateDocx(FileWorkItem workItem)
    {
        return PrecomputedDocx.Value;
    }

    /// <summary>
    /// Returns a pre-computed minimal XLSX spreadsheet.
    /// </summary>
    /// <param name="workItem">File work item containing index and metadata.</param>
    /// <returns>Byte array containing a valid XLSX spreadsheet.</returns>
    public static byte[] GenerateXlsx(FileWorkItem workItem)
    {
        return PrecomputedXlsx.Value;
    }

    /// <summary>
    /// Generates Office format content based on the specified file type.
    /// </summary>
    /// <param name="fileType">The Office file type (docx or xlsx).</param>
    /// <param name="workItem">File work item containing index and metadata.</param>
    /// <returns>Byte array containing the generated Native File.</returns>
    /// <exception cref="System.ArgumentException">Thrown when file type is not a supported Office format.</exception>
    public static byte[] GenerateContent(string fileType, FileWorkItem workItem)
    {
        if (fileType.Equals("docx", System.StringComparison.OrdinalIgnoreCase))
        {
            return GenerateDocx(workItem);
        }

        if (fileType.Equals("xlsx", System.StringComparison.OrdinalIgnoreCase))
        {
            return GenerateXlsx(workItem);
        }

        if (fileType.Equals("pptx", System.StringComparison.OrdinalIgnoreCase))
        {
#pragma warning disable MA0025 // PPTX is an explicit stub; callers must use DOCX or XLSX
            throw new System.NotImplementedException("PPTX generation is not yet implemented. Please use DOCX or XLSX formats.");
#pragma warning restore MA0025
        }

        throw new System.ArgumentException($"Unsupported Office format: {fileType}");
    }

    /// <summary>
    /// For test use only. Determines if the specified file type is an Office format.
    /// </summary>
    /// <param name="fileType">The file type to check.</param>
    /// <returns>True if the file type is an Office format.</returns>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static bool IsOfficeFormat(string fileType)
    {
        return fileType.Equals("docx", System.StringComparison.OrdinalIgnoreCase) ||
               fileType.Equals("xlsx", System.StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Creates a minimal valid DOCX Native File once at static init.
    /// </summary>
    private static byte[] CreateMinimalDocx()
    {
        using var stream = new MemoryStream();

        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, false))
        {
            var contentTypesEntry = archive.CreateEntry("[Content_Types].xml");
            contentTypesEntry.LastWriteTime = FixedTimestamp;
            using (var contentTypesStream = contentTypesEntry.Open())
            {
                contentTypesStream.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-wordprocessingml.document.main+xml\"/></Types>"u8);
            }

            var relsEntry = archive.CreateEntry("_rels/.rels");
            relsEntry.LastWriteTime = FixedTimestamp;
            using (var relsStream = relsEntry.Open())
            {
                relsStream.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"/word/document.xml\"/></Relationships>"u8);
            }

            var documentEntry = archive.CreateEntry("word/document.xml");
            documentEntry.LastWriteTime = FixedTimestamp;
            using (var documentStream = documentEntry.Open())
            {
                documentStream.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>This is a sample document for eDiscovery testing.</w:t></w:r></w:p></w:body></w:document>"u8);
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Creates a minimal valid OOXML XLSX spreadsheet once on first demand without loading ClosedXML.
    /// </summary>
    private static byte[] CreateMinimalXlsx()
    {
        using var stream = new MemoryStream();

        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(
                archive,
                "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/sharedStrings.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/><Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/><Override PartName=\"/docProps/app.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.extended-properties+xml\"/></Types>"u8);

            WriteZipEntry(
                archive,
                "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/><Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties\" Target=\"docProps/app.xml\"/></Relationships>"u8);

            WriteZipEntry(
                archive,
                "xl/workbook.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"u8);

            WriteZipEntry(
                archive,
                "xl/_rels/workbook.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings\" Target=\"sharedStrings.xml\"/><Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>"u8);

            WriteZipEntry(
                archive,
                "xl/worksheets/sheet1.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c><c r=\"C1\" t=\"s\"><v>2</v></c></row><row r=\"2\"><c r=\"A2\" t=\"s\"><v>3</v></c><c r=\"B2\" t=\"s\"><v>4</v></c><c r=\"C2\" t=\"s\"><v>5</v></c></row></sheetData></worksheet>"u8);

            WriteZipEntry(
                archive,
                "xl/sharedStrings.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" count=\"6\" uniqueCount=\"6\"><si><t>Control Number</t></si><si><t>Date</t></si><si><t>Description</t></si><si><t>DOC00000001</t></si><si><t>Sample Date</t></si><si><t>Sample document for eDiscovery testing</t></si></sst>"u8);

            WriteZipEntry(
                archive,
                "xl/styles.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><fonts count=\"1\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts><fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills><borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/></cellXfs></styleSheet>"u8);

            WriteZipEntry(
                archive,
                "docProps/core.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:dcterms=\"http://purl.org/dc/terms/\" xmlns:dcmitype=\"http://purl.org/dc/dcmitype/\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><dc:creator>Zipper</dc:creator><cp:lastModifiedBy>Zipper</cp:lastModifiedBy><dcterms:created xsi:type=\"dcterms:W3CDTF\">2024-01-01T00:00:00Z</dcterms:created><dcterms:modified xsi:type=\"dcterms:W3CDTF\">2024-01-01T00:00:00Z</dcterms:modified></cp:coreProperties>"u8);

            WriteZipEntry(
                archive,
                "docProps/app.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\"><Application>Zipper</Application></Properties>"u8);
        }

        return stream.ToArray();
    }

    private static void WriteZipEntry(ZipArchive archive, string entryName, ReadOnlySpan<byte> utf8Content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = FixedTimestamp;
        using var entryStream = entry.Open();
        entryStream.Write(utf8Content);
    }
}
