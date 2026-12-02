using System.Text;

namespace Zipper.LoadFiles;

/// <summary>
/// Renders <see cref="LoadFileRecord"/> instances to a specific load file format.
/// Pure rendering only: a serializer turns columns/values into an escaped, delimited
/// line. It owns no stream, no end-of-line, no encoding, and no chaos — those belong
/// to <see cref="LoadFileEmitter"/>. This separates "what data goes in a row" (composer)
/// from "how that row renders" (serializer) from "how it reaches the stream" (emitter).
/// </summary>
internal interface ILoadFileSerializer
{
    /// <summary>
    /// Gets the human-readable format name.
    /// </summary>
    string FormatName { get; }

    /// <summary>
    /// Gets the file extension (including the dot).
    /// </summary>
    string FileExtension { get; }

    /// <summary>
    /// Renders a header line from the ordered column names.
    /// Returns an empty string for formats that have no header row (e.g. OPT).
    /// </summary>
    string RenderHeader(IReadOnlyList<string> columns);

    /// <summary>
    /// Renders a single data record to a delimited line, applying format-specific escaping.
    /// </summary>
    string RenderRecord(LoadFileRecord record);

    /// <summary>
    /// Appends a single rendered data record directly to <paramref name="destination"/> to avoid per-record string allocations.
    /// </summary>
    void RenderRecordTo(LoadFileRecord record, StringBuilder destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Append(this.RenderRecord(record));
    }

    /// <summary>
    /// Attempts to render a single data record directly into <paramref name="destination"/>.
    /// Returns false if the buffer is too small or the serializer does not implement span rendering.
    /// </summary>
    bool TryRenderRecordTo(LoadFileRecord record, Span<char> destination, out int charsWritten)
    {
        charsWritten = 0;
        return false;
    }

    /// <summary>
    /// Attempts to render a single data record directly as UTF-8 bytes into <paramref name="destination"/>.
    /// Returns false if the buffer is too small, a field requires non-ASCII/escaped fallback, or unsupported.
    /// </summary>
    bool TryRenderRecordUtf8(LoadFileRecord record, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        return false;
    }
}
