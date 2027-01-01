using System.Buffers.Binary;
using Meziantou.Framework.Email.Storage;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawPstWriterTests
{
    private static readonly RawRenderer Renderer = new(RawMatter.Load("corporate-discovery"), 42, ["+05:30", "America/New_York"]);

    private static byte[] Store()
    {
        var reply = Renderer.Message("A07", true, "en");
        var first = Renderer.Message("A02", true, "en");
        using var output = new MemoryStream();
        RawPstWriter.Write(
            output,
            new RawPerson("o", "Owner", "owner@halvard.example", "UTC"),
            new Guid(1, 0, 0, new byte[8]),
            new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            [new RawPstItem(first, Sent: true, [("draft.bin", new byte[] { 1, 2, 3 })]), new RawPstItem(reply, Sent: false, [])],
            threading: true);
        return output.ToArray();
    }

    [Fact]
    public void Store_ReplaysByteForByte_AndReopensWithBothFolders()
    {
        var bytes = Store();

        Assert.Equal(bytes, Store());
        using var file = PstFile.Open(bytes);
        var folders = file.Store.IpmSubtree!.Folders.ToDictionary(folder => folder.DisplayName!, folder => folder.EnumerateItems().Count());
        Assert.Equal(1, folders["Inbox"]);
        Assert.Equal(1, folders["Sent Items"]);
        var address = new Meziantou.Framework.Email.Mapi.MapiPropertyTag(0x0076, Meziantou.Framework.Email.Mapi.MapiPropertyType.Unicode);
        var delivered = file.Store.IpmSubtree!.Folders.Single(folder => folder.DisplayName == "Inbox").EnumerateItems().Single();
        Assert.Equal("owner@halvard.example", delivered.Properties.GetValueOrDefault<string>(address.Id));
    }

    [Fact]
    public void ConversationIndex_ChildExtendsParentWithTheElapsedTime()
    {
        var reply = Renderer.Message("A07", true, "en");
        var parent = reply.Quoted!;

        var child = RawPstWriter.ConversationIndex(reply);
        var above = RawPstWriter.ConversationIndex(parent);

        Assert.Equal(above.Length + 5, child.Length);
        Assert.Equal(above, child[..above.Length]);
        Assert.Equal(1, child[0]);
        var root = parent;
        while (root.Quoted is { } older)
        {
            root = older;
        }

        long elapsed = reply.Sent.UtcDateTime.ToFileTimeUtc() - root.Sent.UtcDateTime.ToFileTimeUtc();
        uint block = BinaryPrimitives.ReadUInt32BigEndian(child.AsSpan(above.Length));
        Assert.Equal(elapsed >> 18, block);
    }
}
