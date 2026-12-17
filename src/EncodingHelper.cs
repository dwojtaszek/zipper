using System.Collections.Frozen;
using System.Text;

namespace Zipper;

/// <summary>
/// Provides centralized encoding resolution for the application.
/// </summary>
internal static class EncodingHelper
{
    internal const string SupportedNames = "UTF-8, UTF-16, UTF-16LE, UNICODE, ANSI, WINDOWS-1252, WESTERN EUROPEAN (WINDOWS), ASCII";

    private static readonly Encoding? Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252);

    private static readonly FrozenDictionary<string, Encoding?> EncodingsByName =
        new Dictionary<string, Encoding?>(StringComparer.OrdinalIgnoreCase)
        {
            ["UTF-8"] = Encoding.UTF8,
            ["ANSI"] = Windows1252,
            ["UTF-16"] = Encoding.Unicode,
            ["UTF-16LE"] = Encoding.Unicode,
            ["UNICODE"] = Encoding.Unicode,
            ["WINDOWS-1252"] = Windows1252,
            ["WESTERN EUROPEAN (WINDOWS)"] = Windows1252,
            ["ASCII"] = Encoding.ASCII,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets an Encoding instance from an encoding name.
    /// </summary>
    /// <param name="encodingName">Name of the encoding (e.g., "UTF-8", "ANSI", "UTF-16").</param>
    /// <returns>Encoding instance or null if not found.</returns>
    public static Encoding? GetEncoding(string? encodingName)
    {
        if (encodingName is null)
        {
            return null;
        }

        return EncodingsByName.TryGetValue(encodingName, out var encoding) ? encoding : null;
    }

    /// <summary>
    /// Gets an Encoding instance from an encoding name with a default fallback.
    /// </summary>
    /// <param name="encodingName">Name of the encoding.</param>
    /// <returns>Encoding instance (defaults to UTF-8 if not found).</returns>
    public static Encoding GetEncodingOrDefault(string? encodingName)
    {
        return GetEncoding(encodingName) ?? Encoding.UTF8;
    }
}
