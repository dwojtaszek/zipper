using System.Text;
using System.Xml;
using System.Xml.Linq;
using Zipper.Utils;

namespace Zipper.LoadFiles;

/// <summary>
/// Writes XML format load files - structured markup format.
/// </summary>
internal sealed class XmlLoadFileWriter : ILoadFileWriter
{
    private const string TagElement = "Tag";

    public string FormatName => "XML";

    public string FileExtension => ".xml";

    public async Task WriteAsync(
        Stream stream,
        FileGenerationRequest request,
        System.Collections.Generic.IReadOnlyList<FileData> processedFiles,
        ChaosEngine? chaosEngine = null,
        CancellationToken cancellationToken = default)
    {
        if (chaosEngine is not null)
        {
            // EDRM-XML is a document tree, so structural anomalies are applied to the rendered
            // document string inside this carve-out writer instead of the line-based emitter.
            await using var buffered = new MemoryStream();
            await WriteDocumentAsync(buffered, request, processedFiles, cancellationToken).ConfigureAwait(false);
            string xml = Encoding.UTF8.GetString(buffered.GetBuffer(), 0, checked((int)buffered.Length));
            string chaosXml = chaosEngine.ApplyXmlChaos(xml);
            int maxBytes = Encoding.UTF8.GetMaxByteCount(chaosXml.Length);
            byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                int byteCount = Encoding.UTF8.GetBytes(chaosXml.AsSpan(), rented);
                await stream.WriteAsync(rented.AsMemory(0, byteCount), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                throw new InvalidOperationException($"Failed to write XML load file: {ex.Message}", ex);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }

            return;
        }

        await WriteDocumentAsync(stream, request, processedFiles, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteDocumentAsync(
        Stream stream,
        FileGenerationRequest request,
        System.Collections.Generic.IReadOnlyList<FileData> processedFiles,
        CancellationToken cancellationToken)
    {
        var settings = new XmlWriterSettings
        {
            Async = true,
            Indent = true,

            // Intentionally UTF-8: EDRM XML schema requires UTF-8 per the XML declaration.
            Encoding = Encoding.UTF8,
            CloseOutput = false,
        };
        if (request.LoadfileOnly)
        {
            // Loadfile-Only Mode honours --eol so Line Ending validation matches the request.
            settings.NewLineChars = LoadFileEmitter.GetEolString(request.Delimiters?.EndOfLine!);
        }

        var writer = System.Xml.XmlWriter.Create(stream, settings);
        try
        {
            await using (writer.ConfigureAwait(false))
            {
                // Match the original XDeclaration("1.0", "UTF-8", "yes")
                await writer.WriteStartDocumentAsync(standalone: true);
                await writer.WriteStartElementAsync(null, "Root", null);
                await writer.WriteAttributeStringAsync(null, "DataInterchangeType", null, "Export");
                await writer.WriteAttributeStringAsync(null, "MajorVersion", null, "1");
                await writer.WriteAttributeStringAsync(null, "MinorVersion", null, "2");

                await writer.WriteStartElementAsync(null, "Batch", null);

#pragma warning disable S2245
                var random = request.Metadata.Seed.HasValue ? new Random(request.Metadata.Seed.Value) : Random.Shared;
#pragma warning restore S2245
                var now = request.Metadata.Seed.HasValue ? new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) : DateTime.UtcNow;
                var batesSequence = request.Bates != null ? BatesSequence.FromConfig(request.Bates) : null;

                var relationships = new List<(string ParentId, string ChildId)>();

                foreach (var fileData in processedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var attachments = request.Metadata.WithFamilies
                        && string.Equals(fileData.WorkItem.EffectiveFileType(request), "eml", StringComparison.Ordinal)
                        ? fileData.GetAttachmentMetadata()
                        : Array.Empty<FileAttachmentMetadata>();
                    bool hasAttachment = attachments.Count > 0;
                    string parentId = fileData.WorkItem.BatesNumberOverride
                        ?? (batesSequence is not null
                            ? batesSequence.Format(fileData.WorkItem.Index - 1).ToString()
                            : fileData.WorkItem.ControlNumberOverride ?? $"DOC{fileData.WorkItem.Index:D8}");
                    string lastChildId = hasAttachment
                        ? FamilyPlan.GetChildId(parentId, attachments.Count)
                        : parentId;

                    var meta = request.Metadata.ShouldIncludeMetadataColumns(request.Output) ? SyntheticRowValues.Metadata(fileData.WorkItem, fileData, random, now) : default;
                    var eml = request.Metadata.ShouldIncludeEmlColumns(request.Output) ? SyntheticRowValues.Eml(fileData.WorkItem, fileData, random, now) : default;

                    var parentElement = CreateDocumentElement(
                        fileData.WorkItem,
                        fileData,
                        request,
                        batesSequence,
                        isChild: false,
                        parentId: parentId,
                        childId: lastChildId,
                        familyEndId: lastChildId,
                        attachmentNumber: 0,
                        parentDocId: string.Empty,
                        actualAttachment: null,
                        meta,
                        eml);
                    await parentElement.WriteToAsync(writer, cancellationToken).ConfigureAwait(false);

                    if (hasAttachment)
                    {
                        var payloads = fileData.GetAttachmentPayloads();
                        var attachmentNames = attachments.Select(a => a.FileName).ToList();
                        for (int attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
                        {
                            bool isDuplicate = FamilyPlan.IsDuplicateAttachmentName(attachmentNames, attachmentIndex);
                            var attachment = attachments[attachmentIndex];
                            string childId = FamilyPlan.GetChildId(parentId, attachmentIndex + 1);
                            var childAttachment = (
                                attachment.FileName,
                                attachmentIndex < payloads.Count ? payloads[attachmentIndex].content : Array.Empty<byte>());
                            var childFileData = fileData with
                            {
                                Attachment = childAttachment,
                                AttachmentLength = attachment.Length,
                                AttachmentMetadata = [attachment],
                                Hashes = attachment.Hashes,
                            };
                            relationships.Add((parentId, childId));

                            var childElement = CreateDocumentElement(
                                fileData.WorkItem,
                                childFileData,
                                request,
                                batesSequence,
                                isChild: true,
                                parentId: parentId,
                                childId: childId,
                                familyEndId: lastChildId,
                                attachmentNumber: attachmentIndex + 1,
                                parentDocId: parentId,
                                actualAttachment: childAttachment,
                                meta: meta,
                                eml: eml,
                                isDuplicate: isDuplicate);
                            await childElement.WriteToAsync(writer, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                if (relationships.Count > 0)
                {
                    await writer.WriteStartElementAsync(null, "Relationships", null).ConfigureAwait(false);
                    foreach (var rel in relationships)
                    {
                        await writer.WriteStartElementAsync(null, "Relationship", null).ConfigureAwait(false);
                        await writer.WriteAttributeStringAsync(null, "Type", null, "Attachment").ConfigureAwait(false);
                        await writer.WriteAttributeStringAsync(null, "ParentDocID", null, rel.ParentId).ConfigureAwait(false);
                        await writer.WriteAttributeStringAsync(null, "ChildDocID", null, rel.ChildId).ConfigureAwait(false);
                        await writer.WriteEndElementAsync().ConfigureAwait(false); // </Relationship>
                    }
                    await writer.WriteEndElementAsync().ConfigureAwait(false); // </Relationships>
                }

                await writer.WriteEndElementAsync().ConfigureAwait(false); // </Batch>
                await writer.WriteEndElementAsync().ConfigureAwait(false); // </Root>
                await writer.WriteEndDocumentAsync().ConfigureAwait(false);

                await writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // Expected failures (I/O and XmlWriter state errors, including
            // ObjectDisposedException, from writes or final disposal) get load-file
            // context. Anything else — including OperationCanceledException —
            // propagates unwrapped.
            throw new InvalidOperationException(
                $"Failed to write XML load file: {ex.Message}", ex);
        }
    }

    private static void AddTag(XElement parent, string name, object? value, string? namingConvention)
    {
        parent.Add(new XElement(TagElement,
            new XAttribute("TagName", NamingConventionHelper.ApplyConvention(name, namingConvention)),
            new XAttribute("TagValue", value ?? string.Empty)));
    }

    private static XElement CreateDocumentElement(
        FileWorkItem workItem,
        FileData fileData,
        FileGenerationRequest request,
        BatesSequence? batesSequence,
        bool isChild,
        string parentId,
        string childId,
        string familyEndId,
        int attachmentNumber,
        string parentDocId,
        (string filename, byte[] content)? actualAttachment,
        (string Custodian, string DateSent, string Author, string FileSize) meta,
        (string To, string From, string Cc, string Subject, string SentDate, string Attachment) eml,
        bool isDuplicate = false)
    {
        var namingConvention = request.Metadata.ColumnProfile?.FieldNamingConvention;
        var docElement = new XElement("Document", new XAttribute("DocID", isChild ? childId : parentId));

        var filesElement = new XElement("Files");

        if (isChild)
        {
            var attach = actualAttachment!.Value;
            var sanitizedFilename = FamilyPlan.SanitizeAttachmentFilename(attach.filename);
            var childNativePath = request.Production.ProductionSet
                ? Path.Combine(
                    Path.GetDirectoryName(workItem.FilePathInZip) ?? string.Empty,
                    $"{childId}{Path.GetExtension(sanitizedFilename)}").Replace('\\', '/')
                : FamilyPlan.GetAttachmentPath(workItem, attach.filename, attachmentNumber, isDuplicate).Replace('\\', '/');
            var childTextPath = request.Production.ProductionSet
                ? Path.Combine(
                    (Path.GetDirectoryName(workItem.FilePathInZip) ?? string.Empty).Replace("NATIVES", "TEXT", StringComparison.OrdinalIgnoreCase),
                    $"{childId}.txt").Replace('\\', '/')
                : FamilyPlan.GetAttachmentTextPath(workItem, attach.filename, attachmentNumber).Replace('\\', '/');

            // Resolve child hashes
            string childHash = string.Empty;
            var childHashes = new Dictionary<Config.HashAlgorithm, string>();
            if (request.Hash.IsEnabled)
            {
                Random? childRng = null;
                if (request.Hash.Mode == Config.HashMode.Simulated)
                {
                    childRng = Config.HashUtility.CreateSeededRandom(
                        request, workItem.Index + 1_000_000L + ((attachmentNumber - 1) * 1_000_000_000L));
                }

                if (request.Hash.Mode == Config.HashMode.Actual)
                {
                    foreach (var algo in request.Hash.Algorithms)
                    {
                        childHashes[algo] = ResolveAttachmentHash(fileData, attach, algo);
                    }
                }
                else // Simulated
                {
                    foreach (var algo in request.Hash.Algorithms)
                    {
                        childHashes[algo] = fileData.Hashes is not null
                            && fileData.Hashes.TryGetValue(algo, out var hash)
                            ? hash
                            : Config.HashUtility.GenerateSimulatedHash(algo, childRng!);
                    }
                }
                childHash = childHashes.TryGetValue(Config.HashAlgorithm.MD5, out var md5)
                    ? md5
                    : (childHashes.Values.FirstOrDefault() ?? string.Empty);
            }
            else
            {
                childHash = ResolveAttachmentHash(fileData, attach, Config.HashAlgorithm.MD5);
            }

            var childNativeExternalFile = new XElement(
                "ExternalFile",
                new XAttribute("FilePath", childNativePath),
                new XAttribute("FileName", sanitizedFilename),
                new XAttribute("FileSize", fileData.AttachmentLength),
                new XAttribute("Hash", childHash));

            if (request.Hash.IsEnabled)
            {
                foreach (var kvp in childHashes)
                {
                    if (kvp.Key == Config.HashAlgorithm.MD5)
                        continue;

                    var attrName = kvp.Key switch
                    {
                        Config.HashAlgorithm.SHA1 => "Sha1Hash",
                        Config.HashAlgorithm.SHA256 => "Sha256Hash",
                        _ => null,
                    };
                    if (attrName is not null)
                    {
                        childNativeExternalFile.Add(new XAttribute(attrName, kvp.Value));
                    }
                }
            }

            var nativeFile = new XElement("File", new XAttribute("FileType", "Native"), childNativeExternalFile);
            filesElement.Add(nativeFile);

            if (request.Output.WithText)
            {
#pragma warning disable S4790
                var childTextHash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(PlaceholderFiles.ExtractedText)).ToLowerInvariant();
#pragma warning restore S4790

                var textFile = new XElement(
                    "File",
                    new XAttribute("FileType", "Text"),
                    new XElement(
                        "ExternalFile",
                        new XAttribute("FilePath", childTextPath),
                        new XAttribute("FileName", Path.GetFileName(childTextPath)),
                        new XAttribute("FileSize", PlaceholderFiles.ExtractedText.Length),
                        new XAttribute("Hash", childTextHash)));
                filesElement.Add(textFile);
            }
        }
        else
        {
            var nativeExternalFile = new XElement(
                "ExternalFile",
                new XAttribute("FilePath", workItem.FilePathInZip),
                new XAttribute("FileName", workItem.FileName),
                new XAttribute("FileSize", fileData.DataLength),
                new XAttribute("Hash", fileData.Hash));

            if (fileData.Hashes is not null)
            {
                foreach (var kvp in fileData.Hashes)
                {
                    if (kvp.Key == Config.HashAlgorithm.MD5)
                        continue;

                    var attrName = kvp.Key switch
                    {
                        Config.HashAlgorithm.SHA1 => "Sha1Hash",
                        Config.HashAlgorithm.SHA256 => "Sha256Hash",
                        _ => null,
                    };

                    if (attrName is not null)
                    {
                        nativeExternalFile.Add(new XAttribute(attrName, kvp.Value));
                    }
                }
            }

            var nativeFile = new XElement("File", new XAttribute("FileType", "Native"), nativeExternalFile);
            filesElement.Add(nativeFile);

            if (request.Output.WithText)
            {
                var recordIsEml = string.Equals(workItem.EffectiveFileType(request), "eml", StringComparison.Ordinal);
#pragma warning disable S4790
                var textHash = recordIsEml
                    ? Convert.ToHexString(System.Security.Cryptography.MD5.HashData(PlaceholderFiles.EmlExtractedText)).ToLowerInvariant()
                    : Convert.ToHexString(System.Security.Cryptography.MD5.HashData(PlaceholderFiles.ExtractedText)).ToLowerInvariant();
#pragma warning restore S4790

                var textFileSize = recordIsEml
                    ? PlaceholderFiles.EmlExtractedText.Length
                    : PlaceholderFiles.ExtractedText.Length;

                var textFile = new XElement(
                    "File",
                    new XAttribute("FileType", "Text"),
                    new XElement(
                        "ExternalFile",
                        new XAttribute("FilePath", GenerateTextPath(request, workItem)),
                        new XAttribute("FileName", System.IO.Path.GetFileName(GenerateTextPath(request, workItem))),
                        new XAttribute("FileSize", textFileSize),
                        new XAttribute("Hash", textHash)));
                filesElement.Add(textFile);
            }
        }

        docElement.Add(filesElement);

        var tagsElement = new XElement("Tags");

        if (request.Metadata.ShouldIncludeMetadataColumns(request.Output))
        {
            AddTag(tagsElement, "Custodian", meta.Custodian, namingConvention);
            AddTag(tagsElement, "DateSent", isChild ? string.Empty : meta.DateSent, namingConvention);
            AddTag(tagsElement, "Author", isChild ? string.Empty : meta.Author, namingConvention);
            AddTag(tagsElement, "FileSize", isChild ? fileData.AttachmentLength.ToString(System.Globalization.CultureInfo.InvariantCulture) : meta.FileSize, namingConvention);
        }

        if (request.Metadata.ShouldIncludeCompressionColumn(request.Output))
        {
            AddTag(tagsElement, "CompressionMethod", SyntheticRowValues.CompressionMethod(request), namingConvention);
        }

        if (request.Metadata.ShouldIncludeEmlColumns(request.Output))
        {
            // In a File Type mix, Email Metadata appears only on Email records.
            var emlValues = !isChild && string.Equals(workItem.EffectiveFileType(request), "eml", StringComparison.Ordinal);
            AddTag(tagsElement, "To", emlValues ? eml.To : string.Empty, namingConvention);
            AddTag(tagsElement, "From", emlValues ? eml.From : string.Empty, namingConvention);
            AddTag(tagsElement, "CC", emlValues ? eml.Cc : string.Empty, namingConvention);
            AddTag(tagsElement, "Subject", emlValues ? eml.Subject : string.Empty, namingConvention);
            AddTag(tagsElement, "SentDate", emlValues ? eml.SentDate : string.Empty, namingConvention);
            AddTag(tagsElement, "Attachment", emlValues ? eml.Attachment : string.Empty, namingConvention);
        }

        if (request.Bates != null)
        {
            AddTag(tagsElement, "BatesNumber", isChild ? childId : GenerateBatesNumber(batesSequence!, workItem), namingConvention);
        }

        if (request.Tiff.ShouldIncludePageCount(request.Output))
        {
            // In a File Type mix, Page Count appears only on TIFF records.
            var recordIsTiff = string.Equals(workItem.EffectiveFileType(request), "tiff", StringComparison.Ordinal);
            var pageCount = string.Empty;
            if (isChild)
            {
                pageCount = "1";
            }
            else if (recordIsTiff)
            {
                pageCount = fileData.PageCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            AddTag(tagsElement, "PageCount", pageCount, namingConvention);
        }

        if (request.Output.WithText)
        {
            var textPath = isChild
                ? FamilyPlan.GetAttachmentTextPath(workItem, actualAttachment!.Value.filename, attachmentNumber)
                : GenerateTextPath(request, workItem);
            AddTag(tagsElement, "ExtractedTextPath", textPath, namingConvention);
        }

        if (request.Metadata.WithFamilies)
        {
            AddTag(tagsElement, "BEGATTACH", parentId, namingConvention);
            AddTag(tagsElement, "ENDATTACH", familyEndId, namingConvention);
            AddTag(tagsElement, "PARENTDOCID", parentDocId, namingConvention);
        }

        if (tagsElement.HasElements)
        {
            docElement.Add(tagsElement);
        }

        return docElement;
    }

    private static string ResolveAttachmentHash(
        FileData fileData,
        (string filename, byte[] content) attachment,
        Config.HashAlgorithm algorithm)
    {
        if (fileData.Hashes is not null && fileData.Hashes.TryGetValue(algorithm, out var hash))
        {
            return hash;
        }

        if (attachment.content.Length == 0 && fileData.AttachmentLength > 0)
        {
            throw new InvalidOperationException(
                $"Cannot compute the {algorithm} hash for Attachment '{attachment.filename}' after its payload was spooled.");
        }

        return Config.HashUtility.ComputeHashHex(attachment.content, algorithm);
    }

    private static string GenerateTextPath(FileGenerationRequest request, FileWorkItem workItem)
        => TextPathHelper.GetTextPath(workItem.FilePathInZip);

    private static string GenerateBatesNumber(BatesSequence batesSequence, FileWorkItem workItem)
        => workItem.BatesNumberOverride ?? batesSequence.Format(workItem.Index - 1).ToString();

}
