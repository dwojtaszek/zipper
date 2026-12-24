using System.Collections.Frozen;
using Zipper.Profiles.Generation;

namespace Zipper.Profiles;

/// <summary>
/// Generates column values for a Native File using a ColumnProfile and registered IColumnValueGenerators.
/// </summary>
internal class DataGenerator
{
    private const string CustodianDataSourceName = "custodians";

    /// <summary>
    /// Fixed UTC epoch for seeded generation when the caller omits <c>now</c>.
    /// Seeded DAT composers and XML load files use this same epoch so date columns
    /// cannot straddle a wall-clock second boundary.
    /// </summary>
    internal static readonly DateTime SeededUtcEpoch = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly ColumnProfile profile;
    private readonly Random random;
    private readonly Dictionary<string, string[]> dataSources;
    private readonly Dictionary<string, int[]> distributionIndices;
    private readonly Dictionary<string, IColumnValueGenerator> columnGenerators;
    private readonly (ColumnDefinition Col, IColumnValueGenerator? Gen, int EmptyPct, bool Required, bool IsRngFree)[] columnSlots;
    private readonly DateTime now;
    private readonly ColumnGenerationContext reusableContext;
    private int documentIndex;

    /// <summary>
    /// Initializes a new instance of the <see cref="DataGenerator"/> class using the specified profile and overrides.
    /// </summary>
    public DataGenerator(
        ColumnProfile profile,
        int? seed = null,
        DateTime? now = null,
        int? custodianCountOverride = null,
        string? dateFormatOverride = null,
        int? emptyPercentageOverride = null)
    {
        var clonedProfile = profile.Clone();
        var tempProfile = custodianCountOverride.HasValue
            ? ApplyCustodianCountOverride(clonedProfile, custodianCountOverride.Value)
            : clonedProfile;

        this.profile = tempProfile;
        if (!string.IsNullOrEmpty(dateFormatOverride))
        {
            this.profile.Settings.DateFormat = dateFormatOverride;
        }

        if (emptyPercentageOverride.HasValue)
        {
            this.profile.Settings.EmptyValuePercentage = emptyPercentageOverride.Value;
            foreach (var col in this.profile.Columns)
            {
                col.EmptyPercentage = emptyPercentageOverride.Value;
                if (emptyPercentageOverride.Value is 0 && col.MultiValueCount is not null && col.MultiValueCount.Min is 0)
                {
                    col.MultiValueCount = new RangeConfig { Min = 1, Max = Math.Max(1, col.MultiValueCount.Max) };
                }
            }
        }

#pragma warning disable S2245
        this.random = seed.HasValue ? new Random(seed.Value) : Random.Shared;
#pragma warning restore S2245
        this.dataSources = new Dictionary<string, string[]>(StringComparer.Ordinal);
        this.distributionIndices = new Dictionary<string, int[]>(StringComparer.Ordinal);
        this.columnGenerators = new Dictionary<string, IColumnValueGenerator>(StringComparer.Ordinal);
        this.now = now ?? (seed.HasValue ? SeededUtcEpoch : DateTime.UtcNow);
        this.reusableContext = new ColumnGenerationContext
        {
            NativeFileIndex = 0,
            FolderNumber = 0,
            DocumentIndex = 0,
            Seeded = this.random,
            Now = this.now,
        };
        this.InitializeDataSources();
        this.InitializeColumnGenerators();
        this.columnSlots = new (ColumnDefinition, IColumnValueGenerator?, int, bool, bool)[this.profile.Columns.Count];
        for (int i = 0; i < this.profile.Columns.Count; i++)
        {
            var col = this.profile.Columns[i];
            this.columnGenerators.TryGetValue(col.Name, out var gen);
            this.columnSlots[i] = (col, gen, col.EmptyPercentage ?? this.profile.Settings.EmptyValuePercentage, col.Required, gen?.IsRngFree ?? true);
        }
    }

    /// <summary>
    /// Returns a copy of <paramref name="profile"/> whose <c>custodians</c> data source is
    /// adjusted to produce at most <paramref name="count"/> distinct custodian values.
    /// For generated (Count+Prefix) sources the count is replaced directly.
    /// For static Values lists both the values and any associated weights are truncated.
    /// If the profile has no <c>custodians</c> data source the original profile is returned unchanged.
    /// </summary>
    private static ColumnProfile ApplyCustodianCountOverride(ColumnProfile profile, int count)
    {
        if (!profile.DataSources.TryGetValue(CustodianDataSourceName, out var custodianSource))
        {
            return profile;
        }

        var effectiveCount = Math.Max(1, count);
        DataSourceConfig overriddenSource;

        if (custodianSource.Values?.Count > 0)
        {
            // Static value list: truncate values and corresponding weights to the requested count
            overriddenSource = new DataSourceConfig
            {
                Count = effectiveCount,
                Distribution = custodianSource.Distribution,
                Prefix = custodianSource.Prefix,
                Values = custodianSource.Values.Take(effectiveCount).ToList(),
                Weights = custodianSource.Weights?.Take(effectiveCount).ToList(),
            };
        }
        else
        {
            // Generated names (Count + Prefix): replace the count and truncate weights to match
            overriddenSource = new DataSourceConfig
            {
                Count = effectiveCount,
                Distribution = custodianSource.Distribution,
                Prefix = custodianSource.Prefix,
                Values = null,
                Weights = custodianSource.Weights?.Take(effectiveCount).ToList(),
            };
        }

        var cloned = profile.Clone();
        cloned.DataSources[CustodianDataSourceName] = overriddenSource;
        return cloned;
    }

    public int ColumnCount => this.columnSlots.Length;

    public Dictionary<string, string> GenerateRow(FileWorkItem workItem, FileData fileData)
    {
        this.documentIndex++;
        var ctx = new ColumnGenerationContext
        {
            NativeFileIndex = workItem.Index,
            FolderNumber = workItem.FolderNumber,
            DocumentIndex = this.documentIndex,
            Seeded = this.random,
            Now = this.now,
            FileData = fileData,
        };
        var slots = this.columnSlots;
        var row = new Dictionary<string, string>(slots.Length, StringComparer.Ordinal);
        for (int i = 0; i < slots.Length; i++)
        {
            ref readonly var slot = ref slots[i];
            if (!slot.Required && this.random.Next(100) < slot.EmptyPct)
            {
                row[slot.Col.Name] = string.Empty;
                continue;
            }

            ctx.ProfileColumn = slot.Col;
            row[slot.Col.Name] = slot.Gen is not null ? slot.Gen.Generate(ctx) : string.Empty;
        }

        return row;
    }

    public void GenerateRowInto(FileWorkItem workItem, FileData fileData, string[] destination, bool[]? skipValueMask = null)
    {
        this.documentIndex++;
        var ctx = this.reusableContext;
        ctx.NativeFileIndex = workItem.Index;
        ctx.FolderNumber = workItem.FolderNumber;
        ctx.DocumentIndex = this.documentIndex;
        ctx.FileData = fileData;
        var slots = this.columnSlots;
        for (int i = 0; i < slots.Length; i++)
        {
            ref readonly var slot = ref slots[i];
            if (!slot.Required && this.random.Next(100) < slot.EmptyPct)
            {
                destination[i] = string.Empty;
                continue;
            }

            if (skipValueMask is not null && skipValueMask[i] && slot.IsRngFree)
            {
                destination[i] = string.Empty;
                continue;
            }

            ctx.ProfileColumn = slot.Col;
            destination[i] = slot.Gen is not null ? slot.Gen.Generate(ctx) : string.Empty;
        }
    }

    public IEnumerable<string> GetColumnNames() => this.profile.Columns.Select(c => c.Name);

    private static readonly FrozenDictionary<string, Func<DataGenerator, ColumnDefinition, string[]?, int[]?, IColumnValueGenerator>> ColumnGeneratorFactories =
        new Dictionary<string, Func<DataGenerator, ColumnDefinition, string[]?, int[]?, IColumnValueGenerator>>(StringComparer.OrdinalIgnoreCase)
        {
            ["identifier"] = static (_, _, _, _) => new IdentifierGenerator(),
            ["text"] = static (_, col, ds, di) => new TextGenerator(col, ds, di),
            ["longtext"] = static (_, col, _, _) => new LongTextGenerator(col),
            ["date"] = static (dg, col, _, _) => new DateGenerator(col, dg.profile.Settings),
            ["datetime"] = static (dg, col, _, _) => new DateTimeColumnGenerator(col, dg.profile.Settings),
            ["number"] = static (_, col, _, _) => new NumberGenerator(col),
            ["boolean"] = static (_, col, _, _) => new BooleanGenerator(col),
            ["coded"] = static (dg, col, ds, di) => new CodedGenerator(ds ?? Array.Empty<string>(), di, col, dg.profile.Settings),
            ["email"] = static (dg, col, _, _) => new EmailAddressGenerator(col, dg.profile.Settings),
            ["foldercustodian"] = static (_, _, _, _) => new LegacyFolderCustodianGenerator(),
            ["indexcustodian"] = static (_, _, _, _) => new LegacyIndexCustodianGenerator(),
            ["legacydatesent"] = static (_, _, _, _) => new LegacyDateSentGenerator(),
            ["legacydatecreated"] = static (_, _, _, _) => new LegacyDateCreatedGenerator(),
            ["legacyauthor"] = static (_, _, _, _) => new LegacyAuthorGenerator(),
            ["filedatasize"] = static (_, _, _, _) => new LegacyFileSizeFromDataGenerator(),
            ["randomfilesize"] = static (_, _, _, _) => new LegacyRandomFileSizeGenerator(),
            ["emailto"] = static (_, _, _, _) => new LegacyEmailToGenerator(),
            ["emailfrom"] = static (_, _, _, _) => new LegacyEmailFromGenerator(),
            ["emailcc"] = static (_, _, _, _) => new LegacyEmailCcGenerator(),
            ["emailsubject"] = static (_, _, _, _) => new LegacyEmailSubjectGenerator(),
            ["emailsentdate"] = static (_, _, _, _) => new LegacyEmailSentDateGenerator(),
            ["emailattachment"] = static (_, _, _, _) => new LegacyEmailAttachmentGenerator(),
            ["syntheticemailto"] = static (_, _, _, _) => new LegacySyntheticEmailToGenerator(),
            ["syntheticemailfrom"] = static (_, _, _, _) => new LegacySyntheticEmailFromGenerator(),
            ["syntheticemailcc"] = static (_, _, _, _) => new LegacySyntheticEmailCcGenerator(),
            ["syntheticemailsubject"] = static (_, _, _, _) => new LegacySyntheticEmailSubjectGenerator(),
            ["syntheticemailsentdate"] = static (_, _, _, _) => new LegacySyntheticEmailSentDateGenerator(),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private void InitializeDataSources()
    {
        foreach (var (name, cfg) in this.profile.DataSources)
        {
            string[] vals;
            if (cfg.Values?.Count > 0)
            {
                vals = cfg.Values.ToArray();
            }
            else
            {
                vals = new string[cfg.Count];
                for (int i = 0; i < cfg.Count; i++)
                {
                    vals[i] = string.Concat(cfg.Prefix, (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            this.dataSources[name] = vals;
            if (string.Equals(cfg.Distribution, "pareto", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cfg.Distribution, "weighted", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cfg.Distribution, "gaussian", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cfg.Distribution, "normal", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cfg.Distribution, "exponential", StringComparison.OrdinalIgnoreCase))
            {
                this.distributionIndices[name] = this.PrecomputeIndices(vals.Length, cfg);
            }
        }
    }

    private void InitializeColumnGenerators()
    {
        foreach (var col in this.profile.Columns)
        {
            this.columnGenerators[col.Name] = this.CreateGenerator(col);
        }
    }

    private IColumnValueGenerator CreateGenerator(ColumnDefinition col)
    {
        var ds = !string.IsNullOrEmpty(col.DataSource) && this.dataSources.TryGetValue(col.DataSource, out var v) ? v : null;
        this.distributionIndices.TryGetValue(col.DataSource ?? string.Empty, out var di);
        return ColumnGeneratorFactories.TryGetValue(col.Type, out var factory)
            ? factory(this, col, ds, di)
            : new TextGenerator(col, ds, di);
    }

    private int[] PrecomputeIndices(int count, DataSourceConfig cfg)
    {
        var indices = new int[1000];
        if (count <= 0)
        {
            return indices;
        }

        if (count == 1)
        {
            return indices;
        }

        if (string.Equals(cfg.Distribution, "weighted", StringComparison.OrdinalIgnoreCase) && cfg.Weights?.Count > 0)
        {
            var total = cfg.Weights.Take(count).Sum();
            if (total <= 0)
            {
                for (int i = 0; i < 1000; i++)
                {
                    indices[i] = this.random.Next(count);
                }

                return indices;
            }

            for (int i = 0; i < 1000; i++)
            {
                var r = this.random.Next(total);
                var cum = 0;
                var assigned = false;
                for (int j = 0; j < cfg.Weights.Count && j < count; j++)
                {
                    cum += cfg.Weights[j];
                    if (r < cum)
                    {
                        indices[i] = j;
                        assigned = true;
                        break;
                    }
                }

                // Defensive fallback: unreachable since the 'r' < 'total' check is guaranteed to be satisfied within the cumulative loop range,
                // making 'assigned' always true when 'count' > 0. Intentionally retained as a safety net for 'indices' robustness.
                if (!assigned && count > 0)
                {
                    indices[i] = count - 1;
                }
            }
        }
        else if (string.Equals(cfg.Distribution, "gaussian", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cfg.Distribution, "normal", StringComparison.OrdinalIgnoreCase))
        {
            double mean = (count - 1) / 2.0;
            double stdDev = (count - 1) / 6.0;

            for (int i = 0; i < 1000; i++)
            {
                double u1 = 1.0 - this.random.NextDouble();
                double u2 = 1.0 - this.random.NextDouble();
                double z0 = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);

                int value = (int)Math.Round(mean + (z0 * stdDev), MidpointRounding.ToEven);
                indices[i] = Math.Clamp(value, 0, count - 1);
            }
        }
        else if (string.Equals(cfg.Distribution, "exponential", StringComparison.OrdinalIgnoreCase))
        {
            double lambda = 2.0 / count;
            double scale = 1.0 - Math.Exp(-2.0); // Truncated/normalized inverse CDF to [0, count]

            for (int i = 0; i < 1000; i++)
            {
                double p = this.random.NextDouble();
                double exponentialValue = -Math.Log(1.0 - (p * scale)) / lambda;
                int value = (int)Math.Floor(exponentialValue);
                indices[i] = Math.Clamp(value, 0, count - 1);
            }
        }
        else
        {
            var top = Math.Max(1, count / 5);
            for (int i = 0; i < 1000; i++)
            {
                indices[i] = this.random.NextDouble() < 0.8 ? this.random.Next(top) : this.random.Next(count);
            }
        }

        return indices;
    }
}
