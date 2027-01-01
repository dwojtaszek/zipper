using System.Diagnostics;
using PstBuilder.Ltp;
using PstBuilder.Messaging;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using Builder = RecursiveAI.OneMail.Pst.Messaging.PstBuilder;

namespace RawPstCandidates;

internal static class Program
{
    private static readonly Guid Common = new("00062008-0000-0000-c000-000000000046");
    private static readonly DateTime Start = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    private static void Main(string[] args)
    {
        byte[] draft = File.ReadAllBytes("draft.zip");
        if (Directory.EnumerateFiles(".", "*.pst").Any())
        {
            throw new IOException("Use a new fixture directory.");
        }

        if (args is ["--batch", "one" or "builder"])
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                string name = FormattableString.Invariant($"batch-{i}.pst");
                Write(i % 2 == 0 ? "A" : "B", draft, "full-", 500, args[1] == "one" ? name : null, args[1] == "builder" ? name : null);
            }

            timer.Stop();
            using var process = Process.GetCurrentProcess();
            Console.WriteLine(FormattableString.Invariant($"100 stores: {timer.ElapsedMilliseconds} ms, peak {process.PeakWorkingSet64} bytes"));
            return;
        }

        foreach (string owner in new[] { "A", "B" })
        {
            WritePair(owner, draft, "", 4);
            WritePair(owner, draft, "full-", 500);
        }

        WritePair("A", draft, "empty-", 4);
    }

    private static void WritePair(string owner, byte[] draft, string prefix, int count)
        => Write(owner, draft, prefix, count, prefix + "one-" + owner + ".pst", prefix + "builder-" + owner + ".pst");

    private static void Write(string owner, byte[] draft, string prefix, int count, string? onePath, string? builderPath)
    {
        using var one = onePath is null ? null : Builder.Create(onePath, new PstBuilderOptions
        {
            DisplayName = owner,
            StoreId = new Guid(owner == "A" ? "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa" : "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            Timestamp = new DateTimeOffset(Start),
        });
        var inbox = one?.IpmSubtree.CreateFolder("Inbox", "IPF.Note");
        var sent = one?.IpmSubtree.CreateFolder("Sent Items", "IPF.Note");
        using var session = builderPath is null ? null : PstExportSession.Create(builderPath, owner);
        for (int i = 1; i <= count; i++)
        {
            var item = Message(i, draft);
            if (prefix == "empty-")
            {
                item.NamedProperties.Clear();
            }

            bool outbound = item.SenderName == owner;
            var copy = one is null ? null : CopyToOneMail(item);
            session?.AddMessage(outbound ? "Sent Items" : "Inbox", item);
            (outbound ? sent : inbox)?.AddMessage(copy!);
        }

        one?.Complete();
        session?.Complete();
        foreach (var defect in one?.Defects ?? [])
        {
            if (defect.Kind != PstWriteDefectKind.PropertyAdded)
            {
                throw new InvalidDataException(defect.ToString());
            }
        }
    }

    private static MessageItem Message(int i, byte[] draft)
    {
        int receipt = i - 4;
        string sender = i == 2 || (receipt > 0 && receipt % 2 == 1) ? "B" : "A";
        string to = sender == "A" ? "B" : "A";
        var date = Start.AddMinutes(receipt > 0 ? -receipt : i);
        var item = new MessageItem
        {
            Subject = "R17 東京 Αθήνα",
            Body = "Łódź Αθήνα Москва 東京 한국 ไทย हिन्दी বাংলা தமிழ் é שלום",
            SenderName = sender,
            SenderEmail = sender + "@example.test",
            DisplayTo = to,
            SubmitTimeUtc = date,
            DeliveryTimeUtc = date.AddSeconds(5),
            CreationTimeUtc = date,
            LastModificationTimeUtc = date,
        };
        item.Recipients.Add(new RecipientItem { DisplayName = to, AddressType = "SMTP", EmailAddress = to + "@example.test", RecipientType = 1 });
        if (receipt > 0)
        {
            item.Subject = FormattableString.Invariant($"Delivery receipt {receipt}");
            item.Body = FormattableString.Invariant($"Received shipment {receipt} at the north warehouse. Please file the signed receipt.");
            item.Properties.Add(Property.Unicode(0x1035, FormattableString.Invariant($"<receipt{receipt}@example.test>")));
            return item;
        }

        item.NamedProperties.Add(NamedProperty.Bool(Common, 0x8503, false));
        item.Properties.Add(Property.Unicode(0x1035, Id(i)));
        item.Properties.Add(Property.Unicode(0x007d, FormattableString.Invariant($"Date: Thu, 01 Jan 2026 14:3{i}:00 +0530\r\nMessage-ID: {Id(i)}\r\n")));
        item.Properties.Add(Property.Unicode(0x0070, "R17"));
        string suffix = i switch
        {
            1 => "",
            2 => "0000100002",
            3 => "00001000020000200003",
            _ => "0000300004",
        };
        item.Properties.Add(Property.Binary(0x0071, Convert.FromHexString("0101DC7B01000102030405060708090A0B0C0D0E0F10" + suffix)));
        item.Properties.Add(Property.Int32(0x3fde, 65001));
        if (i == 1)
        {
            item.Attachments.Add(new AttachmentItem { FileName = "draft.zip", Content = draft, MimeType = "application/zip" });
        }
        else
        {
            item.Properties.Add(Property.Unicode(0x1042, Id(i == 3 ? 2 : 1)));
            item.Properties.Add(Property.Unicode(0x1039, i == 3 ? Id(1) + " " + Id(2) : Id(1)));
        }

        return item;
    }

    private static string Id(int i) => FormattableString.Invariant($"<m{i}@example.test>");

    private static MapiMessage CopyToOneMail(MessageItem item)
    {
        var message = new MapiMessage(null);
        foreach (var property in item.Properties)
        {
            Add(message, property);
        }

        Add(message, Property.Unicode(0x001a, "IPM.Note"));
        Add(message, Property.Unicode(0x0037, item.Subject));
        Add(message, Property.Unicode(0x1000, item.Body));
        Add(message, Property.Unicode(0x0c1a, item.SenderName));
        Add(message, Property.Unicode(0x0c1f, item.SenderEmail));
        Add(message, Property.Time(0x0039, item.SubmitTimeUtc));
        Add(message, Property.Time(0x0e06, item.DeliveryTimeUtc));
        Add(message, Property.Time(0x3007, item.CreationTimeUtc));
        Add(message, Property.Time(0x3008, item.LastModificationTimeUtc));
        if (item.NamedProperties.Count > 0)
        {
            // OneMail expects a single byte for the named Boolean.
            message.Properties.Set(MapiProperty.Create(new MapiTag(0x8000, 11), [0], new MapiNamedProperty(Common, 0x8503)));
        }

        var recipient = new MapiRecipient(message);
        Add(recipient, Property.Unicode(0x3001, item.DisplayTo));
        Add(recipient, Property.Unicode(0x3003, item.Recipients[0].EmailAddress));
        Add(recipient, Property.Int32(0x0c15, 1));
        message.AddRecipient(recipient);
        foreach (var file in item.Attachments)
        {
            var attachment = new MapiAttachment(message);
            Add(attachment, Property.Int32(0x3705, 1));
            Add(attachment, Property.Unicode(0x3707, file.FileName));
            Add(attachment, Property.Binary(0x3701, file.Content));
            message.AddAttachment(attachment);
        }

        return message;
    }

    private static void Add(MapiObject target, Property property)
        => target.Properties.Set(MapiProperty.Create(new MapiTag(property.PropId, (ushort)property.Type), property.Data, null));
}
