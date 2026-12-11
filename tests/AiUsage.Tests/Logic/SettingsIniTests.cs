using System.Reflection;
using System.Text.Json.Serialization;
using AiUsage.Models;
using AiUsage.Storage;
using AiUsage.ViewModels;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class SettingsIniTests
{
    /// <summary>Settings that are preferences but live elsewhere in the file: the day grid tile is a
    /// provider entry shown as two window keys.</summary>
    private static readonly string[] AppSettingsInIni =
    [
        nameof(AppSettings.StatsWeeklyCopy), nameof(AppSettings.StatsExtraFolders),
        nameof(AppSettings.SharedFolder), nameof(AppSettings.StatsOpenRange), nameof(AppSettings.StatsWeekStart), nameof(AppSettings.StatsHiddenSections),
        nameof(AppSettings.RefreshSeconds), nameof(AppSettings.RemoteRefreshMinutes), nameof(AppSettings.HiddenRefreshMinutes), nameof(AppSettings.WindowLayer),
        nameof(AppSettings.TaskbarButton), nameof(AppSettings.HideProviderAction), nameof(AppSettings.HideOnFullscreen), nameof(AppSettings.ZoomPercent), nameof(AppSettings.Layout), nameof(AppSettings.Theme),
        nameof(AppSettings.MicaEnabled), nameof(AppSettings.Language), nameof(AppSettings.Autostart),
        nameof(AppSettings.HistoryRetentionDays), nameof(AppSettings.ChartRange), nameof(AppSettings.ShowPreviousWeekLine),
        nameof(AppSettings.ShowPaceMarker), nameof(AppSettings.ShowPaceBelowHint), nameof(AppSettings.ShowCostEstimate),
        nameof(AppSettings.CostCurrency), nameof(AppSettings.ShowTooltips), nameof(AppSettings.TileDensity),
        nameof(AppSettings.TileOrderMode), nameof(AppSettings.TrayProvider), nameof(AppSettings.TrayWindow),
        nameof(AppSettings.DefaultThreshold), nameof(AppSettings.DefaultThresholdEnabled), nameof(AppSettings.DefaultThresholdWeekly),
        nameof(AppSettings.DefaultThresholdWeeklyEnabled), nameof(AppSettings.DefaultThresholdOther),
        nameof(AppSettings.DefaultThresholdOtherEnabled), nameof(AppSettings.NotifyOnReset), nameof(AppSettings.ForecastAlertEnabled),
        nameof(AppSettings.ForecastLeadMinutes), nameof(AppSettings.LimitReachedAlertEnabled),
        nameof(AppSettings.QuietHoursEnabled), nameof(AppSettings.QuietHoursStart),
        nameof(AppSettings.QuietHoursEnd), nameof(AppSettings.AllDaysAllowed), nameof(AppSettings.QuietDays),
        nameof(AppSettings.HotkeyEnabled), nameof(AppSettings.Hotkey), nameof(AppSettings.ShowTileTokenCost),
        nameof(AppSettings.NotifyUnusedQuota), nameof(AppSettings.CheckForUpdates), nameof(AppSettings.SaveEnergyOnBattery),
        nameof(AppSettings.Providers),
    ];

    /// <summary>Internal state, never a choice the user makes: stays in settings.json only.</summary>
    private static readonly string[] AppSettingsInternal =
    [
        nameof(AppSettings.SchemaVersion), nameof(AppSettings.IniHash), nameof(AppSettings.MachineId), nameof(AppSettings.ImportedMachines),
        nameof(AppSettings.DayGridShownOnce), nameof(AppSettings.TrayHintShown), nameof(AppSettings.WelcomeShown),
        nameof(AppSettings.StatusLineProviders), nameof(AppSettings.StatusLineHidden), nameof(AppSettings.StatusLineOneLine),
        nameof(AppSettings.ClickThroughHintShown), nameof(AppSettings.WebUsagePaths), nameof(AppSettings.LastUpdateCheckUtc),
        nameof(AppSettings.KnownLatestTag), nameof(AppSettings.KnownLatestUrl), nameof(AppSettings.AlertsMutedUntil),
        nameof(AppSettings.StatsSectionsCollapsed), nameof(AppSettings.StatsProjectNames), nameof(AppSettings.StatsProjectMerges),
        nameof(AppSettings.StatsSectionLayout), nameof(AppSettings.StatsRange), nameof(AppSettings.StatsGrouping),
        nameof(AppSettings.StatsColorBy), nameof(AppSettings.StatsProvider), nameof(AppSettings.StatsCustomFrom),
        nameof(AppSettings.StatsCustomTo), nameof(AppSettings.Window), nameof(AppSettings.Accounts),
        nameof(AppSettings.CopilotAccountLogins), nameof(AppSettings.LegacyAlwaysOnTop), nameof(AppSettings.LegacyQuietWeekend),
        nameof(AppSettings.LegacyClickThrough), nameof(AppSettings.LegacyStatsPerDayView), nameof(AppSettings.LegacyShowAttentionMark),
    ];

    private static readonly string[] ProviderSettingsInIni =
    [
        nameof(ProviderSettings.Visible), nameof(ProviderSettings.Order), nameof(ProviderSettings.AccountName),
        nameof(ProviderSettings.RefreshMinutes), nameof(ProviderSettings.ThresholdOverrides), nameof(ProviderSettings.ShowFiveHour),
        nameof(ProviderSettings.ShowWeekly), nameof(ProviderSettings.ChartHidden), nameof(ProviderSettings.DensityPin), nameof(ProviderSettings.AttentionDisabled),
        nameof(ProviderSettings.LocalOnly), nameof(ProviderSettings.ReadingOff), nameof(ProviderSettings.ShowInTrayPopup), nameof(ProviderSettings.HiddenWindows),
        nameof(ProviderSettings.NotificationsEnabled), nameof(ProviderSettings.NotifyOnResetEnabled), nameof(ProviderSettings.BarColorMode),
        nameof(ProviderSettings.UnusedEarlyEnabled), nameof(ProviderSettings.UnusedEarlyDays), nameof(ProviderSettings.NotifyWaitingEnabled),
        nameof(ProviderSettings.NotifyUnusualUsage), nameof(ProviderSettings.ShowApiGrant),
    ];

    private static readonly string[] ProviderSettingsInternal =
    [
        nameof(ProviderSettings.LegacyThresholds), nameof(ProviderSettings.LastPlan), nameof(ProviderSettings.PlanChange),
        nameof(ProviderSettings.Disconnected), nameof(ProviderSettings.ApiCredit), nameof(ProviderSettings.NoApiOrganization), nameof(ProviderSettings.AccountNameIsAuto),
    ];

    /// <summary>A valid value other than the default for many keys, set through the file itself.</summary>
    private static readonly (string Section, string Key, string Value)[] Edits =
    [
        ("general", "language", "de"),
        ("general", "theme", "Dark"),
        ("general", "mica", "off"),
        ("general", "check_for_updates", "off"),
        ("general", "refresh_seconds", "45"),
        ("general", "tooltips", "off"),
        ("general", "hotkey_enabled", "on"),
        ("general", "hotkey", "Ctrl+Alt+K"),
        ("window", "layout", "Horizontal"),
        ("window", "zoom", "125"),
        ("window", "taskbar_button", "hide"),
        ("window", "tile_order", "ByUsage"),
        ("window", "hide_provider_action", "stop"),
        ("window", "day_grid", "on"),
        ("window", "chart_range", "Month"),
        ("window", "pace_marker", "off"),
        ("notifications", "threshold_5h", "85"),
        ("notifications", "threshold_week", "off"),
        ("notifications", "threshold_other", "55"),
        ("notifications", "notify_unused_quota", "off"),
        ("notifications", "quiet_hours", "on"),
        ("notifications", "quiet_from", "21:30"),
        ("notifications", "quiet_to", "06:15"),
        ("notifications", "all_days", "off"),
        ("notifications", "quiet_days", "Saturday; Sunday"),
        ("stats", "cost_estimate", "on"),
        ("stats", "week_start", "Sunday"),
        ("stats", "weekly_copy", "off"),
        ("stats", "extra_folders", @"D:\Sessions; E:\More"),
        ("stats", "shared_folder", @"D:\OneDrive\AI-Usage"),
        ("account.codex", "show", "off"),
        ("account.codex", "name", "Work"),
        ("account.codex", "refresh_minutes", "30"),
        ("account.codex", "hidden_windows", "Other"),
        ("account.codex", "chart", "off"),
        ("account.codex", "density", "Mini"),
        ("account.codex", "threshold_5h", "70"),
        ("account.codex", "threshold_week", "off"),
        ("account.codex", "local_only", "on"),
        ("account.claude", "reading", "off"),
        ("account.claude", "tray_popup", "off"),
        ("account.claude", "api_grant_row", "off"),
        ("account.claude", "notifications", "off"),
        ("account.claude", "unused_early", "off"),
        ("account.claude", "unused_early_days", "4"),
        ("account.claude", "notify_waiting", "on"),
        ("account.claude", "notify_unusual", "on"),
        ("account.claude", "threshold_other", "95"),
    ];

    private static string Edit(string text, string section, string key, string value)
    {
        var lines = text.Split("\r\n").ToList();
        var start = lines.IndexOf("[" + section + "]");
        Assert.True(start >= 0, "missing section " + section);
        for (var i = start + 1; i < lines.Count && !lines[i].StartsWith('['); i++)
        {
            if (lines[i].StartsWith(key + " = ", StringComparison.Ordinal))
            {
                lines[i] = key + " = " + value;
                return string.Join("\r\n", lines);
            }
        }

        throw new Xunit.Sdk.XunitException($"missing key {section}.{key}");
    }

    private static string EditAll(string text)
    {
        foreach (var (section, key, value) in Edits)
            text = Edit(text, section, key, value);
        return text;
    }

    [Fact]
    public void Every_setting_comes_back_unchanged_from_its_own_file()
    {
        var edited = new AppSettings();
        Assert.Empty(SettingsIni.Parse(EditAll(SettingsIni.Write(new AppSettings())), edited));
        var written = SettingsIni.Write(edited);

        var fresh = new AppSettings();
        Assert.Empty(SettingsIni.Parse(written, fresh));

        Assert.Equal(written, SettingsIni.Write(fresh));
        Assert.Equal("Dark", fresh.Theme);
        Assert.Equal("de", fresh.Language);
        Assert.Equal("Hide", fresh.TaskbarButton);
        Assert.Equal(HideProviderActions.HideAndStop, fresh.HideProviderAction);
        Assert.Equal(45, fresh.RefreshSeconds);
        Assert.Equal(85, fresh.DefaultThreshold);
        Assert.False(fresh.DefaultThresholdWeeklyEnabled);
        Assert.Equal((55.0, true), (fresh.DefaultThresholdOther, fresh.DefaultThresholdOtherEnabled));
        Assert.Equal(["D:\\Sessions", "E:\\More"], fresh.StatsExtraFolders);
        Assert.Equal(@"D:\OneDrive\AI-Usage", fresh.SharedFolder);
        Assert.False(fresh.Providers["codex"].Visible);
        Assert.Equal("Work", fresh.Providers["codex"].AccountName);
        Assert.Equal(30, fresh.Providers["codex"].RefreshMinutes);
        Assert.True(fresh.Providers["codex"].LocalOnly);
        Assert.Equal("Mini", fresh.Providers["codex"].DensityPin);
        Assert.Equal("", fresh.Providers["claude"].DensityPin);
        Assert.True(fresh.Providers["claude"].ReadingOff);
        Assert.True(fresh.Providers[AppSettings.DayGridTileId].Visible);
        var weeklyOff = Assert.Single(fresh.Providers["codex"].ThresholdOverrides, o => o.KindValue == WindowKind.Weekly);
        Assert.False(weeklyOff.Enabled);
        Assert.Equal(70, Assert.Single(fresh.Providers["codex"].ThresholdOverrides, o => o.KindValue == WindowKind.FiveHour).Percent);
    }

    [Fact]
    public void Every_key_has_a_short_comment_line_above_it()
    {
        var lines = SettingsIni.Write(new AppSettings()).Split("\r\n");
        Assert.Equal(SettingsIni.Header, lines[0]);
        var keys = 0;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0 || lines[i][0] is '[' or ';')
                continue;

            keys++;
            Assert.Contains(" = ", lines[i]);
            Assert.StartsWith("; ", lines[i - 1]);
            Assert.True(lines[i - 1].Length <= SettingsIni.MaxCommentLength, $"comment too long ({lines[i - 1].Length}): {lines[i - 1]}");
        }

        // local_only stands only in the section of an account that can skip its web session.
        var accounts = new AppSettings().Providers.Keys.Where(k => k != AppSettings.DayGridTileId).ToList();
        var accountKeys = accounts.Sum(id => SettingsIni.AccountKeyNames.Count() - (SettingsIni.OffersLocalOnly(id) ? 0 : 1));
        Assert.Equal(SettingsIni.GeneralKeys.Count() + accountKeys, keys);
    }

    // A file written before other windows had their own default has no such line: the value stays.
    [Fact]
    public void A_file_without_the_other_windows_line_leaves_that_default_unchanged()
    {
        var settings = new AppSettings { DefaultThresholdOther = 66, DefaultThresholdOtherEnabled = false };
        var text = string.Join("\r\n", SettingsIni.Write(new AppSettings()).Split("\r\n")
            .Where(line => !line.StartsWith("threshold_other = ", StringComparison.Ordinal) && !line.Contains("other windows (model")));

        Assert.Empty(SettingsIni.Parse(text, settings));

        Assert.Equal((66.0, false), (settings.DefaultThresholdOther, settings.DefaultThresholdOtherEnabled));
    }

    [Theory]
    [InlineData("general", "auto_install_updates", "off")]
    [InlineData("stats", "weekly_csv", "on")]
    [InlineData("stats", "weekly_csv_day", "Friday")]
    [InlineData("stats", "weekly_csv_hour", "7")]
    [InlineData("stats", "weekly_csv_folder", @"D:\Reports")]
    public void A_line_of_a_removed_setting_is_skipped_quietly_and_left_out_on_the_next_write(string section, string name, string value)
    {
        var settings = new AppSettings();
        var line = $"{name} = {value}";
        var text = SettingsIni.Write(settings).Replace($"[{section}]\r\n", $"[{section}]\r\n{line}\r\n", StringComparison.Ordinal);
        Assert.Contains(line, text);

        Assert.Empty(SettingsIni.Parse(text, settings));
        Assert.DoesNotContain(name, SettingsIni.Write(settings));

        // Only under its own section: the same name elsewhere is still an unknown line.
        var otherSection = section == "window" ? "general" : "window";
        var misplaced = SettingsIni.Write(settings).Replace($"[{otherSection}]\r\n", $"[{otherSection}]\r\n{line}\r\n", StringComparison.Ordinal);
        Assert.Single(SettingsIni.Parse(misplaced, settings));
    }

    [Fact]
    public void The_old_before_reset_line_loads_without_an_error_and_is_ignored()
    {
        var settings = new AppSettings();

        Assert.Empty(SettingsIni.Parse("[notifications]\r\nnotify_before_reset = on\r\n", settings));

        Assert.True(settings.NotifyUnusedQuota);
        Assert.DoesNotContain("notify_before_reset", SettingsIni.Write(settings));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("many")]
    public void An_unused_early_days_value_outside_one_to_six_is_refused_and_keeps_the_old_one(string value)
    {
        var settings = new AppSettings();

        var errors = SettingsIni.Parse($"[account.claude]\r\nunused_early_days = {value}\r\n", settings);

        Assert.Single(errors);
        Assert.Equal(2, settings.Providers["claude"].UnusedEarlyDays);
    }

    [Fact]
    public void The_old_window_attention_lines_load_without_an_error_and_an_account_attention_line_still_applies()
    {
        var settings = new AppSettings();
        var text = "[window]\r\nattention_mark = off\r\nattention_max_age_minutes = 240\r\n[account.claude]\r\nattention_mark = off\r\n";

        Assert.Empty(SettingsIni.Parse(text, settings));

        Assert.True(settings.Providers["claude"].AttentionDisabled);
        Assert.DoesNotContain("attention_max_age_minutes", SettingsIni.Write(settings));
        Assert.Single(SettingsIni.Parse("[general]\r\nattention_mark = off\r\n", settings));
    }

    [Fact]
    public void An_invalid_value_keeps_the_old_one_and_names_its_line()
    {
        var settings = new AppSettings();
        var text = Edit(SettingsIni.Write(settings), "general", "refresh_seconds", "fast");
        text = Edit(text, "general", "theme", "Purple");
        text = Edit(text, "window", "zoom", "100000");
        var lineOfRefresh = Array.IndexOf(text.Split("\r\n"), "refresh_seconds = fast") + 1;

        var errors = SettingsIni.Parse(text, settings);

        Assert.Equal(3, errors.Count);
        Assert.Contains(new IniError(lineOfRefresh, "refresh_seconds = fast"), errors);
        Assert.Equal(new AppSettings().RefreshSeconds, settings.RefreshSeconds);
        Assert.Equal(new AppSettings().Theme, settings.Theme);
        Assert.Equal(new AppSettings().ZoomPercent, settings.ZoomPercent);
    }

    [Fact]
    public void A_named_tray_window_reads_back_from_its_own_file()
    {
        var settings = new AppSettings { TrayWindow = MainViewModel.TrayWindowLabelPrefix + "Opus" };
        var read = new AppSettings();

        Assert.Empty(SettingsIni.Parse(SettingsIni.Write(settings), read));
        Assert.Equal("Label:Opus", read.TrayWindow);

        var empty = Edit(SettingsIni.Write(settings), "general", "tray_window", "Label:");
        Assert.Single(SettingsIni.Parse(empty, read));
        Assert.Equal("Label:Opus", read.TrayWindow);
    }

    [Fact]
    public void A_chart_range_longer_than_the_history_kept_falls_back_to_the_longest_that_fits()
    {
        var settings = new AppSettings();
        var text = Edit(SettingsIni.Write(settings), "window", "chart_range", "Year");
        text = Edit(text, "general", "history_days", "30");

        Assert.Empty(SettingsIni.Parse(text, settings));
        Assert.Equal("Month", settings.ChartRange);
    }

    [Fact]
    public void An_unknown_key_or_section_is_reported_and_the_rest_still_applies()
    {
        var settings = new AppSettings();
        var text = "[general]\r\ncolour = red\r\ntheme = Light\r\n[colors]\r\naccent = blue\r\n[account.nobody]\r\nshow = off\r\nno equals sign\r\n";

        var errors = SettingsIni.Parse(text, settings);

        Assert.Equal(
            [new IniError(2, "colour = red"), new IniError(4, "[colors]"), new IniError(6, "[account.nobody]")],
            errors);
        Assert.Equal("Light", settings.Theme);
    }

    // An older file may still carry local_only for Claude; it no longer applies there, so it is
    // skipped without an error line and the next write leaves it out.
    [Fact]
    public void A_local_only_line_for_an_account_that_cannot_skip_its_web_session_is_ignored()
    {
        var settings = new AppSettings();

        var errors = SettingsIni.Parse("[account.claude]\r\nlocal_only = on\r\n[account.codex]\r\nlocal_only = on\r\n", settings);

        Assert.Empty(errors);
        Assert.False(settings.Providers["claude"].LocalOnly);
        Assert.True(settings.Providers["codex"].LocalOnly);
        var written = SettingsIni.Write(settings).Split("\r\n");
        var claude = written.SkipWhile(l => l != "[account.claude]").Skip(1).TakeWhile(l => !l.StartsWith('['));
        var codex = written.SkipWhile(l => l != "[account.codex]").Skip(1).TakeWhile(l => !l.StartsWith('['));
        Assert.DoesNotContain(claude, l => l.StartsWith("local_only", StringComparison.Ordinal));
        Assert.Contains("local_only = on", codex);
    }

    [Fact]
    public void Keys_and_sections_match_in_any_case_and_comments_are_skipped()
    {
        var settings = new AppSettings();
        var errors = SettingsIni.Parse("\uFEFF; note\r\n# also a note\r\n[GENERAL]\r\nTheme = light\r\n[Account.Codex]\r\nSHOW = no\r\n", settings);

        Assert.Empty(errors);
        Assert.Equal("Light", settings.Theme);
        Assert.False(settings.Providers["codex"].Visible);
    }

    [Fact]
    public void A_threshold_key_left_out_of_an_account_section_follows_the_default_again()
    {
        var settings = new AppSettings();
        settings.Providers["codex"].ThresholdOverrides.Add(new ThresholdOverride { Kind = nameof(WindowKind.FiveHour), Percent = 60, Enabled = true });

        Assert.Empty(SettingsIni.Parse("[account.codex]\r\nshow = on\r\n", settings));

        Assert.Empty(settings.Providers["codex"].ThresholdOverrides);
    }

    [Fact]
    public void An_off_line_for_a_window_without_an_own_alert_starts_it_at_that_windows_default()
    {
        var settings = new AppSettings { DefaultThreshold = 61, DefaultThresholdWeekly = 52, DefaultThresholdOther = 43 };

        var errors = SettingsIni.Parse(
            "[account.codex]\r\nthreshold_5h = off\r\nthreshold_week = off\r\nthreshold_other = off\r\n", settings);

        Assert.Empty(errors);
        var overrides = settings.Providers["codex"].ThresholdOverrides;
        Assert.Equal(3, overrides.Count);
        Assert.Equal((61, false), Pair(overrides, WindowKind.FiveHour));
        Assert.Equal((52, false), Pair(overrides, WindowKind.Weekly));
        Assert.Equal((43, false), Pair(overrides, WindowKind.Other));

        static (double Percent, bool Enabled) Pair(List<ThresholdOverride> all, WindowKind kind)
        {
            var own = Assert.Single(all, o => o.KindValue == kind);
            return (own.Percent, own.Enabled);
        }
    }

    [Fact]
    public void A_value_never_breaks_onto_a_second_line()
    {
        var settings = new AppSettings();
        settings.Providers["codex"].AccountName = "a\r\n[general]";

        var text = SettingsIni.Write(settings);

        Assert.Contains("name = a  [general]", text);
        Assert.Single(text.Split("\r\n"), l => l == "[general]");
    }

    [Fact]
    public void Every_setting_is_either_in_the_file_or_on_the_internal_list()
    {
        AssertCovered(typeof(AppSettings), AppSettingsInIni, AppSettingsInternal);
        AssertCovered(typeof(ProviderSettings), ProviderSettingsInIni, ProviderSettingsInternal);
    }

    private static void AssertCovered(Type type, string[] inIni, string[] internalOnly)
    {
        var saved = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
            .Select(p => p.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Empty(inIni.Intersect(internalOnly));
        Assert.Equal(saved, inIni.Concat(internalOnly).Order(StringComparer.Ordinal).ToArray());
    }
}
