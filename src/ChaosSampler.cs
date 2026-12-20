namespace Zipper;

internal class ChaosSampler
{
    private readonly HashSet<long> targetLines;

    public ChaosSampler(
        long totalLines,
        string? chaosAmount,
        Random random,
        string? chaosCluster = null,
        int? clusterSliceSize = null,
        IReadOnlyList<long>? eligibleLines = null)
    {
        ValidateTotalLines(totalLines);
        if (eligibleLines is not null)
        {
            this.targetLines = SampleEligible(eligibleLines, chaosAmount, random);
            return;
        }

        int targetCount = ParseChaosAmount(chaosAmount, (int)totalLines);
        this.targetLines = string.IsNullOrWhiteSpace(chaosCluster)
            || string.Equals(chaosCluster.Trim(), "uniform", StringComparison.OrdinalIgnoreCase)
            ? SelectTargetLines((int)totalLines, targetCount, random)
            : SelectClusteredTargetLines((int)totalLines, targetCount, random, chaosCluster, clusterSliceSize);
    }

    private static HashSet<long> SampleEligible(IReadOnlyList<long> eligibleLines, string? chaosAmount, Random random)
    {
        if (eligibleLines.Count == 0)
        {
            return [];
        }

        int targetCount = ParseChaosAmount(chaosAmount, eligibleLines.Count);
        var local = SelectTargetLines(eligibleLines.Count, Math.Min(targetCount, eligibleLines.Count), random);
        var shifted = new HashSet<long>(local.Count);
        foreach (long offset in local)
        {
            shifted.Add(eligibleLines[(int)offset - 1]);
        }

        return shifted;
    }

    internal static void ValidateTotalLines(long totalLines)
    {
        if (totalLines > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLines), "Chaos Engine does not support load files larger than Int32.MaxValue lines due to Floyd's sampling algorithm constraints.");
        }

        if (totalLines <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalLines), "Chaos Engine requires a positive totalLines count.");
        }
    }

    public bool ShouldIntercept(long lineNumber) => this.targetLines.Contains(lineNumber);

    /// <summary>Gets the sampled 1-based line numbers.</summary>
    public IReadOnlySet<long> TargetLines => this.targetLines;

    public static int ParseChaosAmount(string? chaosAmount, int totalLines) =>
        checked((int)Math.Min(totalLines, ParseChaosAmount(chaosAmount, (long)totalLines)));

    public static long ParseChaosAmount(string? chaosAmount, long totalLines)
    {
        if (string.IsNullOrEmpty(chaosAmount))
        {
            return Math.Max(1L, totalLines / 100);
        }

        string trimmed = chaosAmount.Trim();

        if (trimmed.Length > 0 && trimmed[^1] == '%')
        {
            string pctStr = trimmed[..^1].Trim();
            if (double.TryParse(pctStr, System.Globalization.CultureInfo.InvariantCulture, out var pct))
            {
                if (double.IsNaN(pct) || pct < 0)
                {
                    throw new ArgumentException("Chaos amount percentage must be a non-negative number.", nameof(chaosAmount));
                }
                if (pct == 0)
                {
                    return 0;
                }
                long count;
                if (totalLines <= int.MaxValue)
                {
                    if (pct > 100)
                    {
                        return totalLines;
                    }

                    // Preserve historical seeded target counts for existing supported record totals.
                    count = (long)(totalLines * pct / 100.0);
                }
                else
                {
                    decimal exactPercentage;
                    if (decimal.TryParse(
                        pctStr,
                        System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var parsedPercentage))
                    {
                        exactPercentage = parsedPercentage;
                    }
                    else if (pct <= 100)
                    {
                        exactPercentage = (decimal)pct;
                    }
                    else
                    {
                        return totalLines;
                    }

                    if (exactPercentage >= 100m)
                    {
                        return totalLines;
                    }

                    count = (long)((decimal)totalLines * exactPercentage / 100m);
                }

                if (count < 1)
                {
                    count = 1;
                }
                return Math.Min(count, totalLines);
            }
            throw new ArgumentException($"Invalid chaos amount percentage format: '{chaosAmount}'.", nameof(chaosAmount));
        }

        if (long.TryParse(trimmed, System.Globalization.CultureInfo.InvariantCulture, out var exact))
        {
            if (exact < 0)
            {
                throw new ArgumentException("Chaos amount cannot be negative.", nameof(chaosAmount));
            }
            if (exact == 0)
            {
                return 0;
            }
            return Math.Min(exact, totalLines);
        }

        throw new ArgumentException($"Invalid chaos amount format: '{chaosAmount}'. Must be a percentage (e.g., '1%') or an exact count (e.g., '500').", nameof(chaosAmount));
    }

    public static HashSet<long> SelectTargetLines(int totalLines, int count, Random random)
    {
        count = Math.Clamp(count, 0, totalLines);
        var selected = new HashSet<long>(count);

        for (long j = (long)totalLines - count + 1; j <= totalLines; j++)
        {
            long candidate = random.NextInt64(1, j + 1);
            if (!selected.Add(candidate))
            {
                selected.Add(j);
            }
        }

        return selected;
    }

    private enum ClusterMode
    {
        Uniform,
        Tail,
        Custodian,
        Volume,
    }

    private static bool TryParseCluster(string? chaosCluster, bool productionSet, out ClusterMode mode, out int value, out string? error)
    {
        mode = ClusterMode.Uniform;
        value = 0;
        error = null;

        ReadOnlySpan<char> trimmed = chaosCluster.AsSpan().Trim();
        if (trimmed.IsEmpty || trimmed.Equals("uniform", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int sep = trimmed.IndexOf(':');
        if (sep <= 0 || sep == trimmed.Length - 1)
        {
            error = $"Invalid --chaos-cluster value '{chaosCluster}'. Expected 'uniform', 'tail:<1-100>', 'custodian:<n>', or 'volume:<n>'.";
            return false;
        }

        ReadOnlySpan<char> modeSpan = trimmed[..sep];
        ReadOnlySpan<char> argSpan = trimmed[(sep + 1)..];
        if (!int.TryParse(argSpan, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value) || value <= 0)
        {
            error = $"Invalid --chaos-cluster parameter '{argSpan}' in '{chaosCluster}'. Expected a positive integer.";
            return false;
        }

        if (modeSpan.Equals("tail", StringComparison.OrdinalIgnoreCase))
        {
            if (value > 100)
            {
                error = $"Invalid --chaos-cluster tail percentage '{value}'. Expected 1 to 100.";
                return false;
            }

            mode = ClusterMode.Tail;
            return true;
        }

        if (modeSpan.Equals("custodian", StringComparison.OrdinalIgnoreCase))
        {
            mode = ClusterMode.Custodian;
            return true;
        }

        if (modeSpan.Equals("volume", StringComparison.OrdinalIgnoreCase))
        {
            if (!productionSet)
            {
                error = "--chaos-cluster volume:<n> requires --production-set.";
                return false;
            }

            mode = ClusterMode.Volume;
            return true;
        }

        error = $"Unknown --chaos-cluster mode '{modeSpan.ToString().ToLowerInvariant()}'. Expected 'uniform', 'tail:<1-100>', 'custodian:<n>', or 'volume:<n>'.";
        return false;
    }

    internal static bool TryValidateCluster(string? chaosCluster, bool productionSet, out string? error)
    {
        return TryParseCluster(chaosCluster, productionSet, out _, out _, out error);
    }

    internal static bool TryGetCustodianCluster(string? chaosCluster, out int custodianNumber) =>
        TryGetClusterValue(chaosCluster, ClusterMode.Custodian, out custodianNumber);

    internal static bool TryGetVolumeCluster(string? chaosCluster, out int volumeNumber) =>
        TryGetClusterValue(chaosCluster, ClusterMode.Volume, out volumeNumber);

    private static bool TryGetClusterValue(string? chaosCluster, ClusterMode expectedMode, out int value)
    {
        if (TryParseCluster(chaosCluster, productionSet: true, out var mode, out int parsed, out _)
            && mode == expectedMode)
        {
            value = parsed;
            return true;
        }

        value = 0;
        return false;
    }

    internal static HashSet<long> SelectClusteredTargetLines(int totalLines, int count, Random random, string chaosCluster, int? clusterSliceSize = null)
    {
        if (!TryParseCluster(chaosCluster, productionSet: true, out var mode, out int param, out var error))
        {
            throw new ArgumentException(error, nameof(chaosCluster));
        }

        if (mode == ClusterMode.Uniform)
        {
            return SelectTargetLines(totalLines, count, random);
        }

        int windowStart;
        int windowLength;
        if (mode == ClusterMode.Tail)
        {
            windowLength = Math.Clamp((int)Math.Ceiling(totalLines * (param / 100.0)), 1, totalLines);
            windowStart = totalLines - windowLength + 1;
        }
        else if (mode == ClusterMode.Volume && clusterSliceSize is > 0)
        {
            int size = clusterSliceSize.Value;
            long start = 1L + ((long)(param - 1) * size);
            windowStart = (int)Math.Clamp(start, 1, totalLines);
            windowLength = Math.Max(1, Math.Min(size, totalLines - windowStart + 1));
        }
        else
        {
            // Partition into deterministic contiguous slices for custodian:<n> or default volume:<n>.
            int partitions = Math.Min(totalLines, Math.Max(param, 10));
            int sliceIndex = (param - 1) % partitions;
            int baseSize = totalLines / partitions;
            int remainder = totalLines % partitions;
            windowStart = 1 + (sliceIndex * baseSize) + Math.Min(sliceIndex, remainder);
            windowLength = Math.Max(1, baseSize + (sliceIndex < remainder ? 1 : 0));
        }

        var local = SelectTargetLines(windowLength, Math.Min(count, windowLength), random);
        var shifted = new HashSet<long>(local.Count);
        foreach (long offset in local)
        {
            shifted.Add(windowStart + offset - 1);
        }
        return shifted;
    }
}
