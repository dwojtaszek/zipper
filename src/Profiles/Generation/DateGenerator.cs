using System.Globalization;

namespace Zipper.Profiles.Generation;

internal sealed class DateGenerator : IColumnValueGenerator
{
    private const int MaxCachedRangeDays = 4096;
    private readonly DateTime minDate;
    private readonly int rangeDays;
    private readonly string format;
    private readonly string?[]? cache;

    public DateGenerator(ColumnDefinition col, ProfileSettings settings)
    {
        this.minDate = DateTime.Parse(col.DateRange?.Min ?? "2020-01-01", CultureInfo.InvariantCulture);
        var maxDate = DateTime.Parse(col.DateRange?.Max ?? "2024-12-31", CultureInfo.InvariantCulture);
        this.rangeDays = (maxDate - this.minDate).Days;
        this.format = col.Format ?? settings.DateFormat;
        if (this.rangeDays >= 0 && this.rangeDays <= MaxCachedRangeDays)
        {
            this.cache = new string?[this.rangeDays + 1];
        }
    }

    public string Generate(ColumnGenerationContext context)
    {
        int offset = this.rangeDays <= 0 ? 0 : context.Seeded.Next(this.rangeDays + 1);
        if (this.cache is not null)
        {
            return this.cache[offset] ??= this.minDate.AddDays(offset).ToString(this.format, CultureInfo.InvariantCulture);
        }

        return this.minDate.AddDays(offset).ToString(this.format, CultureInfo.InvariantCulture);
    }
}
