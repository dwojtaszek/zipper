using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Zipper.RawCollections;

internal static class RawKey
{
    /// <summary>The same value on every host and worker count, unlike a shared random stream.</summary>
    internal static ulong Of(string text)
        => BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
