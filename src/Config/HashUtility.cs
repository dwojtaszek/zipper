using System.Security.Cryptography;

namespace Zipper.Config;

internal static class HashUtility
{
    internal static HashAlgorithm? GetColumnAlgorithm(string upperColumnName) =>
        upperColumnName switch
        {
            "MD5HASH" or "MD5_HASH" or "MD5 HASH" => HashAlgorithm.MD5,
            "SHA1HASH" or "SHA1_HASH" or "SHA1 HASH" => HashAlgorithm.SHA1,
            "SHA256HASH" or "SHA256_HASH" or "SHA256 HASH" => HashAlgorithm.SHA256,
            _ => null,
        };

    internal static string ComputeHashHex(ReadOnlySpan<byte> data, HashAlgorithm algo)
    {
        Span<byte> hashBuffer = stackalloc byte[32];
#pragma warning disable S4790 // Cryptographic algorithms should be robust
#pragma warning disable S4426 // Weak cryptographic algorithm
#pragma warning disable CA5350 // Weak cryptographic algorithm is used for e-discovery compat
        int written = algo switch
        {
            HashAlgorithm.MD5 => MD5.HashData(data, hashBuffer),
            HashAlgorithm.SHA1 => SHA1.HashData(data, hashBuffer),
            HashAlgorithm.SHA256 => SHA256.HashData(data, hashBuffer),
            _ => throw new ArgumentOutOfRangeException(nameof(algo)),
        };
#pragma warning restore CA5350
#pragma warning restore S4426
#pragma warning restore S4790
        return Convert.ToHexStringLower(hashBuffer[..written]);
    }

    internal static Random CreateSeededRandom(FileGenerationRequest request, long workItemIndex)
    {
#pragma warning disable S2245 // Pseudo-randomness is safe for mock metadata generation
        var seed = request.Metadata.Seed.HasValue
            ? unchecked((int)(request.Metadata.Seed.Value + workItemIndex))
            : (int)workItemIndex;
        return new Random(seed);
#pragma warning restore S2245
    }

    internal static string GenerateSimulatedHash(HashAlgorithm algo, Random rng)
    {
        const string chars = "0123456789abcdef";
        var length = algo switch
        {
            HashAlgorithm.MD5 => 32,
            HashAlgorithm.SHA1 => 40,
            HashAlgorithm.SHA256 => 64,
            _ => 32,
        };
        Span<char> buffer = stackalloc char[length];
        for (int i = 0; i < length; i++)
            buffer[i] = chars[rng.Next(chars.Length)];
        return new string(buffer);
    }
}
