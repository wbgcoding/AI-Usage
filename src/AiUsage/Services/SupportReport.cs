using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AiUsage.Io;
using AiUsage.Storage;
using AiUsage.ViewModels;

namespace AiUsage.Services;

/// <summary>
/// The app state worth pasting into a support request, as one plain-text block: version, system,
/// the state of each provider with its read diagnostics, and the latest warnings and errors from the
/// app log. Reads only <see cref="AppInfo"/>'s static facts, the two ambient singletons every view
/// model already reads the same way (<see cref="LocalizationService.Instance"/>,
/// <see cref="ThemeService.CurrentTheme"/>), <see cref="Environment.OSVersion"/> and the log files,
/// never a live provider fetch.
/// </summary>
public static partial class SupportReport
{
    /// <summary>How many distinct warning and error lines the report carries at most.</summary>
    internal const int MaxLogLines = 25;

    // "2026-12-11 18:21:20.311 [WARN] message" - the shape LogService writes.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[(WARN|ERROR)\] (.*)$")]
    private static partial Regex ProblemLine();

    /// <summary>
    /// PRIVACY: never includes usage figures, the time of the last read, a tile's
    /// <c>AccountText</c>, the data folder or any full user path. The finished text passes
    /// <see cref="PathSanitizer"/> once (user name in a path, token shapes), the same guard
    /// <c>LogService</c> applies to every line it writes.
    /// </summary>
    public static string Build(IReadOnlyList<ProviderTileViewModel> tiles, IEnumerable<string>? logLines = null)
    {
        var loc = LocalizationService.Instance;
        var lines = new StringBuilder();

        lines.AppendLine(CultureInfo.CurrentCulture, $"{AppInfo.ProductName} {loc.Format("About.Version", AppInfo.Version)}");
        lines.AppendLine(loc[AppInfo.IsInstalled ? "About.Installed" : "About.Portable"]);
        lines.AppendLine(Environment.OSVersion.VersionString);
        lines.AppendLine(loc[$"Theme.{ThemeService.CurrentTheme}"]);
        lines.AppendLine(loc.ActiveLanguageDisplayName);
        lines.AppendLine();

        foreach (var tile in tiles)
        {
            lines.AppendLine(CultureInfo.InvariantCulture, $"{tile.DisplayName}: {tile.Status} ({tile.SourceBadgeText})");
            foreach (var diagnostic in tile.Diagnostics)
                lines.AppendLine(CultureInfo.CurrentCulture, $"  {diagnostic}");
        }

        lines.AppendLine();
        var problems = RecentProblems(logLines ?? ReadLogLines());
        if (problems.Count == 0)
        {
            lines.AppendLine(loc["About.Support.NoRecentLog"]);
        }
        else
        {
            lines.AppendLine(loc["About.Support.RecentLog"]);
            foreach (var problem in problems)
                lines.AppendLine(CultureInfo.InvariantCulture, $"  {problem}");
        }

        return PathSanitizer.Sanitize(lines.ToString());
    }

    /// <summary>
    /// The newest distinct warning and error lines, oldest first, at most <see cref="MaxLogLines"/>.
    /// A message that repeats keeps only its newest occurrence with a count, so one noisy read cannot
    /// push every other problem out. Each line keeps its date and time; the message itself is cut to a
    /// sane length.
    /// </summary>
    internal static IReadOnlyList<string> RecentProblems(IEnumerable<string> logLines)
    {
        var newest = new Dictionary<string, (string Stamp, string Level, int Count, int Order)>(StringComparer.Ordinal);
        var order = 0;
        foreach (var raw in logLines)
        {
            var match = ProblemLine().Match(raw.TrimEnd());
            if (!match.Success)
                continue;
            var message = match.Groups[2].Value;
            if (message.Length > 300)
                message = message[..300] + "...";
            var stamp = raw[..16];
            var level = match.Groups[1].Value;
            newest[message] = newest.TryGetValue(message, out var seen)
                ? (stamp, level, seen.Count + 1, order++)
                : (stamp, level, 1, order++);
        }

        return newest
            .OrderByDescending(pair => pair.Value.Order)
            .Take(MaxLogLines)
            .OrderBy(pair => pair.Value.Order)
            .Select(pair => pair.Value.Count > 1
                ? $"{pair.Value.Stamp} [{pair.Value.Level}] {pair.Key} (x{pair.Value.Count})"
                : $"{pair.Value.Stamp} [{pair.Value.Level}] {pair.Key}")
            .ToList();
    }

    /// <summary>The current log and the one rotated before it, oldest line first. A log that cannot
    /// be read yields nothing: the report must never fail over it.</summary>
    private static List<string> ReadLogLines()
    {
        var result = new List<string>();
        try
        {
            var current = LogService.Shared.CurrentFile;
            var previous = Path.Combine(Path.GetDirectoryName(current) ?? "", Path.GetFileNameWithoutExtension(current) + ".1" + Path.GetExtension(current));
            foreach (var file in new[] { previous, current })
            {
                if (!File.Exists(file))
                    continue;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, AppEncoding.Utf8NoBom);
                while (reader.ReadLine() is { } line)
                    result.Add(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return result;
    }
}
