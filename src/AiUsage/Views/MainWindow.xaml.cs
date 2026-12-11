using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Providers.LocalLogin;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Microsoft.Win32;

namespace AiUsage.Views;

/// <summary>
/// The frameless main widget window. Owns only the glue between the live
/// window/monitors/settings and the already-tested pure logic in WindowPlacementService - no
/// placement or capping decision is made here directly.
/// </summary>
public partial class MainWindow : Window, IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _tickTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly TrayService _tray;
    private readonly ToastNotifier _toasts;
    private readonly AlertBundler _alerts;
    private readonly MonitorAreaCache _monitorAreas = new(() => NativeMonitors.WorkAreas());
    private readonly TrayTooltipMemo _trayTooltipMemo = new();
    // The widget's own zoom on top of the Windows scaling (1 = 100 %). Everything inside the chrome is
    // drawn at this factor, so the window's own measures (minimum size, snap distance, the room the
    // content takes) are this factor times what the content measures at 100 %.
    private double _zoom = 1;
    private FullscreenWatcher? _fullscreenWatcher;
    // True while the widget is hidden only because a full-screen app is in front. The window's own
    // shown/hidden state, the tray and the saved placement are not touched meanwhile.
    private bool _hiddenByFullscreen;
    private double _uncollapsedHeight;

    // The one place that carries the "is the height automatic" meaning: SizeToContent itself does not
    // stay on Height once a density has been resolved (see UpdateDensity()), since that would let WPF's
    // own layout pass silently overwrite a height this program had just computed. Set at every point
    // that switches SizeToContent between Height and Manual for that reason.
    private bool _heightIsAutomatic;

    // Set for the duration of UpdateDensity()'s own height assignment: setting Height there raises
    // SizeChanged, and MainWindow_SizeChanged() must not send that same height through UpdateDensity()
    // a second time.
    private bool _applyingDensityHeight;

    // A density pass is already waiting for the current layout pass to finish (see
    // ScrollContent_SizeChanged); further content size changes before it runs need no second one.
    private bool _densityUpdateQueued;

    // How many follow-up passes UpdateDensity asked for since the last ordinary request; one is the
    // limit, so a content height that never settles cannot loop.
    private int _densityFollowUps;

    // Only ShutdownFromTray (the tray menu's exit item, Tray.Exit) sets this - every other way to close the
    // window (Alt+F4, the taskbar, the title bar's own close button) hides into the tray instead,
    // so the process and its tray icon stay alive until the user really asks to quit.
    private bool _reallyClosing;

    /// <summary>Installs a known signed update right after the screen is unlocked, never while it is
    /// locked; a new lock or closing the app within the settle time cancels it.</summary>
    private readonly UnlockInstallTrigger _unlockInstall;

    // The work area the automatic height was last measured against. Only read while the height is
    // automatic; a hand-dragged height is the user's own business.
    private MonitorArea? _autoHeightArea;

    // Set for the duration of ApplyStoredSizeForCurrentLayout: tells ViewModel_HeightAutomaticChanged
    // that MainWindow itself is already applying the new layout's remembered size, so it must not
    // also capture the (still stale, pre-layout-switch) ActualHeight as if the user had just toggled
    // the checkbox by hand.
    private bool _restoringLayoutSize;

    // Created once SourceInitialized hands over a real HWND; the tray double click already reaches
    // ToggleVisibility without needing this, so a hidden widget is never unreachable even while the
    // hotkey itself is off or fails to register.
    private GlobalHotkey? _globalHotkey;

    public MainViewModel ViewModel { get; }

    /// <summary>The live window's own remembered width/height for whichever arrangement is showing
    /// right now, so no call site has to branch between <see cref="WindowSettings.Vertical"/> and
    /// <see cref="WindowSettings.Horizontal"/> itself.</summary>
    private LayoutSizes Current => ViewModel.IsHorizontal ? _settings.Window.Horizontal : _settings.Window.Vertical;

    public MainWindow() : this(new SettingsStore(), null) { }

    internal MainWindow(SettingsStore settingsStore) : this(settingsStore, null) { }

    /// <summary>
    /// <paramref name="settings"/> lets the caller pass its own already-loaded settings (App.xaml.cs
    /// does, right after applying language/theme from that same instance) so startup parses
    /// settings.json exactly once instead of twice from two separate, silently-diverging
    /// <see cref="AppSettings"/> instances. Null re-loads from <paramref name="settingsStore"/>, for
    /// the parameterless/designer constructors that have nothing already loaded. <paramref
    /// name="logService"/> is null in every test and design-time path, which keeps them silent.
    /// </summary>
    internal MainWindow(SettingsStore settingsStore, AppSettings? settings, LogService? logService = null, MainViewModel? viewModel = null)
    {
        InitializeComponent();
        if (logService is not null)
            MeasureFirstFrame(logService);
        _settingsStore = settingsStore;
        _settings = settings ?? _settingsStore.Load();
        WindowPlacementService.ForgetManualHeights(_settings.Window);
        ViewModel = viewModel ?? new MainViewModel(_settingsStore, _settings, logService);
        ViewModel.ShowNewerVersionWarning = _settingsStore.LastLoadWasFromNewerVersion;
        DataContext = ViewModel;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.HeightAutomaticChanged += ViewModel_HeightAutomaticChanged;
        ViewModel.WidthAutomaticChanged += (_, _) => ApplyContentSize();
        // A tile that shrinks while the height is automatic raises no size change on the scroll
        // content (it is stretched to the viewport), so the refit has to be asked for directly.
        ViewModel.TileLayoutChanged += (_, _) =>
        {
            UpdateDensity();
            QueueSettlePasses();
            QueueDensityUpdate();
        };
        // The visible tile count is the one density input ViewModel_PropertyChanged does not already
        // cover (Layout/HiddenCount/DensityMode do) - adding or removing an account changes Tiles
        // itself, not one of those properties, and the tick does not pick it up (see below), so the
        // density would otherwise stay stale until something else happened to touch it.
        ViewModel.Tiles.CollectionChanged += ViewModel_Tiles_CollectionChanged;
        // The day-grid tile's own show/hide never touches HiddenCount (see MainViewModel.RefreshHiddenCount)
        // - that badge and IsEmpty stay providers-only - so its visibility change needs this one direct
        // hook instead, the same pair of calls a provider's own toggle reaches through HiddenCount.
        ViewModel.DayGridTile.PropertyChanged += DayGridTile_PropertyChanged;
        ViewModel.Update.RequestExit = ShutdownFromTray;
        ViewModel.InstallUpdateRequested += async (_, _) => await UpdateDialogs.InstallAsync(this, ViewModel.Update);
        ViewModel.NetworkResumed += async () => await CheckForUpdateAsync();
        StartUpdateChecks();
        // Opens (or focuses) the statistics window on the clicked day - reuses the exact same window
        // TitleBarControl_StatsRequested already opens, never a second one of its own.
        ViewModel.DayGridDaySelected += (_, day) =>
        {
            TitleBarControl_StatsRequested(this, EventArgs.Empty);
            _statsWindow?.SelectDay(day);
        };

        WindowStartupLocation = WindowStartupLocation.Manual;
        _zoom = WindowZoom.Factor(_settings.ZoomPercent);
        ChromeBorder.LayoutTransform = ZoomTransform(_zoom);
        MinWidth = WindowPlacementService.MinWidthFor(_zoom);
        // XAML carries no fixed MinHeight (Collapse/Restore own it) - a window
        // that starts collapsed needs the floor at 0 from its very first layout pass, not just from
        // the next Collapse() call.
        MinHeight = WindowPlacementService.MinHeightFor(_settings.Window.Collapsed, _zoom);
        Topmost = WindowLayers.Normalize(_settings.WindowLayer) == WindowLayers.OnTop;

        SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged += SystemParameters_HighContrastChanged;
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
        _unlockInstall = new UnlockInstallTrigger(
            () => _reallyClosing ? Task.CompletedTask : UpdateDialogs.InstallOnUnlockAsync(this, ViewModel.Update),
            UnlockInstallTrigger.DefaultSettleTime);
        SystemEvents.SessionSwitch += SystemEvents_SessionSwitch;
        SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        SystemEvents.TimeChanged += SystemEvents_TimeChanged;
        NetworkChange.NetworkAvailabilityChanged += NetworkChange_NetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += NetworkChange_NetworkAddressChanged;
        _addressChangeTimer.Tick += AddressChangeTimer_Tick;

        ApplyRememberedPlacement();
        ApplyContentSize();

        SourceInitialized += MainWindow_SourceInitialized;
        Activated += (_, _) => SyncSnapHotkeys();
        Deactivated += (_, _) => SyncSnapHotkeys();
        IsVisibleChanged += (_, _) => SyncSnapHotkeys();
        Closing += MainWindow_Closing;
        // Windows asking the app to close - an update installing over the running copy asks through
        // the system's own restart manager, and a shutdown or sign-out asks the same way. The title
        // bar's close button answers that request with "no" and hides into the tray, which leaves an
        // installer nothing but terminating the process. This is therefore the one close route
        // besides the tray menu's own Exit that really ends it, with everything written first.
        if (Application.Current is { } application)
            application.SessionEnding += Application_SessionEnding;
        SizeChanged += MainWindow_SizeChanged;
        if (ContentScroll.Content is FrameworkElement scrollContent)
            scrollContent.SizeChanged += ScrollContent_SizeChanged;
        ThemeService.Applied += ThemeService_Applied;
        LocationChanged += MainWindow_LocationChanged;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        PreviewMouseWheel += OnZoomWheel;

        _tray = new TrayService(WindowLayers.Normalize(_settings.WindowLayer));
        _toasts = new ToastNotifier(new WinRtToastBackend(), line => (logService ?? LogService.Shared).LogInfo(line));
        // A click arrives on a platform thread; everything it triggers runs on the UI thread.
        _alerts = new AlertBundler(
            AlertBundleWindow, ShowAlert, AlertBundler.ScheduleOnDispatcher, line => (logService ?? LogService.Shared).LogError(line));
        _toasts.Activated += argument => Dispatcher.BeginInvoke(new Action(() => OnToastActivated(argument)));
        _tray.WidgetVisible = () => IsVisibleForTick() && !_hiddenByFullscreen;
        _tray.ShowHideRequested += (_, _) => ToggleVisibility();
        _tray.RefreshRequested += (_, _) => ViewModel.RefreshNow(userStarted: true);
        _tray.PauseRequested += (_, choice) => PauseFetching(choice);
        _tray.AlertPauseRequested += (_, choice) => PauseAlerts(choice);
        _tray.UpdateAlertPause(ViewModel.AlertsMutedUntil);
        _tray.SettingsRequested += (_, _) => TitleBarControl_SettingsRequested(this, EventArgs.Empty);
        _tray.StatsRequested += (_, _) => TitleBarControl_StatsRequested(this, EventArgs.Empty);
        ViewModel.TokenStatsRequested += (_, providerId) => OpenStats(providerId);
        ViewModel.ProviderSettingsRequested += (_, accountKey) => OpenSettings(accountKey);
        ViewModel.AskHideProvider = AskHideProvider;
        _tray.ResetPositionRequested += (_, _) => ResetPosition();
        _tray.ExitRequested += (_, _) => ShutdownFromTray();
        _tray.WindowLayerChanged += (_, layer) => ViewModel.WindowLayer = layer;
        ViewModel.WindowLayerChanged += (_, layer) =>
        {
            ApplyWindowLayer(layer);
            _tray.UpdateWindowLayer(layer);
            TitleBarControl.SetWindowLayer(layer);
        };
        TitleBarControl.SetWindowLayer(ViewModel.WindowLayer);
        ViewModel.NotificationRaised += ViewModel_NotificationRaised;
        ViewModel.ResetRaised += ViewModel_ResetRaised;
        ViewModel.UnusedQuotaRaised += ViewModel_UnusedQuotaRaised;
        ViewModel.WaitingAgentRaised += ViewModel_WaitingAgentRaised;
        ViewModel.UnusualUsageRaised += ViewModel_UnusualUsageRaised;
        ViewModel.ForecastRaised += ViewModel_ForecastRaised;
        ViewModel.LimitReachedRaised += ViewModel_LimitReachedRaised;
        ViewModel.SignInExpiredRaised += ViewModel_SignInExpiredRaised;
        ViewModel.LevelAnnounced += AnnounceToScreenReader;
        ViewModel.SnapshotApplied += UpdateTray;

        // Startup tiles here; an account added later is wired the moment it joins the collection
        // (ViewModel_Tiles_CollectionChanged), or its sign-in and sign-out buttons would do nothing.
        foreach (var tile in ViewModel.Tiles)
            WireSignIn(tile);

        if (_settings.Window.Collapsed)
            Collapse();

        UpdateDensity();
        ViewModel.SetPower(PowerStatus.Read());
        ViewModel.RefreshNow();
        UpdateTray();
        // The tick never calls UpdateDensity() - its own inputs (Layout/HiddenCount/DensityMode
        // via ViewModel_PropertyChanged, the tile count via the CollectionChanged subscription above,
        // and a live resize via MainWindow_SizeChanged) already call it directly, so a second's worth
        // of countdown ticks in between has nothing new to recompute.
        _tickTimer.Tick += (_, _) =>
        {
            ViewModel.Tick(DateTimeOffset.Now);
            UpdateTray();
            _tickTimer.Interval = ResolveTickInterval(IsAttendedForTick());
        };
        _tickTimer.Start();

        // History compaction/pruning runs here, off the UI thread, so the window can show first: in
        // MainViewModel's own constructor it would block cold start on a full read-rewrite of every
        // history file. Runs forever on the view model's own lifetime
        // token; Dispose() below is the only thing that ever stops it.
        _ = Task.Run(() => ViewModel.RunMaintenanceForeverAsync());

        // The handle otherwise only exists at the first Show(), which a tray start never reaches: the
        // hotkey, the full-screen watcher and the click-through style are set up when the handle appears.
        new WindowInteropHelper(this).EnsureHandle();
    }

    /// <summary>Raised from the snapshot tail, which always runs on the UI thread, the one
    /// <c>ShowBalloonTip</c> needs.</summary>
    private void ViewModel_NotificationRaised(ThresholdNotification notification) =>
        ShowUsageAlert(notification.ProviderId, notification.ProviderDisplayName, notification.Text(DateTimeOffset.Now));

    /// <summary>Alerts of one account that arrive together become one toast.</summary>
    private static readonly TimeSpan AlertBundleWindow = TimeSpan.FromSeconds(3);

    /// <summary>A usage alert: buttons to bring the widget forward and to stay quiet for the rest of the day.</summary>
    private void ShowUsageAlert(string providerId, string title, string text)
    {
        var loc = LocalizationService.Instance;
        _alerts.Add(new Alert(providerId, title, [text],
            [(loc["Toast.ShowWidget"], ToastXml.ShowArgument), (loc["Toast.MuteToday"], ToastXml.MuteArgument(providerId))]));
    }

    /// <summary>A bundled alert as a Windows toast; the tray balloon takes over for this and every later
    /// alert once toasts are unavailable.</summary>
    private void ShowAlert(Alert alert)
    {
        var text = string.Join('\n', alert.Lines);
        if (!_toasts.TryShow(alert.Title, text, alert.Buttons))
            _tray.ShowBalloon(text, alert.Title);
    }

    /// <summary>A toast click: the mute button only silences that account and leaves the widget alone;
    /// anything else brings it forward, and the sign-in button then starts that account's sign-in when
    /// its tile still exists and still offers one.</summary>
    private void OnToastActivated(string argument)
    {
        _ = ToastXml.TryParse(argument, out var kind, out var key);
        if (kind == ToastXml.MuteKind)
        {
            ViewModel.MuteAlertsForToday(key);
            return;
        }

        ShowAndActivate();
        if (kind != ToastXml.SignInKind)
            return;
        var tile = ViewModel.Tiles.FirstOrDefault(t => t.ProviderId == key);
        if (tile is { ShowSignIn: true } && tile.RunActionCommand.CanExecute(null))
            tile.RunActionCommand.Execute(null);
    }

    /// <summary>Same thread as <see cref="ViewModel_NotificationRaised"/>. The text names only the
    /// provider label, never an account email or key.</summary>
    private void ViewModel_SignInExpiredRaised(SignInExpiredNotification notification)
    {
        var loc = LocalizationService.Instance;
        var button = notification.CanSignInHere
            ? (loc["Toast.SignIn"], ToastXml.SignInArgument(notification.ProviderId))
            : (loc["Toast.ShowWidget"], ToastXml.ShowArgument);
        _alerts.Add(new Alert(notification.ProviderId, loc.Format("Toast.SignInNeeded.Title", notification.ProviderDisplayName),
            [loc["Toast.SignInNeeded.Body"]], [button]));
    }

    /// <summary>Same thread as <see cref="ViewModel_NotificationRaised"/>.</summary>
    private void ViewModel_ResetRaised(ResetNotification notification) =>
        ShowUsageAlert(notification.ProviderId, notification.ProviderDisplayName, notification.Text());

    /// <summary>Same thread as <see cref="ViewModel_NotificationRaised"/>.</summary>
    private void ViewModel_UnusedQuotaRaised(UnusedQuotaNotification notification) =>
        ShowUsageAlert(notification.ProviderId, notification.ProviderDisplayName, notification.Text(DateTimeOffset.Now));

    /// <summary>Same thread as <see cref="ViewModel_NotificationRaised"/>.</summary>
    private void ViewModel_WaitingAgentRaised(WaitingAgentNotification notification) =>
        ShowUsageAlert(notification.ProviderId, notification.ProviderName, notification.Text());

    /// <summary>Same thread as <see cref="ViewModel_NotificationRaised"/>.</summary>
    private void ViewModel_UnusualUsageRaised(UnusualUsageNotification notification) =>
        ShowUsageAlert(notification.ProviderId, notification.ProviderName, notification.Text());

    /// <summary>Same thread as <see cref="ViewModel_NotificationRaised"/>.</summary>
    private void ViewModel_ForecastRaised(ForecastNotification notification) =>
        ShowUsageAlert(notification.ProviderId, notification.ProviderDisplayName, notification.Text());

    /// <summary>Same thread as <see cref="ViewModel_NotificationRaised"/>.</summary>
    private void ViewModel_LimitReachedRaised(LimitReachedNotification notification) =>
        ShowUsageAlert(notification.ProviderId, notification.ProviderDisplayName, notification.Text(DateTimeOffset.Now));

    /// <summary>Tells a running screen reader that a window changed color level. Only while the
    /// window is on screen: a hidden or minimized widget has nobody looking at it, and the balloon
    /// alerts already cover that case.</summary>
    private void AnnounceToScreenReader(string text)
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
            return;

        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(this)
            ?? System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(this);
        peer?.RaiseNotificationEvent(
            System.Windows.Automation.AutomationNotificationKind.Other,
            System.Windows.Automation.AutomationNotificationProcessing.ImportantMostRecent,
            text, "AiUsage.Level");
    }

    /// <summary>Tray double-click / "Show/Hide" - also restores a
    /// minimized window, the usual Windows convention for a tray toggle.</summary>
    private void ToggleVisibility()
    {
        // Asking for the widget while it is stepping aside shows it, even over the full-screen app.
        if (_hiddenByFullscreen)
        {
            ShowAndActivate();
            return;
        }

        if (Visibility != Visibility.Visible || WindowState == WindowState.Minimized)
        {
            ShowAndActivate();
        }
        else
        {
            Hide();
            ViewModel.WindowVisible = false;
        }
    }

    /// <summary>Also the target of a second start's wake-up signal (<see cref="SingleInstanceService"/>),
    /// which always wants the window forward regardless of its current state. Once the widget has stayed
    /// visible for a moment, every source whose last read is older than its normal pace is read at once
    /// (<see cref="WidgetVisibilityService"/>), so the first numbers on screen are never minutes stale from
    /// the slower out-of-sight pace.</summary>
    public void ShowAndActivate() => ShowAndActivate(userInitiated: true);

    /// <summary>Shows the widget again. Only a direct user action (<paramref name="userInitiated"/>)
    /// asks for the foreground and restores a minimized window; an automatic show (a sign-in that
    /// finished by itself) un-hides it without activating, so a refused request can never light up
    /// the taskbar button.</summary>
    private void ShowAndActivate(bool userInitiated)
    {
        _showingAndActivating = true;
        try
        {
            if (userInitiated)
            {
                // A full-screen phase hid the real window behind WPF's back, so Show() below is a no-op
                // for it: bring the native window back first and let the full-screen end event pass.
                if (_hiddenByFullscreen && WindowChromeNative.SourceOf(this) is { } fullscreenSource)
                {
                    _hiddenByFullscreen = false;
                    NativeWindowStyle.ShowNativeNoActivate(fullscreenSource.Handle);
                    RepaintAfterNativeShow(fullscreenSource.Handle);
                }

                Show();
                WindowState = WindowState.Normal;
            }
            else
            {
                // A minimized widget stays as the user left it.
                if (WindowState == WindowState.Minimized)
                    return;

                // ShowActivated is only read by the Show() that makes the window visible.
                ShowActivated = false;
                try
                {
                    Show();
                }
                finally
                {
                    ShowActivated = true;
                }
            }
        }
        finally
        {
            _showingAndActivating = false;
        }
        // The tick handler only re-evaluates this on its own next tick - without setting it here too,
        // a window that was just hidden or minimized keeps the slow cadence for up to 29 more seconds.
        _tickTimer.Interval = ResolveTickInterval(windowVisible: true);
        // Activate once; a refused activation (Windows' own foreground-lock rule) is left exactly
        // where it is - see WindowActivation for why nothing here ever escalates a refusal.
        if (userInitiated)
            WindowActivation.TryActivate(Activate);
        else
        {
            WindowActivation.RecordAutomaticShow("MainWindow.ShowAndActivate (automatic)");
            WindowActivation.TryActivateAutomatic(Activate);
        }
        ViewModel.WindowVisible = true;
    }

    /// <summary>The tray menu's recovery entry for a window that ended up somewhere it should not have
    /// - genuinely off screen, or just lost track of by the user. Works regardless of why the window
    /// is wherever it is, so it never itself needs to detect the off-screen case.</summary>
    private void ResetPosition()
    {
        var (cursorX, cursorY) = NativeMonitors.CursorPositionInWorkAreaUnits();
        var monitors = _monitorAreas.Areas;
        var primary = WindowPlacementService.PrimaryOf(monitors);

        var resolved = WindowPlacementService.CenterOnCursorMonitor(
            cursorX, cursorY, Width, Math.Max(ActualHeight, MinHeight), monitors, primary);
        Left = resolved.Left;
        Top = resolved.Top;

        ShowAndActivate();
        SaveWindowSettings();
    }

    /// <summary>Mirrors the tile list into the tray icon's colour and tooltip - only
    /// tiles that are both visible and actually showing numbers contribute. A tick with nothing new
    /// to say (every provider's numbers still read the same as last time) touches neither the
    /// tooltip nor the icon: <see cref="TryComputeTraySummary"/> already carries the memo check, so
    /// there is no second comparison here.</summary>
    private void UpdateTray()
    {
        if (TryComputeTraySummary(ViewModel.Tiles, _trayTooltipMemo, out var tooltipText, out var highestLevel, out var highestPercent, out var dimmed, ViewModel.TrayProvider, ViewModel.EffectiveTrayWindow, ViewModel.PausedUntil))
        {
            _tray.UpdateTooltip(tooltipText);
            if (ViewModel.TrayProvider == MainViewModel.TrayProviderAppIcon)
                _tray.ShowAppIcon();
            else
                _tray.UpdateIcon(highestLevel, highestPercent, dimmed, NeedsTrayBadge(ViewModel.Tiles));
        }

        // The popup lists every reset time, which the cut-off tooltip text (and so its memo) does not
        // always show, so it is handed the lines on every tick; an open popup follows at once. It
        // follows the order on screen and leaves out the accounts switched off for it.
        _tray.UpdatePopup(BuildTrayLines(ViewModel.TrayPopupTiles));
        UpdateCollapsedTitle();
    }

    /// <summary>The title bar text: the most important value while the window is collapsed, else (and
    /// with no value) the product name. Only the bar's own text changes, never <see cref="Window.Title"/>
    /// (taskbar, Alt+Tab, screen readers), and only when the finished text differs from the shown one.</summary>
    private void UpdateCollapsedTitle()
    {
        var text = (_settings.Window.Collapsed ? ViewModel.CollapsedTitle(DateTimeOffset.Now) : null) ?? AppInfo.ProductName;
        if (TitleBarControl.TitleText != text)
            TitleBarControl.TitleText = text;
    }

    /// <summary>The real work behind <see cref="UpdateTray"/>, pulled out so it is unit-testable
    /// without a live window: builds the tooltip text once (shared by the memo comparison and <see
    /// cref="TrayService.UpdateTooltip"/>) and reports
    /// whether it actually changed since the last call - false means neither the tooltip nor the
    /// icon need touching, since both are derived from the very same tile data and the chosen tray
    /// provider. The tooltip always lists every tile; the icon shows <paramref name="trayProvider"/>'s
    /// tile alone when that one is visible with numbers, else the highest usage across all of them;
    /// of those rows only the <paramref name="trayWindow"/> kind while any exist, else all of them.
    /// <paramref name="dimmed"/> is true when the tile supplying the icon's number is not current
    /// (stale, or showing the last values after a failed read), so the icon can go grey.</summary>
    internal static bool TryComputeTraySummary(
        IEnumerable<ProviderTileViewModel> tiles, TrayTooltipMemo memo,
        out string tooltipText, out UsageLevel highestLevel, out int? highestPercent, out bool dimmed,
        string? trayProvider = null, string? trayWindow = null, DateTimeOffset? pausedUntil = null)
    {
        var lines = BuildTrayLines(tiles);
        tooltipText = TrayTooltipBuilder.Build(lines, pausedUntil is { } until ? TrayTooltipBuilder.PausedLine(until) : null);

        var pick = MainViewModel.PickTrayRows(tiles, trayProvider, trayWindow);
        trayWindow = pick.Window;
        var pinned = pick.Pinned;
        highestLevel = pick.HighestLevel;
        highestPercent = pick.HighestPercent;
        var topPercent = pick.HighestPercent;
        // The icon shows the highest number; it goes grey only when every row tied for it comes from old values.
        dimmed = pick.Top.Count > 0 && pick.Top.Where(r => StatusTextMap.UsagePercent(r.Row.UsedPercent) == topPercent).All(r => !IsCurrent(r.Tile));

        var badge = NeedsTrayBadge(tiles);

        // The icon's own number and colour are part of the key: the tooltip names only the
        // five-hour and weekly windows, so a change in any other window the icon shows (a Cursor
        // model row, a window picked by its label) left the icon at its old value.
        return memo.HasChanged(tooltipText + "\n" + trayProvider + "\n" + pinned?.ProviderId + "\n" + trayWindow
            + "\n" + highestLevel + "\n" + highestPercent + "\n" + dimmed + "\n" + badge);
    }

    /// <summary>True when the tray icon carries the attention dot: a shown tile needs a sign-in, or an
    /// agent waits for the person on it. A tile whose waiting mark is switched off, or whose wait was
    /// dismissed, adds none (<see cref="ProviderTileViewModel.IsWaitingForUser"/> already says so).</summary>
    internal static bool NeedsTrayBadge(IEnumerable<ProviderTileViewModel> tiles) =>
        tiles.Any(t => !t.IsHidden && (t.ShowSignIn || t.IsWaitingForUser));

    /// <summary>Pulled out of <see cref="TryComputeTraySummary"/> so it is unit-testable without a
    /// live window: a Stale tile still holds and shows its last real numbers (dimmed) on the main
    /// page, so it counts toward the tray tooltip and icon just like an Ok one - only a hidden tile,
    /// or one that has never shown any numbers at all, drops out. The exception is a tile that waits
    /// for a sign-in: it has a line saying so, because the tray icon's dot points at it.</summary>
    internal static IReadOnlyList<TrayTooltipBuilder.ProviderLine> BuildTrayLines(IEnumerable<ProviderTileViewModel> tiles) =>
        tiles.Where(t => !t.IsHidden && (t.HasNumbers || t.ShowSignIn))
            .Select(t => new TrayTooltipBuilder.ProviderLine(
                t.TrayName,
                t.Rows.FirstOrDefault(r => r.Kind == WindowKind.FiveHour)?.UsedPercent,
                t.Rows.FirstOrDefault(r => r.Kind == WindowKind.Weekly)?.UsedPercent,
                TrayNote(t),
                t.Rows.FirstOrDefault(r => r.Kind == WindowKind.FiveHour)?.ResetsAt,
                t.Rows.FirstOrDefault(r => r.Kind == WindowKind.Weekly)?.ResetsAt,
                t.ProviderId))
            .ToList();

    // Numbers from a stale read or kept after a failed one are old: the tray says so instead of
    // presenting them as current.
    private static bool IsCurrent(ProviderTileViewModel tile) => !(tile.IsStale || tile.IsShowingLastValues);

    // The old-values or sign-in note, then "waiting for you" while an agent waits (the dot on the icon).
    private static string? TrayNote(ProviderTileViewModel tile)
    {
        var loc = LocalizationService.Instance;
        var note = AgeNote(tile, loc) ?? (tile.ShowSignIn ? loc["Tray.Note.SignIn"] : null);
        if (!tile.IsWaitingForUser)
            return note;
        var waiting = loc["Tray.Waiting"];
        return note is null ? waiting : waiting + " " + note;
    }

    private static string? AgeNote(ProviderTileViewModel tile, LocalizationService loc)
    {
        if (IsCurrent(tile))
            return null;
        if (tile.SignInState == SignInState.SignedOut)
            return loc["Tray.Note.SignIn"];
        return tile.LastSuccessAt is { } at ? loc.Format("Tray.Note.AsOf", TrayTooltipBuilder.ShortTime(at)) : null;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Layout))
            ApplyStoredSizeForCurrentLayout();

        if (e.PropertyName is nameof(MainViewModel.Layout) or nameof(MainViewModel.HiddenCount))
            ApplyContentSize();

        if (e.PropertyName is nameof(MainViewModel.Layout) or nameof(MainViewModel.HiddenCount) or nameof(MainViewModel.DensityMode))
        {
            UpdateDensity();
            QueueSettlePasses();
        }

        if (e.PropertyName is nameof(MainViewModel.TrayProvider) or nameof(MainViewModel.TrayWindow))
            UpdateTray();

        if (e.PropertyName == nameof(MainViewModel.PausedUntil))
        {
            _tray.UpdatePause(ViewModel.PausedUntil);
            UpdateTray();
        }

        if (e.PropertyName == nameof(MainViewModel.AlertsMutedUntil))
            _tray.UpdateAlertPause(ViewModel.AlertsMutedUntil);
    }

    private void PauseFetching(PauseChoice choice)
    {
        switch (choice)
        {
            case PauseChoice.Hour:
                ViewModel.PauseForAnHour();
                break;
            case PauseChoice.Tomorrow:
                ViewModel.PauseUntilTomorrow();
                break;
            default:
                ViewModel.ResumeFetching();
                break;
        }
    }

    private void PauseAlerts(AlertPauseChoice choice)
    {
        switch (choice)
        {
            case AlertPauseChoice.Hour:
                ViewModel.PauseAlertsForAnHour();
                break;
            case AlertPauseChoice.Tomorrow:
                ViewModel.PauseAlertsUntilTomorrow();
                break;
            default:
                ViewModel.ResumeAlerts();
                break;
        }
    }

    /// <summary>Adding or removing an account changes <see cref="MainViewModel.Tiles"/> itself, not
    /// one of the properties <see cref="ViewModel_PropertyChanged"/> already watches - the density
    /// depends on the visible tile count, so this is the last of its inputs that still needs its own
    /// subscription.</summary>
    private void ViewModel_Tiles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateDensity();
        QueueSettlePasses();
        // A move hands the moved tile in NewItems too; it is wired already.
        if (e.Action == NotifyCollectionChangedAction.Move)
            return;
        foreach (var tile in e.NewItems?.OfType<ProviderTileViewModel>() ?? [])
            WireSignIn(tile);
    }

    /// <summary>Mirrors what a provider's own hide/show reaches through <see
    /// cref="MainViewModel.HiddenCount"/> (see <see cref="ViewModel_PropertyChanged"/>) - the window
    /// has to fit itself again either way, but the day-grid tile's own visibility never changes that
    /// providers-only count.</summary>
    private void DayGridTile_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DayGridTileViewModel.IsHidden))
            return;

        ApplyContentSize();
        UpdateDensity();
        QueueSettlePasses();
        QueueDensityUpdate();
    }

    private static bool IsWelcomeOpen() =>
        Application.Current?.Windows.OfType<WelcomeWindow>().Any(window => window.IsVisible) == true;

    /// <summary>Connects one tile's sign-in and sign-out requests to the app's own sign-in window
    /// and sign-out path; a tile without either has neither button (<see
    /// cref="ProviderTileViewModel.SupportsSignOut"/>).</summary>
    private void WireSignIn(ProviderTileViewModel tile)
    {
        // A tile that can skip its web session is wired even while the switch is on, so turning it off
        // again finds the sign-in already connected; the branch is chosen per click.
        if (!tile.SupportsSignOut && !tile.CanSkipWebSession)
            return;
        var accountKey = tile.ProviderId;

        // Every in-app sign-in goes through the app's own WebView2 sign-in window. The account
        // is reconnected only once that window reports a finished sign-in (CompleteSignIn):
        // reconnecting at the start let a local source fill the tile while the user was still
        // signing in. Copilot has no web session of its own (and a local-only account skips it):
        // "sign in" only ever resumes reading the sign-in the GitHub CLI already holds, offering the
        // CLI's own download page when it is missing. Never runs "gh auth login" itself.
        tile.ActionRequested += (_, _) =>
        {
            if (tile.SupportsInAppSignIn && !tile.LocalOnly)
            {
                WebSignInFlow.Open(this, ProviderRegistry.WebSessionFor(accountKey), signedIn =>
                {
                    ViewModel.CompleteSignIn(accountKey, signedIn);
                    // Signed in from the first-start welcome: the widget follows once that closes.
                    if (!IsWelcomeOpen())
                        ShowAndActivate(userInitiated: false);
                });
                return;
            }
            if (tile.LocalOnly || WebSignInFlow.OfferGitHubCliIfMissing(this, tile.RealProviderId))
                return;
            ViewModel.Reconnect(accountKey);
        };

        tile.SignOutRequested += async (_, _) => await ViewModel.SignOutFromUiAsync(accountKey);

        // The tile's own "sign in again" for an expired Claude Console sign-in (the API balance).
        tile.ConsoleSignInRequested += (_, _) =>
        {
            if (!tile.ShowConsoleRow)
                return;
            WebSignInFlow.Open(this, ProviderRegistry.ConsoleSessionFor(accountKey),
                _ => ViewModel.CompleteConsoleSignIn(accountKey));
        };
    }

    /// <summary>1 s keeps the countdowns and the tray tooltip current while the window is on screen;
    /// hidden or minimised, nothing on screen needs that cadence and 30 s is still fast enough for
    /// the tray tooltip and the threshold logic <see cref="MainViewModel.Tick"/> runs. Pulled out as
    /// a pure predicate so the switch is testable without a live window.</summary>
    internal static TimeSpan ResolveTickInterval(bool windowVisible) =>
        windowVisible ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30);

    /// <summary>Same condition <see cref="ToggleVisibility"/> already uses (inverted) to decide
    /// whether showing the window needs to restore it first.</summary>
    private bool IsVisibleForTick() => Visibility == Visibility.Visible && WindowState != WindowState.Minimized;

    /// <summary>On screen and not behind a locked session - nothing on screen needs the one-second
    /// cadence otherwise.</summary>
    private bool IsAttendedForTick() => MainViewModel.IsAttended(IsVisibleForTick(), ViewModel.SessionLocked);

    // The system raises both events on its own thread.
    private void SystemEvents_SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
                Dispatcher.BeginInvoke(() =>
                {
                    SetSessionLocked(true);
                    if (!_reallyClosing)
                        _unlockInstall.Locked();
                });
                break;
            case SessionSwitchReason.SessionUnlock:
                Dispatcher.BeginInvoke(async () =>
                {
                    SetSessionLocked(false);
                    if (!_reallyClosing)
                        await _unlockInstall.UnlockedAsync();
                });
                break;
        }
    }

    /// <summary>The clock or the time zone changed (travel, daylight saving, a manual change). The
    /// process caches the zone it started in, so every local day, hour and reset time would stay
    /// in the old one until a restart; the cache is dropped and what is on screen is drawn again.</summary>
    private void SystemEvents_TimeChanged(object? sender, EventArgs e)
    {
        TimeZoneInfo.ClearCachedData();
        Dispatcher.BeginInvoke(() =>
        {
            if (_reallyClosing)
                return;
            ViewModel.RefreshHistoryForAllTiles();
            ViewModel.Tick(DateTimeOffset.Now);
        });
    }

    private void SystemEvents_PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        // Only a trigger: nothing runs while the machine sleeps, so there is no state to keep.
        if (e.Mode == PowerModes.Resume)
            Dispatcher.BeginInvoke(() =>
            {
                ViewModel.SetPower(PowerStatus.Read());
                CatchUpIfAttended();
            });
        // Plugged in or unplugged, energy saver switched: the scheduler re-reads what it may fetch.
        else if (e.Mode == PowerModes.StatusChange)
            Dispatcher.BeginInvoke(() => ViewModel.SetPower(PowerStatus.Read()));
    }

    /// <summary>Raised on a pool thread. A wake from sleep triggers one due-check before the network is
    /// up, which leaves every web tile failed and backed off; once a connection is reported, those
    /// providers are read again after a short settle time (the adapter reports before DNS answers).</summary>
    private async void NetworkChange_NetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable)
            return;

        await Task.Delay(NetworkSettleTime);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_reallyClosing)
                ViewModel.RefreshNetworkFailed();
        });
    }

    private static readonly TimeSpan NetworkSettleTime = TimeSpan.FromSeconds(3);

    // One timer, restarted by every address event: a wake from sleep reports several in a row.
    private readonly DispatcherTimer _addressChangeTimer = new(DispatcherPriority.Background) { Interval = NetworkSettleTime };

    /// <summary>Raised on a pool thread. An adapter that stays up across sleep (a virtual switch, a VPN
    /// adapter) never flips availability, but its addresses still change when the real connection
    /// returns: after the burst of events settles, the failed providers are read again the same way.</summary>
    private void NetworkChange_NetworkAddressChanged(object? sender, EventArgs e) =>
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_reallyClosing)
                return;
            _addressChangeTimer.Stop();
            _addressChangeTimer.Start();
        });

    private void AddressChangeTimer_Tick(object? sender, EventArgs e)
    {
        _addressChangeTimer.Stop();
        if (!_reallyClosing && NetworkStatus.HasInternet())
            ViewModel.RefreshNetworkFailed();
    }

    /// <summary>Records the lock state. When the widget becomes watchable again it gets the normal
    /// cadence back and a due-check right away.</summary>
    private void SetSessionLocked(bool locked)
    {
        var wasAttended = IsAttendedForTick();
        ViewModel.SessionLocked = locked;
        _tickTimer.Interval = ResolveTickInterval(IsAttendedForTick());
        if (!wasAttended)
            CatchUpIfAttended();
    }

    /// <summary>The ordinary due-check, not a forced refresh: a provider whose time came up while the
    /// machine was away fetches on its own, and every provider's own minimum interval still holds.</summary>
    private void CatchUpIfAttended()
    {
        if (!IsAttendedForTick())
            return;

        _tickTimer.Interval = ResolveTickInterval(true);
        ViewModel.Tick(DateTimeOffset.Now);
    }

    /// <summary>Restores the size (and automatic/manual flag) that the layout being switched TO had
    /// last time, before <see cref="ApplyContentSize"/> runs for it - otherwise a row of tiles and a
    /// column of tiles would keep fighting over the other arrangement's leftover width.</summary>
    private void ApplyStoredSizeForCurrentLayout()
    {
        _restoringLayoutSize = true;
        try
        {
            var sizes = Current;
            _heightIsAutomatic = sizes.Height is null;

            if (_settings.Window.Collapsed)
            {
                // The collapsed window stays a bare title bar; Restore() applies this height on Expand.
                _uncollapsedHeight = sizes.Height ?? 0;
            }
            else if (sizes.Height is { } height)
            {
                SizeToContent = SizeToContent.Manual;
                Height = height;
            }
            else
            {
                SizeToContent = SizeToContent.Height;
            }

            if (sizes.WidthIsManual)
                Width = sizes.Width;

            ViewModel.HeightAutomatic = sizes.Height is null;
            ViewModel.WidthAutomatic = !sizes.WidthIsManual;
        }
        finally
        {
            _restoringLayoutSize = false;
        }
    }

    /// <summary>
    /// Gives the window exactly the width its visible tiles need - one tile wide when they are
    /// stacked, the whole row wide when they stand side by side - unless the user has dragged the
    /// width themselves, which always wins until they switch automatic width back on. The height
    /// keeps following the content through SizeToContent, so this only ever touches the width.
    /// </summary>
    private void ApplyContentSize()
    {
        if (Current.WidthIsManual || _settings.Window.Collapsed)
        {
            UpdateTileColumns();
            return;
        }

        var current = CurrentArea();
        var visibleCount = VisibleRows().Count;

        Width = WindowPlacementService.ResolveContentWidth(visibleCount, ViewModel.IsHorizontal, current.Width, _zoom);

        var placed = WindowPlacementService.ResolvePosition(
            new WindowRect(Left, Top, Width, Math.Max(ActualHeight, MinHeight)), _monitorAreas.Areas, current);
        Left = placed.Left;
        Top = placed.Top;
        UpdateTileColumns();
    }

    /// <summary>Side by side, the row wraps once its tiles no longer fit the window (a dragged
    /// narrower width too) or the monitor's work area; the height follows the extra lines.</summary>
    private void UpdateTileColumns()
    {
        if (!ViewModel.IsHorizontal)
            return;
        var width = double.IsNaN(Width) ? ActualWidth : Width;
        var available = Math.Min(width, CurrentArea().Width - WindowPlacementService.EdgeMargin);
        ViewModel.TileColumns = WindowPlacementService.ResolveTileColumns(VisibleRows().Count, available, _zoom);
    }

    private void ViewModel_HeightAutomaticChanged(object? sender, bool automatic)
    {
        // ApplyStoredSizeForCurrentLayout already applied the new layout's own remembered height (or
        // lack of one) - this handler's job here is only for a real checkbox toggle by the user.
        if (_restoringLayoutSize)
            return;

        _heightIsAutomatic = automatic;
        if (automatic)
        {
            SizeToContent = SizeToContent.Height;
        }
        else
        {
            Current.Height = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            Height = ActualHeight;
        }
        UpdateDensity();
        // The toggle arrives from the open title bar popup, before the window's own layout pass has
        // caught up with the new SizeToContent: the synchronous pass above can measure the old
        // height, so one more pass after layout settles it.
        if (automatic)
            QueueDensityUpdate();
        SaveWindowSettings();
    }

    /// <summary>
    /// Picks the tile density for the current window mode from the tiles' real measured height per
    /// stage, never a fixed per-tile estimate (a tile with an error, a details disclosure or an extra
    /// row is taller than any model assumes). Automatic height: the largest stage that fits the
    /// work area, and the window takes exactly that content's height. Manual height (the resize
    /// thumbs): the largest stage that fits the height the user dragged. A hand-chosen stage wins in
    /// both.
    /// </summary>
    private void UpdateDensity()
    {
        if (_settings.Window.Collapsed)
            return;

        var visibleTiles = VisibleRows();
        var manualOverride = ManualDensityOverride();

        var measured = new Dictionary<TileDensity, double>();
        double ContentHeight(TileDensity stage)
        {
            if (!measured.TryGetValue(stage, out var height))
            {
                height = MeasureContentAt(stage, visibleTiles);
                measured[stage] = height;
            }
            return height;
        }

        TileDensity density;
        _applyingDensityHeight = true;
        try
        {
            if (_heightIsAutomatic)
            {
                var current = CurrentArea();

                // One concrete height, assigned with SizeToContent on Manual so WPF's own layout pass
                // never overwrites it again: the ScrollViewer's own desired height is not trustworthy
                // while its content is changing stage, the measurement above is.
                var resolved = WindowPlacementService.ResolveMeasuredDensityHeight(
                    ContentHeight, NonContentHeight(), manualOverride, current.Height, _zoom);
                density = resolved.Density;
                SizeToContent = SizeToContent.Manual;
                Height = resolved.Height;

                // Content taller than the whole work area scrolls instead of running off screen, and
                // a window that grew past the bottom of the work area slides up. The SizeChanged this
                // assignment raises skips its own FitVertically (see _applyingDensityHeight), so it
                // happens here.
                MaxHeight = current.Height;
                Top = WindowPlacementService.FitVertically(Top, resolved.Height, current).Top;
                _autoHeightArea = current;
            }
            else
            {
                density = TileDensitySelector.SelectFitting(ContentHeight, ContentScroll.ActualHeight * _zoom, manualOverride, _zoom);
            }
            ContentScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        finally
        {
            _applyingDensityHeight = false;
        }

        foreach (var tile in visibleTiles)
            tile.Density = EffectiveDensity(tile, density);

        // A tile that only just got its real size (the day grid right after it is shown) makes the
        // height measured above stale; one more pass settles it.
        if (measured.TryGetValue(density, out var usedHeight))
        {
            double settledHeight;
            _applyingDensityHeight = true;
            try
            {
                settledHeight = MeasureContentAt(density, visibleTiles);
            }
            finally
            {
                _applyingDensityHeight = false;
            }

            if (Math.Abs(settledHeight - usedHeight) > 1 && _densityFollowUps < 1)
            {
                _densityFollowUps++;
                QueueDensityUpdate(followUp: true);
            }
        }
    }

    private TileDensity? ManualDensityOverride() =>
        Enum.TryParse<TileDensity>(_settings.TileDensity, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;

    /// <summary>Every row the widget actually shows, provider tiles and the one day-grid tile alike,
    /// in <see cref="MainViewModel.DisplayRows"/>'s own order - the shared source every width/height/
    /// density calculation below reads instead of <see cref="MainViewModel.Tiles"/> alone, so the
    /// day-grid tile's own size counts toward the window fitting itself exactly as a provider's does.</summary>
    private List<ITileRow> VisibleRows() =>
        ViewModel.DisplayRows.Cast<ITileRow>().Where(row => !row.IsHidden).ToList();

    /// <summary>The density a row really gets when the window-wide stage is <paramref name="stage"/>:
    /// its own pin when the tile menu set one, else the stage. A pin never changes the stage itself,
    /// so the stage selection measures pinned tiles at their pin and the window height counts them.</summary>
    internal static TileDensity EffectiveDensity(ITileRow tile, TileDensity stage) =>
        Enum.TryParse<TileDensity>(tile.DensityPin, out var pinned) && Enum.IsDefined(pinned) ? pinned : stage;

    /// <summary>The tile list's natural height with every visible tile at <paramref name="stage"/>
    /// (a pinned tile at its pin). Leaves the tiles at that stage; the caller sets the stage it
    /// actually wants afterwards.</summary>
    private double MeasureContentAt(TileDensity stage, IReadOnlyList<ITileRow> visibleTiles)
    {
        foreach (var tile in visibleTiles)
            tile.Density = EffectiveDensity(tile, stage);
        // A stage switch only invalidates the elements deep inside each tile; the tile list itself
        // still counts as measured and would hand back its old size. The layout pass settles those
        // first, so the measurement below sees the new stage.
        ContentScroll.UpdateLayout();
        return MeasureContentDesiredHeight();
    }

    /// <summary>How tall the tile list can get: at the hand-chosen stage as it stands, and on
    /// automatic at the largest stage, since dragging the window taller is exactly how the tiles get
    /// back to it. Every tile keeps the stage it had.</summary>
    private double MeasureTallestContentHeight()
    {
        if (ManualDensityOverride() is not null)
            return MeasureContentDesiredHeight();

        var visibleTiles = VisibleRows();
        var stages = visibleTiles.Select(t => t.Density).ToList();
        _applyingDensityHeight = true;
        try
        {
            return MeasureContentAt(TileDensity.Full, visibleTiles);
        }
        finally
        {
            for (var i = 0; i < visibleTiles.Count; i++)
                visibleTiles[i].Density = stages[i];
            _applyingDensityHeight = false;
        }
    }

    /// <summary>A tile grows or shrinks on its own when its content changes (a first answer, a
    /// sign-in hint, an error text), and the first layout is the first moment the tiles have a real
    /// width to wrap their text against. Either way the density and the automatic height were
    /// resolved against a content height that no longer holds, so they are resolved again - once,
    /// after the layout pass that caused it, never from inside it.</summary>
    private void ScrollContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // The stage-by-stage measurement inside UpdateDensity resizes the content on purpose.
        if (!e.HeightChanged || _applyingDensityHeight)
            return;

        QueueDensityUpdate();
    }

    /// <summary>A theme swap can change the title bar's height without touching the tile list's, so
    /// the content-size hook above never fires for it; the window still has to fit again.</summary>
    private void ThemeService_Applied(object? sender, EventArgs e) => QueueDensityUpdate();

    // How many passes a row change gets between its own synchronous pass and the first rendered frame.
    private const int SettlePassCount = 3;

    private int _settlePassesLeft;
    private bool _settlePassQueued;

    /// <summary>
    /// A row shown or hidden (or a tile shown, hidden, added) is fitted once synchronously, but the
    /// rows it just created have no bound content yet: their bindings activate at data-bind priority,
    /// one nesting level per round, and the first measurement therefore sees them empty. Left alone, the
    /// frame in between would be drawn with the old window height and a scroll bar eating the content's
    /// right edge, until the loaded-priority pass noticed the content grew. Data-bind ranks above the
    /// render pass and queues behind the bindings already waiting, so these passes run after each
    /// round of bindings and still before anything is drawn: the window changes size in one step.
    /// </summary>
    private void QueueSettlePasses()
    {
        _settlePassesLeft = SettlePassCount;
        if (_settlePassQueued)
            return;

        _settlePassQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, RunSettlePass);
    }

    private void RunSettlePass()
    {
        _settlePassQueued = false;
        if (_settlePassesLeft <= 0 || _reallyClosing)
            return;

        _settlePassesLeft--;
        UpdateDensity();
        if (_settlePassesLeft > 0)
        {
            _settlePassQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, RunSettlePass);
        }
    }

    private void QueueDensityUpdate(bool followUp = false)
    {
        if (!followUp)
            _densityFollowUps = 0;

        if (_densityUpdateQueued)
            return;

        _densityUpdateQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _densityUpdateQueued = false;
            UpdateDensity();
        });
    }

    /// <summary>Everything around the tile list (title bar, chrome, shadow margin, any banner): the
    /// window's height minus the scroll viewer's, once both have been laid out; the fixed title bar
    /// plus chrome before that.</summary>
    private double NonContentHeight() =>
        ActualHeight > 0 && ContentScroll.ActualHeight > 0
            ? ActualHeight - ContentScroll.ActualHeight * _zoom
            : WindowPlacementService.ChromeHeightFor(_zoom);

    // Sizing to content happens after the density decision, so this is the only place that knows the
    // height the window actually took. A window that grew past the bottom of the work area slides up.
    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // While collapsed, the content is hidden and its ActualHeight is not the real content
        // height - computing a density from it here would leave a stale density in force until
        // Restore() runs. UpdateDensity() already re-checks this same flag, but the early return
        // also skips the FitVertically adjustment below, which has nothing meaningful to do while
        // the window sits collapsed at title-bar height.
        // While UpdateDensity() is assigning the height it just resolved, the SizeChanged that
        // assignment itself raises must not send the same height through UpdateDensity() a second time.
        if (_settings.Window.Collapsed || _applyingDensityHeight)
            return;

        if (e.WidthChanged)
            UpdateTileColumns();

        if (_resizeDragActive)
            QueueDensityUpdate();
        else
            UpdateDensity();

        if (!_heightIsAutomatic || _autoHeightArea is not { } area)
            return;

        var (top, maxHeight) = WindowPlacementService.FitVertically(Top, ActualHeight, area);
        Top = top;
        MaxHeight = maxHeight;
    }

    private void ApplyRememberedPlacement()
    {
        var monitors = _monitorAreas.Areas;
        var primary = monitors.FirstOrDefault(m => m.DeviceName == _settings.Window.MonitorDeviceName, WindowPlacementService.PrimaryOf(monitors));
        var desired = new WindowRect(_settings.Window.Left, _settings.Window.Top, Current.Width, Current.Height ?? MinHeight);

        var resolved = WindowPlacementService.ResolvePosition(desired, monitors, primary);
        Left = resolved.Left;
        Top = resolved.Top;
        Width = resolved.Width;

        // A remembered rectangle that no longer sits on any monitor (a screen unplugged, the
        // displays rearranged) has just been replaced by a resolved one. Writing that straight back
        // keeps the stored position the one the window actually has, so the next start opens where
        // this one stands instead of resolving the same dead rectangle all over again.
        if (resolved.Left != desired.Left || resolved.Top != desired.Top)
            SaveWindowSettings();

        _heightIsAutomatic = Current.Height is null;
        if (Current.Height is { } manualHeight)
        {
            var workAreaHeight = monitors.FirstOrDefault(m => Contains(m, resolved), primary).Height;
            SizeToContent = SizeToContent.Manual;
            Height = WindowPlacementService.ResolveManualHeight(manualHeight, workAreaHeight);
        }
        else
        {
            SizeToContent = SizeToContent.Height;
        }
    }

    private static bool Contains(MonitorArea monitor, WindowRect rect) =>
        rect.Left >= monitor.Left && rect.Left < monitor.Right && rect.Top >= monitor.Top && rect.Top < monitor.Bottom;

    /// <summary>The monitor the window currently sits on, from the cached enumeration - shared by every
    /// call site, so none re-enumerates the native monitor list on its own.</summary>
    private MonitorArea CurrentArea() => PickArea(
        _monitorAreas.Areas,
        NativeMonitors.DeviceNameOfWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle),
        new WindowRect(Left, Top, Width, Math.Max(ActualHeight, MinHeight)));

    /// <summary>The monitor Windows names for the window wins; the position only decides when no
    /// name is known yet (no handle) or the name is missing from the cached list. With mixed scaling
    /// the per-monitor areas overlap, and the first area containing the position could be the wrong
    /// monitor.</summary>
    internal static MonitorArea PickArea(IReadOnlyList<MonitorArea> monitors, string? deviceName, WindowRect rect)
    {
        if (deviceName is not null)
        {
            foreach (var monitor in monitors)
            {
                if (monitor.DeviceName == deviceName)
                    return monitor;
            }
        }

        return monitors.FirstOrDefault(m => Contains(m, rect), WindowPlacementService.PrimaryOf(monitors));
    }

    private void SystemParameters_HighContrastChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast))
            return;

        ThemeService.Apply(ThemeService.ParseTheme(_settings.Theme));
        // A translucent window is exactly wrong once the user is relying on system colours for
        // readability - forced fully opaque while high contrast is on, restored the instant it is not.
        WindowOpacity.ApplyToAllOpenWindows(SystemParameters.HighContrast ? 100 : ClickThroughPolicy.OpacityFor(ViewModel.WindowLayer));
    }

    /// <summary>Windows raises "General" for a light/dark theme switch (there is no more specific
    /// category for it) - only relevant while the app itself is set to follow Windows
    /// (<see cref="AppTheme.System"/>), otherwise Windows switching its own theme changes nothing here.</summary>
    private void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // Raised on the system's event thread; the theme resources belong to the UI thread.
        if (e.Category == UserPreferenceCategory.General)
            Dispatcher.BeginInvoke(() =>
            {
                if (ThemeService.ParseTheme(_settings.Theme) == AppTheme.System)
                    ThemeService.Apply(AppTheme.System);
            });
    }

    /// <summary>One log line per run: how long the first show took, from the moment the window was
    /// asked to appear (at start, or the first tray click after a <c>--tray</c> start).</summary>
    private void MeasureFirstFrame(LogService logService)
    {
        long shown = 0;
        void OnVisible(object? sender, DependencyPropertyChangedEventArgs e)
        {
            if (!IsVisible)
                return;
            IsVisibleChanged -= OnVisible;
            shown = Stopwatch.GetTimestamp();
        }
        void OnRendered(object? sender, EventArgs e)
        {
            ContentRendered -= OnRendered;
            using var self = Process.GetCurrentProcess();
            var sinceStart = DateTime.Now - self.StartTime;
            logService.LogInfo($"Widget: first frame {Stopwatch.GetElapsedTime(shown).TotalMilliseconds:0} ms after show, {sinceStart.TotalMilliseconds:0} ms after start.");
        }
        IsVisibleChanged += OnVisible;
        ContentRendered += OnRendered;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _monitorAreas.Refresh();
        var hwndSource = WindowChromeNative.SourceOf(this)!;
        hwndSource.AddHook(WndProc);

        WindowChromeNative.Bootstrap(this, followsOpacity: true);
        SchedulePreparedStatsWindow();

        // The extended window style of the overlay only exists on the real HWND SourceInitialized just
        // handed over - a fresh window otherwise starts fully clickable even when the setting says
        // otherwise.
        ApplyWindowLayer(ViewModel.WindowLayer);

        _fullscreenWatcher = new FullscreenWatcher(hwndSource.Handle);
        _fullscreenWatcher.FullscreenChanged += FullscreenWatcher_FullscreenChanged;
        StartVisibilityWatch(hwndSource.Handle);
        ApplyHideOnFullscreen();

        _globalHotkey = new GlobalHotkey(hwndSource.Handle);
        ApplyHotkeySettings();
        ViewModel.HotkeySettingsChanged += (_, _) => ApplyHotkeySettings();

        // Fixed, never user-configurable, and never colliding with the one hotkey above. They are
        // system-wide while registered, so they only exist while the widget is the window in front.
        SyncSnapHotkeys();
    }

    /// <summary>The snap shortcuts are wanted only while the widget is both visible and the active
    /// window; in any other state another program gets those keys.</summary>
    internal static bool SnapHotkeysWanted(bool isActive, bool isVisible) => isActive && isVisible;

    private void SyncSnapHotkeys() => _globalHotkey?.SetSnapHotkeysActive(SnapHotkeysWanted(IsActive, IsVisible));

    /// <summary>(Re-)applies the hotkey to the live OS registration from whatever
    /// <see cref="MainViewModel.HotkeyEnabled"/>/<see cref="MainViewModel.HotkeyText"/> say right now
    /// - called once at startup and again every time either changes. Failing to register (another
    /// program already owns the combination) is reported back through <see
    /// cref="MainViewModel.HotkeyTaken"/> rather than thrown; the feature simply stays inactive.</summary>
    private void ApplyHotkeySettings()
    {
        if (_globalHotkey is null)
            return;

        _globalHotkey.Unregister();

        if (ViewModel.HotkeyEnabled && GlobalHotkey.TryParse(ViewModel.HotkeyText, out var modifiers, out var key))
        {
            var registered = _globalHotkey.Register(modifiers, key);
            ViewModel.HotkeyTaken = !registered;
            _tray.UpdateHotkeyShortcut(registered ? ViewModel.HotkeyText : null);
        }
        else
        {
            ViewModel.HotkeyTaken = false;
            _tray.UpdateHotkeyShortcut(null);
        }
    }

    /// <summary>The shortest gap between two zoom steps from the wheel: a touchpad sends a burst of
    /// small wheel events for one swipe, which must count as one step.</summary>
    private static readonly TimeSpan ZoomWheelGap = TimeSpan.FromMilliseconds(150);

    private long _lastZoomWheelTick = long.MinValue / 2;

    /// <summary>Which way a wheel event zooms: +1 larger, -1 smaller, 0 not at all. Only with Ctrl as the
    /// one modifier held, so Ctrl+Shift or Alt combinations stay free for other uses.</summary>
    internal static int ZoomWheelDirection(ModifierKeys modifiers, int delta) =>
        modifiers == ModifierKeys.Control ? Math.Sign(delta) : 0;

    private void OnZoomWheel(object sender, MouseWheelEventArgs e)
    {
        var direction = ZoomWheelDirection(Keyboard.Modifiers, e.Delta);
        if (direction == 0)
            return;

        // Handled either way: the tiles must not scroll while Ctrl is held for zooming.
        e.Handled = true;
        var now = Environment.TickCount64;
        if (now - _lastZoomWheelTick < ZoomWheelGap.TotalMilliseconds)
            return;
        _lastZoomWheelTick = now;
        StepZoom(direction);
    }

    /// <summary>Moves the zoom one offered step. An open settings window takes it through its own view
    /// model, so its combo box follows and the change is saved there; else it is stored here.</summary>
    private void StepZoom(int direction)
    {
        var next = WindowZoom.Step(_settings.ZoomPercent, direction);
        if (next == WindowZoom.Normalize(_settings.ZoomPercent))
            return;

        if (_settingsViewModel is { } open)
        {
            open.ZoomPercent = next; // saves, and its change handler calls ApplyZoom
            return;
        }

        _settings.ZoomPercent = next;
        _settingsStore.RequestSave(_settings);
        ApplyZoom();
    }

    private static System.Windows.Media.Transform ZoomTransform(double zoom) =>
        zoom == 1 ? System.Windows.Media.Transform.Identity : new System.Windows.Media.ScaleTransform(zoom, zoom);

    /// <summary>Takes a changed zoom setting: redraws the chrome at the new factor, resizes the window and
    /// its remembered sizes by the same ratio, and keeps it inside the work area. Position is kept, so
    /// the window grows from its top left corner.</summary>
    private void ApplyZoom()
    {
        var zoom = WindowZoom.Factor(_settings.ZoomPercent);
        if (zoom == _zoom)
            return;

        var ratio = zoom / _zoom;
        _zoom = zoom;
        ChromeBorder.LayoutTransform = ZoomTransform(zoom);
        MinWidth = WindowPlacementService.MinWidthFor(zoom);
        MinHeight = WindowPlacementService.MinHeightFor(_settings.Window.Collapsed, zoom);
        WindowPlacementService.ScaleRememberedSizes(_settings.Window, ratio);

        var area = CurrentArea();
        // On automatic height the next density pass resolves the height from the content at the new factor.
        if (!_heightIsAutomatic)
        {
            Height = Math.Clamp(Height * ratio, MinHeight, Math.Max(MinHeight, area.Height));
            Current.Height = Height;
        }

        if (Current.WidthIsManual)
            Width = Math.Clamp(Width * ratio, MinWidth, Math.Max(MinWidth, area.Width));
        else
            ApplyContentSize();

        QueueDensityUpdate();
        // Once layout has settled, so the window's real size is known before it is pulled back in.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ReplaceOnScreen());
        SaveWindowSettings();
    }

    /// <summary>Starts or stops watching for full-screen applications from the setting; stopping brings
    /// back a widget that was stepping aside.</summary>
    private void ApplyHideOnFullscreen()
    {
        if (_fullscreenWatcher is not null)
            _fullscreenWatcher.Enabled = _settings.HideOnFullscreen;
    }

    /// <summary>A full-screen app came or went: the widget steps aside only if it is on screen, and
    /// comes back only if it was this that hid it.</summary>
    private void FullscreenWatcher_FullscreenChanged(object? sender, bool fullscreen)
    {
        if (WindowChromeNative.SourceOf(this) is not { } hwndSource)
            return;

        if (fullscreen)
        {
            if (_hiddenByFullscreen || Visibility != Visibility.Visible || WindowState == WindowState.Minimized)
                return;
            _hiddenByFullscreen = true;
            NativeWindowStyle.HideNative(hwndSource.Handle);
            return;
        }

        if (!_hiddenByFullscreen)
            return;
        _hiddenByFullscreen = false;
        WindowActivation.RecordAutomaticShow("MainWindow fullscreen return");
        NativeWindowStyle.ShowNativeNoActivate(hwndSource.Handle);
        RepaintAfterNativeShow(hwndSource.Handle);
    }

    /// <summary>The window was hidden and shown again behind WPF's back. A full-screen phase such as a
    /// system prompt on the secure desktop can drop the render device meanwhile, and WPF then redraws
    /// only what changes afterwards, leaving the rest of a layered window see-through. So the whole
    /// surface is drawn again now, and once more after the next frame.</summary>
    private void RepaintAfterNativeShow(IntPtr hwnd)
    {
        void Repaint()
        {
            InvalidateVisual();
            ChromeBorder.InvalidateVisual();
            WindowOpacity.Redraw(hwnd);
        }

        Repaint();
        MicaBackdrop.Reevaluate();
        Dispatcher.BeginInvoke(DispatcherPriority.Render, Repaint);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, Repaint);
    }

    /// <summary>Puts the real window on the chosen level: an ordinary window, above everything, or the
    /// overlay (above everything, slightly transparent, ignoring the mouse).</summary>
    private void ApplyWindowLayer(string layer)
    {
        Topmost = layer != WindowLayers.Normal;
        ApplyOverlay(layer == WindowLayers.Overlay);
        ApplyTaskbarButton();
    }

    /// <summary>Whether the taskbar button shows now: the setting and the window level decide.</summary>
    private bool TaskbarButtonVisible =>
        TaskbarButtonPolicy.IsVisible(_settings.TaskbarButton, ViewModel.WindowLayer);

    /// <summary>Puts the taskbar button on the rule of the setting. Runs with every window level change
    /// and every change of the setting, and once at start before the window first shows. It changes
    /// the style of the existing native window instead of <see cref="Window.ShowInTaskbar"/>, which would
    /// have WPF build a new one: the message hook, the global hotkey and the backdrop stay on it.</summary>
    private void ApplyTaskbarButton()
    {
        if (WindowChromeNative.SourceOf(this) is not { } hwndSource)
            return;

        var onScreen = IsVisible && WindowState != WindowState.Minimized && !_hiddenByFullscreen;
        if (NativeWindowStyle.SetTaskbarButton(hwndSource.Handle, TaskbarButtonVisible, onScreen) && onScreen)
            RepaintAfterNativeShow(hwndSource.Handle);

        // A minimized tool window without a button cannot be found again: it goes to the tray.
        if (!TaskbarButtonVisible && IsVisible && WindowState == WindowState.Minimized)
            HideToTray();
    }

    /// <summary>Applies the overlay both ways: the extended window style that lets clicks through, and
    /// the transparency that goes with it. Runs every time the window level changes, so the live window
    /// is never out of sync with the setting.</summary>
    private void ApplyOverlay(bool overlay)
    {
        // Resolve first, so the window changes once: the final opacity is current before the one
        // style write that sets click-through and layering. Mica steps aside before a window turns
        // translucent and comes back only once it is no longer layered.
        var resolvedOpacity = ClickThroughPolicy.OpacityFor(overlay ? WindowLayers.Overlay : WindowLayers.Normal);
        var opacityChanged = resolvedOpacity != WindowOpacity.CurrentPercent;
        if (opacityChanged)
        {
            WindowOpacity.SetCurrentPercent(resolvedOpacity);
            if (resolvedOpacity < 100)
                MicaBackdrop.Reevaluate();
        }

        if (WindowChromeNative.SourceOf(this) is { } hwndSource)
            NativeWindowStyle.SetClickThrough(hwndSource.Handle, overlay);

        if (opacityChanged && resolvedOpacity >= 100)
            MicaBackdrop.Reevaluate();

        // The one-shot warning: nobody has to have read the Settings text to learn how to get the
        // mouse back, same "shown once, ever" contract as HideToTrayFlow's own tray balloon.
        if (overlay && !_settings.ClickThroughHintShown)
        {
            _settings.ClickThroughHintShown = true;
            _settingsStore.SaveNow(_settings);
            _tray.ShowBalloon(LocalizationService.Instance["Settings.ClickThroughHint"]);
        }
    }

    // The window's own messages: the hotkey, snapping and the end of a title-bar
    // move. Resizing never reaches it - see the resize Thumbs below for why that runs in managed code.
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (DisplayStateWatcher.TryHandle(msg, wParam, lParam, out var displayOn))
            ViewModel.WidgetVisibility.DisplayOn = displayOn;

        if (_globalHotkey is not null && msg == GlobalHotkey.WM_HOTKEY && GlobalHotkey.Matches(wParam))
        {
            // One of the overlay's three ways out: the window is already visible and ignoring the
            // mouse, so the usual show/hide toggle would only hide a window nobody could have clicked
            // to begin with. Leaving the overlay for the on-top level is the actually useful outcome.
            if (ViewModel.WindowLayer == WindowLayers.Overlay)
                ViewModel.WindowLayer = WindowLayers.OnTop;
            else
                ToggleVisibility();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == GlobalHotkey.WM_HOTKEY && GlobalHotkey.TryMatchSnapDirection(wParam, out var direction))
        {
            SnapToHalf(direction);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_ENTERSIZEMOVE)
            _replaceAfterDrag.DragStarted();

        if (msg == WM_EXITSIZEMOVE)
        {
            // Alt held at the end of the drag is the escape hatch for fine placement right next to
            // (but not flush with) an edge.
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            {
                var snapped = WindowPlacementService.SnapToEdges(
                    new WindowRect(Left, Top, Width, Math.Max(ActualHeight, MinHeight)), CurrentArea(),
                    WindowPlacementService.SnapToleranceFor(_zoom));
                Left = snapped.Left;
                Top = snapped.Top;
            }
            if (_replaceAfterDrag.DragEnded())
                ReplaceOnScreen();
            SaveWindowSettings();
        }

        return IntPtr.Zero;
    }

    // The window is borderless and fixed-size to the system (WindowStyle=None, ResizeMode=NoResize,
    // layered through WS_EX_LAYERED in WindowOpacity), so Win32's native non-client resize loop never
    // starts. These eight Thumb grips (WPF's own drag-delta control) replace it.
    // A resize drag measures the tallest content once per width instead of on every mouse move, and
    // coalesces the density passes its size changes ask for; the drag's end settles the final one.
    private bool _resizeDragActive;
    private (double Width, double Height)? _dragTallestContentHeight;

    private double TallestContentHeightForDrag()
    {
        _resizeDragActive = true;
        if (_dragTallestContentHeight is { } cached && cached.Width == Width)
            return cached.Height;

        var height = MeasureTallestContentHeight();
        _dragTallestContentHeight = (Width, height);
        return height;
    }

    private void GrowRight(double dx)
    {
        _resizeDragActive = true;
        MarkWidthManual();
        Width = Math.Max(MinWidth, Width + dx);
    }

    private void GrowLeft(double dx)
    {
        _resizeDragActive = true;
        MarkWidthManual();
        var (newWidth, newLeft) = WindowEdgeResize.FromNearEdge(Width, Left, dx, MinWidth, MaxWidth);
        WindowEdgeResize.MoveAndResize(this, newLeft, Top, newWidth, Height);
    }

    /// <summary>A dragged width beats the automatic one until the eye menu switches it back on -
    /// same bargain the height already makes when a vertical grip is dragged.</summary>
    private void MarkWidthManual()
    {
        if (!Current.WidthIsManual)
            ViewModel.WidthAutomatic = false;
    }

    private void GrowDown(double dy)
    {
        if (_settings.Window.Collapsed)
            return;
        if (_heightIsAutomatic)
        {
            // Height is still NaN while the window sizes itself; pin the real height first so the
            // arithmetic below never starts from NaN.
            Height = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            _heightIsAutomatic = false;
            // Keeps the Settings window's "automatic height" checkbox truthful - a manual drag is
            // exactly as manual as toggling the checkbox off (ViewModel_HeightAutomaticChanged is a
            // no-op the moment it re-applies Manual sizing here, since it is already set).
            ViewModel.HeightAutomatic = false;
        }
        // A manual drag always clears whatever ceiling the last automatic run left MaxHeight pinned
        // to (see UpdateDensity/MainWindow_SizeChanged, the only other two writers) - raised back to
        // the current monitor's own work area, never fought as a stale leftover from before the
        // window was last dragged small.
        var workAreaHeight = CurrentArea().Height;
        MaxHeight = workAreaHeight;
        Height = WindowPlacementService.GrowManualHeight(Height, dy, MinHeight, workAreaHeight, TallestContentHeightForDrag(), _zoom);
    }

    /// <summary>The content area's natural height, measured fresh rather than read from a stale
    /// layout pass - what GrowDown clamps against and what the density choice fits. Falls back to no
    /// limit if the scroll viewer's content is ever not a FrameworkElement, so a measurement failure
    /// never traps the window below its floor instead of just not clamping. Before the first layout
    /// there is no width to measure against yet, so it is measured without a width limit.</summary>
    private double MeasureContentDesiredHeight()
    {
        if (ContentScroll.Content is not FrameworkElement content)
            return double.PositiveInfinity;
        var width = ContentScroll.ActualWidth <= 0 ? double.PositiveInfinity : ContentScroll.ActualWidth;
        content.Measure(new Size(width, double.PositiveInfinity));
        return content.DesiredSize.Height;
    }

    private void GrowUp(double dy)
    {
        if (_settings.Window.Collapsed)
            return;
        if (_heightIsAutomatic)
        {
            Height = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            _heightIsAutomatic = false;
            ViewModel.HeightAutomatic = false;
        }
        // Same stale-ceiling fix and the same limits as GrowDown - see its own comment. Top moves
        // only by what the height actually changed, so a capped drag never slides the window away.
        var workAreaHeight = CurrentArea().Height;
        MaxHeight = workAreaHeight;
        var newHeight = WindowPlacementService.GrowManualHeight(Height, -dy, MinHeight, workAreaHeight, TallestContentHeightForDrag(), _zoom);
        WindowEdgeResize.MoveAndResize(this, Left, WindowEdgeResize.AnchorFarEdge(Top, Height, newHeight), Width, newHeight);
    }

    private void ResizeTop_DragDelta(object sender, DragDeltaEventArgs e) => GrowUp(e.VerticalChange);

    private void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e) => GrowDown(e.VerticalChange);

    /// <summary>The effect of a double click on the top or bottom resize grip - pulled out as a pure
    /// action over the view model, the same reason <see cref="Controls.TitleBar.ShouldOpenEyePopup"/>
    /// is one, so it is provable without constructing the live window.</summary>
    internal static void ResetHeightToAutomaticOnDoubleClick(MainViewModel viewModel, int clickCount)
    {
        if (clickCount == 2)
            viewModel.HeightAutomatic = true;
    }

    /// <summary>The same for the left and right grips: the width goes back to the tile width.</summary>
    internal static void ResetWidthToAutomaticOnDoubleClick(MainViewModel viewModel, int clickCount)
    {
        if (clickCount == 2)
            viewModel.WidthAutomatic = true;
    }

    /// <summary>A double click on any grip fits the window to its content in the direction(s) that
    /// grip resizes. A dimension that is already automatic changes nothing and raises no event, yet
    /// the user still asked for a fit - a tile may have grown since the size was last resolved - so
    /// the fit is run again by hand.</summary>
    private void FitOnDoubleClick(int clickCount, bool height, bool width)
    {
        if (clickCount != 2)
            return;

        var heightWasAutomatic = ViewModel.HeightAutomatic;
        var widthWasAutomatic = ViewModel.WidthAutomatic;
        if (height)
            ResetHeightToAutomaticOnDoubleClick(ViewModel, clickCount);
        if (width)
            ResetWidthToAutomaticOnDoubleClick(ViewModel, clickCount);

        if (width && widthWasAutomatic)
            ApplyContentSize();
        if (height && heightWasAutomatic)
            UpdateDensity();
    }

    private void ResizeHeightGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        FitOnDoubleClick(e.ClickCount, height: true, width: false);

    private void ResizeWidthGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        FitOnDoubleClick(e.ClickCount, height: false, width: true);

    private void ResizeCornerGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        FitOnDoubleClick(e.ClickCount, height: true, width: true);

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e) => GrowLeft(e.HorizontalChange);

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e) => GrowRight(e.HorizontalChange);

    private void ResizeTopLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        GrowUp(e.VerticalChange);
        GrowLeft(e.HorizontalChange);
    }

    private void ResizeTopRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        GrowUp(e.VerticalChange);
        GrowRight(e.HorizontalChange);
    }

    private void ResizeBottomLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        GrowDown(e.VerticalChange);
        GrowLeft(e.HorizontalChange);
    }

    private void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        GrowDown(e.VerticalChange);
        GrowRight(e.HorizontalChange);
    }

    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        var wasDragging = _resizeDragActive;
        _resizeDragActive = false;
        _dragTallestContentHeight = null;
        if (wasDragging && !_settings.Window.Collapsed)
            UpdateDensity();

        if (!_heightIsAutomatic)
            Current.Height = Height;
        SaveWindowSettings();
    }

    /// <summary>Every move the window really makes is written, not just the end of a mouse drag: a
    /// window moved by the keyboard, by the shell or by one of this app's own snaps would keep the
    /// position it had at the last drag, and a process that is terminated rather than closed (an
    /// update installing over the running copy) then restored that stale one - far enough from where
    /// the window actually stood that the remembered rectangle could miss every monitor, which puts
    /// the window back in the middle of the screen instead. The store's own debounce collapses a
    /// whole drag into a single write, so this costs one save per move, not one per pixel.</summary>
    private void MainWindow_LocationChanged(object? sender, EventArgs e)
    {
        // Before the first layout the position is still whatever ApplyRememberedPlacement just put
        // there, and a hidden window does not move on its own - neither is a position the user chose.
        if (!IsLoaded || !IsVisible)
            return;

        SaveWindowSettings();
    }

    private void SaveWindowSettings()
    {
        _settings.Window.Left = Left;
        _settings.Window.Top = Top;
        Current.Width = Width;
        var current = CurrentArea();
        _settings.Window.MonitorDeviceName = current.DeviceName ?? _settings.Window.MonitorDeviceName;
        _settingsStore.RequestSave(_settings);
    }

    private void Collapse()
    {
        _uncollapsedHeight = ActualHeight > 0 ? ActualHeight : Height;
        // Collapsed is set before SizeToContent changes, not after: for this layered, transparent
        // window that assignment can resize the HWND and raise SizeChanged synchronously, right here,
        // rather than on a later layout pass - MainWindow_SizeChanged() must already see Collapsed as
        // true at that point, or its own reentrant UpdateDensity() call resolves and reassigns the
        // ordinary automatic height, overwriting the collapse before the method even returns.
        _settings.Window.Collapsed = true;
        ViewModel.WidgetVisibility.Collapsed = true;
        ContentScroll.Visibility = Visibility.Collapsed;
        // MinHeight must already be 0 before SizeToContent recalculates, or the old floor still
        // applies for one frame and leaves a strip of bare background below the title bar.
        MinHeight = WindowPlacementService.MinHeightFor(collapsed: true, _zoom);
        SizeToContent = SizeToContent.Height;
        TitleBarControl.IsCollapsed = true;
        UpdateCollapsedTitle();
    }

    private void Restore()
    {
        ContentScroll.Visibility = Visibility.Visible;
        MinHeight = WindowPlacementService.MinHeightFor(collapsed: false, _zoom);
        _settings.Window.Collapsed = false;
        ViewModel.WidgetVisibility.Collapsed = false;
        TitleBarControl.IsCollapsed = false;
        UpdateCollapsedTitle();

        var automatic = Current.Height is null;
        _heightIsAutomatic = automatic;
        var restoreHeight = WindowPlacementService.RestoreHeight(_uncollapsedHeight, Current.Height, automatic);
        // Never SizeToContent.Height alone: the ScrollViewer's desired height while its content was
        // still hidden by the collapse is not the tiles' real height, so WPF's own remeasure cannot
        // be trusted here. Assign a concrete height computed by the app, like UpdateDensity() does.
        SizeToContent = SizeToContent.Manual;
        Height = restoreHeight ?? WindowPlacementService.ResolveAutomaticHeight(
            VisibleRows().Count, TileDensity.Full, CurrentArea().Height).WindowHeight;

        // The density computed while the content sat hidden is stale the moment the
        // content comes back - recompute it now, before the size settles, rather than waiting on
        // whatever SizeChanged happens to fire next.
        UpdateDensity();
    }

    /// <summary>F5 refreshes, Ctrl+, opens Settings - the same actions already reachable via the
    /// title bar's own buttons. The two conditions are pure predicates
    /// (<see cref="IsRefreshShortcut"/>/<see cref="IsSettingsShortcut"/>) so they are testable
    /// without a live window.</summary>
    private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (IsRefreshShortcut(e.Key))
        {
            ViewModel.RefreshNow(userStarted: true);
            e.Handled = true;
        }
        else if (IsSettingsShortcut(e.Key, Keyboard.Modifiers))
        {
            TitleBarControl_SettingsRequested(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (IsStatsShortcut(e.Key, Keyboard.Modifiers))
        {
            TitleBarControl_StatsRequested(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (IsEyeMenuShortcut(e.Key, Keyboard.Modifiers))
        {
            TitleBarControl.OpenEyeMenu();
            e.Handled = true;
        }
        else if (IsWindowMenuShortcut(EffectiveKey(e.Key, e.SystemKey), Keyboard.Modifiers))
        {
            TitleBarControl.OpenWindowMenu();
            e.Handled = true;
        }
    }

    internal static bool IsRefreshShortcut(Key key) => key == Key.F5;

    internal static bool IsSettingsShortcut(Key key, ModifierKeys modifiers) => key == Key.OemComma && modifiers == ModifierKeys.Control;

    internal static bool IsStatsShortcut(Key key, ModifierKeys modifiers) => key == Key.T && modifiers == ModifierKeys.Control;

    internal static bool IsEyeMenuShortcut(Key key, ModifierKeys modifiers) => key == Key.L && modifiers == ModifierKeys.Control;

    /// <summary>With Alt held WPF reports <see cref="Key.System"/> and carries the real key in
    /// <c>SystemKey</c>.</summary>
    internal static Key EffectiveKey(Key key, Key systemKey) => key == Key.System ? systemKey : key;

    /// <summary>Alt+Space is the standard Windows accelerator for a window's system menu - never
    /// reached this window on its own because the borderless window has no native non-client area
    /// that would normally open it.</summary>
    internal static bool IsWindowMenuShortcut(Key key, ModifierKeys modifiers) => key == Key.Space && modifiers == ModifierKeys.Alt;

    private void TitleBarControl_RefreshRequested(object? sender, EventArgs e) => ViewModel.RefreshNow(userStarted: true);

    private SettingsWindow? _settingsWindow;

    private void TitleBarControl_SettingsRequested(object? sender, EventArgs e) => OpenSettings(accountKey: null);

    /// <summary>Opens the settings window, or brings the open one forward; with an account key it also
    /// goes to that account in the Providers category (the tile menu's "Settings for this account").</summary>
    /// <summary>The question the tile menu's Hide asks while the setting is Ask: hide only, or hide and also
    /// stop reading. Closing it with Esc or the close button counts as "only hide" and is never remembered.</summary>
    private MainViewModel.HideAnswer AskHideProvider()
    {
        var loc = LocalizationService.Instance;
        var answer = ConfirmWindow.ShowWithExtraOption(this, loc["Tile.Hide.Title"], loc["Tile.Hide.Message"],
            loc["Tile.Hide.Stop"], loc["Tile.Hide.Only"], loc["Tile.Hide.DontAsk"]);
        return new MainViewModel.HideAnswer(answer.Confirmed, Remember: answer.ByButton && answer.ExtraOptionChecked);
    }

    // Remembered until the app exits, never stored.
    private string? _lastSettingsCategory;

    /// <summary>Opens Settings on About with the help list; the named answer is opened and scrolled to.</summary>
    internal void OpenSettingsHelp(string? entryId)
    {
        OpenSettings(accountKey: null);
        _settingsWindow?.ShowHelp(entryId);
    }

    private void OpenSettings(string? accountKey)
    {
        // An account that was just removed has nothing to show: no window, no error.
        if (accountKey is not null && ViewModel.Tiles.All(tile => tile.ProviderId != accountKey))
            return;

        if (_settingsWindow is null)
        {
            var settingsViewModel = CreateSettingsViewModel();
            _settingsViewModel = settingsViewModel;
            // Reopened on the category it was closed on; a start category asked for (an account's
            // settings) is set after the window shows and wins.
            settingsViewModel.RestoreCategory(_lastSettingsCategory);
            _settingsWindow = new SettingsWindow(settingsViewModel);
            OwnerWindowResolver.ApplyOwner(_settingsWindow, this);
            _settingsWindow.ShowWelcomeRequested += (_, _) => ShowWelcome();
            _settingsWindow.Closed += (_, _) =>
            {
                _lastSettingsCategory = settingsViewModel.SelectedCategory;
                settingsViewModel.Dispose(); // unsubscribes from LocalizationService
                _settingsWindow = null;
                _settingsViewModel = null;
            };
        }
        _settingsWindow.Show();
        if (accountKey is not null)
            _settingsWindow.ShowAccount(accountKey);
        WindowActivation.TryActivate(_settingsWindow.Activate);
    }

    private WelcomeWindow? _welcomeWindow;

    /// <summary>Shows the welcome window again (Settings > About). One at a time: a second request
    /// brings the open one forward. It is only a repeat of the explanation, so the "shown once"
    /// flag of the first start stays as it is.</summary>
    private void ShowWelcome()
    {
        if (_welcomeWindow is null)
        {
            var welcome = new WelcomeWindow(ViewModel.Tiles.Where(tile => !tile.IsHidden), offerAutostart: !AutostartService.IsEnabled());
            _welcomeWindow = welcome;
            OwnerWindowResolver.ApplyOwner(welcome, this);
            welcome.Closed += (_, _) =>
            {
                _welcomeWindow = null;
                if (!welcome.AutostartChosen)
                    return;
                if (!WelcomeWindow.ApplyAutostartChoice(true, _settings, Environment.ProcessPath, AutostartService.Enable))
                {
                    LogService.Shared.LogInfo("Autostart: the welcome window's choice could not be written.");
                    return;
                }
                _settingsStore.RequestSave(_settings);
                // An open Settings window shows the box from the system's state: bring it up to date.
                if (_settingsViewModel is { } open)
                    open.Autostart = true;
            };
        }
        _welcomeWindow.Show();
        WindowActivation.TryActivate(_welcomeWindow.Activate);
    }

    private void EmptyStateSettings_Click(object sender, RoutedEventArgs e) =>
        TitleBarControl_SettingsRequested(sender, EventArgs.Empty);

    private StatsWindow? _statsWindow;

    /// <summary>Reachable from two places: the main window's own title bar and the tray menu,
    /// both routed here so there is exactly one place that decides whether to build a new window or
    /// just bring the existing one forward - the same single-instance shape as
    /// <see cref="TitleBarControl_SettingsRequested"/>. The window is prepared ahead of the first
    /// click (<see cref="TakePreparedStatsWindow"/>) and hidden instead of closed, so reopening it
    /// reuses the same window with its size, layout and selection; a closed one is rebuilt on the
    /// next click.</summary>
    private void TitleBarControl_StatsRequested(object? sender, EventArgs e) => OpenStats(onlyProvider: null);

    /// <summary>Shows the statistics window: with the saved provider filter, or limited to
    /// <paramref name="onlyProvider"/> for this one open (a tile's "Token usage of"), set before it shows.</summary>
    private void OpenStats(string? onlyProvider)
    {
        var clicked = Stopwatch.GetTimestamp();
        if (_statsWindow is null)
        {
            _statsWindow = TakePreparedStatsWindow() ?? CreatePreparedStatsWindow();
            _statsWindow.DeferSectionsBelowTheFold();
            _statsWindow.HideOnClose = true;
            OwnerWindowResolver.ApplyOwner(_statsWindow, this);
            _statsWindow.Closed += (_, _) =>
            {
                _statsWindow = null;
                // The next open shows a prepared window again; not once the widget itself is closing.
                if (new WindowInteropHelper(this).Handle != IntPtr.Zero)
                    _prebuildTimer?.Start();
            };
            _statsWindow.BeginOpenMeasurement(clicked);
        }
        else if (!_statsWindow.IsVisible)
        {
            _statsWindow.PlaceOnOwner();
            _statsWindow.BeginOpenMeasurement(clicked);
        }
        if (onlyProvider is null)
            _statsWindow.RestoreSavedProvider();
        else
            _statsWindow.ShowOnlyProviderForThisOpen(onlyProvider);
        _statsWindow.Show();
        WindowActivation.TryActivate(_statsWindow.Activate);
    }

    private StatsWindow CreateStatsWindow()
    {
        var window = new StatsWindow(new StatsViewModel(new StatsStore(), history: ViewModel.HistoryStore, cost: ViewModel.Cost)
        {
            ImportedMachineNames = () => _settings.ImportedMachines.Select(machine => machine.Name).ToList(),
            MachineName = machine => TrimRuleText.MachineName(machine, _settings.ImportedMachines),
            QuotaHistoryAccounts = () => ViewModel.Tiles.Select(tile => tile.ProviderId).ToList(),
            PlanOf = key => ViewModel.Tiles.FirstOrDefault(tile => tile.ProviderId == key)?.PlanText,
            ProjectNames = () => _settings.StatsProjectNames,
            ProjectMerges = () => _settings.StatsProjectMerges,
            StoreProjectMaps = (names, merges) =>
            {
                _settings.StatsProjectNames = names;
                _settings.StatsProjectMerges = merges;
                _settingsStore.RequestSave(_settings);
                _settingsViewModel?.ReloadProjectMaps();
            },
        }, _settings, _settingsStore);
        // A section hidden or shown from its heading: an open Settings window shows the switches as they are now.
        window.HiddenSectionsChanged += (_, _) => _settingsViewModel?.ReloadStatsSections();
        return window;
    }

    private StatsWindow CreatePreparedStatsWindow()
    {
        var window = CreateStatsWindow();
        window.PrepareOffscreen();
        _ = ViewModel.Cost.RefreshAsync();
        return window;
    }

    // The statistics window, built shortly after startup and again after each close, kept unshown so
    // the click only has to show it.
    private StatsWindow? _preparedStatsWindow;
    private DispatcherTimer? _prebuildTimer;

    private StatsWindow? TakePreparedStatsWindow()
    {
        var window = _preparedStatsWindow;
        _preparedStatsWindow = null;
        // Settings may have changed since it was built (an import, a reset): take them up again.
        window?.ReloadFromSettings();
        return window;
    }

    /// <summary>How long after the first idle moment the statistics window is built ahead of time.</summary>
    internal static readonly TimeSpan PrebuildDelay = TimeSpan.FromSeconds(2);

    /// <summary>What the prebuild timer does when it fires: nothing more to do (a window is open or
    /// already prepared), wait for another round (the startup walk over the session logs still runs, and
    /// building then would compete with it for the CPU), or build.</summary>
    public enum PrebuildStep { Skip, Wait, Build }

    internal static PrebuildStep NextPrebuildStep(bool windowExists, bool indexRunning) =>
        windowExists ? PrebuildStep.Skip : indexRunning ? PrebuildStep.Wait : PrebuildStep.Build;

    private void SchedulePreparedStatsWindow()
    {
        var timer = _prebuildTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher) { Interval = PrebuildDelay };
        timer.Tick += (_, _) =>
        {
            var step = NextPrebuildStep(
                windowExists: _statsWindow is not null || _preparedStatsWindow is not null,
                indexRunning: StatsIndexerService.Shared?.IsRunning == true);
            if (step == PrebuildStep.Wait)
                return; // ticks again after another delay

            timer.Stop();
            if (step == PrebuildStep.Build)
            {
                WindowActivation.RecordAutomaticShow("StatsWindow prebuild (built, not shown)");
                var started = Stopwatch.GetTimestamp();
                _preparedStatsWindow = CreatePreparedStatsWindow();
                LogService.Shared.LogInfo($"Statistics window: prepared in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms.");
            }
        };
        // Started at the first idle moment after the window exists, not at its construction.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, timer.Start);
        Closed += (_, _) =>
        {
            timer.Stop();
            _preparedStatsWindow?.Close();
            _statsWindow?.CloseForGood();
            _preparedStatsWindow = null;
        };
    }

    private void TitleBarControl_MinimizeRequested(object? sender, EventArgs e)
    {
        // Without a taskbar button a minimized window could not be found again: it goes to the tray,
        // which brings it back with a click.
        if (!TaskbarButtonVisible)
        {
            HideToTray();
            return;
        }

        WindowState = WindowState.Minimized;
    }

    /// <summary>Minimized counts as not visible for the refresh cadence, the same as hidden into the
    /// tray; restoring from the taskbar makes it visible again, and the catch-up read follows like
    /// <see cref="ShowAndActivate"/> does for a window coming back from the tray.</summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        // A state change while the constructor still runs happens before the view model exists.
        if (ViewModel is null)
            return;

        if (WindowState == WindowState.Minimized)
        {
            ViewModel.WindowVisible = false;
        }
        else if (!_showingAndActivating && Visibility == Visibility.Visible && !ViewModel.WindowVisible)
        {
            ViewModel.WindowVisible = true;
            _tickTimer.Interval = ResolveTickInterval(windowVisible: true);
        }
    }

    private bool _showingAndActivating;

    private void TitleBarControl_WindowLayerRequested(object? sender, string layer) => ViewModel.WindowLayer = layer;

    /// <summary>Called from the Ctrl+Alt+Arrow global hotkeys (see WndProc). A snapped window is
    /// exactly as manual as one dragged by hand: both dimensions stop following automatic sizing
    /// until the user switches it back on.</summary>
    private void SnapToHalf(SnapDirection direction)
    {
        if (_settings.Window.Collapsed || !IsVisible)
            return;

        var area = CurrentArea();
        var snapped = WindowPlacementService.SnapToHalf(area, direction);

        if (_heightIsAutomatic)
        {
            SizeToContent = SizeToContent.Manual;
            _heightIsAutomatic = false;
            ViewModel.HeightAutomatic = false;
        }
        if (!Current.WidthIsManual)
            ViewModel.WidthAutomatic = false;

        Left = snapped.Left;
        Top = snapped.Top;
        Width = snapped.Width;
        Height = snapped.Height;
        Current.Height = Height;

        SaveWindowSettings();
    }

    // ShutdownMode is OnExplicitShutdown (App.xaml): closing the window now just hides it into the
    // tray - the tray menu's exit item (Tray.Exit) is the only real way to quit.
    private void TitleBarControl_CloseRequested(object? sender, EventArgs e) => HideToTray();

    /// <summary>Shared by the title bar's close button and by a cancelled window Closing (Alt+F4,
    /// the taskbar) - one flow so the two paths can never drift apart.</summary>
    private void HideToTray() =>
        HideToTrayFlow.Run(
            _settings.TrayHintShown,
            () =>
            {
                Hide();
                ViewModel.WindowVisible = false;
            },
            () => _tray.ShowBalloon(LocalizationService.Instance["Tray.StillRunning"]),
            () =>
            {
                _settings.TrayHintShown = true;
                _settingsStore.SaveNow(_settings);
            });

    private void Application_SessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        _reallyClosing = true;
        _unlockInstall.Stop();
        App.MarkShutdownRequested();
        SaveWindowSettings();
        _settingsStore.SaveNow(_settings);
    }

    private static readonly TimeSpan UpdateRecheckInterval = TimeSpan.FromHours(6);

    // Kept in a field so the timer is rooted for the window's whole life.
    private DispatcherTimer? _updateTimer;

    /// <summary>The daily update check (it only runs when a day has passed, see <see
    /// cref="UpdateCheck.CheckIfDueAsync"/>): once shortly after start, then every few hours for a
    /// copy that stays in the tray for days. Started here rather than on Loaded because a tray-only
    /// start never loads the window.</summary>
    private void StartUpdateChecks()
    {
        _updateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = UpdateRecheckInterval };
        _updateTimer.Tick += async (_, _) => await CheckForUpdateAsync();
        _updateTimer.Start();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, async () => await CheckForUpdateAsync());
    }

    /// <summary>One update check that can never throw: both callers are fire-and-forget handlers, where
    /// an exception ends the process.</summary>
    private async Task CheckForUpdateAsync()
    {
        try
        {
            await ViewModel.Update.CheckAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Update check failed ({ex.GetType().Name}): {ex.Message}");
        }
    }

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e) =>
        await UpdateDialogs.InstallAsync(this, ViewModel.Update);

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => ViewModel.Update.Dismiss();

    /// <summary>The tray menu's exit item (Tray.Exit): the only way the user really closes the window.</summary>
    private void ShutdownFromTray() => App.RequestShutdown();

    /// <summary>Marks the window as really closing, so the Closing event WPF raises during an
    /// application shutdown tears down instead of hiding into the tray (WPF ignores the cancel there).
    /// Every shutdown goes through <see cref="App.RequestShutdown"/>, which calls this first.</summary>
    public void PrepareForShutdown()
    {
        _reallyClosing = true;
        _unlockInstall.Stop();
    }

    private void TitleBarControl_CollapseToggleRequested(object? sender, EventArgs e)
    {
        if (_settings.Window.Collapsed)
            Restore();
        else
            Collapse();

        SaveWindowSettings();
        _settingsStore.SaveNow(_settings);
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_reallyClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        // Also runs on the crash path, where a second exception must not escape the shutdown. Each step
        // has its own guard so a failing save still lets Dispose remove the tray icon.
        TeardownStep("Stopping the tick timer", _tickTimer.Stop);
        TeardownStep("Saving the window settings", SaveWindowSettings);
        TeardownStep("Saving the settings", () => _settingsStore.SaveNow(_settings));
        TeardownStep("Disposing the window", Dispose);
    }

    private static void TeardownStep(string step, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Teardown on close failed ({step}, {ex.GetType().Name}): {ex.Message}");
        }
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
        SystemParameters.StaticPropertyChanged -= SystemParameters_HighContrastChanged;
        SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;
        SystemEvents.SessionSwitch -= SystemEvents_SessionSwitch;
        _unlockInstall.Stop();
        SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
        SystemEvents.TimeChanged -= SystemEvents_TimeChanged;
        NetworkChange.NetworkAvailabilityChanged -= NetworkChange_NetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= NetworkChange_NetworkAddressChanged;
        _addressChangeTimer.Stop();
        _addressChangeTimer.Tick -= AddressChangeTimer_Tick;
        ThemeService.Applied -= ThemeService_Applied;
        if (Application.Current is { } application)
            application.SessionEnding -= Application_SessionEnding;
        ViewModel.Tiles.CollectionChanged -= ViewModel_Tiles_CollectionChanged;
        _updateTimer?.Stop();
        _globalHotkey?.Dispose();
        _fullscreenWatcher?.Dispose();
        StopVisibilityWatch();
        _alerts.FlushAll();
        _tray.Dispose();
        // Blocking is safe here: this only ever runs from MainWindow_Closing on the UI thread, and
        // the shutdown disposal never waits on anything that needs this thread (the web runner takes
        // its gate only when it is free and skips a start still in flight).
        ViewModel.DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }
}
