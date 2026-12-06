namespace AiUsage.Stats;

/// <summary>The user's own project names and merges: they change how the statistics name and group
/// projects, never the stored rows. The settings hold the two maps; this part reads them for every rebuild
/// and writes them back when a menu entry or the settings list changes one.</summary>
public sealed partial class StatsViewModel
{
    /// <summary>How many other projects the "Merge with" menu offers.</summary>
    internal const int MergeChoiceCount = 15;

    /// <summary>Stores both maps (names, merges) after a change made here; the window saves them with the
    /// settings. Tests leave the default, which keeps nothing.</summary>
    internal Action<Dictionary<string, string>, Dictionary<string, string>> StoreProjectMaps { get; set; } = (_, _) => { };

    /// <summary>The largest projects of the period (the pooled "no project" row left out), the candidates
    /// of the "Merge with" menu; the rebuild fills it.</summary>
    internal IReadOnlyList<StatsProjectRow> ProjectChoices { get; private set; } = [];

    /// <summary>The project of top project row <paramref name="index"/>; null for the pooled "no project" row or no row.</summary>
    internal string? ProjectKeyOfTopRow(int index) =>
        index >= 0 && index < TopProjectRows.Count && !TopProjectRows[index].IsNoProject ? TopProjectRows[index].FullPath : null;

    /// <summary>The project of breakdown bar <paramref name="index"/> while the bars are projects; null otherwise
    /// (a model or PC bar, the pooled rest, the "no project" bar).</summary>
    internal string? ProjectKeyOfBar(int index) =>
        index >= 0 && index < _barTargets.Count && _barTargets[index] is { Kind: StatsFilterKind.Project } target
        && target.Key.Length > 0 && target.Key != StatsAggregator.NoProjectKey && target.Key != NoProjectFilterKey
            ? target.Key
            : null;

    /// <summary>The name <paramref name="projectKey"/> is shown under: the user's own name, else the folder name.</summary>
    internal string ProjectLabelOf(string projectKey) => StatsAggregator.ShortenProjectLabel(projectKey, ProjectNames());

    /// <summary>True when something was merged by hand into <paramref name="projectKey"/>.</summary>
    internal bool HasManualMergesInto(string projectKey) =>
        ProjectMerges().Values.Any(target => string.Equals(target, projectKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>The other projects <paramref name="projectKey"/> can be merged into, largest first.</summary>
    internal IReadOnlyList<StatsProjectRow> MergeChoicesFor(string projectKey) => ProjectChoices
        .Where(row => !row.IsNoProject && !string.Equals(row.FullPath, projectKey, StringComparison.OrdinalIgnoreCase))
        .Take(MergeChoiceCount)
        .ToList();

    /// <summary>Shows <paramref name="projectKey"/> under <paramref name="name"/>; an empty name, or the
    /// folder name itself, shows the folder name again.</summary>
    internal Task RenameProjectAsync(string projectKey, string name)
    {
        var key = StatsAggregator.ProjectKey(projectKey);
        var names = ProjectMaps.Names(ProjectNames());
        var trimmed = name.Trim();
        if (trimmed.Length > ProjectMaps.MaxNameLength)
            trimmed = trimmed[..ProjectMaps.MaxNameLength].TrimEnd();

        if (trimmed.Length == 0 || string.Equals(trimmed, StatsAggregator.ShortenProjectLabel(key), StringComparison.Ordinal))
            names.Remove(key);
        else
            names[key] = trimmed;

        return SaveProjectMapsAsync(names, ProjectMaps.Merges(ProjectMerges()));
    }

    /// <summary>Counts <paramref name="source"/> into <paramref name="target"/> from now on.</summary>
    internal Task MergeProjectAsync(string source, string target)
    {
        var merges = new Dictionary<string, string>(ProjectMerges(), StringComparer.OrdinalIgnoreCase)
        {
            [StatsAggregator.ProjectKey(source)] = StatsAggregator.ProjectKey(target),
        };
        return SaveProjectMapsAsync(ProjectMaps.Names(ProjectNames()), ProjectMaps.Merges(merges));
    }

    /// <summary>Takes every by-hand merge into <paramref name="target"/> back.</summary>
    internal Task SeparateProjectAsync(string target)
    {
        var key = StatsAggregator.ProjectKey(target);
        var merges = ProjectMerges()
            .Where(pair => !string.Equals(pair.Value, key, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return SaveProjectMapsAsync(ProjectMaps.Names(ProjectNames()), ProjectMaps.Merges(merges));
    }

    /// <summary>Lays the maps over the automatic moves again and keeps a project filter on the project it
    /// names now; the caller builds the figures again.</summary>
    private void RelayProjectMaps()
    {
        SetAliases(_automaticAliases);
        if (HasProjectFilter && SelectedProjectFilter != NoProjectFilterKey)
        {
            var moved = StatsAggregator.ProjectKey(Aliases.Resolve(SelectedProjectFilter));
            if (!string.Equals(moved, SelectedProjectFilter, StringComparison.OrdinalIgnoreCase))
                SelectedProjectFilter = moved;
        }
    }

    private Task SaveProjectMapsAsync(Dictionary<string, string> names, Dictionary<string, string> merges)
    {
        StoreProjectMaps(names, merges);
        return ApplyProjectMapsAsync();
    }

    /// <summary>The maps changed (here or in Settings): lays them over the automatic moves again, keeps a
    /// project filter on the project it names now, and builds the window's figures again.</summary>
    internal Task ApplyProjectMapsAsync()
    {
        RelayProjectMaps();
        if (_hasRebuildSource)
            RequestRebuild(_sourceRecords);

        return LastRebuild;
    }
}
