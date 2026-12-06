using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AiUsage.Services;
using AiUsage.ViewModels;

namespace AiUsage.Views.Controls;

/// <summary>
/// The window's own title bar: dragging, double-click-to-collapse, the action buttons and the window menu.
/// Raises events instead of acting on the window itself, so MainWindow (or a test) decides what
/// "refresh", "settings", "minimize" and "close" actually do.
/// </summary>
public partial class TitleBar : UserControl
{
    public event EventHandler? RefreshRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? StatsRequested;
    public event EventHandler? MinimizeRequested;
    public event EventHandler? CloseRequested;
    public event EventHandler? CollapseToggleRequested;
    public event EventHandler<string>? WindowLayerRequested;

    /// <summary>A press outside a StaysOpen=False popup closes it before the button's click arrives,
    /// so a click shortly after a close is the second click of a toggle and must not reopen it.</summary>
    private const long EyeReopenGuardMs = 300;

    private readonly WindowLayerMenu _windowLayerMenu = new(Models.WindowLayers.Normal);
    private long _eyeClosedAtTicks = long.MinValue / 2;
    private bool _eyeOpenedByKeyboard;

    public static readonly DependencyProperty TitleTextProperty =
        DependencyProperty.Register(nameof(TitleText), typeof(string), typeof(TitleBar), new PropertyMetadata(AppInfo.ProductName));

    /// <summary>What a screen reader hears for the title text while <see cref="TitleText"/> shows a
    /// changing value (the main window's collapsed bar). Null (every dialog) reads the text itself.</summary>
    public static readonly DependencyProperty AutomationTitleProperty =
        DependencyProperty.Register(nameof(AutomationTitle), typeof(string), typeof(TitleBar), new PropertyMetadata(null));

    public static readonly DependencyProperty ShowEyeMenuProperty =
        DependencyProperty.Register(nameof(ShowEyeMenu), typeof(bool), typeof(TitleBar), new PropertyMetadata(true, (d, _) => ((TitleBar)d).ApplyButtonVisibility()));

    /// <summary>Whether the window menu and the title bar offer "Refresh".</summary>
    public static readonly DependencyProperty ShowRefreshProperty =
        DependencyProperty.Register(nameof(ShowRefresh), typeof(bool), typeof(TitleBar),
            new PropertyMetadata(true, (d, _) =>
            {
                var bar = (TitleBar)d;
                bar.ApplyRefreshMenuVisibility();
                bar.ApplyButtonVisibility();
            }));

    /// <summary>True while a read runs: the refresh button's glyph spins. Set by MainWindow's binding
    /// to <c>IsAnyFetching</c>, like <see cref="EyeSource"/> never through the inherited DataContext.</summary>
    public static readonly DependencyProperty IsRefreshingProperty =
        DependencyProperty.Register(nameof(IsRefreshing), typeof(bool), typeof(TitleBar),
            new PropertyMetadata(false, (d, e) => ((TitleBar)d).RefreshIcon.IsSpinning = (bool)e.NewValue));

    /// <summary>Appends the keyboard shortcut to the stats, settings and eye button tooltips. Opt-in
    /// like <see cref="ShowWindowMenu"/>: only the main widget handles those keys, so a dialog's own
    /// title bar must not promise them.</summary>
    public static readonly DependencyProperty ShowShortcutHintsProperty =
        DependencyProperty.Register(nameof(ShowShortcutHints), typeof(bool), typeof(TitleBar),
            new PropertyMetadata(false, (d, _) => ((TitleBar)d).RefreshButtonTooltips()));

    public static readonly DependencyProperty ShowSettingsProperty =
        DependencyProperty.Register(nameof(ShowSettings), typeof(bool), typeof(TitleBar), new PropertyMetadata(true));

    /// <summary>Opt-in, unlike <see cref="ShowSettings"/>: only the main widget's own title bar sets
    /// this to true - every dialog built on this same control leaves it at its default of
    /// false rather than needing its own explicit override, the reverse convention from the other
    /// Show* flags above.</summary>
    public static readonly DependencyProperty ShowStatsProperty =
        DependencyProperty.Register(nameof(ShowStats), typeof(bool), typeof(TitleBar), new PropertyMetadata(false, (d, _) => ((TitleBar)d).ApplyButtonVisibility()));

    public static readonly DependencyProperty ShowMinimizeProperty =
        DependencyProperty.Register(nameof(ShowMinimize), typeof(bool), typeof(TitleBar), new PropertyMetadata(true));

    /// <summary>Only the main widget collapses to its title bar; a dialog just ignores the second click.</summary>
    public static readonly DependencyProperty AllowCollapseProperty =
        DependencyProperty.Register(nameof(AllowCollapse), typeof(bool), typeof(TitleBar), new PropertyMetadata(true));

    /// <summary>Set by MainWindow from its own <c>_settings.Window.Collapsed</c> - this control must
    /// keep working with a <c>SettingsViewModel</c> DataContext, so it never binds this from its own
    /// inherited DataContext.</summary>
    public static readonly DependencyProperty IsCollapsedProperty =
        DependencyProperty.Register(nameof(IsCollapsed), typeof(bool), typeof(TitleBar),
            new PropertyMetadata(false, (d, _) =>
            {
                var bar = (TitleBar)d;
                bar.RefreshWindowMenuCollapseHeader();
                bar.ApplyButtonVisibility();
            }));

    /// <summary>Only the main widget gets the window menu (right-click or Alt+Space) that restores
    /// window-manager behaviour lost to <c>AllowsTransparency</c> - every dialog built on this same
    /// control leaves it at its default of False, same opt-in convention as the other Show* flags.</summary>
    public static readonly DependencyProperty ShowWindowMenuProperty =
        DependencyProperty.Register(nameof(ShowWindowMenu), typeof(bool), typeof(TitleBar), new PropertyMetadata(false));

    /// <summary>The eye button's accessible name reads <c>EyeButtonAccessibleName</c> off this property
    /// instead of the inherited DataContext: <c>SettingsWindow</c> reuses this control with a
    /// <c>SettingsViewModel</c> DataContext that has no such member. Set from
    /// <c>MainWindow.xaml</c> only (<c>EyeSource="{Binding}"</c>); <c>SettingsWindow</c> leaves it
    /// null and the eye button stays hidden there anyway (<see cref="ShowEyeMenu"/>).</summary>
    public static readonly DependencyProperty EyeSourceProperty =
        DependencyProperty.Register(nameof(EyeSource), typeof(object), typeof(TitleBar),
            new PropertyMetadata(null, (d, e) => ((TitleBar)d).OnEyeSourceChanged(e.OldValue, e.NewValue)));

    public string TitleText
    {
        get => (string)GetValue(TitleTextProperty);
        set => SetValue(TitleTextProperty, value);
    }

    public string? AutomationTitle
    {
        get => (string?)GetValue(AutomationTitleProperty);
        set => SetValue(AutomationTitleProperty, value);
    }

    public bool ShowEyeMenu
    {
        get => (bool)GetValue(ShowEyeMenuProperty);
        set => SetValue(ShowEyeMenuProperty, value);
    }

    public bool ShowRefresh
    {
        get => (bool)GetValue(ShowRefreshProperty);
        set => SetValue(ShowRefreshProperty, value);
    }

    public bool IsRefreshing
    {
        get => (bool)GetValue(IsRefreshingProperty);
        set => SetValue(IsRefreshingProperty, value);
    }

    public bool ShowShortcutHints
    {
        get => (bool)GetValue(ShowShortcutHintsProperty);
        set => SetValue(ShowShortcutHintsProperty, value);
    }

    public bool ShowSettings
    {
        get => (bool)GetValue(ShowSettingsProperty);
        set => SetValue(ShowSettingsProperty, value);
    }

    public bool ShowStats
    {
        get => (bool)GetValue(ShowStatsProperty);
        set => SetValue(ShowStatsProperty, value);
    }

    public bool ShowMinimize
    {
        get => (bool)GetValue(ShowMinimizeProperty);
        set => SetValue(ShowMinimizeProperty, value);
    }

    public bool AllowCollapse
    {
        get => (bool)GetValue(AllowCollapseProperty);
        set => SetValue(AllowCollapseProperty, value);
    }

    public bool IsCollapsed
    {
        get => (bool)GetValue(IsCollapsedProperty);
        set => SetValue(IsCollapsedProperty, value);
    }

    public bool ShowWindowMenu
    {
        get => (bool)GetValue(ShowWindowMenuProperty);
        set => SetValue(ShowWindowMenuProperty, value);
    }

    public object? EyeSource
    {
        get => GetValue(EyeSourceProperty);
        set => SetValue(EyeSourceProperty, value);
    }

    public TitleBar()
    {
        InitializeComponent();
        // Right after "Refresh", the first entry of the menu.
        WindowMenu.Items.Insert(1, _windowLayerMenu.Header);
        _windowLayerMenu.Chosen += (_, layer) => WindowLayerRequested?.Invoke(this, layer);
        RefreshWindowMenuCollapseHeader();
        RefreshButtonTooltips();
        ApplyButtonVisibility();
        // The collapse entry's header is set from code (a context menu cannot reach IsCollapsed
        // through a RelativeSource binding), so it has to follow a language switch by hand. A weak
        // subscription, so the long-lived localization service never keeps a closed dialog alive.
        PropertyChangedEventManager.AddHandler(LocalizationService.Instance, Localization_PropertyChanged, "Item[]");
        PostAtInputPriority = work => Dispatcher.BeginInvoke(DispatcherPriority.Input, work);
        Loaded += (_, _) => AttachToWindow();
        Unloaded += (_, _) => DetachFromWindow();
    }

    /// <summary>Re-tests which element is under the real cursor. A minimized or hidden window gets no
    /// mouse-leave, so a button stays "hovered" until the pointer moves; swapped out by tests.</summary>
    internal Action SynchronizeMouse { get; set; } = Mouse.Synchronize;

    /// <summary>Queues work behind the input that is already pending; swapped out by tests.</summary>
    internal Action<Action> PostAtInputPriority { get; set; } = null!;

    private Window? _hostWindow;

    internal bool IsWatchingWindow => _hostWindow is not null;

    private void AttachToWindow() => AttachToWindow(Window.GetWindow(this));

    internal void AttachToWindow(Window? window)
    {
        DetachFromWindow();
        _hostWindow = window;
        if (_hostWindow is null)
            return;
        _hostWindow.StateChanged += HostWindow_Changed;
        _hostWindow.Activated += HostWindow_Changed;
        _hostWindow.IsVisibleChanged += HostWindow_VisibleChanged;
    }

    internal void DetachFromWindow()
    {
        if (_hostWindow is null)
            return;
        _hostWindow.StateChanged -= HostWindow_Changed;
        _hostWindow.Activated -= HostWindow_Changed;
        _hostWindow.IsVisibleChanged -= HostWindow_VisibleChanged;
        _hostWindow = null;
    }

    private void HostWindow_Changed(object? sender, EventArgs e) =>
        PostAtInputPriority(() => SynchronizeMouse());

    private void HostWindow_VisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => HostWindow_Changed(sender, EventArgs.Empty);

    private void Localization_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The service is shared; a language switch raised on another thread reaches this bar on its own.
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() =>
            {
                RefreshWindowMenuCollapseHeader();
                RefreshButtonTooltips();
                _windowLayerMenu.RefreshText();
            });
            return;
        }

        RefreshWindowMenuCollapseHeader();
        RefreshButtonTooltips();
        _windowLayerMenu.RefreshText();
    }

    /// <summary>The tooltip with its shortcut in parentheses, e.g. "Token usage (Ctrl+T)".</summary>
    internal static string WithShortcut(string text, string shortcut) =>
        LocalizationService.Instance.Format("TitleBar.WithShortcut", text, shortcut);

    /// <summary>A shortcut as shown to the user, the modifier named in the active language:
    /// <c>Shortcut(ModifierKeys.Control, "T")</c> reads "Ctrl+T" in English and "Strg+T" in German.</summary>
    internal static string Shortcut(ModifierKeys modifiers, string key)
    {
        var loc = LocalizationService.Instance;
        var text = key;
        if (modifiers.HasFlag(ModifierKeys.Alt))
            text = loc["Key.Alt"] + "+" + text;
        if (modifiers.HasFlag(ModifierKeys.Control))
            text = loc["Key.Ctrl"] + "+" + text;
        return text;
    }

    /// <summary>The stats, settings and eye tooltips are set from code: the shortcut part is built
    /// from the active language's modifier names and follows a language switch like the other
    /// code-set texts here.</summary>
    private void RefreshButtonTooltips()
    {
        if (StatsButton is null)
            return;
        var loc = LocalizationService.Instance;
        StatsButton.ToolTip = Tip(loc["Tray.Stats"], Shortcut(ModifierKeys.Control, "T"));
        SettingsButton.ToolTip = Tip(loc["Tray.Settings"], Shortcut(ModifierKeys.Control, ","));
        EyeButton.ToolTip = Tip(loc["Eye.Menu"], Shortcut(ModifierKeys.Control, "L"));
        RefreshButton.ToolTip = Tip(loc["Action.RefreshNow"], Shortcut(ModifierKeys.None, "F5"));
    }

    private string Tip(string text, string shortcut) => ShowShortcutHints ? WithShortcut(text, shortcut) : text;

    private void TitleArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // A press inside the eye popup bubbles here through the popup's logical parent; it must not
        // drag the window (and close the popup) just because it missed a button in there.
        if (EyePopup.IsOpen && EyePopup.Child is { } popupChild
            && e.OriginalSource is DependencyObject source && IsInside(popupChild, source))
            return;

        if (e.ClickCount == 2)
        {
            if (AllowCollapse)
                CollapseToggleRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        try
        {
            Window.GetWindow(this)?.DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button was already released by the time DragMove ran (fast click, or
            // another window stole capture); WPF throws instead of just no-op-ing.
        }
    }

    /// <summary>True when <paramref name="node"/> is <paramref name="root"/> or below it, walking the
    /// visual parent and, for text elements that have none, the logical one.</summary>
    internal static bool IsInside(DependencyObject root, DependencyObject node)
    {
        for (DependencyObject? current = node; current is not null;
             current = current is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                 ? System.Windows.Media.VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, root))
                return true;
        }
        return false;
    }

    private void RefreshMenuItem_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke(this, EventArgs.Empty);

    private void ApplyRefreshMenuVisibility()
    {
        if (RefreshMenuItem is null)
            return;
        RefreshMenuItem.Visibility = ShowRefresh ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Follows the hidden count of the new source (weakly, so a long-lived view model never
    /// keeps a closed bar alive) and redraws the eye icon.</summary>
    private void OnEyeSourceChanged(object? oldSource, object? newSource)
    {
        if (oldSource is IHiddenCountSource previous)
            PropertyChangedEventManager.RemoveHandler(previous, EyeSource_HiddenCountChanged, nameof(IHiddenCountSource.HiddenCount));
        if (newSource is IHiddenCountSource current)
            PropertyChangedEventManager.AddHandler(current, EyeSource_HiddenCountChanged, nameof(IHiddenCountSource.HiddenCount));
        UpdateEyeIcon();
    }

    private void EyeSource_HiddenCountChanged(object? sender, PropertyChangedEventArgs e) => UpdateEyeIcon();

    /// <summary>The plain eye, crossed out as soon as a provider is hidden; nothing hidden or no source
    /// reads as the plain eye.</summary>
    private void UpdateEyeIcon()
    {
        if (EyeIcon is null)
            return;
        var anyHidden = EyeSource is IHiddenCountSource { HiddenCount: > 0 };
        EyeIcon.Data = (Geometry)FindResource(anyHidden ? "Icon.EyeOff" : "Icon.Eye");
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Eye, refresh and stats each need their own flag and an expanded bar: collapsed, only the
    /// title, minimize and close remain (settings keeps following its flag).</summary>
    private void ApplyButtonVisibility()
    {
        if (EyeButton is null)
            return;
        EyeButton.Visibility = ShowEyeMenu && !IsCollapsed ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.Visibility = ShowRefresh && !IsCollapsed ? Visibility.Visible : Visibility.Collapsed;
        StatsButton.Visibility = ShowStats && !IsCollapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private void StatsButton_Click(object sender, RoutedEventArgs e) => StatsRequested?.Invoke(this, EventArgs.Empty);

    private void CollapseMenuItem_Click(object sender, RoutedEventArgs e) => CollapseToggleRequested?.Invoke(this, EventArgs.Empty);

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => MinimizeRequested?.Invoke(this, EventArgs.Empty);

    private void CloseButton_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Refuses the window menu entirely for every window that leaves
    /// <see cref="ShowWindowMenu"/> at its default - a dialog built on this same control never shows
    /// entries (snap, window level) that make no sense for it.</summary>
    private void TitleGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (!ShowWindowMenu)
            e.Handled = true;
    }

    /// <summary>Opens the providers and layout popup from the keyboard (Ctrl+L), the same way a
    /// keyboard click on the eye button would. Does nothing where the eye button is hidden.</summary>
    internal void OpenEyeMenu()
    {
        if (!ShowEyeMenu || IsCollapsed || EyePopup.IsOpen)
            return;
        _eyeOpenedByKeyboard = true;
        EyePopup.IsOpen = true;
    }

    /// <summary>The Alt+Space equivalent MainWindow's PreviewKeyDown calls - the standard Windows
    /// accelerator for a window's system menu, which a frameless window never gets for free.</summary>
    internal void OpenWindowMenu()
    {
        if (!ShowWindowMenu)
            return;
        WindowMenu.PlacementTarget = this;
        WindowMenu.IsOpen = true;
    }

    /// <summary>Set by MainWindow only - keeps the window menu's checked level in sync when it changes
    /// from the tray or Settings instead of from this menu itself.</summary>
    internal void SetWindowLayer(string layer) => _windowLayerMenu.Select(layer);

    private void RefreshWindowMenuCollapseHeader()
    {
        if (CollapseMenuItem is null)
            return;
        var loc = LocalizationService.Instance;
        CollapseMenuItem.Header = IsCollapsed ? loc["TitleBar.Expand"] : loc["TitleBar.Collapse"];
    }

    internal static bool ShouldOpenEyePopup(bool isOpen, long msSinceClose) =>
        !isOpen && msSinceClose > EyeReopenGuardMs;

    private void EyePopup_Closed(object? sender, EventArgs e) => _eyeClosedAtTicks = Environment.TickCount64;

    private void EyeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ShouldOpenEyePopup(EyePopup.IsOpen, Environment.TickCount64 - _eyeClosedAtTicks))
            return;
        _eyeOpenedByKeyboard = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        EyePopup.IsOpen = true;
    }

    // Opened by keyboard, the first row takes focus so the arrow keys and Tab work at once. Opened
    // by mouse, the panel itself takes focus instead: Escape and Tab still work, but no row shows
    // the keyboard focus highlight the mouse user never asked for.
    private void EyePopup_Opened(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_eyeOpenedByKeyboard)
                FindFirstButton(EyePopupContent)?.Focus();
            else
                EyePopupContent.Focus();
        }));

    private void EyePopup_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        EyePopup.IsOpen = false;
        EyeButton.Focus();
        e.Handled = true;
    }

    private static System.Windows.Controls.Button? FindFirstButton(DependencyObject? root)
    {
        if (root is null)
            return null;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Button button)
                return button;
            if (FindFirstButton(child) is { } found)
                return found;
        }
        return null;
    }
}
