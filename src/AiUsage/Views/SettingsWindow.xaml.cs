using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AiUsage.Providers;
using AiUsage.Providers.LocalLogin;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using AiUsage.Views.Controls;

namespace AiUsage.Views;

/// <summary>
/// The Settings window. Everything testable lives in
/// <see cref="SettingsViewModel"/>; this code-behind only owns what genuinely needs a live window or
/// an OS-level side effect (the reset confirmation dialog, the About section, and Claude's
/// sign-in/out - the same split MainWindow.xaml.cs already uses for tray/window glue).
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private string? _aboutReleaseUrl;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        // The status line entry needs this program's own path; without one the copy button stays off.
        CopyStatusLineButton.IsEnabled = Environment.ProcessPath is not null;
        WindowChromeNative.Bootstrap(this);
        _viewModel.Main.CopilotLoginChoiceRequested += Main_CopilotLoginChoiceRequested;
        _viewModel.ConfirmRemoveAccount = ConfirmRemoveAccount;

        DataContext = _viewModel;
        Width = _viewModel.SettingsWidth;

        // Esc closes dialogs, keyboard-only throughout.
        PreviewKeyDown += (_, e) =>
        {
            if (!EscapeKey.ClosesWindow(e))
                return;
            // Handled, so a focused hotkey box never sees the Escape that closes the window.
            e.Handled = true;
            Close();
        };

        // The owner is applied after the constructor returns, so the work area this window will
        // actually appear on is only known once it is about to show.
        Loaded += SettingsWindow_Loaded;
        Closed += (_, _) => _viewModel.Main.CopilotLoginChoiceRequested -= Main_CopilotLoginChoiceRequested;

        InitializeAboutSection();

        // The About page is filled from code with resolved strings and brushes, so a language or theme
        // switch while this window is open has to rebuild it.
        LocalizationService.Instance.PropertyChanged += OnLocalizationChanged;
        ThemeService.Applied += OnAboutInputsChanged;
        // A background check can find an update while this window is open.
        _viewModel.Main.Update.PropertyChanged += OnUpdateNoticeChanged;
        Closed += (_, _) =>
        {
            LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
            ThemeService.Applied -= OnAboutInputsChanged;
            _viewModel.Main.Update.PropertyChanged -= OnUpdateNoticeChanged;
            _highlightTimer?.Stop();
            _viewModel.ClearAccountHighlight();
        };
    }

    /// <summary>How long the account block keeps its accent border after the tile menu sent the user to it.</summary>
    internal static readonly TimeSpan AccountHighlightDuration = TimeSpan.FromSeconds(2);

    private System.Windows.Threading.DispatcherTimer? _highlightTimer;

    /// <summary>Opens the Providers category at one account: scrolls its block into view and marks it for
    /// two seconds. Does nothing for an account that is no longer listed.</summary>
    internal void ShowAccount(string accountKey)
    {
        if (!_viewModel.ShowAccount(accountKey))
            return;

        // The category switch lays the Providers card out first; only then does the block have a place to scroll to.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (ProviderSettingsList.ItemContainerGenerator.ContainerFromItem(
                    _viewModel.Main.Tiles.FirstOrDefault(tile => tile.ProviderId == accountKey)) is FrameworkElement block)
                block.BringIntoView();
        });

        _highlightTimer?.Stop();
        _highlightTimer = new System.Windows.Threading.DispatcherTimer { Interval = AccountHighlightDuration };
        _highlightTimer.Tick += (_, _) =>
        {
            _highlightTimer?.Stop();
            _viewModel.ClearAccountHighlight();
        };
        _highlightTimer.Start();
    }

    private void OnUpdateNoticeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(UpdateNoticeViewModel.HasUpdate) or nameof(UpdateNoticeViewModel.AvailableVersion)))
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ApplyAboutUpdateStatus);
            return;
        }

        ApplyAboutUpdateStatus();
    }

    // Only the indexer change a language switch raises (or a whole-object change) rebuilds the page.
    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != "Item[]")
            return;

        OnAboutInputsChanged(sender, e);
    }

    private void OnAboutInputsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshAboutSection);
            return;
        }

        RefreshAboutSection();
    }

    /// <summary>Rebuilds every part of the About page that holds a resolved string or brush, keeping
    /// the provider groups that are open.</summary>
    internal void RefreshAboutSection()
    {
        var openGroups = AboutReadLocationsPanel.Children.OfType<System.Windows.Controls.StackPanel>()
            .Select(group => group.Children.Count > 1 && group.Children[1].Visibility == Visibility.Visible)
            .ToList();

        AboutReadLocationsPanel.Children.Clear();
        FillAboutStaticTexts();
        BuildAboutReadLocationsList();
        FillAboutHelp();
        FillAboutContacts();

        var groups = AboutReadLocationsPanel.Children.OfType<System.Windows.Controls.StackPanel>().ToList();
        for (var i = 0; i < groups.Count && i < openGroups.Count; i++)
        {
            if (openGroups[i] && groups[i].Children[0] is System.Windows.Controls.Button header)
                header.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }

        ApplyAboutUpdateStatus();
    }


    private void TitleBarControl_CloseRequested(object? sender, EventArgs e) => Close();

    /// <summary>A text box that only writes back when it loses focus (the account name) never
    /// loses it when the window closes under it (Esc, Alt+F4, the title bar), so its pending text is
    /// written here, before the window goes away.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (FocusManager.GetFocusedElement(this) is TextBox box
            && box.GetBindingExpression(TextBox.TextProperty) is { ParentBinding.Mode: System.Windows.Data.BindingMode.TwoWay } binding)
            binding.UpdateSource();

        base.OnClosing(e);
    }

    /// <summary>Turns the next key combination pressed while the capture box is focused into the
    /// stored hotkey text - a key without Ctrl, Alt or Win held (Shift alone is enough for F1-F24) is
    /// refused with Settings.HotkeyNeedsModifier instead of being written, since such a global hotkey
    /// would grab that key everywhere.</summary>
    private void HotkeyCaptureBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        // Tab and Shift+Tab stay focus navigation, so a keyboard user can always leave the box;
        // only a Tab combined with Ctrl, Alt or Win is taken as a hotkey.
        if (key == Key.Tab && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
            return;

        // Escape is never a hotkey and never a missing-modifier mistake.
        if (key == Key.Escape)
            return;

        e.Handled = true;
        if (IsModifierOnly(key))
            return;

        if (!GlobalHotkey.HasRequiredModifier(Keyboard.Modifiers, key))
        {
            _viewModel.Main.HotkeyNeedsModifier = true;
            return;
        }

        _viewModel.Main.HotkeyNeedsModifier = false;
        _viewModel.Main.HotkeyText = GlobalHotkey.Format(Keyboard.Modifiers, key);
    }

    private static bool IsModifierOnly(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    private void SettingsWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var anchor = Owner ?? this;
        // By handle first: with mixed scaling the per-monitor areas overlap.
        var current = MainWindow.PickArea(
            NativeMonitors.WorkAreas(),
            NativeMonitors.DeviceNameOfWindow(new System.Windows.Interop.WindowInteropHelper(anchor).Handle),
            new WindowRect(anchor.Left, anchor.Top, anchor.Width, anchor.Height));

        if (current.Height > 0)
            MaxHeight = current.Height;
        if (current.Width > 0)
            MaxWidth = current.Width;

        // CenterOwner next to an edge-docked widget can leave the window partly off-screen.
        UpdateLayout();
        WindowPlacementService.ClampIntoArea(this, current);
    }

    /// <summary>A drag on the top or bottom edge sets <see cref="Window.SizeToContent"/> to Manual;
    /// reset it to Height only then, so the next category fits again. Toggling it unconditionally
    /// captures the previous category's height.</summary>
    private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SizeToContent != SizeToContent.Height)
            SizeToContent = SizeToContent.Height;

        // The About page lists every account's read source; an account added or a source that
        // changed while this window was open shows up the next time the page is opened.
        if (IsLoaded && CategoryList.SelectedValue as string == "About")
            RefreshAboutSection();
    }

    private void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var (width, left) = WindowEdgeResize.FromNearEdge(ActualWidth, Left, e.HorizontalChange, MinWidth, MaxWidth);
        WindowEdgeResize.MoveAndResize(this, left, Top, width, Height);
    }

    private void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Width = WindowEdgeResize.FromFarEdge(ActualWidth, Left, e.HorizontalChange, MinWidth, MaxWidth).Size;
    }

    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e) =>
        _viewModel.SaveSettingsWidth(Width);

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        var loc = LocalizationService.Instance;
        var confirmWindow = new ConfirmWindow(
            loc["Settings.ResetButton"],
            loc["Settings.ResetConfirm"],
            loc["Settings.ResetButton"],
            loc["Action.Cancel"],
            isDestructive: true,
            showExtraOption: true,
            extraOptionText: loc["Settings.ResetAlsoHistory"]);
        OwnerWindowResolver.ApplyOwner(confirmWindow, this);

        if (confirmWindow.ShowDialog() == true)
            _viewModel.ResetToDefaults(confirmWindow.ExtraOptionChecked);
    }

    /// <summary>Asks before an account is removed: its sign-in in this app is deleted, its recorded
    /// history only when the box is ticked. Cancel (or closing the dialog) removes nothing.</summary>
    private (bool Confirmed, bool AlsoHistory) ConfirmRemoveAccount()
    {
        var loc = LocalizationService.Instance;
        var confirmWindow = new ConfirmWindow(
            loc["Settings.RemoveAccount"],
            loc["Settings.RemoveAccount.Confirm"],
            loc["Settings.RemoveAccount"],
            loc["Action.Cancel"],
            isDestructive: true,
            showExtraOption: true,
            extraOptionText: loc["Settings.RemoveAccount.AlsoHistory"]);
        OwnerWindowResolver.ApplyOwner(confirmWindow, this);

        var confirmed = confirmWindow.ShowDialog() == true;
        return (confirmed, confirmed && confirmWindow.ExtraOptionChecked);
    }

    /// <summary>Copilot's "add account" has no web session to sign into, so
    /// <see cref="MainViewModel.AddAccount"/> raises this instead of opening one directly: an empty
    /// candidate list means nothing more to offer (informational only), otherwise each already
    /// signed-in GitHub login is offered in turn as a plain yes/no confirmation - declining moves to
    /// the next, accepting one finishes the add and stops. Reuses <see cref="ConfirmWindow"/> instead
    /// of a new list-picker window, since this is the only place that ever needs to choose among more
    /// than one candidate.</summary>
    private void Main_CopilotLoginChoiceRequested(object? sender, IReadOnlyList<string> candidates)
    {
        var loc = LocalizationService.Instance;
        if (candidates.Count == 0)
        {
            var info = new ConfirmWindow(
                loc["Settings.AddAccount"], loc["Settings.Copilot.NoCandidates"], loc["Action.Ok"], "");
            OwnerWindowResolver.ApplyOwner(info, this);
            info.ShowDialog();
            return;
        }

        foreach (var login in candidates)
        {
            var confirm = new ConfirmWindow(
                loc["Settings.AddAccount"],
                loc.Format("Settings.Copilot.ConfirmLogin", login),
                loc["Settings.AddAccount"],
                loc["Action.Cancel"]);
            OwnerWindowResolver.ApplyOwner(confirm, this);
            if (confirm.ShowDialog() == true)
            {
                _viewModel.Main.FinishAddingCopilotAccount(login);
                return;
            }
        }
    }

    /// <summary>Same branch MainWindow.xaml.cs's own WireSignIn makes from a tile's action button,
    /// with this window as the owner instead - <see cref="WebSignInFlow.Open"/> blocks the whole call
    /// (ShowDialog is modal), so disabling the clicked button around it is only there for the brief
    /// moment before the sign-in window actually opens.</summary>
    private void SignIn_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.DataContext is not ProviderTileViewModel tile)
            return;

        var spinner = button.FindName("SignInSpinner") as UIElement;
        button.IsEnabled = false;
        StartSpin(spinner);
        try
        {
            if (tile.LocalOnly)
                return;
            if (!tile.SupportsInAppSignIn)
            {
                // Copilot: no web session of its own, it reads the GitHub CLI's sign-in - see
                // MainWindow.WireSignIn's own branch for an account read through another tool.
                if (WebSignInFlow.OfferGitHubCliIfMissing(this, tile.RealProviderId))
                    return;
                _viewModel.Main.Reconnect(tile.ProviderId);
                return;
            }

            WebSignInFlow.Open(this, ProviderRegistry.WebSessionFor(tile.ProviderId),
                signedIn => _viewModel.Main.CompleteSignIn(tile.ProviderId, signedIn));
        }
        finally
        {
            StopSpin(spinner);
            button.IsEnabled = true;
        }
    }

    /// <summary>Opens the Claude Console's sign-in for this Claude account; the balance is read right
    /// after the window closes.</summary>
    private void ConsoleSignIn_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.DataContext is not ProviderTileViewModel tile || tile.LocalOnly)
            return;

        button.IsEnabled = false;
        try
        {
            WebSignInFlow.Open(this, ProviderRegistry.ConsoleSessionFor(tile.ProviderId),
                _ => _viewModel.Main.CompleteConsoleSignIn(tile.ProviderId));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>Signs out of the Claude Console only: its own browser profile and the balance it read go,
    /// the Claude sign-in of the account stays. The button stays disabled for the whole await.</summary>
    private async void ConsoleSignOut_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.DataContext is not ProviderTileViewModel tile || tile.LocalOnly)
            return;

        button.IsEnabled = false;
        try
        {
            await _viewModel.Main.SignOutConsoleAsync(tile.ProviderId);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>The same sign-out the tile starts (<see cref="MainViewModel.SignOutFromUiAsync"/>); the
    /// button stays disabled and the spinner stays up for the whole await, so a second click cannot start a second sign-out for the same
    /// account while the first is still clearing its browser profile.</summary>
    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.DataContext is not ProviderTileViewModel tile || _viewModel.Main.IsSigningOut(tile.ProviderId))
            return;

        var spinner = button.FindName("SignOutSpinner") as UIElement;
        button.IsEnabled = false;
        StartSpin(spinner);
        try
        {
            await _viewModel.Main.SignOutFromUiAsync(tile.ProviderId);
        }
        finally
        {
            StopSpin(spinner);
            button.IsEnabled = true;
        }
    }

    /// <summary>Shows the refresh glyph next to a sign-in or sign-out button and lets it turn; the
    /// glyph itself stays still when Windows has animations turned off.</summary>
    private static void StartSpin(UIElement? spinner)
    {
        if (spinner is not RefreshGlyph glyph)
            return;

        glyph.Visibility = Visibility.Visible;
        glyph.IsSpinning = true;
    }

    private static void StopSpin(UIElement? spinner)
    {
        if (spinner is not RefreshGlyph glyph)
            return;

        glyph.IsSpinning = false;
        glyph.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Fills the About category panel once: product name, version, links, read locations and update
    /// status (see AppInfo) - nothing here duplicates a literal AppInfo already carries.
    /// </summary>
    private void InitializeAboutSection()
    {
        FillAboutStaticTexts();
        BuildAboutReadLocationsList();
        FillAboutHelp();
        FillAboutContacts();

        _ = ShowAboutUpdateStatusAsync();
    }

    private void AboutContactsExpander_Expanded(object sender, RoutedEventArgs e) => FillAboutContacts();

    /// <summary>The "Contacted today" list: under one heading per provider (in tile order, the app's own
    /// traffic last) one line per address, the most recent first. Read from the in-memory log each time
    /// the card is opened or rebuilt, never stored.</summary>
    private void FillAboutContacts()
    {
        AboutContactsList.Children.Clear();
        var loc = LocalizationService.Instance;
        var groups = ContactGroups(NetworkActivityLog.Shared.Snapshot(),
            ProviderRegistry.Kinds.Select(kind => (kind.Id, kind.DisplayName)), loc);
        if (groups.Count == 0)
            groups = [new ContactGroup("", [loc["About.Contacts.None"]])];

        foreach (var group in groups)
        {
            if (group.Title.Length > 0)
            {
                var heading = new TextBlock
                {
                    Text = group.Title,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, AboutContactsList.Children.Count == 0 ? 0 : 8, 0, 4),
                };
                heading.SetResourceReference(TextBlock.FontSizeProperty, "Font.Size.Small");
                AboutContactsList.Children.Add(heading);
            }

            foreach (var line in group.Lines)
            {
                // Resource references, not one-time lookups: a theme switch while the card is open restyles the lines.
                var text = new TextBlock
                {
                    Text = line,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4),
                };
                text.SetResourceReference(TextBlock.FontSizeProperty, "Font.Size.Small");
                text.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
                AboutContactsList.Children.Add(text);
            }
        }
    }

    /// <summary>One display line per contact: "host: 3 times, last at 14:05", or "host: once, at 14:05".</summary>
    internal static IReadOnlyList<string> ContactLines(IEnumerable<ContactEntry> entries, LocalizationService loc) =>
        entries.Select(entry => loc.Format(entry.Count == 1 ? "About.Contacts.Once" : "About.Contacts.Line",
            entry.Host, entry.Count, entry.LastLocal.ToString("t", System.Globalization.CultureInfo.CurrentCulture))).ToList();

    /// <summary>One block of the contact list: a provider's name (or the app's own) and its lines.</summary>
    internal sealed record ContactGroup(string Title, IReadOnlyList<string> Lines);

    /// <summary>The contacts sorted under the provider they were made for: one group per provider in
    /// <paramref name="providers"/> order (its id and display name, from the provider definitions) that has
    /// any, then the app's own group (updates, price lists, exchange rate) with every contact filed under no
    /// known provider. A host an app-own group and an unknown group share is listed once. Empty groups
    /// are left out.</summary>
    internal static IReadOnlyList<ContactGroup> ContactGroups(
        IEnumerable<ContactEntry> entries, IEnumerable<(string Id, string Name)> providers, LocalizationService loc)
    {
        var all = entries.ToList();
        var known = providers.ToList();
        var groups = new List<ContactGroup>();
        foreach (var (id, name) in known)
        {
            var own = all.Where(entry => string.Equals(entry.Group, id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (own.Count > 0)
                groups.Add(new ContactGroup(name, ContactLines(own, loc)));
        }

        var app = all
            .Where(entry => !known.Any(provider => string.Equals(entry.Group, provider.Id, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(entry => entry.Host, StringComparer.Ordinal)
            .Select(host => new ContactEntry(host.Key, host.Sum(entry => entry.Count), host.Max(entry => entry.LastLocal)))
            .OrderByDescending(entry => entry.LastLocal)
            .ThenBy(entry => entry.Host, StringComparer.Ordinal)
            .ToList();
        if (app.Count > 0)
            groups.Add(new ContactGroup(loc["About.Contacts.App"], ContactLines(app, loc)));
        return groups;
    }

    private void FillAboutStaticTexts()
    {
        var loc = LocalizationService.Instance;
        AboutProductNameText.Text = AppInfo.ProductName;
        AboutVersionText.Text = loc.Format("About.Version", AppInfo.Version);
        AboutCopyrightText.Text = $"{AppInfo.Copyright} · {loc["About.License"]}";
        // Shown only for the unusual cases - an ordinary installed copy with the plain default data
        // folder says nothing extra here at all.
        if (!AppInfo.IsInstalled)
        {
            AboutDeliveryFormText.Text = loc["About.Portable"];
            AboutDeliveryFormText.Visibility = Visibility.Visible;
        }
        AboutArchiveLinkBox.Text = AppInfo.ArchiveUrl;
    }

    private void AboutOpenArchive_Click(object sender, RoutedEventArgs e)
    {
        ShellOpen.TryOpen(AppInfo.ArchiveUrl);
    }

    private readonly ObservableCollection<AboutHelpItem> _helpItems = [];

    /// <summary>The questions of <see cref="HelpContent"/> in the app's language as a list of expanders,
    /// keeping the ones that are open when the list is rebuilt (a language switch).</summary>
    private void FillAboutHelp()
    {
        AboutHelpList.ItemsSource ??= _helpItems;
        var open = _helpItems.Where(item => item.IsExpanded).Select(item => item.Id).ToHashSet();
        _helpItems.Clear();
        foreach (var entry in HelpContent.ForActiveLanguage())
            _helpItems.Add(new AboutHelpItem(entry, expanded: open.Contains(entry.Id)));
    }

    /// <summary>The help entry ids that are open right now, for a test.</summary>
    internal IReadOnlyList<string> ExpandedHelpIds => _helpItems.Where(item => item.IsExpanded).Select(item => item.Id).ToList();

    internal int HelpEntryCount => _helpItems.Count;

    internal string CurrentCategory => _viewModel.SelectedCategory;

    /// <summary>Goes to the About page and its help list; with an entry id that answer is opened (and the
    /// others closed) and scrolled into view, without one the list stays as it is.</summary>
    internal void ShowHelp(string? entryId)
    {
        _viewModel.SelectedCategory = "About";
        AboutHelpExpander.IsExpanded = true;
        if (entryId is not null)
        {
            foreach (var item in _helpItems)
                item.IsExpanded = item.Id == entryId;
        }

        var index = entryId is null ? -1 : _helpItems.ToList().FindIndex(item => item.Id == entryId);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (index >= 0 && AboutHelpList.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row)
                row.BringIntoView();
            else
                AboutHelpHeading.BringIntoView();
        });
    }

    private void AboutHelpMore_Click(object sender, RoutedEventArgs e) => ShellOpen.TryOpen(AppInfo.HelpUrl);

    /// <summary>The About card's "Show introduction" button: the main window shows the welcome window again.</summary>
    public event EventHandler? ShowWelcomeRequested;

    private void AboutShowWelcome_Click(object sender, RoutedEventArgs e) =>
        ShowWelcomeRequested?.Invoke(this, EventArgs.Empty);

    private void TilePickerRow_SizeChanged(object sender, SizeChangedEventArgs e) => FitTilePickerColumns();

    /// <summary>Three equal columns for arrangement, density and order while each keeps its value whole;
    /// a narrower window gets two or one, so no picker cuts its value short.</summary>
    internal void FitTilePickerColumns()
    {
        var widest = 0.0;
        foreach (UIElement child in TilePickerRow.Children)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, child.DesiredSize.Width);
        }
        var columns = Math.Clamp((int)(TilePickerRow.ActualWidth / Math.Max(1, widest)), 1, 3);
        if (TilePickerRow.Columns != columns)
            TilePickerRow.Columns = columns;
    }

    private void CopyStatusLine_Click(object sender, RoutedEventArgs e)
    {
        if (Environment.ProcessPath is { } exePath)
            ClipboardHelper.SetTextSafely(StatusCommand.StatusLineEntry(exePath, _viewModel.StatusLineOptions));
    }

    private void AboutCopyAll_Click(object sender, RoutedEventArgs e) =>
        ClipboardHelper.SetTextSafely(SupportReport.Build(_viewModel.Main.Tiles));

    private void AboutOpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        if (_aboutReleaseUrl is null)
            return;

        UpdateDialogs.OpenReleasePage(_aboutReleaseUrl);
    }

    private async void AboutInstallUpdate_Click(object sender, RoutedEventArgs e) =>
        await UpdateDialogs.InstallAsync(this, _viewModel.Main.Update);

    /// <summary>
    /// Fire-and-forget: a slow or failed check must never delay the window opening, and any failure
    /// already comes back as null from <see cref="SettingsViewModel.CheckForUpdateAsync"/> - never an
    /// exception. Stays collapsed for every case except "a newer version exists" and "checked, none
    /// does" - a check that is off, not due yet, or failed to reach the server leaves nothing to say.
    /// </summary>
    private async Task ShowAboutUpdateStatusAsync()
    {
        try
        {
            await _viewModel.CheckForUpdateAsync(CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // No IsLoaded guard: a check that is not due completes before the window loads, and the
        // controls exist from InitializeComponent on.
        ApplyAboutUpdateStatus();
    }

    /// <summary>Writes what is already known about updates into the About page - also re-run on a
    /// language switch, with no new check.</summary>
    private void ApplyAboutUpdateStatus()
    {
        var update = _viewModel.Main.Update;
        var loc = LocalizationService.Instance;
        if (update.HasUpdate)
        {
            _aboutReleaseUrl = update.ReleaseUrl;
            AboutUpdateStatusText.Text = loc.Format("About.UpdateAvailable", update.AvailableVersion ?? "");
            AboutInstallUpdateButton.Visibility = Visibility.Visible;
            AboutOpenReleasePageButton.Visibility = Visibility.Visible;
        }
        else
        {
            // Being up to date is the normal case and needs no line of its own.
            AboutUpdatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        AboutUpdatePanel.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// One collapsible group per known provider instead of one flat wall-of-text line, generated from
    /// <see cref="ProviderRegistry.Kinds"/> rather than typed out here - a provider added to the
    /// registry shows up as a group, and one without read locations as an empty group, which is
    /// visible and therefore gets fixed, instead of silently doing nothing.
    /// </summary>
    private void BuildAboutReadLocationsList()
    {
        foreach (var provider in ProviderRegistry.Kinds)
            AboutReadLocationsPanel.Children.Add(BuildAboutProviderGroup(provider));
    }

    /// <summary>One provider's collapsible group: a header naming the provider and, in the tile's own
    /// words, where its numbers come from, opening into one row per read location plus the usage page
    /// link. Starts collapsed: every provider's paths at once would be a wall of text, so nothing
    /// shows until asked for.</summary>
    private System.Windows.Controls.StackPanel BuildAboutProviderGroup(ProviderKind provider)
    {
        var loc = LocalizationService.Instance;

        var chevron = new System.Windows.Shapes.Path
        {
            Width = 10,
            Height = 10,
            Stretch = System.Windows.Media.Stretch.Uniform,
            Data = (System.Windows.Media.Geometry)FindResource("Icon.ChevronDown"),
            Fill = (Brush)FindResource("Text.Secondary"),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        // The same words the tile itself shows for this provider (StatusTextMap.SourceBadge, read
        // here through the live tile rather than resolved a second time) - so nothing new has to be
        // written or translated per provider for this caption.
        var sourceLabel = _viewModel.Main.Tiles.FirstOrDefault(tile => tile.RealProviderId == provider.Id)?.SourceBadgeText ?? "";
        // A provider that is not connected yet has no source to name; "Reads:" with nothing after it
        // would look broken.
        var caption = string.IsNullOrEmpty(sourceLabel) ? loc["Settings.Via.None"] : loc.Format("About.ProviderGroupHeader", sourceLabel);
        var headerText = new System.Windows.Controls.StackPanel();
        headerText.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = provider.DisplayName,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        headerText.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = caption,
            FontSize = (double)FindResource("Font.Size.Small"),
            Foreground = (Brush)FindResource("Text.Secondary"),
            TextWrapping = TextWrapping.Wrap,
        });

        var headerContent = new System.Windows.Controls.DockPanel();
        System.Windows.Controls.DockPanel.SetDock(chevron, System.Windows.Controls.Dock.Left);
        headerContent.Children.Add(chevron);
        headerContent.Children.Add(headerText);

        var content = new System.Windows.Controls.StackPanel
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(18, 4, 0, 8),
        };
        foreach (var location in provider.ReadLocations)
            content.Children.Add(BuildAboutReadLocationRow(location));

        var usagePage = ProviderLinks.UsagePage(provider.Id);
        if (usagePage is not null)
            content.Children.Add(BuildAboutUsagePageLink(usagePage));

        // Every live tile of this provider type - the first/only account and any further one - so an
        // extra account added through Settings shows up here too instead of only the primary one.
        foreach (var tile in _viewModel.Main.Tiles.Where(tile => tile.RealProviderId == provider.Id))
            content.Children.Add(BuildAboutDiagnosticRow(tile.SourceDiagnosticText));

        var headerButton = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("AiUsageQuietButton"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = headerContent,
        };
        System.Windows.Automation.AutomationProperties.SetName(headerButton, LocalizationService.Instance.Format("Format.LabelValue", provider.DisplayName, caption));
        headerButton.Click += (_, _) =>
        {
            var expanded = content.Visibility == Visibility.Visible;
            content.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
            chevron.Data = (System.Windows.Media.Geometry)FindResource(expanded ? "Icon.ChevronDown" : "Icon.ChevronUp");
        };

        var group = new System.Windows.Controls.StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        group.Children.Add(headerButton);
        group.Children.Add(content);
        return group;
    }

    /// <summary>One read-location row: the path in the monospace style, trimmed in the middle (see
    /// <see cref="SettingsViewModel.TrimPathMiddle"/> - same reasoning there: the most distinguishing
    /// part of a long path sits at the end), with the untrimmed path in the tooltip only when it was cut.</summary>
    private System.Windows.Controls.TextBox BuildAboutReadLocationRow(string location)
    {
        // Only a path is cut in the middle; a sentence ("the sign-in of Claude Code on this PC") wraps.
        var shown = location.AsSpan().IndexOfAny('/', '\\') >= 0
            ? SettingsViewModel.TrimPathMiddle(location, maxLength: 42)
            : location;
        return new System.Windows.Controls.TextBox
        {
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = (Brush)FindResource("Text.Secondary"),
            FontFamily = (System.Windows.Media.FontFamily)FindResource("Font.Mono"),
            FontSize = (double)FindResource("Font.Size.Small"),
            TextWrapping = TextWrapping.Wrap,
            Cursor = System.Windows.Input.Cursors.IBeam,
            Margin = new Thickness(0, 0, 0, 2),
            ToolTip = shown == location ? null : location,
            Tag = location,
            Text = shown,
        };
    }

    /// <summary>One diagnostic row nested inside a provider's group: which source last answered for
    /// one live tile of this provider (<see cref="ProviderTileViewModel.SourceDiagnosticText"/>), one
    /// row per tile so a further account added through Settings shows up here too, not only the
    /// first/only one.</summary>
    private System.Windows.Controls.TextBox BuildAboutDiagnosticRow(string text) => new()
    {
        IsReadOnly = true,
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        Foreground = (Brush)FindResource("Text.Secondary"),
        FontSize = (double)FindResource("Font.Size.Small"),
        TextWrapping = TextWrapping.Wrap,
        Cursor = System.Windows.Input.Cursors.IBeam,
        Margin = new Thickness(0, 0, 0, 2),
        Text = text,
    };

    /// <summary>The usage-page row: a plain link, styled like every other quiet action in this window,
    /// opened the same way <see cref="AboutOpenReleasePage_Click"/> already opens a URL.</summary>
    private System.Windows.Controls.Button BuildAboutUsagePageLink(Uri usagePage)
    {
        var link = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("AiUsageQuietButton"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = (Brush)FindResource("Accent"),
            Content = usagePage.OriginalString,
        };
        link.Click += (_, _) => AboutOpenUrl(usagePage);
        return link;
    }

    private static void AboutOpenUrl(Uri url)
    {
        ShellOpen.TryOpen(url.OriginalString);
    }
}
