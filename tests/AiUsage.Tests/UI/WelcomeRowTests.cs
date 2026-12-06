using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using AiUsage.Views;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class WelcomeRowTests
{
    private static ProviderTileViewModel TileWith(string id, ProviderStatus status)
    {
        var now = DateTimeOffset.UtcNow;
        var tile = new ProviderTileViewModel(id, id) { SupportsInAppSignIn = true };
        tile.Apply(new ProviderSnapshot(id, [], null, SourceKind.None, now, null, status, null), now);
        return tile;
    }

    [Theory]
    [InlineData(ProviderStatus.Ok, true)]
    [InlineData(ProviderStatus.Stale, true)]
    [InlineData(ProviderStatus.NotSignedIn, false)]
    [InlineData(ProviderStatus.NoLocalData, false)]
    public void A_provider_that_already_reads_is_marked_found_and_offers_no_sign_in(ProviderStatus status, bool found)
    {
        var row = new WelcomeRow(TileWith("claude", status));

        Assert.Equal(found, row.IsFound);
        if (found)
            Assert.False(row.ShowSignIn);
    }

    [Fact]
    public void The_row_flips_to_found_when_the_tile_gets_numbers()
    {
        var tile = TileWith("claude", ProviderStatus.NotSignedIn);
        var row = new WelcomeRow(tile);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        var now = DateTimeOffset.UtcNow;
        tile.Apply(new ProviderSnapshot("claude", [], null, SourceKind.None, now, null, ProviderStatus.Ok, null), now);

        Assert.True(row.IsFound);
        Assert.Contains(nameof(WelcomeRow.IsFound), raised);
    }

    [Fact]
    public void A_disposed_row_no_longer_follows_its_tile()
    {
        var tile = TileWith("claude", ProviderStatus.NotSignedIn);
        var row = new WelcomeRow(tile);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.Dispose();
        var now = DateTimeOffset.UtcNow;
        tile.Apply(new ProviderSnapshot("claude", [], null, SourceKind.None, now, null, ProviderStatus.Ok, null), now);

        Assert.Empty(raised);
    }

    [Fact]
    public void Closing_the_welcome_window_disposes_every_row()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "WelcomeWindow.xaml.cs"));

        Assert.Contains("Closed += (_, _) => rows.ForEach(row => row.Dispose());", source);
    }

    [Fact]
    public void A_reopened_welcome_window_builds_the_same_rows_and_the_main_window_leaves_the_shown_flag_alone()
    {
        var tiles = new[] { TileWith("claude", ProviderStatus.Ok), TileWith("codex", ProviderStatus.NotSignedIn) };

        var counts = StaTestRunner.Run(() =>
        {
            var first = new WelcomeWindow(tiles);
            var second = new WelcomeWindow(tiles);
            var result = (Count(first), Count(second));
            first.Close();
            second.Close();
            return result;
        });

        Assert.Equal((2, 2), counts);
        var source = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "MainWindow.xaml.cs"));
        var start = source.IndexOf("private void ShowWelcome()", StringComparison.Ordinal);
        Assert.True(start > 0);
        Assert.DoesNotContain("WelcomeShown", source.Substring(start, source.IndexOf("private void EmptyStateSettings_Click", start, StringComparison.Ordinal) - start));

        static int Count(WelcomeWindow window) =>
            ((System.Collections.ICollection)((System.Windows.Controls.ItemsControl)window.FindName("ProviderList")).ItemsSource).Count;
    }

    [Fact]
    public void A_copilot_row_without_numbers_shows_no_empty_button()
    {
        var now = DateTimeOffset.UtcNow;
        var tile = new ProviderTileViewModel("copilot", "Copilot");
        tile.Apply(new ProviderSnapshot("copilot", [], null, SourceKind.None, now, null, ProviderStatus.NoLocalData, null), now);
        var row = new WelcomeRow(tile);

        Assert.True(tile.ShowSignIn);
        Assert.False(tile.HasAction);
        Assert.False(row.ShowSignIn);
    }

    [Fact]
    public void Only_copilot_carries_a_hint()
    {
        var loc = LocalizationService.Instance;

        Assert.Null(WelcomeRow.HintFor("gemini"));
        Assert.Equal(loc["Welcome.CopilotHint"], WelcomeRow.HintFor("copilot"));
        Assert.Null(WelcomeRow.HintFor("claude"));
        Assert.Null(WelcomeRow.HintFor("codex"));
        Assert.Null(WelcomeRow.HintFor("cursor"));
        Assert.False(new WelcomeRow(TileWith("gemini", ProviderStatus.NotSignedIn)).HasHint);
        Assert.True(new WelcomeRow(TileWith("copilot", ProviderStatus.NotSignedIn)).HasHint);
    }
}
