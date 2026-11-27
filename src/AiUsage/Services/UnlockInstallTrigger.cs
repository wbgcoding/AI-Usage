namespace AiUsage.Services;

/// <summary>Turns the screen lock events into one automatic install attempt right after an unlock: a
/// lock only arms it, an unlock that follows a lock starts the install after a short settle time, and
/// a new lock or the app closing within that time cancels it. An unlock without a lock seen in this
/// process does nothing. Every call comes from the UI thread, so no locking is needed.</summary>
public sealed class UnlockInstallTrigger(Func<Task> install, TimeSpan settleTime, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    /// <summary>Time for the desktop to come back before an install that may restart the app.</summary>
    public static readonly TimeSpan DefaultSettleTime = TimeSpan.FromSeconds(5);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private CancellationTokenSource? _pending;
    private bool _lockSeen;
    private bool _stopped;

    /// <summary>The screen was locked: arms the next unlock and cancels an install still waiting.</summary>
    public void Locked()
    {
        CancelPending();
        _lockSeen = !_stopped;
    }

    /// <summary>The screen was unlocked: after a prior lock, waits the settle time and then installs.
    /// The returned task ends when the attempt ran or was cancelled.</summary>
    public Task UnlockedAsync()
    {
        CancelPending();
        if (!_lockSeen || _stopped)
            return Task.CompletedTask;

        _lockSeen = false;
        var pending = new CancellationTokenSource();
        _pending = pending;
        return RunAsync(pending);
    }

    /// <summary>The app is closing: cancels a waiting install and ignores every later event.</summary>
    public void Stop()
    {
        _stopped = true;
        _lockSeen = false;
        CancelPending();
    }

    private async Task RunAsync(CancellationTokenSource pending)
    {
        try
        {
            await _delay(settleTime, pending.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_pending, pending))
                _pending = null;
            pending.Dispose();
        }

        if (!pending.IsCancellationRequested && !_stopped)
            await install();
    }

    private void CancelPending()
    {
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
    }
}
