namespace AiUsage.Stats;

/// <summary>
/// Cleans the two user-made project maps of the settings: the names projects are shown under and the
/// projects counted into another one. Both are display only and keyed by <see cref="StatsAggregator.ProjectKey"/>;
/// an entry that cannot work (empty, too long, merged into itself or into a loop) is dropped, never repaired.
/// </summary>
public static class ProjectMaps
{
    /// <summary>The longest shown name.</summary>
    public const int MaxNameLength = 80;

    /// <summary>The most entries kept per map.</summary>
    public const int MaxEntries = 500;

    private const int MaxPathLength = 1024;

    /// <summary>The names map without empty, overlong or null entries; names are trimmed.</summary>
    public static Dictionary<string, string> Names(IEnumerable<KeyValuePair<string, string>>? input)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (input is null)
            return names;

        foreach (var (rawKey, rawName) in input)
        {
            var key = rawKey?.Trim() ?? "";
            var name = rawName?.Trim() ?? "";
            if (key.Length == 0 || key.Length > MaxPathLength || name.Length == 0 || name.Length > MaxNameLength)
                continue;

            names[key] = name;
            if (names.Count >= MaxEntries)
                break;
        }

        return names;
    }

    /// <summary>The merges map without empty, overlong, self-referencing or looping entries, every chain
    /// (a into b, b into c) resolved to its final target.</summary>
    public static Dictionary<string, string> Merges(IEnumerable<KeyValuePair<string, string>>? input)
    {
        var direct = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (input is null)
            return direct;

        foreach (var (rawKey, rawTarget) in input)
        {
            var key = StatsAggregator.ProjectKey((rawKey ?? "").Trim());
            var target = StatsAggregator.ProjectKey((rawTarget ?? "").Trim());
            if (key.Length == 0 || target.Length == 0 || key.Length > MaxPathLength || target.Length > MaxPathLength
                || string.Equals(key, target, StringComparison.OrdinalIgnoreCase))
                continue;

            direct[key] = target;
            if (direct.Count >= MaxEntries)
                break;
        }

        var merges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in direct.Keys)
        {
            var final = direct[key];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { key };
            var looped = false;
            while (true)
            {
                if (!seen.Add(final))
                {
                    looped = true;
                    break;
                }

                if (!direct.TryGetValue(final, out var next))
                    break;
                final = next;
            }

            if (!looped)
                merges[key] = final;
        }

        return merges;
    }
}
