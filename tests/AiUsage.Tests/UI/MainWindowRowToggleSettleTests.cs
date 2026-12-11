using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// Showing or hiding a row rebuilds the tile's rows, and the synchronous height fit measures them
/// before their bindings are live. Without a follow-up at data-bind priority (ahead of the render pass)
/// one frame is drawn with the stale height and a scroll bar narrowing the content. The window is
/// created on a real desktop only, so this pins the wiring; the frame sequence itself was checked on
/// the VM with a rig that logs every size change and rendered frame while the toggles flip.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class MainWindowRowToggleSettleTests
{
    private static readonly string Source = SourceScan.Read("src", "AiUsage", "Views", "MainWindow.xaml.cs");

    [Fact]
    public void The_settle_passes_run_at_data_bind_priority_before_the_first_frame()
    {
        var queue = SourceScan.Member(Source, "private void QueueSettlePasses()");
        var run = SourceScan.Member(Source, "private void RunSettlePass()");

        Assert.Contains("DispatcherPriority.DataBind", queue);
        Assert.Contains("DispatcherPriority.DataBind", run);
        Assert.Contains("UpdateDensity();", run);
        Assert.DoesNotContain("DispatcherPriority.Loaded", queue + run);
        Assert.DoesNotContain("DispatcherPriority.Background", queue + run);
    }

    [Fact]
    public void The_tile_layout_change_fits_the_window_synchronously_and_again_before_drawing()
    {
        var handler = Source[Source.IndexOf("ViewModel.TileLayoutChanged +=", StringComparison.Ordinal)..];
        handler = handler[..handler.IndexOf("};", StringComparison.Ordinal)];

        var sync = handler.IndexOf("UpdateDensity();", StringComparison.Ordinal);
        var settle = handler.IndexOf("QueueSettlePasses();", StringComparison.Ordinal);
        Assert.True(sync >= 0 && settle > sync, "TileLayoutChanged must fit, then queue the settle passes");
    }

    [Theory]
    [InlineData("private void ViewModel_Tiles_CollectionChanged(")]
    [InlineData("private void DayGridTile_PropertyChanged(")]
    public void Every_handler_that_refits_for_a_row_change_also_queues_the_settle_passes(string signature)
    {
        var body = SourceScan.Member(Source, signature);

        Assert.Contains("UpdateDensity();", body);
        Assert.Contains("QueueSettlePasses();", body);
    }

    [Fact]
    public void A_layout_or_density_change_of_the_view_model_queues_the_settle_passes()
    {
        var body = SourceScan.Member(Source, "private void ViewModel_PropertyChanged(");
        var at = body.IndexOf("nameof(MainViewModel.DensityMode))", StringComparison.Ordinal);

        Assert.True(at >= 0, "the Layout/HiddenCount/DensityMode branch moved");
        Assert.Contains("QueueSettlePasses();", body[at..][..200]);
    }
}
