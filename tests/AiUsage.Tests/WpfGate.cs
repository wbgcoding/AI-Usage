namespace AiUsage.Tests;

/// <summary>
/// One process-wide gate for WPF test threads. A test that creates the app object resets WPF's
/// application statics, and a window or resource load running on another STA thread at that moment
/// fails a WPF invariant and takes the whole test host down. So every STA test thread holds the gate
/// shared (any number side by side), and the reset of the app object holds it alone.
/// </summary>
/// <remarks>
/// Taken on the thread that does the WPF work; re-entrant on that thread. Taking it alone while already
/// holding it shared gives the share up for that span and takes it back afterwards. A waiting
/// exclusive holder stops new shared holders, so a steady stream of window tests cannot starve it.
/// </remarks>
internal static class WpfGate
{
    private static readonly object Sync = new();
    private static int s_shared;
    private static bool s_exclusive;
    private static int s_exclusiveWaiting;

    [ThreadStatic] private static int t_sharedDepth;
    [ThreadStatic] private static int t_exclusiveDepth;

    /// <summary>Held for the life of an STA test thread that touches WPF.</summary>
    public static IDisposable Shared()
    {
        if (t_sharedDepth > 0 || t_exclusiveDepth > 0)
        {
            t_sharedDepth++;
            return new Release(() => t_sharedDepth--);
        }

        lock (Sync)
        {
            while (s_exclusive || s_exclusiveWaiting > 0)
                Monitor.Wait(Sync);
            s_shared++;
        }
        t_sharedDepth = 1;
        return new Release(LeaveShared);
    }

    /// <summary>Held while the app object is created, used and reset.</summary>
    public static IDisposable Exclusive()
    {
        if (t_exclusiveDepth > 0)
        {
            t_exclusiveDepth++;
            return new Release(() => t_exclusiveDepth--);
        }

        var upgraded = t_sharedDepth > 0;
        lock (Sync)
        {
            if (upgraded)
                s_shared--;
            s_exclusiveWaiting++;
            Monitor.PulseAll(Sync);
            while (s_exclusive || s_shared > 0)
                Monitor.Wait(Sync);
            s_exclusiveWaiting--;
            s_exclusive = true;
        }
        t_exclusiveDepth = 1;
        return new Release(() => LeaveExclusive(upgraded));
    }

    private static void LeaveShared()
    {
        t_sharedDepth = 0;
        lock (Sync)
        {
            s_shared--;
            Monitor.PulseAll(Sync);
        }
    }

    private static void LeaveExclusive(bool backToShared)
    {
        t_exclusiveDepth = 0;
        lock (Sync)
        {
            s_exclusive = false;
            if (backToShared)
                s_shared++; // taken back at once, so the thread never waits on a gate it held
            Monitor.PulseAll(Sync);
        }
    }

    private sealed class Release(Action leave) : IDisposable
    {
        private Action? _leave = leave;

        public void Dispose() => Interlocked.Exchange(ref _leave, null)?.Invoke();
    }
}
