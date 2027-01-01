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
        Assert.Equal(["_/_/etc/passwd", "C_/x", "_con.txt", "a", "Plan.txt", "PLAN (2).txt", "Plan (3).txt/child", new string('é', 116) + ".pdf"], names);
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

    [Fact]
    public void LongNames_FitALinuxNameAndDirectoriesAreUnixDirectories()
    {
        Write("f.zip", [Item(new string('記', 200) + ".pdf")]);

        using var zip = ZipFile.OpenRead(Path.Combine(_folder, "f.zip"));
        var name = zip.Entries.Single(e => e.FullName.EndsWith(".pdf", StringComparison.Ordinal)).Name;
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name), 200, 240);
        var directory = zip.Entries.First(e => e.FullName.EndsWith('/'));
        Assert.Equal(0x41ED0010, directory.ExternalAttributes);

        // Byte 5 of a central directory header names the host that made the entry: 3 is Unix.
        var bytes = File.ReadAllBytes(Path.Combine(_folder, "f.zip"));
        var hosts = Enumerable.Range(0, bytes.Length - 46)
            .Where(i => bytes.AsSpan(i, 4).SequenceEqual("PK\u0001\u0002"u8))
            .Select(i => bytes[i + 5]);
        Assert.Contains((byte)3, hosts);
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public void RangeEndsAreHeld_NamesAreUtf8_AndTheContentReadsBack(CompressionLevel compression)
    {
        var first = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var last = new DateTimeOffset(2038, 1, 19, 3, 14, 7, TimeSpan.Zero);
        string path = Path.Combine(_folder, "g.zip");

        RawZipPackager.Write(path, ["maya@example.test"], At, [Item("é.txt") with { Modified = first }, Item("b.txt") with { Modified = last }], compression, default);

        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.All(zip.Entries, e => Assert.Equal(1, e.Open().ReadByte() >= 0 ? 1 : 0));
        }

        var bytes = File.ReadAllBytes(path);
        int central = bytes.AsSpan().IndexOf("PK\u0001\u0002"u8);
        Assert.Equal(0x0800, BitConverter.ToUInt16(bytes, central + 8) & 0x0800);
        var late = Item("a") with { Modified = last.AddSeconds(1) };
        Assert.Throws<InvalidOperationException>(() => Write("h.zip", [late]));
    }
}
