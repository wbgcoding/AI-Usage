using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Providers.LocalLogin;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Stats.Pricing;
using AiUsage.Storage;
using AiUsage.Views.Controls;
using AiUsage.Web;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.ViewModels;

/// <summary>
/// The window's one view model: owns the live provider list,
/// layout/visibility/density settings, and the glue between <see cref="RefreshScheduler"/> and
/// <see cref="HistoryStore"/>. A hidden provider keeps being fetched and written - only its tile
/// disappears (a deliberate design choice) - so hiding never touches the scheduler, only
/// <see cref="ProviderTileViewModel.IsHidden"/> and the isVisible predicate passed to every tick.
/// Timing (a <see cref="System.Windows.Threading.DispatcherTimer"/>) stays in MainWindow's
/// code-behind, same split as the window/monitor glue there - this type only needs a plain
/// <see cref="Tick"/> method to stay testable without a live Dispatcher.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable, IHiddenCountSource
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _settingsStore;
    private readonly HistoryStore _historyStore;
    private readonly RefreshScheduler _scheduler;
    // Account key -> provider, for the capabilities a tile re-reads when a setting flips.
    private readonly Dictionary<string, IUsageProvider> _providersByKey = new();
    private readonly NotificationService _notifications;
    private readonly Dictionary<string, ProviderTileViewModel> _tilesById;
    private readonly LogService? _logService;

    // The status each account's last snapshot carried, so a repeated one is not logged again.
    private readonly ConcurrentDictionary<string, ProviderStatus> _lastStatusById = new();
    private readonly TimeProvider _timeProvider;

    // What the status file shows per account: the newest state and the newest windows that carried
    // any, so a failed read still lists the last numbers next to its state, like the tile does.
    private readonly Dictionary<string, (ProviderStatus Status, IReadOnlyList<UsageWindow> Windows, ClaudeExtraUsage? Extra, ApiCreditReading? ApiCredit)> _statusReadings = new();

    /// <summary>Writes <c>status.json</c> after snapshots; null (no file) in every test and design-time path.</summary>
    internal StatusFileWriter? StatusFile { get; set; }

    /// <summary>The token usage index, read only for the figure beside each window (see <see
    /// cref="UsageRowViewModel.WindowTokens"/>) - null in every test that never passes one (see the
    /// test-seam constructor), which simply turns <see cref="RefreshWindowTokens"/> into a no-op
    /// rather than touching a real database no test asked for.</summary>
    private readonly StatsStore? _statsStore;

    /// <summary>How often one window's figure is asked for again - a figure that moves with every
    /// session message needs to be fresh, but querying on every one-second <see cref="Tick"/> would
    /// just be wasted SQLite work.</summary>
    private static readonly TimeSpan WindowTokensQueryInterval = TimeSpan.FromMinutes(1);

    /// <summary>Test seam for the window token query (provider id, local window start, model filter);
    /// null uses the store's own.</summary>
    internal Func<string, DateTime, string?, long?>? WindowTokensQuery { get; set; }

    /// <summary>Test seam for the per model and agent token rows of a window slice, asked instead of
    /// <see cref="WindowTokensQuery"/> while a tile colors its bars by share; null uses the store's own.</summary>
    internal Func<string, DateTime, string?, IReadOnlyList<WindowShareRow>?>? WindowSharesQuery { get; set; }

    /// <summary>Test seam for the priced records of a window slice (provider id, local window start),
    /// asked while the tile cost switch is on; null uses the store's own.</summary>
    internal Func<string, DateTime, IReadOnlyList<StatsRecord>?>? WindowRecordsQuery { get; set; }

    /// <summary>Per real provider id (not per account - two Claude accounts would otherwise double
    /// the query for numbers <see cref="Stats.StatsStore"/> cannot even tell apart by account) and
    /// index slice, the last time <see cref="RefreshWindowTokens"/> actually queried. Empty at
    /// construction, so the very first <see cref="Tick"/> queries every eligible window right away
    /// instead of waiting out the first interval; a new window start is a new key and so asks at
    /// once.</summary>
    private readonly Dictionary<(string ProviderId, WindowTokenKey Slice), DateTimeOffset> _lastWindowTokensQueryAt = new();

    // Scratch sets of RefreshWindowTokens, kept so the per-second tick does not allocate them.
    private readonly HashSet<(string ProviderId, WindowTokenKey Slice)> _wantedWindowSlices = [];
    private readonly HashSet<(string ProviderId, WindowTokenKey Slice)> _wantedWindowSlicesWithShares = [];
    private readonly HashSet<(string ProviderId, WindowTokenKey Slice)> _wantedWindowCosts = [];

    // A fetch completing in a handful of milliseconds must still show its "working" indicator long
    // enough to be seen rather than flicker - each started fetch is timestamped here,
    // and IsFetching is only actually cleared once MinFetchingDuration has passed since. A provider
    // still short of the floor when its snapshot lands is re-checked on every later Tick instead of a
    // real timer, so this stays deterministically testable against the injected TimeProvider.
    private static readonly TimeSpan MinFetchingDuration = TimeSpan.FromMilliseconds(500);

    // A fetch the user asked for keeps its turning icon a little longer, so the click visibly did something.
    private static readonly TimeSpan MinManualSpinnerDuration = TimeSpan.FromMilliseconds(600);

    // Providers whose next started fetch is one the user asked for; filled only around the scheduler
    // call that starts it (the start event is raised synchronously inside that call).
    private readonly HashSet<string> _userStartedFetches = new();
    private readonly Dictionary<string, DateTimeOffset> _fetchStartedAt = new();
    private readonly HashSet<string> _pendingFetchClear = new();

    internal int PendingFetchClearCount => _pendingFetchClear.Count;

    // Passed to every scheduler fetch and to the maintenance loop, so a shutdown actually stops a
    // running file scan or WebView request instead of leaving it going against a half-torn-down app.
    // Cancelled and disposed by DisposeAsync, never anywhere else.
    private readonly CancellationTokenSource _lifetimeCts = new();

    /// <summary>Owned by this view model, keyed by account key, so sign-out can dispose exactly the
    /// one account's own runner before its profile folder gets deleted, without touching any other
    /// account's still-live session. Typed as the plain interface (production always hands in every
    /// <see cref="WebSessionScriptRunner"/> ProviderRegistry created) so a test can substitute a fake
    /// that records disposal order without needing a live WebView2.</summary>
    private readonly Dictionary<string, IAsyncDisposable> _webRunners;

    /// <summary>Forwarded from <see cref="NotificationService"/> - MainWindow shows it as a tray
    /// balloon. Dropped entirely during <see cref="QuietHours"/> (see <see
    /// cref="ForwardThresholdNotification"/>): the tile and tray colour still change, so the
    /// information is never lost, only the noise, and nothing queues up to arrive in a burst once
    /// quiet hours end.</summary>
    public event Action<ThresholdNotification>? NotificationRaised;

    /// <summary>Forwarded from <see cref="NotificationService"/>, same split as <see
    /// cref="NotificationRaised"/> (quiet hours included) - only ever raised at all when <see
    /// cref="Models.AppSettings.NotifyOnReset"/> is on (see <see cref="OnSnapshotReady"/>).</summary>
    public event Action<ResetNotification>? ResetRaised;

    /// <summary>The early "will likely be full soon" warning, forwarded like <see
    /// cref="NotificationRaised"/> (quiet hours included).</summary>
    public event Action<ForecastNotification>? ForecastRaised;

    // Quiet hours, the tray's notification pause and a "not again today" mute all drop a usage alert;
    // the tile and tray colour still change.
    private bool IsAlertAllowed(string providerId)
    {
        var now = DateTimeOffset.Now;
        return !QuietHours.IsQuiet(_settings, now) && !AreAlertsPaused(now) && !_notifications.IsMuted(providerId, now);
    }

    /// <summary>The "not again today" toast button: this account's usage alerts stay silent until the
    /// local day ends. An unknown id changes nothing.</summary>
    public void MuteAlertsForToday(string providerId)
    {
        if (Tiles.Any(tile => tile.ProviderId == providerId))
            _notifications.MuteForToday(providerId, DateTimeOffset.Now);
    }

    private void ForwardForecastNotification(ForecastNotification notification)
    {
        if (IsAlertAllowed(notification.ProviderId))
            ForecastRaised?.Invoke(notification);
    }

    /// <summary>A sign-in that worked and is now gone twice in a row, once per account until it
    /// reads Ok again. Obeys the tile's notification switch and quiet hours.</summary>
    public event Action<SignInExpiredNotification>? SignInExpiredRaised;

    /// <summary>Accounts already warned about an expired sign-in; an Ok read or the account's removal
    /// clears the key. Only touched on the UI thread (inside the snapshot tail).</summary>
    private readonly HashSet<string> _signInAlerted = [];

    /// <summary>The "limit reached (100 %)" alert, forwarded like <see cref="NotificationRaised"/>
    /// (quiet hours included).</summary>
    public event Action<LimitReachedNotification>? LimitReachedRaised;

    private void ForwardLimitReachedNotification(LimitReachedNotification notification)
    {
        if (IsAlertAllowed(notification.ProviderId))
            LimitReachedRaised?.Invoke(notification);
    }

    // What the forecast alert needs from the latest usable snapshot of each provider; the history
    // series it also needs arrives later, when the tile's history read completes (UI thread only).
    private sealed record ForecastInput(string DisplayName, IReadOnlyList<UsageWindow> Windows);

    private readonly Dictionary<string, ForecastInput> _forecastInputs = [];

    private void EvaluateForecasts(string providerId, IReadOnlyList<HistoryPoint> points, DateTimeOffset now)
    {
        if (!_forecastInputs.TryGetValue(providerId, out var input))
            return;

        // The input outlives a switch turned off meanwhile (it is only replaced by the next read), and a
        // chart refresh in between must not raise the alert on it.
        if (!_settings.ForecastAlertEnabled || !GetOrCreateProviderSettings(providerId).NotificationsEnabled)
            return;

        foreach (var window in input.Windows)
        {
            if (window.Kind is not (WindowKind.FiveHour or WindowKind.Weekly))
                continue;

            // The same series and look-back the tile's own forecast line is drawn from.
            var series = points.Where(p => p.Window == window.Kind)
                .Select(p => new HistoryChart.ChartPoint(p.Timestamp, p.Percent)).ToArray();
            var lookback = window.Kind == WindowKind.FiveHour ? TimeSpan.FromHours(2) : TimeSpan.FromHours(24);
            var timeToFull = UsageForecast.TimeToFull(series, now, window.ResetsAt, lookback: lookback);
            _notifications.EvaluateForecast(
                providerId, input.DisplayName, window, timeToFull, enabled: true, now, TimeSpan.FromMinutes(_settings.ForecastLeadMinutes),
                _scheduler.CurrentIntervalOf(providerId));
        }
    }

    /// <summary>A shown window rose a color level: the sentence for a screen reader (see
    /// <see cref="ProviderTileViewModel.LevelAnnounced"/>).</summary>
    public event Action<string>? LevelAnnounced;

    /// <summary>Raised on the UI thread once a provider's reading reached its tile, so the tray
    /// follows a new number at once instead of on the next (up to 30 s away) hidden-window tick.</summary>
    public event Action? SnapshotApplied;

    private void ForwardThresholdNotification(ThresholdNotification notification)
    {
        if (IsAlertAllowed(notification.ProviderId))
            NotificationRaised?.Invoke(notification);
    }

    private void ForwardResetNotification(ResetNotification notification)
    {
        if (IsAlertAllowed(notification.ProviderId))
            ResetRaised?.Invoke(notification);
    }

    public ObservableCollection<ProviderTileViewModel> Tiles { get; } = [];

    /// <summary>Every row the widget actually lays out, in on-screen order: every <see
    /// cref="ProviderTileViewModel"/> from <see cref="Tiles"/> plus <see cref="DayGridTile"/>,
    /// interleaved by their shared <see cref="Models.ProviderSettings.Order"/> (see <see
    /// cref="RebuildDisplayRowsInitial"/>/<see cref="MoveRow"/>). MainWindow's ItemsControl and the
    /// eye popup both bind this instead of <see cref="Tiles"/> - everything else (the scheduler, the
    /// tray, the Settings window's provider list) keeps reading <see cref="Tiles"/> unchanged, since
    /// none of that is about the day-grid tile at all.</summary>
    public ObservableCollection<object> DisplayRows { get; } = [];

    /// <summary>The widget's own "Verbrauch je Tag"/"Usage per day" tile - one instance for the whole
    /// process lifetime, always present in <see cref="DisplayRows"/> (hidden or not, the same "stays
    /// in the list, only the container collapses" contract every provider tile already follows).</summary>
    public DayGridTileViewModel DayGridTile { get; }

    /// <summary>The "a newer version exists" notice and the install request behind it; read by the
    /// bar in this window and by the About page.</summary>
    public UpdateNoticeViewModel Update { get; }

    /// <summary>Forwarded from <see cref="DayGridTileViewModel.DaySelected"/> - MainWindow opens (or
    /// focuses) the statistics window and selects this day there.</summary>
    public event EventHandler<DateOnly>? DayGridDaySelected;

    /// <summary>Forwarded from a tile's "Token usage of" menu entry with its provider id - MainWindow
    /// opens the statistics window limited to that provider for this one open.</summary>
    public event EventHandler<string>? TokenStatsRequested;

    /// <summary>Forwarded from a tile's "Settings for this account" menu entry with its account key -
    /// MainWindow opens (or focuses) the settings window at that account.</summary>
    public event EventHandler<string>? ProviderSettingsRequested;

    /// <summary>The user's answer to the question Hide in a tile's menu asks while
    /// <see cref="HideProviderAction"/> is Ask: also stop reading the provider, and whether that answer is
    /// remembered (the "do not ask again" box, counted only when a button was pressed).</summary>
    public readonly record struct HideAnswer(bool StopReading, bool Remember);

    /// <summary>Shows the question and returns the answer; MainWindow supplies the dialog. Unset, the
    /// question is skipped and the tile is only hidden.</summary>
    public Func<HideAnswer>? AskHideProvider { get; set; }

    /// <summary>Drives the title bar's own refresh button spinner - true while any tile is fetching,
    /// not only the one a per-tile button started. Re-raised from each tile's own PropertyChanged
    /// (wired up next to the HideRequested/RefreshRequested subscriptions below), since IsFetching
    /// lives on the tile, not here.</summary>
    public bool IsAnyFetching => Tiles.Any(t => t.IsFetching);

    /// <summary>Set by MainWindow from its own Visibility/WindowState (hidden into the tray, or
    /// minimized, both count as not visible) - feeds <see cref="RefreshScheduler.ResolveInterval"/> so
    /// every provider slows down while nobody can see a tile at all, not only the ones individually
    /// hidden. Defaults true: a view model with no window wired up yet (every test) polls at the
    /// normal cadence rather than the closed-window one.</summary>
    public bool WindowVisible { get; set; } = true;

    /// <summary>Set by MainWindow while the Windows session is locked: nobody can see a tile then,
    /// whatever the window itself says.</summary>
    public bool SessionLocked { get; set; }

    /// <summary>Whether anyone can actually be looking at the widget: its window is on screen and the
    /// session is not locked. Pulled out as a pure predicate so the decision is testable without a
    /// live window.</summary>
    internal static bool IsAttended(bool windowVisible, bool sessionLocked) =>
        windowVisible && !sessionLocked;

    /// <summary>Whether the refresh scheduler should keep the normal cadence: the widget is watched
    /// (<see cref="IsAttended"/>), or it is hidden while the tray icon draws a usage number. That number
    /// is then the one live display left, and the closed-window cadence left it minutes behind the
    /// widget, which caught up the moment it was opened. The plain program icon shows no number, so
    /// it keeps the slower cadence.</summary>
    internal static bool IsAttendedForRefresh(bool windowVisible, bool trayShowsNumber, bool sessionLocked) =>
        IsAttended(windowVisible || trayShowsNumber, sessionLocked);

    private bool RefreshAttended =>
        IsAttendedForRefresh(WindowVisible, _settings.TrayProvider != TrayProviderAppIcon, SessionLocked);

    public ObservableCollection<Choice<string>> DensityChoices { get; } =
    [
        new("Density.Auto", "Auto"),
        new("Density.Full", "Full"),
        new("Density.Mini", "Mini"),
    ];

    /// <summary>The eye menu's density picker is a <c>ComboBox</c> (see <c>TitleBar.xaml</c>) bound to
    /// this instead of driving <see cref="DensityChoices"/>' own <see cref="Choice{TValue}.IsSelected"/>
    /// flags through a radio group - a set forwards to the existing <see cref="SetDensity"/> and is
    /// kept in step by the same <see cref="UpdateDensitySelection"/> call every other density change
    /// already goes through, so the picker and a settings-driven change never disagree.</summary>
    public Choice<string>? SelectedDensityChoice
    {
        get => DensityChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null && value.Value != DensityMode)
                SetDensity(value.Value);
        }
    }

    public const string TrayProviderAuto = "Auto";

    /// <summary>The tray choice that shows the plain program icon, without a number.</summary>
    public const string TrayProviderAppIcon = "AppIcon";

    /// <summary>The settings window's "tray icon shows" picker: automatic (the highest usage) first,
    /// then one row per tile in the tiles' own order, rebuilt whenever that list or a tile's name
    /// changes.</summary>
    public ObservableCollection<Choice<string>> TrayProviderChoices { get; } = [];

    /// <summary>Whose usage the tray icon shows, see <see cref="AppSettings.TrayProvider"/>.</summary>
    public string TrayProvider => _settings.TrayProvider;

    /// <summary>A stored provider that no tile carries any more (a removed account) shows as
    /// automatic here, which is also what the tray icon falls back to for it.</summary>
    public Choice<string>? SelectedTrayProviderChoice
    {
        get => TrayProviderChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is null || value.Value == _settings.TrayProvider)
                return;
            _settings.TrayProvider = value.Value;
            Choice.Select(TrayProviderChoices, value.Value);
            _settingsStore.RequestSave(_settings);
            OnPropertyChanged(nameof(SelectedTrayProviderChoice));
            OnPropertyChanged(nameof(TrayProvider));
            OnPropertyChanged(nameof(TrayWindowEnabled));
            RebuildTrayWindowChoices();
        }
    }

    /// <summary>The window list only matters while the icon follows one chosen provider: on the plain
    /// program icon there is no number, and "automatic" picks the window on its own too.</summary>
    public bool TrayWindowEnabled => _settings.TrayProvider != TrayProviderAppIcon && _settings.TrayProvider != TrayProviderAuto;

    /// <summary>The window the tray icon actually follows: the stored choice only while the list is
    /// offered, otherwise null (the highest window).</summary>
    public string? EffectiveTrayWindow => TrayWindowEnabled ? _settings.TrayWindow : null;

    /// <summary>Re-reads both tray pickers from the settings after an import or a reset replaced
    /// them underneath this view model.</summary>
    internal void ReloadTraySelection()
    {
        RebuildTrayProviderChoices();
        OnPropertyChanged(nameof(TrayProvider));
        OnPropertyChanged(nameof(TrayWindowEnabled));
        OnPropertyChanged(nameof(TrayWindow));
    }

    private void RebuildTrayProviderChoices()
    {
        TrayProviderChoices.Clear();
        TrayProviderChoices.Add(new Choice<string>("Settings.TrayProvider.Auto", TrayProviderAuto));
        TrayProviderChoices.Add(new Choice<string>("Settings.TrayProvider.AppIcon", TrayProviderAppIcon));
        foreach (var tile in Tiles)
            TrayProviderChoices.Add(Choice.WithFixedLabel(tile.HeaderDisplayName, tile.ProviderId));

        // A provider no tile answers to (an import, a hand edit) is stored as automatic, so the window
        // list and the tray icon follow the choice that is shown, and a later account that reuses the
        // key does not silently become the tray provider.
        if (TrayProviderChoices.All(c => c.Value != _settings.TrayProvider))
        {
            _settings.TrayProvider = TrayProviderAuto;
            _settings.TrayWindow = TrayProviderAuto;
            _settingsStore.RequestSave(_settings);
            OnPropertyChanged(nameof(TrayProvider));
            OnPropertyChanged(nameof(TrayWindowEnabled));
            OnPropertyChanged(nameof(TrayWindow));
        }

        Choice.Select(TrayProviderChoices, _settings.TrayProvider);
        OnPropertyChanged(nameof(SelectedTrayProviderChoice));
        RebuildTrayWindowChoices();
    }

    /// <summary>The picker right of <see cref="TrayProviderChoices"/>: automatic (the highest window)
    /// first, then every window kind the chosen provider has reported - on automatic provider, every
    /// kind any tile has reported.</summary>
    public ObservableCollection<Choice<string>> TrayWindowChoices { get; } = [];

    /// <summary>Which window the tray icon shows, see <see cref="AppSettings.TrayWindow"/>.</summary>
    public string TrayWindow => _settings.TrayWindow;

    /// <summary>A stored window the chosen provider does not report shows the window the tray icon
    /// moves on to instead (see <see cref="ResolveTrayWindow"/>); the stored value itself is kept, so
    /// it comes back once that window is reported again.</summary>
    public Choice<string>? SelectedTrayWindowChoice
    {
        get => TrayWindowChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is null || value.Value == _settings.TrayWindow)
                return;
            _settings.TrayWindow = value.Value;
            Choice.Select(TrayWindowChoices, value.Value);
            _settingsStore.RequestSave(_settings);
            OnPropertyChanged(nameof(SelectedTrayWindowChoice));
            OnPropertyChanged(nameof(TrayWindow));
        }
    }

    private static readonly (WindowKind Kind, string LabelKey)[] TrayWindowKinds =
    [
        (WindowKind.FiveHour, "Window.FiveHour"),
        (WindowKind.Weekly, "Window.Weekly"),
    ];

    /// <summary>Prefix a tray window choice's own <see cref="Choice{TValue}.Value"/> carries for one
    /// specific Other row (see <see cref="RebuildTrayWindowChoices"/>) - <see
    /// cref="Views.MainWindow.TryComputeTraySummary"/> strips it back off to match rows by <see
    /// cref="ViewModels.UsageRowViewModel.Label"/> rather than by <see cref="WindowKind"/>, since
    /// every such row shares the one <see cref="WindowKind.Other"/> kind.</summary>
    internal const string TrayWindowLabelPrefix = "Label:";

    /// <summary>The picker's rows beyond Auto/FiveHour/Weekly: one per distinct Other-row label the
    /// chosen provider (or, on automatic provider, any tile) has reported, display text = that row's
    /// own resolved name, so two Other rows (Cursor's model breakdown, for instance) can be told apart.
    /// A stored kind no current tile reports selects the window <see cref="ResolveTrayWindow"/> moves on to.</summary>
    private void RebuildTrayWindowChoices()
    {
        var pinned = Tiles.FirstOrDefault(t => t.ProviderId == _settings.TrayProvider);
        var tiles = (pinned is null ? Tiles : [pinned]).ToList();
        var reportedKinds = tiles.SelectMany(t => t.KnownWindowKinds).ToHashSet();

        TrayWindowChoices.Clear();
        TrayWindowChoices.Add(new Choice<string>("Settings.TrayWindow.Auto", TrayProviderAuto));
        foreach (var (kind, labelKey) in TrayWindowKinds)
        {
            if (reportedKinds.Contains(kind))
                TrayWindowChoices.Add(new Choice<string>(labelKey, kind.ToString()));
        }

        var otherToggles = tiles.SelectMany(t => t.WindowToggles)
            .Where(t => t.Kind == WindowKind.Other)
            .GroupBy(t => t.Label)
            .Select(g => g.First());
        foreach (var toggle in otherToggles)
            TrayWindowChoices.Add(Choice.WithFixedLabel(toggle.DisplayText, TrayWindowLabelPrefix + toggle.Label));

        var available = TrayWindowChoices.Skip(1).Select(c => c.Value.StartsWith(TrayWindowLabelPrefix, StringComparison.Ordinal)
            ? (WindowKind.Other, c.Value[TrayWindowLabelPrefix.Length..])
            : (Enum.Parse<WindowKind>(c.Value), "")).ToList();
        var stored = _settings.TrayWindow == "Other" ? TrayProviderAuto
            : ResolveTrayWindow(_settings.TrayWindow, available) ?? TrayProviderAuto;
        Choice.Select(TrayWindowChoices, stored);
        OnPropertyChanged(nameof(SelectedTrayWindowChoice));
    }

    /// <summary>The window the tray follows when <paramref name="stored"/> is gone from <paramref
    /// name="available"/> (a plan change dropped the five-hour window, the row was hidden): the next
    /// window after it in the order five-hour, weekly, the other rows, else the nearest one before it;
    /// null when nothing is left. The stored choice itself is kept, so it comes back with its window.
    /// Automatic and the legacy "Other" value pass through unchanged.</summary>
    internal static string? ResolveTrayWindow(string? stored, IReadOnlyList<(WindowKind Kind, string Label)> available)
    {
        if (stored is null or TrayProviderAuto or "Other")
            return stored;

        static int Rank(WindowKind kind) => kind switch { WindowKind.FiveHour => 0, WindowKind.Weekly => 1, _ => 2 };
        static string Value((WindowKind Kind, string Label) window) =>
            window.Kind == WindowKind.Other ? TrayWindowLabelPrefix + window.Label : window.Kind.ToString();

        int storedRank;
        if (stored.StartsWith(TrayWindowLabelPrefix, StringComparison.Ordinal))
        {
            var label = stored[TrayWindowLabelPrefix.Length..];
            if (available.Any(w => w.Kind == WindowKind.Other && w.Label == label))
                return stored;
            storedRank = 2;
        }
        else if (Enum.TryParse<WindowKind>(stored, out var kind) && kind != WindowKind.Other)
        {
            if (available.Any(w => w.Kind == kind))
                return stored;
            storedRank = Rank(kind);
        }
        else
        {
            return stored;
        }

        // Distinct per tray value, standard kinds first, the other rows in their own order.
        var ordered = available.GroupBy(Value).Select(g => g.First()).OrderBy(w => Rank(w.Kind)).ToList();
        var next = ordered.FirstOrDefault(w => Rank(w.Kind) > storedRank || (storedRank == 2 && w.Kind == WindowKind.Other));
        if (next != default)
            return Value(next);
        var before = ordered.LastOrDefault(w => Rank(w.Kind) < storedRank);
        return before != default ? Value(before) : null;
    }

    /// <summary>The rows the tray icon (and the collapsed title bar) stands for: the highest level
    /// among the shown rows, its percent, and the one row that number comes from.</summary>
    /// <param name="Pinned">The tile the chosen tray provider selects, null on automatic or when it shows no numbers.</param>
    /// <param name="Window">The tray window after <see cref="ResolveTrayWindow"/>.</param>
    /// <param name="Top">Every row tied for the highest level, with its tile.</param>
    /// <param name="Source">The first of those rows with the highest percent: what the icon's number reads.</param>
    internal readonly record struct TrayRowPick(
        ProviderTileViewModel? Pinned, string? Window, UsageLevel HighestLevel, int? HighestPercent,
        IReadOnlyList<(ProviderTileViewModel Tile, UsageRowViewModel Row)> Top,
        (ProviderTileViewModel Tile, UsageRowViewModel Row)? Source);

    /// <summary>The one place the tray's row choice lives: shown tiles with numbers, narrowed to the
    /// pinned provider when it shows numbers, then to the chosen window kind (a window the tiles no
    /// longer show moves on to the next one rather than to the highest of all), then the highest level
    /// and percent. The tray summary and the collapsed title bar both read it.</summary>
    internal static TrayRowPick PickTrayRows(IEnumerable<ProviderTileViewModel> tiles, string? trayProvider, string? trayWindow)
    {
        var shown = tiles.Where(t => !t.IsHidden && t.HasNumbers).ToList();
        var pinned = shown.FirstOrDefault(t => t.ProviderId == trayProvider);

        var visibleRows = (pinned is null ? shown : [pinned]).SelectMany(t => t.Rows.Select(r => (Tile: t, Row: r))).ToList();
        trayWindow = ResolveTrayWindow(trayWindow, [.. visibleRows.Select(r => (r.Row.Kind, r.Row.Label))]);
        if (trayWindow is not null && trayWindow.StartsWith(TrayWindowLabelPrefix, StringComparison.Ordinal))
        {
            var label = trayWindow[TrayWindowLabelPrefix.Length..];
            if (visibleRows.Any(r => r.Row.Label == label))
                visibleRows = visibleRows.Where(r => r.Row.Label == label).ToList();
        }
        else if (Enum.TryParse<WindowKind>(trayWindow, out var kind) && visibleRows.Any(r => r.Row.Kind == kind))
        {
            visibleRows = visibleRows.Where(r => r.Row.Kind == kind).ToList();
        }

        var highest = visibleRows.Select(r => r.Row.Level).DefaultIfEmpty(UsageLevel.Ok).Max();
        var top = visibleRows.Where(r => r.Row.Level == highest).ToList();
        var topPercent = top.Select(r => (int?)StatusTextMap.UsagePercent(r.Row.UsedPercent)).Max();
        (ProviderTileViewModel Tile, UsageRowViewModel Row)? source = top.Count > 0
            ? top.First(r => StatusTextMap.UsagePercent(r.Row.UsedPercent) == topPercent)
            : null;
        return new TrayRowPick(pinned, trayWindow, highest, topPercent, top, source);
    }

    /// <summary>The collapsed title bar's text, e.g. "Claude 63% Week, 3d 4h left": the row the tray
    /// icon's number comes from (<see cref="PickTrayRows"/>, hidden providers skipped like the tray),
    /// with the time left until its reset when that is known and still ahead. Null when no provider
    /// has a value: the bar then keeps the product name.</summary>
    public string? CollapsedTitle(DateTimeOffset now)
    {
        if (PickTrayRows(Tiles, TrayProvider, EffectiveTrayWindow).Source is not { } source)
            return null;

        var loc = LocalizationService.Instance;
        var percent = StatusTextMap.UsagePercent(source.Row.UsedPercent);
        if (source.Row.ResetsAt is { } reset && reset > now)
            return loc.Format("TitleBar.CollapsedValue", source.Tile.TrayName, percent, source.Row.LabelText, CountdownFormatter.FormatElapsed(reset - now));
        return loc.Format("TitleBar.CollapsedValue.NoReset", source.Tile.TrayName, percent, source.Row.LabelText);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHorizontal))]
    private string layout;

    [ObservableProperty]
    private string densityMode;

    /// <summary>"Custom" or "ByUsage" (see <see cref="Models.AppSettings.TileOrderMode"/>).</summary>
    [ObservableProperty]
    private string tileOrderMode;

    partial void OnTileOrderModeChanged(string value)
    {
        _settings.TileOrderMode = value;
        ApplyTileOrder();
        _settingsStore.RequestSave(_settings);
    }

    [ObservableProperty]
    private bool heightAutomatic;

    [ObservableProperty]
    private bool widthAutomatic;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EyeButtonAccessibleName))]
    private int hiddenCount;

    /// <summary>Screen-reader name for the title bar's eye button: the visible badge number has no
    /// automation peer of its own, so without this the hidden count is announced to nobody.
    /// Reuses the "Eye.HiddenCount" resx entry the visual badge already
    /// carries in spirit.</summary>
    public string EyeButtonAccessibleName => HiddenCount > 0
        ? TextCompose.List([LocalizationService.Instance["Eye.Menu"], LocalizationService.Instance.FormatCount("Eye.HiddenCount", HiddenCount, HiddenCount)])
        : LocalizationService.Instance["Eye.Menu"];

    [ObservableProperty]
    private bool isEmpty;

    /// <summary>The window level (one of <see cref="WindowLayers"/>), persisted in <see
    /// cref="Models.AppSettings.WindowLayer"/> - MainWindow alone applies it to the real window.</summary>
    [ObservableProperty]
    private string windowLayer = WindowLayers.Normal;

    /// <summary>What Hide in a tile's menu does (one of <see cref="HideProviderActions"/>), persisted in
    /// <see cref="Models.AppSettings.HideProviderAction"/>. The "do not ask again" answer of the question
    /// writes it, the Settings window's picker undoes it.</summary>
    [ObservableProperty]
    private string hideProviderAction = HideProviderActions.Ask;

    [ObservableProperty]
    private bool hotkeyEnabled;

    [ObservableProperty]
    private string hotkeyText = "";

    /// <summary>Set by MainWindow after a registration attempt: true only while the combination in
    /// <see cref="HotkeyText"/> is both enabled and already claimed by another program.</summary>
    [ObservableProperty]
    private bool hotkeyTaken;

    /// <summary>Set by the Settings window's own capture box when the user releases a bare key with
    /// no modifier held - a transient capture-time warning, never persisted.</summary>
    [ObservableProperty]
    private bool hotkeyNeedsModifier;

    /// <summary>Set once at startup from <see cref="SettingsStore.LastLoadWasFromNewerVersion"/>.
    /// The "Settings.NewerFile" resx string existed but was never actually shown
    /// anywhere, so a downgrade silently ran on defaults with no visible explanation why.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewerVersionWarningText))]
    private bool showNewerVersionWarning;

    public string NewerVersionWarningText => ShowNewerVersionWarning ? LocalizationService.Instance["Settings.NewerFile"] : "";

    public bool IsHorizontal => string.Equals(Layout, "Horizontal", StringComparison.OrdinalIgnoreCase);

    /// <summary>Tiles per line in the side-by-side layout; the window sets it from its width and the
    /// work area (<see cref="Services.WindowPlacementService.ResolveTileColumns"/>), the rest wraps.</summary>
    [ObservableProperty]
    private int tileColumns = 1;

    /// <summary>The current arrangement's own remembered width/height - vertical and horizontal never
    /// share these, see <see cref="Models.WindowSettings.Vertical"/>.</summary>
    private LayoutSizes CurrentSizes => IsHorizontal ? _settings.Window.Horizontal : _settings.Window.Vertical;

    public MainViewModel(SettingsStore settingsStore, AppSettings settings, LogService? logService = null)
        : this(settingsStore, settings, ProviderRegistry.CreateAll(settings, settingsStore, logService), logService)
    {
    }

    private MainViewModel(
        SettingsStore settingsStore, AppSettings settings,
        (IReadOnlyList<IUsageProvider> Providers, IReadOnlyDictionary<string, WebSessionScriptRunner> Runners) created, LogService? logService)
        : this(settingsStore, settings, created.Providers, new HistoryStore(), claudeRunner: null, logService, statsStore: new StatsStore(), deferLastReadings: true)
    {
        // Every account's own runner, keyed by its account key - see _webRunners. Assigned here
        // rather than threaded through the test-seam constructor below, so that constructor's single
        // optional claudeRunner stays the simple shape every existing test already uses.
        foreach (var (accountKey, runner) in created.Runners)
            _webRunners[accountKey] = runner;
        StatusFile = new StatusFileWriter(
            () => StatusFileWriter.PathIn(AppPaths.DataDirectory),
            log: line => (_logService ?? LogService.Shared).LogInfo(line));
    }

    /// <summary>Test seam: caller-supplied providers (no real network/file access) and history store.
    /// <paramref name="claudeRunner"/> is stored under the default install's own account key (see
    /// <see cref="AppSettings.CreateDefaultAccounts"/>) in <see cref="_webRunners"/> - the one this
    /// instance owns and disposes on sign-out (see <see cref="SignOutAsync"/>) - null in tests that
    /// never exercise that path.
    /// <paramref name="logService"/> null keeps every test silent. <paramref name="timeProvider"/>
    /// null uses the real clock - a test injects a fake one to make the IsFetching minimum-visible-
    /// duration (see <see cref="MinFetchingDuration"/>) deterministic. <paramref name="statsStore"/>
    /// null leaves the window token figures permanently off (no real store, so <see
    /// cref="RefreshWindowTokens"/> never runs); production wires up a real one (see the two
    /// constructors above).</summary>
    internal MainViewModel(
        SettingsStore settingsStore, AppSettings settings, IReadOnlyList<IUsageProvider> providers,
        HistoryStore historyStore, IAsyncDisposable? claudeRunner = null, LogService? logService = null,
        TimeProvider? timeProvider = null, StatsStore? statsStore = null, NotificationService? notifications = null,
        bool deferLastReadings = false, Task? lastReadingStart = null)
    {
        _notifications = notifications ?? new NotificationService();
        _logService = logService;
        _webRunners = new Dictionary<string, IAsyncDisposable>();
        if (claudeRunner is not null)
            _webRunners[AppSettings.CreateDefaultAccounts().Keys.Single()] = claudeRunner;
        _settingsStore = settingsStore;
        _settings = settings;
        // Dispatches on the base provider id ("codex#2" -> "codex"). Copilot has no web session and
        // goes through AddCopilotAccountAsync.
        CreateWebAccount = accountKey => ProviderRegistry.BaseProviderId(accountKey) switch
        {
            "codex" => ProviderRegistry.CreateCodexAccount(accountKey, _settings, _settingsStore, _logService),
            "cursor" => ProviderRegistry.CreateCursorAccount(accountKey, _settings, _settingsStore, _logService),
            "gemini" => ProviderRegistry.CreateGeminiAccount(accountKey, _settings, _settingsStore, _logService),
            _ => ProviderRegistry.CreateClaudeAccount(accountKey, _settings, _settingsStore, _logService),
        };
        _historyStore = historyStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _statsStore = statsStore;
        Update = new UpdateNoticeViewModel(settings, settingsStore.RequestSave);
        layout = settings.Layout;
        densityMode = settings.TileDensity;
        tileOrderMode = settings.TileOrderMode;
        heightAutomatic = CurrentSizes.Height is null;
        widthAutomatic = !CurrentSizes.WidthIsManual;
        windowLayer = WindowLayers.Normalize(settings.WindowLayer);
        hideProviderAction = HideProviderActions.Normalize(settings.HideProviderAction);
        hotkeyEnabled = settings.HotkeyEnabled;
        hotkeyText = settings.Hotkey;
        UpdateDensitySelection();

        _tilesById = new Dictionary<string, ProviderTileViewModel>();
        // Ascending by each provider's own ProviderSettings.Order (see MoveProvider) - Enumerable.OrderBy
        // is a stable sort, so providers with no settings entry at all (every test that never went
        // through SettingsStore.Load) keep the caller's own order instead of being shuffled by a tie.
        foreach (var provider in providers.OrderBy(GetProviderOrder))
            BuildTile(provider, deferLastReadings);
        RebuildTrayProviderChoices();
        Tiles.CollectionChanged += (_, _) =>
        {
            ApplyActiveAccountMarkers();
            RebuildTrayProviderChoices();
            QueueStatusFile(DateTimeOffset.Now);
        };

        DayGridTile = new DayGridTileViewModel(_statsStore, cost: () => _settings.ShowCostEstimate ? Cost : null)
        {
            FirstDay = StatsDisplayChoices.ResolveFirstDay(_settings.StatsWeekStart, CultureInfo.CurrentCulture),
            IsHidden = !(_settings.Providers.TryGetValue(AppSettings.DayGridTileId, out var gridSettings) && gridSettings.Visible),
        };
        DayGridTile.DaySelected += (_, day) => DayGridDaySelected?.Invoke(this, day);
        DayGridTile.HideRequested += (_, _) => ToggleHidden(AppSettings.DayGridTileId);
        RebuildDisplayRowsInitial();
        WireStatsIndexerForDayGrid();
        RefreshDayGridIfShown();

        RefreshHiddenCount();
        RefreshMoveEligibility();

        // Compaction/pruning does not run here: this constructor runs on the UI thread inside
        // MainWindow's own constructor, before the window is shown, so a cold start would wait for a
        // full read-rewrite of every history file. RunMaintenanceAsync does it, started once the window
        // is up and repeated every 24h for the process lifetime - this app runs as an autostart tray
        // widget for weeks at a time, so "once at startup" alone never enforces retention.
        _scheduler = new RefreshScheduler(providers, TimeSpan.FromSeconds(settings.RefreshSeconds),
            log: line => (_logService ?? LogService.Shared).LogError(line));
        _scheduler.SetSaveEnergyOnBattery(settings.SaveEnergyOnBattery);
        Update.NetworkAllowed = () => !_scheduler.NetworkIsOff();
        Update.PropertyChanged += (_, e) => OnUpdateNoticeChanged(e.PropertyName);
        _scheduler.SnapshotReady += OnSnapshotReady;
        _scheduler.FetchStarted += OnFetchStarted;
        _scheduler.FetchEnded += OnFetchEnded;
        _notifications.NotificationRaised += ForwardThresholdNotification;
        _notifications.ResetRaised += ForwardResetNotification;
        _notifications.ForecastRaised += ForwardForecastNotification;
        _notifications.LimitReachedRaised += ForwardLimitReachedNotification;

        // MainViewModel lives for the whole process (one instance, created once in MainWindow's own
        // constructor) - never unsubscribed, same as TrayService's identical subscription.
        LocalizationService.Instance.PropertyChanged += (_, _) => RefreshLocalizedText();

        // Last: the tiles exist and are wired; their start readings follow from the history in the background.
        if (deferLastReadings)
            LastReadingsLoaded = LoadLastReadingsAsync(lastReadingStart);
    }

    // The balance-changed subscription per account, kept so a provider swapped out by a sign-out
    // rebuild can be unsubscribed again.
    private readonly Dictionary<string, (ClaudeProvider Provider, Action Handler)> _creditSubscriptions = new();

    /// <summary>Makes <paramref name="provider"/> the one behind its account: the lookup map points at it
    /// and its balance changes reach the tile, while a provider it replaces (a rebuild after a sign-out)
    /// is let go. Shared by <see cref="BuildTile"/> and both rebuild paths.</summary>
    private void RegisterProvider(IUsageProvider provider)
    {
        var key = provider.AccountKey;
        UnregisterProvider(key);
        _providersByKey[key] = provider;
        if (provider is ClaudeProvider claude)
        {
            Action handler = () => OnApiCreditChanged(key);
            claude.ApiCreditChanged += handler;
            _creditSubscriptions[key] = (claude, handler);
        }
    }

    /// <summary>Lets go of the provider of a removed account: the lookup map and its balance
    /// subscription would otherwise keep it alive for the rest of the run.</summary>
    private void UnregisterProvider(string accountKey)
    {
        _providersByKey.Remove(accountKey);
        if (_creditSubscriptions.Remove(accountKey, out var old))
            old.Provider.ApiCreditChanged -= old.Handler;
    }

    /// <summary>Builds one tile for <paramref name="provider"/>, wires its events and adds it to both
    /// <see cref="_tilesById"/> (keyed by <see cref="Services.IUsageProvider.AccountKey"/>, never by
    /// <see cref="Services.IUsageProvider.Id"/> - two accounts of the same provider share an Id) and
    /// <see cref="Tiles"/>. Used by the constructor for every provider ProviderRegistry built at
    /// startup, and again by <see cref="AddAccount"/> for one built afterward.</summary>
    private void BuildTile(IUsageProvider provider, bool deferLastReading = false)
    {
        var visible = !_settings.Providers.TryGetValue(provider.AccountKey, out var providerSettings) || providerSettings.Visible;
        var canSkipWebSession = provider.CanSkipWebSession && provider.AccountKey == provider.Id;
        var tile = new ProviderTileViewModel(provider.AccountKey, provider.DisplayName, provider.Id)
        {
            IsHidden = !visible,
            SupportsInAppSignIn = provider.SupportsInAppSignIn,
            CanSkipWebSession = canSkipWebSession,
            LocalOnly = canSkipWebSession && (providerSettings?.LocalOnly ?? false),
            ReadingOff = providerSettings?.ReadingOff ?? false,
            SuppressNetworkNotice = IsOffline,
            ShowInTrayPopup = providerSettings?.ShowInTrayPopup ?? true,
            ShowApiGrantRow = providerSettings?.ShowApiGrant ?? true,
            DisconnectsLocalSignIn = provider.SupportsSignOut,
            SupportsAddAccount = provider.SupportsMultipleAccounts,
            ReadLocations = provider.ReadLocations,
            ShowFiveHour = providerSettings?.ShowFiveHour ?? true,
            ShowWeekly = providerSettings?.ShowWeekly ?? true,
            ChartHidden = providerSettings?.ChartHidden ?? false,
            DensityPin = ProviderSettings.NormalizeDensityPin(providerSettings?.DensityPin),
            AttentionDisabled = providerSettings?.AttentionDisabled ?? false,
            UnusedEarlyEnabled = providerSettings?.UnusedEarlyEnabled ?? true,
            UnusedEarlyDays = providerSettings?.UnusedEarlyDays ?? SettingsRanges.DefaultUnusedEarlyDays,
            NotifyWaitingEnabled = providerSettings?.NotifyWaitingEnabled ?? false,
            NotifyUnusualUsage = providerSettings?.NotifyUnusualUsage ?? false,
            BarColorMode = providerSettings?.BarColorMode ?? BarColorModes.Level,
            ShowPaceMarker = _settings.ShowPaceMarker,
            ShowPaceBelowHint = _settings.ShowPaceBelowHint,
            HiddenWindows = [.. providerSettings?.HiddenWindows ?? []],
            AccountName = providerSettings?.AccountName ?? "",
            RefreshMinutes = providerSettings?.RefreshMinutes,
        };
        tile.RefreshChoiceLabels(_settings.RemoteRefreshMinutes);
        tile.HideRequested += (_, _) => HideFromTileMenu(tile);
        tile.RefreshRequested += (_, _) => RefreshProvider(tile.ProviderId);
        tile.InstallUpdateRequested += (_, _) => InstallUpdateRequested?.Invoke(this, EventArgs.Empty);
        tile.ReadChangeFixVersion = Update.AvailableVersion;
        tile.TokenStatsRequested += (_, _) => TokenStatsRequested?.Invoke(this, tile.RealProviderId);
        tile.SettingsRequested += (_, _) => ProviderSettingsRequested?.Invoke(this, tile.ProviderId);
        tile.ShowFiveHourChanged += (_, value) => SetShowFiveHour(tile.ProviderId, value);
        tile.ShowWeeklyChanged += (_, value) => SetShowWeekly(tile.ProviderId, value);
        tile.ChartHiddenChanged += (_, value) => SetChartHidden(tile.ProviderId, value);
        tile.DensityPinChanged += (_, value) => SetDensityPin(tile.ProviderId, value);
        tile.AccountNameChanged += (_, value) => SetAccountName(tile.ProviderId, value);
        tile.PlanChangeDismissed += (_, _) => SavePlanChangeDismissed();
        tile.RefreshMinutesChanged += (_, value) => SetRefreshMinutes(tile.ProviderId, value);
        tile.AttentionDisabledChanged += (_, value) => SetAttentionDisabled(tile.ProviderId, value);
        tile.UnusedEarlyEnabledChanged += (_, value) => SetUnusedEarly(tile.ProviderId, enabled: value, days: null);
        tile.UnusedEarlyDaysChanged += (_, value) => SetUnusedEarly(tile.ProviderId, enabled: null, days: value);
        tile.NotifyWaitingEnabledChanged += (_, value) => SetNotifyWaiting(tile.ProviderId, value);
        tile.NotifyUnusualUsageChanged += (_, value) => SetNotifyUnusualUsage(tile.ProviderId, value);
        tile.SetPlanChange(providerSettings?.PlanChange, DateTimeOffset.UtcNow);
        RegisterProvider(provider);
        if (provider is ClaudeProvider)
            tile.HasConsoleSession = ConsoleProfileExists(provider.AccountKey);
        tile.LocalOnlyChanged += (_, value) => SetLocalOnly(tile.ProviderId, value);
        tile.ReadingOffChanged += (_, value) => SetReadingOff(tile.ProviderId, value);
        tile.ShowInTrayPopupChanged += (_, value) => SetShowInTrayPopup(tile.ProviderId, value);
        tile.ShowApiGrantRowChanged += (_, value) => SetShowApiGrant(tile.ProviderId, value);
        tile.BarColorModeChanged += (_, value) => SetBarColorMode(tile.ProviderId, value);
        tile.OtherWindowVisibilityChanged += (_, _) => SetHiddenWindows(tile.ProviderId, tile.HiddenWindows);
        tile.WindowToggles.CollectionChanged += (_, _) =>
        {
            if (Tiles.Contains(tile))
                RebuildTrayWindowChoices();
        };
        WatchWholeRowVisibility(tile);
        tile.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProviderTileViewModel.IsFetching))
                OnPropertyChanged(nameof(IsAnyFetching));
            else if (e.PropertyName == nameof(ProviderTileViewModel.ReadChanged) && tile.ReadChanged)
                CheckForFixAfterReadChange();
            else if (e.PropertyName == nameof(ProviderTileViewModel.HeaderDisplayName) && Tiles.Contains(tile))
                RebuildTrayProviderChoices();
            else if (e.PropertyName == nameof(ProviderTileViewModel.KnownWindowKinds) && Tiles.Contains(tile))
                RebuildTrayWindowChoices();
        };
        _tilesById[provider.AccountKey] = tile;
        // A reading restored from the history is a held-over start state, never news: no screen reader
        // sentence for it, now or when it lands later.
        tile.LevelAnnounced += text =>
        {
            if (!_applyingLastReading)
                LevelAnnounced?.Invoke(text);
        };
        if (deferLastReading)
            _tilesAwaitingLastReading.Add(tile);
        else if (LastRecordedReadingFor(tile.ProviderId, DateTimeOffset.Now) is { } lastReading)
        {
            ApplyLastReading(tile, lastReading);
            SeedStatusReading(tile.ProviderId, lastReading, null);
        }
        Tiles.Add(tile);
        // Mirrors Tiles.Add: a freshly built tile (startup, or a further account added later) always
        // joins at the very end of the on-screen order too - RebuildDisplayRowsInitial (constructor
        // only) then re-sorts everything, including this one, by each row's own persisted Order.
        DisplayRows.Add(tile);
        _ownRows.Add(tile);
    }

    // Tiles built at startup whose restored reading is still to be read from the history, and whether
    // such a reading is being applied right now (see the LevelAnnounced wiring in BuildTile).
    private readonly List<ProviderTileViewModel> _tilesAwaitingLastReading = [];
    private bool _applyingLastReading;

    /// <summary>Completes when the deferred start readings (see the constructor's
    /// <c>deferLastReadings</c>) were applied; already complete when nothing was deferred.</summary>
    internal Task LastReadingsLoaded { get; private set; } = Task.CompletedTask;

    /// <summary>The restored reading of one tile, or null when its account is disconnected or the history
    /// holds nothing recent.</summary>
    private ProviderSnapshot? LastRecordedReadingFor(string accountKey, DateTimeOffset now) =>
        IsAccountNotRead(accountKey) ? null : LastRecordedReading(accountKey, now);

    private void ApplyLastReading(ProviderTileViewModel tile, ProviderSnapshot reading, ProviderSnapshot? failureToKeep = null)
    {
        _applyingLastReading = true;
        try
        {
            var thresholds = ThresholdMarkers(tile.ProviderId);
            tile.Apply(reading, DateTimeOffset.Now, thresholds, advanceSilenceClock: false);
            if (failureToKeep is not null)
                tile.Apply(failureToKeep, DateTimeOffset.Now, thresholds, advanceSilenceClock: false);
        }
        finally
        {
            _applyingLastReading = false;
        }
    }

    // The restored reading is what the tile shows, so the status file keeps it too when the first live
    // read fails, as it does for a reading of this session. A reading that came in first stays.
    private void SeedStatusReading(string accountKey, ProviderSnapshot reading, ProviderSnapshot? failure)
    {
        // A failure without numbers that landed first wrote an entry without windows: the restored numbers
        // still go in, since the tile shows them with the failure notice.
        var known = _statusReadings.TryGetValue(accountKey, out var existing);
        if (known && (failure is null || existing.Windows.Count > 0))
            return;

        var now = DateTimeOffset.Now;
        _statusReadings[accountKey] = (failure?.Status ?? reading.Status,
            ProviderSnapshots.ExpirePastWindows(reading, now).Windows, reading.Extra, existing.ApiCredit);
        QueueStatusFile(now);
    }

    /// <summary>Reads the start readings of every tile built with <c>deferLastReading</c> in one pool
    /// task and applies them on the UI thread, each only to a tile that is still in the widget and has
    /// received no snapshot of its own meanwhile: a reading that lands late must never overwrite fresh
    /// numbers. <paramref name="start"/> (tests) holds the read back until it completes.</summary>
    private async Task LoadLastReadingsAsync(Task? start)
    {
        try
        {
            await LoadLastReadingsCoreAsync(start);
        }
        catch (Exception ex)
        {
            // Tiles then stay on their loading state until the first live read; never a startup failure.
            _logService?.LogError($"Restoring the last readings failed ({ex.GetType().Name}).");
        }
    }

    private async Task LoadLastReadingsCoreAsync(Task? start)
    {
        var tiles = _tilesAwaitingLastReading.ToArray();
        _tilesAwaitingLastReading.Clear();
        if (tiles.Length == 0)
            return;

        var dispatcher = Application.Current?.Dispatcher;
        var keys = tiles.Select(tile => tile.ProviderId).ToArray();
        var readings = await Task.Run(async () =>
        {
            if (start is not null)
                await start.ConfigureAwait(false);
            var now = DateTimeOffset.Now;
            var found = new ProviderSnapshot?[keys.Length];
            for (var index = 0; index < keys.Length; index++)
            {
                try
                {
                    found[index] = LastRecordedReading(keys[index], now);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    _logService?.LogError($"Reading the history of a tile failed ({ex.GetType().Name}).");
                }
            }
            return found;
        }).ConfigureAwait(false);

        void Apply()
        {
            for (var index = 0; index < tiles.Length; index++)
            {
                var tile = tiles[index];
                // A live failure without numbers that landed first does not count as "has numbers": the saved
                // reading goes in, then that failure is applied again so the tile keeps the last numbers with
                // the failure notice, as it would had the reading been there from the start.
                var failure = tile.NumberlessFailure;
                if (readings[index] is { } reading
                    && (!tile.HasReceivedSnapshot || failure is not null)
                    && _tilesById.TryGetValue(tile.ProviderId, out var current) && ReferenceEquals(current, tile)
                    && !IsAccountNotRead(tile.ProviderId))
                {
                    ApplyLastReading(tile, reading, failure);
                    SeedStatusReading(tile.ProviderId, reading, failure);
                }
            }
        }

        if (dispatcher is not null && !dispatcher.CheckAccess())
            await dispatcher.InvokeAsync(Apply);
        else
            Apply();
    }

    /// <summary>How far back the start of the app looks for the last recorded numbers of a tile.</summary>
    private static readonly TimeSpan LastReadingLookback = TimeSpan.FromDays(8);

    /// <summary>The newest reading the history holds for one account, as a held-over snapshot: the
    /// tile starts with the numbers it last showed instead of an empty body, so a provider that is
    /// signed out or unreachable after a restart still shows its last known 5 hour and weekly values.
    /// Windows that reset since start over at 0 %. Null when the history has nothing recent.</summary>
    internal ProviderSnapshot? LastRecordedReading(string providerId, DateTimeOffset now)
    {
        var points = _historyStore.Load(providerId, LastReadingLookback);
        if (points.Count == 0)
            return null;

        var newest = points.Max(point => point.Timestamp);
        // The history writes a window only when its value changed (or after a while), so one read does not
        // always leave all its windows within the same minute: a steady weekly figure sits behind the newer
        // 5 hour point. Each window therefore counts by its own newest point - a point of the newest read
        // (a minute keeps the windows of one read together) or one whose reset time still lies ahead. A
        // window that stopped being reported long ago has neither.
        var windows = points
            .Where(point => point.CompactionLevel is null)
            .GroupBy(point => (point.Window, point.Label))
            .Select(group => group.MaxBy(point => point.Timestamp)!)
            .Where(point => point.Timestamp >= newest - TimeSpan.FromMinutes(1) || point.ResetsAt > now)
            .OrderBy(point => point.Window)
            .Select(point => new UsageWindow(
                point.Label is { Length: > 0 } label ? label : $"Window_{point.Window}", point.Window, point.Percent,
                point.ResetsAt, windowMinutes: null, point.Tokens is { } tokens ? new TokenUsage(tokens) : null))
            .ToList();
        if (windows.Count == 0)
            return null;

        var snapshot = new ProviderSnapshot(
            providerId, windows, PlanType: null, SourceKind.None, FetchedAt: newest, DataTimestamp: newest,
            ProviderFreshness.IsStale(newest, [], now) ? ProviderStatus.Stale : ProviderStatus.Ok, Error: null,
            HeldOver: true);
        return ProviderSnapshots.ExpirePastWindows(snapshot, now);
    }

    /// <summary>Builds the widget's initial on-screen order from scratch: every row currently in <see
    /// cref="Tiles"/> plus <see cref="DayGridTile"/>, sorted ascending by each row's own persisted
    /// <see cref="Models.ProviderSettings.Order"/> - a row with no settings entry at all (the day-grid
    /// tile before it is ever shown or moved for the first time) sorts to -1, ahead of every real
    /// provider, which is exactly the "first show lands at the very top" contract.
    /// Called once, right after the day-grid tile is built; every later structural change (an account
    /// added or removed, a reorder) updates <see cref="DisplayRows"/> incrementally instead.</summary>
    private void RebuildDisplayRowsInitial()
    {
        var entries = new List<(int Order, object Row)>();
        foreach (var tile in Tiles)
            entries.Add((ResolveRowOrder(tile.ProviderId), tile));
        entries.Add((ResolveRowOrder(AppSettings.DayGridTileId), DayGridTile));

        DisplayRows.Clear();
        _ownRows.Clear();
        foreach (var (_, row) in entries.OrderBy(entry => entry.Order))
        {
            DisplayRows.Add(row);
            _ownRows.Add(row);
        }
    }

    /// <summary>Takes the order stored in the settings as the live one, after a reset or an import
    /// replaced it: entries without an order get their default position first, then the own order,
    /// <see cref="Tiles"/> and <see cref="DisplayRows"/> (in the chosen mode) follow it.</summary>
    internal void ApplyStoredOrder()
    {
        SettingsStore.AssignMissingOrders(_settings);
        // The day-grid entry is not part of the known providers: a fresh one goes behind all of them.
        if (_settings.Providers.TryGetValue(AppSettings.DayGridTileId, out var grid) && grid.Order < 0)
        {
            grid.Order = _settings.Providers.Where(entry => entry.Key != AppSettings.DayGridTileId)
                .Select(entry => entry.Value.Order).DefaultIfEmpty(-1).Max() + 1;
        }

        var entries = Tiles.Select(tile => (Order: ResolveRowOrder(tile.ProviderId), Row: (object)tile)).ToList();
        entries.Add((ResolveRowOrder(AppSettings.DayGridTileId), DayGridTile));
        _ownRows.Clear();
        _ownRows.AddRange(entries.OrderBy(entry => entry.Order).Select(entry => entry.Row));

        var tilesInOrder = _ownRows.OfType<ProviderTileViewModel>().ToList();
        for (var i = 0; i < tilesInOrder.Count; i++)
        {
            var at = Tiles.IndexOf(tilesInOrder[i]);
            if (at != i)
                Tiles.Move(at, i);
        }

        ApplyTileOrder();
        RefreshMoveEligibility();
    }

    /// <summary>The rows in the person's own order. <see cref="DisplayRows"/> equals this in "Custom"
    /// mode; in "ByUsage" mode it is this list re-arranged by color level. The arrows, the stored
    /// <see cref="ProviderSettings.Order"/> and the move eligibility always work on this list.</summary>
    private readonly List<object> _ownRows = [];

    private bool OrderedByUsage => string.Equals(TileOrderMode, "ByUsage", StringComparison.OrdinalIgnoreCase);

    /// <summary>The own order with the provider tiles re-ordered by <see
    /// cref="ProviderTileViewModel.UrgencyLevel"/>, highest first. The sort is stable, so tiles of one
    /// level keep their own order, and the day-grid tile stays in the slot it has in the own order.</summary>
    internal static List<object> ArrangeByUrgency(IReadOnlyList<object> ownRows)
    {
        var result = ownRows.ToList();
        var slots = Enumerable.Range(0, result.Count).Where(i => result[i] is ProviderTileViewModel).ToList();
        var sorted = slots.Select(i => (ProviderTileViewModel)result[i]).OrderByDescending(tile => tile.UrgencyLevel).ToList();
        for (var k = 0; k < slots.Count; k++)
            result[slots[k]] = sorted[k];
        return result;
    }

    /// <summary>Brings <see cref="DisplayRows"/> in line with the chosen mode and the tiles' current
    /// color levels, moving only the rows that are out of place. The result depends on the levels
    /// alone, so a percentage change inside one level never moves anything. Called when the mode or a
    /// reading changes and once a second from <see cref="Tick"/> (windows reset, filters change).</summary>
    internal void ApplyTileOrder()
    {
        var target = OrderedByUsage ? ArrangeByUrgency(_ownRows) : _ownRows;
        for (var i = 0; i < target.Count; i++)
        {
            if (ReferenceEquals(DisplayRows[i], target[i]))
                continue;
            DisplayRows.Move(DisplayRows.IndexOf(target[i]), i);
        }
    }

    /// <summary>A row with an explicit settings entry sorts by its own <see
    /// cref="ProviderSettings.Order"/>; a row with none at all (only ever the day-grid tile, before
    /// its very first reveal - every real provider already has an entry from <see
    /// cref="AppSettings.CreateDefaultProviders"/>) sorts last, so the provider tiles keep their order
    /// on a fresh install. <see cref="SetHidden"/> is the one place that
    /// then moves it to the very top the first time it is shown.</summary>
    private int ResolveRowOrder(string id) => _settings.Providers.TryGetValue(id, out var settings) ? settings.Order : int.MaxValue;

    /// <summary>Starts the background walk over the local session logs (a no-op while one is already
    /// running) and reloads the day-grid tile every time it finishes, so the tile shows real numbers
    /// without the statistics window ever having to be opened first.</summary>
    private void WireStatsIndexerForDayGrid()
    {
        if (StatsIndexerService.Shared is not { } indexer)
            return;

        indexer.IndexCompleted += (_, _) =>
        {
            UiThread.Run(OnStatsIndexCompleted);
        };
        indexer.StartInBackground();
    }

    /// <summary>New index data (a walk, an import, a removed PC): the window token figures are asked
    /// for again on the next tick instead of after the usual wait, and the day grid reloads.</summary>
    internal void OnStatsIndexCompleted()
    {
        _lastWindowTokensQueryAt.Clear();
        RefreshDayGridIfShown();
    }

    /// <summary>A hidden day-grid tile skips the reload (it reads the whole year from the index);
    /// showing it loads it then, see <see cref="SetHidden"/>.</summary>
    private void RefreshDayGridIfShown()
    {
        if (!DayGridTile.IsHidden)
            DayGridTile.Refresh();
    }

    /// <summary>A language switch must reach every tile and the density menu immediately,
    /// not only on the next refresh tick.</summary>
    private void RefreshLocalizedText()
    {
        foreach (var choice in DensityChoices)
            choice.RefreshLabel();
        foreach (var choice in TrayProviderChoices)
            choice.RefreshLabel();
        foreach (var tile in Tiles)
            tile.RefreshLocalizedText();
        DayGridTile.RefreshLocalizedText();
        // A plain per-row refresh, not RebuildTrayWindowChoices - this runs off SetLanguage, which a
        // caller can invoke from off the dispatcher thread (see LocalizationServiceTests); Clear()/Add()
        // against a WPF-bound ObservableCollection would throw there, a property write would not.
        foreach (var choice in TrayWindowChoices)
        {
            choice.RefreshLabel();
            if (!choice.Value.StartsWith(TrayWindowLabelPrefix, StringComparison.Ordinal))
                continue;
            // The Label:<label> rows carry a fixed display text captured when they were built (see
            // RebuildTrayWindowChoices), not a resource key RefreshLabel() could re-resolve - the
            // tiles' own WindowToggles just refreshed their DisplayText a few lines up, so this picks
            // up the new language for those rows too.
            var label = choice.Value[TrayWindowLabelPrefix.Length..];
            var displayText = Tiles.SelectMany(t => t.WindowToggles).FirstOrDefault(t => t.Label == label)?.DisplayText;
            if (displayText is not null)
                choice.Label = displayText;
        }
        Update.RefreshLocalizedText();
        OnPropertyChanged(nameof(EyeButtonAccessibleName));
        OnPropertyChanged(nameof(NewerVersionWarningText));
    }

    private void CatchUpAfterNetworkHold()
    {
        var off = _scheduler.NetworkIsOff();
        var resumed = _networkWasOff && !off;
        _networkWasOff = off;
        if (!resumed)
            return;

        _ = _cost?.RefreshAsync();
        NetworkResumed?.Invoke();
    }

    /// <summary>
    /// Called once a second by MainWindow's DispatcherTimer. A hidden provider or a closed/minimized
    /// window never skips a fetch outright - both only ever lengthen that provider's interval (see
    /// <see cref="RefreshScheduler.ResolveInterval"/>), so history stays continuous, just coarser.
    /// </summary>
    public void Tick(DateTimeOffset now)
    {
        foreach (var tile in Tiles)
        {
            // Hidden, window closed, battery: the interval moves, and the tile's "outdated" age with it.
            tile.ReadInterval = _scheduler.ResolvedIntervalOf(tile.ProviderId);
            tile.TickCountdowns(now);
        }
        // A provider whose snapshot landed before its minimum visible duration was up gets
        // re-checked here every second instead of on a real timer - see MinFetchingDuration.
        if (_pendingFetchClear.Count > 0)
        {
            foreach (var providerId in _pendingFetchClear.ToList())
                TryClearFetching(providerId);
        }
        PausedUntil = _scheduler.PausedUntil;
        RefreshOffline();
        ClearEndedAlertPause(DateTimeOffset.Now);
        CatchUpAfterNetworkHold();
        _scheduler.Tick(IsTileHidden, RefreshAttended, IsAccountNotRead, _lifetimeCts.Token);
        RefreshWindowTokens(now);
        EvaluateUnusedQuota(now);
        EvaluateWaitingAgents(now);
        _ = EvaluateUnusualUsage(now);
        if (OrderedByUsage)
            ApplyTileOrder();
    }

    /// <summary>F5 / tray "refresh now" - bypasses every provider's remaining wait once.
    /// <paramref name="userStarted"/> is true for the entry points a person triggers (F5, the tray item,
    /// the title bar menu), which show the turning icon on every tile that fetches; the start-up and
    /// window-show refreshes leave it false.</summary>
    public void RefreshNow(bool userStarted = false)
    {
        if (userStarted)
        {
            lock (_userStartedFetches)
                _userStartedFetches.UnionWith(Tiles.Select(tile => tile.ProviderId));
            // A person pressing refresh also asks again for an API credit that was given up as nonexistent.
            foreach (var claude in _providersByKey.Values.OfType<ClaudeProvider>())
                claude.ResumeApiCreditAfterManualRefresh();
        }
        try
        {
            _scheduler.RefreshNow(IsTileHidden, RefreshAttended, IsAccountNotRead, _lifetimeCts.Token);
        }
        finally
        {
            lock (_userStartedFetches)
                _userStartedFetches.Clear();
        }
    }

    /// <summary>Reads the email Claude Code is signed in with on this PC (its own account profile, never
    /// a credential). A seam for tests; the default is the reader behind the primary account's label.</summary>
    internal Func<string?> LocalClaudeLogin { get; set; } = ClaudeAccountLabelReader.Read;

    /// <summary>Marks the Claude tile whose account is the one Claude Code is signed in with on this PC.
    /// Only with more than one Claude account set up: a single tile is always that account, so a marker
    /// would tell nothing. Run after every applied read. The file read (a multi-megabyte settings file
    /// of Claude Code, parsed only when it changed) runs on a worker; the marks are set back on the
    /// calling context. Starts the work and returns at once; <see cref="ApplyActiveAccountMarkersAsync"/>
    /// is the same work to await.</summary>
    internal void ApplyActiveAccountMarkers() => _ = ApplyActiveAccountMarkersAsync();

    private int _activeAccountMarkerRun;

    internal async Task ApplyActiveAccountMarkersAsync()
    {
        // Only the newest run applies its result: an older read that finishes late must not overwrite it.
        var run = ++_activeAccountMarkerRun;
        string? login = null;
        if (Tiles.Count(t => t.RealProviderId == "claude") > 1)
            login = await Task.Run(() => LocalClaudeLogin());
        if (run != _activeAccountMarkerRun)
            return;

        foreach (var tile in Tiles.Where(t => t.RealProviderId == "claude").ToList())
            tile.IsActiveAccount = login is { Length: > 0 }
                && string.Equals(tile.AccountText, login, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The network came back: reads again, at once, the providers whose last attempt failed
    /// for lack of a connection (see <see cref="RefreshScheduler.RefreshNetworkFailed"/>).</summary>
    public void RefreshNetworkFailed()
    {
        RefreshOffline();
        _scheduler.RefreshNetworkFailed(IsTileHidden, RefreshAttended, IsAccountNotRead, _lifetimeCts.Token);
    }

    /// <summary>True while this PC has no network connection at all: the window shows one offline line
    /// and the tiles leave out their own network notice (see
    /// <see cref="ProviderTileViewModel.SuppressNetworkNotice"/>).</summary>
    [ObservableProperty]
    private bool isOffline;

    /// <summary>Reads the connection again (every tick and when the network reports a change); raises
    /// a change, and updates the tiles, only on a flip.</summary>
    private void RefreshOffline()
    {
        var offline = !NetworkStatus.HasInternet();
        if (offline == IsOffline)
            return;

        IsOffline = offline;
        foreach (var tile in Tiles)
            tile.SuppressNetworkNotice = offline;
    }

    private readonly object _windowTokensApplyLock = new();

    /// <summary>Queries <see cref="_statsStore"/> for the index slice of every window row of every
    /// shown tile whose real provider has a local token index (see <see
    /// cref="UsageRowViewModel.TokenKeyFor"/>): the tokens since that window's own last reset. A
    /// query repeats at most once per <see cref="WindowTokensQueryInterval"/> per real provider and
    /// slice, but a changed slice (the window reset) asks at once, and a hidden tile asks for
    /// nothing. A no-op entirely when no store was wired up (see the test-seam constructor). The
    /// query itself runs on the thread pool, same "read off the UI thread, only the landed result
    /// comes back to it" split as <see cref="RefreshTileHistory"/>; accounts of the same provider
    /// with the same slice share one query and one answer, since <see cref="Stats.StatsStore"/>
    /// indexes by provider id, not by account.</summary>
    internal void RefreshWindowTokens(DateTimeOffset now)
    {
        if (_statsStore is not { } store)
            return;

        var query = WindowTokensQuery ?? store.SumTokensSince;

        // This runs every second: the sets are reused and nothing is allocated while nothing is due.
        var wanted = _wantedWindowSlices;
        var wantedWithShares = _wantedWindowSlicesWithShares;
        var wantedCosts = _wantedWindowCosts;
        wanted.Clear();
        wantedWithShares.Clear();
        wantedCosts.Clear();
        var costService = TileCostService;
        if (costService is not null)
            HookTileCostChanged(costService);
        for (var t = 0; t < Tiles.Count; t++)
        {
            var tile = Tiles[t];
            if (tile.IsHidden)
                continue;
            var keys = tile.WindowTokenKeys;
            for (var k = 0; k < keys.Count; k++)
            {
                wanted.Add((tile.RealProviderId, keys[k]));
                if (tile.WantsWindowShares)
                    wantedWithShares.Add((tile.RealProviderId, keys[k]));
            }

            if (costService is null)
                continue;
            var costKeys = tile.WindowCostKeys;
            for (var k = 0; k < costKeys.Count; k++)
                wantedCosts.Add((tile.RealProviderId, costKeys[k]));
        }

        // Windows that are gone (a reset passed) leave the cache, so it never grows week by week.
        List<(string ProviderId, WindowTokenKey Slice)>? gone = null;
        foreach (var key in _lastWindowTokensQueryAt.Keys)
        {
            if (!wanted.Contains(key))
                (gone ??= []).Add(key);
        }
        if (gone is not null)
        {
            foreach (var key in gone)
                _lastWindowTokensQueryAt.Remove(key);
        }

        foreach (var key in wanted)
        {
            if (_lastWindowTokensQueryAt.TryGetValue(key, out var last) && now - last < WindowTokensQueryInterval)
                continue;

            _lastWindowTokensQueryAt[key] = now;
            var (providerId, slice) = key;
            var localStart = slice.Start.LocalDateTime;

            // One query per slice: the figure itself, or - while a tile colors its bars by share - the
            // rows it is the sum of.
            var withShares = wantedWithShares.Contains(key);
            var costFor = costService is not null && wantedCosts.Contains(key) ? costService : null;
            Task.Run(() =>
            {
                try
                {
                    AnswerSlice();
                }
                catch (Exception ex)
                {
                    // The figure already shown stays; the next refresh asks again.
                    (_logService ?? LogService.Shared).LogError($"Reading the window tokens of {providerId} failed ({ex.GetType().Name}).");
                }
            });

            void AnswerSlice()
            {
                IReadOnlyList<WindowShareRow>? shares = null;
                long? answer;
                if (withShares)
                {
                    shares = (WindowSharesQuery ?? store.SumTokensByModelSince)(providerId, localStart, slice.ModelContains);
                    answer = shares?.Sum(row => row.Tokens);
                }
                else
                {
                    answer = query(providerId, localStart, slice.ModelContains);
                }

                // Null: the index could not be read, so the figure already shown stays.
                if (answer is not { } tokens)
                    return;

                // The priced figure of the same slice; null leaves what the tile shows (index unreadable).
                string? cost = null;
                if (costFor is not null && (WindowRecordsQuery ?? store.WindowRecordsSince)(providerId, localStart) is { } records)
                    cost = costFor.Label(costFor.Sum(records));

                void Apply()
                {
                    foreach (var tile in Tiles.Where(t => t.RealProviderId == providerId))
                    {
                        tile.SetWindowAnswer(slice, tokens, shares);
                        // Priced before the figure was switched off: an answer that lands late must not bring it back.
                        if (cost is not null && TileCostService is not null)
                            tile.SetWindowCost(slice, cost);
                    }
                }

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.CheckAccess())
                {
                    dispatcher.BeginInvoke(Apply);
                }
                else
                {
                    // No dispatcher (tests): the five-hour and weekly answers land on two pool
                    // threads at once and both write the tile's token dictionary.
                    lock (_windowTokensApplyLock)
                        Apply();
                }
            }
        }
    }

    /// <summary>One tile's hidden flag, for <see cref="RefreshScheduler.ResolveInterval"/> - a plain
    /// method rather than a lambda at each call site, so the same delegate instance is reused.</summary>
    // TryGetValue, not the plain indexer: a removed account may be asked once more before the
    // scheduler drops it.
    internal bool IsTileHidden(string providerId) => _tilesById.TryGetValue(providerId, out var tile) && tile.IsHidden;

    /// <summary>One account's disconnected flag (<see cref="ProviderSettings.Disconnected"/>), for
    /// <see cref="RefreshScheduler.RunOneCoreAsync"/> to skip its fetch outright - same "unknown key
    /// answers false" reasoning as <see cref="IsTileHidden"/>.</summary>
    internal bool IsAccountDisconnected(string accountKey) =>
        _removingAccounts.Contains(accountKey)
        || _signingOutAccounts.Contains(accountKey)
        || (_settings.Providers.TryGetValue(accountKey, out var providerSettings) && providerSettings.Disconnected);

    /// <summary>One account's "don't read this provider" flag (<see cref="ProviderSettings.ReadingOff"/>).</summary>
    internal bool IsAccountReadingOff(string accountKey) =>
        _settings.Providers.TryGetValue(accountKey, out var providerSettings) && providerSettings.ReadingOff;

    /// <summary>Whether an account is read at all: false for a disconnected one and for one the person
    /// switched off. This is the predicate the scheduler skips by, and the one a late result is checked
    /// against, so both kinds of "no read" behave the same everywhere.</summary>
    internal bool IsAccountNotRead(string accountKey) => IsAccountDisconnected(accountKey) || IsAccountReadingOff(accountKey);

    /// <summary>Whether an account still has a tile and is not being removed: a sign-out or sign-in
    /// that finishes after (or during) a removal must not re-create anything for it.</summary>
    private bool IsLiveAccount(string accountKey) =>
        _tilesById.ContainsKey(accountKey) && !_removingAccounts.Contains(accountKey);

    /// <summary>One tile's own refresh button - bypasses only that provider's remaining wait, every
    /// other provider's schedule stays untouched.</summary>
    [RelayCommand]
    private void RefreshProvider(string providerId)
    {
        lock (_userStartedFetches)
            _userStartedFetches.Add(providerId);
        if (_providersByKey.TryGetValue(providerId, out var provider) && provider is ClaudeProvider claude)
            claude.ResumeApiCreditAfterManualRefresh();
        try
        {
            _scheduler.RefreshNow(providerId, _lifetimeCts.Token);
        }
        finally
        {
            lock (_userStartedFetches)
                _userStartedFetches.Clear();
        }
    }

    /// <summary>A sign-in window that ran its whole flow through and landed back on the provider's
    /// own site is proof of a session, whatever the next read manages to do with it - without this
    /// the tile kept offering the sign-in button to someone who had just signed in, because a read
    /// that fails for its own reasons never moves the state off "not signed in". The next read is
    /// still free to correct it: a snapshot that actually reports "not signed in" sets it straight
    /// back.</summary>
    public void MarkSignedIn(string providerId)
    {
        _scheduler.SignInCompleted(providerId);
        if (_tilesById.TryGetValue(providerId, out var tile))
            tile.MarkSignedIn(DateTimeOffset.Now);
    }

    /// <summary>The sign-out both the tile and the Settings window start: ignored while one for the same
    /// account still runs, and a sign-out that could not clear the browser profile says so on the tile.</summary>
    internal async Task SignOutFromUiAsync(string accountKey)
    {
        if (IsSigningOut(accountKey))
            return;
        if (!await TrySignOutAsync(accountKey))
            ShowSignOutIncomplete(accountKey);
    }

    /// <summary>Called when a sign-out could not fully clear the browser profile: overrides the
    /// NotSignedIn state <see cref="SignOutAsync"/> just set with an explicit warning instead
    /// of leaving the user thinking sign-out silently did nothing.</summary>
    internal void ShowSignOutIncomplete(string providerId)
    {
        if (!_tilesById.TryGetValue(providerId, out var tile))
            return;

        var now = DateTimeOffset.Now;
        var error = new ProviderError("Status_SignOutIncomplete_Reason");
        tile.Apply(new ProviderSnapshot(providerId, [], null, SourceKind.None, now, null, ProviderStatus.Blocked, error), now);
    }

    /// <summary>Settings window's refresh interval slider - applies from the next
    /// completed fetch per provider onward, see <see cref="RefreshScheduler.UpdateBaseInterval"/>.</summary>
    public void UpdateRefreshInterval(int seconds)
    {
        _settings.RefreshSeconds = seconds;
        _scheduler.UpdateBaseInterval(TimeSpan.FromSeconds(seconds));
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>How long the tray's "for 1 hour" entry stops the network fetches.</summary>
    internal static readonly TimeSpan PauseDuration = TimeSpan.FromHours(1);

    private DateTimeOffset? _pausedUntil;

    /// <summary>When the running pause ends, or null when fetching is not paused. Not remembered
    /// across restarts; it clears itself once the time passes (see <see cref="Tick"/>).</summary>
    public DateTimeOffset? PausedUntil
    {
        get => _pausedUntil;
        private set => SetProperty(ref _pausedUntil, value);
    }

    /// <summary>The tray's "for 1 hour" entry: pauses the network fetches for an hour.</summary>
    public void PauseForAnHour() => PauseFor(PauseDuration);

    /// <summary>The tray's "until tomorrow" entry: pauses the network fetches until the next local midnight.</summary>
    public void PauseUntilTomorrow() => PauseFor(NextLocalMidnight(DateTimeOffset.Now) - DateTimeOffset.Now);

    /// <summary>The tray's resume entry: ends a running pause; does nothing when none runs.</summary>
    public void ResumeFetching()
    {
        _scheduler.Resume();
        PausedUntil = _scheduler.PausedUntil;
    }

    private void PauseFor(TimeSpan duration)
    {
        _scheduler.PauseFor(duration);
        PausedUntil = _scheduler.PausedUntil;
    }

    /// <summary>Hands the scheduler the machine's current power state (battery, energy saver).</summary>
    public void SetPower(PowerState power) => _scheduler.SetPower(power);

    /// <summary>The Settings window's "save energy on battery" switch.</summary>
    public void UpdateSaveEnergyOnBattery(bool enabled) => _scheduler.SetSaveEnergyOnBattery(enabled);

    /// <summary>True for the one row in <see cref="DisplayRows"/> that is not a real provider tile at
    /// all - <see cref="AppSettings.DayGridTileId"/>. Every command below branches on this exactly
    /// once, right here, rather than scattering an <c>if (providerId == "daygrid")</c> through each
    /// one.</summary>
    private static bool IsDayGridRow(string id) => id == AppSettings.DayGridTileId;

    private bool ResolveRowHidden(string id) => IsDayGridRow(id) ? DayGridTile.IsHidden : _tilesById[id].IsHidden;

    [RelayCommand]
    private void ToggleHidden(string providerId) => SetHidden(providerId, !ResolveRowHidden(providerId));

    /// <summary>The tile menu's Hide entry (the eye popup's <see cref="ToggleHidden"/> is not asked): per
    /// <see cref="HideProviderAction"/> it hides the tile, or hides it and also switches the account's
    /// reading off, asking first while the setting is Ask.</summary>
    private void HideFromTileMenu(ProviderTileViewModel tile)
    {
        if (tile.IsHidden)
        {
            SetHidden(tile.ProviderId, false);
            return;
        }

        var action = HideProviderActions.Normalize(HideProviderAction);
        if (action == HideProviderActions.Ask)
        {
            var answer = AskHideProvider?.Invoke() ?? new HideAnswer(false, false);
            action = answer.StopReading ? HideProviderActions.HideAndStop : HideProviderActions.HideOnly;
            if (answer.Remember)
                HideProviderAction = action;
        }

        SetHidden(tile.ProviderId, true);
        if (action == HideProviderActions.HideAndStop)
            tile.ReadingOff = true;
    }

    /// <summary>Eye popup's up/down arrows swap this row's own position in <see cref="DisplayRows"/>
    /// with whichever neighbour it lands on and persist - a no-op already at the relevant end,
    /// matching the arrow <see cref="RefreshMoveEligibility"/> disables there. <see cref="Tiles"/>
    /// itself only ever moves alongside this when both the row and its neighbour are real provider
    /// tiles - swapping past the day-grid tile changes a provider's position relative to that one
    /// pseudo row, never its position relative to another provider, so <see cref="Tiles"/> has nothing
    /// to reflect in that case.</summary>
    [RelayCommand]
    private void MoveProviderUp(string providerId) => MoveRow(providerId, -1);

    [RelayCommand]
    private void MoveProviderDown(string providerId) => MoveRow(providerId, 1);

    private void MoveRow(string id, int direction)
    {
        var oldIndex = IndexOfRow(id);
        if (oldIndex < 0)
            return;
        var newIndex = oldIndex + direction;
        if (newIndex < 0 || newIndex >= _ownRows.Count)
            return;

        if (_ownRows[oldIndex] is ProviderTileViewModel movingTile && _ownRows[newIndex] is ProviderTileViewModel neighborTile)
            Tiles.Move(Tiles.IndexOf(movingTile), Tiles.IndexOf(neighborTile));

        MoveOwnRow(oldIndex, newIndex);
        RenumberRowOrders();
        ApplyTileOrder();
        RefreshMoveEligibility();
        _settingsStore.RequestSave(_settings);
    }

    private void MoveOwnRow(int oldIndex, int newIndex)
    {
        var row = _ownRows[oldIndex];
        _ownRows.RemoveAt(oldIndex);
        _ownRows.Insert(newIndex, row);
    }

    private int IndexOfRow(string id)
    {
        for (var i = 0; i < _ownRows.Count; i++)
            if (RowId(_ownRows[i]) == id)
                return i;
        return -1;
    }

    private static string RowId(object row) => row switch
    {
        ProviderTileViewModel tile => tile.ProviderId,
        DayGridTileViewModel => AppSettings.DayGridTileId,
        _ => "",
    };

    /// <summary>Writes every row's current position back as its own <see
    /// cref="ProviderSettings.Order"/>, providers and the day-grid tile alike - the one shared
    /// mechanism <see cref="Models.AppSettings.DayGridTileId"/>'s own doc comment promises. Swapping
    /// two stored values was not enough: a removed account leaves a gap and a newly created entry
    /// starts at -1, so two rows could share one value and a swap between them changed nothing on
    /// disk.</summary>
    private void RenumberRowOrders()
    {
        for (var i = 0; i < _ownRows.Count; i++)
            GetOrCreateProviderSettings(RowId(_ownRows[i])).Order = i;
    }

    [RelayCommand]
    private void SetDensity(string mode)
    {
        // The setting first: the window recomputes the density from it as soon as DensityMode or
        // HeightAutomatic announce a change.
        _settings.TileDensity = mode;
        // A fixed density sizes the window to its tiles; only "Auto" fits the tiles into a
        // hand-sized height instead.
        if (Enum.TryParse<TileDensity>(mode, out var fixedDensity) && Enum.IsDefined(fixedDensity))
            HeightAutomatic = true;
        DensityMode = mode;
        UpdateDensitySelection();
        _settingsStore.RequestSave(_settings);
    }

    private void UpdateDensitySelection()
    {
        Choice.Select(DensityChoices, DensityMode);
        OnPropertyChanged(nameof(SelectedDensityChoice));
    }

    public void SetHidden(string providerId, bool hidden)
    {
        // A fresh install sorts the hidden day grid last, out of every real provider's way. The very
        // first time it is shown it goes to the very top instead - done here, once, as an
        // explicit move rather than relying on sort order, since merely flipping Visible on the row
        // already sitting at the end would leave it there.
        var isFirstDayGridReveal = IsDayGridRow(providerId) && !hidden && !_settings.DayGridShownOnce;
        if (isFirstDayGridReveal)
            _settings.DayGridShownOnce = true;

        if (IsDayGridRow(providerId))
        {
            // The reload runs in the background; the grid fills in when it lands.
            if (!hidden)
                DayGridTile.Refresh();
            DayGridTile.IsHidden = hidden;
        }
        else
            _tilesById[providerId].IsHidden = hidden;

        GetOrCreateProviderSettings(providerId).Visible = !hidden;

        if (isFirstDayGridReveal)
        {
            var oldIndex = IndexOfRow(providerId);
            if (oldIndex > 0)
            {
                MoveOwnRow(oldIndex, 0);
                RenumberRowOrders();
                ApplyTileOrder();
                RefreshMoveEligibility();
            }
        }

        RefreshHiddenCount();
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>Settings window's Providers card, per-provider window-visibility check boxes - the
    /// tile itself already re-filtered its own <see cref="ProviderTileViewModel.Rows"/> immediately
    /// (see <see cref="ProviderTileViewModel.ShowFiveHourChanged"/>); this only persists the choice.</summary>
    private void SetShowFiveHour(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).ShowFiveHour = value;
        _settingsStore.RequestSave(_settings);
        TileLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetShowInTrayPopup(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).ShowInTrayPopup = value;
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>The tile properties that show or hide a whole row inside a tile without going through
    /// a settings setter that refits the window (the free credit row, the balance line). Their flips
    /// are a layout change like any other: left to the scroll content's own size change, the window
    /// only refits after a frame was drawn with a scroll bar or a window too tall for its content.</summary>
    private static readonly string[] WholeRowVisibilityProperties =
    [
        nameof(ProviderTileViewModel.ShowApiGrant),
        nameof(ProviderTileViewModel.ShowApiCredit),
    ];

    private static bool[] WholeRowVisibility(ProviderTileViewModel tile) =>
        [tile.ShowApiGrant, tile.ShowApiCredit];

    /// <summary>Raises <see cref="TileLayoutChanged"/> once when one of
    /// <see cref="WholeRowVisibilityProperties"/> really changed its value on a shown tile, whatever
    /// moved it (the settings switch, a balance read, a language change); the same refit path the
    /// other row switches take, so the window changes size in one step.</summary>
    private void WatchWholeRowVisibility(ProviderTileViewModel tile)
    {
        var shown = WholeRowVisibility(tile);
        tile.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is null || Array.IndexOf(WholeRowVisibilityProperties, e.PropertyName) < 0)
                return;

            var now = WholeRowVisibility(tile);
            if (now.AsSpan().SequenceEqual(shown))
                return;

            shown = now;
            if (!tile.IsHidden)
                TileLayoutChanged?.Invoke(this, EventArgs.Empty);
        };
    }

    private void SetShowApiGrant(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).ShowApiGrant = value;
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>The tiles the tray popup lists, in the order the window shows them (the usage order
    /// too): visible provider tiles whose account keeps its popup line. Hidden tiles and tiles without
    /// numbers drop out later, as for the tooltip.</summary>
    public IEnumerable<ProviderTileViewModel> TrayPopupTiles =>
        DisplayRows.OfType<ProviderTileViewModel>().Where(tile => tile.ShowInTrayPopup);

    private void SetAttentionDisabled(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).AttentionDisabled = value;
        _settingsStore.RequestSave(_settings);
    }

    private void SetNotifyWaiting(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).NotifyWaitingEnabled = value;
        _settingsStore.RequestSave(_settings);
    }

    private void SetNotifyUnusualUsage(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).NotifyUnusualUsage = value;
        _settingsStore.RequestSave(_settings);
    }

    private void SetUnusedEarly(string providerId, bool? enabled, int? days)
    {
        var providerSettings = GetOrCreateProviderSettings(providerId);
        if (enabled is { } on)
            providerSettings.UnusedEarlyEnabled = on;
        if (days is { } count)
            providerSettings.UnusedEarlyDays = count;
        _settingsStore.RequestSave(_settings);
    }

    private static ProviderSnapshot ReadingOffSnapshot(string accountKey, DateTimeOffset at) =>
        new(accountKey, [], null, SourceKind.None, at, null, ProviderStatus.SourceUnavailable,
            new ProviderError(ErrorPresenter.ReadingOffReason));

    /// <summary>Persists the per-account "don't read this provider" switch. Switching off stops an
    /// unfinished read, shows the plain "not read" state at once (the numbers go, nothing is recorded or
    /// notified from now on) and releases the account's hidden browser; switching on refreshes the
    /// account right away, its sign-in untouched.</summary>
    private void SetReadingOff(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).ReadingOff = value;
        _settingsStore.RequestSave(_settings);
        if (!_tilesById.TryGetValue(providerId, out var tile))
            return;

        if (!value)
        {
            // A read the switch-off cancelled may still be winding down: it ends by pushing the account's
            // next read a whole interval out, and a refresh asked for meanwhile finds it in flight and
            // does nothing. So the refresh waits for the stop to finish.
            if (_readingStopTasks.TryGetValue(providerId, out var stopping) && !stopping.IsCompleted)
                _ = RefreshAfterStopAsync(providerId, stopping);
            else
                RefreshProvider(providerId);
            return;
        }

        var now = DateTimeOffset.Now;
        tile.Apply(ReadingOffSnapshot(providerId, now), now, keepLastValues: false);
        _lastStatusById[providerId] = ProviderStatus.SourceUnavailable;
        _statusReadings[providerId] = (ProviderStatus.SourceUnavailable, [], null, null);
        _forecastInputs.Remove(providerId);
        QueueStatusFile(now);
        _readingStopTasks[providerId] = StopReadingAsync(providerId);
    }

    // The running stop of each switched-off account, so switching it on again can wait for it.
    private readonly Dictionary<string, Task> _readingStopTasks = [];

    private async Task RefreshAfterStopAsync(string providerId, Task stopping)
    {
        await stopping;
        if (_readingStopTasks.TryGetValue(providerId, out var current) && ReferenceEquals(current, stopping))
            _readingStopTasks.Remove(providerId);
        if (!IsAccountReadingOff(providerId) && _tilesById.ContainsKey(providerId))
            RefreshProvider(providerId);
    }

    /// <summary>Cancels what is running for a switched-off account and closes its hidden browser now
    /// instead of after the idle span.</summary>
    private async Task StopReadingAsync(string accountKey)
    {
        try
        {
            await _scheduler.CancelProvider(accountKey);
            if (IsAccountReadingOff(accountKey) && _webRunners.TryGetValue(accountKey, out var runner)
                && runner is WebSessionScriptRunner web)
                await web.ReleaseBrowserAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logService?.LogError($"Releasing the browser of {accountKey} failed ({ex.GetType().Name}).");
        }
    }

    private bool _localOnlyFromSettings;

    /// <summary>Applies a stored local-only value (settings import or reset) to a tile: the same
    /// refresh as a toggle, but a signed-out account stays signed out.</summary>
    internal void ApplyLocalOnlyFromSettings(ProviderTileViewModel tile, bool value)
    {
        _localOnlyFromSettings = true;
        try
        {
            tile.LocalOnly = tile.CanSkipWebSession && value;
        }
        finally
        {
            _localOnlyFromSettings = false;
        }
    }

    /// <summary>Persists the per-account "use local sources only" switch, lets the tile re-read the
    /// provider's sign-in capability and refreshes that one account once so the tile shows the other
    /// source straight away. The browser profile is never touched either way.</summary>
    private void SetLocalOnly(string providerId, bool value)
    {
        var fromSettings = _localOnlyFromSettings;
        GetOrCreateProviderSettings(providerId).LocalOnly = value;
        _settingsStore.RequestSave(_settings);
        if (_tilesById.TryGetValue(providerId, out var tile) && _providersByKey.TryGetValue(providerId, out var provider))
        {
            tile.SupportsInAppSignIn = provider.SupportsInAppSignIn;
            tile.DisconnectsLocalSignIn = provider.SupportsSignOut;
        }

        // An account signed out in the app has no sign-in button under local-only to come back with:
        // choosing local-only is the way back to its local read (no web session is touched). Reconnect
        // refreshes it as well. An import or reset that sets the value is no such choice.
        if (value && !fromSettings && _settings.Providers.TryGetValue(providerId, out var own) && own.Disconnected)
        {
            Reconnect(providerId);
            return;
        }

        RefreshProvider(providerId);
    }

    /// <summary>Persists a tile's bar color mode and asks the index for its token shares on the next
    /// tick instead of after the usual wait.</summary>
    private void SetBarColorMode(string providerId, string value)
    {
        GetOrCreateProviderSettings(providerId).BarColorMode = value;
        _settingsStore.RequestSave(_settings);
        _lastWindowTokensQueryAt.Clear();
    }

    private void SetAccountName(string providerId, string value)
    {
        var providerSettings = GetOrCreateProviderSettings(providerId);
        // A name the person set, or cleared, is theirs from now on: no plan read renames the account again.
        if (!_applyingAutoAccountName && providerSettings.AccountName != value)
            providerSettings.AccountNameIsAuto = false;
        providerSettings.AccountName = value;
        _settingsStore.RequestSave(_settings);
    }

    private void SetRefreshMinutes(string providerId, int? value)
    {
        GetOrCreateProviderSettings(providerId).RefreshMinutes = value;
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>Writes every tile's read-interval picker labels again: the global interval its default
    /// row names changed, or the language did.</summary>
    public void RefreshProviderIntervalLabels()
    {
        foreach (var tile in Tiles)
            tile.RefreshChoiceLabels(_settings.RemoteRefreshMinutes);
    }

    private void SetChartHidden(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).ChartHidden = value;
        _settingsStore.RequestSave(_settings);
        TileLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetDensityPin(string providerId, string value)
    {
        GetOrCreateProviderSettings(providerId).DensityPin = value;
        _settingsStore.RequestSave(_settings);
        TileLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised when a setting changed how tall a tile is without hiding it (its chart went
    /// away or came back, a bar row was hidden or shown). An automatic-height window has to fit itself again: its viewport is
    /// already as tall as the window, so a shrinking tile list never raises a size change of its
    /// own.</summary>
    public event EventHandler? TileLayoutChanged;

    private void SetShowWeekly(string providerId, bool value)
    {
        GetOrCreateProviderSettings(providerId).ShowWeekly = value;
        _settingsStore.RequestSave(_settings);
        TileLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Settings window's Providers card, per-row window-visibility switches for a row that
    /// is not FiveHour/Weekly - the tile itself already re-filtered its own <see
    /// cref="ProviderTileViewModel.Rows"/> immediately (see <see
    /// cref="ProviderTileViewModel.OtherWindowVisibilityChanged"/>); this only persists the current
    /// set of hidden labels.</summary>
    private void SetHiddenWindows(string providerId, HashSet<string> hiddenWindows)
    {
        GetOrCreateProviderSettings(providerId).HiddenWindows = [.. hiddenWindows];
        _settingsStore.RequestSave(_settings);
        TileLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Where a bar's threshold marker sits for one window kind, read through the same <see
    /// cref="SettingsRanges.ResolveThreshold"/> the balloons use, so the marker never shows a different
    /// number than the balloon fires at. Null (no marker) when that threshold is off or the tile's own
    /// notifications are off.</summary>
    internal Func<WindowKind, double?> ThresholdMarkers(string providerId) => kind =>
    {
        var tileOn = !_settings.Providers.TryGetValue(providerId, out var providerSettings) || providerSettings.NotificationsEnabled;
        var (percent, enabled) = SettingsRanges.ResolveThreshold(_settings, providerId, kind);
        return tileOn && enabled ? percent : null;
    };

    private ProviderSettings GetOrCreateProviderSettings(string providerId)
    {
        if (!_settings.Providers.TryGetValue(providerId, out var providerSettings))
        {
            // The day-grid pseudo tile defaults hidden, unlike every real provider (Visible = true by
            // default) - the one place that default actually needs stating, since every other read of
            // this dictionary either already has an entry or treats a missing one as hidden itself.
            providerSettings = providerId == AppSettings.DayGridTileId ? new ProviderSettings { Visible = false } : new ProviderSettings();
            _settings.Providers[providerId] = providerSettings;
        }
        return providerSettings;
    }

    /// <summary>Hands the writer the current status document: every tile that has a reading, hidden
    /// ones too. Only the person's own account name goes in, never the label a provider reported.</summary>
    private void QueueStatusFile(DateTimeOffset now)
    {
        if (StatusFile is not { } writer)
            return;

        foreach (var gone in _statusReadings.Keys.Where(key => !_tilesById.ContainsKey(key)).ToList())
            _statusReadings.Remove(gone);

        var entries = Tiles
            .Where(tile => _statusReadings.ContainsKey(tile.ProviderId))
            .Select(tile => new StatusEntry(
                tile.ProviderId, tile.DisplayName, tile.HasOwnAccountName ? tile.AccountName : null,
                _statusReadings[tile.ProviderId].Status, _statusReadings[tile.ProviderId].Windows, _statusReadings[tile.ProviderId].Extra,
                _statusReadings[tile.ProviderId].ApiCredit?.Credit, _statusReadings[tile.ProviderId].ApiCredit));
        writer.Schedule(StatusFileWriter.BuildJson(entries, now));
    }

    // A provider's FetchAsync completes on its own ThreadPool thread, and RefreshScheduler.Tick
    // starts every due provider at once - so this can run concurrently for several providers.
    // The whole tail (tile apply, history append, notification evaluation, chart reload) is
    // marshalled as one BeginInvoke, never Invoke: a pool thread must never block waiting for the UI
    // thread, and none of this work may run partly on the pool thread and partly on the UI thread.
    internal void OnSnapshotReady(ProviderSnapshot snapshot)
    {
        // The scheduler answers a skipped account with a not-signed-in snapshot; for an account the
        // person switched off that would read as a missing sign-in, so it becomes its own plain state.
        var readingOffSnapshot = snapshot.Status == ProviderStatus.NotSignedIn && IsAccountReadingOff(snapshot.ProviderId);
        if (readingOffSnapshot)
            snapshot = ReadingOffSnapshot(snapshot.ProviderId, snapshot.FetchedAt);

        // NotSignedIn joins Failed/Blocked here once a provider can name why its primary source was
        // skipped (see ProviderSnapshot.SkipReasonWord) - the word is already provider-neutral, never
        // a token or a path, so it is as safe to log as the reason key next to it.
        // A provider that stays signed out answers the same way on every refresh; only the change into
        // that state is worth a line. Failed and Blocked keep logging every time.
        var previousStatus = _lastStatusById.TryGetValue(snapshot.ProviderId, out var seen) ? seen : (ProviderStatus?)null;
        _lastStatusById[snapshot.ProviderId] = snapshot.Status;
        var repeatedNotSignedIn = snapshot.Status == ProviderStatus.NotSignedIn && previousStatus == ProviderStatus.NotSignedIn;
        if (snapshot.Status is ProviderStatus.Failed or ProviderStatus.Blocked or ProviderStatus.NotSignedIn && !repeatedNotSignedIn)
        {
            var reasonWord = snapshot.SkipReasonWord is { Length: > 0 } word ? $" ({word})" : "";
            // Kind and HTTP code say why a read failed without a token or a body, so a log alone can
            // tell a refusal from a timeout or a server error.
            var failure = snapshot.Error is { } error && (error.Kind != FailureKind.Other || error.HttpStatus is not null)
                ? $" [{error.Kind}{(error.HttpStatus is { } code ? $" {code}" : "")}]"
                : "";
            _logService?.LogInfo($"Provider '{snapshot.ProviderId}' {snapshot.Status}: {snapshot.Error?.ReasonKey ?? "(default)"}{reasonWord}{failure}.");
        }
        else if (snapshot.Status == ProviderStatus.Ok && previousStatus is ProviderStatus.NotSignedIn or ProviderStatus.Failed or ProviderStatus.Blocked)
        {
            // The way back is worth a line too: without it a log cannot tell when, or through which
            // source, a provider started answering again.
            _logService?.LogInfo($"Provider '{snapshot.ProviderId}' Ok again (source {snapshot.SourceKind}).");
        }

        void Tail()
        {
            var now = DateTimeOffset.Now;
            TryClearFetching(snapshot.ProviderId);

            // A fetch that was already running when its account was removed still lands here - it
            // must neither write history for nor raise a balloon about an account that is gone.
            if (!_tilesById.TryGetValue(snapshot.ProviderId, out var tile))
                return;

            // Same for a fetch that finished after its account was signed out: the tile keeps the
            // not-signed-in state and nothing is recorded. The scheduler's own not-signed-in answer
            // for a disconnected account still applies (it is what a restart shows).
            if (snapshot.Status != ProviderStatus.NotSignedIn && !readingOffSnapshot && IsAccountNotRead(snapshot.ProviderId))
                return;

            var hadValues = tile.LastSuccessAt is not null;

            // A sign-out from this app forgets the numbers; any other lost sign-in keeps them on show.
            tile.ReadInterval = _scheduler.ResolvedIntervalOf(snapshot.ProviderId);
            tile.Apply(
                snapshot, now, ThresholdMarkers(snapshot.ProviderId),
                refreshInterval: TimeSpan.FromSeconds(_settings.RefreshSeconds),
                keepLastValues: !IsAccountNotRead(snapshot.ProviderId));
            if (OrderedByUsage)
                ApplyTileOrder();
            TrackPlan(tile, snapshot, now);
            ApplyAutoAccountName(tile, snapshot);
            ApplyActiveAccountMarkers();
            var displayName = tile.NotificationName;

            if (snapshot.Status == ProviderStatus.Ok)
                _signInAlerted.Remove(snapshot.ProviderId);
            // Local-only skips the web route on purpose: its empty tile is the user's own choice, no alert.
            else if (repeatedNotSignedIn && hadValues && !tile.LocalOnly && !IsAccountNotRead(snapshot.ProviderId)
                && GetOrCreateProviderSettings(snapshot.ProviderId).NotificationsEnabled
                && !QuietHours.IsQuiet(_settings, now) && _signInAlerted.Add(snapshot.ProviderId)
                // Checked after the Add: a sign-in lost during the tray's pause is not reported later.
                && !AreAlertsPaused(DateTimeOffset.Now))
                SignInExpiredRaised?.Invoke(new SignInExpiredNotification(snapshot.ProviderId, displayName, tile.SupportsInAppSignIn));

            // A tile's own master switch (ProviderSettings.NotificationsEnabled) gates both streams;
            // its own reset switch sits underneath that AND the global NotifyOnReset switch, so either
            // one turning it off is enough to silence the "free again" balloon for this one tile.
            var providerSettings = GetOrCreateProviderSettings(snapshot.ProviderId);
            var notifyOnReset = _settings.NotifyOnReset && providerSettings.NotifyOnResetEnabled;
            // A snapshot that repeats an older reading (a held-over or cached read) adds no chart point.
            var recordHistory = !snapshot.HeldOver;
            // A forecast on a held-over or failed read would be a guess on old numbers.
            if (snapshot.Status == ProviderStatus.Ok && recordHistory && _settings.ForecastAlertEnabled && providerSettings.NotificationsEnabled)
                _forecastInputs[snapshot.ProviderId] = new ForecastInput(displayName, snapshot.Windows);
            else
                _forecastInputs.Remove(snapshot.ProviderId);
            using var notificationSaves = _notifications.BatchSaves();
            foreach (var window in snapshot.Windows)
            {
                if (recordHistory)
                {
                    _historyStore.Append(
                        snapshot.ProviderId, window.Kind, window.UsedPercent, window.ResetsAt, window.Tokens?.TotalTokens, window.Label,
                        plan: PlanTier.Normalize(snapshot.PlanType));
                }

                var (threshold, enabled) = SettingsRanges.ResolveThreshold(_settings, snapshot.ProviderId, window.Kind);
                _notifications.Evaluate(
                    snapshot.ProviderId, displayName, window, threshold, enabled && providerSettings.NotificationsEnabled,
                    notifyOnReset && providerSettings.NotificationsEnabled, now, _settings.LimitReachedAlertEnabled);
            }

            RefreshTileHistory(snapshot.ProviderId);

            // Like the tile, a failed read or a lost sign-in keeps the last numbers; a missing source has
            // none to show, and a sign-out in this app already cleared them.
            var keepLast = snapshot.Windows.Count == 0
                && snapshot.Status is ProviderStatus.Failed or ProviderStatus.Stale or ProviderStatus.NotSignedIn
                && _statusReadings.ContainsKey(snapshot.ProviderId);
            var before = keepLast ? _statusReadings[snapshot.ProviderId] : default;
            // A window that reset since the last good read stands at 0 % again, as on the tile.
            _statusReadings[snapshot.ProviderId] = keepLast
                ? (snapshot.Status, ProviderSnapshots.ExpirePastWindows(snapshot with { Windows = before.Windows }, now).Windows,
                    before.Extra, StatusCreditOf(snapshot, now))
                : (snapshot.Status, snapshot.Windows, snapshot.Extra, StatusCreditOf(snapshot, now));
            QueueStatusFile(now);
            SnapshotApplied?.Invoke();
        }

        UiThread.Run(Tail);
    }

    /// <summary>The history file of a Claude account's free credit, apart from its usage windows so the
    /// chart, the limits statistics and the tray never mistake it for one.</summary>
    internal static string ApiGrantHistoryId(string accountKey) => accountKey + "#credit";

    /// <summary>Every history file of one account: its usage windows and, for Claude, its free credit.</summary>
    internal static IEnumerable<string> HistoryIdsOf(string accountKey) =>
        ProviderRegistry.BaseProviderId(accountKey) == "claude" ? [accountKey, ApiGrantHistoryId(accountKey)] : [accountKey];

    /// <summary>Hands a fresh balance to the tile and records the free credit's used share, so the
    /// tile can say when it runs out.</summary>
    private void ApplyApiCredit(ProviderTileViewModel tile, string accountKey, ClaudeProvider claude)
    {
        var credit = claude.CurrentApiCredit;
        tile.SetApiCredit(credit, claude.CurrentApiCreditRoute);
        tile.SetConsoleSignInExpired(claude.ConsoleSignInExpired);
        if (credit?.Grant is { } grant)
        {
            _historyStore.Append(ApiGrantHistoryId(accountKey), WindowKind.Other, grant.UsedFraction * 100, grant.NextExpiry, label: "Tile.ApiGrant.Label");
            RefreshTileHistory(accountKey);
        }
    }

    /// <summary>The balance of a snapshot as the status file keeps it: a Claude account's last known balance with
    /// its read time (also when too old for the tile), any other provider's balance as of now.</summary>
    private ApiCreditReading? StatusCreditOf(ProviderSnapshot snapshot, DateTimeOffset now) =>
        IsAccountReadingOff(snapshot.ProviderId) ? null
        : _providersByKey.TryGetValue(snapshot.ProviderId, out var provider) && provider is ClaudeProvider claude
            ? StatusCreditOf(claude, now) ?? (snapshot.ApiCredit is { } credit ? new ApiCreditReading(credit, now, false, false) : null)
            : snapshot.ApiCredit is { } other ? new ApiCreditReading(other, now, false, false) : null;

    private static ApiCreditReading? StatusCreditOf(ClaudeProvider claude, DateTimeOffset now) =>
        claude.StatusApiCredit ?? (claude.CurrentApiCredit is { } credit ? new ApiCreditReading(credit, now, false, false) : null);

    /// <summary>A balance read landed between two usage reads: the tile and the status file take it at once.
    /// Raised on a pool thread, so the work moves to the UI thread like a snapshot does. A balance that
    /// lands after the account was switched off changes nothing: its tile stays empty. A signed-out account
    /// still shows the balance of its own Console sign-in.</summary>
    private void OnApiCreditChanged(string accountKey)
    {
        void Apply()
        {
            if (IsAccountReadingOff(accountKey) || !_tilesById.TryGetValue(accountKey, out var tile)
                || _providersByKey[accountKey] is not ClaudeProvider claude)
                return;

            ApplyApiCredit(tile, accountKey, claude);
            RefreshStatusCredit(accountKey, claude);
        }

        UiThread.Run(Apply);
    }

    // Raised for whichever provider RunOneAsync just started - Tick, RefreshNow() and
    // RefreshProvider() all fetch through it, so this one handler covers every entry point. May arrive
    // off the UI thread the same way OnSnapshotReady can, hence the same dispatcher check.
    private void OnFetchStarted(string providerId)
    {
        // Read here, on the calling thread: only the scheduler call a person triggered has it set. A
        // retry attempt arrives on a pool thread, so the set is only ever touched under its lock.
        bool userStarted;
        lock (_userStartedFetches)
            userStarted = _userStartedFetches.Contains(providerId);

        void Mark()
        {
            _fetchStartedAt[providerId] = _timeProvider.GetUtcNow();
            _pendingFetchClear.Remove(providerId);
            if (_tilesById.TryGetValue(providerId, out var tile))
            {
                tile.IsFetching = true;
                if (userStarted)
                    tile.ShowRefreshSpinner = true;
            }
        }

        UiThread.Run(Mark);
    }

    // An attempt the owner cancelled raises no snapshot, so this is the only thing that ends its spinner
    // (and drops the bookkeeping of an account removed in the meantime).
    private void OnFetchEnded(string providerId)
    {
        void End() => TryClearFetching(providerId);

        UiThread.Run(End);
    }

    /// <summary>Clears IsFetching once at least <see cref="MinFetchingDuration"/> has passed since the
    /// matching <see cref="OnFetchStarted"/> - otherwise leaves it set and queues the provider for
    /// another look on the next <see cref="Tick"/>, so the spinner never disappears before it was even
    /// visible. Always called on the UI thread already (from OnSnapshotReady's own marshalled tail, or
    /// from Tick itself).</summary>
    private void TryClearFetching(string providerId)
    {
        if (!_tilesById.TryGetValue(providerId, out var tile))
        {
            // The tile is gone (an account removed mid-flight) - drop the stale bookkeeping instead
            // of leaving it for every future Tick to walk forever.
            _fetchStartedAt.Remove(providerId);
            _pendingFetchClear.Remove(providerId);
            return;
        }

        // No start on record: this account was skipped since startup, so no fetch was ever shown and
        // there is no minimum duration to wait out.
        if (!_fetchStartedAt.TryGetValue(providerId, out var startedAt))
        {
            tile.IsFetching = false;
            tile.ShowRefreshSpinner = false;
            _pendingFetchClear.Remove(providerId);
            return;
        }

        var minDuration = tile.ShowRefreshSpinner ? MinManualSpinnerDuration : MinFetchingDuration;
        if (_timeProvider.GetUtcNow() - startedAt >= minDuration)
        {
            tile.IsFetching = false;
            tile.ShowRefreshSpinner = false;
            _pendingFetchClear.Remove(providerId);
        }
        else
        {
            _pendingFetchClear.Add(providerId);
        }
    }

    // Keyed by provider id, so a completed read can tell whether it is still the one the view model
    // last asked for. Written only from NextHistoryReadToken and read only from
    // HistoryReadCompleted, both on the UI thread - the thread pool side never touches this.
    private readonly Dictionary<string, int> _historyReadTokens = new();

    // The thread pool reads started by RefreshTileHistory that have not finished yet, so a test can
    // await the ones it just triggered instead of racing the background thread. Each read removes
    // itself when it completes, so this never grows over a long run. Guarded by its own lock: the
    // removal runs on a pool thread.
    private readonly List<Task> _pendingHistoryReads = new();

    /// <summary>Awaits every history read started since the last call, then forgets them - a test
    /// seam only: production code never needs to know when the thread pool side of
    /// <see cref="RefreshTileHistory"/> has actually landed, it only reacts to the tile's own
    /// property-changed notifications once it does.</summary>
    internal Task WaitForPendingHistoryReadsAsync()
    {
        Task[] tasks;
        lock (_pendingHistoryReads)
        {
            tasks = _pendingHistoryReads.ToArray();
            _pendingHistoryReads.Clear();
        }

        return Task.WhenAll(tasks);
    }

    /// <summary>Issues the token for a new history read of <paramref name="providerId"/>, silently
    /// superseding whichever token that provider last issued - a read that later reports the older
    /// token is then recognised as stale by <see cref="HistoryReadCompleted"/> instead of racing it
    /// to apply its (now outdated) result.</summary>
    internal int NextHistoryReadToken(string providerId)
    {
        var token = _historyReadTokens.TryGetValue(providerId, out var previous) ? unchecked(previous + 1) : 0;
        _historyReadTokens[providerId] = token;
        return token;
    }

    /// <summary>True when <paramref name="token"/> is still the current one for
    /// <paramref name="providerId"/> - false when a later <see cref="NextHistoryReadToken"/> call
    /// for the same provider already superseded it, meaning this read's result belongs to a request
    /// that is no longer wanted and must be discarded rather than applied to the tile.</summary>
    internal bool HistoryReadCompleted(string providerId, int token) =>
        _historyReadTokens.TryGetValue(providerId, out var current) && current == token;

    /// <summary>What the history chart actually draws for one tile: <see cref="RangeStart"/> is the
    /// later of the requested start and the first point that actually exists, so the curve starts at
    /// the chart's left edge and uses the field's whole width. The requested range itself never
    /// changes, only what gets drawn.</summary>
    internal readonly record struct ChartRangeDecision(DateTimeOffset RangeStart);

    /// <summary>Pure range decision behind <see cref="RefreshTileHistory"/>, pulled out so a one-year
    /// range with four days of history is directly testable without a live history store: with no
    /// data, or with data reaching back at least to <paramref name="requestedRange"/>'s own start,
    /// the drawn range is exactly the requested one.</summary>
    internal static ChartRangeDecision DecideChartRange(
        DateTimeOffset now, TimeSpan requestedRange, DateTimeOffset? earliestPoint)
    {
        var requestedStart = now - requestedRange;
        if (earliestPoint is not { } earliest || earliest <= requestedStart)
            return new ChartRangeDecision(requestedStart);

        return new ChartRangeDecision(earliest);
    }

    /// <summary>Reloads one tile's history chart data for whatever range is currently selected
    /// - called after every snapshot so a fresh point shows up immediately, not just on the next
    /// full refresh. Every caller is already on the UI thread (OnSnapshotReady's own tail is marshalled
    /// there first). The file reads happen on the thread pool; only the
    /// eventual assignment onto the tile comes back to the UI thread, and the chart keeps showing its
    /// previous points until that lands, so nothing blinks empty in between. A second call for the
    /// same provider before the first has landed replaces it outright (the superseded read's result
    /// is discarded when it completes) rather than the two queueing behind each other.</summary>
    private void RefreshTileHistory(string providerId)
    {
        if (!_tilesById.TryGetValue(providerId, out _))
            return;
        var token = NextHistoryReadToken(providerId);

        var range = SettingsRanges.ChartRangeToTimeSpan(_settings.ChartRange);
        var showPreviousWeek = _settings.ShowPreviousWeekLine;
        var readsGrant = ProviderRegistry.BaseProviderId(providerId) == "claude";

        var read = Task.Run(() =>
        {
            var now = DateTimeOffset.Now;
            var requestedStart = now - range;
            var points = _historyStore.Load(providerId, range);
            IReadOnlyList<HistoryChart.ChartPoint> grantPoints = readsGrant
                ? [.. _historyStore.Load(ApiGrantHistoryId(providerId), ProviderTileViewModel.ApiGrantForecastLookback)
                    .Select(p => new HistoryChart.ChartPoint(p.Timestamp, p.Percent))]
                : [];
            var earliestPoint = points.Count > 0 ? points.Min(p => p.Timestamp) : (DateTimeOffset?)null;
            var decision = DecideChartRange(now, range, earliestPoint);

            IReadOnlyList<HistoryPoint> previousWeek = [];
            if (showPreviousWeek)
            {
                var shift = TimeSpan.FromDays(7);
                previousWeek = _historyStore.Load(providerId, requestedStart - shift, now - shift)
                    .Select(p => p with { Timestamp = p.Timestamp + shift })
                    .ToList();
            }

            void Apply()
            {
                if (!HistoryReadCompleted(providerId, token))
                    return;
                if (!_tilesById.TryGetValue(providerId, out var tile))
                    return;
                tile.UpdateHistory(points, previousWeek, decision.RangeStart, now);
                if (readsGrant)
                    tile.UpdateApiGrantHistory(grantPoints, now);
                EvaluateForecasts(providerId, points, now);
            }

            UiThread.Run(Apply);
        });
        lock (_pendingHistoryReads)
            _pendingHistoryReads.Add(read);
        _ = read.ContinueWith(
            finished =>
            {
                if (finished.Exception?.GetBaseException() is { } failure)
                    (_logService ?? LogService.Shared).LogError($"Reading the history of {providerId} failed ({failure.GetType().Name}).");
                lock (_pendingHistoryReads)
                    _pendingHistoryReads.Remove(finished);
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The one history store of this process. The settings and statistics windows share it, so
    /// a reset or a data-folder move in one is never undone by a rewrite still running in another.</summary>
    internal HistoryStore HistoryStore => _historyStore;

    private CostService? _cost;

    /// <summary>The cost estimate of the token statistics: one instance per process, created on first
    /// use so nothing is read from disk before the statistics are wanted. Its price cache loads in the
    /// background, open statistics redraw when it is in.</summary>
    internal CostService Cost
    {
        get
        {
            // Asked from more than one thread, so created under a lock.
            lock (_costGate)
            {
                return _cost ??= new CostService(
                    () => _settings.ShowCostEstimate, () => _settings.CostCurrency, networkAllowed: () => !_scheduler.NetworkIsOff(),
                    loadPricesInBackground: true);
            }
        }
        set
        {
            lock (_costGate)
                _cost = value;
        }
    }

    private readonly object _costGate = new();

    /// <summary>The cost service for the figure beside a window's tokens: null while the tile cost
    /// switch or the cost estimate is off, so nothing is read or priced then.</summary>
    private CostService? TileCostService => _settings.ShowTileTokenCost && _settings.ShowCostEstimate ? Cost : null;

    private bool _tileCostChangedHooked;

    /// <summary>Prices that arrive after the first tick (cache load, download) re-ask the windows at
    /// once instead of after the usual wait.</summary>
    private void HookTileCostChanged(CostService service)
    {
        if (_tileCostChangedHooked)
            return;
        _tileCostChangedHooked = true;
        service.Changed += () =>
        {
            // The tick reads this map on the UI thread; without one (tests, shutdown) nothing reads it.
            if (Application.Current?.Dispatcher is { } dispatcher)
                UiThread.Run(dispatcher, () => _lastWindowTokensQueryAt.Clear());
        };
    }

    /// <summary>Raised on the UI thread when a pause or the energy saver that held the network back
    /// has ended: the downloads outside the provider reads (price lists, update check) catch up.</summary>
    internal event Action? NetworkResumed;

    private bool _networkWasOff;

    /// <summary>Settings window calls this after the estimate switch or its currency changed, so open
    /// statistics redraw and a needed download starts.</summary>
    internal void CostSettingsChanged()
    {
        DayGridTile.RefreshCost();
        _cost?.NotifySettingsChanged();
        // The tile figure appears or goes with its switches: ask the windows again on the next tick.
        _lastWindowTokensQueryAt.Clear();
        if (TileCostService is null)
        {
            foreach (var tile in Tiles)
                tile.ClearWindowCosts();
        }
    }

    /// <summary>Settings window calls this after the week start changed (or settings were replaced), so
    /// the tile's month grid starts its rows on the chosen weekday.</summary>
    internal void StatsDisplayChanged() =>
        DayGridTile.FirstDay = StatsDisplayChoices.ResolveFirstDay(_settings.StatsWeekStart, CultureInfo.CurrentCulture);

    /// <summary>Settings window's own "change data folder" flow calls this once it has already
    /// copied every history file across, so the live recording this view model does on every tick
    /// (<see cref="OnSnapshotReady"/>) continues into the new location instead of the one just left
    /// behind.</summary>
    internal void RedirectHistoryStore(string dataDirectory)
    {
        _historyStore.Redirect(dataDirectory);
        _notifications.Redirect(dataDirectory);
    }

    /// <summary>How often every tile's history was asked for again; a test reads it.</summary>
    internal int HistoryRefreshAllCount { get; private set; }

    /// <summary>Settings window's chart-range picker calls this so every tile's chart reflects the
    /// new range immediately, instead of waiting for each provider's next scheduled fetch.</summary>
    public void RefreshHistoryForAllTiles()
    {
        HistoryRefreshAllCount++;
        foreach (var tile in Tiles)
            RefreshTileHistory(tile.ProviderId);
    }

    /// <summary>Settings window's threshold sliders and on/off switches call this so every bar's
    /// marker moves at once instead of at the next fetch.</summary>
    internal void ApplyThresholdsToAllTiles()
    {
        foreach (var tile in Tiles)
            tile.ApplyThresholds(ThresholdMarkers(tile.ProviderId));
    }

    /// <summary>Settings window's "show the time marker" check box calls this so every bar's marker
    /// and its tooltip line come or go at once instead of at the next fetch.</summary>
    internal void ApplyShowPaceMarkerToAllTiles(bool value)
    {
        foreach (var tile in Tiles)
            tile.ApplyShowPaceMarker(value);
    }

    /// <summary>Settings window's "say when usage is below the time" check box calls this so every
    /// bar's tooltip gains or loses that sentence at once.</summary>
    internal void ApplyShowPaceBelowHintToAllTiles(bool value)
    {
        foreach (var tile in Tiles)
            tile.ApplyShowPaceBelowHint(value);
    }

    /// <summary>
    /// Compacts and prunes every provider's history once immediately, then again every <paramref
    /// name="interval"/> (24h in production - a test injects a short one instead of waiting out a
    /// real day) for as long as <paramref name="ct"/> stays uncancelled. Started once, with
    /// <c>Task.Run</c>, right after the window is shown. The awaited do/while below is itself the
    /// guarantee against overlap: the next pass is never even attempted before the previous one's
    /// compact/prune/refresh has fully finished.
    /// </summary>
    internal async Task RunMaintenanceAsync(CancellationToken ct, TimeSpan? interval = null)
    {
        using var timer = new PeriodicTimer(interval ?? TimeSpan.FromHours(24));
        do
        {
            try
            {
                // Tiles belongs to the UI thread (adding or removing an account changes it there), so the
                // ids are read on that thread and only the file work below runs here.
                var dispatcher = Application.Current?.Dispatcher;
                var providerIds = dispatcher is not null && !dispatcher.CheckAccess()
                    ? await dispatcher.InvokeAsync(() => Tiles.Select(t => t.ProviderId).ToList())
                    : Tiles.Select(t => t.ProviderId).ToList();

                foreach (var historyId in providerIds.SelectMany(HistoryIdsOf))
                {
                    _historyStore.Maintain(historyId, _settings.HistoryRetentionDays);
                }

                if (dispatcher is not null && !dispatcher.CheckAccess())
                    await dispatcher.InvokeAsync(RefreshHistoryForAllTiles);
                else
                    RefreshHistoryForAllTiles();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One failed pass must not end the maintenance for the rest of the session.
                (_logService ?? LogService.Shared).LogError($"History maintenance failed ({ex.GetType().Name}): {ex.Message}");
            }
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    /// <summary>What MainWindow actually starts, once, right after the window is shown - repeats
    /// forever using this view model's own lifetime token instead of a caller-supplied one, so
    /// <see cref="DisposeAsync"/> is the only thing that can ever stop it.</summary>
    public Task RunMaintenanceForeverAsync() => RunMaintenanceAsync(_lifetimeCts.Token);

    partial void OnLayoutChanged(string value)
    {
        _settings.Layout = value;
        _settingsStore.RequestSave(_settings);
    }

    partial void OnHeightAutomaticChanged(bool value)
    {
        if (value)
            CurrentSizes.Height = null;
        HeightAutomaticChanged?.Invoke(this, value);
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>MainWindow switches SizeToContent when this fires (the actual window-height mechanics
    /// already live there) - turning height-automatic back on needs the live window, not
    /// just the settings value, to snap back to content size immediately.</summary>
    public event EventHandler<bool>? HeightAutomaticChanged;

    partial void OnWidthAutomaticChanged(bool value)
    {
        CurrentSizes.WidthIsManual = !value;
        WidthAutomaticChanged?.Invoke(this, value);
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>Same split as the height: the setting lives here, snapping the live window back to
    /// the width of its tiles needs the window itself.</summary>
    public event EventHandler<bool>? WidthAutomaticChanged;

    /// <summary>
    /// Single source of truth for the window level (the overlay included): the tray menu, the title bar
    /// menu, the Settings window and the global hotkey all write here, and all are kept in sync via
    /// <see cref="WindowLayerChanged"/> - MainWindow is the only place that actually applies it to the
    /// window (level, click-through style, transparency) and the menus, so no surface can ever drift
    /// from another.
    /// </summary>
    partial void OnWindowLayerChanged(string value)
    {
        _settings.WindowLayer = value;
        _settingsStore.RequestSave(_settings);
        WindowLayerChanged?.Invoke(this, value);
    }

    public event EventHandler<string>? WindowLayerChanged;

    partial void OnHideProviderActionChanged(string value)
    {
        var allowed = HideProviderActions.Normalize(value);
        if (allowed != value)
        {
            HideProviderAction = allowed; // re-enters this handler once more with the allowed value
            return;
        }

        _settings.HideProviderAction = value;
        _settingsStore.RequestSave(_settings);
    }

    /// <summary>Raised whenever the hotkey's enabled flag or its combination text changes -
    /// MainWindow is the only thing that ever actually registers/unregisters the native hotkey
    /// (it alone holds the window handle), so it re-applies both from here rather than from two
    /// separate partial-method events.</summary>
    public event EventHandler? HotkeySettingsChanged;

    partial void OnHotkeyEnabledChanged(bool value)
    {
        _settings.HotkeyEnabled = value;
        _settingsStore.RequestSave(_settings);
        HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnHotkeyTextChanged(string value)
    {
        _settings.Hotkey = value;
        _settingsStore.RequestSave(_settings);
        HotkeySettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary><see cref="HiddenCount"/> counts providers only, deliberately: the badge it feeds
    /// counts what a hidden provider means everywhere else in this app (nothing left to poll for it).
    /// <see cref="IsEmpty"/> drives the widget's own "everything hidden" placeholder, which shares
    /// the tile area's cell, so a shown day-grid tile keeps it away - otherwise the placeholder would
    /// draw on top of the grid. MainWindow still reacts to the day-grid tile's own show/hide
    /// separately (see MainWindow.DayGridTile_PropertyChanged) for the window resize.</summary>
    private void RefreshHiddenCount()
    {
        HiddenCount = Tiles.Count(t => t.IsHidden);
        IsEmpty = Tiles.Count > 0 && Tiles.All(t => t.IsHidden) && DayGridTile.IsHidden;
    }

    /// <summary>Re-derives every row's own CanMoveUp/CanMoveDown from its current position in <see
    /// cref="DisplayRows"/> (a real provider tile or the day-grid tile alike, via <see
    /// cref="ITileRow"/>) - called once after the initial build and again after every successful <see
    /// cref="MoveRow"/>, since only the two rows nearest either end can ever change which arrow is
    /// disabled.</summary>
    private void RefreshMoveEligibility()
    {
        for (var i = 0; i < _ownRows.Count; i++)
        {
            if (_ownRows[i] is not ITileRow row)
                continue;
            row.CanMoveUp = i > 0;
            row.CanMoveDown = i < _ownRows.Count - 1;
        }
    }

    /// <summary>Tile build order - ascending by this provider's own <see cref="ProviderSettings.Order"/>,
    /// falling back to 0 for an id with no settings entry at all (only ever happens in a test that
    /// builds a <see cref="Models.AppSettings"/> by hand) so it still sorts deterministically.</summary>
    private int GetProviderOrder(IUsageProvider provider) =>
        _settings.Providers.TryGetValue(provider.AccountKey, out var providerSettings) ? providerSettings.Order : 0;

    private bool _disposed;

    /// <summary>Called once by MainWindow.Dispose() at real shutdown: cancels every in-flight and
    /// future fetch and maintenance pass, then disposes the Claude browser session so its off-screen
    /// window and WebView2 environment do not outlive the process for no reason. Idempotent - a
    /// second call is a no-op rather than throwing on the already-disposed token source.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        // Synchronous Cancel, not CancelAsync: MainWindow blocks the UI thread on this method, and an
        // awaited CancelAsync would post its continuation back to that very thread and never finish.
        // Only cancelled, never disposed: UI and timer callbacks still read its Token for a moment
        // after this, and a disposed source throws from Token.
        _lifetimeCts.Cancel();
        StatusFile?.Dispose();

        foreach (var runner in _webRunners.Values)
        {
            if (runner is Web.WebSessionScriptRunner webRunner)
                await webRunner.DisposeForShutdownAsync();
            else
                await runner.DisposeAsync();
        }
        _webRunners.Clear();
    }
}
