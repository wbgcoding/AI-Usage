using System.Globalization;
using System.Windows.Media;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Stats.Pricing;

namespace AiUsage.Tests;

/// <summary>The plan forecast section of the statistics view model: which provider it shows and how the
/// buttons pick, the plan line, and the fractions behind the gauge, model and month bars.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class StatsForecastViewModelTests
{
    private static LocalizationService Loc => LocalizationService.Instance;

    /// <summary>Hourly tokens and a weekly quota that rises with them, one reading per hour.</summary>
    private static (List<StatsRecord> Records, List<HistoryPoint> Points) History(int hours, string provider)
    {
        var start = DateTime.Now;
        start = new DateTime(start.Year, start.Month, start.Day, start.Hour, 0, 0, DateTimeKind.Local).AddHours(-hours - 1);
        var reset = DateTimeOffset.Now.AddDays(2);
        var random = new Random(9);
        var records = new List<StatsRecord>();
        var points = new List<HistoryPoint>();
        var percent = 0.0;
        for (var h = 0; h < hours; h++)
        {
            var moment = start.AddHours(h);
            points.Add(new HistoryPoint(1, new DateTimeOffset(moment), WindowKind.Weekly, percent, reset));
            var tokens = random.Next(100_000, 900_000);
            records.Add(new StatsRecord(provider, DateOnly.FromDateTime(moment), provider == "codex" ? "gpt-5.5" : "claude-opus-4-8", "p", tokens, 0, 0, 0, moment.Hour));
            percent += tokens / 2e6;
        }

        points.Add(new HistoryPoint(1, new DateTimeOffset(start.AddHours(hours)), WindowKind.Weekly, percent, reset));
        return (records, points);
    }

    private static async Task<(StatsViewModel ViewModel, IDisposable Directory)> CreateAsync(
        int hours, Func<string, IReadOnlyList<string>>? accountKeys = null, Func<string, string?>? plan = null,
        Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<HistoryPoint>>? history = null, bool withCodex = false,
        Func<List<StatsRecord>, IEnumerable<StatsRecord>>? extraRecords = null)
    {
        var directory = TestPaths.CreateDisposableDirectory("stats-forecast");
        var store = new StatsStore(directory);
        var (records, points) = History(hours, "claude");
        store.AddDelta(records);
        if (extraRecords is not null)
            store.AddDelta([.. extraRecords(records)]);
        var codexPoints = new List<HistoryPoint>();
        if (withCodex)
        {
            var (codexRecords, codexHistory) = History(hours, "codex");
            store.AddDelta(codexRecords);
            codexPoints = codexHistory;
        }

        var viewModel = new StatsViewModel(store)
        {
            LoadHistory = history ?? ((key, _, _) =>
                key.StartsWith("claude", StringComparison.Ordinal) ? points
                : key.StartsWith("codex", StringComparison.Ordinal) ? codexPoints : []),
        };
        if (accountKeys is not null)
            viewModel.AccountKeysOf = accountKeys;
        if (plan is not null)
            viewModel.PlanOf = plan;
        viewModel.Recompute();
        await viewModel.ForecastRefreshForTest;
        return (viewModel, directory);
    }

    private static CostService Prices(bool enabled = true, CostCurrency currency = CostCurrency.Usd)
    {
        var directory = TestPaths.CreateDisposableDirectory("stats-forecast-cost").Path;
        var service = new CostService(
            () => enabled, () => currency, directory, () => CultureInfo.GetCultureInfo("en-US"),
            () => new RegionInfo("US"), null, () => false);
        service.Prices.Replace(
            ModelPriceList.Parse("""{ "claude-sonnet-4-5": { "input_cost_per_token": 0.000003, "output_cost_per_token": 0.000015, "mode": "chat" } }"""),
            DateTimeOffset.UtcNow, persist: false);
        return service;
    }

    private static string Short(long tokens) =>
        StatsAggregator.ShortenTokenCount(tokens, Loc["Number.Thousand"], Loc["Number.Million"], Loc["Number.Billion"]);

    private static PerPercentResult Total(long perPercent) => new(PerPercentStatus.Total, 12, [], 5_000, perPercent);

    private static ForecastWindow Window(PerPercentResult result, double? apiPerPercent = 5.65, ForecastAverage? average = null) =>
        new(result, apiPerPercent, [], average);

    private static ProviderForecast Forecast(
        ForecastWindow? fiveHour, ForecastWindow? weekly = null, double? api = 4832, double? plan = 100, int accounts = 1, params string[] plans) =>
        new("claude", fiveHour, weekly, plans, accounts, api,
            plan is { } usd ? [new PlanPrice(plans.Length > 0 ? plans[0] : "Max", usd, "USD", false, "https://example.com/pricing", new DateOnly(2026, 10, 31))] : null);

    [Fact]
    public async Task A_provider_with_history_and_tokens_gets_a_block_with_its_plan_and_both_cards()
    {
        var (viewModel, directory) = await CreateAsync(100, plan: _ => "Max");
        using (directory)
        {
            var provider = Assert.Single(viewModel.ForecastProviders);
            Assert.True(viewModel.HasForecast);
            Assert.Equal("claude", provider.ProviderId);
            Assert.Equal("Claude", provider.Name);
            Assert.Equal("Max", provider.PlanText);
            Assert.Equal("Max", provider.Detail);
            Assert.Equal("Max", Assert.Single(viewModel.ForecastButtons).Detail);
            Assert.True(viewModel.HasSingleForecast);
            Assert.False(viewModel.HasForecastChoice);
            Assert.All(provider.Windows, window => Assert.False(string.IsNullOrEmpty(window.ToolTip)));
            Assert.Same(provider, Assert.Single(viewModel.ShownForecast));
        }
    }

    [Fact]
    public async Task A_theme_switch_gives_the_forecast_buttons_and_cards_the_new_colors()
    {
        var (viewModel, directory) = await CreateAsync(100, plan: _ => "Max");
        using (directory)
        {
            var before = Assert.IsType<SolidColorBrush>(Assert.Single(viewModel.ForecastButtons).Brush).Color;
            // A surface of the provider's own color forces every swatch drawn on it to change.
            var light = new ChartSurface([before]);
            try
            {
                ChartPalette.UseSurface(light);
                viewModel.RefreshForecastBrushes();

                var expected = ChartPalette.ForProvider("claude", light);
                Assert.NotEqual(before, expected);
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(Assert.Single(viewModel.ForecastButtons).Brush).Color);
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(Assert.Single(viewModel.ShownForecast).Brush).Color);
            }
            finally
            {
                ChartPalette.UseSurface(ChartSurface.None);
            }
        }
    }

    [Fact]
    public async Task Tokens_of_another_vendors_models_do_not_count_toward_the_forecast()
    {
        // Both view models format with one fixed language: the comparison is about the numbers, and a
        // language switch between the two builds must not make equal figures read differently.
        using var language = LocalizationService.Enter(LocalizationService.Instance.Capture());
        var (plain, plainDirectory) = await CreateAsync(100);
        var (mixed, mixedDirectory) = await CreateAsync(
            100, extraRecords: records => records.Select(record => record with { Model = "minimax-m3", InputTokens = record.InputTokens * 7 }));
        using (plainDirectory)
        using (mixedDirectory)
        {
            var expected = Assert.Single(plain.ForecastProviders).Windows.Select(window => window.CapacityText);
            var actual = Assert.Single(mixed.ForecastProviders).Windows.Select(window => window.CapacityText);
            Assert.Equal(expected, actual);
            Assert.All(Assert.Single(mixed.ForecastProviders).Windows.SelectMany(window => window.Models), bar => Assert.DoesNotContain("minimax", bar.Label));
        }
    }

    [Fact]
    public async Task A_provider_without_a_known_plan_has_no_plan_line()
    {
        var (viewModel, directory) = await CreateAsync(100);
        using (directory)
        {
            var provider = Assert.Single(viewModel.ForecastProviders);
            Assert.Equal("", provider.Detail);
            Assert.False(Assert.Single(viewModel.ForecastButtons).HasDetail);
        }
    }

    [Fact]
    public async Task Several_accounts_on_one_plan_are_pooled_into_one_block_with_the_count()
    {
        var (viewModel, directory) = await CreateAsync(
            100, id => id == "claude" ? ["claude", "claude#2"] : [id], _ => "Max");
        using (directory)
        {
            var provider = Assert.Single(viewModel.ForecastProviders);
            Assert.Equal("Max", provider.PlanText);
            Assert.Equal(Loc.Format("Stats.Forecast.Accounts", 2), provider.AccountsText);
            Assert.Equal("Max · " + provider.AccountsText, provider.Detail);
        }
    }

    [Fact]
    public async Task Accounts_on_different_plans_each_give_a_current_forecast()
    {
        var plans = new Dictionary<string, string?> { ["claude"] = "Max", ["claude#2"] = "Pro" };
        var (viewModel, directory) = await CreateAsync(
            100, id => id == "claude" ? ["claude", "claude#2"] : [id], key => plans.GetValueOrDefault(key));
        using (directory)
        {
            Assert.Equal(["claude|Max", "claude|Pro"], viewModel.ForecastProviders.Select(provider => provider.Key).Order());
            Assert.All(viewModel.ForecastProviders, provider =>
            {
                Assert.True(provider.IsCurrent);
                Assert.Equal("", provider.AccountsText);
            });
            Assert.All(viewModel.ForecastButtons, button => Assert.False(button.IsOld));
        }
    }

    [Fact]
    public async Task Too_few_hours_give_cards_that_only_say_not_enough_data()
    {
        var (viewModel, directory) = await CreateAsync(8);
        using (directory)
        {
            var provider = Assert.Single(viewModel.ForecastProviders);
            Assert.All(provider.Windows, window =>
            {
                Assert.False(window.HasData);
                Assert.Equal(Loc["Stats.Forecast.TooFew"], window.CapacityText);
                Assert.False(window.HasAverage);
                Assert.False(window.HasModels);
                Assert.False(window.IsAllModels);
            });
        }
    }

    [Fact]
    public async Task No_quota_history_hides_the_section()
    {
        var (viewModel, directory) = await CreateAsync(100, history: (_, _, _) => []);
        using (directory)
        {
            Assert.Empty(viewModel.ForecastProviders);
            Assert.Empty(viewModel.ShownForecast);
            Assert.False(viewModel.HasForecast);
            Assert.False(viewModel.HasForecastChoice);
        }
    }

    [Fact]
    public async Task An_old_plan_gets_a_muted_button_after_every_current_one_and_compares_with_the_current_plan()
    {
        // The old plan fills twice the percent for the same tokens, so the current one has twice its capacity.
        var claudePoints = History(100, "claude").Points
            .Select((point, index) => index < 50 ? point with { Plan = "Max", Percent = point.Percent * 2 } : point with { Plan = "Ultra" }).ToList();
        var lastMax = claudePoints[49].Timestamp;
        var (viewModel, directory) = await CreateAsync(
            100, plan: key => key.StartsWith("claude", StringComparison.Ordinal) ? "Ultra" : null, withCodex: true,
            history: (key, _, _) => key.StartsWith("claude", StringComparison.Ordinal) ? claudePoints
                : key.StartsWith("codex", StringComparison.Ordinal) ? History(100, "codex").Points : []);
        using (directory)
        {
            Assert.Equal(["claude|Ultra", "codex|", "claude|Max"], viewModel.ForecastButtons.Select(button => button.Key));
            Assert.Equal(["claude", "codex", "claude"], viewModel.ForecastButtons.Select(button => button.ProviderId));
            Assert.Equal([false, false, true], viewModel.ForecastButtons.Select(button => button.IsOld));
            Assert.Equal([1.0, 1.0, 0.6], viewModel.ForecastButtons.Select(button => button.Opacity));
            Assert.Equal("claude|Ultra", viewModel.SelectedForecastKey);
            Assert.Equal("Ultra", viewModel.ForecastButtons[0].Detail);
            Assert.Equal("", viewModel.ForecastButtons[2].Detail);
            Assert.Equal("Claude Max", viewModel.ForecastButtons[2].Name);
            Assert.Equal(
                Loc.Format("Stats.Forecast.OldPlanUntil", DateLabels.WeekdayDayMonthLong(DateOnly.FromDateTime(lastMax.LocalDateTime), Loc.DisplayCulture, DateOnly.FromDateTime(DateTime.Now))),
                viewModel.ForecastButtons[2].ToolTipText);
            Assert.Equal("", viewModel.ForecastButtons[0].ToolTipText);
            var currentShown = Assert.Single(viewModel.ShownForecast);
            Assert.True(currentShown.HasVsCurrent);
            Assert.Contains("Ultra", currentShown.VsCurrentText);
            Assert.Contains("Max", currentShown.VsCurrentText);

            viewModel.ForecastButtons[2].IsChecked = true;
            var shown = Assert.Single(viewModel.ShownForecast);
            Assert.Equal("claude|Max", viewModel.SelectedForecastKey);
            Assert.Equal("claude", viewModel.SelectedForecastProvider);
            Assert.False(shown.IsCurrent);
            Assert.True(shown.HasVsCurrent);
            Assert.Contains("Ultra", shown.VsCurrentText);
            Assert.Equal(currentShown.VsCurrentText, shown.VsCurrentText);
            Assert.Equal([false, false, true], viewModel.ForecastButtons.Select(button => button.IsChecked));
        }
    }

    /// <summary>The cumulative readings of <see cref="History"/> cut into weekly periods that each start at zero and, scaled
    /// up, reach the limit; the plan is <paramref name="oldPlan"/> up to <paramref name="switchAt"/>, then <paramref name="newPlan"/>.</summary>
    private static List<HistoryPoint> WeeklyLimitHistory(List<HistoryPoint> points, int switchAt, string oldPlan, string newPlan)
    {
        const int hoursPerWeek = 168;
        var first = points[0].Timestamp;
        return [.. points.Select((point, index) =>
        {
            var week = index / hoursPerWeek;
            return point with
            {
                Percent = Math.Min(100, (point.Percent - points[week * hoursPerWeek].Percent) * 3),
                ResetsAt = first.AddHours((week + 1) * hoursPerWeek),
                Plan = index < switchAt ? oldPlan : newPlan,
            };
        })];
    }

    [Fact]
    public async Task Forecast_shows_the_verdict_only_for_the_current_plan()
    {
        // 36 days of hourly readings, the weekly limit reached every week.
        const int hours = 36 * 24;
        var points = History(hours, "claude").Points;

        // Max for the last 32 days, Pro before: the current plan has four weeks of its own and its limit was hit often.
        var current = WeeklyLimitHistory(points, 4 * 24, "Pro", "Max");
        var (viewModel, directory) = await CreateAsync(hours, plan: _ => "Max", history: (_, _, _) => current);
        using (directory)
        {
            var provider = viewModel.ForecastProviders.Single(forecast => forecast.IsCurrent);
            Assert.Equal("Max", provider.Plan);
            Assert.True(provider.HasVerdict);
            Assert.Contains("Ultra", provider.VerdictText);
            Assert.Contains(Loc["Stats.Forecast.Verdict.UpWeekly"].Split('{')[0].Trim(), provider.VerdictText);
        }

        // The same long run on Max, but left for Ultra three days ago: the left plan gets no verdict, the new one has no four weeks yet.
        var left = WeeklyLimitHistory(points, hours - 3 * 24, "Max", "Ultra");
        var (afterSwitch, otherDirectory) = await CreateAsync(hours, plan: _ => "Ultra", history: (_, _, _) => left);
        using (otherDirectory)
        {
            Assert.Contains(afterSwitch.ForecastProviders, forecast => !forecast.IsCurrent && forecast.Plan == "Max");
            Assert.All(afterSwitch.ForecastProviders, forecast => Assert.False(forecast.HasVerdict));
        }
    }

    [Fact]
    public async Task Readings_without_plans_make_one_forecast_for_the_live_plan()
    {
        var (viewModel, directory) = await CreateAsync(100, plan: _ => "Max");
        using (directory)
        {
            Assert.Equal("claude|Max", Assert.Single(viewModel.ForecastButtons).Key);
            Assert.True(Assert.Single(viewModel.ForecastProviders).IsCurrent);
            Assert.False(Assert.Single(viewModel.ForecastButtons).IsOld);
        }
    }

    [Fact]
    public void A_past_plan_is_useless_only_when_every_window_has_too_few_data()
    {
        var few = Window(PerPercentResult.TooFew(2));
        var enough = Window(Total(172_000));

        Assert.True(StatsPlanForecast.IsUselessPastPlan(Forecast(few, few, plans: "Free"), false));
        Assert.True(StatsPlanForecast.IsUselessPastPlan(Forecast(null, few, plans: "Free"), false));
        Assert.False(StatsPlanForecast.IsUselessPastPlan(Forecast(few, enough, plans: "Free"), false));
        Assert.False(StatsPlanForecast.IsUselessPastPlan(Forecast(enough, few, plans: "Free"), false));
        Assert.False(StatsPlanForecast.IsUselessPastPlan(Forecast(few, few, plans: "Plus"), true));
    }

    [Fact]
    public async Task A_past_plan_with_too_few_data_gets_no_button_but_the_current_plan_stays()
    {
        // 100 readings on Plus, a handful on the Free plan left behind.
        var points = History(100, "claude").Points
            .Select((point, index) => point with { Plan = index < 4 ? "Free" : "Plus" }).ToList();
        var (viewModel, directory) = await CreateAsync(
            100, plan: key => key.StartsWith("claude", StringComparison.Ordinal) ? "Plus" : null,
            history: (key, _, _) => key.StartsWith("claude", StringComparison.Ordinal) ? points : []);
        using (directory)
        {
            Assert.Equal("claude|Plus", Assert.Single(viewModel.ForecastButtons).Key);
            Assert.True(Assert.Single(viewModel.ForecastProviders).IsCurrent);
        }
    }

    private static ProviderForecast OldMax(long weeklyPerPercent = 500, DateTimeOffset? lastReading = null) =>
        Forecast(Window(Total(172_000)), Window(Total(weeklyPerPercent)), plan: 100, plans: "Max")
            with { Plan = "Max", IsCurrent = false, LastReading = lastReading ?? new DateTimeOffset(2026, 11, 7, 12, 0, 0, TimeSpan.Zero) };

    private static ProviderForecast CurrentUltra(long weeklyPerPercent = 2_000) =>
        Forecast(Window(Total(172_000)), Window(Total(weeklyPerPercent)), plan: 200, plans: "Ultra") with { Plan = "Ultra" };

    [Theory]
    [InlineData(21.997, "$22")]
    [InlineData(22.003, "$22")]
    [InlineData(22.0, "$22")]
    [InlineData(21.5, "$21.50")]
    [InlineData(22.01, "$22.01")]
    public void A_price_within_half_a_cent_of_a_whole_amount_shows_without_cents(double amount, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            Assert.Equal(expected, StatsViewModel.PlanPriceText(amount, "$"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static string Ratio(double value) => value.ToString("0.0", CultureInfo.CurrentCulture) + "×";

    [Fact]
    public void An_old_plan_chip_names_only_the_plan_and_the_tooltip_the_end_date()
    {
        var year = DateTime.Now.Year;
        var sameYear = new DateTimeOffset(new DateTime(year, 11, 7, 12, 0, 0, DateTimeKind.Local));
        var otherYear = new DateTimeOffset(new DateTime(year - 1, 11, 7, 12, 0, 0, DateTimeKind.Local));
        var german = CultureInfo.GetCultureInfo("de-DE");

        var same = StatsViewModel.BuildForecastProvider(OldMax(lastReading: sameYear), new StatsCostView(Prices()), Loc, CurrentUltra());
        var other = StatsViewModel.BuildForecastProvider(OldMax(lastReading: otherYear), new StatsCostView(Prices()), Loc, CurrentUltra());

        Assert.Equal("Claude Max", same.ButtonName);
        // The order of day and month follows the machine's region (a build server has en-US), the names
        // follow the German UI, so the parts are checked instead of one fixed string.
        AssertUntil(same.OldUntilText, new DateTime(year, 11, 7), withYear: false);
        AssertUntil(other.OldUntilText, new DateTime(year - 1, 11, 7), withYear: true);
        Assert.Equal("", StatsViewModel.BuildForecastProvider(CurrentUltra(), new StatsCostView(Prices()), Loc, OldMax()).OldUntilText);

        void AssertUntil(string text, DateTime date, bool withYear)
        {
            Assert.StartsWith("Bis " + date.ToString("dddd", german), text);
            Assert.Contains(date.ToString("MMMM", german), text);
            Assert.Matches(@"\b7\b", text);
            Assert.Equal(withYear, text.Contains(date.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        }
    }

    [Fact]
    public void The_end_date_tooltip_follows_the_language()
    {
        var year = DateTime.Now.Year;
        var old = OldMax(lastReading: new DateTimeOffset(new DateTime(year, 11, 7, 12, 0, 0, DateTimeKind.Local)));
        Loc.SetLanguage("en");
        try
        {
            var provider = StatsViewModel.BuildForecastProvider(old, new StatsCostView(Prices()), Loc, CurrentUltra());

            Assert.Equal("Claude Max", provider.ButtonName);
            // The day and month names follow the UI language; their order follows the regional format (here the machine's).
            Assert.StartsWith("Until ", provider.OldUntilText);
            Assert.Contains(new DateTime(year, 11, 7).ToString("dddd", Loc.DisplayCulture), provider.OldUntilText);
            Assert.Contains("November", provider.OldUntilText);
            Assert.DoesNotContain(year.ToString(CultureInfo.InvariantCulture), provider.OldUntilText);
            Assert.Equal(
                "Until " + DateLabels.WeekdayDayMonthLong(new DateOnly(year, 11, 7), Loc.DisplayCulture, new DateOnly(year, 1, 1)),
                provider.OldUntilText);
        }
        finally
        {
            Loc.SetLanguage("de");
        }
    }

    [Fact]
    public void Both_plans_of_a_provider_show_the_same_capacity_sentence_in_the_month_card()
    {
        var cost = new StatsCostView(Prices());
        var expected = Loc.Format("Stats.Forecast.VsCurrent", "Ultra", Ratio(4.0), "Max");

        var old = StatsViewModel.BuildForecastProvider(OldMax(), cost, Loc, CurrentUltra());
        var current = StatsViewModel.BuildForecastProvider(CurrentUltra(), cost, Loc, OldMax());

        Assert.Equal(expected, old.VsCurrentText);
        Assert.Equal(expected, current.VsCurrentText);
        Assert.Equal(expected, old.Month!.CompareText);
        Assert.Equal(expected, current.Month!.CompareText);
        Assert.True(old.Month.HasCompare);
        Assert.StartsWith("Ultra", expected);
        Assert.EndsWith("Max", expected);
    }

    [Fact]
    public void A_bigger_old_plan_is_named_first()
    {
        var cost = new StatsCostView(Prices());
        var expected = Loc.Format("Stats.Forecast.VsCurrent", "Max", Ratio(3.0), "Ultra");

        Assert.Equal(expected, StatsViewModel.BuildForecastProvider(OldMax(6_000), cost, Loc, CurrentUltra()).Month!.CompareText);
        Assert.Equal(expected, StatsViewModel.BuildForecastProvider(CurrentUltra(), cost, Loc, OldMax(6_000)).Month!.CompareText);
    }

    [Fact]
    public void One_plan_or_nearly_equal_capacity_shows_no_capacity_sentence()
    {
        var cost = new StatsCostView(Prices());

        Assert.False(StatsViewModel.BuildForecastProvider(CurrentUltra(), cost, Loc).HasVsCurrent);
        Assert.False(StatsViewModel.BuildForecastProvider(CurrentUltra(), cost, Loc).Month!.HasCompare);
        Assert.False(StatsViewModel.BuildForecastProvider(OldMax(2_000), cost, Loc, CurrentUltra()).HasVsCurrent);
        Assert.False(StatsViewModel.BuildForecastProvider(OldMax(1_960), cost, Loc, CurrentUltra()).HasVsCurrent);
        Assert.True(StatsViewModel.BuildForecastProvider(OldMax(1_900), cost, Loc, CurrentUltra()).HasVsCurrent);
    }

    [Fact]
    public void An_old_plan_names_the_price_difference_to_the_current_one_but_the_current_plan_does_not()
    {
        var cost = new StatsCostView(Prices());

        var old = StatsViewModel.BuildForecastProvider(OldMax(), cost, Loc, CurrentUltra());

        Assert.False(old.IsCurrent);
        Assert.True(old.Month!.HasPriceDiff);
        Assert.Contains("Ultra", old.Month.PriceDiffText);
        Assert.Contains("100", old.Month.PriceDiffText);
        Assert.False(StatsViewModel.BuildForecastProvider(CurrentUltra(), cost, Loc, OldMax()).Month!.HasPriceDiff);
    }

    [Fact]
    public async Task One_provider_shows_no_button_row()
    {
        var (viewModel, directory) = await CreateAsync(100);
        using (directory)
        {
            Assert.Single(viewModel.ForecastButtons);
            Assert.False(viewModel.HasForecastChoice);
            Assert.Equal("claude", viewModel.SelectedForecastProvider);
        }
    }

    [Fact]
    public async Task Two_providers_show_the_buttons_and_the_first_one_by_default()
    {
        var (viewModel, directory) = await CreateAsync(100, withCodex: true);
        using (directory)
        {
            Assert.True(viewModel.HasForecastChoice);
            Assert.Equal(["claude", "codex"], viewModel.ForecastButtons.Select(button => button.ProviderId));
            Assert.Equal("claude", viewModel.SelectedForecastProvider);
            Assert.Equal(["claude"], viewModel.ShownForecast.Select(provider => provider.ProviderId));
            Assert.Equal([true, false], viewModel.ForecastButtons.Select(button => button.IsChecked));
        }
    }

    [Fact]
    public async Task A_picked_provider_is_shown_and_kept_while_the_window_stays_open()
    {
        var (viewModel, directory) = await CreateAsync(100, withCodex: true);
        using (directory)
        {
            viewModel.ForecastButtons[1].IsChecked = true;
            Assert.Equal("codex", viewModel.SelectedForecastProvider);
            Assert.Equal(["codex"], viewModel.ShownForecast.Select(provider => provider.ProviderId));
            Assert.Equal([false, true], viewModel.ForecastButtons.Select(button => button.IsChecked));

            // A redraw (range change) keeps the pick.
            await viewModel.SetRangeCommand.ExecuteAsync("ThisMonth");
            await viewModel.ForecastRefreshForTest;
            Assert.Equal("codex", viewModel.SelectedForecastProvider);
        }
    }

    [Fact]
    public async Task The_single_provider_of_the_filter_is_shown_when_nothing_was_picked()
    {
        var (viewModel, directory) = await CreateAsync(100, withCodex: true);
        using (directory)
        {
            viewModel.SetProviderCommand.Execute("codex");
            await viewModel.LastRebuild;
            await viewModel.ForecastRefreshForTest;
            Assert.Equal("codex", viewModel.SelectedForecastProvider);
            Assert.Single(viewModel.ForecastButtons);
            Assert.False(viewModel.HasForecastChoice);

            viewModel.SetProviderCommand.Execute("");
            await viewModel.LastRebuild;
            await viewModel.ForecastRefreshForTest;
            Assert.Equal("claude", viewModel.SelectedForecastProvider);
            Assert.True(viewModel.HasForecastChoice);
        }
    }

    [Fact]
    public async Task A_pick_beats_the_filter()
    {
        var (viewModel, directory) = await CreateAsync(100, withCodex: true);
        using (directory)
        {
            viewModel.ForecastButtons[0].IsChecked = true;
            viewModel.SetProviderCommand.Execute("claude,codex");
            await viewModel.LastRebuild;
            await viewModel.ForecastRefreshForTest;
            viewModel.ForecastButtons[1].IsChecked = true;
            Assert.Equal("codex", viewModel.SelectedForecastProvider);
        }
    }

    [Fact]
    public async Task The_provider_filter_applies_and_hides_the_section_when_it_excludes_every_forecast()
    {
        var (viewModel, directory) = await CreateAsync(100);
        using (directory)
        {
            viewModel.SetProviderCommand.Execute("gemini");
            await viewModel.LastRebuild;
            await viewModel.ForecastRefreshForTest;
            Assert.False(viewModel.HasForecast);

            viewModel.SetProviderCommand.Execute("claude");
            await viewModel.LastRebuild;
            await viewModel.ForecastRefreshForTest;
            Assert.True(viewModel.HasForecast);

            viewModel.SetProviderCommand.Execute("");
            await viewModel.LastRebuild;
            await viewModel.ForecastRefreshForTest;
            Assert.True(viewModel.HasForecast);
        }
    }

    [Fact]
    public async Task The_time_range_does_not_change_the_forecast()
    {
        var (viewModel, directory) = await CreateAsync(100);
        using (directory)
        {
            var before = Assert.Single(viewModel.ForecastProviders).Windows.Select(window => window.CapacityText).ToList();
            await viewModel.SetRangeCommand.ExecuteAsync("ThisMonth");
            await viewModel.ForecastRefreshForTest;
            Assert.Equal(before, Assert.Single(viewModel.ForecastProviders).Windows.Select(window => window.CapacityText));
        }
    }

    [Fact]
    public async Task An_account_key_seam_that_throws_falls_back_to_the_providers_own_history()
    {
        var (viewModel, directory) = await CreateAsync(100, id => throw new InvalidOperationException("collection modified"));
        using (directory)
            Assert.Single(viewModel.ForecastProviders);
    }

    [Fact]
    public void The_average_fills_the_gauge_to_the_average_peak_and_is_labelled()
    {
        var forecast = Forecast(null, Window(Total(172_000), average: new ForecastAverage(9, 2_150_000, 10.0)), plan: null);
        var window = Assert.Single(StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Windows);

        Assert.True(window.HasData);
        Assert.Equal(0.10, window.AverageFraction, 6);
        Assert.True(window.HasAverage);
        Assert.Contains(Short(2_150_000), window.AverageText);
        Assert.Contains("10", window.AverageText);
        Assert.Equal(Loc.Format("Stats.Forecast.Capacity", Short(17_200_000)), window.CapacityText);
    }

    [Fact]
    public void An_average_above_the_capacity_shows_its_own_share_of_it_instead_of_the_smaller_peak()
    {
        var forecast = Forecast(null, Window(Total(172_000), average: new ForecastAverage(4, 18_060_000, 98.0)), plan: null);
        var window = Assert.Single(StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Windows);

        Assert.Equal(1.0, window.AverageFraction, 6);
        Assert.Contains("105", window.AverageText);
        Assert.DoesNotContain("98", window.AverageText);
    }

    [Fact]
    public void No_average_gives_an_empty_gauge_and_no_label()
    {
        var forecast = Forecast(null, Window(Total(172_000)));
        var window = Assert.Single(StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Windows);

        Assert.Equal(0, window.AverageFraction);
        Assert.False(window.HasAverage);
    }

    [Fact]
    public void An_average_above_the_window_is_capped_at_a_full_gauge()
    {
        var forecast = Forecast(null, Window(Total(172_000), average: new ForecastAverage(3, 1_000, 140.0)));
        var window = Assert.Single(StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Windows);
        Assert.Equal(1.0, window.AverageFraction);
    }

    [Fact]
    public void Model_bars_are_relative_to_the_longest_model()
    {
        var items = new List<PerPercentItem>
        {
            new("Opus 4.8", false, 1_050_000),
            new("Sonnet 4.5", false, 2_100_000),
            new("", true, 525_000),
        };
        var perModel = new PerPercentResult(PerPercentStatus.PerModel, 14, items, 0, 800_000);
        var forecast = Forecast(null, Window(perModel));
        var window = Assert.Single(StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Windows);

        Assert.True(window.HasModels);
        Assert.False(window.IsAllModels);
        Assert.Equal(Loc["Stats.Forecast.ModelsCaption"], window.ModelsCaption);
        Assert.Equal([0.5, 1.0, 0.25], window.Models.Select(bar => bar.Fraction));
        Assert.Equal("Opus 4.8 · " + Short(105_000_000), window.Models[0].Label);
        Assert.Contains(Loc["Stats.Other"], window.Models[2].Label);
    }

    [Fact]
    public void A_single_total_has_no_model_bars_and_says_all_models_together()
    {
        var forecast = Forecast(null, Window(Total(172_000)));
        var window = Assert.Single(StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Windows);

        Assert.False(window.HasModels);
        Assert.True(window.IsAllModels);
        Assert.Equal(Loc["Stats.Forecast.AllModels"], window.ModelsCaption);
    }

    [Theory]
    [InlineData("pl", 2, "Szacunek na podstawie danych o zużyciu za 2 godziny.")]
    [InlineData("pl", 5, "Szacunek na podstawie danych o zużyciu za 5 godzin.")]
    [InlineData("pl", 12, "Szacunek na podstawie danych o zużyciu za 12 godzin.")]
    [InlineData("pl", 22, "Szacunek na podstawie danych o zużyciu za 22 godziny.")]
    [InlineData("en", 22, "Estimate from 22 hours ")]
    public void The_per_percent_tip_names_the_interval_count_in_the_form_its_language_needs(string language, int intervals, string expectedStart)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Loc.SetLanguage(language);
        try
        {
            var result = new PerPercentResult(PerPercentStatus.Total, intervals, [], 5_000, 172_000);
            var window = Assert.Single(StatsViewModel.BuildForecastProvider(
                Forecast(null, Window(result)), new StatsCostView(Prices()), Loc).Windows);
            Assert.StartsWith(expectedStart, window.ToolTip);
        }
        finally
        {
            Loc.SetLanguage("de");
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void A_window_with_too_few_intervals_shows_only_the_message()
    {
        var forecast = Forecast(null, Window(PerPercentResult.TooFew(3), average: new ForecastAverage(2, 1_000, 5.0)));
        var window = Assert.Single(StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Windows);

        Assert.False(window.HasData);
        Assert.Equal(Loc["Stats.Forecast.TooFew"], window.CapacityText);
        Assert.False(window.HasApi);
        Assert.False(window.HasAverage);
        Assert.Equal(0, window.AverageFraction);
        Assert.Empty(window.Models);
    }

    [Fact]
    public void The_month_card_shows_the_ratio_and_the_plan_with_its_price_and_source()
    {
        var forecast = Forecast(Window(Total(172_000)), Window(Total(1_050_000)), api: 4832, plan: 100, plans: "Max");
        var provider = StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc);

        Assert.All(provider.Windows, window => Assert.True(window.HasApi));
        var month = Assert.IsType<StatsForecastMonthViewModel>(provider.Month);
        Assert.True(month.HasPlan);
        Assert.True(month.HasRatio);
        Assert.StartsWith("Max ", month.PlanText);
        Assert.Contains("100", month.PlanText);
        Assert.Contains("example.com", month.PlanToolTip);
        Assert.Contains(new DateOnly(2026, 10, 31).ToString("d", CultureInfo.CurrentCulture), month.PlanToolTip);
        Assert.Equal((4832 / 100.0).ToString("0.0", CultureInfo.CurrentCulture) + "×", month.RatioText);
        Assert.Equal(Loc["Stats.Forecast.RatioCaption"], month.RatioCaption);
        Assert.Contains("4,832", month.ApiText);
    }

    [Fact]
    public void In_euros_a_dollar_price_shows_converted_with_vat_and_the_ratio_stays_net()
    {
        var forecast = Forecast(Window(Total(172_000)), api: 4832, plan: 100, plans: "Max");
        var service = Prices(currency: CostCurrency.Eur);
        service.Rate.Set(1.2, DateTimeOffset.UtcNow, persist: false);
        var month = Assert.IsType<StatsForecastMonthViewModel>(
            StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(service), Loc).Month);

        // 100 dollars net are 83.33 euros net, 99.17 euros with 19 % VAT.
        Assert.Contains(99.17.ToString("0.00", CultureInfo.CurrentCulture), month.PlanText);
        Assert.Contains("\u20ac", month.PlanText);
        Assert.Contains(Loc["Tip.Stats.Forecast.PlanPriceConverted"], month.PlanToolTip);
        Assert.Contains(Loc["Tip.Stats.Forecast.PlanPriceTaxExcluded"], month.PlanToolTip);
        Assert.Equal((4832 / 100.0).ToString("0.0", CultureInfo.CurrentCulture) + "\u00d7", month.RatioText);
    }

    [Fact]
    public void A_euro_price_with_vat_shows_as_advertised_and_compares_without_vat()
    {
        var price = new PlanPrice("Pro", 21.99, "EUR", true, "https://example.com/plans", new DateOnly(2026, 10, 31));
        var forecast = new ProviderForecast("gemini", Window(Total(172_000)), null, ["Pro"], 1, 100, [price]);
        var service = Prices(currency: CostCurrency.Eur);
        service.Rate.Set(1.2, DateTimeOffset.UtcNow, persist: false);
        var month = Assert.IsType<StatsForecastMonthViewModel>(
            StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(service), Loc).Month);

        Assert.Contains(21.99.ToString("0.00", CultureInfo.CurrentCulture), month.PlanText);
        Assert.Contains(Loc["Tip.Stats.Forecast.PlanPriceTaxIncluded"], month.PlanToolTip);
        Assert.DoesNotContain(Loc["Tip.Stats.Forecast.PlanPriceConverted"], month.PlanToolTip);
        Assert.Equal((100 / (21.99 / 1.19 * 1.2)).ToString("0.0", CultureInfo.CurrentCulture) + "\u00d7", month.RatioText);
    }

    [Fact]
    public void A_plan_dearer_than_its_api_value_gives_a_ratio_below_one()
    {
        var forecast = Forecast(Window(Total(172_000)), api: 50, plan: 200);
        var month = Assert.IsType<StatsForecastMonthViewModel>(
            StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Month);

        Assert.Equal(0.25.ToString("0.0", CultureInfo.CurrentCulture) + "×", month.RatioText);
    }

    [Fact]
    public void Without_a_plan_price_there_is_no_plan_line_and_no_ratio()
    {
        var forecast = Forecast(Window(Total(172_000)), api: 4832, plan: null);
        var month = Assert.IsType<StatsForecastMonthViewModel>(
            StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices()), Loc).Month);

        Assert.False(month.HasPlan);
        Assert.False(month.HasRatio);
        Assert.False(month.HasSide);
    }

    [Fact]
    public void With_cost_off_there_is_no_money_and_no_month_card()
    {
        var forecast = Forecast(Window(Total(172_000)), Window(Total(1_050_000)));
        var provider = StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(Prices(enabled: false)), Loc);

        Assert.Null(provider.Month);
        Assert.False(provider.HasMonth);
        Assert.All(provider.Windows, window =>
        {
            Assert.True(window.HasData);
            Assert.False(window.HasApi);
        });
    }

    [Fact]
    public void In_pounds_the_dollar_price_converts_through_the_euro_with_vat()
    {
        var forecast = Forecast(Window(Total(172_000)), api: 4832, plan: 100, plans: "Max");
        var service = Prices(currency: CostCurrency.Gbp);
        service.Rate.Set(new Dictionary<string, double> { ["USD"] = 1.2, ["GBP"] = 0.85 }, DateTimeOffset.UtcNow, persist: false);
        var month = Assert.IsType<StatsForecastMonthViewModel>(
            StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(service), Loc).Month);

        // 100 dollars net are 83.33 euros net, 99.17 euros with 19 % VAT, 84.29 pounds.
        Assert.Contains(84.29.ToString("0.00", CultureInfo.CurrentCulture), month.PlanText);
        Assert.Contains("£", month.PlanText);
        Assert.Contains(Loc["Tip.Stats.Forecast.PlanPriceConverted"], month.PlanToolTip);
        Assert.Equal((4832 / 100.0).ToString("0.0", CultureInfo.CurrentCulture) + "×", month.RatioText);
    }

    [Fact]
    public void Without_the_rate_of_the_chosen_currency_the_plan_shows_in_dollars()
    {
        var forecast = Forecast(Window(Total(172_000)), api: 4832, plan: 100, plans: "Max");
        var service = Prices(currency: CostCurrency.Gbp);
        service.Rate.Set(1.2, DateTimeOffset.UtcNow, persist: false);
        var month = Assert.IsType<StatsForecastMonthViewModel>(
            StatsViewModel.BuildForecastProvider(forecast, new StatsCostView(service), Loc).Month);

        Assert.Contains("$", month.PlanText);
        Assert.DoesNotContain("£", month.PlanText);
    }
}
