using System.Globalization;
using System.Text.Json;

namespace Zipper.Profiles;

/// <summary>
/// Loads and validates column profiles from built-in resources or custom files.
/// </summary>
public static class ColumnProfileLoader
{
    private const int MaxColumns = 200;

    internal static readonly JsonSerializerOptions ProfileSerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Loads a column profile by name or file path.
    /// </summary>
    /// <param name="nameOrPath">Built-in profile name or path to custom JSON file.</param>
    /// <param name="baseDirectory">The allowed base directory. Defaults to current directory if null.</param>
    /// <returns>The loaded profile, or null if not found.</returns>
    public static ColumnProfile? Load(string nameOrPath, string? baseDirectory = null)
    {
        // Check if it's a built-in profile name
        var builtIn = BuiltInProfiles.GetProfile(nameOrPath);
        if (builtIn is not null)
        {
            return builtIn;
        }

        // Check if it's a file path
        if (File.Exists(nameOrPath))
        {
            return LoadFromFile(nameOrPath, baseDirectory);
        }

        return null;
    }

    /// <summary>
    /// Loads a column profile from a JSON file.
    /// </summary>
    /// <param name="filePath">Path to the JSON profile file.</param>
    /// <param name="baseDirectory">The allowed base directory. Defaults to current directory if null.</param>
    /// <returns>The loaded profile.</returns>
    /// <exception cref="InvalidOperationException">If the file cannot be parsed or validated, or if path traversal is detected.</exception>
    public static ColumnProfile LoadFromFile(string filePath, string? baseDirectory = null)
    {
        var effectiveBase = baseDirectory ?? Directory.GetCurrentDirectory();
        if (!PathValidator.IsPathSafe(filePath, effectiveBase))
        {
            throw new InvalidOperationException($"Path traversal detected in column profile path '{filePath}'. Profile file must reside within allowed base directory.");
        }

        try
        {
            var json = File.ReadAllText(filePath);
            var profile = JsonSerializer.Deserialize<ColumnProfile>(json, ProfileSerializerOptions);

            if (profile is null)
            {
                throw new InvalidOperationException($"Failed to parse column profile from '{filePath}'.");
            }

            Validate(profile);
            NormalizeGeneratorParams(profile);
            return profile;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid JSON in column profile '{filePath}': {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException($"Unable to read column profile file '{filePath}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Converts JsonElement generator parameter values produced by deserialization back to the
    /// primitives a C# object literal would hold (int/double/bool/string), so generator consumers
    /// see identical types for deserialized and in-code profiles.
    /// </summary>
    internal static void NormalizeGeneratorParams(ColumnProfile profile)
    {
        foreach (var column in profile.Columns)
        {
            if (column.GeneratorParams is null)
            {
                continue;
            }

            foreach (var key in column.GeneratorParams.Keys.ToList())
            {
                if (column.GeneratorParams[key] is JsonElement element)
                {
                    column.GeneratorParams[key] = element.ValueKind switch
                    {
                        JsonValueKind.Number when element.TryGetInt32(out var intValue) => intValue,
                        JsonValueKind.Number => element.GetDouble(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.String => element.GetString()!,
                        _ => element,
                    };
                }
            }
        }
    }

    /// <summary>
    /// Validates a column profile.
    /// </summary>
    /// <param name="profile">The profile to validate.</param>
    /// <exception cref="InvalidOperationException">If validation fails.</exception>
    public static void Validate(ColumnProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            throw new InvalidOperationException("Column profile must have a name.");
        }

        ValidateFieldNamingConvention(profile);

        if (profile.Columns is null || profile.Columns.Count is 0)
        {
            throw new InvalidOperationException("Column profile must have at least one column.");
        }

        if (profile.DataSources is null)
        {
            throw new InvalidOperationException("Column profile must have a DataSources dictionary (can be empty).");
        }

        if (profile.Columns.Count > MaxColumns)
        {
            throw new InvalidOperationException($"Column profile exceeds maximum of {MaxColumns} columns (has {profile.Columns.Count}).");
        }

        ValidateColumnNamesAndTypes(profile.Columns, profile.DataSources);
        ValidateColumnConstraints(profile.Columns);
        ValidateDataSources(profile.DataSources);
    }

    private static void ValidateFieldNamingConvention(ColumnProfile profile)
    {
        if (profile.FieldNamingConvention is null)
        {
            return;
        }

        ReadOnlySpan<char> convention = profile.FieldNamingConvention.AsSpan().Trim();
        if (!convention.Equals("UPPERCASE", StringComparison.OrdinalIgnoreCase)
            && !convention.Equals("PASCALCASE", StringComparison.OrdinalIgnoreCase)
            && !convention.Equals("LOWERCASE", StringComparison.OrdinalIgnoreCase)
            && !convention.Equals("SNAKE_CASE", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Column profile '{profile.Name}' has an invalid fieldNamingConvention '{profile.FieldNamingConvention}'. " +
                "Valid conventions are: UPPERCASE, PascalCase, lowercase, snake_case.");
        }
    }

    private static void ValidateColumnNamesAndTypes(
        IReadOnlyList<ColumnDefinition> columns,
        Dictionary<string, DataSourceConfig> dataSources)
    {
        var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasIdentifier = false;

        foreach (var column in columns)
        {
            if (string.IsNullOrWhiteSpace(column.Name))
            {
                throw new InvalidOperationException("Column profile contains a column with null or empty name.");
            }

            if (!columnNames.Add(column.Name))
            {
                throw new InvalidOperationException($"Duplicate column name '{column.Name}' found in profile.");
            }

            if (column.Type.Equals("identifier", StringComparison.OrdinalIgnoreCase))
            {
                hasIdentifier = true;
            }
        }

        if (!hasIdentifier)
        {
            throw new InvalidOperationException("Column profile must have at least one 'identifier' type column.");
        }

        foreach (var column in columns)
        {
            if (!string.IsNullOrEmpty(column.DataSource) && !dataSources.ContainsKey(column.DataSource))
            {
                throw new InvalidOperationException($"Column '{column.Name}' references undefined data source '{column.DataSource}'.");
            }

            if (!Generation.ColumnValueGeneratorRegistry.IsKnownType(column.Type))
            {
                throw new InvalidOperationException($"Column '{column.Name}' has invalid type '{column.Type}'. Valid types: {string.Join(", ", Generation.ColumnValueGeneratorRegistry.KnownTypes)}");
            }
        }
    }

    private static void ValidateColumnConstraints(IReadOnlyList<ColumnDefinition> columns)
    {
        foreach (var column in columns)
        {
            if (column.DateRange is not null)
            {
                ValidateDateRange(column.Name, column.DateRange);
            }

            if (column.EmptyPercentage is < 0 or > 100)
            {
                throw new InvalidOperationException($"Column '{column.Name}' has invalid emptyPercentage {column.EmptyPercentage}. Must be 0-100.");
            }

            if (column.Type.Equals("boolean", StringComparison.OrdinalIgnoreCase)
                && column.TruePercentage is < 0 or > 100)
            {
                throw new InvalidOperationException($"Column '{column.Name}' has invalid truePercentage {column.TruePercentage}. Must be 0-100.");
            }
        }
    }

    private static void ValidateDateRange(string columnName, DateRangeConfig dateRange)
    {
        if (!DateTime.TryParse(dateRange.Min, CultureInfo.InvariantCulture, DateTimeStyles.None, out var minDate))
        {
            throw new InvalidOperationException($"Column '{columnName}' has invalid DateRange.Min '{dateRange.Min}'. Must be a valid date string.");
        }

        if (!DateTime.TryParse(dateRange.Max, CultureInfo.InvariantCulture, DateTimeStyles.None, out var maxDate))
        {
            throw new InvalidOperationException($"Column '{columnName}' has invalid DateRange.Max '{dateRange.Max}'. Must be a valid date string.");
        }

        if (minDate > maxDate)
        {
            throw new InvalidOperationException($"Column '{columnName}' has DateRange.Min ({dateRange.Min}) greater than DateRange.Max ({dateRange.Max}).");
        }
    }

    private static void ValidateDataSources(Dictionary<string, DataSourceConfig> dataSources)
    {
        foreach (var (name, cfg) in dataSources)
        {
            if (cfg.Count < 0)
            {
                throw new InvalidOperationException(
                    $"Data source '{name}' has invalid count {cfg.Count}. Count must be non-negative.");
            }

            if (cfg.Weights is null || cfg.Weights.Count == 0)
            {
                continue;
            }

            if (cfg.Weights.Any(w => w < 0))
            {
                throw new InvalidOperationException(
                    $"Data source '{name}' has negative weight(s). Weights must be non-negative.");
            }

            var valCount = (cfg.Values is not null && cfg.Values.Count > 0) ? cfg.Values.Count : cfg.Count;
            if (cfg.Weights.Count > valCount)
            {
                throw new InvalidOperationException(
                    $"Data source '{name}' has an invalid configuration: it has more weights than values " +
                    $"({cfg.Weights.Count} weights specified, but only {valCount} values exist).");
            }
        }
    }

    /// <summary>
    /// Checks if a name corresponds to a built-in profile.
    /// </summary>
    /// <param name="name">The profile name to check.</param>
    /// <returns>True if it's a built-in profile name.</returns>
    public static bool IsBuiltInProfile(string name)
    {
        return BuiltInProfiles.ProfileNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}
