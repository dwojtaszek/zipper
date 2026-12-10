using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Zipper.Conformance;

internal static class ParadoxCases
{
    internal static Dictionary<string, byte[]> Build(string key, int seed)
    {
        string id = "DOC" + seed.ToString("X8", CultureInfo.InvariantCulture);
        const string volume = "Café-東京-שלום";
        return key switch
        {
            "paradox-timestamp-triad" => new()
            {
                ["native.zip"] = ZipEmail(id),
                ["delivery.dat"] = Dat(Row("Control Number", "Date Sent"), Row(id, "2024-01-04T12:00:00Z")),
            },
            "paradox-dst-excel-1900" => new()
            {
                ["calendar.dat"] = Dat(Row("Control Number", "Local Time", "Time Zone", "UTC Offset", "Excel Serial"),
                    Row(id + "-1", "2024-03-10 02:30:00", "America/New_York", "", ""),
                    Row(id + "-2", "2024-11-03 01:30:00", "America/New_York", "-04:00", ""),
                    Row(id + "-3", "2024-11-03 01:30:00", "America/New_York", "-05:00", ""),
                    Row(id + "-4", "1900-02-29", "", "", "60")),
            },
            "paradox-opt-ansi-lossy" => new()
            {
                ["delivery.dat"] = Dat(Row("Control Number", "Volume"), Row(id, volume)),
                ["delivery.opt"] = CodePagesEncodingProvider.Instance.GetEncoding(1252,
                    new EncoderReplacementFallback("?"), DecoderFallback.ExceptionFallback)!
                    .GetBytes($"{id},{volume},images/page.tif,Y,,,1\r\n"),
            },
            "paradox-unicode-bidi" => new()
            {
                ["metadata.dat"] = Dat(Row("Control Number", "Subject"), Row(id + "-1", "Caf\u00e9"),
                    Row(id + "-2", "Cafe\u0301"), Row(id + "-3", "Invoice \u202e123\u202c")),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown paradox Case Key."),
        };
    }

    private static string Row(params string[] fields) => "þ" + string.Join("þ\u0014þ", fields) + "þ\r\n";

    private static byte[] Dat(params string[] rows) => Encoding.UTF8.GetBytes("\uFEFF" + string.Concat(rows));

    private static byte[] ZipEmail(string id)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("message.eml", CompressionLevel.NoCompression);
            entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 12, 0, 0, TimeSpan.Zero);
            using var stream = entry.Open();
            stream.Write(Encoding.ASCII.GetBytes("Received: from sender.example by relay.example; Wed, 03 Jan 2024 12:00:00 +0000\r\n"
                + "Date: Tue, 02 Jan 2024 12:00:00 +0000\r\nFrom: sender@example.com\r\nTo: recipient@example.com\r\n"
                + $"Message-ID: <{id}@example.com>\r\nSubject: {id}\r\n\r\nTimestamp fixture.\r\n"));
        }
        return bytes.ToArray();
    }
}
