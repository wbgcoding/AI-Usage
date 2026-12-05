using AiUsage.Web;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The WebView2 runtime installer's process wait, driven with real child processes: a cancel
/// once the installer runs never ends the wait, and an overrun is a failure.</summary>
[Trait("Layer", "Integration")]
public class WebViewRuntimeInstallerProcessTests
{
    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public async Task A_cancel_after_the_installer_started_does_not_end_the_wait()
    {
        using var cts = new CancellationTokenSource();
        // About two seconds of work; the cancel lands well inside it.
        var run = WebViewRuntimeInstaller.RunProcessAsync(Cmd, "/c ping -n 3 127.0.0.1 >nul", TimeSpan.FromSeconds(60), cts.Token);
        await Task.Delay(300);
        await cts.CancelAsync();

        var exitCode = await run;

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task A_cancel_before_the_installer_starts_still_cancels()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WebViewRuntimeInstaller.RunProcessAsync(Cmd, "/c exit 0", TimeSpan.FromSeconds(60), cts.Token));
    }

    [Fact]
    public async Task An_installer_that_overruns_its_time_limit_is_a_failure_not_a_cancel()
    {
        await Assert.ThrowsAsync<TimeoutException>(
            () => WebViewRuntimeInstaller.RunProcessAsync(Cmd, "/c ping -n 30 127.0.0.1 >nul", TimeSpan.FromMilliseconds(300), CancellationToken.None));
    }
}
