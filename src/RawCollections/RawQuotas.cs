using System.Globalization;
using System.Numerics;

namespace Zipper.RawCollections;

internal static class RawQuotas
{
    internal static readonly string[] Languages =
    [
        "en", "de", "fr", "es", "it", "pt", "nl", "pl", "cs", "hu", "ro", "sv", "da", "no", "fi", "tr",
        "el", "ru", "uk", "bg", "zh-Hans", "zh-Hant", "ja", "ko", "vi", "th", "id", "ms", "hi", "bn", "ta",
    ];

    internal static IReadOnlyDictionary<string, int> PrimaryLanguages(int count, string? specification, string fallback = "en")
        => Allocate(count, specification, fallback, CanonicalLanguage);

    internal static int MixedCount(IReadOnlyDictionary<string, int> primary, int eligible, int rate)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(eligible);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(eligible, primary.Values.Sum());
        if (rate is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(rate));
        }

        if (rate > 0 && primary.Values.Count(value => value > 0) < 2)
        {
            throw new ArgumentException("A positive mixed language rate requires two allocated languages.", nameof(rate));
        }

        return checked((eligible * rate + 50) / 100);
    }

    private static string CanonicalLanguage(string tag)
    {
        if (tag.Equals("zh", StringComparison.OrdinalIgnoreCase))
        {
            return "zh-Hans";
        }

        return Languages.FirstOrDefault(language => language.Equals(tag, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unsupported language '{tag}'. Supported languages include {string.Join(", ", Languages)}.");
    }

    internal static IReadOnlyDictionary<string, int> Allocate(
        int total, string? specification, string fallback, Func<string, string> canonicalize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(total);
        fallback = canonicalize(fallback);
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shares = new List<(string Key, string Amount)>();
        foreach (var entry in specification?.Split(',') ?? [])
        {
            int split = entry.LastIndexOf(':');
            if (split <= 0)
            {
                throw new ArgumentException($"Expected name:amount in '{entry}'.");
            }

            string key = canonicalize(entry[..split].Trim());
            if (!entries.TryAdd(key, entry))
            {
                throw new ArgumentException($"Duplicate declarations '{entries[key]}' and '{entry}'.");
            }

            shares.Add((key, entry[(split + 1)..].Trim()));
        }

        // Scale all shares to the same integer denominator so even sub-unit overflow is visible.
        int places = shares.Select(s => FractionDigits(s.Amount)).DefaultIfEmpty().Max();
        BigInteger scale = BigInteger.Pow(10, places);
        BigInteger denominator = 100 * scale;
        BigInteger remaining = total * denominator;
        var quotas = new Dictionary<string, BigInteger>();
        foreach (var (key, amount) in shares)
        {
            bool percent = amount.EndsWith('%');
            string digits = percent ? amount[..^1] : amount;
            int point = digits.IndexOf('.', StringComparison.Ordinal);
            if (percent && point > 0 && point < digits.Length - 1)
            {
                digits = digits.Remove(point, 1);
            }

            if (!digits.All(char.IsAsciiDigit) || !BigInteger.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            {
                throw new ArgumentException($"Invalid quota '{key}:{amount}'.");
            }

            BigInteger quota = percent ? value * total * BigInteger.Pow(10, places - FractionDigits(amount)) : value * denominator;
            remaining -= quota;
            if (remaining < 0)
            {
                throw new ArgumentException($"Quotas exceed {total} at '{key}:{amount}'.");
            }

            quotas.Add(key, quota);
        }

        if (remaining > 0)
        {
            quotas[fallback] = quotas.GetValueOrDefault(fallback) + remaining;
            if (!entries.ContainsKey(fallback))
            {
                shares.Add((fallback, string.Empty));
            }
        }

        var counts = quotas.ToDictionary(pair => pair.Key, pair => (int)(pair.Value / denominator));
        int extras = total - counts.Values.Sum();
        foreach (var share in shares.OrderByDescending(s => quotas[s.Key] % denominator).Take(extras))
        {
            counts[share.Key]++;
        }

        return counts;
    }

    private static int FractionDigits(string amount)
    {
        int point = amount.IndexOf('.', StringComparison.Ordinal);
        return point >= 0 && amount.EndsWith('%') ? Math.Max(0, amount.Length - point - 2) : 0;
    }
}
