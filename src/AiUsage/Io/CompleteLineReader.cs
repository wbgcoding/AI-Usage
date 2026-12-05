using System.Text;

namespace AiUsage.Io;

/// <summary>Chunked, memory-bounded line reader shared by the session log readers.</summary>
internal static class CompleteLineReader
{
    /// <summary>Decides from a complete line's raw bytes, before any UTF-8 decoding, whether the
    /// caller could use it at all. Must never reject a line the caller would have acted on.</summary>
    internal delegate bool LinePrefilter(ReadOnlySpan<byte> line);

    /// <summary>Reads complete lines from <paramref name="startOffset"/> to the stream's length at call
    /// time in fixed chunks and returns the offset after the last newline. A trailing unterminated
    /// line counts only when <paramref name="acceptTrailingLineWithoutNewline"/>; cancellation is
    /// checked per chunk and per line. <paramref name="endLimit"/> caps the read; lines the <paramref
    /// name="prefilter"/> rejects go to <paramref name="onFiltered"/>.</summary>
    internal static long Read(
        Stream stream, long startOffset, bool acceptTrailingLineWithoutNewline, int maxRecordBytes, Action onOversized,
        Action<string> onLine, CancellationToken cancellationToken, LinePrefilter? prefilter = null, Action? onFiltered = null,
        long? endLimit = null)
    {
        var endOffset = endLimit is { } limit ? Math.Min(limit, stream.Length) : stream.Length;
        if (startOffset < 0 || startOffset > endOffset)
            startOffset = 0;

        stream.Seek(startOffset, SeekOrigin.Begin);

        var consumedOffset = startOffset;
        // The part of the current line seen so far, when it started in an earlier chunk. A growable
        // buffer that is reused for every line.
        var carry = new byte[1024];
        var carryLength = 0;
        // Set while the current record is past the cap: its bytes are counted but not kept, up to the
        // next newline.
        var discarding = false;
        long discardedBytes = 0;
        var buffer = new byte[65536];
        var remaining = endOffset - startOffset;

        // A byte order mark at offset 0 would decode as U+FEFF and keep the first record from parsing.
        var atFileStart = startOffset == 0;

        void Deliver(ReadOnlySpan<byte> lineBytes)
        {
            if (atFileStart)
            {
                atFileStart = false;
                if (lineBytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
                    lineBytes = lineBytes[3..];
            }

            if (prefilter is not null && !prefilter(lineBytes))
            {
                onFiltered?.Invoke();
                return;
            }

            onLine(AppEncoding.Utf8NoBom.GetString(lineBytes).TrimEnd('\r'));
        }

        while (remaining > 0)
        {
            // Per chunk as well as per line: a long record past the cap has no newline to check at.
            cancellationToken.ThrowIfCancellationRequested();
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = stream.Read(buffer, 0, toRead);
            if (read <= 0)
                break; // shrank mid read; whatever completed so far stands, the rest is left for next time

            remaining -= read;
            var position = 0;
            while (position < read)
            {
                var newline = buffer.AsSpan(position, read - position).IndexOf((byte)'\n');
                if (newline < 0)
                {
                    // No newline in the rest of this chunk: keep it for the next one.
                    var rest = read - position;
                    if (discarding)
                    {
                        discardedBytes += rest;
                    }
                    else if (carryLength + rest > maxRecordBytes)
                    {
                        // Past the cap with no newline yet: stop buffering, count the bytes only. Checked
                        // before appending, so an oversized record never grows the carry.
                        onOversized();
                        discarding = true;
                        discardedBytes += carryLength + rest;
                        carryLength = 0;
                    }
                    else
                    {
                        AppendToCarry(ref carry, ref carryLength, buffer.AsSpan(position, rest));
                    }

                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (discarding || carryLength + newline > maxRecordBytes)
                {
                    if (!discarding)
                        onOversized();
                    // The skipped record was the first one: a byte order mark is only the file's, never a later line's.
                    atFileStart = false;
                    consumedOffset += discardedBytes + carryLength + newline + 1;
                    discarding = false;
                    discardedBytes = 0;
                    carryLength = 0;
                    position += newline + 1;
                    continue;
                }

                int lineLength;
                if (carryLength > 0)
                {
                    AppendToCarry(ref carry, ref carryLength, buffer.AsSpan(position, newline));
                    lineLength = carryLength;
                    Deliver(carry.AsSpan(0, lineLength));
                    carryLength = 0;
                }
                else
                {
                    lineLength = newline;
                    Deliver(buffer.AsSpan(position, lineLength));
                }

                consumedOffset += lineLength + 1; // +1 for the newline itself
                position += newline + 1;
            }
        }

        if (acceptTrailingLineWithoutNewline && carryLength > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Deliver(carry.AsSpan(0, carryLength));
            consumedOffset += carryLength;
        }

        // An unterminated final record past the cap was counted but never delivered; once its writer
        // has stopped, the whole tail is consumed so the next run does not meet it again.
        if (acceptTrailingLineWithoutNewline && discarding)
            consumedOffset += discardedBytes;

        return consumedOffset;
    }

    private static void AppendToCarry(ref byte[] carry, ref int carryLength, ReadOnlySpan<byte> bytes)
    {
        if (carryLength + bytes.Length > carry.Length)
            Array.Resize(ref carry, Math.Max(carry.Length * 2, carryLength + bytes.Length));
        bytes.CopyTo(carry.AsSpan(carryLength));
        carryLength += bytes.Length;
    }
}
