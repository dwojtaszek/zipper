using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Zipper.LoadFiles;
using Zipper.ManifestComparison;
using Zipper.Validation;

namespace Zipper.Conformance;

internal static class MetamorphicCases
{
    private static readonly string[] Columns = ["Control Number", "Bates Number", "Native Path"];

    internal static Dictionary<string, byte[]> Build(string key, int seed)
    {
        if (key is not ("metamorphic-bom" or "metamorphic-eol" or "metamorphic-compression" or "metamorphic-format" or "metamorphic-volumes" or "metamorphic-source-paths"))
            throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown metamorphic Case Key.");

        var a = Delivery(key, seed, false);
        var b = Delivery(key, seed, true);
        var prior = Decode(a);
        var next = Decode(b);
        var summary = ComparisonEngine.PerformComparison(prior, next, "replacement",
            ComparisonEngine.FindDuplicates(prior, "prior"), ComparisonEngine.FindDuplicates(next, "new"), ["pair_a"], "pair_b").Summary;
        if (prior.Count != 2 || next.Count != 2 || summary.UnchangedCount != 2 || summary.DuplicateCount != 0
            || a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var bytes) && p.Value.AsSpan().SequenceEqual(bytes)))
            throw new InvalidDataException($"{key} requires equivalent records and distinct wire representations.");

        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in a)
            result.Add("pair_a/" + path, bytes);
        foreach (var (path, bytes) in b)
            result.Add("pair_b/" + path, bytes);
        return result;
    }

    private static Dictionary<string, byte[]> Delivery(string key, int seed, bool alternate)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var rows = new List<LoadFileRecord>();
        foreach (var suffix in new[] { "1", "2" })
        {
            var control = "DOC" + seed.ToString("X8", CultureInfo.InvariantCulture) + "-" + suffix;
            var bates = "BATES0000000" + suffix;
            var volume = alternate && key == "metamorphic-volumes" && suffix == "2" ? "VOL002" : "VOL001";
            var path = alternate && key == "metamorphic-source-paths" ? $"ORIGINALS/mail/note-{suffix}.txt" : $"NATIVES/{volume}/{bates}.txt";
            files.Add(path, Encoding.UTF8.GetBytes($"Document {control}\n"));
            rows.Add(new LoadFileRecord { Columns = Columns, Values = [control, bates, path] });
        }

        if (alternate && key == "metamorphic-format")
        {
            var batch = new XElement("Batch", rows.Select(r => new XElement("Document", new XAttribute("DocID", r.Values[0]),
                new XElement("Files", new XElement("File", new XAttribute("FileType", "Native"), new XElement("ExternalFile", new XAttribute("FilePath", r.Values[2])))),
                new XElement("Tags", new XElement("Tag", new XAttribute("TagName", "BatesNumber"), new XAttribute("TagValue", r.Values[1]))))));
            var root = new XElement("Root", new XAttribute("DataInterchangeType", "Export"), new XAttribute("MajorVersion", "1"), new XAttribute("MinorVersion", "2"), batch);
            files.Add("delivery.xml", Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting)));
        }
        else
        {
            var dat = new DatSerializer();
            string eol = alternate && key == "metamorphic-eol" ? "\n" : "\r\n";
            string bom = alternate && key == "metamorphic-bom" ? string.Empty : "\uFEFF";
            files.Add("delivery.dat", Encoding.UTF8.GetBytes(bom + dat.RenderHeader(Columns) + eol + string.Join(eol, rows.Select(dat.RenderRecord)) + eol));
        }

        if (key != "metamorphic-compression")
            return files;

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                var entry = zip.CreateEntry(path, alternate ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                entry.ExternalAttributes = 0;
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }

        return new(StringComparer.Ordinal) { ["delivery.zip"] = buffer.ToArray() };
    }

    private static List<ComparisonRecord> Decode(Dictionary<string, byte[]> files)
    {
        if (files.TryGetValue("delivery.zip", out var archive))
        {
            using var input = new MemoryStream(archive);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                files.Add(entry.FullName, buffer.ToArray());
            }
        }

        var records = new List<ComparisonRecord>();
        if (files.TryGetValue("delivery.dat", out var dat))
        {
            using var reader = new StringReader(Encoding.UTF8.GetString(dat).TrimStart('\uFEFF'));
            if (!DatLineParser.Parse(reader.ReadLine()!, '\x14', 'þ').SequenceEqual(Columns))
                throw new InvalidDataException("Unexpected metamorphic DAT header.");
            while (reader.ReadLine() is { } line)
            {
                var fields = DatLineParser.Parse(line, '\x14', 'þ');
                Add(fields[0], fields[1], fields[2]);
            }
        }
        else
        {
            var root = XElement.Parse(Encoding.UTF8.GetString(files["delivery.xml"]));
            foreach (var doc in root.Element("Batch")!.Elements("Document"))
                Add(doc.Attribute("DocID")!.Value, doc.Descendants("Tag").Single(t => (string?)t.Attribute("TagName") == "BatesNumber").Attribute("TagValue")!.Value,
                    doc.Descendants("ExternalFile").Single().Attribute("FilePath")!.Value);
        }

        return records;

        void Add(string control, string bates, string nativePath)
        {
            // Resolve placement before comparing: the path is a wire axis, the referenced bytes are not.
            records.Add(new ComparisonRecord { ControlNumber = control, BatesNumber = bates, Hash = Convert.ToHexString(SHA256.HashData(files[nativePath])) });
        }
    }
}
