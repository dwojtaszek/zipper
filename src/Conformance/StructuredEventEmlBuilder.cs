using System.IO.Compression;
using System.Text;
using Zipper.Emails;
using Zipper.LoadFiles;

namespace Zipper.Conformance;

/// <summary>
/// Shared builder for structured-event-in-EML conformance bundles (reused by RSMF and GenAI suites).
/// </summary>
internal static class StructuredEventEmlBuilder
{
    private static readonly DateTime FixedUtc = new(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset FixedZipTime = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal static byte[] BuildZip(IReadOnlyList<(string Name, byte[] Bytes)> entries, DateTimeOffset? time = null)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
                entry.LastWriteTime = time ?? FixedZipTime;
                entry.ExternalAttributes = 0;
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return buffer.ToArray();
    }

    internal static byte[] BuildEnvelope(
        int seed,
        string subject,
        string body,
        string attachmentName,
        byte[] attachmentBytes,
        IReadOnlyList<(string Name, string Value)> extraHeaders)
    {
#pragma warning disable S2245 // Synthetic conformance metadata and MIME boundaries consume only this replay seed.
        var random = new Random(seed);
#pragma warning restore S2245
        var email = new Email
        {
            From = "conformance@example.invalid",
            To = "archive@example.invalid",
            Subject = subject,
            SentDate = FixedUtc,
            Body = body,
        };
        var attachment = new EmailAttachment
        {
            FileName = attachmentName,
            Content = attachmentBytes,
            ContentType = ContentTypeHelper.GetContentTypeForExtension(Path.GetExtension(attachmentName)),
        };
        var baseEml = EmailSerializer.ToEml(email, attachment, random);
        var headerBlock = new StringBuilder();
        foreach (var (name, value) in extraHeaders)
        {
            headerBlock.Append(name).Append(": ").Append(value).Append("\r\n");
        }
        var prefix = Encoding.UTF8.GetBytes(headerBlock.ToString());
        var combined = new byte[prefix.Length + baseEml.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(baseEml, 0, combined, prefix.Length, baseEml.Length);
        return combined;
    }

    internal static byte[] BuildDat(string[] columns, IReadOnlyList<string[]> rows)
    {
        var serializer = new DatSerializer();
        var sb = new StringBuilder("\uFEFF").Append(serializer.RenderHeader(columns)).Append("\r\n");
        foreach (var row in rows)
        {
            sb.Append(serializer.RenderRecord(new LoadFileRecord { Columns = columns, Values = row })).Append("\r\n");
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}
