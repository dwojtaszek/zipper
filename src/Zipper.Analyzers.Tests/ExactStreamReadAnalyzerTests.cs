using Microsoft.CodeAnalysis;
using Xunit;

using VerifyCS = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<
    Zipper.Analyzers.ExactStreamReadAnalyzer>;

namespace Zipper.Analyzers.Tests;

/// <summary>
/// Tests for <see cref="ExactStreamReadAnalyzer"/> (ZIP003).
/// </summary>
public class ExactStreamReadAnalyzerTests
{
    [Fact]
    public async Task StreamReadInSink_ReportsDiagnostic()
    {
        const string source = @"
using System.IO;

class MySink
{
    public void ReadFrom(Stream stream)
    {
        var buffer = new byte[1024];
        {|ZIP003:stream.Read|}(buffer, 0, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadAsyncInWriter_ReportsDiagnostic()
    {
        const string source = @"
using System.IO;
using System.Threading.Tasks;

class MyWriter
{
    public async Task ReadFromAsync(Stream stream)
    {
        var buffer = new byte[1024];
        await {|ZIP003:stream.ReadAsync|}(buffer, 0, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamSubclassReadInSink_ReportsDiagnostic()
    {
        const string source = @"
using System.IO;

class MySink
{
    public void ReadFrom(FakeStream stream)
    {
        var buffer = new byte[1024];
        {|ZIP003:stream.Read|}(buffer, 0, buffer.Length);
    }
}

abstract class FakeStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => 0;
    public override long Position { get => 0; set { } }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => 0;
    public override long Seek(long offset, SeekOrigin origin) => 0;
    public override void SetLength(long value) { }
    public override void Write(byte[] buffer, int offset, int count) { }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task NonStreamReadOverloadInSink_NoDiagnostic()
    {
        const string source = @"
using System.IO;

class MySink
{
    public int ReadFrom(CustomStream stream)
    {
        return stream.Read(""header"");
    }
}

abstract class CustomStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => 0;
    public override long Position { get => 0; set { } }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => 0;
    public int Read(string key) => 0;
    public override long Seek(long offset, SeekOrigin origin) => 0;
    public override void SetLength(long value) { }
    public override void Write(byte[] buffer, int offset, int count) { }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadInNonSink_NoDiagnostic()
    {
        const string source = @"
using System.IO;

class SomeHelper
{
    public void ReadFrom(Stream stream)
    {
        var buffer = new byte[1024];
        stream.Read(buffer, 0, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadExactlyInSink_NoDiagnostic()
    {
        const string source = @"
using System.IO;

public static class StreamExtensions
{
    public static void ReadExactly(this Stream stream, byte[] buffer, int offset, int count) { }
}

class MySink
{
    public void ReadFrom(Stream stream)
    {
        var buffer = new byte[1024];
        stream.ReadExactly(buffer, 0, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadAtLeastInSink_NoDiagnostic()
    {
        const string source = @"
using System.IO;

public static class StreamExtensions
{
    public static int ReadAtLeast(this Stream stream, byte[] buffer, int minBytes) => minBytes;
}

class MySink
{
    public void ReadFrom(Stream stream)
    {
        var buffer = new byte[1024];
        stream.ReadAtLeast(buffer, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadExactlyAsyncInWriter_NoDiagnostic()
    {
        const string source = @"
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public static class StreamExtensions
{
    public static ValueTask ReadExactlyAsync(this Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken = default) => default;
}

class MyWriter
{
    public async Task ReadFromAsync(Stream stream)
    {
        var buffer = new byte[1024];
        await stream.ReadExactlyAsync(buffer, 0, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadInRecordSink_ReportsDiagnostic()
    {
        const string source = @"
using System.IO;

record MySink
{
    public void ReadFrom(Stream stream)
    {
        var buffer = new byte[1024];
        {|ZIP003:stream.Read|}(buffer, 0, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadInStructWriter_ReportsDiagnostic()
    {
        const string source = @"
using System.IO;

struct MyWriter
{
    public void ReadFrom(Stream stream)
    {
        var buffer = new byte[1024];
        {|ZIP003:stream.Read|}(buffer, 0, buffer.Length);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamReadInNestedClassInsideWriter_ReportsDiagnostic()
    {
        const string source = @"
using System.IO;

class FastZipWriter
{
    private sealed class Helper
    {
        public void ReadFrom(Stream stream)
        {
            var buffer = new byte[1024];
            {|ZIP003:stream.Read|}(buffer, 0, buffer.Length);
        }
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public void SupportedDiagnostics_DefaultSeverityIsWarning()
    {
        var analyzer = new ExactStreamReadAnalyzer();
        var descriptor = Assert.Single(analyzer.SupportedDiagnostics);
        Assert.Equal(ExactStreamReadAnalyzer.DiagnosticId, descriptor.Id);
        Assert.Equal(DiagnosticSeverity.Warning, descriptor.DefaultSeverity);
    }
}
