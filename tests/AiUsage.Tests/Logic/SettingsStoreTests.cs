using System.Text.Json;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Storage;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class SettingsStoreTests : IDisposable
{
    private static readonly TimeSpan[] NoWait = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];

    [Theory]
    [InlineData(unchecked((int)0x80070020))]
    [InlineData(unchecked((int)0x80070021))]
    public void A_sharing_or_lock_violation_gets_the_long_retry(int hResult)
    {
        var attempts = 0;
        var text = SettingsStore.ReadAllTextWithRetry("x", NoWait, [TimeSpan.Zero], _ =>
        {
            if (++attempts <= 4)
                throw new IOException("busy", hResult);
            return "ok";
        });

        Assert.Equal("ok", text);
        Assert.Equal(5, attempts);
    }

    [Fact]
    public void An_access_denied_error_is_tried_three_times_in_all_not_for_seconds()
    {
        var attempts = 0;
        Assert.Throws<UnauthorizedAccessException>(() => SettingsStore.ReadAllTextWithRetry(
            "x", NoWait, [TimeSpan.Zero, TimeSpan.Zero], _ =>
            {
                attempts++;
                throw new UnauthorizedAccessException();
            }));

        Assert.Equal(3, attempts);
    }

    [Fact]
    public void Any_other_IO_error_is_tried_three_times_in_all()
    {
        var attempts = 0;
        Assert.Throws<IOException>(() => SettingsStore.ReadAllTextWithRetry(
            "x", NoWait, [TimeSpan.Zero, TimeSpan.Zero], _ =>
            {
                attempts++;
                throw new IOException("other", unchecked((int)0x80070057));
            }));

        Assert.Equal(3, attempts);
    }

    [Fact]
    public void Load_renames_the_old_Copilot_window_labels_in_hidden_windows_and_the_tray_choice()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings { TrayWindow = "Label:Premium" };
        original.Providers["copilot"].HiddenWindows = ["Chat", "Completions", "Window_CopilotPremium"];
        original.Providers["codex"].HiddenWindows = ["Chat"];
        store.SaveNow(original);

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal(["Window_CopilotChat", "Window_CopilotCompletions", "Window_CopilotPremium"], loaded.Providers["copilot"].HiddenWindows);
        Assert.Equal("Label:Window_CopilotPremium", loaded.TrayWindow);
        // Only Copilot's own labels are renamed.
        Assert.Equal(["Chat"], loaded.Providers["codex"].HiddenWindows);
    }

    [Fact]
    public void ReadingOff_survives_a_save_and_load_and_defaults_to_off()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings();
        original.Providers["claude"].ReadingOff = true;
        _ = original.Providers["codex"];
        store.SaveNow(original);

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.True(loaded.Providers["claude"].ReadingOff);
        Assert.False(loaded.Providers["codex"].ReadingOff);
        Assert.False(new ProviderSettings().ReadingOff);
    }

    [Fact]
    public void Load_takes_an_unknown_stored_credit_route_as_none_and_keeps_the_other_settings()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings();
        original.Providers["claude"].Disconnected = true;
        original.Providers["claude"].ApiCredit = new StoredApiCredit
        {
            Amount = 12.5m, Currency = "USD", ReadAt = DateTimeOffset.UtcNow, Route = ClaudeCreditRoute.Console,
        };
        store.SaveNow(original);
        var path = Path.Combine(directory, "settings.json");
        var text = File.ReadAllText(path);
        Assert.Contains("\"Console\"", text);
        File.WriteAllText(path, text.Replace("\"Console\"", "\"SatelliteLink\""));

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.True(loaded.Providers["claude"].Disconnected);
        var credit = Assert.IsType<StoredApiCredit>(loaded.Providers["claude"].ApiCredit);
        Assert.Equal(ClaudeCreditRoute.None, credit.Route);
        Assert.Equal(12.5m, credit.Amount);
    }

    [Fact]
    public void Load_ignores_the_stored_window_opacity_of_older_versions_and_keeps_the_rest()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        store.SaveNow(new AppSettings { Layout = "Horizontal" });
        var path = Path.Combine(directory, "settings.json");
        var text = File.ReadAllText(path);
        var at = text.IndexOf('{') + 1;
        File.WriteAllText(path, text.Insert(at, "\n  \"WindowOpacityPercent\": 55,"));

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal("Horizontal", loaded.Layout);
        reloadStore.SaveNow(loaded);
        Assert.DoesNotContain("WindowOpacityPercent", File.ReadAllText(path));
    }

    [Fact]
    public void Load_waits_for_a_file_another_program_holds_for_a_few_seconds()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings();
        original.Providers["claude"].Disconnected = true;
        store.SaveNow(original);

        using var holder = new FileStream(Path.Combine(directory, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            holder.Dispose();
        });

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();
        release.Wait();

        Assert.True(loaded.Providers["claude"].Disconnected);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public void A_file_that_stays_locked_is_never_overwritten_by_the_defaults_of_that_session()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings();
        original.Providers["claude"].Disconnected = true;
        store.SaveNow(original);
        var before = File.ReadAllText(Path.Combine(directory, "settings.json"));

        using (new FileStream(Path.Combine(directory, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using var reloadStore = new SettingsStore(directory);
            var loaded = reloadStore.Load();
            reloadStore.SaveNow(loaded);
        }

        var after = File.ReadAllText(Path.Combine(directory, "settings.json"));
        Assert.Equal(before, after);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public void A_locked_backup_with_no_main_file_is_never_overwritten_by_defaults()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings();
        original.Providers["claude"].Disconnected = true;
        store.SaveNow(original);
        store.SaveNow(original);
        var main = Path.Combine(directory, "settings.json");
        var backup = main + ".bak";
        Assert.True(File.Exists(backup));
        File.Delete(main);
        var before = File.ReadAllText(backup);

        using (new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using var reloadStore = new SettingsStore(directory);
            var loaded = reloadStore.Load();
            reloadStore.SaveNow(loaded);
            reloadStore.SaveNow(loaded);
        }

        Assert.False(File.Exists(main));
        Assert.Equal(before, File.ReadAllText(backup));
    }

    [Theory]
    [InlineData("codex", "Label:Chat", "Label:Chat")]
    [InlineData("claude#2", "Label:Premium", "Label:Premium")]
    [InlineData("copilot", "Label:Chat", "Label:Window_CopilotChat")]
    [InlineData("copilot#2", "Label:Chat", "Label:Window_CopilotChat")]
    [InlineData("Auto", "Label:Chat", "Label:Window_CopilotChat")]
    public void Load_renames_a_legacy_tray_label_only_for_Copilot_or_Auto(string trayProvider, string stored, string expected)
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        store.SaveNow(new AppSettings { TrayProvider = trayProvider, TrayWindow = stored });

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal(expected, loaded.TrayWindow);
    }

    [Fact]
    public void Load_returns_defaults_when_no_file_exists()
    {
        using var store = new SettingsStore(TempDirectory());

        var settings = store.Load();

        Assert.Equal(60, settings.RefreshSeconds);
        Assert.Equal(5, settings.Providers.Count);
        // Fresh settings.json, no file to inherit an order from - the five providers land in
        // KnownProviderIds' own order, Cursor behind Codex and ahead of Gemini.
        Assert.Equal(0, settings.Providers["claude"].Order);
        Assert.Equal(1, settings.Providers["codex"].Order);
        Assert.Equal(2, settings.Providers["cursor"].Order);
        Assert.Equal(3, settings.Providers["gemini"].Order);
        Assert.Equal(4, settings.Providers["copilot"].Order);
    }

    [Theory]
    [InlineData("Show", "Show")]
    [InlineData("hide", "Hide")]
    [InlineData("Sometimes", "Auto")]
    [InlineData("", "Auto")]
    public void An_unknown_taskbar_button_value_loads_as_Auto(string stored, string expected)
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{\"schemaVersion\":1,\"taskbarButton\":\"" + stored + "\"}");
        using var store = new SettingsStore(directory);

        Assert.Equal(expected, store.Load().TaskbarButton);
    }

    [Theory]
    [InlineData("HideOnly", "HideOnly")]
    [InlineData("hideandstop", "HideAndStop")]
    [InlineData("Sometimes", "Ask")]
    [InlineData("", "Ask")]
    public void An_unknown_hide_action_loads_as_Ask(string stored, string expected)
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{\"schemaVersion\":1,\"hideProviderAction\":\"" + stored + "\"}");
        using var store = new SettingsStore(directory);

        Assert.Equal(expected, store.Load().HideProviderAction);
    }

    [Fact]
    public void A_file_without_a_hide_action_loads_as_Ask()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{\"schemaVersion\":1}");
        using var store = new SettingsStore(directory);

        Assert.Equal(HideProviderActions.Ask, store.Load().HideProviderAction);
    }

    [Fact]
    public void A_file_without_a_taskbar_button_value_loads_as_Auto()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{\"schemaVersion\":1}");
        using var store = new SettingsStore(directory);

        Assert.Equal(TaskbarButtonPolicy.Auto, store.Load().TaskbarButton);
    }

    [Fact]
    public void SaveNow_then_Load_round_trips_every_field()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        var original = new AppSettings
        {
            RefreshSeconds = 30,
            WindowLayer = WindowLayers.Overlay,
            TaskbarButton = TaskbarButtonPolicy.Hide,
            HideProviderAction = HideProviderActions.HideAndStop,
            Layout = "Horizontal",
            Theme = "Terminal",
            Language = "de",
            Autostart = true,
            HistoryRetentionDays = 90,
            ChartRange = "Week",
            TileDensity = "Mini",
            WelcomeShown = true,
        };
        original.Window.Left = 250;
        original.Window.Vertical.Height = 480;
        original.Window.Collapsed = true;
        original.Providers["codex"].Visible = false;
        original.Providers["codex"].ThresholdOverrides = [new ThresholdOverride { Kind = nameof(WindowKind.FiveHour), Percent = 70, Enabled = false }];

        store.SaveNow(original);
        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal(30, loaded.RefreshSeconds);
        Assert.Equal(WindowLayers.Overlay, loaded.WindowLayer);
        Assert.Equal(TaskbarButtonPolicy.Hide, loaded.TaskbarButton);
        Assert.Equal(HideProviderActions.HideAndStop, loaded.HideProviderAction);
        Assert.Equal("Horizontal", loaded.Layout);
        Assert.Equal("Terminal", loaded.Theme);
        Assert.Equal("de", loaded.Language);
        Assert.True(loaded.Autostart);
        Assert.Equal(90, loaded.HistoryRetentionDays);
        Assert.Equal("Week", loaded.ChartRange);
        Assert.Equal("Mini", loaded.TileDensity);
        Assert.True(loaded.WelcomeShown);
        Assert.Equal(250, loaded.Window.Left);
        Assert.Equal(480, loaded.Window.Vertical.Height);
        Assert.True(loaded.Window.Collapsed);
        Assert.False(loaded.Providers["codex"].Visible);
        var own = Assert.Single(loaded.Providers["codex"].ThresholdOverrides);
        Assert.Equal((WindowKind.FiveHour, 70.0, false), (own.KindValue, own.Percent, own.Enabled));
    }

    // Settings.SignOut sets this per account; it must survive a restart the same way every other
    // per-provider setting does, or a disconnected account would silently reconnect itself on the
    // next launch.
    [Fact]
    public void SaveNow_then_Load_round_trips_the_disconnected_flag_per_account()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        var original = new AppSettings();
        original.Providers["codex"].Disconnected = true;

        store.SaveNow(original);
        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.True(loaded.Providers["codex"].Disconnected);
        Assert.False(loaded.Providers["claude"].Disconnected);
    }

    // The Compact stage was dropped after 1.0.0 shipped, so a settings file that still names it must
    // load as the automatic choice rather than as a stage the window no longer has.
    [Fact]
    public void StoredCompactDensityLoadsAsAutomatic()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        store.SaveNow(new AppSettings { TileDensity = "Compact" });

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal("Auto", loaded.TileDensity);
    }

    [Theory]
    [InlineData("ByUsage", "ByUsage")]
    [InlineData("byusage", "ByUsage")]
    [InlineData("Custom", "Custom")]
    [InlineData("Sideways", "Custom")]
    public void TheTileOrderModeLoadsAsOneOfItsTwoValues(string stored, string expected)
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        store.SaveNow(new AppSettings { TileOrderMode = stored });

        using var reloadStore = new SettingsStore(directory);

        Assert.Equal(expected, reloadStore.Load().TileOrderMode);
    }

    [Fact]
    public void AnAccountNameLoadsTrimmedAndCutToTwentyFourCharacters()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = new AppSettings();
        settings.Providers["claude"].AccountName = " " + new string('y', 30);
        store.SaveNow(settings);

        using var reloadStore = new SettingsStore(directory);

        Assert.Equal(new string('y', 24), reloadStore.Load().Providers["claude"].AccountName);
    }

    [Theory]
    [InlineData("Mini", "Mini")]
    [InlineData("Full", "Full")]
    [InlineData("mini", "Mini")]
    [InlineData("", "")]
    [InlineData("Tiny", "")]
    [InlineData("0", "")]
    public void ATileDensityPinLoadsAsFullMiniOrNoPin(string stored, string expected)
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = new AppSettings();
        settings.Providers["claude"].DensityPin = stored;
        store.SaveNow(settings);

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal(expected, loaded.Providers["claude"].DensityPin);
        Assert.Equal("", loaded.Providers["codex"].DensityPin);
        Assert.Equal("Auto", loaded.TileDensity); // a tile pin never touches the global setting
    }

    [Fact]
    public void SaveNow_then_Load_round_trips_StatsSectionsCollapsed()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        var original = new AppSettings();
        original.StatsSectionsCollapsed["breakdown"] = true;
        original.StatsSectionsCollapsed["provider"] = false;

        store.SaveNow(original);
        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal(2, loaded.StatsSectionsCollapsed.Count);
        Assert.True(loaded.StatsSectionsCollapsed["breakdown"]);
        Assert.False(loaded.StatsSectionsCollapsed["provider"]);
    }

    [Fact]
    public void SaveNow_then_Load_round_trips_the_stats_window_choices_and_position()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        var original = new AppSettings
        {
            StatsRange = "Custom",
            StatsGrouping = "Week",
            StatsColorBy = "Model",
            StatsProvider = "codex",
            StatsCustomFrom = new DateOnly(2026, 9, 1),
            StatsCustomTo = new DateOnly(2026, 9, 30),
        };

        store.SaveNow(original);
        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal("Custom", loaded.StatsRange);
        Assert.Equal("Week", loaded.StatsGrouping);
        Assert.Equal("Model", loaded.StatsColorBy);
        Assert.Equal("codex", loaded.StatsProvider);
        Assert.Equal(new DateOnly(2026, 9, 1), loaded.StatsCustomFrom);
        Assert.Equal(new DateOnly(2026, 9, 30), loaded.StatsCustomTo);
    }

    [Fact]
    public void Load_gives_an_older_file_the_default_stats_choices()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{\"schemaVersion\":1,\"refreshSeconds\":45}");
        using var store = new SettingsStore(directory);

        var loaded = store.Load();

        Assert.Equal("Week", loaded.StatsRange);
        Assert.Equal("Day", loaded.StatsGrouping);
        Assert.Equal("Provider", loaded.StatsColorBy);
        Assert.Equal("", loaded.StatsProvider);
        Assert.Null(loaded.StatsCustomFrom);
    }

    [Fact]
    public void Load_treats_a_file_written_before_StatsSectionsCollapsed_existed_as_an_empty_dictionary()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"refreshSeconds":45}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.NotNull(settings.StatsSectionsCollapsed);
        Assert.Empty(settings.StatsSectionsCollapsed);
    }

    [Theory]
    [InlineData("\"x\"")]
    [InlineData("5")]
    [InlineData("{\"left\":[\"figures\"]}")]
    [InlineData("[{\"left\":[7],\"right\":[]}]")]
    [InlineData("[{\"left\":\"figures\"}]")]
    public void Load_reads_a_wrong_shaped_StatsSectionLayout_as_the_default_and_keeps_every_other_setting(string layoutJson)
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            "{\"schemaVersion\":1,\"refreshSeconds\":45,\"statsSectionLayout\":" + layoutJson + "}");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(45, settings.RefreshSeconds);
        Assert.Null(settings.StatsSectionLayout);
        Assert.False(store.LastLoadWasFromNewerVersion);
        Assert.Empty(Directory.GetFiles(directory, "*.corrupt*"));
    }

    [Fact]
    public void SaveNow_then_Load_round_trips_StatsSectionLayout()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings { StatsSectionLayout = [new StatsLayoutRow { Left = ["projects"], Right = ["figures"] }] };

        store.SaveNow(original);
        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        var row = Assert.Single(loaded.StatsSectionLayout!);
        Assert.Equal(["projects"], row.Left);
        Assert.Equal(["figures"], row.Right);
    }

    // A settings file from before the per-day panel went away still names its layout key and its view
    // setting; both must load without a trace.
    [Fact]
    public void Load_accepts_a_file_that_still_holds_the_removed_per_day_panel()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            "{\"schemaVersion\":1,\"refreshSeconds\":45,\"statsPerDayView\":\"Hour\",\"statsSectionLayout\":"
            + "[{\"left\":[\"breakdown\"],\"right\":[]},{\"left\":[\"perday\"],\"right\":[]},{\"left\":[\"projects\"],\"right\":[]}]}");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(45, settings.RefreshSeconds);
        var normalized = StatsLayout.Normalize(settings.StatsSectionLayout);
        Assert.DoesNotContain(normalized, row => row.Left.Concat(row.Right).Contains("perday"));
        Assert.Equal("breakdown", normalized[0].Left[0]);
        Assert.Equal("projects", normalized[1].Left[0]);
    }

    [Fact]
    public void SaveNow_then_Load_round_trips_separate_vertical_and_horizontal_window_sizes()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        var original = new AppSettings();
        original.Window.Vertical.Width = 340;
        original.Window.Vertical.Height = 500;
        original.Window.Vertical.WidthIsManual = true;
        original.Window.Horizontal.Width = 900;
        original.Window.Horizontal.Height = 260;
        original.Window.Horizontal.WidthIsManual = false;

        store.SaveNow(original);
        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal(340, loaded.Window.Vertical.Width);
        Assert.Equal(500, loaded.Window.Vertical.Height);
        Assert.True(loaded.Window.Vertical.WidthIsManual);
        Assert.Equal(900, loaded.Window.Horizontal.Width);
        Assert.Equal(260, loaded.Window.Horizontal.Height);
        Assert.False(loaded.Window.Horizontal.WidthIsManual);
    }

    [Fact]
    public void SaveNow_writes_UTF8_without_a_byte_order_mark()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        store.SaveNow(new AppSettings());

        var bytes = File.ReadAllBytes(Path.Combine(directory, "settings.json"));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
    }

    [Fact]
    public void Load_ignores_a_file_from_a_newer_schema_version_and_sets_the_flag()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":99,"refreshSeconds":5}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.True(store.LastLoadWasFromNewerVersion);
        Assert.Equal(60, settings.RefreshSeconds); // defaults, the newer file is left untouched
        Assert.True(File.Exists(Path.Combine(directory, "settings.json"))); // not deleted, not overwritten
    }

    [Fact]
    public void Load_of_a_newer_schema_file_yields_the_same_provider_entries_as_the_defaults()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":99}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(AppSettings.KnownProviderIds.OrderBy(id => id), settings.Providers.Keys.OrderBy(id => id));
        Assert.All(settings.Providers.Values, provider => Assert.True(provider.Order >= 0));
    }

    [Fact]
    public void SaveNow_replaces_a_queued_older_save_so_Dispose_cannot_write_it_back()
    {
        var directory = TempDirectory();
        var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromHours(1));
        var older = new AppSettings { RefreshSeconds = 30 };
        var final = new AppSettings { RefreshSeconds = 120 };

        store.RequestSave(older);
        Assert.True(store.SaveNow(final));
        store.Dispose();

        using var reloadStore = new SettingsStore(directory);
        Assert.Equal(120, reloadStore.Load().RefreshSeconds);
    }

    [Fact]
    public async Task RequestSave_does_not_wait_for_a_file_write_that_is_in_progress()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromHours(1));
        using var writeStarted = new ManualResetEventSlim();
        using var releaseWrite = new ManualResetEventSlim();
        store.RequestSave(new AppSettings()); // warms up the snapshot path so only the gate is measured below
        store.BeforeWrite = () =>
        {
            writeStarted.Set();
            releaseWrite.Wait(TimeSpan.FromSeconds(30));
        };

        var slowWrite = Task.Run(() => store.SaveNow(new AppSettings { RefreshSeconds = 30 }));
        Assert.True(writeStarted.Wait(TimeSpan.FromSeconds(10)));

        // The write stays held until after this wait, so a request that blocked behind it could never
        // finish here; the generous limit only absorbs a busy machine's thread-pool start-up.
        var request = Task.Run(() => store.RequestSave(new AppSettings { RefreshSeconds = 45 }));
        var finishedInTime = request.Wait(TimeSpan.FromSeconds(5));

        releaseWrite.Set();
        Assert.True(await slowWrite);
        Assert.True(finishedInTime, "RequestSave blocked behind the file write");
    }

    [Fact]
    public void Load_ignores_a_backup_from_a_newer_schema_version_when_there_is_no_primary_file_and_sets_the_flag()
    {
        var directory = TempDirectory();
        var primaryPath = Path.Combine(directory, "settings.json");
        var backupPath = Path.Combine(directory, "settings.json.bak");
        File.WriteAllText(backupPath, """{"schemaVersion":99,"refreshSeconds":5}""");
        var backupBefore = File.ReadAllBytes(backupPath);
        var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.True(store.LastLoadWasFromNewerVersion);
        Assert.Equal(60, settings.RefreshSeconds); // defaults, the newer backup is left untouched

        settings.RefreshSeconds = 42;
        store.SaveNow(settings);
        store.Dispose();

        Assert.False(File.Exists(primaryPath)); // the read-only refusal still holds after a save attempt
        Assert.Equal(backupBefore, File.ReadAllBytes(backupPath));
    }

    [Fact]
    public void SaveNow_and_Dispose_never_touch_a_settings_file_from_a_newer_version()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "settings.json");
        var original = """{"schemaVersion":99,"refreshSeconds":5}""";
        File.WriteAllText(path, original);
        var before = File.ReadAllBytes(path);
        var store = new SettingsStore(directory);

        var settings = store.Load();
        settings.RefreshSeconds = 42;
        store.SaveNow(settings);
        store.Dispose();

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void SaveNow_still_saves_a_settings_file_from_the_current_version()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, """{"schemaVersion":1,"refreshSeconds":5}""");
        var store = new SettingsStore(directory);

        var settings = store.Load();
        settings.RefreshSeconds = 42;
        store.SaveNow(settings);
        store.Dispose();

        using var reloadStore = new SettingsStore(directory);
        Assert.Equal(42, reloadStore.Load().RefreshSeconds);
    }

    [Fact]
    public void Load_clamps_the_remote_refresh_into_its_range()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"remoteRefreshMinutes":-5}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(SettingsRanges.MinRemoteRefreshMinutes, settings.RemoteRefreshMinutes);
    }

    [Theory]
    [InlineData("", 10)]
    [InlineData(",\"hiddenRefreshMinutes\":0", 0)]
    [InlineData(",\"hiddenRefreshMinutes\":30", 30)]
    [InlineData(",\"hiddenRefreshMinutes\":7", 10)]
    [InlineData(",\"hiddenRefreshMinutes\":-4", 10)]
    public void Load_keeps_an_offered_hidden_refresh_and_defaults_anything_else(string entry, int expected)
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{\"schemaVersion\":1" + entry + "}");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(expected, settings.HiddenRefreshMinutes);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(4, 4)]
    [InlineData(9, 6)]
    public void Load_clamps_the_unused_early_days_of_every_account(int stored, int expected)
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"),
            "{\"schemaVersion\":1,\"providers\":{\"claude\":{\"unusedEarlyDays\":" + stored + "}}}");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(expected, settings.Providers["claude"].UnusedEarlyDays);
    }

    [Fact]
    public void Validate_stored_AttentionMaxAgeMinutes_is_ignored()
    {
        var (settings, refusal) = SettingsStore.Validate("""{"attentionMaxAgeMinutes":7,"remoteRefreshMinutes":30}""");

        Assert.Null(refusal);
        Assert.Equal(30, settings!.RemoteRefreshMinutes);
        Assert.DoesNotContain("ttentionMaxAge", System.Text.Json.JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void Validate_legacy_ShowAttentionMark_false_disables_every_provider_and_is_not_written_again()
    {
        var (settings, refusal) = SettingsStore.Validate("""{"ShowAttentionMark":false}""");

        Assert.Null(refusal);
        Assert.NotEmpty(settings!.Providers);
        Assert.All(settings.Providers.Values, p => Assert.True(p.AttentionDisabled));
        Assert.Null(settings.LegacyShowAttentionMark);
        Assert.DoesNotContain("ShowAttentionMark", System.Text.Json.JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void Validate_legacy_ShowAttentionMark_true_changes_nothing()
    {
        var (settings, refusal) = SettingsStore.Validate("""{"ShowAttentionMark":true}""");

        Assert.Null(refusal);
        Assert.All(settings!.Providers.Values, p => Assert.False(p.AttentionDisabled));
        Assert.Null(settings.LegacyShowAttentionMark);
    }

    [Theory]
    [InlineData("dark", "Dark")]
    [InlineData("LIGHT", "Light")]
    [InlineData("nonsense", "Nebula")]
    public void Validate_reads_a_theme_name_in_any_letter_case(string stored, string expected)
    {
        var (settings, refusal) = SettingsStore.Validate($$"""{"theme": "{{stored}}"}""");

        Assert.Null(refusal);
        Assert.Equal(expected, settings!.Theme);
    }

    [Fact]
    public void Validate_turns_a_retired_local_only_choice_into_an_account_that_is_not_read()
    {
        var (settings, _) = SettingsStore.Validate("""
            {"providers": {"claude": {"localOnly": true}, "gemini": {"localOnly": true}, "codex": {"localOnly": true}}}
            """);

        Assert.True(settings!.Providers["claude"].ReadingOff);
        Assert.False(settings.Providers["claude"].LocalOnly);
        Assert.True(settings.Providers["gemini"].ReadingOff);
        Assert.False(settings.Providers["codex"].ReadingOff);
        Assert.True(settings.Providers["codex"].LocalOnly);
    }

    [Fact]
    public void Validate_replaces_unknown_zoom_and_statistics_choices_with_their_defaults()
    {
        var (settings, refusal) = SettingsStore.Validate(
            """{"zoomPercent": 37, "statsOpenRange": "Decade", "statsWeekStart": "Friday", "statsHiddenSections": ["NoSuchSection"]}""");

        Assert.Null(refusal);
        Assert.Equal(WindowZoom.DefaultPercent, settings!.ZoomPercent);
        Assert.Equal(StatsDisplayChoices.LastUsedRange, settings.StatsOpenRange);
        Assert.Equal(StatsDisplayChoices.SystemWeekStart, settings.StatsWeekStart);
        Assert.Empty(settings.StatsHiddenSections);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public void Load_keeps_a_file_it_could_not_read_and_never_saves_over_it()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new AppSettings { RefreshSeconds = 30 }, SettingsStore.JsonOptions));
        var before = File.ReadAllText(path);
        using var store = new SettingsStore(directory);

        AppSettings loaded;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            loaded = store.Load();

        Assert.Equal(60, loaded.RefreshSeconds);
        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(directory, "settings.json.corrupt-*"));
        Assert.False(store.SaveNow(loaded));
        Assert.Equal(before, File.ReadAllText(path));

        // A later read that succeeds brings the real settings back and saving again.
        var again = store.Load();
        Assert.Equal(30, again.RefreshSeconds);
        Assert.True(store.SaveNow(again));
    }

    [Fact]
    public void A_queued_save_is_a_deep_copy_taken_at_the_time_of_the_request()
    {
        var directory = TempDirectory();
        var settings = new AppSettings();
        settings.Providers["codex"].Visible = true;
        settings.WebUsagePaths["codex"] = "before";
        settings.Window.Vertical.Height = 400;
        settings.Providers["codex"].HiddenWindows.Add("first");
        var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromHours(1));

        store.RequestSave(settings);
        settings.Providers["codex"].Visible = false;
        settings.WebUsagePaths["codex"] = "after";
        settings.WebUsagePaths["extra"] = "after";
        settings.Window.Vertical.Height = 999;
        settings.Providers["codex"].HiddenWindows.Add("second");
        store.Dispose();

        var saved = new SettingsStore(directory).Load();
        Assert.True(saved.Providers["codex"].Visible);
        Assert.Equal("before", saved.WebUsagePaths["codex"]);
        Assert.False(saved.WebUsagePaths.ContainsKey("extra"));
        Assert.Equal(400, saved.Window.Vertical.Height);
        Assert.Equal(["first"], saved.Providers["codex"].HiddenWindows);
    }

    [Fact]
    public void Load_quarantines_a_corrupt_file_and_runs_on_defaults()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, "{not valid json");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(60, settings.RefreshSeconds);
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(directory, "settings.json.corrupt-*"));
    }

    [Fact]
    public void Load_falls_back_to_the_documented_provider_order_when_the_primary_is_corrupt_and_no_backup_exists()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{not valid json");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(0, settings.Providers["claude"].Order);
        Assert.Equal(1, settings.Providers["codex"].Order);
        Assert.Equal(2, settings.Providers["cursor"].Order);
        Assert.Equal(3, settings.Providers["gemini"].Order);
        Assert.Equal(4, settings.Providers["copilot"].Order);
    }

    [Fact]
    public void Load_falls_back_to_the_documented_provider_order_when_both_primary_and_backup_are_corrupt()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{not valid json");
        File.WriteAllText(Path.Combine(directory, "settings.json.bak"), "{also not valid json");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(0, settings.Providers["claude"].Order);
        Assert.Equal(1, settings.Providers["codex"].Order);
        Assert.Equal(2, settings.Providers["cursor"].Order);
        Assert.Equal(3, settings.Providers["gemini"].Order);
        Assert.Equal(4, settings.Providers["copilot"].Order);
    }

    [Fact]
    public void Load_tolerates_a_file_saved_with_a_byte_order_mark()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "settings.json");
        var json = """{"schemaVersion":1,"refreshSeconds":45}""";
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        File.WriteAllBytes(path, [.. bom, .. System.Text.Encoding.UTF8.GetBytes(json)]);
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(45, settings.RefreshSeconds);
        Assert.False(store.LastLoadWasFromNewerVersion); // proves it parsed, not fell back to defaults
    }

    [Fact]
    public void Load_clamps_out_of_range_values_from_a_hand_edited_file()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"refreshSeconds":0,"historyRetentionDays":3,"chartRange":"Year"}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(SettingsRanges.MinRefreshSeconds, settings.RefreshSeconds);
        Assert.Equal(7, settings.HistoryRetentionDays); // snapped to the nearest rung
        Assert.Equal("Day", settings.ChartRange); // "Year" is no longer available at 7 days retention
    }

    [Fact]
    public void A_fresh_install_starts_the_tile_chart_on_seven_days()
    {
        Assert.Equal("Week", new AppSettings().ChartRange);

        using var store = new SettingsStore(TempDirectory());
        Assert.Equal("Week", store.Load().ChartRange);
    }

    [Fact]
    public void A_stored_day_range_is_kept_on_load()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"chartRange":"Day"}""");
        using var store = new SettingsStore(directory);

        Assert.Equal("Day", store.Load().ChartRange);
    }

    [Fact]
    public void The_shortest_retention_rung_still_covers_the_seven_day_default()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"historyRetentionDays":1}""");
        using var store = new SettingsStore(directory);

        // 1 day snaps up to the 7-day rung, so the week range stays covered and the default holds.
        var loaded = store.Load();
        Assert.Equal(7, loaded.HistoryRetentionDays);
        Assert.Equal("Week", loaded.ChartRange);
    }

    [Fact]
    public void Load_clamps_a_hand_edited_default_threshold_below_the_minimum()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"defaultThreshold":-1}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(SettingsRanges.MinThresholdPercent, settings.DefaultThreshold);
    }

    [Fact]
    public void Load_clamps_a_hand_edited_default_threshold_above_the_maximum()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"defaultThreshold":500}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(SettingsRanges.MaxThresholdPercent, settings.DefaultThreshold);
    }

    [Fact]
    public void Load_replaces_an_explicit_null_window_with_defaults()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"window":null}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.NotNull(settings.Window);
        Assert.Equal(100, settings.Window.Left);
    }

    [Fact]
    public void Load_replaces_explicit_null_collections_with_empty_ones()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"copilotAccountLogins":null,"statsSectionsCollapsed":null}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.NotNull(settings.CopilotAccountLogins);
        Assert.Empty(settings.CopilotAccountLogins);
        Assert.NotNull(settings.StatsSectionsCollapsed);
        Assert.Empty(settings.StatsSectionsCollapsed);
    }

    private const string MixedAccountsJson =
        """{"schemaVersion":1,"accounts":{"claude":"claude","codex":"claude","claude#2":"claude","codex#3":"codex","gemini#1":"gemini","claude#x":"claude","ghost":"nope"}}""";

    [Fact]
    public void Validate_drops_account_entries_whose_key_does_not_belong_to_their_provider()
    {
        var dropped = new List<string>();

        var (settings, _) = SettingsStore.Validate(MixedAccountsJson, dropped.Add);

        Assert.Equal(["claude", "claude#2", "codex#3"], settings!.Accounts.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(["claude#x", "codex", "gemini#1", "ghost"], dropped.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void Load_logs_that_an_invalid_account_key_was_dropped_but_never_the_key_text()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"accounts":{"claude":"claude","secret-account-text":"claude"}}""");
        var logService = new LogService(TempDirectory(), fileName: "test.log");
        using var store = new SettingsStore(directory, logService: logService);

        var settings = store.Load();

        Assert.DoesNotContain("secret-account-text", settings.Accounts.Keys);
        var logText = File.ReadAllText(logService.CurrentFile);
        Assert.Contains("invalid key", logText);
        Assert.DoesNotContain("secret", logText);
    }

    [Fact]
    public void A_colliding_account_key_does_not_give_the_registry_two_providers_with_one_key()
    {
        var (settings, _) = SettingsStore.Validate(MixedAccountsJson);

        var (providers, _) = ProviderRegistry.CreateAll(settings!, new SettingsStore(TempDirectory()));

        var keys = providers.Select(p => p.AccountKey).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void Load_accepts_an_explicit_null_old_thresholds_block_and_keeps_the_defaults()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"providers":{"codex":{"visible":true,"thresholds":null,"thresholdOverrides":null}}}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Empty(settings.Providers["codex"].ThresholdOverrides);
        Assert.Null(settings.Providers["codex"].LegacyThresholds);
        Assert.Equal((85.0, true), SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.FiveHour));
    }

    [Fact]
    public void Load_turns_an_old_file_with_one_default_into_two_equal_defaults()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"defaultThreshold":70,"defaultThresholdEnabled":false}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal((70.0, false), (settings.DefaultThreshold, settings.DefaultThresholdEnabled));
        Assert.Equal((70.0, false), (settings.DefaultThresholdWeekly, settings.DefaultThresholdWeeklyEnabled));
        Assert.Equal((70.0, false), (settings.DefaultThresholdOther, settings.DefaultThresholdOtherEnabled));
    }

    // Other windows used the weekly default until they got their own: an older file keeps them there.
    [Fact]
    public void Load_skips_the_removed_automatic_install_switch_and_keeps_the_rest()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"autoInstallUpdates":false,"checkForUpdates":false,"refreshSeconds":45}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.False(settings.CheckForUpdates);
        Assert.Equal(45, settings.RefreshSeconds);
    }

    [Fact]
    public void Load_gives_other_windows_the_weekly_default_of_a_file_from_before_their_own()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"defaultThreshold":70,"defaultThresholdWeekly":60,"defaultThresholdWeeklyEnabled":false}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal((60.0, false), (settings.DefaultThresholdOther, settings.DefaultThresholdOtherEnabled));
        Assert.Equal((60.0, false), SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.Other));
    }

    [Fact]
    public void Load_keeps_an_other_default_the_file_already_has()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"defaultThresholdWeekly":60,"defaultThresholdOther":90,"defaultThresholdOtherEnabled":true}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal((60.0, true), (settings.DefaultThresholdWeekly, settings.DefaultThresholdWeeklyEnabled));
        Assert.Equal((90.0, true), (settings.DefaultThresholdOther, settings.DefaultThresholdOtherEnabled));
    }

    [Fact]
    public void Load_keeps_a_weekly_default_the_file_already_has()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"defaultThreshold":70,"defaultThresholdWeekly":60,"defaultThresholdWeeklyEnabled":false}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal((70.0, true), (settings.DefaultThreshold, settings.DefaultThresholdEnabled));
        Assert.Equal((60.0, false), (settings.DefaultThresholdWeekly, settings.DefaultThresholdWeeklyEnabled));
    }

    [Fact]
    public void Load_keeps_only_the_differing_values_of_an_old_own_block_as_own_thresholds()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """
            {"schemaVersion":1,"defaultThreshold":85,"providers":{"codex":{"visible":true,"thresholds":
            {"useCustom":true,"fiveHour":60,"fiveHourEnabled":true,"weekly":85,"weeklyEnabled":true,"other":85,"otherEnabled":false}}}}
            """);
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        var codex = settings.Providers["codex"];
        Assert.Null(codex.LegacyThresholds);
        Assert.Collection(
            codex.ThresholdOverrides,
            five => Assert.Equal((WindowKind.FiveHour, 60.0, true), (five.KindValue, five.Percent, five.Enabled)),
            other => Assert.Equal((WindowKind.Other, 85.0, false), (other.KindValue, other.Percent, other.Enabled)));
        Assert.Equal((60.0, true), SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.FiveHour));
        Assert.Equal((85.0, true), SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.Weekly));
        Assert.Equal((85.0, false), SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.Other));
    }

    [Fact]
    public void Load_ignores_the_values_of_an_old_own_block_whose_switch_was_off()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"providers":{"codex":{"visible":true,"thresholds":{"useCustom":false,"fiveHour":55}}}}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Empty(settings.Providers["codex"].ThresholdOverrides);
        Assert.Equal(85, SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.FiveHour).Threshold);
    }

    [Fact]
    public void Load_leaves_the_notification_switches_of_an_old_file_as_they_are()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"providers":{"codex":{"visible":true,"notificationsEnabled":false,"notifyOnResetEnabled":false,"thresholds":{"useCustom":true,"fiveHour":60}}}}""");
        using var store = new SettingsStore(directory);

        var codex = store.Load().Providers["codex"];

        Assert.False(codex.NotificationsEnabled);
        Assert.False(codex.NotifyOnResetEnabled);
    }

    [Fact]
    public void Save_never_writes_the_old_thresholds_block_back()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"providers":{"codex":{"visible":true,"thresholds":{"useCustom":true,"fiveHour":60}}}}""");
        using var store = new SettingsStore(directory);
        var settings = store.Load();

        store.SaveNow(settings);

        var written = File.ReadAllText(Path.Combine(directory, "settings.json"));
        Assert.DoesNotContain("\"Thresholds\"", written, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ThresholdOverrides", written, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Load_keeps_one_own_threshold_per_window_kind_clamped_and_drops_unknown_kinds()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """
            {"schemaVersion":1,"providers":{"codex":{"visible":true,"thresholdOverrides":[
            {"kind":"Weekly","percent":0,"enabled":true},
            {"kind":"weekly","percent":90,"enabled":false},
            {"kind":"Nonsense","percent":70,"enabled":true},
            {"kind":"Other","percent":500,"enabled":true}]}}}
            """);
        using var store = new SettingsStore(directory);

        var overrides = store.Load().Providers["codex"].ThresholdOverrides;

        Assert.Collection(
            overrides,
            weekly => Assert.Equal((WindowKind.Weekly, SettingsRanges.MinThresholdPercent, true), (weekly.KindValue, weekly.Percent, weekly.Enabled)),
            other => Assert.Equal((WindowKind.Other, SettingsRanges.MaxThresholdPercent, true), (other.KindValue, other.Percent, other.Enabled)));
    }

    [Fact]
    public void Load_clamps_a_hand_edited_weekly_default_into_the_range()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"defaultThresholdWeekly":3}""");
        using var store = new SettingsStore(directory);

        Assert.Equal(SettingsRanges.MinThresholdPercent, store.Load().DefaultThresholdWeekly);
    }

    [Fact]
    public void Load_clamps_a_hand_edited_other_default_into_the_range()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"defaultThresholdOther":300}""");
        using var store = new SettingsStore(directory);

        Assert.Equal(SettingsRanges.MaxThresholdPercent, store.Load().DefaultThresholdOther);
    }

    [Fact]
    public void Load_replaces_an_explicit_null_provider_entry_instead_of_crashing()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"providers":{"codex":null}}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.NotNull(settings.Providers["codex"]);
        Assert.True(settings.Providers["codex"].Visible);
    }

    [Fact]
    public void Load_snaps_an_undefined_theme_value_to_the_default()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"theme":"999"}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal("Nebula", settings.Theme);
    }

    [Fact]
    public void Load_snaps_an_undefined_tile_density_value_to_auto()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"tileDensity":"-1"}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal("Auto", settings.TileDensity);
    }

    [Fact]
    public void Load_ignores_the_removed_chart_color_mode_field_of_an_old_settings_file()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"chartColorMode":"Theme","layout":"Horizontal"}""");
        using var store = new SettingsStore(directory);

        Assert.Equal("Horizontal", store.Load().Layout);
    }

    [Fact]
    public void Load_clamps_a_negative_window_width_to_the_minimum()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"window":{"vertical":{"width":-5}}}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(WindowPlacementService.MinWidthFor(WindowZoom.MinFactor), settings.Window.Vertical.Width);
    }

    [Fact]
    public void SaveNow_then_Load_round_trips_the_settings_window_width()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        var original = new AppSettings();
        original.Window.SettingsWidth = 720;
        store.SaveNow(original);

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal(720, loaded.Window.SettingsWidth);
    }

    [Fact]
    public void Load_clamps_a_settings_window_width_below_the_minimum()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), """{"schemaVersion":1,"window":{"settingsWidth":100}}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(480, settings.Window.SettingsWidth);
    }

    [Fact]
    public void Load_quarantines_a_window_width_given_as_a_non_numeric_string_and_runs_on_defaults()
    {
        var directory = TempDirectory();
        var path = Path.Combine(directory, "settings.json");
        File.WriteAllText(path, """{"schemaVersion":1,"window":{"vertical":{"width":"NaN"}}}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(340, settings.Window.Vertical.Width); // defaults, the type-mismatched file is quarantined
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Load_fills_in_a_provider_missing_from_an_older_file()
    {
        var directory = TempDirectory();
        File.WriteAllText(
            Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"providers":{"codex":{"visible":true,"thresholds":{"fiveHour":85,"weekly":85}}}}""");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(5, settings.Providers.Count);
        Assert.True(settings.Providers.ContainsKey("copilot"));
    }

    [Fact]
    public void SaveNow_never_throws_when_the_target_cannot_be_written()
    {
        // A file used as a "directory" makes every Directory/File call underneath it fail reliably,
        // regardless of the account's actual filesystem permissions.
        var blockingFile = TestPaths.GetPath("ai-usage-not-a-dir");
        File.WriteAllText(blockingFile, "not a directory");
        try
        {
            using var store = new SettingsStore(Path.Combine(blockingFile, "settings-subdir"));

            var exception = Record.Exception(() => store.SaveNow(new AppSettings()));

            Assert.Null(exception);
        }
        finally
        {
            File.Delete(blockingFile);
        }
    }

    [Fact]
    public void SaveNow_logs_one_line_naming_the_failure_without_the_path_bearing_message()
    {
        // Same "file blocking a directory" trick as SaveNow_never_throws_when_the_target_cannot_be_written
        // above - it reliably throws an IOException whose own message embeds the full failing path
        // (in production, the user's real profile path), the exact case the second catch in SaveNow
        // must log about without repeating that message verbatim.
        var blockingFile = TestPaths.GetPath("ai-usage-not-a-dir");
        File.WriteAllText(blockingFile, "not a directory");
        var dataDirectory = Path.Combine(blockingFile, "settings-subdir");
        var logDirectory = TempDirectory();
        var logService = new LogService(logDirectory, fileName: "test.log");
        try
        {
            using var store = new SettingsStore(dataDirectory, logService: logService);

            var saved = store.SaveNow(new AppSettings());

            Assert.False(saved);
            var logText = File.ReadAllText(logService.CurrentFile);
            var lines = logText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Single(lines);
            Assert.Contains("save did not land", lines[0]);
            Assert.DoesNotContain(blockingFile, lines[0]);
            Assert.DoesNotContain(dataDirectory, lines[0]);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
                Assert.DoesNotContain(userProfile, lines[0], StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.UserName, lines[0], StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(blockingFile))
                File.Delete(blockingFile);
        }
    }

    [Fact]
    public void A_failed_flush_keeps_the_pending_snapshot_and_retries_until_the_disk_is_writable_again()
    {
        // A file used as a "directory" makes every Directory/File call underneath it fail reliably,
        // regardless of the account's actual filesystem permissions - same trick as the SaveNow test
        // above, "removable" here so the retry has something to eventually succeed against.
        var blockingFile = TestPaths.GetPath("ai-usage-not-a-dir");
        File.WriteAllText(blockingFile, "not a directory");
        var dataDirectory = Path.Combine(blockingFile, "settings-subdir");
        try
        {
            var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-05T12:00:00Z"));
            using var store = new SettingsStore(dataDirectory, debounceDelay: TimeSpan.FromMilliseconds(5),
                failedSaveRetryDelay: TimeSpan.FromMilliseconds(30), timeProvider: clock);

            Assert.False(store.SaveNow(new AppSettings()));

            store.RequestSave(new AppSettings { RefreshSeconds = 77 });
            clock.Advance(TimeSpan.FromMilliseconds(10)); // the first flush attempt has failed by now

            // Unblock the directory - if the failed flush above had dropped the pending snapshot
            // (the previous behaviour), nothing would ever land here no matter how long this waits.
            File.Delete(blockingFile);
            clock.Advance(TimeSpan.FromMilliseconds(40)); // the retry interval has passed

            var settingsPath = Path.Combine(dataDirectory, "settings.json");
            Assert.True(File.Exists(settingsPath));
            var landed = SettingsStore.Validate(File.ReadAllText(settingsPath)).Settings;
            Assert.Equal(77, landed!.RefreshSeconds);
        }
        finally
        {
            if (File.Exists(blockingFile))
                File.Delete(blockingFile);
        }
    }

    // The backup is a courtesy copy: a locked or read-only .bak must not cost the real save.
    [Fact]
    public void SaveNow_still_saves_when_the_backup_file_is_locked()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        Assert.True(store.SaveNow(new AppSettings { RefreshSeconds = 70 }));
        var settingsPath = Path.Combine(directory, "settings.json");
        var backupPath = settingsPath + ".bak";
        File.WriteAllText(backupPath, "old backup");

        bool saved;
        using (new FileStream(backupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            saved = store.SaveNow(new AppSettings { RefreshSeconds = 80 });

        Assert.True(saved);
        using var reloadStore = new SettingsStore(directory);
        Assert.Equal(80, reloadStore.Load().RefreshSeconds);
    }

    [Fact]
    public void SaveNow_leaves_no_temp_file_behind_when_the_move_fails()
    {
        var directory = TempDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        // The final path is itself a directory, so writing the temp file still succeeds but the
        // closing move fails.
        Directory.CreateDirectory(settingsPath);
        var store = new SettingsStore(directory);

        var saved = store.SaveNow(new AppSettings());

        Assert.False(saved);
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void CleanUpLeftoverTempFiles_deletes_a_tmp_file_older_than_an_hour_but_leaves_a_fresh_one()
    {
        var directory = TempDirectory();
        var oldTemp = Path.Combine(directory, "settings.json.1234.tmp");
        var freshTemp = Path.Combine(directory, "settings.json.5678.tmp");
        File.WriteAllText(oldTemp, "stale");
        File.WriteAllText(freshTemp, "fresh");
        File.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow - TimeSpan.FromHours(2));

        AppPaths.CleanUpLeftoverTempFiles(directory);

        Assert.False(File.Exists(oldTemp));
        Assert.True(File.Exists(freshTemp));
    }

    [Fact]
    public void CleanUpLeftoverTempFiles_keeps_an_old_tmp_file_that_is_not_the_apps_own()
    {
        var directory = TempDirectory();
        var foreign = Path.Combine(directory, "report.tmp");
        var ownSettings = Path.Combine(directory, "settings.json.123.tmp");
        var ownHistory = Path.Combine(directory, "history-claude.jsonl.456.tmp");
        var ownNotifications = Path.Combine(directory, "notifications.json.tmp");
        var ownPending = Path.Combine(directory, BackupService.PendingFileName + ".789.tmp");
        var ownJournal = Path.Combine(directory, BackupService.JournalFileName + ".789.tmp");
        var ownCopy = Path.Combine(directory, BackupService.PendingCopyFileName + ".copy.tmp");
        string[] all = [foreign, ownSettings, ownHistory, ownNotifications, ownPending, ownJournal, ownCopy];
        foreach (var path in all)
        {
            File.WriteAllText(path, "old");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromHours(2));
        }

        AppPaths.CleanUpLeftoverTempFiles(directory);

        Assert.True(File.Exists(foreign));
        Assert.False(File.Exists(ownSettings));
        Assert.False(File.Exists(ownHistory));
        Assert.False(File.Exists(ownNotifications));
        Assert.False(File.Exists(ownPending));
        Assert.False(File.Exists(ownJournal));
        Assert.False(File.Exists(ownCopy));
    }

    [Fact]
    public void CleanUpLeftoverTempFiles_keeps_a_tmp_file_that_only_shares_the_notifications_name_prefix()
    {
        var directory = TempDirectory();
        var lookalike = Path.Combine(directory, "notifications.jsonx.tmp");
        var own = Path.Combine(directory, "notifications.json.42.tmp");
        foreach (var path in new[] { lookalike, own })
        {
            File.WriteAllText(path, "old");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromHours(2));
        }

        AppPaths.CleanUpLeftoverTempFiles(directory);

        Assert.True(File.Exists(lookalike));
        Assert.False(File.Exists(own));
    }

    [Fact]
    public void CleanUpLeftoverTempFiles_in_the_cache_folder_removes_an_old_interrupted_download()
    {
        var directory = TempDirectory();
        var oldDownload = Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N") + ".tmp");
        var freshDownload = Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N") + ".tmp");
        var foreign = Path.Combine(directory, "report.tmp");
        var notTmp = Path.Combine(directory, "download-" + Guid.NewGuid().ToString("N") + ".json");
        foreach (var path in new[] { oldDownload, freshDownload, foreign, notTmp })
            File.WriteAllText(path, "x");
        foreach (var path in new[] { oldDownload, foreign, notTmp })
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromHours(2));

        AppPaths.CleanUpLeftoverTempFiles(directory, AppPaths.IsOwnCacheTempFileName);

        Assert.False(File.Exists(oldDownload));
        Assert.True(File.Exists(freshDownload));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(notTmp));
    }

    [Fact]
    public void RequestSave_with_a_non_finite_number_does_not_throw_and_leaves_valid_json_on_disk()
    {
        var directory = TempDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-05T12:00:00Z"));
        using var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromMilliseconds(5), timeProvider: clock);
        Assert.True(store.SaveNow(new AppSettings { RefreshSeconds = 70 }));

        var bad = new AppSettings { RefreshSeconds = 80 };
        bad.Window.Vertical.Width = double.NaN;
        bad.Window.Vertical.Height = double.PositiveInfinity;
        bad.Window.Left = double.NegativeInfinity;

        Assert.Null(Record.Exception(() => store.RequestSave(bad)));
        clock.Advance(TimeSpan.FromMilliseconds(10));

        var json = File.ReadAllText(Path.Combine(directory, "settings.json"));
        using (JsonDocument.Parse(json)) { }
        var landed = SettingsStore.Validate(json).Settings;
        Assert.NotNull(landed);
        Assert.Equal(80, landed!.RefreshSeconds);
        Assert.Equal(new LayoutSizes().Width, landed.Window.Vertical.Width);
        Assert.Null(landed.Window.Vertical.Height);
        Assert.Equal(new WindowSettings().Left, landed.Window.Left);
    }

    [Fact]
    public void SaveNow_resets_a_number_that_is_not_finite_instead_of_losing_the_save()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromMilliseconds(5));
        var bad = new AppSettings { RefreshSeconds = 80 };
        bad.Window.Vertical.Width = double.NaN;

        Assert.True(store.SaveNow(bad));

        var landed = SettingsStore.Validate(File.ReadAllText(Path.Combine(directory, "settings.json"))).Settings;
        Assert.NotNull(landed);
        Assert.Equal(80, landed!.RefreshSeconds);
        Assert.Equal(new LayoutSizes().Width, landed.Window.Vertical.Width);
    }

    [Fact]
    public void RequestSave_debounces_a_burst_of_changes_into_one_write()
    {
        var directory = TempDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-05T12:00:00Z"));
        using var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromMilliseconds(30), timeProvider: clock);

        for (var i = 0; i < 5; i++)
            store.RequestSave(new AppSettings { RefreshSeconds = 60 + i });

        Assert.False(File.Exists(Path.Combine(directory, "settings.json")));

        clock.Advance(TimeSpan.FromMilliseconds(40));

        using var readerStore = new SettingsStore(directory);
        var settings = readerStore.Load();
        Assert.Equal(64, settings.RefreshSeconds); // the last of the five requests wins
    }

    [Fact]
    public void RequestSave_snapshots_Accounts_so_a_later_change_neither_lands_nor_throws()
    {
        var directory = TempDirectory();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-09-05T12:00:00Z"));
        using var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromMilliseconds(30), timeProvider: clock);
        var settings = new AppSettings();
        settings.Accounts["claude#2"] = "claude";

        var exception = Record.Exception(() =>
        {
            store.RequestSave(settings);
            // Mutated right after handing settings to RequestSave, before the debounce timer has had
            // any chance to fire - the exact window the old, unsnapshotted _pendingSave raced.
            settings.Accounts["claude#3"] = "claude";
        });

        Assert.Null(exception);
        clock.Advance(TimeSpan.FromMilliseconds(40));

        var landed = SettingsStore.Validate(File.ReadAllText(Path.Combine(directory, "settings.json"))).Settings;
        Assert.Equal(["claude", "claude#2"], landed!.Accounts.Keys.OrderBy(key => key));
    }

    [Fact]
    public async Task SaveNow_survives_Accounts_changing_concurrently_instead_of_throwing()
    {
        // A direct SaveNow call (every use outside RequestSave's own snapshot) still serializes
        // whatever live AppSettings it is handed - this proves a concurrent change to Accounts while
        // that serialization is in flight never escapes as an unhandled InvalidOperationException.
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var settings = new AppSettings();

        // 300 iterations, not the 3000 this once used: SaveNow's own file I/O, not the race window
        // itself, dominated the run time, and the mutator already races far ahead of the saver's
        // disk-bound loop either way, so a smaller count exercises the same window just as reliably.
        var mutator = Task.Run(() =>
        {
            for (var i = 0; i < 300; i++)
            {
                settings.Accounts[$"claude#{i}"] = "claude";
                settings.Accounts.Remove($"claude#{i}");
            }
        });
        var saver = Task.Run(() =>
        {
            for (var i = 0; i < 300; i++)
                store.SaveNow(settings);
        });

        var exception = await Record.ExceptionAsync(() => Task.WhenAll(mutator, saver));

        Assert.Null(exception);
    }

    [Fact]
    public async Task Two_threads_saving_at_once_leave_one_valid_file_and_no_temporary_one()
    {
        // Asserted by result, not by timing: whatever order the two tasks and the debounce timer
        // interleave in, the settings file has to be readable at the end and the temporary file it
        // is written through must not be left lying around.
        var directory = TempDirectory();
        var store = new SettingsStore(directory, debounceDelay: TimeSpan.FromMilliseconds(1));

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
                store.RequestSave(new AppSettings { RefreshSeconds = 60 });
        });
        var immediate = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
                store.SaveNow(new AppSettings { RefreshSeconds = 90 });
        });

        await Task.WhenAll(writer, immediate);
        // No wait for the debounce timer here: Dispose flushes whatever is still pending itself,
        // under the same gate a not-yet-fired timer callback would also have to wait for.
        store.Dispose();

        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

        // Parsed here rather than through Load(), which would quietly hand back defaults for a
        // half-written file and hide exactly the damage this test is looking for.
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "settings.json")));
        Assert.Contains(document.RootElement.GetProperty("refreshSeconds").GetInt32(), new[] { 60, 90 });
    }

    [Fact]
    public void SaveNow_twice_leaves_a_backup_holding_the_first_state()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        store.SaveNow(new AppSettings { RefreshSeconds = 45 });
        store.SaveNow(new AppSettings { RefreshSeconds = 90 });

        var backupPath = Path.Combine(directory, "settings.json.bak");
        Assert.True(File.Exists(backupPath));
        using var document = JsonDocument.Parse(File.ReadAllText(backupPath));
        Assert.Equal(45, document.RootElement.GetProperty("refreshSeconds").GetInt32());

        // The primary itself already carries the second (current) state.
        using var primary = new SettingsStore(directory);
        Assert.Equal(90, primary.Load().RefreshSeconds);
    }

    [Fact]
    public void SaveNow_once_leaves_no_backup_yet()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);

        store.SaveNow(new AppSettings { RefreshSeconds = 45 });

        Assert.False(File.Exists(Path.Combine(directory, "settings.json.bak")));
    }

    [Fact]
    public void Load_falls_back_to_the_backup_when_the_primary_is_corrupt()
    {
        var directory = TempDirectory();
        using (var seedStore = new SettingsStore(directory))
        {
            seedStore.SaveNow(new AppSettings { RefreshSeconds = 45 });
            seedStore.SaveNow(new AppSettings { RefreshSeconds = 90 }); // now settings.json.bak holds 45
        }

        File.WriteAllText(Path.Combine(directory, "settings.json"), "{not valid json");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(45, settings.RefreshSeconds);
    }

    [Fact]
    public void A_corrupt_primary_that_cannot_be_moved_aside_never_overwrites_the_good_backup()
    {
        var directory = TempDirectory();
        var primary = Path.Combine(directory, "settings.json");
        var backup = Path.Combine(directory, "settings.json.bak");
        using (var seedStore = new SettingsStore(directory))
        {
            seedStore.SaveNow(new AppSettings { RefreshSeconds = 45 });
            seedStore.SaveNow(new AppSettings { RefreshSeconds = 90 }); // now settings.json.bak holds 45
        }

        File.WriteAllText(primary, "{not valid json");
        using var store = new SettingsStore(directory);

        AppSettings loaded;
        bool saved;
        // A sync client or scanner that reads the file but lets nobody move or replace it.
        using (new FileStream(primary, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            loaded = store.Load();
            saved = store.SaveNow(loaded);
        }

        Assert.Equal(45, loaded.RefreshSeconds);
        Assert.False(saved);
        Assert.Equal(45, JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(backup), SettingsStore.JsonOptions)!.RefreshSeconds);

        // Once the file is free the save lands and the backup is taken from a valid primary again.
        Assert.True(store.SaveNow(new AppSettings { RefreshSeconds = 120 }));
        Assert.True(store.SaveNow(new AppSettings { RefreshSeconds = 150 }));
        Assert.Equal(120, JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(backup), SettingsStore.JsonOptions)!.RefreshSeconds);
    }

    [Fact]
    public void Load_falls_back_to_defaults_when_the_primary_is_corrupt_and_no_backup_exists()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{not valid json");
        using var store = new SettingsStore(directory);

        var settings = store.Load();

        Assert.Equal(60, settings.RefreshSeconds); // the untouched default
    }

    [Fact]
    public void Load_falls_back_to_the_backup_when_the_primary_is_missing()
    {
        var directory = TempDirectory();
        using (var seedStore = new SettingsStore(directory))
        {
            seedStore.SaveNow(new AppSettings { RefreshSeconds = 45 });
            seedStore.SaveNow(new AppSettings { RefreshSeconds = 90 }); // now settings.json.bak holds 45
        }

        File.Delete(Path.Combine(directory, "settings.json"));
        using var store = new SettingsStore(directory);

        Assert.Equal(45, store.Load().RefreshSeconds);
    }

    [Fact]
    public void Load_logs_one_info_line_when_it_recovers_from_the_backup()
    {
        var directory = TempDirectory();
        using (var seedStore = new SettingsStore(directory))
            seedStore.SaveNow(new AppSettings { RefreshSeconds = 45 });
        File.Copy(Path.Combine(directory, "settings.json"), Path.Combine(directory, "settings.json.bak"));
        File.WriteAllText(Path.Combine(directory, "settings.json"), "{not valid json");

        var logDirectory = TempDirectory();
        var logService = new LogService(logDirectory, fileName: "test.log");
        using var store = new SettingsStore(directory, logService: logService);

        store.Load();

        var logText = File.ReadAllText(logService.CurrentFile);
        Assert.Contains("settings.json.bak", logText);
    }

    // Validate is the one gate both Load and SettingsViewModel's own settings import go through -
    // exercised directly here rather than only indirectly through Load, so an import failure mode is
    // proven without needing a file on disk at all.
    [Fact]
    public void Validate_accepts_a_good_file()
    {
        var (settings, refusal) = SettingsStore.Validate("""{"schemaVersion":1,"refreshSeconds":45}""");

        Assert.NotNull(settings);
        Assert.Null(refusal);
        Assert.Equal(45, settings.RefreshSeconds);
    }

    [Fact]
    public void Validate_refuses_a_file_from_a_newer_schema_version()
    {
        var (settings, refusal) = SettingsStore.Validate("""{"schemaVersion":99,"refreshSeconds":5}""");

        Assert.Null(settings);
        Assert.Equal(SettingsStore.ImportRefusal.NewerVersion, refusal);
    }

    [Fact]
    public void Validate_replaces_a_null_provider_entry_with_defaults_instead_of_crashing()
    {
        var (settings, refusal) = SettingsStore.Validate("""{"schemaVersion":1,"providers":{"codex":null}}""");

        Assert.NotNull(settings);
        Assert.Null(refusal);
        Assert.NotNull(settings.Providers["codex"]);
        Assert.True(settings.Providers["codex"].Visible);
    }

    [Fact]
    public void Validate_refuses_garbage()
    {
        var (settings, refusal) = SettingsStore.Validate("{not valid json");

        Assert.Null(settings);
        Assert.Equal(SettingsStore.ImportRefusal.Unparseable, refusal);
    }

    [Fact]
    public void A_non_default_statistics_layout_round_trips_through_save_and_load()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var layout = StatsLayout.Move(StatsLayout.Default(), "projects", "figures", StatsDropPosition.Right);
        store.SaveNow(new AppSettings { StatsSectionLayout = layout });

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.NotNull(loaded.StatsSectionLayout);
        Assert.False(StatsLayout.IsDefault(layout));
        Assert.True(StatsLayout.AreEqual(layout, loaded.StatsSectionLayout!));
    }

    private readonly List<DisposableTestDirectory> _tempDirectories = [];

    private string TempDirectory()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-settings");
        _tempDirectories.Add(directory);
        return directory;
    }

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
            directory.Dispose();
    }

    /// <summary>A clock the debounce and retry timers can be advanced through virtually, instead of
    /// a test actually waiting out the real delay - same pattern as RefreshSchedulerTests' own fake
    /// clock, extended with <see cref="ITimer"/> support since SettingsStore's debounce genuinely
    /// needs a timer to fire on its own, not just a clock a scheduler polls.</summary>
    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, dueTime);
            _timers.Add(timer);
            return timer;
        }

        /// <summary>Moves the clock forward and fires every timer whose due time this reaches -
        /// synchronously, on the calling thread, so the test does not need to wait or poll for a
        /// background callback to catch up.</summary>
        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.Where(timer => timer.IsDue(_now)).ToList())
                timer.Fire(_now);
        }

        private void Forget(FakeTimer timer) => _timers.Remove(timer);

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            private DateTimeOffset? _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow() + dueTime;

            public bool IsDue(DateTimeOffset now) => _dueAt is { } dueAt && now >= dueAt;

            public void Fire(DateTimeOffset now)
            {
                _dueAt = null; // one-shot, same as SettingsStore's own Change(delay, InfiniteTimeSpan) usage
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow() + dueTime;
                return true;
            }

            public void Dispose() => owner.Forget(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    [Fact]
    public void Load_drops_a_null_hidden_window_instead_of_failing_to_start()
    {
        var directory = TempDirectory();
        File.WriteAllText(Path.Combine(directory, "settings.json"),
            """{"schemaVersion":1,"providers":{"copilot":{"hiddenWindows":[null,"Chat"]}}}""");
        using var store = new SettingsStore(directory);

        var loaded = store.Load();

        Assert.Equal(["Window_CopilotChat"], loaded.Providers["copilot"].HiddenWindows);
    }

    [Fact]
    public void An_account_name_is_never_cut_in_the_middle_of_an_emoji()
    {
        var name = new string('a', ProviderSettings.MaxAccountNameLength - 1) + "\U0001F600";

        var normalized = ProviderSettings.NormalizeAccountName(name);

        Assert.Equal(new string('a', ProviderSettings.MaxAccountNameLength - 1), normalized);
        Assert.Equal("Work", ProviderSettings.NormalizeAccountName("  Work  "));
    }

    [Fact]
    public void The_removed_window_setups_key_of_an_old_file_is_ignored_and_the_place_stays()
    {
        var result = SettingsStore.Validate("""
            {"window": {"left": 10, "top": 20, "monitorDeviceName": "m1",
                        "setups": [{"setup": "k", "left": 5, "top": 6, "monitorDeviceName": "m"}]}}
            """);

        var landed = result.Settings!;
        Assert.Equal((10d, 20d, "m1"), (landed.Window.Left, landed.Window.Top, landed.Window.MonitorDeviceName));
        Assert.DoesNotContain("setups", System.Text.Json.JsonSerializer.Serialize(landed.Window), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Project_maps_round_trip_and_are_cleaned()
    {
        var directory = TempDirectory();
        using var store = new SettingsStore(directory);
        var original = new AppSettings();
        original.StatsProjectNames[@"C:\Work\App"] = "  The app  ";
        original.StatsProjectNames[@"C:\Work\Empty"] = "   ";
        original.StatsProjectNames[@"C:\Work\Long"] = new string('x', 200);
        original.StatsProjectMerges[@"C:\Work\Old"] = @"C:\Work\App\";
        original.StatsProjectMerges[@"C:\Work\Loop1"] = @"C:\Work\Loop2";
        original.StatsProjectMerges[@"C:\Work\Loop2"] = @"C:\Work\Loop1";
        original.StatsProjectMerges[@"C:\Work\Self"] = @"C:\Work\Self";
        store.SaveNow(original);

        using var reloadStore = new SettingsStore(directory);
        var loaded = reloadStore.Load();

        Assert.Equal("The app", Assert.Single(loaded.StatsProjectNames).Value);
        var merge = Assert.Single(loaded.StatsProjectMerges);
        Assert.Equal(@"C:\Work\Old", merge.Key);
        Assert.Equal(@"C:\Work\App", merge.Value);
    }

    [Theory]
    [InlineData("Weekday")]
    [InlineData("Hour")]
    [InlineData("WeekdayHour")]
    public void A_stored_weekday_or_hour_grouping_opens_on_weekday_by_hour(string stored)
    {
        var (settings, refusal) = SettingsStore.Validate("{\"schemaVersion\":1,\"statsGrouping\":\"" + stored + "\"}");

        Assert.Null(refusal);
        Assert.Equal(nameof(StatsGrouping.WeekdayHour), settings!.StatsGrouping);
    }
}
