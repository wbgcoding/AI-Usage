using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using AiUsage.Views.Controls;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// Measures the real, laid-out <see cref="ProviderTile"/>: where its text and bars sit relative to
/// each other and how tall a Full tile comes out. Same harness as <see cref="TileChartBoundsTests"/>:
/// one STA thread this test owns, a bootstrapped Application, a theme applied from the production
/// assembly.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class TileLayoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private const double TileWidth = 340;

    [Fact]
    public void NameTextLinesUpWithTheBarEdge()
    {
        var (nameLeft, barLeft) = RunOnSta(() => WithTile(Full, (host, tile) =>
        {
            var name = FindAll<TextBlock>(tile).First(t => t.Inlines.OfType<System.Windows.Documents.Run>().Any(r => r.Text == "Probe"));
            var bar = FindAll<ProgressBar>(tile).First();
            return (
                name.TransformToAncestor(host).Transform(new Point(0, 0)).X,
                bar.TransformToAncestor(host).Transform(new Point(0, 0)).X);
        }));

        Assert.True(Math.Abs(nameLeft - barLeft) <= 0.5, $"name starts at {nameLeft}, bar starts at {barLeft}");
    }

    // Measured before the fix: "noch 163,00 $" sat 0.25 px below "Gratis-Guthaben" and the countdown
    // 0.5 px below the percent, because the smaller texts were bottom aligned.
    [Fact]
    public void SmallerRowTextsSitOnTheBaselineOfTheTextBesideThem()
    {
        var rows = RunOnSta(() => WithTile(WithGrant, (host, tile) =>
            FindAll<UsageBar>(tile).Select(bar =>
            {
                double BaselineOf(TextBlock text) =>
                    text.TransformToAncestor(host).Transform(new Point(0, 0)).Y + text.FontFamily.Baseline * text.FontSize;
                var shown = FindAll<TextBlock>(bar).Where(t => t.ActualHeight > 0 && t.ActualWidth > 0 && !string.IsNullOrEmpty(t.Text)).ToList();
                var label = shown.First();
                var left = shown.Skip(1).TakeWhile(t => !t.Text.Contains('%', StringComparison.Ordinal)).ToList();
                var percent = shown.First(t => t.Text.Contains('%', StringComparison.Ordinal));
                var afterPercent = shown.SkipWhile(t => t != percent).Skip(1).TakeWhile(t => !t.Text.Contains('%', StringComparison.Ordinal)).ToList();
                return (Label: label.Text,
                    Left: left.Select(t => BaselineOf(t) - BaselineOf(label)).ToList(),
                    Right: afterPercent.Select(t => BaselineOf(t) - BaselineOf(percent)).ToList());
            }).ToList()));

        Assert.Contains(rows, row => row.Left.Count > 0);
        Assert.Contains(rows, row => row.Right.Count > 0);
        foreach (var row in rows)
        {
            Assert.All(row.Left, offset => Assert.True(Math.Abs(offset) < 0.01, $"{row.Label}: left text off its label's baseline by {offset:0.00} px"));
            Assert.All(row.Right, offset => Assert.True(Math.Abs(offset) < 0.01, $"{row.Label}: detail off the percent's baseline by {offset:0.00} px"));
        }
    }

    private static ProviderTileViewModel WithGrant()
    {
        var viewModel = new ProviderTileViewModel("claude", "Claude");
        viewModel.Apply(new ProviderSnapshot(
            ProviderId: "claude",
            Windows:
            [
                new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300),
                new UsageWindow("Window_Weekly", WindowKind.Weekly, 63, Now.AddDays(3), 10080),
            ],
            PlanType: null,
            SourceKind: SourceKind.LocalFile,
            FetchedAt: Now,
            DataTimestamp: Now,
            Status: ProviderStatus.Ok,
            Error: null,
            Diagnostics: []) { ApiCredit = new ClaudeApiCredit(18.40m, "USD", new ClaudeCreditGrant(200m, 163m, Now.AddDays(12))) }, Now);
        viewModel.Density = TileDensity.Full;
        return viewModel;
    }

    // A Full tile with two bar rows and the history chart measured 209.83 px before the tile padding
    // dropped from 12 to 8 and the row and body gaps tightened. The denser layout has to save at least
    // 12 px of that (about 6 percent).
    private const double HeightBeforeTighterSpacing = 209.83;

    [Fact]
    public void AFullTileWithTwoRowsAndAChartIsAtLeastTwelvePixelsShorterThanBefore()
    {
        var (height, hasChart) = RunOnSta(() => WithTile(Full, (host, tile) =>
            (host.DesiredSize.Height, FindAll<HistoryChart>(tile).Any(chart => chart.ActualHeight > 0))));

        Assert.True(hasChart, "the measured tile must show its history chart");
        Assert.True(height <= HeightBeforeTighterSpacing - 12, $"tile is {height} px tall, was {HeightBeforeTighterSpacing} px");
    }

    private static ProviderTileViewModel Limit(double usedPercent)
    {
        var viewModel = new ProviderTileViewModel("probe", "Probe");
        viewModel.Apply(new ProviderSnapshot(
            ProviderId: "probe",
            Windows: [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, usedPercent, Now.AddHours(2), 300)],
            PlanType: null,
            SourceKind: SourceKind.LocalFile,
            FetchedAt: Now,
            DataTimestamp: Now,
            Status: ProviderStatus.Ok,
            Error: null,
            Diagnostics: []), Now);
        viewModel.Density = TileDensity.Full;
        return viewModel;
    }

    [Fact]
    public void ATileAtItsLimitKeepsTheQuietFrame()
    {
        var (brush, thickness, quiet) = RunOnSta(() => WithTile(() => Limit(100), (host, tile) =>
        {
            var root = (Border)tile.FindName("TileRoot");
            return (root.BorderBrush, root.BorderThickness, (Brush)Application.Current!.Resources["Border"]);
        }));

        Assert.Equal(1, thickness.Left);
        Assert.Equal(((SolidColorBrush)quiet).Color, ((SolidColorBrush)brush).Color);
    }

    private static ProviderTileViewModel Full()
    {
        var viewModel = new ProviderTileViewModel("probe", "Probe");
        viewModel.Apply(new ProviderSnapshot(
            ProviderId: "probe",
            Windows:
            [
                new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300),
                new UsageWindow("Window_Weekly", WindowKind.Weekly, 63, Now.AddDays(3), 10080),
            ],
            PlanType: null,
            SourceKind: SourceKind.LocalFile,
            FetchedAt: Now,
            DataTimestamp: Now,
            Status: ProviderStatus.Ok,
            Error: null,
            Diagnostics: []), Now);
        viewModel.Density = TileDensity.Full;

        var range = SettingsRanges.ChartRangeToTimeSpan("Day");
        var points = new List<HistoryPoint>();
        for (var at = Now - range + TimeSpan.FromMinutes(3); at <= Now; at += TimeSpan.FromMinutes(5))
        {
            var phase = (at - (Now - range)).TotalHours % 9 / 9.0;
            points.Add(new HistoryPoint(1, at, WindowKind.FiveHour, 20 + phase * 60, null));
            points.Add(new HistoryPoint(1, at, WindowKind.Weekly, 10 + phase * 70, null));
        }
        var decision = MainViewModel.DecideChartRange(Now, range, points.Min(p => p.Timestamp));
        viewModel.UpdateHistory(points, [], decision.RangeStart, Now);
        return viewModel;
    }

    [Fact]
    public void Five_tiles_side_by_side_on_a_1280_px_screen_wrap_four_and_one_and_nothing_is_clipped()
    {
        const double workArea = 1280;
        var windowWidth = WindowPlacementService.ResolveContentWidth(5, horizontal: true, workAreaWidth: workArea);
        var columns = WindowPlacementService.ResolveTileColumns(5, Math.Min(windowWidth, workArea - WindowPlacementService.EdgeMargin));
        // The list's own share of the window: the same chrome and shadow the width was resolved with.
        var listWidth = windowWidth - WindowPlacementService.ChromeWidth - 2 * WindowPlacementService.ShadowMargin + WindowPlacementService.TileGap;

        var placed = RunOnSta(() => WithApp(() =>
        {
            // The side-by-side panel of the main window, each tile with its trailing gap.
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = columns };
            var tiles = new[] { ("claude", "Claude"), ("codex", "Codex"), ("cursor", "Cursor"), ("gemini", "Gemini"), ("copilot", "Copilot") }
                .Select(provider => new ProviderTile { DataContext = JustRead(provider.Item1, provider.Item2), Margin = new Thickness(0, 0, WindowPlacementService.TileGap, 0) })
                .ToList();
            foreach (var tile in tiles)
                grid.Children.Add(tile);
            grid.Measure(new Size(listWidth, double.PositiveInfinity));
            grid.Arrange(new Rect(0, 0, listWidth, grid.DesiredSize.Height));
            grid.UpdateLayout();
            return tiles.Select(tile => (
                Origin: tile.TransformToAncestor(grid).Transform(new Point(0, 0)),
                tile.ActualWidth,
                // Anything laid out narrower than it asked for (its desired size holds its margin) is cut off.
                Clipped: string.Join(" | ", FindAll<FrameworkElement>(tile)
                    .Where(element => element.Visibility == Visibility.Visible
                        && element.DesiredSize.Width > element.ActualWidth + element.Margin.Left + element.Margin.Right + 0.5)
                    .Select(element => $"{element.GetType().Name} '{(element as TextBlock)?.Text}' {element.DesiredSize.Width:0.#}>{element.ActualWidth:0.#}")))).ToList();
        }));

        Assert.True(windowWidth <= workArea - WindowPlacementService.EdgeMargin, $"window {windowWidth} px wide");
        Assert.Equal(4, columns);
        Assert.All(placed.Take(4), tile => Assert.Equal(0, tile.Origin.Y));
        Assert.Equal(4, placed.Take(4).Select(tile => tile.Origin.X).Distinct().Count());
        Assert.Equal(0, placed[4].Origin.X);
        Assert.True(placed[4].Origin.Y > 0, "the fifth tile starts a second line");
        Assert.All(placed, tile => Assert.True(tile.ActualWidth >= WindowPlacementService.MinTileWidth, $"tile {tile.ActualWidth} px wide"));
        Assert.All(placed, tile => Assert.Equal("", tile.Clipped));
    }

    // A tile as the window shows it right after a read: its age line is short ("just now"), unlike
    // the fixed test clock's, which ages with every run.
    private static ProviderTileViewModel JustRead(string providerId, string displayName)
    {
        var now = DateTimeOffset.Now;
        var viewModel = new ProviderTileViewModel(providerId, displayName);
        viewModel.Apply(new ProviderSnapshot(
            ProviderId: providerId,
            Windows:
            [
                new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, now.AddHours(2), 300),
                new UsageWindow("Window_Weekly", WindowKind.Weekly, 63, now.AddDays(3), 10080),
            ],
            PlanType: "Pro",
            SourceKind: SourceKind.LocalFile,
            FetchedAt: now,
            DataTimestamp: now,
            Status: ProviderStatus.Ok,
            Error: null,
            Diagnostics: []), now);
        viewModel.Density = TileDensity.Full;
        return viewModel;
    }

    private static T WithApp<T>(Func<T> work)
    {
        typeof(Application).GetField("_appCreatedInThisAppDomain", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, false);
        var app = new AiUsage.App();
        app.InitializeComponent();
        try
        {
            ThemeService.Apply(AppTheme.Dark, Application.Current!.Resources.MergedDictionaries, LoadFromProductionAssembly, () => false);
            return work();
        }
        finally
        {
            Application.Current?.Shutdown();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
            typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
        }
    }

    private static T WithTile<T>(Func<ProviderTileViewModel> build, Func<Border, ProviderTile, T> measure) => WithApp(() =>
    {
        var tile = new ProviderTile { DataContext = build(), Width = TileWidth };
        var host = new Border { Background = (Brush)Application.Current!.Resources["Bg.Surface"], Child = tile };
        host.Measure(new Size(TileWidth, 2000));
        host.Arrange(new Rect(0, 0, TileWidth, host.DesiredSize.Height));
        host.UpdateLayout();
        return measure(host, tile);
    });

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
            yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            foreach (var found in FindAll<T>(VisualTreeHelper.GetChild(root, i)))
                yield return found;
        }
    }

    private static T RunOnSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        })
        { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("tile layout measure did not finish");
        if (failure is not null)
            throw new InvalidOperationException("tile layout measure failed", failure);
        return result!;
    }

    private static ResourceDictionary LoadFromProductionAssembly(Uri relativeUri) =>
        new() { Source = new Uri("pack://application:,,,/AI-Usage;component/" + relativeUri.OriginalString, UriKind.Absolute) };
}
