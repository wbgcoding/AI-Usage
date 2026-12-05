using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>Waiting for the background walk of a <see cref="StatsIndexerService"/>.</summary>
internal static class StatsIndexerServiceTestExtensions
{
    /// <summary>A ceiling, not a wait: it returns as soon as the walk is done. The walk thread runs below
    /// normal priority, so on a loaded machine it can take several seconds to get its turn.</summary>
    public static void WaitIdle(this StatsIndexerService service) =>
        Assert.True(SpinWait.SpinUntil(() => !service.IsRunning, TimeSpan.FromSeconds(30)));

    /// <summary>Starts a walk and returns once it is over. The run slot is taken before
    /// <see cref="StatsIndexerService.StartInBackground"/> returns, so it is free again exactly when the
    /// walk has finished.</summary>
    public static void RunWalk(this StatsIndexerService service)
    {
        service.StartInBackground();
        service.WaitIdle();
    }
}
