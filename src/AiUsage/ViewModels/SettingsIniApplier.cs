using System.Text.Json;
using AiUsage.Models;
using AiUsage.Storage;

namespace AiUsage.ViewModels;

/// <summary>
/// Applies an edited settings.ini to the running app through the settings window's own apply path
/// (<see cref="SettingsViewModel.ApplyFromIni"/>), so a value typed into the file takes effect exactly
/// like the same choice made in the window. Runs on the UI thread.
/// </summary>
internal static class SettingsIniApplier
{
    /// <summary>Lays <paramref name="text"/> over a copy of <paramref name="live"/>; when that changes
    /// anything, applies the copy through <paramref name="openViewModel"/> (the open settings window)
    /// or, without one, through a short-lived view model from <paramref name="createViewModel"/>.
    /// Returns the lines that could not be used.</summary>
    internal static IReadOnlyList<IniError> Apply(
        string text, AppSettings live, SettingsViewModel? openViewModel, Func<SettingsViewModel> createViewModel)
    {
        var before = JsonSerializer.Serialize(live, SettingsStore.JsonOptions);
        var edited = JsonSerializer.Deserialize<AppSettings>(before, SettingsStore.JsonOptions) ?? new AppSettings();
        var errors = SettingsIni.Parse(text, edited);
        if (JsonSerializer.Serialize(edited, SettingsStore.JsonOptions) == before)
            return errors;

        // Decided before a view model is built: its constructor puts the real autostart state into the live settings.
        var autostartEdited = edited.Autostart != live.Autostart;
        if (openViewModel is not null)
        {
            openViewModel.ApplyFromIni(edited, autostartEdited);
            return errors;
        }

        var transient = createViewModel();
        try
        {
            transient.ApplyFromIni(edited, autostartEdited);
        }
        finally
        {
            transient.Dispose();
        }

        return errors;
    }
}
