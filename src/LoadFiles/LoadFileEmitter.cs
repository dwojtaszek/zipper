using System.Buffers;
using System.Text;

namespace Zipper.LoadFiles;

/// <summary>
/// Writes rendered load file lines to a stream. The emitter is the single I/O and chaos
/// authority for delimited formats: it owns the encoding preamble (BOM), end-of-line
/// sequence, output batching, and the chaos pipeline. Composers decide the columns and
/// values; serializers render a record to a line; the emitter puts those lines on the wire.
/// </summary>
/// <remarks>
/// The <paramref name="eol"/> is supplied by the caller rather than derived here because
/// the historical writers are inconsistent: standard (in-archive) generation used the
/// platform newline while loadfile-only, production-set, and chaos paths used the
/// configured end-of-line. That quirk is preserved for byte-for-byte output parity.
/// </remarks>
internal static class LoadFileEmitter
{
    /// <summary>
    /// Resolves the end-of-line sequence from the configured EOL specifier (defaulting to CRLF).
    /// </summary>
    public static string GetEolString(string eol) => eol?.ToUpperInvariant() switch
    {
        "LF" => "\n",
        "CR" => "\r",
        _ => "\r\n",
    };

    /// <summary>
    /// Emits an optional header followed by the records. Both paths stream lazily with no full
    /// materialization. Without a chaos engine, lines are written through a buffered
    /// <see cref="StreamWriter"/>. With a chaos engine, each line is line-targeted for
    /// interception and cross-line encoding-anomaly bytes are written straight to the stream
    /// after it, preserving byte order at O(1) auxiliary memory.
    /// </summary>
    public static async Task EmitAsync(
        Stream stream,
        ILoadFileSerializer serializer,
        IReadOnlyList<string> headerColumns,
        IEnumerable<LoadFileRecord> records,
        Encoding encoding,
        string eol,
        ChaosEngine? chaosEngine,
        CancellationToken cancellationToken = default,
        int trailingEmptyRows = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(trailingEmptyRows);
        bool hasHeader = headerColumns is { Count: > 0 };

        if (chaosEngine is null)
        {
            await EmitStreamingAsync(stream, serializer, hasHeader, headerColumns, records, encoding, eol, cancellationToken, trailingEmptyRows).ConfigureAwait(false);
        }
        else
        {
            await EmitWithChaosAsync(stream, serializer, hasHeader, headerColumns, records, encoding, eol, chaosEngine, cancellationToken, trailingEmptyRows).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Emits already-rendered lines after coordinated cross-format anomaly processing.
    /// </summary>
    public static async Task EmitRenderedLinesAsync(
        Stream stream,
        IReadOnlyList<string> lines,
        Encoding encoding,
        string eol,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(eol);

        var writer = new StreamWriter(stream, encoding, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            foreach (var line in lines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await writer.WriteAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.WriteAsync(eol.AsMemory(), cancellationToken).ConfigureAwait(false);
            }

            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EmitStreamingAsync(
        Stream stream,
        ILoadFileSerializer serializer,
        bool hasHeader,
        IReadOnlyList<string> headerColumns,
        IEnumerable<LoadFileRecord> records,
        Encoding encoding,
        string eol,
        CancellationToken cancellationToken,
        int trailingEmptyRows)
    {
        // A StreamWriter owns the encoding preamble (written once) and chunks output to the
        // underlying stream by its internal buffer, so records stream out without the whole
        // file ever being materialized in memory.
        const int flushThresholdChars = 4096;
        var writer = new StreamWriter(stream, encoding, bufferSize: 8192, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            var sb = new StringBuilder(flushThresholdChars + 1024);

            if (hasHeader)
            {
                sb.Append(serializer.RenderHeader(headerColumns));
                sb.Append(eol);
            }

            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();

                serializer.RenderRecordTo(record, sb);
                sb.Append(eol);

                if (sb.Length >= flushThresholdChars)
                {
                    foreach (var chunk in sb.GetChunks())
                    {
                        await writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                    }

                    sb.Clear();
                }
            }

            for (int i = 0; i < trailingEmptyRows; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sb.Append(eol);
            }

            if (sb.Length > 0)
            {
                foreach (var chunk in sb.GetChunks())
                {
                    await writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                }
            }

            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EmitWithChaosAsync(
        Stream stream,
        ILoadFileSerializer serializer,
        bool hasHeader,
        IReadOnlyList<string> headerColumns,
        IEnumerable<LoadFileRecord> records,
        Encoding encoding,
        string eol,
        ChaosEngine chaosEngine,
        CancellationToken cancellationToken,
        int trailingEmptyRows)
    {
        // Records stream lazily: raw encoding-anomaly bytes are written straight to the stream
        // after each line's encoded text, so byte ordering is correct without materializing the
        // rows or buffering the whole file (keeps chaos emit at O(1) auxiliary memory).
        var preamble = encoding.GetPreamble();
        if (preamble.Length > 0)
        {
            await stream.WriteAsync(preamble).ConfigureAwait(false);
        }

        long lineNumber = 1;
        if (hasHeader)
        {
            await EmitChaosLineAsync(stream, chaosEngine, lineNumber, serializer.RenderHeader(headerColumns), "HEADER", encoding, eol, cancellationToken).ConfigureAwait(false);
            lineNumber++;
        }

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await EmitChaosLineAsync(
                stream,
                chaosEngine,
                lineNumber,
                serializer.RenderRecord(record),
                record.RecordId,
                encoding,
                eol,
                cancellationToken,
                record,
                serializer).ConfigureAwait(false);
            lineNumber++;
        }

        byte[] eolBytes = encoding.GetBytes(eol);
        for (int i = 0; i < trailingEmptyRows; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await stream.WriteAsync(eolBytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EmitChaosLineAsync(
        Stream stream,
        ChaosEngine chaosEngine,
        long lineNumber,
        string originalLine,
        string recordId,
        Encoding encoding,
        string eol,
        CancellationToken cancellationToken,
        LoadFileRecord? record = null,
        ILoadFileSerializer? serializer = null)
    {
        var text = chaosEngine.ShouldIntercept(lineNumber)
            ? chaosEngine.Intercept(lineNumber, originalLine, recordId, record, serializer)
            : originalLine;

        int textByteCount = encoding.GetByteCount(text);
        int eolByteCount = encoding.GetByteCount(eol);
        int totalByteCount = textByteCount + eolByteCount;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalByteCount);
        try
        {
            int textWritten = encoding.GetBytes(text.AsSpan(), buffer.AsSpan());
            int eolWritten = encoding.GetBytes(eol.AsSpan(), buffer.AsSpan(textWritten));
            await stream.WriteAsync(buffer.AsMemory(0, textWritten + eolWritten), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var anomaly = chaosEngine.GetEncodingAnomaly(lineNumber, lineNumber + 1, encoding);
        if (anomaly is not null)
        {
            await stream.WriteAsync(anomaly, cancellationToken).ConfigureAwait(false);
        }
    }
}
