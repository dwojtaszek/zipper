namespace Zipper.Profiles.Generation;

internal sealed record ColumnGenerationContext
{
    public required long NativeFileIndex { get; set; }

    public required int FolderNumber { get; set; }

    public required int DocumentIndex { get; set; }

    public required Random Seeded { get; set; }

    public required DateTime Now { get; set; }

    public FileData? FileData { get; set; }

    public ColumnDefinition? ProfileColumn { get; set; }

    /// <summary>
    /// Set by the DAT Standard composer's profile path to carry the row-level file context
    /// to the standard-row value generators; null for ordinary profile generation.
    /// </summary>
    public StandardRowResolution? StandardRow { get; set; }

    /// <summary>
    /// The Column Profile value for the current column, used as the fallback for columns whose
    /// file-context value is not applicable; null for ordinary profile generation.
    /// </summary>
    public string? ProfileValue { get; set; }

}
