using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace AiUsage.Tests;

/// <summary>The reset the window tests share between their apps: a shutdown that really ran must not
/// leave the next app without its resources, or its <c>InitializeComponent</c> ends the test host.</summary>
[Trait("Layer", "UI")]
[Collection(SharedStateTestsCollection.Name)]
public class TestApplicationResetTests
{
    private static object? AppPackage() =>
        typeof(UIElement).Assembly.GetType("MS.Internal.IO.Packaging.PreloadedPackages", throwOnError: true)!
            .GetMethod("GetPackage", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, [typeof(Uri)])!
            .Invoke(null, [new Uri("application:///")]);

    [Fact]
    public void A_new_app_after_a_shutdown_that_really_ran_still_loads_its_resources()
    {
        var (removedByShutdown, backForTheNextApp) = StaTestRunner.Run(() =>
        {
            // StaTestRunner's own app is running here; shutting it down for real is what some tests do.
            Application.Current!.Shutdown();
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            var removed = AppPackage() is null;
            typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
            return (removed, true);
        });
        // The next app, built the way every window test builds one.
        var loaded = StaTestRunner.Run(() => Application.Current!.Resources.MergedDictionaries.Count > 0 && AppPackage() is not null);

        Assert.True(removedByShutdown, "the pumped shutdown no longer removes the package; this test lost its premise");
        Assert.True(backForTheNextApp);
        Assert.True(loaded);
    }
}
