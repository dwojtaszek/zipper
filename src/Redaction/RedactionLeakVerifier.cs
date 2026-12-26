using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Zipper.Redaction;

internal sealed record RedactionLeakFinding(
    string Bates,
    string Kind,
    string Outcome,
    string? FoundInPath);

internal sealed record RedactionVerificationResult(
    int LeaksExpected,
    int LeaksDetected,
    int LeaksMissed,
    int CleanExpected,
    int CleanSpilled,
    double LeakDetectionRate,
    IReadOnlyList<RedactionLeakFinding> Findings);

/// <summary>
/// Rule 502(b) verification helper that scans exported artifacts against a
/// <see cref="RedactionAnswerKey"/> sidecar to confirm planted leaks are detectable
/// and clean documents remain free of secret tokens.
/// </summary>
internal static class RedactionLeakVerifier
{
    private const long MaxDecompressedStreamBytes = 256L * 1024 * 1024;
    private const int MaxDictionaryLookbackBytes = 8192;
    private const int ScanChunkBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static RedactionAnswerKey LoadAnswerKey(string sidecarPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sidecarPath);
        string json = File.ReadAllText(sidecarPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<RedactionAnswerKey>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to parse redaction answer key '{sidecarPath}'.");
    }

    internal static RedactionVerificationResult Verify(string exportDirectory, RedactionAnswerKey answerKey, string? excludePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exportDirectory);
        ArgumentNullException.ThrowIfNull(answerKey);

        if (!Directory.Exists(exportDirectory))
        {
            throw new DirectoryNotFoundException($"Export directory not found: '{exportDirectory}'.");
        }

        string? fullExclude = string.IsNullOrWhiteSpace(excludePath) ? null : Path.GetFullPath(excludePath);
        var pendingSecrets = answerKey.Leaks.Select(l => l.Secret)
            .Concat(answerKey.CleanDocuments.Select(c => c.Secret))
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        var foundAt = new Dictionary<string, string>(StringComparer.Ordinal);

        if (pendingSecrets.Count > 0)
        {
            foreach (string path in Directory.EnumerateFiles(exportDirectory, "*", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                if (fullExclude is not null && string.Equals(Path.GetFullPath(path), fullExclude, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string relative = Path.GetRelativePath(exportDirectory, path).Replace('\\', '/');
                byte[] bytes = File.ReadAllBytes(path);
                ScanTextForSecrets(Encoding.Latin1.GetString(bytes), relative, pendingSecrets, foundAt);

                if (pendingSecrets.Count > 0 && bytes.AsSpan().StartsWith("%PDF-"u8))
                {
                    ScanPdfFlateStreams(bytes, relative, pendingSecrets, foundAt);
                }

                if (pendingSecrets.Count == 0)
                {
                    break;
                }
            }
        }

        var findings = new List<RedactionLeakFinding>();
        int detected = 0;
        int missed = 0;

        foreach (var leak in answerKey.Leaks)
        {
            if (foundAt.TryGetValue(leak.Secret, out string? hit))
            {
                detected++;
                findings.Add(new RedactionLeakFinding(leak.Bates, leak.Kind, "detected", hit));
            }
            else
            {
                missed++;
                findings.Add(new RedactionLeakFinding(leak.Bates, leak.Kind, "missed", null));
            }
        }

        int spilled = 0;
        foreach (var clean in answerKey.CleanDocuments)
        {
            if (foundAt.TryGetValue(clean.Secret, out string? hit))
            {
                spilled++;
                findings.Add(new RedactionLeakFinding(clean.Bates, "clean-spill", "spilled", hit));
            }
        }

        double detectionRate = answerKey.Leaks.Count == 0
            ? 1.0
            : (double)detected / answerKey.Leaks.Count;

        return new RedactionVerificationResult(
            LeaksExpected: answerKey.Leaks.Count,
            LeaksDetected: detected,
            LeaksMissed: missed,
            CleanExpected: answerKey.CleanDocuments.Count,
            CleanSpilled: spilled,
            LeakDetectionRate: detectionRate,
            Findings: findings);
    }

    private static void ScanTextForSecrets(
        string text,
        string relativePath,
        HashSet<string> pendingSecrets,
        Dictionary<string, string> foundAt)
    {
        if (pendingSecrets.Count == 0 || string.IsNullOrEmpty(text))
        {
            return;
        }

        List<string>? matched = null;
        foreach (string secret in pendingSecrets)
        {
            if (text.Contains(secret, StringComparison.Ordinal))
            {
                foundAt[secret] = relativePath;
                matched ??= [];
                matched.Add(secret);
            }
        }

        if (matched is not null)
        {
            foreach (string secret in matched)
            {
                pendingSecrets.Remove(secret);
            }
        }
    }

    private static void ScanPdfFlateStreams(
        byte[] bytes,
        string relativePath,
        HashSet<string> pendingSecrets,
        Dictionary<string, string> foundAt)
    {
        ReadOnlySpan<byte> span = bytes;
        ReadOnlySpan<byte> streamToken = "stream"u8;
        ReadOnlySpan<byte> endStreamToken = "endstream"u8;

        int pos = 0;
        while (pos < span.Length && pendingSecrets.Count > 0)
        {
            int rel = span[pos..].IndexOf(streamToken);
            if (rel < 0)
            {
                break;
            }

            int tokenPos = pos + rel;
            pos = tokenPos + streamToken.Length;

            if (tokenPos > 0 && !IsPdfDelimiterOrWhitespace(span[tokenPos - 1]))
            {
                continue;
            }

            int dataStart = SkipStreamEol(span, tokenPos + streamToken.Length);
            if (dataStart < 0)
            {
                continue;
            }

            ReadOnlySpan<byte> dict = FindEnclosingDictionary(span, tokenPos);
            int dataEnd;
            int nextPos;
            if (TryReadDirectStreamLength(dict, out int declaredLength)
                && declaredLength >= 0
                && dataStart + declaredLength <= span.Length)
            {
                dataEnd = dataStart + declaredLength;
                nextPos = dataEnd;
            }
            else
            {
                int endRel = span[dataStart..].IndexOf(endStreamToken);
                if (endRel < 0)
                {
                    break;
                }

                dataEnd = TrimTrailingEol(span, dataStart, dataStart + endRel);
                nextPos = dataStart + endRel + endStreamToken.Length;
            }

            pos = nextPos;

            if (!DictionaryUsesFlateDecode(dict) || dataEnd <= dataStart)
            {
                continue;
            }

            ScanZlibStreamIncremental(bytes, dataStart, dataEnd - dataStart, relativePath, pendingSecrets, foundAt);
        }
    }

    private static bool IsPdfDelimiterOrWhitespace(byte b)
        => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'>' or (byte)']';

    private static int SkipStreamEol(ReadOnlySpan<byte> span, int afterKeyword)
    {
        if (afterKeyword >= span.Length)
        {
            return -1;
        }

        if (span[afterKeyword] == (byte)'\r')
        {
            return afterKeyword + 1 < span.Length && span[afterKeyword + 1] == (byte)'\n'
                ? afterKeyword + 2
                : afterKeyword + 1;
        }

        return span[afterKeyword] == (byte)'\n' ? afterKeyword + 1 : -1;
    }

    private static int TrimTrailingEol(ReadOnlySpan<byte> span, int start, int end)
    {
        if (end > start && span[end - 1] == (byte)'\n')
        {
            end--;
        }

        if (end > start && span[end - 1] == (byte)'\r')
        {
            end--;
        }

        return end;
    }

    private static ReadOnlySpan<byte> FindEnclosingDictionary(ReadOnlySpan<byte> span, int streamTokenPos)
    {
        int lookbackStart = Math.Max(0, streamTokenPos - MaxDictionaryLookbackBytes);
        ReadOnlySpan<byte> window = span[lookbackStart..streamTokenPos];
        int depth = 0;
        for (int i = window.Length - 2; i >= 0; i--)
        {
            if (window[i] == (byte)'>' && window[i + 1] == (byte)'>')
            {
                depth++;
                i--;
            }
            else if (window[i] == (byte)'<' && window[i + 1] == (byte)'<')
            {
                depth--;
                if (depth == 0)
                {
                    return window[i..];
                }

                i--;
            }
        }

        return window;
    }

    private static bool TryReadDirectStreamLength(ReadOnlySpan<byte> dict, out int length)
    {
        length = 0;
        ReadOnlySpan<byte> key = "/Length"u8;
        int pos = dict.IndexOf(key);
        if (pos < 0)
        {
            return false;
        }

        int i = pos + key.Length;
        while (i < dict.Length && dict[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i++;
        }

        int digitsStart = i;
        while (i < dict.Length && dict[i] is >= (byte)'0' and <= (byte)'9')
        {
            i++;
        }

        if (i == digitsStart)
        {
            return false;
        }

        // Skip indirect references like "/Length 5 0 R".
        int after = i;
        while (after < dict.Length && dict[after] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            after++;
        }

        if (after < dict.Length && dict[after] is >= (byte)'0' and <= (byte)'9')
        {
            return false;
        }

        return int.TryParse(
            Encoding.ASCII.GetString(dict[digitsStart..i]),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out length);
    }

    private static bool DictionaryUsesFlateDecode(ReadOnlySpan<byte> dict)
        => dict.IndexOf("/FlateDecode"u8) >= 0 || ContainsShortFlateFilter(dict);

    private static bool ContainsShortFlateFilter(ReadOnlySpan<byte> dict)
    {
        ReadOnlySpan<byte> shortFilter = "/Fl"u8;
        int pos = 0;
        while (pos < dict.Length)
        {
            int rel = dict[pos..].IndexOf(shortFilter);
            if (rel < 0)
            {
                return false;
            }

            int after = pos + rel + shortFilter.Length;
            if (after >= dict.Length || dict[after] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'/' or (byte)'>' or (byte)']')
            {
                return true;
            }

            pos = after;
        }

        return false;
    }

    private static void ScanZlibStreamIncremental(
        byte[] source,
        int offset,
        int count,
        string relativePath,
        HashSet<string> pendingSecrets,
        Dictionary<string, string> foundAt)
    {
        try
        {
            int maxOverlap = Math.Max(0, pendingSecrets.Max(s => s.Length) - 1);
            string carry = string.Empty;
            byte[] buffer = new byte[ScanChunkBytes];
            long totalRead = 0;

            using var input = new MemoryStream(source, offset, count, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            while (pendingSecrets.Count > 0)
            {
                int read = zlib.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > MaxDecompressedStreamBytes)
                {
                    throw new InvalidOperationException($"Decompressed PDF FlateDecode stream in '{relativePath}' exceeded the {MaxDecompressedStreamBytes} byte verification limit.");
                }

                string chunk = carry + Encoding.Latin1.GetString(buffer, 0, read);
                ScanTextForSecrets(chunk, relativePath, pendingSecrets, foundAt);
                if (pendingSecrets.Count == 0)
                {
                    break;
                }

                maxOverlap = Math.Max(0, pendingSecrets.Max(s => s.Length) - 1);
                carry = maxOverlap > 0 && chunk.Length > maxOverlap ? chunk[^maxOverlap..] : chunk;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            // Ignore malformed or truncated compressed streams so other streams are still checked.
        }
    }
}
