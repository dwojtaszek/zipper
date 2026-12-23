using Xunit;
using Zipper.Emails;

namespace Zipper.Tests;

public class DiskBackedFileDataListTests
{
    [Fact]
    public void RoundTrip_EmptyList_ReturnsNoElements()
    {
        using var list = new DiskBackedFileDataList();
        Assert.Empty(list);

        var enumerated = list.ToList();
        Assert.Empty(enumerated);
    }

    [Fact]
    public void RoundTrip_SerializeDeserialize_PreservesAllFields()
    {
        using var list = new DiskBackedFileDataList();

        var originalData = new FileData
        {
            WorkItem = new FileWorkItem
            {
                Index = 42,
                FolderNumber = 3,
                FolderName = "folder_003",
                FileName = "00000042.pdf",
                FilePathInZip = "folder_003/00000042.pdf"
            },
            DataLength = 1024,
            PageCount = 5,
            Hash = "abcdef1234567890",
            Attachment = ("test_attach.txt", Array.Empty<byte>()),
            Email = new Email
            {
                To = "to@example.com",
                From = "from@example.com",
                Subject = "Test Subject",
                SentDate = new DateTime(2023, 1, 1, 12, 0, 0, DateTimeKind.Utc)
            }
        };

        list.Add(originalData);

        Assert.Single(list);

        var resultList = list.ToList();
        var deserializedData = Assert.Single(resultList);

        // Compare properties
        Assert.Equal(originalData.WorkItem.Index, deserializedData.WorkItem.Index);
        Assert.Equal(originalData.WorkItem.FolderNumber, deserializedData.WorkItem.FolderNumber);
        Assert.Equal(originalData.WorkItem.FolderName, deserializedData.WorkItem.FolderName);
        Assert.Equal(originalData.WorkItem.FileName, deserializedData.WorkItem.FileName);
        Assert.Equal(originalData.WorkItem.FilePathInZip, deserializedData.WorkItem.FilePathInZip);

        Assert.Equal(originalData.DataLength, deserializedData.DataLength);
        Assert.Equal(originalData.PageCount, deserializedData.PageCount);
        Assert.Equal(originalData.Hash, deserializedData.Hash);

        Assert.True(deserializedData.Attachment.HasValue);
        Assert.Equal(originalData.Attachment.Value.filename, deserializedData.Attachment.Value.filename);

        Assert.NotNull(deserializedData.Email);
        Assert.Equal(originalData.Email.To, deserializedData.Email.To);
        Assert.Equal(originalData.Email.From, deserializedData.Email.From);
        Assert.Equal(originalData.Email.Subject, deserializedData.Email.Subject);
        Assert.Equal(originalData.Email.SentDate, deserializedData.Email.SentDate);
        Assert.Equal(originalData.Email.UtcOffset, deserializedData.Email.UtcOffset);
    }

    [Fact]
    public void RoundTrip_PreservesMultipleAttachmentMetadataWithoutPayloads()
    {
        using var list = new DiskBackedFileDataList();
        var originalData = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            Attachment = ("attachment.jpg", new byte[] { 1, 2, 3 }),
            AttachmentLength = 3,
            AttachmentPayloads =
            [
                ("attachment.jpg", new byte[] { 1, 2, 3 }),
                ("attachment.pdf", new byte[] { 4, 5, 6, 7 }),
            ],
            AttachmentMetadata =
            [
                new FileAttachmentMetadata("attachment.jpg", 3),
                new FileAttachmentMetadata("attachment.pdf", 4),
            ],
        };

        list.Add(originalData);
        var deserialized = Assert.Single(list.ToList());

        Assert.Equal(
            new[]
            {
                new FileAttachmentMetadata("attachment.jpg", 3),
                new FileAttachmentMetadata("attachment.pdf", 4),
            },
            deserialized.GetAttachmentMetadata());
        Assert.Empty(deserialized.AttachmentPayloads);
        Assert.Empty(deserialized.Attachment!.Value.content);
        Assert.Equal(3, deserialized.AttachmentLength);
    }

    [Fact]
    public void RoundTrip_PreservesEmailCc_WhenPresentSingleRecipient()
    {
        using var list = new DiskBackedFileDataList();
        var originalData = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            Email = new Email
            {
                To = "to@example.com",
                From = "from@example.com",
                Subject = "Subj",
                SentDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Cc = "cc001@example.com",
            }
        };

        list.Add(originalData);
        var deserialized = Assert.Single(list.ToList());

        Assert.NotNull(deserialized.Email);
        Assert.Equal("cc001@example.com", deserialized.Email.Cc);
    }

    [Fact]
    public void RoundTrip_PreservesEmailCc_WhenPresentMultipleRecipients()
    {
        using var list = new DiskBackedFileDataList();
        var originalData = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            Email = new Email
            {
                To = "to@example.com",
                From = "from@example.com",
                Subject = "Subj",
                SentDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Cc = "cc001@example.com, cc002@example.com, cc003@example.com",
            }
        };

        list.Add(originalData);
        var deserialized = Assert.Single(list.ToList());

        Assert.NotNull(deserialized.Email);
        Assert.Equal("cc001@example.com, cc002@example.com, cc003@example.com", deserialized.Email.Cc);
    }

    [Fact]
    public void RoundTrip_PreservesEmailCc_WhenNullOrEmpty()
    {
        using var list = new DiskBackedFileDataList();
        var dataNullCc = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            Email = new Email
            {
                To = "to@example.com",
                From = "from@example.com",
                Subject = "Subj",
                SentDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Cc = null,
            }
        };
        var dataEmptyCc = new FileData
        {
            WorkItem = new FileWorkItem { Index = 2 },
            Email = new Email
            {
                To = "to2@example.com",
                From = "from2@example.com",
                Subject = "Subj2",
                SentDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Cc = string.Empty,
            }
        };

        list.Add(dataNullCc);
        list.Add(dataEmptyCc);
        var items = list.ToList();

        Assert.Equal(2, items.Count);
        Assert.Null(items[0].Email!.Cc);
        Assert.Equal(string.Empty, items[1].Email!.Cc);
    }

    [Fact]
    public void RoundTrip_PreservesThreadingFields_WhenPresent()
    {
        using var list = new DiskBackedFileDataList();
        var originalData = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            Email = new Email
            {
                To = "to@example.com",
                From = "from@example.com",
                Subject = "Threading Test",
                SentDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Cc = "cc@example.com",
                MessageId = "<msg001@example.com>",
                InReplyTo = "<parent001@example.com>",
                References = "<root001@example.com> <parent001@example.com>",
                ThreadId = "DOC00000001",
                IsInclusive = true,
                ThreadParentId = "DOC00000001",
            }
        };

        list.Add(originalData);
        var deserialized = Assert.Single(list.ToList());

        Assert.NotNull(deserialized.Email);
        Assert.Equal("<msg001@example.com>", deserialized.Email.MessageId);
        Assert.Equal("<parent001@example.com>", deserialized.Email.InReplyTo);
        Assert.Equal("<root001@example.com> <parent001@example.com>", deserialized.Email.References);
        Assert.Equal("DOC00000001", deserialized.Email.ThreadId);
        Assert.True(deserialized.Email.IsInclusive);
        Assert.Equal("DOC00000001", deserialized.Email.ThreadParentId);
    }

    [Fact]
    public void RoundTrip_PreservesAttachmentLength_WithoutSpoolingFullPayload()
    {
        using var list = new DiskBackedFileDataList();
        var attachmentContent = new byte[158];
        Array.Fill(attachmentContent, (byte)0xAB);

        var originalData = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            Attachment = ("document.pdf", attachmentContent),
        };

        list.Add(originalData);
        var deserialized = Assert.Single(list.ToList());

        Assert.True(deserialized.Attachment.HasValue);
        Assert.Equal("document.pdf", deserialized.Attachment.Value.filename);
        Assert.Equal(158, deserialized.AttachmentLength);
        // Payload in deserialized Attachment is empty to conserve memory/spool disk footprint
        Assert.Empty(deserialized.Attachment.Value.content);
    }

    [Fact]
    public void RoundTrip_NullAndEmptyValues_PreservedProperly()
    {
        using var list = new DiskBackedFileDataList();

        var originalData = new FileData
        {
            WorkItem = new FileWorkItem
            {
                Index = 1,
                FolderNumber = 1,
                FolderName = "",
                FileName = null!,
                FilePathInZip = ""
            },
            DataLength = 0,
            PageCount = 0,
            Hash = null!,
            Attachment = null,
            Email = null
        };

        list.Add(originalData);

        var resultList = list.ToList();
        var deserializedData = Assert.Single(resultList);

        Assert.Equal("", deserializedData.WorkItem.FolderName);
        Assert.Equal("", deserializedData.WorkItem.FileName);
        Assert.Equal("", deserializedData.WorkItem.FilePathInZip);
        Assert.Equal("", deserializedData.Hash);
        Assert.False(deserializedData.Attachment.HasValue);
        Assert.Null(deserializedData.Email);
    }

    [Fact]
    public void RoundTrip_WithHashes_PreservesHashDictionary()
    {
        using var list = new DiskBackedFileDataList();

        var originalData = new FileData
        {
            WorkItem = new FileWorkItem
            {
                Index = 1,
                FolderNumber = 1,
                FolderName = "folder_001",
                FileName = "doc1.pdf",
                FilePathInZip = "folder_001/doc1.pdf"
            },
            DataLength = 100,
            PageCount = 1,
            Hash = "md5hashvalue",
            Hashes = new Dictionary<Config.HashAlgorithm, string>
            {
                [Config.HashAlgorithm.MD5] = "md5hashvalue",
                [Config.HashAlgorithm.SHA1] = "sha1hashvalue",
                [Config.HashAlgorithm.SHA256] = "sha256hashvalue",
            },
        };

        list.Add(originalData);

        var resultList = list.ToList();
        var deserializedData = Assert.Single(resultList);

        Assert.Equal(originalData.Hash, deserializedData.Hash);
        Assert.NotNull(deserializedData.Hashes);
        Assert.Equal(3, deserializedData.Hashes!.Count);
        Assert.Equal("md5hashvalue", deserializedData.Hashes[Config.HashAlgorithm.MD5]);
        Assert.Equal("sha1hashvalue", deserializedData.Hashes[Config.HashAlgorithm.SHA1]);
        Assert.Equal("sha256hashvalue", deserializedData.Hashes[Config.HashAlgorithm.SHA256]);
    }

    [Fact]
    public void RoundTrip_WithoutHashes_HashesIsNull()
    {
        using var list = new DiskBackedFileDataList();

        var originalData = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            DataLength = 100,
            Hash = "somehash",
        };

        list.Add(originalData);

        var resultList = list.ToList();
        var deserializedData = Assert.Single(resultList);

        Assert.Equal("somehash", deserializedData.Hash);
        Assert.Null(deserializedData.Hashes);
    }

    [Fact]
    public void Dispose_RemovesTempFile()
    {
        var list = new DiskBackedFileDataList();
        list.Add(new FileData { WorkItem = new FileWorkItem { Index = 1 } });

        var field = typeof(DiskBackedFileDataList).GetField("tempFilePath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        var tempFilePath = Assert.IsType<string>(field!.GetValue(list));
        Assert.True(File.Exists(tempFilePath));

        list.Dispose();
        Assert.False(File.Exists(tempFilePath));
        list.Dispose(); // idempotent
    }

    [Fact]
    public void Threshold_ManyItems_ArePersistedAndReadProperly()
    {
        using var list = new DiskBackedFileDataList();

        int itemCount = 10000;
        for (int i = 0; i < itemCount; i++)
        {
            list.Add(new FileData
            {
                WorkItem = new FileWorkItem { Index = i, FileName = $"file_{i}.txt" },
                DataLength = i
            });
        }

        Assert.Equal(itemCount, list.Count);

        int index = 0;
        foreach (var item in list)
        {
            Assert.Equal(index, item.WorkItem.Index);
            Assert.Equal($"file_{index}.txt", item.WorkItem.FileName);
            Assert.Equal(index, item.DataLength);
            index++;
        }

        Assert.Equal(itemCount, index);
    }

    [Fact]
    public void RoundTrip_PreservesProductionSetFields_DistinguishingNullAndEmpty()
    {
        using var list = new DiskBackedFileDataList();

        var withValues = new FileData
        {
            WorkItem = new FileWorkItem { Index = 1 },
            RedactedImageRelPath = "REDACTED/VOL001/BATES001.tif",
            RedactedTextRelPath = "REDACTED_TEXT/VOL001/BATES001.txt",
            TextRelPath = "TEXT/VOL001/BATES001.txt",
            ImageRelPath = "IMAGES/VOL001/BATES001.tif",
            NativePathOverride = "PLACEHOLDER/VOL001/BATES001.pdf",
            RedactionReason = "PII",
        };
        var withEmptyNativeOverride = new FileData
        {
            WorkItem = new FileWorkItem { Index = 2 },
            NativePathOverride = string.Empty,
        };
        var withNulls = new FileData
        {
            WorkItem = new FileWorkItem { Index = 3 },
        };

        list.Add(withValues);
        list.Add(withEmptyNativeOverride);
        list.Add(withNulls);

        var items = list.ToList();
        Assert.Equal(3, items.Count);

        Assert.Equal("REDACTED/VOL001/BATES001.tif", items[0].RedactedImageRelPath);
        Assert.Equal("REDACTED_TEXT/VOL001/BATES001.txt", items[0].RedactedTextRelPath);
        Assert.Equal("TEXT/VOL001/BATES001.txt", items[0].TextRelPath);
        Assert.Equal("IMAGES/VOL001/BATES001.tif", items[0].ImageRelPath);
        Assert.Equal("PLACEHOLDER/VOL001/BATES001.pdf", items[0].NativePathOverride);
        Assert.Equal("PII", items[0].RedactionReason);

        Assert.Equal(string.Empty, items[1].NativePathOverride);
        Assert.Null(items[1].RedactedImageRelPath);
        Assert.Null(items[1].RedactionReason);

        Assert.Null(items[2].RedactedImageRelPath);
        Assert.Null(items[2].RedactedTextRelPath);
        Assert.Null(items[2].TextRelPath);
        Assert.Null(items[2].ImageRelPath);
        Assert.Null(items[2].NativePathOverride);
        Assert.Null(items[2].RedactionReason);
    }

    [Fact]
    public void Operations_AfterDispose_ThrowObjectDisposedException()
    {
        var list = new DiskBackedFileDataList();
        list.Dispose();

        Assert.Throws<ObjectDisposedException>(() => list.Add(new FileData()));
        Assert.Throws<ObjectDisposedException>(() => list.ToList());
        Assert.Throws<ObjectDisposedException>(() => list.GetEnumerator());
    }

    [Fact]
    public void GetEnumerator_DisposedBeforeMoveNext_StillEnumeratesSnapshot()
    {
        var list = new DiskBackedFileDataList();
        list.Add(new FileData { WorkItem = new FileWorkItem { Index = 7, FileName = "seven.pdf" }, DataLength = 128 });

        using var enumerator = list.GetEnumerator();
        list.Dispose();

        Assert.True(enumerator.MoveNext());
        Assert.Equal(7, enumerator.Current.WorkItem.Index);
        Assert.False(enumerator.MoveNext());
    }

    [Fact]
    public void GetEnumerator_AddAfterGetEnumerator_EnumeratesSnapshotWithoutEndOfStream()
    {
        using var list = new DiskBackedFileDataList();
        list.Add(new FileData { WorkItem = new FileWorkItem { Index = 1, FileName = "one.pdf" }, DataLength = 10 });

        using var enumerator = list.GetEnumerator();
        // Add an unflushed item after GetEnumerator() captured its snapshot.
        list.Add(new FileData { WorkItem = new FileWorkItem { Index = 2, FileName = "two.pdf" }, DataLength = 20 });

        Assert.True(enumerator.MoveNext());
        Assert.Equal(1, enumerator.Current.WorkItem.Index);
        Assert.False(enumerator.MoveNext());
    }
}
