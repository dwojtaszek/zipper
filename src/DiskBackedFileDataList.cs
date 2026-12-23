using System.Collections;
using System.Text;
using Zipper.Emails;

namespace Zipper;

internal sealed class DiskBackedFileDataList : IReadOnlyList<FileData>, IDisposable
{
    private readonly string tempFilePath;
    private FileStream? writeStream;
    private BinaryWriter? writer;
    private int count;
    private readonly Lock syncRoot = new();

    public DiskBackedFileDataList()
    {
        this.tempFilePath = Path.Combine(Path.GetTempPath(), "zipper-" + Guid.NewGuid().ToString("N") + ".tmp");
        this.writeStream = new FileStream(this.tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 262144, FileOptions.DeleteOnClose);
        this.writer = new BinaryWriter(this.writeStream, Encoding.UTF8, leaveOpen: true);
    }

    public int Count => this.count;

    public FileData this[int index] => throw new NotSupportedException("DiskBackedFileDataList only supports sequential enumeration.");

    public void Add(FileData data)
    {
        lock (this.syncRoot)
        {
            ObjectDisposedException.ThrowIf(this.writer is null, this);
            FileDataSerializer.Serialize(this.writer, data);
            this.count++;
        }
    }

    public IEnumerator<FileData> GetEnumerator()
    {
        FileStream readStream;
        int snapshotCount;
        lock (this.syncRoot)
        {
            ObjectDisposedException.ThrowIf(this.writer is null, this);
            this.writer.Flush();
            this.writeStream?.Flush();
            snapshotCount = this.count;
            readStream = new FileStream(this.tempFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262144);
        }

        return new SnapshotEnumerator(readStream, snapshotCount);
    }

    private sealed class SnapshotEnumerator : IEnumerator<FileData>
    {
        private readonly FileStream readStream;
        private readonly BinaryReader reader;
        private readonly int snapshotCount;
        private int index;
        private FileData? current;

        public SnapshotEnumerator(FileStream readStream, int snapshotCount)
        {
            this.readStream = readStream;
            this.reader = new BinaryReader(readStream, Encoding.UTF8);
            this.snapshotCount = snapshotCount;
        }

        public FileData Current => this.current ?? throw new InvalidOperationException("Enumeration has not started.");

        object IEnumerator.Current => this.Current;

        public bool MoveNext()
        {
            bool hasNext = this.index < this.snapshotCount;
            if (hasNext)
            {
                this.current = FileDataSerializer.Deserialize(this.reader);
                this.index++;
            }

            return hasNext;
        }

        public void Reset() => throw new NotSupportedException();

        public void Dispose()
        {
            this.reader.Dispose();
            this.readStream.Dispose();
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    public void Dispose()
    {
        lock (this.syncRoot)
        {
            this.writer?.Dispose();
            this.writeStream?.Dispose();
            this.writer = null;
            this.writeStream = null;

            try
            {
                if (File.Exists(this.tempFilePath))
                {
                    File.Delete(this.tempFilePath);
                }
            }
            catch
            {
                // Ignore
            }
        }
    }
}

/// <summary>
/// Serializes metadata-only projections of <see cref="FileData"/> for temporary disk-backed spooling.
/// Heavy payload byte arrays (Native file content, Attachment content, and Email Body) are
/// intentionally omitted to minimize memory consumption and spooling disk I/O.
/// Downstream consumers (load file composers, audit writers, manifest writers) consume only
/// metadata properties (<see cref="FileData.DataLength"/>), Attachment filenames, lengths and
/// requested hashes, and Email address/subject/date fields.
/// </summary>
internal static class FileDataSerializer
{
    private const ushort FlagHash = 1 << 0;
    private const ushort FlagHashes = 1 << 1;
    private const ushort FlagAttachments = 1 << 2;
    private const ushort FlagEmail = 1 << 3;
    private const ushort FlagControlOverride = 1 << 4;
    private const ushort FlagBatesOverride = 1 << 5;
    private const ushort FlagSourceMeta = 1 << 6;
    private const ushort FlagRedactedImage = 1 << 7;
    private const ushort FlagRedactedText = 1 << 8;
    private const ushort FlagTextRel = 1 << 9;
    private const ushort FlagImageRel = 1 << 10;
    private const ushort FlagNativeOverride = 1 << 11;
    private const ushort FlagRedactionReason = 1 << 12;

    public static void Serialize(BinaryWriter writer, FileData data)
    {
        var wi = data.WorkItem;
        writer.Write(wi.Index);
        writer.Write(wi.FolderNumber);
        writer.Write(wi.FolderName ?? string.Empty);
        writer.Write(wi.FileName ?? string.Empty);
        writer.Write(wi.FilePathInZip ?? string.Empty);
        writer.Write(wi.FileType ?? string.Empty);
        writer.Write(data.DataLength);
        writer.Write(data.PageCount);

        var attachmentMetadata = data.GetAttachmentMetadata();
        ushort flags = 0;
        if (!string.IsNullOrEmpty(data.Hash)) flags |= FlagHash;
        if (data.Hashes is not null) flags |= FlagHashes;
        if (attachmentMetadata.Count > 0) flags |= FlagAttachments;
        if (data.Email is not null) flags |= FlagEmail;
        if (!string.IsNullOrEmpty(wi.ControlNumberOverride)) flags |= FlagControlOverride;
        if (!string.IsNullOrEmpty(wi.BatesNumberOverride)) flags |= FlagBatesOverride;
        if (wi.SourceMetadata is not null) flags |= FlagSourceMeta;
        if (data.RedactedImageRelPath is not null) flags |= FlagRedactedImage;
        if (data.RedactedTextRelPath is not null) flags |= FlagRedactedText;
        if (data.TextRelPath is not null) flags |= FlagTextRel;
        if (data.ImageRelPath is not null) flags |= FlagImageRel;
        if (data.NativePathOverride is not null) flags |= FlagNativeOverride;
        if (data.RedactionReason is not null) flags |= FlagRedactionReason;
        writer.Write(flags);

        if ((flags & FlagHash) != 0)
        {
            writer.Write(data.Hash);
        }

        if ((flags & FlagHashes) != 0)
        {
            writer.Write(data.Hashes!.Count);
            foreach (var kvp in data.Hashes)
            {
                writer.Write((int)kvp.Key);
                writer.Write(kvp.Value);
            }
        }

        if ((flags & FlagAttachments) != 0)
        {
            writer.Write(attachmentMetadata.Count);
            foreach (var attachment in attachmentMetadata)
            {
                writer.Write(attachment.FileName ?? string.Empty);
                writer.Write(attachment.Length);
                writer.Write(attachment.Hashes is not null);
                if (attachment.Hashes is not null)
                {
                    writer.Write(attachment.Hashes.Count);
                    foreach (var (algorithm, hash) in attachment.Hashes)
                    {
                        writer.Write((int)algorithm);
                        writer.Write(hash);
                    }
                }
            }
        }

        if ((flags & FlagEmail) != 0)
        {
            var email = data.Email!;
            writer.Write(email.To ?? string.Empty);
            writer.Write(email.From ?? string.Empty);
            writer.Write(email.Subject ?? string.Empty);
            writer.Write(email.SentDate.Ticks);
            writer.Write(email.UtcOffset.Ticks);
            writer.Write(email.Cc is not null);
            if (email.Cc is not null) writer.Write(email.Cc);
            writer.Write(email.MessageId is not null);
            if (email.MessageId is not null) writer.Write(email.MessageId);
            writer.Write(email.InReplyTo is not null);
            if (email.InReplyTo is not null) writer.Write(email.InReplyTo);
            writer.Write(email.References is not null);
            if (email.References is not null) writer.Write(email.References);
            writer.Write(email.ThreadId is not null);
            if (email.ThreadId is not null) writer.Write(email.ThreadId);
            writer.Write(email.IsInclusive.HasValue);
            if (email.IsInclusive.HasValue) writer.Write(email.IsInclusive.Value);
            writer.Write(email.ThreadParentId is not null);
            if (email.ThreadParentId is not null) writer.Write(email.ThreadParentId);
        }

        if ((flags & FlagControlOverride) != 0) writer.Write(wi.ControlNumberOverride!);
        if ((flags & FlagBatesOverride) != 0) writer.Write(wi.BatesNumberOverride!);

        if ((flags & FlagSourceMeta) != 0)
        {
            writer.Write(wi.SourceMetadata!.Count);
            foreach (var kvp in wi.SourceMetadata)
            {
                writer.Write(kvp.Key);
                writer.Write(kvp.Value);
            }
        }

        if ((flags & FlagRedactedImage) != 0) writer.Write(data.RedactedImageRelPath!);
        if ((flags & FlagRedactedText) != 0) writer.Write(data.RedactedTextRelPath!);
        if ((flags & FlagTextRel) != 0) writer.Write(data.TextRelPath!);
        if ((flags & FlagImageRel) != 0) writer.Write(data.ImageRelPath!);
        if ((flags & FlagNativeOverride) != 0) writer.Write(data.NativePathOverride!);
        if ((flags & FlagRedactionReason) != 0) writer.Write(data.RedactionReason!);
    }

    public static FileData Deserialize(BinaryReader reader)
    {
        var index = reader.ReadInt64();
        var folderNumber = reader.ReadInt32();
        var folderName = reader.ReadString();
        var fileName = reader.ReadString();
        var filePathInZip = reader.ReadString();
        var fileType = reader.ReadString();
        var dataLength = reader.ReadInt32();
        var pageCount = reader.ReadInt32();
        var flags = reader.ReadUInt16();

        var hash = (flags & FlagHash) != 0 ? reader.ReadString() : string.Empty;

        IReadOnlyDictionary<Config.HashAlgorithm, string>? hashes = null;
        if ((flags & FlagHashes) != 0)
        {
            var count = reader.ReadInt32();
            var dict = new Dictionary<Config.HashAlgorithm, string>(count);
            for (int i = 0; i < count; i++)
            {
                var algo = (Config.HashAlgorithm)reader.ReadInt32();
                var value = reader.ReadString();
                dict[algo] = value;
            }

            hashes = dict;
        }

        var attachmentMetadata = Array.Empty<FileAttachmentMetadata>();
        if ((flags & FlagAttachments) != 0)
        {
            var attachmentCount = reader.ReadInt32();
            attachmentMetadata = new FileAttachmentMetadata[attachmentCount];
            for (int i = 0; i < attachmentCount; i++)
            {
                var attFilename = reader.ReadString();
                int attachmentLength = reader.ReadInt32();
                IReadOnlyDictionary<Config.HashAlgorithm, string>? attachmentHashes = null;
                if (reader.ReadBoolean())
                {
                    var hashCount = reader.ReadInt32();
                    var attHashesDict = new Dictionary<Config.HashAlgorithm, string>(hashCount);
                    for (int hashIndex = 0; hashIndex < hashCount; hashIndex++)
                    {
                        var algorithm = (Config.HashAlgorithm)reader.ReadInt32();
                        attHashesDict[algorithm] = reader.ReadString();
                    }

                    attachmentHashes = attHashesDict;
                }

                attachmentMetadata[i] = new FileAttachmentMetadata(attFilename, attachmentLength, attachmentHashes);
            }
        }

        (string filename, byte[] content)? attachment = attachmentMetadata.Length > 0
            ? (attachmentMetadata[0].FileName, Array.Empty<byte>())
            : null;

        Email? email = null;
        if ((flags & FlagEmail) != 0)
        {
            var to = reader.ReadString();
            var from = reader.ReadString();
            var subject = reader.ReadString();
            var sentDateTicks = reader.ReadInt64();
            var sentDateOffsetTicks = reader.ReadInt64();
            string? cc = reader.ReadBoolean() ? reader.ReadString() : null;
            string? messageId = reader.ReadBoolean() ? reader.ReadString() : null;
            string? inReplyTo = reader.ReadBoolean() ? reader.ReadString() : null;
            string? references = reader.ReadBoolean() ? reader.ReadString() : null;
            string? threadId = reader.ReadBoolean() ? reader.ReadString() : null;
            bool? isInclusive = reader.ReadBoolean() ? reader.ReadBoolean() : null;
            string? threadParentId = reader.ReadBoolean() ? reader.ReadString() : null;

            email = new Email
            {
                To = to,
                From = from,
                Subject = subject,
                SentDate = new DateTime(sentDateTicks, DateTimeKind.Utc),
                UtcOffset = TimeSpan.FromTicks(sentDateOffsetTicks),
                Cc = cc,
                MessageId = messageId,
                InReplyTo = inReplyTo,
                References = references,
                ThreadId = threadId,
                IsInclusive = isInclusive,
                ThreadParentId = threadParentId,
            };
        }

        var controlNumberOverride = (flags & FlagControlOverride) != 0 ? reader.ReadString() : null;
        var batesNumberOverride = (flags & FlagBatesOverride) != 0 ? reader.ReadString() : null;

        IReadOnlyDictionary<string, string>? sourceMetadata = null;
        if ((flags & FlagSourceMeta) != 0)
        {
            var metadataCount = reader.ReadInt32();
            var metadata = new Dictionary<string, string>(metadataCount, StringComparer.Ordinal);
            for (int i = 0; i < metadataCount; i++)
            {
                metadata[reader.ReadString()] = reader.ReadString();
            }

            sourceMetadata = metadata;
        }

        var redactedImageRelPath = (flags & FlagRedactedImage) != 0 ? reader.ReadString() : null;
        var redactedTextRelPath = (flags & FlagRedactedText) != 0 ? reader.ReadString() : null;
        var textRelPath = (flags & FlagTextRel) != 0 ? reader.ReadString() : null;
        var imageRelPath = (flags & FlagImageRel) != 0 ? reader.ReadString() : null;
        var nativePathOverride = (flags & FlagNativeOverride) != 0 ? reader.ReadString() : null;
        var redactionReason = (flags & FlagRedactionReason) != 0 ? reader.ReadString() : null;

        return new FileData
        {
            WorkItem = new FileWorkItem
            {
                Index = index,
                FolderNumber = folderNumber,
                FolderName = folderName,
                FileName = fileName,
                FilePathInZip = filePathInZip,
                FileType = fileType,
                ControlNumberOverride = controlNumberOverride,
                BatesNumberOverride = batesNumberOverride,
                SourceMetadata = sourceMetadata
            },
            DataLength = dataLength,
            PageCount = pageCount,
            Hash = hash,
            Hashes = hashes,
            Attachment = attachment,
            AttachmentLength = attachmentMetadata.Length > 0 ? attachmentMetadata[0].Length : 0,
            AttachmentMetadata = attachmentMetadata,
            Email = email,
            RedactedImageRelPath = redactedImageRelPath,
            RedactedTextRelPath = redactedTextRelPath,
            TextRelPath = textRelPath,
            ImageRelPath = imageRelPath,
            NativePathOverride = nativePathOverride,
            RedactionReason = redactionReason,
        };
    }
}
