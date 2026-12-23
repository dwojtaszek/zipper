using System.Globalization;

namespace Zipper.Emails;

/// <summary>
/// Fixed UTC-offset table for <c>--time-zone-spread</c>. Offsets and the
/// America/New_York 2024-03-10 daylight saving transition are encoded here so
/// output does not depend on system time-zone data.
/// </summary>
internal static class TimeZoneSpread
{
    internal const string Rfc5322Format = "ddd, dd MMM yyyy HH:mm:ss zzz";
    internal const string LoadFileFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>
    /// 2024-03-10 02:00 local EST jumps to 03:00 EDT (UTC-5 to UTC-4).
    /// 02:00–02:59 local does not exist.
    /// </summary>
    internal static readonly DateTimeOffset NewYorkBeforeDst =
        new(2024, 3, 10, 1, 30, 0, new TimeSpan(-5, 0, 0));

    internal static readonly DateTimeOffset NewYorkAfterDst =
        new(2024, 3, 10, 3, 30, 0, new TimeSpan(-4, 0, 0));

    private static readonly ZoneSlot[] Table =
    [
        new(TimeSpan.Zero, null),
        new(new TimeSpan(1, 0, 0), null),
        new(new TimeSpan(2, 0, 0), null),
        new(new TimeSpan(5, 30, 0), null),
        new(new TimeSpan(5, 45, 0), null),
        new(new TimeSpan(8, 0, 0), null),
        new(new TimeSpan(9, 0, 0), null),
        new(new TimeSpan(12, 0, 0), null),
        new(new TimeSpan(-3, -30, 0), null),
        new(new TimeSpan(-8, 0, 0), null),
        new(new TimeSpan(-5, 0, 0), NewYorkBeforeDst),
        new(new TimeSpan(-4, 0, 0), NewYorkAfterDst),
    ];

    internal static IReadOnlyList<TimeSpan> Offsets { get; } = Table.Select(slot => slot.Offset).ToArray();

    internal static Email Apply(Email email, int seed, long recordNumber)
    {
        ArgumentNullException.ThrowIfNull(email);
        var slot = Table[ZoneIndex(seed, recordNumber)];
        if (slot.Planted is { } planted)
        {
            return email with
            {
                SentDate = DateTime.SpecifyKind(planted.UtcDateTime, DateTimeKind.Utc),
                UtcOffset = planted.Offset,
            };
        }

        return email with { UtcOffset = slot.Offset };
    }

    /// <summary>
    /// Same mix the Answer Key content plan uses: Seed plus the record's own
    /// number (the original's number for copies).
    /// </summary>
    internal static int ZoneIndex(int seed, long recordNumber)
    {
        int mixed = unchecked(seed + (int)recordNumber);
        int length = Table.Length;
        int index = mixed % length;
        return index < 0 ? index + length : index;
    }

    internal static DateTimeOffset ToZoned(Email email)
    {
        ArgumentNullException.ThrowIfNull(email);
        var utc = DateTime.SpecifyKind(email.SentDate, DateTimeKind.Utc);
        return new DateTimeOffset(utc, TimeSpan.Zero).ToOffset(email.UtcOffset);
    }

    internal static string FormatRfc5322(Email email)
    {
        ArgumentNullException.ThrowIfNull(email);
        if (email.UtcOffset == TimeSpan.Zero)
        {
            return email.SentDate.ToString(Rfc5322Format, CultureInfo.InvariantCulture);
        }

        return ToZoned(email).ToString(Rfc5322Format, CultureInfo.InvariantCulture);
    }

    internal static bool TryFormatRfc5322(Email email, Span<char> destination, out int charsWritten)
    {
        ArgumentNullException.ThrowIfNull(email);
        if (email.UtcOffset == TimeSpan.Zero)
        {
            return email.SentDate.TryFormat(destination, out charsWritten, Rfc5322Format, CultureInfo.InvariantCulture);
        }

        return ToZoned(email).TryFormat(destination, out charsWritten, Rfc5322Format, CultureInfo.InvariantCulture);
    }

    internal static string FormatLoadFile(Email email)
    {
        ArgumentNullException.ThrowIfNull(email);
        if (email.UtcOffset == TimeSpan.Zero)
        {
            return email.SentDate.ToString(LoadFileFormat, CultureInfo.InvariantCulture);
        }

        return ToZoned(email).ToString(LoadFileFormat, CultureInfo.InvariantCulture);
    }

    internal static string FormatOffset(TimeSpan offset)
    {
        char sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{abs.Hours:D2}:{abs.Minutes:D2}");
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly record struct ZoneSlot(TimeSpan Offset, DateTimeOffset? Planted);
}
