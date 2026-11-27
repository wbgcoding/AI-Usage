using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public partial class SettingsViewModelTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly List<DisposableTestDirectory> _tempDirectories = [];

    private string TempDirectory()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-settings-viewmodel");
        _tempDirectories.Add(directory);
        return directory;
    }

    private readonly List<string> _moveTargets = [];

    /// <summary>A folder to move the data to: next to the test binaries, because a destination under
    /// the temp folder is refused.</summary>
    private string MoveTarget()
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "move-target-" + Guid.NewGuid().ToString("N"))).FullName;
        _moveTargets.Add(directory);
        return directory;
    }

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
            directory.Dispose();
        foreach (var directory in _moveTargets)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Stands in for the real pack-URI load, which needs a live Application this test
    /// project deliberately has none of (same reasoning as ThemeServiceTests.FakeLoad) - reads the
    /// same real theme file ThemeTokenTests reads, copied to ThemeFixtures at build time, so a
    /// SettingsViewModel built through this loader sees exactly the colours the shipped theme
    /// actually has.</summary>
    private static ResourceDictionary LoadThemeFixture(Uri uri)
    {
        var fileName = Path.GetFileName(uri.OriginalString);
        var path = Path.Combine(AppContext.BaseDirectory, "ThemeFixtures", fileName);
        using var stream = File.OpenRead(path);
        return (ResourceDictionary)XamlReader.Load(stream);
    }

    private (SettingsViewModel Vm, AppSettings Settings) Build(AppSettings? settings = null, bool fakeAutostartEnabled = false,
        Func<string, string?>? askForSettingsExportPath = null, Func<string?>? askForSettingsImportPath = null,
        Func<CancellationToken, Task<UpdateCheck.Release?>>? fetchLatestRelease = null,
        IReadOnlyList<FakeProvider>? providers = null, Action<string>? showMessage = null, string? historyDirectory = null,
        string? dataDirectory = null, Func<string, string?>? askForBackupSavePath = null, Func<string?>? askForBackupOpenPath = null,
        Func<string, string, bool>? confirmRestore = null, Func<bool>? restartApp = null, Stats.StatsStore? statsStore = null,
        SettingsStore? settingsStore = null)
    {
        settings ??= new AppSettings();
        providers ??= [new("codex"), new("claude"), new("gemini"), new("copilot")];
        settingsStore ??= new SettingsStore(dataDirectory ?? TempDirectory());
        var historyStore = new HistoryStore(historyDirectory ?? TempDirectory(), () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        // Never the real AutostartService here - a test that flips Autostart must not touch the
        // actual Windows Run key on whatever machine runs the suite.
        var autostartState = fakeAutostartEnabled;
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => autostartState,
            enableAutostart: _ => { autostartState = true; return true; },
            disableAutostart: () => { autostartState = false; return true; },
            // Never the real LocalizationService.Instance.SetLanguage here either - it is one shared
            // static instance across the whole test run, so a test flipping the language must not
            // leave every other test in the same run reading English or German by execution order.
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            askForSettingsExportPath: askForSettingsExportPath,
            askForSettingsImportPath: askForSettingsImportPath,
            // Never the real MessageBox.Show here - it would pop a real, blocking dialog with no
            // Application around to own it and hang the test run.
            showMessage: showMessage ?? (_ => { }),
            fetchLatestRelease: fetchLatestRelease,
            // Never a real dialog, a real restart or the real data folder's index here either.
            askForBackupSavePath: askForBackupSavePath ?? (_ => null),
            askForBackupOpenPath: askForBackupOpenPath ?? (() => null),
            confirmRestore: confirmRestore ?? ((_, _) => false),
            restartApp: restartApp ?? (() => false),
            statsStore: statsStore ?? new Stats.StatsStore(dataDirectory ?? TempDirectory()));
        // The list of other PCs fills in from a pool thread; a test that records changes must not race it.
        vm.ImportedPcsLoadTask.GetAwaiter().GetResult();
        return (vm, settings);
    }

    /// <summary>Records the property names the view model raises. The view model's history-size load
    /// raises HistorySizeText from a pool thread once it finishes, which would append to the list
    /// while the test thread does the same; waiting for that load first leaves the test thread the
    /// only writer.</summary>
    private static List<string?> RecordChanges(SettingsViewModel vm)
    {
        vm.HistorySizeLoadTask.GetAwaiter().GetResult();
        vm.ImportedPcsLoadTask.GetAwaiter().GetResult();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        return changed;
    }

    [Fact]
    public void An_edit_of_settings_ini_applies_live_through_the_open_window()
    {
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                var directory = TempDirectory();
                using var store = new SettingsStore(directory);
                var (vm, settings) = Build(dataDirectory: directory, settingsStore: store);
                store.EnsureIniFile(settings);
                var dispatcher = Dispatcher.CurrentDispatcher;
                var errors = new List<IniError>();
                store.WatchIni(text =>
                {
                    if (!dispatcher.HasShutdownStarted)
                        dispatcher.Invoke(() => errors.AddRange(SettingsIniApplier.Apply(text, settings, vm, () => throw new InvalidOperationException("the open window applies"))));
                }, TimeSpan.FromMilliseconds(50));

                var path = Path.Combine(directory, SettingsIni.FileName);
                File.WriteAllText(path, File.ReadAllText(path).Replace("theme = System", "theme = Dark").Replace("zoom = 100", "zoom = huge"));

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (settings.Theme != "Dark" && DateTime.UtcNow < deadline)
                {
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) => frame.Continue = false, dispatcher);
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                    timer.Stop();
                }

                Assert.Equal("Dark", settings.Theme);
                Assert.False(vm.MicaOptionVisible);
                Assert.Equal("zoom = huge", Assert.Single(errors).Text);
                Assert.Equal(SettingsIni.Write(settings), File.ReadAllText(path));
                vm.Dispose();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "the STA test did not finish");
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void PickingATheme_updates_the_Mica_option_visibility_live()
    {
        var (vm, _) = Build();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.SetThemeCommand.Execute(AppTheme.Dark);

        Assert.Contains(nameof(SettingsViewModel.MicaOptionVisible), changed);
        Assert.False(vm.MicaOptionVisible);
    }

    [Fact]
    public void TheZoomPickerOffersTheFourStepsAndStoresTheChosenOne()
    {
        var (vm, settings) = Build();
        var changed = RecordChanges(vm);

        Assert.Equal(["90 %", "100 %", "125 %", "150 %"], vm.ZoomChoices.Select(c => c.Label));
        Assert.Equal(100, vm.SelectedZoomChoice?.Value);

        vm.SelectedZoomChoice = vm.ZoomChoices.Single(c => c.Value == 150);

        Assert.Equal(150, vm.ZoomPercent);
        Assert.Equal(150, settings.ZoomPercent);
        Assert.Contains(nameof(SettingsViewModel.ZoomPercent), changed);

        vm.ZoomPercent = 133;
        Assert.Equal(100, settings.ZoomPercent);
        Assert.Equal(100, vm.SelectedZoomChoice?.Value);
    }

    [Fact]
    public void TheFullscreenHideSettingIsSavedAndReportedToTheWindow()
    {
        var (vm, settings) = Build();
        var changed = RecordChanges(vm);
        Assert.True(vm.HideOnFullscreen);

        vm.HideOnFullscreen = false;

        Assert.False(settings.HideOnFullscreen);
        Assert.Contains(nameof(SettingsViewModel.HideOnFullscreen), changed);
    }

    [Fact]
    public void TheSaveEnergySettingIsOnByDefaultAndSaved()
    {
        var (vm, settings) = Build();
        Assert.True(new AppSettings().SaveEnergyOnBattery);
        Assert.True(vm.SaveEnergyOnBattery);

        vm.SaveEnergyOnBattery = false;

        Assert.False(settings.SaveEnergyOnBattery);
    }

    [Fact]
    public void TheWindowLevelPickerFollowsAndDrivesTheMainWindowLevel()
    {
        var (vm, settings) = Build();
        Assert.Equal(WindowLayers.Normal, vm.SelectedWindowLayerChoice?.Value);
        Assert.False(vm.WindowLayerIsOverlay);
        Assert.Equal([WindowLayers.Normal, WindowLayers.OnTop, WindowLayers.Overlay], vm.WindowLayerChoices.Select(c => c.Value));

        vm.SelectedWindowLayerChoice = vm.WindowLayerChoices.Single(c => c.Value == WindowLayers.Overlay);
        Assert.Equal(WindowLayers.Overlay, vm.Main.WindowLayer);
        Assert.Equal(WindowLayers.Overlay, settings.WindowLayer);
        Assert.True(vm.WindowLayerIsOverlay);

        // The tray, the title bar menu or the hotkey changes it while the window is open.
        vm.Main.WindowLayer = WindowLayers.OnTop;
        Assert.Equal(WindowLayers.OnTop, vm.SelectedWindowLayerChoice?.Value);
        Assert.False(vm.WindowLayerIsOverlay);
    }

    [Theory]
    [InlineData(14, 15)]
    [InlineData(16 * 60, 15 * 60)]
    public void RefreshSecondsClampsAndPersists(int input, int expected)
    {
        var (vm, settings) = Build();

        vm.RefreshSeconds = input;

        Assert.Equal(expected, vm.RefreshSeconds);
        Assert.Equal(expected, settings.RefreshSeconds);
    }

    private static ProviderSnapshot FiveHourSnapshot() => new(
        "codex", [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 40, Now.AddHours(2), 300)], null, SourceKind.LocalFile,
        Now, Now, ProviderStatus.Ok, null);

    private static ProviderSnapshot WeeklySnapshot() => new(
        "codex", [new UsageWindow("Window_Weekly", WindowKind.Weekly, 40, Now.AddDays(2), 10080)], null, SourceKind.LocalFile,
        Now, Now, ProviderStatus.Ok, null);

    /// <summary>Adds an own-threshold row through the add button and points it at the given account
    /// and window, the way the user does in the window.</summary>
    private static ThresholdOverrideRowViewModel AddOwnRow(SettingsViewModel vm, string agentId, OverrideWindow window)
    {
        vm.AddThresholdOverrideCommand.Execute(null);
        var row = vm.OverrideRows[^1];
        row.SelectedAgent = vm.AgentChoices.Single(choice => choice.Value == agentId);
        row.SelectedWindow = row.Windows.Single(choice => choice.Value == window);
        return row;
    }

    [Fact]
    public void MovingTheWeeklyDefaultMovesOnlyTheWeeklyBarMarkers()
    {
        var (vm, settings) = Build();
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "codex");
        tile.Apply(WeeklySnapshot(), Now, kind => kind == WindowKind.Weekly ? 99 : null);

        vm.DefaultThresholdWeekly = 62;

        Assert.Equal(62, tile.Rows.Single().ThresholdPercent);
        Assert.Equal(62, settings.DefaultThresholdWeekly);
        Assert.Equal(AppSettings.DefaultThresholdPercent, settings.DefaultThreshold);
        vm.DefaultThresholdWeeklyEnabled = false;
        Assert.False(tile.Rows.Single().ShowThresholdMarker);
        Assert.True(vm.DefaultThresholdEnabled);
    }

    [Fact]
    public void TheWeeklyDefaultClampsIntoTheSliderRange()
    {
        var (vm, settings) = Build();

        vm.DefaultThresholdWeekly = 20;

        Assert.Equal(SettingsRanges.MinThresholdPercent, vm.DefaultThresholdWeekly);
        Assert.Equal(SettingsRanges.MinThresholdPercent, settings.DefaultThresholdWeekly);
    }

    [Fact]
    public void MovingTheDefaultThresholdMovesTheBarMarkersWithoutAnotherFetch()
    {
        var (vm, settings) = Build();
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "codex");
        tile.Apply(FiveHourSnapshot(), Now, kind => kind == WindowKind.FiveHour ? 80 : null);

        vm.DefaultThreshold = 70;

        Assert.Equal(70, tile.Rows.Single().ThresholdPercent);
        vm.DefaultThresholdEnabled = false;
        Assert.False(tile.Rows.Single().ShowThresholdMarker);
    }

    [Fact]
    public void SwitchingOffATilesNotificationsHidesItsBarMarker()
    {
        var (vm, _) = Build();
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "codex");
        tile.Apply(FiveHourSnapshot(), Now, kind => kind == WindowKind.FiveHour ? 80 : null);
        var row = AddOwnRow(vm, "codex", OverrideWindow.AllWindows);

        row.NotificationsEnabled = false;
        Assert.False(tile.Rows.Single().ShowThresholdMarker);
        Assert.Null(tile.Rows.Single().ThresholdPercent);

        row.NotificationsEnabled = true;
        Assert.True(tile.Rows.Single().ShowThresholdMarker);
    }

    [Fact]
    public void MovingAProvidersOwnThresholdMovesItsBarMarkerWithoutAnotherFetch()
    {
        var (vm, _) = Build();
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "codex");
        tile.Apply(FiveHourSnapshot(), Now, kind => kind == WindowKind.FiveHour ? 80 : null);
        var row = AddOwnRow(vm, "codex", OverrideWindow.FiveHour);

        row.Percent = 55;

        Assert.Equal(55, tile.Rows.Single().ThresholdPercent);
    }

    [Fact]
    public async Task ImportingAnotherCustomThresholdMovesTheBarMarkerAtOnce()
    {
        var sourceSettings = new AppSettings();
        sourceSettings.Providers["codex"].ThresholdOverrides = [new ThresholdOverride { Kind = nameof(WindowKind.FiveHour), Percent = 55 }];
        var exportPath = Path.Combine(TempDirectory(), "export-settings.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, _) = Build(askForSettingsImportPath: () => exportPath);
        var tile = targetVm.Main.Tiles.Single(t => t.ProviderId == "codex");
        tile.Apply(FiveHourSnapshot(), Now, kind => kind == WindowKind.FiveHour ? 85 : null);

        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(55, tile.Rows.Single().ThresholdPercent);
    }

    [Fact]
    public void AnExtraAccountsNameArrivingWhileTheWindowIsOpenReachesItsAgentChoiceAndRows()
    {
        var settings = new AppSettings();
        settings.Accounts["claude#2"] = "claude";
        var (vm, _) = Build(settings, providers: [new("codex"), new("claude"), new("claude", "claude#2"), new("gemini"), new("copilot")]);
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "claude#2");
        var row = AddOwnRow(vm, "claude#2", OverrideWindow.Weekly);
        var choice = vm.AgentChoices.Single(c => c.Value == "claude#2");
        Assert.Contains("(2)", choice.Label, StringComparison.Ordinal);

        tile.Apply(
            new ProviderSnapshot("claude#2", [], null, SourceKind.None, Now, null, ProviderStatus.NoLocalData, null) with { AccountLabel = "work" }, Now);

        Assert.Contains("work", choice.Label, StringComparison.Ordinal);
        Assert.Contains("work", row.AgentName, StringComparison.Ordinal);
        Assert.Contains("work", row.PercentFullLabel, StringComparison.Ordinal);
        Assert.Contains("work", row.RemoveFullLabel, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(90, 60)]
    public void RemoteRefreshMinutesClampsAndPersists(int input, int expected)
    {
        var (vm, settings) = Build();

        vm.RemoteRefreshMinutes = input;

        Assert.Equal(expected, vm.RemoteRefreshMinutes);
        Assert.Equal(expected, settings.RemoteRefreshMinutes);
    }

    [Theory]
    [InlineData(6, 7)]
    [InlineData(4000, 3650)]
    public void RetentionDaysSnapsToTheNearestRungAndPersists(int input, int expected)
    {
        var (vm, settings) = Build();

        vm.HistoryRetentionDays = input;

        Assert.Equal(expected, vm.HistoryRetentionDays);
        Assert.Equal(expected, settings.HistoryRetentionDays);
    }

    [Theory]
    [InlineData(45, "45 Sek.")]
    [InlineData(120, "2 Min.")]
    [InlineData(300, "5 Min.")]
    [InlineData(90, "1 Min. 30 Sek.")]
    [InlineData(195, "3 Min. 15 Sek.")]
    public void RefreshSecondsLabelShowsSecondsUnderAMinuteOtherwiseMinutes(int seconds, string expected)
    {
        var (vm, _) = Build();

        vm.RefreshSeconds = seconds;

        Assert.Equal(expected, vm.RefreshSecondsLabel);
    }

    [Fact]
    public void RetentionLabelIsTheBareDurationWithNoSurroundingSentence()
    {
        var (vm, _) = Build();

        vm.HistoryRetentionDays = 90;

        Assert.Equal(DurationFormatter.Describe(90), vm.RetentionLabel);
        // RetentionFullLabel wraps the same value in a sentence ("Keep history for 90 days"),
        // which is strictly longer than the bare value alone.
        Assert.True(vm.RetentionFullLabel.Length > vm.RetentionLabel.Length);
        Assert.Contains(vm.RetentionLabel, vm.RetentionFullLabel);
    }

    [Fact]
    public void AnOwnThresholdRowShowsTheBarePercentValue()
    {
        var (vm, _) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.FiveHour);

        row.Percent = 72;

        Assert.Equal("72 %", row.PercentLabel);
    }

    [Fact]
    public void AnOwnThresholdRowNamesItsOwnAgentNotSomeOtherRows()
    {
        var providers = new List<FakeProvider> { new("claude"), new("codex") };
        var (vm, _) = Build(providers: providers);
        var claudeRow = AddOwnRow(vm, "claude", OverrideWindow.AllWindows);
        var codexRow = AddOwnRow(vm, "codex", OverrideWindow.AllWindows);

        Assert.Contains(claudeRow.AgentName, claudeRow.NotificationsFullLabel);
        Assert.DoesNotContain(codexRow.AgentName, claudeRow.NotificationsFullLabel);
        Assert.Contains(claudeRow.AgentName, claudeRow.NotifyOnResetFullLabel);
    }

    [Fact]
    public void Reordering_a_tile_leaves_the_own_threshold_rows_as_they_are()
    {
        var settings = new AppSettings();
        settings.Providers["claude"].Order = 0;
        settings.Providers["codex"].Order = 1;
        settings.Providers["gemini"].Order = 2;
        settings.Providers["copilot"].Order = 3;
        var (vm, _) = Build(settings);
        var row = AddOwnRow(vm, "codex", OverrideWindow.Weekly);
        row.Percent = 66;

        vm.Main.MoveProviderUpCommand.Execute("codex");

        Assert.Same(row, Assert.Single(vm.OverrideRows));
        Assert.Equal(66, row.Percent);
        Assert.Equal(vm.Main.Tiles.Select(t => t.ProviderId).Order(), vm.AgentChoices.Select(c => c.Value).Order());
    }

    [Fact]
    public void ZoomLabelsFollowTheLanguagesPercentConvention()
    {
        var (vm, _) = Build();

        try
        {
            LocalizationService.Instance.SetLanguage("en");
            Assert.Equal(["90%", "100%", "125%", "150%"], vm.ZoomChoices.Select(c => c.Label));

            LocalizationService.Instance.SetLanguage("de");
            Assert.Equal(["90 %", "100 %", "125 %", "150 %"], vm.ZoomChoices.Select(c => c.Label));
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void LevelExplainerShowsBothLevels()
    {
        var (vm, _) = Build();

        try
        {
            LocalizationService.Instance.SetLanguage("en");
            Assert.Equal(
                "The bar turns yellow above 60% and red above 85%. The default notification matches red.",
                vm.LevelExplainerText);

            LocalizationService.Instance.SetLanguage("de");
            Assert.Equal(
                "Der Balken wird über 60 % gelb und über 85 % rot. Die Vorgabe für die Meldung entspricht Rot.",
                vm.LevelExplainerText);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void ThresholdBelow50ClampsTo50AndWritesTheOwnThresholdIntoTheSettings()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.FiveHour);

        row.Percent = 40;

        Assert.Equal(50, row.Percent);
        var own = Assert.Single(settings.Providers["claude"].ThresholdOverrides);
        Assert.Equal((WindowKind.FiveHour, 50.0), (own.KindValue, own.Percent));
    }

    [Fact]
    public void TwoClaudeAccountsGetTwoDifferentAgentNames()
    {
        var providers = new List<FakeProvider> { new("claude"), new("claude", accountKey: "claude#2") };
        var (vm, _) = Build(providers: providers);

        var first = vm.AgentChoices.Single(c => c.Value == "claude");
        var second = vm.AgentChoices.Single(c => c.Value == "claude#2");

        Assert.NotEqual(first.Label, second.Label);
    }

    [Fact]
    public void ANewWindowHasNoOwnThresholdsAndBothNotificationSwitchesOn()
    {
        var (vm, settings) = Build();

        Assert.Empty(vm.OverrideRows);
        Assert.True(vm.HasNoOverrides);
        Assert.True(settings.Providers["claude"].NotificationsEnabled);
        Assert.True(settings.Providers["claude"].NotifyOnResetEnabled);
    }

    [Fact]
    public void TheAddButtonAddsARowAtTheCurrentDefaultForTheFirstAccountsFirstFreeWindow()
    {
        var (vm, settings) = Build();
        vm.DefaultThreshold = 72;
        var first = vm.Main.Tiles.First(t => !t.IsHidden).ProviderId;

        vm.AddThresholdOverrideCommand.Execute(null);
        vm.AddThresholdOverrideCommand.Execute(null);

        Assert.False(vm.HasNoOverrides);
        Assert.Equal(
            [(first, OverrideWindow.FiveHour), (first, OverrideWindow.Weekly)],
            vm.OverrideRows.Select(r => (r.AgentId, r.Window)).ToList());
        Assert.All(vm.OverrideRows, r => Assert.Equal((72.0, true), (r.Percent, r.Enabled)));
        Assert.Equal(
            [(WindowKind.FiveHour, 72.0), (WindowKind.Weekly, 72.0)],
            settings.Providers[first].ThresholdOverrides.Select(own => (own.KindValue, own.Percent)).ToList());
    }

    [Fact]
    public void RemovingARowDropsItsOwnThresholdFromTheSettings()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.Weekly);
        Assert.Single(settings.Providers["claude"].ThresholdOverrides);

        row.RemoveCommand.Execute(null);

        Assert.Empty(vm.OverrideRows);
        Assert.True(vm.HasNoOverrides);
        Assert.Empty(settings.Providers["claude"].ThresholdOverrides);
    }

    // Two accounts the person gave the same own name still read apart: the login comes first.
    [Fact]
    public void AnAgentChoiceNamesTheAccountsLoginRatherThanItsOwnName()
    {
        var settings = new AppSettings();
        settings.Accounts["claude#2"] = "claude";
        var (vm, _) = Build(settings, providers: [new("codex"), new("claude"), new("claude", "claude#2"), new("gemini"), new("copilot")]);
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "claude#2");
        tile.AccountName = "Work";

        tile.Apply(
            new ProviderSnapshot("claude#2", [], null, SourceKind.None, Now, null, ProviderStatus.NoLocalData, null) with { AccountLabel = "user@example" }, Now);

        Assert.Equal(tile.AccountChoiceText, vm.AgentChoices.Single(c => c.Value == "claude#2").Label);
        Assert.Contains("user@example", tile.AccountChoiceText, StringComparison.Ordinal);
    }

    // Each account and window pair has at most one row: a pair another row holds is not offered.
    [Fact]
    public void ARowsWindowListLeavesOutTheWindowsItsAccountHasAnotherRowFor()
    {
        var (vm, settings) = Build();
        var first = AddOwnRow(vm, "claude", OverrideWindow.Weekly);
        first.Percent = 60;
        var second = AddOwnRow(vm, "claude", OverrideWindow.FiveHour);

        Assert.DoesNotContain(second.Windows, w => w.Value == OverrideWindow.Weekly);
        Assert.DoesNotContain(first.Windows, w => w.Value == OverrideWindow.FiveHour);
        Assert.Contains(first.Windows, w => w.Value == OverrideWindow.Weekly);
        Assert.Equal(2, settings.Providers["claude"].ThresholdOverrides.Count);

        second.RemoveCommand.Execute(null);

        Assert.Contains(first.Windows, w => w.Value == OverrideWindow.FiveHour);
    }

    [Fact]
    public void AnAccountWithARowForEveryWindowIsNotOfferedToAnotherRow()
    {
        var (vm, _) = Build();
        foreach (var window in Enum.GetValues<OverrideWindow>())
            AddOwnRow(vm, "claude", window);
        var other = AddOwnRow(vm, "codex", OverrideWindow.FiveHour);

        Assert.DoesNotContain(other.Agents, a => a.Value == "claude");
        Assert.All(vm.OverrideRows.Where(r => r.AgentId == "claude"), r => Assert.Contains(r.Agents, a => a.Value == "claude"));
    }

    // Picking another account for a row whose window that account already uses moves the row to the
    // account's first free window instead of making a second row for the same pair.
    [Fact]
    public void PickingAnAccountThatUsesTheRowsWindowMovesTheRowToAFreeWindow()
    {
        var (vm, settings) = Build();
        AddOwnRow(vm, "claude", OverrideWindow.FiveHour).Percent = 60;
        var row = AddOwnRow(vm, "codex", OverrideWindow.FiveHour);
        row.Percent = 70;

        row.SelectedAgent = vm.AgentChoices.Single(c => c.Value == "claude");

        Assert.Equal(OverrideWindow.Weekly, row.Window);
        Assert.Contains(row.Windows, w => w.Value == OverrideWindow.Weekly);
        Assert.Equal(
            [(WindowKind.FiveHour, 60.0), (WindowKind.Weekly, 70.0)],
            settings.Providers["claude"].ThresholdOverrides.Select(o => (o.KindValue, o.Percent)).ToList());
    }

    [Fact]
    public void TheAddButtonIsDisabledWithATipOnceEveryAccountHasARowForEveryWindow()
    {
        var (vm, _) = Build(providers: [new("claude"), new("codex")]);
        Assert.True(vm.AddThresholdOverrideCommand.CanExecute(null));
        Assert.Null(vm.AddThresholdOverrideTip);

        for (var i = 0; i < 2 * Enum.GetValues<OverrideWindow>().Length; i++)
            vm.AddThresholdOverrideCommand.Execute(null);

        Assert.Equal(8, vm.OverrideRows.Select(r => (r.AgentId, r.Window)).Distinct().Count());
        Assert.False(vm.AddThresholdOverrideCommand.CanExecute(null));
        Assert.Equal(LocalizationService.Instance["Tip.Settings.Threshold.AddNone"], vm.AddThresholdOverrideTip);

        vm.OverrideRows[^1].RemoveCommand.Execute(null);

        Assert.True(vm.AddThresholdOverrideCommand.CanExecute(null));
        Assert.Null(vm.AddThresholdOverrideTip);
    }

    [Fact]
    public void EachWindowChoiceStoresItsOwnWindowKind()
    {
        var (vm, settings) = Build();
        AddOwnRow(vm, "claude", OverrideWindow.FiveHour).Percent = 61;
        AddOwnRow(vm, "claude", OverrideWindow.Weekly).Percent = 62;
        AddOwnRow(vm, "claude", OverrideWindow.Other).Percent = 63;

        var stored = settings.Providers["claude"].ThresholdOverrides.ToDictionary(o => o.KindValue!.Value, o => o.Percent);

        Assert.Equal(
            new Dictionary<WindowKind, double> { [WindowKind.FiveHour] = 61, [WindowKind.Weekly] = 62, [WindowKind.Other] = 63 }, stored);
    }

    [Fact]
    public void ChangingARowsWindowAwayFromAllWindowsTurnsTheNotificationSwitchesBackOn()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.AllWindows);
        row.NotificationsEnabled = false;
        row.NotifyOnResetEnabled = false;
        Assert.False(settings.Providers["claude"].NotificationsEnabled);

        row.SelectedWindow = row.Windows.Single(w => w.Value == OverrideWindow.Weekly);

        Assert.True(settings.Providers["claude"].NotificationsEnabled);
        Assert.True(settings.Providers["claude"].NotifyOnResetEnabled);
        Assert.Single(settings.Providers["claude"].ThresholdOverrides);
    }

    [Fact]
    public void AnAccountWhoseNotificationsAreOffInTheSettingsShowsAnAllWindowsRow()
    {
        var settings = new AppSettings();
        settings.Providers["claude"].NotificationsEnabled = false;
        settings.Providers["codex"].NotifyOnResetEnabled = false;
        settings.Providers["codex"].ThresholdOverrides = [new ThresholdOverride { Kind = nameof(WindowKind.Weekly), Percent = 55 }];

        var (vm, _) = Build(settings);

        Assert.Equal(3, vm.OverrideRows.Count);
        var claude = vm.OverrideRows.Single(r => r.AgentId == "claude");
        Assert.Equal((OverrideWindow.AllWindows, false, true), (claude.Window, claude.NotificationsEnabled, claude.NotifyOnResetEnabled));
        var codexAll = vm.OverrideRows.Single(r => r.AgentId == "codex" && r.IsAllWindows);
        Assert.Equal((true, false), (codexAll.NotificationsEnabled, codexAll.NotifyOnResetEnabled));
        Assert.Equal(55, vm.OverrideRows.Single(r => r.AgentId == "codex" && r.Window == OverrideWindow.Weekly).Percent);
    }

    [Fact]
    public void TurningARowsNotificationSwitchOffWritesTheSharedProviderSettings()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.AllWindows);

        row.NotificationsEnabled = false;
        row.NotifyOnResetEnabled = false;

        Assert.False(settings.Providers["claude"].NotificationsEnabled);
        Assert.False(settings.Providers["claude"].NotifyOnResetEnabled);

        row.RemoveCommand.Execute(null);

        Assert.True(settings.Providers["claude"].NotificationsEnabled);
        Assert.True(settings.Providers["claude"].NotifyOnResetEnabled);
    }

    [Fact]
    public void AtThirtyDaysRetentionYearDisappearsFromTheChoicesButAllStays()
    {
        var (vm, _) = Build();

        vm.HistoryRetentionDays = 30;

        Assert.DoesNotContain(vm.ChartRangeChoices, c => c.Value == "Year");
        Assert.Contains(vm.ChartRangeChoices, c => c.Value == "All");
        Assert.Contains(vm.ChartRangeChoices, c => c.Value == "Month");
    }

    [Fact]
    public void AutostartReflectsTheInjectedStateNotAppSettings()
    {
        var settings = new AppSettings { Autostart = false };
        var (vm, _) = Build(settings, fakeAutostartEnabled: true);

        Assert.True(vm.Autostart); // the fake registry says enabled, AppSettings.Autostart says false
    }

    [Fact]
    public void TogglingAutostartCallsEnableAndDisableInsteadOfTouchingAppSettingsAlone()
    {
        bool? lastCall = null;
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settings = new AppSettings();
        var settingsStore = new SettingsStore(TempDirectory());
        var main = new MainViewModel(settingsStore, settings, providers, new HistoryStore(TempDirectory(), () => Now));
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => { lastCall = true; return true; },
            disableAutostart: () => { lastCall = false; return true; },
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture);

        vm.Autostart = true;
        Assert.True(lastCall);

        vm.Autostart = false;
        Assert.False(lastCall);
    }

    [Fact]
    public void HidingThroughSettingsHasTheSameEffectAsTheEyeMenu()
    {
        var (vm, settings) = Build();

        vm.Main.ToggleHiddenCommand.Execute("codex");

        Assert.True(vm.Main.Tiles.Single(t => t.ProviderId == "codex").IsHidden);
        Assert.False(settings.Providers["codex"].Visible);
    }

    [Theory]
    [InlineData(AppTheme.Nebula, "Nebula.xaml")]
    [InlineData(AppTheme.Terminal, "Terminal.xaml")]
    [InlineData(AppTheme.Dark, "Dark.xaml")]
    [InlineData(AppTheme.Light, "Light.xaml")]
    public void ThemeSwatchColoursMatchTheThemeFileTheyPreviewInsteadOfADuplicatedLiteral(AppTheme theme, string themeFileName)
    {
        var (vm, _) = Build();
        // Read straight from the shipped theme file, independently of whatever SettingsViewModel
        // itself did - this is the ground truth a hardcoded hex literal could silently drift from.
        var expected = LoadThemeFixture(new Uri(themeFileName, UriKind.Relative));
        var expectedBg = ((SolidColorBrush)expected["Bg.Base"]).Color;
        var expectedAccent = ((SolidColorBrush)expected["Accent"]).Color;

        var choice = vm.ThemeChoices.Single(c => c.Value == theme);

        Assert.Equal(expectedBg, ((SolidColorBrush)choice.BgPreview!).Color);
        Assert.Equal(expectedAccent, ((SolidColorBrush)choice.AccentPreview!).Color);
    }

    [Fact]
    public void SystemThemeIsTheFirstChoice()
    {
        var (vm, _) = Build();

        Assert.Equal(AppTheme.System, vm.ThemeChoices[0].Value);
    }

    [Fact]
    public void SetLanguageCommandOnTheProductionConstructorActuallyDrivesTheRealLocalizationService()
    {
        // The only test that uses the public 3-arg constructor (every other test above uses the
        // internal test-seam ctor with a no-op applyLanguage, deliberately never touching the real
        // shared LocalizationService.Instance). This one proves the wiring itself is correct - that
        // SetLanguageCommand really reaches LocalizationService.Instance.SetLanguage, not just the
        // injected fake - then restores German so no other test in the run sees English afterward.
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settings = new AppSettings();
        var settingsStore = new SettingsStore(TempDirectory());
        var main = new MainViewModel(settingsStore, settings, providers, new HistoryStore(TempDirectory(), () => Now));
        var vm = new SettingsViewModel(main, settings, settingsStore);

        try
        {
            vm.SetLanguageCommand.Execute("en");
            Assert.Equal("Display", LocalizationService.Instance["Settings.Section.Display"]);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    /// <summary>Every getter-only property this view model computes from a localized resource
    /// string must re-announce itself the instant the language changes, or it keeps showing the old
    /// language until something else happens to touch it (a slider move, a reopen). Uses the
    /// production constructor (same reasoning and the same restore-in-finally as the test above) so
    /// SetLanguageCommand really drives LocalizationService.Instance's change notification.</summary>
    [Fact]
    public async Task ChangingTheLanguageRaisesPropertyChangedForEveryLocalizedLabel()
    {
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settings = new AppSettings();
        var settingsStore = new SettingsStore(TempDirectory());
        var main = new MainViewModel(settingsStore, settings, providers, new HistoryStore(TempDirectory(), () => Now));
        var vm = new SettingsViewModel(main, settings, settingsStore);
        await vm.HistorySizeLoadTask; // so HistorySizeText already has a byte count to re-format.

        var raised = new HashSet<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                raised.Add(e.PropertyName);
        };

        try
        {
            vm.SetLanguageCommand.Execute("en");

            Assert.Contains(nameof(SettingsViewModel.RefreshSecondsLabel), raised);
            Assert.Contains(nameof(SettingsViewModel.RetentionLabel), raised);
            Assert.Contains(nameof(SettingsViewModel.RetentionFullLabel), raised);
            Assert.Contains(nameof(SettingsViewModel.RemoteIntervalLabelText), raised);
            Assert.Contains(nameof(SettingsViewModel.DefaultThresholdLabelText), raised);
            Assert.Contains(nameof(SettingsViewModel.DefaultThresholdEnabledFullLabel), raised);
            Assert.Contains(nameof(SettingsViewModel.LevelExplainerText), raised);
            Assert.Contains(nameof(SettingsViewModel.HistorySizeText), raised);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void ResetToDefaultsRestoresEveryKnownSettingAndReappliesThemLive()
    {
        var settings = new AppSettings { RefreshSeconds = 300, HistoryRetentionDays = 30, Language = "en" };
        settings.Providers["claude"].ThresholdOverrides = [new ThresholdOverride { Kind = nameof(WindowKind.FiveHour), Percent = 99 }];
        settings.DefaultThresholdWeekly = 60;
        var (vm, _) = Build(settings);
        vm.Main.ToggleHiddenCommand.Execute("claude");
        Assert.True(vm.Main.Tiles.Single(t => t.ProviderId == "claude").IsHidden);

        vm.ResetToDefaults();

        Assert.Equal(new AppSettings().RefreshSeconds, settings.RefreshSeconds);
        Assert.Equal(new AppSettings().HistoryRetentionDays, settings.HistoryRetentionDays);
        Assert.Equal(new AppSettings().Language, settings.Language);
        Assert.Empty(settings.Providers["claude"].ThresholdOverrides);
        Assert.Empty(vm.OverrideRows);
        Assert.Equal(AppSettings.DefaultThresholdWeeklyPercent, settings.DefaultThresholdWeekly);
        Assert.Equal(AppSettings.DefaultThresholdWeeklyPercent, vm.DefaultThresholdWeekly);
        Assert.False(vm.Main.Tiles.Single(t => t.ProviderId == "claude").IsHidden);
    }

    // Resetting used to replace the whole provider dictionary, so a signed-out account started
    // being read again without anyone signing it back in.
    [Fact]
    public void ResetToDefaultsKeepsASignedOutAccountSignedOut()
    {
        var settings = new AppSettings();
        settings.Providers["codex"] = new ProviderSettings { Disconnected = true };
        var (vm, _) = Build(settings);

        vm.ResetToDefaults();

        Assert.True(settings.Providers["codex"].Disconnected);
        Assert.True(vm.Main.IsAccountDisconnected("codex"));
        Assert.False(vm.Main.IsAccountDisconnected("claude"));
    }

    // Only the user's own flip of the switch resumes a signed-out account; an import or reset that
    // sets the value must not.
    [Fact]
    public async Task ImportingLocalOnlyKeepsASignedOutAccountSignedOut()
    {
        var sourceSettings = new AppSettings();
        sourceSettings.Providers["claude"] = new ProviderSettings { LocalOnly = true };
        var exportPath = Path.Combine(TempDirectory(), "export-local-only.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath,
            providers: [new("claude", canSkipWebSession: true)]);
        sourceVm.ExportSettingsCommand.Execute(null);

        var targetSettings = new AppSettings();
        targetSettings.Providers["claude"] = new ProviderSettings { Disconnected = true };
        var (targetVm, _) = Build(targetSettings, askForSettingsImportPath: () => exportPath,
            providers: [new("claude", canSkipWebSession: true)]);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.True(targetSettings.Providers["claude"].LocalOnly);
        Assert.True(targetSettings.Providers["claude"].Disconnected);
        Assert.True(targetVm.Main.IsAccountDisconnected("claude"));
    }

    // A stray LocalOnly on an account that cannot skip its web session must not reach the tile.
    [Fact]
    public async Task ImportingLocalOnlyForAnAccountThatCannotSkipTheWebSessionLeavesTheTileOff()
    {
        var sourceSettings = new AppSettings();
        sourceSettings.Providers["claude"] = new ProviderSettings { LocalOnly = true };
        var exportPath = Path.Combine(TempDirectory(), "export-local-only-cannot-skip.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath,
            providers: [new("claude", canSkipWebSession: true)]);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, _) = Build(askForSettingsImportPath: () => exportPath, providers: [new("claude")]);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.False(targetVm.Main.Tiles.Single(t => t.ProviderId == "claude").LocalOnly);
    }

    // An account added while the window is open used to get no rows, and a reset afterwards threw
    // because the default settings carry no entry for that account.
    [Fact]
    public void AnAccountAddedWhileOpenGetsRowsAndSurvivesAReset()
    {
        var settings = new AppSettings();
        var (vm, _) = Build(settings);
        var before = vm.AgentChoices.Count;

        vm.Main.CreateWebAccount = key => (new FakeProvider("claude", key), new NoopRunner());
        vm.Main.AddAccountCommand.Execute("claude");
        Assert.Equal(before + 1, vm.AgentChoices.Count);
        Assert.Contains(vm.AgentChoices, c => c.Value == vm.Main.Tiles[^1].ProviderId);

        vm.ResetToDefaults();

        Assert.Equal(before + 1, vm.AgentChoices.Count);
        Assert.True(settings.Providers.ContainsKey(vm.Main.Tiles[^1].ProviderId));
        vm.Dispose();
    }

    [Fact]
    public void ResetToDefaultsAlsoResetsTheTrayChoiceAndItsPicker()
    {
        var settings = new AppSettings { TrayProvider = "claude" };
        var (vm, _) = Build(settings);
        Assert.Equal("claude", vm.Main.SelectedTrayProviderChoice?.Value);

        vm.ResetToDefaults();

        Assert.Equal("Auto", settings.TrayProvider);
        Assert.Equal("Auto", settings.TrayWindow);
        Assert.Equal("Auto", vm.Main.SelectedTrayProviderChoice?.Value);
    }

    [Fact]
    public async Task HistorySizeTextIsNonEmptyAfterTheBackgroundLoadCompletes()
    {
        var (vm, _) = Build();

        await vm.HistorySizeLoadTask;

        Assert.NotEqual("", vm.HistorySizeText);
    }

    [Fact]
    public async Task HistorySizeTextStaysEmptyAfterAFaultingRead()
    {
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(TempDirectory());
        var historyStore = new FaultingHistoryStore(TempDirectory(), () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);

        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore);

        // The background load must complete (not fault out of the awaiting task) even though the
        // read it awaits throws.
        await vm.HistorySizeLoadTask;

        Assert.Equal("", vm.HistorySizeText);
    }

    [Fact]
    public async Task HistorySizeTextReportsTheRealSizeWhenTheReadSucceeds()
    {
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(TempDirectory());
        var historyStore = new HistoryStore(TempDirectory(), () => Now);
        historyStore.Append("codex", WindowKind.FiveHour, 40, resetsAt: null);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var actualBytes = historyStore.TotalHistoryBytes(providers.Select(p => p.Id));
        var expectedSize = actualBytes < 1024 * 1024
            ? string.Format(CultureInfo.CurrentCulture, "{0:0} kB", actualBytes / 1024.0)
            : string.Format(CultureInfo.CurrentCulture, "{0:0.#} MB", actualBytes / (double)(1024 * 1024));

        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore);

        await vm.HistorySizeLoadTask;

        Assert.Equal(LocalizationService.Instance.Format("Settings.HistorySize", expectedSize), vm.HistorySizeText);
    }

    /// <summary>Proves <see cref="SettingsViewModel"/>'s background history size load survives a
    /// disk read that throws instead of the best-effort zero <see cref="HistoryStore.TotalHistoryBytes"/>
    /// itself always returns.</summary>
    private sealed class FaultingHistoryStore(string dataDirectory, Func<DateTimeOffset> now) : HistoryStore(dataDirectory, now)
    {
        public override long TotalHistoryBytes(IEnumerable<string> providerIds) =>
            throw new IOException("simulated read failure");
    }

    [Fact]
    public async Task ExportHistoryWritesACsvFileStartingWithTheHeaderThroughTheFakePathProvider()
    {
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(TempDirectory());
        var historyStore = new HistoryStore(TempDirectory(), () => Now);
        historyStore.Append("codex", WindowKind.FiveHour, 40, resetsAt: null);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var exportPath = Path.Combine(TempDirectory(), "export.csv");

        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            askForSavePath: _ => exportPath);

        await vm.ExportHistoryCommand.ExecuteAsync(null);

        Assert.True(File.Exists(exportPath));
        Assert.StartsWith("provider,window,timestamp_utc,percent,resets_at_utc,tokens,label\r\n", File.ReadAllText(exportPath));
    }

    [Fact]
    public async Task ExportHistoryDoesNothingWhenTheSaveDialogIsCancelled()
    {
        var (vm, _) = Build();
        var exportPath = Path.Combine(TempDirectory(), "never-written.csv");

        // The public seam only exposes a Func<string,string?>; simulate "cancel" the same way the
        // real SaveFileDialog does - a null path back.
        var cancelledVm = new SettingsViewModel(vm.Main, new AppSettings(), new SettingsStore(TempDirectory()),
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            askForSavePath: _ => null);

        await cancelledVm.ExportHistoryCommand.ExecuteAsync(null);

        Assert.False(File.Exists(exportPath));
    }

    [Fact]
    public async Task ExportHistoryReportsAWriteFailureThroughTheMessageSeam()
    {
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(TempDirectory());
        var historyStore = new HistoryStore(TempDirectory(), () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        // A path under a directory that does not exist makes File.WriteAllText throw
        // DirectoryNotFoundException, an IOException, without touching the real MessageBox.
        var unwritablePath = Path.Combine(TempDirectory(), "does-not-exist", "export.csv");
        string? shownMessage = null;

        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            askForSavePath: _ => unwritablePath,
            showMessage: message => shownMessage = message);

        await vm.ExportHistoryCommand.ExecuteAsync(null);

        Assert.False(File.Exists(unwritablePath));
        Assert.Equal(LocalizationService.Instance["Settings.ExportFailed"], shownMessage);
    }

    [Fact]
    public async Task ExportSettingsThenImportRoundTripsEveryNonWindowSetting()
    {
        var sourceSettings = new AppSettings { RefreshSeconds = 300, Language = "en", DefaultThreshold = 77, HistoryRetentionDays = 90 };
        sourceSettings.DefaultThresholdWeekly = 64;
        sourceSettings.Providers["claude"].ThresholdOverrides = [new ThresholdOverride { Kind = nameof(WindowKind.FiveHour), Percent = 60 }];
        var exportPath = Path.Combine(TempDirectory(), "export-settings.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);

        sourceVm.ExportSettingsCommand.Execute(null);
        Assert.True(File.Exists(exportPath));

        var targetSettings = new AppSettings();
        targetSettings.Window.Left = 555; // deliberately not what the exported file carries
        var (targetVm, _) = Build(targetSettings, askForSettingsImportPath: () => exportPath);

        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(300, targetSettings.RefreshSeconds);
        Assert.Equal("en", targetSettings.Language);
        Assert.Equal(77, targetSettings.DefaultThreshold);
        Assert.Equal(90, targetSettings.HistoryRetentionDays);
        Assert.Equal(64, targetSettings.DefaultThresholdWeekly);
        Assert.Equal(60, Assert.Single(targetSettings.Providers["claude"].ThresholdOverrides).Percent);
        Assert.Equal(60, Assert.Single(targetVm.OverrideRows).Percent);
        Assert.Equal(555, targetSettings.Window.Left); // window block is never imported
    }

    [Fact]
    public void The_export_copy_drops_this_pcs_folders_and_plan_bookkeeping_but_the_live_settings_keep_them()
    {
        var settings = new AppSettings { StatsWeeklyCsvFolder = @"D:\private-reports", StatsExtraFolders = [@"E:\old-pc-sessions"] };
        settings.Providers["claude"].LastPlan = "Max";
        settings.Providers["claude"].PlanChange = new StoredPlanChange { From = "Pro", To = "Max", AtUtc = DateTimeOffset.UnixEpoch };

        var copy = SettingsViewModel.WithoutMachineLocalState(settings);

        Assert.Equal("", copy.StatsWeeklyCsvFolder);
        Assert.Empty(copy.StatsExtraFolders);
        Assert.All(copy.Providers.Values, provider =>
        {
            Assert.Equal("", provider.LastPlan);
            Assert.Null(provider.PlanChange);
        });
        Assert.Equal(@"D:\private-reports", settings.StatsWeeklyCsvFolder);
        Assert.Equal([@"E:\old-pc-sessions"], settings.StatsExtraFolders);
        Assert.Equal("Max", settings.Providers["claude"].LastPlan);
        Assert.NotNull(settings.Providers["claude"].PlanChange);
    }

    [Fact]
    public async Task ExportedSettingsCarryNoMachineLocalState()
    {
        var sourceSettings = new AppSettings { RefreshSeconds = 300, DefaultThreshold = 77 };
        sourceSettings.Window.MonitorDeviceName = "DISPLAY7-monitor";
        sourceSettings.Window.Left = 4321;
        sourceSettings.MachineId = "machine-id-of-this-pc";
        sourceSettings.ImportedMachines.Add(new ImportedMachine { Id = "other", Name = "OFFICE-PC-42", Imported = DateTimeOffset.UnixEpoch });
        sourceSettings.WebUsagePaths["claude"] = "/api/organizations/org-secret-id/usage";
        sourceSettings.CopilotAccountLogins["copilot#2"] = "someone-else";
        var exportPath = Path.Combine(TempDirectory(), "export-no-local.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);

        sourceVm.ExportSettingsCommand.Execute(null);

        var json = File.ReadAllText(exportPath);
        Assert.DoesNotContain("DISPLAY7-monitor", json);
        Assert.DoesNotContain("OFFICE-PC-42", json);
        Assert.DoesNotContain("org-secret-id", json);
        Assert.DoesNotContain("machine-id-of-this-pc", json);
        Assert.DoesNotContain("someone-else", json);
        Assert.Equal(4321, sourceSettings.Window.Left);
        Assert.Single(sourceSettings.ImportedMachines);

        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);
        Assert.Equal(300, targetSettings.RefreshSeconds);
        Assert.Equal(77, targetSettings.DefaultThreshold);
    }

    [Fact]
    public async Task TheOwnReadIntervalOfAProviderTravelsThroughExportAndImportAndResetClearsIt()
    {
        var sourceSettings = new AppSettings { RemoteRefreshMinutes = 20 };
        sourceSettings.Providers["gemini"].RefreshMinutes = 30;
        var exportPath = Path.Combine(TempDirectory(), "export-read-interval.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(30, targetSettings.Providers["gemini"].RefreshMinutes);
        var tile = targetVm.Main.Tiles.Single(t => t.ProviderId == "gemini");
        Assert.Equal(30, tile.RefreshMinutes);
        Assert.Equal(30, tile.SelectedRefreshChoice!.Value);
        Assert.Contains("20", tile.RefreshChoices[0].Label);

        targetVm.ResetToDefaults();

        Assert.Null(targetSettings.Providers["gemini"].RefreshMinutes);
        Assert.Null(tile.RefreshMinutes);
        Assert.Equal(0, tile.SelectedRefreshChoice!.Value);
    }

    [Fact]
    public async Task TheBarColorModeOfATileTravelsThroughExportAndImportAndResetClearsIt()
    {
        var sourceSettings = new AppSettings();
        sourceSettings.Providers["claude"].BarColorMode = BarColorModes.Agent;
        sourceSettings.Providers["codex"].BarColorMode = BarColorModes.Model;
        var exportPath = Path.Combine(TempDirectory(), "export-bar-color.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(BarColorModes.Agent, targetSettings.Providers["claude"].BarColorMode);
        Assert.Equal(BarColorModes.Model, targetSettings.Providers["codex"].BarColorMode);
        var tile = targetVm.Main.Tiles.Single(t => t.ProviderId == "claude");
        Assert.Equal(BarColorModes.Agent, tile.BarColorMode);
        Assert.Equal(BarColorModes.Agent, tile.SelectedBarColorChoice!.Value);

        targetVm.ResetToDefaults();

        Assert.Equal(BarColorModes.Level, targetSettings.Providers["claude"].BarColorMode);
        Assert.Equal(BarColorModes.Level, tile.BarColorMode);
        Assert.Equal(BarColorModes.Level, tile.SelectedBarColorChoice!.Value);
    }

    [Fact]
    public async Task TheLocalOnlySwitchTravelsThroughExportAndImportAndResetClearsIt()
    {
        var sourceSettings = new AppSettings();
        sourceSettings.Providers["claude"].LocalOnly = true;
        var exportPath = Path.Combine(TempDirectory(), "export-local-only.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath,
            providers: [new("codex"), new("claude", canSkipWebSession: true)]);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.True(targetSettings.Providers["claude"].LocalOnly);
        var tile = targetVm.Main.Tiles.Single(t => t.ProviderId == "claude");
        Assert.True(tile.LocalOnly);
        Assert.False(targetSettings.Providers["codex"].LocalOnly);

        targetVm.ResetToDefaults();

        Assert.False(targetSettings.Providers["claude"].LocalOnly);
        Assert.False(tile.LocalOnly);
    }

    private static ProviderSnapshot FiveHourSnapshot(string providerId)
    {
        var now = DateTimeOffset.Now;
        return new ProviderSnapshot(
            providerId, [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 40, now.AddHours(2), 300)],
            "Plus", SourceKind.LocalFile, now, now, ProviderStatus.Ok, null);
    }

    [Fact]
    public async Task TheTimeMarkerSwitchHidesTheMarkerOnEveryTileAtOnceAndTravelsThroughExportImportAndReset()
    {
        var (vm, settings) = Build();
        foreach (var tile in vm.Main.Tiles)
            tile.Apply(FiveHourSnapshot(tile.ProviderId), DateTimeOffset.Now);
        Assert.True(vm.ShowPaceMarker);
        Assert.All(vm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.NotNull(row.PacePercent)));

        vm.ShowPaceMarker = false;

        Assert.False(settings.ShowPaceMarker);
        Assert.All(vm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.Null(row.PacePercent)));
        Assert.All(vm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.Equal("", row.BarTooltipText)));

        var exportPath = Path.Combine(TempDirectory(), "export-time-marker.json");
        var (sourceVm, _) = Build(new AppSettings { ShowPaceMarker = false }, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);
        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath);
        foreach (var tile in targetVm.Main.Tiles)
            tile.Apply(FiveHourSnapshot(tile.ProviderId), DateTimeOffset.Now);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.False(targetSettings.ShowPaceMarker);
        Assert.False(targetVm.ShowPaceMarker);
        Assert.All(targetVm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.Null(row.PacePercent)));

        targetVm.ResetToDefaults();

        Assert.True(targetSettings.ShowPaceMarker);
        Assert.All(targetVm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.NotNull(row.PacePercent)));
    }

    [Fact]
    public async Task TheBelowHintSwitchDropsThatSentenceOnEveryTileAtOnceAndTravelsThroughExportImportAndReset()
    {
        var (vm, settings) = Build();
        foreach (var tile in vm.Main.Tiles)
            tile.Apply(FiveHourSnapshot(tile.ProviderId), DateTimeOffset.Now);
        Assert.True(vm.ShowPaceBelowHint);
        Assert.All(vm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.NotEqual("", row.PaceText)));

        vm.ShowPaceBelowHint = false;

        Assert.False(settings.ShowPaceBelowHint);
        Assert.All(vm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.Equal("", row.PaceText)));
        Assert.All(vm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.NotNull(row.PacePercent)));

        var exportPath = Path.Combine(TempDirectory(), "export-below-hint.json");
        var (sourceVm, _) = Build(new AppSettings { ShowPaceBelowHint = false }, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);
        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath);
        foreach (var tile in targetVm.Main.Tiles)
            tile.Apply(FiveHourSnapshot(tile.ProviderId), DateTimeOffset.Now);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.False(targetSettings.ShowPaceBelowHint);
        Assert.False(targetVm.ShowPaceBelowHint);
        Assert.All(targetVm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.Equal("", row.PaceText)));

        targetVm.ResetToDefaults();

        Assert.True(targetSettings.ShowPaceBelowHint);
        Assert.All(targetVm.Main.Tiles, tile => Assert.All(tile.Rows, row => Assert.NotEqual("", row.PaceText)));
    }

    [Fact]
    public void TheForecastLeadPickerOffersTheNineChoicesStoresThePickAndResetGoesBackToThirty()
    {
        var settings = new AppSettings { Language = "de" };
        var (vm, _) = Build(settings);

        Assert.Equal([3, 5, 10, 15, 30, 45, 60, 90, 120], vm.ForecastLeadChoices.Select(choice => choice.Value));
        Assert.Equal(30, vm.SelectedForecastLeadChoice!.Value);
        Assert.Equal("3 Min.", vm.ForecastLeadChoices[0].Label);
        Assert.Equal("1 Std.", vm.ForecastLeadChoices.Single(choice => choice.Value == 60).Label);
        Assert.Equal("90 Min.", vm.ForecastLeadChoices.Single(choice => choice.Value == 90).Label);
        Assert.Equal("2 Std.", vm.ForecastLeadChoices.Single(choice => choice.Value == 120).Label);

        vm.SelectedForecastLeadChoice = vm.ForecastLeadChoices.Single(choice => choice.Value == 120);
        Assert.Equal(120, settings.ForecastLeadMinutes);

        vm.ResetToDefaults();

        Assert.Equal(30, settings.ForecastLeadMinutes);
        Assert.Equal(30, vm.SelectedForecastLeadChoice!.Value);
    }

    [Fact]
    public async Task TheForecastLeadTravelsThroughExportAndImport()
    {
        var sourceSettings = new AppSettings { ForecastLeadMinutes = 45 };
        var exportPath = Path.Combine(TempDirectory(), "export-forecast-lead.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(45, targetSettings.ForecastLeadMinutes);
        Assert.Equal(45, targetVm.SelectedForecastLeadChoice!.Value);
    }

    [Fact]
    public void TheWeekdayBoxesFollowTheMainBoxAndTheirChoiceIsKeptWhileItIsOn()
    {
        var settings = new AppSettings { Language = "de" };
        var (vm, _) = Build(settings);
        Assert.True(vm.AllDaysAllowed);
        Assert.Equal(7, vm.QuietDays.Count);
        Assert.All(vm.QuietDays, day => Assert.True(day.IsAllowed));
        Assert.Equal(DayOfWeek.Monday, vm.QuietDays[0].Day);
        Assert.Equal(DayOfWeek.Sunday, vm.QuietDays[6].Day);

        vm.AllDaysAllowed = false;
        vm.QuietDays[2].IsAllowed = false; // Wednesday
        vm.QuietDays[5].IsAllowed = false; // Saturday
        Assert.False(settings.AllDaysAllowed);
        Assert.Equal(["Wednesday", "Saturday"], settings.QuietDays);

        vm.AllDaysAllowed = true;
        Assert.True(settings.AllDaysAllowed);
        Assert.Equal(["Wednesday", "Saturday"], settings.QuietDays);
        Assert.False(vm.QuietDays[2].IsAllowed);

        vm.QuietDays[2].IsAllowed = true;
        Assert.Equal(["Saturday"], settings.QuietDays);
    }

    [Fact]
    public void TheWeekdayNamesFollowTheActiveLanguageWithACapitalLetter()
    {
        var (vm, _) = Build();

        Assert.Equal("Montag", vm.QuietDays[0].Name);
        Assert.Equal("Sonntag", vm.QuietDays[6].Name);
    }

    [Fact]
    public async Task TheQuietDaysTravelThroughExportAndImportAndResetChecksAllDaysAgain()
    {
        var sourceSettings = new AppSettings { AllDaysAllowed = false, QuietDays = ["Saturday", "Sunday"] };
        var exportPath = Path.Combine(TempDirectory(), "export-quiet-days.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.False(targetSettings.AllDaysAllowed);
        Assert.Equal(["Saturday", "Sunday"], targetSettings.QuietDays);
        Assert.False(targetVm.AllDaysAllowed);
        Assert.Equal([false, false], targetVm.QuietDays.Skip(5).Select(day => day.IsAllowed));
        Assert.All(targetVm.QuietDays.Take(5), day => Assert.True(day.IsAllowed));

        targetVm.ResetToDefaults();

        Assert.True(targetSettings.AllDaysAllowed);
        Assert.Empty(targetSettings.QuietDays);
        Assert.True(targetVm.AllDaysAllowed);
        Assert.All(targetVm.QuietDays, day => Assert.True(day.IsAllowed));
    }

    [Fact]
    public void PickingAReadIntervalOnATileStoresItAndTheDefaultRowNamesTheGlobalValue()
    {
        var (vm, settings) = Build();
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "claude");

        tile.SelectedRefreshChoice = tile.RefreshChoices.Single(c => c.Value == 15);
        Assert.Equal(15, settings.Providers["claude"].RefreshMinutes);

        tile.SelectedRefreshChoice = tile.RefreshChoices[0];
        Assert.Null(settings.Providers["claude"].RefreshMinutes);

        vm.RemoteRefreshMinutes = 40;
        Assert.Contains("40", tile.RefreshChoices[0].Label);
        Assert.Equal([0, 5, 10, 15, 30, 60], tile.RefreshChoices.Select(c => c.Value));
    }

    [Fact]
    public void ResetToDefaultsClearsTheStatsWindowArrangement()
    {
        var settings = new AppSettings { StatsSectionLayout = [new Stats.StatsLayoutRow { Left = ["projects"] }] };
        settings.StatsSectionsCollapsed["breakdown"] = true;
        var (vm, _) = Build(settings);

        vm.ResetToDefaults();

        Assert.Null(settings.StatsSectionLayout);
        Assert.Empty(settings.StatsSectionsCollapsed);
    }

    private static List<string> RowIds(MainViewModel main) =>
        [.. main.DisplayRows.Select(row => row is ProviderTileViewModel tile ? tile.ProviderId : "daygrid")];

    [Fact]
    public void ResetToDefaultsPutsTheTilesBackInTheDefaultOrder()
    {
        var (vm, settings) = Build();
        vm.Main.MoveProviderUpCommand.Execute("copilot");
        vm.Main.MoveProviderUpCommand.Execute("copilot");
        Assert.Equal(["codex", "copilot", "claude", "gemini", "daygrid"], RowIds(vm.Main));

        vm.ResetToDefaults();

        Assert.Equal(["claude", "codex", "gemini", "copilot", "daygrid"], RowIds(vm.Main));
        Assert.DoesNotContain(settings.Providers.Values, provider => provider.Order < 0);
    }

    private static List<FakeProvider> ProvidersWithSecondClaude() =>
        [new("codex"), new("claude"), new("claude", "claude#2"), new("gemini"), new("copilot")];

    [Fact]
    public async Task ImportingKeepsThisPcsExtraAccountSettingsAndDropsTheOtherPcsAccountKeys()
    {
        var sourceSettings = new AppSettings();
        sourceSettings.Accounts["claude#3"] = "claude";
        sourceSettings.Providers["claude#3"] = new ProviderSettings { AccountName = "Foreign", Order = 0 };
        sourceSettings.Providers["codex"].ThresholdOverrides = [new ThresholdOverride { Kind = nameof(WindowKind.FiveHour), Percent = 55 }];
        var exportPath = Path.Combine(TempDirectory(), "export-foreign-account.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var targetSettings = new AppSettings();
        targetSettings.Accounts["claude#2"] = "claude";
        targetSettings.Providers["claude#2"] = new ProviderSettings { AccountName = "Work" };
        var (targetVm, _) = Build(targetSettings, providers: ProvidersWithSecondClaude(), askForSettingsImportPath: () => exportPath);

        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(55, Assert.Single(targetSettings.Providers["codex"].ThresholdOverrides).Percent);
        Assert.Equal("Work", targetSettings.Providers["claude#2"].AccountName);
        Assert.Equal("Work", targetVm.Main.Tiles.Single(t => t.ProviderId == "claude#2").AccountName);
        Assert.DoesNotContain("claude#3", targetSettings.Providers.Keys);
        Assert.Equal(["claude", "claude#2"], targetSettings.Accounts.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.DoesNotContain(targetSettings.Providers.Values, provider => provider.Order < 0);
    }

    [Fact]
    public async Task ImportingAnotherTileOrderReordersTheTilesAtOnce()
    {
        var sourceSettings = new AppSettings();
        foreach (var (id, order) in new[] { ("copilot", 0), ("gemini", 1), ("codex", 2), ("claude", 3), ("cursor", 4) })
            sourceSettings.Providers[id].Order = order;
        var exportPath = Path.Combine(TempDirectory(), "export-tile-order.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, _) = Build(askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(["copilot", "gemini", "codex", "claude", "daygrid"], RowIds(targetVm.Main));
        Assert.Equal(["copilot", "gemini", "codex", "claude"], targetVm.Main.Tiles.Select(tile => tile.ProviderId));
    }

    [Fact]
    public async Task ImportedStatsWindowArrangementIsApplied()
    {
        var sourceSettings = new AppSettings
        {
            StatsSectionLayout = [new Stats.StatsLayoutRow { Left = ["projects"], Right = ["figures"] }],
        };
        sourceSettings.StatsSectionsCollapsed["breakdown"] = true;
        var exportPath = Path.Combine(TempDirectory(), "export-stats-layout.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(new AppSettings(), askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        var row = Assert.Single(targetSettings.StatsSectionLayout!);
        Assert.Equal(["projects"], row.Left);
        Assert.Equal(["figures"], row.Right);
        Assert.True(targetSettings.StatsSectionsCollapsed["breakdown"]);
    }

    [Fact]
    public async Task Reset_and_import_carry_the_token_usage_view_choices()
    {
        var sourceSettings = new AppSettings
        {
            StatsRange = "Month",
            StatsGrouping = "Model",
            StatsColorBy = "Model",
            StatsProvider = "codex",
            StatsCustomFrom = new DateOnly(2026, 3, 1),
            StatsCustomTo = new DateOnly(2026, 3, 20),
        };
        var exportPath = Path.Combine(TempDirectory(), "export-stats-view.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(new AppSettings(), askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal("Month", targetSettings.StatsRange);
        Assert.Equal("Model", targetSettings.StatsGrouping);
        Assert.Equal("Model", targetSettings.StatsColorBy);
        Assert.Equal("codex", targetSettings.StatsProvider);
        Assert.Equal(new DateOnly(2026, 3, 1), targetSettings.StatsCustomFrom);
        Assert.Equal(new DateOnly(2026, 3, 20), targetSettings.StatsCustomTo);

        targetVm.ResetToDefaults();

        var defaults = new AppSettings();
        Assert.Equal(defaults.StatsRange, targetSettings.StatsRange);
        Assert.Equal(defaults.StatsGrouping, targetSettings.StatsGrouping);
        Assert.Equal(defaults.StatsColorBy, targetSettings.StatsColorBy);
        Assert.Equal(defaults.StatsProvider, targetSettings.StatsProvider);
        Assert.Equal(defaults.StatsCustomFrom, targetSettings.StatsCustomFrom);
        Assert.Equal(defaults.StatsCustomTo, targetSettings.StatsCustomTo);
    }

    [Fact]
    public async Task Reset_and_a_successful_import_each_raise_SettingsReplaced_once_a_refused_import_none()
    {
        var sourceSettings = new AppSettings { StatsGrouping = "Model" };
        var exportPath = Path.Combine(TempDirectory(), "export-replaced.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var badPath = Path.Combine(TempDirectory(), "not-settings.json");
        File.WriteAllText(badPath, "{ not json");
        var importPath = exportPath;
        var (targetVm, _) = Build(new AppSettings(), askForSettingsImportPath: () => importPath, showMessage: _ => { });
        var raised = 0;
        targetVm.SettingsReplaced += (_, _) => raised++;

        await targetVm.ImportSettingsCommand.ExecuteAsync(null);
        Assert.Equal(1, raised);

        targetVm.ResetToDefaults();
        Assert.Equal(2, raised);

        importPath = badPath;
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);
        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task AnImportedThemeNameInAnyLetterCaseIsAppliedLive()
    {
        var sourceSettings = new AppSettings { Theme = "light" };
        var exportPath = Path.Combine(TempDirectory(), "export-theme.json");
        var (sourceVm, _) = Build(sourceSettings, askForSettingsExportPath: _ => exportPath);
        sourceVm.ExportSettingsCommand.Execute(null);

        var (targetVm, targetSettings) = Build(new AppSettings { Theme = "Dark" }, askForSettingsImportPath: () => exportPath);
        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(AppTheme.Light, targetVm.ThemeChoices.Single(c => c.IsSelected).Value);
        Assert.Equal("Light", targetSettings.Theme);
    }

    [Fact]
    public async Task ChooseDataFolderCopiesEveryFileKindToTheNewFolderAndKeepsTheSource()
    {
        var sourceDirectory = TempDirectory();
        File.WriteAllText(Path.Combine(sourceDirectory, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(sourceDirectory, "settings.json.bak"), "{}");
        File.WriteAllText(Path.Combine(sourceDirectory, "history-codex.jsonl"), "1\n");
        File.WriteAllText(Path.Combine(sourceDirectory, "history-claude.jsonl"), "1\n");
        var destinationDirectory = MoveTarget();
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);

        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: _ => { },
            askForDataFolder: () => destinationDirectory);

        AppPaths.SetPointerRootOverride(TempDirectory());
        try
        {
            await vm.ChooseDataFolderCommand.ExecuteAsync(null);

            Assert.True(File.Exists(Path.Combine(destinationDirectory, "settings.json")));
            Assert.True(File.Exists(Path.Combine(destinationDirectory, "settings.json.bak")));
            Assert.True(File.Exists(Path.Combine(destinationDirectory, "history-codex.jsonl")));
            Assert.True(File.Exists(Path.Combine(destinationDirectory, "history-claude.jsonl")));
            Assert.True(File.Exists(Path.Combine(destinationDirectory, AppPaths.DataMarkerFileName)));
            // Nothing is ever deleted from the old folder.
            Assert.True(File.Exists(Path.Combine(sourceDirectory, "settings.json")));
            Assert.True(File.Exists(Path.Combine(sourceDirectory, "history-codex.jsonl")));
        }
        finally
        {
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    [Fact]
    public async Task ChooseDataFolderRefusesAFolderUnderTheTempFolderAndChangesNothing()
    {
        var sourceDirectory = TempDirectory();
        var destinationDirectory = TempDirectory();
        var fakePointerRoot = TempDirectory();
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var messages = new List<string>();
        var copyCalls = 0;
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: messages.Add,
            askForDataFolder: () => destinationDirectory,
            copyIndex: (_, _) => copyCalls++,
            copySmallFiles: (_, _) => copyCalls++);

        AppPaths.SetPointerRootOverride(fakePointerRoot);
        try
        {
            await vm.ChooseDataFolderCommand.ExecuteAsync(null);

            Assert.Equal(LocalizationService.Instance["Settings.DataFolderTemp"], Assert.Single(messages));
            Assert.Equal(0, copyCalls);
            Assert.False(File.Exists(Path.Combine(fakePointerRoot, "AI-Usage", "location.txt")));
        }
        finally
        {
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    [Theory]
    [InlineData("stats.db")]
    [InlineData("settings.json")]
    [InlineData("everyday")]
    public async Task ChooseDataFolderRefusesAFolderThatAlreadyHoldsDataAndChangesNothing(string marker)
    {
        var sourceDirectory = TempDirectory();
        var fakePointerRoot = TempDirectory();
        var everydayDirectory = Path.Combine(fakePointerRoot, "AI-Usage");
        var destinationDirectory = marker == "everyday" ? everydayDirectory : TempDirectory();
        Directory.CreateDirectory(destinationDirectory);
        if (marker != "everyday")
            File.WriteAllText(Path.Combine(destinationDirectory, marker), "keep");
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var messages = new List<string>();
        var copyCalls = 0;
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: messages.Add,
            askForDataFolder: () => destinationDirectory,
            copyIndex: (_, _) => copyCalls++,
            copySmallFiles: (_, _) => copyCalls++);

        AppPaths.SetPointerRootOverride(fakePointerRoot);
        if (marker == "everyday")
            AppPaths.UseSecondInstancePointer();
        try
        {
            await vm.ChooseDataFolderCommand.ExecuteAsync(null);

            Assert.Equal(LocalizationService.Instance["Settings.DataFolderHoldsData"], Assert.Single(messages));
            Assert.Equal(0, copyCalls);
            Assert.False(File.Exists(AppPaths.LocationPointerFile));
        }
        finally
        {
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    private async Task<(List<string> Messages, List<string> Confirms, int CopyCalls, string DefaultFolder, bool PointerWritten)> MoveBackTo(
        bool secondInstance, bool answer, bool useOtherFolder = false, bool placeEverydayData = false)
    {
        var sourceDirectory = TempDirectory();
        var pointerRoot = MoveTarget(); // outside the temp folder, which is refused as a target
        var everyday = Path.Combine(pointerRoot, "AI-Usage");
        var ownDefault = secondInstance ? Path.Combine(everyday, SecondInstanceMode.FolderName) : everyday;
        var destination = useOtherFolder ? MoveTarget() : ownDefault;
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "stats.db"), "old");
        if (placeEverydayData)
        {
            destination = everyday;
            File.WriteAllText(Path.Combine(everyday, "stats.db"), "old");
        }

        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var messages = new List<string>();
        var confirms = new List<string>();
        var copyCalls = 0;
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: messages.Add,
            askForDataFolder: () => destination,
            copyIndex: (_, _) => copyCalls++,
            copySmallFiles: (_, _) => copyCalls++,
            confirmReplaceOldCopy: folder => { confirms.Add(folder); return answer; });

        AppPaths.SetPointerRootOverride(pointerRoot);
        if (secondInstance)
            AppPaths.UseSecondInstancePointer();
        try
        {
            await vm.ChooseDataFolderCommand.ExecuteAsync(null);
            return (messages, confirms, copyCalls, destination, File.Exists(AppPaths.LocationPointerFile));
        }
        finally
        {
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChooseDataFolderAsksBeforeReplacingTheOldCopyInThisCopysOwnDefaultFolderAndReplacesOnYes(bool secondInstance)
    {
        var result = await MoveBackTo(secondInstance, answer: true);

        Assert.Equal([result.DefaultFolder], result.Confirms);
        Assert.Equal(LocalizationService.Instance.Format("Settings.DataFolderMoved", result.DefaultFolder), Assert.Single(result.Messages));
        Assert.Equal(2, result.CopyCalls);
        Assert.True(result.PointerWritten);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChooseDataFolderKeepsTheOldCopyInThisCopysOwnDefaultFolderOnNo(bool secondInstance)
    {
        var result = await MoveBackTo(secondInstance, answer: false);

        Assert.Single(result.Confirms);
        Assert.Empty(result.Messages);
        Assert.Equal(0, result.CopyCalls);
        Assert.False(result.PointerWritten);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChooseDataFolderStillRefusesAnotherFolderWithDataWithoutAsking(bool secondInstance)
    {
        var result = await MoveBackTo(secondInstance, answer: true, useOtherFolder: true);

        Assert.Empty(result.Confirms);
        Assert.Equal(LocalizationService.Instance["Settings.DataFolderHoldsData"], Assert.Single(result.Messages));
        Assert.Equal(0, result.CopyCalls);
    }

    [Fact]
    public async Task TheSecondInstanceCanNeverTargetTheEverydayFolderEvenWithAConfirmingAnswer()
    {
        var result = await MoveBackTo(secondInstance: true, answer: true, placeEverydayData: true);

        Assert.Empty(result.Confirms);
        Assert.Equal(LocalizationService.Instance["Settings.DataFolderHoldsData"], Assert.Single(result.Messages));
        Assert.Equal(0, result.CopyCalls);
        Assert.False(result.PointerWritten);
    }

    [Fact]
    public async Task ChooseDataFolderAsksBeforeUsingARiskyFolderAndDecliningKeepsTheOldOne()
    {
        var sourceDirectory = TempDirectory();
        var fakePointerRoot = TempDirectory();
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var messages = new List<string>();
        var asked = new List<string>();
        var copyCalls = 0;
        var risky = @"\\nas.invalid\share\AI-Usage";
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: messages.Add,
            askForDataFolder: () => risky,
            copyIndex: (_, _) => copyCalls++,
            copySmallFiles: (_, _) => copyCalls++,
            confirmRiskyFolder: folder => { asked.Add(folder); return false; });
        var before = vm.DataFolderPath;

        AppPaths.SetPointerRootOverride(fakePointerRoot);
        try
        {
            await vm.ChooseDataFolderCommand.ExecuteAsync(null);

            Assert.Equal([risky], asked);
            Assert.Empty(messages);
            Assert.Equal(0, copyCalls);
            Assert.Equal(before, vm.DataFolderPath);
            Assert.False(File.Exists(Path.Combine(fakePointerRoot, "AI-Usage", "location.txt")));
        }
        finally
        {
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    [Fact]
    public void TheDataFolderRowNamesAChosenFolderThatIsNotAvailableInsteadOfTheKind()
    {
        var loc = LocalizationService.Instance;

        Assert.Equal(loc.Format("Settings.DataFolder.Unreachable", @"E:\AI-Usage"),
            SettingsViewModel.DescribeDataFolder(AppPaths.DataFolderKind.Default, @"E:\AI-Usage"));
        Assert.Contains(@"E:\AI-Usage", SettingsViewModel.DescribeDataFolder(AppPaths.DataFolderKind.Default, @"E:\AI-Usage"));
        Assert.Equal("", SettingsViewModel.DescribeDataFolder(AppPaths.DataFolderKind.Default, null));
        Assert.Equal(loc["About.DataFolder.Chosen"], SettingsViewModel.DescribeDataFolder(AppPaths.DataFolderKind.Chosen, null));
    }

    [Fact]
    public async Task ChooseDataFolderReturnsBeforeASlowCopyFinishesAndIsBusyMeanwhile()
    {
        var sourceDirectory = TempDirectory();
        var destinationDirectory = MoveTarget();
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        using var copyStarted = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        var indexCopyDone = false;
        var smallFilesCalls = 0;
        var smallFilesAfterIndex = false;
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: _ => { },
            askForDataFolder: () => destinationDirectory,
            copyIndex: (_, _) =>
            {
                copyStarted.Set();
                releaseCopy.Wait(TimeSpan.FromSeconds(30));
                indexCopyDone = true;
            },
            copySmallFiles: (_, _) =>
            {
                smallFilesCalls++;
                smallFilesAfterIndex = indexCopyDone;
            });

        AppPaths.SetPointerRootOverride(TempDirectory());
        try
        {
            var running = vm.ChooseDataFolderCommand.ExecuteAsync(null);

            Assert.True(copyStarted.Wait(TimeSpan.FromSeconds(30)));
            Assert.False(running.IsCompleted);
            Assert.True(vm.IsMovingData);
            Assert.False(vm.ChooseDataFolderCommand.CanExecute(null));
            Assert.NotEqual(destinationDirectory, vm.DataFolderPath); // the pointer only switches after the copy
            Assert.Equal(0, smallFilesCalls); // the small files wait for the index, never copied beside it

            releaseCopy.Set();
            await running;

            Assert.Equal(1, smallFilesCalls);
            Assert.True(smallFilesAfterIndex);

            Assert.False(vm.IsMovingData);
            Assert.True(vm.ChooseDataFolderCommand.CanExecute(null));
            Assert.Equal(destinationDirectory, vm.DataFolderPath);
        }
        finally
        {
            releaseCopy.Set();
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    // The token index used to stay behind in the old folder: the next start rebuilt it from whatever
    // session files were left, losing every day their tools had already deleted.
    [Fact]
    public async Task ChooseDataFolderTakesTheTokenIndexAlongAndTheStoreFollowsIt()
    {
        var sourceDirectory = TempDirectory();
        var day = new DateOnly(2026, 9, 1);
        new Stats.StatsStore(sourceDirectory).AddDelta([new Stats.StatsRecord("codex", day, "modelA", "projA", 1234, 0, 0, 0)]);
        var destinationDirectory = MoveTarget();
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: _ => { },
            askForDataFolder: () => destinationDirectory);

        AppPaths.SetOverride(sourceDirectory);
        AppPaths.SetPointerRootOverride(TempDirectory());
        try
        {
            var followingStore = new Stats.StatsStore();

            await vm.ChooseDataFolderCommand.ExecuteAsync(null);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            Assert.Equal(1234, new Stats.StatsStore(destinationDirectory).LoadAll().Single().InputTokens);
            followingStore.AddDelta([new Stats.StatsRecord("codex", day, "modelA", "projA", 1, 0, 0, 0)]);
            Assert.Equal(1235, new Stats.StatsStore(destinationDirectory).LoadAll().Single().InputTokens);
            Assert.Equal(1234, new Stats.StatsStore(sourceDirectory).LoadAll().Single().InputTokens);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    [Theory]
    [InlineData("C:\\short\\path", "C:\\short\\path")] // shorter than the limit: unchanged
    [InlineData("", "")]
    public void TrimPathMiddleLeavesAShortPathUnchanged(string path, string expected) =>
        Assert.Equal(expected, SettingsViewModel.TrimPathMiddle(path));

    [Fact]
    public void TrimPathMiddleKeepsStartAndEndAroundAnEllipsis()
    {
        var longPath = "C:\\Users\\someone\\AppData\\Roaming\\AI-Usage\\history-claude.jsonl";

        var trimmed = SettingsViewModel.TrimPathMiddle(longPath, maxLength: 30);

        Assert.Equal(30, trimmed.Length);
        Assert.Contains("...", trimmed);
        Assert.StartsWith(longPath[..5], trimmed);
        Assert.EndsWith(longPath[^5..], trimmed);
    }

    [Fact]
    public void DataFolderToolTipIsNullForAShortPathAndTheFullPathWhenItIsCut()
    {
        var (vm, _) = Build();

        vm.DataFolderPath = @"C:\short\path";
        Assert.Null(vm.DataFolderToolTip);

        var longPath = @"D:\Programs\Data\Apps\AI-Usage\with\a\very\long\profile\folder\name";
        vm.DataFolderPath = longPath;
        Assert.NotEqual(longPath, vm.DataFolderDisplayText);
        Assert.Equal(longPath, vm.DataFolderToolTip);
    }

    [Fact]
    public async Task DataFolderPathExposesAppPathsDataDirectoryAndUpdatesAfterAMove()
    {
        var sourceDirectory = TempDirectory();
        var destinationDirectory = MoveTarget();
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);

        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: _ => { },
            askForDataFolder: () => destinationDirectory);

        AppPaths.SetPointerRootOverride(TempDirectory());
        try
        {
            Assert.Equal(AppPaths.DataDirectory, vm.DataFolderPath);

            await vm.ChooseDataFolderCommand.ExecuteAsync(null);

            Assert.Equal(destinationDirectory, vm.DataFolderPath);
            Assert.Equal(AppPaths.DataDirectory, vm.DataFolderPath);
        }
        finally
        {
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }
    }

    [Fact]
    public async Task ChooseDataFolderWritesThePointerUnderTheFakeRootAndNeverTheRealOne()
    {
        var realPointerFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AI-Usage", "location.txt");
        var realPointerExistedBefore = File.Exists(realPointerFile);
        var realPointerWriteTimeBefore = realPointerExistedBefore ? File.GetLastWriteTimeUtc(realPointerFile) : default;
        var sourceDirectory = TempDirectory();
        File.WriteAllText(Path.Combine(sourceDirectory, "settings.json"), "{}");
        var destinationDirectory = MoveTarget();
        var fakePointerRoot = TempDirectory();
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(sourceDirectory);
        var historyStore = new HistoryStore(sourceDirectory, () => Now);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);

        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore,
            showMessage: _ => { },
            askForDataFolder: () => destinationDirectory);

        AppPaths.SetPointerRootOverride(fakePointerRoot);
        try
        {
            await vm.ChooseDataFolderCommand.ExecuteAsync(null);

            var fakePointerFile = Path.Combine(fakePointerRoot, "AI-Usage", "location.txt");
            Assert.True(File.Exists(fakePointerFile));
            Assert.Equal(destinationDirectory, File.ReadAllText(fakePointerFile));
        }
        finally
        {
            AppPaths.ClearOverrideForTests();
            AppPaths.ClearPointerRootOverrideForTests();
        }

        // The real pointer file is exactly as before the run: either still absent, or (if some
        // earlier real move left one behind) not rewritten, proving nothing was ever written under
        // the real ApplicationData folder while the seam redirected this run.
        Assert.Equal(realPointerExistedBefore, File.Exists(realPointerFile));
        if (realPointerExistedBefore)
            Assert.Equal(realPointerWriteTimeBefore, File.GetLastWriteTimeUtc(realPointerFile));
    }

    [Fact]
    public async Task ImportSettingsLeavesEverythingUnchangedWhenTheFileIsNotUsable()
    {
        var targetSettings = new AppSettings { RefreshSeconds = 123 };
        var badPath = Path.Combine(TempDirectory(), "not-settings.json");
        File.WriteAllText(badPath, "{not valid json");
        var (targetVm, _) = Build(targetSettings, askForSettingsImportPath: () => badPath);

        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(123, targetSettings.RefreshSeconds);
    }

    [Fact]
    public async Task ImportSettingsRefusesAFileOverOneMegabyte()
    {
        var targetSettings = new AppSettings { RefreshSeconds = 123 };
        var bigPath = Path.Combine(TempDirectory(), "big.json");
        File.WriteAllText(bigPath, "{\"RefreshSeconds\":45,\"pad\":\"" + new string('x', SettingsViewModel.MaxImportBytes) + "\"}");
        var messages = new List<string>();
        var (targetVm, _) = Build(targetSettings, askForSettingsImportPath: () => bigPath, showMessage: messages.Add);

        await targetVm.ImportSettingsCommand.ExecuteAsync(null);

        Assert.Equal(123, targetSettings.RefreshSeconds);
        Assert.Equal([LocalizationService.Instance["Settings.ImportRefused"]], messages);
    }

    [Fact]
    public void ResetToDefaultsKeepsHistoryUnlessAlsoDeleteHistoryIsTrue()
    {
        var settings = new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(TempDirectory());
        var historyStore = new HistoryStore(TempDirectory(), () => Now);
        historyStore.Append("codex", WindowKind.FiveHour, 40, resetsAt: null);
        var main = new MainViewModel(settingsStore, settings, providers, historyStore);
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false,
            enableAutostart: _ => true,
            disableAutostart: () => true,
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore);

        vm.ResetToDefaults(alsoDeleteHistory: false);
        Assert.NotEmpty(historyStore.Load("codex", TimeSpan.FromDays(1)));

        vm.ResetToDefaults(alsoDeleteHistory: true);
        Assert.Empty(historyStore.Load("codex", TimeSpan.FromDays(1)));
    }

    [Fact]
    public void SaveSettingsWidthUpdatesAndPersistsTheSettingsWindowWidth()
    {
        var (vm, settings) = Build();

        vm.SaveSettingsWidth(600);

        Assert.Equal(600, vm.SettingsWidth);
        Assert.Equal(600, settings.Window.SettingsWidth);
    }

    [Fact]
    public void SetLayoutCommandSwitchesTheArrangementAndPersistsIt()
    {
        var settings = new AppSettings { Layout = "Vertical" };
        var (vm, _) = Build(settings);

        vm.SetLayoutCommand.Execute("Horizontal");

        Assert.Equal("Horizontal", vm.Main.Layout);
        Assert.Equal("Horizontal", settings.Layout);
    }

    // The Anzeige card's layout, chart-range and language pickers are ComboBoxes bound to these
    // three properties, never the choice collections' own IsSelected flags directly (see
    // SettingsWindow.xaml) - each proves the ComboBox drives the exact same setting its old
    // RadioButton group's command did, so the picker and a settings-driven change can never disagree.
    [Fact]
    public void SelectedLayoutChoiceAppliesTheSameChangeAsTheLayoutCommand()
    {
        var settings = new AppSettings { Layout = "Vertical" };
        var (vm, _) = Build(settings);

        vm.SelectedLayoutChoice = vm.LayoutChoices.Single(c => c.Value == "Horizontal");

        Assert.Equal("Horizontal", vm.Main.Layout);
        Assert.Equal("Horizontal", settings.Layout);
        Assert.Same(vm.LayoutChoices.Single(c => c.Value == "Horizontal"), vm.SelectedLayoutChoice);
    }

    [Fact]
    public void SelectedChartRangeChoiceAppliesTheSameChangeAsTheChartRangeCommand()
    {
        var settings = new AppSettings { HistoryRetentionDays = 3650, ChartRange = "Day" };
        var (vm, _) = Build(settings);

        vm.SelectedChartRangeChoice = vm.ChartRangeChoices.Single(c => c.Value == "Month");

        Assert.Equal("Month", settings.ChartRange);
        Assert.Same(vm.ChartRangeChoices.Single(c => c.Value == "Month"), vm.SelectedChartRangeChoice);
    }

    [Theory]
    [InlineData("Year", 30, "Month")]
    [InlineData("Month", 7, "Week")]
    [InlineData("Year", 7, "Week")]
    [InlineData("All", 30, "All")]
    public void LoweringTheRetentionKeepsTheLongestRangeItStillCoversAndRefreshesTheTiles(string range, int retentionDays, string expected)
    {
        var settings = new AppSettings { HistoryRetentionDays = 3650, ChartRange = range };
        var (vm, _) = Build(settings);
        var refreshesBefore = vm.Main.HistoryRefreshAllCount;

        vm.HistoryRetentionDays = retentionDays;

        Assert.Equal(expected, settings.ChartRange);
        Assert.Equal(expected, vm.SelectedChartRangeChoice?.Value);
        Assert.Equal(range == expected ? refreshesBefore : refreshesBefore + 1, vm.Main.HistoryRefreshAllCount);
    }

    [Fact]
    public void AChartRangeThatIsStillCoveredIsLeftAlone()
    {
        var settings = new AppSettings { HistoryRetentionDays = 3650, ChartRange = "Week" };
        var (vm, _) = Build(settings);
        var refreshesBefore = vm.Main.HistoryRefreshAllCount;

        vm.HistoryRetentionDays = 365;

        Assert.Equal("Week", settings.ChartRange);
        Assert.Equal(refreshesBefore, vm.Main.HistoryRefreshAllCount);
    }

    [Fact]
    public void SelectedLanguageChoiceAppliesTheSameChangeAsTheLanguageCommand()
    {
        var settings = new AppSettings { Language = "en" };
        var (vm, _) = Build(settings);

        vm.SelectedLanguageChoice = vm.LanguageChoices.Single(c => c.Value == "de");

        Assert.Equal("de", settings.Language);
        Assert.Same(vm.LanguageChoices.Single(c => c.Value == "de"), vm.SelectedLanguageChoice);
    }

    [Fact]
    public async Task CheckForUpdateAsyncNeverCallsTheFetcherTwiceInsideOneDay()
    {
        // CheckForUpdateAsync reads the real clock (DateTimeOffset.UtcNow), never the fixed
        // Now this file uses elsewhere - so "recently" here must be relative to that real clock too.
        var settings = new AppSettings { CheckForUpdates = true, LastUpdateCheckUtc = DateTimeOffset.UtcNow.AddHours(-1) };
        var callCount = 0;
        var (vm, _) = Build(settings, fetchLatestRelease: _ =>
        {
            callCount++;
            return Task.FromResult<UpdateCheck.Release?>(new UpdateCheck.Release("v99.0", "https://example.invalid/release"));
        });

        var result = await vm.CheckForUpdateAsync(CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, callCount);
    }

    [Fact]
    public void DefaultCategoryIsTheFirst()
    {
        var (vm, _) = Build();

        Assert.Equal("Display", vm.SelectedCategory);
        Assert.Equal("Display", vm.Categories[0].Value);
    }

    [Fact]
    public void SwitchingCategoryChangesTheShownContentKey()
    {
        var (vm, _) = Build();

        vm.SelectedCategory = "System";

        Assert.Equal("System", vm.SelectedCategory);
    }

    [Fact]
    public void ShowAttentionMarkPersistsAndClearsAnAlreadyMarkedTileImmediately()
    {
        var (vm, settings) = Build();
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "claude");
        tile.Apply(
            new ProviderSnapshot("claude", [], null, SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null,
                IsWaitingForUser: true, WaitingSince: Now),
            Now, showAttentionMark: true);
        Assert.True(tile.IsWaitingForUser);

        vm.ShowAttentionMark = false;

        Assert.False(settings.ShowAttentionMark);
        Assert.False(tile.IsWaitingForUser);
    }

    [Fact]
    public void ChoosingOffSwitchesTheMarkOffAndAnHourCountSwitchesItBackOn()
    {
        var (vm, settings) = Build();
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "claude");
        tile.Apply(
            new ProviderSnapshot("claude", [], null, SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null,
                IsWaitingForUser: true, WaitingSince: Now),
            Now, showAttentionMark: true);
        Assert.True(tile.IsWaitingForUser);

        vm.SelectedAttentionMaxAgeChoice = vm.AttentionMaxAgeChoices.Single(c => c.Value == 0);

        Assert.False(settings.ShowAttentionMark);
        Assert.False(tile.IsWaitingForUser);
        Assert.Equal(120, settings.AttentionMaxAgeMinutes);
        Assert.Equal(0, vm.SelectedAttentionMaxAgeChoice?.Value);

        // The stored 2 hours is picked again while the mark is off: it must switch the mark back on.
        vm.SelectedAttentionMaxAgeChoice = vm.AttentionMaxAgeChoices.Single(c => c.Value == 2);

        Assert.True(settings.ShowAttentionMark);
        Assert.Equal(120, settings.AttentionMaxAgeMinutes);
        Assert.Equal(2, vm.SelectedAttentionMaxAgeChoice?.Value);

        vm.SelectedAttentionMaxAgeChoice = vm.AttentionMaxAgeChoices.Single(c => c.Value == 4);
        Assert.True(settings.ShowAttentionMark);
        Assert.Equal(240, settings.AttentionMaxAgeMinutes);
    }

    [Fact]
    public void LoadingWithTheMarkOffSelectsOff()
    {
        var (vm, _) = Build(new AppSettings { ShowAttentionMark = false });

        Assert.Equal(0, vm.SelectedAttentionMaxAgeChoice?.Value);
    }

    /// <summary>The Meldungen dropdown's own values are Off and hours (1, 2, 4, 8, 24); the persisted setting
    /// is minutes (AttentionDetector compares it against a session's own elapsed minutes) - this
    /// proves the round trip between the two, and that the clamp underneath the picker still holds
    /// for a value the dropdown itself could never produce.</summary>
    [Fact]
    public void AttentionMaxAgeChoiceRoundTripsThroughAppSettingsAndIsClamped()
    {
        var (vm, settings) = Build();

        vm.SelectedAttentionMaxAgeChoice = vm.AttentionMaxAgeChoices.Single(c => c.Value == 8);

        Assert.Equal(8 * 60, settings.AttentionMaxAgeMinutes);
        Assert.Same(vm.AttentionMaxAgeChoices.Single(c => c.Value == 8), vm.SelectedAttentionMaxAgeChoice);

        Assert.Equal(SettingsRanges.MaxAttentionMaxAgeMinutes, SettingsRanges.ClampAttentionMaxAgeMinutes(999_999));
        Assert.Equal(SettingsRanges.MinAttentionMaxAgeMinutes, SettingsRanges.ClampAttentionMaxAgeMinutes(0));
    }

    /// <summary>The class handler App.xaml.cs registers on the tooltip-opening event delegates its
    /// whole decision to this one static method (see App.OnStartup) - proving the decision itself
    /// here does not need a live Application, which the test project has none of.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ToolTipOpeningHandler_marksTheEventHandledOnlyWhileTheSettingIsOff(bool showTooltips, bool expectHandled)
    {
        var settings = new AppSettings { ShowTooltips = showTooltips };
        var args = new RoutedEventArgs(ToolTipService.ToolTipOpeningEvent);

        AiUsage.App.HandleToolTipOpening(settings, args);

        Assert.Equal(expectHandled, args.Handled);
    }

    /// <summary>Every button in the settings window must be discoverable without sight or without a
    /// mouse: either it carries a visible Content label (WPF's own ButtonAutomationPeer already reads
    /// that as the accessible name, and a visible label is its own hover-discoverable "what is
    /// this"), or, for an icon-only button, an explicit ToolTip or AutomationProperties.Name. Scans
    /// the markup as text for the same reason ProvidersSectionOffersSignInAndSignOutBoundToTileVisibility
    /// does - SettingsWindow cannot be unit-instantiated.</summary>
    [Fact]
    public void EveryButtonInSettingsWindowCarriesATooltipOrAnAutomationName()
    {
        var repoRoot = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "AiUsage", "Views", "SettingsWindow.xaml"));

        var offenders = new List<string>();
        foreach (Match match in Regex.Matches(xaml, @"<Button\b[^>]*?(?:/>|>)", RegexOptions.Singleline))
        {
            var tag = match.Value;
            var named = tag.Contains("ToolTip=", StringComparison.Ordinal)
                || tag.Contains("AutomationProperties.Name=", StringComparison.Ordinal)
                || tag.Contains("Content=", StringComparison.Ordinal);
            if (!named)
                offenders.Add(tag);
        }

        Assert.True(offenders.Count == 0, "Button with neither a tooltip, an automation name nor a Content label: " + string.Join(" | ", offenders));
    }

    /// <summary>SettingsWindow itself cannot be unit-instantiated (a live WPF Window, same reasoning
    /// as MainWindowCloseGuardTests), so this scans the markup and its code-behind as text: the
    /// Providers section's two buttons exist, their visibility comes straight from the tile's own
    /// ShowSignIn/ShowSignOut rather than a rule of the window's own, and the click handlers drive
    /// the same sign-out call MainWindow.xaml.cs's own tile wiring uses (see
    /// SignInDescriptorTests for the equivalent proof there) - no second implementation.</summary>
    [Fact]
    public void ProvidersSectionOffersSignInAndSignOutBoundToTileVisibility()
    {
        var repoRoot = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "AiUsage", "Views", "SettingsWindow.xaml"));
        var codeBehind = File.ReadAllText(Path.Combine(repoRoot, "src", "AiUsage", "Views", "SettingsWindow.xaml.cs"));

        Assert.Contains("Path=[Settings.SignIn]", xaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"{Binding ShowSignIn, Converter={StaticResource BoolToVis}}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Path=[Settings.SignOut]", xaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"{Binding ShowSignOut, Converter={StaticResource BoolToVis}}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"SignIn_Click\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"SignOut_Click\"", xaml, StringComparison.Ordinal);

        Assert.Contains("WebSignInFlow.Open(this, ProviderRegistry.WebSessionFor(tile.ProviderId)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("_viewModel.Main.SignOutFromUiAsync(tile.ProviderId)", codeBehind, StringComparison.Ordinal);
    }

    // A worktree's own root has a ".git" FILE (pointing at the real repo's .git/worktrees/<name>),
    // not a ".git" directory - checking only Directory.Exists (as elsewhere in this test project)
    // walks straight past a worktree root and finds the main checkout's .git directory instead,
    // silently scanning the wrong copy of the source. Checking either keeps this correct in both.
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var gitPath = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find the repository root (.git) above " + AppContext.BaseDirectory);
    }

    private sealed class NoopRunner : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private (SettingsViewModel Vm, List<string> DeletedProfiles) BuildWithSecondAccount(Action<string>? showMessage = null, string? historyDirectory = null)
    {
        var settings = new AppSettings();
        settings.Accounts["claude#2"] = "claude";
        var (vm, _) = Build(settings, providers: [new("codex"), new("claude"), new("claude", "claude#2"), new("gemini"), new("copilot")],
            showMessage: showMessage, historyDirectory: historyDirectory);
        var deleted = new List<string>();
        vm.Main.SignOutWebView = key => { deleted.Add(key); return Web.SignOutResult.Removed; };
        return (vm, deleted);
    }

    [Fact]
    public async Task CancellingTheRemoveAccountDialogDeletesNothing()
    {
        var (vm, deleted) = BuildWithSecondAccount();
        vm.ConfirmRemoveAccount = () => (false, true);

        await vm.RemoveAccountCommand.ExecuteAsync("claude#2");

        Assert.Empty(deleted);
        Assert.Contains(vm.Main.Tiles, t => t.ProviderId == "claude#2");
    }

    [Fact]
    public async Task TheRemoveCommandIsOffWhileThatAccountIsSigningOut()
    {
        var (vm, _) = BuildWithSecondAccount();
        var gate = new TaskCompletionSource();
        vm.Main.CreateWebAccount = key => (new FakeProvider("claude", key), new NoopRunner());
        ((Dictionary<string, IAsyncDisposable>)typeof(MainViewModel)
            .GetField("_webRunners", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(vm.Main)!)["claude#2"] = new GateRunner(gate.Task);
        var changes = 0;
        vm.RemoveAccountCommand.CanExecuteChanged += (_, _) => changes++;

        var signOut = vm.Main.SignOutAsync("claude#2");
        Assert.False(vm.RemoveAccountCommand.CanExecute("claude#2"));
        Assert.True(vm.RemoveAccountCommand.CanExecute("claude"));
        gate.SetResult();
        await signOut;

        Assert.True(vm.RemoveAccountCommand.CanExecute("claude#2"));
        Assert.Equal(2, changes);
    }

    private sealed class GateRunner(Task gate) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await gate;
    }

    [Fact]
    public async Task WithoutAConfirmDialogNoAccountIsRemoved()
    {
        var (vm, deleted) = BuildWithSecondAccount();

        await vm.RemoveAccountCommand.ExecuteAsync("claude#2");

        Assert.Empty(deleted);
        Assert.Contains(vm.Main.Tiles, t => t.ProviderId == "claude#2");
    }

    [Fact]
    public async Task AFailedSignInFolderDeletionKeepsTheAccountAndSaysSo()
    {
        var messages = new List<string>();
        var (vm, _) = BuildWithSecondAccount(messages.Add);
        vm.Main.SignOutWebView = _ => Web.SignOutResult.StillOpen;
        vm.Main.SignOutRetryDelay = TimeSpan.Zero;
        vm.ConfirmRemoveAccount = () => (true, true);

        await vm.RemoveAccountCommand.ExecuteAsync("claude#2");

        Assert.Contains(vm.Main.Tiles, t => t.ProviderId == "claude#2");
        Assert.Equal([LocalizationService.Instance["Settings.RemoveAccount.Failed"]], messages);
    }

    [Fact]
    public async Task AnErrorWhileRemovingAnAccountKeepsItAndSaysSoInsteadOfThrowing()
    {
        var messages = new List<string>();
        var (vm, _) = BuildWithSecondAccount(messages.Add);
        vm.Main.SignOutWebView = _ => throw new InvalidOperationException("browser still shutting down");
        vm.ConfirmRemoveAccount = () => (true, true);

        await vm.RemoveAccountCommand.ExecuteAsync("claude#2");

        Assert.Contains(vm.Main.Tiles, t => t.ProviderId == "claude#2");
        Assert.Equal([LocalizationService.Instance["Settings.RemoveAccount.Failed"]], messages);
    }

    [Fact]
    public async Task AHistoryThatCouldNotBeDeletedIsReportedAfterTheRemoval()
    {
        var messages = new List<string>();
        var historyDir = TempDirectory();
        var historyFile = Path.Combine(historyDir, "history-claude-2.jsonl");
        File.WriteAllText(historyFile, "kept");
        var (vm, _) = BuildWithSecondAccount(messages.Add, historyDir);
        vm.ConfirmRemoveAccount = () => (true, true);

        using (new FileStream(historyFile, FileMode.Open, FileAccess.Read, FileShare.None))
            await vm.RemoveAccountCommand.ExecuteAsync("claude#2");

        Assert.DoesNotContain(vm.Main.Tiles, t => t.ProviderId == "claude#2");
        Assert.Equal([LocalizationService.Instance["Settings.RemoveAccount.HistoryFailed"]], messages);
    }

    [Fact]
    public async Task ConfirmingTheRemoveAccountDialogRemovesTheAccount()
    {
        var (vm, deleted) = BuildWithSecondAccount();
        vm.ConfirmRemoveAccount = () => (true, false);

        await vm.RemoveAccountCommand.ExecuteAsync("claude#2");

        Assert.Equal(["claude#2"], deleted);
        Assert.DoesNotContain(vm.Main.Tiles, t => t.ProviderId == "claude#2");
    }

    private sealed class FakeProvider(string id, string? accountKey = null, bool canSkipWebSession = false) : IUsageProvider
    {
        public string Id { get; } = id;
        public string AccountKey { get; } = accountKey ?? id;
        public string DisplayName => Id;
        public bool CanSkipWebSession => canSkipWebSession;
        // A fetch a settings change starts (local-only switch, import) must land on the test thread:
        // without a dispatcher a pool-thread fetch would apply its rows while the test thread
        // re-applies thresholds to the same tile.
        public bool RunsOnUiThread => true;

        public Task<ProviderSnapshot> FetchAsync(CancellationToken ct) =>
            Task.FromResult(new ProviderSnapshot(Id, [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300)],
                "Plus", SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null));
    }

    [Fact]
    public void Moving_the_data_folder_carries_every_migration_backup_along()
    {
        var source = TempDirectory();
        var destination = TempDirectory();
        foreach (var name in new[] { "stats.v4.bak", "stats.v5.bak", "stats.v6.bak" })
            File.WriteAllText(Path.Combine(source, name), name);
        File.WriteAllText(Path.Combine(source, "stats.v6.bak.tmp"), "half");

        SettingsViewModel.CopyIndexFiles(source, destination);

        foreach (var name in new[] { "stats.v4.bak", "stats.v5.bak", "stats.v6.bak" })
            Assert.Equal(name, File.ReadAllText(Path.Combine(destination, name)));
        Assert.False(File.Exists(Path.Combine(destination, "stats.v6.bak.tmp")));
    }

    [Fact]
    public void Moving_the_data_folder_carries_the_weekly_index_copies_along()
    {
        var source = TempDirectory();
        var destination = TempDirectory();
        var folder = Path.Combine(source, "stats-backups");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "stats-2026-10-05.db"), "weekly");
        File.WriteAllText(Path.Combine(folder, "stats-2026-10-12.db.tmp"), "half");

        SettingsViewModel.CopyIndexFiles(source, destination);

        Assert.Equal("weekly", File.ReadAllText(Path.Combine(destination, "stats-backups", "stats-2026-10-05.db")));
        Assert.False(File.Exists(Path.Combine(destination, "stats-backups", "stats-2026-10-12.db.tmp")));
        Assert.True(File.Exists(Path.Combine(folder, "stats-2026-10-05.db"))); // the source stays
    }

    // ---- backup, restore and importing another PC ----------------------------------------------

    private const string OtherPc = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string OwnPc = "cccccccc-cccc-cccc-cccc-cccccccccccc";

    private static string Loc(string key) => LocalizationService.Instance[key];

    /// <summary>A data folder with a settings file and an index holding one row of <paramref name="tokens"/>.</summary>
    private string SeededDataFolder(string machineId, long tokens, string machine = "")
    {
        var directory = TempDirectory();
        var settings = new AppSettings { MachineId = machineId };
        File.WriteAllText(Path.Combine(directory, "settings.json"), System.Text.Json.JsonSerializer.Serialize(settings, SettingsStore.JsonOptions));
        new Stats.StatsStore(directory).AddDelta([new Stats.StatsRecord("claude", new DateOnly(2026, 5, 1), "modelA", "projA", tokens, 0, 0, 0, Machine: machine)]);
        IndexPools.Release(directory);
        return directory;
    }

    [Fact]
    public async Task Creating_a_backup_saves_one_zip_and_says_so()
    {
        var data = SeededDataFolder(OtherPc, 10);
        var zip = Path.Combine(TempDirectory(), "b.zip");
        var messages = new List<string>();
        var (vm, settings) = Build(new AppSettings { MachineId = OwnPc }, dataDirectory: data,
            askForBackupSavePath: name => { Assert.Matches(@"^ai-usage-backup-\d{4}-\d{2}-\d{2}\.zip$", name); return zip; }, showMessage: messages.Add);

        await vm.CreateBackupCommand.ExecuteAsync(null);
        IndexPools.Release(data);

        var inspection = BackupService.Inspect(zip, TempDirectory());
        Assert.True(inspection.IsAccepted);
        Assert.Equal(settings.MachineId, inspection.Manifest!.MachineId);
        Assert.Equal([Loc("Settings.Backup.Saved")], messages);
        Assert.False(vm.IsBackupBusy);
    }

    [Fact]
    public async Task Cancelling_the_backup_dialogs_does_nothing()
    {
        var messages = new List<string>();
        var restarted = false;
        var (vm, _) = Build(showMessage: messages.Add, restartApp: () => restarted = true);

        await vm.CreateBackupCommand.ExecuteAsync(null);
        await vm.RestoreBackupCommand.ExecuteAsync(null);
        await vm.ImportPcCommand.ExecuteAsync(null);

        Assert.Empty(messages);
        Assert.False(restarted);
    }

    [Fact]
    public async Task Restoring_a_file_that_is_not_a_backup_is_refused_and_asks_for_nothing()
    {
        var data = SeededDataFolder(OtherPc, 10);
        var junk = Path.Combine(TempDirectory(), "notes.zip");
        File.WriteAllText(junk, "not a zip");
        var messages = new List<string>();
        var asked = false;
        var restarted = false;
        var (vm, _) = Build(dataDirectory: data, askForBackupOpenPath: () => junk, showMessage: messages.Add,
            confirmRestore: (_, _) => asked = true, restartApp: () => restarted = true);

        await vm.RestoreBackupCommand.ExecuteAsync(null);

        Assert.Equal([Loc("Settings.Backup.Refused")], messages);
        Assert.False(asked);
        Assert.False(restarted);
        Assert.False(File.Exists(Path.Combine(data, "restore-pending.txt")));
    }

    [Fact]
    public async Task A_confirmed_restore_writes_the_request_and_restarts_and_a_declined_one_does_neither()
    {
        var data = SeededDataFolder(OtherPc, 10);
        var zip = Path.Combine(TempDirectory(), "b.zip");
        BackupService.Create(SeededDataFolder(OtherPc, 99), zip, "1", OtherPc, "PC", DateTimeOffset.UtcNow, TempDirectory());
        var confirm = false;
        var restarts = 0;
        string? offered = null;
        var (vm, _) = Build(dataDirectory: data, askForBackupOpenPath: () => zip,
            confirmRestore: (folder, _) => { offered = folder; return confirm; }, restartApp: () => { restarts++; return true; });

        await vm.RestoreBackupCommand.ExecuteAsync(null);
        Assert.False(File.Exists(Path.Combine(data, "restore-pending.txt")));
        Assert.Equal(0, restarts);

        confirm = true;
        await vm.RestoreBackupCommand.ExecuteAsync(null);

        Assert.Equal(1, restarts);
        // The dialog names the folder the previous data goes to; the request carries the same name.
        Assert.Equal(data, Path.GetDirectoryName(offered));
        Assert.StartsWith("before-restore-", Path.GetFileName(offered), StringComparison.Ordinal);
        Assert.Equal(Path.Combine(data, "restore-source.zip") + "\n" + Path.GetFileName(offered), File.ReadAllText(Path.Combine(data, "restore-pending.txt")));
        // Nothing in the data folder is touched by the running process: the next start does the swap.
        Assert.Equal(10, new Stats.StatsStore(data).LoadAll().Single().InputTokens);
        IndexPools.Release(data);
    }

    [Fact]
    public async Task A_failed_restart_says_nothing_was_restored_and_cancels_the_request()
    {
        var data = SeededDataFolder(OtherPc, 10);
        var zip = Path.Combine(TempDirectory(), "b.zip");
        BackupService.Create(SeededDataFolder(OtherPc, 99), zip, "1", OtherPc, "PC", DateTimeOffset.UtcNow, TempDirectory());
        var messages = new List<string>();
        var (vm, _) = Build(dataDirectory: data, askForBackupOpenPath: () => zip, confirmRestore: (_, _) => true,
            restartApp: () => false, showMessage: messages.Add);

        await vm.RestoreBackupCommand.ExecuteAsync(null);

        Assert.Equal([Loc("Settings.RestoreRestartFailed")], messages);
        Assert.NotEqual(Loc("Settings.ExportFailed"), Loc("Settings.RestoreRestartFailed"));
        Assert.False(File.Exists(Path.Combine(data, "restore-pending.txt")));
        IndexPools.Release(data);
    }

    [Fact]
    public async Task A_scheduled_restore_reads_a_local_copy_so_the_chosen_file_may_vanish_before_the_restart()
    {
        var data = SeededDataFolder(OtherPc, 10);
        var zip = Path.Combine(TempDirectory(), "b.zip");
        BackupService.Create(SeededDataFolder(OtherPc, 99), zip, "1", OtherPc, "PC", DateTimeOffset.UtcNow, TempDirectory());
        var (vm, _) = Build(dataDirectory: data, askForBackupOpenPath: () => zip, confirmRestore: (_, _) => true, restartApp: () => true);

        await vm.RestoreBackupCommand.ExecuteAsync(null);

        var copy = Path.Combine(data, "restore-source.zip");
        Assert.Equal(File.ReadAllBytes(zip), File.ReadAllBytes(copy));
        Assert.Equal(copy, File.ReadAllText(Path.Combine(data, "restore-pending.txt")).Split('\n')[0]);
        Assert.False(File.Exists(copy + ".copy.tmp"));

        // The next start restores from the copy alone and then removes it.
        IndexPools.Release(data);
        File.Delete(zip);
        var log = new List<string>();
        RestoreOutcome outcome;
        lock (BackupSwapGate.Lock)
            outcome = BackupService.ApplyPendingRestore(data, DateTime.Now, log.Add);
        Assert.True(RestoreOutcome.Restored == outcome, string.Join(" | ", log));
        Assert.False(File.Exists(copy));
        Assert.False(File.Exists(Path.Combine(data, "restore-pending.txt")));
        IndexPools.Release(data);
    }

    [Fact]
    public async Task A_restart_that_fails_takes_the_restore_request_back()
    {
        var data = SeededDataFolder(OtherPc, 10);
        var zip = Path.Combine(TempDirectory(), "b.zip");
        BackupService.Create(SeededDataFolder(OtherPc, 99), zip, "1", OtherPc, "PC", DateTimeOffset.UtcNow, TempDirectory());
        var messages = new List<string>();
        var (vm, _) = Build(dataDirectory: data, askForBackupOpenPath: () => zip, confirmRestore: (_, _) => true, restartApp: () => false, showMessage: messages.Add);

        await vm.RestoreBackupCommand.ExecuteAsync(null);

        Assert.False(File.Exists(Path.Combine(data, "restore-pending.txt")));
        Assert.False(File.Exists(Path.Combine(data, "restore-source.zip")));
        Assert.Single(messages);
    }

    /// <summary>Blocks the first history read until released and notes the thread it ran on.</summary>
    private sealed class BlockingHistoryStore(string directory, Func<DateTimeOffset> now) : HistoryStore(directory, now)
    {
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Release = new();
        public int LoadThreadId;
        public volatile bool Armed;

        public override IReadOnlyList<HistoryPoint> Load(string providerId, DateTimeOffset from, DateTimeOffset until)
        {
            if (!Armed)
                return base.Load(providerId, from, until);

            LoadThreadId = Environment.CurrentManagedThreadId;
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
            return base.Load(providerId, from, until);
        }
    }

    [Fact]
    public async Task ExportHistoryReadsOnAWorkerAndDisablesBothDataCommandsUntilItIsDone()
    {
        var settings = new AppSettings();
        var settingsStore = new SettingsStore(TempDirectory());
        var historyStore = new BlockingHistoryStore(TempDirectory(), () => Now);
        var main = new MainViewModel(settingsStore, settings, [new FakeProvider("codex")], historyStore);
        var exportPath = Path.Combine(TempDirectory(), "export.csv");
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false, enableAutostart: _ => true, disableAutostart: () => true,
            applyLanguage: _ => { }, loadThemeDictionary: LoadThemeFixture,
            historyStore: historyStore, askForSavePath: _ => exportPath);

        historyStore.Armed = true;
        var running = vm.ExportHistoryCommand.ExecuteAsync(null);

        Assert.True(historyStore.Entered.Wait(TimeSpan.FromSeconds(10)));
        Assert.NotEqual(Environment.CurrentManagedThreadId, historyStore.LoadThreadId);
        Assert.False(running.IsCompleted);
        Assert.False(vm.ExportHistoryCommand.CanExecute(null));
        Assert.False(vm.RemoveImportedPcCommand.CanExecute("x"));

        historyStore.Release.Set();
        await running;

        Assert.True(File.Exists(exportPath));
        Assert.True(vm.ExportHistoryCommand.CanExecute(null));
        Assert.True(vm.RemoveImportedPcCommand.CanExecute("x"));
    }

    [Fact]
    public async Task RemovingAnImportedPcRunsOnAWorkerAndDisablesTheCommandMeanwhile()
    {
        var data = SeededDataFolder(OwnPc, 1000, machine: OtherPc);
        var stats = new Stats.StatsStore(data);
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var workerThread = 0;
        var settings = new AppSettings { MachineId = OwnPc };
        var settingsStore = new SettingsStore(data);
        var main = new MainViewModel(settingsStore, settings, [new FakeProvider("codex")], new HistoryStore(TempDirectory(), () => Now));
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false, enableAutostart: _ => true, disableAutostart: () => true,
            applyLanguage: _ => { }, loadThemeDictionary: LoadThemeFixture,
            showMessage: _ => { }, statsStore: stats,
            removeMachine: id =>
            {
                workerThread = Environment.CurrentManagedThreadId;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                return stats.RemoveMachine(id);
            });

        await vm.ImportedPcsLoadTask;
        var running = vm.RemoveImportedPcCommand.ExecuteAsync(OtherPc);

        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        Assert.NotEqual(Environment.CurrentManagedThreadId, workerThread);
        Assert.False(running.IsCompleted);
        Assert.False(vm.RemoveImportedPcCommand.CanExecute(OtherPc));
        Assert.False(vm.ExportHistoryCommand.CanExecute(null));

        release.Set();
        await running;

        Assert.Empty(vm.ImportedPcs);
        Assert.True(vm.RemoveImportedPcCommand.CanExecute(OtherPc));
        IndexPools.Release(data);
    }

    [Fact]
    public async Task A_failed_PC_removal_shows_the_error_text_and_frees_the_command()
    {
        var data = SeededDataFolder(OwnPc, 1000, machine: OtherPc);
        var messages = new List<string>();
        var settings = new AppSettings { MachineId = OwnPc };
        var settingsStore = new SettingsStore(data);
        var main = new MainViewModel(settingsStore, settings, [new FakeProvider("codex")], new HistoryStore(TempDirectory(), () => Now));
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => false, enableAutostart: _ => true, disableAutostart: () => true,
            applyLanguage: _ => { }, loadThemeDictionary: LoadThemeFixture,
            showMessage: messages.Add, statsStore: new Stats.StatsStore(data),
            removeMachine: _ => false);

        await vm.ImportedPcsLoadTask;
        await vm.RemoveImportedPcCommand.ExecuteAsync(OtherPc);

        Assert.Equal([Loc("Settings.Machine.RemoveFailed")], messages);
        Assert.Single(vm.ImportedPcs);
        Assert.True(vm.RemoveImportedPcCommand.CanExecute(OtherPc));
        IndexPools.Release(data);
    }

    [Fact]
    public async Task Importing_another_PCs_backup_files_its_history_once_lists_it_and_can_remove_it()
    {
        var data = SeededDataFolder(OwnPc, 1000);
        var zip = Path.Combine(TempDirectory(), "other.zip");
        BackupService.Create(SeededDataFolder(OtherPc, 77), zip, "1", OtherPc, "Work PC", DateTimeOffset.UtcNow, TempDirectory());
        var messages = new List<string>();
        var stats = new Stats.StatsStore(data);
        var (vm, settings) = Build(new AppSettings { MachineId = OwnPc }, dataDirectory: data, askForBackupOpenPath: () => zip,
            showMessage: messages.Add, statsStore: stats);

        await vm.ImportPcCommand.ExecuteAsync(null);
        await vm.ImportPcCommand.ExecuteAsync(null); // the same PC again

        var expected = LocalizationService.Instance.Format("Settings.Backup.Imported.One", 1, "Work PC");
        Assert.Equal([expected, expected], messages);
        var imported = Assert.Single(settings.ImportedMachines);
        Assert.Equal((OtherPc, "Work PC"), (imported.Id, imported.Name));
        Assert.Equal(new ImportedPcRow(OtherPc, "Work PC"), Assert.Single(vm.ImportedPcs));
        Assert.True(vm.HasImportedPcs);
        Assert.Equal(77, stats.LoadAll().Where(r => r.Machine == OtherPc).Sum(r => r.TotalTokens));
        Assert.Equal(1000, stats.LoadAll().Where(r => r.Machine == "").Sum(r => r.TotalTokens));

        await vm.RemoveImportedPcCommand.ExecuteAsync(OtherPc);

        Assert.Empty(settings.ImportedMachines);
        Assert.Empty(vm.ImportedPcs);
        Assert.False(vm.HasImportedPcs);
        Assert.DoesNotContain(stats.LoadAll(), r => r.Machine == OtherPc);
        Assert.Equal(1000, stats.LoadAll().Where(r => r.Machine == "").Sum(r => r.TotalTokens));
        IndexPools.Release(data);
    }

    [Fact]
    public async Task A_backup_from_this_PC_is_not_imported()
    {
        var data = SeededDataFolder(OwnPc, 1000);
        var zip = Path.Combine(TempDirectory(), "mine.zip");
        BackupService.Create(data, zip, "1", OwnPc, "This PC", DateTimeOffset.UtcNow, TempDirectory());
        var messages = new List<string>();
        var stats = new Stats.StatsStore(data);
        var (vm, settings) = Build(new AppSettings { MachineId = OwnPc }, dataDirectory: data, askForBackupOpenPath: () => zip,
            showMessage: messages.Add, statsStore: stats);

        await vm.ImportPcCommand.ExecuteAsync(null);

        Assert.Equal([Loc("Settings.Backup.SamePc")], messages);
        Assert.Empty(settings.ImportedMachines);
        Assert.Equal(1000, stats.LoadAll().Single().InputTokens);
        IndexPools.Release(data);
    }

    [Fact]
    public async Task Every_label_in_the_index_is_listed_with_a_fallback_name_and_can_be_removed_while_an_unlisted_one_changes_nothing()
    {
        var data = SeededDataFolder(OwnPc, 1000, machine: OtherPc);
        var stats = new Stats.StatsStore(data);
        var (vm, _) = Build(dataDirectory: data, statsStore: stats);
        await vm.ImportedPcsLoadTask;

        Assert.Equal(new ImportedPcRow(OtherPc, Loc("Settings.Machine.Unknown")), Assert.Single(vm.ImportedPcs));

        await vm.RemoveImportedPcCommand.ExecuteAsync("not-listed");
        await vm.RemoveImportedPcCommand.ExecuteAsync("");
        await vm.RemoveImportedPcCommand.ExecuteAsync(null);
        Assert.Equal(1000, stats.LoadAll().Single().InputTokens);

        await vm.RemoveImportedPcCommand.ExecuteAsync(OtherPc);

        Assert.Empty(vm.ImportedPcs);
        Assert.Empty(stats.LoadAll());
        IndexPools.Release(data);
    }

    [Fact]
    public async Task A_backup_is_refused_when_its_destination_lies_in_the_data_folder()
    {
        var data = SeededDataFolder(OwnPc, 1000);
        var messages = new List<string>();
        var (vm, _) = Build(new AppSettings { MachineId = OwnPc }, dataDirectory: data,
            askForBackupSavePath: _ => Path.Combine(data, "settings.json"), showMessage: messages.Add);

        await vm.CreateBackupCommand.ExecuteAsync(null);

        Assert.Equal([Loc("Settings.ExportFailed")], messages);
        Assert.Equal((byte)'{', File.ReadAllBytes(Path.Combine(data, "settings.json"))[0]); // still the settings, not a zip
    }

    [Fact]
    public async Task A_backup_from_this_PC_is_recognised_whatever_the_letter_case_of_its_id()
    {
        var data = SeededDataFolder(OwnPc, 1000);
        var zip = Path.Combine(TempDirectory(), "mine.zip");
        BackupService.Create(data, zip, "1", OwnPc, "This PC", DateTimeOffset.UtcNow, TempDirectory());
        var messages = new List<string>();
        var stats = new Stats.StatsStore(data);
        var (vm, settings) = Build(new AppSettings { MachineId = OwnPc.ToUpperInvariant() }, dataDirectory: data, askForBackupOpenPath: () => zip,
            showMessage: messages.Add, statsStore: stats);

        await vm.ImportPcCommand.ExecuteAsync(null);

        Assert.Equal([Loc("Settings.Backup.SamePc")], messages);
        Assert.Empty(settings.ImportedMachines);
        IndexPools.Release(data);
    }

    private Stats.StatsStore StatsStoreBehindAFile()
    {
        var file = Path.Combine(TempDirectory(), "not-a-folder");
        File.WriteAllText(file, "x");
        return new Stats.StatsStore(Path.Combine(file, "data"));
    }

    [Fact]
    public async Task Opening_the_window_with_an_unreachable_index_folder_keeps_the_kept_PCs_and_does_not_throw()
    {
        var settings = new AppSettings { MachineId = OwnPc, ImportedMachines = [new() { Id = OtherPc, Name = "Work PC" }] };

        var (vm, _) = Build(settings, statsStore: StatsStoreBehindAFile());
        await vm.ImportedPcsLoadTask;

        Assert.Equal(new ImportedPcRow(OtherPc, "Work PC"), Assert.Single(vm.ImportedPcs));
    }

    [Fact]
    public async Task Importing_into_an_unreachable_index_folder_shows_the_refusal()
    {
        var data = SeededDataFolder(OwnPc, 1000);
        var zip = Path.Combine(TempDirectory(), "other.zip");
        BackupService.Create(SeededDataFolder(OtherPc, 77), zip, "1", OtherPc, "Work PC", DateTimeOffset.UtcNow, TempDirectory());
        var messages = new List<string>();
        var (vm, settings) = Build(new AppSettings { MachineId = OwnPc }, dataDirectory: data, askForBackupOpenPath: () => zip,
            showMessage: messages.Add, statsStore: StatsStoreBehindAFile());

        await vm.ImportPcCommand.ExecuteAsync(null);

        Assert.Equal([Loc("Settings.Backup.Refused")], messages);
        Assert.Empty(settings.ImportedMachines);
        Assert.True(vm.ImportPcCommand.CanExecute(null));
    }

    [Fact]
    public async Task Removing_a_PC_while_the_index_folder_is_unreachable_shows_the_error_text_instead_of_throwing()
    {
        var messages = new List<string>();
        var settings = new AppSettings { MachineId = OwnPc, ImportedMachines = [new() { Id = OtherPc, Name = "Work PC" }] };
        var (vm, _) = Build(settings, showMessage: messages.Add, statsStore: StatsStoreBehindAFile());
        await vm.ImportedPcsLoadTask;

        await vm.RemoveImportedPcCommand.ExecuteAsync(OtherPc);

        Assert.Equal([Loc("Settings.Machine.RemoveFailed")], messages);
        Assert.Single(vm.ImportedPcs);
        Assert.True(vm.RemoveImportedPcCommand.CanExecute(OtherPc));
    }

    [Fact]
    public void A_reset_never_changes_this_PCs_id_or_the_imported_list()
    {
        var settings = new AppSettings { MachineId = OwnPc, ImportedMachines = [new() { Id = OtherPc, Name = "Work PC" }] };
        var (vm, _) = Build(settings);

        vm.ResetToDefaults();

        Assert.Equal(OwnPc, settings.MachineId);
        Assert.Equal(OtherPc, Assert.Single(settings.ImportedMachines).Id);
    }

    // The Copilot add waits on the GitHub CLI first; a second click meanwhile added the same login twice.
    [Fact]
    public async Task A_second_add_account_click_while_the_first_still_runs_adds_nothing()
    {
        var (vm, _) = Build();
        var accounts = new TaskCompletionSource<IReadOnlyList<AiUsage.Providers.LocalLogin.GitHubAccount>>();
        vm.Main.GetGitHubAccountsAsync = _ => accounts.Task;
        var before = vm.Main.Tiles.Count;

        vm.AddAccountCommand.Execute("copilot");
        vm.AddAccountCommand.Execute("copilot");
        accounts.SetResult([new("github.com", "second-user", Active: false)]);
        if (vm.Main.AddAccountCommand.ExecutionTask is { } running)
            await running;

        Assert.Equal(before + 1, vm.Main.Tiles.Count);
        vm.Dispose();
    }

    [Fact]
    public void New_settings_preselect_the_automatic_cost_currency()
    {
        var (vm, _) = Build();

        Assert.Equal(CostCurrency.Auto, vm.SelectedCostCurrencyChoice?.Value);
        vm.Dispose();
    }

    [Theory]
    [InlineData(1, "Settings.Backup.Preview.One")]
    [InlineData(2, "Settings.Backup.Preview")]
    public async Task The_restore_confirmation_gets_a_preview_line_with_the_backup_s_history(int accounts, string key)
    {
        var data = SeededDataFolder(OtherPc, 10);
        var zipFolder = TempDirectory();
        var source = SeededDataFolder(OtherPc, 99);
        var from = new DateTimeOffset(2026, 2, 3, 10, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 8, 9, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < accounts; i++)
            File.WriteAllText(Path.Combine(source, $"history-acct{i}.jsonl"),
                System.Text.Json.JsonSerializer.Serialize(new HistoryPoint(1, from, WindowKind.FiveHour, 10, null)) + "\n"
                + System.Text.Json.JsonSerializer.Serialize(new HistoryPoint(1, to, WindowKind.FiveHour, 20, null)) + "\n");
        var zip = Path.Combine(zipFolder, "b.zip");
        var created = DateTimeOffset.UtcNow;
        BackupService.Create(source, zip, "1", OtherPc, "PC", created, TempDirectory());
        string? line = null;
        var (vm, _) = Build(dataDirectory: data, askForBackupOpenPath: () => zip,
            confirmRestore: (_, preview) => { line = preview; return false; });

        await vm.RestoreBackupCommand.ExecuteAsync(null);

        var local = created.ToLocalTime();
        var expected = LocalizationService.Instance.Format(key, local.ToString("g", System.Globalization.CultureInfo.CurrentCulture),
            from.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture),
            to.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture), accounts);
        Assert.Equal(expected, line);
    }

    [Fact]
    public async Task The_restore_preview_of_a_backup_without_history_says_so()
    {
        var data = SeededDataFolder(OtherPc, 10);
        var zip = Path.Combine(TempDirectory(), "b.zip");
        var created = DateTimeOffset.UtcNow;
        BackupService.Create(SeededDataFolder(OtherPc, 99), zip, "1", OtherPc, "PC", created, TempDirectory());
        string? line = null;
        var (vm, _) = Build(dataDirectory: data, askForBackupOpenPath: () => zip,
            confirmRestore: (_, preview) => { line = preview; return false; });

        await vm.RestoreBackupCommand.ExecuteAsync(null);

        Assert.Equal(LocalizationService.Instance.Format("Settings.Backup.Preview.NoHistory",
            created.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)), line);
    }

    [Theory]
    [InlineData(5, 5, "Alle")]
    [InlineData(4, 5, "4 von 5")]
    [InlineData(0, 5, "Keine")]
    [InlineData(0, 0, "Keine")]
    public void The_tray_popup_summary_names_how_many_accounts_it_shows(int shown, int total, string expected)
    {
        var loc = LocalizationService.Instance;
        loc.SetLanguage("de");
        Assert.Equal(expected, SettingsViewModel.TrayPopupSummaryText(shown, total));
    }

    [Fact]
    public void Unticking_an_account_for_the_tray_popup_updates_the_summary_at_once()
    {
        var loc = LocalizationService.Instance;
        try
        {
            loc.SetLanguage("de");
            var settings = new AppSettings();
            settings.Accounts["claude#2"] = "claude";
            var (vm, _) = Build(settings, providers: [new("codex"), new("claude"), new("claude", "claude#2"), new("gemini"), new("copilot")]);
            Assert.Equal("Alle", vm.TrayPopupSummary);
            var changed = RecordChanges(vm);

            vm.Main.Tiles.Single(t => t.ProviderId == "gemini").ShowInTrayPopup = false;

            Assert.Equal("4 von 5", vm.TrayPopupSummary);
            Assert.Contains(nameof(SettingsViewModel.TrayPopupSummary), changed);
            Assert.Contains(nameof(SettingsViewModel.TrayPopupAccountsFullLabel), changed);
            Assert.Contains("4 von 5", vm.TrayPopupAccountsFullLabel, StringComparison.Ordinal);
            Assert.False(settings.Providers["gemini"].ShowInTrayPopup);
            Assert.DoesNotContain(vm.Main.TrayPopupTiles, t => t.ProviderId == "gemini");

            loc.SetLanguage("en");
            Assert.Equal("4 of 5", vm.TrayPopupSummary);
            vm.Dispose();
        }
        finally
        {
            loc.SetLanguage("de");
        }
    }
}
