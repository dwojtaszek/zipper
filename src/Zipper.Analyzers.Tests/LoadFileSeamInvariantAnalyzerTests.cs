using Microsoft.CodeAnalysis;
using Xunit;

using VerifyCS = Microsoft.CodeAnalysis.CSharp.Testing.XUnit.AnalyzerVerifier<
    Zipper.Analyzers.LoadFileSeamInvariantAnalyzer>;

namespace Zipper.Analyzers.Tests;

/// <summary>
/// Tests for <see cref="LoadFileSeamInvariantAnalyzer"/> (ZIP001).
/// </summary>
public class LoadFileSeamInvariantAnalyzerTests
{
    [Fact]
    public async Task DirectStreamWriteInComposer_ReportsDiagnostic()
    {
        const string source = @"
class MyComposer
{
    public void WriteSomething(System.IO.Stream stream)
    {
        {|ZIP001:stream.Write|}(new byte[] { 1, 2, 3 }, 0, 3);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectStreamWriteByteInComposer_ReportsDiagnostic()
    {
        const string source = @"
class MyComposer
{
    public void WriteByteDirectly(System.IO.Stream stream)
    {
        {|ZIP001:stream.WriteByte|}(0x41);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectTextWriterWriteInEmitter_NoDiagnostic()
    {
        const string source = @"
class MyEmitter
{
    public void Emit(System.IO.TextWriter writer)
    {
        writer.Write(""hello"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task WriteThroughSerializer_NoDiagnostic()
    {
        const string source = @"
interface ILoadFileSerializer
{
    void RenderRecord(object o);
}

class MyComposer
{
    public void Write(ILoadFileSerializer serializer, System.IO.Stream stream)
    {
        serializer.RenderRecord(null);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StreamWriteInNonComposer_NoDiagnostic()
    {
        const string source = @"
class SomeHelper
{
    public void Write(System.IO.Stream stream)
    {
        stream.Write(new byte[] { 1 }, 0, 1);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectBinaryWriterWriteInSerializer_ReportsDiagnostic()
    {
        const string source = @"
class MySerializer
{
    public void Write(System.IO.BinaryWriter writer)
    {
        {|ZIP001:writer.Write|}(""abc"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectTextWriterWriteLineInComposer_ReportsDiagnostic()
    {
        const string source = @"
class MyComposer
{
    public void WriteSomething(System.IO.TextWriter writer)
    {
        {|ZIP001:writer.WriteLine|}(""hello"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectStreamWriteAsyncInComposer_ReportsDiagnostic()
    {
        const string source = @"
using System.Threading.Tasks;

class MyComposer
{
    public async Task WriteSomethingAsync(System.IO.Stream stream)
    {
        await {|ZIP001:stream.WriteAsync|}(new byte[] { 1, 2, 3 }, 0, 3);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectTextWriterWriteLineAsyncInEmitter_NoDiagnostic()
    {
        const string source = @"
using System.Threading.Tasks;

class MyEmitter
{
    public async Task EmitAsync(System.IO.TextWriter writer)
    {
        await writer.WriteLineAsync(""hello"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectWriteInEmailSerializer_NoDiagnostic()
    {
        const string source = @"
class EmailSerializer
{
    public void Write(System.IO.TextWriter writer)
    {
        writer.Write(""From: a@b.c"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectWriteInEmailFieldSerializer_ReportsDiagnostic()
    {
        const string source = @"
class EmailFieldSerializer
{
    public void Write(System.IO.TextWriter writer)
    {
        {|ZIP001:writer.Write|}(""x"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectWriteInFileDataSerializer_NoDiagnostic()
    {
        const string source = @"
class FileDataSerializer
{
    public void Write(System.IO.BinaryWriter writer)
    {
        writer.Write(1);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task FileWriteAllTextInComposer_ReportsDiagnostic()
    {
        const string source = @"
class DatStandardComposer
{
    public void Dump(string path)
    {
        {|ZIP001:System.IO.File.WriteAllText|}(path, ""data"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task FileWriteAllBytesAsyncInSerializer_ReportsDiagnostic()
    {
        const string source = @"
using System.Threading.Tasks;

class DatSerializer
{
    public Task DumpAsync(string path, byte[] bytes)
    {
        return {|ZIP001:System.IO.File.WriteAllBytesAsync|}(path, bytes);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task FileCreateTextInComposer_ReportsDiagnostic()
    {
        const string source = @"
class DatStandardComposer
{
    public void Dump(string path)
    {
        using var writer = {|ZIP001:System.IO.File.CreateText|}(path);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task FileAppendTextInSerializer_ReportsDiagnostic()
    {
        const string source = @"
class DatSerializer
{
    public void Dump(string path)
    {
        using var writer = {|ZIP001:System.IO.File.AppendText|}(path);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectWriteInRecordComposer_ReportsDiagnostic()
    {
        const string source = @"
record DatStandardComposer
{
    public void WriteSomething(System.IO.TextWriter writer)
    {
        {|ZIP001:writer.Write|}(""x"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectWriteInStructSerializer_ReportsDiagnostic()
    {
        const string source = @"
struct DatSerializer
{
    public void WriteSomething(System.IO.TextWriter writer)
    {
        {|ZIP001:writer.Write|}(""x"");
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task DirectWriteInNestedStructInsideComposer_ReportsDiagnostic()
    {
        const string source = @"
class DatStandardComposer
{
    private struct Helper
    {
        public void WriteSomething(System.IO.TextWriter writer)
        {
            {|ZIP001:writer.Write|}(""x"");
        }
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public async Task StringCreateInComposer_NoDiagnostic()
    {
        const string source = @"
class DatStandardComposer
{
    public string Build()
    {
        return string.Create(1, 'a', (span, c) => span[0] = c);
    }
}
";
        await VerifyCS.VerifyAnalyzerAsync(source);
    }

    [Fact]
    public void SupportedDiagnostics_DefaultSeverityIsWarning()
    {
        var analyzer = new LoadFileSeamInvariantAnalyzer();
        var descriptor = Assert.Single(analyzer.SupportedDiagnostics);
        Assert.Equal(LoadFileSeamInvariantAnalyzer.DiagnosticId, descriptor.Id);
        Assert.Equal(DiagnosticSeverity.Warning, descriptor.DefaultSeverity);
    }
}
