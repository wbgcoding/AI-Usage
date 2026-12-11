using System.Globalization;
using System.Text;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.ViewModels;

namespace AiUsage.Storage;

/// <summary>One line of settings.ini that was not taken over: its 1-based number and its text.</summary>
public sealed record IniError(int Line, string Text);

/// <summary>
/// Every user setting as a commented text file next to settings.json. The ini holds preferences only;
/// internal state (window memory, one-time hints, update state, machine id, sign-in bindings, the token
/// window's last view) stays in settings.json alone. <see cref="Write"/> renders the file,
/// <see cref="Parse"/> lays an edited file over a settings object, keeping the old value for every line
/// it cannot use.
/// </summary>
public static class SettingsIni
{
    public const string FileName = "settings.ini";

    internal const string Header = "; AI-Usage settings. Edit, save, applied within 2 s.";

    internal const string AccountSectionPrefix = "account.";

    /// <summary>Longest comment line, the leading "; " included.</summary>
    internal const int MaxCommentLength = 90;

    /// <summary>Windows line ends, so every editor shows one key per line.</summary>
    private const string NewLine = "\r\n";

    private const string On = "on";
    private const string Off = "off";
    private const string DefaultWord = "default";

    private sealed record Key(string Name, string Comment, Func<AppSettings, string> Get, Func<AppSettings, string, bool> Set);

    /// <summary>One key of an account section. <paramref name="AppliesTo"/> (null = every account) leaves
    /// the key out of the sections of other accounts, and the reader skips it there without a
    /// complaint, so a file written before the key narrowed still loads cleanly.</summary>
    private sealed record AccountKey(
        string Name, Func<string, string> Comment, Func<ProviderSettings, string> Get, Func<ProviderSettings, string, string, AppSettings, bool> Set,
        Func<string, bool>? AppliesTo = null)
    {
        public bool Applies(string accountId) => AppliesTo?.Invoke(accountId) ?? true;
    }

    /// <summary>The accounts that can skip their web session and read local files only: the Codex
    /// account (see <c>CodexProvider.CanSkipWebSession</c>); every other account always reads its web
    /// session, so its section carries no local_only line.</summary>
    internal static bool OffersLocalOnly(string accountId) => accountId == "codex";

    // Declared before the key tables: static fields initialize in text order.
    private static readonly string[] ThresholdKeyNames = ["threshold_5h", "threshold_week", "threshold_other"];

    private static readonly string[] ThemeOrder =
        [nameof(AppTheme.System), nameof(AppTheme.Nebula), nameof(AppTheme.Terminal), nameof(AppTheme.Dark), nameof(AppTheme.Light)];

    /// <summary>Keys of settings that no longer exist: a file written before their removal still loads
    /// without a complaint, and the next write leaves them out.</summary>
    private static readonly (string Section, string Name)[] RetiredKeys =
        [("general", "auto_install_updates"), ("stats", "weekly_csv"), ("stats", "weekly_csv_day"), ("stats", "weekly_csv_hour"), ("stats", "weekly_csv_folder"),
         ("window", "attention_mark"), ("window", "attention_max_age_minutes"), ("notifications", "notify_before_reset")];

    private static readonly (string Name, Key[] Keys)[] Sections =
    [
        ("general",
        [
            new("language", "Display language: " + string.Join(", ", LocalizationService.Languages.Select(l => l.Code)),
                s => s.Language, (s, v) => SetChoice(v, LocalizationService.Languages.Select(l => l.Code), x => s.Language = x)),
            new("theme", "Color theme: " + string.Join(", ", ThemeOrder),
                s => s.Theme, (s, v) => SetChoice(v, ThemeOrder, x => s.Theme = x)),
            new("mica", "Windows 11 Mica background in the System theme: on or off",
                s => Flag(s.MicaEnabled), (s, v) => SetFlag(v, x => s.MicaEnabled = x)),
            new("autostart", "Start with Windows: on or off",
                s => Flag(s.Autostart), (s, v) => SetFlag(v, x => s.Autostart = x)),
            new("check_for_updates", "Look for a newer version once a day: on or off",
                s => Flag(s.CheckForUpdates), (s, v) => SetFlag(v, x => s.CheckForUpdates = x)),
            new("save_energy_on_battery", "On battery read half as often, local files only in energy saver: on or off",
                s => Flag(s.SaveEnergyOnBattery), (s, v) => SetFlag(v, x => s.SaveEnergyOnBattery = x)),
            new("refresh_seconds", $"How often local files are read, in seconds: {SettingsRanges.MinRefreshSeconds} to {SettingsRanges.MaxRefreshSeconds}",
                s => Number(s.RefreshSeconds),
                (s, v) => SetInt(v, SettingsRanges.MinRefreshSeconds, SettingsRanges.MaxRefreshSeconds, x => s.RefreshSeconds = x)),
            new("remote_refresh_minutes", $"How often web sources are read, in minutes: {SettingsRanges.MinRemoteRefreshMinutes} to {SettingsRanges.MaxRemoteRefreshMinutes}",
                s => Number(s.RemoteRefreshMinutes),
                (s, v) => SetInt(v, SettingsRanges.MinRemoteRefreshMinutes, SettingsRanges.MaxRemoteRefreshMinutes, x => s.RemoteRefreshMinutes = x)),
            new("hidden_refresh_minutes", "Minutes between reads while out of sight: " + string.Join(", ", HiddenRefresh.AllowedMinutes) + " (0 = normal pace)",
                s => Number(s.HiddenRefreshMinutes), (s, v) => SetIntChoice(v, HiddenRefresh.AllowedMinutes, x => s.HiddenRefreshMinutes = x)),
            new("history_days", $"Days of usage history kept: {SettingsRanges.RetentionRungsDays[0]} to {SettingsRanges.RetentionRungsDays[^1]}, snapped to the nearest step",
                s => Number(s.HistoryRetentionDays),
                (s, v) => SetInt(v, SettingsRanges.RetentionRungsDays[0], SettingsRanges.RetentionRungsDays[^1], x => s.HistoryRetentionDays = SettingsRanges.SnapRetentionDays(x))),
            new("tooltips", "Explanations when the mouse rests on a control: on or off",
                s => Flag(s.ShowTooltips), (s, v) => SetFlag(v, x => s.ShowTooltips = x)),
            new("hotkey_enabled", "Keyboard shortcut that brings the widget forward: on or off",
                s => Flag(s.HotkeyEnabled), (s, v) => SetFlag(v, x => s.HotkeyEnabled = x)),
            new("hotkey", "The shortcut, for example Ctrl+Alt+U (Ctrl, Alt or Win plus a key)",
                s => s.Hotkey, SetHotkey),
            new("tray_account", "Whose usage the tray icon shows: Auto or an account id (claude, claude#2)",
                s => s.TrayProvider, SetTrayAccount),
            new("tray_window", "Which window the tray icon shows: Auto, FiveHour, Weekly, Other or Label:<window name>",
                s => s.TrayWindow, SetTrayWindow),
        ]),
        ("window",
        [
            new("layout", "Tiles below each other or side by side: Vertical or Horizontal",
                s => s.Layout, (s, v) => SetChoice(v, ["Vertical", "Horizontal"], x => s.Layout = x)),
            new("window_level", "Window level: " + string.Join(", ", WindowLayers.All) + " (on top, mouse clicks through)",
                s => WindowLayers.Normalize(s.WindowLayer), (s, v) => SetChoice(v, WindowLayers.All, x => s.WindowLayer = x)),
            new("taskbar_button", "Taskbar button: " + string.Join(", ", TaskbarButtonPolicy.All) + " (Auto: only while the window level is Normal)",
                s => TaskbarButtonPolicy.Normalize(s.TaskbarButton).ToLowerInvariant(), (s, v) => SetChoice(v, TaskbarButtonPolicy.All, x => s.TaskbarButton = x)),
            new("zoom", "Widget size in percent: " + string.Join(", ", WindowZoom.AllowedPercents),
                s => Number(s.ZoomPercent), (s, v) => SetIntChoice(v, WindowZoom.AllowedPercents, x => s.ZoomPercent = x)),
            new("density", "Tile detail: Auto, " + string.Join(", ", Enum.GetNames<TileDensity>()),
                s => s.TileDensity, (s, v) => SetChoice(v, ["Auto", .. Enum.GetNames<TileDensity>()], x => s.TileDensity = x)),
            new("tile_order", "Tile order: Custom (as arranged) or ByUsage (fullest first)",
                s => s.TileOrderMode, (s, v) => SetChoice(v, ["Custom", "ByUsage"], x => s.TileOrderMode = x)),
            new("hide_provider_action", "Hide in a tile's menu: ask, hide (the tile only) or stop (also stop reading)",
                s => HideProviderActions.ToIni(s.HideProviderAction), SetHideProviderAction),
            new("hide_on_fullscreen", "Step aside while a full-screen program runs: on or off",
                s => Flag(s.HideOnFullscreen), (s, v) => SetFlag(v, x => s.HideOnFullscreen = x)),
            new("day_grid", "Show the day overview tile: on or off",
                s => Flag(DayGrid(s).Visible), (s, v) => SetFlag(v, x => DayGrid(s).Visible = x)),
            new("day_grid_order", "Position of the day overview tile, lower comes first: 0 or more",
                s => Number(DayGrid(s).Order), (s, v) => SetInt(v, -1, 999, x => DayGrid(s).Order = x)),
            new("chart_range", "Time span of the tile charts: Day, Week, Month, Year or All",
                s => s.ChartRange, (s, v) => SetChoice(v, ["Day", "Week", "Month", "Year", "All"], x => s.ChartRange = x)),
            new("previous_week_line", "Faint line of last week behind the tile chart: on or off",
                s => Flag(s.ShowPreviousWeekLine), (s, v) => SetFlag(v, x => s.ShowPreviousWeekLine = x)),
            new("pace_marker", "Tick on each bar for the share of the window that has passed: on or off",
                s => Flag(s.ShowPaceMarker), (s, v) => SetFlag(v, x => s.ShowPaceMarker = x)),
            new("pace_below_hint", "Bar tooltip says when usage is below that share: on or off",
                s => Flag(s.ShowPaceBelowHint), (s, v) => SetFlag(v, x => s.ShowPaceBelowHint = x)),
            new("tile_token_cost", "API value of the tokens next to the token count on a tile: on or off",
                s => Flag(s.ShowTileTokenCost), (s, v) => SetFlag(v, x => s.ShowTileTokenCost = x)),
        ]),
        ("notifications",
        [
            new("threshold_5h", $"Default alert for 5-hour windows, in percent: {Range} or off",
                s => Threshold(s.DefaultThreshold, s.DefaultThresholdEnabled),
                (s, v) => SetThreshold(v, (p, e) => { s.DefaultThreshold = p ?? s.DefaultThreshold; s.DefaultThresholdEnabled = e; })),
            new("threshold_week", $"Default alert for weekly windows, in percent: {Range} or off",
                s => Threshold(s.DefaultThresholdWeekly, s.DefaultThresholdWeeklyEnabled),
                (s, v) => SetThreshold(v, (p, e) => { s.DefaultThresholdWeekly = p ?? s.DefaultThresholdWeekly; s.DefaultThresholdWeeklyEnabled = e; })),
            new("threshold_other", $"Default alert for other windows (model or monthly limits), in percent: {Range} or off",
                s => Threshold(s.DefaultThresholdOther, s.DefaultThresholdOtherEnabled),
                (s, v) => SetThreshold(v, (p, e) => { s.DefaultThresholdOther = p ?? s.DefaultThresholdOther; s.DefaultThresholdOtherEnabled = e; })),
            new("notify_on_reset", "Tell when a full window is free again: on or off",
                s => Flag(s.NotifyOnReset), (s, v) => SetFlag(v, x => s.NotifyOnReset = x)),
            new("notify_unused_quota", "Tell twelve hours before the weekly reset when at least 40 % is still unused: on or off",
                s => Flag(s.NotifyUnusedQuota), (s, v) => SetFlag(v, x => s.NotifyUnusedQuota = x)),
            new("forecast_alert", "Warn when a window is about to fill up: on or off",
                s => Flag(s.ForecastAlertEnabled), (s, v) => SetFlag(v, x => s.ForecastAlertEnabled = x)),
            new("forecast_lead_minutes", "Minutes of warning before it fills: " + string.Join(", ", AppSettings.ForecastLeadChoices),
                s => Number(s.ForecastLeadMinutes), (s, v) => SetIntChoice(v, AppSettings.ForecastLeadChoices, x => s.ForecastLeadMinutes = x)),
            new("limit_reached_alert", "Tell when a window reaches 100 %: on or off",
                s => Flag(s.LimitReachedAlertEnabled), (s, v) => SetFlag(v, x => s.LimitReachedAlertEnabled = x)),
            new("quiet_hours", "No notifications during the quiet hours below: on or off",
                s => Flag(s.QuietHoursEnabled), (s, v) => SetFlag(v, x => s.QuietHoursEnabled = x)),
            new("quiet_from", "Quiet hours start, 24-hour clock: HH:mm",
                s => s.QuietHoursStart, (s, v) => SetTime(v, x => s.QuietHoursStart = x)),
            new("quiet_to", "Quiet hours end, 24-hour clock: HH:mm",
                s => s.QuietHoursEnd, (s, v) => SetTime(v, x => s.QuietHoursEnd = x)),
            new("all_days", "Notifications on every day: on, or off to keep quiet_days silent",
                s => Flag(s.AllDaysAllowed), (s, v) => SetFlag(v, x => s.AllDaysAllowed = x)),
            new("quiet_days", "Days without notifications while all_days is off, e.g. Saturday; Sunday",
                s => List(s.QuietDays), SetQuietDays),
        ]),
        ("stats",
        [
            new("cost_estimate", "Show what the tokens would cost at API list prices: on or off",
                s => Flag(s.ShowCostEstimate), (s, v) => SetFlag(v, x => s.ShowCostEstimate = x)),
            new("currency", "Cost currency: " + string.Join(", ", Enum.GetNames<CostCurrency>()) + " (Auto = the region's)",
                s => s.CostCurrency.ToString(), (s, v) => SetChoice(v, Enum.GetNames<CostCurrency>(), x => s.CostCurrency = Enum.Parse<CostCurrency>(x))),
            new("open_range", "Token window opens on: Last (as left), " + string.Join(", ", StatsDisplayChoices.OpenRanges),
                s => s.StatsOpenRange.Length == 0 ? "Last" : s.StatsOpenRange,
                (s, v) => SetChoice(v, ["Last", .. StatsDisplayChoices.OpenRanges], x => s.StatsOpenRange = x == "Last" ? "" : x)),
            new("week_start", "First weekday in the token window: System, Monday or Sunday",
                s => s.StatsWeekStart.Length == 0 ? "System" : s.StatsWeekStart,
                (s, v) => SetChoice(v, ["System", "Monday", "Sunday"], x => s.StatsWeekStart = x == "System" ? "" : x)),
            new("hidden_sections", "Hidden: " + string.Join(" ", StatsDisplayChoices.Sections.Select(x => x.Key)),
                s => List(s.StatsHiddenSections), SetHiddenSections),
            new("weekly_copy", "Copy the token index once a week into the data folder: on or off",
                s => Flag(s.StatsWeeklyCopy), (s, v) => SetFlag(v, x => s.StatsWeeklyCopy = x)),
            new("extra_folders", "More folders of Claude session files to read, separated by ;",
                s => List(s.StatsExtraFolders), SetExtraFolders),
            new("shared_folder", "Folder shared with other PCs for the token history (empty = off)",
                s => s.SharedFolder, (s, v) => SetFolder(v, x => s.SharedFolder = x)),
        ]),
    ];

    private static readonly AccountKey[] AccountKeys =
    [
        new("show", _ => "Show this tile: on or off",
            p => Flag(p.Visible), (p, _, v, _) => SetFlag(v, x => p.Visible = x)),
        new("order", _ => "Tile position, lower comes first: 0 or more",
            p => Number(p.Order), (p, _, v, _) => SetInt(v, -1, 999, x => p.Order = x)),
        new("name", _ => $"Own name shown after the provider name, up to {ProviderSettings.MaxAccountNameLength} characters",
            p => OneLine(p.AccountName), (p, _, v, _) => { p.AccountName = ProviderSettings.NormalizeAccountName(v); return true; }),
        new("reading", _ => "Read this account at all: on or off (off keeps the sign-in)",
            p => Flag(!p.ReadingOff), (p, _, v, _) => SetFlag(v, x => p.ReadingOff = !x)),
        new("local_only", _ => "Read only what is on this PC, never the web sign-in: on or off",
            p => Flag(p.LocalOnly), (p, _, v, _) => SetFlag(v, x => p.LocalOnly = x), OffersLocalOnly),
        new("refresh_minutes", _ => "Read at most every: default (as in general) or " + string.Join(", ", ProviderSettings.AllowedRefreshMinutes) + " minutes",
            p => p.RefreshMinutes is { } m ? Number(m) : DefaultWord, SetRefreshMinutes),
        new("five_hour_row", _ => "Show the 5-hour row: on or off",
            p => Flag(p.ShowFiveHour), (p, _, v, _) => SetFlag(v, x => p.ShowFiveHour = x)),
        new("weekly_row", _ => "Show the weekly row: on or off",
            p => Flag(p.ShowWeekly), (p, _, v, _) => SetFlag(v, x => p.ShowWeekly = x)),
        new("hidden_windows", _ => "Other rows hidden on this tile, by their name, separated by ;",
            p => List(p.HiddenWindows), (p, _, v, _) => { p.HiddenWindows = SplitList(v); return true; }),
        new("chart", _ => "Show the history chart on this tile: on or off",
            p => Flag(!p.ChartHidden), (p, _, v, _) => SetFlag(v, x => p.ChartHidden = !x)),
        new("density", _ => "Density of this tile: " + DefaultWord + " (as in general) or " + string.Join(", ", ProviderSettings.AllowedDensityPins),
            p => p.DensityPin.Length == 0 ? DefaultWord : p.DensityPin,
            (p, _, v, _) => SetChoice(v, [DefaultWord, .. ProviderSettings.AllowedDensityPins],
                x => p.DensityPin = ProviderSettings.NormalizeDensityPin(x))),
        new("attention_mark", _ => "Mark this tile when its agent waits for you: on or off",
            p => Flag(!p.AttentionDisabled), (p, _, v, _) => SetFlag(v, x => p.AttentionDisabled = !x)),
        new("unused_early", _ => "Early notice a few days before the weekly reset when little will be used: on or off",
            p => Flag(p.UnusedEarlyEnabled), (p, _, v, _) => SetFlag(v, x => p.UnusedEarlyEnabled = x)),
        new("unused_early_days", _ => $"Days before the weekly reset for that notice: {SettingsRanges.MinUnusedEarlyDays} to {SettingsRanges.MaxUnusedEarlyDays}",
            p => Number(p.UnusedEarlyDays),
            (p, _, v, _) => SetInt(v, SettingsRanges.MinUnusedEarlyDays, SettingsRanges.MaxUnusedEarlyDays, x => p.UnusedEarlyDays = x)),
        new("notify_waiting", _ => "Tell when an agent has waited two minutes for your answer: on or off",
            p => Flag(p.NotifyWaitingEnabled), (p, _, v, _) => SetFlag(v, x => p.NotifyWaitingEnabled = x)),
        new("notify_unusual", _ => "Tell when the tokens of an hour are far above the usual for that hour: on or off",
            p => Flag(p.NotifyUnusualUsage), (p, _, v, _) => SetFlag(v, x => p.NotifyUnusualUsage = x)),
        new("tray_popup", _ => "Show this account in the tray popup: on or off",
            p => Flag(p.ShowInTrayPopup), (p, _, v, _) => SetFlag(v, x => p.ShowInTrayPopup = x)),
        new("api_grant_row", _ => "Show the free API credit row on this Claude tile: on or off",
            p => Flag(p.ShowApiGrant), (p, _, v, _) => SetFlag(v, x => p.ShowApiGrant = x)),
        new("bar_color", key => "Bar color by: " + string.Join(", ", BarColorModes.OfferedFor(ProviderRegistry.BaseProviderId(key))),
            p => p.BarColorMode,
            (p, key, v, _) => SetChoice(v, BarColorModes.OfferedFor(ProviderRegistry.BaseProviderId(key)), x => p.BarColorMode = x)),
        new("notifications", _ => "Notifications of this account, all windows: on or off",
            p => Flag(p.NotificationsEnabled), (p, _, v, _) => SetFlag(v, x => p.NotificationsEnabled = x)),
        new("notify_on_reset", _ => "Tell when a window of this account is free again: on or off",
            p => Flag(p.NotifyOnResetEnabled), (p, _, v, _) => SetFlag(v, x => p.NotifyOnResetEnabled = x)),
        ThresholdKey("threshold_5h", WindowKind.FiveHour, "5-hour window"),
        ThresholdKey("threshold_week", WindowKind.Weekly, "weekly window"),
        ThresholdKey("threshold_other", WindowKind.Other, "other windows"),
    ];

    private static string Range => $"{SettingsRanges.MinThresholdPercent:0} to {SettingsRanges.MaxThresholdPercent:0}";

    /// <summary>Every key the file can hold, section by section, for the tests.</summary>
    internal static IEnumerable<(string Section, string Key)> GeneralKeys =>
        Sections.SelectMany(section => section.Keys.Select(key => (section.Name, key.Name)));

    internal static IEnumerable<string> AccountKeyNames => AccountKeys.Select(key => key.Name);

    /// <summary>The account sections the file lists: every account and provider entry except the day grid.</summary>
    private static IEnumerable<string> AccountIds(AppSettings settings) =>
        settings.Providers
            .Where(entry => entry.Key != AppSettings.DayGridTileId)
            .OrderBy(entry => entry.Value.Order < 0 ? int.MaxValue : entry.Value.Order)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => entry.Key);

    /// <summary>The whole file for <paramref name="settings"/>: a header, then per key one comment line
    /// and the key itself.</summary>
    public static string Write(AppSettings settings)
    {
        var text = new StringBuilder();
        text.Append(Header).Append(NewLine);
        foreach (var (name, keys) in Sections)
        {
            text.Append(NewLine).Append('[').Append(name).Append(']').Append(NewLine);
            foreach (var key in keys)
                AppendKey(text, key.Comment, key.Name, key.Get(settings));
        }

        foreach (var id in AccountIds(settings))
        {
            var provider = settings.Providers[id];
            text.Append(NewLine).Append('[').Append(AccountSectionPrefix).Append(id).Append(']').Append(NewLine);
            foreach (var key in AccountKeys.Where(key => key.Applies(id)))
                AppendKey(text, key.Comment(id), key.Name, key.Get(provider));
        }

        return text.ToString();
    }

    private static void AppendKey(StringBuilder text, string comment, string name, string value) =>
        text.Append("; ").Append(comment).Append(NewLine).Append(name).Append(" = ").Append(OneLine(value)).Append(NewLine);

    /// <summary>Lays <paramref name="text"/> over <paramref name="target"/>. A line that cannot be used
    /// (unknown section or key, a value outside the allowed ones) changes nothing and is returned; a
    /// key the file leaves out keeps its value, except an account's thresholds, where a missing key
    /// means that window follows the default again.</summary>
    public static IReadOnlyList<IniError> Parse(string text, AppSettings target)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(target);

        var errors = new List<IniError>();
        string? section = null;
        var sectionKnown = false;
        ProviderSettings? account = null;
        string? accountId = null;
        var thresholdsSeen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var lines = text.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim().TrimStart('\uFEFF');
            var number = index + 1;
            if (line.Length == 0 || line[0] is ';' or '#')
                continue;

            if (line[0] == '[')
            {
                section = line.EndsWith(']') ? line[1..^1].Trim() : null;
                account = null;
                accountId = null;
                sectionKnown = section is not null && Sections.Any(s => string.Equals(s.Name, section, StringComparison.OrdinalIgnoreCase));
                if (!sectionKnown && section is not null && section.StartsWith(AccountSectionPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var id = section[AccountSectionPrefix.Length..].Trim();
                    var match = target.Providers.Keys.FirstOrDefault(k => k != AppSettings.DayGridTileId && string.Equals(k, id, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        sectionKnown = true;
                        accountId = match;
                        account = target.Providers[match];
                        thresholdsSeen.TryAdd(match, new HashSet<string>(StringComparer.Ordinal));
                    }
                }

                if (!sectionKnown)
                    errors.Add(new IniError(number, line));
                continue;
            }

            // Lines under a section that was already reported are skipped quietly.
            if (section is not null && !sectionKnown)
                continue;

            var equals = line.IndexOf('=');
            if (equals <= 0 || section is null)
            {
                errors.Add(new IniError(number, line));
                continue;
            }

            var name = line[..equals].Trim().ToLowerInvariant();
            var value = line[(equals + 1)..].Trim();
            bool taken;
            if (account is not null && accountId is not null)
            {
                var key = AccountKeys.FirstOrDefault(k => k.Name == name);
                if (key is not null && ThresholdKeyNames.Contains(name))
                    thresholdsSeen[accountId].Add(name);
                taken = key is not null && (!key.Applies(accountId) || key.Set(account, accountId, value, target));
            }
            else
            {
                var keys = Sections.First(s => string.Equals(s.Name, section, StringComparison.OrdinalIgnoreCase)).Keys;
                var key = keys.FirstOrDefault(k => k.Name == name);
                taken = key is not null
                    ? key.Set(target, value)
                    : RetiredKeys.Any(r => r.Name == name && string.Equals(r.Section, section, StringComparison.OrdinalIgnoreCase));
            }

            if (!taken)
                errors.Add(new IniError(number, line));
        }

        // A threshold key the account section leaves out: that window follows the default again.
        foreach (var (id, seen) in thresholdsSeen)
        {
            var provider = target.Providers[id];
            for (var i = 0; i < ThresholdKeyNames.Length; i++)
            {
                if (!seen.Contains(ThresholdKeyNames[i]))
                    provider.ThresholdOverrides.RemoveAll(o => o.KindValue == (WindowKind)i);
            }
        }

        // A chart range longer than the history kept falls back to the longest range that history
        // still covers, as when the retention is shortened in the Settings window.
        if (SettingsRanges.AvailableChartRanges(target.HistoryRetentionDays).All(option => option.Value != target.ChartRange))
            target.ChartRange = SettingsRanges.ChartRangeFitting(target.ChartRange, target.HistoryRetentionDays);

        return errors;
    }

    private static AccountKey ThresholdKey(string name, WindowKind kind, string label) =>
        new(name, _ => $"Own alert for the {label}: default, off or {Range}",
            p => p.ThresholdOverrides.FirstOrDefault(o => o.KindValue == kind) is { } own ? Threshold(own.Percent, own.Enabled) : DefaultWord,
            (p, _, v, settings) => SetOverride(p, kind, v, settings));

    private static bool SetOverride(ProviderSettings provider, WindowKind kind, string value, AppSettings settings)
    {
        if (string.Equals(value, DefaultWord, StringComparison.OrdinalIgnoreCase))
        {
            provider.ThresholdOverrides.RemoveAll(o => o.KindValue == kind);
            return true;
        }

        return SetThreshold(value, (percent, enabled) =>
        {
            var own = provider.ThresholdOverrides.FirstOrDefault(o => o.KindValue == kind);
            if (own is null)
            {
                own = new ThresholdOverride
                {
                    Kind = kind.ToString(),
                    Percent = kind switch
                    {
                        WindowKind.Weekly => settings.DefaultThresholdWeekly,
                        WindowKind.Other => settings.DefaultThresholdOther,
                        _ => settings.DefaultThreshold,
                    },
                };
                provider.ThresholdOverrides.Add(own);
            }

            own.Percent = percent ?? own.Percent;
            own.Enabled = enabled;
        });
    }

    private static string Flag(bool value) => value ? On : Off;

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Threshold(double percent, bool enabled) =>
        enabled ? percent.ToString("0.##", CultureInfo.InvariantCulture) : Off;

    private static string List(IEnumerable<string> items) => string.Join("; ", items.Select(OneLine));

    /// <summary>A value always stays on its own line: control characters become spaces.</summary>
    private static string OneLine(string? value) =>
        new((value ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static List<string> SplitList(string value) =>
        [.. value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static ProviderSettings DayGrid(AppSettings settings)
    {
        if (!settings.Providers.TryGetValue(AppSettings.DayGridTileId, out var grid))
            settings.Providers[AppSettings.DayGridTileId] = grid = new ProviderSettings { Visible = false };
        return grid;
    }

    private static bool SetFlag(string value, Action<bool> set)
    {
        switch (value.ToLowerInvariant())
        {
            case On or "true" or "yes" or "1":
                set(true);
                return true;
            case Off or "false" or "no" or "0":
                set(false);
                return true;
            default:
                return false;
        }
    }

    private static bool SetChoice(string value, IEnumerable<string> allowed, Action<string> set)
    {
        var match = allowed.FirstOrDefault(choice => string.Equals(choice, value, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return false;
        set(match);
        return true;
    }

    private static bool TryInt(string value, out int number) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);

    private static bool SetInt(string value, int min, int max, Action<int> set)
    {
        if (!TryInt(value, out var number) || number < min || number > max)
            return false;
        set(number);
        return true;
    }

    private static bool SetIntChoice(string value, IEnumerable<int> allowed, Action<int> set)
    {
        if (!TryInt(value, out var number) || !allowed.Contains(number))
            return false;
        set(number);
        return true;
    }

    /// <summary>"off" switches the alert off and keeps its percentage; a number in range sets it and
    /// switches it on.</summary>
    private static bool SetThreshold(string value, Action<double?, bool> set)
    {
        if (string.Equals(value, Off, StringComparison.OrdinalIgnoreCase))
        {
            set(null, false);
            return true;
        }

        var number = value.TrimEnd('%').Trim();
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)
            || !double.IsFinite(percent)
            || percent < SettingsRanges.MinThresholdPercent || percent > SettingsRanges.MaxThresholdPercent)
            return false;

        set(percent, true);
        return true;
    }

    private static bool SetTime(string value, Action<string> set)
    {
        if (!TimeOnly.TryParseExact(value, ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return false;
        set(time.ToString("HH:mm", CultureInfo.InvariantCulture));
        return true;
    }

    private static bool SetHotkey(AppSettings settings, string value)
    {
        if (!GlobalHotkey.TryParse(value, out var modifiers, out var key))
            return false;
        settings.Hotkey = GlobalHotkey.Format(modifiers, key);
        return true;
    }

    // A named window ("Label:Opus") is what the tray menu stores for a provider window without a
    // fixed kind, so the value this file itself writes for it must read back.
    private static bool SetTrayWindow(AppSettings settings, string value)
    {
        var prefix = MainViewModel.TrayWindowLabelPrefix;
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var label = value[prefix.Length..].Trim();
            if (label.Length == 0)
                return false;
            settings.TrayWindow = prefix + label;
            return true;
        }
        return SetChoice(value, ["Auto", .. Enum.GetNames<WindowKind>()], x => settings.TrayWindow = x);
    }

    private static bool SetHideProviderAction(AppSettings settings, string value)
    {
        var action = HideProviderActions.FromIni(value);
        if (action is null)
            return false;
        settings.HideProviderAction = action;
        return true;
    }

    private static bool SetTrayAccount(AppSettings settings, string value)
    {
        if (string.Equals(value, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            settings.TrayProvider = "Auto";
            return true;
        }

        var match = settings.Providers.Keys.FirstOrDefault(k => k != AppSettings.DayGridTileId && string.Equals(k, value, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return false;
        settings.TrayProvider = match;
        return true;
    }

    private static bool SetQuietDays(AppSettings settings, string value)
    {
        var days = SplitList(value);
        var normalized = QuietHours.NormalizeDays(days);
        if (normalized.Count != days.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            return false;
        settings.QuietDays = normalized;
        return true;
    }

    private static bool SetHiddenSections(AppSettings settings, string value)
    {
        var keys = SplitList(value).Select(key => key.ToLowerInvariant()).ToList();
        var normalized = StatsDisplayChoices.NormalizeHiddenSections(keys);
        if (normalized.Count != keys.Distinct().Count())
            return false;
        settings.StatsHiddenSections = normalized;
        return true;
    }

    private static bool SetFolder(string value, Action<string> set)
    {
        if (value.Length > 0 && !Path.IsPathFullyQualified(value))
            return false;
        set(value);
        return true;
    }

    private static bool SetExtraFolders(AppSettings settings, string value)
    {
        var folders = SplitList(value);
        if (folders.Any(folder => !Path.IsPathFullyQualified(folder)))
            return false;
        settings.StatsExtraFolders = [.. folders.Distinct(StringComparer.OrdinalIgnoreCase)];
        return true;
    }

    private static bool SetRefreshMinutes(ProviderSettings provider, string accountId, string value, AppSettings settings)
    {
        if (string.Equals(value, DefaultWord, StringComparison.OrdinalIgnoreCase))
        {
            provider.RefreshMinutes = null;
            return true;
        }

        return SetIntChoice(value, ProviderSettings.AllowedRefreshMinutes, minutes => provider.RefreshMinutes = minutes);
    }
}
