using Zipper.Profiles;
using Zipper.Utils;

namespace Zipper.LoadFiles;

/// <summary>
/// Static helpers shared across DAT mode composers (Standard, Loadfile-Only, Production).
/// </summary>
internal static class DatComposerShared
{
    /// <summary>
    /// Applies the naming convention (if any) to a column name.
    /// </summary>
    internal static string ApplyConvention(string name, string? namingConvention)
        => NamingConventionHelper.ApplyConvention(name, namingConvention);

    /// <summary>
    /// Returns the effective timestamp: fixed epoch when a seed is set (for reproducibility),
    /// otherwise the current UTC time.
    /// </summary>
    internal static DateTime EffectiveNow(FileGenerationRequest request)
        => request.Metadata.Seed.HasValue
            ? new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            : request.Clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Builds a <see cref="LoadFileRecord"/> from the header columns and ordered values.
    /// </summary>
    internal static LoadFileRecord MakeRecord(
        IReadOnlyList<string> headerColumns, string recordId, List<string> orderedValues)
        => LoadFileRecordBuilder.Build(headerColumns, orderedValues, recordId);

    /// <summary>
    /// Resolves parent/child identifiers and attachment status for a file, using the Bates
    /// sequence when configured or a DOC-index fallback otherwise.
    /// </summary>
    internal static (string ParentId, string ChildId, bool HasAttachment) GetFamilyIdentifiers(
        FileData fileData, FileGenerationRequest request, BatesSequence? batesSequence)
    {
        var attachmentCount = fileData.GetAttachmentMetadata().Count;
        bool hasAttachment = request.Metadata.WithFamilies
            && string.Equals(fileData.WorkItem.EffectiveFileType(request), "eml", StringComparison.Ordinal)
            && attachmentCount > 0;
        string parentId = ResolveParentId(fileData.WorkItem, batesSequence);
        string childId = hasAttachment ? FamilyPlan.GetChildId(parentId, attachmentCount) : parentId;
        return (parentId, childId, hasAttachment);
    }

    /// <summary>
    /// Resolves the record identifier a Load File uses for a work item: the Bates Number override, else the
    /// Bates sequence when configured, else the Control Number override, else the DOC index fallback.
    /// </summary>
    internal static string ResolveParentId(FileWorkItem workItem, BatesSequence? batesSequence) =>
        workItem.BatesNumberOverride
        ?? (batesSequence is not null
            ? batesSequence.Format(workItem.Index - 1).ToString()
            : workItem.ControlNumberOverride ?? $"DOC{workItem.Index:D8}");

    /// <summary>
    /// Merges Source Record metadata into generated profile values: a source value wins when
    /// its column name matches a profile column (case-insensitive, ignoring non-alphanumeric
    /// characters); unmatched source columns are ignored (no Load File column exists for them).
    /// </summary>
    internal static void MergeSourceMetadata(Dictionary<string, string>? profileValues, IReadOnlyDictionary<string, string>? sourceMetadata)
    {
        if (profileValues is null || sourceMetadata is null || sourceMetadata.Count == 0)
        {
            return;
        }

        var normalizedProfileKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var profileKey in profileValues.Keys)
        {
            normalizedProfileKeys.TryAdd(SourceMetadataKeyNormalizer.Normalize(profileKey), profileKey);
        }

        foreach (var (key, value) in sourceMetadata)
        {
            if (normalizedProfileKeys.TryGetValue(SourceMetadataKeyNormalizer.Normalize(key), out var profileKey))
            {
                profileValues[profileKey] = value;
            }
        }
    }

    /// <summary>
    /// Resolves a hash-column name (e.g. "MD5HASH") to its value from the file's pre-computed hashes.
    /// Returns null when the column is not a hash column or the hash is not present.
    /// </summary>
    internal static string? ResolveHashColumn(string upperColumnName, FileData fileData)
        => ResolveHashColumn(upperColumnName, fileData.Hashes);

    /// <summary>
    /// Resolves a hash-column name to its value from a hash dictionary.
    /// Returns null when the column is not a hash column or the hash is not present.
    /// </summary>
    internal static string? ResolveHashColumn(string upperColumnName, IReadOnlyDictionary<Config.HashAlgorithm, string>? hashes)
    {
        if (hashes is null)
        {
            return null;
        }

        var algo = Config.HashUtility.GetColumnAlgorithm(upperColumnName);

        if (algo.HasValue && hashes.TryGetValue(algo.Value, out var hashValue))
        {
            return hashValue;
        }

        return null;
    }

    /// <summary>
    /// Appends one value per hash column, in the same order as the header columns.
    /// Missing hashes become empty strings.
    /// </summary>
    internal static void AppendHashValues(
        List<string> values,
        IReadOnlyDictionary<Config.HashAlgorithm, string>? hashes,
        IReadOnlyList<string> hashColumnKeys)
    {
        foreach (var key in hashColumnKeys)
        {
            values.Add(ResolveHashColumn(key, hashes) ?? string.Empty);
        }
    }

    /// <summary>
    /// Returns the effective column-profile generator for Standard mode, or null when
    /// no profile applies. Falls back to built-in profiles when metadata columns are requested.
    /// </summary>
    internal static DataGenerator? GetEffectiveProfileGenerator(FileGenerationRequest request, DateTime now)
    {
        var profile = request.Metadata.ColumnProfile;
        if (profile is null && request.Metadata.ShouldIncludeMetadataColumns(request.Output))
        {
            profile = request.Output.HasFileType("eml")
                ? BuiltInProfiles.LegacyEml
                : BuiltInProfiles.LegacyWithMetadata;
        }

        return profile is not null
            ? new DataGenerator(profile, request.Metadata.Seed, now)
            : null;
    }
}
