using System.Collections.ObjectModel;
using AiUsage.Services;
using AiUsage.Stats;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.ViewModels;

/// <summary>One entry of the project name or merge lists under "Trim data": the sentence that says what
/// it does, and the project it belongs to (the key a revoke removes).</summary>
public sealed record ProjectMapRow(bool IsMerge, string Key, string Text);

/// <summary>The project names and merges made in the statistics window, listed on the token usage page
/// with a button each to take them back. They only change how the statistics name and group projects.</summary>
public sealed partial class SettingsViewModel
{
    /// <summary>The names first, then the merges, each in the order of the folder name.</summary>
    public ObservableCollection<ProjectMapRow> ProjectMapRows { get; } = [];

    public bool HasProjectMapRows => ProjectMapRows.Count > 0;

    /// <summary>Shows the maps as the settings hold them now (after a change in the statistics window, a
    /// reset or an import).</summary>
    internal void ReloadProjectMaps()
    {
        var loc = LocalizationService.Instance;
        var names = _settings.StatsProjectNames;
        var rows = new List<ProjectMapRow>();
        foreach (var (key, name) in names.OrderBy(pair => StatsAggregator.ShortenProjectLabel(pair.Key), StringComparer.CurrentCultureIgnoreCase))
            rows.Add(new ProjectMapRow(false, key, loc.Format("Settings.ProjectMap.Renamed", StatsAggregator.ShortenProjectLabel(key), name)));

        foreach (var (key, target) in _settings.StatsProjectMerges.OrderBy(pair => StatsAggregator.ShortenProjectLabel(pair.Key), StringComparer.CurrentCultureIgnoreCase))
        {
            rows.Add(new ProjectMapRow(true, key, loc.Format(
                "Settings.ProjectMap.Merged", StatsAggregator.ShortenProjectLabel(key, names), StatsAggregator.ShortenProjectLabel(target, names))));
        }

        ProjectMapRows.Clear();
        foreach (var row in rows)
            ProjectMapRows.Add(row);
        OnPropertyChanged(nameof(HasProjectMapRows));
    }

    /// <summary>Takes one name or merge back; the open statistics window follows at once.</summary>
    [RelayCommand]
    private void RemoveProjectMapRow(ProjectMapRow? row)
    {
        if (row is null)
            return;

        if (row.IsMerge)
        {
            var merges = new Dictionary<string, string>(_settings.StatsProjectMerges, StringComparer.OrdinalIgnoreCase);
            merges.Remove(row.Key);
            _settings.StatsProjectMerges = merges;
        }
        else
        {
            var names = new Dictionary<string, string>(_settings.StatsProjectNames, StringComparer.OrdinalIgnoreCase);
            names.Remove(row.Key);
            _settings.StatsProjectNames = names;
        }

        _store.RequestSave(_settings);
        ReloadProjectMaps();
        Main.StatsDisplayChanged();
        StatsDisplayChanged?.Invoke(this, EventArgs.Empty);
    }
}
