using System.Text;

namespace Zipper.Profiles.Generation;

using Zipper.Profiles.Data;

internal sealed class EmailAddressGenerator : IColumnValueGenerator
{
    private static readonly string[] Domains = { "example.com", "company.org", "corp.net", "business.io", "enterprise.co" };
    [ThreadStatic]
    private static StringBuilder? threadSb;

    private readonly bool multiValue;
    private readonly int multiValueMin;
    private readonly int multiValueMax;
    private readonly string multiValueDelimiter;

    public EmailAddressGenerator(ColumnDefinition col, ProfileSettings settings)
    {
        this.multiValue = col.MultiValue;
        this.multiValueMin = col.MultiValueCount?.Min ?? 1;
        this.multiValueMax = col.MultiValueCount?.Max ?? 3;
        this.multiValueDelimiter = settings.MultiValueDelimiter;
    }

    public string Generate(ColumnGenerationContext context)
    {
        var random = context.Seeded;
        if (!this.multiValue)
        {
            return GenerateSingle(random);
        }

        var count = random.Next(this.multiValueMin, this.multiValueMax + 1);
        if (count == 0)
        {
            return string.Empty;
        }

        if (count == 1)
        {
            return GenerateSingle(random);
        }

        return BuildMultiValue(random, count, this.multiValueDelimiter);
    }

    private static string BuildMultiValue(Random random, int count, string delimiter)
    {
        var sb = threadSb ??= new StringBuilder(256);
        sb.Clear();
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append(delimiter);
            }

            sb.Append(Names.FirstNamesLower[random.Next(Names.FirstNamesLower.Length)]);
            sb.Append('.');
            sb.Append(Names.LastNamesLower[random.Next(Names.LastNamesLower.Length)]);
            sb.Append('@');
            sb.Append(Domains[random.Next(Domains.Length)]);
        }

        return sb.ToString();
    }

    private static string GenerateSingle(Random random)
    {
        var firstName = Names.FirstNamesLower[random.Next(Names.FirstNamesLower.Length)];
        var lastName = Names.LastNamesLower[random.Next(Names.LastNamesLower.Length)];
        var domain = Domains[random.Next(Domains.Length)];
        return string.Concat(firstName, ".", lastName, "@", domain);
    }
}
