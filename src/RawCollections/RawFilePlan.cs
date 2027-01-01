using System.Diagnostics.CodeAnalysis;
using Zipper.Config;

namespace Zipper.RawCollections;

/// <summary>Exact loose and expanded counts before any evidence is rendered (FR-46).</summary>
internal sealed class RawFilePlan
{
    private static readonly (string Type, int Weight)[] Defaults =
    [
        ("eml", 200), ("docx", 200), ("xlsx", 120), ("pptx", 60), ("pdf", 200),
        ("odt", 40), ("ods", 30), ("odp", 20), ("rsmf", 129),
    ];

    private RawFilePlan(long count, int custodians, IReadOnlyList<FileTypeRatio> ratios)
    {
        LooseFiles = count;
        Custodians = custodians;
        Types = new FileTypePlan(ratios, count);
    }

    internal long LooseFiles { get; }
    internal int Custodians { get; }
    internal long EmptyRoots => Math.Max(0, Custodians - LooseFiles);
    internal FileTypePlan Types { get; }
    internal long MailboxMessages => checked(Types.GetTypeCount("pst") * 500);
    internal long ChatEvents => checked(Types.GetTypeCount("rsmf") * 50);
    internal bool MultipleMailboxesPerOwner => Types.GetTypeCount("pst") > Custodians;

    internal static bool TryCreate(
        long count,
        int? custodianCount,
        int? folders,
        string? type,
        string? types,
        bool pstAvailable,
        bool legacyAvailable,
        [NotNullWhen(true)] out RawFilePlan? plan,
        [NotNullWhen(false)] out string? error)
    {
        plan = null;
        if (count is < 1 or > 1_000_000)
        {
            error = "--count must be between 1 and 1000000 for a Raw Collection.";
            return false;
        }

        if (custodianCount is < 1 or > 1000)
        {
            error = "--custodian-count must be between 1 and 1000.";
            return false;
        }

        if (folders is < 1 or > 100)
        {
            error = "--folders must be between 1 and 100. Use --custodian-count for more roots.";
            return false;
        }

        if (folders.HasValue && custodianCount.HasValue && folders != custodianCount)
        {
            error = "--folders and --custodian-count must agree.";
            return false;
        }

        if (type is not null && types is not null)
        {
            error = "Specify only one of --type and --types.";
            return false;
        }

        int owners = custodianCount ?? folders ?? 1;
        IReadOnlyList<FileTypeRatio> ratios;
        if (type is null && types is null)
        {
            long mailboxes = pstAvailable ? Math.Min(owners, (count + 500) / 1000) : 0;
            ratios = DefaultRatios(count, mailboxes);
        }
        else
        {
            var available = Defaults.Select(entry => entry.Type).ToList();
            if (pstAvailable)
            {
                available.Add("pst");
            }

            if (legacyAvailable)
            {
                available.AddRange(["doc", "xls", "ppt"]);
            }

            if (type is not null)
            {
                string name = type.Trim().ToLowerInvariant();
                if (!available.Contains(name))
                {
                    error = $"Unsupported raw --type '{name}'. Supported types: {string.Join(", ", available)}.";
                    return false;
                }

                ratios = [new FileTypeRatio { Type = name, Weight = 1 }];
            }
            else if (!FileTypeRatioParser.TryParse(types, available, out ratios, out error))
            {
                return false;
            }
        }

        plan = new RawFilePlan(count, owners, ratios);
        error = null;
        return true;
    }

    private static List<FileTypeRatio> DefaultRatios(long count, long mailboxes)
    {
        // Scale the mix to give PST an integral quota, leaving all remainder ties in declared order.
        var ratios = new List<FileTypeRatio>(Defaults.Length + 1);
        if (mailboxes > 0)
        {
            ratios.Add(new FileTypeRatio { Type = "pst", Weight = mailboxes * Defaults.Sum(entry => entry.Weight) });
        }

        foreach (var (type, weight) in Defaults)
        {
            ratios.Add(new FileTypeRatio { Type = type, Weight = (count - mailboxes) * weight });
        }

        return ratios;
    }
}
