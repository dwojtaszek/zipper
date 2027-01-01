using System.IO.Compression;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public sealed class RawZipPackagerTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2024, 3, 12, 13, 5, 31, TimeSpan.FromHours(-4));

    private readonly string _folder = Directory.CreateTempSubdirectory("raw-zip-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static RawZipItem Item(string path, string root = "maya@example.test")
        => new(root, path, At, "x"u8.ToArray());

    private long Write(string name, IEnumerable<RawZipItem> items, CancellationToken token = default)
        => RawZipPackager.Write(Path.Combine(_folder, name), ["maya@example.test", "omar@example.test"], At, items, CompressionLevel.Optimal, token);

    [Fact]
    public void Archive_HoldsRootsEventTimesAndEmptyDirectory()
    {
        Assert.Equal(1, Write("a.zip", [Item("Documents/Łódź 東京.docx")]));

        using var zip = ZipFile.OpenRead(Path.Combine(_folder, "a.zip"));
        Assert.Equal(["maya@example.test/Documents/Łódź 東京.docx", "omar@example.test/"], zip.Entries.Select(e => e.FullName));
        Assert.Equal(new DateTime(2024, 3, 12, 17, 5, 30, DateTimeKind.Unspecified), zip.Entries[0].LastWriteTime.DateTime);
        Assert.Equal(0x41ED0010, zip.Entries[1].ExternalAttributes);
        var bytes = File.ReadAllBytes(Path.Combine(_folder, "a.zip"));
        byte[] extended = [0x55, 0x54, 5, 0, 1, .. BitConverter.GetBytes((int)At.ToUnixTimeSeconds())];
        Assert.True(bytes.AsSpan().IndexOf(extended) >= 0);
        Assert.True(bytes.AsSpan().LastIndexOf(extended) > bytes.AsSpan().IndexOf(extended));
    }

    [Fact]
    public void HostileAndCollidingNames_StayDistinctInsideTheRoot()
    {
        Assert.Equal(8, Write("b.zip",
        [
            Item("../../etc/passwd"), Item("C:\\x"), Item("con.txt"), Item("a. "),
            Item("Plan.txt"), Item("PLAN.txt"), Item("Plan.txt/child"), Item(new string('é', 300) + ".pdf"),
        ]));

        using var zip = ZipFile.OpenRead(Path.Combine(_folder, "b.zip"));
        var names = zip.Entries.Select(e => e.FullName).Where(n => n.StartsWith("maya", StringComparison.Ordinal)).Select(n => n["maya@example.test/".Length..]).ToArray();
        Assert.Equal(["_/_/etc/passwd", "C_/x", "_con.txt", "a", "Plan.txt", "PLAN (2).txt", "Plan.txt/child", new string('é', 116) + ".pdf"], names);
    }

    [Fact]
    public void FailureOrExistingFile_LeavesNothingBehind()
    {
        static IEnumerable<RawZipItem> Broken()
        {
            yield return Item("a.txt");
            throw new InvalidOperationException("producer failed");
        }

        File.WriteAllText(Path.Combine(_folder, "kept.zip"), "sentinel");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Assert.Throws<InvalidOperationException>(() => Write("c.zip", Broken()));
        Assert.Throws<OperationCanceledException>(() => Write("d.zip", [Item("a.txt")], canceled.Token));
        Assert.Throws<IOException>(() => Write("kept.zip", [Item("a.txt")]));
        Assert.Throws<InvalidOperationException>(() => Write("e.zip", [Item("a") with { Modified = new DateTimeOffset(1979, 12, 31, 0, 0, 0, TimeSpan.Zero) }]));
        Assert.Equal(["kept.zip"], Directory.EnumerateFiles(_folder).Select(Path.GetFileName));
        Assert.Equal("sentinel", File.ReadAllText(Path.Combine(_folder, "kept.zip")));
    }
}
