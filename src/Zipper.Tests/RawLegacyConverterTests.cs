using System.Text;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public sealed class RawLegacyConverterTests : IDisposable
{
    private static readonly RawDocument Document =
        new RawRenderer(RawMatter.Load("corporate-discovery"), 42, ["+05:30", "America/New_York"]).Document("forecast-r2", "en") with { Title = "Zażółć Договор" };

    private readonly string _temp = Directory.CreateTempSubdirectory("raw-legacy-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [SkippableFact]
    public async Task Convert_KeepsStreamsTitleAndEventTimes_AndReplays()
    {
        string? soffice = RawLegacyConverter.Find();
        Skip.If(soffice is null, "LibreOffice is not installed.");
        (RawDocument, string)[] batch = [(Document, "doc"), (Document, "xls"), (Document, "ppt"), (Document, "doc")];

        var first = await RawLegacyConverter.ConvertAsync(soffice, batch, TimeSpan.FromMinutes(2), CancellationToken.None, _temp);
        var second = await RawLegacyConverter.ConvertAsync(soffice, batch, TimeSpan.FromMinutes(2), CancellationToken.None, _temp);

        Assert.Equal(first, second);
        Assert.Equal(first[0], first[3]);
        foreach (var file in first)
        {
            Assert.True(file.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Document.Title)) >= 0);
            Assert.True(file.AsSpan().IndexOf(BitConverter.GetBytes(Document.Created.UtcDateTime.ToFileTimeUtc())) >= 0);
            Assert.True(file.AsSpan().IndexOf(BitConverter.GetBytes(Document.Modified.UtcDateTime.ToFileTimeUtc())) >= 0);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_temp));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Convert_HungConverter_IsKilledAndCleanedUp(bool cancel)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as the converter.");
        string tools = Directory.CreateTempSubdirectory("raw-tool-").FullName;
        try
        {
            string fake = Path.Combine(tools, "soffice");
            string child = Path.Combine(tools, "child");
            await File.WriteAllTextAsync(fake, $"#!/bin/sh\nsleep 60 &\necho $! > '{child}'\nwait\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            Assert.Equal(fake, RawLegacyConverter.Find(tools));
            using var source = new CancellationTokenSource(cancel ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan);
            var run = RawLegacyConverter.ConvertAsync(fake, [(Document, "doc")], TimeSpan.FromSeconds(cancel ? 60 : 2), source.Token, _temp);

            var error = await Record.ExceptionAsync(() => run);

            Assert.IsAssignableFrom(cancel ? typeof(OperationCanceledException) : typeof(TimeoutException), error);
            Assert.Empty(Directory.EnumerateFileSystemEntries(_temp));
            string pid = (await File.ReadAllTextAsync(child)).Trim();
            await Task.Delay(500);
            Assert.True(!Directory.Exists($"/proc/{pid}") || (await File.ReadAllTextAsync($"/proc/{pid}/stat")).Contains(") Z", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tools, recursive: true);
        }
    }

    [Fact]
    public void Preflight_MissingConverter_NamesTheType()
    {
        Assert.Null(RawLegacyConverter.Find(_temp));
        Assert.Contains("'doc', 'ppt'", RawLegacyConverter.MissingConverter(["doc", "ppt"]), StringComparison.Ordinal);
    }
}
