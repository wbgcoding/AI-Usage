namespace AiUsage.Storage;

/// <summary>
/// Counts the backup, restore and history import steps under way in this process, so an automatic
/// update never ends the app in the middle of one.
/// </summary>
internal static class BackupActivity
{
    private static int _running;

    public static bool IsBusy => Volatile.Read(ref _running) > 0;

    /// <summary>Marks one step as running until the returned scope is disposed (once, however often it is called).</summary>
    public static IDisposable Begin()
    {
        Interlocked.Increment(ref _running);
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                Interlocked.Decrement(ref _running);
        }
    }
}
