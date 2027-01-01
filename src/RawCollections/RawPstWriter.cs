using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Meziantou.Framework.Email.Mapi;
using Meziantou.Framework.Email.Storage;

namespace Zipper.RawCollections;

/// <summary>One mailbox copy of a logical message.</summary>
internal sealed record RawPstItem(RawMessage Message, bool Sent, IReadOnlyList<(string FileName, byte[] Content)> Attachments);

/// <summary>A Unicode PST with an Inbox and Sent Items (#1839).</summary>
internal static class RawPstWriter
{
    /// <param name="now">The store's own timestamp. It is not an activity record.</param>
    internal static void Write(Stream output, RawPerson owner, Guid storeId, DateTime now, IEnumerable<RawPstItem> items, bool threading)
    {
        using var writer = PstWriter.Create(output, new PstWriterOptions { DisplayName = owner.Name, StoreId = storeId, Now = now }, leaveOpen: true);
        var inbox = writer.RootFolder.CreateFolder("Inbox", "IPF.Note");
        var sent = writer.RootFolder.CreateFolder("Sent Items", "IPF.Note");
        foreach (var item in items)
        {
            (item.Sent ? sent : inbox).AddItem(Build(item, owner, threading));
        }

        writer.Complete();
    }

    /// <summary>MS-OXOMSG 2.2.1.3: a 22-byte header for the thread, then 5 bytes per reply level.</summary>
    internal static byte[] ConversationIndex(RawMessage message)
    {
        RawMessage[] thread = [.. RawEmlWriter.Ancestors(message), message];
        long start = thread[0].Sent.UtcDateTime.ToFileTimeUtc();
        var index = new byte[22 + (5 * (thread.Length - 1))];
        Span<byte> time = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(time, start);
        time[..6].CopyTo(index);
        SHA256.HashData(Encoding.UTF8.GetBytes(thread[0].Id)).AsSpan(0, 16).CopyTo(index.AsSpan(6));
        for (int level = 1; level < thread.Length; level++)
        {
            long delta = Math.Max(0, thread[level].Sent.UtcDateTime.ToFileTimeUtc() - start);
            bool far = (delta & 0x00FE_0000_0000_0000) != 0;
            var block = index.AsSpan(22 + (5 * (level - 1)), 5);
            BinaryPrimitives.WriteUInt32BigEndian(block, (far ? 0x8000_0000u : 0) | (uint)((delta >> (far ? 23 : 18)) & 0x7FFF_FFFF));
            block[4] = SHA256.HashData(Encoding.UTF8.GetBytes(thread[level].Id))[0];
        }

        return index;
    }

    private static MapiMessageBuilder Build(RawPstItem item, RawPerson owner, bool threading)
    {
        var message = item.Message;
        var sent = message.Sent.UtcDateTime;
        var arrived = item.Sent ? sent : message.Delivered.UtcDateTime;
        bool reply = threading && message.Quoted is not null;

        var headers = new StringBuilder()
            .Append("Date: ").Append(message.Sent.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture))
            .Append(message.Sent.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", string.Empty, StringComparison.Ordinal))
            .Append("\r\nMessage-ID: <").Append(message.Id).Append(">\r\n");

        string body = message.Body;
        if (message.Quoted is { } quoted)
        {
            body += FormattableString.Invariant($"\r\n\r\nOn {quoted.Sent:yyyy-MM-dd HH:mm zzz}, {quoted.From.Name} wrote:\r\n> ")
                + quoted.Body.ReplaceLineEndings("\r\n> ");
        }

        var built = new MapiMessageBuilder
        {
            Subject = message.Subject,
            Body = body.ReplaceLineEndings("\r\n"),
            ConversationTopic = threading ? RawEmlWriter.Ancestors(message).FirstOrDefault()?.Subject ?? message.Subject : message.Subject,
            SenderName = message.From.Name,
            SenderEmailAddress = message.From.Address,
            SenderAddressType = "SMTP",
            ClientSubmitTime = sent,
            MessageDeliveryTime = arrived,
            CreationTime = arrived,
            LastModificationTime = arrived,
            InternetMessageId = $"<{message.Id}>",
        };
        if (reply)
        {
            built.InReplyToId = $"<{message.Quoted!.Id}>";
            built.InternetReferences = RawEmlWriter.References(message);
            headers.Append("In-Reply-To: ").Append(built.InReplyToId).Append("\r\nReferences: ").Append(built.InternetReferences).Append("\r\n");
        }

        if (!item.Sent)
        {
            // PidTagReceivedBy name, address type and address: whose mailbox took delivery.
            built.Properties.Set(new MapiPropertyTag(0x0040, MapiPropertyType.Unicode), owner.Name);
            built.Properties.Set(new MapiPropertyTag(0x0075, MapiPropertyType.Unicode), "SMTP");
            built.Properties.Set(new MapiPropertyTag(0x0076, MapiPropertyType.Unicode), owner.Address);
        }

        built.TransportMessageHeaders = headers.ToString();
        foreach (var person in message.To)
        {
            built.Recipients.Add(new MapiRecipientBuilder(person.Name, person.Address));
        }

        foreach (var (name, content) in item.Attachments)
        {
            built.Attachments.Add(MapiAttachmentBuilder.FromContent(name, content, RawEmlWriter.ContentType(name)));
        }

        if (threading)
        {
            built.Properties.Set(new MapiPropertyTag(0x0071, MapiPropertyType.Binary), ConversationIndex(message));
        }

        built.Properties.Set(new MapiPropertyTag(0x3fde, MapiPropertyType.Integer32), 65001);

        // Without one named property the library writes a name-to-id map that libpff rejects.
        var reminder = new MapiNamedProperty(new Guid("00062008-0000-0000-c000-000000000046"), 0x8503);
        built.Properties.Set(reminder, MapiPropertyType.Boolean, value: false);
        return built;
    }
}
