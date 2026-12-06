using AiUsage.Io;

namespace AiUsage.Stats;

/// <summary>
/// Which project paths of the index are one project that moved: worked out at query time from the
/// stored paths, never written back, so the index keeps the raw path of every row.
/// </summary>
public sealed class ProjectAliases
{
    public static readonly ProjectAliases None = new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase));

    private readonly Dictionary<string, string> _target;
    private readonly Dictionary<string, IReadOnlyList<string>> _former;

    internal ProjectAliases(Dictionary<string, string> target, Dictionary<string, IReadOnlyList<string>> former)
    {
        _target = target;
        _former = former;
    }

    public bool IsEmpty => _target.Count == 0;

    /// <summary>The path <paramref name="project"/> continues as; the path itself when it is not merged.</summary>
    public string Resolve(string project)
    {
        if (_target.Count == 0 || string.IsNullOrEmpty(project))
            return project;

        return _target.TryGetValue(StatsAggregator.ProjectKey(project), out var target) ? target : project;
    }

    /// <summary>These aliases plus the merges the user made by hand, applied after the automatic ones: a project
    /// the user merged away is counted under its target, and so is everything that was merged into it. The merges
    /// are cleaned first (<see cref="ProjectMaps.Merges"/>); this instance when none is left.</summary>
    public ProjectAliases WithManual(IEnumerable<KeyValuePair<string, string>>? merges)
    {
        var manual = ProjectMaps.Merges(merges);
        if (manual.Count == 0)
            return this;

        var target = new Dictionary<string, string>(_target, StringComparer.OrdinalIgnoreCase);
        var former = new Dictionary<string, IReadOnlyList<string>>(_former, StringComparer.OrdinalIgnoreCase);
        foreach (var (source, destination) in manual)
        {
            // The user's choice wins over the automatic one for the same project.
            if (target.TryGetValue(source, out var automatic) && former.TryGetValue(automatic, out var listed))
                former[automatic] = listed.Where(path => !string.Equals(path, source, StringComparison.OrdinalIgnoreCase)).ToList();

            target[source] = destination;
            var already = former.TryGetValue(destination, out var paths) ? paths : [];
            former[destination] = already.Contains(source, StringComparer.OrdinalIgnoreCase) ? already : [.. already, source];
        }

        ProjectAliasResolver.CollapseChains(target, former);
        return new ProjectAliases(target, former);
    }

    /// <summary>The older paths merged into <paramref name="project"/>, empty when none.</summary>
    public IReadOnlyList<string> FormerPaths(string project) =>
        !string.IsNullOrEmpty(project) && _former.TryGetValue(StatsAggregator.ProjectKey(project), out var paths) ? paths : [];

    /// <summary>The records with every merged path replaced; the same list when nothing changes.</summary>
    public IReadOnlyList<StatsRecord> Apply(IReadOnlyList<StatsRecord> records) =>
        Apply(records, record => record.Project, (record, project) => record with { Project = project });

    /// <summary>The sessions with every merged path replaced; the same list when nothing changes.</summary>
    public IReadOnlyList<StatsSessionRecord> Apply(IReadOnlyList<StatsSessionRecord> sessions) =>
        Apply(sessions, session => session.Project, (session, project) => session with { Project = project });

    private IReadOnlyList<T> Apply<T>(IReadOnlyList<T> items, Func<T, string> projectOf, Func<T, string, T> withProject)
    {
        if (_target.Count == 0)
            return items;

        List<T>? result = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var project = projectOf(item);
            var resolved = Resolve(project);
            var same = string.Equals(resolved, project, StringComparison.Ordinal);
            if (result is null && same)
                continue;

            if (result is null)
            {
                result = new List<T>(items.Count);
                for (var j = 0; j < i; j++)
                    result.Add(items[j]);
            }

            result.Add(same ? item : withProject(item, resolved));
        }

        return result ?? items;
    }
}

/// <summary>
/// Finds projects that moved folders. Full paths are grouped by their last folder name
/// (case-insensitive). A path inside another indexed project only pairs with paths inside that same
/// project, so unrelated subfolders of one name stay apart. Within a pairing, paths whose folder no
/// longer exists merge into the single one that does; with none left, into the most recently used;
/// with two or more present they stay apart. A bare folder name (older rows carry no path) continues
/// as the project of that name when only one is left.
/// </summary>
public static class ProjectAliasResolver
{
    /// <summary>Builds the aliases for the given rows. <paramref name="directoryExists"/> is asked once per
    /// path of a group with several paths, so it may touch the disk: call this off the UI thread.</summary>
    public static ProjectAliases Build(
        IReadOnlyList<StatsRecord> records, IReadOnlyList<StatsSessionRecord> sessions, Func<string, bool> directoryExists) =>
        Build(records, sessions, directoryExists, GitRepoIdentity.Read);

    /// <summary>Same, with the repository lookup swapped (asked once per distinct path; it may touch the disk).</summary>
    internal static ProjectAliases Build(
        IReadOnlyList<StatsRecord> records, IReadOnlyList<StatsSessionRecord> sessions, Func<string, bool> directoryExists,
        Func<string, GitRepoInfo?> repoOf)
    {
        // Latest use per project root, over the usage rows and the sessions.
        var lastUsed = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            if (ProjectLabels.IsFullPath(record.Project))
                Touch(lastUsed, record.Project, record.Day.ToDateTime(new TimeOnly(Math.Clamp(record.Hour, 0, 23), 0)));
        }

        foreach (var session in sessions)
        {
            if (ProjectLabels.IsFullPath(session.Project))
                Touch(lastUsed, session.Project, session.LastUtc.ToLocalTime().DateTime);
        }

        var target = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var former = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var groups = lastUsed.Keys
            .GroupBy(ProjectLabels.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key, group => group.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);
        var existence = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        bool Exists(string path)
        {
            if (!existence.TryGetValue(path, out var found))
                existence[path] = found = directoryExists(path);
            return found;
        }

        string WinnerOf(string path) => target.TryGetValue(path, out var winner) ? winner : path;

        // Checkouts of one git repository are one project, however the folders are named or where they
        // are. The name pass below then leaves the merged-away paths alone.
        var repos = new Dictionary<string, GitRepoInfo?>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in lastUsed.Keys)
            repos[path] = repoOf(path);
        var merged = MergeRepositories(lastUsed, target, former, Exists, repos);

        // Each path's enclosing root is a strict ancestor, so the nesting depth is finite. Paths are
        // settled one depth at a time, outermost first: a path inside a root then only pairs with one
        // inside the same (already merged) root, however the folders are named. A git checkout is a
        // project of its own and has no enclosing root: a plain folder around it that once held a
        // session (a projects folder) must not keep it apart from its moved copy elsewhere.
        var roots = lastUsed.Keys.ToDictionary(
            path => path, path => repos[path] is null ? EnclosingRoot(lastUsed, path) : null, StringComparer.OrdinalIgnoreCase);
        var depths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int DepthOf(string path)
        {
            if (!depths.TryGetValue(path, out var depth))
                depths[path] = depth = roots[path] is { } root ? DepthOf(root) + 1 : 0;
            return depth;
        }

        foreach (var level in lastUsed.Keys.GroupBy(DepthOf).OrderBy(level => level.Key))
        {
            var places = level.GroupBy(
                path => (Name: ProjectLabels.Name(path), Root: roots[path] is { } root ? WinnerOf(root) : ""),
                PlaceComparer.Instance);
            foreach (var place in places)
            {
                var members = place.Where(path => !merged.Contains(path)).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
                if (members.Count < 2)
                    continue;

                var present = members.Where(Exists).ToList();
                string winner;
                if (present.Count == 1)
                    winner = present[0];
                else if (present.Count == 0)
                    winner = members.OrderByDescending(path => lastUsed[path]).First();
                else
                    continue;

                var others = members.Where(path => !string.Equals(path, winner, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var other in others)
                    target[other] = winner;
                former[winner] = former.TryGetValue(winner, out var already) ? [.. already, .. others] : others;
            }
        }

        CollapseChains(target, former);

        // A bare folder name follows its project when only one project of that name is left.
        var bareNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            if (record.Project.Length > 0 && !ProjectLabels.IsFullPath(record.Project))
                bareNames.Add(record.Project);
        }

        foreach (var session in sessions)
        {
            if (session.Project.Length > 0 && !ProjectLabels.IsFullPath(session.Project))
                bareNames.Add(session.Project);
        }

        foreach (var bare in bareNames)
        {
            if (!groups.TryGetValue(bare, out var paths))
                continue;

            var survivors = paths.Select(WinnerOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (survivors.Count == 1)
                target[bare] = survivors[0];
        }

        return target.Count == 0 ? ProjectAliases.None : new ProjectAliases(target, former);
    }

    /// <summary>The two passes can chain: a checkout merged into its repository's winner, which the name
    /// pass then maps on to another folder. Every target is pointed at the end of its chain (a cycle
    /// stops where it closes), and the former paths of a winner that was itself merged away move to the
    /// final winner, so no row stays listed under an intermediate path.</summary>
    internal static void CollapseChains(Dictionary<string, string> target, Dictionary<string, IReadOnlyList<string>> former)
    {
        foreach (var path in target.Keys.ToList())
        {
            var final = target[path];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path, final };
            while (target.TryGetValue(final, out var next) && seen.Add(next))
                final = next;

            if (string.Equals(final, path, StringComparison.OrdinalIgnoreCase))
                target.Remove(path);
            else
                target[path] = final;
        }

        foreach (var middle in former.Keys.Where(target.ContainsKey).ToList())
        {
            var final = target[middle];
            var merged = former.TryGetValue(final, out var already) ? already.ToList() : [];
            foreach (var path in former[middle])
            {
                if (!string.Equals(path, final, StringComparison.OrdinalIgnoreCase) && !merged.Contains(path, StringComparer.OrdinalIgnoreCase))
                    merged.Add(path);
            }

            former[final] = merged;
            former.Remove(middle);
        }
    }

    /// <summary>Merges the full paths that are checkouts of one repository (same normalized origin) into a
    /// single one: a folder that exists beats one that is gone, then the folder named like the repository,
    /// then the most recently used when none exists, else the first by path so the choice (and with it the
    /// project color) does not flip between runs. Returns the merged-away paths.</summary>
    private static HashSet<string> MergeRepositories(
        Dictionary<string, DateTime> lastUsed, Dictionary<string, string> target, Dictionary<string, IReadOnlyList<string>> former,
        Func<string, bool> exists, Dictionary<string, GitRepoInfo?> repos)
    {
        var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byRepo = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in lastUsed.Keys)
        {
            if (repos[path] is not { } repo)
                continue;

            if (!byRepo.TryGetValue(repo.Id, out var members))
                byRepo[repo.Id] = members = [];
            members.Add(path);
            names[repo.Id] = repo.Name;
        }

        foreach (var (id, members) in byRepo)
        {
            if (members.Count < 2)
                continue;

            var name = names[id];
            var anyPresent = members.Any(exists);
            var winner = members
                .OrderByDescending(path => exists(path))
                .ThenByDescending(path => string.Equals(ProjectLabels.Name(path), name, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(path => anyPresent ? DateTime.MinValue : lastUsed[path])
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .First();
            var others = members.Where(path => !string.Equals(path, winner, StringComparison.OrdinalIgnoreCase)).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var other in others)
            {
                target[other] = winner;
                merged.Add(other);
                if (lastUsed[other] > lastUsed[winner])
                    lastUsed[winner] = lastUsed[other];
            }

            former[winner] = others;
        }

        return merged;
    }

    /// <summary>Builds the aliases against the real file system.</summary>
    public static ProjectAliases Build(IReadOnlyList<StatsRecord> records, IReadOnlyList<StatsSessionRecord> sessions) =>
        Build(records, sessions, SafeDirectoryExists);

    private static bool SafeDirectoryExists(string path) => SafeDirectoryExists(path, Directory.Exists);

    /// <summary>The paths come verbatim from session logs and imported indexes, so only a local drive
    /// path is probed: a share spelling counts as gone without a connection to its host.</summary>
    internal static bool SafeDirectoryExists(string path, Func<string, bool> probe)
    {
        if (!GuardedRead.IsLocalDrivePath(path))
            return false;

        try
        {
            return probe(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Touch(Dictionary<string, DateTime> lastUsed, string project, DateTime when)
    {
        var key = StatsAggregator.ProjectKey(project);
        if (!lastUsed.TryGetValue(key, out var known) || when > known)
            lastUsed[key] = when;
    }

    /// <summary>The nearest other indexed project folder that contains <paramref name="path"/>, or null.</summary>
    private static string? EnclosingRoot(Dictionary<string, DateTime> roots, string path)
    {
        var end = path.LastIndexOfAny(Separators);
        while (end > 0)
        {
            var parent = path[..end];
            if (roots.ContainsKey(parent))
                return parent;
            end = parent.LastIndexOfAny(Separators);
        }

        return null;
    }

    private static readonly char[] Separators = ['\\', '/'];

    /// <summary>Compares a folder name and its enclosing root, both ignoring case.</summary>
    private sealed class PlaceComparer : IEqualityComparer<(string Name, string Root)>
    {
        public static readonly PlaceComparer Instance = new();

        public bool Equals((string Name, string Root) x, (string Name, string Root) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name) && StringComparer.OrdinalIgnoreCase.Equals(x.Root, y.Root);

        public int GetHashCode((string Name, string Root) place) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(place.Name), StringComparer.OrdinalIgnoreCase.GetHashCode(place.Root));
    }

}
