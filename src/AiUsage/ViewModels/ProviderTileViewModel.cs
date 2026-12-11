using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Views.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.ViewModels;

/// <summary>Whether a web-backed provider is currently signed in, signed out, or has not yet
/// told us either way. A bool cannot carry the third case: right after startup, before the
/// first web-sourced snapshot lands, neither "signed in" nor "signed out" is known.</summary>
public enum SignInState
{
    Unknown,
    SignedIn,
    SignedOut,
}

/// <summary>
/// The one view model behind every provider tile - the view/UI never branches on
/// which provider it is looking at. Density (Full/Mini) and visibility
/// are decided by the window/eye-menu and only ever handed in from outside.
/// </summary>
public partial class ProviderTileViewModel : ObservableObject, ITileRow
{
    private ProviderSnapshot? _lastSnapshot;

    /// <summary>True once a snapshot (live or restored) has been applied to this tile. The start reading
    /// restored from the history is applied only while this is still false.</summary>
    internal bool HasReceivedSnapshot => _lastSnapshot is not null;

    /// <summary>The failed or signed-out answer without any numbers that is the tile's only snapshot so far,
    /// else null. The start reading may still go underneath it (see <c>MainViewModel.LoadLastReadingsCoreAsync</c>).</summary>
    internal ProviderSnapshot? NumberlessFailure =>
        _lastSnapshot is { Windows.Count: 0, Status: ProviderStatus.Failed or ProviderStatus.NotSignedIn } failure ? failure : null;

    /// <summary>The window kinds this tile's provider has actually reported, from the last snapshot
    /// that carried any windows at all; null until then, so every switch stays offered while nothing
    /// is known yet.</summary>
    private HashSet<WindowKind>? _knownWindowKinds;

    /// <summary>This tile's own hidden Other-row labels (see <see
    /// cref="Models.ProviderSettings.HiddenWindows"/>) - set by <see
    /// cref="ViewModels.MainViewModel.BuildTile"/> right after construction and again by <see
    /// cref="ViewModels.SettingsViewModel"/> whenever settings are replaced wholesale (an import or a
    /// reset), otherwise mutated only through <see cref="WindowToggles"/>. Re-assigning it does not
    /// by itself re-filter <see cref="Rows"/> or refresh the existing toggles' own <see
    /// cref="WindowToggleViewModel.IsVisible"/> - a caller that changes it after the tile already has
    /// a snapshot must also call <see cref="RefreshLocalizedText"/> (or wait for the next fetch).</summary>
    public HashSet<string> HiddenWindows { get; set; } = [];

    /// <summary>One switch per distinct row the latest snapshot carries, in tile order - the
    /// Settings window's Providers card renders these, so a provider with several Other rows
    /// (Cursor's model breakdown, for instance) can hide them one at a time. Rebuilt only when the set of distinct labels changes (see <see
    /// cref="RebuildWindowToggles"/>); a plain re-apply of the same snapshot just refreshes <see
    /// cref="WindowToggleViewModel.DisplayText"/> in place.</summary>
    public ObservableCollection<WindowToggleViewModel> WindowToggles { get; } = [];

    /// <summary>Raised when a per-row switch for a row that is not FiveHour/Weekly flips - those two
    /// kinds go through <see cref="ShowFiveHourChanged"/>/<see cref="ShowWeeklyChanged"/> instead,
    /// since they govern a whole window kind rather than one label. MainViewModel reads this tile's
    /// own <see cref="HiddenWindows"/> afterward and persists it, the same split as those two
    /// events.</summary>
    public event EventHandler? OtherWindowVisibilityChanged;

    /// <summary>The window kinds actually reported so far: empty until a snapshot carried any.</summary>
    public IReadOnlyCollection<WindowKind> KnownWindowKinds => _knownWindowKinds ?? [];

    /// <summary>Mirrors the last marker lookup handed to <see cref="Apply"/>, so
    /// <see cref="ReapplyRowsFromLastSnapshot"/> can re-filter <see cref="Rows"/> the instant a
    /// window-visibility check box changes without losing the threshold marker in the meantime.</summary>
    private Func<WindowKind, double?>? _lastThresholds;

    /// <summary>The <see cref="Models.ProviderSnapshot.WaitingSince"/> the user last ticked off with
    /// <see cref="DismissWaiting"/>, null until then. A snapshot whose own WaitingSince still equals
    /// this is the same wait already dismissed, so <see cref="IsWaitingForUser"/> stays false for it;
    /// a newer WaitingSince (a fresh wait) no longer matches and lifts the mark back on its own.</summary>
    private DateTimeOffset? _dismissedWaitingAt;

    /// <summary>Mirrors the last <c>refreshInterval</c> handed to <see cref="Apply"/>, so <see
    /// cref="RefreshLocalizedText"/>'s re-apply of the same snapshot (a language switch, no fetch
    /// involved) keeps deriving <see cref="LastUpdatedToolTip"/>'s data-age wording from the same
    /// cadence instead of losing it to the parameterless default.</summary>
    private TimeSpan? _lastRefreshInterval;

    /// <summary>This tile's own identity: the account key (see <see
    /// cref="Services.IUsageProvider.AccountKey"/>) - a provider's own id for a first/only account,
    /// that id plus a "#2" suffix for a further one. Everything that must not confuse two accounts of
    /// the same provider (the dictionary key in <see cref="ViewModels.MainViewModel"/>, the settings
    /// entry, the history file) is keyed by this, never by <see cref="RealProviderId"/>.</summary>
    public string ProviderId { get; }

    /// <summary>Which provider this actually is - the same for both a first and a further account of
    /// it, equal to <see cref="ProviderId"/> for a first/only account. Used only where the provider
    /// itself (not the specific account) is what matters: the usage-page link (<see
    /// cref="ProviderLinks"/>) is the same page for every account of a provider.</summary>
    public string RealProviderId { get; }

    public string DisplayName { get; }

    /// <summary>True for a second (or later) account of the same provider - its <see
    /// cref="ProviderId"/> (its own account key) differs from <see cref="RealProviderId"/> (the
    /// provider it actually is). Drives the Settings window's remove-account button (Settings.RemoveAccount) and
    /// <see cref="HeaderDisplayName"/> - a first/only account has neither.</summary>
    public bool IsExtraAccount => ProviderId != RealProviderId;

    /// <summary>The tile's own header text: <see cref="DisplayName"/> alone for a first/only account,
    /// "{DisplayName} · {AccountText}" once a further account's own response has named it,
    /// falling back to "{DisplayName} ({n})" until then, {n} taken from <see
    /// cref="ProviderId"/>'s own "#2"/"#3"/... suffix - two Claude tiles must never show the same
    /// plain "Claude" with nothing to tell them apart, and a third account must not look like a
    /// second one.</summary>
    public string HeaderDisplayName => HasOwnAccountName
        ? TextCompose.Pair(DisplayName, AccountName)
        : !IsExtraAccount
            ? DisplayName
            : AccountText is { Length: > 0 } label ? TextCompose.Pair(DisplayName, label) : TextCompose.WithDetail(DisplayName, AccountSuffixNumber);

    /// <summary>This account in the Settings window's pick lists (tray popup accounts, own thresholds),
    /// see <see cref="AccountChoiceLabel"/>.</summary>
    public string AccountChoiceText => AccountChoiceLabel.Compose(DisplayName, ProviderId, AccountText, AccountName);

    private string _accountName = "";

    /// <summary>The person's own name for this account (see <see cref="ProviderSettings.AccountName"/>),
    /// already trimmed and cut to the allowed length. Empty = none, and the header, tray and
    /// notification names stay as they were without it.</summary>
    public string AccountName
    {
        get => _accountName;
        set
        {
            var normalized = ProviderSettings.NormalizeAccountName(value);
            if (normalized == _accountName)
                return;
            _accountName = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasOwnAccountName));
            OnPropertyChanged(nameof(HeaderDisplayName));
            OnPropertyChanged(nameof(AccountChoiceText));
            OnPropertyChanged(nameof(TitleName));
            OnPropertyChanged(nameof(TitleAccountSuffix));
            OnPropertyChanged(nameof(TrayName));
            OnPropertyChanged(nameof(NotificationName));
            OnPropertyChanged(nameof(ToggleVisibilityActionText));
            AccountNameChanged?.Invoke(this, normalized);
        }
    }

    /// <summary>Raised when the own account name changed, so MainViewModel can persist it (same
    /// split as <see cref="ChartHiddenChanged"/>).</summary>
    public event EventHandler<string>? AccountNameChanged;

    /// <summary>Value of the "follow the global interval" row in <see cref="RefreshChoices"/>.</summary>
    private const int DefaultRefreshChoice = 0;

    private int? _refreshMinutes;

    /// <summary>The settings window's read-interval picker for this account: the default row first
    /// (value 0), then one row per <see cref="ProviderSettings.AllowedRefreshMinutes"/> value.</summary>
    public ObservableCollection<Choice<int>> RefreshChoices { get; } = [];

    /// <summary>Same shape as the layout picker's selection: a set forwards to <see cref="RefreshMinutes"/>.</summary>
    public Choice<int>? SelectedRefreshChoice
    {
        get => RefreshChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null)
                RefreshMinutes = value.Value == DefaultRefreshChoice ? null : value.Value;
        }
    }

    /// <summary>This account's own read interval in minutes (see <see cref="ProviderSettings.RefreshMinutes"/>),
    /// or null to follow the global one. A value that is not an allowed one counts as null.</summary>
    public int? RefreshMinutes
    {
        get => _refreshMinutes;
        set
        {
            var normalized = ProviderSettings.NormalizeRefreshMinutes(value);
            EnsureRefreshChoices(null);
            Choice.Select(RefreshChoices, normalized ?? DefaultRefreshChoice);
            OnPropertyChanged(nameof(SelectedRefreshChoice));
            if (normalized == _refreshMinutes)
                return;
            _refreshMinutes = normalized;
            OnPropertyChanged();
            RefreshMinutesChanged?.Invoke(this, normalized);
        }
    }

    /// <summary>Raised when the own read interval changed, so MainViewModel can persist it.</summary>
    public event EventHandler<int?>? RefreshMinutesChanged;

    /// <summary>Writes the picker's labels in the current language; the default row names the global
    /// interval <paramref name="globalMinutes"/> it follows.</summary>
    public void RefreshChoiceLabels(int globalMinutes)
    {
        EnsureRefreshChoices(globalMinutes);
        EnsureUnusedEarlyChoices();
    }

    private int _labelledGlobalMinutes = SettingsRanges.MinRemoteRefreshMinutes;

    private void EnsureRefreshChoices(int? globalMinutes)
    {
        if (globalMinutes is { } global)
            _labelledGlobalMinutes = global;
        var localization = LocalizationService.Instance;
        var labels = new List<(int Value, string Text)>
        {
            (DefaultRefreshChoice, localization.Format("Settings.ProviderRefresh.Default", _labelledGlobalMinutes)),
        };
        labels.AddRange(ProviderSettings.AllowedRefreshMinutes.Select(
            minutes => (minutes, localization.Format("Settings.ProviderRefresh.Minutes", minutes))));

        if (RefreshChoices.Count != labels.Count)
        {
            RefreshChoices.Clear();
            foreach (var (value, text) in labels)
                RefreshChoices.Add(Choice.WithFixedLabel(text, value));
            Choice.Select(RefreshChoices, _refreshMinutes ?? DefaultRefreshChoice);
            return;
        }

        for (var i = 0; i < labels.Count; i++)
            RefreshChoices[i].Label = labels[i].Text;
    }

    public bool HasOwnAccountName => _accountName.Length > 0;

    /// <summary>The first part of the tile's title: the provider name when an own account name follows
    /// it in its own, quieter run (<see cref="TitleAccountSuffix"/>), else the whole header text.</summary>
    public string TitleName => HasOwnAccountName ? DisplayName : HeaderDisplayName;

    /// <summary>" · name" for the quieter run after <see cref="TitleName"/>; empty without an own name.</summary>
    public string TitleAccountSuffix =>
        HasOwnAccountName && HeaderDisplayName.StartsWith(DisplayName, StringComparison.Ordinal) ? HeaderDisplayName[DisplayName.Length..] : "";

    /// <summary>"Claude (Work)" with an own name, else <see cref="HeaderDisplayName"/>; used by the
    /// tray tooltip.</summary>
    public string TrayName => HasOwnAccountName ? TextCompose.WithDetail(DisplayName, _accountName) : HeaderDisplayName;

    /// <summary>"Claude (Work)" with an own name, else the plain provider name; used by notifications.</summary>
    public string NotificationName => HasOwnAccountName ? TextCompose.WithDetail(DisplayName, _accountName) : DisplayName;

    /// <summary>The screen-reader name of the tile's list item (WPF otherwise reads the type name).</summary>
    public override string ToString() => HeaderDisplayName;

    /// <summary>The digit after <see cref="ProviderId"/>'s "#", used by <see cref="HeaderDisplayName"/>'s
    /// fallback - "2" when the key carries no suffix at all, which only a malformed <see
    /// cref="ProviderId"/> could produce since <see cref="IsExtraAccount"/> is already false for a
    /// first/only account.</summary>
    private string AccountSuffixNumber
    {
        get
        {
            var hashIndex = ProviderId.IndexOf('#');
            return hashIndex >= 0 ? ProviderId[(hashIndex + 1)..] : "2";
        }
    }

    /// <summary>Whether the provider behind this tile can be signed in/out of directly from the app -
    /// set at construction from the provider's own capability and refreshed when the local-only
    /// switch flips (it drops the in-app sign-in while on).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SupportsSignOut))]
    [NotifyPropertyChangedFor(nameof(ShowSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowSignOut))]
    [NotifyPropertyChangedFor(nameof(ShowCodexSignInLink))]
    private bool supportsInAppSignIn;

    /// <summary>Whether the account may skip its web session (the "use local sources only" switch is
    /// offered): primary account of a provider that has a local source besides the web one.</summary>
    public bool CanSkipWebSession { get; init; }

    /// <summary>The per-account "use local sources only" switch: while on, no web read and no web
    /// sign-in for this account.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SupportsSignOut))]
    [NotifyPropertyChangedFor(nameof(ShowSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowSignOut))]
    [NotifyPropertyChangedFor(nameof(ShowCodexSignInLink))]
    [NotifyPropertyChangedFor(nameof(HasAction))]
    [NotifyPropertyChangedFor(nameof(ShowApiCredit))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleExpiredNotice))]
    [NotifyPropertyChangedFor(nameof(ShowApiGrant))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleRow))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleSignOut))]
    private bool localOnly;

    public event EventHandler<bool>? LocalOnlyChanged;

    partial void OnLocalOnlyChanged(bool value) => LocalOnlyChanged?.Invoke(this, value);

    /// <summary>The per-account "don't read this provider" switch (<see cref="ProviderSettings.ReadingOff"/>);
    /// the view model behind it stops and resumes the reads.</summary>
    [ObservableProperty]
    private bool readingOff;

    public event EventHandler<bool>? ReadingOffChanged;

    partial void OnReadingOffChanged(bool value) => ReadingOffChanged?.Invoke(this, value);

    /// <summary>Whether this account has a line in the tray popup (<see cref="ProviderSettings.ShowInTrayPopup"/>).</summary>
    [ObservableProperty]
    private bool showInTrayPopup = true;

    public event EventHandler<bool>? ShowInTrayPopupChanged;

    partial void OnShowInTrayPopupChanged(bool value) => ShowInTrayPopupChanged?.Invoke(this, value);

    /// <summary>Whether this Claude account shows its free API credit row on the tile
    /// (<see cref="ProviderSettings.ShowApiGrant"/>); off hides the row, nothing else.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowApiGrant))]
    private bool showApiGrantRow = true;

    public event EventHandler<bool>? ShowApiGrantRowChanged;

    partial void OnShowApiGrantRowChanged(bool value) => ShowApiGrantRowChanged?.Invoke(this, value);

    /// <summary>Whether this tile shows a connect/disconnect pair at all - true for every provider
    /// <see cref="SupportsInAppSignIn"/> already covers, plus Copilot, which disconnects the GitHub
    /// CLI read this app makes rather than a web session of its own (see <see
    /// cref="Services.IUsageProvider.SupportsSignOut"/>). Real provider id, not the account key: a
    /// further Copilot account gets the same pair as the primary one.</summary>
    public bool SupportsSignOut => (!LocalOnly && (SupportsInAppSignIn || RealProviderId == "copilot")) || DisconnectsLocalSignIn;

    /// <summary>Set from <see cref="Services.IUsageProvider.SupportsSignOut"/>: the account reads a
    /// sign-in another tool holds (Copilot through the GitHub CLI), so "sign out"
    /// only stops this app's reads and "sign in" resumes them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SupportsSignOut))]
    [NotifyPropertyChangedFor(nameof(ShowSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowSignOut))]
    private bool disconnectsLocalSignIn;

    /// <summary>Whether the Settings window offers an "add account" button for this tile - only a
    /// provider that can hold more than one account at once.</summary>
    public bool SupportsAddAccount { get; init; }

    /// <summary>Where this tile's provider actually looks (<see cref="Services.IUsageProvider.ReadLocations"/>),
    /// set once at construction.</summary>
    public IReadOnlyList<string> ReadLocations { get; init; } = [];

    [ObservableProperty]
    private string? planText;

    /// <summary>Which account this tile is reading, when the provider's response names one - may be
    /// an email address or login. PRIVACY: shown on the tile (header and name tooltip) and in the
    /// Settings window's provider row (<see cref="SettingsRowText"/>) only - never add this to
    /// <see cref="DiagnosticsText"/> or the support report, never pass it to a logger. Same "must never
    /// reach a log" contract <c>PathSanitizer.cs</c> documents for user paths.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderDisplayName))]
    [NotifyPropertyChangedFor(nameof(AccountChoiceText))]
    [NotifyPropertyChangedFor(nameof(TitleName))]
    [NotifyPropertyChangedFor(nameof(TrayName))]
    [NotifyPropertyChangedFor(nameof(ToggleVisibilityActionText))]
    [NotifyPropertyChangedFor(nameof(SettingsRowText))]
    [NotifyPropertyChangedFor(nameof(NameTooltipText))]
    private string? accountText;

    /// <summary>The header's name button opens the tile's details (see <c>TileNameButtonStyle</c> in
    /// ProviderTile.xaml) - its tooltip says so while there are details to open, then names the known
    /// account on its own line (the account has no column of its own, to give the name more room) and
    /// the data source on a further line once one answered. Nothing to say -> empty, no tooltip.</summary>
    public string NameTooltipText
    {
        get
        {
            var loc = LocalizationService.Instance;
            var lines = new List<string>();
            if (HasDiagnostics)
                lines.Add(loc["Tile.NameTooltip"]);
            if (AccountText is { Length: > 0 } label)
                lines.Add(label);
            if (HasSource)
                lines.Add(loc.Format("Tile.SourceTip", SourceBadgeText));
            if (ShowApiCredit)
                lines.Add(ApiCreditToolTip);
            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>The Settings window's one-line row for this provider: the account (when one is
    /// known) and a short phrase for the source that last delivered numbers.</summary>
    public string SettingsRowText
    {
        get
        {
            var via = ViaText();
            return AccountText is { Length: > 0 } label ? TextCompose.Pair(label, via) : via;
        }
    }

    /// <summary>The source that last actually delivered numbers; a failed read (no source at all)
    /// leaves it as it was, the same way <see cref="AccountText"/> survives one. Null until a read
    /// has delivered anything.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsRowText))]
    private SourceKind? lastSourceKind;

    private string ViaText()
    {
        var loc = LocalizationService.Instance;
        if (LastSourceKind is not { } source)
            return loc["Settings.Via.None"];

        var key = (source, ProviderRegistry.BaseProviderId(RealProviderId)) switch
        {
            (SourceKind.WebSession, _) => "Settings.Via.WebSession",
            (SourceKind.LocalLogin, "copilot") => "Settings.Via.GitHubCli",
            (SourceKind.LocalFile, "codex") => "Settings.Via.CodexFiles",
            (SourceKind.LocalFile, "claude") => "Settings.Via.ClaudeFiles",
            _ => null,
        };
        var via = key is null ? StatusTextMap.SourceBadge(source) : loc[key];

        // A signed-in browser session the numbers do NOT come from: a local source delivers, and the
        // row says the web sign-in exists too, so both sign-ins are visible and which one delivers.
        return _webSessionSignedIn && source != SourceKind.WebSession
            ? TextCompose.Pair(via, loc["Settings.Via.WebAlsoSignedIn"])
            : via;
    }

    // Whether this account's own browser session is signed in, as far as the latest answers say:
    // a provider that knows reports it on its snapshot, a web read that delivered proves it, a
    // finished sign-in window sets it, a sign-out clears it.
    private bool _webSessionSignedIn;

    private void SetWebSessionSignedIn(bool signedIn)
    {
        if (_webSessionSignedIn == signedIn)
            return;
        _webSessionSignedIn = signedIn;
        OnPropertyChanged(nameof(SettingsRowText));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceDiagnosticText))]
    [NotifyPropertyChangedFor(nameof(NameTooltipText))]
    private string sourceBadgeText = "";

    /// <summary>Whether the latest answer came from any source at all; a tile with nothing to show yet
    /// has none, and its source line would only read "not connected" beside the call to action.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameTooltipText))]
    private bool hasSource;

    /// <summary>A plain, stable word naming why this tile's primary read route was skipped instead of
    /// answering (see <see cref="Models.ProviderSnapshot.SkipReasonWord"/>) - null once it did answer,
    /// and always null for a provider with only one route. Never a token, never a path.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceDiagnosticText))]
    private string? skipReasonWord;

    /// <summary>The About window's one-line diagnostic for this tile: which source last answered, and
    /// - only when the primary route was skipped instead - the plain reason word behind it.</summary>
    public string SourceDiagnosticText => SkipReasonWord is { Length: > 0 } reason
        ? LocalizationService.Instance.Format("About.ProviderSourceSkipped", DisplayName, SourceBadgeText, reason)
        : LocalizationService.Instance.Format("About.ProviderSource", DisplayName, SourceBadgeText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOk))]
    [NotifyPropertyChangedFor(nameof(IsStale))]
    [NotifyPropertyChangedFor(nameof(HasNumbers))]
    [NotifyPropertyChangedFor(nameof(ShowRows))]
    [NotifyPropertyChangedFor(nameof(ShowPlanChangeNotice))]
    [NotifyPropertyChangedFor(nameof(ShowReadChangeNotice))]
    [NotifyPropertyChangedFor(nameof(ShowReadChangeInstall))]
    [NotifyPropertyChangedFor(nameof(ShowApiCredit))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleExpiredNotice))]
    [NotifyPropertyChangedFor(nameof(ShowApiGrant))]
    [NotifyPropertyChangedFor(nameof(ShowDiagram))]
    [NotifyPropertyChangedFor(nameof(ShowChartBox))]
    [NotifyPropertyChangedFor(nameof(ShowChartHint))]
    [NotifyPropertyChangedFor(nameof(ShowPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowStaleNotice))]
    [NotifyPropertyChangedFor(nameof(ShowCodexSignInLink))]
    [NotifyPropertyChangedFor(nameof(DimLastValues))]
    [NotifyPropertyChangedFor(nameof(DimAsOld))]
    [NotifyPropertyChangedFor(nameof(ShowMiniRows))]
    [NotifyPropertyChangedFor(nameof(ShowMiniHeadline))]
    [NotifyPropertyChangedFor(nameof(ShowLastUpdated))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderSignIn))]
    private ProviderStatus status = ProviderStatus.NoLocalData;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowSignOut))]
    [NotifyPropertyChangedFor(nameof(ShowCodexSignInLink))]
    private SignInState signInState = SignInState.Unknown;

    /// <summary>What kind of failure the tile's current snapshot is, <see cref="Models.FailureKind.Other"/>
    /// for anything that is not a failed read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowStatusLink))]
    [NotifyPropertyChangedFor(nameof(ShowFailureLink))]
    [NotifyPropertyChangedFor(nameof(ShowFailureNotice))]
    private FailureKind failureKind;

    /// <summary>True while a fetch the user started (tile menu, F5, tray, title bar menu) runs for this
    /// tile, for at least a short minimum so it can be seen; automatic fetches never set it. Drives the
    /// small turning icon next to the name.</summary>
    [ObservableProperty]
    private bool showRefreshSpinner;

    /// <summary>True while a failed fetch is on the tile but the last good rows and chart are still
    /// shown (dimmed), with <see cref="FailureNoticeText"/> as one muted line above them. The next Ok or
    /// Stale snapshot clears it, and so does any other status.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFailureNotice))]
    [NotifyPropertyChangedFor(nameof(ShowFailureLink))]
    [NotifyPropertyChangedFor(nameof(DimLastValues))]
    [NotifyPropertyChangedFor(nameof(ShowStaleNotice))]
    [NotifyPropertyChangedFor(nameof(ShowCodexSignInLink))]
    private bool isShowingLastValues;

    // Rows kept from a failed read are old numbers: the forecast leaves with them and comes back with
    // the next good read.
    partial void OnIsShowingLastValuesChanged(bool value) => RefreshForecastsFromLastSeries();

    /// <summary>The failed read's headline and reason as one line, shown while <see cref="IsShowingLastValues"/>.</summary>
    [ObservableProperty]
    private string failureNoticeText = "";

    /// <summary>True while the window shows one offline line for the whole list (set by MainViewModel
    /// from <see cref="Services.NetworkStatus"/>): a network failure over kept values then adds no
    /// notice line of its own - the age line and the dimmed values stay. A failure of another kind
    /// (the provider failing while online) is shown as before.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFailureNotice))]
    [NotifyPropertyChangedFor(nameof(ShowFailureLink))]
    private bool suppressNetworkNotice;

    public bool ShowFailureNotice => IsShowingLastValues && !IsMini && !(SuppressNetworkNotice && FailureKind == FailureKind.Network);

    /// <summary>Whether the last read that landed saw the provider's answer change shape (see
    /// <see cref="ProviderSnapshot.ReadChanged"/>). Kept across a held-over answer, which parsed nothing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReadChangeNotice))]
    [NotifyPropertyChangedFor(nameof(ShowReadChangeInstall))]
    private bool readChanged;

    partial void OnReadChangedChanged(bool value)
    {
        OnPropertyChanged(nameof(HasDiagnostics));
        OnPropertyChanged(nameof(NameTooltipText));
        if (!HasDiagnostics)
            DetailsExpanded = false;
        ToggleDetailsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The small line under the windows saying the values may be incomplete; Full and Compact
    /// only, and only while numbers are on show.</summary>
    public bool ShowReadChangeNotice => ReadChanged && ShowRows;

    /// <summary>The version of a newer release the app knows of (set by MainViewModel from the update
    /// notice), null while there is none: the read-change line then offers it as the fix.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReadChangeInstall))]
    [NotifyPropertyChangedFor(nameof(ReadChangeText))]
    private string? readChangeFixVersion;

    /// <summary>The read-change line: names the release that fixes it, else says a fix is in progress
    /// (also while the update check runs or when it could not reach the feed).</summary>
    public string ReadChangeText => ReadChangeFixVersion is { } version
        ? LocalizationService.Instance.Format("Tile.ReadChange.UpdateAvailable", version)
        : LocalizationService.Instance["Tile.ReadChange.Notice"];

    /// <summary>Whether the read-change line carries the "Install update" link.</summary>
    public bool ShowReadChangeInstall => ShowReadChangeNotice && ReadChangeFixVersion is not null;

    /// <summary>Raised by the read-change line's "Install update" link; the main window answers it by
    /// the same path as the update bar's button.</summary>
    public event EventHandler? InstallUpdateRequested;

    [RelayCommand]
    private void InstallUpdate() => InstallUpdateRequested?.Invoke(this, EventArgs.Empty);

    // The Claude Console balance last read for this account; null until one was read.
    private ClaudeApiCredit? _apiCredit;

    // True while the Console sign-in has expired (the session ended behind the profile the app holds).
    private bool _consoleSignInExpired;

    /// <summary>The Console sign-in is expired and no balance is current, so the tile and the Console row
    /// say so instead of staying silent. A balance that still arrives (through the Claude sign-in) wins.</summary>
    private bool ShowsExpiredCredit => _consoleSignInExpired && _apiCredit is null;

    /// <summary>The "API credits: $18.40" line, empty while there is no balance above zero; "Console sign-in
    /// expired" while the Console sign-in has expired and no balance is current.</summary>
    // A balance written as $0.00 (under half a cent) shows nothing, the same as none.
    public string ApiCreditText => ShowsExpiredCredit
        ? LocalizationService.Instance["Tile.ApiCredit.Expired"]
        : _apiCredit is { Amount: >= 0.005m } credit
        ? LocalizationService.Instance.Format(
            "Format.LabelValue", LocalizationService.Instance["Tile.ApiCredit.Label"],
            credit.FormatAmount(LocalizationService.Instance.DisplayCulture))
        : "";

    /// <summary>The balance with, when the console grants free credit, how much of it is free and how
    /// much was bought: the tooltip of the header amount and part of the name's tooltip.</summary>
    public string ApiCreditToolTip
    {
        get
        {
            if (ShowsExpiredCredit)
                return LocalizationService.Instance["Tile.ApiCredit.ExpiredHint"];

            var text = ApiCreditText;
            if (text.Length == 0 || _apiCredit is not { Grant: { } grant } credit)
                return text;

            var loc = LocalizationService.Instance;
            var free = Math.Min(grant.Remaining, credit.Amount);
            var bought = credit.Amount - free;
            return text
                + "\n" + loc.Format("Tile.ApiCredit.Free", credit.FormatMoney(free, loc.DisplayCulture))
                + "\n" + loc.Format("Tile.ApiCredit.Bought", credit.FormatMoney(bought, loc.DisplayCulture));
        }
    }

    /// <summary>The balance line under the bars: only while numbers are on show and a balance exists.</summary>
    public bool ShowApiCredit => ShowRows && !LocalOnly && ApiCreditText.Length > 0;

    /// <summary>"$18.40" after the plan in the header, drawn beside a wallet icon: the balance needs no
    /// row of its own; the tooltip says what the figure is. Shown only when it fits whole beside the name.</summary>
    public string HeaderCreditText => ShowApiCredit && !ShowsExpiredCredit && _apiCredit is { } credit
        ? credit.FormatAmount(LocalizationService.Instance.DisplayCulture)
        : "";

    /// <summary>The console's free credit grants as one bar row like a usage window: used of granted
    /// (0 to 100 or 200 dollars), what is left beside the label, the time until the earliest grant
    /// ends on the right and, from the readings of the last days, when the credit runs out. Null
    /// while the console lists no grant.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowApiGrant))]
    private UsageRowViewModel? apiGrantRow;

    public bool ShowApiGrant => ShowRows && !LocalOnly && ShowApiGrantRow && ApiGrantRow is not null;

    /// <summary>The window behind <see cref="ApiGrantRow"/>: used share in percent, the earliest end as its reset.</summary>
    private static UsageWindow GrantWindow(ClaudeCreditGrant grant) =>
        new("Tile.ApiGrant.Label", WindowKind.Other, grant.UsedFraction * 100, grant.NextExpiry, windowMinutes: null);

    /// <summary>Builds, moves or drops <see cref="ApiGrantRow"/> for the balance just set.</summary>
    private void SyncApiGrantRow()
    {
        if (_apiCredit is not { Grant: { } grant })
        {
            ApiGrantRow = null;
            return;
        }

        var now = DateTimeOffset.Now;
        if (ApiGrantRow is { } row)
        {
            row.Update(GrantWindow(grant), now, Density, thresholdPercent: null);
            row.RefreshOwnTexts();
        }
        else
        {
            row = new UsageRowViewModel(GrantWindow(grant), now, Density, thresholdPercent: null, providerId: RealProviderId, showPace: false);
            row.SetOwnTexts(ApiGrantLabelText, ApiGrantToolTip, "Window.ForecastEmpty", ApiGrantLeftText);
            ApiGrantRow = row;
        }

        RefreshApiGrantForecast();
    }

    /// <summary>"Free credit"; what is left (the bare amount, "$120.00") sits beside it where a usage row shows its
    /// token figure, so on a narrow tile it steps aside whole instead of trimming to a misleading
    /// "$12...". The bar's tooltip always names it.</summary>
    private string ApiGrantLabelText() => LocalizationService.Instance["Tile.ApiGrant.Label"];

    private string ApiGrantLeftText()
    {
        var loc = LocalizationService.Instance;
        return _apiCredit is { Grant: { } grant } credit
            ? credit.FormatMoney(grant.Remaining, loc.DisplayCulture)
            : "";
    }

    /// <summary>Used of granted, then what is left and when the earliest grant ends.</summary>
    private string ApiGrantToolTip()
    {
        if (_apiCredit is not { Grant: { } grant } credit)
            return "";

        var loc = LocalizationService.Instance;
        var used = loc.Format("Tile.ApiGrant.Value",
            credit.FormatMoney(grant.Used, loc.DisplayCulture), credit.FormatMoney(grant.Granted, loc.DisplayCulture));
        var left = credit.FormatMoney(grant.Remaining, loc.DisplayCulture);
        var rest = grant.NextExpiry is { } end
            ? loc.Format("Tip.Tile.ApiGrant", left, end.ToLocalTime().ToString("d", loc.DisplayCulture))
            : loc.Format("Tip.Tile.ApiGrant.NoExpiry", left);
        return used + Environment.NewLine + rest;
    }

    // The free credit's own readings of the last days, so a density switch or a new balance can
    // bring the forecast back without waiting for the next history read.
    private IReadOnlyList<HistoryChart.ChartPoint> _apiGrantPoints = [];
    private DateTimeOffset _apiGrantPointsAt;

    /// <summary>The free credit's used share over the last days (from its own history file): feeds
    /// the "runs out in about" forecast of <see cref="ApiGrantRow"/>.</summary>
    public void UpdateApiGrantHistory(IReadOnlyList<HistoryChart.ChartPoint> points, DateTimeOffset now)
    {
        _apiGrantPoints = points;
        _apiGrantPointsAt = now;
        RefreshApiGrantForecast();
    }

    private void RefreshApiGrantForecast()
    {
        if (ApiGrantRow is not { } row)
            return;

        if (Density != TileDensity.Full || _apiGrantPoints.Count == 0)
            row.ClearForecast();
        else
            row.UpdateForecast(_apiGrantPoints, _apiGrantPointsAt, ApiGrantForecastLookback);
    }

    /// <summary>How far back the free credit's forecast looks: it is read every half hour and used up over weeks.</summary>
    internal static readonly TimeSpan ApiGrantForecastLookback = TimeSpan.FromDays(7);

    // Which sign-in delivered _apiCredit; None while there is no balance.
    private ClaudeCreditRoute _apiCreditRoute;

    /// <summary>Whether this app holds a Claude Console sign-in of its own for the account (its own profile
    /// folder exists), set by the view model that owns the tile.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConsoleSessionExists))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleSignOut))]
    [NotifyPropertyChangedFor(nameof(ConsoleStatusText))]
    private bool hasConsoleSession;

    /// <summary>The settings always show the Claude Console row for a Claude account that reads the web.</summary>
    public bool ShowConsoleRow => RealProviderId == "claude" && !LocalOnly;

    /// <summary>A Console sign-in of the app's own exists: its profile folder, or the balance came through it.</summary>
    public bool ConsoleSessionExists => HasConsoleSession || _apiCreditRoute == ClaudeCreditRoute.Console;

    /// <summary>The Console row offers its sign-in while there is neither a Console session nor a balance.</summary>
    public bool ShowConsoleSignIn => ShowConsoleRow && ((!ConsoleSessionExists && _apiCredit is null) || ShowsExpiredCredit);

    /// <summary>The line under the bars that names the expired Console sign-in, with the sign-in one click
    /// away, while the tile shows its numbers.</summary>
    public bool ShowConsoleExpiredNotice => ShowRows && ShowConsoleRow && ShowsExpiredCredit;

    /// <summary>Asks for the Claude Console sign-in window of this account (the tile's own sign-in button).</summary>
    public event EventHandler? ConsoleSignInRequested;

    [RelayCommand]
    private void SignInConsole() => ConsoleSignInRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>The Console row offers its sign-out while the app holds a Console session.</summary>
    public bool ShowConsoleSignOut => ShowConsoleRow && ConsoleSessionExists;

    /// <summary>The Console row's state in words: signed in, signed in through the Claude sign-in, signed
    /// in without a balance read yet, or not signed in. The balance itself shows on the tile only.</summary>
    public string ConsoleStatusText
    {
        get
        {
            var loc = LocalizationService.Instance;
            if (ShowsExpiredCredit)
                return loc["Settings.ConsoleStatus.Expired"];
            if (_apiCredit is not null)
                return loc[_apiCreditRoute == ClaudeCreditRoute.ClaudeSignIn ? "Settings.ConsoleStatus.ViaClaude" : "Settings.ConsoleStatus.SignedIn"];

            return loc[ConsoleSessionExists ? "Settings.ConsoleStatus.NoBalance" : "Settings.ConsoleStatus.SignedOut"];
        }
    }

    /// <summary>Takes the balance read for this account (null = none) and the sign-in that delivered it
    /// (null = unchanged); the tile keeps showing it between reads.</summary>
    public void SetApiCredit(ClaudeApiCredit? credit, ClaudeCreditRoute? route = null)
    {
        var newRoute = credit is null ? ClaudeCreditRoute.None : route ?? _apiCreditRoute;
        if (Equals(_apiCredit, credit) && _apiCreditRoute == newRoute)
            return;

        _apiCredit = credit;
        _apiCreditRoute = newRoute;
        OnPropertyChanged(nameof(ApiCreditText));
        OnPropertyChanged(nameof(ApiCreditToolTip));
        OnPropertyChanged(nameof(ShowApiCredit));
        SyncApiGrantRow();
        OnPropertyChanged(nameof(ConsoleSessionExists));
        OnPropertyChanged(nameof(ShowConsoleSignIn));
        OnPropertyChanged(nameof(ShowConsoleSignOut));
        OnPropertyChanged(nameof(ConsoleStatusText));
        OnPropertyChanged(nameof(ShowConsoleExpiredNotice));
    }

    /// <summary>Takes whether the Console sign-in has expired: the Console row then says so and offers the
    /// sign-in again, and the credit line names it while no balance is current.</summary>
    public void SetConsoleSignInExpired(bool expired)
    {
        if (_consoleSignInExpired == expired)
            return;

        _consoleSignInExpired = expired;
        OnPropertyChanged(nameof(ApiCreditText));
        OnPropertyChanged(nameof(ApiCreditToolTip));
        OnPropertyChanged(nameof(ShowApiCredit));
        OnPropertyChanged(nameof(HeaderCreditText));
        OnPropertyChanged(nameof(ShowConsoleSignIn));
        OnPropertyChanged(nameof(ConsoleStatusText));
        OnPropertyChanged(nameof(ShowConsoleExpiredNotice));
    }

    /// <summary>The status page link under the failure line that sits above the last values.</summary>
    public bool ShowFailureLink => ShowFailureNotice && ShowStatusLink;

    /// <summary>Rows and chart dim for last values on their own only when the old look does not
    /// already dim the whole body.</summary>
    public bool DimLastValues => IsShowingLastValues && !DimAsOld;

    /// <summary>The whole body dims as old: the provider marked its values stale, or the last
    /// successful read is older than <see cref="OutdatedAfter"/>.</summary>
    public bool DimAsOld => IsStale || IsOutdated;

    /// <summary>How long this account waits between reads by the scheduler's own rule (<see
    /// cref="Services.RefreshScheduler.ResolveInterval"/>), kept current by MainViewModel; null until
    /// it is known.</summary>
    public TimeSpan? ReadInterval { get; set; }

    /// <summary>True once the last successful read (<see cref="LastFetchAt"/>) is older than <see
    /// cref="OutdatedAfter"/> for <see cref="ReadInterval"/>. A local source reads its files every
    /// time, so its old numbers still go by the provider's own stale rule instead. Re-evaluated by
    /// <see cref="TickCountdowns"/> and on every snapshot.</summary>
    public bool IsOutdated { get; private set; }

    /// <summary>How long the tile shows values without a fresh read before it dims them: one hour, or
    /// three missed reads for a long interval.</summary>
    public static TimeSpan OutdatedAfter(TimeSpan? readInterval)
    {
        var hour = TimeSpan.FromHours(1);
        return readInterval is { } interval && interval * 3 > hour ? interval * 3 : hour;
    }

    private void RefreshOutdatedState(DateTimeOffset now)
    {
        var outdated = LastFetchAt is { } at && now - at > OutdatedAfter(ReadInterval);
        if (outdated == IsOutdated)
            return;
        IsOutdated = outdated;
        OnPropertyChanged(nameof(IsOutdated));
        OnPropertyChanged(nameof(DimAsOld));
        OnPropertyChanged(nameof(DimLastValues));
    }

    /// <summary>The failed snapshot whose texts <see cref="FailureNoticeText"/> shows; null otherwise.</summary>
    private ProviderSnapshot? _keptFailure;

    [ObservableProperty]
    private string headlineText = "";

    [ObservableProperty]
    private string reasonText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAction))]
    private string? actionLabelText;

    /// <summary>The unresolved action key behind <see cref="ActionLabelText"/>, kept so <see
    /// cref="RunPlaceholderAction"/> can tell a retry apart from a sign-in.</summary>
    private string? _actionKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMini))]
    [NotifyPropertyChangedFor(nameof(ShowHeader))]
    [NotifyPropertyChangedFor(nameof(ShowRows))]
    [NotifyPropertyChangedFor(nameof(ShowPlanChangeNotice))]
    [NotifyPropertyChangedFor(nameof(ShowReadChangeNotice))]
    [NotifyPropertyChangedFor(nameof(ShowReadChangeInstall))]
    [NotifyPropertyChangedFor(nameof(ShowApiCredit))]
    [NotifyPropertyChangedFor(nameof(ShowApiGrant))]
    [NotifyPropertyChangedFor(nameof(ShowConsoleExpiredNotice))]
    [NotifyPropertyChangedFor(nameof(ShowDiagram))]
    [NotifyPropertyChangedFor(nameof(ShowChartBox))]
    [NotifyPropertyChangedFor(nameof(ShowChartHint))]
    [NotifyPropertyChangedFor(nameof(ShowPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowStaleNotice))]
    [NotifyPropertyChangedFor(nameof(ShowFailureNotice))]
    [NotifyPropertyChangedFor(nameof(ShowCodexSignInLink))]
    [NotifyPropertyChangedFor(nameof(ShowFailureLink))]
    [NotifyPropertyChangedFor(nameof(ShowChartMenuItem))]
    [NotifyPropertyChangedFor(nameof(ShowMiniRows))]
    [NotifyPropertyChangedFor(nameof(ShowMiniHeadline))]
    [NotifyPropertyChangedFor(nameof(ShowLastUpdated))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderSignIn))]
    [NotifyPropertyChangedFor(nameof(ShowActiveMarker))]
    private TileDensity density = TileDensity.Full;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleVisibilityActionText))]
    private bool isHidden;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDiagram))]
    [NotifyPropertyChangedFor(nameof(ShowChartBox))]
    [NotifyPropertyChangedFor(nameof(ShowChartHint))]
    [NotifyPropertyChangedFor(nameof(ChartShown))]
    [NotifyPropertyChangedFor(nameof(ChartMenuHeader))]
    private bool chartHidden;

    /// <summary>True when the "agent is waiting" mark is switched off for this tile alone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AttentionEnabled))]
    private bool attentionDisabled;

    /// <summary>The inverse of <see cref="AttentionDisabled"/>, so the settings check box reads
    /// "mark".</summary>
    public bool AttentionEnabled
    {
        get => !AttentionDisabled;
        set => AttentionDisabled = !value;
    }

    /// <summary>Whether this provider can report a waiting agent at all (see <see
    /// cref="Providers.Parsing.AttentionDetector.CanDetect"/>); the settings list only the ones that
    /// can.</summary>
    public bool SupportsAttention => Providers.Parsing.AttentionDetector.CanDetect(RealProviderId);

    public event EventHandler<bool>? AttentionDisabledChanged;

    partial void OnAttentionDisabledChanged(bool value)
    {
        AttentionDisabledChanged?.Invoke(this, value);
        IsWaitingForUser = ComputeWaiting(_lastSnapshot);
    }

    /// <summary>Whether this tile gets the early notice before its weekly reset (see
    /// <see cref="ProviderSettings.UnusedEarlyEnabled"/>).</summary>
    [ObservableProperty]
    private bool unusedEarlyEnabled = true;

    /// <summary>How many days before the weekly reset that notice may come, 1 to 6.</summary>
    [ObservableProperty]
    private int unusedEarlyDays = SettingsRanges.DefaultUnusedEarlyDays;

    public event EventHandler<bool>? UnusedEarlyEnabledChanged;

    public event EventHandler<int>? UnusedEarlyDaysChanged;

    partial void OnUnusedEarlyEnabledChanged(bool value) => UnusedEarlyEnabledChanged?.Invoke(this, value);

    partial void OnUnusedEarlyDaysChanged(int value)
    {
        var clamped = SettingsRanges.ClampUnusedEarlyDays(value);
        if (clamped != value)
        {
            UnusedEarlyDays = clamped;
            return;
        }

        Choice.Select(UnusedEarlyDaysChoices, clamped);
        OnPropertyChanged(nameof(SelectedUnusedEarlyDaysChoice));
        UnusedEarlyDaysChanged?.Invoke(this, clamped);
    }

    /// <summary>Whether this tile sends a notice once its agent has waited two minutes for the user (see
    /// <see cref="ProviderSettings.NotifyWaitingEnabled"/>).</summary>
    [ObservableProperty]
    private bool notifyWaitingEnabled;

    public event EventHandler<bool>? NotifyWaitingEnabledChanged;

    partial void OnNotifyWaitingEnabledChanged(bool value) => NotifyWaitingEnabledChanged?.Invoke(this, value);

    /// <summary>Whether this provider has a local token index to compare an hour against (see
    /// <see cref="Stats.ProviderCoverage.HasLocalTokenData"/>); the settings list only the ones that do.</summary>
    public bool SupportsUnusualUsage => Stats.ProviderCoverage.HasLocalTokenData(RealProviderId);

    /// <summary>Whether this tile sends a notice for an unusually high hour (see
    /// <see cref="ProviderSettings.NotifyUnusualUsage"/>).</summary>
    [ObservableProperty]
    private bool notifyUnusualUsage;

    public event EventHandler<bool>? NotifyUnusualUsageChanged;

    partial void OnNotifyUnusualUsageChanged(bool value) => NotifyUnusualUsageChanged?.Invoke(this, value);

    /// <summary>The start of the wait the notice may be about: the snapshot's own WaitingSince while an
    /// agent waits and that wait is not the one the user already dismissed, else null. Unlike
    /// <see cref="IsWaitingForUser"/> it ignores <see cref="AttentionDisabled"/>, so the notice works
    /// without the mark.</summary>
    public DateTimeOffset? ActiveWaitSince =>
        _lastSnapshot is { IsWaitingForUser: true, WaitingSince: { } since } && since != _dismissedWaitingAt ? since : null;

    /// <summary>The days picker of the early notice: one row per day from 1 to 6.</summary>
    public ObservableCollection<Choice<int>> UnusedEarlyDaysChoices { get; } = [];

    public Choice<int>? SelectedUnusedEarlyDaysChoice
    {
        get => UnusedEarlyDaysChoices.FirstOrDefault(c => c.IsSelected);
        set
        {
            if (value is not null)
                UnusedEarlyDays = value.Value;
        }
    }

    /// <summary>Whether this tile shows a weekly row, the only window the unused-quota notices watch.</summary>
    public bool HasWeeklyWindow => Rows.Any(row => row.Kind == WindowKind.Weekly);

    private static string UnusedEarlyDaysLabel(int days) => days == 1
        ? LocalizationService.Instance["Settings.UnusedEarlyDays.One"]
        : LocalizationService.Instance.Format("Settings.UnusedEarlyDays.Many", days);

    /// <summary>Builds the day rows once and afterwards only rewrites their labels (a language switch).</summary>
    private void EnsureUnusedEarlyChoices()
    {
        if (UnusedEarlyDaysChoices.Count == 0)
        {
            for (var days = SettingsRanges.MinUnusedEarlyDays; days <= SettingsRanges.MaxUnusedEarlyDays; days++)
                UnusedEarlyDaysChoices.Add(Choice.WithFixedLabel(UnusedEarlyDaysLabel(days), days));
            Choice.Select(UnusedEarlyDaysChoices, UnusedEarlyDays);
            return;
        }

        foreach (var choice in UnusedEarlyDaysChoices)
            choice.Label = UnusedEarlyDaysLabel(choice.Value);
    }

    /// <summary>The inverse of <see cref="ChartHidden"/>, so the settings check box reads "show".</summary>
    public bool ChartShown
    {
        get => !ChartHidden;
        set => ChartHidden = !value;
    }

    /// <summary>The tile menu's chart entry: "Hide chart" while the chart shows, "Show chart" once hidden.</summary>
    public string ChartMenuHeader => LocalizationService.Instance[ChartHidden ? "Tile.Menu.ShowChart" : "Tile.Menu.HideChart"];

    /// <summary>The chart entry only makes sense where a chart can show at all: Full density.</summary>
    public bool ShowChartMenuItem => Density == TileDensity.Full;

    /// <summary>The tile menu's chart entry flips the same switch the settings check box does, so the
    /// choice persists through <see cref="ChartHiddenChanged"/> and the check box follows.</summary>
    [RelayCommand]
    private void ToggleChart() => ChartShown = ChartHidden;

    /// <summary>Raised when the chart of this tile is switched on or off, so MainViewModel can
    /// persist the choice (same split as <see cref="ShowFiveHourChanged"/>).</summary>
    public event EventHandler<bool>? ChartHiddenChanged;

    partial void OnChartHiddenChanged(bool value) => ChartHiddenChanged?.Invoke(this, value);

    /// <summary>The density this tile keeps whatever the window-wide density says: "" (follows the
    /// window), "Full" or "Mini". MainWindow measures and shows the tile at the pin when one is
    /// set (<see cref="ITileRow.DensityPin"/>); the global density setting is never touched.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDensityPinNone))]
    [NotifyPropertyChangedFor(nameof(IsDensityPinFull))]
    [NotifyPropertyChangedFor(nameof(IsDensityPinMini))]
    private string densityPin = "";

    /// <summary>Which entry of the tile menu's density submenu carries the check mark.</summary>
    public bool IsDensityPinNone => DensityPin.Length == 0;

    public bool IsDensityPinFull => DensityPin == nameof(TileDensity.Full);

    public bool IsDensityPinMini => DensityPin == nameof(TileDensity.Mini);

    /// <summary>The tile menu's density entries: the parameter is "" (like all tiles), "Full" or
    /// "Mini"; anything else counts as "".</summary>
    [RelayCommand]
    private void SetDensityPin(string? pin) => DensityPin = ProviderSettings.NormalizeDensityPin(pin);

    /// <summary>Raised when the pin of this tile changed, so MainViewModel can persist it and ask the
    /// window to measure again (same split as <see cref="ChartHiddenChanged"/>).</summary>
    public event EventHandler<string>? DensityPinChanged;

    partial void OnDensityPinChanged(string value) => DensityPinChanged?.Invoke(this, value);

    [ObservableProperty]
    private bool showFiveHour = true;

    [ObservableProperty]
    private bool showWeekly = true;

    /// <summary>The index slices the visible rows show (see <see cref="UsageRowViewModel.TokenKeyFor"/>),
    /// each once, in row order - what <see cref="ViewModels.MainViewModel"/> asks the index for: <see
    /// cref="Stats.StatsStore.SumTokensSince"/>, or <see cref="Stats.StatsStore.SumTokensByModelSince"/>
    /// while this tile colors its bars by token share.</summary>
    internal IReadOnlyList<WindowTokenKey> WindowTokenKeys => _windowTokenKeys;

    // Rebuilt whenever the rows' slices are assigned (ApplyRows): the one-second tick reads it, so it
    // is not recomputed per call.
    private IReadOnlyList<WindowTokenKey> _windowTokenKeys = [];

    /// <summary>The slices of <see cref="WindowTokenKeys"/> whose rows may show a cost (see <see
    /// cref="UsageRowViewModel.CostEligible"/>).</summary>
    internal IReadOnlyList<WindowTokenKey> WindowCostKeys => _windowCostKeys;

    private IReadOnlyList<WindowTokenKey> _windowCostKeys = [];

    // The cost texts of those slices, kept like _windowTokens so a window hidden and shown again
    // brings its figure back at once.
    private readonly Dictionary<WindowTokenKey, string> _windowCosts = new();

    /// <summary>Hands a slice's cost text ("~3,10 $", empty when nothing is priced) to the rows showing it.</summary>
    internal void SetWindowCost(WindowTokenKey key, string text)
    {
        if (text.Length > 0)
            _windowCosts[key] = text;
        else
            _windowCosts.Remove(key);
        PushWindowTokensToRows();
    }

    /// <summary>Drops every cost text: the tile cost switch went off.</summary>
    internal void ClearWindowCosts()
    {
        if (_windowCosts.Count == 0)
            return;
        _windowCosts.Clear();
        PushWindowTokensToRows();
    }

    // The answers to those queries, per slice: set from outside, never computed here (same split as
    // IsFetching). Kept for every window of the last snapshot, so a window hidden and shown again
    // brings its figure back at once.
    private readonly Dictionary<WindowTokenKey, long> _windowTokens = new();

    private bool _showPaceMarker = true;

    /// <summary>The global time marker switch (see <see cref="AppSettings.ShowPaceMarker"/>), handed to
    /// every row this tile builds.</summary>
    internal bool ShowPaceMarker
    {
        get => _showPaceMarker;
        set => ApplyShowPaceMarker(value);
    }

    private bool _showPaceBelowHint = true;

    /// <summary>The global below-the-time sentence switch (see <see cref="AppSettings.ShowPaceBelowHint"/>),
    /// handed to every row this tile builds.</summary>
    internal bool ShowPaceBelowHint
    {
        get => _showPaceBelowHint;
        set => ApplyShowPaceBelowHint(value);
    }

    /// <summary>Adds or drops the below-the-time tooltip sentence on every row at once, without a fetch.</summary>
    internal void ApplyShowPaceBelowHint(bool show)
    {
        _showPaceBelowHint = show;
        foreach (var row in Rows)
            row.SetShowPaceBelowHint(show);
    }

    /// <summary>Shows or hides the time marker on every row at once, without a fetch.</summary>
    internal void ApplyShowPaceMarker(bool show)
    {
        _showPaceMarker = show;
        var now = DateTimeOffset.Now;
        foreach (var row in Rows)
            row.SetShowPace(show, now);
    }

    /// <summary>Hands a row slice's answer to every row showing that slice.</summary>
    internal void SetWindowTokens(WindowTokenKey key, long? tokens)
    {
        if (tokens is { } value)
            _windowTokens[key] = value;
        else
            _windowTokens.Remove(key);
        PushWindowTokensToRows();
    }

    /// <summary>Hands a slice's answer to every row showing it in one push: the token figure and, when
    /// the query also produced them, the per model and agent rows. Shares left null keep what the
    /// tile already holds.</summary>
    internal void SetWindowAnswer(WindowTokenKey key, long tokens, IReadOnlyList<WindowShareRow>? shares)
    {
        _windowTokens[key] = tokens;
        if (shares is not null)
            _windowShares[key] = shares;
        PushWindowTokensToRows();
    }

    private void PushWindowTokensToRows()
    {
        var loc = LocalizationService.Instance;
        var modelOrder = BarColorMode == BarColorModes.Model ? ModelRankingOfWidestSlice() : null;
        foreach (var row in Rows)
        {
            row.WindowTokens = row.TokenKey is { } key && _windowTokens.TryGetValue(key, out var tokens) ? tokens : null;
            row.WindowCost = row.CostEligible && _windowCosts.TryGetValue(row.TokenKey!.Value, out var cost) ? cost : "";
            row.SetBarSegments(row.TokenKey is { } shareKey && _windowShares.TryGetValue(shareKey, out var shares)
                ? WindowShares.Build(BarColorMode, RealProviderId, shares, loc["Stats.Agent.Main"], loc["Stats.SubagentShare"], modelOrder)
                : []);
        }
    }

    /// <summary>The models ranked over this tile's widest window slice (the weekly one when it has one),
    /// so every bar of the tile colors a model the same. A slice that counts one model only (a model
    /// window) never decides it. Null while no slice has its rows yet.</summary>
    private IReadOnlyList<string>? ModelRankingOfWidestSlice()
    {
        WindowTokenKey? widest = null;
        var widestIsWeekly = false;
        foreach (var row in Rows)
        {
            if (row.TokenKey is not { ModelContains: null } key || !_windowShares.ContainsKey(key))
                continue;
            var weekly = row.Kind == WindowKind.Weekly;
            if (widest is null || (weekly && !widestIsWeekly) || (weekly == widestIsWeekly && key.Start < widest.Value.Start))
            {
                widest = key;
                widestIsWeekly = weekly;
            }
        }

        return widest is { } chosen ? WindowShares.RankModels(_windowShares[chosen]) : null;
    }

    // The per model and agent token rows of each slice, asked for only while this tile colors its bars
    // by them (see BarColorMode). Kept for every window of the last snapshot like _windowTokens.
    private readonly Dictionary<WindowTokenKey, IReadOnlyList<WindowShareRow>> _windowShares = new();

    /// <summary>Hands a row slice's per model and agent rows to every row showing that slice.</summary>
    internal void SetWindowShares(WindowTokenKey key, IReadOnlyList<WindowShareRow>? rows)
    {
        if (rows is not null)
            _windowShares[key] = rows;
        else
            _windowShares.Remove(key);
        PushWindowTokensToRows();
    }

    /// <summary>True when this tile asks the index for the token shares of its windows: its bar color
    /// is a share mode.</summary>
    internal bool WantsWindowShares => BarColorMode != BarColorModes.Level;

    private string _barColorMode = BarColorModes.Level;

    /// <summary>The modes the settings picker offers for this tile, in the current language.</summary>
    public ObservableCollection<Choice<string>> BarColorChoices { get; } = [];

    /// <summary>Whether this tile's provider offers anything beyond the level colors at all.</summary>
    public bool SupportsBarColor => BarColorModes.OfferedFor(RealProviderId).Count > 1;

    public Choice<string>? SelectedBarColorChoice
    {
        get
        {
            EnsureBarColorChoices();
            return BarColorChoices.FirstOrDefault(c => c.IsSelected);
        }
        set
        {
            if (value is not null)
                BarColorMode = value.Value;
        }
    }

    /// <summary>How this tile's bars are colored (see <see cref="ProviderSettings.BarColorMode"/>):
    /// Level, or a split of the filled part by token share. A mode this provider does not offer counts
    /// as Level.</summary>
    public string BarColorMode
    {
        get => _barColorMode;
        set
        {
            var normalized = BarColorModes.Normalize(value, RealProviderId);
            EnsureBarColorChoices();
            Choice.Select(BarColorChoices, normalized);
            OnPropertyChanged(nameof(SelectedBarColorChoice));
            if (normalized == _barColorMode)
                return;
            _barColorMode = normalized;
            OnPropertyChanged();
            PushWindowTokensToRows();
            BarColorModeChanged?.Invoke(this, normalized);
        }
    }

    /// <summary>Raised when the bar color mode changed, so MainViewModel can persist it and ask the
    /// index for the shares.</summary>
    public event EventHandler<string>? BarColorModeChanged;

    private static string BarColorLabelKey(string mode) => mode switch
    {
        BarColorModes.Agent => "Stats.ColorBy.Agent",
        BarColorModes.Model => "Stats.ColorBy.Model",
        _ => "Settings.BarColor.Level",
    };

    private void EnsureBarColorChoices()
    {
        var offered = BarColorModes.OfferedFor(RealProviderId);
        if (BarColorChoices.Count != offered.Count)
        {
            BarColorChoices.Clear();
            foreach (var mode in offered)
                BarColorChoices.Add(new Choice<string>(BarColorLabelKey(mode), mode));
            Choice.Select(BarColorChoices, _barColorMode);
        }
    }

    /// <summary>True once the newest record in this tile's own session file reads as "waiting for
    /// the user" (see <see cref="Models.ProviderSnapshot.IsWaitingForUser"/>) AND the "mark a waiting
    /// tile" setting is on - set in <see cref="Apply"/> from both together, never from the snapshot
    /// alone, so a switched-off setting always reads false whatever the snapshot says.</summary>
    [ObservableProperty]
    private bool isWaitingForUser;

    /// <summary>Whether the eye popup's own reorder arrows are enabled for this tile - both true
    /// until MainViewModel narrows them once it knows this tile's actual position among <see
    /// cref="ViewModels.MainViewModel.Tiles"/>. Kept here rather than computed from a bound index in
    /// XAML because a plain view-model bool is trivial to unit test and never depends on which
    /// container WPF happens to generate for the eye popup's ItemsControl.</summary>
    [ObservableProperty]
    private bool canMoveUp = true;

    [ObservableProperty]
    private bool canMoveDown = true;

    /// <summary>Raised when the user flips one of the two window-visibility check boxes in the
    /// Settings window's Providers card - MainViewModel owns <see cref="Models.AppSettings"/>, so the
    /// actual persistence happens there (same split as <see cref="HideRequested"/>); this tile
    /// re-filters its own <see cref="Rows"/> immediately either way (see <see cref="OnShowFiveHourChanged"/>),
    /// so the checkbox never waits on a round trip through settings before the tile visibly reacts.</summary>
    public event EventHandler<bool>? ShowFiveHourChanged;

    public event EventHandler<bool>? ShowWeeklyChanged;

    partial void OnShowFiveHourChanged(bool value)
    {
        ShowFiveHourChanged?.Invoke(this, value);
        ReapplyRowsFromLastSnapshot();
        ReapplyHistoryFromLastRead();
    }

    partial void OnShowWeeklyChanged(bool value)
    {
        ShowWeeklyChanged?.Invoke(this, value);
        ReapplyRowsFromLastSnapshot();
        ReapplyHistoryFromLastRead();
    }

    /// <summary>"Claude: Show this provider"/"Claude: Hide this provider" for the two provider-toggle
    /// buttons (Settings window's display card, the title bar's eye popup), so the text names the
    /// action and shows which way the show/hide toggle flips next, not just the bare provider name.</summary>
    public string ToggleVisibilityActionText =>
        LocalizationService.Instance.Format("Format.LabelValue", HeaderDisplayName, LocalizationService.Instance[IsHidden ? "Tile.Show" : "Tile.Hide"]);

    /// <summary>Timestamp of the last snapshot that actually carried data, regardless of status - a
    /// Stale snapshot still has a last-known timestamp. Feeds the Settings window's "last
    /// updated" line per provider, and (via <see cref="LastUpdatedText"/>) the same line on the
    /// tile itself.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastUpdatedText))]
    [NotifyPropertyChangedFor(nameof(LastUpdatedToolTip))]
    [NotifyPropertyChangedFor(nameof(LastSuccessAgeText))]
    [NotifyPropertyChangedFor(nameof(ShowLastUpdated))]
    private DateTimeOffset? lastSuccessAt;

    /// <summary>The bare "vor ..." age the Settings window lists per provider. A property of its own
    /// (not a converter on <see cref="LastSuccessAt"/>) so <see cref="TickCountdowns"/> and a language
    /// switch can re-raise it and the age keeps moving.</summary>
    public string LastSuccessAgeText => AgeText.Describe(LastSuccessAt);

    /// <summary>"Claude: 3 min ago" - the line the Settings window lists per provider.</summary>
    public string LastSuccessLine => LocalizationService.Instance.Format("Format.LabelValue", HeaderDisplayName, LastSuccessAgeText);

    /// <summary>When the last snapshot that carried data was fetched (set alongside <see
    /// cref="LastSuccessAt"/>): the header age counts from here, so it reads as how fresh the
    /// reading attempt is, not how old the provider's own data point is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastUpdatedText))]
    [NotifyPropertyChangedFor(nameof(LastUpdatedToolTip))]
    [NotifyPropertyChangedFor(nameof(ShowLastUpdated))]
    private DateTimeOffset? lastFetchAt;

    /// <summary>The tile's own "last updated" caption, in the same wording the Settings window
    /// already uses for the same value. It counts from the last fetch; when the data point itself is
    /// older than that (see <see cref="LastUpdatedToolTip"/>) the caption stays ordinary. Re-evaluated
    /// once a second by <see cref="TickCountdowns"/>, not only when a fetch actually lands, so it
    /// never freezes on a stale-looking age.</summary>
    public string LastUpdatedText => (LastFetchAt ?? LastSuccessAt) is { } at
        ? CountdownFormatter.FormatAge(at, DateTimeOffset.Now)
        : LocalizationService.Instance["Settings.NeverUpdated"];

    /// <summary>Names the age of the underlying data once it is older than the poll cadence
    /// (<see cref="Apply"/>'s <c>refreshInterval</c>): a Codex reading comes off the newest
    /// rate-limit event in a session file, which can sit unchanged between events. Empty otherwise,
    /// which the tile's tooltip trigger turns into no tooltip at all.</summary>
    public string LastUpdatedToolTip => LastSuccessAt is { } at
        && _lastRefreshInterval is { } interval && DateTimeOffset.Now - at > interval
            ? LocalizationService.Instance.Format("Tile.SnapshotAge", CountdownFormatter.FormatElapsed(DateTimeOffset.Now - at))
            : "";

    /// <summary>Whether the age line shows at all - once there has ever been a real timestamp, and
    /// never in Mini (which has no room for it). Kept visible through a failed fetch, deliberately:
    /// the age of the last GOOD number matters most exactly when the current one cannot be trusted,
    /// so this does not live inside the Ok-only content block that a failure hides along with the
    /// bars.</summary>
    public bool ShowLastUpdated => LastSuccessAt is not null && !IsMini && IsUpdateOverdue(DateTimeOffset.Now);

    /// <summary>The age line is a warning, not a clock: it only shows once the last fetch is older than the
    /// poll cadence (at least two minutes) plus a margin, so a read that is merely due and running never makes
    /// it flash up for a few seconds.</summary>
    internal static readonly TimeSpan MinimumOverdueAge = TimeSpan.FromMinutes(2);

    internal static readonly TimeSpan OverdueMargin = TimeSpan.FromSeconds(10);

    private DateTimeOffset? _ageLineHeldUntil;

    /// <summary>Keeps the age line quiet until <paramref name="until"/> or the next reading, whichever comes
    /// first: the widget just turned visible and its catch-up read is about to run.</summary>
    internal void HoldAgeLine(DateTimeOffset until) => _ageLineHeldUntil = until;

    internal bool IsUpdateOverdue(DateTimeOffset now)
    {
        if ((LastFetchAt ?? LastSuccessAt) is not { } at)
            return false;
        if (_ageLineHeldUntil is { } heldUntil && now < heldUntil)
            return false;

        var cadence = _lastRefreshInterval is { } interval && interval > MinimumOverdueAge ? interval : MinimumOverdueAge;
        return now - at >= cadence + OverdueMargin;
    }

    /// <summary>Timestamp of construction, then of every snapshot whose status is <see
    /// cref="ProviderStatus.Ok"/> or <see cref="ProviderStatus.Stale"/> - either one means the
    /// provider is still answering, even if the answer itself is old. Feeds <see cref="IsSilent"/>:
    /// a provider that has neither succeeded nor even started trying in a full day, not merely one
    /// between two normal fetches.</summary>
    public DateTimeOffset? LastSuccessOrStart { get; private set; } = DateTimeOffset.Now;

    /// <summary>True once <see cref="LastSuccessOrStart"/> is at least 24h in the past. Re-evaluated
    /// once a second by <see cref="TickCountdowns"/>, not only when a snapshot lands - nothing landing
    /// at all is exactly the condition this detects, so waiting for the next snapshot would mean it
    /// never appears on its own.</summary>
    public bool IsSilent { get; private set; }

    /// <summary>The tile's own one extra line while <see cref="IsSilent"/> - empty otherwise. Added
    /// to whatever placeholder the current status already shows, not a status of its own.</summary>
    public string SilentReasonText { get; private set; } = "";

    public ObservableCollection<UsageRowViewModel> Rows { get; } = [];

    /// <summary>Where this provider looked and what it found, in the user's language - the answer to
    /// "I see no data and nothing tells me why". Empty whenever there is nothing to explain.</summary>
    public ObservableCollection<string> Diagnostics { get; } = [];

    /// <summary>Whether the tile has details to open: diagnostic lines, or a changed provider answer
    /// whose log the details panel links to.</summary>
    public bool HasDiagnostics => Diagnostics.Count > 0 || ReadChanged;

    /// <summary>Whether there are diagnostic lines to list (the details panel can open for the log link alone).</summary>
    public bool HasDiagnosticLines => Diagnostics.Count > 0;

    public string DiagnosticsText => string.Join(Environment.NewLine, Diagnostics);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailsMenuHeader))]
    private bool detailsExpanded;

    /// <summary>The context menu's details toggle only does anything once <see cref="HasDiagnostics"/>
    /// is true (see its <c>Visibility</c> binding in ProviderTile.xaml), so its header only ever needs
    /// to say which way THIS click will flip the panel: "Show details" while collapsed, "Hide details"
    /// once <see cref="DetailsExpanded"/> is true.</summary>
    public string DetailsMenuHeader => LocalizationService.Instance[DetailsExpanded ? "Tile.Menu.HideDetails" : "Tile.Menu.Details"];

    /// <summary>True from the instant this provider's own fetch starts until shortly after its
    /// snapshot lands - MainViewModel owns the exact timing (including the minimum visible duration,
    /// so a fetch finishing in a handful of milliseconds does not just flicker); this is only ever
    /// set from outside, never computed here.</summary>
    [ObservableProperty]
    private bool isFetching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartSummaryText))]
    [NotifyPropertyChangedFor(nameof(HasChartData))]
    [NotifyPropertyChangedFor(nameof(ShowChartBox))]
    [NotifyPropertyChangedFor(nameof(ShowChartHint))]
    private IReadOnlyList<HistoryChart.ChartPoint> fiveHourValues = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartSummaryText))]
    [NotifyPropertyChangedFor(nameof(HasChartData))]
    [NotifyPropertyChangedFor(nameof(ShowChartBox))]
    [NotifyPropertyChangedFor(nameof(ShowChartHint))]
    private IReadOnlyList<HistoryChart.ChartPoint> weeklyValues = [];

    /// <summary>The chart's first-slot legend text - normally "5 hours", but a provider with no
    /// five-hour window at all (Cursor, and any other Other-only provider) shows that slot's real
    /// series label instead (see <see cref="UpdateHistory"/>), so the legend and hover caption never
    /// claim to be showing a five-hour window that was never fetched.</summary>
    [ObservableProperty]
    private string fiveHourLabelText = StatusTextMap.Resolve("Window_FiveHour");

    /// <summary>Same role as <see cref="FiveHourLabelText"/> for the chart's second slot, normally
    /// "Week".</summary>
    [ObservableProperty]
    private string weeklyLabelText = StatusTextMap.Resolve("Window_Weekly");

    /// <summary>The chart's visible time window - forwarded from <see cref="UpdateHistory"/> straight
    /// to the bound <see cref="HistoryChart.RangeStart"/>/<see cref="HistoryChart.RangeEnd"/>, so the
    /// chart draws the actual requested range instead of ending at the newest stored point.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartSummaryText))]
    private DateTimeOffset rangeStart;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartSummaryText))]
    private DateTimeOffset rangeEnd;

    /// <summary>Last week's figures, shifted forward by exactly seven days so the chart draws them
    /// on the same axis as the current window without knowing about the offset. Mirrors whichever
    /// current series is meaningful to compare against - see <see cref="UpdateHistory"/>.</summary>
    [ObservableProperty]
    private IReadOnlyList<HistoryChart.ChartPoint> previousWeekValues = [];

    /// <summary>Screen-reader summary of the whole diagram, reachable without a mouse hover: the
    /// visible time span, how many points it actually holds, and the highest one - the same kind of
    /// information the hover caption shows visually, since hovering has no keyboard equivalent.</summary>
    public string ChartSummaryText
    {
        get
        {
            var combined = FiveHourValues.Concat(WeeklyValues).ToList();
            var highest = combined.Count > 0 ? combined.Max(p => p.Percent) : 0;
            var spanDays = Math.Max(1, (int)(RangeEnd - RangeStart).TotalDays);
            return LocalizationService.Instance.FormatCount("Chart.Summary", combined.Count,
                DurationFormatter.Describe(spanDays), combined.Count, StatusTextMap.UsagePercent(highest));
        }
    }

    public bool IsOk => Status == ProviderStatus.Ok;
    public bool IsStale => Status == ProviderStatus.Stale;

    /// <summary>The sign-in button shows only for a provider that supports it, and never before a
    /// snapshot has actually landed (<see cref="SignInState"/> alone cannot say that: it starts at
    /// <see cref="SignInState.Unknown"/> and a provider whose read fails outright never moves it).
    /// Once one has landed, the button shows whenever the tile is not known to be signed in and has
    /// no numbers to show - a read that fails for its own reasons must still leave a way in, or a
    /// provider that cannot even tell signed-out apart from broken strands the user on a tile that
    /// only ever says "failed". A failure that is plainly not about the sign-in (the server's own
    /// error, no answer, no connection) never shows it.</summary>
    public bool ShowSignIn => SupportsSignOut
        && !LocalOnly
        && !ErrorPresenter.IsNotASignInProblem(FailureKind)
        && SignInState != SignInState.SignedIn
        && (SignInState == SignInState.SignedOut || (_lastSnapshot is not null && _lastSnapshot.Windows.Count == 0));

    /// <summary>The header's own sign-in button: <see cref="ShowSignIn"/> unless the placeholder body
    /// already offers the same action, which would put two identical buttons on one tile. The
    /// Settings and Welcome windows have no body and keep using <see cref="ShowSignIn"/>.</summary>
    public bool ShowHeaderSignIn => ShowSignIn && !(ShowPlaceholder && HasAction && _actionKey == "Action_SignIn");

    /// <summary>The sign-out button shows only for a provider that supports it, and only once a
    /// web-sourced snapshot has actually reported success - never while <see cref="SignInState"/> is
    /// still <see cref="SignInState.Unknown"/>.</summary>
    public bool ShowSignOut => SupportsSignOut && SignInState == SignInState.SignedIn;

    /// <summary>Stale data is still data: it keeps its bars and its chart, dimmed and with the age
    /// written above them, instead of collapsing into a placeholder that looks exactly like a
    /// provider that was never found at all.</summary>
    public bool HasNumbers => IsOk || IsStale;

    /// <summary>Local-only has no sign-in to offer, so the placeholder's sign-in action stays off.</summary>
    public bool HasAction => !string.IsNullOrEmpty(ActionLabelText) && !(LocalOnly && _actionKey == "Action_SignIn");

    public bool IsMini => Density == TileDensity.Mini;

    public bool ShowHeader => !IsMini;

    public bool ShowRows => HasNumbers && !IsMini;

    public bool ShowStaleNotice => IsStale && !IsMini && !IsShowingLastValues;

    public bool ShowDiagram => HasNumbers && Density == TileDensity.Full && !ChartHidden;

    /// <summary>Whether the chart in its current range has two readings or more in at least one
    /// series - the least a line needs.</summary>
    public bool HasChartData => FiveHourValues.Count >= 2 || WeeklyValues.Count >= 2;

    /// <summary>The bordered chart box: only once there is something to draw.</summary>
    public bool ShowChartBox => ShowDiagram && HasChartData;

    /// <summary>The one muted line standing in for the chart until it has two readings.</summary>
    public bool ShowChartHint => ShowDiagram && !HasChartData;

    public bool ShowPlaceholder => !HasNumbers && !IsMini;

    public bool ShowMiniRows => HasNumbers && IsMini;

    public bool ShowMiniHeadline => !HasNumbers && IsMini;

    /// <summary>The highest color level among the windows this tile shows; what the "order by usage"
    /// mode sorts by. A tile without windows counts as normal.</summary>
    public UsageLevel UrgencyLevel => Rows.Select(r => r.Level).DefaultIfEmpty(UsageLevel.Ok).Max();

    /// <summary>Raised when the user hides this tile; MainViewModel applies it.</summary>
    public event EventHandler? HideRequested;

    /// <summary>Raised by the tile header's own refresh button - wired up to a single-provider
    /// refresh, unlike the title bar's button which refreshes every provider.</summary>
    public event EventHandler? RefreshRequested;

    /// <summary>Wired up by whatever the current status' action leads to (sign-in window, download page).</summary>
    public event EventHandler? ActionRequested;

    /// <summary>Raised by the tile header's own sign-out button - wired up the same way as <see
    /// cref="ActionRequested"/>, but always to a sign-out flow rather than whatever the current
    /// status' action happens to be.</summary>
    public event EventHandler? SignOutRequested;

    /// <summary>Raised by the tile menu's "Token usage of ..." entry: the statistics window opens
    /// limited to this provider, for that one open only.</summary>
    public event EventHandler? TokenStatsRequested;

    /// <param name="providerId">This tile's own account key (see <see cref="ProviderId"/>).</param>
    /// <param name="displayName">The provider's own display name, e.g. "Claude".</param>
    /// <param name="realProviderId">Which provider this actually is (see <see
    /// cref="RealProviderId"/>) - defaults to <paramref name="providerId"/>, correct for every tile
    /// except a further account, which passes its provider's real id separately.</param>
    public ProviderTileViewModel(string providerId, string displayName, string? realProviderId = null)
    {
        ProviderId = providerId;
        DisplayName = displayName;
        RealProviderId = realProviderId ?? providerId;
        Rows.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasWeeklyWindow));
        EnsureUnusedEarlyChoices();
    }

    [RelayCommand]
    private void Hide() => HideRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised by the tile menu's "Settings for this account"; MainViewModel forwards it with this
    /// tile's account key so the settings window opens at this account.</summary>
    public event EventHandler? SettingsRequested;

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>True for a moment after the tile menu sent the user to this account's block in the
    /// settings window, which then draws it with an accent border; set and cleared by that window.</summary>
    [ObservableProperty]
    private bool isHighlighted;

    // When the sign-in window last reported a finished sign-in; see MarkSignedIn.
    private DateTimeOffset? _signInMarkedAt;

    /// <summary>A sign-in window just finished: the session exists from <paramref name="at"/> on.
    /// Any answer from a read that started before then looked at the session before it existed (a
    /// slow web read begun while the window was still open lands afterwards), so its "signed out"
    /// verdict no longer counts - see <see cref="Apply"/>. A read that started later is believed
    /// again, including a real "signed out".</summary>
    internal void MarkSignedIn(DateTimeOffset at)
    {
        _signInMarkedAt = at;
        SignInState = SignInState.SignedIn;
        SetWebSessionSignedIn(true);
    }

    /// <summary>True for a "signed out" verdict (the provider's own status or its web-session flag)
    /// from a read that started before the last <see cref="MarkSignedIn"/>.</summary>
    private bool IsSignedOutVerdictFromBeforeTheSignIn(ProviderSnapshot snapshot) =>
        _signInMarkedAt is { } marked
        && snapshot.FetchedAt < marked
        && (snapshot.WebSessionSignedIn == false || snapshot.Status == ProviderStatus.NotSignedIn);

    [RelayCommand]
    private void Refresh() => RefreshRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void RunAction() => ActionRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>The placeholder's own button: a "refresh now" or "fetch now" action asks for this
    /// tile's data again, every other action (sign-in, the WebView2 download) goes the same way as
    /// <see cref="RunAction"/>. Routing the retry through the sign-in flow instead opened a browser
    /// window for an account that was only offline.</summary>
    [RelayCommand]
    private void RunPlaceholderAction()
    {
        if (IsRefreshAction(_actionKey))
            RefreshRequested?.Invoke(this, EventArgs.Empty);
        else
            ActionRequested?.Invoke(this, EventArgs.Empty);
    }

    internal static bool IsRefreshAction(string? actionKey) => actionKey is "Action_Retry" or "Action_FetchNow";

    [RelayCommand]
    private void SignOut() => SignOutRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand(CanExecute = nameof(HasDiagnostics))]
    private void ToggleDetails() => DetailsExpanded = !DetailsExpanded;

    /// <summary>Ticks off the currently shown wait: remembers its <see
    /// cref="Models.ProviderSnapshot.WaitingSince"/> so <see cref="Apply"/> stops
    /// marking THIS wait, while a newer one (a different
    /// WaitingSince on a later snapshot) still lights the mark up again on its own.</summary>
    [RelayCommand]
    private void DismissWaiting()
    {
        _dismissedWaitingAt = _lastSnapshot?.WaitingSince;
        IsWaitingForUser = false;
    }

    /// <summary>Puts the same lines on the clipboard, so reporting a stuck provider needs no
    /// screenshot. The clipboard call is a settable delegate purely so unit tests can read back what
    /// would have been copied without needing a live desktop; ClipboardHelper wraps it with a retry
    /// for when another process is holding the clipboard open.</summary>
    internal Action<string> CopyToClipboard { get; set; } = text => Clipboard.SetText(text);

    [RelayCommand]
    private void CopyDetails() => ClipboardHelper.SetTextSafely(PathSanitizer.Sanitize(DiagnosticsText), CopyToClipboard);

    /// <summary>Backs the context menu's "open usage page" entry - disabled rather than hidden for a
    /// provider <see cref="ProviderLinks"/> has no address for, since a greyed entry explains itself
    /// and a missing one does not.</summary>
    private bool CanOpenUsagePage() => ProviderLinks.UsagePage(RealProviderId) is not null;

    /// <summary>Opens the provider's own usage page in the system browser.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenUsagePage))]
    private void OpenUsagePage()
    {
        if (ProviderLinks.UsagePage(RealProviderId) is { } uri)
            OpenInBrowser(uri);
    }

    /// <summary>Whether the failure on the tile is one the provider's own status page can explain:
    /// the server answered with an error or did not answer. Also true while the last good values stay
    /// on show under the failure line.</summary>
    public bool ShowStatusLink => FailureKind is FailureKind.ServerError or FailureKind.Timeout
        && ProviderLinks.StatusPage(RealProviderId) is not null;

    /// <summary>True on Codex's stale tile that reads the local files only and has no web session yet:
    /// next to the hint, a link starts the web sign-in for live values.</summary>
    public bool ShowCodexSignInLink => _codexLocalHint && !LocalOnly && SignInState != SignInState.SignedIn && ShowStaleNotice;

    private bool _codexLocalHint;

    /// <summary>"Check Claude status" - the label of the status page link.</summary>
    public string StatusLinkText => LocalizationService.Instance.Format("Tile.CheckStatus", DisplayName);

    /// <summary>Whether the tile menu offers the provider's status page: whenever it has one, not
    /// only on a failure.</summary>
    public bool ShowStatusPageMenuItem => ProviderLinks.StatusPage(RealProviderId) is not null;

    /// <summary>Whether the tile menu offers this provider's token usage: only for a provider whose
    /// own local token counts the statistics read (<see cref="ProviderCoverage"/>).</summary>
    public bool ShowTokenStatsMenuItem => ProviderCoverage.HasLocalTokenData(RealProviderId);

    /// <summary>"Token usage of Claude" - the tile menu entry.</summary>
    public string TokenStatsMenuHeader => LocalizationService.Instance.Format("Tile.Menu.TokenStats", DisplayName);

    [RelayCommand]
    private void ShowTokenStats() => TokenStatsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Opens the provider's status page in the system browser.</summary>
    [RelayCommand]
    private void OpenStatusPage()
    {
        if (ProviderLinks.StatusPage(RealProviderId) is { } uri)
            OpenInBrowser(uri);
    }

    /// <summary>Opens the current log file from the details panel's read-change link, best-effort.</summary>
    [RelayCommand]
    private static void OpenLog() => ShellOpen.TryOpen(LogService.Shared.CurrentFile);

    private static void OpenInBrowser(Uri uri)
    {
        ShellOpen.TryOpen(uri.AbsoluteUri);
    }

    /// <summary>Re-derives every localized text field from the last snapshot, for an
    /// immediate language switch instead of waiting for the next scheduled fetch. Passes
    /// <c>advanceSilenceClock: false</c>: re-applying the same snapshot must not look like a fresh
    /// one arrived, or a language switch alone would push <see cref="LastSuccessOrStart"/> - and with
    /// it the 24h <see cref="IsSilent"/> proof - a full day into the future with no fetch involved.</summary>
    /// <summary>True on the one Claude tile whose account is the one Claude Code is signed in with on
    /// this PC; only set while more than one Claude account is set up (see
    /// <c>MainViewModel.ApplyActiveAccountMarkers</c>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActiveMarker))]
    [NotifyPropertyChangedFor(nameof(ActiveAccountToolTip))]
    private bool isActiveAccount;

    /// <summary>The "Active" marker beside the name: not in the one-line Mini tile, which has no header.</summary>
    public bool ShowActiveMarker => IsActiveAccount && !IsMini;

    /// <summary>Says what the marker means; the tool is named, never the account (the tile shows that).</summary>
    public string ActiveAccountToolTip => IsActiveAccount ? LocalizationService.Instance.Format("Tile.ActiveAccount.Tip", "Claude Code") : "";

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(ActiveAccountToolTip));
        OnPropertyChanged(nameof(ReadChangeText));
        var keptFailure = _keptFailure;
        // The balance can have changed since that snapshot (a balance read or a Console sign-out in
        // between): the re-apply must not bring the snapshot's older balance back.
        var (credit, creditRoute) = (_apiCredit, _apiCreditRoute);
        if (_lastSnapshot is { } snapshot)
            Apply(snapshot, DateTimeOffset.Now, _lastThresholds, advanceSilenceClock: false, refreshInterval: _lastRefreshInterval);
        SetApiCredit(credit, creditRoute);
        if (keptFailure is not null)
            ShowKeptFailure(keptFailure, DateTimeOffset.Now);
        OnPropertyChanged(nameof(ToggleVisibilityActionText));
        OnPropertyChanged(nameof(AccountChoiceText));
        OnPropertyChanged(nameof(StatusLinkText));
        OnPropertyChanged(nameof(TokenStatsMenuHeader));
        OnPropertyChanged(nameof(ChartMenuHeader));
        OnPropertyChanged(nameof(NameTooltipText));
        OnPropertyChanged(nameof(SettingsRowText));
        OnPropertyChanged(nameof(DetailsMenuHeader));
        OnPropertyChanged(nameof(LastSuccessAgeText));
        OnPropertyChanged(nameof(ApiCreditText));
        OnPropertyChanged(nameof(ApiCreditToolTip));
        // The free credit row resolves its label and money texts in the new language.
        SyncApiGrantRow();
        OnPropertyChanged(nameof(ShowApiCredit));
        OnPropertyChanged(nameof(ConsoleStatusText));
        OnPropertyChanged(nameof(PlanChangeText));
        foreach (var choice in BarColorChoices)
            choice.RefreshLabel();
        // The chart's legend and hover caption are otherwise only rebuilt with the next history load.
        FiveHourLabelText = StatusTextMap.Resolve(_slotOneLabelKey);
        WeeklyLabelText = StatusTextMap.Resolve(_slotTwoLabelKey);
        OnPropertyChanged(nameof(ChartSummaryText));
    }

    // The keys the chart's two slot captions were resolved from, kept for a language switch.
    private string _slotOneLabelKey = "Window_FiveHour";
    private string _slotTwoLabelKey = "Window_Weekly";

    /// <summary><paramref name="thresholds"/> is optional (defaults to null, meaning "no marker on
    /// any row"); a caller passes the provider's marker lookup
    /// (<see cref="MainViewModel.ThresholdMarkers"/>) here to light up the bar's own threshold marker.
    /// <paramref name="advanceSilenceClock"/> is false only for <see cref="RefreshLocalizedText"/>'s
    /// re-apply of the very same snapshot - every real caller (a fetch actually landing) leaves it at
    /// its default true. <paramref name="refreshInterval"/> is the poll cadence <see
    /// cref="LastUpdatedToolTip"/> compares the data's age against to decide whether it names that
    /// age - null leaves the tooltip empty.</summary>
    public void Apply(
        ProviderSnapshot snapshot, DateTimeOffset now, Func<WindowKind, double?>? thresholds = null,
        bool advanceSilenceClock = true, TimeSpan? refreshInterval = null,
        bool keepLastValues = true)
    {
        var staleSignedOut = IsSignedOutVerdictFromBeforeTheSignIn(snapshot);
        var hadSnapshot = _lastSnapshot is not null;
        // The scheduler builds its own failed answers (a timeout, an exception) and they carry no
        // balance; neither does a sign-out verdict from before the sign-in. Both leave the balance on
        // show, like the account name and the plan below.
        if (snapshot.ApiCredit is not null || (snapshot.Status != ProviderStatus.Failed && !staleSignedOut))
            SetApiCredit(snapshot.ApiCredit);
        // An answer that carries nothing but that stale verdict has nothing else to show either: the
        // read that follows the sign-in replaces it.
        if (staleSignedOut && snapshot.Windows.Count == 0 && snapshot.Status == ProviderStatus.NotSignedIn)
            return;

        // A failed read or a lost sign-in after good numbers keeps those numbers on show instead of
        // emptying the tile; only a sign-out from this app (keepLastValues false) forgets them.
        if (keepLastValues && ShouldKeepLastValues(snapshot))
        {
            var alreadyShowing = IsShowingLastValues;
            ShowKeptFailure(snapshot, now);
            // The notice line appearing is the news; the numbers on show keep the status as it was.
            if (!alreadyShowing && advanceSilenceClock)
                AnnounceStatus(snapshot, now);
            return;
        }

        _keptFailure = null;
        IsShowingLastValues = false;
        FailureNoticeText = "";
        if (!snapshot.HeldOver)
            ReadChanged = snapshot.ReadChanged;
        _lastSnapshot = snapshot;
        _lastThresholds = thresholds;
        if (!staleSignedOut)
        {
            if (snapshot.WebSessionSignedIn is { } webSignedIn)
                SetWebSessionSignedIn(webSignedIn);
            else if (snapshot.Status == ProviderStatus.NotSignedIn)
                SetWebSessionSignedIn(false);
            else if (snapshot.Status == ProviderStatus.Ok && snapshot.SourceKind == SourceKind.WebSession)
                SetWebSessionSignedIn(true);
        }
        if (snapshot.Windows.Count > 0)
        {
            var kinds = snapshot.Windows.Select(window => window.Kind).ToHashSet();
            if (_knownWindowKinds is null || !_knownWindowKinds.SetEquals(kinds))
            {
                _knownWindowKinds = kinds;
                OnPropertyChanged(nameof(KnownWindowKinds));
            }
            RebuildWindowToggles(snapshot.Windows);
        }
        _lastRefreshInterval = refreshInterval;
        _ageLineHeldUntil = null;
        IsWaitingForUser = ComputeWaiting(snapshot);
        var statusBefore = Status;
        Status = snapshot.Status;
        if (hadSnapshot && advanceSilenceClock && snapshot.Status != statusBefore)
            AnnounceStatus(snapshot, now);
        // A provider that read through a cheaper route this tick can still say what it learned about
        // its own browser session (see ProviderSnapshot.WebSessionSignedIn) - that wins over what the
        // shown snapshot's own status would otherwise imply, because it is the newer fact about the
        // session the two buttons act on.
        SignInState = staleSignedOut ? SignInState : snapshot.WebSessionSignedIn switch
        {
            true => SignInState.SignedIn,
            false => SignInState.SignedOut,
            null => snapshot.Status switch
            {
                ProviderStatus.NotSignedIn => SignInState.SignedOut,
                ProviderStatus.Ok when snapshot.SourceKind is SourceKind.WebSession or SourceKind.LocalLogin => SignInState.SignedIn,
                _ => SignInState,
            },
        };
        // Same rule as the account name below: a tick whose source cannot know the tier (a local
        // limit hit, a failed read) keeps the last one shown; only a sign-out forgets it.
        PlanText = PlanTier.Normalize(snapshot.PlanType) ?? (snapshot.Status == ProviderStatus.NotSignedIn ? null : PlanText);
        // A change older than its day drops off the next time a read lands.
        SetPlanChange(_planChange, now);
        // One tick without a name (a failed read, a source that cannot know it) must not blank the
        // account again; only a sign-out forgets it.
        AccountText = snapshot.AccountLabel ?? (snapshot.Status == ProviderStatus.NotSignedIn ? null : AccountText);
        SourceBadgeText = StatusTextMap.SourceBadge(snapshot.SourceKind);
        HasSource = snapshot.SourceKind != SourceKind.None;
        // A failed read keeps the last working source; a sign-out forgets it like the account.
        if (snapshot.SourceKind != SourceKind.None)
            LastSourceKind = snapshot.SourceKind;
        else if (snapshot.Status == ProviderStatus.NotSignedIn)
            LastSourceKind = null;
        SkipReasonWord = snapshot.SkipReasonWord;

        var (headlineKey, reasonKey, actionKey) = ErrorPresenter.Describe(
            snapshot.Status, snapshot.Error, snapshot.SourceKind, SupportsInAppSignIn, RealProviderId);
        _codexLocalHint = reasonKey == ErrorPresenter.CodexLocalReason;
        OnPropertyChanged(nameof(ShowCodexSignInLink));
        FailureKind = snapshot.Status == ProviderStatus.Failed ? snapshot.Error?.Kind ?? FailureKind.Other : FailureKind.Other;
        HeadlineText = StatusTextMap.ResolveFailure(headlineKey, DisplayName, snapshot.Error?.HttpStatus);
        ReasonText = StatusTextMap.ResolveReason(reasonKey, snapshot.Error, DisplayName);
        _actionKey = actionKey;
        ActionLabelText = actionKey is null ? null : StatusTextMap.Resolve(actionKey);
        if (snapshot.DataTimestamp is not null)
        {
            LastSuccessAt = snapshot.DataTimestamp;
            LastFetchAt = snapshot.FetchedAt;
        }

        if (advanceSilenceClock && snapshot.Status is ProviderStatus.Ok or ProviderStatus.Stale)
            LastSuccessOrStart = now;
        RefreshSilentState(now);
        RefreshOutdatedState(now);

        ApplyRows(snapshot.Windows, now, thresholds);

        Diagnostics.Clear();
        foreach (var line in snapshot.Diagnostics ?? [])
            Diagnostics.Add(line);
        // The number never shows in the visible reason; "Copy details" still carries it.
        if (snapshot.Error?.HttpStatus is { } httpStatus)
            Diagnostics.Add(LocalizationService.Instance.Format("State.Failed.Status.Line", httpStatus));
        if (!HasDiagnostics)
            DetailsExpanded = false;
        OnPropertyChanged(nameof(HasDiagnostics));
        OnPropertyChanged(nameof(HasDiagnosticLines));
        OnPropertyChanged(nameof(NameTooltipText));
        ToggleDetailsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(DiagnosticsText));
        // ShowSignIn reads the landed snapshot and the row count as well as SignInState, and the
        // generated notification for SignInState only fires when that value actually changes - a
        // provider stuck at Unknown would otherwise never reveal its button.
        OnPropertyChanged(nameof(ShowSignIn));
        OnPropertyChanged(nameof(ShowHeaderSignIn));
    }

    /// <summary>Whether <paramref name="snapshot"/> is a failed read or a signed-out answer without
    /// numbers that arrives while the tile still shows numbers from an Ok or Stale snapshot. The last
    /// numbers stay however old they are: the notice line and the data age say how much they still mean.</summary>
    private bool ShouldKeepLastValues(ProviderSnapshot snapshot) =>
        snapshot.Status is ProviderStatus.Failed or ProviderStatus.NotSignedIn
        && snapshot.Windows.Count == 0
        && Status is ProviderStatus.Ok or ProviderStatus.Stale
        && Rows.Count > 0
        && LastSuccessAt is not null;

    /// <summary>Puts the failed read's wording in the notice line and leaves rows, chart, status and
    /// age as the last good snapshot set them; a window that reset since starts over at 0 %. A lost
    /// sign-in also brings back the sign-in button.</summary>
    private void ShowKeptFailure(ProviderSnapshot snapshot, DateTimeOffset now)
    {
        _keptFailure = snapshot;
        FailureKind = snapshot.Error?.Kind ?? FailureKind.Other;
        if (_lastSnapshot is { } last && ProviderSnapshots.ExpirePastWindows(last, now) is var expired && !ReferenceEquals(expired, last))
        {
            _lastSnapshot = expired;
            ApplyRows(expired.Windows, now, _lastThresholds);
        }
        if (!IsSignedOutVerdictFromBeforeTheSignIn(snapshot))
        {
            if (snapshot.WebSessionSignedIn is { } webSignedIn)
                SetWebSessionSignedIn(webSignedIn);
            else if (snapshot.Status == ProviderStatus.NotSignedIn)
                SetWebSessionSignedIn(false);
        }
        if (snapshot.Status == ProviderStatus.NotSignedIn)
        {
            SignInState = SignInState.SignedOut;
            OnPropertyChanged(nameof(ShowSignIn));
            OnPropertyChanged(nameof(ShowHeaderSignIn));
        }
        var (headlineKey, reasonKey, _) = ErrorPresenter.Describe(snapshot.Status, snapshot.Error, snapshot.SourceKind, SupportsInAppSignIn, RealProviderId);
        FailureNoticeText = TextCompose.Pair(
            StatusTextMap.ResolveFailure(headlineKey, DisplayName, snapshot.Error?.HttpStatus),
            StatusTextMap.ResolveReason(reasonKey, snapshot.Error, DisplayName));
        IsShowingLastValues = true;
    }

    /// <summary>Recomputes <see cref="IsSilent"/> (and, with it, <see cref="SilentReasonText"/>)
    /// against the given clock reading - called from both <see cref="Apply"/> and <see
    /// cref="TickCountdowns"/>, since the 24h threshold can be crossed by time passing alone, with
    /// no snapshot ever arriving to trigger a re-check.</summary>
    private void RefreshSilentState(DateTimeOffset now)
    {
        var silent = LastSuccessOrStart is { } at && now - at >= TimeSpan.FromHours(24);
        var reason = silent
            ? LocalizationService.Instance.Format("State.Silent.Reason", LastSuccessOrStart!.Value.LocalDateTime.ToString("g", CultureInfo.CurrentCulture))
            : "";

        // Only a real change is announced; nothing else writes these two.
        if (silent != IsSilent)
        {
            IsSilent = silent;
            OnPropertyChanged(nameof(IsSilent));
            // The forecast is only offered while the provider is not silent.
            RefreshForecastsFromLastSeries();
        }

        if (reason != SilentReasonText)
        {
            SilentReasonText = reason;
            OnPropertyChanged(nameof(SilentReasonText));
        }
    }

    /// <summary>Updates the existing <see cref="UsageRowViewModel"/> instances in place when the
    /// windows actually shown (after <see cref="ResolveToggleVisibility"/> filtering - <see
    /// cref="ShowFiveHour"/>/<see cref="ShowWeekly"/> for their own kind, <see cref="HiddenWindows"/>
    /// for every other row) have the same count and the same <see cref="WindowKind"/> order as <see
    /// cref="Rows"/> already has (the normal case, every 60 seconds) - otherwise falls back to
    /// clear-and-rebuild. Update-in-place
    /// stops every successful fetch from destroying and recreating the bound `UsageBar` visuals (and
    /// any keyboard focus or tooltip inside them). A window the caller chose to hide is filtered out
    /// here only - it still reaches <see cref="Storage.HistoryStore.Append"/> unconditionally, so
    /// hiding a row can never create a gap in the recorded history.</summary>
    private void ApplyRows(IReadOnlyList<UsageWindow> windows, DateTimeOffset now, Func<WindowKind, double?>? thresholds)
    {
        var visibleWindows = windows.Where(w => ResolveToggleVisibility(w.Kind, w.Label))
            .OrderBy(w => w.Kind)
            .ToList();

        if (visibleWindows.Count == Rows.Count && SameKindOrder(visibleWindows))
        {
            for (var i = 0; i < visibleWindows.Count; i++)
            {
                // Two "other" rows can swap places between reads; a row that now shows another
                // window has no earlier level of its own, so a level change it reports is not real.
                var sameWindow = Rows[i].Label == visibleWindows[i].Label;
                var key = Rows[i].Update(visibleWindows[i], now, Density, ThresholdPercentFor(visibleWindows[i].Kind, thresholds));
                if (key is not null && sameWindow && !IsHidden)
                    AnnounceLevel(Rows[i], key);
            }
        }
        else
        {
            Rows.Clear();
            foreach (var window in visibleWindows)
                Rows.Add(new UsageRowViewModel(window, now, Density, ThresholdPercentFor(window.Kind, thresholds), RealProviderId, _showPaceMarker, _showPaceBelowHint));
        }

        for (var i = 0; i < Rows.Count; i++)
            Rows[i].TokenKey = UsageRowViewModel.TokenKeyFor(visibleWindows[i], RealProviderId);
        _windowTokenKeys = Rows.Select(row => row.TokenKey).OfType<WindowTokenKey>().Distinct().ToList();
        _windowCostKeys = Rows.Where(row => row.CostEligible).Select(row => row.TokenKey!.Value).Distinct().ToList();

        // A window that is gone from the snapshot (its reset moved on) takes its old answer along.
        var current = windows.Select(window => UsageRowViewModel.TokenKeyFor(window, RealProviderId)).OfType<WindowTokenKey>().ToHashSet();
        foreach (var stale in _windowTokens.Keys.Where(key => !current.Contains(key)).ToList())
            _windowTokens.Remove(stale);
        foreach (var stale in _windowShares.Keys.Where(key => !current.Contains(key)).ToList())
            _windowShares.Remove(stale);
        foreach (var stale in _windowCosts.Keys.Where(key => !current.Contains(key)).ToList())
            _windowCosts.Remove(stale);
        PushWindowTokensToRows();
        // Rebuilt rows start without a forecast: hand them the series the last history read produced.
        RefreshForecastsFromLastSeries();
    }

    /// <summary>Raised with the finished sentence when a shown window rises into yellow, red or full;
    /// the main window hands it to screen readers. Never raised for a hidden tile.</summary>
    internal event Action<string>? LevelAnnounced;

    /// <summary>One status sentence per tile at most this often, so a flapping read stays quiet.</summary>
    internal static readonly TimeSpan StatusAnnounceInterval = TimeSpan.FromMinutes(10);

    private DateTimeOffset? _lastStatusAnnouncement;

    /// <summary>Says "sign-in needed" or "could not be read" through <see cref="LevelAnnounced"/> when the
    /// tile has just changed into such a state: never for a hidden tile, never inside the throttle
    /// window, never for the quiet states (stale, no local data) or a state it already was in, and never
    /// for a network failure while the offline banner already says so (<see cref="SuppressNetworkNotice"/>).</summary>
    private void AnnounceStatus(ProviderSnapshot snapshot, DateTimeOffset now)
    {
        var key = snapshot.Status switch
        {
            ProviderStatus.NotSignedIn => "A11y.Status.SignIn",
            ProviderStatus.Failed or ProviderStatus.SourceUnavailable or ProviderStatus.Blocked => "A11y.Status.Error",
            _ => null,
        };
        if (key is null || IsHidden)
            return;
        if (SuppressNetworkNotice && snapshot.Error?.Kind == FailureKind.Network)
            return;
        if (_lastStatusAnnouncement is { } last && now >= last && now - last < StatusAnnounceInterval)
            return;

        _lastStatusAnnouncement = now;
        LevelAnnounced?.Invoke(LocalizationService.Instance.Format(key, HeaderDisplayName));
    }

    private void AnnounceLevel(UsageRowViewModel row, string key) =>
        LevelAnnounced?.Invoke(LocalizationService.Instance.Format(
            key, HeaderDisplayName, row.LabelText, StatusTextMap.UsagePercent(row.UsedPercent)));

    /// <summary>Re-filters <see cref="Rows"/> against the last snapshot the instant a
    /// window-visibility check box changes, instead of waiting for the next scheduled fetch (up to a
    /// minute away) to reflect a preference that is supposed to apply instantly.</summary>
    private void ReapplyRowsFromLastSnapshot()
    {
        if (_lastSnapshot is { } snapshot)
            ApplyRows(snapshot.Windows, DateTimeOffset.Now, _lastThresholds);
    }

    /// <summary>Builds <see cref="WindowToggles"/> from every distinct row label the snapshot
    /// carries, in the order they first appear - rebuilt only when that set of labels actually
    /// changes; otherwise just refreshes each existing toggle's <see
    /// cref="WindowToggleViewModel.DisplayText"/>; for a language switch (see <see
    /// cref="RefreshLocalizedText"/>) re-applying the very same snapshot.</summary>
    private void RebuildWindowToggles(IReadOnlyList<UsageWindow> windows)
    {
        var distinctWindows = windows.GroupBy(w => w.Label).Select(g => g.First()).ToList();

        if (distinctWindows.Count == WindowToggles.Count
            && distinctWindows.Select(w => w.Label).SequenceEqual(WindowToggles.Select(t => t.Label)))
        {
            foreach (var (window, toggle) in distinctWindows.Zip(WindowToggles))
            {
                toggle.DisplayText = StatusTextMap.Resolve(window.Label);
                SetToggleVisibilitySilently(toggle, ResolveToggleVisibility(window.Kind, window.Label));
            }
            return;
        }

        foreach (var toggle in WindowToggles)
            toggle.PropertyChanged -= OnWindowToggleChanged;
        WindowToggles.Clear();
        foreach (var window in distinctWindows)
        {
            var toggle = new WindowToggleViewModel(
                window.Label, window.Kind, StatusTextMap.Resolve(window.Label), ResolveToggleVisibility(window.Kind, window.Label));
            toggle.PropertyChanged += OnWindowToggleChanged;
            WindowToggles.Add(toggle);
        }
    }

    /// <summary>Whether one row should show, per whichever setting governs its own <see
    /// cref="WindowKind"/> - shared by <see cref="RebuildWindowToggles"/> (building or re-syncing a
    /// toggle) and <see cref="ApplyRows"/> (filtering <see cref="Rows"/> itself), so the two can never
    /// disagree about one row.</summary>
    private bool ResolveToggleVisibility(WindowKind kind, string label) => kind switch
    {
        WindowKind.FiveHour => ShowFiveHour,
        WindowKind.Weekly => ShowWeekly,
        _ => !HiddenWindows.Contains(label),
    };

    /// <summary>Re-syncs every existing <see cref="WindowToggles"/> entry's own <see
    /// cref="WindowToggleViewModel.IsVisible"/> against whatever <see cref="ShowFiveHour"/>/<see
    /// cref="ShowWeekly"/>/<see cref="HiddenWindows"/> currently hold and re-filters <see
    /// cref="Rows"/> to match - needed only when <see cref="HiddenWindows"/> is reassigned wholesale
    /// from outside (an import or a reset, see <see cref="ViewModels.SettingsViewModel"/>), since
    /// that plain assignment touches neither on its own.</summary>
    public void SyncWindowVisibility()
    {
        foreach (var toggle in WindowToggles)
            SetToggleVisibilitySilently(toggle, ResolveToggleVisibility(toggle.Kind, toggle.Label));
        ReapplyRowsFromLastSnapshot();
        ReapplyHistoryFromLastRead();
    }

    /// <summary>Assigns <see cref="WindowToggleViewModel.IsVisible"/> without going through <see
    /// cref="OnWindowToggleChanged"/> - used whenever the new value is being derived FROM this tile's
    /// own state rather than a user click, so applying it can never re-enter <see
    /// cref="HiddenWindows"/>/<see cref="ShowFiveHour"/>/<see cref="ShowWeekly"/> or fire <see
    /// cref="OtherWindowVisibilityChanged"/> for a change nothing outside this tile made.</summary>
    private void SetToggleVisibilitySilently(WindowToggleViewModel toggle, bool isVisible)
    {
        toggle.PropertyChanged -= OnWindowToggleChanged;
        toggle.IsVisible = isVisible;
        toggle.PropertyChanged += OnWindowToggleChanged;
    }

    /// <summary>Routes one <see cref="WindowToggleViewModel.IsVisible"/> flip to whichever setting it
    /// actually governs: a FiveHour/Weekly row flips the tile's own <see cref="ShowFiveHour"/>/<see
    /// cref="ShowWeekly"/> (which already re-filters <see cref="Rows"/> and announces itself through
    /// <see cref="ShowFiveHourChanged"/>/<see cref="ShowWeeklyChanged"/>), any other row updates <see
    /// cref="HiddenWindows"/> directly and announces <see cref="OtherWindowVisibilityChanged"/> for
    /// MainViewModel to persist.</summary>
    private void OnWindowToggleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WindowToggleViewModel.IsVisible) || sender is not WindowToggleViewModel toggle)
            return;

        switch (toggle.Kind)
        {
            case WindowKind.FiveHour:
                ShowFiveHour = toggle.IsVisible;
                break;
            case WindowKind.Weekly:
                ShowWeekly = toggle.IsVisible;
                break;
            default:
                if (toggle.IsVisible)
                    HiddenWindows.Remove(toggle.Label);
                else
                    HiddenWindows.Add(toggle.Label);
                ReapplyRowsFromLastSnapshot();
                ReapplyHistoryFromLastRead();
                OtherWindowVisibilityChanged?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    /// <summary>Moves every bar's threshold marker to a changed notification threshold right away,
    /// instead of waiting for the next fetch to carry the new value in.</summary>
    internal void ApplyThresholds(Func<WindowKind, double?> thresholds)
    {
        _lastThresholds = thresholds;
        ReapplyRowsFromLastSnapshot();
    }

    /// <summary>Whether the waiting mark shows for <paramref name="snapshot"/>: this tile's own switch is
    /// on, the snapshot says an agent waits, and that wait is not the one the user already dismissed.</summary>
    private bool ComputeWaiting(ProviderSnapshot? snapshot) =>
        !AttentionDisabled && snapshot is { IsWaitingForUser: true } && snapshot.WaitingSince != _dismissedWaitingAt;

    /// <summary>Null (no marker) unless <paramref name="thresholds"/> is supplied and that window's
    /// own notification is switched on - the same windows <see
    /// cref="NotificationService.Evaluate"/> watches.</summary>
    private static double? ThresholdPercentFor(WindowKind kind, Func<WindowKind, double?>? thresholds) => thresholds?.Invoke(kind);

    private bool SameKindOrder(List<UsageWindow> windows)
    {
        for (var i = 0; i < windows.Count; i++)
        {
            if (Rows[i].Kind != windows[i].Kind)
                return false;
        }

        return true;
    }

    public void TickCountdowns(DateTimeOffset now)
    {
        foreach (var row in Rows)
            row.RefreshCountdown(now, Density);
        ApiGrantRow?.RefreshCountdown(now, Density);
        // The age texts only change when their minute (or second, below a minute) turns over.
        if (LastUpdatedText != _raisedLastUpdatedText)
            OnPropertyChanged(nameof(LastUpdatedText));
        if (LastUpdatedToolTip != _raisedLastUpdatedToolTip)
            OnPropertyChanged(nameof(LastUpdatedToolTip));
        if (LastSuccessAgeText != _raisedLastSuccessAgeText)
            OnPropertyChanged(nameof(LastSuccessAgeText));
        if (ShowLastUpdated != _raisedShowLastUpdated)
            OnPropertyChanged(nameof(ShowLastUpdated));
        RefreshSilentState(now);
        RefreshOutdatedState(now);
    }

    // What the bindings last heard for the two age texts, whoever raised it: a tick compares against
    // these instead of re-raising an identical value every second.
    private string? _raisedLastUpdatedText;
    private string? _raisedLastUpdatedToolTip;
    private string? _raisedLastSuccessAgeText;
    private bool? _raisedShowLastUpdated;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShowLastUpdated):
                _raisedShowLastUpdated = ShowLastUpdated;
                break;
            case nameof(LastUpdatedText):
                _raisedLastUpdatedText = LastUpdatedText;
                break;
            case nameof(LastUpdatedToolTip):
                _raisedLastUpdatedToolTip = LastUpdatedToolTip;
                break;
            case nameof(LastSuccessAgeText):
                _raisedLastSuccessAgeText = LastSuccessAgeText;
                break;
        }

        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(ShowApiCredit))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(HeaderCreditText)));
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(NameTooltipText)));
        }

        if (e.PropertyName is nameof(HeaderDisplayName) or nameof(LastSuccessAgeText))
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(LastSuccessLine)));
    }

    /// <summary>A density switch (from the eye-menu, or the automatic-height stepper) is the only
    /// event besides a snapshot that can change whether a row's <see
    /// cref="UsageRowViewModel.ClockText"/> should be showing - re-derive every row's countdown text
    /// right away instead of waiting for the next tick.</summary>
    partial void OnDensityChanged(TileDensity value)
    {
        var now = DateTimeOffset.Now;
        foreach (var row in Rows)
            row.RefreshCountdown(now, value);
        ApiGrantRow?.RefreshCountdown(now, value);
        // A forecast belongs to Full density only: show it again or clear it right away.
        RefreshForecastsFromLastSeries();
        RefreshApiGrantForecast();
    }

    /// <summary>Feeds the tile's self-drawn history chart - a time-ordered list of points per
    /// window, already filtered to whatever range the Settings window's chart-range picker currently
    /// selects, plus the range itself so the chart draws real elapsed time rather than evenly
    /// spaced samples. <paramref name="previousWeekPoints"/> is last week's slice, already shifted
    /// forward by seven days by the caller - empty when the comparison line is turned off.</summary>
    public void UpdateHistory(
        IReadOnlyList<HistoryPoint> points, IReadOnlyList<HistoryPoint> previousWeekPoints,
        DateTimeOffset rangeStart, DateTimeOffset rangeEnd)
    {
        _lastHistory = (points, previousWeekPoints, rangeStart, rangeEnd);

        // The chart follows the tile: a window the user hid draws no line, takes no slot and gets
        // no forecast (the recorded history itself stays whole, so it reappears when shown again).
        points = [.. points.Where(p => ResolveToggleVisibility(p.Window, p.Label ?? ""))];
        previousWeekPoints = [.. previousWeekPoints.Where(p => ResolveToggleVisibility(p.Window, p.Label ?? ""))];

        var fiveHour = points.Where(p => p.Window == WindowKind.FiveHour)
            .Select(p => new HistoryChart.ChartPoint(p.Timestamp, p.Percent)).ToArray();
        var weekly = points.Where(p => p.Window == WindowKind.Weekly)
            .Select(p => new HistoryChart.ChartPoint(p.Timestamp, p.Percent)).ToArray();

        // A provider with no five-hour/weekly windows at all (Cursor, and any other web-backed
        // provider that only ever reports WindowKind.Other) would otherwise show no diagram - its
        // own Other series fill the two chart slots instead, in the order their label first appears
        // in this snapshot (matches UsageWindow order, e.g. Cursor models/Other models/Grok Bot).
        // Each slot holds exactly one label's own points, never a mix of two.
        var otherLabels = points.Where(p => p.Window == WindowKind.Other)
            .Select(p => p.Label).Where(label => label is { Length: > 0 }).Distinct().ToList();

        string? slotOneLabel = null;
        string? slotTwoLabel = null;
        IReadOnlyList<HistoryChart.ChartPoint> slotOneValues = fiveHour;
        IReadOnlyList<HistoryChart.ChartPoint> slotTwoValues = weekly;

        if (fiveHour.Length == 0 && otherLabels.Count > 0)
        {
            slotOneLabel = otherLabels[0];
            slotOneValues = points.Where(p => p.Window == WindowKind.Other && p.Label == slotOneLabel)
                .Select(p => new HistoryChart.ChartPoint(p.Timestamp, p.Percent)).ToArray();
        }
        if (weekly.Length == 0 && otherLabels.Count > (slotOneLabel is null ? 0 : 1))
        {
            slotTwoLabel = otherLabels[slotOneLabel is null ? 0 : 1];
            slotTwoValues = points.Where(p => p.Window == WindowKind.Other && p.Label == slotTwoLabel)
                .Select(p => new HistoryChart.ChartPoint(p.Timestamp, p.Percent)).ToArray();
        }

        (slotOneValues, slotTwoValues) = PadToCommonEnds(slotOneValues, slotTwoValues);
        FiveHourValues = slotOneValues;
        WeeklyValues = slotTwoValues;
        _slotOneLabelKey = slotOneLabel ?? "Window_FiveHour";
        _slotTwoLabelKey = slotTwoLabel ?? "Window_Weekly";
        FiveHourLabelText = StatusTextMap.Resolve(_slotOneLabelKey);
        WeeklyLabelText = StatusTextMap.Resolve(_slotTwoLabelKey);
        RangeStart = rangeStart;
        RangeEnd = rangeEnd;
        // Mirrors the weekly series when it has anything to show, otherwise the five-hour one -
        // comparing a five-hour window against the same clock time a week ago is meaningful, but
        // comparing it against a weekly figure is not, so the two kinds are never mixed. Always the
        // real WindowKind.Weekly/FiveHour data, never a slot that borrowed an Other series above.
        // A hidden window has no line to compare against, so nothing is mirrored then.
        WindowKind? mirrorKind = weekly.Length >= 2 ? WindowKind.Weekly
            : ShowFiveHour ? WindowKind.FiveHour
            : ShowWeekly ? WindowKind.Weekly
            : null;
        PreviousWeekValues = mirrorKind is null ? [] : previousWeekPoints.Where(p => p.Window == mirrorKind)
            .Select(p => new HistoryChart.ChartPoint(p.Timestamp, p.Percent)).ToArray();

        _forecastFiveHour = fiveHour;
        _forecastWeekly = weekly;
        _forecastNow = rangeEnd;
        RefreshForecasts(fiveHour, weekly, rangeEnd);
    }

    /// <summary>How far a series may end (or start) away from the other one and still be stretched to
    /// match it; a larger gap is real (a provider that stopped answering must look stale).</summary>
    private static readonly TimeSpan SeriesPaddingLimit = TimeSpan.FromMinutes(15);

    /// <summary>Makes two series share their first and last instant: the one whose last point is
    /// older than the other's latest by at most 15 minutes gets one more point (that instant, its own
    /// last percent), and the same at the start with its first percent. The two windows are read a
    /// moment apart, so without this one line ends a few pixels short of the other. A series with
    /// fewer than two points is left alone (padding would turn a lone reading into a line).</summary>
    internal static (IReadOnlyList<HistoryChart.ChartPoint> First, IReadOnlyList<HistoryChart.ChartPoint> Second) PadToCommonEnds(
        IReadOnlyList<HistoryChart.ChartPoint> first, IReadOnlyList<HistoryChart.ChartPoint> second)
    {
        if (first.Count == 0 || second.Count == 0)
            return (first, second);

        var end = first[^1].At > second[^1].At ? first[^1].At : second[^1].At;
        var start = first[0].At < second[0].At ? first[0].At : second[0].At;
        return (Pad(first, start, end), Pad(second, start, end));

        static IReadOnlyList<HistoryChart.ChartPoint> Pad(
            IReadOnlyList<HistoryChart.ChartPoint> series, DateTimeOffset start, DateTimeOffset end)
        {
            if (series.Count < 2)
                return series;

            var padStart = series[0].At > start && series[0].At - start <= SeriesPaddingLimit;
            var padEnd = series[^1].At < end && end - series[^1].At <= SeriesPaddingLimit;
            if (!padStart && !padEnd)
                return series;

            var padded = new List<HistoryChart.ChartPoint>(series.Count + 2);
            if (padStart)
                padded.Add(new HistoryChart.ChartPoint(start, series[0].Percent));
            padded.AddRange(series);
            if (padEnd)
                padded.Add(new HistoryChart.ChartPoint(end, series[^1].Percent));
            return padded;
        }
    }

    // The unfiltered input of the last history read, so a visibility change redraws the chart and
    // its forecasts at once instead of waiting for the next read.
    private (IReadOnlyList<HistoryPoint> Points, IReadOnlyList<HistoryPoint> PreviousWeek, DateTimeOffset Start, DateTimeOffset End)? _lastHistory;

    private void ReapplyHistoryFromLastRead()
    {
        if (_lastHistory is { } last)
            UpdateHistory(last.Points, last.PreviousWeek, last.Start, last.End);
    }

    // The five-hour and weekly series of the last history read, so a row rebuild or a density switch
    // can bring the forecasts back without waiting for the next read.
    private IReadOnlyList<HistoryChart.ChartPoint>? _forecastFiveHour;
    private IReadOnlyList<HistoryChart.ChartPoint>? _forecastWeekly;
    private DateTimeOffset _forecastNow;

    private void RefreshForecastsFromLastSeries()
    {
        if (_forecastFiveHour is { } fiveHour && _forecastWeekly is { } weekly)
            RefreshForecasts(fiveHour, weekly, _forecastNow);
    }

    /// <summary>A guess on old numbers is worse than silence: a forecast only ever shows at Full
    /// density, for an Ok, non-silent provider that is not showing the last values of a failed read -
    /// every other row is explicitly cleared rather than left holding a stale answer from before the
    /// density/status changed.</summary>
    private void RefreshForecasts(
        IReadOnlyList<HistoryChart.ChartPoint> fiveHour, IReadOnlyList<HistoryChart.ChartPoint> weekly, DateTimeOffset now)
    {
        var eligible = Density == TileDensity.Full && IsOk && !IsSilent && !IsShowingLastValues;
        foreach (var row in Rows)
        {
            if (!eligible)
            {
                row.ClearForecast();
                continue;
            }

            switch (row.Kind)
            {
                case WindowKind.FiveHour:
                    row.UpdateForecast(fiveHour, now, TimeSpan.FromHours(2));
                    break;
                case WindowKind.Weekly:
                    row.UpdateForecast(weekly, now, TimeSpan.FromHours(24));
                    break;
                default:
                    row.ClearForecast();
                    break;
            }
        }
    }
}
