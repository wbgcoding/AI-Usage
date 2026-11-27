using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace AiUsage.Tests;

/// <summary>Readies the process for one more <c>AiUsage.App</c> on the calling STA thread: takes
/// <see cref="WpfGate"/> alone, puts back what an earlier test's shutdown removed and lets WPF build a
/// second application. Dispose the result after that app is shut down and its statics are reset.</summary>
internal static class TestApplication
{
    public static IDisposable BeginNew()
    {
        var gate = WpfGate.Exclusive();
        try
        {
            WpfShutdownState.RestoreResourcePackages();
            typeof(Application).GetField("_appCreatedInThisAppDomain", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, false);
            return gate;
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    /// <summary>A new <c>AiUsage.App</c> whose real start never runs. WPF queues the Startup call in the
    /// constructor, so the first dispatcher pump of a test would run <c>App.OnStartup</c>: the whole
    /// widget start, and a second time in the process an exception from its one-time metadata override.
    /// WPF skips that queued call while the app counts as shutting down, so the flag is set just for it.</summary>
    public static AiUsage.App Create()
    {
        var app = new AiUsage.App();
        var shuttingDown = typeof(Application).GetField("_isShuttingDown", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("WPF has no _isShuttingDown any more; the test app needs a new way to skip its start.");
        shuttingDown.SetValue(null, true);
        try
        {
            app.Dispatcher.Invoke(static () => { }, DispatcherPriority.Background);
        }
        finally
        {
            shuttingDown.SetValue(null, false);
        }
        return app;
    }
}
