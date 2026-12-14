using System.Xml.Linq;
using System.Xml.Schema;
using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;

namespace Zipper.Tests;

public class XmlLoadFileWriterTests : TempDirectoryTestBase
{
    [Fact]
    public async Task WriteAsync_StandardMode_PreservesXmlWriterDefaultLineEndings()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Delimiters = new DelimiterConfig { EndOfLine = "CR" },
            Metadata = new MetadataConfig { WithMetadata = false }
        };
        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();

        await writer.WriteAsync(stream, request, this.CreateTestFileData());

        string content = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        string expectedLineEnding = new System.Xml.XmlWriterSettings().NewLineChars;
        Assert.Contains(expectedLineEnding, content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_LoadfileOnly_UsesConfiguredEndOfLine()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Delimiters = new DelimiterConfig { EndOfLine = "LF" },
            Metadata = new MetadataConfig { WithMetadata = false },
            LoadfileOnly = true
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = 1,
                    FolderNumber = 1,
                    FileName = "doc1.pdf",
                    FilePathInZip = "folder/doc1.pdf"
                },
                DataLength = 500,
                Hash = "abcdef"
            }
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        string content = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\n", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_LoadfileOnly_UsesConfiguredCarriageReturnEndOfLine()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Delimiters = new DelimiterConfig { EndOfLine = "CR" },
            Metadata = new MetadataConfig { WithMetadata = false },
            LoadfileOnly = true
        };
        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, this.CreateTestFileData());

        string content = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\r", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_XmlLoadFileWriter_ProducesValidXmlOutput()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = false }
        };

        var files = new List<FileData>
            {
                new FileData
                {
                    WorkItem = new FileWorkItem
                    {
                        Index = 1,
                        FolderNumber = 1,
                        FileName = "doc1.pdf",
                        FilePathInZip = "folder/doc1.pdf"
                    },
                    DataLength = 500,
                    Hash = "abcdef"
                }
            };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        stream.Position = 0;
        var doc = XDocument.Load(stream);
        var root = doc.Root;
        Assert.NotNull(root);
        Assert.Equal("Root", root.Name.LocalName);
        Assert.Equal("Export", root.Attribute("DataInterchangeType")?.Value);

        var document = root.Element("Batch")?.Element("Document");
        Assert.NotNull(document);
        Assert.Equal("DOC00000001", document.Attribute("DocID")?.Value);
        Assert.Null(root.Element("Batch")?.Element("Relationships"));

        var nativeFile = document.Element("Files")?.Element("File")?.Element("ExternalFile");
        Assert.NotNull(nativeFile);
        Assert.Equal("folder/doc1.pdf", nativeFile.Attribute("FilePath")?.Value);
        Assert.Equal("doc1.pdf", nativeFile.Attribute("FileName")?.Value);
        Assert.Equal("500", nativeFile.Attribute("FileSize")?.Value);
        Assert.Equal("abcdef", nativeFile.Attribute("Hash")?.Value);
    }

    [Fact]
    public async Task XmlLoadFileWriter_ShouldWriteValidXml()
    {
        var request = this.CreateTestRequest();
        request.Output = request.Output with { WithText = true };
        var fileData = this.CreateTestFileData();
        var writer = LoadFileWriterFactory.CreateWriter(LoadFileFormat.EdrmXml);
        var outputPath = Path.Combine(this.TempDir, "test.xml");

        await using (var stream = File.OpenWrite(outputPath))
        {
            await writer.WriteAsync(stream, request, fileData);
        }

        var content = await File.ReadAllTextAsync(outputPath);

        Assert.Contains("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>", content.ToLowerInvariant(), StringComparison.Ordinal);
        Assert.Contains("<Root DataInterchangeType=\"Export\" MajorVersion=\"1\" MinorVersion=\"2\">", content, StringComparison.Ordinal);
        Assert.Contains("<Batch>", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<Documents>", content, StringComparison.Ordinal);
        Assert.DoesNotContain("</Documents>", content, StringComparison.Ordinal);
        Assert.Contains("<Document DocID=\"DOC00000001\">", content, StringComparison.Ordinal);
        Assert.Contains("<Files>", content, StringComparison.Ordinal);
        Assert.Contains("<File FileType=\"Native\">", content, StringComparison.Ordinal);
        Assert.Contains("<ExternalFile FilePath=\"folder_001/file_00000001.pdf\" FileName=\"file_00000001.pdf\" FileSize=\"14\" Hash=\"", content, StringComparison.Ordinal);
        Assert.Contains("<File FileType=\"Text\">", content, StringComparison.Ordinal);
        Assert.Contains("<ExternalFile FilePath=\"folder_001/file_00000001.txt\" FileName=\"file_00000001.txt\" FileSize=\"41\" Hash=\"", content, StringComparison.Ordinal);
        Assert.Contains("<Tags>", content, StringComparison.Ordinal);
        Assert.Contains("<Tag TagName=\"Custodian\" TagValue=\"Custodian 1\" />", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<Fields>", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<Field ", content, StringComparison.Ordinal);
        Assert.Contains("</Document>", content, StringComparison.Ordinal);
        Assert.Contains("</Batch>", content, StringComparison.Ordinal);
        Assert.Contains("</Root>", content, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteAsync_WithMetadataFlag_TogglesCompressionMethodTag(bool withMetadata)
    {
        var request = this.CreateTestRequest();
        request.Metadata = request.Metadata with { WithMetadata = withMetadata };
        var fileData = this.CreateTestFileData(1);
        var writer = LoadFileWriterFactory.CreateWriter(LoadFileFormat.EdrmXml);
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, fileData);

        stream.Position = 0;
        var content = await new StreamReader(stream).ReadToEndAsync();

        if (withMetadata)
        {
            Assert.Contains("<Tag TagName=\"CompressionMethod\" TagValue=\"Deflate\" />", content, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("CompressionMethod", content, StringComparison.Ordinal);
        }
    }

    [Fact]
#pragma warning disable S4426 // Weak cryptographic algorithms are tested for correctness
    public async Task WriteAsync_WithHashModeActual_WritesAlgorithmSpecificHashAttributes()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = false },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5, Config.HashAlgorithm.SHA1, Config.HashAlgorithm.SHA256 },
            },
        };

        var contentBytes = "test content"u8.ToArray();
#pragma warning disable S4426 // Weak cryptographic algorithms are tested for correctness
#pragma warning disable CA5350 // Weak cryptographic algorithm is used for e-discovery compat
        var sha1Hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(contentBytes)).ToLowerInvariant();
#pragma warning restore CA5350
#pragma warning restore S4426
        var sha256Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contentBytes)).ToLowerInvariant();

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = 1,
                    FolderNumber = 1,
                    FileName = "doc1.pdf",
                    FilePathInZip = "folder/doc1.pdf"
                },
                Data = contentBytes,
                DataLength = contentBytes.Length,
                Hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(contentBytes)).ToLowerInvariant(),
                Hashes = new Dictionary<Config.HashAlgorithm, string>
                {
                    [Config.HashAlgorithm.MD5] = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(contentBytes)).ToLowerInvariant(),
                    [Config.HashAlgorithm.SHA1] = sha1Hash,
                    [Config.HashAlgorithm.SHA256] = sha256Hash,
                },
            }
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        stream.Position = 0;
        var doc = XDocument.Load(stream);
        var nativeFile = doc.Root!.Element("Batch")!.Element("Document")!.Element("Files")!.Element("File")!.Element("ExternalFile");
        Assert.NotNull(nativeFile);

        Assert.Equal(sha1Hash, nativeFile.Attribute("Sha1Hash")?.Value);
        Assert.Equal(sha256Hash, nativeFile.Attribute("Sha256Hash")?.Value);
    }

    [Fact]
    public async Task WriteAsync_WithHashModeMD5Only_DoesNotWriteExtraHashAttributes()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = false },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 },
            },
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = 1,
                    FolderNumber = 1,
                    FileName = "doc1.pdf",
                    FilePathInZip = "folder/doc1.pdf"
                },
                DataLength = 500,
                Hash = "abcdef1234567890",
                Hashes = new Dictionary<Config.HashAlgorithm, string>
                {
                    [Config.HashAlgorithm.MD5] = "abcdef1234567890",
                },
            }
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        stream.Position = 0;
        var doc = XDocument.Load(stream);
        var nativeFile = doc.Root!.Element("Batch")!.Element("Document")!.Element("Files")!.Element("File")!.Element("ExternalFile");
        Assert.NotNull(nativeFile);

        Assert.Null(nativeFile.Attribute("Sha1Hash"));
        Assert.Null(nativeFile.Attribute("Sha256Hash"));
    }

    [Fact]
    public async Task XmlLoadFileWriter_WhenOperationCanceledException_Rethrows()
    {
        var request = this.CreateTestRequest();
        var fileData = this.CreateTestFileData();
        var writer = new XmlLoadFileWriter();
        using var stream = new ThrowingStream(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            writer.WriteAsync(stream, request, fileData));
    }

    [Fact]
    public async Task WriteAsync_WhenStreamThrowsIOException_WrapsWithContext()
    {
        var request = this.CreateTestRequest();
        var fileData = this.CreateTestFileData();
        var writer = new XmlLoadFileWriter();
        using var stream = new ThrowingStream(new IOException("simulated disk failure"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.WriteAsync(stream, request, fileData));

        Assert.Contains("Failed to write XML load file", ex.Message, StringComparison.Ordinal);
        Assert.IsType<IOException>(ex.InnerException);
    }

    [Fact]
    public async Task WriteAsync_WithChaosAndStreamThrowsIOException_WrapsWithContext()
    {
        var request = this.CreateTestRequest();
        var fileData = this.CreateTestFileData();
        var chaosEngine = new ChaosEngine(3, "1", "xml-bad-entity", LoadFileFormat.EdrmXml, "|", "\"", "\r\n", 42);
        var writer = new XmlLoadFileWriter();
        using var stream = new ThrowingStream(new IOException("simulated disk failure"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.WriteAsync(stream, request, fileData, chaosEngine));

        Assert.Contains("Failed to write XML load file", ex.Message, StringComparison.Ordinal);
        Assert.IsType<IOException>(ex.InnerException);
    }

    [Fact]
    public async Task WriteAsync_WithChaosEngine_WritesMutatedXmlPayload()
    {
        var request = this.CreateTestRequest();
        var fileData = this.CreateTestFileData();
        var chaosEngine = new ChaosEngine(1, "1", "xml-bad-entity", LoadFileFormat.EdrmXml, "|", "\"", "\r\n", 42);
        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();

        await writer.WriteAsync(stream, request, fileData, chaosEngine);

        string content = System.Text.Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("<Root", content, StringComparison.Ordinal);
        Assert.Equal(1, content.AsSpan().Count("<Root".AsSpan()));
        Assert.True(stream.Length > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_WithCanceledToken_ThrowsOperationCanceledException(bool withChaos)
    {
        var request = this.CreateTestRequest();
        var fileData = this.CreateTestFileData();
        var chaosEngine = withChaos
            ? new ChaosEngine(1, "1", "xml-bad-entity", LoadFileFormat.EdrmXml, "|", "\"", "\r\n", 42)
            : null;
        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            writer.WriteAsync(stream, request, fileData, chaosEngine, cts.Token));
    }

    [Fact]
    public async Task WriteAsync_WhenUnexpectedException_PropagatesUnwrapped()
    {
        var request = this.CreateTestRequest();
        var fileData = this.CreateTestFileData();
        var writer = new XmlLoadFileWriter();
        using var stream = new ThrowingStream(new FormatException("simulated unexpected failure"));

        var ex = await Assert.ThrowsAsync<FormatException>(() =>
            writer.WriteAsync(stream, request, fileData));

        Assert.Equal("simulated unexpected failure", ex.Message);
    }

    private sealed class ThrowingStream : Stream
    {
        private readonly Exception exception;

        public ThrowingStream(Exception exception)
        {
            this.exception = exception;
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => 0;

        public override long Position
        {
            get => 0;
            set { }
        }

        public override void Flush()
        {
            throw this.exception;
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            throw this.exception;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            return 0;
        }

        public override void SetLength(long value)
        {
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw this.exception;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            throw this.exception;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            throw this.exception;
        }
    }

    [Fact]
    public async Task XmlLoadFileWriter_WithFamilies_ProducesParentChildDocumentsAndRelationships()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "eml", WithText = true },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithFamilies = true, Seed = 42 }
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = 1,
                    FolderNumber = 1,
                    FolderName = "folder",
                    FileName = "doc1.eml",
                    FilePathInZip = "folder/doc1.eml"
                },
                Attachment = ("attachment.pdf", new byte[] { 1, 2, 3 }),
                AttachmentPayloads =
                [
                    ("attachment.pdf", new byte[] { 1, 2, 3 }),
                    ("attachment.jpg", new byte[] { 4, 5, 6, 7 }),
                ],
                AttachmentMetadata =
                [
                    new FileAttachmentMetadata("attachment.pdf", 3),
                    new FileAttachmentMetadata("attachment.jpg", 4),
                ],
                DataLength = 100
            }
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        stream.Position = 0;
        var doc = XDocument.Load(stream);
        var root = doc.Root;
        Assert.NotNull(root);

        var documents = root.Element("Batch")?.Elements("Document").ToList();
        Assert.NotNull(documents);
        Assert.Equal(3, documents.Count);

        var parentDoc = documents[0];
        Assert.Equal("DOC00000001", parentDoc.Attribute("DocID")?.Value);

        var childDoc = documents[1];
        Assert.Equal("DOC00000001_A001", childDoc.Attribute("DocID")?.Value);
        var secondChildDoc = documents[2];
        Assert.Equal("DOC00000001_A002", secondChildDoc.Attribute("DocID")?.Value);

        // Check tags for parent and child
        var parentTags = parentDoc.Element("Tags")?.Elements("Tag").ToDictionary(t => t.Attribute("TagName")?.Value ?? "", t => t.Attribute("TagValue")?.Value ?? "");
        Assert.NotNull(parentTags);
        Assert.Equal("DOC00000001", parentTags["BEGATTACH"]);
        Assert.Equal("DOC00000001_A002", parentTags["ENDATTACH"]);
        Assert.Equal("", parentTags["PARENTDOCID"]);

        var childTags = childDoc.Element("Tags")?.Elements("Tag").ToDictionary(t => t.Attribute("TagName")?.Value ?? "", t => t.Attribute("TagValue")?.Value ?? "");
        Assert.NotNull(childTags);
        Assert.Equal("DOC00000001", childTags["BEGATTACH"]);
        Assert.Equal("DOC00000001_A002", childTags["ENDATTACH"]);
        Assert.Equal("DOC00000001", childTags["PARENTDOCID"]);

        var secondChildTags = secondChildDoc.Element("Tags")?.Elements("Tag").ToDictionary(t => t.Attribute("TagName")?.Value ?? "", t => t.Attribute("TagValue")?.Value ?? "");
        Assert.NotNull(secondChildTags);
        Assert.Equal("DOC00000001", secondChildTags["BEGATTACH"]);
        Assert.Equal("DOC00000001_A002", secondChildTags["ENDATTACH"]);
        Assert.Equal("DOC00000001", secondChildTags["PARENTDOCID"]);
        Assert.Equal("folder/1_attachment.txt", childTags["ExtractedTextPath"]);
        Assert.Equal("folder/1_attachment_A002.txt", secondChildTags["ExtractedTextPath"]);

        static string NativePath(XElement document) =>
            document.Element("Files")!.Elements("File").Single(f => f.Attribute("FileType")?.Value == "Native")
                .Element("ExternalFile")!.Attribute("FilePath")!.Value;
        static string TextPath(XElement document) =>
            document.Element("Files")!.Elements("File").Single(f => f.Attribute("FileType")?.Value == "Text")
                .Element("ExternalFile")!.Attribute("FilePath")!.Value;

        Assert.Equal("folder/1_attachment.pdf", NativePath(childDoc));
        Assert.Equal("folder/1_attachment.jpg", NativePath(secondChildDoc));
        Assert.Equal("folder/1_attachment.txt", TextPath(childDoc));
        Assert.Equal("folder/1_attachment_A002.txt", TextPath(secondChildDoc));

        // Check Relationships section
        var relationships = root.Element("Batch")?.Element("Relationships")?.Elements("Relationship").ToList();
        Assert.NotNull(relationships);
        Assert.Equal(2, relationships.Count);
        Assert.All(relationships, relationship =>
        {
            Assert.Equal("Attachment", relationship.Attribute("Type")?.Value);
            Assert.Equal("DOC00000001", relationship.Attribute("ParentDocID")?.Value);
        });
        Assert.Equal("DOC00000001_A001", relationships[0].Attribute("ChildDocID")?.Value);
        Assert.Equal("DOC00000001_A002", relationships[1].Attribute("ChildDocID")?.Value);
    }

    [Fact]
    public async Task XmlLoadFileWriter_Output_ValidatesAgainstEdrm12XsdSchema()
    {
        var request = this.CreateTestRequest();
        request.Output = request.Output with { WithText = true };
        var fileData = this.CreateTestFileData();
        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();

        await writer.WriteAsync(stream, request, fileData);

        ValidateAgainstEdrmSchema(stream);
    }

    [Fact]
    public async Task XmlLoadFileWriter_WithFamilies_ValidatesAgainstEdrm12XsdSchema()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "eml", WithText = true },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithFamilies = true, Seed = 42 }
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = 1,
                    FolderNumber = 1,
                    FileName = "doc1.eml",
                    FilePathInZip = "folder/doc1.eml"
                },
                Attachment = ("attachment.pdf", new byte[] { 1, 2, 3 }),
                DataLength = 100
            }
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        ValidateAgainstEdrmSchema(stream);
    }

    [Fact]
#pragma warning disable S4426 // Weak cryptographic algorithms are tested for correctness
#pragma warning disable CA5350 // Weak cryptographic algorithm is used for e-discovery compat
    public async Task XmlLoadFileWriter_WithMultipleHashes_ValidatesAgainstEdrm12XsdSchema()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = false },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5, Config.HashAlgorithm.SHA1, Config.HashAlgorithm.SHA256 },
            },
        };

        var contentBytes = "test content"u8.ToArray();
        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem
                {
                    Index = 1,
                    FolderNumber = 1,
                    FileName = "doc1.pdf",
                    FilePathInZip = "folder/doc1.pdf"
                },
                Data = contentBytes,
                DataLength = contentBytes.Length,
                Hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(contentBytes)).ToLowerInvariant(),
                Hashes = new Dictionary<Config.HashAlgorithm, string>
                {
                    [Config.HashAlgorithm.MD5] = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(contentBytes)).ToLowerInvariant(),
                    [Config.HashAlgorithm.SHA1] = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(contentBytes)).ToLowerInvariant(),
                    [Config.HashAlgorithm.SHA256] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contentBytes)).ToLowerInvariant(),
                },
            }
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        ValidateAgainstEdrmSchema(stream);
    }
#pragma warning restore CA5350
#pragma warning restore S4426

    [Fact]
    public void XmlLoadFileWriter_DeliberatelyInvalidXml_FailsXsdSchemaValidation()
    {
        const string invalidXmlMissingDocID = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Root DataInterchangeType=""Export"" MajorVersion=""1"" MinorVersion=""2"">
  <Batch>
    <Document>
      <Files>
        <File FileType=""Native"">
          <ExternalFile FilePath=""doc.pdf"" FileName=""doc.pdf"" FileSize=""100"" Hash=""123"" />
        </File>
      </Files>
    </Document>
  </Batch>
</Root>";

        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(invalidXmlMissingDocID));
        var errors = GetEdrmSchemaValidationErrors(stream);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public async Task WriteAsync_WithBatesOverridesAndSeed_EmitsExpectedDocIdsAndDeterministicMetadata()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 3, FileType = "pdf", WithText = true },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = true, Seed = 42 },
            Bates = new BatesNumberConfig { Prefix = "ABC", Start = 10, Digits = 4 },
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "a.pdf", FilePathInZip = "f/a.pdf" },
                DataLength = 10,
                Hash = "h1",
            },
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 2, FolderNumber = 1, FileName = "b.pdf", FilePathInZip = "f/b.pdf", BatesNumberOverride = "OVR0002" },
                DataLength = 20,
                Hash = "h2",
            },
        };

        var writer = new XmlLoadFileWriter();
        using var stream1 = new MemoryStream();
        using var stream2 = new MemoryStream();
        await writer.WriteAsync(stream1, request, files);
        await writer.WriteAsync(stream2, request, files);

        // Determinism with Seed = 42 (kills Random.Shared and DateTime.UtcNow fallback mutations)
        Assert.Equal(stream1.ToArray(), stream2.ToArray());

        stream1.Position = 0;
        var doc = XDocument.Load(stream1);
        var docs = doc.Root!.Element("Batch")!.Elements("Document").ToList();
        Assert.Equal("ABC0010", docs[0].Attribute("DocID")?.Value);
        Assert.Equal("OVR0002", docs[1].Attribute("DocID")?.Value);

        var tags0 = docs[0].Element("Tags")!.Elements("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);
        var tags1 = docs[1].Element("Tags")!.Elements("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);
        Assert.Equal("ABC0010", tags0["BatesNumber"]);
        Assert.Equal("OVR0002", tags1["BatesNumber"]);
        Assert.NotEmpty(tags0["DateSent"]);
        Assert.NotEmpty(tags0["Author"]);
        Assert.Equal("10", tags0["FileSize"]);

        // Non-EML extracted text uses PlaceholderFiles.ExtractedText hash & size
        var textExt = docs[0].Element("Files")!.Elements("File").Single(f => f.Attribute("FileType")?.Value == "Text").Element("ExternalFile")!;
        var expectedPdfTextHash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(PlaceholderFiles.ExtractedText)).ToLowerInvariant();
        Assert.Equal(expectedPdfTextHash, textExt.Attribute("Hash")?.Value);
        Assert.Equal(PlaceholderFiles.ExtractedText.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), textExt.Attribute("FileSize")?.Value);

        // Without Bates, ControlNumberOverride wins over DOC{Index:D8}
        var noBatesReq = new FileGenerationRequest
        {
            Output = request.Output,
            LoadFile = request.LoadFile,
            Metadata = request.Metadata,
            Bates = null,
        };
        var overrideFiles = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "c.pdf", FilePathInZip = "f/c.pdf", ControlNumberOverride = "CTRL001" },
                DataLength = 30,
                Hash = "h3",
            },
        };
        using var stream3 = new MemoryStream();
        await writer.WriteAsync(stream3, noBatesReq, overrideFiles);
        stream3.Position = 0;
        var doc3 = XDocument.Load(stream3);
        Assert.Equal("CTRL001", doc3.Root!.Element("Batch")!.Element("Document")!.Attribute("DocID")?.Value);
    }

    [Fact]
    public async Task WriteAsync_WithFamiliesMetadataEmlAndProductionSet_WritesParentChildTagsAndPaths()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 2, FileType = "eml", WithText = true },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = true, WithFamilies = true, Seed = 7 },
            Bates = new BatesNumberConfig { Prefix = "PROD", Start = 1, Digits = 4 },
            Production = new ProductionConfig { ProductionSet = true },
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FolderName = "VOL001", FileName = "PROD0001.eml", FilePathInZip = "VOL001/NATIVES/001/PROD0001.eml" },
                DataLength = 250,
                Hash = "parenthash",
                Attachment = ("report.pdf", new byte[] { 10, 20, 30 }),
                AttachmentPayloads = [("report.pdf", new byte[] { 10, 20, 30 })],
                AttachmentMetadata = [new FileAttachmentMetadata("report.pdf", 3)],
            },
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 2, FolderNumber = 1, FolderName = "VOL001", FileName = "PROD0002.pdf", FilePathInZip = "VOL001/NATIVES/001/PROD0002.pdf", FileType = "pdf" },
                DataLength = 120,
                Hash = "pdfhash",
                AttachmentPayloads = [("ignored.bin", new byte[] { 1 })],
                AttachmentMetadata = [new FileAttachmentMetadata("ignored.bin", 1)],
            },
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);

        stream.Position = 0;
        var doc = XDocument.Load(stream);
        var docs = doc.Root!.Element("Batch")!.Elements("Document").ToList();
        // Only the EML gets a child; the PDF override must NOT emit child attachments
        Assert.Equal(3, docs.Count);

        var parentDoc = docs[0];
        var childDoc = docs[1];

        // Parent EML text uses EmlExtractedText hash & size
        var parentTextExt = parentDoc.Element("Files")!.Elements("File").Single(f => f.Attribute("FileType")?.Value == "Text").Element("ExternalFile")!;
        var expectedEmlTextHash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(PlaceholderFiles.EmlExtractedText)).ToLowerInvariant();
        Assert.Equal(expectedEmlTextHash, parentTextExt.Attribute("Hash")?.Value);
        Assert.Equal(PlaceholderFiles.EmlExtractedText.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), parentTextExt.Attribute("FileSize")?.Value);

        // Child ProductionSet native & text paths
        var childNativeExt = childDoc.Element("Files")!.Elements("File").Single(f => f.Attribute("FileType")?.Value == "Native").Element("ExternalFile")!;
        var childTextExt = childDoc.Element("Files")!.Elements("File").Single(f => f.Attribute("FileType")?.Value == "Text").Element("ExternalFile")!;
        Assert.Equal("VOL001/NATIVES/001/PROD0001_A001.pdf", childNativeExt.Attribute("FilePath")?.Value);
        Assert.Equal("VOL001/TEXT/001/PROD0001_A001.txt", childTextExt.Attribute("FilePath")?.Value);
        Assert.NotEmpty(childNativeExt.Attribute("Hash")?.Value ?? string.Empty);

        // Parent vs Child Metadata & EML tags
        var parentTags = parentDoc.Element("Tags")!.Elements("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);
        var childTags = childDoc.Element("Tags")!.Elements("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);
        Assert.NotEmpty(parentTags["DateSent"]);
        Assert.NotEmpty(parentTags["Author"]);
        Assert.Equal("250", parentTags["FileSize"]);
        Assert.NotEmpty(parentTags["To"]);
        Assert.NotEmpty(parentTags["From"]);
        Assert.NotEmpty(parentTags["CC"]);
        Assert.NotEmpty(parentTags["Subject"]);
        Assert.NotEmpty(parentTags["SentDate"]);
        Assert.NotEmpty(parentTags["Attachment"]);
        Assert.Equal("PROD0001", parentTags["BatesNumber"]);

        Assert.Equal(string.Empty, childTags["DateSent"]);
        Assert.Equal(string.Empty, childTags["Author"]);
        Assert.Equal("3", childTags["FileSize"]);
        Assert.Equal(string.Empty, childTags["To"]);
        Assert.Equal(string.Empty, childTags["From"]);
        Assert.Equal(string.Empty, childTags["CC"]);
        Assert.Equal(string.Empty, childTags["Subject"]);
        Assert.Equal(string.Empty, childTags["SentDate"]);
        Assert.Equal(string.Empty, childTags["Attachment"]);
        Assert.Equal("PROD0001_A001", childTags["BatesNumber"]);
    }

    [Fact]
#pragma warning disable S4426
#pragma warning disable CA5350
    public async Task WriteAsync_WithFamiliesChildHashesActualAndSimulated_EmitsExpectedHashAttributes()
    {
        var payload = "child-bytes"u8.ToArray();
        var expectedMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(payload)).ToLowerInvariant();
        var expectedSha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(payload)).ToLowerInvariant();
        var expectedSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();

        var actualRequest = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "eml" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithFamilies = true, Seed = 99 },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5, Config.HashAlgorithm.SHA1, Config.HashAlgorithm.SHA256 },
            },
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "p.eml", FilePathInZip = "f/p.eml" },
                DataLength = 50,
                Hash = "p",
                AttachmentPayloads = [("a.pdf", payload)],
                AttachmentMetadata = [new FileAttachmentMetadata("a.pdf", payload.Length)],
            },
        };

        var writer = new XmlLoadFileWriter();
        using var actualStream = new MemoryStream();
        await writer.WriteAsync(actualStream, actualRequest, files);
        actualStream.Position = 0;
        var actualChild = XDocument.Load(actualStream).Root!.Element("Batch")!.Elements("Document").ElementAt(1)
            .Element("Files")!.Element("File")!.Element("ExternalFile")!;
        Assert.Equal(expectedMd5, actualChild.Attribute("Hash")?.Value);
        Assert.Equal(expectedSha1, actualChild.Attribute("Sha1Hash")?.Value);
        Assert.Equal(expectedSha256, actualChild.Attribute("Sha256Hash")?.Value);

        // Simulated SHA256-only (no MD5) falls back to first hash and produces distinct hashes per attachmentNumber
        var simRequest = new FileGenerationRequest
        {
            Output = actualRequest.Output,
            LoadFile = actualRequest.LoadFile,
            Metadata = actualRequest.Metadata,
            Hash = new HashConfig
            {
                Mode = HashMode.Simulated,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.SHA256 },
            },
        };
        var twoAttachFiles = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "p.eml", FilePathInZip = "f/p.eml" },
                DataLength = 50,
                Hash = "p",
                AttachmentPayloads = [("a1.pdf", payload), ("a2.pdf", payload)],
                AttachmentMetadata = [new FileAttachmentMetadata("a1.pdf", payload.Length), new FileAttachmentMetadata("a2.pdf", payload.Length)],
            },
        };
        using var simStream = new MemoryStream();
        await writer.WriteAsync(simStream, simRequest, twoAttachFiles);
        simStream.Position = 0;
        var simDocs = XDocument.Load(simStream).Root!.Element("Batch")!.Elements("Document").ToList();
        var simHash1 = simDocs[1].Element("Files")!.Element("File")!.Element("ExternalFile")!.Attribute("Hash")!.Value;
        var simHash2 = simDocs[2].Element("Files")!.Element("File")!.Element("ExternalFile")!.Attribute("Hash")!.Value;
        Assert.Equal(64, simHash1.Length);
        Assert.Equal(simHash1, simDocs[1].Element("Files")!.Element("File")!.Element("ExternalFile")!.Attribute("Sha256Hash")!.Value);
        Assert.NotEqual(simHash1, simHash2);
    }
#pragma warning restore CA5350
#pragma warning restore S4426

    [Fact]
    public async Task WriteAsync_WithTiffPageCountAndFamilies_EmitsPageCountForTiffAndChildrenOnly()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig
            {
                OutputPath = this.TempDir,
                FileCount = 2,
                FileType = "tiff",
                FileTypePlan = new FileTypePlan([new FileTypeRatio { Type = "tiff", Weight = 50 }, new FileTypeRatio { Type = "eml", Weight = 50 }], 2),
            },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithFamilies = true, Seed = 5 },
            Tiff = new TiffConfig { PageRange = (1, 5) },
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "img.tif", FilePathInZip = "f/img.tif", FileType = "tiff" },
                DataLength = 100,
                Hash = "h1",
                PageCount = 4,
            },
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 2, FolderNumber = 1, FileName = "mail.eml", FilePathInZip = "f/mail.eml", FileType = "eml" },
                DataLength = 100,
                Hash = "h2",
                PageCount = 1,
                AttachmentPayloads = [("a.pdf", new byte[] { 1, 2 })],
                AttachmentMetadata = [new FileAttachmentMetadata("a.pdf", 2)],
            },
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);
        stream.Position = 0;
        var docs = XDocument.Load(stream).Root!.Element("Batch")!.Elements("Document").ToList();
        var tiffTags = docs[0].Element("Tags")!.Elements("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);
        var emlTags = docs[1].Element("Tags")!.Elements("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);
        var childTags = docs[2].Element("Tags")!.Elements("Tag").ToDictionary(t => t.Attribute("TagName")!.Value, t => t.Attribute("TagValue")!.Value);

        Assert.Equal("4", tiffTags["PageCount"]);
        Assert.Equal(string.Empty, emlTags["PageCount"]);
        Assert.Equal("1", childTags["PageCount"]);
    }

    [Fact]
    public async Task WriteAsync_WithSpooledAttachmentMissingHash_ThrowsInvalidOperationException()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "eml" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithFamilies = true, Seed = 1 },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 },
            },
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "mail.eml", FilePathInZip = "f/mail.eml" },
                DataLength = 100,
                Hash = "h",
                AttachmentPayloads = [],
                AttachmentMetadata = [new FileAttachmentMetadata("spooled.pdf", 42)],
            },
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(stream, request, files));
        Assert.Contains("spooled.pdf", ex.Message, StringComparison.Ordinal);
        Assert.Contains("MD5", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_WithEmptyAttachmentAndZeroDeclaredLength_HashesEmptyPayload()
    {
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = this.TempDir, FileCount = 1, FileType = "eml" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithFamilies = true, Seed = 1 },
            Hash = new HashConfig
            {
                Mode = HashMode.Actual,
                Algorithms = new HashSet<Config.HashAlgorithm> { Config.HashAlgorithm.MD5 },
            },
        };

        var files = new List<FileData>
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "mail.eml", FilePathInZip = "f/mail.eml" },
                DataLength = 100,
                Hash = "h",
                AttachmentPayloads = [("empty.bin", Array.Empty<byte>())],
                AttachmentMetadata = [new FileAttachmentMetadata("empty.bin", 0)],
            },
        };

        var writer = new XmlLoadFileWriter();
        using var stream = new MemoryStream();
        await writer.WriteAsync(stream, request, files);
        stream.Position = 0;
        var childHash = XDocument.Load(stream).Root!.Element("Batch")!.Elements("Document").ElementAt(1)
            .Element("Files")!.Element("File")!.Element("ExternalFile")!.Attribute("Hash")!.Value;
        Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", childHash);
    }

    private static readonly string Edrm12XsdSchema = @"<?xml version=""1.0"" encoding=""utf-8""?>
<xs:schema xmlns:xs=""http://www.w3.org/2001/XMLSchema"" elementFormDefault=""qualified"">
  <xs:element name=""Root"">
    <xs:complexType>
      <xs:sequence>
        <xs:element name=""Batch"" maxOccurs=""unbounded"">
          <xs:complexType>
            <xs:sequence>
              <xs:element name=""Document"" minOccurs=""0"" maxOccurs=""unbounded"">
                <xs:complexType>
                  <xs:sequence>
                    <xs:element name=""Files"" minOccurs=""0"">
                      <xs:complexType>
                        <xs:sequence>
                          <xs:element name=""File"" minOccurs=""0"" maxOccurs=""unbounded"">
                            <xs:complexType>
                              <xs:sequence>
                                <xs:element name=""ExternalFile"" minOccurs=""0"">
                                  <xs:complexType>
                                    <xs:attribute name=""FilePath"" type=""xs:string"" use=""required"" />
                                    <xs:attribute name=""FileName"" type=""xs:string"" use=""required"" />
                                    <xs:attribute name=""FileSize"" type=""xs:integer"" use=""required"" />
                                    <xs:attribute name=""Hash"" type=""xs:string"" use=""required"" />
                                    <xs:attribute name=""Sha1Hash"" type=""xs:string"" use=""optional"" />
                                    <xs:attribute name=""Sha256Hash"" type=""xs:string"" use=""optional"" />
                                  </xs:complexType>
                                </xs:element>
                              </xs:sequence>
                              <xs:attribute name=""FileType"" type=""xs:string"" use=""required"" />
                            </xs:complexType>
                          </xs:element>
                        </xs:sequence>
                      </xs:complexType>
                    </xs:element>
                    <xs:element name=""Tags"" minOccurs=""0"">
                      <xs:complexType>
                        <xs:sequence>
                          <xs:element name=""Tag"" minOccurs=""0"" maxOccurs=""unbounded"">
                            <xs:complexType>
                              <xs:attribute name=""TagName"" type=""xs:string"" use=""required"" />
                              <xs:attribute name=""TagValue"" type=""xs:string"" use=""optional"" />
                              <xs:attribute name=""TagDataType"" type=""xs:string"" use=""optional"" />
                            </xs:complexType>
                          </xs:element>
                        </xs:sequence>
                      </xs:complexType>
                    </xs:element>
                  </xs:sequence>
                  <xs:attribute name=""DocID"" type=""xs:string"" use=""required"" />
                </xs:complexType>
              </xs:element>
              <xs:element name=""Relationships"" minOccurs=""0"">
                <xs:complexType>
                  <xs:sequence>
                    <xs:element name=""Relationship"" minOccurs=""0"" maxOccurs=""unbounded"">
                      <xs:complexType>
                        <xs:attribute name=""Type"" type=""xs:string"" use=""required"" />
                        <xs:attribute name=""ParentDocID"" type=""xs:string"" use=""required"" />
                        <xs:attribute name=""ChildDocID"" type=""xs:string"" use=""required"" />
                      </xs:complexType>
                    </xs:element>
                  </xs:sequence>
                </xs:complexType>
              </xs:element>
            </xs:sequence>
          </xs:complexType>
        </xs:element>
      </xs:sequence>
      <xs:attribute name=""DataInterchangeType"" type=""xs:string"" use=""required"" />
      <xs:attribute name=""MajorVersion"" type=""xs:string"" use=""required"" />
      <xs:attribute name=""MinorVersion"" type=""xs:string"" use=""required"" />
    </xs:complexType>
  </xs:element>
</xs:schema>";

    private static readonly XmlSchemaSet CachedEdrm12SchemaSet = CreateEdrm12SchemaSet();

    private static XmlSchemaSet CreateEdrm12SchemaSet()
    {
        var schemas = new XmlSchemaSet();
        using var schemaReader = System.Xml.XmlReader.Create(new StringReader(Edrm12XsdSchema));
        schemas.Add("", schemaReader);
        schemas.Compile();
        return schemas;
    }

    private static IReadOnlyList<string> GetEdrmSchemaValidationErrors(Stream stream)
    {
        stream.Position = 0;
        var doc = XDocument.Load(stream);
        List<string> validationErrors = new();
        doc.Validate(CachedEdrm12SchemaSet, (_, args) =>
        {
            validationErrors.Add(args.Message);
        });
        return validationErrors;
    }

    private static void ValidateAgainstEdrmSchema(Stream stream)
    {
        var errors = GetEdrmSchemaValidationErrors(stream);
        Assert.Empty(errors);
    }
}

