using System.Text;

namespace Zipper.RoundTrip;

/// <summary>
/// QR Model 2 encoder for alphanumeric payloads at ECC M (versions 1–3).
/// </summary>
internal static class QrEncoder
{
    private const string AlphanumericCharset = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";
    private const int FormatMaskXor = 0x5412;
    private const int FormatBchPoly = 0x537;

    internal static bool[,] Encode(string alphanumeric)
    {
        ArgumentNullException.ThrowIfNull(alphanumeric);
        int version = ChooseVersion(alphanumeric.Length);
        var data = BuildDataCodewords(alphanumeric, version);
        var block = ReedSolomon.Protect(data, EcCodewords(version));
        int size = Size(version);
        var reserved = new bool[size, size];
        var modules = new bool[size, size];
        PlaceFunctionPatterns(modules, reserved, version);
        PlaceData(modules, reserved, block, RemainderBits(version));
        int mask = ChooseMask(modules, reserved, size);
        ApplyMask(modules, reserved, size, mask);
        PlaceFormat(modules, size, mask);
        return modules;
    }

    internal static bool TryDecode(bool[,] modules, out string payload)
    {
        payload = string.Empty;
        int size = modules.GetLength(0);
        if (size != modules.GetLength(1) || (size - 17) % 4 != 0)
        {
            return false;
        }

        int version = (size - 17) / 4;
        if (version is < 1 or > 3)
        {
            return false;
        }

        var reserved = new bool[size, size];
        var dummy = new bool[size, size];
        PlaceFunctionPatterns(dummy, reserved, version);
        if (!TryReadFormat(modules, size, out int mask))
        {
            return false;
        }

        var unmasked = (bool[,])modules.Clone();
        ApplyMask(unmasked, reserved, size, mask);
        var bits = ReadDataBits(unmasked, reserved, size, RemainderBits(version));
        return TryParseAlphanumeric(bits, DataCodewords(version) * 8, out payload);
    }

    internal static int Size(int version) => (4 * version) + 17;

    internal static int ChooseVersion(int alphanumericLength)
    {
        if (alphanumericLength <= 20)
        {
            return 1;
        }

        if (alphanumericLength <= 38)
        {
            return 2;
        }

        if (alphanumericLength <= 61)
        {
            return 3;
        }

        throw new ArgumentOutOfRangeException(nameof(alphanumericLength), alphanumericLength, "Payload exceeds QR version 3 alphanumeric ECC M capacity.");
    }

    private static int DataCodewords(int version) => version switch { 1 => 16, 2 => 28, _ => 44 };

    private static int EcCodewords(int version) => version switch { 1 => 10, 2 => 16, _ => 26 };

    private static int RemainderBits(int version) => version == 1 ? 0 : 7;

    private static int AlignmentCenter(int version) => version switch { 2 => 18, 3 => 22, _ => -1 };

    private static byte[] BuildDataCodewords(string text, int version)
    {
        var bits = new BitBuffer();
        bits.Append(0b0010, 4);
        bits.Append(text.Length, 9);
        for (int i = 0; i < text.Length;)
        {
            if (i + 1 < text.Length)
            {
                bits.Append((Alnum(text[i]) * 45) + Alnum(text[i + 1]), 11);
                i += 2;
            }
            else
            {
                bits.Append(Alnum(text[i]), 6);
                i++;
            }
        }

        int capacity = DataCodewords(version) * 8;
        bits.Append(0, Math.Min(4, capacity - bits.Length));
        bits.PadToByte();
        byte[] pad = [0xEC, 0x11];
        int padIndex = 0;
        while (bits.Length < capacity)
        {
            bits.Append(pad[padIndex & 1], 8);
            padIndex++;
        }

        return bits.ToBytes(capacity / 8);
    }

    private static int Alnum(char ch)
    {
        int index = AlphanumericCharset.IndexOf(ch, StringComparison.Ordinal);
        if (index < 0)
        {
            throw new ArgumentException($"Character '{ch}' is not QR alphanumeric.", nameof(ch));
        }

        return index;
    }

    private static void PlaceFunctionPatterns(bool[,] modules, bool[,] reserved, int version)
    {
        int size = Size(version);
        PlaceFinder(modules, reserved, 0, 0);
        PlaceFinder(modules, reserved, size - 7, 0);
        PlaceFinder(modules, reserved, 0, size - 7);
        PlaceSeparators(reserved, size);
        PlaceTiming(modules, reserved, size);
        int alignment = AlignmentCenter(version);
        if (alignment >= 0)
        {
            PlaceAlignment(modules, reserved, alignment, alignment);
        }

        ReserveFormat(reserved, size);
        Set(modules, reserved, 8, size - 8, dark: true); // dark module
    }

    private static void PlaceFinder(bool[,] modules, bool[,] reserved, int x, int y)
    {
        for (int dy = -1; dy <= 7; dy++)
        {
            for (int dx = -1; dx <= 7; dx++)
            {
                int px = x + dx;
                int py = y + dy;
                if (px < 0 || py < 0 || px >= modules.GetLength(1) || py >= modules.GetLength(0))
                {
                    continue;
                }

                bool dark = dx is >= 0 and <= 6 && dy is >= 0 and <= 6
                    && (dx is 0 or 6 || dy is 0 or 6 || (dx is >= 2 and <= 4 && dy is >= 2 and <= 4));
                Set(modules, reserved, px, py, dark);
            }
        }
    }

    private static void PlaceSeparators(bool[,] reserved, int size)
    {
        for (int i = 0; i < 8; i++)
        {
            Reserve(reserved, 7, i);
            Reserve(reserved, i, 7);
            Reserve(reserved, size - 8, i);
            Reserve(reserved, size - 8 + i, 7);
            Reserve(reserved, 7, size - 8 + i);
            Reserve(reserved, i, size - 8);
        }
    }

    private static void PlaceTiming(bool[,] modules, bool[,] reserved, int size)
    {
        for (int i = 8; i < size - 8; i++)
        {
            bool dark = i % 2 == 0;
            Set(modules, reserved, 6, i, dark);
            Set(modules, reserved, i, 6, dark);
        }
    }

    private static void PlaceAlignment(bool[,] modules, bool[,] reserved, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                bool dark = dx is -2 or 2 || dy is -2 or 2 || (dx == 0 && dy == 0);
                Set(modules, reserved, cx + dx, cy + dy, dark);
            }
        }
    }

    private static void ReserveFormat(bool[,] reserved, int size)
    {
        for (int i = 0; i <= 8; i++)
        {
            Reserve(reserved, 8, i);
            Reserve(reserved, i, 8);
        }

        for (int i = 0; i < 8; i++)
        {
            Reserve(reserved, 8, size - 1 - i);
            Reserve(reserved, size - 1 - i, 8);
        }
    }

    private static void PlaceData(bool[,] modules, bool[,] reserved, byte[] codewords, int remainderBits)
    {
        int size = modules.GetLength(0);
        int bitLength = (codewords.Length * 8) + remainderBits;
        int bitIndex = 0;
        int direction = -1;
        for (int x = size - 1; x > 0; x -= 2)
        {
            if (x == 6)
            {
                x--;
            }

            for (int yStart = 0; yStart < size; yStart++)
            {
                int y = direction < 0 ? size - 1 - yStart : yStart;
                for (int dx = 0; dx < 2; dx++)
                {
                    int px = x - dx;
                    if (reserved[y, px])
                    {
                        continue;
                    }

                    bool dark = false;
                    if (bitIndex < codewords.Length * 8)
                    {
                        int b = codewords[bitIndex >> 3];
                        dark = ((b >> (7 - (bitIndex & 7))) & 1) != 0;
                    }

                    modules[y, px] = dark;
                    bitIndex++;
                    if (bitIndex >= bitLength)
                    {
                        return;
                    }
                }
            }

            direction = -direction;
        }
    }

    private static byte[] ReadDataBits(bool[,] modules, bool[,] reserved, int size, int remainderBits)
    {
        var bits = new List<bool>(size * size);
        int direction = -1;
        for (int x = size - 1; x > 0; x -= 2)
        {
            if (x == 6)
            {
                x--;
            }

            for (int yStart = 0; yStart < size; yStart++)
            {
                int y = direction < 0 ? size - 1 - yStart : yStart;
                for (int dx = 0; dx < 2; dx++)
                {
                    int px = x - dx;
                    if (!reserved[y, px])
                    {
                        bits.Add(modules[y, px]);
                    }
                }
            }

            direction = -direction;
        }

        int dataBits = bits.Count - remainderBits;
        int byteCount = dataBits / 8;
        var bytes = new byte[byteCount];
        for (int i = 0; i < byteCount * 8; i++)
        {
            if (bits[i])
            {
                bytes[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            }
        }

        return bytes;
    }

    private static bool TryParseAlphanumeric(byte[] data, int dataBitCapacity, out string payload)
    {
        payload = string.Empty;
        var reader = new BitReader(data, dataBitCapacity);
        if (reader.Read(4) != 0b0010)
        {
            return false;
        }

        int count = reader.Read(9);
        var chars = new StringBuilder(count);
        int remaining = count;
        while (remaining >= 2)
        {
            int pair = reader.Read(11);
            chars.Append(AlphanumericCharset[pair / 45]);
            chars.Append(AlphanumericCharset[pair % 45]);
            remaining -= 2;
        }

        if (remaining == 1)
        {
            chars.Append(AlphanumericCharset[reader.Read(6)]);
        }

        payload = chars.ToString();
        return true;
    }

    private static int ChooseMask(bool[,] modules, bool[,] reserved, int size)
    {
        int bestMask = 0;
        int bestScore = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, reserved, size, mask);
            PlaceFormat(candidate, size, mask);
            int score = Penalty(candidate, size);
            if (score < bestScore)
            {
                bestScore = score;
                bestMask = mask;
            }
        }

        return bestMask;
    }

    private static void ApplyMask(bool[,] modules, bool[,] reserved, int size, int mask)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (!reserved[y, x] && MaskBit(mask, y, x))
                {
                    modules[y, x] = !modules[y, x];
                }
            }
        }
    }

    private static bool MaskBit(int mask, int y, int x) => mask switch
    {
        0 => ((y + x) & 1) == 0,
        1 => (y & 1) == 0,
        2 => x % 3 == 0,
        3 => (y + x) % 3 == 0,
        4 => (((y >> 1) + (x / 3)) & 1) == 0,
        5 => ((y * x) & 1) + ((y * x) % 3) == 0,
        6 => ((((y * x) & 1) + ((y * x) % 3)) & 1) == 0,
        _ => ((((y + x) & 1) + ((y * x) % 3)) & 1) == 0,
    };

    private static void PlaceFormat(bool[,] modules, int size, int mask)
    {
        int bits = FormatBits(mask);
        for (int i = 0; i <= 5; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            modules[i, 8] = dark;
            modules[8, size - 1 - i] = dark;
        }

        bool bit6 = ((bits >> 6) & 1) != 0;
        modules[7, 8] = bit6;
        modules[8, size - 7] = bit6;
        bool bit7 = ((bits >> 7) & 1) != 0;
        modules[8, 8] = bit7;
        modules[8, size - 8] = bit7;
        bool bit8 = ((bits >> 8) & 1) != 0;
        modules[8, 7] = bit8;
        modules[size - 7, 8] = bit8;
        for (int i = 9; i <= 14; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            modules[8, 14 - i] = dark;
            modules[size - 15 + i, 8] = dark;
        }
    }

    private static bool TryReadFormat(bool[,] modules, int size, out int mask)
    {
        int bits = 0;
        for (int i = 0; i <= 5; i++)
        {
            if (modules[i, 8])
            {
                bits |= 1 << i;
            }
        }

        if (modules[7, 8])
        {
            bits |= 1 << 6;
        }

        if (modules[8, 8])
        {
            bits |= 1 << 7;
        }

        if (modules[8, 7])
        {
            bits |= 1 << 8;
        }

        for (int i = 9; i <= 14; i++)
        {
            if (modules[8, 14 - i])
            {
                bits |= 1 << i;
            }
        }

        bits ^= FormatMaskXor;
        mask = bits & 7;
        return ((bits >> 3) & 3) == 0; // ECC M
    }

    private static int FormatBits(int mask)
    {
        int data = mask; // ECC M = 00 in the top 2 of 5 bits
        int rem = data << 10;
        for (int i = 14; i >= 10; i--)
        {
            if (((rem >> i) & 1) != 0)
            {
                rem ^= FormatBchPoly << (i - 10);
            }
        }

        return ((data << 10) | rem) ^ FormatMaskXor;
    }

    private static int Penalty(bool[,] modules, int size)
    {
        return PenaltyRuns(modules, size)
            + PenaltyBlocks(modules, size)
            + PenaltyFinders(modules, size)
            + PenaltyBalance(modules, size);
    }

    private static int PenaltyRuns(bool[,] modules, int size)
    {
        int score = 0;
        for (int y = 0; y < size; y++)
        {
            score += RunPenalty(modules, size, y, row: true);
            score += RunPenalty(modules, size, y, row: false);
        }

        return score;
    }

    private static int RunPenalty(bool[,] modules, int size, int index, bool row)
    {
        int score = 0;
        bool last = Module(modules, 0, index, row);
        int run = 1;
        for (int i = 1; i < size; i++)
        {
            bool dark = Module(modules, i, index, row);
            if (dark == last)
            {
                run++;
                continue;
            }

            if (run >= 5)
            {
                score += 3 + (run - 5);
            }

            last = dark;
            run = 1;
        }

        if (run >= 5)
        {
            score += 3 + (run - 5);
        }

        return score;
    }

    private static int PenaltyBlocks(bool[,] modules, int size)
    {
        int score = 0;
        for (int y = 0; y < size - 1; y++)
        {
            for (int x = 0; x < size - 1; x++)
            {
                bool dark = modules[y, x];
                if (dark == modules[y, x + 1] && dark == modules[y + 1, x] && dark == modules[y + 1, x + 1])
                {
                    score += 3;
                }
            }
        }

        return score;
    }

    private static int PenaltyFinders(bool[,] modules, int size)
    {
        int score = 0;
        for (int y = 0; y < size; y++)
        {
            score += FinderPenalty(modules, size, y, row: true);
            score += FinderPenalty(modules, size, y, row: false);
        }

        return score;
    }

    private static int FinderPenalty(bool[,] modules, int size, int index, bool row)
    {
        int score = 0;
        int bits = 0;
        for (int i = 0; i < size; i++)
        {
            bits = ((bits << 1) & 0x7FF) | (Module(modules, i, index, row) ? 1 : 0);
            if (i < 10)
            {
                continue;
            }

            if ((bits & 0x7FF) is 0x05D or 0x5D0)
            {
                score += 40;
            }
        }

        return score;
    }

    private static int PenaltyBalance(bool[,] modules, int size)
    {
        int dark = 0;
        int total = size * size;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (modules[y, x])
                {
                    dark++;
                }
            }
        }

        int k = Math.Abs((dark * 20) - (total * 10)) / total;
        return k * 10;
    }

    private static bool Module(bool[,] modules, int i, int index, bool row)
        => row ? modules[index, i] : modules[i, index];

    private static void Set(bool[,] modules, bool[,] reserved, int x, int y, bool dark)
    {
        modules[y, x] = dark;
        reserved[y, x] = true;
    }

    private static void Reserve(bool[,] reserved, int x, int y) => reserved[y, x] = true;

    private sealed class BitBuffer
    {
        private readonly List<byte> _bytes = [];
        private int _bitLength;

        public int Length => _bitLength;

        public void Append(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                int byteIndex = _bitLength >> 3;
                if (byteIndex == _bytes.Count)
                {
                    _bytes.Add(0);
                }

                if (((value >> i) & 1) != 0)
                {
                    _bytes[byteIndex] |= (byte)(1 << (7 - (_bitLength & 7)));
                }

                _bitLength++;
            }
        }

        public void PadToByte()
        {
            int rem = _bitLength & 7;
            if (rem != 0)
            {
                Append(0, 8 - rem);
            }
        }

        public byte[] ToBytes(int count)
        {
            var result = new byte[count];
            int copy = Math.Min(count, _bytes.Count);
            _bytes.CopyTo(0, result, 0, copy);
            return result;
        }
    }

    private sealed class BitReader(byte[] data, int bitCapacity)
    {
        private int _position;

        public int Read(int count)
        {
            int value = 0;
            for (int i = 0; i < count && _position < bitCapacity; i++)
            {
                int b = data[_position >> 3];
                value = (value << 1) | ((b >> (7 - (_position & 7))) & 1);
                _position++;
            }

            return value;
        }
    }

    private static class ReedSolomon
    {
        private static readonly byte[] Exp = new byte[512];
        private static readonly byte[] Log = new byte[256];

        static ReedSolomon()
        {
            int x = 1;
            for (int i = 0; i < 255; i++)
            {
                Exp[i] = (byte)x;
                Log[x] = (byte)i;
                x <<= 1;
                if (x >= 256)
                {
                    x ^= 0x11D;
                }
            }

            for (int i = 255; i < 512; i++)
            {
                Exp[i] = Exp[i - 255];
            }
        }

        internal static byte[] Protect(byte[] data, int ecCount)
        {
            var generator = Generator(ecCount);
            var result = new byte[data.Length + ecCount];
            data.CopyTo(result, 0);
            for (int i = 0; i < data.Length; i++)
            {
                byte coef = result[i];
                if (coef == 0)
                {
                    continue;
                }

                for (int j = 0; j < generator.Length; j++)
                {
                    result[i + j] ^= Mul(generator[j], coef);
                }
            }

            var ec = new byte[ecCount];
            Array.Copy(result, data.Length, ec, 0, ecCount);
            var block = new byte[data.Length + ecCount];
            data.CopyTo(block, 0);
            ec.CopyTo(block, data.Length);
            return block;
        }

        private static byte[] Generator(int count)
        {
            byte[] poly = [1];
            for (int i = 0; i < count; i++)
            {
                var next = new byte[poly.Length + 1];
                byte factor = Exp[i];
                for (int j = 0; j < poly.Length; j++)
                {
                    next[j] ^= poly[j];
                    next[j + 1] ^= Mul(poly[j], factor);
                }

                poly = next;
            }

            return poly;
        }

        private static byte Mul(byte a, byte b)
        {
            if (a == 0 || b == 0)
            {
                return 0;
            }

            return Exp[Log[a] + Log[b]];
        }
    }
}
