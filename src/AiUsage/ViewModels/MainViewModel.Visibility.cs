using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.ViewModels;

/// <summary>Whether anyone can see the widget, and what that does to how often sources are read.</summary>
public sealed partial class MainViewModel
{
    /// <summary>How long a tile's age line stays quiet after the widget turns visible again: the debounce plus
    /// time for the catch-up read, so the line does not flash up for the few seconds that read takes. A read
    /// that fails or runs longer shows it after all.</summary>
    internal static readonly TimeSpan AgeLineCatchUpGrace = TimeSpan.FromSeconds(30);

    /// <summary>The visibility rule MainWindow feeds with what it sees (shown, collapsed, locked, display, covered).
    /// The refresh scheduler follows its debounced answer.</summary>
    public WidgetVisibilityService WidgetVisibility { get; }

    /// <summary>Raised on the UI thread after the debounced visibility changed and the scheduler was told
    /// (MainWindow resets its tick cadence there).</summary>
    public event Action<bool>? WidgetVisibilityChanged;

    /// <summary>Set by MainWindow from its own Visibility/WindowState (hidden into the tray, or minimized, both
    /// count as not visible). Defaults true: a view model with no window wired up yet (every test) reads at the
    /// normal pace.</summary>
    public bool WindowVisible
    {
        get => WidgetVisibility.WindowShown;
        set => WidgetVisibility.WindowShown = value;
    }

    /// <summary>Set by MainWindow while the Windows session is locked: nobody can see a tile then, whatever the
    /// window itself says.</summary>
    public bool SessionLocked
    {
        get => WidgetVisibility.SessionLocked;
        set => WidgetVisibility.SessionLocked = value;
    }

    /// <summary>What the scheduler paces by: the widget can be seen (after the debounce), or the tray icon draws a
    /// usage number while the screen is on and unlocked. That number is then a live display of its own, and the
    /// slower pace would leave it minutes behind; the plain program icon shows none.</summary>
    private bool RefreshAttended => IsAttendedForRefresh(
        WidgetVisibility.IsVisible, _settings.TrayProvider != TrayProviderAppIcon,
        WidgetVisibility.SessionLocked, WidgetVisibility.DisplayOn);

    internal static bool IsAttendedForRefresh(bool widgetVisible, bool trayShowsNumber, bool sessionLocked, bool displayOn) =>
        widgetVisible || (trayShowsNumber && !sessionLocked && displayOn);

    /// <summary>The "when AI-Usage is not visible" setting changed.</summary>
    public void UpdateHiddenRefresh(int minutes) => _scheduler.SetNotVisibleFloor(HiddenRefresh.FloorOf(minutes));

    private void OnVisibilityPending(bool visible)
    {
        // Becoming visible: the first read after it runs a moment later, so the age line holds back.
        if (!visible || WidgetVisibility.IsVisible)
            return;

        var until = DateTimeOffset.Now + WidgetVisibilityService.DefaultHold + AgeLineCatchUpGrace;
        foreach (var tile in Tiles)
            tile.HoldAgeLine(until);
    }

    private void OnVisibilityChanged(bool visible)
    {
        // Timer thread: hop onto the UI thread, where the scheduler and the tiles are driven.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Tick(DateTimeOffset.Now);
            WidgetVisibilityChanged?.Invoke(visible);
            return;
        }

        _ = dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;
            Tick(DateTimeOffset.Now);
            WidgetVisibilityChanged?.Invoke(visible);
        });
    }
}
