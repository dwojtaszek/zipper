using NodaTime;
using NodaTime.Text;

namespace Zipper.RawCollections;

/// <summary>Display zones for <c>--timezones auto</c> (FR-49).</summary>
internal static class RawZones
{
    internal static readonly IReadOnlyDictionary<string, string[]> ByLanguage = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["en"] = ["America/New_York", "Europe/London"],
        ["de"] = ["Europe/Berlin"],
        ["fr"] = ["Europe/Paris"],
        ["es"] = ["Europe/Madrid"],
        ["it"] = ["Europe/Rome"],
        ["pt"] = ["Europe/Lisbon"],
        ["nl"] = ["Europe/Amsterdam"],
        ["pl"] = ["Europe/Warsaw"],
        ["cs"] = ["Europe/Prague"],
        ["hu"] = ["Europe/Budapest"],
        ["ro"] = ["Europe/Bucharest"],
        ["sv"] = ["Europe/Stockholm"],
        ["da"] = ["Europe/Copenhagen"],
        ["no"] = ["Europe/Oslo"],
        ["fi"] = ["Europe/Helsinki"],
        ["tr"] = ["Europe/Istanbul"],
        ["el"] = ["Europe/Athens"],
        ["ru"] = ["Europe/Moscow"],
        ["uk"] = ["Europe/Kyiv"],
        ["bg"] = ["Europe/Sofia"],
        ["zh-Hans"] = ["Asia/Shanghai"],
        ["zh-Hant"] = ["Asia/Taipei"],
        ["ja"] = ["Asia/Tokyo"],
        ["ko"] = ["Asia/Seoul"],
        ["vi"] = ["Asia/Ho_Chi_Minh"],
        ["th"] = ["Asia/Bangkok"],
        ["id"] = ["Asia/Jakarta"],
        ["ms"] = ["Asia/Kuala_Lumpur"],
        ["hi"] = ["Asia/Kolkata"],
        ["bn"] = ["Asia/Dhaka"],
        ["ta"] = ["Asia/Kolkata"],
    };

    /// <summary>A pinned IANA zone, or a fixed offset such as +05:30.</summary>
    internal static DateTimeZone Zone(string id)
        => DateTimeZoneProviders.Tzdb.GetZoneOrNull(id)
            ?? DateTimeZone.ForOffset(OffsetPattern.CreateWithInvariantCulture("+HH:mm").Parse(id).Value);

    /// <param name="primary">One owner's Loose File count per canonical primary language.</param>
    internal static string Auto(
        IReadOnlyDictionary<string, int> primary, string reportingZone, long seed, string libraryRevision, int owner)
    {
        var majority = primary
            .Where(pair => pair.Value > 0)
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .FirstOrDefault();
        if (majority is null || !ByLanguage.TryGetValue(majority, out var zones))
        {
            return reportingZone;
        }

        ulong key = RawKey.Of(FormattableString.Invariant($"raw-zone|{seed}|{libraryRevision}|{owner}"));
        return zones[(int)(key % (ulong)zones.Length)];
    }
}
