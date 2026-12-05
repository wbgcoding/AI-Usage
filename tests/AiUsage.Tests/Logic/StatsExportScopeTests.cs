using AiUsage.Models;
using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>The range and providers of the statistics export: the export dialog's own choice reaches the
/// file, starts from what the window has set, and never changes the window's filters.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class StatsExportScopeTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);

    private sealed class Probe
    {
        public string Directory { get; } = TestPaths.CreateDisposableDirectory("stats-export-scope").Path;

        public string? Save(string name) => Path.Combine(Directory, name);
    }

    /// <summary>Claude 100 tokens today and 50 ten days ago, Codex 7 today and 3 forty days ago.</summary>
    private static StatsViewModel Create(
        Probe probe, StatsExportChoice? choice, Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<HistoryPoint>>? history = null)
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-export-scope-store");
        var store = new StatsStore(dataDir);
        store.AddDelta([
            new StatsRecord("claude", Today, "claude-sonnet-4-5", "projA", 100, 0, 0, 0),
            new StatsRecord("claude", Today.AddDays(-10), "claude-sonnet-4-5", "projA", 50, 0, 0, 0),
            new StatsRecord("codex", Today, "gpt-5", "projB", 7, 0, 0, 0),
            new StatsRecord("codex", Today.AddDays(-40), "gpt-5", "projB", 3, 0, 0, 0),
        ]);
        var viewModel = new StatsViewModel(store, probe.Save, _ => { }) { AskForExportChoice = _ => choice };
        if (history is not null)
            viewModel.LoadHistory = history;
        viewModel.Recompute();
        return viewModel;
    }

    /// <summary>A weekly quota reading 20 days ago for Claude and one 2 days ago for Codex: the first lies
    /// outside the week range, inside the month range.</summary>
    private static IReadOnlyList<HistoryPoint> QuotaReadings(string provider, DateTimeOffset from, DateTimeOffset to)
    {
        var at = DateTimeOffset.Now.AddDays(provider == "claude" ? -20 : -2);
        return provider is "claude" or "codex" && at >= from && at < to
            ? [new HistoryPoint(1, at, WindowKind.Weekly, 50, at.AddDays(2))]
            : [];
    }

    private static List<string> LimitProviders(Probe probe) =>
        Written(probe).Where(cells => cells[0] == "limits").Select(cells => cells[4]).Distinct().ToList();

    private static List<List<string>> Written(Probe probe) =>
        StatsExportTests.Parse(File.ReadAllText(Directory.GetFiles(probe.Directory).Single())).Skip(1).ToList();

    private static string TotalOf(IEnumerable<List<string>> rows) => rows.Single(cells => cells[0] == "total")[13];

    private static StatsExportChoice Choice(StatsExportScope scope) =>
        new(StatsExportFormat.Csv, StatsExportParts.All, scope);

    [Fact]
    public void Without_a_scope_the_file_follows_the_window_range()
    {
        var probe = new Probe();
        Create(probe, StatsExportChoice.Default).ExportCommand.Execute(null);

        Assert.Equal("107", TotalOf(Written(probe)));
    }

    [Theory]
    [InlineData("Week", "107")]
    [InlineData("Month", "157")]
    [InlineData("All", "160")]
    public void A_range_of_the_dialog_decides_which_days_are_written(string range, string total)
    {
        var probe = new Probe();
        Create(probe, Choice(new StatsExportScope(range, Today, Today, []))).ExportCommand.Execute(null);

        Assert.Equal(total, TotalOf(Written(probe)));
    }

    [Fact]
    public void A_custom_range_of_the_dialog_writes_exactly_its_days()
    {
        var probe = new Probe();
        var scope = new StatsExportScope(StatsViewModel.CustomRange, Today.AddDays(-12), Today.AddDays(-8), []);
        Create(probe, Choice(scope)).ExportCommand.Execute(null);

        var rows = Written(probe);
        Assert.Equal("50", TotalOf(rows));
        Assert.Equal([Today.AddDays(-10).ToString("yyyy-MM-dd")], rows.Where(cells => cells[0] == "rows").Select(cells => cells[2]));
    }

    [Fact]
    public void A_provider_subset_of_the_dialog_narrows_every_part_to_it()
    {
        var probe = new Probe();
        Create(probe, Choice(new StatsExportScope("All", Today, Today, ["codex"]))).ExportCommand.Execute(null);

        var rows = Written(probe);
        Assert.Equal("10", TotalOf(rows));
        Assert.Equal(["codex"], rows.Where(cells => cells[0] is "rows" or "by_provider").Select(cells => cells[4]).Distinct());
    }

    [Fact]
    public void A_wider_range_of_the_dialog_widens_the_limit_rows()
    {
        var week = new Probe();
        Create(week, Choice(new StatsExportScope("Week", Today, Today, [])), QuotaReadings).ExportCommand.Execute(null);
        var month = new Probe();
        Create(month, Choice(new StatsExportScope("Month", Today, Today, [])), QuotaReadings).ExportCommand.Execute(null);

        Assert.Equal(["codex"], LimitProviders(week));
        Assert.Equal(["claude", "codex"], LimitProviders(month).Order());
    }

    [Fact]
    public void The_limit_rows_follow_the_providers_of_the_dialog()
    {
        var probe = new Probe();
        Create(probe, Choice(new StatsExportScope("Month", Today, Today, ["claude"])), QuotaReadings).ExportCommand.Execute(null);

        Assert.Equal(["claude"], LimitProviders(probe));
    }

    [Fact]
    public async Task The_dialog_may_widen_the_providers_the_window_narrowed()
    {
        var probe = new Probe();
        var viewModel = Create(probe, Choice(new StatsExportScope("Week", Today, Today, [])));
        viewModel.SetProviderCommand.Execute("codex");
        await viewModel.LastRebuild;

        viewModel.ExportCommand.Execute(null);

        Assert.Equal("107", TotalOf(Written(probe)));
    }

    [Fact]
    public async Task The_window_filters_stay_as_they_were_after_an_export_with_another_scope()
    {
        var probe = new Probe();
        var viewModel = Create(probe, Choice(new StatsExportScope("All", Today, Today, ["claude"])));
        viewModel.SetProviderCommand.Execute("codex");
        await viewModel.LastRebuild;
        var before = (viewModel.SelectedRange, viewModel.SelectedProvider, viewModel.TotalFigureText, viewModel.SelectedRangeChoice?.Value);

        viewModel.ExportCommand.Execute(null);
        await viewModel.LastRebuild;

        Assert.Equal("150", TotalOf(Written(probe)));
        Assert.Equal(before, (viewModel.SelectedRange, viewModel.SelectedProvider, viewModel.TotalFigureText, viewModel.SelectedRangeChoice?.Value));
        Assert.Equal(["codex"], viewModel.SelectedProviders);
        Assert.Equal("Week", viewModel.SelectedRange);
    }

    [Fact]
    public async Task The_dialog_starts_from_the_range_and_providers_of_the_window()
    {
        StatsExportScope? offered = null;
        var probe = new Probe();
        var viewModel = Create(probe, null);
        viewModel.AskForExportChoice = scope =>
        {
            offered = scope;
            return null;
        };
        viewModel.SetProviderCommand.Execute("codex");
        await viewModel.LastRebuild;
        viewModel.SetRangeCommand.Execute("Month");
        await viewModel.LastRebuild;

        viewModel.ExportCommand.Execute(null);

        Assert.NotNull(offered);
        Assert.Equal("Month", offered.Range);
        Assert.Equal(["codex"], offered.Providers);
    }

    [Fact]
    public async Task A_custom_window_range_is_offered_with_its_two_days()
    {
        StatsExportScope? offered = null;
        var probe = new Probe();
        var viewModel = Create(probe, null);
        viewModel.AskForExportChoice = scope =>
        {
            offered = scope;
            return null;
        };
        await viewModel.SetCustomRange(Today.AddDays(-12), Today.AddDays(-8));
        await viewModel.LastRebuild;

        viewModel.ExportCommand.Execute(null);

        Assert.Equal(new StatsExportScope(StatsViewModel.CustomRange, Today.AddDays(-12), Today.AddDays(-8), []).Range, offered!.Range);
        Assert.Equal((Today.AddDays(-12), Today.AddDays(-8)), (offered.CustomFrom, offered.CustomTo));
    }

    [Fact]
    public void The_dialog_model_starts_from_the_scope_it_is_given()
    {
        var model = new StatsExportChoiceModel(Choice(new StatsExportScope("LastMonth", Today.AddDays(-5), Today, ["codex"])));

        Assert.Equal("LastMonth", model.SelectedRangeChoice?.Value);
        Assert.False(model.IsCustomRange);
        Assert.Equal(["codex"], model.ProviderOptions.Where(option => option.IsChecked).Select(option => option.Value));
        Assert.True(model.CanExport);
    }

    [Fact]
    public void Every_provider_lit_hands_back_the_empty_list_for_all()
    {
        var model = new StatsExportChoiceModel(Choice(new StatsExportScope("Week", Today, Today, ["codex"])));
        model.SelectAllProvidersCommand.Execute(null);

        Assert.True(model.AllProvidersChecked);
        Assert.Empty(model.ToScope().Providers);
    }

    [Fact]
    public void The_export_stays_disabled_while_no_provider_is_lit()
    {
        var model = new StatsExportChoiceModel(Choice(new StatsExportScope("Week", Today, Today, ["codex"])));
        model.ToggleProviderCommand.Execute("codex");

        Assert.False(model.CanExport);

        model.ToggleProviderCommand.Execute("claude");
        Assert.True(model.CanExport);
        Assert.Equal(["claude"], model.ToScope().Providers);
    }

    [Fact]
    public void A_custom_range_needs_both_days_and_hands_them_back_in_order()
    {
        var model = new StatsExportChoiceModel(Choice(new StatsExportScope(StatsViewModel.CustomRange, Today.AddDays(-9), Today, [])));
        Assert.True(model.IsCustomRange);
        Assert.True(model.CanExport);

        model.CustomToDate = null;
        Assert.False(model.CanExport);

        model.CustomFromDate = Today.ToDateTime(TimeOnly.MinValue);
        model.CustomToDate = Today.AddDays(-3).ToDateTime(TimeOnly.MinValue);
        var scope = model.ToScope();
        Assert.Equal((Today.AddDays(-3), Today), (scope.CustomFrom, scope.CustomTo));
    }

    [Fact]
    public void The_dialog_picks_the_ranges_of_the_window_in_the_same_order()
    {
        var model = new StatsExportChoiceModel(StatsExportChoice.Default);

        Assert.Equal(
            ["Week", "Month", "ThisMonth", "LastMonth", "Year", "All", StatsViewModel.CustomRange],
            model.RangeChoices.Select(choice => choice.Value));
    }

    [Fact]
    public void An_unknown_range_falls_back_to_the_default_range()
    {
        var model = new StatsExportChoiceModel(Choice(new StatsExportScope("Decade", Today, Today, [])));

        Assert.Equal("Week", model.SelectedRangeChoice?.Value);
    }
}
