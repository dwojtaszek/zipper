namespace Zipper.Profiles.Generation;

internal interface IColumnValueGenerator
{
    bool IsRngFree => false;

    string Generate(ColumnGenerationContext context);
}
