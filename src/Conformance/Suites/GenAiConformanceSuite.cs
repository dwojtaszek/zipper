using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Zipper.Conformance;

internal static class GenAiConformanceSuite
{
    private const string CopilotClass = "IPM.SkypeTeams.Message.Copilot.BizChat";
    private const string ChatGptConnectorClass = "IPM.SkypeTeams.Message.ConnectedAIApp.Connector.ChatGPTEnterprise";
    private const string ChatGptSaasClass = "IPM.SkypeTeams.Message.CloudAIApp.SaaS.ChatGPT";
    private const string LoopClass = "IPM.SkypeTeams.Message.Copilot.Loop";
    private const int PurviewPurgeCap = 10;

    private static readonly string[] Columns =
    [
        "DOCID", "BEGATTACH", "ENDATTACH", "PARENTDOCID",
        "AI_ITEM_CLASS", "AI_PROMPT_ID", "AI_CITED_DOCIDS", "AI_APP_NAME", "PATH",
    ];

    internal static readonly string[] Keys =
    [
        "genai-copilot-citation-family",
        "genai-chatgpt-enterprise-connectors",
        "genai-loop-raw-vs-html",
        "genai-privilege-spillage-purge-10-cap",
    ];

    internal static Dictionary<string, byte[]> Build(string key, int seed, out object expected)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var rows = new List<string[]>();
        var groundingId = string.Create(CultureInfo.InvariantCulture, $"GND{(uint)seed:X8}");
        var groundingPath = key == "genai-privilege-spillage-purge-10-cap"
            ? "GROUNDING/privileged_memo.txt"
            : "GROUNDING/policy.txt";
        var groundingBytes = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Grounding source {key} seed={seed}\n"));
        files[groundingPath] = groundingBytes;

        string itemClass;
        string appName;
        int interactionCount;

        switch (key)
        {
            case "genai-copilot-citation-family":
                itemClass = CopilotClass;
                appName = "Microsoft 365 Copilot";
                interactionCount = 1;
                break;
            case "genai-chatgpt-enterprise-connectors":
                itemClass = ChatGptConnectorClass;
                appName = "ChatGPT Enterprise";
                interactionCount = 2;
                break;
            case "genai-loop-raw-vs-html":
                itemClass = LoopClass;
                appName = "Microsoft Loop";
                interactionCount = 1;
                files["page_raw.json"] = JsonSerializer.SerializeToUtf8Bytes(new { pageId = $"LOOP-{seed}", cited = groundingId, format = "raw" });
                files["page_rendered.html"] = Encoding.UTF8.GetBytes($"<html><body><h1>Loop Page {seed}</h1><p>Cited: {groundingId}</p></body></html>");
                break;
            case "genai-privilege-spillage-purge-10-cap":
                itemClass = CopilotClass;
                appName = "Microsoft 365 Copilot";
                interactionCount = 12;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(key));
        }

        var rootId = string.Create(CultureInfo.InvariantCulture, $"AI{(uint)seed:X8}");
        var firstId = string.Create(CultureInfo.InvariantCulture, $"{rootId}-01");
        var endId = string.Create(CultureInfo.InvariantCulture, $"{rootId}-{interactionCount:D2}");
        rows.Add([groundingId, groundingId, groundingId, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, groundingPath]);

        for (int i = 1; i <= interactionCount; i++)
        {
            var currentClass = key == "genai-chatgpt-enterprise-connectors" && i == 2 ? ChatGptSaasClass : itemClass;
            var docId = string.Create(CultureInfo.InvariantCulture, $"{rootId}-{i:D2}");
            var promptId = string.Create(CultureInfo.InvariantCulture, $"PROMPT-{seed}-{i:D2}");
            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                promptId,
                itemClass = currentClass,
                appName,
                citedDocIds = new[] { groundingId },
                summary = $"Synthetic AI response {i} grounded on {groundingId}.",
            });
            var zipBytes = StructuredEventEmlBuilder.BuildZip([("interaction.json", payload)]);
            var headers = new (string Name, string Value)[]
            {
                ("X-AI-Item-Class", currentClass),
                ("X-AI-Prompt-Id", promptId),
                ("X-AI-Cited-DocIds", groundingId),
                ("X-AI-App-Name", appName),
            };
            var emlName = string.Create(CultureInfo.InvariantCulture, $"interaction_{i:D2}.eml");
            files[emlName] = StructuredEventEmlBuilder.BuildEnvelope(
                seed + i,
                $"AI Interaction {key} #{i}",
                $"Prompt {promptId} citing {groundingId}",
                "interaction.zip",
                zipBytes,
                headers);
            rows.Add([docId, firstId, endId, i == 1 ? string.Empty : firstId, currentClass, promptId, groundingId, appName, emlName]);
        }

        files["family.dat"] = StructuredEventEmlBuilder.BuildDat(Columns, rows);
        int spilledCount = key == "genai-privilege-spillage-purge-10-cap" ? interactionCount : 0;
        expected = new
        {
            itemClass,
            citedDocIds = new[] { groundingId },
            spilledCount,
            exceedsPurgeCap = spilledCount > PurviewPurgeCap,
        };
        return files;
    }
}
