namespace Zipper.Profiles.Generation;

internal sealed class BooleanGenerator : IColumnValueGenerator
{
    private readonly int truePct;
    private readonly string trueValue;
    private readonly string falseValue;

    public BooleanGenerator(ColumnDefinition col)
    {
        this.truePct = col.TruePercentage ?? 50;
        (this.trueValue, this.falseValue) = col.Format?.ToLowerInvariant() switch
        {
            "truefalse" => ("True", "False"),
            "10" => ("1", "0"),
            _ => ("Y", "N"),
        };
    }

    public string Generate(ColumnGenerationContext context)
        => context.Seeded.Next(100) < this.truePct ? this.trueValue : this.falseValue;
}
