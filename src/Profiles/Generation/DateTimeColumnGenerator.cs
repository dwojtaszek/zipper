using System.Globalization;

namespace Zipper.Profiles.Generation;

internal sealed class DateTimeColumnGenerator : IColumnValueGenerator
{
    private const int MaxCachedRangeDays = 4096;
    private static readonly string[] IsoHourMinuteSuffixes = BuildIsoHourMinuteSuffixes();

    private readonly DateTime minDate;
    private readonly int rangeDays;
    private readonly string format;
    private readonly bool isStandardIsoUtc;
    private readonly string?[]? dayPrefixCache;

    public DateTimeColumnGenerator(ColumnDefinition col, ProfileSettings settings)
    {
        this.minDate = DateTime.Parse(col.DateRange?.Min ?? "2020-01-01", CultureInfo.InvariantCulture);
        var maxDate = DateTime.Parse(col.DateRange?.Max ?? "2024-12-31", CultureInfo.InvariantCulture);
        this.rangeDays = (maxDate - this.minDate).Days;
        this.format = col.Format ?? settings.DateTimeFormat;
        this.isStandardIsoUtc = this.format == "yyyy-MM-ddTHH:mm:ssZ"
            && this.minDate.TimeOfDay == TimeSpan.Zero
            && this.rangeDays >= 0
            && this.rangeDays <= MaxCachedRangeDays;
        if (this.isStandardIsoUtc)
        {
            this.dayPrefixCache = new string?[this.rangeDays + 1];
        }
    }

    private static string[] BuildIsoHourMinuteSuffixes()
    {
        var arr = new string[24 * 60];
        for (int h = 0; h < 24; h++)
        {
            for (int m = 0; m < 60; m++)
            {
                arr[(h * 60) + m] = $"{h:D2}:{m:D2}:00Z";
            }
        }

        return arr;
    }

    public string Generate(ColumnGenerationContext context)
    {
        if (this.isStandardIsoUtc)
        {
            int dayOffset = this.rangeDays <= 0 ? 0 : context.Seeded.Next(this.rangeDays + 1);
            int hour = context.Seeded.Next(24);
            int minute = context.Seeded.Next(60);
            string prefix = this.dayPrefixCache![dayOffset]
                ??= this.minDate.AddDays(dayOffset).ToString("yyyy-MM-dd'T'", CultureInfo.InvariantCulture);
            return string.Concat(prefix, IsoHourMinuteSuffixes[(hour * 60) + minute]);
        }

        var date = this.rangeDays <= 0
            ? this.minDate.AddHours(context.Seeded.Next(24)).AddMinutes(context.Seeded.Next(60))
            : this.minDate.AddDays(context.Seeded.Next(this.rangeDays + 1)).AddHours(context.Seeded.Next(24)).AddMinutes(context.Seeded.Next(60));
        return date.ToString(this.format, CultureInfo.InvariantCulture);
    }
}
