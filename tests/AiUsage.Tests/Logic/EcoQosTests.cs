using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>The index threads run in efficiency mode: the state struct has the size Windows expects,
/// the call never throws, and both thread bodies make it first.</summary>
[Trait("Layer", "Logic")]
public class EcoQosTests
{
    private static string IndexerSource() =>
        File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Stats", "StatsIndexerService.cs"));

    [Fact]
    public void State_struct_is_twelve_bytes()
    {
        Assert.Equal(12, EcoQos.StateSize);
    }

    [Fact]
    public void Entering_efficiency_mode_on_a_worker_thread_does_not_throw()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { EcoQos.EnterForCurrentThread(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(failure);
    }

    [Fact]
    public void Folder_import_thread_enters_efficiency_mode_first()
    {
        var source = IndexerSource();
        var body = source.IndexOf("var thread = new Thread(() =>", StringComparison.Ordinal);
        Assert.True(body >= 0);
        var opening = source.IndexOf('{', body);
        Assert.StartsWith("EcoQos.EnterForCurrentThread();", source[(opening + 1)..].TrimStart());
    }

    [Fact]
    public void Indexer_thread_enters_efficiency_mode_first()
    {
        var source = IndexerSource();
        var method = source.IndexOf("private void RunSafely(CancellationToken token)", StringComparison.Ordinal);
        Assert.True(method >= 0);
        var opening = source.IndexOf('{', method);
        Assert.StartsWith("EcoQos.EnterForCurrentThread();", source[(opening + 1)..].TrimStart());
        Assert.Contains("new Thread(() => RunSafely(token))", source);
    }
}
