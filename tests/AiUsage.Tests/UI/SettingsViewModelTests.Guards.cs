using AiUsage.Models;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>Autostart against the registry state, and the busy guards between the data folder move, the
/// backup actions and the data work.</summary>
public partial class SettingsViewModelTests
{
    private sealed class AutostartProbe
    {
        public bool Registry;
        public int Enables;
        public int Disables;
    }

    private (SettingsViewModel Vm, AppSettings Settings) BuildWithAutostartProbe(AutostartProbe probe, AppSettings? settings = null, bool forIniApply = false)
    {
        settings ??= new AppSettings();
        var providers = new List<FakeProvider> { new("codex"), new("claude"), new("gemini"), new("copilot") };
        var settingsStore = new SettingsStore(TempDirectory());
        var main = new MainViewModel(settingsStore, settings, providers, new HistoryStore(TempDirectory(), () => Now));
        var vm = new SettingsViewModel(main, settings, settingsStore,
            isAutostartEnabled: () => probe.Registry,
            enableAutostart: _ => { probe.Enables++; probe.Registry = true; return true; },
            disableAutostart: () => { probe.Disables++; probe.Registry = false; return true; },
            applyLanguage: _ => { },
            loadThemeDictionary: LoadThemeFixture,
            showMessage: _ => { },
            statsStore: new Stats.StatsStore(TempDirectory()),
            forIniApply: forIniApply);
        vm.ImportedPcsLoadTask.GetAwaiter().GetResult();
        return (vm, settings);
    }

    [Fact]
    public void TheWindowPutsTheRealAutostartStateIntoTheRememberedSettings()
    {
        var probe = new AutostartProbe { Registry = false };

        var (_, settings) = BuildWithAutostartProbe(probe, new AppSettings { Autostart = true });

        Assert.False(settings.Autostart);
        Assert.Equal(0, probe.Enables);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIniEditOfAnotherLineKeepsTheRealAutostartState(bool windowOpen)
    {
        var probe = new AutostartProbe { Registry = true };
        var (open, settings) = BuildWithAutostartProbe(probe, new AppSettings { Autostart = true });
        // The entry is switched off behind the app (Task Manager's startup list); the remembered value stays.
        probe.Registry = false;
        settings.Autostart = true;
        var text = SettingsIni.Write(settings).Replace("tooltips = on", "tooltips = off");
        Assert.Contains("tooltips = off", text);

        var transientProbe = probe;
        var errors = SettingsIniApplier.Apply(text, settings, windowOpen ? open : null,
            () => BuildWithAutostartProbe(transientProbe, settings, forIniApply: true).Vm);

        Assert.Empty(errors);
        Assert.False(settings.ShowTooltips);
        Assert.Equal(0, probe.Enables);
        Assert.False(probe.Registry);
        Assert.False(settings.Autostart);
    }

    [Fact]
    public void AnEditedAutostartLineOfTheIniIsApplied()
    {
        var probe = new AutostartProbe { Registry = false };
        var (vm, settings) = BuildWithAutostartProbe(probe);
        var text = SettingsIni.Write(settings).Replace("autostart = off", "autostart = on");
        Assert.Contains("autostart = on", text);

        SettingsIniApplier.Apply(text, settings, vm, () => throw new InvalidOperationException("the open window applies"));

        Assert.Equal(1, probe.Enables);
        Assert.True(probe.Registry);
        Assert.True(settings.Autostart);
        Assert.True(vm.Autostart);
    }

    [Fact]
    public void AMoveOfTheDataFolderWaitsForBackupAndDataWork()
    {
        var (vm, _) = Build();
        Assert.True(vm.ChooseDataFolderCommand.CanExecute(null));

        vm.IsBackupBusy = true;
        Assert.False(vm.ChooseDataFolderCommand.CanExecute(null));
        vm.IsBackupBusy = false;

        vm.IsDataWorkBusy = true;
        Assert.False(vm.ChooseDataFolderCommand.CanExecute(null));
        vm.IsDataWorkBusy = false;

        Assert.True(vm.ChooseDataFolderCommand.CanExecute(null));
    }

    [Fact]
    public void BackupAndDataWorkWaitForAMoveOfTheDataFolder()
    {
        var (vm, _) = Build();

        vm.IsMovingData = true;

        Assert.False(vm.CreateBackupCommand.CanExecute(null));
        Assert.False(vm.RestoreBackupCommand.CanExecute(null));
        Assert.False(vm.ImportPcCommand.CanExecute(null));
        Assert.False(vm.ExportHistoryCommand.CanExecute(null));
        Assert.False(vm.RemoveImportedPcCommand.CanExecute("pc"));

        vm.IsMovingData = false;

        Assert.True(vm.CreateBackupCommand.CanExecute(null));
        Assert.True(vm.RestoreBackupCommand.CanExecute(null));
        Assert.True(vm.ImportPcCommand.CanExecute(null));
        Assert.True(vm.ExportHistoryCommand.CanExecute(null));
        Assert.True(vm.RemoveImportedPcCommand.CanExecute("pc"));
    }

    [Fact]
    public void ClosingTheWindowDuringABackupKeepsTheBackupScopeUntilItEnds()
    {
        var (vm, _) = Build();
        Assert.False(BackupActivity.IsBusy);

        vm.IsBackupBusy = true;
        Assert.True(BackupActivity.IsBusy);

        vm.Dispose();
        Assert.True(BackupActivity.IsBusy);

        vm.IsBackupBusy = false;
        Assert.False(BackupActivity.IsBusy);
    }

    [Fact]
    public void AViewModelOnlyForAnIniEditStartsNoBackgroundReads()
    {
        var (shown, _) = BuildWithAutostartProbe(new AutostartProbe());
        var (transient, _) = BuildWithAutostartProbe(new AutostartProbe(), forIniApply: true);

        Assert.NotSame(Task.CompletedTask, shown.ImportedPcsLoadTask);
        Assert.NotSame(Task.CompletedTask, shown.HistorySizeLoadTask);
        Assert.NotSame(Task.CompletedTask, shown.StatsIndexInfoLoadTask);
        Assert.Same(Task.CompletedTask, transient.ImportedPcsLoadTask);
        Assert.Same(Task.CompletedTask, transient.HistorySizeLoadTask);
        Assert.Same(Task.CompletedTask, transient.StatsIndexInfoLoadTask);
    }
}
