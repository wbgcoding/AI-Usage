using System.Reflection;
using System.Threading;
using System.Windows;

namespace AiUsage.Tests;

/// <summary>Runs WPF work on its own STA thread with a fresh application object, the way the other
/// window tests do, and hands the result (or the failure) back to the calling test.</summary>
internal static class StaTestRunner
{
    public static T Run<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var entered = new ManualResetEventSlim(); // not disposed: a timed-out worker still sets it
        var worker = new Thread(() =>
        {
            try
            {
                using var gate = WpfGate.Exclusive();
                entered.Set();
                result = RunWithApp(work);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                entered.Set();
            }
        })
        {
            IsBackground = true,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        // The time limit covers the work, not the wait for other window tests to leave the gate.
        if (!entered.Wait(TimeSpan.FromMinutes(5)) || !worker.Join(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("STA test did not finish");
        if (failure is not null)
            throw new InvalidOperationException("STA test failed.", failure);
        return result!;
    }

    /// <summary>Builds a fresh app through <see cref="TestApplication.BeginNew"/>, which holds
    /// <see cref="WpfGate"/> alone until the app is shut down and its statics are reset.</summary>
    private static T RunWithApp<T>(Func<T> work)
    {
        using var gate = TestApplication.BeginNew();
        var app = TestApplication.Create();
        app.InitializeComponent();
        try
        {
            return work();
        }
        finally
        {
            Application.Current?.Shutdown();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
        }
    }
}
