using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meziantou.Framework.Email.Storage;
using Xunit;

namespace Zipper.Tests;

internal sealed record RawWalked(string Path, string Kind, long Bytes);

/// <summary>Opens every container down to its leaves, and stops at a nesting or byte limit (#1842).</summary>
internal static class RawContainerWalk
{
    internal static List<RawWalked> Walk(string name, byte[] content, int maxDepth, long maxBytes)
    {
        var found = new List<RawWalked>();
        long total = 0;

        void Visit(string path, byte[] bytes, int depth)
        {
            if (depth > maxDepth)
            {
                throw new InvalidDataException($"{path}: nesting limit");
            }

            total += bytes.Length;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"{path}: byte limit");
            }

            switch (Path.GetExtension(path))
            {
                case ".eml":
                    found.Add(new RawWalked(path, "mail", bytes.Length));
                    foreach (Match match in Regex.Matches(
                        Encoding.UTF8.GetString(bytes), "Content-Disposition: attachment;\\s*filename(?:=\"|\\*=utf-8'')([^\"\r;]+).*?\r\n\r\n(.*?)\r\n--", RegexOptions.Singleline, TimeSpan.FromSeconds(1)))
                    {
                        Visit($"{path}/{match.Groups[1].Value}", Convert.FromBase64String(match.Groups[2].Value), depth + 1);
                    }

                    break;
                case ".pst":
                    using (var store = PstFile.Open(bytes))
                    {
                        foreach (var folder in store.Store.IpmSubtree!.Folders)
                        {
                            foreach (var item in folder.EnumerateItems())
                            {
                                found.Add(new RawWalked(path, "message", item.Body?.Length ?? 0));
                                foreach (var attachment in item.Attachments)
                                {
                                    Visit($"{path}/{attachment.FileName}", attachment.GetContent()!, depth + 1);
                                }
                            }
                        }
                    }

                    break;
                case ".rsmf":
                    Visit(path + "/rsmf.zip", RawReadbackTests.BundleZip(Encoding.UTF8.GetString(bytes)), depth + 1);
                    break;
                case ".zip" or ".docx" or ".xlsx" or ".pptx" or ".odt" or ".ods" or ".odp":
                    using (var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            // Read against the limit, not the declared size, which a bomb can understate.
                            using var stream = entry.Open();
                            using var buffer = new MemoryStream();
                            var chunk = new byte[81920];
                            int read;
                            while ((read = stream.Read(chunk)) > 0)
                            {
                                buffer.Write(chunk, 0, read);
                                if (total + buffer.Length > maxBytes)
                                {
                                    throw new InvalidDataException($"{path}/{entry.FullName}: byte limit");
                                }
                            }

                            Visit($"{path}/{entry.FullName}", buffer.ToArray(), depth + 1);
                        }
                    }

                    break;
                case ".json" when path.EndsWith("/rsmf_manifest.json", StringComparison.Ordinal):
                    using (var manifest = JsonDocument.Parse(bytes))
                    {
                        found.AddRange(manifest.RootElement.GetProperty("events").EnumerateArray()
                            .Select(e => new RawWalked(path, "event", e.GetRawText().Length)));
                    }

                    break;
                default:
                    found.Add(new RawWalked(path, "leaf", bytes.Length));
                    break;
            }
        }

        Visit(name, content, 0);
        return found;
    }
}

[Collection("ConsoleTests")]
public class RawVerificationTests
{
    private const string Mix = "--count 8 --custodian-count 2 --types pst:1,eml:3,rsmf:1,docx:1,xlsx:1,pdf:1 --attachment-rate 100";

    [Fact]
    public void EmbeddedItems_AreReachedWithinTheLimits()
    {
        var files = RawReadbackTests.Read(RawReadbackTests.Generate(Mix)).Where(m => !m.Name.EndsWith('/')).ToList();

        var items = files.SelectMany(m => RawContainerWalk.Walk(m.Name, m.Content, 4, 50_000_000)).ToList();

        Assert.Contains(items, i => i.Kind == "message");
        Assert.Contains(items, i => i.Kind == "event");
        Assert.Contains(items, i => i.Path.Contains(".pst/", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Path.Contains(".eml/", StringComparison.Ordinal));
        var bundle = files.Single(m => m.Name.EndsWith(".rsmf", StringComparison.Ordinal));
        var deep = Assert.Throws<InvalidDataException>(() => RawContainerWalk.Walk(bundle.Name, bundle.Content, 1, 50_000_000));
        Assert.Contains("nesting limit", deep.Message, StringComparison.Ordinal);
        var large = Assert.Throws<InvalidDataException>(() => RawContainerWalk.Walk(bundle.Name, bundle.Content, 4, bundle.Content.Length + 10));
        Assert.Contains("byte limit", large.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalAndCentralRecords_Agree()
    {
        var zip = RawReadbackTests.Generate(Mix + " --languages ja:50%");

        CheckRecords(zip);

        var renamed = (byte[])zip.Clone();
        renamed[30] ^= 0x01;
        var failure = Assert.Throws<InvalidDataException>(() => CheckRecords(renamed));
        Assert.Contains("local name", failure.Message, StringComparison.Ordinal);

        string path = $"raw-records-{Guid.NewGuid():N}.zip";
        try
        {
            File.WriteAllBytes(path, zip);
            TestHelpers.ZipAssert.AssertValidZip(path);
            using var independent = new ICSharpCode.SharpZipLib.Zip.ZipFile(path);
            Assert.True(independent.TestArchive(testData: true));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [SkippableFact]
    public void HostTimeZone_DoesNotChangeTheArchive()
    {
        Skip.If(OperatingSystem.IsWindows(), "The TZ variable does not set the zone on Windows.");

        Assert.Equal(InZone("UTC"), InZone("Pacific/Kiritimati"));
    }

    private static byte[] InZone(string zone)
    {
        string target = $"raw-zone-{Guid.NewGuid():N}";
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                Environment = { ["TZ"] = zone },
            };
            foreach (string argument in $"{Path.Combine(AppContext.BaseDirectory, "Zipper.dll")} --raw-matter corporate-discovery --seed 42 --output-path {target} {Mix}".Split(' '))
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            Assert.True(process.WaitForExit(TimeSpan.FromMinutes(2)), "generation did not finish");
            Assert.True(process.ExitCode == 0, errors.IsCompletedSuccessfully ? errors.Result : output.Status.ToString());
            return File.ReadAllBytes(Path.Combine(target, "raw_corporate-discovery_42.zip"));
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }
        }
    }

    // Every central record names the same entry, flags, method, times, CRC and sizes as its local header.
    private static void CheckRecords(byte[] zip)
    {
        int end = zip.Length - 22;
        int at = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(end + 16));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(end + 10));
        for (int i = 0; i < count; i++)
        {
            var central = zip.AsSpan(at);
            var local = zip.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(central[42..]));
            int length = BinaryPrimitives.ReadUInt16LittleEndian(central[28..]);
            string name = Encoding.UTF8.GetString(central.Slice(46, length));
            void Require(bool ok, string field)
            {
                if (!ok)
                {
                    throw new InvalidDataException($"{name}: local {field} differs from the central record");
                }
            }

            int localLength = BinaryPrimitives.ReadUInt16LittleEndian(local[26..]);
            Require(local.Slice(30, localLength).SequenceEqual(central.Slice(46, length)), "name");
            Require(local.Slice(6, 20).SequenceEqual(central.Slice(8, 20)), "flags, method, time, CRC or size");
            Require((BinaryPrimitives.ReadUInt16LittleEndian(central[8..]) & 0x0800) != 0 || name.All(char.IsAscii), "UTF-8 flag");
            var stamp = Extended(central.Slice(46 + length, BinaryPrimitives.ReadUInt16LittleEndian(central[30..])));
            Require(stamp.SequenceEqual(Extended(local.Slice(30 + localLength, BinaryPrimitives.ReadUInt16LittleEndian(local[28..])))), "UT time");
            at += 46 + length + BinaryPrimitives.ReadUInt16LittleEndian(central[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(central[32..]);
        }
    }

    private static ReadOnlySpan<byte> Extended(ReadOnlySpan<byte> extra)
    {
        while (BinaryPrimitives.ReadUInt16LittleEndian(extra) != 0x5455)
        {
            extra = extra[(4 + BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]))..];
        }

        return extra[..(4 + BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]))];
    }
}
