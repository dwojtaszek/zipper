using System.Globalization;
using System.Text;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using Zipper.Cli;
using Zipper.Config;
using Zipper.Emails;
using Zipper.Utils;

namespace Zipper.Tests.Properties;

/// <summary>
/// Property-based invariant proofs for pure utility, encoding, hashing, naming,
/// file-type allocation, and CLI parsing components.
/// </summary>
[Trait("Category", "Property")]
[Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)]
public sealed class HelpersAndParsersPropertyTests
{
    private static readonly string[] KnownFileTypes = ["pdf", "jpg", "tiff", "eml", "docx", "xlsx"];
    private static readonly string[] SupportedEncodings =
    [
        "UTF-8", "ANSI", "UTF-16", "UTF-16LE", "UNICODE",
        "WINDOWS-1252", "WESTERN EUROPEAN (WINDOWS)", "ASCII",
    ];
    private static readonly string[] KnownExtensions =
    [
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".txt",
        ".jpg", ".jpeg", ".png", ".gif", ".eml", ".tiff", ".tif",
    ];

    // Loop 14: QuotedPrintableHelper RFC 2045 invariants + full round-trip decode proof.
    [Property]
    public void QuotedPrintableHelper_Encode_ShouldEnforceRfc2045LineLengthTrailingWhitespaceAndRoundTrip(
        NonNull<string> raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        // Strip unpaired surrogates so UTF-8 encoding is lossless on arbitrary .NET strings.
        var input = StripLoneSurrogates(raw.Get);
        string encoded = QuotedPrintableHelper.Encode(input);

        if (input.Length == 0)
        {
            Assert.Equal(string.Empty, encoded);
            return;
        }

        string[] lines = encoded.Split("\r\n", StringSplitOptions.None);
        foreach (string line in lines)
        {
            Assert.True(line.Length <= 76, $"QP line exceeded 76 chars ({line.Length}): '{line}'");
            if (line.Length > 0)
            {
                char last = line[^1];
                Assert.True(last != ' ' && last != '\t', $"QP line ended with unencoded whitespace: '{line}'");
            }
        }

        string expected = input.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        string decoded = DecodeQuotedPrintable(encoded);
        Assert.Equal(expected, decoded);
    }

    // Loop 15: NamingConventionHelper idempotence, convention case-insensitivity, and character-class invariants.
    [Property]
    public void NamingConventionHelper_ApplyConvention_ShouldBeIdempotentAndCaseInsensitive(
        NamingConventionPropertyInput input,
        bool padConvention)
    {
        string fieldName = $"{input.Token1}_{input.Token2}-{input.Token3}";
        string rawConvention = padConvention ? $"  {input.Convention.ToLowerInvariant()}  " : input.Convention;
        string once = NamingConventionHelper.ApplyConvention(fieldName, rawConvention);
        string canonical = NamingConventionHelper.ApplyConvention(fieldName, input.Convention);
        string twice = NamingConventionHelper.ApplyConvention(once, input.Convention);

        Assert.Equal(canonical, once);
        Assert.Equal(once, twice);

        if (string.Equals(input.Convention, "snake_case", StringComparison.Ordinal))
        {
            Assert.DoesNotContain("__", once, StringComparison.Ordinal);
            Assert.All(once, c => Assert.False(char.IsAsciiLetterUpper(c)));
        }
        else if (string.Equals(input.Convention, "UPPERCASE", StringComparison.Ordinal))
        {
            Assert.Equal(once.ToUpperInvariant(), once);
        }
        else if (string.Equals(input.Convention, "lowercase", StringComparison.Ordinal))
        {
            Assert.Equal(once.ToLowerInvariant(), once);
        }
    }

    // Loop 16: HashUtility length, lowercase hex alphabet, determinism, and single-bit avalanche.
    [Property]
    public void HashUtility_ComputeHashHex_ShouldSatisfyLengthAlphabetDeterminismAndAvalanche(
        NonEmptyArray<byte> payload,
        HashAlgorithm algo,
        byte flipTarget)
    {
        ArgumentNullException.ThrowIfNull(payload);

        byte[] bytes = payload.Get;
        string hex1 = HashUtility.ComputeHashHex(bytes, algo);
        string hex2 = HashUtility.ComputeHashHex(bytes, algo);

        int expectedLen = algo switch
        {
            HashAlgorithm.MD5 => 32,
            HashAlgorithm.SHA1 => 40,
            HashAlgorithm.SHA256 => 64,
            _ => throw new ArgumentOutOfRangeException(nameof(algo)),
        };

        Assert.Equal(expectedLen, hex1.Length);
        Assert.Equal(hex1, hex2);
        Assert.All(hex1, c => Assert.True((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f')));

        byte[] mutated = (byte[])bytes.Clone();
        int idx = flipTarget < mutated.Length ? flipTarget : 0;
        mutated[idx] ^= 0x01;
        string mutatedHex = HashUtility.ComputeHashHex(mutated, algo);
        Assert.NotEqual(hex1, mutatedHex);
    }

    // Loop 17: FileTypeRatioParser + FileTypePlan conservation and Hamilton largest-remainder quota bound.
    [Property]
    public void FileTypeRatioParser_AndPlan_ShouldConserveFileCountAndRespectHamiltonQuota(
        ushort w1Raw,
        ushort w2Raw,
        ushort w3Raw,
        ushort fileCountRaw)
    {
        long weight1 = 1L + w1Raw;
        long weight2 = 1L + w2Raw;
        long weight3 = 1L + w3Raw;
        long fileCount = 1L + (fileCountRaw % 5_000);

        string spec = $"{KnownFileTypes[0]}:{weight1},{KnownFileTypes[1]}:{weight2},{KnownFileTypes[2]}:{weight3}";
        Assert.True(FileTypeRatioParser.TryParse(spec, out var ratios, out var error), error);
        Assert.Null(error);
        Assert.Equal(3, ratios.Count);

        var plan = new FileTypePlan(ratios, fileCount);
        long total = plan.GetTypeCount(KnownFileTypes[0])
            + plan.GetTypeCount(KnownFileTypes[1])
            + plan.GetTypeCount(KnownFileTypes[2]);
        Assert.Equal(fileCount, total);

        double weightSum = weight1 + weight2 + weight3;
        long[] weights = [weight1, weight2, weight3];
        for (int i = 0; i < 3; i++)
        {
            double exactQuota = fileCount * (weights[i] / weightSum);
            double actual = plan.GetTypeCount(KnownFileTypes[i]);
            Assert.True(Math.Abs(actual - exactQuota) < 1.0, $"Quota drift for {KnownFileTypes[i]}: actual={actual}, exact={exactQuota}");
        }
    }

    // Loop 18: ArgumentHelpers ParseSize algebra + overflow rejection + SanitizeForEcho invariants.
    [Property]
    public void ArgumentHelpers_ParseSizeAndSanitizeForEcho_ShouldSatisfyAlgebraAndControlFreePostcondition(
        ushort valueRaw,
        byte unitPick,
        bool lowercaseUnit,
        NonNull<string> echoRaw)
    {
        ArgumentNullException.ThrowIfNull(echoRaw);

        long n = 1L + valueRaw;
        (string suffix, long mult) = (unitPick % 3) switch
        {
            0 => ("KB", 1024L),
            1 => ("MB", 1024L * 1024L),
            _ => ("GB", 1024L * 1024L * 1024L),
        };
        string renderedUnit = lowercaseUnit ? suffix.ToLowerInvariant() : suffix;
        long? parsed = ArgumentHelpers.ParseSize($"  {n}{renderedUnit}  ");
        Assert.Equal(n * mult, parsed);

        // Overflow must return null rather than wrap or throw.
        Assert.Null(ArgumentHelpers.ParseSize($"{long.MaxValue}GB"));

        string sanitized = ArgumentHelpers.SanitizeForEcho(echoRaw.Get);
        Assert.Equal(echoRaw.Get.Length, sanitized.Length);
        Assert.All(sanitized, c => Assert.False(char.IsControl(c)));
        Assert.Equal(sanitized, ArgumentHelpers.SanitizeForEcho(sanitized));
    }

    // Loop 19: EncodingHelper & ContentTypeHelper case-insensitivity, alias equivalence, and total fallback.
    [Property]
    public void EncodingHelper_AndContentTypeHelper_ShouldBeCaseInsensitiveAndTotal(
        byte encodingPick,
        byte extPick,
        bool flipCase,
        NonNull<string> arbitraryInput)
    {
        ArgumentNullException.ThrowIfNull(arbitraryInput);

        string encName = SupportedEncodings[encodingPick % SupportedEncodings.Length];
        string variedEnc = flipCase ? encName.ToLowerInvariant() : encName;
        Encoding? resolved = EncodingHelper.GetEncoding(variedEnc);
        Assert.NotNull(resolved);
        Assert.Equal(EncodingHelper.GetEncoding(encName), resolved);
        Assert.NotNull(EncodingHelper.GetEncodingOrDefault(arbitraryInput.Get));

        Assert.Equal(EncodingHelper.GetEncoding("UTF-16"), EncodingHelper.GetEncoding("UTF-16LE"));
        Assert.Equal(EncodingHelper.GetEncoding("UTF-16"), EncodingHelper.GetEncoding("UNICODE"));
        Assert.Equal(EncodingHelper.GetEncoding("ANSI"), EncodingHelper.GetEncoding("WINDOWS-1252"));

        string ext = KnownExtensions[extPick % KnownExtensions.Length];
        string variedExt = flipCase ? ext.ToUpperInvariant() : ext;
        string mime = ContentTypeHelper.GetContentTypeForExtension(variedExt);
        Assert.Equal(ContentTypeHelper.GetContentTypeForExtension(ext), mime);
        Assert.Contains("/", mime, StringComparison.Ordinal);

        string fallbackMime = ContentTypeHelper.GetContentTypeForExtension(arbitraryInput.Get);
        Assert.Contains("/", fallbackMime, StringComparison.Ordinal);
    }

    private static string StripLoneSurrogates(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    sb.Append(s[i]);
                    sb.Append(s[i + 1]);
                    i++;
                }
            }
            else if (!char.IsLowSurrogate(s[i]))
            {
                sb.Append(s[i]);
            }
        }

        return sb.ToString();
    }

    private static string DecodeQuotedPrintable(string encoded)
    {
        var bytes = new List<byte>(encoded.Length);
        for (int i = 0; i < encoded.Length; i++)
        {
            if (encoded[i] == '=')
            {
                if (i + 2 < encoded.Length && encoded[i + 1] == '\r' && encoded[i + 2] == '\n')
                {
                    i += 2;
                    continue;
                }

                if (i + 2 < encoded.Length
                    && byte.TryParse(encoded.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte decoded))
                {
                    bytes.Add(decoded);
                    i += 2;
                    continue;
                }
            }

            bytes.Add((byte)encoded[i]);
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
