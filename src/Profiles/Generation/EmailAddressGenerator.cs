using System.Text;

namespace Zipper.Profiles.Generation;

using Zipper.Profiles.Data;

internal sealed class EmailAddressGenerator : IColumnValueGenerator
{
    private static readonly string[] AtDomains = { "@example.com", "@company.org", "@corp.net", "@business.io", "@enterprise.co" };
    private static readonly string[] FirstNamesWithDot = Array.ConvertAll(Names.FirstNamesLower, static n => n + ".");
    private static readonly string?[] SingleEmailCache = new string?[FirstNamesWithDot.Length * Names.LastNamesLower.Length * AtDomains.Length];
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
        var firsts = FirstNamesWithDot;
        var lasts = Names.LastNamesLower;
        var domains = AtDomains;

        if (count <= 12 && delimiter.Length <= 4)
        {
            Span<char> buf = stackalloc char[512];
            int pos = 0;
            bool singleCharDelim = delimiter.Length == 1;
            char delimChar = singleCharDelim ? delimiter[0] : '\0';
            int firstLen = firsts.Length;
            int lastLen = lasts.Length;
            int domainLen = domains.Length;

            for (int i = 0; i < count; i++)
            {
                string first = firsts[random.Next(firstLen)];
                string last = lasts[random.Next(lastLen)];
                string domain = domains[random.Next(domainLen)];

                int needed = (i > 0 ? delimiter.Length : 0) + first.Length + last.Length + domain.Length;
                if (pos + needed > buf.Length)
                {
                    var sb = threadSb ??= new StringBuilder(512);
                    sb.Clear();
                    sb.Append(buf[..pos]);
                    if (i > 0)
                    {
                        sb.Append(delimiter);
                    }

                    sb.Append(first).Append(last).Append(domain);
                    for (int j = i + 1; j < count; j++)
                    {
                        sb.Append(delimiter);
                        sb.Append(firsts[random.Next(firstLen)]);
                        sb.Append(lasts[random.Next(lastLen)]);
                        sb.Append(domains[random.Next(domainLen)]);
                    }

                    return sb.ToString();
                }

                if (i > 0)
                {
                    if (singleCharDelim)
                    {
                        buf[pos++] = delimChar;
                    }
                    else
                    {
                        delimiter.AsSpan().CopyTo(buf.Slice(pos));
                        pos += delimiter.Length;
                    }
                }

                first.AsSpan().CopyTo(buf.Slice(pos));
                pos += first.Length;
                last.AsSpan().CopyTo(buf.Slice(pos));
                pos += last.Length;
                domain.AsSpan().CopyTo(buf.Slice(pos));
                pos += domain.Length;
            }

            return new string(buf[..pos]);
        }

        var fallbackSb = threadSb ??= new StringBuilder(512);
        fallbackSb.Clear();
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                fallbackSb.Append(delimiter);
            }

            fallbackSb.Append(firsts[random.Next(firsts.Length)]);
            fallbackSb.Append(lasts[random.Next(lasts.Length)]);
            fallbackSb.Append(domains[random.Next(domains.Length)]);
        }

        return fallbackSb.ToString();
    }

    private static string GenerateSingle(Random random)
    {
        int fi = random.Next(FirstNamesWithDot.Length);
        int li = random.Next(Names.LastNamesLower.Length);
        int di = random.Next(AtDomains.Length);
        int idx = (((fi * Names.LastNamesLower.Length) + li) * AtDomains.Length) + di;
        return SingleEmailCache[idx] ??= string.Concat(FirstNamesWithDot[fi], Names.LastNamesLower[li], AtDomains[di]);
    }
}
