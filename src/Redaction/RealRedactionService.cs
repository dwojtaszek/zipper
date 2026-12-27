using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zipper.Redaction;

internal enum RedactionLeakKind
{
    None,
    TextUnderBoxPdf,
    UnredactedTextLeft,
    MetadataLeak,
}

internal sealed record RedactionLeakEntry(
    [property: JsonPropertyName("bates")] string Bates,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("secret")] string Secret,
    [property: JsonPropertyName("artifactPath")] string ArtifactPath);

internal sealed record RedactionCleanEntry(
    [property: JsonPropertyName("bates")] string Bates,
    [property: JsonPropertyName("secret")] string Secret);

internal sealed record RedactionAnswerKey(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("seed")] long Seed,
    [property: JsonPropertyName("leaks")] IReadOnlyList<RedactionLeakEntry> Leaks,
    [property: JsonPropertyName("cleanDocuments")] IReadOnlyList<RedactionCleanEntry> CleanDocuments);

/// <summary>
/// Implements real secret removal for redacted Production Sets (REQ-292) and optional
/// planted redaction leaks with an external expected-answer sidecar (REQ-293).
/// </summary>
internal static class RealRedactionService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string BuildSecret(long seed, string batesNumber) =>
        $"SECRET-REDACT-{seed.ToString(CultureInfo.InvariantCulture)}-{batesNumber}";

    public static string BuildUnredactedText(string batesNumber, string secret) =>
        $"Document {batesNumber} body text.\nConfidential token: {secret}\nEnd of document {batesNumber}.\n";

    public static string RedactText(string unredactedText, string secret) =>
        unredactedText.Replace(secret, "[REDACTED]", StringComparison.Ordinal);

    public static RedactionLeakKind GetLeakKindForIndex(long docIndex, long totalDocuments)
    {
        if (totalDocuments <= 0)
        {
            return RedactionLeakKind.None;
        }

        return docIndex switch
        {
            0 => RedactionLeakKind.TextUnderBoxPdf,
            1 when totalDocuments >= 2 => RedactionLeakKind.UnredactedTextLeft,
            2 when totalDocuments >= 3 => RedactionLeakKind.MetadataLeak,
            _ => RedactionLeakKind.None,
        };
    }

    /// <summary>
    /// Selects up to 3 distinct document indices for the 3 planted leak kinds:
    /// <c>text-under-box-pdf</c>, <c>unredacted-text-left</c>, and <c>metadata-leak</c>.
    /// </summary>
    public static Dictionary<long, RedactionLeakKind> BuildLeakMap(int totalDocuments)
    {
        var map = new Dictionary<long, RedactionLeakKind>();
        if (totalDocuments <= 0)
        {
            return map;
        }

        map[0] = RedactionLeakKind.TextUnderBoxPdf;
        if (totalDocuments >= 2)
        {
            map[1] = RedactionLeakKind.UnredactedTextLeft;
        }

        if (totalDocuments >= 3)
        {
            map[2] = RedactionLeakKind.MetadataLeak;
        }

        return map;
    }

    public static string LeakKindName(RedactionLeakKind kind) => kind switch
    {
        RedactionLeakKind.TextUnderBoxPdf => "text-under-box-pdf",
        RedactionLeakKind.UnredactedTextLeft => "unredacted-text-left",
        RedactionLeakKind.MetadataLeak => "metadata-leak",
        _ => "none",
    };

    /// <summary>
    /// Builds a valid minimal PDF 1.4 page containing live <paramref name="secret"/> text
    /// covered by a solid black rectangle (<c>re f</c>) — the classic text-under-box redaction
    /// leak detected by Free Law Project's x-ray and PDF text extractors.
    /// </summary>
    public static byte[] BuildTextUnderBoxPdf(string batesNumber, string secret)
    {
        string escapedSecret = secret.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);
        string stream =
            $"BT /F1 12 Tf 72 740 Td ({batesNumber}) Tj ET\n" +
            $"BT /F1 12 Tf 72 700 Td ({escapedSecret}) Tj ET\n" +
            "0 0 0 rg 68 692 260 22 re f\n";
        byte[] streamBytes = Encoding.ASCII.GetBytes(stream);

        var sb = new StringBuilder();
        var offsets = new List<int>();
        sb.Append("%PDF-1.4\n");

        void AddObj(int num, string body)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append(CultureInfo.InvariantCulture, $"{num} 0 obj\n{body}\nendobj\n");
        }

        AddObj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        AddObj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        AddObj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>");
        AddObj(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        AddObj(5, $"<< /Length {streamBytes.Length} >>\nstream\n{stream}endstream");

        int xrefOffset = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append(CultureInfo.InvariantCulture, $"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static async Task WriteAnswerKeySidecarAsync(
        string sidecarPath,
        RedactionAnswerKey answerKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sidecarPath);
        ArgumentNullException.ThrowIfNull(answerKey);
        cancellationToken.ThrowIfCancellationRequested();

        string staging = sidecarPath + "." + Path.GetRandomFileName();
        var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, answerKey, JsonOptions, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, sidecarPath, overwrite: true);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }
    }
}
