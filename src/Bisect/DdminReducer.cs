namespace Zipper.Bisect;

/// <summary>
/// Deterministic implementation of Zeller &amp; Hildebrandt's ddmin delta-debugging algorithm.
/// </summary>
internal static class DdminReducer
{
    internal static IReadOnlyList<T> Reduce<T>(
        IReadOnlyList<T> items,
        Func<IReadOnlyList<T>, bool> reproducesFailure,
        int maxSteps,
        out int stepsUsed)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(reproducesFailure);

        stepsUsed = 0;
        var current = items.ToList();
        int n = 2;

        while (current.Count >= 2 && stepsUsed < maxSteps)
        {
            var chunks = Partition(current, n);
            bool reduced = false;

            foreach (var chunk in chunks)
            {
                if (stepsUsed >= maxSteps)
                {
                    break;
                }

                stepsUsed++;
                if (reproducesFailure(chunk))
                {
                    current = chunk;
                    n = 2;
                    reduced = true;
                    break;
                }
            }

            if (reduced || stepsUsed >= maxSteps)
            {
                continue;
            }

            for (int i = 0; i < chunks.Count && stepsUsed < maxSteps; i++)
            {
                var complement = BuildComplement(chunks, i);
                if (complement.Count == 0)
                {
                    continue;
                }

                stepsUsed++;
                if (reproducesFailure(complement))
                {
                    current = complement;
                    n = Math.Max(n - 1, 2);
                    reduced = true;
                    break;
                }
            }

            if (!reduced)
            {
                if (n >= current.Count)
                {
                    break;
                }

                n = Math.Min(current.Count, n * 2);
            }
        }

        return current;
    }

    internal static List<string> StripOptionalFlags(
        IReadOnlyList<string> args,
        Func<IReadOnlyList<string>, bool> reproducesFailure,
        int maxSteps,
        ref int stepsUsed,
        out List<string> strippedFlags)
    {
        string[] candidates = ["--with-text", "--with-metadata", "--with-families"];
        var current = args.ToList();
        strippedFlags = [];

        foreach (var flag in candidates)
        {
            if (stepsUsed >= maxSteps)
            {
                break;
            }

            if (!current.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var without = current.Where(a => !string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)).ToList();
            stepsUsed++;
            if (reproducesFailure(without))
            {
                current = without;
                strippedFlags.Add(flag);
            }
        }

        return current;
    }

    internal static async Task<(IReadOnlyList<T> Minimal, int StepsUsed)> ReduceAsync<T>(
        IReadOnlyList<T> items,
        Func<IReadOnlyList<T>, Task<bool>> reproducesFailure,
        int maxSteps)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(reproducesFailure);

        int stepsUsed = 0;
        var current = items.ToList();
        int n = 2;

        while (current.Count >= 2 && stepsUsed < maxSteps)
        {
            var chunks = Partition(current, n);
            bool reduced = false;

            foreach (var chunk in chunks)
            {
                if (stepsUsed >= maxSteps)
                {
                    break;
                }

                stepsUsed++;
                if (await reproducesFailure(chunk).ConfigureAwait(false))
                {
                    current = chunk;
                    n = 2;
                    reduced = true;
                    break;
                }
            }

            if (reduced || stepsUsed >= maxSteps)
            {
                continue;
            }

            for (int i = 0; i < chunks.Count && stepsUsed < maxSteps; i++)
            {
                var complement = BuildComplement(chunks, i);
                if (complement.Count == 0)
                {
                    continue;
                }

                stepsUsed++;
                if (await reproducesFailure(complement).ConfigureAwait(false))
                {
                    current = complement;
                    n = Math.Max(n - 1, 2);
                    reduced = true;
                    break;
                }
            }

            if (!reduced)
            {
                if (n >= current.Count)
                {
                    break;
                }

                n = Math.Min(current.Count, n * 2);
            }
        }

        return (current, stepsUsed);
    }

    internal static async Task<(List<string> Args, List<string> StrippedFlags, int StepsUsed)> StripOptionalFlagsAsync(
        IReadOnlyList<string> args,
        Func<IReadOnlyList<string>, Task<bool>> reproducesFailure,
        int maxSteps,
        int initialSteps)
    {
        string[] candidates = ["--with-text", "--with-metadata", "--with-families"];
        var current = args.ToList();
        var strippedFlags = new List<string>();
        int stepsUsed = initialSteps;

        foreach (var flag in candidates)
        {
            if (stepsUsed >= maxSteps)
            {
                break;
            }

            if (!current.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var without = current.Where(a => !string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)).ToList();
            stepsUsed++;
            if (await reproducesFailure(without).ConfigureAwait(false))
            {
                current = without;
                strippedFlags.Add(flag);
            }
        }

        return (current, strippedFlags, stepsUsed);
    }

    private static List<List<T>> Partition<T>(List<T> items, int n)
    {
        int count = Math.Min(n, items.Count);
        var result = new List<List<T>>(count);
        int baseSize = items.Count / count;
        int remainder = items.Count % count;
        int offset = 0;

        for (int i = 0; i < count; i++)
        {
            int size = baseSize + (i < remainder ? 1 : 0);
            result.Add(items.GetRange(offset, size));
            offset += size;
        }

        return result;
    }

    private static List<T> BuildComplement<T>(List<List<T>> chunks, int excludeIndex)
    {
        var complement = new List<T>();
        for (int i = 0; i < chunks.Count; i++)
        {
            if (i != excludeIndex)
            {
                complement.AddRange(chunks[i]);
            }
        }

        return complement;
    }
}
