using System.Buffers;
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
    private const int ChunkSizeBytes = 64 * 1024;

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

        var foundPaths = ScanExportDirectory(exportDirectory, answerKey, excludePath);

        var findings = new List<RedactionLeakFinding>();
        int detected = 0;
        int missed = 0;

        foreach (var leak in answerKey.Leaks)
        {
            string? hit = FindRecordedHit(foundPaths, leak.Secret);
            if (hit is not null)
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
            string? hit = FindRecordedHit(foundPaths, clean.Secret);
            if (hit is not null)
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

    private static string? FindRecordedHit(Dictionary<string, string> foundPaths, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        return foundPaths.TryGetValue(secret, out string? hit) ? hit : null;
    }

    private static Dictionary<string, string> ScanExportDirectory(
        string exportDirectory,
        RedactionAnswerKey answerKey,
        string? excludePath)
    {
        var foundPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var uniqueSecrets = CollectUniqueSecrets(answerKey);
        if (uniqueSecrets.Count == 0)
        {
            return foundPaths;
        }

        var secretArray = new string[uniqueSecrets.Count];
        uniqueSecrets.CopyTo(secretArray);
        var searchValues = SearchValues.Create(secretArray, StringComparison.Ordinal);

        int maxSecretLength = 0;
        var lengthBuckets = new Dictionary<int, HashSet<string>>();
        foreach (string secret in secretArray)
        {
            if (secret.Length > maxSecretLength)
            {
                maxSecretLength = secret.Length;
            }

            if (!lengthBuckets.TryGetValue(secret.Length, out var bucket))
            {
                bucket = new HashSet<string>(StringComparer.Ordinal);
                lengthBuckets[secret.Length] = bucket;
            }

            bucket.Add(secret);
        }

        var unfoundByLength = new List<(int Length, HashSet<string> Secrets)>(lengthBuckets.Count);
        foreach (var kvp in lengthBuckets)
        {
            unfoundByLength.Add((kvp.Key, kvp.Value));
        }

        int remainingCount = secretArray.Length;
        int overlap = maxSecretLength - 1;
        string? fullExclude = string.IsNullOrWhiteSpace(excludePath) ? null : Path.GetFullPath(excludePath);

        byte[] byteBuffer = ArrayPool<byte>.Shared.Rent(ChunkSizeBytes);
        char[] charBuffer = ArrayPool<char>.Shared.Rent(overlap + ChunkSizeBytes);
        try
        {
            foreach (string path in Directory.EnumerateFiles(exportDirectory, "*", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                if (fullExclude is not null && string.Equals(Path.GetFullPath(path), fullExclude, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string relative = Path.GetRelativePath(exportDirectory, path).Replace('\\', '/');
                ScanFile(
                    path,
                    relative,
                    searchValues,
                    byteBuffer,
                    charBuffer,
                    overlap,
                    unfoundByLength,
                    foundPaths,
                    ref remainingCount);

                if (remainingCount == 0)
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(byteBuffer);
            ArrayPool<char>.Shared.Return(charBuffer);
        }

        return foundPaths;
    }

    private static HashSet<string> CollectUniqueSecrets(RedactionAnswerKey answerKey)
    {
        var uniqueSecrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var leak in answerKey.Leaks)
        {
            if (!string.IsNullOrEmpty(leak.Secret))
            {
                uniqueSecrets.Add(leak.Secret);
            }
        }

        foreach (var clean in answerKey.CleanDocuments)
        {
            if (!string.IsNullOrEmpty(clean.Secret))
            {
                uniqueSecrets.Add(clean.Secret);
            }
        }

        return uniqueSecrets;
    }

    private static void ScanFile(
        string path,
        string relativePath,
        SearchValues<string> searchValues,
        byte[] byteBuffer,
        char[] charBuffer,
        int overlap,
        List<(int Length, HashSet<string> Secrets)> unfoundByLength,
        Dictionary<string, string> foundPaths,
        ref int remainingCount)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 0,
            FileOptions.SequentialScan);

        int carry = 0;
        while (true)
        {
            int bytesRead = stream.Read(byteBuffer.AsSpan(0, ChunkSizeBytes));
            if (bytesRead == 0)
            {
                break;
            }

            Encoding.Latin1.GetChars(byteBuffer.AsSpan(0, bytesRead), charBuffer.AsSpan(carry, bytesRead));
            int totalChars = carry + bytesRead;
            ReadOnlySpan<char> window = charBuffer.AsSpan(0, totalChars);

            int pos = 0;
            while (pos < window.Length)
            {
                int rel = window[pos..].IndexOfAny(searchValues);
                if (rel < 0)
                {
                    break;
                }

                int matchIndex = pos + rel;
                RecordMatchesAt(window[matchIndex..], relativePath, unfoundByLength, foundPaths, ref remainingCount);
                if (remainingCount == 0)
                {
                    return;
                }

                pos = matchIndex + 1;
            }

            if (overlap > 0)
            {
                int nextCarry = Math.Min(overlap, totalChars);
                charBuffer.AsSpan(totalChars - nextCarry, nextCarry).CopyTo(charBuffer);
                carry = nextCarry;
            }
        }
    }

    private static void RecordMatchesAt(
        ReadOnlySpan<char> slice,
        string relativePath,
        List<(int Length, HashSet<string> Secrets)> unfoundByLength,
        Dictionary<string, string> foundPaths,
        ref int remainingCount)
    {
        for (int i = unfoundByLength.Count - 1; i >= 0; i--)
        {
            var (length, secrets) = unfoundByLength[i];
            if (slice.Length < length)
            {
                continue;
            }

            var lookup = secrets.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(slice[..length], out string? matched))
            {
                foundPaths[matched] = relativePath;
                secrets.Remove(matched);
                remainingCount--;
                if (secrets.Count == 0)
                {
                    unfoundByLength.RemoveAt(i);
                }

                if (remainingCount == 0)
                {
                    return;
                }
            }
        }
    }
}
