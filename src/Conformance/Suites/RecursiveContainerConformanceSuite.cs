using System.Globalization;
using System.IO.Compression;
using System.Text;
using Zipper.Emails;
using Zipper.LoadFiles;

namespace Zipper.Conformance;

internal static class RecursiveContainerConformanceSuite
{
    private const string RootName = "root.zip";
    internal static readonly string[] Keys = ["containers-depth4-plain", "containers-depth6-mixed-office", "containers-password-bank-partial", "containers-corrupt-sibling-isolation"];
    private static readonly string[] Columns = ["DOCID", "BEGATTACH", "ENDATTACH", "PARENTDOCID", "PATH"];
    internal sealed record Node(string Name, byte[] Bytes, params Node[] Children);

    internal static Dictionary<string, byte[]> Build(string key, int seed, out object expected)
    {
        var bank = new List<string>();
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        var note = new Node("note.txt", Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Synthetic note {seed}\n")));
        Node root;
        switch (key)
        {
            case "containers-depth4-plain":
                root = Zip(RootName, Mail(Zip("inner.zip", note), seed));
                break;
            case "containers-depth6-mixed-office":
                // Like #1472, pin the complete AES member: normal 7-Zip writes random salts.
                // Its inner email attaches an OfficeFileGenerator DOCX with a related XLSX package part.
                var sheet = new Node("word/embeddings/sheet.xlsx", []);
                var inner = new Node("inner.eml", [], new Node("document.docx", [], sheet));
                root = Zip(RootName, Mail(new Node("office.zip", Pinned("mixed-office"), inner), seed));
                bank.Add("fixture-office");
                outcomes.Add("root.zip!/message.eml!/office.zip", "resolved");
                break;
            case "containers-password-bank-partial":
                root = PartialBank(seed, note, bank, outcomes);
                break;
            case "containers-corrupt-sibling-isolation":
                var broken = Pinned("bank-0");
                root = Zip(RootName, new Node("broken.zip", broken[..(broken.Length / 2)]), Mail(note, seed));
                bank.Add("Fixture-Bank-0");
                outcomes.Add("root.zip!/broken.zip", "corrupt");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(key));
        }

        var rows = new List<(string path, string id, string parent)>();
        var maxDepth = Visit(root, root.Name, "", 1, rows);
        var serializer = new DatSerializer();
        var dat = new StringBuilder("\uFEFF").Append(serializer.RenderHeader(Columns)).Append("\r\n");
        foreach (var (path, id, parent) in rows)
            dat.Append(serializer.RenderRecord(new LoadFileRecord { Columns = Columns, Values = [id, rows[0].id, rows[^1].id, parent, path] })).Append("\r\n");
        expected = new { maxDepth, postRetryDocumentCount = rows.Count, exceptions = outcomes };
        return new() { [root.Name] = root.Bytes, ["family.dat"] = Encoding.UTF8.GetBytes(dat.ToString()), ["passwords.txt"] = Encoding.UTF8.GetBytes(string.Concat(bank.Select(p => p + "\n"))) };

    }

    internal static int Visit(Node node, string path, string parent, int depth, List<(string path, string id, string parent)> rows)
    {
        if (depth > 6 || rows.Count >= 32)
            throw new InvalidDataException("Container family exceeds fixture budget.");
        var maxDepth = depth;
        var id = "DOC" + (rows.Count + 1).ToString("D4", CultureInfo.InvariantCulture);
        rows.Add((path, id, parent));
        foreach (var child in node.Children)
            maxDepth = Math.Max(maxDepth, Visit(child, path + "!/" + child.Name, id, depth + 1, rows));
        return maxDepth;
    }

    private static Node PartialBank(int seed, Node note, List<string> bank, Dictionary<string, string> outcomes)
    {
        var members = new Node[5];
        for (var i = 0; i < members.Length; i++)
        {
            var slot = ((uint)seed % 5 + i) % 5;
            var name = string.Create(CultureInfo.InvariantCulture, $"bank-{slot}");
            var password = string.Create(CultureInfo.InvariantCulture, $"Fixture-Bank-{slot}");
            var file = name + ".zip";
            members[i] = new Node(file, Pinned(name), i < 3 ? [note] : []);
            if (i < 4)
                bank.Add(i == 3 ? password.ToLowerInvariant() : password);
            outcomes.Add(RootName + "!/" + file, i switch { < 3 => "resolved", 3 => "wrong-case", _ => "omitted" });
        }
        return Zip(RootName, members);
    }

    private static Node Mail(Node child, int seed)
    {
#pragma warning disable S2245 // Only synthetic email metadata and MIME boundaries consume this replay seed.
        var random = new Random(seed);
#pragma warning restore S2245
        var email = EmailFactory.Create(1, 2, null, random, new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc));
        var attachment = new EmailAttachment { FileName = child.Name, Content = child.Bytes, ContentType = ContentTypeHelper.GetContentTypeForExtension(Path.GetExtension(child.Name)) };
        return new Node("message.eml", EmailSerializer.ToEml(email, attachment, random), child);
    }

    private static byte[] Pinned(string name)
    {
        using var stream = typeof(RecursiveContainerConformanceSuite).Assembly.GetManifestResourceStream("containers/" + name + ".aes") ?? throw new InvalidDataException(name);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static Node Zip(string name, params Node[] children)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var child in children)
            {
                var entry = archive.CreateEntry(child.Name, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
                entry.ExternalAttributes = 0;
                using var stream = entry.Open();
                stream.Write(child.Bytes);
            }
        }
        return new Node(name, buffer.ToArray(), children);
    }
}
