using System.Collections.Concurrent;

namespace Zipper.Utils;

/// <summary>
/// Utility for applying field naming conventions (UPPERCASE, PascalCase, lowercase, snake_case).
/// </summary>
internal static class NamingConventionHelper
{
    private static readonly ConcurrentDictionary<(string Name, string Convention), string> Cache = new();
    private const int MaxStackallocThreshold = 256;

    /// <summary>
    /// Applies the specified naming convention to a field name.
    /// </summary>
    /// <param name="name">The original field name.</param>
    /// <param name="convention">The convention to apply (UPPERCASE, PascalCase, lowercase, snake_case).</param>
    /// <returns>The transformed field name.</returns>
    public static string ApplyConvention(string name, string? convention)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        var normalizedConvention = NormalizeConvention(convention);
        if (normalizedConvention is null)
        {
            return name;
        }

        return Cache.GetOrAdd((name, normalizedConvention), key =>
            key.Convention switch
            {
                "LOWERCASE" => key.Name.ToLowerInvariant(),
                "UPPERCASE" => key.Name.ToUpperInvariant(),
                "PASCALCASE" => ToPascalCase(key.Name),
                "SNAKE_CASE" => ToSnakeCase(key.Name),
                _ => key.Name,
            });
    }

    private static string? NormalizeConvention(string? convention)
    {
        if (string.IsNullOrWhiteSpace(convention))
        {
            return null;
        }

        var trimmed = convention.AsSpan().Trim();
        if (trimmed.Equals("LOWERCASE", StringComparison.OrdinalIgnoreCase)) return "LOWERCASE";
        if (trimmed.Equals("UPPERCASE", StringComparison.OrdinalIgnoreCase)) return "UPPERCASE";
        if (trimmed.Equals("PASCALCASE", StringComparison.OrdinalIgnoreCase)) return "PASCALCASE";
        if (trimmed.Equals("SNAKE_CASE", StringComparison.OrdinalIgnoreCase)) return "SNAKE_CASE";
        return null;
    }

    internal static string NormalizeAlphanumericUpper(string column)
    {
        if (column.Length == 0)
        {
            return string.Empty;
        }

        Span<char> buffer = column.Length <= MaxStackallocThreshold
            ? stackalloc char[column.Length]
            : new char[column.Length];

        int len = 0;
        for (int i = 0; i < column.Length; i++)
        {
            char c = column[i];
            if (char.IsLetterOrDigit(c))
            {
                buffer[len++] = char.ToUpperInvariant(c);
            }
        }

        return new string(buffer[..len]);
    }

    internal static string ToPascalCase(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var src = name.AsSpan();
        Span<char> buffer = src.Length <= MaxStackallocThreshold
            ? stackalloc char[src.Length]
            : new char[src.Length];

        int written = 0;
        bool atWordStart = true;

        for (int i = 0; i < src.Length; i++)
        {
            char c = src[i];
            if (IsWordSeparator(c))
            {
                atWordStart = true;
                continue;
            }

            if (!atWordStart && IsCamelBoundary(src, i))
            {
                atWordStart = true;
            }

            buffer[written++] = atWordStart ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c);
            atWordStart = false;
        }

        return new string(buffer[..written]);
    }

    private static string ToSnakeCase(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var src = name.AsSpan();
        // Worst case: every character gets a preceding underscore (2x length).
        int maxLen = src.Length * 2;
        Span<char> buffer = maxLen <= MaxStackallocThreshold
            ? stackalloc char[maxLen]
            : new char[maxLen];

        int written = 0;
        bool prevWasSeparator = false;

        for (int i = 0; i < src.Length; i++)
        {
            char c = src[i];
            if (IsWordSeparator(c))
            {
                if (!prevWasSeparator)
                {
                    buffer[written++] = '_';
                    prevWasSeparator = true;
                }

                continue;
            }

            if (!prevWasSeparator && written > 0 && IsCamelBoundary(src, i))
            {
                buffer[written++] = '_';
            }

            buffer[written++] = char.ToLowerInvariant(c);
            prevWasSeparator = false;
        }

        return new string(buffer[..written]);
    }

    private static bool IsWordSeparator(char c) => c == '_' || c == '-' || char.IsWhiteSpace(c);

    private static bool IsCamelBoundary(ReadOnlySpan<char> src, int index)
    {
        if (index <= 0)
        {
            return false;
        }

        char prev = src[index - 1];
        char curr = src[index];
        if (!char.IsAsciiLetterUpper(curr))
        {
            return false;
        }

        if (char.IsAsciiLetterLower(prev) || char.IsAsciiDigit(prev))
        {
            return true;
        }

        return char.IsAsciiLetterUpper(prev)
            && index + 1 < src.Length
            && char.IsAsciiLetterLower(src[index + 1]);
    }
}
