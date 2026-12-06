using AiUsage.Models;

namespace AiUsage.Services;

/// <summary>Whether the widget has a taskbar button: the setting (<see cref="AppSettings.TaskbarButton"/>)
/// and the window level decide. Pure.</summary>
public static class TaskbarButtonPolicy
{
    /// <summary>The button shows only while the widget is an ordinary window.</summary>
    public const string Auto = "Auto";

    /// <summary>The button always shows.</summary>
    public const string Show = "Show";

    /// <summary>The button never shows.</summary>
    public const string Hide = "Hide";

    public static readonly IReadOnlyList<string> All = [Auto, Show, Hide];

    /// <summary>The stored value when it is one of the three, otherwise <see cref="Auto"/> (a missing or
    /// hand-edited value never leaves the widget without a rule).</summary>
    public static string Normalize(string? value) =>
        All.FirstOrDefault(choice => string.Equals(choice, value, StringComparison.OrdinalIgnoreCase)) ?? Auto;

    /// <summary>Whether the taskbar button shows for the setting and the window level: under
    /// <see cref="Auto"/> only in a normal window, so an on-top or overlay widget stays off the taskbar.</summary>
    public static bool IsVisible(string? setting, string? windowLayer) => Normalize(setting) switch
    {
        Show => true,
        Hide => false,
        _ => WindowLayers.Normalize(windowLayer) == WindowLayers.Normal,
    };
}
