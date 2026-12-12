using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using AiUsage.Io;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.ViewModels;

/// <summary>What the restore question ended with: nothing, the whole backup, or only its settings.</summary>
public enum RestoreChoice { Cancel, Everything, SettingsOnly }

/// <summary>
/// Everything the Settings window shows. The display card's (Settings.Section.Display) layout,
/// per-provider visibility and tile density (Settings.TileDensity) controls bind straight to the already-running
/// <see cref="MainViewModel"/> passed in here - the same commands the eye-menu popup uses
/// - so there is exactly one code path behind both surfaces, never a second write path that could
/// drift from it. Every setter here saves immediately: the window
/// has no save button.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly HistoryStore _historyStore;
    private readonly Func<bool> _isAutostartEnabled;
    private readonly Func<string, bool> _enableAutostart;
    private readonly Func<bool> _disableAutostart;
    private bool _revertingAutostart;
    private readonly Action<string> _applyLanguage;
    private readonly Action<string> _showMessage;
    private readonly Func<string?> _askForDataFolder;
    private readonly Action<string, string> _copyIndex;
    private readonly Action<string, string> _copySmallFiles;
    private readonly Func<string, bool> _removeMachine;
    private readonly Func<string, string?> _askForBackupSavePath;
    private readonly Func<string?> _askForBackupOpenPath;
    private readonly Func<string, string, RestoreChoice> _confirmRestore;
    private readonly Func<bool> _restartApp;
    private readonly Func<string, bool> _confirmRiskyFolder;
    // The probe for "does this file exist" in the folder checks of a data folder move: a folder on a
    // share must not make a test (or a slow link) wait on the network, so it can be replaced.
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _confirmReplaceOldCopy;
    private readonly Stats.StatsStore _statsStore;
    private readonly Func<string?> _askForExtraFolder;
    private readonly Func<string, CancellationToken, Task<(int FilesRead, int FilesAdded)>> _importFolderOnce;
    private readonly bool _readsMachineList;
    private readonly Func<Uri, ResourceDictionary> _loadThemeDictionary;

    // Same theme-to-file mapping ThemeService.ThemeUris keeps for the live app - kept here too
    // rather than shared, because reaching into ThemeService's private table would need a second
    // seam of its own for no gain: this dictionary holds Uris, not colours, so it cannot drift
    // out of sync with a theme file the way hardcoded hex strings did.
    private static readonly Dictionary<AppTheme, Uri> ThemeUris = new()
    {
        [AppTheme.Nebula] = new Uri("Themes/Nebula.xaml", UriKind.Relative),
        [AppTheme.Terminal] = new Uri("Themes/Terminal.xaml", UriKind.Relative),
        [AppTheme.Dark] = new Uri("Themes/Dark.xaml", UriKind.Relative),
        [AppTheme.Light] = new Uri("Themes/Light.xaml", UriKind.Relative),
    };

    public MainViewModel Main { get; }

    public ObservableCollection<Choice<AppTheme>> ThemeChoices { get; }

    /// <summary>The sidebar's eight rows, fixed order. <see cref="SelectedCategory"/> holds the
    /// matching <see cref="Choice{TValue}.Value"/>. It is not stored in <see cref="AppSettings"/>: the
    /// main window carries the last one over to the next Settings window until the app exits, and a
    /// fresh start opens on the first category.</summary>
    public ObservableCollection<Choice<string>> Categories { get; } =
    [
        new("Settings.Section.Display", "Display"),
        new("Settings.Section.Updates", "Updates"),
        new("Settings.Section.Notifications", "Notifications"),
        new("Settings.Section.Providers", "Providers"),
        new("Settings.Section.Stats", "Stats"),
        new("Settings.Section.Data", "Data"),
        new("Settings.Section.System", "System"),
        new("Settings.Section.About", "About"),
    ];

    [ObservableProperty]
    private string selectedCategory = "Display";

    // The status line preview reads the status file, which changes with every read: opening the
    // System category shows the newest numbers.
    partial void OnSelectedCategoryChanged(string value)
    {
        if (value == "System")
            OnPropertyChanged(nameof(StatusLinePreview));
    }

    /// <summary>Opens on <paramref name="category"/> (the one the previous Settings window was left on);
    /// null or a name that is no row any more changes nothing.</summary>
    public void RestoreCategory(string? category)
    {
        if (category is not null && Categories.Any(choice => choice.Value == category))
            SelectedCategory = category;
    }

    /// <summary>The tile menu's "Settings for this account": selects the Providers category and flags
    /// exactly that account's block (see <see cref="ProviderTileViewModel.IsHighlighted"/>). False,
    /// changing nothing, when the account is no longer in the list.</summary>
    public bool ShowAccount(string accountKey)
    {
        var tile = Main.Tiles.FirstOrDefault(t => t.ProviderId == accountKey);
        if (tile is null)
            return false;

        SelectedCategory = "Providers";
        foreach (var other in Main.Tiles)
            other.IsHighlighted = ReferenceEquals(other, tile);
        return true;
    }

    /// <summary>Ends the highlight <see cref="ShowAccount"/> set.</summary>
    public void ClearAccountHighlight()
    {
        foreach (var tile in Main.Tiles)
            tile.IsHighlighted = false;
    }

    /// <summary>Built straight from <see cref="LocalizationService.Languages"/>, which already keeps
    /// the required order (System first, English second, the rest alphabetical by their own
    /// name) - adding a language needs no second list here to stay in sync.</summary>
    public ObservableCollection<Choice<string>> LanguageChoices { get; } =
        new(LocalizationService.Languages.Select(l => new Choice<string>(l.LabelKey, l.Code)));

    public ObservableCollection<Choice<string>> ChartRangeChoices { get; } = [];

    /// <summary>The window levels offered in the Window group, in the order they are listed.</summary>
    public ObservableCollection<Choice<string>> WindowLayerChoices { get; } =
    [
        new("WindowLayer.Normal", WindowLayers.Normal),
        new("WindowLayer.OnTop", WindowLayers.OnTop),
        new("WindowLayer.Overlay", WindowLayers.Overlay),
    ];

    /// <summary>Same shape as <see cref="SelectedLayoutChoice"/>, for the window-level ComboBox.</summary>
    public Choice<string>? SelectedWindowLayerChoice
    {
        get => WindowLayerChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != Main.WindowLayer)
                Main.WindowLayer = value.Value;
        }
    }

    /// <summary>The stored taskbar button rule (one of <see cref="TaskbarButtonPolicy"/>); MainWindow
    /// watches this property to show or hide the real button.</summary>
    [ObservableProperty]
    private string taskbarButton = TaskbarButtonPolicy.Auto;

    /// <summary>The taskbar button rules for the picker under the window level, in the order listed.</summary>
    public ObservableCollection<Choice<string>> TaskbarButtonChoices { get; } =
    [
        new("Settings.TaskbarButton.Auto", TaskbarButtonPolicy.Auto),
        new("Settings.TaskbarButton.Show", TaskbarButtonPolicy.Show),
        new("Settings.TaskbarButton.Hide", TaskbarButtonPolicy.Hide),
    ];

    /// <summary>Same shape as <see cref="SelectedWindowLayerChoice"/>, for the taskbar button ComboBox.</summary>
    public Choice<string>? SelectedTaskbarButtonChoice
    {
        get => TaskbarButtonChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != TaskbarButton)
                TaskbarButton = value.Value;
        }
    }

    /// <summary>The choices of "When hiding a provider", in the order listed.</summary>
    public ObservableCollection<Choice<string>> HideProviderActionChoices { get; } =
    [
        new("Settings.HideProviderAction.Ask", HideProviderActions.Ask),
        new("Settings.HideProviderAction.HideOnly", HideProviderActions.HideOnly),
        new("Settings.HideProviderAction.HideAndStop", HideProviderActions.HideAndStop),
    ];

    /// <summary>Same shape as <see cref="SelectedWindowLayerChoice"/>, for the "When hiding a provider" picker.</summary>
    public Choice<string>? SelectedHideProviderActionChoice
    {
        get => HideProviderActionChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != Main.HideProviderAction)
                Main.HideProviderAction = value.Value;
        }
    }

    /// <summary>The tile menu's question remembered its answer ("do not ask again") while this window is
    /// open: the picker follows.</summary>
    private void OnMainHideProviderActionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.HideProviderAction))
            return;
        Choice.Select(HideProviderActionChoices, Main.HideProviderAction);
        OnPropertyChanged(nameof(SelectedHideProviderActionChoice));
    }

    /// <summary>Whether the "the overlay ignores the mouse" hint shows under the window-level picker.</summary>
    public bool WindowLayerIsOverlay => Main.WindowLayer == WindowLayers.Overlay;

    /// <summary>The tray, the title bar menu or the hotkey changed the level while this window is
    /// open: the picker follows.</summary>
    private void OnMainWindowLayerChanged(object? sender, string layer)
    {
        Choice.Select(WindowLayerChoices, layer);
        OnPropertyChanged(nameof(SelectedWindowLayerChoice));
        OnPropertyChanged(nameof(WindowLayerIsOverlay));
        OnPropertyChanged(nameof(MicaOptionVisible));
    }

    public ObservableCollection<Choice<string>> LayoutChoices { get; } =
    [
        new("Layout.Vertical", "Vertical"),
        new("Layout.Horizontal", "Horizontal"),
    ];

    public ObservableCollection<Choice<string>> TileOrderChoices { get; } =
    [
        new("Settings.TileOrder.Custom", "Custom"),
        new("Settings.TileOrder.ByUsage", "ByUsage"),
    ];

    /// <summary>Same shape as <see cref="SelectedLayoutChoice"/>, for the tile-order ComboBox.</summary>
    public Choice<string>? SelectedTileOrderChoice
    {
        get => TileOrderChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != Main.TileOrderMode)
                SetTileOrder(value.Value);
        }
    }

    private void SetTileOrder(string mode)
    {
        Choice.Select(TileOrderChoices, mode);
        Main.TileOrderMode = mode;
        OnPropertyChanged(nameof(SelectedTileOrderChoice));
    }

    /// <summary>The freshness levels: the pair of intervals each one stands for (local reads in seconds,
    /// online reads in minutes). The pair is what stays stored, so a level is only a shortcut to it.</summary>
    private static readonly (string LabelKey, int Seconds, int Minutes)[] FreshnessLevels =
    [
        ("Settings.Freshness.High", 30, 2),
        ("Settings.Freshness.Normal", 60, 5),
        ("Settings.Freshness.Saver", 300, 15),
    ];

    private const int CustomFreshness = -1;

    /// <summary>The intervals the custom local-read picker offers, in seconds.</summary>
    internal static readonly int[] CustomLocalSeconds = [15, 30, 45, 60, 120, 300, 600, 900];

    /// <summary>The intervals the custom online-read picker offers, in minutes.</summary>
    internal static readonly int[] CustomOnlineMinutes = [1, 2, 3, 5, 10, 15, 30, 60];

    /// <summary>The "Freshness" picker of the Updates category: one row per level plus "Custom values",
    /// which opens the two interval pickers below it.</summary>
    public ObservableCollection<Choice<int>> FreshnessChoices { get; } = [];

    /// <summary>The custom local-read interval rows, labelled in the app's language.</summary>
    public ObservableCollection<Choice<int>> LocalRefreshChoices { get; } = [];

    /// <summary>The custom online-read interval rows, labelled in the app's language.</summary>
    public ObservableCollection<Choice<int>> OnlineRefreshChoices { get; } = [];

    private bool _settingFreshness;

    // True once "Custom values" is the chosen row: the two interval pickers stay open even when their
    // values happen to land on a level's pair, so picking a value never closes them under the mouse.
    private bool _customFreshness;

    /// <summary>Whether the two custom interval pickers show.</summary>
    public bool IsCustomFreshness => _customFreshness;

    /// <summary>The picked level. A set writes both intervals through their own properties, so the
    /// scheduler, the per-provider labels and the save follow; "Custom values" keeps the current
    /// intervals and opens the pickers for them.</summary>
    public Choice<int>? SelectedFreshnessChoice
    {
        get => FreshnessChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is null)
                return;
            if (value.Value == CustomFreshness)
            {
                SetCustomFreshness(true);
                RefreshFreshnessChoices();
                return;
            }
            var level = FreshnessLevels[value.Value];
            SetCustomFreshness(false);
            _settingFreshness = true;
            try
            {
                RefreshSeconds = level.Seconds;
                RemoteRefreshMinutes = level.Minutes;
            }
            finally
            {
                _settingFreshness = false;
            }
            RefreshFreshnessChoices();
        }
    }

    /// <summary>The picked custom local-read interval.</summary>
    public Choice<int>? SelectedLocalRefreshChoice
    {
        get => LocalRefreshChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != RefreshSeconds)
                RefreshSeconds = value.Value;
        }
    }

    /// <summary>The picked custom online-read interval.</summary>
    public Choice<int>? SelectedOnlineRefreshChoice
    {
        get => OnlineRefreshChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != RemoteRefreshMinutes)
                RemoteRefreshMinutes = value.Value;
        }
    }

    private void SetCustomFreshness(bool custom)
    {
        if (_customFreshness == custom)
            return;
        _customFreshness = custom;
        OnPropertyChanged(nameof(IsCustomFreshness));
    }

    /// <summary>Builds the rows once, then moves the selection to match the stored pair: the level
    /// whose pair it is, else "Custom values". The two interval pickers follow the stored values too.</summary>
    private void RefreshFreshnessChoices()
    {
        if (_settingFreshness)
            return;

        if (FreshnessChoices.Count == 0)
        {
            for (var i = 0; i < FreshnessLevels.Length; i++)
                FreshnessChoices.Add(new Choice<int>(FreshnessLevels[i].LabelKey, i));
            FreshnessChoices.Add(new Choice<int>("Settings.Freshness.Custom", CustomFreshness));
        }

        var match = Array.FindIndex(FreshnessLevels, l => l.Seconds == RefreshSeconds && l.Minutes == RemoteRefreshMinutes);
        if (match < 0)
            SetCustomFreshness(true);

        Choice.Select(FreshnessChoices, _customFreshness ? CustomFreshness : match);
        OnPropertyChanged(nameof(SelectedFreshnessChoice));
        RefreshCustomIntervalChoices();
    }

    /// <summary>Fills both interval pickers (again after a language switch) and selects the stored
    /// values; a stored value the list does not offer (an edited settings file) gets its own row.</summary>
    private void RefreshCustomIntervalChoices()
    {
        var loc = LocalizationService.Instance;
        Fill(LocalRefreshChoices, CustomLocalSeconds, RefreshSeconds, SecondsLabel);
        Fill(OnlineRefreshChoices, CustomOnlineMinutes, RemoteRefreshMinutes, minutes => loc.Format("Duration.Minutes", minutes));
        OnPropertyChanged(nameof(SelectedLocalRefreshChoice));
        OnPropertyChanged(nameof(SelectedOnlineRefreshChoice));

        static void Fill(ObservableCollection<Choice<int>> rows, int[] offered, int current, Func<int, string> label)
        {
            var values = offered.Contains(current) ? offered : [.. offered.Append(current).Order()];
            if (!rows.Select(r => r.Value).SequenceEqual(values))
            {
                rows.Clear();
                foreach (var value in values)
                    rows.Add(Choice.WithFixedLabel(label(value), value));
            }
            else
            {
                foreach (var row in rows)
                    row.Label = label(row.Value);
            }
            Choice.Select(rows, current);
        }
    }

    /// <summary>A local-read interval as the app words it: seconds below a minute, else minutes
    /// (with the rest in seconds).</summary>
    private static string SecondsLabel(int seconds)
    {
        var loc = LocalizationService.Instance;
        return seconds < 60
            ? loc.Format("Duration.Seconds", seconds)
            : seconds % 60 == 0
                ? loc.Format("Duration.Minutes", seconds / 60)
                : loc.Format("Duration.MinutesSeconds", seconds / 60, seconds % 60);
    }

    /// <summary>The preset row at the top of the notification settings: Essentials, Normal and Everything,
    /// plus "Custom" while the switches match none of them (see <see cref="NotificationPresets"/>).</summary>
    public ObservableCollection<Choice<NotificationPreset>> NotifyPresetChoices { get; } =
    [
        new("Settings.NotifyPreset.Essentials", NotificationPreset.Essentials),
        new("Settings.NotifyPreset.Normal", NotificationPreset.Normal),
        new("Settings.NotifyPreset.All", NotificationPreset.All),
    ];

    private bool _applyingNotifyPreset;

    /// <summary>Same shape as <see cref="SelectedLayoutChoice"/>, for the preset ComboBox. Picking a preset
    /// sets the covered switches; picking "Custom" (only shown while it is the state) does nothing.</summary>
    public Choice<NotificationPreset>? SelectedNotifyPreset
    {
        get => NotifyPresetChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != NotificationPreset.Custom && value.Value != NotificationPresets.Detect(_settings))
                ApplyNotifyPreset(value.Value);
        }
    }

    /// <summary>Applies the preset to the settings, then pushes every covered switch through its own
    /// setter (the view model's property or the tile's), so each one saves and reaches the running
    /// notification checks like a click on it would. The ComboBox is refreshed once at the end.</summary>
    private void ApplyNotifyPreset(NotificationPreset preset)
    {
        _applyingNotifyPreset = true;
        try
        {
            foreach (var tile in Main.Tiles)
            {
                if (!_settings.Providers.ContainsKey(tile.ProviderId))
                    _settings.Providers[tile.ProviderId] = new ProviderSettings();
            }

            NotificationPresets.Apply(preset, _settings);
            LimitReachedAlertEnabled = _settings.LimitReachedAlertEnabled;
            ForecastAlertEnabled = _settings.ForecastAlertEnabled;
            NotifyOnReset = _settings.NotifyOnReset;
            NotifyUnusedQuota = _settings.NotifyUnusedQuota;
            foreach (var tile in Main.Tiles)
            {
                var providerSettings = _settings.Providers[tile.ProviderId];
                tile.UnusedEarlyEnabled = providerSettings.UnusedEarlyEnabled;
                tile.NotifyWaitingEnabled = providerSettings.NotifyWaitingEnabled;
                tile.NotifyUnusualUsage = providerSettings.NotifyUnusualUsage;
            }
        }
        finally
        {
            _applyingNotifyPreset = false;
        }

        _store.RequestSave(_settings);
        RefreshNotifyPreset();
    }

    /// <summary>Re-reads which preset the switches match and selects it; "Custom" has a row only while it
    /// is the state, so it never shows as a choice to pick. Does nothing while a preset is being applied.</summary>
    private void RefreshNotifyPreset()
    {
        if (_applyingNotifyPreset)
            return;

        var detected = NotificationPresets.Detect(_settings);
        var custom = NotifyPresetChoices.FirstOrDefault(c => c.Value == NotificationPreset.Custom);
        if (detected == NotificationPreset.Custom && custom is null)
            NotifyPresetChoices.Add(new Choice<NotificationPreset>("Settings.NotifyPreset.Custom", NotificationPreset.Custom));
        else if (detected != NotificationPreset.Custom && custom is not null)
            NotifyPresetChoices.Remove(custom);

        Choice.Select(NotifyPresetChoices, detected);
        OnPropertyChanged(nameof(SelectedNotifyPreset));
    }

    /// <summary>The "warning lead time" picker under the forecast check box: one row per <see
    /// cref="AppSettings.ForecastLeadChoices"/> value, labelled in minutes or whole hours.</summary>
    public ObservableCollection<Choice<int>> ForecastLeadChoices { get; } = [];

    /// <summary>Same shape as <see cref="SelectedLayoutChoice"/>, for the lead picker.</summary>
    public Choice<int>? SelectedForecastLeadChoice
    {
        get => ForecastLeadChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != _settings.ForecastLeadMinutes)
                SetForecastLead(value.Value);
        }
    }

    private void SetForecastLead(int minutes)
    {
        _settings.ForecastLeadMinutes = AppSettings.NormalizeForecastLeadMinutes(minutes);
        _store.RequestSave(_settings);
        Choice.Select(ForecastLeadChoices, _settings.ForecastLeadMinutes);
        OnPropertyChanged(nameof(SelectedForecastLeadChoice));
    }

    /// <summary>"15 min", "1 h", "2 h": whole hours in hours, everything else in minutes.</summary>
    private static string ForecastLeadLabel(int minutes)
    {
        var loc = LocalizationService.Instance;
        return minutes % 60 == 0
            ? loc.Format("Settings.ForecastLead.Hours", minutes / 60)
            : loc.Format("Settings.ForecastLead.Minutes", minutes);
    }

    /// <summary>Builds the rows once and afterwards only rewrites their labels (a language switch).</summary>
    private void RefreshForecastLeadChoices()
    {
        if (ForecastLeadChoices.Count != AppSettings.ForecastLeadChoices.Count)
        {
            ForecastLeadChoices.Clear();
            foreach (var minutes in AppSettings.ForecastLeadChoices)
                ForecastLeadChoices.Add(Choice.WithFixedLabel(ForecastLeadLabel(minutes), minutes));
            Choice.Select(ForecastLeadChoices, _settings.ForecastLeadMinutes);
            return;
        }

        for (var i = 0; i < ForecastLeadChoices.Count; i++)
            ForecastLeadChoices[i].Label = ForecastLeadLabel(ForecastLeadChoices[i].Value);
    }

    /// <summary>The display card's layout picker is a <c>ComboBox</c> bound to this instead of driving
    /// <see cref="LayoutChoices"/>' own <see cref="Choice{TValue}.IsSelected"/> flags through a radio
    /// group - same shape as <see cref="MainViewModel.SelectedDensityChoice"/>: a set forwards to
    /// <see cref="SetLayout"/>, which keeps this in step through the same <see cref="Choice.Select{TValue}"/>
    /// call every other choice group already goes through.</summary>
    public Choice<string>? SelectedLayoutChoice
    {
        get => LayoutChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != Main.Layout)
                SetLayout(value.Value);
        }
    }

    /// <summary>Same shape as <see cref="SelectedLayoutChoice"/>, for the chart-range ComboBox.</summary>
    public Choice<string>? SelectedChartRangeChoice
    {
        get => ChartRangeChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != _settings.ChartRange)
                SetChartRange(value.Value);
        }
    }

    /// <summary>Same shape as <see cref="SelectedLayoutChoice"/>, for the language ComboBox.</summary>
    public Choice<string>? SelectedLanguageChoice
    {
        get => LanguageChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != _settings.Language)
                SetLanguage(value.Value);
        }
    }

    /// <summary>The own thresholds (and per-agent notification switches) as they are listed under the
    /// two defaults; <see cref="PersistOverrides"/> turns them into the stored settings.</summary>
    public ObservableCollection<ThresholdOverrideRowViewModel> OverrideRows { get; } = [];

    /// <summary>Every account an own-threshold row can name, one choice per account; each row offers
    /// the part of it that still has a free window.</summary>
    public ObservableCollection<Choice<string>> AgentChoices { get; } = [];

    /// <summary>True while the list is empty: it shows a one-line hint instead.</summary>
    public bool HasNoOverrides => OverrideRows.Count == 0;

    /// <summary>False once every account has a row for every window: the add button is disabled then.</summary>
    public bool CanAddThresholdOverride => FirstFreeOverride() is not null;

    /// <summary>The disabled add button's tooltip; none while it can add.</summary>
    public string? AddThresholdOverrideTip =>
        CanAddThresholdOverride ? null : LocalizationService.Instance["Tip.Settings.Threshold.AddNone"];

    /// <summary>The closed tray-popup account list: how many accounts the popup shows.</summary>
    public string TrayPopupSummary => TrayPopupSummaryText(Main.Tiles.Count(tile => tile.ShowInTrayPopup), Main.Tiles.Count);

    /// <summary>The list's screen-reader name: its label plus <see cref="TrayPopupSummary"/>.</summary>
    public string TrayPopupAccountsFullLabel => LocalizationService.Instance.Format(
        "Format.LabelValue", LocalizationService.Instance["Settings.TrayPopupAccounts"], TrayPopupSummary);

    /// <summary>"All" when every account is shown, "None" when none is (or there is none), else "4 of 5".</summary>
    internal static string TrayPopupSummaryText(int shown, int total)
    {
        var loc = LocalizationService.Instance;
        if (shown <= 0 || total <= 0)
            return loc["Settings.TrayPopupAccounts.None"];
        return shown >= total
            ? loc["Settings.TrayPopupAccounts.All"]
            : loc.Format("Settings.TrayPopupAccounts.Some", shown, total);
    }

    private void RaiseTrayPopupSummary()
    {
        OnPropertyChanged(nameof(TrayPopupSummary));
        OnPropertyChanged(nameof(TrayPopupAccountsFullLabel));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FreshnessHint))]
    private int refreshSeconds;

    /// <summary>Whether the token index is copied weekly into the data folder.</summary>
    [ObservableProperty]
    private bool statsWeeklyCopy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionLabel))]
    [NotifyPropertyChangedFor(nameof(RetentionFullLabel))]
    [NotifyPropertyChangedFor(nameof(RetentionSummaryText))]
    private int historyRetentionDays;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FreshnessHint))]
    private int remoteRefreshMinutes;

    /// <summary>The Mica background option, saved to the same value the settings file carries.</summary>
    [ObservableProperty]
    private bool micaEnabled;

    /// <summary>The Mica option shows only where it has an effect: with the Windows theme, not in the
    /// overlay level and not in high-contrast mode. The stored value stays untouched while it is hidden.</summary>
    public bool MicaOptionVisible =>
        IsMicaOptionVisible(_settings.Theme) && !WindowLayerIsOverlay && !SystemParameters.HighContrast;

    internal static bool IsMicaOptionVisible(string? theme) =>
        string.Equals(theme, nameof(AppTheme.System), StringComparison.OrdinalIgnoreCase);

    /// <summary>The live value of <see cref="Storage.AppPaths.DataDirectory"/> - re-read after a
    /// successful <see cref="ChooseDataFolderAsync"/> so the data folder row (Settings.DataFolder) shows the new location
    /// without needing a restart.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DataFolderDisplayText))]
    [NotifyPropertyChangedFor(nameof(DataFolderToolTip))]
    [NotifyPropertyChangedFor(nameof(DataFolderKindText))]
    private string dataFolderPath = "";

    /// <summary>True while <see cref="ChooseDataFolderAsync"/> copies the data in the background; the
    /// window disables the button and shows the "moving" text meanwhile.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChooseDataFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportPcCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveImportedPcCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenTrimDialogCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveTrimRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastTrimCommand))]
    private bool isMovingData;

    /// <summary><see cref="DataFolderPath"/> trimmed for the settings row, the full path always kept
    /// in its tooltip - a middle ellipsis rather than <c>TextTrimming</c>'s end-only one, since the
    /// most distinguishing part of a long profile path (the leaf folder) sits at the end.</summary>
    public string DataFolderDisplayText => TrimPathMiddle(DataFolderPath);

    /// <summary>The full path, only while <see cref="DataFolderDisplayText"/> shows it cut short;
    /// null otherwise, so a path that is fully visible gets no tooltip repeating it.</summary>
    public string? DataFolderToolTip => DataFolderDisplayText == DataFolderPath ? null : DataFolderPath;

    private const int DataFolderDisplayMaxLength = 60;

    internal static string TrimPathMiddle(string path, int maxLength = DataFolderDisplayMaxLength)
    {
        if (string.IsNullOrEmpty(path) || path.Length <= maxLength)
            return path;

        var keep = maxLength - 3; // room for the "..." itself
        var head = (keep + 1) / 2;
        var tail = keep / 2;
        return string.Concat(path.AsSpan(0, head), "...", path.AsSpan(path.Length - tail));
    }

    /// <summary>A note under the path when the data folder is not the normal one (chosen by the user,
    /// or the temp fallback), so a redirected folder never looks like the default; empty for the
    /// default folder, which needs no explanation.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Bound from XAML against this instance; classifies the live AppPaths.DataDirectory, not per-instance state.")]
    public string DataFolderKindText => DescribeDataFolder(AppPaths.ClassifyDataDirectory(), AppPaths.UnreachableDataFolder);

    /// <summary>False while a portable copy keeps its data in the "data" folder beside its exe: that
    /// folder is the whole point of the copy, so the action that moves the data elsewhere is hidden.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Bound from XAML against this instance; reads the live AppPaths.DataDirectory, not per-instance state.")]
    public bool CanMoveDataFolder => !AppPaths.IsPortableBeside;

    /// <summary>The note under the data folder path: the chosen folder that is not available wins over
    /// the kind of the folder in use, since the default folder shown then is not what the user chose.</summary>
    internal static string DescribeDataFolder(AppPaths.DataFolderKind kind, string? unreachableFolder)
    {
        var loc = LocalizationService.Instance;
        if (unreachableFolder is not null)
            return loc.Format("Settings.DataFolder.Unreachable", unreachableFolder);

        return kind switch
        {
            AppPaths.DataFolderKind.Chosen => loc["About.DataFolder.Chosen"],
            AppPaths.DataFolderKind.Fallback => loc["About.DataFolder.Fallback"],
            AppPaths.DataFolderKind.PortableBeside => loc["About.DataFolder.Portable"] + "\n" + loc["About.DataFolder.PortableNote"],
            _ => "",
        };
    }

    [ObservableProperty]
    private bool autostart;

    [ObservableProperty]
    private bool showPreviousWeekLine;

    [ObservableProperty]
    private bool hideOnFullscreen;

    [ObservableProperty]
    private bool saveEnergyOnBattery;

    /// <summary>The widget zoom in percent, one of <see cref="WindowZoom.AllowedPercents"/>. MainWindow
    /// watches this property to redraw and resize the widget.</summary>
    [ObservableProperty]
    private int zoomPercent;

    /// <summary>The zoom steps for the Size picker, labelled in the active language's percent
    /// convention; <see cref="OnLocalizationChanged"/> relabels them on a language switch.</summary>
    public ObservableCollection<Choice<int>> ZoomChoices { get; } =
        new(WindowZoom.AllowedPercents.Select(percent => Choice.WithFixedLabel(ZoomLabel(percent), percent)));

    private static string ZoomLabel(int percent) =>
        StatusTextMap.FormatPercent(percent.ToString(CultureInfo.CurrentCulture));

    /// <summary>Same shape as <see cref="SelectedLayoutChoice"/>, for the Size ComboBox.</summary>
    public Choice<int>? SelectedZoomChoice
    {
        get => ZoomChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != ZoomPercent)
                ZoomPercent = value.Value;
        }
    }

    /// <summary>The fewest minutes between two reads while nobody can see the widget, one of
    /// <see cref="HiddenRefresh.AllowedMinutes"/>; 0 = the normal pace.</summary>
    [ObservableProperty]
    private int hiddenRefreshMinutes;

    /// <summary>The steps of the "when AI-Usage is not visible" picker, labelled in the active language.</summary>
    public ObservableCollection<Choice<int>> HiddenRefreshChoices { get; } =
        new(HiddenRefresh.AllowedMinutes.Select(minutes => Choice.WithFixedLabel(HiddenRefreshLabel(minutes), minutes)));

    private static string HiddenRefreshLabel(int minutes) => minutes == HiddenRefresh.SameAsVisible
        ? LocalizationService.Instance["Settings.HiddenRefresh.Same"]
        : LocalizationService.Instance.Format("Settings.ProviderRefresh.Minutes", minutes);

    /// <summary>Same shape as <see cref="SelectedZoomChoice"/>, for the hidden pace ComboBox.</summary>
    public Choice<int>? SelectedHiddenRefreshChoice
    {
        get => HiddenRefreshChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != HiddenRefreshMinutes)
                HiddenRefreshMinutes = value.Value;
        }
    }

    [ObservableProperty]
    private bool showTooltips;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdLabelText))]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdValueText))]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdEnabledFullLabel))]
    private double defaultThreshold;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdEnabledFullLabel))]
    private bool defaultThresholdEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdWeeklyLabelText))]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdWeeklyValueText))]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdWeeklyEnabledFullLabel))]
    private double defaultThresholdWeekly;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdWeeklyEnabledFullLabel))]
    private bool defaultThresholdWeeklyEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdOtherLabelText))]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdOtherValueText))]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdOtherEnabledFullLabel))]
    private double defaultThresholdOther;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DefaultThresholdOtherEnabledFullLabel))]
    private bool defaultThresholdOtherEnabled;

    [ObservableProperty]
    private bool notifyOnReset;

    [ObservableProperty]
    private bool notifyUnusedQuota;

    [ObservableProperty]
    private bool showTileTokenCost;

    [ObservableProperty]
    private bool forecastAlertEnabled;

    [ObservableProperty]
    private bool limitReachedAlertEnabled;

    [ObservableProperty]
    private bool showPaceMarker = true;

    [ObservableProperty]
    private bool showPaceBelowHint = true;

    [ObservableProperty]
    private bool showCostEstimate = true;

    public ObservableCollection<Choice<CostCurrency>> CostCurrencyChoices { get; } =
    [
        new("Settings.CostCurrency.Auto", CostCurrency.Auto),
        new("Settings.CostCurrency.Usd", CostCurrency.Usd),
        new("Settings.CostCurrency.Eur", CostCurrency.Eur),
        new("Settings.CostCurrency.Brl", CostCurrency.Brl),
        new("Settings.CostCurrency.Cny", CostCurrency.Cny),
        new("Settings.CostCurrency.Gbp", CostCurrency.Gbp),
        new("Settings.CostCurrency.Jpy", CostCurrency.Jpy),
        new("Settings.CostCurrency.Pln", CostCurrency.Pln),
        new("Settings.CostCurrency.Ron", CostCurrency.Ron),
        new("Settings.CostCurrency.Try", CostCurrency.Try),
    ];

    /// <summary>Same shape as <see cref="SelectedTileOrderChoice"/>, for the cost currency ComboBox.</summary>
    public Choice<CostCurrency>? SelectedCostCurrencyChoice
    {
        get => CostCurrencyChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != _settings.CostCurrency)
                SetCostCurrency(value.Value);
        }
    }

    private void SetCostCurrency(CostCurrency currency)
    {
        Choice.Select(CostCurrencyChoices, currency);
        _settings.CostCurrency = currency;
        _store.RequestSave(_settings);
        OnPropertyChanged(nameof(SelectedCostCurrencyChoice));
        Main.CostSettingsChanged();
    }

    [ObservableProperty]
    private bool allDaysAllowed = true;

    /// <summary>Monday to Sunday, one check box each, shown while <see cref="AllDaysAllowed"/> is off.</summary>
    public ObservableCollection<QuietDayViewModel> QuietDays { get; } = [];

    [ObservableProperty]
    private bool checkForUpdates;

    [ObservableProperty]
    private bool quietHoursEnabled;

    [ObservableProperty]
    private string quietHoursStartText = "";

    [ObservableProperty]
    private string quietHoursEndText = "";

    [ObservableProperty]
    private bool quietHoursStartInvalid;

    [ObservableProperty]
    private bool quietHoursEndInvalid;

    /// <summary>Filled in from a background read once construction finishes - opening the window
    /// never waits on disk. A fresh instance is created every time the window opens, so this is naturally refreshed then, with no subscription needed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetentionSummaryText))]
    private string historySizeText = "";

    public string RetentionLabel => DurationFormatter.Describe(HistoryRetentionDays);

    /// <summary>The line under the freshness picker: the two real intervals behind the chosen level.</summary>
    public string FreshnessHint
    {
        get
        {
            var loc = LocalizationService.Instance;
            var hint = loc.Format("Settings.Freshness.Hint", SecondsLabel(RefreshSeconds), loc.Format("Duration.Minutes", RemoteRefreshMinutes));
            // An abbreviated unit at the end ("5 Min.") already carries the sentence's full stop.
            return hint.EndsWith("..", StringComparison.Ordinal) ? hint[..^1] : hint;
        }
    }

    public string RetentionFullLabel => LocalizationService.Instance.Format("Settings.Retention", RetentionLabel);

    /// <summary>The line under the retention slider: how long history is kept, and how much room it
    /// takes on disk once that figure has been read. Composed here rather than from two Runs in the
    /// window, so the size half can never be the part that falls off the end of the row.</summary>
    public string RetentionSummaryText => HistorySizeText is { Length: > 0 } size
        ? TextCompose.Pair(RetentionLabel, size)
        : RetentionLabel;

    public string DefaultThresholdValueText => StatusTextMap.FormatPercent(DefaultThreshold.ToString("0", CultureInfo.CurrentCulture));

    public string DefaultThresholdLabelText => LocalizationService.Instance.Format("Settings.Threshold.Default5h", $"{DefaultThreshold:0}");

    public string DefaultThresholdWeeklyValueText => StatusTextMap.FormatPercent(DefaultThresholdWeekly.ToString("0", CultureInfo.CurrentCulture));

    public string DefaultThresholdWeeklyLabelText => LocalizationService.Instance.Format("Settings.Threshold.DefaultWeekly", $"{DefaultThresholdWeekly:0}");

    public string DefaultThresholdWeeklyEnabledFullLabel =>
        LocalizationService.Instance.Format("Format.LabelValue", DefaultThresholdWeeklyLabelText, LocalizationService.Instance["Settings.On"]);

    public string DefaultThresholdOtherValueText => StatusTextMap.FormatPercent(DefaultThresholdOther.ToString("0", CultureInfo.CurrentCulture));

    public string DefaultThresholdOtherLabelText => LocalizationService.Instance.Format("Settings.Threshold.DefaultOther", $"{DefaultThresholdOther:0}");

    public string DefaultThresholdOtherEnabledFullLabel =>
        LocalizationService.Instance.Format("Format.LabelValue", DefaultThresholdOtherLabelText, LocalizationService.Instance["Settings.On"]);

    /// <summary>Names what the on/off check box (Settings.On) next to a default actually toggles, which a
    /// screen reader otherwise announces as a bare "On".</summary>
    public string DefaultThresholdEnabledFullLabel => LocalizationService.Instance.Format("Format.LabelValue", DefaultThresholdLabelText, LocalizationService.Instance["Settings.On"]);

    /// <summary>Explains both colour modes of the bar - an own notification value turns it red there and
    /// yellow 25 points before, and the two fixed boundaries <see cref="UsageRowViewModel.Classify(double)"/>
    /// uses apply until then. Shown as a grey line under the threshold slider so "yellow"/"red" is never a
    /// claim the numbers on screen could silently drift from. Reads only static/const data (the two
    /// default boundaries never change at runtime) but must stay an instance member - XAML's <c>{Binding LevelExplainerText}</c>
    /// resolves against this view model's own instance, not a static member.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Bound from XAML against this instance; the underlying values are const, not per-instance.")]
    public string LevelExplainerText => LocalizationService.Instance.Format(
        "Settings.LevelExplainer", LevelPercent(UsageRowViewModel.WarnFrom), LevelPercent(UsageRowViewModel.CritFrom));

    private static string LevelPercent(double level) =>
        StatusTextMap.FormatPercent(level.ToString("0", CultureInfo.CurrentCulture));

    /// <summary>Settings window's "add another account" button, forwarded straight to <see
    /// cref="MainViewModel.AddAccountCommand"/> - this view model owns no account state of its own,
    /// <see cref="MainViewModel"/> does, same split as every other provider-card control that binds
    /// to <see cref="MainViewModel.Tiles"/> directly.</summary>
    [RelayCommand]
    private void AddAccount(string providerId)
    {
        // Execute alone skips the async command's own "still running" check, and a Copilot add waits
        // on the GitHub CLI first - a quick second click would add the same login twice.
        if (Main.AddAccountCommand.CanExecute(providerId))
            Main.AddAccountCommand.Execute(providerId);
    }

    /// <summary>Asks whether to remove an account and whether its recorded history goes too. The
    /// Settings window sets the real confirm dialog; without one nothing is confirmed, so a missing
    /// dialog can never delete anything.</summary>
    internal Func<(bool Confirmed, bool AlsoHistory)> ConfirmRemoveAccount { get; set; } = () => (false, false);

    /// <summary>The Settings.RemoveAccount button - after the user confirmed, removes
    /// the account through <see cref="MainViewModel.RemoveAccountAsync"/> (its sign-in folder is
    /// deleted, its history only when asked) and says so, or says that it could not, through the same
    /// <see cref="_showMessage"/> seam every other Settings-window notice uses. Cancelling the confirmation changes nothing.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveAccount))]
    private async Task RemoveAccountAsync(string accountKey)
    {
        var (confirmed, alsoHistory) = ConfirmRemoveAccount();
        if (!confirmed)
            return;

        switch (await Main.TryRemoveAccountAsync(accountKey, alsoHistory))
        {
            case RemoveAccountResult.Removed:
                _showMessage(LocalizationService.Instance["Settings.AccountRemoved"]);
                break;
            case RemoveAccountResult.RemovedHistoryKept:
                _showMessage(LocalizationService.Instance["Settings.RemoveAccount.HistoryFailed"]);
                break;
            case RemoveAccountResult.SignInFilesLocked:
            case RemoveAccountResult.Failed:
                _showMessage(LocalizationService.Instance["Settings.RemoveAccount.Failed"]);
                break;
        }
    }

    // Not while that account's sign-out is still clearing its session; the button follows
    // MainViewModel.SigningOutChanged.
    private bool CanRemoveAccount(string accountKey) => !Main.IsSigningOut(accountKey);

    private void OnSigningOutChanged(object? sender, EventArgs e) => RemoveAccountCommand.NotifyCanExecuteChanged();

    public SettingsViewModel(MainViewModel main, AppSettings settings, SettingsStore store)
        : this(main, settings, store, forIniApply: false)
    {
    }

    /// <summary>With <paramref name="forIniApply"/> the instance only carries an edited settings.ini
    /// into the running app and is disposed at once, so the machine list, the index size and the history
    /// size, which only a shown window needs, are not read.</summary>
    internal SettingsViewModel(MainViewModel main, AppSettings settings, SettingsStore store, bool forIniApply)
        : this(main, settings, store, AutostartService.IsEnabled, AutostartService.Enable, AutostartService.Disable,
            LocalizationService.Instance.SetLanguage, LoadThemeDictionary, forIniApply: forIniApply)
    {
    }

    /// <summary>Test seam: never touches the real Windows Run key - a unit test that flips
    /// <see cref="Autostart"/> (directly or via <see cref="ResetToDefaults"/>) must not write to or
    /// delete a real autostart entry on whatever machine runs the test suite. <paramref
    /// name="applyLanguage"/> is the same idea for <see cref="LocalizationService"/>'s single shared
    /// instance: a test flipping <see cref="LanguageChoices"/> must not leave every other
    /// test in the same run reading English or German depending on execution order. <paramref
    /// name="loadThemeDictionary"/> is the same <c>Func&lt;Uri, ResourceDictionary&gt;</c> seam
    /// <see cref="ThemeService"/> itself uses, so a test can hand back an in-memory dictionary
    /// instead of a real pack-URI load, which needs a live <see cref="Application"/> this test
    /// project deliberately has none of.</summary>
    internal SettingsViewModel(MainViewModel main, AppSettings settings, SettingsStore store,
        Func<bool> isAutostartEnabled, Func<string, bool> enableAutostart, Func<bool> disableAutostart,
        Action<string> applyLanguage, Func<Uri, ResourceDictionary> loadThemeDictionary,
        HistoryStore? historyStore = null,
        Action<string>? showMessage = null, Func<string?>? askForDataFolder = null,
        Func<CancellationToken, Task<UpdateCheck.Release?>>? fetchLatestRelease = null,
        Action<string, string>? copyIndex = null,
        Action<string, string>? copySmallFiles = null,
        Func<string, string?>? askForBackupSavePath = null, Func<string?>? askForBackupOpenPath = null,
        Func<string, string, RestoreChoice>? confirmRestore = null, Func<bool>? restartApp = null, Stats.StatsStore? statsStore = null,
        Func<string, bool>? removeMachine = null, Func<string, bool>? confirmRiskyFolder = null,
        Func<string, bool>? confirmReplaceOldCopy = null, Func<string?>? askForExtraFolder = null,
        Func<string, CancellationToken, Task<(int FilesRead, int FilesAdded)>>? importFolderOnce = null,
        bool forIniApply = false, Func<string, bool>? fileExists = null)
    {
        Main = main;
        _forIniApply = forIniApply;
        _askForExtraFolder = askForExtraFolder ?? ShowRealExtraFolderDialog;
        _importFolderOnce = importFolderOnce ?? ImportFolderOnSharedIndexer;
        _settings = settings;
        _store = store;
        _historyStore = historyStore ?? main.HistoryStore;
        _isAutostartEnabled = isAutostartEnabled;
        _enableAutostart = enableAutostart;
        _disableAutostart = disableAutostart;
        _applyLanguage = applyLanguage;
        _showMessage = showMessage ?? (message => Views.ConfirmWindow.ShowInfo(null, message));
        _askForDataFolder = askForDataFolder ?? ShowRealFolderDialog;
        _copyIndex = copyIndex ?? CopyIndexFiles;
        _copySmallFiles = copySmallFiles ?? CopySmallFiles;
        _askForBackupSavePath = askForBackupSavePath ?? ShowRealBackupSaveDialog;
        _askForBackupOpenPath = askForBackupOpenPath ?? ShowRealBackupOpenDialog;
        _confirmRestore = confirmRestore ?? ShowRealRestoreConfirm;
        _restartApp = restartApp ?? RestartForRestore;
        _confirmRiskyFolder = confirmRiskyFolder ?? ShowRealRiskyFolderConfirm;
        _fileExists = fileExists ?? File.Exists;
        _confirmReplaceOldCopy = confirmReplaceOldCopy ?? ShowRealReplaceConfirm;
        _statsStore = statsStore ?? new Stats.StatsStore();
        _removeMachine = removeMachine ?? _statsStore.RemoveMachine;
        // The list of other PCs reads the index; a settings store of its own folder (a test) never touches the real one.
        _readsMachineList = statsStore is not null
            || AppPaths.SameDirectory(store.DataDirectory, AppPaths.DataDirectory);
        if (fetchLatestRelease is not null)
            main.Update.FetchLatestRelease = fetchLatestRelease;

        refreshSeconds = settings.RefreshSeconds;
        historyRetentionDays = settings.HistoryRetentionDays;
        remoteRefreshMinutes = settings.RemoteRefreshMinutes;
        micaEnabled = settings.MicaEnabled;
        dataFolderPath = AppPaths.DataDirectory;
        showPreviousWeekLine = settings.ShowPreviousWeekLine;
        hideOnFullscreen = settings.HideOnFullscreen;
        saveEnergyOnBattery = settings.SaveEnergyOnBattery;
        statsWeeklyCopy = settings.StatsWeeklyCopy;
        zoomPercent = WindowZoom.Normalize(settings.ZoomPercent);
        taskbarButton = TaskbarButtonPolicy.Normalize(settings.TaskbarButton);
        Choice.Select(TaskbarButtonChoices, taskbarButton);
        Choice.Select(ZoomChoices, zoomPercent);
        hiddenRefreshMinutes = HiddenRefresh.Normalize(settings.HiddenRefreshMinutes);
        Choice.Select(HiddenRefreshChoices, hiddenRefreshMinutes);
        showTooltips = settings.ShowTooltips;
        defaultThreshold = settings.DefaultThreshold;
        defaultThresholdEnabled = settings.DefaultThresholdEnabled;
        defaultThresholdWeekly = settings.DefaultThresholdWeekly;
        defaultThresholdWeeklyEnabled = settings.DefaultThresholdWeeklyEnabled;
        defaultThresholdOther = settings.DefaultThresholdOther;
        defaultThresholdOtherEnabled = settings.DefaultThresholdOtherEnabled;
        notifyOnReset = settings.NotifyOnReset;
        notifyUnusedQuota = settings.NotifyUnusedQuota;
        showTileTokenCost = settings.ShowTileTokenCost;
        forecastAlertEnabled = settings.ForecastAlertEnabled;
        limitReachedAlertEnabled = settings.LimitReachedAlertEnabled;
        checkForUpdates = settings.CheckForUpdates;
        quietHoursEnabled = settings.QuietHoursEnabled;
        allDaysAllowed = settings.AllDaysAllowed;
        showPaceMarker = settings.ShowPaceMarker;
        showPaceBelowHint = settings.ShowPaceBelowHint;
        showCostEstimate = settings.ShowCostEstimate;
        quietHoursStartText = settings.QuietHoursStart;
        quietHoursEndText = settings.QuietHoursEnd;
        // The registry is the single source of truth, never the remembered settings
        // value - a manual registry edit or a failed previous write must show up as the true state.
        autostart = _isAutostartEnabled();
        // The remembered value is written to settings.ini; it must show the real state, not an old one.
        settings.Autostart = autostart;

        ThemeChoices =
        [
            // OrdinalIgnoreCase: App.xaml.cs parses the same settings.Theme value with
            // Enum.Parse(ignoreCase: true), so a hand-edited "nebula" must select the same choice
            // here that it actually applies at startup, instead of showing no theme selected.
            // The two preview brushes come straight out of each theme's own dictionary (Bg.Base,
            // Accent) instead of a duplicated hex literal, so a swatch cannot disagree with the
            // theme it previews.
            BuildThemeChoice("Theme.System", AppTheme.System, loadThemeDictionary, settings.Theme),
            BuildThemeChoice("Theme.Nebula", AppTheme.Nebula, loadThemeDictionary, settings.Theme),
            BuildThemeChoice("Theme.Terminal", AppTheme.Terminal, loadThemeDictionary, settings.Theme),
            BuildThemeChoice("Theme.Dark", AppTheme.Dark, loadThemeDictionary, settings.Theme),
            BuildThemeChoice("Theme.Light", AppTheme.Light, loadThemeDictionary, settings.Theme),
        ];
        _loadThemeDictionary = loadThemeDictionary;

        Choice.Select(LanguageChoices, settings.Language);
        Choice.Select(LayoutChoices, settings.Layout);
        Choice.Select(WindowLayerChoices, Main.WindowLayer);
        Main.WindowLayerChanged += OnMainWindowLayerChanged;
        Choice.Select(HideProviderActionChoices, Main.HideProviderAction);
        Main.PropertyChanged += OnMainHideProviderActionChanged;
        Main.SigningOutChanged += OnSigningOutChanged;
        Choice.Select(TileOrderChoices, settings.TileOrderMode);
        Choice.Select(CostCurrencyChoices, settings.CostCurrency);
        RefreshFreshnessChoices();
        RefreshForecastLeadChoices();

        if (!_forIniApply)
            RebuildImportedPcs();
        // Copies read from the shared folder add PCs while this window is open.
        _sharedFolderSync = Stats.SharedFolderSync.Shared;
        if (_sharedFolderSync is not null)
            _sharedFolderSync.MachinesImported += OnSharedMachinesImported;
        RebuildQuietDays();
        RebuildProviderRows();
        // An account added or removed while this window is open gets or loses its rows right away.
        Main.Tiles.CollectionChanged += OnTilesChanged;
        RefreshNotifyPreset();

        RebuildChartRangeChoices();
        InitializeStatsPage();

        // This window is short-lived (recreated on every open, MainWindow.xaml.cs) - Dispose below
        // unsubscribes so a closed-and-reopened Settings window never piles up handlers on the one
        // process-lifetime LocalizationService.Instance.
        LocalizationService.Instance.PropertyChanged += OnLocalizationChanged;

        if (!_forIniApply)
            StartHistorySizeLoad();
    }

    private readonly bool _forIniApply;

    public void Dispose()
    {
        LocalizationService.Instance.PropertyChanged -= OnLocalizationChanged;
        Main.Tiles.CollectionChanged -= OnTilesChanged;
        Main.WindowLayerChanged -= OnMainWindowLayerChanged;
        Main.PropertyChanged -= OnMainHideProviderActionChanged;
        Main.SigningOutChanged -= OnSigningOutChanged;
        if (_sharedFolderSync is not null)
            _sharedFolderSync.MachinesImported -= OnSharedMachinesImported;
        // _backupActivity stays: a backup still running on its worker ends it when its command finishes.
        UnwatchTileNames();
    }

    private Stats.SharedFolderSync? _sharedFolderSync;

    private void OnSharedMachinesImported(object? sender, EventArgs e) => RebuildImportedPcs();

    private readonly List<ProviderTileViewModel> _watchedTiles = [];

    private void UnwatchTileNames()
    {
        foreach (var tile in _watchedTiles)
            tile.PropertyChanged -= OnTilePropertyChanged;
        _watchedTiles.Clear();
    }

    /// <summary>An extra account's real name arrives with a snapshot, possibly while this window is
    /// open: the agent lists follow it instead of keeping the placeholder.</summary>
    private void OnTilePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProviderTileViewModel.ShowInTrayPopup))
            RaiseTrayPopupSummary();
        if (e.PropertyName == nameof(ProviderTileViewModel.HasWeeklyWindow))
            OnPropertyChanged(nameof(HasUnusedEarlyChoices));
        if (e.PropertyName is nameof(ProviderTileViewModel.UnusedEarlyEnabled) or nameof(ProviderTileViewModel.NotifyWaitingEnabled)
            or nameof(ProviderTileViewModel.NotifyUnusualUsage))
            RefreshNotifyPreset();
        if (sender is not ProviderTileViewModel tile || e.PropertyName != nameof(ProviderTileViewModel.AccountChoiceText))
            return;
        foreach (var choice in AgentChoices)
        {
            if (choice.Value == tile.ProviderId)
                choice.Label = tile.AccountChoiceText;
        }

        foreach (var row in OverrideRows)
            row.RefreshAgentName();
    }

    /// <summary>Whether any account has a weekly window, so the "early notice" rows in Settings >
    /// Notifications have a row to show; without one the label above them stays hidden too.</summary>
    public bool HasUnusedEarlyChoices => Main.Tiles.Any(tile => tile.HasWeeklyWindow);

    private void OnTilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // A reordered tile changes nothing about the own thresholds, so a row being edited stays as it is.
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move)
            return;

        OnPropertyChanged(nameof(HasUnusedEarlyChoices));

        RebuildProviderRows();
        RefreshNotifyPreset();
    }

    /// <summary>Lists the own thresholds from the live settings: one row per stored own threshold, plus
    /// one "All windows" row for an account whose notification switches differ from the defaults. An
    /// account's entry is created when an import or an older file has none for it.</summary>
    private void RebuildProviderRows()
    {
        _loadingOverrideRows = true;
        try
        {
            OverrideRows.Clear();
            AgentChoices.Clear();
            UnwatchTileNames();
            foreach (var tile in Main.Tiles)
            {
                tile.PropertyChanged += OnTilePropertyChanged;
                _watchedTiles.Add(tile);
                if (!_settings.Providers.ContainsKey(tile.ProviderId))
                    _settings.Providers[tile.ProviderId] = new ProviderSettings();
                AgentChoices.Add(Choice.WithFixedLabel(tile.AccountChoiceText, tile.ProviderId));
            }

            foreach (var tile in Main.Tiles)
            {
                var providerSettings = _settings.Providers[tile.ProviderId];
                foreach (var own in providerSettings.ThresholdOverrides)
                {
                    if (own.KindValue is { } kind)
                        OverrideRows.Add(NewOverrideRow(tile.ProviderId, ToOverrideWindow(kind), own.Percent, own.Enabled, true, true));
                }

                if (!providerSettings.NotificationsEnabled || !providerSettings.NotifyOnResetEnabled)
                {
                    OverrideRows.Add(NewOverrideRow(
                        tile.ProviderId, OverrideWindow.AllWindows, SettingsRanges.ClampThreshold(_settings.DefaultThreshold), true,
                        providerSettings.NotificationsEnabled, providerSettings.NotifyOnResetEnabled));
                }
            }
        }
        finally
        {
            _loadingOverrideRows = false;
        }

        NarrowOverrideChoices();
        OnPropertyChanged(nameof(HasNoOverrides));
        RaiseTrayPopupSummary();
    }

    private bool _loadingOverrideRows;

    private static OverrideWindow ToOverrideWindow(WindowKind kind) => kind switch
    {
        WindowKind.FiveHour => OverrideWindow.FiveHour,
        WindowKind.Weekly => OverrideWindow.Weekly,
        _ => OverrideWindow.Other,
    };

    private static WindowKind ToWindowKind(OverrideWindow window) => window switch
    {
        OverrideWindow.FiveHour => WindowKind.FiveHour,
        OverrideWindow.Weekly => WindowKind.Weekly,
        _ => WindowKind.Other,
    };

    private ThresholdOverrideRowViewModel NewOverrideRow(
        string agentId, OverrideWindow window, double percent, bool enabled, bool notificationsEnabled, bool notifyOnResetEnabled) =>
        new(AgentChoices, agentId, window, percent, enabled, notificationsEnabled, notifyOnResetEnabled, OnOverrideRowChanged, RemoveOverrideRow);

    private static readonly OverrideWindow[] OverrideWindows = Enum.GetValues<OverrideWindow>();

    // Set while the rows' lists are narrowed or a row is moved to a free window, so those changes do
    // not start another round.
    private bool _narrowingOverrideChoices;

    /// <summary>The (account, window) pairs that already have a row, leaving out <paramref name="except"/>.</summary>
    private HashSet<(string AgentId, OverrideWindow Window)> UsedOverridePairs(ThresholdOverrideRowViewModel? except) =>
        OverrideRows.Where(row => row != except).Select(row => (row.AgentId, row.Window)).ToHashSet();

    private static OverrideWindow? FirstFreeWindow(string agentId, HashSet<(string AgentId, OverrideWindow Window)> used)
    {
        foreach (var window in OverrideWindows)
        {
            if (!used.Contains((agentId, window)))
                return window;
        }

        return null;
    }

    /// <summary>The first account with a window that has no row yet (a visible account first), and
    /// that window; null when every account has a row for every window.</summary>
    private (string AgentId, OverrideWindow Window)? FirstFreeOverride()
    {
        var used = UsedOverridePairs(null);
        var accounts = Main.Tiles.Where(tile => !tile.IsHidden).Concat(Main.Tiles).Select(tile => tile.ProviderId);
        foreach (var agentId in accounts)
        {
            if (FirstFreeWindow(agentId, used) is { } window)
                return (agentId, window);
        }

        return null;
    }

    /// <summary>Lets each row offer only the accounts and windows no other row holds, so every
    /// (account, window) pair has at most one row, and updates the add button.</summary>
    private void NarrowOverrideChoices()
    {
        _narrowingOverrideChoices = true;
        try
        {
            foreach (var row in OverrideRows)
            {
                var used = UsedOverridePairs(row);
                row.OfferOnly(agentId => FirstFreeWindow(agentId, used) is not null, window => !used.Contains((row.AgentId, window)));
            }
        }
        finally
        {
            _narrowingOverrideChoices = false;
        }

        AddThresholdOverrideCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddThresholdOverride));
        OnPropertyChanged(nameof(AddThresholdOverrideTip));
    }

    /// <summary>A row's value changed. A row pointed at an account that already has a row for its window
    /// moves to that account's first free window (the account list only offers accounts with one).</summary>
    private void OnOverrideRowChanged(ThresholdOverrideRowViewModel row)
    {
        if (_loadingOverrideRows || _narrowingOverrideChoices)
            return;
        var used = UsedOverridePairs(row);
        if (used.Contains((row.AgentId, row.Window)) && FirstFreeWindow(row.AgentId, used) is { } free)
        {
            _narrowingOverrideChoices = true;
            try
            {
                row.SelectWindow(free);
            }
            finally
            {
                _narrowingOverrideChoices = false;
            }
        }

        NarrowOverrideChoices();
        PersistOverrides();
    }

    /// <summary>Adds an own threshold for the first account that has a window without one (a visible
    /// account first), on that window, starting at that window's current default.</summary>
    [RelayCommand(CanExecute = nameof(CanAddThresholdOverride))]
    private void AddThresholdOverride()
    {
        if (FirstFreeOverride() is not { } free)
            return;
        var start = free.Window switch
        {
            OverrideWindow.Weekly => _settings.DefaultThresholdWeekly,
            OverrideWindow.Other => _settings.DefaultThresholdOther,
            _ => _settings.DefaultThreshold,
        };
        OverrideRows.Add(NewOverrideRow(free.AgentId, free.Window, start, true, true, true));
        OnPropertyChanged(nameof(HasNoOverrides));
        NarrowOverrideChoices();
        PersistOverrides();
    }

    private void RemoveOverrideRow(ThresholdOverrideRowViewModel row)
    {
        OverrideRows.Remove(row);
        OnPropertyChanged(nameof(HasNoOverrides));
        NarrowOverrideChoices();
        PersistOverrides();
    }

    /// <summary>Writes the listed rows into the live settings: per account its own thresholds and its
    /// two notification switches (from the "All windows" row, or back to on when it has none).</summary>
    private void PersistOverrides()
    {
        if (_loadingOverrideRows)
            return;
        foreach (var tile in Main.Tiles)
        {
            if (!_settings.Providers.TryGetValue(tile.ProviderId, out var providerSettings))
                continue;
            var own = OverrideRows.Where(row => row.AgentId == tile.ProviderId).DistinctBy(row => row.Window).ToList();
            providerSettings.ThresholdOverrides = own
                .Where(row => !row.IsAllWindows)
                .Select(row => new ThresholdOverride { Kind = ToWindowKind(row.Window).ToString(), Percent = row.Percent, Enabled = row.Enabled })
                .ToList();
            var allWindows = own.FirstOrDefault(row => row.IsAllWindows);
            providerSettings.NotificationsEnabled = allWindows?.NotificationsEnabled ?? true;
            providerSettings.NotifyOnResetEnabled = allWindows?.NotifyOnResetEnabled ?? true;
        }

        SaveProviderSettings();
    }

    /// <summary>Test seam: lets a test await the background load below instead of polling for
    /// <see cref="HistorySizeText"/> to become non-empty.</summary>
    internal Task HistorySizeLoadTask { get; private set; } = Task.CompletedTask;

    /// <summary>The last byte count <see cref="StartHistorySizeLoad"/> read off disk, kept so
    /// <see cref="RefreshHistorySizeText"/> can re-format <see cref="HistorySizeText"/> in the new
    /// language without re-reading every provider's history file again.</summary>
    private long? _historySizeBytes;

    /// <summary>Reads every provider's history file size off disk on a background thread and
    /// marshals the formatted result back - opening the window must never wait on disk I/O.</summary>
    private void StartHistorySizeLoad()
    {
        HistorySizeLoadTask = LoadHistorySizeAsync();
    }

    /// <summary>A failing read (a disk that goes away mid read, for instance) leaves
    /// <see cref="HistorySizeText"/> empty rather than throwing out of the continuation - this
    /// background load must never take the app down with it.</summary>
    private async Task LoadHistorySizeAsync()
    {
        var providerIds = Main.Tiles.SelectMany(tile => MainViewModel.HistoryIdsOf(tile.ProviderId)).ToList();
        var text = "";
        try
        {
            var bytes = await Task.Run(() => _historyStore.TotalHistoryBytes(providerIds));
            _historySizeBytes = bytes;
            text = LocalizationService.Instance.Format("Settings.HistorySize", FormatHistorySize(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort, same reasoning as HistoryStore's own reads - the caller runs with an
            // empty size text rather than a crash.
        }

        UiThread.Run(() => HistorySizeText = text);
    }

    /// <summary>Re-formats <see cref="HistorySizeText"/> in the new language on a live switch - its
    /// surrounding wording ("Settings.HistorySize") is localized even though the byte count itself
    /// is not. A no-op while the initial background load has not finished yet (<see
    /// cref="_historySizeBytes"/> still null): that load will format in the current language anyway.</summary>
    private void RefreshHistorySizeText()
    {
        if (_historySizeBytes is { } bytes)
            HistorySizeText = LocalizationService.Instance.Format("Settings.HistorySize", FormatHistorySize(bytes));
    }

    internal static string FormatHistorySize(long bytes)
    {
        const long oneMb = 1024 * 1024;
        return bytes < oneMb
            ? LocalizationService.Instance.Format("Settings.SizeKilobytes", bytes / 1024.0)
            : LocalizationService.Instance.Format("Settings.SizeMegabytes", bytes / (double)oneMb);
    }

    /// <summary>Every label this window itself computed from a resource key must update the
    /// instant the language changes, not only the next time this window happens to be reopened.</summary>
    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        foreach (var choice in ThemeChoices)
            choice.RefreshLabel();
        foreach (var choice in Categories)
            choice.RefreshLabel();
        foreach (var choice in LanguageChoices)
            choice.RefreshLabel();
        foreach (var choice in ChartRangeChoices)
            choice.RefreshLabel();
        foreach (var choice in LayoutChoices)
            choice.RefreshLabel();
        foreach (var choice in WindowLayerChoices)
            choice.RefreshLabel();
        foreach (var choice in TaskbarButtonChoices)
            choice.RefreshLabel();
        foreach (var choice in HideProviderActionChoices)
            choice.RefreshLabel();
        foreach (var choice in TileOrderChoices)
            choice.RefreshLabel();
        foreach (var choice in NotifyPresetChoices)
            choice.RefreshLabel();
        foreach (var choice in CostCurrencyChoices)
            choice.RefreshLabel();
        foreach (var choice in FreshnessChoices)
            choice.RefreshLabel();
        foreach (var day in QuietDays)
            day.RefreshName();
        RefreshForecastLeadChoices();
        foreach (var choice in ZoomChoices)
            choice.Label = ZoomLabel(choice.Value);
        foreach (var choice in HiddenRefreshChoices)
            choice.Label = HiddenRefreshLabel(choice.Value);
        Main.RefreshProviderIntervalLabels();
        foreach (var row in OverrideRows)
            row.RefreshLabels();
        OnPropertyChanged(nameof(AddThresholdOverrideTip));
        RaiseTrayPopupSummary();
        RefreshCustomIntervalChoices();
        RefreshStatusLineToggles();
        OnPropertyChanged(nameof(FreshnessHint));
        OnPropertyChanged(nameof(RetentionLabel));
        OnPropertyChanged(nameof(RetentionFullLabel));
        OnPropertyChanged(nameof(RetentionSummaryText));
        OnPropertyChanged(nameof(DefaultThresholdLabelText));
        OnPropertyChanged(nameof(DefaultThresholdEnabledFullLabel));
        OnPropertyChanged(nameof(DefaultThresholdWeeklyLabelText));
        OnPropertyChanged(nameof(DefaultThresholdWeeklyEnabledFullLabel));
        OnPropertyChanged(nameof(DefaultThresholdOtherLabelText));
        OnPropertyChanged(nameof(DefaultThresholdOtherEnabledFullLabel));
        OnPropertyChanged(nameof(LevelExplainerText));
        OnPropertyChanged(nameof(DataFolderKindText));
        RefreshHistorySizeText();
        RefreshStatsLabels();
    }

    [RelayCommand]
    private void SetTheme(AppTheme theme)
    {
        Choice.Select(ThemeChoices, theme);
        RefreshSystemThemePreview();

        _settings.Theme = theme.ToString();
        OnPropertyChanged(nameof(MicaOptionVisible));
        if (Application.Current is not null) // guards unit tests, which run with no live WPF Application
            ThemeService.Apply(theme);
        _store.RequestSave(_settings);
    }

    /// <summary>Keeps the "follow Windows" swatch showing whichever of Light/Dark is currently
    /// resolved - called on every theme pick (not only when System itself is picked) so it never sits
    /// there stale from whatever Windows was using when this window first opened.</summary>
    private void RefreshSystemThemePreview()
    {
        var systemChoice = ThemeChoices.FirstOrDefault(c => c.Value == AppTheme.System);
        if (systemChoice is null)
            return;

        var previewTheme = ThemeService.IsWindowsUsingLightTheme() ? AppTheme.Light : AppTheme.Dark;
        var dictionary = _loadThemeDictionary(ThemeUris[previewTheme]);
        ThemeService.ApplySystemAccent(dictionary, previewTheme == AppTheme.Dark, AccentColors.ReadSystemAccent);
        systemChoice.RefreshPreview(dictionary["Bg.Base"] as Brush, dictionary["Accent"] as Brush);
    }

    [RelayCommand]
    private void SetLayout(string layout)
    {
        Choice.Select(LayoutChoices, layout);
        Main.Layout = layout;
        OnPropertyChanged(nameof(SelectedLayoutChoice));
    }

    [RelayCommand]
    private void SetLanguage(string language)
    {
        Choice.Select(LanguageChoices, language);
        OnPropertyChanged(nameof(SelectedLanguageChoice));

        _settings.Language = language;
        _applyLanguage(language); // raises LocalizationService's change notification - every open
                                   // window's text updates immediately
        _store.RequestSave(_settings);
    }

    [RelayCommand]
    private void SetChartRange(string range)
    {
        Choice.Select(ChartRangeChoices, range);
        OnPropertyChanged(nameof(SelectedChartRangeChoice));

        _settings.ChartRange = range;
        _store.RequestSave(_settings);
        Main.RefreshHistoryForAllTiles();
    }

    internal double SettingsWidth => _settings.Window.SettingsWidth;

    internal void SaveSettingsWidth(double width)
    {
        _settings.Window.SettingsWidth = width;
        _store.RequestSave(_settings);
    }

    partial void OnRefreshSecondsChanged(int value)
    {
        var clamped = SettingsRanges.ClampRefreshSeconds(value);
        if (clamped != value)
        {
            RefreshSeconds = clamped; // re-enters this setter once more with the clamped value
            return;
        }
        Main.UpdateRefreshInterval(clamped);
        RefreshFreshnessChoices();
    }

    partial void OnRemoteRefreshMinutesChanged(int value)
    {
        var clamped = SettingsRanges.ClampRemoteRefreshMinutes(value);
        if (clamped != value)
        {
            RemoteRefreshMinutes = clamped; // re-enters this setter once more with the clamped value
            return;
        }
        _settings.RemoteRefreshMinutes = clamped;
        _store.RequestSave(_settings);
        Main.RefreshProviderIntervalLabels();
        RefreshFreshnessChoices();
    }

    partial void OnHistoryRetentionDaysChanged(int value)
    {
        var snapped = SettingsRanges.SnapRetentionDays(value);
        if (snapped != value)
        {
            HistoryRetentionDays = snapped;
            return;
        }
        _settings.HistoryRetentionDays = snapped;
        _store.RequestSave(_settings);
        RebuildChartRangeChoices();
    }

    partial void OnMicaEnabledChanged(bool value)
    {
        _settings.MicaEnabled = value;
        _store.RequestSave(_settings);
        if (Application.Current is not null) // guards unit tests, which run with no live WPF Application
            MicaBackdrop.SetEnabled(value);
    }

    partial void OnShowPreviousWeekLineChanged(bool value)
    {
        _settings.ShowPreviousWeekLine = value;
        _store.RequestSave(_settings);
        Main.RefreshHistoryForAllTiles();
    }

    /// <summary>MainWindow watches this property to start or stop the full-screen watcher.</summary>
    partial void OnHideOnFullscreenChanged(bool value)
    {
        _settings.HideOnFullscreen = value;
        _store.RequestSave(_settings);
    }

    partial void OnTaskbarButtonChanged(string value)
    {
        var allowed = TaskbarButtonPolicy.Normalize(value);
        if (allowed != value)
        {
            TaskbarButton = allowed; // re-enters this handler once more with the allowed value
            return;
        }

        _settings.TaskbarButton = value;
        _store.RequestSave(_settings);
        Choice.Select(TaskbarButtonChoices, value);
        OnPropertyChanged(nameof(SelectedTaskbarButtonChoice));
    }

    partial void OnZoomPercentChanged(int value)
    {
        var allowed = WindowZoom.Normalize(value);
        if (allowed != value)
        {
            ZoomPercent = allowed; // re-enters this handler once more with the allowed value
            return;
        }

        _settings.ZoomPercent = value;
        _store.RequestSave(_settings);
        Choice.Select(ZoomChoices, value);
        OnPropertyChanged(nameof(SelectedZoomChoice));
    }

    partial void OnHiddenRefreshMinutesChanged(int value)
    {
        var allowed = HiddenRefresh.Normalize(value);
        if (allowed != value)
        {
            HiddenRefreshMinutes = allowed; // re-enters this handler once more with the allowed value
            return;
        }

        _settings.HiddenRefreshMinutes = value;
        _store.RequestSave(_settings);
        Choice.Select(HiddenRefreshChoices, value);
        OnPropertyChanged(nameof(SelectedHiddenRefreshChoice));
        Main.UpdateHiddenRefresh(value);
    }

    partial void OnShowTooltipsChanged(bool value)
    {
        _settings.ShowTooltips = value;
        _store.RequestSave(_settings);
    }

    partial void OnDefaultThresholdChanged(double value)
    {
        var clamped = SettingsRanges.ClampThreshold(value);
        if (Math.Abs(clamped - value) > 0.001)
        {
            DefaultThreshold = clamped; // re-enters this setter once more with the clamped value
            return;
        }
        _settings.DefaultThreshold = clamped;
        _store.RequestSave(_settings);
        Main.ApplyThresholdsToAllTiles();
    }

    partial void OnDefaultThresholdEnabledChanged(bool value)
    {
        _settings.DefaultThresholdEnabled = value;
        _store.RequestSave(_settings);
        Main.ApplyThresholdsToAllTiles();
    }

    partial void OnDefaultThresholdWeeklyChanged(double value)
    {
        var clamped = SettingsRanges.ClampThreshold(value);
        if (Math.Abs(clamped - value) > 0.001)
        {
            DefaultThresholdWeekly = clamped; // re-enters this setter once more with the clamped value
            return;
        }
        _settings.DefaultThresholdWeekly = clamped;
        _store.RequestSave(_settings);
        Main.ApplyThresholdsToAllTiles();
    }

    partial void OnDefaultThresholdWeeklyEnabledChanged(bool value)
    {
        _settings.DefaultThresholdWeeklyEnabled = value;
        _store.RequestSave(_settings);
        Main.ApplyThresholdsToAllTiles();
    }

    partial void OnDefaultThresholdOtherChanged(double value)
    {
        var clamped = SettingsRanges.ClampThreshold(value);
        if (Math.Abs(clamped - value) > 0.001)
        {
            DefaultThresholdOther = clamped; // re-enters this setter once more with the clamped value
            return;
        }
        _settings.DefaultThresholdOther = clamped;
        _store.RequestSave(_settings);
        Main.ApplyThresholdsToAllTiles();
    }

    partial void OnDefaultThresholdOtherEnabledChanged(bool value)
    {
        _settings.DefaultThresholdOtherEnabled = value;
        _store.RequestSave(_settings);
        Main.ApplyThresholdsToAllTiles();
    }

    partial void OnNotifyOnResetChanged(bool value)
    {
        _settings.NotifyOnReset = value;
        _store.RequestSave(_settings);
        RefreshNotifyPreset();
    }

    partial void OnNotifyUnusedQuotaChanged(bool value)
    {
        _settings.NotifyUnusedQuota = value;
        _store.RequestSave(_settings);
        RefreshNotifyPreset();
    }

    partial void OnShowTileTokenCostChanged(bool value)
    {
        _settings.ShowTileTokenCost = value;
        _store.RequestSave(_settings);
        Main.CostSettingsChanged();
    }

    partial void OnForecastAlertEnabledChanged(bool value)
    {
        _settings.ForecastAlertEnabled = value;
        _store.RequestSave(_settings);
        RefreshNotifyPreset();
    }

    partial void OnLimitReachedAlertEnabledChanged(bool value)
    {
        _settings.LimitReachedAlertEnabled = value;
        _store.RequestSave(_settings);
        RefreshNotifyPreset();
    }

    partial void OnSaveEnergyOnBatteryChanged(bool value)
    {
        _settings.SaveEnergyOnBattery = value;
        _store.RequestSave(_settings);
        Main.UpdateSaveEnergyOnBattery(value);
    }

    partial void OnStatsWeeklyCopyChanged(bool value)
    {
        _settings.StatsWeeklyCopy = value;
        _store.RequestSave(_settings);
        if (Stats.StatsIndexerService.Shared is { } indexer)
            indexer.WeeklyCopyEnabled = value;
    }

    partial void OnCheckForUpdatesChanged(bool value)
    {
        _settings.CheckForUpdates = value;
        _store.RequestSave(_settings);
        // Also reached through an import and an edited settings.ini: both set this property.
        Main.Update.SettingsChanged();
    }

    /// <summary>The About window's own seam into the daily update check, shared with the notice bar in
    /// the main window (see <see cref="UpdateNoticeViewModel"/>) so one check serves both.</summary>
    internal Task<UpdateCheck.Release?> CheckForUpdateAsync(CancellationToken ct) => Main.Update.CheckAsync(ct);

    partial void OnQuietHoursEnabledChanged(bool value)
    {
        _settings.QuietHoursEnabled = value;
        _store.RequestSave(_settings);
    }

    partial void OnShowPaceMarkerChanged(bool value)
    {
        _settings.ShowPaceMarker = value;
        _store.RequestSave(_settings);
        Main.ApplyShowPaceMarkerToAllTiles(value);
    }

    partial void OnShowPaceBelowHintChanged(bool value)
    {
        _settings.ShowPaceBelowHint = value;
        _store.RequestSave(_settings);
        Main.ApplyShowPaceBelowHintToAllTiles(value);
    }

    partial void OnShowCostEstimateChanged(bool value)
    {
        _settings.ShowCostEstimate = value;
        _store.RequestSave(_settings);
        Main.CostSettingsChanged();
    }

    partial void OnAllDaysAllowedChanged(bool value)
    {
        // The day list stays as it is: switching the box back off finds the same days unchecked.
        _settings.AllDaysAllowed = value;
        _store.RequestSave(_settings);
    }

    /// <summary>A day check box was ticked or cleared: its name joins or leaves the stored list.</summary>
    private void OnQuietDayChanged(DayOfWeek day, bool allowed)
    {
        var quiet = new HashSet<string>(_settings.QuietDays, StringComparer.OrdinalIgnoreCase);
        if (allowed)
            quiet.Remove(day.ToString());
        else
            quiet.Add(day.ToString());
        _settings.QuietDays = QuietHours.NormalizeDays(quiet);
        _store.RequestSave(_settings);
    }

    private void RebuildQuietDays()
    {
        QuietDays.Clear();
        foreach (var day in QuietHours.WeekOrder)
            QuietDays.Add(new QuietDayViewModel(day, !_settings.QuietDays.Contains(day.ToString(), StringComparer.OrdinalIgnoreCase), OnQuietDayChanged));
    }

    partial void OnQuietHoursStartTextChanged(string value)
    {
        if (TryParseTime(value))
        {
            QuietHoursStartInvalid = false;
            _settings.QuietHoursStart = value;
            _store.RequestSave(_settings);
        }
        else
        {
            // A value that does not parse shows a red border; the previous stored value stays in
            // effect rather than being overwritten with something QuietHours could not use.
            QuietHoursStartInvalid = true;
        }
    }

    partial void OnQuietHoursEndTextChanged(string value)
    {
        if (TryParseTime(value))
        {
            QuietHoursEndInvalid = false;
            _settings.QuietHoursEnd = value;
            _store.RequestSave(_settings);
        }
        else
        {
            QuietHoursEndInvalid = true;
        }
    }

    private static bool TryParseTime(string value) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Enable/Disable now report whether Windows actually accepted the registry write
    /// (locked-down policy, missing permission) instead of throwing - a refusal shows a message and
    /// puts the checkbox back to the registry's real state rather than a wish that never took.
    /// <see cref="_revertingAutostart"/> stops that revert from itself trying (and possibly
    /// re-refusing) the same registry write a second time: it is set only while
    /// <see cref="Autostart"/> is being written back to the already-known-real value.</summary>
    partial void OnAutostartChanged(bool value)
    {
        if (_revertingAutostart)
            return;

        var applied = true;
        if (value)
        {
            var exePath = Environment.ProcessPath;
            if (exePath is not null)
                applied = _enableAutostart(exePath);
        }
        else
        {
            applied = _disableAutostart();
        }

        if (!applied)
        {
            _showMessage(LocalizationService.Instance["Settings.AutostartRefused"]);
            var actual = _isAutostartEnabled();
            _revertingAutostart = true;
            try
            {
                Autostart = actual;
            }
            finally
            {
                _revertingAutostart = false;
            }
            _settings.Autostart = actual;
            _store.RequestSave(_settings);
            return;
        }

        // Settings.Autostart is kept only as an informational mirror - the registry decides.
        _settings.Autostart = value;
        _store.RequestSave(_settings);
    }

    [RelayCommand]
    private void RefreshNow() => Main.RefreshNow();

    [RelayCommand]
    private static void OpenLogsFolder()
    {
        ShellOpen.TryOpenFolder(AppPaths.LogsDirectory);
    }

    /// <summary>Same body as <see cref="OpenLogsFolder"/>, against the data folder itself - settings,
    /// backup and every provider's history, one level up from the logs folder that already had a
    /// button of its own.</summary>
    [RelayCommand]
    private static void OpenDataFolder()
    {
        ShellOpen.TryOpenFolder(AppPaths.DataDirectory);
    }

    /// <summary>Opens settings.ini in the editor Windows uses for .ini files, writing it first when
    /// it is missing.</summary>
    [RelayCommand]
    private void OpenSettingsIni()
    {
        _store.EnsureIniFile(_settings);
        var path = _store.IniFilePath;
        if (File.Exists(path))
            ShellOpen.TryOpen(path);
    }

    /// <summary>True while the removal of another PC or a trim runs on a worker.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveImportedPcCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenTrimDialogCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveTrimRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastTrimCommand))]
    [NotifyCanExecuteChangedFor(nameof(ChooseDataFolderCommand))]
    private bool isDataWorkBusy;

    // Not while the data folder moves: the work would write the old folder after the copy has run.
    private bool CanRunDataWork() => !IsDataWorkBusy && !IsMovingData;

    /// <summary>A copy of <paramref name="settings"/> without what only means something on this PC and
    /// what an import never takes over: the window block, the PC's id and the PCs imported from, the
    /// discovered usage paths, this PC's session and report folders, the hints and update state seen
    /// here, the extra accounts of this PC, and the account bookkeeping (credit balance, last plan, plan
    /// change, sign-out).</summary>
    internal static AppSettings WithoutMachineLocalState(AppSettings settings)
    {
        var copy = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(settings, SettingsStore.JsonOptions), SettingsStore.JsonOptions) ?? new AppSettings();
        copy.Window = new WindowSettings();
        copy.MachineId = "";
        copy.ImportedMachines = [];
        copy.WebUsagePaths = [];
        copy.StatsExtraFolders = [];
        copy.SharedFolder = "";
        copy.TrayHintShown = false;
        copy.WelcomeShown = false;
        copy.ClickThroughHintShown = false;
        copy.LastUpdateCheckUtc = null;
        copy.KnownLatestTag = null;
        copy.KnownLatestUrl = null;
        copy.AlertsMutedUntil = null;
        foreach (var extraAccount in copy.Providers.Keys.Where(key => key.Contains('#')).ToList())
            copy.Providers.Remove(extraAccount);
        foreach (var providerSettings in copy.Providers.Values)
        {
            providerSettings.ApiCredit = null;
            providerSettings.NoApiOrganization = false;
            providerSettings.LastPlan = "";
            providerSettings.PlanChange = null;
            providerSettings.Disconnected = false;
        }

        copy.Accounts = AppSettings.CreateDefaultAccounts();
        copy.CopilotAccountLogins = [];
        return copy;
    }

    private static string? ShowRealFolderDialog()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = AppPaths.DataDirectory };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    /// <summary>
    /// Moves every file this app itself keeps to a folder the user picked, in the order that actually
    /// matters: flush whatever debounced settings save is still pending, copy the token index on a
    /// worker thread (it can be large), then copy the settings, notification and history files on the
    /// UI thread, where no append or save can interleave, THEN write the pointer file, THEN redirect
    /// the stores this process already has open. The pointer must never point somewhere the copy did
    /// not actually reach, so a failed copy leaves the old folder in use. Nothing is ever deleted from
    /// the old folder; the user is told it can be removed by hand.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChooseDataFolder))]
    private async Task ChooseDataFolderAsync()
    {
        var destination = _askForDataFolder();
        if (destination is null)
            return;

        var source = _store.DataDirectory;
        if (AppPaths.SameDirectory(destination, source))
            return; // already there

        // The copy overwrites stats.db and settings.json, so a folder that already holds a copy's data
        // is refused (the running everyday copy's included), except this copy's own default folder:
        // the old copy stays behind there after a move away, and moving back has to be possible.
        var holdsMessage = LocalizationService.Instance["Settings.DataFolderHoldsData"];
        if (AppPaths.IsSecondInstance && AppPaths.SameDirectory(destination, AppPaths.EverydayDataDirectory()))
        {
            _showMessage(holdsMessage);
            return;
        }

        if (_fileExists(Path.Combine(destination, Stats.StatsStore.DatabaseFileName)) || _fileExists(Path.Combine(destination, AppPaths.SettingsFileName)))
        {
            if (!AppPaths.SameDirectory(destination, OwnDefaultDataDirectory()))
            {
                _showMessage(holdsMessage);
                return;
            }

            if (!_confirmReplaceOldCopy(destination))
                return;
        }

        // Windows empties temporary folders, and the next start ignores a pointer into one.
        if (AppPaths.IsUnderRoot(Path.GetFullPath(destination), Path.GetTempPath()))
        {
            _showMessage(LocalizationService.Instance["Settings.DataFolderTemp"]);
            return;
        }

        // A share, a drive that can go away or a sync folder: the index keeps a rollback journal beside
        // it there, so the user decides knowingly; declining keeps the folder in use.
        if (AppPaths.ClassifyFolderRisk(destination) != AppPaths.FolderRisk.None && !_confirmRiskyFolder(destination))
            return;

        _store.SaveNow(_settings); // drain a still-pending debounced save before anything else moves

        AppPaths.TryCreatePrivateDirectory(destination);
        if (!AppPaths.TryEnsureWritableDirectory(destination))
        {
            _showMessage(LocalizationService.Instance["Settings.DataFolderRefused"]);
            return;
        }

        IsMovingData = true;
        try
        {
            try
            {
                await Task.Run(() => _copyIndex(source, destination));
                // Back on the UI thread: flush the settings, then copy the small files while nothing
                // else writes them.
                _store.SaveNow(_settings);
                _copySmallFiles(source, destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                // The copy did not fully land - the pointer below is never written, so this process (and
                // the next launch) keeps using the old folder, whatever partial state
                // is now sitting in the destination the user picked.
                _showMessage(LocalizationService.Instance["Settings.DataFolderRefused"]);
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.LocationPointerFile)!);
                File.WriteAllText(AppPaths.LocationPointerFile, destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _showMessage(LocalizationService.Instance["Settings.DataFolderRefused"]);
                return;
            }

            AppPaths.SetOverride(destination);
            AppPaths.EnsureDataMarker();
            _store.Redirect(destination);
            Main.RedirectHistoryStore(destination);
            if (!ReferenceEquals(_historyStore, Main.HistoryStore))
                _historyStore.Redirect(destination);
            DataFolderPath = AppPaths.DataDirectory; // the settings row shows the new path without a restart

            _store.SaveNow(_settings); // now lands in the new folder - _store was just redirected above

            _showMessage(LocalizationService.Instance.Format("Settings.DataFolderMoved", destination));
        }
        finally
        {
            IsMovingData = false;
        }
    }

    // A move, a backup or restore and the data work each change the folder the others read or write.
    private bool CanChooseDataFolder() => !IsMovingData && !IsBackupBusy && !IsDataWorkBusy && CanMoveDataFolder;

    internal static void CopyIndexFiles(string source, string destination)
    {
        // The token index is the only copy of past usage once the tools delete their own session
        // files, so it moves along; every StatsStore follows the data folder on its next open.
        Stats.StatsStore.CopyIndex(source, destination);
        // Every migration backup (stats.v4.bak, stats.v5.bak, ...) stays next to the index it protects.
        foreach (var backup in Directory.EnumerateFiles(source, "stats.v*.bak"))
            CopyIfExists(backup, Path.Combine(destination, Path.GetFileName(backup)));
        // The weekly copies of the index are the other safety net and follow the index as well.
        var copyFolder = Path.Combine(source, Stats.StatsStore.WeeklyCopyFolder);
        if (Directory.Exists(copyFolder))
        {
            var target = Path.Combine(destination, Stats.StatsStore.WeeklyCopyFolder);
            Directory.CreateDirectory(target);
            foreach (var copy in Directory.EnumerateFiles(copyFolder, "stats-*.db"))
                CopyIfExists(copy, Path.Combine(target, Path.GetFileName(copy)));
        }
    }

    private static void CopySmallFiles(string source, string destination)
    {
        foreach (var name in new[] { AppPaths.SettingsFileName, AppPaths.SettingsFileName + ".bak", SettingsIni.FileName, AppPaths.NotificationsFileName })
            CopyIfExists(Path.Combine(source, name), Path.Combine(destination, name));
        foreach (var historyFile in Directory.EnumerateFiles(source, AppPaths.HistoryFilePrefix + "*" + AppPaths.HistoryFileExtension))
            CopyIfExists(historyFile, Path.Combine(destination, Path.GetFileName(historyFile)));
    }

    private static void CopyIfExists(string sourcePath, string destinationPath)
    {
        if (File.Exists(sourcePath))
            File.Copy(sourcePath, destinationPath, overwrite: true);
    }

    /// <summary>True while a backup, restore or history import runs; the three buttons wait.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportPcCommand))]
    [NotifyCanExecuteChangedFor(nameof(ChooseDataFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenTrimDialogCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveTrimRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(UndoLastTrimCommand))]
    private bool isBackupBusy;

    // Held while a backup, restore or import runs, so an automatic update waits until it is over.
    private IDisposable? _backupActivity;

    partial void OnIsBackupBusyChanged(bool value)
    {
        if (value)
            _backupActivity ??= BackupActivity.Begin();
        else
        {
            _backupActivity?.Dispose();
            _backupActivity = null;
        }
    }

    private bool CanRunBackupAction() => !IsBackupBusy && !IsMovingData;

    /// <summary>The other PCs whose token history sits in this PC's index, listed under the import button.</summary>
    public ObservableCollection<ImportedPcRow> ImportedPcs { get; } = [];

    public bool HasImportedPcs => ImportedPcs.Count > 0;

    internal Task ImportedPcsLoadTask { get; private set; } = Task.CompletedTask;

    private int _importedPcsSequence;

    /// <summary>Starts the list over; the index is read on a pool thread (it can wait on the indexer's
    /// write lock or sit on a drive that is gone), so the rows fill in a moment after the window shows.</summary>
    private void RebuildImportedPcs()
    {
        ImportedPcsLoadTask = RebuildImportedPcsAsync();
    }

    private async Task RebuildImportedPcsAsync()
    {
        var sequence = ++_importedPcsSequence;
        // Every label the index holds rows for, whoever put it there, plus the entries kept in the settings.
        var ids = _readsMachineList ? await Task.Run(() => _statsStore.ListMachines().ToList()) : [];
        if (sequence != _importedPcsSequence)
            return;

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var machine in _settings.ImportedMachines)
            names.TryAdd(machine.Id, machine.Name);

        foreach (var id in names.Keys)
        {
            if (!ids.Contains(id, StringComparer.Ordinal))
                ids.Add(id);
        }

        var unknown = LocalizationService.Instance["Settings.Machine.Unknown"];
        var unknownCount = ids.Count(id => !names.ContainsKey(id));
        ImportedPcs.Clear();
        foreach (var id in ids)
        {
            var name = names.TryGetValue(id, out var known) ? known : unknownCount > 1 ? TextCompose.WithDetail(unknown, id[..Math.Min(8, id.Length)]) : unknown;
            ImportedPcs.Add(new ImportedPcRow(id, name));
        }

        OnPropertyChanged(nameof(HasImportedPcs));
    }

    /// <summary>This PC's id, created here too when a settings object never went through a load.</summary>
    private string EnsureMachineId()
    {
        if (!BackupService.TryNormalizeMachineId(_settings.MachineId, out var id))
        {
            id = Guid.NewGuid().ToString("D");
            _settings.MachineId = id;
            _store.RequestSave(_settings);
        }

        return id;
    }

    /// <summary>One zip with everything in the data folder (never the web sign-in profiles), written
    /// under its final name only once complete. Cancelling the dialog does nothing.</summary>
    [RelayCommand(CanExecute = nameof(CanRunBackupAction))]
    private async Task CreateBackupAsync()
    {
        if (await SaveBackupFileAsync("Settings.ExportFailed") == BackupOutcome.Saved)
            _showMessage(LocalizationService.Instance["Settings.Backup.Saved"]);
    }

    private enum BackupOutcome { Cancelled, Failed, Saved }

    /// <summary>Asks where to save a backup and writes it (the dialog and the zip are what
    /// <see cref="CreateBackupAsync"/> and the backup before a deletion share). A cancelled dialog does
    /// nothing; a failed write shows <paramref name="failedMessageKey"/> and reports it as failed.</summary>
    private async Task<BackupOutcome> SaveBackupFileAsync(string failedMessageKey)
    {
        var path = _askForBackupSavePath($"ai-usage-backup-{DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.zip");
        if (path is null)
            return BackupOutcome.Cancelled;

        var machineId = EnsureMachineId();
        _store.SaveNow(_settings); // the file on disk holds what is on screen
        var dataDirectory = _store.DataDirectory;
        IsBackupBusy = true;
        try
        {
            await Task.Run(() => BackupService.Create(dataDirectory, path, AppInfo.Version, machineId, Environment.MachineName, DateTimeOffset.Now));
            return BackupOutcome.Saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _showMessage(LocalizationService.Instance[failedMessageKey]);
            return BackupOutcome.Failed;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    /// <summary>
    /// Checks the chosen backup completely (a foreign, damaged, unsafe or newer file is refused here,
    /// with nothing changed), asks for confirmation, then hands the restore to the next start: the
    /// request is written, the program starts itself again and ends. The new process applies it before
    /// it opens any data file.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRunBackupAction))]
    private async Task RestoreBackupAsync()
    {
        var path = _askForBackupOpenPath();
        if (path is null)
            return;

        IsBackupBusy = true;
        try
        {
            var inspection = await Task.Run(() => BackupService.Inspect(path));
            if (!inspection.IsAccepted)
            {
                _showMessage(LocalizationService.Instance["Settings.Backup.Refused"]);
                return;
            }

            var dataDirectory = _store.DataDirectory;
            var setAside = BackupService.PlanSetAside(dataDirectory, DateTime.Now);
            var choice = _confirmRestore(setAside, RestorePreviewLine(inspection.Summary));
            if (choice == RestoreChoice.Cancel)
                return;

            if (choice == RestoreChoice.SettingsOnly)
            {
                await RestoreSettingsOnlyAsync(path);
                return;
            }

            _store.SaveNow(_settings);
            try
            {
                // The next start reads a local copy: the request refuses a path on a network share.
                var localCopy = await Task.Run(() => BackupService.CopyForPendingRestore(dataDirectory, path));
                BackupService.SchedulePendingRestore(dataDirectory, localCopy, setAside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                BackupService.CancelPendingRestore(dataDirectory);
                _showMessage(LocalizationService.Instance["Settings.RestoreNotScheduled"]);
                return;
            }

            if (!_restartApp())
            {
                BackupService.CancelPendingRestore(dataDirectory);
                _showMessage(LocalizationService.Instance["Settings.RestoreRestartFailed"]);
            }
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    /// <summary>The settings entry of a backup is read on a worker and applied live: no set-aside,
    /// no restart, history and token index stay as they are.</summary>
    private async Task RestoreSettingsOnlyAsync(string backupPath)
    {
        var json = await Task.Run(() => BackupService.ReadSettingsText(backupPath, MaxSettingsOnlyChars));
        ApplySettingsOnly(json);
    }

    /// <summary>A settings file of a backup is a few KB; anything past this is not one.</summary>
    private const int MaxSettingsOnlyChars = 1024 * 1024;

    /// <summary>Takes over the settings text of a backup the way a restore would, minus everything that
    /// only means something on this PC (<see cref="WithoutMachineLocalState"/>). A text that fails the
    /// gate of <see cref="SettingsStore.Validate"/> changes nothing and shows the refusal.</summary>
    internal void ApplySettingsOnly(string? json)
    {
        var loc = LocalizationService.Instance;
        var loaded = json is { Length: <= MaxSettingsOnlyChars } ? SettingsStore.Validate(json).Settings : null;
        if (loaded is null)
        {
            _showMessage(loc["Settings.ImportRefused"]);
            return;
        }

        ApplyLoaded(WithoutMachineLocalState(loaded), keepLocalAccountSettings: true);
        _showMessage(loc["Settings.ImportDone"]);
    }

    private static bool ShowRealRiskyFolderConfirm(string folder)
    {
        var loc = LocalizationService.Instance;
        var dialog = new Views.ConfirmWindow(loc["Settings.DataFolder.Risky.Title"], loc["Settings.DataFolder.Risky.Body"],
            loc["Settings.DataFolder.Risky.UseAnyway"], loc["Action.Cancel"]);
        Views.OwnerWindowResolver.ApplyOwner(dialog, null);
        return dialog.ShowDialog() == true;
    }

    /// <summary>This copy's own default data folder: where its pointer file lives, which for the
    /// second instance is its own subfolder, never the everyday copy's.</summary>
    private static string OwnDefaultDataDirectory() => Path.GetDirectoryName(AppPaths.LocationPointerFile)!;

    private static bool ShowRealReplaceConfirm(string folder)
    {
        var loc = LocalizationService.Instance;
        var dialog = new Views.ConfirmWindow(AppInfo.ProductName, loc["Settings.DataFolder.Replace.Body"],
            loc["Settings.DataFolder.Replace.Button"], loc["Action.Cancel"]);
        Views.OwnerWindowResolver.ApplyOwner(dialog, null);
        return dialog.ShowDialog() == true;
    }

    /// <summary>One line on what the chosen backup holds, shown above the restore question; empty when
    /// the backup gave no summary.</summary>
    internal static string RestorePreviewLine(BackupSummary? summary)
    {
        if (summary is null)
            return "";

        var loc = LocalizationService.Instance;
        var culture = CultureInfo.CurrentCulture;
        var created = summary.Created.ToLocalTime().ToString("g", culture);
        if (summary is not { HistoryFrom: { } from, HistoryTo: { } to, AccountsWithHistory: > 0 and var accounts })
            return loc.Format("Settings.Backup.Preview.NoHistory", created);

        return loc.FormatCount("Settings.Backup.Preview", accounts,
            created, from.ToLocalTime().ToString("d", culture), to.ToLocalTime().ToString("d", culture), accounts);
    }

    private static RestoreChoice ShowRealRestoreConfirm(string setAsideFolder, string previewLine)
    {
        var loc = LocalizationService.Instance;
        var question = loc.Format("Settings.Backup.RestoreConfirm", setAsideFolder);
        var dialog = new Views.ConfirmWindow(AppInfo.ProductName, previewLine.Length == 0 ? question : previewLine + "\n\n" + question,
            loc["Settings.Backup.RestoreButton"], loc["Action.Cancel"],
            showExtraOption: true, extraOptionText: loc["Settings.Backup.SettingsOnly"]);
        Views.OwnerWindowResolver.ApplyOwner(dialog, null);
        if (dialog.ShowDialog() != true)
            return RestoreChoice.Cancel;

        return dialog.ExtraOptionChecked ? RestoreChoice.SettingsOnly : RestoreChoice.Everything;
    }

    /// <summary>Starts this program again the way a portable update does (the new copy waits for this
    /// one to end) and shuts this one down. False when the new copy could not be started.</summary>
    private static bool RestartForRestore()
    {
        if (Environment.ProcessPath is not { } exe)
            return false;

        var arguments = UpdateHost.RestartArguments(Environment.GetCommandLineArgs(), Environment.ProcessId);

        try
        {
            using var started = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, arguments) { UseShellExecute = false });
            if (started is null)
                return false;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }

        App.RequestShutdown();
        return true;
    }

    private static string? ShowRealBackupSaveDialog(string suggestedFileName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = suggestedFileName,
            Filter = LocalizationService.Instance["Settings.Backup.Filter"],
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static string? ShowRealBackupOpenDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = LocalizationService.Instance["Settings.Backup.Filter"],
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>What the history import found out, handed back from the worker thread.</summary>
    private enum ImportOutcome { Refused, SamePc, Imported }

    /// <summary>
    /// Brings the token history of another PC in from one of its backups: only the token index, filed
    /// under that PC's id, so importing the same PC again replaces its rows instead of adding to
    /// them. A backup from this PC is refused; this PC's own rows are never touched.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRunBackupAction))]
    private async Task ImportPcAsync()
    {
        var path = _askForBackupOpenPath();
        if (path is null)
            return;

        var ownId = EnsureMachineId();
        IsBackupBusy = true;
        try
        {
            var (outcome, days, id, name) = await Task.Run(() =>
            {
                try
                {
                    using var source = BackupService.OpenForImport(path, out _);
                    if (source is null)
                        return (ImportOutcome.Refused, 0, "", "");
                    if (string.Equals(source.Manifest.MachineId, ownId, StringComparison.OrdinalIgnoreCase))
                        return (ImportOutcome.SamePc, 0, "", "");

                    var imported = _statsStore.ImportMachine(source.StatsDatabasePath, source.Manifest.MachineId, ownId);
                    return imported is { } count
                        ? (ImportOutcome.Imported, count, source.Manifest.MachineId, source.Manifest.MachineName)
                        : (ImportOutcome.Refused, 0, "", "");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (ImportOutcome.Refused, 0, "", "");
                }
            });

            var loc = LocalizationService.Instance;
            switch (outcome)
            {
                case ImportOutcome.SamePc:
                    _showMessage(loc["Settings.Backup.SamePc"]);
                    break;
                case ImportOutcome.Imported:
                    _settings.ImportedMachines.RemoveAll(machine => machine.Id == id);
                    _settings.ImportedMachines.Add(new ImportedMachine { Id = id, Name = name, Imported = DateTimeOffset.Now });
                    _store.RequestSave(_settings);
                    await RebuildImportedPcsAsync();
                    Stats.StatsIndexerService.Shared?.RefreshSnapshotInBackground();
                    _showMessage(loc.FormatCount("Settings.Backup.Imported", days, days, name));
                    break;
                default:
                    _showMessage(loc["Settings.Backup.Refused"]);
                    break;
            }
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    /// <summary>Deletes the rows of one other PC and forgets it. Only labels in the list are accepted.</summary>
    [RelayCommand(CanExecute = nameof(CanRunDataWork))]
    private async Task RemoveImportedPcAsync(string? machineId)
    {
        if (machineId is null || !ImportedPcs.Any(row => row.Id == machineId))
            return;

        bool removed;
        IsDataWorkBusy = true;
        try
        {
            removed = await Task.Run(() =>
            {
                try
                {
                    return _removeMachine(machineId);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            });
        }
        finally
        {
            IsDataWorkBusy = false;
        }

        if (!removed)
        {
            _showMessage(LocalizationService.Instance["Settings.Machine.RemoveFailed"]);
            return;
        }

        _settings.ImportedMachines.RemoveAll(machine => machine.Id == machineId);
        _store.RequestSave(_settings);
        await RebuildImportedPcsAsync();
        Stats.StatsIndexerService.Shared?.RefreshSnapshotInBackground();
    }

    /// <summary>
    /// Reset to defaults, behind a confirmation prompt: every preference this window
    /// itself surfaces goes back to <see cref="AppSettings"/>'s own defaults and is re-applied to the
    /// live app immediately via <see cref="ApplyLoaded"/>. <paramref name="alsoDeleteHistory"/>,
    /// when true, additionally deletes every provider's recorded history - the confirmation dialog's
    /// own extra checkbox defaults this to false, so resetting preferences alone never touches it.
    /// </summary>
    public void ResetToDefaults(bool alsoDeleteHistory = false)
    {
        ApplyLoaded(new AppSettings());

        if (alsoDeleteHistory)
        {
            _historyStore.DeleteAll(Main.Tiles.SelectMany(tile => MainViewModel.HistoryIdsOf(tile.ProviderId)).ToList());
            Main.RefreshHistoryForAllTiles();
        }
    }

    /// <summary>
    /// Copies every preference <paramref name="source"/> carries into the live <see cref="AppSettings"/>
    /// and re-applies each one to the running app immediately, then saves - the one code path behind
    /// both <see cref="ResetToDefaults"/> (source is a brand new <see cref="AppSettings"/>) and
    /// <see cref="ApplySettingsOnly"/> (source is whatever <see cref="SettingsStore.Validate"/> just
    /// accepted), so neither can leave the window and the settings file disagreeing with each other.
    /// <see cref="Models.AppSettings.Window"/> is deliberately never copied: a rectangle from a fresh
    /// default or from another machine is the one value that is certainly wrong for this one, so the
    /// running window always keeps its own place and size.
    /// </summary>
    private void ApplyLoaded(AppSettings source, bool keepLocalAccountSettings = false)
    {
        ApplyLoadedCore(source, keepLocalAccountSettings);
        SettingsReplaced?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Takes over an edited settings.ini: <paramref name="edited"/> is a copy of the live
    /// settings with the file laid over it. The same path as an import, plus the two folder lists an
    /// import leaves alone because another PC's folders mean nothing here. The autostart line counts
    /// only when the user changed it (<paramref name="autostartEdited"/>, by default: it differs from
    /// the live value); otherwise an edit of another line keeps the real autostart state, which the
    /// Windows startup list can have changed behind the remembered value.</summary>
    internal void ApplyFromIni(AppSettings edited, bool? autostartEdited = null)
    {
        if (!(autostartEdited ?? edited.Autostart != _settings.Autostart))
        {
            // Keep what Windows says; the window's switch follows it without writing to the registry.
            var actual = _isAutostartEnabled();
            edited.Autostart = actual;
            _revertingAutostart = true;
            try
            {
                Autostart = actual;
            }
            finally
            {
                _revertingAutostart = false;
            }
        }

        _settings.StatsExtraFolders = [.. edited.StatsExtraFolders];
        var sharedFolderChanged = !string.Equals(_settings.SharedFolder, edited.SharedFolder, StringComparison.Ordinal);
        _settings.SharedFolder = edited.SharedFolder;
        RebuildStatsExtraFolders();
        if (Stats.StatsIndexerService.Shared is { } indexer)
            indexer.ExtraClaudeRoots = _settings.StatsExtraFolders;
        ApplyLoaded(edited, keepLocalAccountSettings: true);
        if (sharedFolderChanged)
            PushSharedFolder();
    }

    /// <summary>Raised after a reset or an import has replaced the settings and saved them, so an open
    /// window that shows some of them can read them again.</summary>
    public event EventHandler? SettingsReplaced;

    /// <summary>The per-provider settings of <paramref name="incoming"/> as they apply on this PC: an
    /// extra account key of another PC means nothing here and is dropped, and an account of this PC the
    /// incoming file does not know gets its own earlier settings back (an import) or fresh ones (a reset),
    /// never none, so the account keeps its name, thresholds and refresh choice.</summary>
    private Dictionary<string, ProviderSettings> ProvidersForThisMachine(
        Dictionary<string, ProviderSettings>? incoming, Dictionary<string, ProviderSettings> previous, bool keepLocalAccountSettings)
    {
        var result = new Dictionary<string, ProviderSettings>();
        foreach (var (key, value) in incoming ?? AppSettings.CreateDefaultProviders())
        {
            if (key.Contains('#') && !_settings.Accounts.ContainsKey(key))
                continue;
            // A balance read on this PC stays; one in a foreign file never comes along.
            value.ApiCredit = previous.TryGetValue(key, out var kept) ? kept.ApiCredit : null;
            value.NoApiOrganization = kept?.NoApiOrganization ?? false;
            // The plan an account is on is read from this PC's own sign-in, never taken from a file.
            value.LastPlan = kept?.LastPlan ?? "";
            value.PlanChange = kept?.PlanChange;
            result[key] = value;
        }

        foreach (var accountKey in _settings.Accounts.Keys)
        {
            if (result.ContainsKey(accountKey))
                continue;

            if (keepLocalAccountSettings && previous.TryGetValue(accountKey, out var local))
            {
                // The imported orders are numbered without it: its place is worked out again.
                local.Order = -1;
                result[accountKey] = local;
            }
            else
            {
                result[accountKey] = new ProviderSettings();
            }
        }

        return result;
    }

    private void ApplyLoadedCore(AppSettings source, bool keepLocalAccountSettings)
    {
        _settings.RefreshSeconds = source.RefreshSeconds;
        _settings.RemoteRefreshMinutes = source.RemoteRefreshMinutes;
        _settings.WindowLayer = source.WindowLayer;
        _settings.TaskbarButton = TaskbarButtonPolicy.Normalize(source.TaskbarButton);
        _settings.HideProviderAction = HideProviderActions.Normalize(source.HideProviderAction);
        _settings.Layout = source.Layout;
        _settings.TileOrderMode = source.TileOrderMode;
        _settings.Theme = source.Theme;
        _settings.Language = source.Language;
        _settings.Autostart = source.Autostart;
        _settings.HistoryRetentionDays = source.HistoryRetentionDays;
        _settings.MicaEnabled = source.MicaEnabled;
        _settings.ChartRange = source.ChartRange;
        _settings.ShowPreviousWeekLine = source.ShowPreviousWeekLine;
        _settings.StatusLineProviders = [.. source.StatusLineProviders];
        _settings.StatusLineHidden = [.. source.StatusLineHidden];
        _settings.StatusLineOneLine = source.StatusLineOneLine;
        _settings.ShowPaceMarker = source.ShowPaceMarker;
        _settings.ShowPaceBelowHint = source.ShowPaceBelowHint;
        _settings.ShowCostEstimate = source.ShowCostEstimate;
        _settings.CostCurrency = Enum.IsDefined(source.CostCurrency) ? source.CostCurrency : CostCurrency.Usd;
        _settings.HideOnFullscreen = source.HideOnFullscreen;
        _settings.ZoomPercent = source.ZoomPercent;
        _settings.HiddenRefreshMinutes = HiddenRefresh.Normalize(source.HiddenRefreshMinutes);
        _settings.ShowTooltips = source.ShowTooltips;
        _settings.TileDensity = source.TileDensity;
        _settings.DayGridShownOnce = source.DayGridShownOnce;
        _settings.DefaultThreshold = source.DefaultThreshold;
        _settings.DefaultThresholdEnabled = source.DefaultThresholdEnabled;
        _settings.DefaultThresholdWeekly = source.DefaultThresholdWeekly;
        _settings.DefaultThresholdWeeklyEnabled = source.DefaultThresholdWeeklyEnabled;
        _settings.DefaultThresholdOther = source.DefaultThresholdOther;
        _settings.DefaultThresholdOtherEnabled = source.DefaultThresholdOtherEnabled;
        _settings.NotifyOnReset = source.NotifyOnReset;
        _settings.NotifyUnusedQuota = source.NotifyUnusedQuota;
        _settings.ShowTileTokenCost = source.ShowTileTokenCost;
        _settings.ForecastAlertEnabled = source.ForecastAlertEnabled;
        _settings.ForecastLeadMinutes = source.ForecastLeadMinutes;
        _settings.LimitReachedAlertEnabled = source.LimitReachedAlertEnabled;
        _settings.CheckForUpdates = source.CheckForUpdates;
        _settings.SaveEnergyOnBattery = source.SaveEnergyOnBattery;
        _settings.StatsWeeklyCopy = source.StatsWeeklyCopy;
        _settings.StatsOpenRange = source.StatsOpenRange;
        _settings.StatsWeekStart = source.StatsWeekStart;
        _settings.StatsHiddenSections = [.. source.StatsHiddenSections];
        _settings.QuietHoursEnabled = source.QuietHoursEnabled;
        _settings.AllDaysAllowed = source.AllDaysAllowed;
        _settings.QuietDays = [.. source.QuietDays];
        _settings.QuietHoursStart = source.QuietHoursStart;
        _settings.QuietHoursEnd = source.QuietHoursEnd;
        _settings.HotkeyEnabled = source.HotkeyEnabled;
        _settings.Hotkey = source.Hotkey;
        _settings.TrayProvider = source.TrayProvider;
        _settings.TrayWindow = source.TrayWindow;
        // Statistics window arrangement and view choices: an open window reads them again on SettingsReplaced.
        _settings.StatsSectionLayout = source.StatsSectionLayout?.Select(row => new Stats.StatsLayoutRow { Left = [.. row.Left], Right = [.. row.Right] }).ToList();
        _settings.StatsSectionsCollapsed = new Dictionary<string, bool>(source.StatsSectionsCollapsed ?? []);
        _settings.StatsProjectNames = Stats.ProjectMaps.Names(source.StatsProjectNames);
        _settings.StatsProjectMerges = Stats.ProjectMaps.Merges(source.StatsProjectMerges);
        _settings.StatsRange = source.StatsRange;
        _settings.StatsGrouping = source.StatsGrouping;
        _settings.StatsColorBy = source.StatsColorBy;
        _settings.StatsProvider = source.StatsProvider;
        _settings.StatsCustomFrom = source.StatsCustomFrom;
        _settings.StatsCustomTo = source.StatsCustomTo;
        var previousProviders = _settings.Providers;
        _settings.Providers = ProvidersForThisMachine(source.Providers, previousProviders, keepLocalAccountSettings);
        // A sign-out belongs to this machine (its browser profile is already gone), so neither a reset
        // nor an import may quietly resume reading an account the user disconnected here, or
        // disconnect one that is connected here.
        foreach (var providerSettings in _settings.Providers.Values)
            providerSettings.Disconnected = false;
        foreach (var (accountKey, previous) in previousProviders)
        {
            if (!previous.Disconnected)
                continue;
            if (!_settings.Providers.TryGetValue(accountKey, out var current))
                _settings.Providers[accountKey] = current = new ProviderSettings();
            current.Disconnected = true;
        }

        SetLayout(_settings.Layout);
        SetTileOrder(_settings.TileOrderMode);
        Main.WindowLayer = WindowLayers.Normalize(_settings.WindowLayer);
        Main.HideProviderAction = _settings.HideProviderAction;
        Main.ReloadTraySelection();
        Main.HotkeyEnabled = _settings.HotkeyEnabled;
        Main.HotkeyText = _settings.Hotkey;
        Main.UpdateRefreshInterval(_settings.RefreshSeconds);
        foreach (var tile in Main.Tiles)
        {
            var providerSettings = _settings.Providers.TryGetValue(tile.ProviderId, out var ps) ? ps : new ProviderSettings();
            Main.SetHidden(tile.ProviderId, hidden: !providerSettings.Visible);
            tile.ShowFiveHour = providerSettings.ShowFiveHour;
            tile.ShowWeekly = providerSettings.ShowWeekly;
            tile.ChartHidden = providerSettings.ChartHidden;
            tile.DensityPin = ProviderSettings.NormalizeDensityPin(providerSettings.DensityPin);
            tile.AccountName = providerSettings.AccountName;
            tile.AttentionDisabled = providerSettings.AttentionDisabled;
            tile.UnusedEarlyEnabled = providerSettings.UnusedEarlyEnabled;
            tile.UnusedEarlyDays = providerSettings.UnusedEarlyDays;
            tile.NotifyWaitingEnabled = providerSettings.NotifyWaitingEnabled;
            tile.NotifyUnusualUsage = providerSettings.NotifyUnusualUsage;
            Main.ApplyLocalOnlyFromSettings(tile, providerSettings.LocalOnly);
            tile.ReadingOff = providerSettings.ReadingOff;
            tile.ShowInTrayPopup = providerSettings.ShowInTrayPopup;
            tile.ShowApiGrantRow = providerSettings.ShowApiGrant;
            tile.BarColorMode = BarColorModes.Normalize(providerSettings.BarColorMode, tile.RealProviderId);
            tile.RefreshMinutes = providerSettings.RefreshMinutes;
            tile.SetPlanChange(providerSettings.PlanChange, DateTimeOffset.UtcNow);
            tile.HiddenWindows = [.. providerSettings.HiddenWindows];
            tile.SyncWindowVisibility();
        }
        Main.SetHidden(AppSettings.DayGridTileId,
            hidden: !(_settings.Providers.TryGetValue(AppSettings.DayGridTileId, out var grid) && grid.Visible));
        Main.ApplyStoredOrder();
        Main.SetDensityCommand.Execute(_settings.TileDensity);

        if (Enum.TryParse<AppTheme>(_settings.Theme, ignoreCase: true, out var theme))
            SetThemeCommand.Execute(theme);

        // Loaded values pick their row afresh: a pair that is a level shows that level, not the
        // "Custom values" row a user may have opened before the reset or import. The flag is cleared
        // after both values are in, since the first one alone can briefly form a pair of no level.
        RefreshSeconds = _settings.RefreshSeconds;
        RemoteRefreshMinutes = _settings.RemoteRefreshMinutes;
        SetCustomFreshness(false);
        RefreshFreshnessChoices();
        Main.RefreshProviderIntervalLabels();
        HistoryRetentionDays = _settings.HistoryRetentionDays;
        MicaEnabled = _settings.MicaEnabled;
        Autostart = _settings.Autostart;
        ShowPreviousWeekLine = _settings.ShowPreviousWeekLine;
        RefreshStatusLineToggles();
        ShowPaceMarker = _settings.ShowPaceMarker;
        Main.ApplyShowPaceMarkerToAllTiles(_settings.ShowPaceMarker);
        ShowPaceBelowHint = _settings.ShowPaceBelowHint;
        Main.ApplyShowPaceBelowHintToAllTiles(_settings.ShowPaceBelowHint);
        ShowCostEstimate = _settings.ShowCostEstimate;
        SetCostCurrency(_settings.CostCurrency);
        HideOnFullscreen = _settings.HideOnFullscreen;
        ZoomPercent = _settings.ZoomPercent;
        HiddenRefreshMinutes = _settings.HiddenRefreshMinutes;
        TaskbarButton = _settings.TaskbarButton;
        ShowTooltips = _settings.ShowTooltips;
        DefaultThreshold = _settings.DefaultThreshold;
        DefaultThresholdEnabled = _settings.DefaultThresholdEnabled;
        DefaultThresholdWeekly = _settings.DefaultThresholdWeekly;
        DefaultThresholdWeeklyEnabled = _settings.DefaultThresholdWeeklyEnabled;
        DefaultThresholdOther = _settings.DefaultThresholdOther;
        DefaultThresholdOtherEnabled = _settings.DefaultThresholdOtherEnabled;
        NotifyOnReset = _settings.NotifyOnReset;
        NotifyUnusedQuota = _settings.NotifyUnusedQuota;
        ShowTileTokenCost = _settings.ShowTileTokenCost;
        ForecastAlertEnabled = _settings.ForecastAlertEnabled;
        Choice.Select(ForecastLeadChoices, _settings.ForecastLeadMinutes);
        OnPropertyChanged(nameof(SelectedForecastLeadChoice));
        LimitReachedAlertEnabled = _settings.LimitReachedAlertEnabled;
        CheckForUpdates = _settings.CheckForUpdates;
        SaveEnergyOnBattery = _settings.SaveEnergyOnBattery;
        StatsWeeklyCopy = _settings.StatsWeeklyCopy;
        OnPropertyChanged(nameof(SharedFolder));
        OnPropertyChanged(nameof(HasSharedFolder));
        OnPropertyChanged(nameof(SharedFolderText));
        RefreshStatsDisplayChoices();
        QuietHoursEnabled = _settings.QuietHoursEnabled;
        AllDaysAllowed = _settings.AllDaysAllowed;
        RebuildQuietDays();
        QuietHoursStartText = _settings.QuietHoursStart;
        QuietHoursEndText = _settings.QuietHoursEnd;
        QuietHoursStartInvalid = false;
        QuietHoursEndInvalid = false;
        SetLanguageCommand.Execute(_settings.Language);
        SetChartRangeCommand.Execute(_settings.ChartRange);

        RebuildProviderRows();
        // A provider's own threshold can differ even when the two defaults do not change.
        Main.ApplyThresholdsToAllTiles();

        _store.SaveNow(_settings);
    }

    private void SaveProviderSettings()
    {
        _store.RequestSave(_settings);
        Main.ApplyThresholdsToAllTiles();
    }

    private void RebuildChartRangeChoices()
    {
        var available = SettingsRanges.AvailableChartRanges(HistoryRetentionDays);
        var selected = available.Any(o => o.Value == _settings.ChartRange)
            ? _settings.ChartRange
            : SettingsRanges.ChartRangeFitting(_settings.ChartRange, HistoryRetentionDays);

        ChartRangeChoices.Clear();
        foreach (var option in available)
            ChartRangeChoices.Add(new Choice<string>(option.LabelKey, option.Value) { IsSelected = option.Value == selected });
        OnPropertyChanged(nameof(SelectedChartRangeChoice));

        if (selected != _settings.ChartRange)
        {
            _settings.ChartRange = selected;
            _store.RequestSave(_settings);
            Main.RefreshHistoryForAllTiles();
        }
    }

    private static Choice<AppTheme> BuildThemeChoice(string labelKey, AppTheme theme, Func<Uri, ResourceDictionary> load, string selectedTheme)
    {
        // AppTheme.System has no dictionary of its own in ThemeUris - its swatch previews whichever
        // of Light/Dark Windows is currently using, the same resolution ThemeService.Apply itself
        // would pick.
        var previewTheme = theme == AppTheme.System
            ? (ThemeService.IsWindowsUsingLightTheme() ? AppTheme.Light : AppTheme.Dark)
            : theme;
        var dictionary = load(ThemeUris[previewTheme]);
        if (theme == AppTheme.System)
            ThemeService.ApplySystemAccent(dictionary, previewTheme == AppTheme.Dark, AccentColors.ReadSystemAccent);
        return new Choice<AppTheme>(labelKey, theme, dictionary["Bg.Base"] as Brush, dictionary["Accent"] as Brush)
        {
            IsSelected = string.Equals(selectedTheme, theme.ToString(), StringComparison.OrdinalIgnoreCase)
        };
    }

    // Default production loader: the same relative pack-URI load ThemeService.Apply's own default
    // uses. Falls back to an empty dictionary (no preview colours, never an exception) when there is
    // no live Application - the one test that exercises the public constructor runs with none, and a
    // missing key simply reads back null through ResourceDictionary's own indexer.
    private static ResourceDictionary LoadThemeDictionary(Uri uri) =>
        Application.Current is not null ? new ResourceDictionary { Source = uri } : new ResourceDictionary();
}

/// <summary>One imported PC in the settings list.</summary>
public sealed record ImportedPcRow(string Id, string Name);
