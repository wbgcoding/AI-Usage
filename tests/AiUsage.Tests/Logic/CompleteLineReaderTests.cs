using AiUsage.Io;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class CompleteLineReaderTests
{
    private const int Mib = 1024 * 1024;

    private sealed class ShrunkStream(byte[] content, long claimedLength) : MemoryStream(content)
    {
        public override long Length => claimedLength;
    }

    // A file that shrinks between the length check and the read: the offset handed back covers
    // only what was actually read, so bytes appended later are not skipped.
    [Fact]
    public void A_stream_that_shrank_mid_read_is_consumed_only_as_far_as_it_was_read()
    {
        using var stream = new ShrunkStream("ab\ncd"u8.ToArray(), 12);
        var lines = new List<string>();

        var consumed = CompleteLineReader.Read(stream, 0, true, Mib, () => { }, lines.Add, CancellationToken.None);

        Assert.Equal(["ab", "cd"], lines);
        Assert.Equal(5, consumed);
    }

    [Fact]
    public void A_byte_order_mark_at_the_file_start_is_skipped_but_still_consumed()
    {
        using var stream = new MemoryStream([0xEF, 0xBB, 0xBF, .. "{\"a\":1}\n{\"b\":2}\n"u8.ToArray()]);
        var lines = new List<string>();

        var consumed = CompleteLineReader.Read(stream, 0, false, Mib, () => { }, lines.Add, CancellationToken.None);

        Assert.Equal(["{\"a\":1}", "{\"b\":2}"], lines);
        Assert.Equal(stream.Length, consumed);
    }

    [Fact]
    public void A_byte_order_mark_shaped_line_past_the_file_start_is_left_as_it_is()
    {
        using var stream = new MemoryStream([.. "x\n"u8.ToArray(), 0xEF, 0xBB, 0xBF, .. "y\n"u8.ToArray()]);
        var lines = new List<string>();

        CompleteLineReader.Read(stream, 2, false, Mib, () => { }, lines.Add, CancellationToken.None);

        Assert.Equal(["﻿y"], lines);
    }

    [Fact]
    public void A_byte_order_mark_shaped_line_after_a_skipped_oversized_first_line_is_left_as_it_is()
    {
        using var stream = new MemoryStream([.. new byte[300], .. "\n"u8.ToArray(), 0xEF, 0xBB, 0xBF, .. "y\n"u8.ToArray()]);
        var lines = new List<string>();

        CompleteLineReader.Read(stream, 0, false, 100, () => { }, lines.Add, CancellationToken.None);

        Assert.Equal(["\uFEFFy"], lines);
    }

    [Fact]
    public void A_record_past_the_cap_without_a_newline_can_be_cancelled()
    {
        using var stream = new MemoryStream(new byte[200_000]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => CompleteLineReader.Read(stream, 0, false, 100, () => { }, _ => { }, cancelled.Token));
    }

    [Fact]
    public void A_discarded_tail_of_a_stream_that_shrank_is_consumed_only_as_far_as_it_was_read()
    {
        using var stream = new ShrunkStream(new byte[3 * Mib], 4 * Mib);

        var consumed = CompleteLineReader.Read(stream, 0, true, Mib, () => { }, _ => { }, CancellationToken.None);

        Assert.Equal(3 * Mib, consumed);
    }

    [Fact]
    public void An_unterminated_line_past_the_cap_is_discarded_while_it_streams_in()
    {
        using var dir = TestPaths.CreateDisposableDirectory("clr-huge");
        var path = Path.Combine(dir, "huge.jsonl");
        File.WriteAllText(path, new string('x', 10 * Mib));
        var oversized = 0;
        var lines = new List<string>();

        long consumed;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
            consumed = CompleteLineReader.Read(stream, 0, false, Mib, () => oversized++, lines.Add, CancellationToken.None);

        Assert.Equal(1, oversized);
        Assert.Equal(0, consumed);
        Assert.Empty(lines);

        // The newline arrives later: the whole record is consumed, the next line is read normally.
        File.AppendAllText(path, "\nok\n");
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
            consumed = CompleteLineReader.Read(stream, 0, false, Mib, () => oversized++, lines.Add, CancellationToken.None);

        Assert.Equal(2, oversized);
        Assert.Equal(new FileInfo(path).Length, consumed);
        Assert.Equal(["ok"], lines);
    }

    [Fact]
    public void A_discarded_unterminated_tail_is_not_emitted_even_when_trailing_lines_are_accepted()
    {
        using var dir = TestPaths.CreateDisposableDirectory("clr-tail");
        var path = Path.Combine(dir, "tail.jsonl");
        File.WriteAllText(path, "first\n" + new string('x', 3 * Mib));
        var oversized = 0;
        var lines = new List<string>();

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read);
        var consumed = CompleteLineReader.Read(stream, 0, true, Mib, () => oversized++, lines.Add, CancellationToken.None);

        Assert.Equal(1, oversized);
        Assert.Equal(["first"], lines);
        Assert.Equal(new FileInfo(path).Length, consumed); // the discarded tail is consumed too, so it is not met again
    }

    [Fact]
    public void An_oversized_unterminated_tail_is_consumed_once_trailing_lines_are_accepted()
    {
        using var dir = TestPaths.CreateDisposableDirectory("clr-tail-consumed");
        var path = Path.Combine(dir, "tail.jsonl");
        File.WriteAllText(path, "first\n" + new string('x', 3 * Mib));
        var length = new FileInfo(path).Length;

        using var settling = new FileStream(path, FileMode.Open, FileAccess.Read);
        var whileSettling = CompleteLineReader.Read(settling, 0, false, Mib, () => { }, _ => { }, CancellationToken.None);
        using var settled = new FileStream(path, FileMode.Open, FileAccess.Read);
        var afterSettling = CompleteLineReader.Read(settled, 0, true, Mib, () => { }, _ => { }, CancellationToken.None);

        Assert.Equal("first\n".Length, whileSettling);
        Assert.Equal(length, afterSettling);
    }

    private static long ReadFiltered(
        string path, bool acceptTrailing, CompleteLineReader.LinePrefilter prefilter, List<string> lines, ref int filtered)
    {
        var count = 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read);
        var consumed = CompleteLineReader.Read(
            stream, 0, acceptTrailing, Mib, () => { }, lines.Add, CancellationToken.None, prefilter, () => count++);
        filtered += count;
        return consumed;
    }

    [Fact]
    public void A_prefilter_drops_lines_before_decoding_but_still_consumes_them()
    {
        using var dir = TestPaths.CreateDisposableDirectory("clr-filter");
        var path = Path.Combine(dir, "f.jsonl");
        File.WriteAllText(path, "keep one\ndrop\nkeep two\r\ndrop too\n");
        var lines = new List<string>();
        var filtered = 0;

        var consumed = ReadFiltered(path, false, line => line.IndexOf("keep"u8) >= 0, lines, ref filtered);

        Assert.Equal(["keep one", "keep two"], lines);
        Assert.Equal(2, filtered);
        Assert.Equal(new FileInfo(path).Length, consumed);
    }

    [Fact]
    public void A_line_longer_than_one_chunk_is_assembled_before_the_prefilter_sees_it()
    {
        using var dir = TestPaths.CreateDisposableDirectory("clr-long");
        var path = Path.Combine(dir, "f.jsonl");
        var wanted = "wanted " + new string('a', 200_000) + " end";
        var unwanted = "other " + new string('b', 150_000) + " end";
        File.WriteAllText(path, unwanted + "\n" + wanted + "\nlast wanted\n");
        var lines = new List<string>();
        var filtered = 0;

        var consumed = ReadFiltered(path, false, line => line.IndexOf("wanted"u8) >= 0, lines, ref filtered);

        Assert.Equal([wanted, "last wanted"], lines);
        Assert.Equal(1, filtered);
        Assert.Equal(new FileInfo(path).Length, consumed);
    }

    [Fact]
    public void A_trailing_line_without_newline_goes_through_the_prefilter_too()
    {
        using var dir = TestPaths.CreateDisposableDirectory("clr-tailfilter");
        var path = Path.Combine(dir, "f.jsonl");
        File.WriteAllText(path, "keep\ndrop");
        var lines = new List<string>();
        var filtered = 0;

        var consumed = ReadFiltered(path, true, line => line.IndexOf("keep"u8) >= 0, lines, ref filtered);

        Assert.Equal(["keep"], lines);
        Assert.Equal(1, filtered);
        Assert.Equal(new FileInfo(path).Length, consumed);
    }
}
