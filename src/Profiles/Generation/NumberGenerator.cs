namespace Zipper.Profiles.Generation;

/// <summary>
/// Generates numeric string values based on the column definition.
/// Supports ranges and distributions (uniform, exponential, gaussian).
/// </summary>
internal sealed class NumberGenerator : IColumnValueGenerator
{
    private enum NumberMode
    {
        FileSize,
        PageCount,
        Constant,
        Exponential,
        Gaussian,
        UniformMaxInt,
        Uniform,
    }

    private readonly NumberMode mode;
    private readonly int min;
    private readonly int max;
    private readonly string? constantValue;
    private readonly double expLambda;
    private readonly double gaussMean;
    private readonly double gaussStdDev;

    /// <summary>
    /// Initializes a new instance of the <see cref="NumberGenerator"/> class.
    /// </summary>
    /// <param name="col">The column definition containing the range and distribution settings.</param>
    public NumberGenerator(ColumnDefinition col)
    {
        this.min = col.Range?.Min ?? 0;
        this.max = col.Range?.Max ?? 1000;

        if (col.Name.Equals("FILESIZE", StringComparison.OrdinalIgnoreCase) ||
            col.Name.Equals("FILE_SIZE", StringComparison.OrdinalIgnoreCase) ||
            col.Name.Equals("FILE SIZE", StringComparison.OrdinalIgnoreCase))
        {
            this.mode = NumberMode.FileSize;
        }
        else if (col.Name.Equals("PAGECOUNT", StringComparison.OrdinalIgnoreCase) ||
            col.Name.Equals("PAGE_COUNT", StringComparison.OrdinalIgnoreCase) ||
            col.Name.Equals("PAGE COUNT", StringComparison.OrdinalIgnoreCase))
        {
            this.mode = NumberMode.PageCount;
        }
        else if (this.max <= this.min)
        {
            this.mode = NumberMode.Constant;
            this.constantValue = this.min.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (string.Equals(col.Distribution, "exponential", StringComparison.Ordinal))
        {
            this.mode = NumberMode.Exponential;
            this.expLambda = 3.0 / (this.max - this.min);
        }
        else if (string.Equals(col.Distribution, "gaussian", StringComparison.Ordinal) || string.Equals(col.Distribution, "normal", StringComparison.Ordinal))
        {
            this.mode = NumberMode.Gaussian;
            this.gaussMean = this.min + (this.max - this.min) / 2.0;
            this.gaussStdDev = (this.max - this.min) / 6.0;
        }
        else if (this.max == int.MaxValue)
        {
            this.mode = NumberMode.UniformMaxInt;
        }
        else
        {
            this.mode = NumberMode.Uniform;
        }
    }

    /// <summary>
    /// Generates a numeric value according to the configured range and distribution.
    /// </summary>
    /// <returns>A string representation of the generated number.</returns>
    public bool IsRngFree => this.mode is NumberMode.FileSize or NumberMode.PageCount or NumberMode.Constant;

    public string Generate(ColumnGenerationContext context)
    {
        switch (this.mode)
        {
            case NumberMode.FileSize:
                return (context.FileData?.DataLength ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);

            case NumberMode.PageCount:
                return (context.FileData?.PageCount ?? 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

            case NumberMode.Constant:
                return this.constantValue!;

            case NumberMode.Exponential:
                return this.GenerateExponential(context.Seeded);

            case NumberMode.Gaussian:
                return this.GenerateGaussian(context.Seeded);

            case NumberMode.UniformMaxInt:
                return (this.min + (long)(context.Seeded.NextDouble() * ((long)this.max - this.min + 1))).ToString(System.Globalization.CultureInfo.InvariantCulture);

            default:
                return context.Seeded.Next(this.min, this.max + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private string GenerateExponential(Random random)
    {
        var value = this.min + (int)(-Math.Log(1 - random.NextDouble()) / this.expLambda);
        return Math.Min(value, this.max).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private string GenerateGaussian(Random random)
    {
        double u1 = 1.0 - random.NextDouble();
        double u2 = 1.0 - random.NextDouble();
        double z0 = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        int value = (int)Math.Round(this.gaussMean + z0 * this.gaussStdDev, MidpointRounding.ToEven);
        value = Math.Max(this.min, Math.Min(this.max, value));
        return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
