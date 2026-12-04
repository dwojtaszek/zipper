namespace Zipper.Profiles.Generation;

internal sealed class IdentifierGenerator : IColumnValueGenerator
{
    private static ReadOnlySpan<char> TwoDigits =>
        "00010203040506070809101112131415161718192021222324252627282930313233343536373839404142434445464748495051525354555657585960616263646566676869707172737475767778798081828384858687888990919293949596979899";

    public bool IsRngFree => true;

    public string Generate(ColumnGenerationContext context) => FormatDocId(context.NativeFileIndex);

    internal static string FormatDocId(long index)
    {
        if ((ulong)index < 100_000_000UL)
        {
            return string.Create(11, (uint)index, static (span, val) =>
            {
                span[0] = 'D';
                span[1] = 'O';
                span[2] = 'C';
                uint hi = val / 10000u;
                uint lo = val - (hi * 10000u);
                uint d0 = hi / 100u;
                uint d1 = hi - (d0 * 100u);
                uint d2 = lo / 100u;
                uint d3 = lo - (d2 * 100u);
                var digits = TwoDigits;
                span[3] = digits[(int)(d0 * 2)];
                span[4] = digits[(int)((d0 * 2) + 1)];
                span[5] = digits[(int)(d1 * 2)];
                span[6] = digits[(int)((d1 * 2) + 1)];
                span[7] = digits[(int)(d2 * 2)];
                span[8] = digits[(int)((d2 * 2) + 1)];
                span[9] = digits[(int)(d3 * 2)];
                span[10] = digits[(int)((d3 * 2) + 1)];
            });
        }

        return $"DOC{index:D8}";
    }
}
