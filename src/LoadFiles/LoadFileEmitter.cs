using System.Buffers;
using System.Text;
using System.Threading.Channels;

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
    /// Resolves the end-of-line sequence from a recognized EOL specifier (<c>CRLF</c>, <c>LF</c>, or <c>CR</c>).
    /// </summary>
    public static bool TryGetEolString(string? eol, out string sequence)
    {
        if (string.Equals(eol, "CRLF", StringComparison.OrdinalIgnoreCase))
        {
            sequence = "\r\n";
            return true;
        }

        if (string.Equals(eol, "LF", StringComparison.OrdinalIgnoreCase))
        {
            sequence = "\n";
            return true;
        }

        if (string.Equals(eol, "CR", StringComparison.OrdinalIgnoreCase))
        {
            sequence = "\r";
            return true;
        }

        sequence = string.Empty;
        return false;
    }

    /// <summary>
    /// Resolves the end-of-line sequence from the configured EOL specifier (defaulting to CRLF).
    /// </summary>
    public static string GetEolString(string? eol) => TryGetEolString(eol, out var seq) ? seq : "\r\n";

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
        bool isSyncFileStream = stream is FileStream { IsAsync: false };
        bool useSyncWrite = isSyncFileStream || stream is MemoryStream;
        int maxWriteBytes = isSyncFileStream ? 262144 : 16384;
        int flushThresholdChars = isSyncFileStream ? 32768 : 16384;
        var preamble = encoding.GetPreamble();
        if (preamble.Length > 0 && (!stream.CanSeek || stream.Position == 0))
        {
            await stream.WriteAsync(preamble, cancellationToken).ConfigureAwait(false);
        }

        var encoder = encoding.GetEncoder();
        byte[] byteBuf = ArrayPool<byte>.Shared.Rent(maxWriteBytes);

        if (useSyncWrite)
        {
            if (encoding.CodePage == 65001 && encoding.EncoderFallback is EncoderReplacementFallback)
            {
                try
                {
                    await EmitStreamingSyncUtf8BodyAsync(stream, serializer, hasHeader, headerColumns, records, eol, encoder, byteBuf, maxWriteBytes, trailingEmptyRows, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(byteBuf);
                }
            }

            char[] charBuf = ArrayPool<char>.Shared.Rent(flushThresholdChars + 4096);
            try
            {
                EmitStreamingSyncBody(stream, serializer, hasHeader, headerColumns, records, eol, encoder, charBuf, byteBuf, maxWriteBytes, flushThresholdChars, trailingEmptyRows, cancellationToken);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            finally
            {
                ArrayPool<char>.Shared.Return(charBuf);
                ArrayPool<byte>.Shared.Return(byteBuf);
            }
        }

        var sb = new StringBuilder(flushThresholdChars + 4096);
        try
        {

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
                    await FlushStringBuilderAsync(stream, sb, encoder, byteBuf, maxWriteBytes, flushEncoder: false, cancellationToken).ConfigureAwait(false);
                }
            }

            for (int i = 0; i < trailingEmptyRows; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sb.Append(eol);
            }

            await FlushStringBuilderAsync(stream, sb, encoder, byteBuf, maxWriteBytes, flushEncoder: true, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(byteBuf);
        }
    }

    private sealed class BackgroundWriterState
    {
        private int aborted;

        public bool IsAborted => Volatile.Read(ref this.aborted) != 0;

        public void Abort() => Volatile.Write(ref this.aborted, 1);
    }

    private static (ChannelWriter<(byte[] Buffer, int Length)> Writer, Task Task) StartBackgroundWriter(
        Stream stream,
        BackgroundWriterState state)
    {
        var channel = Channel.CreateBounded<(byte[] Buffer, int Length)>(new BoundedChannelOptions(8)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var task = Task.Run(() => DrainWriteChannelAsync(stream, channel, state), CancellationToken.None);
        return (channel.Writer, task);
    }

    private static void WriteSyncChunk(Stream stream, byte[] buffer, int length)
        => stream.Write(buffer, 0, length);

    private static async Task DrainWriteChannelAsync(
        Stream stream,
        Channel<(byte[] Buffer, int Length)> channel,
        BackgroundWriterState state)
    {
        var reader = channel.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var chunk))
                {
                    try
                    {
                        if (!state.IsAborted)
                        {
                            WriteSyncChunk(stream, chunk.Buffer, chunk.Length);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            channel.Writer.TryComplete(ex);
            while (reader.TryRead(out var leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }

            throw;
        }
    }

    private static async Task EmitStreamingSyncUtf8BodyAsync(
        Stream stream,
        ILoadFileSerializer serializer,
        bool hasHeader,
        IReadOnlyList<string> headerColumns,
        IEnumerable<LoadFileRecord> records,
        string eol,
        Encoder encoder,
        byte[] byteBuf,
        int maxWriteBytes,
        int trailingEmptyRows,
        CancellationToken cancellationToken)
    {
        bool allowBackgroundWrite = stream is FileStream;
        int bgBufSize = maxWriteBytes;
        ChannelWriter<(byte[] Buffer, int Length)>? writeChannelWriter = null;
        BackgroundWriterState? writerState = null;
        Task? writerTask = null;
        byte[] activeBuf = byteBuf;
        int activeMaxBytes = maxWriteBytes;
        bool activeBufOwnedByPool = false;

        int bytePos = 0;
        byte[] eolBytes = Encoding.UTF8.GetBytes(eol);
        int eolByteLen = eolBytes.Length;
        int flushThreshold = activeMaxBytes - 4096;
        if (flushThreshold < 4096)
        {
            flushThreshold = activeMaxBytes / 2;
        }

        StringBuilder? fallbackSb = null;

        async ValueTask FlushActiveBufferAsync()
        {
            if (bytePos <= 0)
            {
                return;
            }

            if (!allowBackgroundWrite)
            {
                WriteSyncChunk(stream, activeBuf, bytePos);
                bytePos = 0;
                return;
            }

            if (writeChannelWriter is null)
            {
                writerState = new BackgroundWriterState();
                (writeChannelWriter, writerTask) = StartBackgroundWriter(stream, writerState);
            }

            byte[] toSend = activeBuf;
            int sendLen = bytePos;
            if (!activeBufOwnedByPool)
            {
                toSend = ArrayPool<byte>.Shared.Rent(sendLen);
                Buffer.BlockCopy(activeBuf, 0, toSend, 0, sendLen);
                activeBuf = ArrayPool<byte>.Shared.Rent(bgBufSize);
                activeMaxBytes = bgBufSize;
                flushThreshold = activeMaxBytes - 4096;
                activeBufOwnedByPool = true;
            }
            else
            {
                activeBuf = ArrayPool<byte>.Shared.Rent(bgBufSize);
            }

            bytePos = 0;
            if (!writeChannelWriter.TryWrite((toSend, sendLen)))
            {
                try
                {
                    await writeChannelWriter.WriteAsync((toSend, sendLen), cancellationToken).ConfigureAwait(false);
                }
                catch (ChannelClosedException)
                {
                    ArrayPool<byte>.Shared.Return(toSend);
                    if (writerTask is not null)
                    {
                        await writerTask.ConfigureAwait(false);
                    }

                    throw;
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(toSend);
                    throw;
                }
            }
        }

        async ValueTask FlushBackgroundWriterAsync()
        {
            if (writeChannelWriter is not null)
            {
                writeChannelWriter.TryComplete();
                await writerTask!.ConfigureAwait(false);
                writeChannelWriter = null;
                writerState = null;
                writerTask = null;
            }
        }

        bool producerCompletedNormally = false;
        try
        {
            if (hasHeader)
            {
                var header = serializer.RenderHeader(headerColumns);
                byte[] headerBytes = Encoding.UTF8.GetBytes(header);
                WriteBytesBufferedSync(stream, headerBytes, activeBuf, ref bytePos, activeMaxBytes);
                WriteBytesBufferedSync(stream, eolBytes, activeBuf, ref bytePos, activeMaxBytes);
            }

            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int avail = activeMaxBytes - bytePos - eolByteLen;
                int written = 0;
                if (avail > 0 && serializer.TryRenderRecordUtf8(record, activeBuf.AsSpan(bytePos, avail), out written))
                {
                    bytePos += written;
                    eolBytes.AsSpan().CopyTo(activeBuf.AsSpan(bytePos));
                    bytePos += eolByteLen;
                }
                else
                {
                    if (writeChannelWriter is null && bytePos > 0)
                    {
                        WriteSyncChunk(stream, activeBuf, bytePos);
                        bytePos = 0;
                    }
                    else
                    {
                        await FlushActiveBufferAsync().ConfigureAwait(false);
                    }

                    if (activeMaxBytes > eolByteLen && serializer.TryRenderRecordUtf8(record, activeBuf.AsSpan(0, activeMaxBytes - eolByteLen), out written))
                    {
                        bytePos = written;
                        eolBytes.AsSpan().CopyTo(activeBuf.AsSpan(bytePos));
                        bytePos += eolByteLen;
                    }
                    else
                    {
                        await FlushBackgroundWriterAsync().ConfigureAwait(false);
                        fallbackSb ??= new StringBuilder(1024);
                        fallbackSb.Clear();
                        serializer.RenderRecordTo(record, fallbackSb);
                        fallbackSb.Append(eol);
                        FlushStringBuilderSync(stream, fallbackSb, encoder, activeBuf, activeMaxBytes, flushEncoder: false);
                    }
                }

                if (bytePos >= flushThreshold)
                {
                    await FlushActiveBufferAsync().ConfigureAwait(false);
                }
            }

            if (trailingEmptyRows > 0)
            {
                await FlushActiveBufferAsync().ConfigureAwait(false);
                await FlushBackgroundWriterAsync().ConfigureAwait(false);
                for (int i = 0; i < trailingEmptyRows; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WriteBytesBufferedSync(stream, eolBytes, activeBuf, ref bytePos, activeMaxBytes);
                }
            }

            if (bytePos > 0)
            {
                if (writeChannelWriter is not null)
                {
                    await FlushActiveBufferAsync().ConfigureAwait(false);
                }
                else
                {
                    WriteSyncChunk(stream, activeBuf, bytePos);
                }
            }

            await FlushBackgroundWriterAsync().ConfigureAwait(false);
            producerCompletedNormally = true;
        }
        finally
        {
            if (writeChannelWriter is not null)
            {
                if (!producerCompletedNormally)
                {
                    writerState?.Abort();
                }

                writeChannelWriter.TryComplete();
                if (writerTask is not null)
                {
                    try
                    {
                        await writerTask.ConfigureAwait(false);
                    }
#pragma warning disable CA1031
#pragma warning disable RCS1075
                    catch (Exception)
                    {
                        // Preserve the original exception from the producer loop.
                    }
#pragma warning restore RCS1075
#pragma warning restore CA1031
                }
            }

            if (activeBufOwnedByPool)
            {
                ArrayPool<byte>.Shared.Return(activeBuf);
            }
        }
    }

    private static void WriteBytesBufferedSync(
        Stream stream,
        ReadOnlySpan<byte> data,
        byte[] byteBuf,
        ref int bytePos,
        int maxWriteBytes)
    {
        if (bytePos + data.Length <= maxWriteBytes)
        {
            data.CopyTo(byteBuf.AsSpan(bytePos));
            bytePos += data.Length;
            return;
        }

        if (bytePos > 0)
        {
            stream.Write(byteBuf, 0, bytePos);
            bytePos = 0;
        }

        while (data.Length > maxWriteBytes)
        {
            data.Slice(0, maxWriteBytes).CopyTo(byteBuf);
            stream.Write(byteBuf, 0, maxWriteBytes);
            data = data.Slice(maxWriteBytes);
        }

        if (!data.IsEmpty)
        {
            data.CopyTo(byteBuf);
            bytePos = data.Length;
        }
    }

    private static void EmitStreamingSyncBody(
        Stream stream,
        ILoadFileSerializer serializer,
        bool hasHeader,
        IReadOnlyList<string> headerColumns,
        IEnumerable<LoadFileRecord> records,
        string eol,
        Encoder encoder,
        char[] charBuf,
        byte[] byteBuf,
        int maxWriteBytes,
        int flushThresholdChars,
        int trailingEmptyRows,
        CancellationToken cancellationToken)
    {
        int charPos = 0;
        var eolSpan = eol.AsSpan();
        StringBuilder? fallbackSb = null;

        if (hasHeader)
        {
            var header = serializer.RenderHeader(headerColumns);
            AppendCharsSync(stream, header.AsSpan(), charBuf, ref charPos, encoder, byteBuf, maxWriteBytes);
            AppendCharsSync(stream, eolSpan, charBuf, ref charPos, encoder, byteBuf, maxWriteBytes);
        }

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int avail = charBuf.Length - charPos - eolSpan.Length;
            int written = 0;
            if (avail > 0 && serializer.TryRenderRecordTo(record, charBuf.AsSpan(charPos, avail), out written))
            {
                charPos += written;
                eolSpan.CopyTo(charBuf.AsSpan(charPos));
                charPos += eolSpan.Length;
            }
            else
            {
                if (charPos > 0)
                {
                    FlushCharSpanSync(stream, charBuf.AsSpan(0, charPos), encoder, byteBuf, maxWriteBytes, flushEncoder: false);
                    charPos = 0;
                }

                if (charBuf.Length > eolSpan.Length && serializer.TryRenderRecordTo(record, charBuf.AsSpan(0, charBuf.Length - eolSpan.Length), out written))
                {
                    charPos = written;
                    eolSpan.CopyTo(charBuf.AsSpan(charPos));
                    charPos += eolSpan.Length;
                }
                else
                {
                    fallbackSb ??= new StringBuilder(1024);
                    fallbackSb.Clear();
                    serializer.RenderRecordTo(record, fallbackSb);
                    fallbackSb.Append(eol);
                    FlushStringBuilderSync(stream, fallbackSb, encoder, byteBuf, maxWriteBytes, flushEncoder: false);
                }
            }

            if (charPos >= flushThresholdChars)
            {
                FlushCharSpanSync(stream, charBuf.AsSpan(0, charPos), encoder, byteBuf, maxWriteBytes, flushEncoder: false);
                charPos = 0;
            }
        }

        for (int i = 0; i < trailingEmptyRows; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendCharsSync(stream, eolSpan, charBuf, ref charPos, encoder, byteBuf, maxWriteBytes);
        }

        FlushCharSpanSync(stream, charBuf.AsSpan(0, charPos), encoder, byteBuf, maxWriteBytes, flushEncoder: true);
    }

    private static void AppendCharsSync(
        Stream stream,
        ReadOnlySpan<char> text,
        char[] charBuf,
        ref int charPos,
        Encoder encoder,
        byte[] byteBuf,
        int maxWriteBytes)
    {
        if (charPos + text.Length <= charBuf.Length)
        {
            text.CopyTo(charBuf.AsSpan(charPos));
            charPos += text.Length;
            return;
        }

        if (charPos > 0)
        {
            FlushCharSpanSync(stream, charBuf.AsSpan(0, charPos), encoder, byteBuf, maxWriteBytes, flushEncoder: false);
            charPos = 0;
        }

        if (text.Length <= charBuf.Length)
        {
            text.CopyTo(charBuf);
            charPos = text.Length;
        }
        else
        {
            FlushCharSpanSync(stream, text, encoder, byteBuf, maxWriteBytes, flushEncoder: false);
        }
    }

    private static void FlushCharSpanSync(
        Stream stream,
        ReadOnlySpan<char> chars,
        Encoder encoder,
        byte[] byteBuf,
        int maxWriteBytes,
        bool flushEncoder)
    {
        int bytePos = 0;
        var remaining = chars;
        while (!remaining.IsEmpty)
        {
            int space = maxWriteBytes - bytePos;
            if (space < 16)
            {
                stream.Write(byteBuf, 0, bytePos);
                bytePos = 0;
                space = maxWriteBytes;
            }

            encoder.Convert(remaining, byteBuf.AsSpan(bytePos, space), flush: false, out int charsUsed, out int bytesUsed, out _);
            bytePos += bytesUsed;
            remaining = remaining.Slice(charsUsed);
        }

        if (flushEncoder)
        {
            if (maxWriteBytes - bytePos < 16)
            {
                stream.Write(byteBuf, 0, bytePos);
                bytePos = 0;
            }

            encoder.Convert(ReadOnlySpan<char>.Empty, byteBuf.AsSpan(bytePos, maxWriteBytes - bytePos), flush: true, out _, out int flushBytes, out _);
            bytePos += flushBytes;
        }

        if (bytePos > 0)
        {
            stream.Write(byteBuf, 0, bytePos);
        }
    }

    private static void FlushStringBuilderSync(
        Stream stream,
        StringBuilder sb,
        Encoder encoder,
        byte[] byteBuf,
        int maxWriteBytes,
        bool flushEncoder)
    {
        foreach (var chunk in sb.GetChunks())
        {
            FlushCharSpanSync(stream, chunk.Span, encoder, byteBuf, maxWriteBytes, flushEncoder: false);
        }

        if (flushEncoder)
        {
            FlushCharSpanSync(stream, ReadOnlySpan<char>.Empty, encoder, byteBuf, maxWriteBytes, flushEncoder: true);
        }

        sb.Clear();
    }

    private static async ValueTask FlushStringBuilderAsync(
        Stream stream,
        StringBuilder sb,
        Encoder encoder,
        byte[] byteBuf,
        int maxWriteBytes,
        bool flushEncoder,
        CancellationToken cancellationToken)
    {
        int bytePos = 0;
        foreach (var chunk in sb.GetChunks())
        {
            int offset = 0;
            while (offset < chunk.Length)
            {
                int space = maxWriteBytes - bytePos;
                if (space < 16)
                {
                    await stream.WriteAsync(byteBuf.AsMemory(0, bytePos), cancellationToken).ConfigureAwait(false);
                    bytePos = 0;
                    space = maxWriteBytes;
                }

                encoder.Convert(chunk.Span.Slice(offset), byteBuf.AsSpan(bytePos, space), flush: false, out int charsUsed, out int bytesUsed, out _);
                bytePos += bytesUsed;
                offset += charsUsed;
            }
        }

        if (flushEncoder)
        {
            if (maxWriteBytes - bytePos < 16)
            {
                await stream.WriteAsync(byteBuf.AsMemory(0, bytePos), cancellationToken).ConfigureAwait(false);
                bytePos = 0;
            }

            encoder.Convert(ReadOnlySpan<char>.Empty, byteBuf.AsSpan(bytePos, maxWriteBytes - bytePos), flush: true, out _, out int flushBytes, out _);
            bytePos += flushBytes;
        }

        if (bytePos > 0)
        {
            await stream.WriteAsync(byteBuf.AsMemory(0, bytePos), cancellationToken).ConfigureAwait(false);
        }

        sb.Clear();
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
        // Records stream lazily: raw encoding-anomaly bytes are written straight after each
        // line's encoded text in a reusable 256 KiB buffer, preserving byte order at O(1)
        // auxiliary memory without per-line stream writes or ArrayPool rentals.
        const int BufferSize = 262144;
        bool useSyncWrite = stream is FileStream { IsAsync: false } || stream is MemoryStream;
        bool canUseDirectUtf8 = encoding.CodePage == 65001 && encoding.EncoderFallback is EncoderReplacementFallback;
        byte[] eolBytes = encoding.GetBytes(eol);
        byte[] byteBuf = ArrayPool<byte>.Shared.Rent(BufferSize);
        int bytePos = 0;

        async ValueTask FlushAsync()
        {
            if (bytePos <= 0)
            {
                return;
            }

            if (useSyncWrite)
            {
                WriteSyncChunk(stream, byteBuf, bytePos);
            }
            else
            {
                await stream.WriteAsync(byteBuf.AsMemory(0, bytePos), cancellationToken).ConfigureAwait(false);
            }

            bytePos = 0;
        }

        async ValueTask WriteBytesAsync(byte[] data)
        {
            if (data.Length == 0)
            {
                return;
            }

            if (bytePos + data.Length <= BufferSize)
            {
                data.AsSpan().CopyTo(byteBuf.AsSpan(bytePos));
                bytePos += data.Length;
                return;
            }

            await FlushAsync().ConfigureAwait(false);

            if (data.Length <= BufferSize)
            {
                data.AsSpan().CopyTo(byteBuf);
                bytePos = data.Length;
                return;
            }

            if (useSyncWrite)
            {
                WriteSyncChunk(stream, data, data.Length);
            }
            else
            {
                await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            }
        }

        async ValueTask WriteTextAndEolAsync(string text)
        {
            int maxBytes = encoding.GetMaxByteCount(text.Length);
            if (maxBytes <= BufferSize - bytePos)
            {
                bytePos += encoding.GetBytes(text.AsSpan(), byteBuf.AsSpan(bytePos));
            }
            else if (maxBytes <= BufferSize)
            {
                await FlushAsync().ConfigureAwait(false);
                bytePos = encoding.GetBytes(text.AsSpan(), byteBuf.AsSpan());
            }
            else
            {
                int exactBytes = encoding.GetByteCount(text);
                if (exactBytes <= BufferSize - bytePos)
                {
                    bytePos += encoding.GetBytes(text.AsSpan(), byteBuf.AsSpan(bytePos));
                }
                else if (exactBytes <= BufferSize)
                {
                    await FlushAsync().ConfigureAwait(false);
                    bytePos = encoding.GetBytes(text.AsSpan(), byteBuf.AsSpan());
                }
                else
                {
                    await FlushAsync().ConfigureAwait(false);
                    byte[] oversized = ArrayPool<byte>.Shared.Rent(exactBytes);
                    try
                    {
                        int written = encoding.GetBytes(text.AsSpan(), oversized.AsSpan());
                        if (useSyncWrite)
                        {
                            WriteSyncChunk(stream, oversized, written);
                        }
                        else
                        {
                            await stream.WriteAsync(oversized.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(oversized);
                    }
                }
            }

            await WriteBytesAsync(eolBytes).ConfigureAwait(false);
        }

        try
        {
            var preamble = encoding.GetPreamble();
            if (preamble.Length > 0 && (!stream.CanSeek || stream.Position == 0))
            {
                await WriteBytesAsync(preamble).ConfigureAwait(false);
            }

            long lineNumber = 1;
            if (hasHeader)
            {
                string headerLine = serializer.RenderHeader(headerColumns);
                string text = chaosEngine.ShouldIntercept(lineNumber)
                    ? chaosEngine.Intercept(lineNumber, headerLine, "HEADER", null, null)
                    : headerLine;
                await WriteTextAndEolAsync(text).ConfigureAwait(false);

                var headerAnomaly = chaosEngine.GetEncodingAnomaly(lineNumber, lineNumber + 1, encoding);
                if (headerAnomaly is not null)
                {
                    await WriteBytesAsync(headerAnomaly).ConfigureAwait(false);
                }

                lineNumber++;
            }

            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (chaosEngine.ShouldIntercept(lineNumber))
                {
                    string originalLine = serializer.RenderRecord(record);
                    string text = chaosEngine.Intercept(lineNumber, originalLine, record.RecordId, record, serializer);
                    await WriteTextAndEolAsync(text).ConfigureAwait(false);
                }
                else if (canUseDirectUtf8)
                {
                    int avail = BufferSize - bytePos - eolBytes.Length;
                    if (avail > 0 && serializer.TryRenderRecordUtf8(record, byteBuf.AsSpan(bytePos, avail), out int written))
                    {
                        bytePos += written;
                        eolBytes.AsSpan().CopyTo(byteBuf.AsSpan(bytePos));
                        bytePos += eolBytes.Length;
                    }
                    else
                    {
                        if (bytePos > 0)
                        {
                            await FlushAsync().ConfigureAwait(false);
                            if (BufferSize > eolBytes.Length && serializer.TryRenderRecordUtf8(record, byteBuf.AsSpan(0, BufferSize - eolBytes.Length), out written))
                            {
                                bytePos = written;
                                eolBytes.AsSpan().CopyTo(byteBuf.AsSpan(bytePos));
                                bytePos += eolBytes.Length;
                            }
                            else
                            {
                                await WriteTextAndEolAsync(serializer.RenderRecord(record)).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            await WriteTextAndEolAsync(serializer.RenderRecord(record)).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    await WriteTextAndEolAsync(serializer.RenderRecord(record)).ConfigureAwait(false);
                }

                var anomaly = chaosEngine.GetEncodingAnomaly(lineNumber, lineNumber + 1, encoding);
                if (anomaly is not null)
                {
                    await WriteBytesAsync(anomaly).ConfigureAwait(false);
                }

                lineNumber++;
            }

            for (int i = 0; i < trailingEmptyRows; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WriteBytesAsync(eolBytes).ConfigureAwait(false);
            }

            await FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(byteBuf);
        }
    }
}
