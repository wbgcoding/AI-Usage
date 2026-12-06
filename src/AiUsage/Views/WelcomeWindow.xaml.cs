using System.Windows;
using System.Windows.Input;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;

namespace AiUsage.Views;

/// <summary>
/// Shown once, right after the very first start on a fresh profile (see
/// <see cref="StartupMode.ShouldShowWelcome"/>) - before the window fills with placeholder tiles,
/// this explains what the widget does and offers a direct path to sign in. The provider rows bind
/// straight to MainWindow's own tile view models and their existing RunAction/SignOut commands
/// (already wired to the real sign-in flow in MainWindow's constructor), so there is no second
/// sign-in path to keep working. Has no <see cref="Models.AppSettings"/> reference of its own - the
/// opacity mode comes from <see cref="WindowOpacity.CurrentPercent"/>,
/// already synced by App.xaml.cs before the window is constructed.
/// </summary>
public partial class WelcomeWindow : Window
{
    /// <param name="tiles">The providers to list.</param>
    /// <param name="offerAutostart">Shows the "Start with Windows" box (ticked); pass false when the
    /// app already starts with Windows.</param>
    public WelcomeWindow(IEnumerable<ProviderTileViewModel> tiles, bool offerAutostart)
    {
        InitializeComponent();
        AutostartCheck.Visibility = offerAutostart ? Visibility.Visible : Visibility.Collapsed;
        WindowChromeNative.Bootstrap(this);
        TitleBarControl.TitleText = LocalizationService.Instance["Welcome.Title"];
        var rows = tiles.Select(tile => new WelcomeRow(tile)).ToList();
        ProviderList.ItemsSource = rows;
        // The tiles belong to the main window and outlive this one: the rows let go of them on close.
        Closed += (_, _) => rows.ForEach(row => row.Dispose());
        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;
        Closed += (_, _) => LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;

        // Esc closes dialogs, keyboard-only throughout - same contract as every other window built
        // on this chrome (ConfirmWindow, CrashWindow).
        PreviewKeyDown += (_, e) => { if (EscapeKey.ClosesWindow(e)) Close(); };
        Loaded += WelcomeWindow_Loaded;
    }

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => TitleBarControl.TitleText = LocalizationService.Instance["Welcome.Title"]);
            return;
        }

        TitleBarControl.TitleText = LocalizationService.Instance["Welcome.Title"];
    }

    /// <summary>Centres on whichever monitor the mouse is on right now - the same recovery-position
    /// logic MainWindow's own "bring window back" tray entry uses. Done on Loaded rather than in the
    /// constructor: with a fixed width and SizeToContent="Height", ActualHeight only reflects the
    /// real, wrapped text height once the first layout pass has run.</summary>
    private void WelcomeWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var (cursorX, cursorY) = NativeMonitors.CursorPositionInWorkAreaUnits();
        var monitors = NativeMonitors.WorkAreas();
        var primary = WindowPlacementService.PrimaryOf(monitors);

        var resolved = WindowPlacementService.CenterOnCursorMonitor(cursorX, cursorY, ActualWidth, ActualHeight, monitors, primary);
        // At high scaling the text can be taller than the screen: the window then stops at the work
        // area and the provider list scrolls, so the start button stays reachable.
        MaxHeight = resolved.Height;
        Left = resolved.Left;
        Top = resolved.Top;
    }

    private void TitleBarControl_CloseRequested(object? sender, EventArgs e) => Close();

    /// <summary>True when the window was closed with Done while the autostart box was offered and
    /// ticked. The close button and Esc never choose it.</summary>
    public bool AutostartChosen { get; private set; }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        AutostartChosen = AutostartCheck.Visibility == Visibility.Visible && AutostartCheck.IsChecked == true;
        Close();
    }

    /// <summary>Carries out the autostart choice of a closed welcome window: enables it for
    /// <paramref name="exePath"/> and mirrors it in the settings (the registry stays the source of
    /// truth). Returns whether autostart was switched on; a refused write leaves everything as it was.</summary>
    internal static bool ApplyAutostartChoice(bool chosen, AppSettings settings, string? exePath, Func<string, bool> enable)
    {
        if (!chosen || exePath is null || !enable(exePath))
            return false;
        settings.Autostart = true;
        return true;
    }
}

/// <summary>One provider row of the welcome window: the tile itself plus what only this window adds,
/// the "found" mark for a provider that already reads and a muted hint for the two that depend on
/// another tool. Re-raises its own flags whenever the tile's status or sign-in state moves, so the
/// row flips to "Found" the moment a sign-in started from here succeeds.</summary>
public sealed class WelcomeRow : System.ComponentModel.INotifyPropertyChanged, IDisposable
{
    public WelcomeRow(ProviderTileViewModel tile)
    {
        Tile = tile;
        tile.PropertyChanged += OnTileChanged;
        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;
    }

    // The hint and the button's spoken name are texts, so a language switch re-raises them.
    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        PropertyChanged?.Invoke(this, new(nameof(Hint)));
        PropertyChanged?.Invoke(this, new(nameof(HasHint)));
        PropertyChanged?.Invoke(this, new(nameof(SignInAutomationName)));
    }

    private void OnTileChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProviderTileViewModel.Status) or nameof(ProviderTileViewModel.ShowSignIn)
            or nameof(ProviderTileViewModel.ActionLabelText) or nameof(ProviderTileViewModel.HasAction))
        {
            PropertyChanged?.Invoke(this, new(nameof(IsFound)));
            PropertyChanged?.Invoke(this, new(nameof(ShowSignIn)));
            PropertyChanged?.Invoke(this, new(nameof(SignInAutomationName)));
        }
    }

    /// <summary>Stops listening to the tile, which lives on after the welcome window is closed.</summary>
    public void Dispose()
    {
        Tile.PropertyChanged -= OnTileChanged;
        LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public ProviderTileViewModel Tile { get; }

    /// <summary>The provider already delivers numbers (fresh or merely out of date).</summary>
    public bool IsFound => Tile.Status is ProviderStatus.Ok or ProviderStatus.Stale;

    /// <summary>The row's button runs the tile's own action, so a tile without one (Copilot before
    /// the GitHub CLI is signed in: the hint says what to do) shows no button rather than an empty one.</summary>
    public bool ShowSignIn => !IsFound && Tile.ShowSignIn && Tile.HasAction;

    /// <summary>Every row's button reads the same, so a screen reader also hears whose it is.</summary>
    public string SignInAutomationName =>
        LocalizationService.Instance.Format("Format.LabelValue", Tile.DisplayName, Tile.ActionLabelText ?? "");

    public string? Hint => HintFor(Tile.RealProviderId);

    public bool HasHint => Hint is not null;

    /// <summary>The muted extra line for a provider that depends on another tool, null for the rest.</summary>
    public static string? HintFor(string providerId) => providerId switch
    {
        "copilot" => LocalizationService.Instance["Welcome.CopilotHint"],
        _ => null,
    };
}
