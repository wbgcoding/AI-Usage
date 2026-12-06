using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Views;
using static AiUsage.Services.TrayTooltipBuilder;

namespace AiUsage.Services;

/// <summary>
/// Tray icon and its context menu, built directly on <c>Shell_NotifyIcon</c> (shell32) instead of
/// a UI framework's own wrapper - a hidden message window receives the shell callback, and the
/// right-click menu is a plain WPF <see cref="ContextMenu"/> themed the same way as every other
/// popup in this app. The callback runs in <c>NOTIFYICON_VERSION_4</c> without <c>NIF_SHOWTIP</c>: the
/// shell's own tooltip (cut at 127 characters) stays only as the text for screen readers, and hovering the
/// icon opens an own popup (<see cref="TrayPopupWindow"/>) without that limit. The live shell icon itself
/// needs a real desktop session, so the tests cover the menu, the popup content, the callback decoding and
/// the rendered icons around it.
/// </summary>
public sealed class TrayService : IDisposable
{
    // Arbitrary but fixed - this app only ever shows one tray icon.
    private const uint IconId = 1;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIM_SETVERSION = 0x00000004;
    private const uint NotifyIconVersion4 = 4;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_WARNING = 0x00000002;

    // Own range, distinct from GlobalHotkey's WM_HOTKEY handling on the main window - this class
    // owns a window of its own.
    private const int CallbackMessageId = 0x8000 + 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out Win32.NativeRect iconLocation);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    private const int SM_CXSMICON = 49;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_DPICHANGED = 0x02E0;

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMessage;
    private readonly ContextMenu _menu;
    private readonly WindowLayerMenu _windowLayerMenu;
    private readonly MenuItem _showHideItem;
    private readonly MenuItem _refreshItem;
    private readonly MenuItem _pauseItem;
    private readonly MenuItem _pauseHourItem;
    private readonly MenuItem _pauseTomorrowItem;
    private readonly MenuItem _muteAlertsItem;
    private readonly MenuItem _muteHourItem;
    private readonly MenuItem _muteTomorrowItem;
    private readonly MenuItem _muteResumeItem;
    private readonly MenuItem _settingsItem;
    private readonly MenuItem _statsItem;
    private readonly MenuItem _resetPositionItem;
    private readonly MenuItem _widgetItem;
    private readonly MenuItem _exitItem;
    private readonly Icon _okIcon;
    private readonly Icon _warnIcon;
    private readonly Icon _critIcon;
    private readonly Icon _appIcon;
    // Icon(Stream) keeps reading from the stream for the icon's whole lifetime rather than decoding
    // it up front, so the resource stream LoadIcon opened cannot be disposed once the constructor
    // returns - each icon keeps its own backing MemoryStream alive alongside it instead, disposed
    // together with the icon in Dispose.
    private readonly MemoryStream _okIconStream;
    private readonly MemoryStream _warnIconStream;
    private readonly MemoryStream _critIconStream;
    private readonly MemoryStream _appIconStream;
    private readonly System.ComponentModel.PropertyChangedEventHandler _localizationChanged;
    private string _tooltipText = AppInfo.ProductName;
    // What the icon showing now was drawn from, its pixel size included: a scale change alone must
    // draw the icon again, in the new size. Null after ShowAppIcon.
    private TrayIconState? _lastState;
    private bool _redrawQueued;
    private Icon? _renderedIcon;
    private IntPtr _renderedIconHandle;
    // Whatever icon is showing right now, rendered or one of the plain files - what an Explorer
    // restart puts back.
    private Icon? _currentIcon;
    private string? _hotkeyShortcutText;
    private DateTimeOffset? _pausedUntil;
    private DateTimeOffset? _alertsMutedUntil;
    // False until the dispatcher's own startup burst has drained: a fresh tray icon can
    // receive a stray WM_RBUTTONUP the instant the message pump starts pumping - Explorer replaying
    // a queued click meant for whatever previously sat at this same taskbar slot, a known quirk right
    // after a restart, before the old instance's icon is fully gone. Until this flips true,
    // ShowContextMenu never runs, so the foreground call inside it (the one documented way to make
    // the popup close on an outside click) can never fire before a user could possibly have clicked
    // for real.
    private bool _readyForContextMenu;

    // True once the shell accepted version 4 of the callback; only then the popup events and the anchor
    // point exist. Otherwise the callback stays in the old format and the shell's own tip is all there is.
    private bool _versionFour;
    private TrayPopupWindow? _popup;
    private IReadOnlyList<ProviderLine> _popupLines = [];
    private bool _disposed;

    // At sign-in the shell can refuse the icon after its TaskbarCreated broadcast has already gone out,
    // which would leave an autostarted copy with neither a window nor an icon.
    private static readonly TimeSpan AddRetryInterval = TimeSpan.FromSeconds(2);
    private const int MaxAddRetries = 30;
    private DispatcherTimer? _addRetryTimer;
    private int _addRetries;

    /// <summary>Tells whether the widget is on screen right now; read each time the menu opens to
    /// word the first entry "hide" or "show". Null counts as visible.</summary>
    public Func<bool>? WidgetVisible { get; set; }

    public event EventHandler? ShowHideRequested;
    public event EventHandler? RefreshRequested;
    /// <summary>An entry of the "pause fetching" menu was picked: a pause length, or the resume entry
    /// that replaces the submenu while a pause runs.</summary>
    public event EventHandler<PauseChoice>? PauseRequested;
    /// <summary>An entry of the "pause notifications" submenu was picked.</summary>
    public event EventHandler<AlertPauseChoice>? AlertPauseRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? StatsRequested;
    public event EventHandler? ResetPositionRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler<string>? WindowLayerChanged;

    public TrayService(string windowLayer)
    {
        (_okIcon, _okIconStream) = LoadIcon("tray-ok.ico");
        (_warnIcon, _warnIconStream) = LoadIcon("tray-warn.ico");
        (_critIcon, _critIconStream) = LoadIcon("tray-crit.ico");
        (_appIcon, _appIconStream) = LoadIcon("app.ico");

        // A zero-size, unstyled window whose only job is to receive the shell's tray callback and
        // (briefly, on a right-click) own the popup menu - never shown, never sized.
        _hwndSource = new HwndSource(new HwndSourceParameters("AI-Usage Tray")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = IntPtr.Zero,
        });
        _hwndSource.AddHook(WndProc);
        // Explorer restarting (crash, "Restart Explorer" from Task Manager) drops every tray icon
        // silently; re-adding the icon on this broadcast message brings it back.
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        var loc = LocalizationService.Instance;
        var parts = CreateMenu(windowLayer, hotkeyShortcutText: null, pausedUntil: null, widgetVisible: true, alertsMutedUntil: null);
        _menu = parts.Menu;
        _showHideItem = parts.ShowHide;
        _refreshItem = parts.Refresh;
        _pauseItem = parts.Pause;
        _pauseHourItem = parts.PauseHour;
        _pauseTomorrowItem = parts.PauseTomorrow;
        _muteAlertsItem = parts.MuteAlerts;
        _muteHourItem = parts.MuteHour;
        _muteTomorrowItem = parts.MuteTomorrow;
        _muteResumeItem = parts.MuteResume;
        _windowLayerMenu = parts.WindowLayer;
        _settingsItem = parts.Settings;
        _statsItem = parts.Stats;
        _resetPositionItem = parts.ResetPosition;
        _widgetItem = parts.Widget;
        _exitItem = parts.Exit;

        _windowLayerMenu.Chosen += (_, layer) => WindowLayerChanged?.Invoke(this, layer);
        _showHideItem.Click += (_, _) => ShowHideRequested?.Invoke(this, EventArgs.Empty);
        _refreshItem.Click += (_, _) => RefreshRequested?.Invoke(this, EventArgs.Empty);
        // The entry only receives a click while it has no submenu, which is while a pause runs.
        _pauseItem.Click += (_, _) => PauseRequested?.Invoke(this, PauseChoice.Resume);
        _pauseHourItem.Click += (_, _) => PauseRequested?.Invoke(this, PauseChoice.Hour);
        _pauseTomorrowItem.Click += (_, _) => PauseRequested?.Invoke(this, PauseChoice.Tomorrow);
        _muteHourItem.Click += (_, _) => AlertPauseRequested?.Invoke(this, AlertPauseChoice.Hour);
        _muteTomorrowItem.Click += (_, _) => AlertPauseRequested?.Invoke(this, AlertPauseChoice.Tomorrow);
        _muteResumeItem.Click += (_, _) => AlertPauseRequested?.Invoke(this, AlertPauseChoice.Resume);
        _settingsItem.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);
        _statsItem.Click += (_, _) => StatsRequested?.Invoke(this, EventArgs.Empty);
        _resetPositionItem.Click += (_, _) => ResetPositionRequested?.Invoke(this, EventArgs.Empty);
        _exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        AddIcon();

        // Flips true only once the dispatcher has actually started pumping and drained whatever was
        // already queued for this hwnd - see the field comment on _readyForContextMenu. ApplicationIdle
        // sits below every real message (input, layout, rendering), so this never waits on anything a
        // user could have caused in the meantime; it only ever waits out the startup burst itself.
        _hwndSource.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _readyForContextMenu = true);

        // Menu items are only ever built once (this class lives for the whole
        // process) - a language switch must still reach them immediately, so this
        // re-reads every menu text on every LocalizationService change rather than only at startup.
        // Named so Dispose can unsubscribe it - the singleton outlives this instance otherwise and
        // keeps calling RefreshMenuText on already-disposed menu items.
        _localizationChanged = (_, _) =>
        {
            RefreshMenuText();
            RefreshPopup();
        };
        loc.PropertyChanged += _localizationChanged;
    }

    private void RefreshMenuText() =>
        RefreshMenuText(
            new MenuParts(_menu, _showHideItem, _refreshItem, _pauseItem, _windowLayerMenu,
                _settingsItem, _statsItem, _resetPositionItem, _widgetItem, _exitItem,
                _muteAlertsItem, _muteHourItem, _muteTomorrowItem, _muteResumeItem, _pauseHourItem, _pauseTomorrowItem),
            _hotkeyShortcutText, _pausedUntil, WidgetVisible?.Invoke() ?? true, _alertsMutedUntil);

    private static void RefreshMenuText(MenuParts parts, string? hotkeyShortcutText, DateTimeOffset? pausedUntil, bool widgetVisible,
        DateTimeOffset? alertsMutedUntil)
    {
        var loc = LocalizationService.Instance;
        parts.ShowHide.Header = loc[widgetVisible ? "Tray.Hide" : "Tray.Show"];
        parts.ShowHide.InputGestureText = GlobalHotkey.FormatForDisplay(hotkeyShortcutText);
        parts.Refresh.Header = loc["Action.RefreshNow"];
        // Idle: a submenu with the two lengths. Paused: one plain entry that resumes and names the end.
        parts.Pause.Items.Clear();
        if (pausedUntil is { } until)
            parts.Pause.Header = loc.Format("Tray.Resume", TrayTooltipBuilder.ShortTime(until));
        else
        {
            parts.Pause.Header = loc["Tray.Pause"];
            parts.Pause.Items.Add(parts.PauseHour);
            parts.Pause.Items.Add(parts.PauseTomorrow);
        }
        parts.PauseHour.Header = loc["Tray.MuteAlerts.Hour"];
        parts.PauseTomorrow.Header = loc["Tray.MuteAlerts.Tomorrow"];
        parts.MuteAlerts.Header = loc["Tray.MuteAlerts"];
        parts.MuteHour.Header = loc["Tray.MuteAlerts.Hour"];
        parts.MuteTomorrow.Header = loc["Tray.MuteAlerts.Tomorrow"];
        // The resume entry only exists while a pause runs; it names when the pause would end.
        var muted = alertsMutedUntil is { } mutedUntil && mutedUntil > DateTimeOffset.Now;
        parts.MuteResume.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        parts.MuteResume.Header = muted
            ? loc.Format("Tray.MuteAlerts.Resume", TrayTooltipBuilder.ShortTime(alertsMutedUntil!.Value))
            : "";
        parts.WindowLayer.RefreshText();
        parts.Widget.Header = loc["Tray.Widget"];
        parts.Settings.Header = loc["Tray.Settings"];
        parts.Stats.Header = loc["Tray.Stats"];
        parts.ResetPosition.Header = loc["Tray.ResetPosition"];
        parts.Exit.Header = loc["Tray.Exit"];
    }

    private sealed record MenuParts(
        ContextMenu Menu, MenuItem ShowHide, MenuItem Refresh, MenuItem Pause, WindowLayerMenu WindowLayer,
        MenuItem Settings, MenuItem Stats, MenuItem ResetPosition, MenuItem Widget, MenuItem Exit,
        MenuItem MuteAlerts, MenuItem MuteHour, MenuItem MuteTomorrow, MenuItem MuteResume,
        MenuItem PauseHour, MenuItem PauseTomorrow);

    /// <summary>The right-click menu with its texts in the current language and the window level
    /// checked, without any click handler. Separate from the constructor so a tool can draw the menu
    /// without creating a notify icon.</summary>
    internal static ContextMenu BuildMenu(string windowLayer, string? hotkeyShortcutText,
        DateTimeOffset? pausedUntil = null, bool widgetVisible = true, DateTimeOffset? alertsMutedUntil = null) =>
        CreateMenu(windowLayer, hotkeyShortcutText, pausedUntil, widgetVisible, alertsMutedUntil).Menu;

    private static MenuParts CreateMenu(string windowLayer, string? hotkeyShortcutText, DateTimeOffset? pausedUntil,
        bool widgetVisible, DateTimeOffset? alertsMutedUntil)
    {
        var parts = new MenuParts(
            new ContextMenu(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new WindowLayerMenu(windowLayer),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem(),
            new MenuItem());
        parts.ShowHide.FontWeight = FontWeights.SemiBold;
        parts.WindowLayer.MoveEntriesTo(parts.Widget);
        parts.Widget.Items.Add(parts.ResetPosition);
        parts.Menu.Items.Add(parts.ShowHide);
        parts.Menu.Items.Add(parts.Stats);
        parts.Menu.Items.Add(parts.Settings);
        parts.Menu.Items.Add(parts.Refresh);
        parts.Menu.Items.Add(parts.Pause);
        parts.MuteAlerts.Items.Add(parts.MuteHour);
        parts.MuteAlerts.Items.Add(parts.MuteTomorrow);
        parts.MuteAlerts.Items.Add(parts.MuteResume);
        parts.Menu.Items.Add(parts.MuteAlerts);
        parts.Menu.Items.Add(parts.Widget);
        parts.Menu.Items.Add(parts.Exit);
        RefreshMenuText(parts, hotkeyShortcutText, pausedUntil, widgetVisible, alertsMutedUntil);
        return parts;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is WM_DPICHANGED or WM_SETTINGCHANGE or WM_DISPLAYCHANGE)
        {
            // A scale change reaches this window as one or more of these; the icon is drawn again
            // only when the size the taskbar wants really changed.
            QueueRedraw();
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && msg == (int)_taskbarCreatedMessage)
        {
            HidePopup();
            RedrawIfSizeChanged();
            AddIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != CallbackMessageId)
            return IntPtr.Zero;

        var callback = TrayCallback.Decode(wParam, lParam, _versionFour);
        switch (callback.Kind)
        {
            case TrayEventKind.ContextMenu:
                HidePopup();
                ShowContextMenu(callback);
                handled = true;
                break;
            case TrayEventKind.DoubleClick:
                HidePopup();
                ShowHideRequested?.Invoke(this, EventArgs.Empty);
                handled = true;
                break;
            case TrayEventKind.PopupOpen:
                ShowPopup(callback);
                handled = true;
                break;
            case TrayEventKind.PopupClose:
            case TrayEventKind.Click:
                HidePopup();
                handled = true;
                break;
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu(TrayEvent callback)
    {
        // A second request while the menu is open must not reopen it; a request that outlives the
        // window has nothing left to anchor to.
        if (_menu.IsOpen || _disposed)
            return;

        var anchor = ResolveAnchor(callback);
        var toDips = _hwndSource.CompositionTarget.TransformFromDevice;
        var point = toDips.Transform(new Point(anchor.Point.X, anchor.Point.Y));

        RefreshMenuText();
        _menu.Placement = PlacementMode.AbsolutePoint;
        _menu.HorizontalOffset = point.X;
        _menu.VerticalOffset = point.Y;
        // Without the foreground the shell never tells this app about a click elsewhere, and the
        // menu stays open until one of its own entries is picked. Guarded by _readyForContextMenu
        // (see its field comment) so this can never run before a real click was even possible.
        if (_readyForContextMenu)
            WindowActivation.RecordUserRequest("TrayService.ShowContextMenu", SetForegroundWindow(_hwndSource.Handle));
        _menu.IsOpen = true;
    }

    /// <summary>Hands the popup the lines it shows (the same ones the tooltip text is built from, but
    /// with every reset time, so the popup is not limited like the shell tip). An open popup
    /// follows at once.</summary>
    public void UpdatePopup(IReadOnlyList<ProviderLine> lines)
    {
        _popupLines = lines;
        RefreshPopup();
    }

    private TrayPopupModel BuildPopupModel() => TrayPopupModel.Build(_popupLines, _pausedUntil);

    private void ShowPopup(TrayEvent callback)
    {
        // While the menu is open the popup would only cover it.
        if (_menu.IsOpen || _disposed)
            return;

        _popup ??= new TrayPopupWindow();
        _popup.ShowAt(BuildPopupModel(), ResolveAnchor(callback));
    }

    /// <summary>The icon's own rectangle from the shell first (the callback point has been seen to be a
    /// small value like (1, 0) on a real desktop), the callback point only when it lies inside that
    /// rectangle or no rectangle exists, the cursor last.</summary>
    private TrayAnchor ResolveAnchor(TrayEvent callback)
    {
        System.Windows.Rect? icon = null;
        var id = new NOTIFYICONIDENTIFIER { cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(), hWnd = _hwndSource.Handle, uID = IconId };
        if (Shell_NotifyIconGetRect(ref id, out var rect) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
            icon = new System.Windows.Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

        System.Windows.Point? fromCallback = callback.HasAnchor ? new System.Windows.Point(callback.X, callback.Y) : null;
        var (cursorX, cursorY) = NativeMonitors.CursorPosition();
        return TrayAnchorResolver.Resolve(icon, fromCallback, new System.Windows.Point(cursorX, cursorY));
    }

    private void RefreshPopup()
    {
        if (_popup is { IsShown: true } popup)
            popup.Refresh(BuildPopupModel());
    }

    /// <summary>Hides the popup when it is open.</summary>
    public void HidePopup() => _popup?.HidePopup();

    /// <summary>Keeps the checked window level in sync when it was changed from the Settings window
    /// or the title bar menu instead of the tray menu itself.</summary>
    public void UpdateWindowLayer(string layer) => _windowLayerMenu.Select(layer);

    /// <summary>Switches the pause entry between "pause" and "resume (paused until ...)" when a pause
    /// starts or ends; null when no pause runs.</summary>
    public void UpdatePause(DateTimeOffset? pausedUntil)
    {
        _pausedUntil = pausedUntil;
        RefreshMenuText();
        RefreshPopup();
    }

    /// <summary>Shows the "resume notifications" entry while a notification pause runs; null when none runs.</summary>
    public void UpdateAlertPause(DateTimeOffset? alertsMutedUntil)
    {
        _alertsMutedUntil = alertsMutedUntil;
        RefreshMenuText();
    }

    /// <summary>Names the active global shortcut (e.g. "Ctrl+Alt+U") in the "Show/Hide"
    /// entry itself - null while the hotkey is off or could not be registered, which drops back to
    /// the plain, unnamed entry.</summary>
    public void UpdateHotkeyShortcut(string? shortcutText)
    {
        _hotkeyShortcutText = shortcutText;
        RefreshMenuText();
    }

    /// <summary>Takes the already-built tooltip text rather than the raw provider lines - the
    /// caller (<c>MainWindow.TryComputeTraySummary</c>) already built it once to decide whether
    /// anything changed at all, and building it again here from the same lines would be pure
    /// waste.</summary>
    public void UpdateTooltip(string tooltipText)
    {
        _tooltipText = tooltipText;
        var data = NewNotifyIconData(NIF_TIP);
        data.szTip = _tooltipText;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>Puts the highest level's colour on the tray icon, with <paramref name="percent"/>
    /// (that level's own rounded usage number) drawn on top of it - null falls back to the plain,
    /// number-less icon files (startup, or every tile hidden with nothing to show a number for).
    /// <paramref name="dimmed"/> greys the tile: the number comes from old values.</summary>
    public void UpdateIcon(UsageLevel highestLevel, int? percent, bool dimmed = false, bool badge = false)
    {
        var state = new TrayIconState(highestLevel, percent, dimmed, CurrentIconSize(), badge);
        if (!NeedsRedraw(_lastState, state))
            return;

        _lastState = state;

        if (percent is not { } value)
        {
            var plain = highestLevel switch
            {
                UsageLevel.Crit => _critIcon,
                UsageLevel.Warn => _warnIcon,
                _ => _okIcon,
            };
            if (!badge)
            {
                AssignIcon(plain, renderedHandle: null);
                return;
            }

            using var badged = TrayIconRenderer.RenderPlain(plain, state.Size, badge: true);
            var badgedHandle = badged.GetHicon();
            AssignIcon(Icon.FromHandle(badgedHandle), renderedHandle: badgedHandle);
            return;
        }

        using var bitmap = TrayIconRenderer.Render(highestLevel, value, state.Size, dimmed, badge);
        var handle = bitmap.GetHicon();
        AssignIcon(Icon.FromHandle(handle), renderedHandle: handle);
    }

    /// <summary>True when <paramref name="next"/> differs from what the icon was last drawn from,
    /// its pixel size included.</summary>
    internal static bool NeedsRedraw(TrayIconState? last, TrayIconState next) => last != next;

    /// <summary>The small icon size in pixels at <paramref name="dpi"/>. The plain system metric keeps
    /// the scale the app started with, so a later scale change would leave the icon blurry.</summary>
    internal static int IconSizeForDpi(uint dpi)
    {
        var metric = dpi > 0 ? GetSystemMetricsForDpi(SM_CXSMICON, dpi) : 0;
        return TrayIconRenderer.IconSizeFor(metric > 0 ? metric : GetSystemMetrics(SM_CXSMICON));
    }

    private static int CurrentIconSize() => IconSizeForDpi(NativeMonitors.TaskbarDpi());

    // Several of the display messages arrive for one change; one redraw after them is enough.
    private void QueueRedraw()
    {
        if (_redrawQueued)
            return;
        _redrawQueued = true;
        _hwndSource.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _redrawQueued = false;
            if (!_disposed)
                RedrawIfSizeChanged();
        });
    }

    private void RedrawIfSizeChanged()
    {
        if (_lastState is { } last)
            UpdateIcon(last.Level, last.Percent, last.Dimmed, last.Badge);
    }

    /// <summary>Shows the plain program icon, without a number, and forgets the last level and
    /// number so the next <see cref="UpdateIcon"/> always draws again.</summary>
    public void ShowAppIcon()
    {
        _lastState = null;
        if (ReferenceEquals(_currentIcon, _appIcon))
            return;

        AssignIcon(_appIcon, renderedHandle: null);
    }

    /// <summary>Assigns the tray's icon, then disposes and destroys whichever previously-rendered
    /// icon/handle this replaces - never before the new one is already showing. <c>Icon.FromHandle</c>
    /// does not take ownership of the handle, so a rendered icon's handle must be destroyed
    /// explicitly once it is safe to do so, or it leaks one GDI handle per refresh. The three
    /// loaded-from-resource fallback icons are never passed as <paramref name="renderedHandle"/> -
    /// they live for the lifetime of this instance and are disposed once, in <see cref="Dispose"/>.</summary>
    private void AssignIcon(Icon icon, IntPtr? renderedHandle)
    {
        var data = NewNotifyIconData(NIF_ICON);
        data.hIcon = icon.Handle;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
        _currentIcon = icon;

        var previousIcon = _renderedIcon;
        var previousHandle = _renderedIconHandle;
        _renderedIcon = renderedHandle is null ? null : icon;
        _renderedIconHandle = renderedHandle ?? IntPtr.Zero;

        if (previousIcon is null)
            return;
        previousIcon.Dispose();
        DestroyIcon(previousHandle);
    }

    /// <summary>A notice as a balloon tip, the shell's own balloon notification, under
    /// <paramref name="title"/> or else the product name.</summary>
    public void ShowBalloon(string text, string? title = null)
    {
        var data = NewNotifyIconData(NIF_INFO);
        data.szInfo = text;
        data.szInfoTitle = string.IsNullOrWhiteSpace(title) ? AppInfo.ProductName : title;
        data.dwInfoFlags = NIIF_WARNING;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void AddIcon()
    {
        if (TryAddIcon())
        {
            StopAddRetries();
            return;
        }

        if (_addRetryTimer is not null)
            return;
        _addRetries = 0;
        _addRetryTimer = new DispatcherTimer(DispatcherPriority.Background, _hwndSource.Dispatcher) { Interval = AddRetryInterval };
        _addRetryTimer.Tick += (_, _) =>
        {
            if (TryAddIcon())
            {
                StopAddRetries();
                return;
            }
            if (++_addRetries >= MaxAddRetries)
            {
                StopAddRetries();
                LogService.Shared.LogError("Tray icon: the shell did not accept the icon.");
            }
        };
        _addRetryTimer.Start();
    }

    /// <summary>Adds the icon, or updates it when the shell already holds one under this id.</summary>
    private bool TryAddIcon()
    {
        var data = NewNotifyIconData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        data.hIcon = (_currentIcon ?? _okIcon).Handle;
        data.szTip = _tooltipText;
        if (!Shell_NotifyIcon(NIM_ADD, ref data) && !Shell_NotifyIcon(NIM_MODIFY, ref data))
            return false;

        // Without NIF_SHOWTIP the version 4 callback keeps the shell from showing its own tip: the
        // popup takes its place. A shell that refuses the version keeps the old callback and its tip.
        var version = NewNotifyIconData(0);
        version.uTimeoutOrVersion = NotifyIconVersion4;
        _versionFour = Shell_NotifyIcon(NIM_SETVERSION, ref version);
        return true;
    }

    private void StopAddRetries()
    {
        _addRetryTimer?.Stop();
        _addRetryTimer = null;
    }

    private NOTIFYICONDATA NewNotifyIconData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwndSource.Handle,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = CallbackMessageId,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    /// <summary>Copies the packed resource fully into an in-memory stream and hands that back
    /// alongside the icon built from it - <c>Icon(Stream)</c> reads from the stream lazily for as
    /// long as the icon is alive, so the original resource stream (which the caller must dispose)
    /// can never be the one kept open.</summary>
    private static (Icon Icon, MemoryStream Stream) LoadIcon(string fileName)
    {
        var uri = new Uri($"pack://application:,,,/Assets/{fileName}");
        var resource = Application.GetResourceStream(uri)
            ?? throw new FileNotFoundException($"Tray icon asset missing: Assets/{fileName}");
        var buffer = new MemoryStream();
        using (var resourceStream = resource.Stream)
            resourceStream.CopyTo(buffer);
        buffer.Position = 0;
        return (new Icon(buffer), buffer);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        LocalizationService.Instance.PropertyChanged -= _localizationChanged;
        StopAddRetries();
        _popup?.Close();
        _popup = null;

        var data = NewNotifyIconData(0);
        Shell_NotifyIcon(NIM_DELETE, ref data);
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();

        _okIcon.Dispose();
        _warnIcon.Dispose();
        _critIcon.Dispose();
        _appIcon.Dispose();
        _okIconStream.Dispose();
        _warnIconStream.Dispose();
        _critIconStream.Dispose();
        _appIconStream.Dispose();
        if (_renderedIcon is { } rendered)
        {
            rendered.Dispose();
            DestroyIcon(_renderedIconHandle);
        }
    }
}

/// <summary>The entries of the tray's "pause fetching" menu.</summary>
public enum PauseChoice
{
    Hour,
    Tomorrow,
    Resume,
}

/// <summary>The entries of the tray's "pause notifications" submenu.</summary>
public enum AlertPauseChoice
{
    Hour,
    Tomorrow,
    Resume,
}

/// <summary>What a tray icon is drawn from: level, number, greyed state and pixel size.</summary>
internal readonly record struct TrayIconState(UsageLevel Level, int? Percent, bool Dimmed, int Size, bool Badge = false);
