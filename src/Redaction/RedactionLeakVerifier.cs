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
        var fileContents = new List<(string RelativePath, string Text)>();
        foreach (string path in Directory.EnumerateFiles(exportDirectory, "*", SearchOption.AllDirectories)
                     .Order(StringComparer.Ordinal))
        {
            if (fullExclude is not null && string.Equals(Path.GetFullPath(path), fullExclude, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string relative = Path.GetRelativePath(exportDirectory, path).Replace('\\', '/');
            byte[] bytes = File.ReadAllBytes(path);
            fileContents.Add((relative, Encoding.Latin1.GetString(bytes)));
        }

        var findings = new List<RedactionLeakFinding>();
        int detected = 0;
        int missed = 0;

        foreach (var leak in answerKey.Leaks)
        {
            string? hit = FindSecret(fileContents, leak.Secret);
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
            string? hit = FindSecret(fileContents, clean.Secret);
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

    private static string? FindSecret(List<(string RelativePath, string Text)> files, string secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return null;
        }

        foreach (var (relativePath, text) in files)
        {
            if (text.Contains(secret, StringComparison.Ordinal))
            {
                return relativePath;
            }
        }

        return null;
    }
}
