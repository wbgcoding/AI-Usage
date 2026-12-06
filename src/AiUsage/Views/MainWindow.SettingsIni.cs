using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;

namespace AiUsage.Views;

/// <summary>settings.ini while the app runs: an edit saved in any editor applies within two seconds,
/// through the settings window's own apply path.</summary>
public partial class MainWindow
{
    /// <summary>The view model of the open settings window, null while it is closed.</summary>
    private SettingsViewModel? _settingsViewModel;

    /// <summary>A settings view model with the main window's reactions wired in: the one the settings
    /// window shows, and the short-lived one an ini edit applies through while that window is closed.</summary>
    private SettingsViewModel CreateSettingsViewModel(bool forIniApply = false)
    {
        var settingsViewModel = new SettingsViewModel(ViewModel, _settings, _settingsStore, forIniApply);
        settingsViewModel.SettingsReplaced += (_, _) => _statsWindow?.ReloadFromSettings();
        settingsViewModel.StatsDisplayChanged += (_, _) => _statsWindow?.ApplyDisplaySettings();
        settingsViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.HideOnFullscreen))
                ApplyHideOnFullscreen();
            else if (e.PropertyName == nameof(SettingsViewModel.ZoomPercent))
                ApplyZoom();
            else if (e.PropertyName == nameof(SettingsViewModel.TaskbarButton))
                ApplyTaskbarButton();
        };
        return settingsViewModel;
    }

    /// <summary>Called once at start, after the window exists: makes sure the file is there, reports
    /// the lines the start could not use, and watches for edits.</summary>
    internal void StartSettingsIniWatch()
    {
        _settingsStore.EnsureIniFile(_settings);
        ShowSettingsIniErrors(_settingsStore.LastIniErrors);
        _settingsStore.WatchIni(text =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.Invoke(() => ApplySettingsIni(text));
        });
    }

    private void ApplySettingsIni(string text)
    {
        var errors = SettingsIniApplier.Apply(text, _settings, _settingsViewModel, () => CreateSettingsViewModel(forIniApply: true));
        _settingsStore.LogIniErrors(errors);
        ShowSettingsIniErrors(errors);
    }

    /// <summary>One toast per edit, naming the first line that was ignored.</summary>
    private void ShowSettingsIniErrors(IReadOnlyList<IniError> errors)
    {
        if (errors.Count == 0)
            return;

        var first = errors[0];
        var text = LocalizationService.Instance.Format("Settings.Ini.Error", first.Line, ShortIniLine(first.Text));
        if (!_toasts.TryShow(SettingsIni.FileName, text, []))
            _tray.ShowBalloon(text);
    }

    /// <summary>The ignored line as the toast shows it: cut at 57 characters, but never inside a
    /// surrogate pair (a lone surrogate makes the toast XML unparsable).</summary>
    internal static string ShortIniLine(string text)
    {
        if (text.Length <= 60)
            return text;
        var cut = char.IsHighSurrogate(text[56]) ? 56 : 57;
        return text[..cut] + "...";
    }
}
