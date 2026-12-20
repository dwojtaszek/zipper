using System.Text;
using Xunit;
using Zipper.Config;
using Zipper.LoadFiles;

namespace Zipper.Tests;

public sealed class QualityBacklog1456MutationTests
{
    [Fact]
    public void TextPathHelper_GetTextPath_NullInput_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => TextPathHelper.GetTextPath(null!));
    }

    [Theory]
    [InlineData("NATIVE/001/DOC00001.pdf", "NATIVE/001/DOC00001.txt")]
    [InlineData("folder.pdf/scan.tif", "folder.pdf/scan.txt")]
    [InlineData("NATIVE/001/noext", "NATIVE/001/noext.txt")]
    public void TextPathHelper_GetTextPath_ReplacesOnlyTrailingExtension(string input, string expected)
    {
        Assert.Equal(expected, TextPathHelper.GetTextPath(input));
    }

    [Fact]
    public void TextOutputPolicy_NormalizeForAnomalies_SurrogatePairInSingleByteEncoding_ReplacesOnce()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var request = new FileGenerationRequest
        {
            LoadFile = new LoadFileConfig { Encoding = "ANSI", IsEncodingExplicit = true },
        };
        var policy = new TextOutputPolicy(request, LoadFileFormat.Dat, WriterMode.Standard, hasChaos: true);

        // Surrogate pair U+1F600 must round-trip identically to full single-byte encode/decode.
        const string input = "A\U0001F600B";
        var normalized = policy.NormalizeForAnomalies(input);

        Assert.Equal(policy.Encoding.GetString(policy.Encoding.GetBytes(input)), normalized);
    }

    [Fact]
    public async Task XmlLoadFileWriter_WriteAsync_WithChaosEngine_WritesChaosXml()
    {
        var writer = new XmlLoadFileWriter();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = Path.GetTempPath(), FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = false },
        };
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "doc1.pdf", FilePathInZip = "folder/doc1.pdf" },
                DataLength = 100,
            },
        };
        var chaos = new ChaosEngine(1, "1", "xml-bad-entity", LoadFileFormat.EdrmXml, "|", "\"", "\r\n", 42);

        await using var ms = new MemoryStream();
        await writer.WriteAsync(ms, request, files, chaos);

        var xml = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("doc1.pdf", xml, StringComparison.Ordinal);
        Assert.Contains("<Root", xml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task XmlLoadFileWriter_WriteAsync_WithChaosEngineAndFailingStream_WrapsIOException()
    {
        var writer = new XmlLoadFileWriter();
        var request = new FileGenerationRequest
        {
            Output = new OutputConfig { OutputPath = Path.GetTempPath(), FileCount = 1, FileType = "pdf" },
            LoadFile = new LoadFileConfig { Encoding = "UTF-8" },
            Metadata = new MetadataConfig { WithMetadata = false },
        };
        var files = new[]
        {
            new FileData
            {
                WorkItem = new FileWorkItem { Index = 1, FolderNumber = 1, FileName = "doc1.pdf", FilePathInZip = "folder/doc1.pdf" },
                DataLength = 100,
            },
        };
        var chaos = new ChaosEngine(1, "1", "xml-bad-entity", LoadFileFormat.EdrmXml, "|", "\"", "\r\n", 42);

        await using var failing = new ThrowingWriteStream();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(failing, request, files, chaos));
        Assert.Contains("Failed to write XML load file:", ex.Message, StringComparison.Ordinal);
        Assert.IsType<IOException>(ex.InnerException);
    }

    [Fact]
    public void CsvSerializer_TryRenderCommaSeparatedAsciiUtf8_ExactFitAndBoundaryOverflow()
    {
        var record = new LoadFileRecord { Columns = ["C1", "C2"], Values = ["abc", "de"] };
        Span<byte> exact = stackalloc byte[6]; // "abc,de"

        Assert.True(CsvSerializer.TryRenderCommaSeparatedAsciiUtf8(record, exact, replaceCommasWithSemicolons: false, out int written));
        Assert.Equal(6, written);
        Assert.Equal("abc,de", Encoding.UTF8.GetString(exact[..written]));

        Span<byte> tooSmall = stackalloc byte[5];
        Assert.False(CsvSerializer.TryRenderCommaSeparatedAsciiUtf8(record, tooSmall, replaceCommasWithSemicolons: false, out int failedWritten));
        Assert.Equal(0, failedWritten);
    }

    [Fact]
    public void CsvSerializer_TryRenderCommaSeparatedAsciiUtf8_NonAsciiAndSpecialChars()
    {
        Span<byte> buf = stackalloc byte[64];

        var nonAscii = new LoadFileRecord { Columns = ["C1"], Values = ["r\u00e9sum\u00e9"] };
        Assert.False(CsvSerializer.TryRenderCommaSeparatedAsciiUtf8(nonAscii, buf, replaceCommasWithSemicolons: false, out int w1));
        Assert.Equal(0, w1);

        var withComma = new LoadFileRecord { Columns = ["C1", "C2"], Values = ["a,b", "c"] };
        Assert.False(CsvSerializer.TryRenderCommaSeparatedAsciiUtf8(withComma, buf, replaceCommasWithSemicolons: false, out int w2));
        Assert.Equal(0, w2);

        Assert.True(CsvSerializer.TryRenderCommaSeparatedAsciiUtf8(withComma, buf, replaceCommasWithSemicolons: true, out int w3));
        Assert.Equal("a;b,c", Encoding.UTF8.GetString(buf[..w3]));
    }

    [Fact]
    public void CsvSerializer_RenderHeaderAndRecord_EscapesQuotesAndCommas()
    {
        var serializer = new CsvSerializer();
        var record = new LoadFileRecord { Columns = ["C1", "C2", "C3"], Values = ["say \"hi\"", "a,b", ""] };

        Assert.Equal("\"say \"\"hi\"\"\",\"a,b\",", serializer.RenderRecord(record));
        Assert.Equal("A,\"B,C\",\"\"\"D\"\"\",", serializer.RenderHeader(["A", "B,C", "\"D\"", ""]));
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("simulated write failure");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("simulated write failure"));
    }
}
