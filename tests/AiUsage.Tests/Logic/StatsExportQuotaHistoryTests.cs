using System.Globalization;
using AiUsage.Models;
using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>The quota history as content of the statistics export: one line per recorded reading, for the
/// days and providers of the export dialog, written the same in every region.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class StatsExportQuotaHistoryTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Now);

    private static DateTimeOffset Noon(int daysAgo) =>
        new(Today.AddDays(-daysAgo).ToDateTime(new TimeOnly(12, 0)));

    /// <summary>A view model whose accounts are Claude, a second Claude login, Codex and Cursor (no token
    /// figures), each with a reading today and one 20 days ago.</summary>
    private static StatsViewModel Create(Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<HistoryPoint>>? history = null)
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-export-quota-store");
        var viewModel = new StatsViewModel(new StatsStore(dataDir), _ => null, _ => { })
        {
            QuotaHistoryAccounts = () => ["claude", "claude#2", "codex", "cursor"],
            LoadHistory = history ?? Readings,
        };
        viewModel.Recompute();
        return viewModel;
    }

    private static IReadOnlyList<HistoryPoint> Readings(string id, DateTimeOffset from, DateTimeOffset to) =>
        new[] { 0, 20 }
            .Select(daysAgo => new HistoryPoint(1, Noon(daysAgo), WindowKind.Weekly, 40 + daysAgo, Noon(daysAgo).AddDays(2), Tokens: 1000 + daysAgo))
            .Where(point => point.Timestamp >= from && point.Timestamp < to && !id.EndsWith("#credit", StringComparison.Ordinal))
            .ToList();

    private static List<StatsExportRow> Quota(StatsViewModel viewModel, StatsExportScope scope) =>
        [.. viewModel.BuildExportRows(StatsExportParts.QuotaHistory, scope)];

    [Fact]
    public void Quota_history_rows_follow_the_period_and_the_provider_choice()
    {
        var viewModel = Create();

        var week = Quota(viewModel, new StatsExportScope("Week", Today, Today, ["codex"]));
        var month = Quota(viewModel, new StatsExportScope("Month", Today, Today, ["codex"]));

        Assert.All(week, row => Assert.Equal("quota_history", row.Section));
        Assert.Equal(["codex"], week.Select(row => row.Account));
        Assert.Equal(2, month.Count);
        Assert.Equal(
            Noon(0).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            month.OrderByDescending(row => row.TimestampUtc, StringComparer.Ordinal).First().TimestampUtc);
        var row = week.Single();
        Assert.Equal("Weekly", row.Window);
        Assert.Equal("40", row.Percent);
        Assert.Equal(1000, row.TotalTokens);
    }

    [Fact]
    public void A_second_account_of_a_chosen_provider_is_included()
    {
        var rows = Quota(Create(), new StatsExportScope("Week", Today, Today, ["claude"]));

        Assert.Equal(["claude", "claude#2"], rows.Select(row => row.Account).OrderBy(account => account, StringComparer.Ordinal));
    }

    [Fact]
    public void Quota_history_skips_providers_without_token_figures_unless_all_are_chosen()
    {
        var viewModel = Create();

        var some = Quota(viewModel, new StatsExportScope("Week", Today, Today, ["claude", "codex"]));
        var all = Quota(viewModel, new StatsExportScope("Week", Today, Today, []));

        Assert.DoesNotContain(some, row => row.Account == "cursor");
        Assert.Contains(all, row => row.Account == "cursor");
    }

    [Fact]
    public void The_claude_credit_history_goes_with_its_account()
    {
        var credit = new HistoryPoint(1, Noon(0), WindowKind.Other, 12, null);
        var viewModel = Create((id, _, _) => id == "claude#credit" ? [credit] : []);

        var rows = Quota(viewModel, new StatsExportScope("Week", Today, Today, ["claude"]));

        Assert.Equal("claude#credit", Assert.Single(rows).Account);
    }

    [Fact]
    public void Quota_history_is_off_by_default()
    {
        Assert.False(StatsExportChoice.Default.Parts.HasFlag(StatsExportParts.QuotaHistory));
        Assert.False(StatsExportParts.All.HasFlag(StatsExportParts.QuotaHistory));
        var model = new StatsExportChoiceModel(StatsExportChoice.Default);
        Assert.False(model.QuotaHistory);
        Assert.False(model.Parts.HasFlag(StatsExportParts.QuotaHistory));
        Assert.DoesNotContain(Create().BuildExportRows(StatsExportParts.All, new StatsExportScope("Month", Today, Today, [])), row => row.Section == "quota_history");
    }

    [Fact]
    public void Quota_history_alone_is_enough_to_export()
    {
        var model = new StatsExportChoiceModel(new StatsExportChoice(StatsExportFormat.Csv, StatsExportParts.None));
        Assert.False(model.CanExport);

        model.QuotaHistory = true;

        Assert.True(model.CanExport);
        Assert.Equal(StatsExportParts.QuotaHistory, model.Parts);
    }

    [Fact]
    public void Quota_history_csv_is_invariant_and_escaped()
    {
        var original = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var stamp = new DateTimeOffset(2026, 3, 15, 14, 30, 0, TimeSpan.Zero);
            var rows = new[]
            {
                new StatsExportRow("quota_history")
                {
                    Account = "=cmd\"x",
                    Window = "FiveHour",
                    TimestampUtc = stamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    Percent = 42.5.ToString(CultureInfo.InvariantCulture),
                    ResetsAtUtc = stamp.AddHours(2).UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    TotalTokens = 12345,
                },
                new StatsExportRow("quota_history") { Account = "codex", Window = "Weekly", Percent = "10", Label = "Window_CursorModels" },
            };

            var csv = StatsExport.ToCsv(rows);
            var lines = csv.Split("\r\n");
            var parsed = StatsExportTests.Parse(csv);

            Assert.EndsWith(",account,window,timestamp_utc,percent,resets_at_utc,project_name", lines[0]);
            Assert.All(parsed, cells => Assert.Equal(23, cells.Count));
            Assert.Equal(
                ["quota_history", "", "", "", "", "", "", "", "", "", "", "", "", "12345", "", "", "",
                    "'=cmd\"x", "FiveHour", "2026-03-15T14:30:00.0000000Z", "42.5", "2026-03-15T16:30:00.0000000Z", ""],
                parsed[1]);
            Assert.Equal(["Window_CursorModels", "codex", "Weekly", "", "10", "", ""], [parsed[2][1], .. parsed[2].Skip(17)]);
            Assert.DoesNotContain("42,5", csv);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    public void Quota_history_json_writes_the_percent_as_a_number_and_a_missing_reset_as_null()
    {
        var json = StatsExport.ToJson([new StatsExportRow("quota_history") { Account = "codex", Window = "Weekly", Percent = "10.5" }]);

        Assert.Contains("\"account\": \"codex\"", json);
        Assert.Contains("\"percent\": 10.5", json);
        Assert.Contains("\"resetsAtUtc\": null", json);
    }

    [Fact]
    public void The_section_belongs_to_the_quota_history_part()
    {
        Assert.Equal(StatsExportParts.QuotaHistory, StatsExportBuilder.PartOf("quota_history"));
    }
}
