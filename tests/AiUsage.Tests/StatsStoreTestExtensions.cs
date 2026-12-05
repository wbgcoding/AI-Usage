using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>Read helpers only tests need; the indexer asks the store through the Try* methods.</summary>
internal static class StatsStoreTestExtensions
{
    public static StatsSourceFileState? GetSourceFile(this StatsStore store, string path) =>
        store.TryGetSourceFile(path, out var state) ? state : null;

    /// <summary>Empty when the index cannot be read.</summary>
    public static Dictionary<string, StatsSourceFileState> LoadSourceFiles(this StatsStore store)
    {
        store.TryLoadSourceFiles(out var states);
        return states;
    }
}
