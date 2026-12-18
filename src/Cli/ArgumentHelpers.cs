using System.Text;
using Zipper.Config;

namespace Zipper.Cli;

internal static class ArgumentHelpers
{
    private static readonly (string Suffix, long Multiplier)[] SizeMultipliers =
    [
        ("KB", 1024L),
        ("MB", 1024L * 1024L),
        ("GB", 1024L * 1024L * 1024L),
    ];

    internal static long? ParseSize(string size)
    {
        var span = size.AsSpan().Trim();

        foreach (var (suffix, multiplier) in SizeMultipliers)
        {
            if (span.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var numberPart = span[..^suffix.Length];
                if (long.TryParse(numberPart, System.Globalization.CultureInfo.InvariantCulture, out var value))
                {
                    try
                    {
                        checked
                        {
                            return value * multiplier;
                        }
                    }
                    catch (OverflowException)
                    {
                        return null;
                    }
                }

                return null;
            }
        }

        return null;
    }

    internal static DistributionType? GetDistributionFromName(string name)
    {
        if (string.Equals(name, "PROPORTIONAL", StringComparison.OrdinalIgnoreCase)) return DistributionType.Proportional;
        if (string.Equals(name, "GAUSSIAN", StringComparison.OrdinalIgnoreCase)) return DistributionType.Gaussian;
        if (string.Equals(name, "EXPONENTIAL", StringComparison.OrdinalIgnoreCase)) return DistributionType.Exponential;
        return null;
    }

    internal static Encoding? GetEncodingFromName(string name) => EncodingHelper.GetEncoding(name);

    internal static LoadFileFormat? GetLoadFileFormat(string name)
    {
        if (string.Equals(name, "DAT", StringComparison.OrdinalIgnoreCase)) return LoadFileFormat.Dat;
        if (string.Equals(name, "OPT", StringComparison.OrdinalIgnoreCase)) return LoadFileFormat.Opt;
        if (string.Equals(name, "CSV", StringComparison.OrdinalIgnoreCase)) return LoadFileFormat.Csv;
        if (string.Equals(name, "XML", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "EDRMXML", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "EDRM-XML", StringComparison.OrdinalIgnoreCase))
        {
            return LoadFileFormat.EdrmXml;
        }

        if (string.Equals(name, "CONCORDANCE", StringComparison.OrdinalIgnoreCase)) return LoadFileFormat.Concordance;

        if (!name.Contains('-', StringComparison.Ordinal))
        {
            return null;
        }

        return name.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
        {
            "DAT" => LoadFileFormat.Dat,
            "OPT" => LoadFileFormat.Opt,
            "CSV" => LoadFileFormat.Csv,
            "XML" or "EDRMXML" => LoadFileFormat.EdrmXml,
            "CONCORDANCE" => LoadFileFormat.Concordance,
            _ => null,
        };
    }

    internal static ZipCompressionMethod? GetCompressionMethodFromName(string name)
    {
        if (string.Equals(name, "STORE", StringComparison.OrdinalIgnoreCase)) return ZipCompressionMethod.Store;
        if (string.Equals(name, "DEFLATE", StringComparison.OrdinalIgnoreCase)) return ZipCompressionMethod.Deflate;
        if (string.Equals(name, "DEFLATE64", StringComparison.OrdinalIgnoreCase)) return ZipCompressionMethod.Deflate64;
        if (string.Equals(name, "BZIP2", StringComparison.OrdinalIgnoreCase)) return ZipCompressionMethod.BZip2;
        return null;
    }

    internal static string SanitizeForEcho(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        if (!value.Any(char.IsControl))
        {
            return value;
        }

        return string.Create(value.Length, value, static (span, state) =>
        {
            for (int i = 0; i < state.Length; i++)
            {
                span[i] = char.IsControl(state[i]) ? '?' : state[i];
            }
        });
    }
}
