using System.Diagnostics.CodeAnalysis;
using System.Numerics;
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

    private readonly string[] _typeNames;

    private RawFilePlan(long count, int custodians, IReadOnlyList<FileTypeRatio> ratios)
    {
        LooseFiles = count;
        Custodians = custodians;
        _typeNames = [.. ratios.Select(ratio => ratio.Type).OrderByDescending(name => name == "pst")];
        Types = new FileTypePlan(ratios, count);
    }

    internal long LooseFiles { get; }
    internal int Custodians { get; }
    internal long EmptyRoots => Math.Max(0, Custodians - LooseFiles);
    internal FileTypePlan Types { get; }
    internal long MailboxMessages => checked(Types.GetTypeCount("pst") * 500);
    internal long ChatEvents => checked(Types.GetTypeCount("rsmf") * 50);
    internal bool MultipleMailboxesPerOwner => Types.GetTypeCount("pst") > Custodians;

    /// <summary>Loose Files per type for each Custodian Root, in owner order (FR-48).</summary>
    internal IReadOnlyList<IReadOnlyDictionary<string, int>> PerCustodian(DistributionType distribution)
    {
        var free = OwnerTotals(distribution);
        var owners = free.Select(_ => new Dictionary<string, int>(StringComparer.Ordinal)).ToList<Dictionary<string, int>>();

        // Each type follows the owners' free slots, so that the skew of the distribution
        // does not decide who gets which type. PST comes first: one per owner while they last.
        long slots = LooseFiles;
        foreach (string type in _typeNames)
        {
            long count = Types.GetTypeCount(type);
            if (count == 0)
            {
                continue;
            }

            int[] share = type == "pst" && count <= free.Count(left => left > 0)
                ? [.. free.Select((_, i) => i < count ? 1 : 0)]
                : Split(count, free, slots);
            slots -= count;
            for (int i = 0; i < free.Length; i++)
            {
                if (share[i] > 0)
                {
                    owners[i].Add(type, share[i]);
                    free[i] -= share[i];
                }
            }
        }

        return owners;
    }

    /// <summary>Largest remainder split of <paramref name="count"/> by weight, ties in owner order.</summary>
    private static int[] Split<T>(long count, T[] weights, long sum)
        where T : IBinaryInteger<T>
    {
        var shares = weights.Select(weight => (int)(count * long.CreateChecked(weight) / sum)).ToArray();
        long extras = count - shares.Sum(share => (long)share);
        foreach (int i in Enumerable.Range(0, weights.Length)
            .OrderByDescending(i => count * long.CreateChecked(weights[i]) % sum)
            .Take((int)extras))
        {
            shares[i]++;
        }

        return shares;
    }

    private int[] OwnerTotals(DistributionType distribution)
    {
        int active = (int)Math.Min(Custodians, LooseFiles);

        // Whole-number weights keep a last-bit difference between math libraries from moving a file.
        var weights = Enumerable.Range(0, active).Select(i => (long)Math.Round(1_000_000 * distribution switch
        {
            DistributionType.Gaussian => Math.Exp(-18 * Math.Pow((i + 0.5) / active - 0.5, 2)),
            DistributionType.Exponential => Math.Exp(-2.0 * i / active),
            _ => 1,
        }, MidpointRounding.ToEven)).ToArray();
        var totals = new int[Custodians];
        var extra = Split(LooseFiles - active, weights, weights.Sum());
        for (int i = 0; i < active; i++)
        {
            totals[i] = 1 + extra[i];
        }

        return totals;
    }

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
