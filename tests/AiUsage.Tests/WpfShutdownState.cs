using System.IO.Packaging;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;

namespace AiUsage.Tests;

/// <summary>Process-wide WPF state that one test's application shutdown leaves behind for every later test.
/// <list type="bullet">
/// <item>"An application is shutting down" (<c>_isShuttingDown</c>): <c>Application.Shutdown()</c> sets it
/// and nothing clears it once that test's dispatcher is gone. While it is set, <c>Window.Show()</c> returns
/// without creating a window, so a test that shows a plain window (no <c>AiUsage.App</c> of its own) clears
/// it first. The classes that do so sit in <see cref="SharedStateTestsCollection"/>, so no application
/// shuts down while they run.</item>
/// <item>The resource packages behind <c>pack://application:</c> and <c>pack://siteoforigin:</c>: WPF
/// registers them once per process, and a shutdown that really runs (the dispatcher pumped after
/// <c>Shutdown()</c>) removes them for good. A later app's <c>InitializeComponent</c> then fails a WPF
/// invariant, which ends the whole test host instead of failing one test.</item>
/// </list></summary>
internal static class WpfShutdownState
{
    private const BindingFlags AnyStatic = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

    public static void Clear()
    {
        typeof(Application).GetField("_isShuttingDown", AnyStatic)?.SetValue(null, false);
        RestoreResourcePackages();
    }

    /// <summary>Puts back the two resource packages a finished shutdown removed, the same way WPF
    /// registers them at start (thread-safe containers).</summary>
    public static void RestoreResourcePackages()
    {
        // WPF registers both packages in these type initializers. Running them first keeps a restore
        // before the process's first app from adding a package the initializer then adds a second time.
        RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        RuntimeHelpers.RunClassConstructor(
            (typeof(Application).Assembly.GetType("System.Windows.Navigation.BaseUriHelper")
                ?? typeof(UIElement).Assembly.GetType("System.Windows.Navigation.BaseUriHelper", throwOnError: true)!).TypeHandle);
        Restore(new Uri("application:///"), "MS.Internal.AppModel.ResourceContainer");
        Restore(new Uri("siteoforigin:///"), "MS.Internal.AppModel.SiteOfOriginContainer");
    }

    private static readonly Type Preloaded =
        typeof(UIElement).Assembly.GetType("MS.Internal.IO.Packaging.PreloadedPackages", throwOnError: true)!;

    private static void Restore(Uri key, string containerType)
    {
        var get = Preloaded.GetMethod("GetPackage", AnyStatic, [typeof(Uri)])!;
        if (get.Invoke(null, [key]) is not null)
            return;
        var type = new[] { typeof(Application).Assembly, typeof(UIElement).Assembly, typeof(DependencyObject).Assembly }
            .Select(assembly => assembly.GetType(containerType))
            .FirstOrDefault(found => found is not null)
            ?? throw new InvalidOperationException($"WPF has no {containerType} any more; the test reset needs a new way back.");
        var add = Preloaded.GetMethod("AddPackage", AnyStatic, [typeof(Uri), typeof(Package), typeof(bool)])!;
        add.Invoke(null, [key, Activator.CreateInstance(type, nonPublic: true), true]);
    }
}
