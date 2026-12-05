using System.Text;
using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>The parts the export dialog offers: each choice of parts writes exactly its sections, in CSV
/// and in JSON, in the order of a full export, and the JSON file holds the same lines as the CSV one.</summary>
[Trait("Layer", "Logic")]
public class StatsExportPartsTests
{
    private static readonly DateOnly Monday = new(2026, 3, 2);

    private static readonly string[] TotalsSections =
        ["total", "by_provider", "by_model", "by_project", "by_effort", "top_projects", "cache_split", "figures", "limits"];

    private static readonly string[] TimelineSections = ["by_day", "by_hour", "by_weekday_hour"];

    /// <summary>Data that fills every section once all parts are chosen.</summary>
    private static StatsExportData FullData()
    {
        StatsRecord[] records =
        [
            new("claude", Monday, "claude-sonnet-4-5", "projA", 10, 20, 30, 40, 9, "high"),
            new("codex", Monday.AddDays(1), "gpt-5", "projB", 5, 6, 0, 0, 14, ""),
        ];
        var first = new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);
        var session = new StatsSessionRecord("claude", "pc", "s-1", "projA", first, first.AddHours(1), 10, 20, 30, 40, "claude-sonnet-4-5", 0);
        var limits = new[]
        {
            new StatsLimitGroupViewModel("claude", "Claude",
                [new StatsLimitRowViewModel("Woche", "", "", "", "", 0, 0, 0, 0, "", "Window_Weekly")]),
        };
        return new StatsExportData(
            records, [], records, [session], new StatsHeadlineFigures(111, 55.5, Monday, 100, false, 0, 2), 2, limits,
            ProjectAliases.None, new StatsCostView(null));
    }

    /// <summary>Every non-empty choice of the four check boxes, written as CSV and as JSON.</summary>
    public static TheoryData<StatsExportParts, StatsExportFormat> Choices()
    {
        var data = new TheoryData<StatsExportParts, StatsExportFormat>();
        for (var bits = 1; bits <= (int)StatsExportParts.All; bits++)
        {
            data.Add((StatsExportParts)bits, StatsExportFormat.Csv);
            data.Add((StatsExportParts)bits, StatsExportFormat.Json);
        }

        return data;
    }

    /// <summary>Every non-empty choice of the four check boxes.</summary>
    public static TheoryData<StatsExportParts> PartChoices()
    {
        var data = new TheoryData<StatsExportParts>();
        for (var bits = 1; bits <= (int)StatsExportParts.All; bits++)
            data.Add((StatsExportParts)bits);
        return data;
    }

    private static HashSet<string> ExpectedSections(StatsExportParts parts)
    {
        var expected = new HashSet<string>();
        if (parts.HasFlag(StatsExportParts.Totals))
            expected.UnionWith(TotalsSections);
        if (parts.HasFlag(StatsExportParts.Timeline))
            expected.UnionWith(TimelineSections);
        if (parts.HasFlag(StatsExportParts.Sessions))
            expected.Add("sessions");
        if (parts.HasFlag(StatsExportParts.Rows))
            expected.Add("rows");
        return expected;
    }

    private static List<List<string>> WrittenCells(StatsExportParts parts, StatsExportFormat format)
    {
        var rows = StatsExportBuilder.Build(FullData(), parts);
        return format == StatsExportFormat.Json
            ? StatsExportTests.JsonCells(StatsExport.ToJson(rows))
            : StatsExportTests.Parse(StatsExport.ToCsv(rows));
    }

    [Theory]
    [MemberData(nameof(Choices))]
    public void A_choice_of_parts_writes_exactly_its_sections(StatsExportParts parts, StatsExportFormat format)
    {
        var written = WrittenCells(parts, format).Skip(1).Select(cells => cells[0]).ToHashSet();

        Assert.Equal(ExpectedSections(parts).Order(), written.Order());
    }

    [Theory]
    [MemberData(nameof(Choices))]
    public void A_choice_keeps_the_lines_and_order_of_the_full_export(StatsExportParts parts, StatsExportFormat format)
    {
        var expected = ExpectedSections(parts);
        var full = WrittenCells(StatsExportParts.All, format).Skip(1).Where(cells => expected.Contains(cells[0]));

        var chosen = WrittenCells(parts, format).Skip(1);

        Assert.Equal(full.Select(cells => string.Join('|', cells)), chosen.Select(cells => string.Join('|', cells)));
    }

    [Theory]
    [MemberData(nameof(PartChoices))]
    public void The_json_file_holds_the_same_lines_as_the_csv_file(StatsExportParts parts)
    {
        var csv = WrittenCells(parts, StatsExportFormat.Csv);
        var json = WrittenCells(parts, StatsExportFormat.Json);

        Assert.Equal(csv.Count, json.Count);
        Assert.Equal(csv.Skip(1).Select(cells => string.Join('|', cells)), json.Skip(1).Select(cells => string.Join('|', cells)));
    }

    [Fact]
    public void The_default_builds_every_part()
    {
        var all = StatsExportBuilder.Build(FullData(), StatsExportParts.All);
        var implicitAll = StatsExportBuilder.Build(FullData());

        Assert.Equal(all, implicitAll);
        Assert.Equal(ExpectedSections(StatsExportParts.All).Order(), all.Select(row => row.Section).Distinct().Order());
    }

    [Fact]
    public void Every_section_belongs_to_the_part_whose_check_box_names_it()
    {
        foreach (var section in TotalsSections)
            Assert.Equal(StatsExportParts.Totals, StatsExportBuilder.PartOf(section));
        foreach (var section in TimelineSections)
            Assert.Equal(StatsExportParts.Timeline, StatsExportBuilder.PartOf(section));
        Assert.Equal(StatsExportParts.Sessions, StatsExportBuilder.PartOf("sessions"));
        Assert.Equal(StatsExportParts.Rows, StatsExportBuilder.PartOf("rows"));
    }

    [Fact]
    public void The_choice_model_starts_from_the_given_choice_and_needs_one_part_to_export()
    {
        var model = new StatsExportChoiceModel(StatsExportChoice.Default);
        Assert.True(model.IsCsv);
        Assert.False(model.IsJson);
        Assert.True(model.Totals && model.Timeline && model.Sessions && model.Rows);
        Assert.True(model.CanExport);

        model.Totals = model.Timeline = model.Sessions = model.Rows = false;
        Assert.False(model.CanExport);
        Assert.Equal(StatsExportParts.None, model.Parts);

        model.Sessions = true;
        model.IsJson = true;
        Assert.True(model.CanExport);
        Assert.Equal(new StatsExportChoice(StatsExportFormat.Json, StatsExportParts.Sessions), model.ToChoice() with { Scope = null });
    }

    [Fact]
    public void Unchecking_a_format_radio_button_keeps_the_format()
    {
        var model = new StatsExportChoiceModel(new StatsExportChoice(StatsExportFormat.Json, StatsExportParts.Rows));

        model.IsJson = false;

        Assert.Equal(StatsExportFormat.Json, model.Format);
    }

    [Fact]
    public void The_two_formats_keep_their_encodings()
    {
        Assert.Equal(Encoding.UTF8.GetPreamble(), StatsExport.FileEncoding.GetPreamble());
        Assert.Empty(StatsExport.JsonFileEncoding.GetPreamble());
    }
}
