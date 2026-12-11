namespace AiUsage.Models;

/// <summary>The "when AI-Usage is not visible" read pace: the minutes one read waits at least while nobody
/// can see the widget (<see cref="AppSettings.HiddenRefreshMinutes"/>). 0 keeps the normal pace.</summary>
public static class HiddenRefresh
{
    public const int SameAsVisible = 0;

    public const int DefaultMinutes = 10;

    public static readonly IReadOnlyList<int> AllowedMinutes = [SameAsVisible, 5, 10, 15, 30];

    /// <summary>The stored minutes when they are one of the offered steps, otherwise the default.</summary>
    public static int Normalize(int minutes) => AllowedMinutes.Contains(minutes) ? minutes : DefaultMinutes;

    /// <summary>The wait floor for a value that is already normalised; zero means no floor.</summary>
    public static TimeSpan FloorOf(int minutes) => TimeSpan.FromMinutes(Normalize(minutes));
}
