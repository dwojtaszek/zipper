using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Zipper.Conformance;

internal static class RsmfConformanceSuite
{
    private const string RsmfFileName = "message.rsmf";
    private const string ZipFileName = "rsmf.zip";
    private const string ManifestFileName = "rsmf_manifest.json";
    private const string BeginDate = "2024-01-01T09:00:00Z";
    private const string EndDate = "2024-01-01T10:30:00Z";

    private static readonly string[] Columns = ["DOCID", "BEGATTACH", "ENDATTACH", "PARENTDOCID", "PATH"];

    internal static readonly string[] Keys =
    [
        "rsmf-valid-slack",
        "rsmf-valid-teams-24h-slice",
        "rsmf-valid-sms-attachments",
        "rsmf-dangling-attachment",
        "rsmf-orphan-zip-entry",
        "rsmf-unsorted-edits",
        "rsmf-missing-participant",
    ];

    internal static Dictionary<string, byte[]> Build(string key, int seed, out object expected)
    {
        var (platform, defect, events, zipExtras) = BuildCaseSpec(key, seed);
        var manifest = new
        {
            version = "2.0.0",
            participants = new object[]
            {
                new { id = "P1", display = "Alice Rivera", email = "alice@example.invalid" },
                new { id = "P2", display = "Ben Patel", email = "ben@example.invalid" },
            },
            conversations = new object[]
            {
                new { id = "C1", display = $"{platform}-thread-{seed}", platform, type = "channel", participants = new[] { "P1", "P2" } },
            },
            events,
        };

        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var zipEntries = new List<(string Name, byte[] Bytes)> { (ManifestFileName, manifestBytes) };
        zipEntries.AddRange(zipExtras);
        var zipBytes = StructuredEventEmlBuilder.BuildZip(zipEntries);

        var headers = new (string Name, string Value)[]
        {
            ("X-RSMF-Version", "2.0.0"),
            ("X-RSMF-EventCount", events.Length.ToString(CultureInfo.InvariantCulture)),
            ("X-RSMF-BeginDate", BeginDate),
            ("X-RSMF-EndDate", EndDate),
            ("X-RSMF-Generator", "Zipper-Conformance"),
        };

        var rsmfBytes = StructuredEventEmlBuilder.BuildEnvelope(
            seed,
            $"RSMF {key} ({seed})",
            $"Synthetic RSMF 2.0 conformance bundle for {key}.",
            ZipFileName,
            zipBytes,
            headers);

        var docPrefix = string.Create(CultureInfo.InvariantCulture, $"RSMF{(uint)seed:X8}");
        var endAttach = zipExtras.Count > 0 ? $"{docPrefix}-{zipExtras.Count:D2}" : docPrefix;
        var rows = new List<string[]> { new[] { docPrefix, docPrefix, endAttach, string.Empty, RsmfFileName } };
        for (int i = 0; i < zipExtras.Count; i++)
        {
            var childId = string.Create(CultureInfo.InvariantCulture, $"{docPrefix}-{i + 1:D2}");
            rows.Add([childId, docPrefix, endAttach, docPrefix, $"{RsmfFileName}!/{ZipFileName}!/{zipExtras[i].Name}"]);
        }

        expected = new { valid = defect == "none", eventCount = events.Length, defect };
        return new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [RsmfFileName] = rsmfBytes,
            ["family.dat"] = StructuredEventEmlBuilder.BuildDat(Columns, rows),
        };
    }

    private static (string Platform, string Defect, object[] Events, List<(string Name, byte[] Bytes)> ZipExtras) BuildCaseSpec(string key, int seed)
    {
        var mediaPayload = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"media-payload-{seed}\n"));
        var newestEdit = new { participant = "P1", timestamp = "2024-01-01T09:10:00Z", body = "Updated message text" };
        var olderEdit = new { participant = "P1", timestamp = "2024-01-01T09:05:00Z", body = "Initial message text" };

        return key switch
        {
            "rsmf-valid-slack" => (
                "Slack",
                "none",
                [
                    new
                    {
                        id = "E1",
                        type = "message",
                        conversation = "C1",
                        participant = "P1",
                        timestamp = BeginDate,
                        body = $"Slack message {seed}",
                        reactions = new[] { new { value = "thumbsup", count = 1, participants = new[] { "P2" } } },
                        edits = new[] { newestEdit, olderEdit },
                    },
                    new
                    {
                        id = "E2",
                        type = "message",
                        conversation = "C1",
                        participant = "P2",
                        timestamp = EndDate,
                        body = "Acknowledged",
                        read_receipts = new[] { new { participant = "P1", timestamp = "2024-01-01T10:31:00Z" } },
                    },
                ],
                []),
            "rsmf-valid-teams-24h-slice" => (
                "Teams",
                "none",
                [
                    new
                    {
                        id = "E1",
                        type = "message",
                        conversation = "C1",
                        participant = "P1",
                        timestamp = BeginDate,
                        body = $"Teams 24h slice {seed}",
                        edits = new[] { newestEdit, olderEdit },
                    },
                    new
                    {
                        id = "E2",
                        type = "message",
                        conversation = "C1",
                        participant = "P2",
                        timestamp = EndDate,
                        body = "Following up on slice",
                    },
                ],
                []),
            "rsmf-valid-sms-attachments" => (
                "SMS",
                "none",
                [
                    new
                    {
                        id = "E1",
                        type = "message",
                        conversation = "C1",
                        participant = "P1",
                        timestamp = BeginDate,
                        body = $"SMS with attachment {seed}",
                        attachments = new[] { new { id = "photo.txt", display = "photo.txt", size = mediaPayload.Length } },
                    },
                ],
                [("photo.txt", mediaPayload)]),
            "rsmf-dangling-attachment" => (
                "SMS",
                "dangling-attachment",
                [
                    new
                    {
                        id = "E1",
                        type = "message",
                        conversation = "C1",
                        participant = "P1",
                        timestamp = BeginDate,
                        body = $"Missing attachment {seed}",
                        attachments = new[] { new { id = "missing.bin", display = "missing.bin", size = 16 } },
                    },
                ],
                []),
            "rsmf-orphan-zip-entry" => (
                "Slack",
                "orphan-zip-entry",
                [
                    new
                    {
                        id = "E1",
                        type = "message",
                        conversation = "C1",
                        participant = "P1",
                        timestamp = BeginDate,
                        body = $"Orphan zip payload {seed}",
                    },
                ],
                [("orphan.bin", mediaPayload)]),
            "rsmf-unsorted-edits" => (
                "Teams",
                "unsorted-edits",
                [
                    new
                    {
                        id = "E1",
                        type = "message",
                        conversation = "C1",
                        participant = "P1",
                        timestamp = BeginDate,
                        body = $"Unsorted edits {seed}",
                        edits = new[] { olderEdit, newestEdit },
                    },
                ],
                []),
            "rsmf-missing-participant" => (
                "Slack",
                "missing-participant",
                [
                    new
                    {
                        id = "E1",
                        type = "message",
                        conversation = "C1",
                        participant = "P999",
                        timestamp = BeginDate,
                        body = $"Missing participant {seed}",
                    },
                ],
                []),
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
    }
}
