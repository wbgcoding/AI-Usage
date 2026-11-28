using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>The statistics window's export button: the export dialog's answer decides whether a file is
/// asked for, its extension and its sections; the file follows the provider, model and project filters
/// set in the window.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class StatsViewModelExportTests
{
    private sealed class Probe
    {
        public List<string> AskedNames { get; } = [];
        public string Directory { get; } = TestPaths.CreateDisposableDirectory("stats-export").Path;

        public string? Save(string name)
        {
            AskedNames.Add(name);
            return Path.Combine(Directory, name);
        }
    }

    private static StatsViewModel Create(Probe probe, StatsExportChoice? choice)
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-export-store");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "claude-sonnet-4-5", "projA", 100, 0, 0, 0),
            new StatsRecord("codex", today, "gpt-5", "projB", 7, 0, 0, 0),
        ]);
        var viewModel = new StatsViewModel(store, probe.Save, _ => { }) { AskForExportChoice = () => choice };
        viewModel.Recompute();
        return viewModel;
    }

    private static List<List<string>> WrittenRows(Probe probe) =>
        StatsExportTests.Parse(File.ReadAllText(Directory.GetFiles(probe.Directory).Single())).Skip(1).ToList();

    [Fact]
    public void Cancelling_the_export_dialog_asks_for_no_file()
    {
        var probe = new Probe();
        Create(probe, choice: null).ExportCommand.Execute(null);

        Assert.Empty(probe.AskedNames);
        Assert.Empty(Directory.GetFiles(probe.Directory));
    }

    [Fact]
    public void A_choice_without_any_part_asks_for_no_file()
    {
        var probe = new Probe();
        Create(probe, new StatsExportChoice(StatsExportFormat.Csv, StatsExportParts.None)).ExportCommand.Execute(null);

        Assert.Empty(probe.AskedNames);
    }

    [Theory]
    [InlineData(StatsExportFormat.Csv, ".csv")]
    [InlineData(StatsExportFormat.Json, ".json")]
    public void The_save_dialog_suggests_the_extension_of_the_chosen_format(StatsExportFormat format, string extension)
    {
        var probe = new Probe();
        Create(probe, new StatsExportChoice(format, StatsExportParts.All)).ExportCommand.Execute(null);

        Assert.EndsWith(extension, Assert.Single(probe.AskedNames));
    }

    [Fact]
    public void The_file_holds_only_the_chosen_parts()
    {
        var probe = new Probe();
        Create(probe, new StatsExportChoice(StatsExportFormat.Csv, StatsExportParts.Timeline | StatsExportParts.Rows))
            .ExportCommand.Execute(null);

        var sections = WrittenRows(probe).Select(cells => cells[0]).ToHashSet();
        Assert.Equal(["by_day", "by_hour", "by_weekday_hour", "rows"], sections.Order());
    }

    [Fact]
    public void A_json_choice_writes_the_chosen_parts_as_json()
    {
        var probe = new Probe();
        Create(probe, new StatsExportChoice(StatsExportFormat.Json, StatsExportParts.Totals)).ExportCommand.Execute(null);

        var cells = StatsExportTests.JsonCells(File.ReadAllText(Directory.GetFiles(probe.Directory, "*.json").Single()));
        Assert.DoesNotContain(cells.Skip(1), row => row[0] is "rows" or "sessions" or "by_day");
        Assert.Contains(cells.Skip(1), row => row[0] == "total" && row[13] == "107");
    }

    [Fact]
    public async Task A_provider_filter_narrows_the_file_to_that_provider()
    {
        var probe = new Probe();
        var viewModel = Create(probe, StatsExportChoice.Default);
        viewModel.SetProviderCommand.Execute("codex");
        await viewModel.LastRebuild;

        viewModel.ExportCommand.Execute(null);

        var rows = WrittenRows(probe);
        Assert.Equal("7", rows.Single(cells => cells[0] == "total")[13]);
        Assert.All(rows.Where(cells => cells[0] == "rows"), cells => Assert.Equal("codex", cells[4]));
    }

    [Fact]
    public async Task A_model_filter_narrows_the_file_to_that_model()
    {
        var probe = new Probe();
        var viewModel = Create(probe, StatsExportChoice.Default);
        viewModel.ToggleFilter(StatsFilterKind.Model, ModelDisplayNames.Resolve("claude-sonnet-4-5"));
        await viewModel.LastRebuild;

        viewModel.ExportCommand.Execute(null);

        var rows = WrittenRows(probe);
        Assert.Equal("100", rows.Single(cells => cells[0] == "total")[13]);
        Assert.Equal(["claude-sonnet-4-5"], rows.Where(cells => cells[0] == "rows").Select(cells => cells[5]).Distinct());
    }

    [Fact]
    public async Task A_project_filter_narrows_the_file_to_that_project()
    {
        var probe = new Probe();
        var viewModel = Create(probe, StatsExportChoice.Default);
        viewModel.ToggleFilter(StatsFilterKind.Project, StatsAggregator.ProjectKey("projB"));
        await viewModel.LastRebuild;

        viewModel.ExportCommand.Execute(null);

        var rows = WrittenRows(probe);
        Assert.Equal("7", rows.Single(cells => cells[0] == "total")[13]);
        Assert.Equal(["projB"], rows.Where(cells => cells[0] == "rows").Select(cells => cells[6]).Distinct());
    }
}
