using AiUsage.Web;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class WebReadTimingLogTests
{
    private const long TwoHundredMegabytes = 200L * 1024 * 1024;

    [Fact]
    public void A_read_with_the_browser_size_logs_milliseconds_and_megabytes()
    {
        var log = new WebReadTimingLog();

        Assert.Equal("web read claude: 142 ms, browser 200 MB", log.NextLine("claude", 142, TwoHundredMegabytes));
    }

    [Fact]
    public void Without_the_browser_size_the_megabyte_part_is_left_out()
    {
        var log = new WebReadTimingLog();

        Assert.Equal("web read codex: 87 ms", log.NextLine("codex", 87, null));
    }

    [Fact]
    public void The_browser_tree_adds_its_process_count_and_private_megabytes()
    {
        var log = new WebReadTimingLog();

        Assert.Equal(
            "web read claude: 142 ms, browser 200 MB, tree 9 processes 640 MB private",
            log.NextLine("claude", 142, TwoHundredMegabytes, new BrowserTreeSize(9, 640L * 1024 * 1024)));
        Assert.Equal(
            "web read codex: 87 ms, tree 4 processes 300 MB private",
            log.NextLine("codex", 87, null, new BrowserTreeSize(4, 300L * 1024 * 1024)));
    }

    [Fact]
    public void Measuring_a_tree_counts_the_readable_processes_and_skips_missing_ones()
    {
        var size = WebReadTimingLog.MeasureTree([Environment.ProcessId, int.MaxValue]);

        Assert.Equal(1, size.ProcessCount);
        Assert.True(size.PrivateBytes > 0);
        Assert.Equal(new BrowserTreeSize(0, 0), WebReadTimingLog.MeasureTree([]));
    }

    [Fact]
    public void Only_the_first_ten_reads_of_a_provider_log_a_timing_line_then_one_notice_and_silence()
    {
        var log = new WebReadTimingLog();

        for (var i = 0; i < WebReadTimingLog.LoggedReadsPerProvider; i++)
            Assert.NotNull(log.NextLine("claude", 100 + i, TwoHundredMegabytes));

        Assert.Equal(
            "web read claude: the first 10 reads are logged, later reads still run but are not logged",
            log.NextLine("claude", 100, TwoHundredMegabytes));
        Assert.Null(log.NextLine("claude", 100, TwoHundredMegabytes));
        Assert.Null(log.NextLine("claude", 100, null));
    }

    [Fact]
    public void Every_provider_counts_its_own_reads()
    {
        var log = new WebReadTimingLog();
        for (var i = 0; i < WebReadTimingLog.LoggedReadsPerProvider; i++)
            log.NextLine("claude", 100, null);

        Assert.NotNull(log.NextLine("claude", 100, null)); // the stop notice
        Assert.Null(log.NextLine("claude", 100, null));
        Assert.Equal("web read cursor: 5 ms", log.NextLine("cursor", 5, null));
    }
}
