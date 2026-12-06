using System.Globalization;
using System.Windows.Media;
using AiUsage.Services;
using AiUsage.Stats;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// <see cref="StatsViewModel"/>'s own logic, as opposed to <see cref="StatsWindowTests"/> (the
/// window's visual tree) or <see cref="StatsAggregatorTests"/> (the pure grouping math). First test
/// class for this view model - later items in Batch BC add to it rather than creating a second one.
/// Its date texts follow the global UI language, which other shared-state tests switch.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class StatsViewModelTests
{
    // a provider without local token counts (Cursor, Copilot) is dropped entirely
    // from the provider row list instead of showing an explanatory "no local data" sentence.
    [Fact]
    public void A_provider_without_local_token_counts_creates_no_row()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-no-local-data");
        var store = new StatsStore(dataDir);
        store.AddDelta([
            new StatsRecord("claude", DateOnly.FromDateTime(DateTime.UtcNow), "modelA", "projA", 1000, 500, 200, 100),
        ]);

        var viewModel = StatsVm.Create(store);

        Assert.DoesNotContain(viewModel.ProviderRows, row => row.DisplayName.Contains("Cursor", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(viewModel.ProviderRows, row => row.DisplayName.Contains("Copilot", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ProviderCoverage.IndexedProviderIds.Count, viewModel.ProviderRows.Count);
    }

    // The "share per provider" donut names only providers this machine can count tokens for, an idle
    // one included; Gemini and Copilot keep no local token count and are not listed.
    [Fact]
    public void ProviderShareSlicesListOnlyCountableProvidersEvenAtZero()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-provider-share-all");
        var store = new StatsStore(dataDir);
        store.AddDelta([
            new StatsRecord("claude", DateOnly.FromDateTime(DateTime.UtcNow), "modelA", "projA", 1000, 500, 0, 0),
        ]);

        var viewModel = StatsVm.Create(store);

        Assert.Equal(["claude", "codex", "gemini"], viewModel.ProviderShareSlices.Select(slice => slice.ProviderId).ToArray());
        Assert.All(viewModel.ProviderShareSlices, slice => Assert.Null(slice.LegendText));
    }

    /// <summary>"The whole history" has no lower bound, and the by-day chart fills every empty day
    /// in its range with a zero bar. Taken literally that is one bar per day since the year 1, about
    /// 740,000 of them - the window stopped answering while it built them and then gave up. The
    /// first day actually stored is the first one worth a bar.</summary>
    [Fact]
    public void TheWholeHistoryStartsAtTheEarliestStoredDayRatherThanAtTheStartOfTheCalendar()
    {
        var today = new DateOnly(2026, 9, 19);
        var earliest = new DateOnly(2026, 9, 1);
        var records = new List<StatsRecord>
        {
            new("claude", earliest, "model", "project", 1, 1, 0, 0),
            new("claude", today, "model", "project", 1, 1, 0, 0),
        };

        var start = StatsViewModel.GapFillStart(StatsViewModel.RangeStart("All", today), records, today);

        Assert.Equal(earliest, start);
    }

    [Fact]
    public void AnEmptyWholeHistoryFallsBackToTodayRatherThanToTheStartOfTheCalendar()
    {
        var today = new DateOnly(2026, 9, 19);

        var start = StatsViewModel.GapFillStart(StatsViewModel.RangeStart("All", today), [], today);

        Assert.Equal(today, start);
    }

    [Fact]
    public void ANamedPeriodKeepsItsOwnStartSoAnEmptyWeekStillDrawsSevenBars()
    {
        var today = new DateOnly(2026, 9, 19);
        var from = StatsViewModel.RangeStart("Week", today);

        var start = StatsViewModel.GapFillStart(from, [], today);

        Assert.Equal(from, start);
    }

    // The fifth figure card shows an em dash rather than a division by zero when the selected
    // period has no active day at all.
    [Fact]
    public void PerActiveDayFigureTextShowsAnEmDashWhenThePeriodHasNoActiveDay()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-no-active-day");
        var store = new StatsStore(dataDir);

        var viewModel = StatsVm.Create(store);

        Assert.Equal("–", viewModel.PerActiveDayFigureText);
    }

    [Fact]
    public async Task PerActiveDayCardHidesWhenEveryDayWasActive()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-all-days-active");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("codex", today.AddDays(-1), "modelA", "projA", 100, 50, 0, 0),
            new StatsRecord("codex", today, "modelA", "projA", 100, 50, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        await viewModel.RecomputeAsync();

        Assert.False(viewModel.ShowPerActiveDay);
        Assert.Equal(4, viewModel.FigureCardColumns);
    }

    [Fact]
    public async Task PerActiveDayCardShowsWithAnIdleDay()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-idle-day");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("codex", today.AddDays(-2), "modelA", "projA", 100, 50, 0, 0),
            new StatsRecord("codex", today, "modelA", "projA", 100, 50, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        await viewModel.RecomputeAsync();

        Assert.True(viewModel.ShowPerActiveDay);
        Assert.Equal(5, viewModel.FigureCardColumns);
    }

    // The loading hint hangs off IsLoading rather than a window-side call before/after
    // RecomputeAsync, and the bound collections it guards must each settle exactly once per run -
    // not flicker through an empty state on the way - or the chart and table would visibly jump
    // twice for one period change instead of updating once.
    [Fact]
    public async Task RecomputeAsyncSetsEachBoundCollectionExactlyOnceWithoutFlashingTheLoadingState()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-recompute-async");
        var store = new StatsStore(dataDir);
        store.AddDelta([
            new StatsRecord("claude", DateOnly.FromDateTime(DateTime.UtcNow), "modelA", "projA", 100, 50, 0, 0),
        ]);
        // The default delay is a wall-clock budget; on a loaded machine a quick run can outlast it, so
        // the test pushes the delay out of reach and asserts the ordering, not the speed.
        var viewModel = StatsVm.Create(store, vm => vm.LoadingDelay = TimeSpan.FromMinutes(10));

        var loadingStates = new List<bool>();
        var barsChanges = 0;
        var rowsChanges = 0;
        viewModel.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(StatsViewModel.IsLoading):
                    loadingStates.Add(viewModel.IsLoading);
                    break;
                case nameof(StatsViewModel.Bars):
                    barsChanges++;
                    break;
                case nameof(StatsViewModel.Rows):
                    rowsChanges++;
                    break;
            }
        };

        await viewModel.RecomputeAsync();

        Assert.Empty(loadingStates); // a quick run never shows the loading state
        Assert.False(viewModel.IsLoading);
        Assert.Equal(1, barsChanges);
        Assert.Equal(1, rowsChanges);
    }

    [Fact]
    public async Task ASlowRecomputeShowsTheLoadingStateOnlyAfterTheDelayAndClearsItAtTheEnd()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-slow-run");
        var viewModel = StatsVm.Create(new StatsStore(dataDir), vm => vm.LoadingDelay = TimeSpan.FromMilliseconds(20));
        viewModel.LoadRecords = () =>
        {
            Thread.Sleep(400);
            return [];
        };
        var loadingStates = new List<bool>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(StatsViewModel.IsLoading))
                lock (loadingStates)
                    loadingStates.Add(viewModel.IsLoading);
        };

        await viewModel.RecomputeAsync();

        Assert.Equal([true, false], loadingStates);
    }

    [Fact]
    public async Task OfTwoOverlappingRunsTheNewestOneKeepsItsResult()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-overlap");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));
        using var releaseFirst = new ManualResetEventSlim();
        var calls = 0;
        viewModel.LoadRecords = () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                releaseFirst.Wait(TimeSpan.FromSeconds(10));
                return [];
            }

            return [new StatsRecord("claude", DateOnly.FromDateTime(DateTime.UtcNow), "modelA", "projA", 100, 50, 0, 0)];
        };

        var first = viewModel.RecomputeAsync();
        while (Volatile.Read(ref calls) < 1)
            await Task.Delay(5);
        await viewModel.RecomputeAsync();
        var rowsAfterSecond = viewModel.Rows.Count;
        releaseFirst.Set();
        await first;

        Assert.True(rowsAfterSecond > 0);
        Assert.Equal(rowsAfterSecond, viewModel.Rows.Count); // the older, empty result did not overwrite it
        Assert.False(viewModel.IsLoading);
    }

    [Fact]
    public async Task Two_quick_range_picks_leave_the_state_of_the_second()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-quick-picks");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 100, 0, 0, 0),
            new StatsRecord("claude", today.AddDays(-20), "modelA", "projA", 900, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);
        await viewModel.SetRangeCommand.ExecuteAsync("Year");
        Assert.Equal(1000, viewModel.PeriodTotalRaw);

        var month = viewModel.SetRangeCommand.ExecuteAsync("Month");
        var week = viewModel.SetRangeCommand.ExecuteAsync("Week");
        await Task.WhenAll(month, week);

        Assert.Equal("Week", viewModel.SelectedRange);
        Assert.Equal(100, viewModel.PeriodTotalRaw);
        Assert.Equal(viewModel.PeriodTotalRaw, viewModel.DailyTotalsSeries.Sum());
    }

    [Fact]
    public async Task ProjectGroupingBundlesAllButTheTenLargestProjectsIntoOneBarButKeepsEveryTableRow()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-project-bundle");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta(Enumerable.Range(1, 25)
            .Select(i => new StatsRecord("claude", today, "modelA", $"proj{i:00}", i * 100, 0, 0, 0))
            .ToList());
        var viewModel = StatsVm.Create(store);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Project);

        Assert.Equal(11, viewModel.Bars.Count);
        var other = viewModel.Bars[^1];
        Assert.Equal(StatsViewModel.OtherProjectsColorKey, other.ColorProviderId);
        Assert.Equal(Enumerable.Range(1, 15).Sum(i => i * 100L), other.StackedValues.Sum());
        Assert.Contains("15", other.ExtraTooltipLine);
        Assert.All(viewModel.Bars.Take(10), bar => Assert.Null(bar.ExtraTooltipLine));
        Assert.Equal(25, viewModel.Rows.Count);
    }

    [Fact]
    public async Task ProjectGroupingWithElevenProjectsKeepsEveryBarOnItsOwn()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-project-eleven");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta(Enumerable.Range(1, 11)
            .Select(i => new StatsRecord("claude", today, "modelA", $"proj{i:00}", i * 100, 0, 0, 0))
            .ToList());
        var viewModel = StatsVm.Create(store);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Project);

        Assert.Equal(11, viewModel.Bars.Count);
        Assert.DoesNotContain(viewModel.Bars, bar => bar.ColorProviderId == StatsViewModel.OtherProjectsColorKey);
    }

    /// <summary>The month grid's own day list stacks every provider that wrote a record for a given
    /// day, not just whichever one happens to lead it - a day Codex actually out-used Claude on
    /// names Codex as the leader, and both providers' own totals still show up in
    /// <see cref="Views.Controls.StatsMonthGrid.DayValue.ByProvider"/> for the tooltip.</summary>
    [Fact]
    public void MonthGridDaysCarryEveryProviderThatWroteARecordThatDayNotJustTheLeader()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-monthgrid-multi-provider");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var yesterday = today.AddDays(-1);
        store.AddDelta([
            new StatsRecord("claude", yesterday, "modelA", "projA", 100, 0, 0, 0),
            new StatsRecord("codex", yesterday, "modelB", "projB", 900, 0, 0, 0),
            new StatsRecord("claude", today, "modelA", "projA", 50, 0, 0, 0),
        ]);

        var viewModel = StatsVm.Create(store);

        var yesterdayValue = Assert.Single(viewModel.MonthGridDays, day => day.Day == yesterday);
        Assert.Equal("codex", yesterdayValue.ByProvider![0].ProviderId); // Codex out-used Claude that day, so it sorts first
        Assert.Equal("codex", yesterdayValue.LeaderProviderId);
        Assert.Equal(1000, yesterdayValue.Total);
        Assert.NotNull(yesterdayValue.ByProvider);
        Assert.Equal(2, yesterdayValue.ByProvider!.Count);
        Assert.Contains(yesterdayValue.ByProvider, entry => entry.ProviderId == "claude" && entry.Total == 100);
        Assert.Contains(yesterdayValue.ByProvider, entry => entry.ProviderId == "codex" && entry.Total == 900);

        var todayValue = Assert.Single(viewModel.MonthGridDays, day => day.Day == today);
        Assert.Equal("claude", todayValue.ByProvider![0].ProviderId);
        Assert.Equal("claude", todayValue.LeaderProviderId);
        Assert.Single(todayValue.ByProvider!);
    }

    // The grid always covers the last twelve months up to today, regardless of which range the
    // header selector is set to - only the range-filtered charts and table follow that selector.
    [Fact]
    public void MonthGridSpansTheLastTwelveMonthsUpToToday()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-monthgrid-year-span");
        var store = new StatsStore(dataDir);
        var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = "Month");
        viewModel.Recompute();

        var today = DateOnly.FromDateTime(DateTime.Now);
        var expectedStart = new DateOnly(today.Year, today.Month, 1).AddMonths(-11);
        Assert.Equal(expectedStart, viewModel.MonthGridRangeStart);
        Assert.Equal(today, viewModel.MonthGridRangeEnd);
        Assert.Equal(today.DayNumber - expectedStart.DayNumber + 1, viewModel.MonthGridDays.Count);
    }

    private static StatsViewModel MonthGridVm(string name, out DateOnly oldRecordDay)
    {
        var dataDir = TestPaths.CreateDisposableDirectory(name);
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        oldRecordDay = today.AddDays(-900);
        var records = new List<StatsRecord> { new("claude", oldRecordDay, "m", "p", 5_000, 0, 0, 0) };
        for (var i = 0; i < 40; i++)
            records.Add(new StatsRecord("claude", today.AddDays(-i), "m", "p", 100 + i * 10, 0, 0, 0));
        store.AddDelta(records);
        return StatsVm.Create(store);
    }

    [Fact]
    public void MonthGridReachesBeforeTheTwelveMonthsOnAWideWindowAndNotOnANarrowOne()
    {
        var viewModel = MonthGridVm("stats-viewmodel-monthgrid-wide", out var old);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var twelveMonths = new DateOnly(today.Year, today.Month, 1).AddMonths(-11);

        viewModel.MonthGridAvailableWidth = 400;
        Assert.Equal(twelveMonths, viewModel.MonthGridRangeStart);

        viewModel.MonthGridAvailableWidth = 22 + 150 * 14 - 3;
        Assert.True(viewModel.MonthGridRangeStart < twelveMonths);
        Assert.Equal(StatsAggregator.WeekStart(today, viewModel.MonthGridFirstDay).AddDays(-149 * 7), viewModel.MonthGridRangeStart);
        Assert.Equal(today, viewModel.MonthGridRangeEnd);
        Assert.Equal(viewModel.MonthGridRangeEnd.DayNumber - viewModel.MonthGridRangeStart.DayNumber + 1, viewModel.MonthGridDays.Count);
        Assert.Contains(viewModel.MonthGridDays, day => day.Day == old && day.Total == 5_000);

        viewModel.MonthGridAvailableWidth = 400;
        Assert.Equal(twelveMonths, viewModel.MonthGridRangeStart);
    }

    [Fact]
    public void MonthGridColorScaleDoesNotShiftWhenTheWindowIsResized()
    {
        var viewModel = MonthGridVm("stats-viewmodel-monthgrid-scale", out _);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var fixedDayTotal = 100 + 5 * 10;

        viewModel.MonthGridAvailableWidth = 400;
        var narrowScale = viewModel.MonthGridColorScale;
        var narrowStep = AiUsage.Views.Controls.StatsMonthGrid.QuantileStep(fixedDayTotal, narrowScale);
        viewModel.MonthGridAvailableWidth = 22 + 150 * 14 - 3;
        var wideScale = viewModel.MonthGridColorScale;

        Assert.Equal(41, wideScale.Count); // 40 recent days plus the old one, whole history
        Assert.Equal(narrowScale, wideScale);
        Assert.Equal(narrowStep, AiUsage.Views.Controls.StatsMonthGrid.QuantileStep(fixedDayTotal, wideScale));
        Assert.Equal(today, viewModel.MonthGridToday);
    }

    // A record from outside the selected range (here: the first day of the twelve-month span,
    // months before the selected 30-day "Month" range starts) is still part of the grid, since the
    // grid ignores the range selector entirely.
    [Fact]
    public void MonthGridIncludesARecordFromOutsideTheSelectedRangeAsLongAsItIsWithinTheTwelveMonths()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-monthgrid-outside-range");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var spanStart = new DateOnly(today.Year, today.Month, 1).AddMonths(-11);
        store.AddDelta([new StatsRecord("claude", spanStart, "modelA", "projA", 500, 0, 0, 0)]);

        var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = "Month");
        viewModel.Recompute();

        var firstDay = Assert.Single(viewModel.MonthGridDays, day => day.Day == spanStart);
        Assert.Equal(500, firstDay.Total);
        Assert.Equal("claude", firstDay.LeaderProviderId);
    }

    [Theory]
    [InlineData("Week", -6)]
    [InlineData("Month", -29)]
    public void MonthGridHighlightFollowsTheSelectedPeriod(string range, int startOffsetDays)
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-monthgrid-highlight-" + range);
        var viewModel = StatsVm.Create(new StatsStore(dataDir), vm => vm.SelectedRange = range);
        viewModel.Recompute();

        var today = DateOnly.FromDateTime(DateTime.Now);
        Assert.Equal(today.AddDays(startOffsetDays), viewModel.MonthGridHighlightStart);
        Assert.Equal(today, viewModel.MonthGridHighlightEnd);
    }

    [Fact]
    public void MonthGridHighlightIsNoneForTheWholeHistory()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-monthgrid-highlight-all");
        var viewModel = StatsVm.Create(new StatsStore(dataDir), vm => vm.SelectedRange = "All");
        viewModel.Recompute();

        Assert.Null(viewModel.MonthGridHighlightStart);
        Assert.Null(viewModel.MonthGridHighlightEnd);
    }

    [Fact]
    public void MonthGridHighlightIsNoneWhenThePeriodCoversTheWholeGrid()
    {
        var gridStart = new DateOnly(2026, 2, 1);
        var today = new DateOnly(2027, 1, 3);

        Assert.Equal((null, null), StatsViewModel.MonthGridHighlight(gridStart, today, gridStart, today));
        Assert.Equal((null, null), StatsViewModel.MonthGridHighlight(gridStart.AddDays(-5), today, gridStart, today));
        Assert.Equal((gridStart.AddDays(5), today), StatsViewModel.MonthGridHighlight(gridStart.AddDays(5), today, gridStart, today));
    }

    [Fact]
    public void ClosingTheDayDetailClearsTheSelection()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-close-day-detail");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));
        viewModel.Recompute();
        viewModel.ToggleSelectedDay(DateOnly.FromDateTime(DateTime.Now));
        Assert.True(viewModel.HasSelectedDay);
        Assert.Contains(AiUsage.Services.LocalizationService.Instance["Stats.DayDetail.Title"].Split("{0}")[0], viewModel.SelectedDayHeadText);

        viewModel.CloseDayDetailCommand.Execute(null);

        Assert.Null(viewModel.SelectedDay);
        Assert.False(viewModel.HasSelectedDay);
        Assert.Equal("", viewModel.SelectedDayHeadText);
    }

    private static StatsViewModel ViewModelWithRecordFrom(string dataDirName, int daysAgo, string range)
    {
        var dataDir = TestPaths.CreateDisposableDirectory(dataDirName);
        var store = new StatsStore(dataDir);
        var day = DateOnly.FromDateTime(DateTime.Now).AddDays(-daysAgo);
        store.AddDelta([new StatsRecord("claude", day, "modelA", "projA", 100, 0, 0, 0)]);
        var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = range);
        viewModel.Recompute();
        return viewModel;
    }

    [Fact]
    public void YearRangeAveragesOverTheDaysSinceTheFirstRecordedDay()
    {
        var viewModel = ViewModelWithRecordFrom("stats-vm-year-daycount", 94, "Year");

        Assert.Equal(95, viewModel.PeriodDayCountRaw);
        Assert.Equal("1", viewModel.PerDayFigureText);
    }

    [Theory]
    [InlineData("de-DE", @"^\p{L}+, \d{1,2}\. \p{L}+$")]
    [InlineData("en-US", @"^\p{L}+, \p{L}+ \d{1,2}$")]
    public void BusiestDayCardNamesWeekdayDayAndMonthWithoutAYear(string culture, string shape)
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        try
        {
            var viewModel = ViewModelWithRecordFrom("stats-vm-busiest-day-text-" + culture, 3, "Month");
            var day = DateOnly.FromDateTime(DateTime.Now).AddDays(-3);

            Assert.Equal(AiUsage.Services.DateLabels.WeekdayDayMonthShort(day, AiUsage.Services.LocalizationService.Instance.DisplayCulture), viewModel.BusiestDayDateText);
            Assert.Matches(shape, viewModel.BusiestDayDateText);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void WeekAndMonthRangesKeepTheirFixedLengthWhenDataIsOlderThanThePeriod()
    {
        Assert.Equal(7, ViewModelWithRecordFrom("stats-vm-week-daycount", 94, "Week").PeriodDayCountRaw);
        Assert.Equal(30, ViewModelWithRecordFrom("stats-vm-month-daycount", 94, "Month").PeriodDayCountRaw);
    }

    [Fact]
    public void ARangeLongerThanTheRecordedHistoryIsShortenedToIt()
    {
        Assert.Equal(4, ViewModelWithRecordFrom("stats-vm-week-short", 3, "Week").PeriodDayCountRaw);
    }

    [Fact]
    public async Task WeekGroupingKeepsEmptyWeeksBetweenUsedOnes()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-vm-week-grouping-gaps");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today.AddDays(-28), "modelA", "projA", 100, 0, 0, 0),
            new StatsRecord("claude", today, "modelA", "projA", 100, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = "Month");

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Week);

        Assert.InRange(viewModel.Bars.Count, 5, 6);
        Assert.Contains(viewModel.Bars, bar => bar.StackedValues.Sum() == 0);
        Assert.Equal(200, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
    }

    [Fact]
    public void YearRangeDrawsOneDailyBarPerDayOfTheWholeYear()
    {
        var viewModel = ViewModelWithRecordFrom("stats-vm-year-daily-bars", 94, "Year");

        Assert.False(viewModel.IsWeeklyPerDay);
        Assert.Equal(YearDayCount(), viewModel.Bars.Count);
        Assert.DoesNotContain("-W", viewModel.Bars[0].Label);
        Assert.Equal(100, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
        Assert.Contains(viewModel.Bars, bar => bar.StackedValues.Sum() == 0);
    }

    [Fact]
    public void ChangingTheRangeRefreshesTheChart()
    {
        var viewModel = ViewModelWithRecordFrom("stats-vm-chart-refresh", 94, "Week");
        var raised = new List<string?>();
        viewModel.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        viewModel.SelectedRange = "Year";
        viewModel.Recompute();

        Assert.Contains(nameof(StatsViewModel.Bars), raised);
        Assert.Equal(YearDayCount(), viewModel.Bars.Count);
    }

    [Fact]
    public void YearRangeKeepsOneBarAndOneTableRowPerDay()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-vm-year-table-days");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([new StatsRecord("claude", today.AddDays(-200), "modelA", "projA", 100, 0, 0, 0)]);
        var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = "Year");
        viewModel.Recompute();

        Assert.Equal(YearDayCount(), viewModel.Bars.Count);
        Assert.Equal(YearDayCount(), viewModel.Rows.Count);
    }

    [Fact]
    public void ChartTooltipFollowsTheGroupingAndTheWeeklyBundling()
    {
        var loc = AiUsage.Services.LocalizationService.Instance;
        var viewModel = ViewModelWithRecordFrom("stats-vm-chart-tooltip", 400, "All");
        Assert.Equal(loc["Tip.Stats.Chart.PerWeek"], viewModel.ChartTooltip);

        viewModel.SelectedRange = "Week";
        viewModel.Recompute();
        Assert.False(viewModel.IsWeeklyPerDay);
        Assert.Equal(loc["Tip.Stats.Chart.PerDay"], viewModel.ChartTooltip);

        viewModel.SetGroupingCommand.Execute(StatsGrouping.Weekday);
        Assert.Equal(loc["Tip.Stats.Chart.ByWeekday"], viewModel.ChartTooltip);
        viewModel.SetGroupingCommand.Execute(StatsGrouping.Hour);
        Assert.Equal(loc["Tip.Stats.Chart.ByHour"], viewModel.ChartTooltip);
        viewModel.SetGroupingCommand.Execute(StatsGrouping.Model);
        Assert.Equal("", viewModel.ChartTooltip);
    }

    [Fact]
    public void AllRangeSwitchesToWeeklyBarsOnlyBeyondAYear()
    {
        Assert.False(ViewModelWithRecordFrom("stats-vm-all-short", 10, "All").IsWeeklyPerDay);
        Assert.False(ViewModelWithRecordFrom("stats-vm-all-365", 364, "All").IsWeeklyPerDay);
        Assert.False(ViewModelWithRecordFrom("stats-vm-all-366", 365, "All").IsWeeklyPerDay);
        Assert.True(ViewModelWithRecordFrom("stats-vm-all-long", 400, "All").IsWeeklyPerDay);
    }

    [Fact]
    public async Task CustomRangeSwitchesToWeeklyBarsOnlyBeyondAYear()
    {
        var viewModel = ViewModelWithRecordFrom("stats-vm-custom-weekly", 400, "Month");
        var today = DateOnly.FromDateTime(DateTime.Now);

        await viewModel.SetCustomRange(today.AddDays(-365), today);
        Assert.False(viewModel.IsWeeklyPerDay);

        await viewModel.SetCustomRange(today.AddDays(-400), today);
        Assert.True(viewModel.IsWeeklyPerDay);
    }

    [Fact]
    public void AllRangeDailySeriesCoversTheWholePeriodSum()
    {
        var viewModel = ViewModelWithRecordFrom("stats-vm-series-all", 9, "All");

        Assert.Equal(10, viewModel.DailyTotalsSeries.Count);
        Assert.Equal(viewModel.PeriodTotalRaw, viewModel.DailyTotalsSeries.Sum());
        Assert.Equal(100, viewModel.DailyTotalsSeries.Sum());
    }

    [Fact]
    public void YearRangeDailySeriesCoversTheWholePeriodSum()
    {
        var viewModel = ViewModelWithRecordFrom("stats-vm-series-year", 94, "Year");

        Assert.Equal(95, viewModel.DailyTotalsSeries.Count);
        Assert.Equal(viewModel.PeriodTotalRaw, viewModel.DailyTotalsSeries.Sum());
        Assert.Equal(100, viewModel.DailyTotalsSeries.Sum());
    }

    [Fact]
    public void MiniChartBundlesALongSeriesIntoDailyAveragesThatFitTheWidth()
    {
        var values = Enumerable.Repeat(4L, 365).ToList();

        var bundled = AiUsage.Views.Controls.StatsFigureMiniChart.BundleDailyAverages(values, 150);

        Assert.InRange(bundled.Count, 1, 75);
        Assert.All(bundled, point => Assert.Equal(4.0, point, 6));
    }

    [Fact]
    public void MiniChartBundleAveragesInsteadOfSummingAndKeepsAShortSeriesAsIs()
    {
        var values = new long[] { 2, 4, 6, 8 };

        Assert.Equal(new[] { 2.0, 4.0, 6.0, 8.0 }, AiUsage.Views.Controls.StatsFigureMiniChart.BundleDailyAverages(values, 100));
        Assert.Equal(new[] { 3.0, 7.0 }, AiUsage.Views.Controls.StatsFigureMiniChart.BundleDailyAverages(values, 4));
    }

    [Fact]
    public void MiniChartAccentsTheBundleHoldingTheBusiestDayNotTheHighestAverage()
    {
        // 4 days per point at width 4 (two points): the spike day 0 sits in a bundle averaging 28,
        // the second bundle averages 40 - yet the busiest day is in the first.
        var values = new long[] { 100, 4, 4, 4, 40, 40, 40, 40 };

        Assert.Equal(0, AiUsage.Views.Controls.StatsFigureMiniChart.BusiestPointIndex(values, 4));
        Assert.Equal(new[] { 28.0, 40.0 }, AiUsage.Views.Controls.StatsFigureMiniChart.BundleDailyAverages(values, 4));
    }

    // MonthGridToday names the grid's own future-day cutoff - every day after it draws faded and
    // ignores clicks, per StatsMonthGrid.BuildColumns.
    [Fact]
    public void MonthGridTodayIsTodaysOwnLocalDate()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-monthgrid-today");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        Assert.Equal(DateOnly.FromDateTime(DateTime.Now), viewModel.MonthGridToday);
    }

    // The day-detail panel feeds four charts instead of four plain lists - the provider
    // breakdown a stacked share bar (raw ids + values, largest first, brushes resolved by the code
    // behind), model/project a "top projects"-style horizontal bar chart, and the hour breakdown a
    // real 24-column bar chart in chronological order (not sorted by size, unlike the other three).
    [Fact]
    public void ToggleSelectedDay_builds_the_provider_bar_largest_first()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-daydetail-provider");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 100, 0, 0, 0),
            new StatsRecord("codex", today, "modelB", "projB", 900, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        viewModel.ToggleSelectedDay(today);

        Assert.Equal(["codex", "claude"], viewModel.SelectedDayDetail.ProviderIds);
        Assert.Equal([900L, 100L], viewModel.SelectedDayDetail.ProviderValues);
    }

    [Fact]
    public async Task A_day_whose_project_colors_were_dropped_asks_for_them_again()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-dropped-colors");
        var store = new StatsStore(dataDir);
        var first = DateOnly.FromDateTime(DateTime.Now).AddDays(-90);
        var second = first.AddDays(1);
        store.AddDelta([
            new StatsRecord("claude", first, "modelA", "C:/Projects/One", 500, 0, 0, 0),
            new StatsRecord("claude", second, "modelA", "C:/Projects/Two", 300, 0, 0, 0),
        ]);
        using var gate = new ManualResetEventSlim();
        var calls = new List<string[]>();
        var viewModel = new StatsViewModel(store)
        {
            ProjectColorResolve = (folders, _) =>
            {
                int number;
                lock (calls)
                {
                    calls.Add([.. folders]);
                    number = calls.Count;
                }

                // The first request is still running when the second one starts and supersedes it.
                if (number == 1)
                    gate.Wait(TimeSpan.FromSeconds(10));
                return folders.ToDictionary(folder => folder, _ => new ProjectColorInfo(System.Windows.Media.Color.FromRgb(1, 2, 3), null));
            },
        };
        viewModel.Recompute();

        viewModel.SelectDay(first);
        var superseded = viewModel.LastProjectColorRefresh;
        viewModel.SelectDay(second);
        await viewModel.LastProjectColorRefresh;
        gate.Set();
        await superseded;
        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain(viewModel.ProjectColors.Keys, key => key.Contains("One", StringComparison.OrdinalIgnoreCase));

        // Back on the first day: its colors were never delivered, so they are requested once more.
        viewModel.SelectDay(first);
        await viewModel.LastProjectColorRefresh;

        Assert.Equal(3, calls.Count);
        Assert.Contains(calls[2], folder => folder.Contains("One", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(viewModel.ProjectColors.Keys, key => key.Contains("One", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Project_colors_are_cached_in_the_machine_local_cache_folder()
    {
        Assert.Equal(StartupProfile.CacheDirectory, StatsViewModel.ProjectColorsDirectoryFor(null));

        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-colors-cache");
        var store = new StatsStore(dataDir);
        store.AddDelta([new StatsRecord("claude", DateOnly.FromDateTime(DateTime.Now), "modelA", "C:/Projects/One", 500, 0, 0, 0)]);
        string? cachePath = null;
        var viewModel = new StatsViewModel(store)
        {
            ProjectColorResolve = (folders, path) =>
            {
                cachePath = path;
                return folders.ToDictionary(folder => folder, _ => new ProjectColorInfo(System.Windows.Media.Color.FromRgb(1, 2, 3), null));
            },
        };

        viewModel.Recompute();
        await viewModel.LastProjectColorRefresh;

        // A store pinned to a folder (every test) keeps the cache there, never in the real profile.
        Assert.Equal(Path.Combine(dataDir, "project-colors.json"), cachePath);
    }

    [Fact]
    public void A_project_color_file_in_the_roaming_data_folder_moves_to_the_cache_once()
    {
        using var legacy = TestPaths.CreateDisposableDirectory("stats-colors-legacy");
        using var cache = TestPaths.CreateDisposableDirectory("stats-colors-cache");
        var legacyFile = Path.Combine(legacy, "project-colors.json");
        var cacheFile = Path.Combine(cache, "inner", "project-colors.json");
        File.WriteAllText(legacyFile, "old");

        StatsViewModel.MoveLegacyProjectColors(legacyFile, cacheFile);

        Assert.False(File.Exists(legacyFile));
        Assert.Equal("old", File.ReadAllText(cacheFile));

        // A file already in the cache wins; the stale one in the data folder is only removed.
        File.WriteAllText(legacyFile, "older");
        StatsViewModel.MoveLegacyProjectColors(legacyFile, cacheFile);

        Assert.False(File.Exists(legacyFile));
        Assert.Equal("old", File.ReadAllText(cacheFile));

        // Nothing to move is not an error either.
        StatsViewModel.MoveLegacyProjectColors(legacyFile, cacheFile);
    }

    [Fact]
    public void A_day_picked_from_the_widget_survives_the_rebuild_that_follows()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-requested-day");
        var store = new StatsStore(dataDir);
        var day = DateOnly.FromDateTime(DateTime.Now).AddDays(-3);
        store.AddDelta([new StatsRecord("claude", day, "modelA", "projA", 500, 0, 0, 0)]);
        var viewModel = StatsVm.Create(store);

        viewModel.SelectDay(day);
        viewModel.Recompute();

        Assert.Equal(day, viewModel.SelectedDay);
        Assert.Equal([500L], viewModel.SelectedDayDetail.ProviderValues);

        viewModel.ToggleSelectedDay(day);
        viewModel.Recompute();

        Assert.Null(viewModel.SelectedDay);
    }

    [Fact]
    public void A_clicked_day_survives_an_index_refresh_and_shows_the_new_records()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-refresh-keeps-day");
        var store = new StatsStore(dataDir);
        var day = DateOnly.FromDateTime(DateTime.Now).AddDays(-2);
        store.AddDelta([new StatsRecord("claude", day, "modelA", "projA", 500, 0, 0, 0)]);
        var viewModel = StatsVm.Create(store);
        viewModel.ToggleSelectedDay(day);

        store.AddDelta([new StatsRecord("codex", day, "modelB", "projB", 250, 0, 0, 0)]);
        viewModel.Recompute();

        Assert.Equal(day, viewModel.SelectedDay);
        Assert.Equal(750L, viewModel.SelectedDayDetail.ProviderValues.Sum());
    }

    [Fact]
    public async Task Changing_the_period_clears_the_selected_day()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-range-clears-day");
        var store = new StatsStore(dataDir);
        var day = DateOnly.FromDateTime(DateTime.Now).AddDays(-2);
        store.AddDelta([new StatsRecord("claude", day, "modelA", "projA", 500, 0, 0, 0)]);
        var viewModel = StatsVm.Create(store);
        viewModel.ToggleSelectedDay(day);

        await viewModel.SetRangeCommand.ExecuteAsync("Year");

        Assert.Null(viewModel.SelectedDay);
    }

    [Fact]
    public void ToggleSelectedDay_finds_a_day_outside_the_selected_period()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-daydetail-outside");
        var store = new StatsStore(dataDir);
        var longAgo = DateOnly.FromDateTime(DateTime.Now).AddDays(-60);
        store.AddDelta([new StatsRecord("claude", longAgo, "modelA", "projA", 500, 0, 0, 0)]);
        var viewModel = StatsVm.Create(store);

        viewModel.ToggleSelectedDay(longAgo);

        Assert.Equal([500L], viewModel.SelectedDayDetail.ProviderValues);
        Assert.True(viewModel.SelectedDayHasUsage);
        Assert.False(viewModel.SelectedDayIsEmpty);
    }

    [Fact]
    public void ToggleSelectedDay_on_a_day_without_usage_shows_the_empty_line_instead_of_charts()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-daydetail-empty");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        viewModel.ToggleSelectedDay(DateOnly.FromDateTime(DateTime.Now));

        Assert.False(viewModel.SelectedDayHasUsage);
        Assert.True(viewModel.SelectedDayIsEmpty);
    }

    [Fact]
    public void ToggleSelectedDay_builds_the_hour_chart_in_chronological_order_with_empty_hours_zero()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-daydetail-hour");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 100, 0, 0, 0) { Hour = 23 },
            new StatsRecord("claude", today, "modelA", "projA", 50, 0, 0, 0) { Hour = 5 },
        ]);
        var viewModel = StatsVm.Create(store);

        viewModel.ToggleSelectedDay(today);

        var hourBars = viewModel.SelectedDayDetail.HourBars;
        Assert.Equal(24, hourBars.Count);
        Assert.Equal(0L, hourBars[0].StackedValues.Sum()); // hour 0 saw nothing
        Assert.Equal(50L, hourBars[5].StackedValues.Sum());
        Assert.Equal(100L, hourBars[23].StackedValues.Sum());
    }

    [Fact]
    public void DayDetailBarsCarryTheirOwnColours()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-daydetail-colours");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 300, 0, 0, 0),
            new StatsRecord("claude", today, "modelB", "projB", 200, 0, 0, 0),
            new StatsRecord("codex", today, "modelC", "projB", 100, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        viewModel.ToggleSelectedDay(today);

        // Models: the model ring's colour, lighter by rank within the provider.
        var models = viewModel.SelectedDayDetail.ModelRows;
        Assert.Equal(3, models.Count);
        Assert.Equal(ChartPalette.ForModel("claude", 0), models[0].Color);
        Assert.Equal(ChartPalette.ForModel("claude", 1), models[1].Color);
        Assert.Equal(ChartPalette.ForModel("codex", 0), models[2].Color);
        Assert.NotEqual(models[0].Color, models[1].Color);

        // Projects: a colour each, none left on the default grey.
        var projects = viewModel.SelectedDayDetail.ProjectRows;
        Assert.Equal(2, projects.Count);
        Assert.All(projects, row => Assert.NotEqual(default, row.Color));
    }

    [Fact]
    public void DayDetailNamesTheDominantProviderOfEachModel()
    {
        var day = new DateOnly(2026, 9, 3);
        var detail = StatsAggregator.DayDetail([
            new StatsRecord("claude", day, "modelA", "projA", 300, 0, 0, 0),
            new StatsRecord("codex", day, "modelA", "projA", 100, 0, 0, 0),
            new StatsRecord("codex", day, "modelC", "projA", 50, 0, 0, 0),
        ], day);

        Assert.Equal(["claude", "codex"], detail.ByModel.Select(slice => slice.ProviderId));
    }

    [Fact]
    public void PlainRowBrushUsesTheRowColourAndOtherwiseTheFallback()
    {
        var fallback = Brushes.Gray;
        var plain = new StatsProjectRow("a", "a", 1, 100, new DateOnly(2026, 9, 3), new DateOnly(2026, 9, 3));
        var coloured = plain with { Color = Color.FromRgb(10, 20, 30) };

        Assert.Same(fallback, Views.Controls.StatsHorizontalBarChart.PlainRowBrush(plain, fallback));
        Assert.Equal(Color.FromRgb(10, 20, 30), ((SolidColorBrush)Views.Controls.StatsHorizontalBarChart.PlainRowBrush(coloured, fallback)).Color);
    }

    [Fact]
    public void ToggleSelectedDay_off_again_clears_every_day_detail_collection()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-daydetail-clear");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta([new StatsRecord("claude", today, "modelA", "projA", 100, 0, 0, 0)]);
        var viewModel = StatsVm.Create(store);

        viewModel.ToggleSelectedDay(today);
        viewModel.ToggleSelectedDay(today); // same day again: clears the selection

        Assert.Null(viewModel.SelectedDay);
        Assert.Empty(viewModel.SelectedDayDetail.ProviderIds);
        Assert.Empty(viewModel.SelectedDayDetail.ModelRows);
        Assert.Empty(viewModel.SelectedDayDetail.ProjectRows);
        Assert.Empty(viewModel.SelectedDayDetail.HourBars);
    }

    // The breakdown chart used to draw every model-grouped bar in the same flat theme accent,
    // naming no model in particular - each bar now carries the same provider/rank identity <see
    // cref="ChartPalette.ForModel"/> already colors that model's ring slice through, so the two never
    // disagree on what color a given model is.
    [Fact]
    public async Task ModelGroupedBarColorMatchesTheModelRingSliceColor()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-model-bar-color");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 1000, 0, 0, 0),
            new StatsRecord("claude", today, "modelB", "projA", 400, 0, 0, 0),
            new StatsRecord("codex", today, "modelC", "projB", 300, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);

        // The same rank-by-provider counting the ring's own brush refresh uses, over the ring's
        // slices rather than the bars - the two are meant to land on identical colors, not just be
        // built from the same formula.
        var rankByProvider = new Dictionary<string, int>();
        var ringColorByLabel = new Dictionary<string, Color>();
        foreach (var slice in viewModel.ModelShareSlices)
        {
            if (string.IsNullOrEmpty(slice.ProviderId))
                continue;
            var rank = rankByProvider.GetValueOrDefault(slice.ProviderId);
            rankByProvider[slice.ProviderId] = rank + 1;
            ringColorByLabel[slice.Label] = ChartPalette.ForModel(slice.ProviderId, rank);
        }

        Assert.NotEmpty(viewModel.Bars);
        foreach (var bar in viewModel.Bars)
        {
            Assert.True(ringColorByLabel.TryGetValue(bar.Label, out var ringColor), $"no ring slice for bar '{bar.Label}'");
            Assert.Equal(ringColor, ChartPalette.ForModel(bar.ColorProviderId, bar.ColorRank));
        }
    }

    [Fact]
    public async Task TwoIdsOfOneModelGiveOneBarAndOneSliceWithTheProviderColor()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-model-merge");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta([
            new StatsRecord("claude", today, "claude-opus-4-8", "projA", 700, 0, 0, 0),
            new StatsRecord("claude", today, "claude-opus-4-8-20260101", "projA", 300, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);

        var bar = Assert.Single(viewModel.Bars);
        Assert.Equal("Opus 4.8", bar.Label);
        Assert.Equal("claude", bar.ColorProviderId);
        Assert.Equal(0, bar.ColorRank);
        var row = Assert.Single(viewModel.Rows);
        Assert.Equal(1000, row.TotalTokens);
        var slice = Assert.Single(viewModel.ModelShareSlices);
        Assert.Equal("Opus 4.8", slice.Label);
        Assert.Equal("claude", slice.ProviderId);
    }

    // The weekday and hour views used to be a second chart; they are groupings of the one chart now.
    [Fact]
    public async Task WeekdayAndHourGroupingFeedTheSameChartAsEveryOtherGrouping()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-weekday-hour-grouping");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([new StatsRecord("claude", today, "modelA", "projA", 1000, 0, 0, 0) with { Hour = 14 }]);
        var viewModel = StatsVm.Create(store);

        Assert.Equal(StatsGrouping.Day, viewModel.SelectedGrouping);
        Assert.False(viewModel.IsHourAxis);
        Assert.Equal(10, viewModel.ChartMaxAxisLabels);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Weekday);
        Assert.Equal(7, viewModel.Bars.Count);
        Assert.Equal(1000, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
        Assert.False(viewModel.IsStackedByProvider);
        Assert.False(viewModel.IsHourAxis);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Hour);
        Assert.Equal(24, viewModel.Bars.Count);
        Assert.Equal(1000, viewModel.Bars[14].StackedValues.Sum());
        Assert.False(viewModel.IsStackedByProvider);
        Assert.True(viewModel.IsHourAxis);
        Assert.Equal(8, viewModel.ChartMaxAxisLabels);
    }

    [Fact]
    public async Task WeekdayHourGroupingShowsTheGridInTheCulturesWeekOrder()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-heatmap");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([new StatsRecord("claude", today, "modelA", "projA", 1000, 0, 0, 0) with { Hour = 14 }]);
        var viewModel = StatsVm.Create(store);

        Assert.False(viewModel.IsHeatmap);
        Assert.True(viewModel.IsBarChart);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.WeekdayHour);

        Assert.True(viewModel.IsHeatmap);
        Assert.False(viewModel.IsBarChart);
        Assert.Equal(168, viewModel.HeatmapValues.Count);
        var row = ((int)today.DayOfWeek - (int)viewModel.HeatmapFirstDay + 7) % 7;
        Assert.Equal(1000, viewModel.HeatmapValues[row * 24 + 14]);
        Assert.Equal(1000, viewModel.HeatmapValues.Sum());
    }

    private static StatsViewModel HeatmapViewModel(StatsStore store)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var yesterday = today.AddDays(-1);
        var records = new List<StatsRecord>
        {
            new("claude", today, "modelA", "projA", 700, 0, 0, 0, Hour: 14),
            new("codex", today, "modelB", "projA", 300, 0, 0, 0, Hour: 14),
            new("claude", yesterday, "modelA", "projA", 50, 0, 0, 0, Hour: 3, Subagent: true),
            new("claude", yesterday, "modelC", "projA", 10, 0, 0, 0, Hour: 3),
        };
        for (var i = 1; i <= 9; i++)
            records.Add(new StatsRecord("claude", today.AddDays(-2), "extra" + i, "projA", i, 0, 0, 0, Hour: 20));
        store.AddDelta(records);
        return StatsVm.Create(store);
    }

    [Fact]
    public async Task The_heatmap_is_colored_by_provider_and_says_who_leads_each_cell()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-heatmap-provider");
        var viewModel = HeatmapViewModel(new StatsStore(dataDir));

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.WeekdayHour);

        Assert.True(viewModel.CanChooseColor);
        Assert.Equal(StatsAggregator.StackedProviderOrder, viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());
        Assert.Equal(168, viewModel.HeatmapLeaderKeys.Count);
        Assert.Equal(168, viewModel.HeatmapLeaderTexts.Count);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var index = (((int)today.DayOfWeek - (int)viewModel.HeatmapFirstDay + 7) % 7) * 24 + 14;
        Assert.Equal("claude", viewModel.HeatmapLeaderKeys[index]);
        var expected = string.Format(
            CultureInfo.CurrentCulture, LocalizationService.Instance["Stats.Heatmap.Leader"], "Claude",
            AiUsage.Services.StatusTextMap.FormatShare(70, CultureInfo.CurrentCulture));
        Assert.Equal(expected, viewModel.HeatmapLeaderTexts[index]);
        Assert.Equal(168 - 3, viewModel.HeatmapLeaderKeys.Count(key => key.Length == 0));
        Assert.Equal(viewModel.HeatmapLeaderKeys.Select(key => key.Length == 0), viewModel.HeatmapLeaderTexts.Select(text => text.Length == 0));
    }

    [Fact]
    public async Task The_heatmap_colored_by_model_keeps_at_most_seven_series_and_does_not_rebuild_the_bars()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-heatmap-model");
        var viewModel = HeatmapViewModel(new StatsStore(dataDir));
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.WeekdayHour);
        var providerBars = viewModel.Bars.Select(bar => bar.Label + ":" + string.Join(",", bar.StackedValues)).ToList();

        viewModel.SelectedColorByChoice = viewModel.ColorByChoices.Single(choice => choice.Value == StatsColorBy.Model);
        await viewModel.LastRebuild;

        Assert.True(viewModel.IsModelStack);
        Assert.InRange(viewModel.ChartSeries.Count, 2, 7);
        Assert.Equal("other", viewModel.ChartSeries[^1].ColorKey);
        Assert.Equal(168, viewModel.HeatmapLeaderKeys.Count);
        Assert.All(viewModel.HeatmapLeaderKeys.Where(key => key.Length > 0), key => Assert.Contains(key, viewModel.ChartSeries.Select(series => series.ColorKey)));
        Assert.Equal(providerBars, viewModel.Bars.Select(bar => bar.Label + ":" + string.Join(",", bar.StackedValues)).ToList());
        Assert.All(viewModel.Bars, bar => Assert.Single(bar.StackedValues));
    }

    [Fact]
    public async Task A_model_has_the_same_color_in_the_ring_the_stacked_series_and_the_heatmap()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-model-color-everywhere");
        var viewModel = HeatmapViewModel(new StatsStore(dataDir));
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.WeekdayHour);
        viewModel.SelectedColorByChoice = viewModel.ColorByChoices.Single(choice => choice.Value == StatsColorBy.Model);
        await viewModel.LastRebuild;

        var ringColorByLabel = new Dictionary<string, Color>();
        var rankByProvider = new Dictionary<string, int>();
        foreach (var slice in viewModel.ModelShareSlices.Where(slice => !string.IsNullOrEmpty(slice.ProviderId)))
        {
            var rank = rankByProvider.GetValueOrDefault(slice.ProviderId);
            rankByProvider[slice.ProviderId] = rank + 1;
            ringColorByLabel[slice.Label] = ChartPalette.ForModel(slice.ProviderId, rank);
        }

        var muted = Brushes.Gray;
        Assert.True(ringColorByLabel.Count >= 2);
        foreach (var series in viewModel.ChartSeries)
        {
            var brush = AiUsage.Views.StatsWindow.SeriesBrush(series, muted);
            var cellColor = AiUsage.Views.StatsWindow.HeatmapCellColors([series], [series.ColorKey], muted)[0];
            if (series.ColorKey == "other")
            {
                Assert.Same(muted, brush);
                continue;
            }

            Assert.True(ringColorByLabel.TryGetValue(series.Label, out var ringColor), $"no ring slice for series '{series.Label}'");
            Assert.Equal(ringColor, Assert.IsType<SolidColorBrush>(brush).Color);
            Assert.Equal(ringColor, cellColor);
        }
    }

    [Fact]
    public async Task The_heatmap_colored_by_agent_names_main_and_subagent_and_goes_back_to_providers()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-heatmap-agent");
        var viewModel = HeatmapViewModel(new StatsStore(dataDir));
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.WeekdayHour);

        viewModel.SelectedColorByChoice = viewModel.ColorByChoices.Single(choice => choice.Value == StatsColorBy.Agent);
        await viewModel.LastRebuild;

        Assert.Equal(["cat:0", "cat:1"], viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());
        Assert.Contains("cat:1", viewModel.HeatmapLeaderKeys);

        viewModel.SelectedColorByChoice = viewModel.ColorByChoices.Single(choice => choice.Value == StatsColorBy.Provider);
        await viewModel.LastRebuild;
        Assert.Equal(StatsAggregator.StackedProviderOrder, viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);
        Assert.Empty(viewModel.HeatmapLeaderKeys);
        Assert.Empty(viewModel.HeatmapLeaderTexts);
        Assert.Empty(viewModel.ChartSeries);
    }

    [Fact]
    public async Task ColorByModelStacksTheDayColumnsByModelAndBackToProvider()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-color-by");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 700, 0, 0, 0),
            new StatsRecord("codex", today, "modelB", "projA", 300, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        Assert.True(viewModel.CanChooseColor);
        Assert.False(viewModel.IsModelStack);
        Assert.Equal(["claude", "codex", "gemini"], viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());
        Assert.Equal(3, viewModel.Bars[^1].StackedValues.Count);

        viewModel.SelectedColorByChoice = viewModel.ColorByChoices.Single(choice => choice.Value == StatsColorBy.Model);
        await viewModel.LastRebuild;

        Assert.True(viewModel.IsModelStack);
        Assert.Equal(new[] { "modelA", "modelB" }.Select(ModelDisplayNames.Resolve).ToArray(), viewModel.ChartSeries.Select(series => series.Label).ToArray());
        Assert.Equal(["model:claude:0", "model:codex:0"], viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());
        Assert.Equal([700L, 300L], viewModel.Bars[^1].StackedValues.ToArray());
        Assert.Equal(1000, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);
        Assert.False(viewModel.CanChooseColor);
        Assert.False(viewModel.IsModelStack);
        Assert.Empty(viewModel.ChartSeries);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Week);
        Assert.True(viewModel.IsModelStack);

        viewModel.SetColorByCommand.Execute(StatsColorBy.Provider);
        await viewModel.LastRebuild;
        Assert.Equal(["claude", "codex", "gemini"], viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());
    }

    [Fact]
    public async Task TheAverageLineAppearsForDayColumnsOfAtLeastTwoWeeksOnly()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-overlay");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta(Enumerable.Range(0, 30)
            .Select(offset => new StatsRecord("claude", today.AddDays(-offset), "modelA", "projA", 70, 0, 0, 0))
            .ToList());
        var viewModel = StatsVm.Create(store);

        Assert.Empty(viewModel.ChartOverlay); // the 7-day range is too short

        await viewModel.SetRangeCommand.ExecuteAsync("Month");
        Assert.Equal(viewModel.Bars.Count, viewModel.ChartOverlay.Count);
        Assert.All(viewModel.ChartOverlay.Take(6), mean => Assert.Null(mean));
        Assert.Equal(70.0, viewModel.ChartOverlay[^1]);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Week);
        Assert.Empty(viewModel.ChartOverlay);
    }

    [Fact]
    public void ThisMonthIsComparedWithTheSameDaysOfTheMonthBeforeAndLastMonthWithTheFullMonthBefore()
    {
        var today = new DateOnly(2026, 10, 10);

        var thisMonth = StatsViewModel.ResolvePeriod("ThisMonth", today, default, default);
        Assert.Equal((new DateOnly(2026, 10, 1), today), (thisMonth.From, thisMonth.To));
        Assert.Equal((new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10)), (thisMonth.PreviousFrom, thisMonth.PreviousTo));

        var third = StatsViewModel.ResolvePeriod("ThisMonth", new DateOnly(2026, 10, 3), default, default);
        Assert.Equal((new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 3)), (third.PreviousFrom, third.PreviousTo));

        // The 31st against a shorter month before: capped at that month's last day.
        var thirtyFirst = StatsViewModel.ResolvePeriod("ThisMonth", new DateOnly(2026, 3, 31), default, default);
        Assert.Equal((new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)), (thirtyFirst.PreviousFrom, thirtyFirst.PreviousTo));

        var lastMonth = StatsViewModel.ResolvePeriod("LastMonth", today, default, default);
        Assert.Equal((new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30)), (lastMonth.From, lastMonth.To));
        Assert.Equal((new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31)), (lastMonth.PreviousFrom, lastMonth.PreviousTo));
    }

    [Fact]
    public void CalendarMonthsAcrossTheTurnOfTheYearAndInFebruary()
    {
        var january = StatsViewModel.ResolvePeriod("LastMonth", new DateOnly(2027, 1, 15), default, default);
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), (january.From, january.To));
        Assert.Equal((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30)), (january.PreviousFrom, january.PreviousTo));

        var thisJanuary = StatsViewModel.ResolvePeriod("ThisMonth", new DateOnly(2027, 1, 15), default, default);
        Assert.Equal(new DateOnly(2027, 1, 1), thisJanuary.From);
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15)), (thisJanuary.PreviousFrom, thisJanuary.PreviousTo));

        var leap = StatsViewModel.ResolvePeriod("LastMonth", new DateOnly(2028, 3, 5), default, default);
        Assert.Equal((new DateOnly(2028, 2, 1), new DateOnly(2028, 2, 29)), (leap.From, leap.To));
    }

    [Fact]
    public void ACustomRangeIsComparedWithTheSameNumberOfDaysRightBeforeItAndNeverEndsInTheFuture()
    {
        var today = new DateOnly(2026, 10, 10);

        var custom = StatsViewModel.ResolvePeriod("Custom", today, new DateOnly(2026, 9, 11), new DateOnly(2026, 9, 20));
        Assert.Equal((new DateOnly(2026, 9, 11), new DateOnly(2026, 9, 20)), (custom.From, custom.To));
        Assert.Equal((new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 10)), (custom.PreviousFrom, custom.PreviousTo));
        Assert.True(custom.HasPrevious);

        var single = StatsViewModel.ResolvePeriod("Custom", today, new DateOnly(2026, 9, 11), new DateOnly(2026, 9, 11));
        Assert.Equal((new DateOnly(2026, 9, 10), new DateOnly(2026, 9, 10)), (single.PreviousFrom, single.PreviousTo));

        var future = StatsViewModel.ResolvePeriod("Custom", today, new DateOnly(2026, 10, 1), new DateOnly(2026, 12, 31));
        Assert.Equal(today, future.To);
    }

    [Fact]
    public void ACustomRangeStartsNoEarlierThanTheEarliestStoredDayAndNoLaterThanToday()
    {
        var today = new DateOnly(2026, 10, 10);
        var earliest = new DateOnly(2026, 9, 1);

        var tooEarly = StatsViewModel.ResolvePeriod("Custom", today, DateOnly.MinValue, today, earliest);
        Assert.Equal((earliest, today), (tooEarly.From, tooEarly.To));
        Assert.True(tooEarly.PreviousFrom > DateOnly.MinValue);

        // Without any stored day the lower bound is the first of January 2000.
        var noData = StatsViewModel.ResolvePeriod("Custom", today, DateOnly.MinValue, new DateOnly(9999, 12, 31));
        Assert.Equal((new DateOnly(2000, 1, 1), today), (noData.From, noData.To));

        var inside = StatsViewModel.ResolvePeriod("Custom", today, new DateOnly(2026, 9, 11), new DateOnly(2026, 9, 20), earliest);
        Assert.Equal((new DateOnly(2026, 9, 11), new DateOnly(2026, 9, 20)), (inside.From, inside.To));
    }

    [Fact]
    public async Task ACustomRangeFromTheYearOneIsClampedAndDrawsOnlyTheStoredDays()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-custom-clamp");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today.AddDays(-6), "modelA", "projA", 100, 0, 0, 0),
            new StatsRecord("claude", today.AddDays(-2), "modelA", "projA", 200, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);

        await viewModel.SetCustomRange(DateOnly.MinValue, DateOnly.MaxValue);

        Assert.Equal((today.AddDays(-6), today), viewModel.CustomPeriod);
        Assert.Equal(300, viewModel.PeriodTotalRaw);
        Assert.Equal(7, viewModel.PeriodDayCountRaw);
    }

    [Fact]
    public async Task ARestoredCustomRangeIsClampedToo()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-restore-clamp");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        viewModel.RestoreSelection("Custom", null, null, DateOnly.MinValue, DateOnly.MaxValue);
        await viewModel.LastRebuild;

        Assert.Equal((new DateOnly(2000, 1, 1), DateOnly.FromDateTime(DateTime.Now)), viewModel.CustomPeriod);
    }

    [Fact]
    public void AGapFilledChartOfAFloorStartedRangeBeginsAtTheEarliestStoredDay()
    {
        var today = new DateOnly(2026, 9, 19);
        var earliest = new DateOnly(2026, 9, 1);
        var records = new List<StatsRecord> { new("claude", earliest, "model", "project", 1, 1, 0, 0) };

        Assert.Equal(earliest, StatsViewModel.GapFillStart(new DateOnly(2000, 1, 1), records, today));
        Assert.Equal(today, StatsViewModel.GapFillStart(new DateOnly(2000, 1, 1), [], today));
        Assert.Equal(new DateOnly(2026, 9, 5), StatsViewModel.GapFillStart(new DateOnly(2026, 9, 5), records, today));
    }

    [Fact]
    public void TheRollingRangesAndAllKeepTheirPeriods()
    {
        var today = new DateOnly(2026, 10, 10);

        var week = StatsViewModel.ResolvePeriod("Week", today, default, default);
        Assert.Equal((new DateOnly(2026, 10, 4), today), (week.From, week.To));
        Assert.Equal((new DateOnly(2026, 9, 27), new DateOnly(2026, 10, 3)), (week.PreviousFrom, week.PreviousTo));

        var all = StatsViewModel.ResolvePeriod("All", today, default, default);
        Assert.Equal(DateOnly.MinValue, all.From);
        Assert.False(all.HasPrevious);
    }

    [Fact]
    public void TheRangeListOffersTheCalendarMonthsAndTheCustomRangeInOrder()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-range-list");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        Assert.Equal(
            ["Week", "Month", "ThisMonth", "LastMonth", "Year", "All", "Custom"],
            viewModel.RangeChoices.Select(choice => choice.Value).ToArray());
    }

    [Fact]
    public async Task ACustomRangeCountsOnlyItsOwnDaysAndTheComboNamesItsDates()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-custom-range");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today.AddDays(-20), "modelA", "projA", 100, 0, 0, 0),
            new StatsRecord("claude", today.AddDays(-12), "modelA", "projA", 200, 0, 0, 0),
            new StatsRecord("claude", today.AddDays(-8), "modelA", "projA", 400, 0, 0, 0),
            new StatsRecord("claude", today.AddDays(-2), "modelA", "projA", 800, 0, 0, 0),
        ]);
        var viewModel = StatsVm.Create(store);
        var requested = 0;
        viewModel.CustomRangeRequested += (_, _) => requested++;

        // Picking the custom choice asks for the dates first and changes nothing yet.
        viewModel.SelectedRangeChoice = viewModel.RangeChoices.Single(choice => choice.Value == "Custom");
        Assert.Equal(1, requested);
        Assert.Equal("Week", viewModel.SelectedRange);
        Assert.NotNull(viewModel.CustomFromDate);

        await viewModel.SetCustomRange(today.AddDays(-13), today.AddDays(-7));

        Assert.Equal("Custom", viewModel.SelectedRange);
        Assert.Equal(600, viewModel.PeriodTotalRaw);
        Assert.Equal(7, viewModel.PeriodDayCountRaw);
        Assert.Equal(100, viewModel.PreviousPeriodTotalRaw); // the 7 days before: -20 .. -14
        var label = LocalizationService.Instance.Format("Stats.Range.CustomLabel", today.AddDays(-13).ToString("d", CultureInfo.CurrentCulture), today.AddDays(-7).ToString("d", CultureInfo.CurrentCulture));
        Assert.Equal(label, viewModel.SelectedRangeChoice?.Label);

        await viewModel.SetRangeCommand.ExecuteAsync("Week");
        Assert.NotEqual(label, viewModel.RangeChoices.Single(choice => choice.Value == "Custom").Label);
        Assert.Equal(LocalizationService.Instance["Stats.Range.Custom"], viewModel.RangeChoices.Single(choice => choice.Value == "Custom").Label);
    }

    [Fact]
    public async Task ApplyingTheDatePopupSwapsDatesGivenTheWrongWayRound()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-custom-apply");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));
        var applied = 0;
        viewModel.CustomRangeApplied += (_, _) => applied++;
        var today = DateTime.Now.Date;
        viewModel.CustomFromDate = today.AddDays(-2);
        viewModel.CustomToDate = today.AddDays(-9);

        await viewModel.ApplyCustomRangeCommand.ExecuteAsync(null);

        Assert.Equal(1, applied);
        Assert.Equal("Custom", viewModel.SelectedRange);
        Assert.Equal(LocalizationService.Instance.Format("Stats.Range.CustomLabel", today.AddDays(-9).ToString("d", CultureInfo.CurrentCulture), today.AddDays(-2).ToString("d", CultureInfo.CurrentCulture)), viewModel.SelectedRangeChoice?.Label);

        viewModel.CustomFromDate = null;
        Assert.False(viewModel.ApplyCustomRangeCommand.CanExecute(null));
    }

    [Fact]
    public async Task RestoreSelectionTakesUpWhatTheWindowWasLeftOn()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-restore");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        viewModel.RestoreSelection("Custom", "Week", "Model", new DateOnly(2026, 9, 30), new DateOnly(2026, 9, 1));
        await viewModel.LastRebuild;

        Assert.Equal("Custom", viewModel.SelectedRange);
        Assert.Equal(StatsGrouping.Week, viewModel.SelectedGrouping);
        Assert.Equal(StatsColorBy.Model, viewModel.SelectedColorBy);
        Assert.Equal("Custom", viewModel.SelectedRangeChoice?.Value);
        Assert.Equal(StatsGrouping.Week, viewModel.SelectedGroupingChoice?.Value);
        Assert.Equal(StatsColorBy.Model, viewModel.SelectedColorByChoice?.Value);
        Assert.Equal((new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 30)), viewModel.CustomPeriod);
    }

    [Theory]
    [InlineData("Decade", "Sideways", "Rainbow")]
    [InlineData("Custom", "Day", "Provider")] // a custom range without its two days
    [InlineData(null, null, null)]
    public async Task RestoreSelectionKeepsTheDefaultsForAnythingItDoesNotKnow(string? range, string? grouping, string? colorBy)
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-restore-unknown");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        viewModel.RestoreSelection(range, grouping, colorBy, null, null);
        await viewModel.LastRebuild;

        Assert.Equal("Week", viewModel.SelectedRange);
        Assert.Equal(StatsGrouping.Day, viewModel.SelectedGrouping);
        Assert.Equal(StatsColorBy.Provider, viewModel.SelectedColorBy);
    }

    [Fact]
    public void TheColorByListOffersProviderModelAndAgent()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-color-by-list");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        Assert.Equal([StatsColorBy.Provider, StatsColorBy.Model, StatsColorBy.Agent], viewModel.ColorByChoices.Select(choice => choice.Value).ToArray());
        Assert.Equal(StatsColorBy.Provider, viewModel.SelectedColorByChoice?.Value);
    }

    [Fact]
    public void TheGroupingListNamesWeekdayHourAndTheGridRightAfterWeek()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-grouping-order");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));

        Assert.Equal(
            [StatsGrouping.Day, StatsGrouping.Week, StatsGrouping.Weekday, StatsGrouping.Hour, StatsGrouping.WeekdayHour, StatsGrouping.Model, StatsGrouping.Project, StatsGrouping.Session, StatsGrouping.Effort],
            viewModel.GroupingChoices.Select(choice => choice.Value).ToArray());
    }

    // The twelve-month range follows the calendar, so it holds 366 days when it spans a leap day.
    private static int YearDayCount()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return today.DayNumber - StatsViewModel.RangeStart("Year", today).DayNumber + 1;
    }

    [Fact]
    public void TwelveMonthsStartTheDayAfterTheSameDateOneYearBack()
    {
        Assert.Equal(new DateOnly(2027, 3, 2), StatsViewModel.RangeStart("Year", new DateOnly(2028, 3, 1)));
        Assert.Equal(new DateOnly(2025, 10, 5), StatsViewModel.RangeStart("Year", new DateOnly(2026, 10, 4)));
        Assert.Equal(new DateOnly(2027, 3, 1), StatsViewModel.RangeStart("Year", new DateOnly(2028, 2, 29)));
    }

    [Fact]
    public async Task ChangingPeriodOrGroupingRebuildsFromTheLoadedRecordsWithoutReadingTheStoreAgain()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-vm-no-reload");
        var viewModel = new StatsViewModel(new StatsStore(dataDir));
        var reads = 0;
        var today = DateOnly.FromDateTime(DateTime.Now);
        viewModel.LoadRecords = () =>
        {
            reads++;
            return
            [
                new StatsRecord("claude", today, "modelA", "projA", 100, 50, 0, 0),
                new StatsRecord("claude", today.AddDays(-200), "modelB", "projB", 70, 30, 0, 0),
            ];
        };
        await viewModel.RecomputeAsync();
        var weekRows = viewModel.Rows.Count;

        await viewModel.SetRangeCommand.ExecuteAsync("All");
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);

        Assert.Equal(1, reads);
        Assert.Equal(2, viewModel.Rows.Count); // both models, so the older record was taken into account
        Assert.NotEqual(weekRows, viewModel.Rows.Count);

        await viewModel.RecomputeAsync(); // what an index update does
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ConstructingTheViewModelReadsNothingAndTheFirstLoadFillsTheRows()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-vm-lazy-load");
        var store = new StatsStore(dataDir);
        store.AddDelta([new StatsRecord("claude", DateOnly.FromDateTime(DateTime.Now), "modelA", "projA", 100, 0, 0, 0)]);
        var reads = 0;

        var viewModel = new StatsViewModel(store);
        var realLoad = viewModel.LoadRecords;
        viewModel.LoadRecords = () =>
        {
            reads++;
            return realLoad();
        };

        Assert.Equal(0, reads);
        Assert.True(viewModel.IsLoading);
        Assert.Empty(viewModel.Rows);

        await viewModel.RecomputeAsync();

        Assert.Equal(1, reads);
        Assert.False(viewModel.IsLoading);
        Assert.NotEmpty(viewModel.Rows);
    }

    // The view model reads nothing on construction, so the window's Loaded handler is the one place
    // the first load starts; losing that call would leave the window on its loading state for good.
    [Fact]
    public void TheWindowStartsTheFirstLoadFromItsLoadedHandler()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, ".git")) && !File.Exists(Path.Combine(dir.FullName, ".git")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var source = File.ReadAllText(Path.Combine(dir.FullName, "src", "AiUsage", "Views", "StatsWindow.xaml.cs"));
        var start = source.IndexOf("private void StatsWindow_Loaded", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("private void StatsWindow_Closed", start, StringComparison.Ordinal);

        Assert.Contains("RecomputeLoggedAsync(", source[start..end], StringComparison.Ordinal);
        Assert.Contains("TryShowSnapshot()", source[start..end], StringComparison.Ordinal);
        Assert.Contains("await _viewModel.RecomputeAsync(showLoading)", source, StringComparison.Ordinal);
    }

    // An index update reuses the data the indexer prepared (one load per event) and never shows the
    // loading pill; the collapsed year-grid header carries no summary of the selected range.
    [Fact]
    public void AnIndexUpdateTakesThePreparedDataAndTheYearGridHeaderHasNoSummary()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, ".git")) && !File.Exists(Path.Combine(dir.FullName, ".git")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var source = File.ReadAllText(Path.Combine(dir.FullName, "src", "AiUsage", "Views", "StatsWindow.xaml.cs"));
        var start = source.IndexOf("private void OnIndexCompleted", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("private ", start + 10, StringComparison.Ordinal);
        var body = source[start..end];
        Assert.Contains("ShouldRecomputeOnIndex(_opened, IsVisible)", body, StringComparison.Ordinal);
        Assert.Contains("TryShowSnapshot()", body, StringComparison.Ordinal);
        Assert.Contains("RecomputeLoggedAsync(showLoading: false)", body, StringComparison.Ordinal);
        Assert.DoesNotContain("RecomputeLoggedAsync()", body, StringComparison.Ordinal);

        var xaml = File.ReadAllText(Path.Combine(dir.FullName, "src", "AiUsage", "Views", "StatsWindow.xaml"));
        var section = xaml.IndexOf("x:Name=\"MonthGridSection\"", StringComparison.Ordinal);
        Assert.True(section >= 0);
        var tagEnd = xaml.IndexOf('>', section);
        Assert.DoesNotContain("Summary=", xaml[section..tagEnd], StringComparison.Ordinal);
    }
}


[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class StatsViewModelCaptionTests
{
    [Fact]
    public void VsPreviousCaptionNamesThePreviousTotal()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-vm-vs-previous");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var from = StatsViewModel.RangeStart("Week", today);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 500_000, 0, 0, 0),
            new StatsRecord("claude", from.AddDays(-1), "modelA", "projA", 1_000_000, 0, 0, 0),
            new StatsRecord("claude", from.AddDays(-2), "modelA", "projA", 1_000_000, 0, 0, 0),
        ]);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = "Week");
            viewModel.Recompute();

            Assert.True(viewModel.HasPreviousPeriod);
            Assert.Equal("vs. 2.00 M in the previous period", viewModel.VsPreviousCaption);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void BreakdownFiguresAreShortWithTheExactValueAsTooltip()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-vm-breakdown-short");
        var store = new StatsStore(dataDir);
        store.AddDelta([new StatsRecord("claude", DateOnly.FromDateTime(DateTime.Now), "modelA", "projA", 945_804_386, 12_345, 1_000, 2_000)]);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = "Week");
            viewModel.Recompute();

            var claude = Assert.Single(viewModel.ProviderRows, row => row.DisplayName.Contains("Claude", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("946 M", claude.ValueText);
            Assert.Equal("945,819,731", claude.ExactText);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void VsPreviousCaptionFallsBackToTheShortWordingWithoutAPreviousPeriod()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-vm-vs-previous-none");
        var store = new StatsStore(dataDir);
        store.AddDelta([new StatsRecord("claude", DateOnly.FromDateTime(DateTime.Now), "modelA", "projA", 100, 0, 0, 0)]);
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = StatsVm.Create(store, vm => vm.SelectedRange = "Week");
            viewModel.Recompute();

            Assert.False(viewModel.HasPreviousPeriod);
            Assert.Equal("vs. previous period", viewModel.VsPreviousCaption);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    // Codex tokens carry no subagent role, so this card's own count stays out of the per-active-day tests above.
    [Fact]
    public async Task SubagentShareCardShowsTheShareOfClaudeTokensAndHidesWithoutClaudeTokens()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-subagent-share");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 750, 0, 0, 0),
            new StatsRecord("claude", today, "modelA", "projA", 250, 0, 0, 0, Subagent: true),
            new StatsRecord("codex", today, "modelB", "projA", 9000, 0, 0, 0),
        ]);
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = StatsVm.Create(store);

            Assert.True(viewModel.HasSubagentShare);
            Assert.Equal("25%", viewModel.SubagentShareText);
            Assert.Equal("of Claude tokens", viewModel.SubagentShareCaption);
            Assert.Equal(250, viewModel.SubagentTokensRaw);
            Assert.Equal(1000, viewModel.ClaudeTokensRaw);
            Assert.Equal(4 + (viewModel.ShowPerActiveDay ? 1 : 0) + 1, viewModel.FigureCardColumns);

            LocalizationService.Instance.SetLanguage("de");
            viewModel.RefreshLanguage();
            await viewModel.LastRebuild;
            Assert.Equal("25 %", viewModel.SubagentShareText);
            Assert.Equal("der Claude-Token", viewModel.SubagentShareCaption);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }

        using var codexDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-subagent-share-none");
        var codexOnly = new StatsStore(codexDir);
        codexOnly.AddDelta([new StatsRecord("codex", today, "modelB", "projA", 100, 0, 0, 0)]);

        var hidden = StatsVm.Create(codexOnly);

        Assert.False(hidden.HasSubagentShare);
        Assert.Equal("", hidden.SubagentShareText);
    }

    [Fact]
    public async Task ColoringByAgentStacksTheColumnsIntoMainAndSubagent()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-color-agent");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "projA", 700, 0, 0, 0),
            new StatsRecord("claude", today, "modelA", "projA", 300, 0, 0, 0, Subagent: true),
        ]);
        var viewModel = StatsVm.Create(store);

        viewModel.SelectedColorByChoice = viewModel.ColorByChoices.Single(choice => choice.Value == StatsColorBy.Agent);
        await viewModel.LastRebuild;

        Assert.True(viewModel.IsAgentStack);
        Assert.False(viewModel.IsModelStack);
        Assert.Equal(["cat:0", "cat:1"], viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());
        Assert.Equal([700L, 300L], viewModel.Bars[^1].StackedValues.ToArray());
        Assert.Equal(1000, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));

        viewModel.SetColorByCommand.Execute(StatsColorBy.Provider);
        await viewModel.LastRebuild;
        Assert.False(viewModel.IsAgentStack);
        Assert.Equal(["claude", "codex", "gemini"], viewModel.ChartSeries.Select(series => series.ColorKey).ToArray());
    }

    private static StatsViewModel TwoProviderViewModel(string name)
    {
        var dataDir = TestPaths.CreateDisposableDirectory(name);
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "modelA", "C:/Projects/One", 1000, 0, 0, 0),
            new StatsRecord("codex", today, "modelB", "C:/Projects/Two", 300, 0, 0, 0),
        ]);
        return StatsVm.Create(store);
    }

    [Fact]
    public async Task TheProviderFilterNarrowsTheFiguresTheChartAndTheTableToOneProvider()
    {
        var viewModel = TwoProviderViewModel("stats-viewmodel-provider-filter");
        Assert.Equal(["claude", "codex", "gemini"], viewModel.ProviderChoices.Select(choice => choice.Value).ToArray());
        Assert.Equal(1300, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));

        viewModel.SetProviderCommand.Execute("codex");
        await viewModel.LastRebuild;

        Assert.Equal("codex", viewModel.SelectedProvider);
        Assert.Equal(["codex"], viewModel.ProviderChoices.Where(choice => choice.IsChecked).Select(choice => choice.Value));
        Assert.Equal(300, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
        Assert.Equal(300, viewModel.MonthGridDays.Sum(day => day.Total));

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);
        Assert.Equal(300L, viewModel.Rows.Sum(row => row.TotalTokens));
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Project);
        Assert.Equal(300L, viewModel.Rows.Sum(row => row.TotalTokens));
        Assert.Single(viewModel.Rows);

        viewModel.SetProviderCommand.Execute("");
        await viewModel.LastRebuild;
        Assert.Equal(1300L, viewModel.Rows.Sum(row => row.TotalTokens));
    }

    [Fact]
    public async Task TheProviderFilterAlsoLimitsTheSessionList()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-provider-sessions");
        var store = new StatsStore(dataDir);
        var noon = DateTimeOffset.UtcNow.Date.AddHours(12);
        SeedSession(store, "claudeSession", noon, 500);
        store.ApplyIndexResult(
            [], new StatsSourceFileState("seed-codex", "codex", 0, 0, DateTime.UtcNow),
            [new StatsSessionDelta("codex", "codexSession", "C:/Projects/Sample", noon, noon.AddMinutes(5), 200, 0, 0, 0, 0, new Dictionary<string, long> { ["modelB"] = 200 })]);
        var viewModel = StatsVm.Create(store);
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Session);
        Assert.Equal(2, viewModel.SessionRows.Count);

        viewModel.SetProviderCommand.Execute("codex");
        await viewModel.LastRebuild;

        Assert.Single(viewModel.SessionRows);
        Assert.Equal((200L).ToString("N0", CultureInfo.CurrentCulture), viewModel.SessionRows[0].Tokens);
    }

    [Fact]
    public async Task ARestoredProviderIsKeptAndAnUnknownOneFallsBackToAllProviders()
    {
        var viewModel = TwoProviderViewModel("stats-viewmodel-provider-restore");
        viewModel.RestoreSelection(null, null, null, null, null, "codex");
        await viewModel.LastRebuild;
        Assert.Equal("codex", viewModel.SelectedProvider);
        Assert.Equal(300, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));

        var other = TwoProviderViewModel("stats-viewmodel-provider-restore-unknown");
        other.RestoreSelection(null, null, null, null, null, "copilot");
        await other.LastRebuild;
        Assert.Equal("", other.SelectedProvider);
    }

    [Fact]
    public void TheProviderSelectionTextRoundTripsAndReadsAnOldSingleIdAsAOneItemList()
    {
        var known = ProviderCoverage.IndexedProviderIds;

        Assert.Equal("claude,codex", StatsProviderSelection.Format(StatsProviderSelection.Parse("claude,codex", known)));
        // The order of the provider list wins, an id counts once, an unknown one is dropped.
        Assert.Equal(["claude", "codex"], StatsProviderSelection.Parse("codex, claude,codex,copilot", known));
        Assert.Equal(["codex"], StatsProviderSelection.Parse("codex", known));
        Assert.Empty(StatsProviderSelection.Parse("", known));
        Assert.Empty(StatsProviderSelection.Parse(null, known));
        Assert.Empty(StatsProviderSelection.Parse("copilot", known));
        Assert.Equal("", StatsProviderSelection.Format([]));
    }

    [Fact]
    public async Task TwoSelectedProvidersFilterTheFiguresTogetherAndComeBackFromTheStoredText()
    {
        var viewModel = TwoProviderViewModel("stats-viewmodel-provider-two");
        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        viewModel.SetProviderCommand.Execute("codex");
        viewModel.ToggleProviderCommand.Execute("claude");
        await viewModel.LastRebuild;

        Assert.Equal("claude,codex", viewModel.SelectedProvider);
        Assert.Contains(nameof(StatsViewModel.SelectedProvider), changed);
        Assert.Equal(1300, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
        Assert.Equal(["claude", "codex"], viewModel.ProviderChoices.Where(choice => choice.IsChecked).Select(choice => choice.Value));

        var restored = TwoProviderViewModel("stats-viewmodel-provider-two-restore");
        restored.RestoreSelection(null, null, null, null, null, viewModel.SelectedProvider);
        await restored.LastRebuild;
        Assert.Equal(["claude", "codex"], restored.SelectedProviders);
        Assert.Equal(1300, restored.Bars.Sum(bar => bar.StackedValues.Sum()));

        // An old value with a single id reads as that one provider.
        var old = TwoProviderViewModel("stats-viewmodel-provider-old");
        old.RestoreSelection(null, null, null, null, null, "codex");
        await old.LastRebuild;
        Assert.Equal(["codex"], old.SelectedProviders);
        Assert.Equal(300, old.Bars.Sum(bar => bar.StackedValues.Sum()));
    }

    [Fact]
    public async Task ClickingPillsSwitchesProvidersOffAndOnAndSwitchingAllOnMeansAll()
    {
        var viewModel = TwoProviderViewModel("stats-viewmodel-provider-all");
        Assert.All(viewModel.ProviderChoices, choice => Assert.True(choice.IsChecked));

        // From "all", a click switches that one off and keeps the others.
        viewModel.ToggleProviderCommand.Execute("gemini");
        await viewModel.LastRebuild;
        Assert.Equal(["claude", "codex"], viewModel.SelectedProviders);
        Assert.Equal(["claude", "codex"], viewModel.ProviderChoices.Where(choice => choice.IsChecked).Select(choice => choice.Value));
        Assert.Equal(1300, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));

        viewModel.ToggleProviderCommand.Execute("claude");
        await viewModel.LastRebuild;
        Assert.Equal(["codex"], viewModel.SelectedProviders);
        Assert.Equal(300, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));

        // The last active pill cannot be switched off: the view is never empty. The pill is put back.
        var codex = viewModel.ProviderChoices.First(choice => choice.Value == "codex");
        var changed = new List<string?>();
        codex.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        viewModel.ToggleProviderCommand.Execute("codex");
        Assert.Equal(["codex"], viewModel.SelectedProviders);
        Assert.True(codex.IsChecked);
        Assert.Contains(nameof(StatsProviderOption.IsChecked), changed);

        // Switching the others back on ends at the empty selection, which is all providers.
        viewModel.ToggleProviderCommand.Execute("claude");
        Assert.Equal(["claude", "codex"], viewModel.SelectedProviders);
        viewModel.ToggleProviderCommand.Execute("gemini");
        await viewModel.LastRebuild;
        Assert.Empty(viewModel.SelectedProviders);
        Assert.Equal("", viewModel.SelectedProvider);
        Assert.False(viewModel.HasProviderFilter);
        Assert.All(viewModel.ProviderChoices, choice => Assert.True(choice.IsChecked));
        Assert.Equal(1300, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
    }

    [Fact]
    public void ProviderOptionsCarryTheChartColourOfTheirProvider()
    {
        var viewModel = TwoProviderViewModel("stats-viewmodel-provider-brush");

        foreach (var option in viewModel.ProviderChoices)
        {
            var brush = Assert.IsType<SolidColorBrush>(option.Brush);
            Assert.True(brush.IsFrozen);
            Assert.Equal(ChartPalette.ForProvider(option.Value), brush.Color);
        }
    }

    [Theory]
    [InlineData("", "claude", "codex,gemini")]
    [InlineData("claude,codex", "gemini", "")]
    [InlineData("claude,codex", "claude", "codex")]
    [InlineData("claude", "codex", "claude,codex")]
    [InlineData("codex", "codex", "codex")]
    [InlineData("codex,gemini", "claude", "")]
    [InlineData("gemini", "bogus", "gemini")]
    [InlineData("", "bogus", "")]
    public void TogglingAProviderPillFollowsTheSelectionRules(string selection, string clicked, string expected)
    {
        string[] shown = ["claude", "codex", "gemini"];
        var current = StatsProviderSelection.Parse(selection, shown);

        var result = StatsProviderSelection.Toggle(current, clicked, shown);

        Assert.Equal(expected, StatsProviderSelection.Format(result));
    }

    [Fact]
    public void ASingleShownProviderCanNeverBeSwitchedOff()
    {
        Assert.Empty(StatsProviderSelection.Toggle([], "claude", ["claude"]));
        Assert.Equal("claude", StatsProviderSelection.Format(StatsProviderSelection.Toggle(["claude"], "claude", ["claude"])));
    }

    [Fact]
    public void AProviderIsActiveWhenTheSelectionIsEmptyOrHoldsIt()
    {
        Assert.True(StatsProviderSelection.IsActive([], "claude"));
        Assert.True(StatsProviderSelection.IsActive(["claude"], "claude"));
        Assert.False(StatsProviderSelection.IsActive(["codex"], "claude"));
    }

    private static StatsViewModel ThreeModelViewModel(string name)
    {
        var dataDir = TestPaths.CreateDisposableDirectory(name);
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "claude-opus-4-5", "C:/Projects/One", 1000, 0, 0, 0),
            new StatsRecord("claude", today, "claude-sonnet-4-5", "C:/Projects/Two", 400, 0, 0, 0),
            new StatsRecord("codex", today, "gpt-5", "C:/Projects/One", 300, 0, 0, 0),
        ]);
        return StatsVm.Create(store);
    }

    [Fact]
    public async Task AClickOnAModelNarrowsEveryAggregateAndASecondClickClearsIt()
    {
        var viewModel = ThreeModelViewModel("stats-viewmodel-model-filter");
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);
        Assert.Equal(1700, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
        Assert.True(viewModel.BarsFilterable);
        Assert.Equal(3, viewModel.Rows.Count);
        Assert.All(viewModel.Rows, row =>
        {
            Assert.Equal(StatsFilterKind.Model, row.FilterKind);
            Assert.NotEmpty(row.FilterKey);
        });

        // Without a dispatcher the color refresh resumes on a pool thread; let it finish so it
        // cannot write the unfiltered rows back over the filtered ones.
        await viewModel.LastProjectColorRefresh;
        var opus = viewModel.Rows[0];
        viewModel.ToggleFilter(opus.FilterKind, opus.FilterKey);
        await viewModel.LastRebuild;
        await viewModel.LastProjectColorRefresh;

        Assert.True(viewModel.HasModelFilter);
        Assert.Equal(opus.Label, viewModel.SelectedModelFilter);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, LocalizationService.Instance["Stats.Filter.Model"], opus.Label), viewModel.ModelFilterText);
        Assert.Single(viewModel.Rows);
        Assert.Equal(1000, viewModel.Bars.Sum(bar => bar.StackedValues.Sum()));
        Assert.Equal(1000, viewModel.MonthGridDays.Sum(day => day.Total));
        Assert.Equal(1000, viewModel.PeriodTotalRaw);
        Assert.Equal(100.0, viewModel.ModelShareSlices.Sum(slice => slice.Percent), 6);
        Assert.Single(viewModel.ModelShareSlices);
        Assert.Equal(1000, viewModel.TopProjectRows.Sum(row => row.Total));

        viewModel.ToggleFilter(StatsFilterKind.Model, opus.FilterKey);
        await viewModel.LastRebuild;

        Assert.False(viewModel.HasModelFilter);
        Assert.Equal(3, viewModel.Rows.Count);
        Assert.Equal(1700, viewModel.PeriodTotalRaw);
    }

    [Fact]
    public async Task AClickOnAProjectNarrowsEverySectionAndCombinesWithTheProviderAndModelFilters()
    {
        var viewModel = ThreeModelViewModel("stats-viewmodel-project-filter");
        viewModel.ActivateTopProject(0);
        await viewModel.LastRebuild;

        Assert.True(viewModel.HasProjectFilter);
        Assert.Equal("C:/Projects/One", viewModel.SelectedProjectFilter, ignoreCase: true);
        Assert.Equal(1300, viewModel.PeriodTotalRaw);
        Assert.Single(viewModel.TopProjectRows);

        viewModel.SetProviderCommand.Execute("codex");
        await viewModel.LastRebuild;
        Assert.Equal(300, viewModel.PeriodTotalRaw);

        viewModel.SetProviderCommand.Execute("");
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Model);
        viewModel.ToggleFilter(StatsFilterKind.Model, viewModel.Rows[0].FilterKey);
        await viewModel.LastRebuild;
        Assert.Equal(1000, viewModel.PeriodTotalRaw);
        Assert.True(viewModel.HasAnyFilter);

        viewModel.ClearProjectFilterCommand.Execute(null);
        viewModel.ClearModelFilterCommand.Execute(null);
        await viewModel.LastRebuild;
        Assert.False(viewModel.HasAnyFilter);
        Assert.Equal(1700, viewModel.PeriodTotalRaw);
    }

    [Fact]
    public async Task TheNoProjectFilterSurvivesALanguageSwitch()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-noproject-language");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("codex", today, "gpt-5", "", 500, 0, 0, 0),
            new StatsRecord("claude", today, "claude-opus-4-5", "C:/Projects/One", 100, 0, 0, 0),
        ]);
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = StatsVm.Create(store);
            var index = viewModel.TopProjectRows.ToList().FindIndex(row => row.FullPath == "No project");
            Assert.True(index >= 0);

            viewModel.ActivateTopProject(index);
            await viewModel.LastRebuild;
            Assert.Equal(500, viewModel.PeriodTotalRaw);
            Assert.Equal("Project: No project", viewModel.ProjectFilterText);

            LocalizationService.Instance.SetLanguage("de");
            viewModel.RefreshLanguage();
            await viewModel.LastRebuild;

            Assert.True(viewModel.HasProjectFilter);
            Assert.Equal(500, viewModel.PeriodTotalRaw);
            Assert.Equal("Projekt: Ohne Projekt", viewModel.ProjectFilterText);

            // The row of the new language lifts the filter again.
            viewModel.ActivateTopProject(viewModel.TopProjectRows.ToList().FindIndex(row => row.FullPath == "Ohne Projekt"));
            await viewModel.LastRebuild;
            Assert.False(viewModel.HasProjectFilter);
            Assert.Equal(600, viewModel.PeriodTotalRaw);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public async Task ABarOfTheModelOrProjectBreakdownFiltersButADayBarAndThePooledProjectBarDoNot()
    {
        var viewModel = ThreeModelViewModel("stats-viewmodel-bar-filter");
        Assert.False(viewModel.BarsFilterable);
        viewModel.ActivateBar(0);
        Assert.False(viewModel.HasAnyFilter);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Project);
        Assert.True(viewModel.BarsFilterable);
        viewModel.ActivateBar(0);
        await viewModel.LastRebuild;
        Assert.True(viewModel.HasProjectFilter);
        Assert.Equal(1300, viewModel.PeriodTotalRaw);
        viewModel.ActivateBar(0);
        await viewModel.LastRebuild;
        Assert.False(viewModel.HasProjectFilter);

        // The ring's pooled entry names no model.
        viewModel.ActivateModelSlice(99);
        Assert.False(viewModel.HasModelFilter);
        viewModel.ActivateModelSlice(0);
        await viewModel.LastRebuild;
        Assert.True(viewModel.HasModelFilter);
    }

    [Fact]
    public async Task TheFiltersAlsoLimitTheSessionList()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-filter-sessions");
        var store = new StatsStore(dataDir);
        var noon = DateTimeOffset.UtcNow.Date.AddHours(12);
        SeedSession(store, "a", noon, 500, "C:/Projects/One", "claude-opus-4-5");
        SeedSession(store, "b", noon.AddMinutes(10), 700, "C:/Projects/Two", "claude-sonnet-4-5");
        var viewModel = StatsVm.Create(store);
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Session);
        Assert.Equal(2, viewModel.SessionRows.Count);

        viewModel.ToggleFilter(StatsFilterKind.Project, "C:/Projects/Two");
        await viewModel.LastRebuild;
        Assert.Single(viewModel.SessionRows);
        Assert.Equal((700L).ToString("N0", CultureInfo.CurrentCulture), viewModel.SessionRows[0].Tokens);

        viewModel.ToggleFilter(StatsFilterKind.Model, ModelDisplayNames.Resolve("claude-opus-4-5"));
        await viewModel.LastRebuild;
        Assert.Empty(viewModel.SessionRows);
    }

    private static void SeedSession(StatsStore store, string id, DateTimeOffset start, long tokens, string project = "C:/Projects/Sample", string model = "modelA")
    {
        var delta = new StatsSessionDelta(
            "claude", id, project, start, start.AddMinutes(95), tokens, 0, 0, 0, 0, new Dictionary<string, long> { [model] = tokens });
        store.ApplyIndexResult([], new StatsSourceFileState("seed-" + id, "claude", 0, 0, DateTime.UtcNow), [delta]);
    }

    [Fact]
    public async Task SessionGroupingListsEverySessionInTheTableAndTheLargestTwentyAsBars()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-session-grouping");
        var store = new StatsStore(dataDir);
        var noon = DateTimeOffset.UtcNow.Date.AddHours(12);
        for (var i = 0; i < 25; i++)
            SeedSession(store, "s" + i, noon.AddMinutes(i), 1000 + i * 10);
        SeedSession(store, "old", noon.AddDays(-200), 99999);
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = StatsVm.Create(store);

            await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Session);

            Assert.True(viewModel.IsSessionGrouping);
            Assert.False(viewModel.IsBarChart);
            Assert.Equal(25, viewModel.SessionRows.Count);
            Assert.Equal(20, viewModel.SessionChartRows.Count);
            Assert.Equal(25, viewModel.Rows.Count);

            // Largest first; the bars are the first twenty of the table.
            Assert.Equal(1240L, viewModel.SessionChartRows[0].Total);
            Assert.Equal(viewModel.SessionChartRows.Select(row => row.Total), viewModel.SessionChartRows.Select(row => row.Total).OrderByDescending(total => total));
            var first = viewModel.SessionRows[0];
            Assert.Equal("Sample", first.Project);
            Assert.Equal("1 h 35 min", first.Duration);
            Assert.Equal((1240L).ToString("N0", CultureInfo.CurrentCulture), first.Tokens);
            Assert.Equal(ModelDisplayNames.Resolve("modelA"), first.Model);
            Assert.StartsWith("Sample · ", viewModel.SessionChartRows[0].ShortLabel, StringComparison.Ordinal);
            Assert.Equal(
                $"Sample · {first.Start} · 1 h 35 min · {first.Tokens} tokens · {first.Model}",
                viewModel.SessionChartRows[0].TooltipText);

            // The range filter judges a session by its start: the old one is out of the week.
            Assert.DoesNotContain(viewModel.SessionRows, row => row.Tokens.StartsWith("99", StringComparison.Ordinal));
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void TryShowSnapshot_fills_the_chart_without_reading_the_store_and_is_false_without_a_snapshot()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-snapshot");
        var reads = 0;
        var viewModel = new StatsViewModel(new StatsStore(dataDir))
        {
            LoadRecords = () =>
            {
                reads++;
                return [];
            },
        };

        Assert.False(viewModel.TryShowSnapshot());
        Assert.True(viewModel.IsLoading);
        Assert.Empty(viewModel.Bars);

        var today = DateOnly.FromDateTime(DateTime.Now);
        viewModel.TakeSnapshot = () => new StatsDataSnapshot([new StatsRecord("claude", today, "modelA", "projA", 100, 50, 0, 0)], []);

        Assert.True(viewModel.TryShowSnapshot());
        Assert.False(viewModel.IsLoading);
        Assert.NotEmpty(viewModel.Bars);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task TryShowSnapshot_leaves_data_already_on_screen_alone_and_rebuilds_only_for_new_data()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-snapshot-again");
        var today = DateOnly.FromDateTime(DateTime.Now);
        var records = new List<StatsRecord> { new("claude", today, "modelA", "projA", 100, 50, 0, 0) };
        var snapshot = new StatsDataSnapshot(records, []);
        var viewModel = new StatsViewModel(new StatsStore(dataDir)) { TakeSnapshot = () => snapshot };

        Assert.True(viewModel.TryShowSnapshot());
        var shown = viewModel.Bars;

        Assert.True(viewModel.TryShowSnapshot());
        await viewModel.LastRebuild;
        Assert.Same(shown, viewModel.Bars); // the prepared window opened: same data, no rebuild

        snapshot = new StatsDataSnapshot([.. records], []);
        Assert.True(viewModel.TryShowSnapshot());
        await viewModel.LastRebuild;
        Assert.Same(shown, viewModel.Bars); // a new index run with the same counts: no rebuild

        snapshot = new StatsDataSnapshot([.. records, new StatsRecord("codex", today, "modelB", "projB", 10, 5, 0, 0)], []);
        Assert.True(viewModel.TryShowSnapshot());
        await viewModel.LastRebuild;
        Assert.NotSame(shown, viewModel.Bars);
    }

    [Fact]
    public async Task TryShowSnapshot_wins_over_a_store_read_that_started_before_it()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-snapshot-race");
        var today = DateOnly.FromDateTime(DateTime.Now);
        var older = new List<StatsRecord> { new("claude", today, "modelA", "projA", 100, 50, 0, 0) };
        List<StatsRecord> newer = [.. older, new("codex", today, "modelB", "projB", 900, 90, 0, 0)];
        using var readStarted = new ManualResetEventSlim();
        using var releaseRead = new ManualResetEventSlim();
        var viewModel = new StatsViewModel(new StatsStore(dataDir))
        {
            LoadingDelay = TimeSpan.FromMilliseconds(1),
            LoadSessions = () => [],
            LoadRecords = () =>
            {
                readStarted.Set();
                releaseRead.Wait(TimeSpan.FromSeconds(10));
                return older;
            },
        };
        viewModel.TakeSnapshot = () => new StatsDataSnapshot(newer, []);

        var read = viewModel.RecomputeAsync(showLoading: false);
        Assert.True(readStarted.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(viewModel.TryShowSnapshot());
        var shown = viewModel.Bars;
        releaseRead.Set();
        await read;

        Assert.Same(shown, viewModel.Bars); // the read that began earlier must not put its older data back
    }

    [Fact]
    public async Task RecomputeAsync_without_the_loading_state_never_shows_the_pill_and_skips_an_unchanged_rebuild()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-quiet-reload");
        var today = DateOnly.FromDateTime(DateTime.Now);
        var records = new List<StatsRecord> { new("claude", today, "modelA", "projA", 100, 50, 0, 0) };
        var viewModel = new StatsViewModel(new StatsStore(dataDir)) { LoadingDelay = TimeSpan.FromMilliseconds(1) };
        viewModel.LoadRecords = () => records;
        viewModel.TakeSnapshot = () => new StatsDataSnapshot(records, []);
        Assert.True(viewModel.TryShowSnapshot());
        var shown = viewModel.Bars;
        var pillShown = false;
        viewModel.PropertyChanged += (_, e) => pillShown |= e.PropertyName == nameof(StatsViewModel.IsLoading) && viewModel.IsLoading;

        await viewModel.RecomputeAsync(showLoading: false);
        Assert.Same(shown, viewModel.Bars); // the same data again: nothing is rebuilt

        records = [.. records, new StatsRecord("codex", today, "modelB", "projB", 10, 5, 0, 0)];
        await viewModel.RecomputeAsync(showLoading: false);
        Assert.NotSame(shown, viewModel.Bars); // the read found more: rebuilt
        Assert.False(pillShown);
        Assert.False(viewModel.IsLoading);
    }

    [Fact]
    public async Task EmptyChartText_says_loading_until_the_first_load_and_the_empty_text_after()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-empty-text");
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = new StatsViewModel(new StatsStore(dataDir));
            var changed = new List<string?>();
            viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            Assert.Equal(LocalizationService.Instance["StatsWindow.Loading"], viewModel.EmptyChartText);

            viewModel.Recompute();

            Assert.Equal(LocalizationService.Instance["Stats.Chart.Empty"], viewModel.EmptyChartText);
            Assert.Contains(nameof(StatsViewModel.EmptyChartText), changed);

            LocalizationService.Instance.SetLanguage("de");
            changed.Clear();
            viewModel.RefreshLanguage();
            await viewModel.LastRebuild;

            Assert.Equal(LocalizationService.Instance["Stats.Chart.Empty"], viewModel.EmptyChartText);
            Assert.Contains(nameof(StatsViewModel.EmptyChartText), changed);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void A_rebuild_over_half_a_second_writes_one_log_line_and_a_quicker_one_none()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-slow-log");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));
        viewModel.SetRangeCommand.ExecuteAsync("All").GetAwaiter().GetResult();
        var logged = new List<string>();
        viewModel.LogSlowRebuild = logged.Add;

        viewModel.ReportRebuildDuration(TimeSpan.FromMilliseconds(500));
        Assert.Empty(logged);

        viewModel.ReportRebuildDuration(TimeSpan.FromMilliseconds(612));
        Assert.Equal(["stats view Day/All: 612 ms"], logged);
    }

    private static StatsViewModel RingViewModel(StatsStore store, int models)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta(Enumerable.Range(1, models)
            .Select(i => new StatsRecord(i % 2 == 0 ? "claude" : "codex", today, $"model{i:00}", "projA", i * 100, 0, 0, 0, Effort: i % 3 == 0 ? "high" : "low"))
            .ToList());
        return StatsVm.Create(store);
    }

    [Fact]
    public void Every_ring_slice_names_itself_in_its_tooltip()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-ring-tooltips");
        var viewModel = RingViewModel(new StatsStore(dataDir), 9);
        var loc = LocalizationService.Instance;

        foreach (var ring in new[] { viewModel.ProviderShareSlices, viewModel.ModelShareSlices, viewModel.EffortShareSlices })
        {
            Assert.NotEmpty(ring);
            foreach (var slice in ring)
            {
                var expected = string.Format(
                    CultureInfo.CurrentCulture, loc["Stats.Ring.SliceTooltip"], slice.Label,
                    slice.Total.ToString("N0", CultureInfo.CurrentCulture), AiUsage.Services.StatusTextMap.FormatShare(slice.Percent, CultureInfo.CurrentCulture));
                Assert.Equal(expected, slice.Tooltip!.Split('\n')[0]);
            }
        }
    }

    [Fact]
    public void The_other_model_slice_lists_the_pooled_models_largest_first()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-ring-other");
        var viewModel = RingViewModel(new StatsStore(dataDir), 9);

        var other = viewModel.ModelShareSlices[^1];
        var lines = other.Tooltip!.Split('\n');

        Assert.Equal(7, viewModel.ModelShareSlices.Count);
        Assert.Equal(4, lines.Length);
        Assert.Equal($"{ModelDisplayNames.Resolve("model03")}: {300L.ToString("N0", CultureInfo.CurrentCulture)}", lines[1]);
        Assert.Equal($"{ModelDisplayNames.Resolve("model02")}: {200L.ToString("N0", CultureInfo.CurrentCulture)}", lines[2]);
        Assert.Equal($"{ModelDisplayNames.Resolve("model01")}: {100L.ToString("N0", CultureInfo.CurrentCulture)}", lines[3]);
    }

    [Fact]
    public void The_other_model_slice_stops_at_eight_names_and_counts_the_rest()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-ring-other-many");
        var viewModel = RingViewModel(new StatsStore(dataDir), 16);

        var lines = viewModel.ModelShareSlices[^1].Tooltip!.Split('\n');

        Assert.Equal(1 + 8 + 1, lines.Length);
        Assert.StartsWith(ModelDisplayNames.Resolve("model10") + ": ", lines[1], StringComparison.Ordinal);
        Assert.StartsWith(ModelDisplayNames.Resolve("model03") + ": ", lines[8], StringComparison.Ordinal);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, LocalizationService.Instance["Stats.Ring.MoreCount"], 2), lines[9]);
        Assert.All(viewModel.ModelShareSlices.Take(6), slice => Assert.Single(slice.Tooltip!.Split('\n')));
    }

    [Fact]
    public async Task SessionGroupingFlagIsTrueOnlyForTheSessionGrouping()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-session-flag");
        var viewModel = StatsVm.Create(new StatsStore(dataDir));
        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        Assert.False(viewModel.IsSessionGrouping);
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Session);
        Assert.True(viewModel.IsSessionGrouping);
        Assert.Contains(nameof(StatsViewModel.IsSessionGrouping), changed);

        foreach (var grouping in new[] { StatsGrouping.Week, StatsGrouping.Model, StatsGrouping.Project, StatsGrouping.WeekdayHour, StatsGrouping.Day })
        {
            await viewModel.SetGroupingCommand.ExecuteAsync(grouping);
            Assert.False(viewModel.IsSessionGrouping);
        }
    }

    [Fact]
    public async Task TheOtherProjectsBarNamesThePooledProjectsWithTheirTotals()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-other-projects-tooltip");
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        store.AddDelta(Enumerable.Range(1, 13)
            .Select(i => new StatsRecord("claude", today, "modelA", $"proj{i:00}", i * 100, 0, 0, 0))
            .ToList());
        var viewModel = StatsVm.Create(store);

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Project);

        var lines = viewModel.Bars[^1].ExtraTooltipLine!.Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Contains("3", lines[0]);
        Assert.Equal("proj03: " + 300L.ToString("N0", CultureInfo.CurrentCulture), lines[1]);
        Assert.Equal("proj02: " + 200L.ToString("N0", CultureInfo.CurrentCulture), lines[2]);
        Assert.Equal("proj01: " + 100L.ToString("N0", CultureInfo.CurrentCulture), lines[3]);
    }

    [Fact]
    public async Task SessionRowsFollowTheRangeAndLeaveTheOtherGroupingsEmpty()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-session-range");
        var store = new StatsStore(dataDir);
        var noon = DateTimeOffset.UtcNow.Date.AddHours(12);
        SeedSession(store, "recent", noon, 500);
        SeedSession(store, "old", noon.AddDays(-200), 700);
        var viewModel = StatsVm.Create(store);
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Session);
        Assert.Single(viewModel.SessionRows);

        await viewModel.SetRangeCommand.ExecuteAsync("All");
        Assert.Equal(2, viewModel.SessionRows.Count);
        Assert.Equal("700", viewModel.SessionRows[0].Tokens.Replace(".", "").Replace(",", ""));

        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Day);
        Assert.Empty(viewModel.SessionRows);
        Assert.Empty(viewModel.SessionChartRows);
        Assert.True(viewModel.IsBarChart);
    }

    [Fact]
    public void IndexProgressText_follows_the_read_progress_whatever_the_charts_show()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-progress-line");
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = new StatsViewModel(new StatsStore(dataDir));
            var changed = new List<string?>();
            viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            Assert.Null(viewModel.IndexProgressText);
            Assert.False(viewModel.HasIndexProgress);

            viewModel.IndexProgress = (1200, 5000);

            Assert.Equal(
                LocalizationService.Instance.Format(
                    "Stats.Indexing.Progress", 1200.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), 5000.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)),
                viewModel.IndexProgressText);
            Assert.True(viewModel.HasIndexProgress);
            Assert.Contains(nameof(StatsViewModel.IndexProgressText), changed);
            Assert.Contains(nameof(StatsViewModel.HasIndexProgress), changed);

            // Stored records on screen do not hide it: the line is separate from the empty chart.
            viewModel.Recompute();
            Assert.NotNull(viewModel.IndexProgressText);

            changed.Clear();
            viewModel.IndexProgress = null;
            Assert.Null(viewModel.IndexProgressText);
            Assert.False(viewModel.HasIndexProgress);
            Assert.Contains(nameof(StatsViewModel.IndexProgressText), changed);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void EmptyChartText_shows_the_read_progress_while_the_read_runs_even_after_the_records_loaded()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-viewmodel-progress-text");
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var viewModel = new StatsViewModel(new StatsStore(dataDir));
            var changed = new List<string?>();
            viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            viewModel.IndexProgress = (1200, 5000);
            var expected = LocalizationService.Instance.Format(
                "Stats.Indexing.Progress", 1200.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), 5000.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));
            Assert.Equal(expected, viewModel.EmptyChartText);
            Assert.Contains("of", expected, StringComparison.Ordinal);
            Assert.Contains(nameof(StatsViewModel.EmptyChartText), changed);

            viewModel.IndexProgress = null;
            Assert.Equal(LocalizationService.Instance["StatsWindow.Loading"], viewModel.EmptyChartText);

            // The window loads the stored records within moments, long before the first read is done:
            // the empty chart keeps naming the progress until the read ends.
            viewModel.IndexProgress = (5000, 5000);
            viewModel.Recompute();
            Assert.Equal(
                LocalizationService.Instance.Format(
                    "Stats.Indexing.Progress", 5000.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), 5000.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)),
                viewModel.EmptyChartText);

            viewModel.IndexProgress = null;
            Assert.Equal(LocalizationService.Instance["Stats.Chart.Empty"], viewModel.EmptyChartText);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    private static StatsViewModel TwoPcViewModel(string name)
    {
        var dataDir = TestPaths.CreateDisposableDirectory(name);
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "claude-opus-4-5", "C:/Projects/One", 1000, 0, 0, 0),
            new StatsRecord("codex", today, "gpt-5", "C:/Projects/One", 300, 0, 0, 0),
            new StatsRecord("claude", today, "claude-opus-4-5", "C:/Projects/One", 500, 0, 0, 0, Machine: "office"),
        ]);
        return StatsVm.Create(store, vm => vm.MachineName = machine => machine.Length == 0 ? "Home" : "Office");
    }

    [Fact]
    public async Task Pc_grouping_shows_only_with_two_pcs()
    {
        var one = StatsVm.Create(new StatsStore(TestPaths.CreateDisposableDirectory("stats-viewmodel-one-pc")));
        Assert.DoesNotContain(one.GroupingChoices, choice => choice.Value == StatsGrouping.Machine);

        var two = TwoPcViewModel("stats-viewmodel-two-pcs");
        Assert.Contains(two.GroupingChoices, choice => choice.Value == StatsGrouping.Machine);

        await two.SetGroupingCommand.ExecuteAsync(StatsGrouping.Machine);
        Assert.True(two.BarsFilterable);
        Assert.Equal(["Home", "Office"], two.Rows.Select(row => row.Label));
        Assert.Equal([1300L, 500L], two.Rows.Select(row => row.TotalTokens));
        Assert.All(two.Rows, row => Assert.Equal(StatsFilterKind.Machine, row.FilterKind));
    }

    [Fact]
    public async Task Pc_filter_narrows_every_figure_and_the_export()
    {
        var viewModel = TwoPcViewModel("stats-viewmodel-pc-filter");
        await viewModel.SetGroupingCommand.ExecuteAsync(StatsGrouping.Machine);
        await viewModel.LastProjectColorRefresh;
        Assert.Equal(1800, viewModel.PeriodTotalRaw);

        viewModel.ActivateBar(0);
        await viewModel.LastRebuild;
        await viewModel.LastProjectColorRefresh;

        Assert.True(viewModel.HasMachineFilter);
        Assert.True(viewModel.HasAnyFilter);
        Assert.Equal(1300, viewModel.PeriodTotalRaw);
        Assert.Equal(1300, viewModel.MonthGridDays.Sum(day => day.Total));
        Assert.Equal(1300, viewModel.TopProjectRows.Sum(row => row.Total));
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, LocalizationService.Instance["Stats.Filter.Pc"], "Home"), viewModel.MachineFilterText);
        Assert.Equal((long?)1300, viewModel.BuildExportRows(StatsExportParts.Totals).Single(row => row.Section == "total").TotalTokens);

        viewModel.ToggleFilter(StatsFilterKind.Machine, "office");
        await viewModel.LastRebuild;
        Assert.Equal(500, viewModel.PeriodTotalRaw);
        Assert.Equal((long?)500, viewModel.BuildExportRows(StatsExportParts.Totals).Single(row => row.Section == "total").TotalTokens);

        viewModel.ClearMachineFilterCommand.Execute(null);
        await viewModel.LastRebuild;
        Assert.False(viewModel.HasMachineFilter);
        Assert.Equal(1800, viewModel.PeriodTotalRaw);
    }

    [Fact]
    public async Task Stored_pc_grouping_falls_back_to_day_with_one_pc()
    {
        var viewModel = StatsVm.Create(new StatsStore(TestPaths.CreateDisposableDirectory("stats-viewmodel-stored-pc")));
        viewModel.RestoreSelection(null, "Machine", null, null, null);
        await viewModel.LastRebuild;

        Assert.Equal(StatsGrouping.Day, viewModel.SelectedGrouping);
        Assert.Equal(StatsGrouping.Day, viewModel.SelectedGroupingChoice?.Value);

        var two = TwoPcViewModel("stats-viewmodel-stored-pc-two");
        two.RestoreSelection(null, "Machine", null, null, null);
        await two.LastRebuild;
        Assert.Equal(StatsGrouping.Machine, two.SelectedGrouping);
        Assert.Equal(StatsGrouping.Machine, two.SelectedGroupingChoice?.Value);
    }

    private static (StatsViewModel ViewModel, Dictionary<string, string> Names, Dictionary<string, string> Merges) ProjectMapViewModel(string name)
    {
        var dataDir = TestPaths.CreateDisposableDirectory(name);
        var store = new StatsStore(dataDir);
        var today = DateOnly.FromDateTime(DateTime.Now);
        store.AddDelta([
            new StatsRecord("claude", today, "claude-opus-4-5", "C:/Projects/Alpha", 1000, 0, 0, 0),
            new StatsRecord("claude", today, "claude-opus-4-5", "C:/Projects/Beta", 400, 0, 0, 0),
            new StatsRecord("codex", today, "gpt-5", "C:/Elsewhere/Gamma", 100, 0, 0, 0),
        ]);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var merges = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var viewModel = StatsVm.Create(store, vm =>
        {
            vm.ProjectNames = () => names;
            vm.ProjectMerges = () => merges;
            vm.StoreProjectMaps = (newNames, newMerges) =>
            {
                names.Clear();
                foreach (var pair in newNames)
                    names[pair.Key] = pair.Value;
                merges.Clear();
                foreach (var pair in newMerges)
                    merges[pair.Key] = pair.Value;
            };
        });
        return (viewModel, names, merges);
    }

    [Fact]
    public async Task Renaming_a_project_changes_its_label_everywhere()
    {
        var (viewModel, names, _) = ProjectMapViewModel("stats-viewmodel-rename-project");
        Assert.Contains(viewModel.TopProjectRows, row => row.ShortLabel == "Alpha");

        await viewModel.RenameProjectAsync("C:/Projects/Alpha", "  The big one ");

        Assert.Equal("The big one", names["C:/Projects/Alpha"]);
        Assert.Contains(viewModel.TopProjectRows, row => row.ShortLabel == "The big one" && row.FullPath == "C:/Projects/Alpha");
        Assert.DoesNotContain(viewModel.TopProjectRows, row => row.ShortLabel == "Alpha");
        Assert.Equal("The big one", viewModel.ProjectLabelOf("C:/Projects/Alpha"));

        viewModel.ToggleFilter(StatsFilterKind.Project, "C:/Projects/Alpha");
        await viewModel.LastRebuild;
        Assert.Contains("The big one", viewModel.ProjectFilterText);

        // An empty name, like the folder name itself, takes the entry back.
        await viewModel.RenameProjectAsync("C:/Projects/Alpha", "");
        Assert.Empty(names);
        Assert.Equal("Alpha", viewModel.ProjectLabelOf("C:/Projects/Alpha"));
        await viewModel.RenameProjectAsync("C:/Projects/Alpha", "Alpha");
        Assert.Empty(names);
    }

    [Fact]
    public async Task Merging_sums_both_projects()
    {
        var (viewModel, _, merges) = ProjectMapViewModel("stats-viewmodel-merge-projects");
        Assert.Equal(3, viewModel.TopProjectRows.Count);

        await viewModel.MergeProjectAsync("C:/Projects/Beta", "C:/Projects/Alpha");

        Assert.Equal("C:/Projects/Alpha", merges["C:/Projects/Beta"]);
        Assert.Equal(2, viewModel.TopProjectRows.Count);
        Assert.Equal(1400, viewModel.TopProjectRows.Single(row => row.FullPath == "C:/Projects/Alpha").Total);
        Assert.Equal(1500, viewModel.PeriodTotalRaw);
        Assert.True(viewModel.HasManualMergesInto("C:/Projects/Alpha"));
        Assert.DoesNotContain(viewModel.MergeChoicesFor("C:/Projects/Gamma"), row => row.FullPath == "C:/Projects/Beta");

        // A filter on the merged-away project follows it to the target.
        viewModel.ToggleFilter(StatsFilterKind.Project, "C:/Projects/Alpha");
        await viewModel.LastRebuild;
        Assert.Equal(1400, viewModel.PeriodTotalRaw);

        await viewModel.SeparateProjectAsync("C:/Projects/Alpha");
        Assert.Empty(merges);
        Assert.False(viewModel.HasManualMergesInto("C:/Projects/Alpha"));
    }
}
