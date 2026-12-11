using System.Windows;
using System.Windows.Threading;
using AiUsage.Services;

namespace AiUsage.Views;

// Whether anyone can see the widget: tells the view model's visibility rule what the window itself knows
// (the other inputs, shown/minimized/collapsed/locked, are set where they change).
public partial class MainWindow
{
    /// <summary>How often the widget is checked for being hidden behind other windows. A few cheap window
    /// queries, and the answer only matters after it held for a couple of seconds anyway.</summary>
    private static readonly TimeSpan CoverageCheckInterval = TimeSpan.FromSeconds(3);

    private readonly DispatcherTimer _coverageTimer = new(DispatcherPriority.Background) { Interval = CoverageCheckInterval };
    private readonly DisplayStateWatcher _displayWatcher = new();
    private IntPtr _visibilityHandle;

    private void StartVisibilityWatch(IntPtr hwnd)
    {
        _visibilityHandle = hwnd;
        _displayWatcher.Register(hwnd);
        _coverageTimer.Tick += (_, _) => UpdateCoverage();
        _coverageTimer.Start();
        ViewModel.WidgetVisibilityChanged += ViewModel_WidgetVisibilityChanged;
    }

    private void StopVisibilityWatch()
    {
        _coverageTimer.Stop();
        _displayWatcher.Dispose();
        ViewModel.WidgetVisibilityChanged -= ViewModel_WidgetVisibilityChanged;
    }

    /// <summary>Runs on the UI thread after the debounced visibility changed and the scheduler caught up:
    /// the tick cadence follows what is on screen.</summary>
    private void ViewModel_WidgetVisibilityChanged(bool visible)
    {
        if (_reallyClosing)
            return;
        _tickTimer.Interval = ResolveTickInterval(IsAttendedForTick());
    }

    /// <summary>One look at whether other windows hide the widget. A window that is hidden into the tray,
    /// minimized or collapsed is already not visible by those flags, so it is not probed.</summary>
    private void UpdateCoverage()
    {
        if (_reallyClosing || _visibilityHandle == IntPtr.Zero)
            return;

        var probe = IsVisibleForTick() && !_settings.Window.Collapsed;
        ViewModel.WidgetVisibility.Covered = probe && WidgetCoverageProbe.IsHidden(_visibilityHandle);
    }
}
