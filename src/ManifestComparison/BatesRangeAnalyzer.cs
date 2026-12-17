namespace Zipper.ManifestComparison;

/// <summary>
/// Pure Bates Number range analysis: gap detection, overlap detection, and
/// skipped-Bates summarization for a <see cref="ComparisonResult"/>.
/// Extracted from <see cref="ProductionManifestComparer"/> (#601 PR3).
/// </summary>
internal static class BatesRangeAnalyzer
{
    public static void AnalyzeBatesRanges(
        List<ComparisonRecord> priorRecords,
        List<ComparisonRecord> newRecords,
        string mode,
        BatesAnalysis batesAnalysis,
        ResultDetails details)
    {
        // 1. Group records by Bates Prefix
        var priorBates = priorRecords.Select(r => r.BatesNumber).Where(b => !string.IsNullOrEmpty(b)).ToList();
        var newBates = newRecords.Select(r => r.BatesNumber).Where(b => !string.IsNullOrEmpty(b)).ToList();

        // Skipped Bates Numbers / Gap detection within the new set
        var gaps = FindGapsInSequence(newBates);
        details.Skipped.AddRange(gaps.Select(g => new BatesRangeReport { Start = g.Start, End = g.End }));
        batesAnalysis.Gaps.AddRange(details.Skipped);

        // Gap detection between prior max and new min in supplemental mode
        if (string.Equals(mode, "supplemental", StringComparison.OrdinalIgnoreCase) && priorBates.Count > 0 && newBates.Count > 0)
        {
            // Group by prefix to find boundaries
            var priorGroups = GroupBatesByPrefix(priorBates);
            var newGroups = GroupBatesByPrefix(newBates);

            foreach (var prefix in newGroups.Keys)
            {
                if (priorGroups.TryGetValue(prefix, out var priorGroup))
                {
                    var maxPrior = priorGroup.Max(g => g.Value);
                    var minNew = newGroups[prefix].Min(g => g.Value);
                    var digits = newGroups[prefix].First().Digits;

                    if (minNew > maxPrior && minNew - maxPrior > 1)
                    {
                        var gapStart = FormatBates(maxPrior + 1, prefix, digits);
                        var gapEnd = FormatBates(minNew - 1, prefix, digits);
                        batesAnalysis.Gaps.Add(new BatesRangeReport { Start = gapStart, End = gapEnd });
                    }
                }
            }
        }

        // Bates Number overlaps (duplicates between sets)
        if (priorBates.Count > 0 && newBates.Count > 0)
        {
            var priorSet = new HashSet<string>(priorBates, StringComparer.OrdinalIgnoreCase);
            var overlaps = new List<string>();
            foreach (var b in newBates)
            {
                if (priorSet.Contains(b))
                {
                    overlaps.Add(b);
                }
            }

            if (overlaps.Count > 0)
            {
                var mergedOverlaps = MergeConsecutiveBates(overlaps);
                batesAnalysis.Overlaps.AddRange(mergedOverlaps);
            }
        }

        ResultSummaryBatesAnalysis(batesAnalysis);
    }

    public static void ResultSummaryBatesAnalysis(BatesAnalysis batesAnalysis)
    {
        ArgumentNullException.ThrowIfNull(batesAnalysis);

        if (batesAnalysis.Gaps is null)
        {
            batesAnalysis.TotalSkippedBates = 0;
            return;
        }

        // Update summary skipped count
        long totalSkipped = 0;
        try
        {
            checked
            {
                foreach (var gap in batesAnalysis.Gaps)
                {
                    if (gap is null)
                    {
                        continue;
                    }

                    if (TryParseBates(gap.Start, out var p1, out long v1, out _) &&
                        TryParseBates(gap.End, out var p2, out long v2, out _) &&
                        string.Equals(p1, p2, StringComparison.OrdinalIgnoreCase))
                    {
                        if (v2 < v1)
                        {
                            throw new ArgumentException($"Invalid Bates gap range: start '{gap.Start}' is greater than end '{gap.End}'.", nameof(batesAnalysis));
                        }

                        long gapLength = (v2 - v1) + 1;
                        totalSkipped += gapLength;
                    }
                    else
                    {
                        totalSkipped++;
                    }
                }
            }
        }
        catch (OverflowException ex)
        {
            throw new OverflowException("Total skipped Bates numbers exceeds the maximum supported value (Int64.MaxValue).", ex);
        }

        batesAnalysis.TotalSkippedBates = totalSkipped;
    }

    public static List<BatesRangeReport> FindGapsInSequence(List<string> batesList)
    {
        var gaps = new List<BatesRangeReport>();
        if (batesList.Count == 0) return gaps;

        var parsed = GroupBatesByPrefix(batesList);

        foreach (var kvp in parsed)
        {
            var prefix = kvp.Key;
            var items = kvp.Value;
            if (items.Count <= 1) continue;

            items.Sort(static (a, b) => a.Value.CompareTo(b.Value));

            for (int i = 0; i < items.Count - 1; i++)
            {
                var current = items[i].Value;
                var next = items[i + 1].Value;
                var digits = items[i].Digits;

                if (next - current > 1)
                {
                    gaps.Add(new BatesRangeReport
                    {
                        Start = FormatBates(current + 1, prefix, digits),
                        End = FormatBates(next - 1, prefix, digits)
                    });
                }
            }
        }

        return gaps;
    }

    public static Dictionary<string, List<(long Value, int Digits)>> GroupBatesByPrefix(List<string> batesList)
    {
        var groups = new Dictionary<string, List<(long Value, int Digits)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in batesList)
        {
            if (TryParseBates(b, out var prefix, out long val, out int digits))
            {
                if (!groups.TryGetValue(prefix, out var list))
                {
                    list = new List<(long Value, int Digits)>();
                    groups[prefix] = list;
                }
                list.Add((val, digits));
            }
        }
        return groups;
    }

    public static List<BatesRangeReport> MergeConsecutiveBates(List<string> batesList)
    {
        var merged = new List<BatesRangeReport>();
        if (batesList.Count == 0) return merged;

        var parsed = GroupBatesByPrefix(batesList);

        foreach (var kvp in parsed)
        {
            var prefix = kvp.Key;
            var rawItems = kvp.Value;
            if (rawItems.Count == 0) continue;

            int digits = rawItems[0].Digits;
            string format = $"D{digits}";
            rawItems.Sort(static (a, b) => a.Value.CompareTo(b.Value));

            long start = rawItems[0].Value;
            long last = start;

            for (int i = 1; i < rawItems.Count; i++)
            {
                long val = rawItems[i].Value;
                if (val == last)
                {
                    continue;
                }

                if (val == last + 1)
                {
                    last = val;
                }
                else
                {
                    merged.Add(new BatesRangeReport
                    {
                        Start = FormatBatesWithFormat(start, prefix, format),
                        End = FormatBatesWithFormat(last, prefix, format)
                    });
                    start = val;
                    last = val;
                }
            }

            merged.Add(new BatesRangeReport
            {
                Start = FormatBatesWithFormat(start, prefix, format),
                End = FormatBatesWithFormat(last, prefix, format)
            });
        }

        return merged;
    }

    public static bool TryParseBates(string bates, out string prefix, out long num, out int digits)
    {
        prefix = string.Empty;
        num = 0;
        digits = 0;
        if (string.IsNullOrEmpty(bates)) return false;

        int idx = bates.Length - 1;
        while (idx >= 0 && char.IsDigit(bates[idx]))
        {
            idx--;
        }

        ReadOnlySpan<char> numSpan = bates.AsSpan(idx + 1);
        if (numSpan.IsEmpty)
        {
            prefix = bates;
            return false;
        }

        prefix = idx + 1 == 0 ? string.Empty : bates[..(idx + 1)];
        digits = numSpan.Length;
        return long.TryParse(numSpan, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out num);
    }

    public static string FormatBates(long value, string prefix, int digits)
    {
        return FormatBatesWithFormat(value, prefix, $"D{digits}");
    }

    private static string FormatBatesWithFormat(long value, string prefix, string format)
    {
        return string.Concat(prefix, value.ToString(format, System.Globalization.CultureInfo.InvariantCulture));
    }
}
