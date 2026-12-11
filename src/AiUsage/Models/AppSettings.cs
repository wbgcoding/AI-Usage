namespace AiUsage.Models;

/// <summary>All persisted settings (settings.json version 1).</summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public static readonly IReadOnlyList<string> KnownProviderIds = ["claude", "codex", "cursor", "gemini", "copilot"];

    /// <summary>The widget's own day-grid tile, never a real provider: its own entry in <see
    /// cref="Providers"/> (<see cref="ProviderSettings.Order"/>/<see cref="ProviderSettings.Visible"/>
    /// only, the rest unused) so it shares the exact ordering and hiding mechanism every provider tile
    /// already uses instead of a second one - deliberately left out of <see cref="KnownProviderIds"/>
    /// and <see cref="Accounts"/>, so <see cref="Storage.SettingsStore"/>'s own provider bookkeeping
    /// never touches it.</summary>
    public const string DayGridTileId = "daygrid";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Hash of the settings.ini the same save wrote. An ini that still matches it holds no
    /// edit and is not laid over the json at the next start; empty when written by a version
    /// without the ini.</summary>
    public string IniHash { get; set; } = "";

    /// <summary>Names this PC in a backup and in another PC's token index (a GUID). Created on the
    /// first load, never changed by a settings import or a reset, and kept across a restore.</summary>
    public string MachineId { get; set; } = "";

    /// <summary>The other PCs whose token history was imported into this PC's index, so each can be
    /// listed and removed again.</summary>
    public List<ImportedMachine> ImportedMachines { get; set; } = [];

    /// <summary>Whether the token index is also copied once a week into the data folder (the last
    /// three copies are kept and a damaged index is restored from them).</summary>
    public bool StatsWeeklyCopy { get; set; } = true;

    /// <summary>Further folders of Claude session files (a copy of another PC's sessions, an old drive)
    /// the token index reads on every run next to this PC's own. Machine-local, so a settings import or
    /// a reset leaves them alone.</summary>
    public List<string> StatsExtraFolders { get; set; } = [];

    /// <summary>A folder several PCs share (a synced one such as OneDrive), or "" when off: this PC puts a
    /// copy of its token index there once a day and reads the copies of the others. A path on this PC,
    /// so a settings import or a reset keeps it.</summary>
    public string SharedFolder { get; set; } = "";

    /// <summary>The range the token usage window opens on: Week, Month, ThisMonth, LastMonth, Year or
    /// All; empty = the one it was left on (<see cref="StatsRange"/>).</summary>
    public string StatsOpenRange { get; set; } = "";

    /// <summary>The first weekday shown in the token usage window's weekday rows and month grids:
    /// empty = as in Windows, otherwise Monday or Sunday. Week totals stay Monday to Sunday.</summary>
    public string StatsWeekStart { get; set; } = "";

    /// <summary>Keys of the token usage window's sections the user switched off (hidden, not just
    /// collapsed).</summary>
    public List<string> StatsHiddenSections { get; set; } = [];

    public int RefreshSeconds { get; set; } = 60;

    /// <summary>How often, in minutes, a provider read over the internet is asked at most, unless the
    /// provider has its own value (<see cref="ProviderSettings.RefreshMinutes"/>). Set in Settings under
    /// Refresh. Every route follows the value itself, down to one minute; a provider that pushes back is
    /// slowed down by the scheduler's backoff.</summary>
    public int RemoteRefreshMinutes { get; set; } = 5;

    /// <summary>The fewest minutes between two reads of a source while nobody can see the widget (hidden,
    /// minimized, collapsed, screen locked or off, or fully covered). One of <see cref="HiddenRefresh.AllowedMinutes"/>;
    /// 0 keeps the normal pace. Never makes a read faster than the normal pace.</summary>
    public int HiddenRefreshMinutes { get; set; } = HiddenRefresh.DefaultMinutes;

    /// <summary>One of <see cref="WindowLayers"/>; null means the file does not say yet (a file from an
    /// older version), which <see cref="Storage.SettingsStore"/> resolves on load.</summary>
    public string? WindowLayer { get; set; }

    /// <summary>One of <see cref="Services.TaskbarButtonPolicy"/>'s three values: whether the widget has a
    /// taskbar button. Auto (the default) shows it only while the widget is a normal window.</summary>
    public string TaskbarButton { get; set; } = Services.TaskbarButtonPolicy.Auto;

    /// <summary>One of <see cref="HideProviderActions"/>: what Hide in a tile's menu does. Ask (the default)
    /// asks once whether the provider should also stop being read.</summary>
    public string HideProviderAction { get; set; } = HideProviderActions.Ask;

    /// <summary>The old on/off "always on top" flag, read only to migrate it into <see cref="WindowLayer"/>
    /// and then cleared, so it is never written back.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("AlwaysOnTop")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyAlwaysOnTop { get; set; }

    /// <summary>Whether the widget steps aside while a full-screen application (a game, a video, a
    /// presentation) runs, and comes back when it ends.</summary>
    public bool HideOnFullscreen { get; set; } = true;

    /// <summary>How large the widget is drawn, in percent on top of the Windows display scaling: one of
    /// <see cref="WindowZoom.AllowedPercents"/>.</summary>
    public int ZoomPercent { get; set; } = WindowZoom.DefaultPercent;

    public string Layout { get; set; } = "Vertical";

    public string Theme { get; set; } = "System";

    /// <summary>Whether the widget uses the Windows 11 Mica background in the "follow Windows" theme
    /// (see <see cref="Services.MicaPolicy"/>). Off by default. The saved preference is kept when the theme changes.</summary>
    public bool MicaEnabled { get; set; }

    public string Language { get; set; } = "System";

    public bool Autostart { get; set; }

    public int HistoryRetentionDays { get; set; } = 365;

    public string ChartRange { get; set; } = "Week";

    /// <summary>Whether the history chart draws last week's figures as a faint comparison line
    /// behind the current one. Defaults on: comparing a five-hour window against the same clock time
    /// a week ago is usually the more useful reading, not an opt-in extra.</summary>
    public bool ShowPreviousWeekLine { get; set; } = true;

    /// <summary>The providers the copied Claude Code status line shows; empty means all. Only the
    /// copy button reads these: the copied command carries them as its own switches.</summary>
    public List<string> StatusLineProviders { get; set; } = [];

    /// <summary>The parts of <see cref="Services.StatusLineOptions.Parts"/> the copied status line leaves out.</summary>
    public List<string> StatusLineHidden { get; set; } = [];

    /// <summary>Whether the copied status line joins every provider into one line.</summary>
    public bool StatusLineOneLine { get; set; }

    /// <summary>Whether each bar shows the short tick for how much of its time window has passed.
    /// Defaults on, also for a file written before the setting existed.</summary>
    public bool ShowPaceMarker { get; set; } = true;

    /// <summary>Whether the bar tooltip says when usage is below the share of the window that has
    /// passed. Off leaves out only that sentence; the ahead and on-pace ones stay. Defaults on, also for
    /// a file written before the setting existed.</summary>
    public bool ShowPaceBelowHint { get; set; } = true;

    /// <summary>Whether the token statistics show what the tokens would cost at public API list prices.
    /// Off means no cost figure anywhere and no price download. Defaults on, also for a file written
    /// before the setting existed.</summary>
    public bool ShowCostEstimate { get; set; } = true;

    /// <summary>The currency of that estimate. Prices are in US dollars; every other currency converts with
    /// the daily reference rates, automatic picks the system region's currency when it is a listed one.</summary>
    public CostCurrency CostCurrency { get; set; } = CostCurrency.Auto;

    /// <summary>Whether hovering a control shows its explanatory tooltip anywhere in the program -
    /// enforced centrally by one class handler on the tooltip-opening event (see App.xaml.cs
    /// OnStartup), not per element. Defaults on. Not offered in the Settings window; a
    /// hand-edited settings.json can still switch tooltips off.</summary>
    public bool ShowTooltips { get; set; } = true;

    public string TileDensity { get; set; } = "Auto";

    /// <summary>How the tiles are ordered: "Custom" keeps the order the person arranged (<see
    /// cref="ProviderSettings.Order"/>), "ByUsage" puts the tile with the highest color level on top.
    /// The own order stays stored either way, so switching back restores it.</summary>
    public string TileOrderMode { get; set; } = "Custom";

    /// <summary>Set the first time the day-grid tile is shown. That first reveal moves it to the
    /// top; a missing settings entry cannot tell this apart, since reordering any tile writes an
    /// entry for every row, the hidden day grid included.</summary>
    public bool DayGridShownOnce { get; set; }

    /// <summary>Whose usage the tray icon shows: "Auto" for the highest across every visible tile,
    /// else one tile's provider id (an extra account's carries its "#n"), which the icon then always
    /// shows - falling back to the highest while that tile is hidden, gone or has no numbers.</summary>
    public string TrayProvider { get; set; } = "Auto";

    /// <summary>Which of <see cref="TrayProvider"/>'s windows the tray icon shows: "Auto" for the
    /// highest, else a <see cref="WindowKind"/> name ("FiveHour", "Weekly", "Other"), falling back to
    /// the highest while the shown tiles report no window of that kind.</summary>
    public string TrayWindow { get; set; } = "Auto";

    /// <summary>The usage percentage a notification threshold starts at.</summary>
    public const double DefaultThresholdPercent = 85;

    /// <summary>The usage percentage the weekly default starts at on a new install.</summary>
    public const double DefaultThresholdWeeklyPercent = 75;

    /// <summary>The notification threshold for every account's 5-hour window, unless the account has
    /// an own value for that window in <see cref="ProviderSettings.ThresholdOverrides"/> - one
    /// decision most people only ever make once, instead of the same slider repeated per provider.</summary>
    public double DefaultThreshold { get; set; } = DefaultThresholdPercent;

    public bool DefaultThresholdEnabled { get; set; } = true;

    /// <summary>The same for the weekly window. A settings file from before this value existed takes
    /// <see cref="DefaultThreshold"/> here, so nothing fires earlier or later than it did (<see
    /// cref="Storage.SettingsStore"/> does that on load).</summary>
    public double DefaultThresholdWeekly { get; set; } = DefaultThresholdWeeklyPercent;

    public bool DefaultThresholdWeeklyEnabled { get; set; } = true;

    /// <summary>The same for every other window kind (model or monthly limits). A settings file from
    /// before this value existed takes <see cref="DefaultThresholdWeekly"/> here, which those windows
    /// used until then (<see cref="Storage.SettingsStore"/> does that on load).</summary>
    public double DefaultThresholdOther { get; set; } = DefaultThresholdWeeklyPercent;

    public bool DefaultThresholdOtherEnabled { get; set; } = true;

    /// <summary>Master switch for the second stream of balloons ("a window is free again") - default
    /// on, same as the threshold notifications above; a provider's own <see
    /// cref="ProviderSettings.NotifyOnResetEnabled"/> still gates its own reset balloon underneath
    /// this one.</summary>
    public bool NotifyOnReset { get; set; } = true;

    /// <summary>Early warning when a window is projected to fill within 30 minutes (see
    /// <see cref="Services.NotificationService.EvaluateForecast"/>) - default on, gated by the same
    /// per-provider switch and quiet hours as the threshold alert.</summary>
    public bool ForecastAlertEnabled { get; set; } = true;

    /// <summary>How long before a window is projected to fill the early warning fires, in minutes: one of
    /// <see cref="ForecastLeadChoices"/> (30 by default). <see cref="Storage.SettingsStore"/> snaps a
    /// stored value to the nearest choice on load.</summary>
    public int ForecastLeadMinutes { get; set; } = DefaultForecastLeadMinutes;

    public const int DefaultForecastLeadMinutes = 30;

    /// <summary>The leads the settings picker offers, in minutes.</summary>
    public static readonly IReadOnlyList<int> ForecastLeadChoices = [3, 5, 10, 15, 30, 45, 60, 90, 120];

    /// <summary>The choice nearest to <paramref name="minutes"/>, which is first clamped to the range of the
    /// choices; a value halfway between two takes the shorter one.</summary>
    public static int NormalizeForecastLeadMinutes(int minutes)
    {
        var clamped = Math.Clamp(minutes, ForecastLeadChoices[0], ForecastLeadChoices[^1]);
        return ForecastLeadChoices.OrderBy(choice => Math.Abs(choice - clamped)).ThenBy(choice => choice).First();
    }

    /// <summary>Alert once per window period when a window reaches 100 % - default on, gated by
    /// the same global threshold switch, per-provider switch and quiet hours as the threshold alert.</summary>
    public bool LimitReachedAlertEnabled { get; set; } = true;

    /// <summary>The old global "show the waiting mark" switch, read only to carry an "off" into
    /// <see cref="ProviderSettings.AttentionDisabled"/> of every provider and then cleared, so it is
    /// never written back. The mark now has one switch per provider only.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("ShowAttentionMark")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyShowAttentionMark { get; set; }

    public bool QuietHoursEnabled { get; set; }

    /// <summary>"HH:mm", parsed with <see cref="Services.QuietHours"/> - a string keeps the file
    /// readable and culture-free, unlike a raw <see cref="TimeOnly"/> serialization.</summary>
    public string QuietHoursStart { get; set; } = "22:00";

    public string QuietHoursEnd { get; set; } = "08:00";

    /// <summary>Whether notifications may come on every day. Off: the days in <see cref="QuietDays"/>
    /// stay completely quiet (local time), whatever the daily window above says. The list is kept while
    /// this is on, so switching it off again brings the same days back.</summary>
    public bool AllDaysAllowed { get; set; } = true;

    /// <summary>The <see cref="DayOfWeek"/> names (English, "Monday") without notifications while <see
    /// cref="AllDaysAllowed"/> is off. <see cref="Storage.SettingsStore"/> tidies it on load.</summary>
    public List<string> QuietDays { get; set; } = [];

    /// <summary>The old "quiet all weekend" switch, read only to carry it into <see cref="AllDaysAllowed"/>
    /// and <see cref="QuietDays"/> and then cleared, so it is never written back.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("QuietWeekend")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyQuietWeekend { get; set; }

    /// <summary>True once the one-time "still running in the tray" balloon has been shown.</summary>
    public bool TrayHintShown { get; set; }

    /// <summary>True once the one-time welcome window (<see cref="Services.StartupMode"/>) has been
    /// shown and closed - never shown again after that, on this profile.</summary>
    public bool WelcomeShown { get; set; }

    /// <summary>Account key -> the usage endpoint discovered once for that web-backed account, so
    /// later ticks fetch it directly instead of re-running discovery. Per account because the path
    /// carries an account-specific id (Claude's organisation, Codex's user).</summary>
    public Dictionary<string, string> WebUsagePaths { get; set; } = [];

    /// <summary>Off by default: a system-wide shortcut is a deliberate opt-in, not a surprise
    /// keyboard grab on first launch.</summary>
    public bool HotkeyEnabled { get; set; }

    /// <summary>"Ctrl+Alt+U"-style text, parsed by <see cref="Services.GlobalHotkey.TryParse"/>.</summary>
    public string Hotkey { get; set; } = "Ctrl+Alt+U";

    /// <summary>Whether a five-hour or weekly row on the tile shows the estimated API value of its
    /// tokens next to the token count. Default off; needs <see cref="ShowCostEstimate"/> too.</summary>
    public bool ShowTileTokenCost { get; set; }

    /// <summary>Whether a weekly window that still has at least 40 % unused is announced twelve hours
    /// before it resets, once per reset. Default on; each tile's own notification switch still gates it.</summary>
    public bool NotifyUnusedQuota { get; set; } = true;

    /// <summary>Opt-out: the app ships as a file, not through a store, so this is the only way a
    /// user ever learns a newer version exists. See <see cref="Services.UpdateCheck"/> - the check
    /// itself only reads; installing is a separate, signature-gated step. While it is on, a known newer
    /// release also installs on its own right after the screen is unlocked; the signature check of <see
    /// cref="Services.UpdateInstaller"/> stays the only gate, nothing unsigned is ever run.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>On battery fetch half as often, and while the system energy saver is on read only the
    /// local sources (see <see cref="Services.RefreshScheduler"/>).</summary>
    public bool SaveEnergyOnBattery { get; set; } = true;

    /// <summary>The old click-through switch: read once from an older file (on becomes the overlay window
    /// level, see <see cref="WindowLayers.Overlay"/>) and then cleared, so it is never written back.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("ClickThrough")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyClickThrough { get; set; }

    /// <summary>True once the one-time overlay warning balloon has been shown.</summary>
    public bool ClickThroughHintShown { get; set; }

    /// <summary>Null until the first check ever runs. <see cref="Services.UpdateCheck.CheckIfDueAsync"/>
    /// sets this on every attempt, successful or not, so a persistent failure (offline, or the
    /// repository still being private) is retried at most once a day rather than on every window
    /// open.</summary>
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    /// <summary>The tag of the newest release the last successful check found, kept so the notice
    /// in the main window survives a restart between two daily checks. Null when none is known or
    /// the newest one is not newer than the running version.</summary>
    public string? KnownLatestTag { get; set; }

    /// <summary>The release page of <see cref="KnownLatestTag"/>.</summary>
    public string? KnownLatestUrl { get; set; }

    /// <summary>Until when the tray's "pause notifications" entry keeps every usage alert silent; null
    /// when no pause runs. A time in the past counts as no pause. Alerts that fall into the pause are
    /// dropped, not queued, so nothing arrives in a burst once it ends. Internal state, never in the ini.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AlertsMutedUntil { get; set; }

    /// <summary>Section key (<see cref="Views.Controls.CollapsibleSection.SectionKey"/>) -> whether
    /// that section of the statistics window is collapsed. A key missing here - including on an older
    /// settings file - counts as expanded; <see
    /// cref="Views.StatsWindow"/> is the only reader/writer.</summary>
    public Dictionary<string, bool> StatsSectionsCollapsed { get; set; } = [];

    /// <summary>Project key (<see cref="Stats.StatsAggregator.ProjectKey"/>) -> the name the token statistics
    /// show it under instead of its folder name. Display only: the stored rows keep their project path.
    /// Cleaned by <see cref="Stats.ProjectMaps.Names"/> on load; JSON only, never in the ini.</summary>
    public Dictionary<string, string> StatsProjectNames { get; set; } = [];

    /// <summary>Project key -> the project path the token statistics count it under, by the user's choice
    /// (applied after the automatic merge of moved folders). Display only, like <see cref="StatsProjectNames"/>;
    /// cleaned by <see cref="Stats.ProjectMaps.Merges"/> on load; JSON only, never in the ini.</summary>
    public Dictionary<string, string> StatsProjectMerges { get; set; } = [];

    /// <summary>How the statistics window arranges its sections: rows of one full-width section or two
    /// columns side by side. Null = the default arrangement. Whoever reads it passes it through <see
    /// cref="Stats.StatsLayout.Normalize"/> first; <see cref="Views.StatsWindow"/> is the only
    /// reader/writer.</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(Stats.TolerantLayoutConverter))]
    public List<Stats.StatsLayoutRow>? StatsSectionLayout { get; set; }

    /// <summary>The range the statistics window was left on: Week, Month, ThisMonth, LastMonth, Year,
    /// All or Custom. Anything else reads back as Week.</summary>
    public string StatsRange { get; set; } = "Week";

    /// <summary>The grouping the statistics window was left on (a <see cref="Stats.StatsGrouping"/>
    /// name); anything else reads back as Day.</summary>
    public string StatsGrouping { get; set; } = "Day";

    /// <summary>The 1.1.0 chart switch under the day grouping (Day, Weekday or Hour), read only to carry
    /// it into <see cref="StatsGrouping"/> and then cleared, so it is never written back.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("StatsPerDayView")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyStatsPerDayView { get; set; }

    /// <summary>What the stacked day and week columns were colored by (a <see
    /// cref="Stats.StatsColorBy"/> name); anything else reads back as Provider.</summary>
    public string StatsColorBy { get; set; } = "Provider";

    /// <summary>The providers the statistics window was limited to: provider ids joined by commas;
    /// empty for all providers. One id (an older value) is a one-item list, an id that is not
    /// indexed is dropped.</summary>
    public string StatsProvider { get; set; } = "";

    /// <summary>The first and last day of the custom range; only read while <see cref="StatsRange"/>
    /// is Custom.</summary>
    public DateOnly? StatsCustomFrom { get; set; }

    public DateOnly? StatsCustomTo { get; set; }

    public WindowSettings Window { get; set; } = new();

    public Dictionary<string, ProviderSettings> Providers { get; set; } = CreateDefaultProviders();

    /// <summary>Account key -> provider id. The first/only account of every provider is implicit -
    /// each provider's own id maps to itself (see <see cref="CreateDefaultAccounts"/>) - so an
    /// existing settings.json with no "accounts" property at all still loads correctly with no
    /// migration. A further entry is added only by the Settings window's account-add button, and only
    /// for a provider that signs in through a web session (see <see
    /// cref="Services.IUsageProvider.SupportsInAppSignIn"/>) - the other providers never get a second
    /// entry here because a second local session folder for them is not a thing that exists.</summary>
    public Dictionary<string, string> Accounts { get; set; } = CreateDefaultAccounts();

    /// <summary>Account key -> the GitHub login a further Copilot account reads through (see
    /// <see cref="Services.ProviderRegistry.CreateCopilotAccount"/>) - Copilot's own accounts have no
    /// browser profile or web session of their own, only this one extra fact: which of the GitHub
    /// CLI's already signed-in users this account asks <c>gh</c> to read as. The primary account
    /// ("copilot") is never in here - it always reads as the CLI's own active user.</summary>
    public Dictionary<string, string> CopilotAccountLogins { get; set; } = [];

    public static Dictionary<string, ProviderSettings> CreateDefaultProviders() =>
        KnownProviderIds.ToDictionary(id => id, _ => new ProviderSettings());

    /// <summary>The one account every install starts with: the first known provider's own id, mapped
    /// to itself (see <see cref="Accounts"/>) - written via <see cref="KnownProviderIds"/>'s own first
    /// entry rather than repeated here, so this and the known-provider list can never name two
    /// different providers as "the one that can have more than one account".</summary>
    public static Dictionary<string, string> CreateDefaultAccounts() => new() { [KnownProviderIds[0]] = KnownProviderIds[0] };
}

public sealed class WindowSettings
{
    public double Left { get; set; } = 100;

    public double Top { get; set; } = 100;

    /// <summary>The Settings window's own remembered width, not the main window's - both windows
    /// share this settings class, so this one property belongs to a different window than the rest.</summary>
    public double SettingsWidth { get; set; } = 560;

    /// <summary>The Stats window's own remembered width and height, 0 meaning "never resized" -
    /// falls back to the window's fixed 720 x 520 default the same way a remembered position that no
    /// longer fits a monitor does. See <see cref="Services.WindowPlacementService.RememberedStatsWindowSize"/>.</summary>
    public double StatsWidth { get; set; }

    public double StatsHeight { get; set; }

    public string MonitorDeviceName { get; set; } = @"\\.\DISPLAY1";

    public bool Collapsed { get; set; }

    /// <summary>A row of tiles and a column of tiles almost never want the same width, so each
    /// arrangement remembers its own size instead of fighting over one shared pair of numbers.
    /// Position (<see cref="Left"/>, <see cref="Top"/>, <see cref="MonitorDeviceName"/>) and
    /// <see cref="Collapsed"/> stay shared above, since those describe where the window is, not how
    /// big its content wants to be.</summary>
    public LayoutSizes Vertical { get; set; } = new();

    public LayoutSizes Horizontal { get; set; } = new();
}

/// <summary>One arrangement's (vertical or horizontal) own remembered width/height, kept apart from
/// the other arrangement's - see <see cref="WindowSettings.Vertical"/>.</summary>
public sealed class LayoutSizes
{
    public double Width { get; set; } = 340;

    /// <summary>True once the user has dragged the width by hand; the window then keeps that width
    /// instead of resizing itself to the tiles again.</summary>
    public bool WidthIsManual { get; set; }

    /// <summary>Null while the height follows the content automatically.</summary>
    public double? Height { get; set; }
}

public sealed class ProviderSettings
{
    public bool Visible { get; set; } = true;

    /// <summary>Tile position in the widget - lower sorts first. Stays -1 (never a real position)
    /// until <see cref="Storage.SettingsStore"/> assigns it from this provider's own index in <see
    /// cref="AppSettings.KnownProviderIds"/>, which happens for every entry on every <see
    /// cref="Storage.SettingsStore.Load"/> - a value stored in settings.json always wins over that
    /// default afterward.</summary>
    public int Order { get; set; } = -1;

    /// <summary>Longest own account name; anything longer is cut.</summary>
    public const int MaxAccountNameLength = 24;

    /// <summary>The person's own name for this account (for example "Work"), shown after the provider
    /// name on the tile, in the tray tooltip and in notifications. Empty = no own name.</summary>
    public string AccountName { get; set; } = "";

    /// <summary>True for an account added in Settings until the person names it: its first read that
    /// carries a plan names it after that plan (MainViewModel.ApplyAutoAccountName). Any rename, also
    /// to an empty name, sets it false for good; an account that existed before stays false.</summary>
    public bool AccountNameIsAuto { get; set; }

    /// <summary>Trims an own account name and cuts it to <see cref="MaxAccountNameLength"/>.</summary>
    public static string NormalizeAccountName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length <= MaxAccountNameLength)
            return trimmed;

        // Never half of a character made of two code units (an emoji): that half is no character.
        var cut = char.IsHighSurrogate(trimmed[MaxAccountNameLength - 1]) ? MaxAccountNameLength - 1 : MaxAccountNameLength;
        return trimmed[..cut].TrimEnd();
    }

    /// <summary>The minutes this account may be read at most every, or null to follow <see
    /// cref="AppSettings.RemoteRefreshMinutes"/>. Only a value of <see cref="AllowedRefreshMinutes"/>
    /// counts; <see cref="Storage.SettingsStore"/> turns anything else into null on load.</summary>
    public int? RefreshMinutes { get; set; }

    /// <summary>The values the per-provider read interval can take.</summary>
    public static readonly IReadOnlyList<int> AllowedRefreshMinutes = [5, 10, 15, 30, 60];

    /// <summary>The value itself when it is one of <see cref="AllowedRefreshMinutes"/>, else null.</summary>
    public static int? NormalizeRefreshMinutes(int? minutes) =>
        minutes is { } value && AllowedRefreshMinutes.Contains(value) ? value : null;

    /// <summary>This account's own thresholds: at most one per window kind, each replacing the default
    /// of its kind. Empty means the account follows the defaults everywhere.</summary>
    public List<ThresholdOverride> ThresholdOverrides { get; set; } = [];

    /// <summary>The previous per-account block (an "own value" switch and three values). Read once on
    /// load, turned into <see cref="ThresholdOverrides"/> and cleared, so it is never written back.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("Thresholds")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LegacyThresholdValues? LegacyThresholds { get; set; }

    /// <summary>Whether the tile's own 5-hour row shows at all - independent of <see
    /// cref="Visible"/>, which hides the whole tile. History keeps recording this window either
    /// way; only the row disappears.</summary>
    public bool ShowFiveHour { get; set; } = true;

    /// <summary>Covers the weekly row only. Each <see cref="WindowKind.Other"/> row is governed on its
    /// own by <see cref="HiddenWindows"/>, since a provider can report several (Cursor's model
    /// breakdown) that a user may want to hide one at a time.</summary>
    public bool ShowWeekly { get; set; } = true;

    /// <summary>Whether this tile leaves out its history chart at Full density. The bars, numbers and
    /// states stay; the tile just gets shorter, like one that has no history yet. Default off: every
    /// chart shows.</summary>
    public bool ChartHidden { get; set; }

    /// <summary>The density this tile keeps whatever the window-wide density says: "" (follows the
    /// window), "Full" or "Mini". Only the tile menu sets it; the global density setting never
    /// changes. <see cref="Storage.SettingsStore"/> turns anything else into "" on load.</summary>
    public string DensityPin { get; set; } = "";

    /// <summary>The densities a tile can be pinned to (the names of the tile density values).</summary>
    public static readonly IReadOnlyList<string> AllowedDensityPins = ["Full", "Mini"];

    /// <summary>The canonical spelling of a density pin ("Full", "Mini"), or "" for no pin and for
    /// anything that is not a density.</summary>
    public static string NormalizeDensityPin(string? pin) =>
        AllowedDensityPins.FirstOrDefault(name => string.Equals(name, pin?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "";

    /// <summary>Whether this tile never gets the "agent is waiting" mark. Default off: every
    /// provider that can be detected is marked.</summary>
    public bool AttentionDisabled { get; set; }

    /// <summary>Whether this account gets the early notice a few days before its weekly reset when it is
    /// on track to use 70 % or less. Default on; independent of <see cref="AppSettings.NotifyUnusedQuota"/>,
    /// the tile's own notification switch still gates it.</summary>
    public bool UnusedEarlyEnabled { get; set; } = true;

    /// <summary>How many days before the weekly reset the early notice may come (1 to 6, default 2).</summary>
    public int UnusedEarlyDays { get; set; } = Services.SettingsRanges.DefaultUnusedEarlyDays;

    /// <summary>Whether this account sends a notice once an agent has been waiting for the user's
    /// answer for two minutes. Default off; only offered where the provider can report a waiting agent,
    /// works with the waiting mark switched off, the tile's own notification switch still gates it.</summary>
    public bool NotifyWaitingEnabled { get; set; }

    /// <summary>Whether this account sends a notice when the tokens of the running hour are at least three
    /// times the usual for that hour of the day over the last 14 days (see <c>UnusualUsageDetector</c>).
    /// Default off; only offered where the provider has a local token index, and the tile's own
    /// notification switch still gates it.</summary>
    public bool NotifyUnusualUsage { get; set; }

    /// <summary>Whether this account reads only what a tool already holds on this machine and never
    /// opens or reads the app's own web session. Default off. Only offered for the primary account of
    /// a provider that has a local source next to its web route; the browser profile is kept, so
    /// turning it off again resumes the web read without a new sign-in.</summary>
    public bool LocalOnly { get; set; }

    /// <summary>Whether this account is not read at all: no source is asked, nothing is recorded or
    /// notified, and its hidden browser is released at once. Default off. Unlike <see cref="Disconnected"/>
    /// it keeps the sign-in and every stored profile, so switching it back on reads again straight away.</summary>
    public bool ReadingOff { get; set; }

    /// <summary>Whether this account has a line in the tray popup. Default on. The tray icon's own
    /// number and the tooltip still count it.</summary>
    public bool ShowInTrayPopup { get; set; } = true;

    /// <summary>Whether the Claude tile shows its free API credit row (the console's grants). Default
    /// on; only meaningful for a Claude account that has a console sign-in. Off hides the row only,
    /// the console read and the header credit stay.</summary>
    public bool ShowApiGrant { get; set; } = true;

    /// <summary>Row labels (<see cref="Models.UsageWindow.Label"/>, a resource key or a literal
    /// provider-supplied name) hidden from this tile - only ever applies to <see
    /// cref="WindowKind.Other"/> rows, which is the one kind a provider can report more than one of.
    /// Empty by default: every row a provider reports starts visible.</summary>
    public List<string> HiddenWindows { get; set; } = [];

    /// <summary>Master switch for this one tile's own notifications - off suppresses both its
    /// threshold and reset balloons, whatever <see cref="ThresholdOverrides"/> and <see
    /// cref="NotifyOnResetEnabled"/> below say. Default on, same as every other notification
    /// setting.</summary>
    public bool NotificationsEnabled { get; set; } = true;

    /// <summary>This one tile's own reset-balloon switch, gated underneath both <see
    /// cref="NotificationsEnabled"/> and the global <see cref="AppSettings.NotifyOnReset"/> - default
    /// on, same as the other two.</summary>
    public bool NotifyOnResetEnabled { get; set; } = true;

    /// <summary>The plan this account was last seen on (<see cref="Services.PlanTier.Normalize"/> output),
    /// empty until a read carried one. A later read with a different plan sets <see cref="PlanChange"/>.</summary>
    public string LastPlan { get; set; } = "";

    /// <summary>The last plan change seen on this account, shown on the tile for a week unless dismissed;
    /// null when none was seen.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StoredPlanChange? PlanChange { get; set; }

    /// <summary>Set by the sign-out action (Settings.SignOut), cleared by the sign-in action
    /// (Settings.SignIn) - while true, the scheduler reads this account through no source at all (no
    /// web session, no local file, no CLI call), keyed by account so a further account of the same
    /// provider can be disconnected on its own. Never signs the underlying tool itself out - only
    /// this app stops reading it. Default false, so an existing settings.json with no such key loads
    /// every account connected.</summary>
    public bool Disconnected { get; set; }

    /// <summary>The last Claude Console balance read for this account, kept so a restart shows it at
    /// once instead of waiting for the hidden browsers. Only the balance numbers and the route that
    /// delivered them, never an id or an address; null when none was read or the account signed out.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StoredApiCredit? ApiCredit { get; set; }

    /// <summary>True once the Claude Console clearly answered that this account has no API organization
    /// (so no credit exists to read): the balance is then not read again, across restarts too, until the
    /// user signs in to the Console, refreshes by hand or signs the account out and in again. Never set
    /// by a timeout, a challenge page or any other unclear answer.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoApiOrganization { get; set; }

    /// <summary>How this tile's bars are colored: one of <see cref="BarColorModes"/>. Anything else, and
    /// a mode this provider cannot offer, reads back as Level (see <see cref="BarColorModes.Normalize"/>).</summary>
    public string BarColorMode { get; set; } = BarColorModes.Level;
}

/// <summary>One plan change as settings.json holds it (see <see cref="ProviderSettings.PlanChange"/>).</summary>
public sealed class StoredPlanChange
{
    /// <summary>How long the tile names the change.</summary>
    public static readonly TimeSpan ShowFor = TimeSpan.FromDays(1);

    public string From { get; set; } = "";

    public string To { get; set; } = "";

    public DateTimeOffset AtUtc { get; set; }

    public bool Dismissed { get; set; }

    /// <summary>Whether the tile still names this change at <paramref name="now"/>.</summary>
    public bool IsShown(DateTimeOffset now) => !Dismissed && now >= AtUtc && now - AtUtc < ShowFor;
}

/// <summary>One account's last good API credit balance as settings.json holds it (see
/// <see cref="ProviderSettings.ApiCredit"/>).</summary>
public sealed class StoredApiCredit
{
    public decimal Amount { get; set; }

    public string Currency { get; set; } = "";

    /// <summary>The free credit still listed, null when the console listed none.</summary>
    public decimal? Granted { get; set; }

    public decimal? Remaining { get; set; }

    public DateTimeOffset? NextExpiry { get; set; }

    /// <summary>When the balance was read (UTC); its age decides whether it is still shown.</summary>
    public DateTimeOffset ReadAt { get; set; }

    [System.Text.Json.Serialization.JsonConverter(typeof(ClaudeCreditRouteConverter))]
    public ClaudeCreditRoute Route { get; set; }
}

/// <summary>The ways a bar's filled part can be colored: by usage level (green, yellow, red), or split
/// by each model's or the main and subagents' share of the tokens in that window.</summary>
public static class BarColorModes
{
    public const string Level = "Level";

    public const string Agent = "Agent";

    public const string Model = "Model";

    /// <summary>The modes a provider offers, level first. Model needs a local token index; Agent also
    /// needs the index to tell main agent from subagent apart, which only Claude's session files do.</summary>
    public static IReadOnlyList<string> OfferedFor(string realProviderId) =>
        OfferedCache.GetOrAdd(realProviderId, static id =>
        {
            var modes = new List<string> { Level };
            if (Stats.ProviderCoverage.HasLocalTokenData(id))
            {
                if (id == Stats.StatsIndexer.ClaudeProviderId)
                    modes.Add(Agent);
                modes.Add(Model);
            }

            return modes.ToArray();
        });

    // The answer depends on the provider id alone and is asked for on every bar refresh.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> OfferedCache = new();

    /// <summary>The canonical spelling of <paramref name="mode"/> (case-insensitive), or Level when it is
    /// unknown or <paramref name="realProviderId"/> does not offer it.</summary>
    public static string Normalize(string? mode, string realProviderId) =>
        OfferedFor(realProviderId).FirstOrDefault(offered => string.Equals(offered, mode, StringComparison.OrdinalIgnoreCase)) ?? Level;
}

/// <summary>One own threshold of one account: it replaces the default of its window kind.</summary>
public sealed class ThresholdOverride
{
    /// <summary>A <see cref="WindowKind"/> name. A text rather than the enum so one unknown word in a
    /// hand-edited file drops this entry on load instead of refusing the whole file.</summary>
    public string Kind { get; set; } = nameof(WindowKind.FiveHour);

    public double Percent { get; set; } = AppSettings.DefaultThresholdPercent;

    public bool Enabled { get; set; } = true;

    /// <summary>The window kind <see cref="Kind"/> names, or null for a word that names none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public WindowKind? KindValue =>
        Enum.TryParse<WindowKind>(Kind, ignoreCase: true, out var kind) && Enum.IsDefined(kind) ? kind : null;
}

/// <summary>The per-account block earlier versions wrote: one switch for "own values" and the three
/// values it enabled. Only read, to build <see cref="ProviderSettings.ThresholdOverrides"/>.</summary>
public sealed class LegacyThresholdValues
{
    public bool UseCustom { get; set; }

    public double FiveHour { get; set; } = AppSettings.DefaultThresholdPercent;

    public bool FiveHourEnabled { get; set; } = true;

    public double Weekly { get; set; } = AppSettings.DefaultThresholdPercent;

    public bool WeeklyEnabled { get; set; } = true;

    public double Other { get; set; } = AppSettings.DefaultThresholdPercent;

    public bool OtherEnabled { get; set; } = true;
}

/// <summary>One PC whose token history lives in this PC's index.</summary>
public sealed class ImportedMachine
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public DateTimeOffset Imported { get; set; }

    /// <summary>The file time of the shared-folder copy these rows last came from; null when they came
    /// from a backup picked by hand. A copy in the shared folder is read again only once it is newer.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SharedCopyWritten { get; set; }
}
