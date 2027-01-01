using System.Diagnostics;
using Meziantou.Framework.Email.Mapi;
using Meziantou.Framework.Email.Storage;

namespace RawPst;

internal static class Program
{
    private static readonly DateTime Start = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    private static void Main(string[] args)
    {
        byte[] draft = File.ReadAllBytes("draft.zip");
        if (args is ["--batch"])
        {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                WriteStore(FormattableString.Invariant($"batch-{i}"), i % 2 == 0 ? "A" : "B", draft, routineCount: 496);
            }

            timer.Stop();
            using var process = Process.GetCurrentProcess();
            Console.WriteLine(FormattableString.Invariant($"100 stores: {timer.ElapsedMilliseconds} ms, peak {process.PeakWorkingSet64} bytes"));
            return;
        }

        WriteStore("wrong-reminder", "A", draft);
        WriteStore("A", "A", draft);
        WriteStore("B", "B", draft);
        WriteStore("full-A", "A", draft, routineCount: 496);
        WriteStore("full-B", "B", draft, routineCount: 496);
        WriteStore("empty-map", "A", draft);
        WriteStore("wrong-parent", "A", draft);
        WriteStore("wrong-attachment", "A", [.. draft, 0]);
    }

    private static void WriteStore(string name, string owner, byte[] draft, int routineCount = 0)
    {
        using var output = File.Open(name + ".pst", FileMode.CreateNew);
        using var writer = PstWriter.Create(output, new PstWriterOptions
        {
            DisplayName = owner,
            StoreId = new Guid(owner == "A" ? 1 : 2, 0, 0, new byte[8]),
            Now = Start.AddHours(1),
        }, leaveOpen: true);
        var inbox = writer.RootFolder.CreateFolder("Inbox", "IPF.Note");
        var sent = writer.RootFolder.CreateFolder("Sent Items", "IPF.Note");
        for (int i = 1; i <= 4; i++)
        {
            string from = i == 2 ? "B" : "A";
            string to = from == "A" ? "B" : "A";
            var date = Start.AddMinutes(i);
            var message = new MapiMessageBuilder
            {
                Subject = "R17 東京 Αθήνα",
                Body = "Łódź Αθήνα Москва 東京 한국 ไทย हिन्दी বাংলা தமிழ் é שלום",
                ConversationTopic = "R17",
                SenderName = from,
                SenderEmailAddress = from + "@example.test",
                SenderAddressType = "SMTP",
                ClientSubmitTime = date,
                MessageDeliveryTime = date.AddSeconds(5),
                CreationTime = date,
                LastModificationTime = date,
                InternetMessageId = Id(i),
                TransportMessageHeaders = FormattableString.Invariant($"Date: Thu, 01 Jan 2026 14:3{i}:00 +0530\r\nMessage-ID: {Id(i)}\r\n"),
            };
            message.Recipients.Add(new MapiRecipientBuilder(to, to + "@example.test"));
            if (i == 1)
            {
                message.Attachments.Add(MapiAttachmentBuilder.FromContent("draft.zip", draft, "application/zip"));
            }
            else
            {
                message.InReplyToId = Id(i == 3 && name != "wrong-parent" ? 2 : 1);
                message.InternetReferences = i == 3 ? Id(1) + " " + Id(2) : Id(1);
            }

            // M3 continues M2. M4 branches directly from M1.
            string suffix = i switch
            {
                1 => "",
                2 => "0000100002",
                3 => "00001000020000200003",
                _ => "0000300004",
            };
            byte[] index = Convert.FromHexString("0101DC7B01000102030405060708090A0B0C0D0E0F10" + suffix);
            message.Properties.Set(new MapiPropertyTag(0x0071, MapiPropertyType.Binary), index);
            message.Properties.Set(new MapiPropertyTag(0x3fde, MapiPropertyType.Integer32), 65001);
            if (name != "empty-map")
            {
                var reminder = new MapiNamedProperty(new Guid("00062008-0000-0000-c000-000000000046"), 0x8503);
                message.Properties.Set(reminder, MapiPropertyType.Boolean, name == "wrong-reminder" && i == 2);
            }

            (from == owner ? sent : inbox).AddItem(message);
        }

        for (int i = 1; i <= routineCount; i++)
        {
            var date = Start.AddMinutes(-i);
            string from = i % 2 == 0 ? "A" : "B";
            string to = from == "A" ? "B" : "A";
            var message = new MapiMessageBuilder
            {
                Subject = FormattableString.Invariant($"Delivery receipt {i}"),
                Body = FormattableString.Invariant($"Received shipment {i} at the north warehouse. Please file the signed receipt."),
                SenderName = from,
                SenderEmailAddress = from + "@example.test",
                SenderAddressType = "SMTP",
                ClientSubmitTime = date,
                MessageDeliveryTime = date.AddSeconds(5),
                CreationTime = date,
                LastModificationTime = date,
                InternetMessageId = FormattableString.Invariant($"<receipt{i}@example.test>"),
            };
            message.Recipients.Add(new MapiRecipientBuilder(to, to + "@example.test"));
            (from == owner ? sent : inbox).AddItem(message);
        }

        writer.Complete();
    }

    private static string Id(int number) => FormattableString.Invariant($"<m{number}@example.test>");
}
