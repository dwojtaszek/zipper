using System.IO.Compression;
using System.Text;
using NodaTime;

namespace RawCalendar;

internal static class Program
{
    private static void Main()
    {
        var zones = DateTimeZoneProviders.Tzdb;
        Console.WriteLine(zones.VersionId);
        foreach (var (id, transition) in new[]
        {
            ("America/New_York", Instant.FromUtc(2024, 3, 10, 7, 0)),
            ("America/New_York", Instant.FromUtc(2024, 11, 3, 6, 0)),
            ("Europe/Berlin", Instant.FromUtc(2024, 3, 31, 1, 0)),
            ("Europe/Berlin", Instant.FromUtc(2024, 10, 27, 1, 0)),
        })
        {
            Report(zones[id], transition - Duration.FromSeconds(1));
            Report(zones[id], transition);
        }

        foreach (string id in new[] { "UTC", "Asia/Tokyo", "Asia/Shanghai", "Asia/Singapore", "Asia/Kolkata", "Asia/Kathmandu" })
        {
            Report(zones[id], Instant.FromUtc(2024, 1, 1, 0, 0));
        }

        var ny = zones["America/New_York"];
        var begin = ny.AtStartOfDay(new LocalDate(2024, 3, 9)).ToInstant();
        var end = ny.AtStartOfDay(new LocalDate(2024, 3, 15)).ToInstant();
        Console.WriteLine(FormattableString.Invariant($"gap-seconds {(end - begin).TotalSeconds}"));

        // Report actual runtime normalization separately from precomposed pack output.
        foreach (string sample in new[] { "e\u0301", "é", "e\u0300" })
        {
            Console.WriteLine("normalized " + Convert.ToHexString(Encoding.UTF8.GetBytes(sample.Normalize(NormalizationForm.FormC))));
        }
        using var stream = File.Open("names.zip", FileMode.CreateNew);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        for (int i = 1; i <= 2; i++)
        {
            string title = File.ReadAllText(FormattableString.Invariant($"title-{i}.txt"));
            if (!string.Equals(title, "Café", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Expected precomposed title");
            }

            string path = FormattableString.Invariant($"owner/Documents/{title}-{i}.txt");
            var entry = archive.CreateEntry(path);
            entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var output = entry.Open();
            output.Write(Encoding.UTF8.GetBytes(path));
        }
    }

    private static void Report(DateTimeZone zone, Instant instant)
    {
        Console.WriteLine(FormattableString.Invariant($"{zone.Id} {instant.ToUnixTimeSeconds()} {zone.GetUtcOffset(instant).Seconds}"));
    }
}
