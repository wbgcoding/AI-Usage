using System.Globalization;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using AiUsage.Views.Controls;

namespace AiUsage.Tests;

/// <summary>The optional token segment on the right-hand label.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class UsageRowViewModelTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-05T12:00:00Z");

    [Fact]
    public void RightLabelText_has_no_token_segment_when_the_window_carries_none()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now);

        Assert.Null(row.TokenCount);
        Assert.DoesNotContain("·", row.RightLabelText);
        Assert.Equal("", row.InlineTokensText);
    }

    [Fact]
    public void RightLabelText_never_carries_the_token_count_even_when_the_window_has_one()
    {
        var window = new UsageWindow(
            "Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300,
            tokens: new TokenUsage(51505));

        var row = new UsageRowViewModel(window, Now);

        Assert.Equal(51505, row.TokenCount);
        Assert.DoesNotContain(51505L.ToString("N0", CultureInfo.CurrentCulture), row.RightLabelText);
    }

    [Fact]
    public void InlineTokensText_carries_the_token_count_when_the_window_carries_one()
    {
        var window = new UsageWindow(
            "Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300,
            tokens: new TokenUsage(1_823_457));
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            LocalizationService.Instance.SetLanguage("en");
            var english = new UsageRowViewModel(window, Now);
            Assert.Equal("1.82 M tokens", english.InlineTokensText);
            Assert.Equal("1,823,457 tokens in this window", english.InlineTokensToolTip);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            LocalizationService.Instance.SetLanguage("de");
            var german = new UsageRowViewModel(window, Now);
            Assert.Equal("1,82 Mio. Token", german.InlineTokensText);
            Assert.Equal("1.823.457 Token in diesem Zeitfenster", german.InlineTokensToolTip);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(1L, true)]
    public void The_window_token_figure_shows_only_from_one_token(long tokens, bool shown)
    {
        var window = new UsageWindow(
            "Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300, tokens: new TokenUsage(tokens));
        var provided = new UsageRowViewModel(window, Now);
        var indexed = new UsageRowViewModel(new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300), Now)
        {
            WindowTokens = tokens,
        };

        foreach (var row in new[] { provided, indexed })
        {
            Assert.Equal(shown, row.InlineTokensText.Length > 0);
            Assert.Equal(shown, row.InlineTokensToolTip.Length > 0);
        }
    }

    [Fact]
    public void InlineTokensToolTip_is_empty_without_a_token_count()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now);

        Assert.Equal("", row.InlineTokensToolTip);
        Assert.Equal("", row.InlineTokensText);
    }

    [Fact]
    public void WindowTokens_feed_any_row_and_win_over_the_provider_count()
    {
        var weekly = new UsageWindow("Window_Weekly", WindowKind.Weekly, 42.0, resetsAt: null, windowMinutes: 10080);
        var other = new UsageWindow("Fable", WindowKind.Other, 42.0, resetsAt: null, windowMinutes: null);
        var counted = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300, tokens: new TokenUsage(100));
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            LocalizationService.Instance.SetLanguage("en");
            var row = new UsageRowViewModel(weekly, Now);
            Assert.Equal("", row.InlineTokensText);

            row.WindowTokens = 1_823_457;

            Assert.Equal("1.82 M tokens", row.InlineTokensText);
            Assert.Equal("1,823,457 tokens since this window last reset", row.InlineTokensToolTip);

            var model = new UsageRowViewModel(other, Now) { WindowTokens = 1_823_457 };
            Assert.Equal("1.82 M tokens", model.InlineTokensText);

            var withProviderCount = new UsageRowViewModel(counted, Now);
            Assert.Equal("100 tokens in this window", withProviderCount.InlineTokensToolTip);
            withProviderCount.WindowTokens = 5_000_000;
            Assert.Equal("5,000,000 tokens since this window last reset", withProviderCount.InlineTokensToolTip);
            withProviderCount.WindowTokens = null;
            Assert.Equal("100 tokens in this window", withProviderCount.InlineTokensToolTip);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void RightLabelText_never_carries_the_warning_glyph_at_Crit()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 90.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now);

        Assert.Equal(UsageLevel.Crit, row.Level);
        Assert.DoesNotContain("⚠", row.RightLabelText);
    }

    [Fact]
    public void The_forecast_stays_off_the_right_label_and_off_the_inline_tokens()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 50.0, resetsAt: null, windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now);

        row.ForecastText = "full in about 2h 5m";

        Assert.DoesNotContain("full in about 2h 5m", row.RightLabelText);
        Assert.DoesNotContain("full in about 2h 5m", row.InlineTokensText);
    }

    /// <summary>A window already at its limit has no "full in" left to forecast: the history still
    /// rises, which read as "full in about 0s" under a bar that says the limit is reached.</summary>
    [Fact]
    public void A_full_window_shows_no_time_to_full_forecast()
    {
        var window = new UsageWindow(
            "Window_FiveHour", WindowKind.FiveHour, 100.0, resetsAt: Now.AddHours(1), windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now);
        HistoryChart.ChartPoint[] rising =
        [
            new(Now.AddMinutes(-90), 40), new(Now.AddMinutes(-75), 52), new(Now.AddMinutes(-60), 64),
            new(Now.AddMinutes(-45), 76), new(Now.AddMinutes(-30), 88), new(Now.AddMinutes(-15), 99),
            new(Now.AddMinutes(-1), 100),
        ];
        Assert.NotNull(UsageForecast.TimeToFull(rising, Now, window.ResetsAt));

        row.UpdateForecast(rising, Now, lookback: null);

        Assert.Equal("", row.ForecastText);
    }

    [Fact]
    public void ARowThatAlreadyReadsLimitReachedShowsNoForecast()
    {
        var window = new UsageWindow(
            "Window_FiveHour", WindowKind.FiveHour, 99.6, resetsAt: Now.AddHours(2), windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now);
        HistoryChart.ChartPoint[] rising =
        [
            new(Now.AddMinutes(-90), 90), new(Now.AddMinutes(-75), 92), new(Now.AddMinutes(-60), 94),
            new(Now.AddMinutes(-45), 96), new(Now.AddMinutes(-30), 97.5), new(Now.AddMinutes(-15), 98.8),
            new(Now.AddMinutes(-1), 99.6),
        ];
        Assert.NotNull(UsageForecast.TimeToFull(rising, Now, window.ResetsAt));

        row.UpdateForecast(rising, Now, lookback: null);

        Assert.Equal("", row.ForecastText);
    }

    [Fact]
    public void RightLabelText_is_the_plain_percent_at_Crit()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 90.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now);

        Assert.Equal("90 %", row.RightLabelText);
    }

    [Fact]
    public void ClockText_is_populated_at_Full_density()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: Now.AddHours(2), windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Full);

        Assert.NotEqual("", row.ClockText);
    }

    [Fact]
    public void ClockText_is_populated_at_Mini_density()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: Now.AddHours(2), windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Mini);

        Assert.NotEqual("", row.ClockText);
    }

    [Fact]
    public void A_Mini_row_shows_the_short_clock_and_a_Full_row_the_long_one()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: Now.AddHours(30), windowMinutes: 300);

        var mini = new UsageRowViewModel(window, Now, TileDensity.Mini);
        var full = new UsageRowViewModel(window, Now, TileDensity.Full);

        Assert.Equal(CountdownFormatter.FormatClockShort(window.ResetsAt, Now), mini.ClockText);
        Assert.Equal(CountdownFormatter.FormatClock(window.ResetsAt, Now), full.ClockText);
        Assert.NotEqual(full.ClockText, mini.ClockText);
        Assert.True(mini.UseShortClock);
        Assert.False(full.UseShortClock);
    }

    [Fact]
    public void A_density_switch_swaps_the_clock_text_and_the_Mini_tooltip_carries_the_full_one()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: Now.AddHours(30), windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now, TileDensity.Full);
        var fullText = CountdownFormatter.FormatClock(window.ResetsAt, Now);
        Assert.DoesNotContain(fullText, row.MiniTooltipText, StringComparison.Ordinal);

        row.RefreshCountdown(Now, TileDensity.Mini);

        Assert.Equal(CountdownFormatter.FormatClockShort(window.ResetsAt, Now), row.ClockText);
        Assert.EndsWith(fullText, row.MiniTooltipText, StringComparison.Ordinal);

        row.RefreshCountdown(Now, TileDensity.Full);

        Assert.Equal(fullText, row.ClockText);
        Assert.DoesNotContain(fullText, row.MiniTooltipText, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Mini_tooltip_adds_no_clock_line_when_the_short_text_is_the_full_one()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: Now.AddHours(2), windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Mini);

        Assert.Equal(row.CountdownText, row.MiniTooltipText);
    }

    [Fact]
    public void ClockText_stays_empty_without_a_known_reset_instant_at_every_density()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);

        Assert.Equal("", new UsageRowViewModel(window, Now, TileDensity.Full).ClockText);
        Assert.Equal("", new UsageRowViewModel(window, Now, TileDensity.Mini).ClockText);
    }

    /// <summary>At the limit the whole row reads "100 % · Limit erreicht · 2h 0m · 21:15": the state,
    /// the bare time left and the clock time of the reset, each separated by the same dot, and no
    /// sentence wrapped around the duration that would only cost width.</summary>
    [Fact]
    public void AtLimitWithAKnownResetShowsTheStateTheBareDurationAndTheClock()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 100.0, resetsAt: Now.AddHours(2), windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Full);

        Assert.Equal($"{LocalizationService.Instance["State.LimitReached"]} · 2h", row.CountdownText);
        Assert.NotEqual("", row.ClockText);
        Assert.StartsWith("100 % · ", row.RightLabelText, StringComparison.Ordinal);
        Assert.EndsWith(row.ClockText, row.RightLabelText, StringComparison.Ordinal);
    }

    [Fact]
    public void AtLimitWithoutAKnownResetShowsOnlyTheLimitWords()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 100.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Full);

        Assert.DoesNotContain("·", row.CountdownText);
        Assert.Equal("", row.ClockText);
    }

    [Fact]
    public void BelowTheLimitClockAndCountdownAreUnchangedByTheLimitLogic()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: Now.AddHours(2), windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Full);

        Assert.DoesNotContain("·", row.CountdownText);
        Assert.NotEqual("", row.ClockText);
    }

    [Fact]
    public void ThresholdMarkerShowsAtFullDensityWhenAThresholdIsSet()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Full, thresholdPercent: 85);

        Assert.True(row.ShowThresholdMarker);
    }

    [Fact]
    public void ThresholdMarkerIsHiddenWhenThatWindowsNotificationIsDisabled()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Full, thresholdPercent: null);

        Assert.False(row.ShowThresholdMarker);
    }

    [Fact]
    public void ThresholdMarkerIsHiddenOutsideFullDensityEvenWithAThresholdSet()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Mini, thresholdPercent: 85);

        Assert.False(row.ShowThresholdMarker);
    }

    [Fact]
    public void RefreshCountdown_from_Mini_to_Full_shows_the_marker_and_raises_it()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now, TileDensity.Mini, thresholdPercent: 85);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.RefreshCountdown(Now, TileDensity.Full);

        Assert.True(row.ShowThresholdMarker);
        Assert.Contains(nameof(UsageRowViewModel.ShowThresholdMarker), raised);
    }

    [Fact]
    public void RefreshCountdown_from_Full_to_Mini_hides_the_marker_and_raises_it()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now, TileDensity.Full, thresholdPercent: 85);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.RefreshCountdown(Now, TileDensity.Mini);

        Assert.False(row.ShowThresholdMarker);
        Assert.Contains(nameof(UsageRowViewModel.ShowThresholdMarker), raised);
    }

    [Fact]
    public void DetailTextCarriesCountdownAndClockWithoutThePercent()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: Now.AddHours(2), windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now, TileDensity.Full);

        Assert.NotEqual("", row.CountdownText);
        Assert.NotEqual("", row.ClockText);
        Assert.Equal($"{row.CountdownText} · {row.ClockText}", row.DetailText);
        Assert.DoesNotContain("%", row.DetailText);
        Assert.Equal($"{row.PercentText} · {row.DetailText}", row.RightLabelText);

        var bare = new UsageRowViewModel(
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300), Now);
        Assert.Equal("", bare.DetailText);
        Assert.Equal(bare.PercentText, bare.RightLabelText);
    }

    [Fact]
    public void RightLabelTextShowsTheBarePercent()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            Assert.Equal("42%", new UsageRowViewModel(window, Now).RightLabelText);

            LocalizationService.Instance.SetLanguage("de");
            Assert.Equal("42 %", new UsageRowViewModel(window, Now).RightLabelText);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    [Fact]
    public void MiniPercentText_rounds_the_same_way_as_RightLabelText()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 62.5, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now);

        Assert.Equal("63 %", row.MiniPercentText);
        Assert.StartsWith("63 %", row.RightLabelText);
    }

    [Fact]
    public void MiniPercentText_updates_when_UsedPercent_changes()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now);

        row.UsedPercent = 62.5;

        Assert.Equal("63 %", row.MiniPercentText);
    }

    [Theory]
    [InlineData(50.0, false, "")]
    [InlineData(70.0, true, "wird knapp")]
    [InlineData(90.0, false, "fast am Limit")]
    public void WarnLevelShowsTheAlertIcon(double percent, bool alertIcon, string levelName)
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, percent, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now);

        Assert.Equal(alertIcon, row.ShowAlertIcon);
        Assert.Equal(levelName, row.LevelName);
    }

    [Fact]
    public void TheAccessibleNamesAppendTheLevelNameOnlyOnceItIsNotOk()
    {
        var ok = new UsageRowViewModel(new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 50.0, resetsAt: null, windowMinutes: 300), Now);
        var warn = new UsageRowViewModel(new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 70.0, resetsAt: null, windowMinutes: 300), Now);

        Assert.Equal(ok.LabelText, ok.BarAccessibleName);
        Assert.Equal($"{ok.LabelText}, 50 % genutzt", ok.MiniAccessibleName);
        Assert.Equal($"{warn.LabelText}, wird knapp", warn.BarAccessibleName);
        Assert.Equal($"{warn.LabelText}, 70 % genutzt, wird knapp", warn.MiniAccessibleName);
    }

    [Fact]
    public void TheLevelNameFollowsALevelChangeOnAnUpdate()
    {
        var row = new UsageRowViewModel(new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 50.0, resetsAt: null, windowMinutes: 300), Now);
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.Update(new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 90.0, resetsAt: null, windowMinutes: 300), Now, TileDensity.Full, null);

        Assert.Equal("fast am Limit", row.LevelName);
        Assert.False(row.ShowAlertIcon);
        Assert.Contains(nameof(UsageRowViewModel.BarAccessibleName), changed);
    }

    [Fact]
    public void ThePercentTextFollowsALanguageSwitchWithAnUnchangedValue()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);
        try
        {
            LocalizationService.Instance.SetLanguage("de");
            var row = new UsageRowViewModel(window, Now);
            var changed = new List<string?>();
            row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            LocalizationService.Instance.SetLanguage("en");
            row.Update(window, Now, TileDensity.Full, null);

            Assert.Equal("42%", row.PercentText);
            Assert.Contains(nameof(UsageRowViewModel.PercentText), changed);
            Assert.Contains(nameof(UsageRowViewModel.MiniPercentText), changed);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
        }
    }

    private static UsageRowViewModel RowAt(double percent, double? threshold, WindowKind kind = WindowKind.FiveHour)
    {
        var window = new UsageWindow(
            kind == WindowKind.FiveHour ? "Window_FiveHour" : "Window_Weekly", kind, percent,
            resetsAt: null, windowMinutes: kind == WindowKind.FiveHour ? 300 : 10080);
        return new UsageRowViewModel(window, Now, TileDensity.Full, threshold);
    }

    [Theory]
    [InlineData(WindowKind.FiveHour, 85.0, 60.0, UsageLevel.Ok)]
    [InlineData(WindowKind.FiveHour, 85.0, 60.1, UsageLevel.Warn)]
    [InlineData(WindowKind.FiveHour, 85.0, 85.0, UsageLevel.Warn)]
    [InlineData(WindowKind.FiveHour, 85.0, 85.1, UsageLevel.Crit)]
    [InlineData(WindowKind.Weekly, 75.0, 70.0, UsageLevel.Warn)]
    [InlineData(WindowKind.Weekly, 75.0, 80.0, UsageLevel.Warn)]
    [InlineData(WindowKind.Other, 75.0, 90.0, UsageLevel.Crit)]
    public void The_built_in_default_threshold_keeps_the_fixed_60_85_levels(WindowKind kind, double threshold, double percent, UsageLevel expected)
    {
        Assert.Equal(expected, RowAt(percent, threshold, kind).Level);
    }

    [Theory]
    [InlineData(WindowKind.FiveHour, 90.0, 64.9, UsageLevel.Ok)]
    [InlineData(WindowKind.FiveHour, 90.0, 65.0, UsageLevel.Warn)]
    [InlineData(WindowKind.FiveHour, 90.0, 89.9, UsageLevel.Warn)]
    [InlineData(WindowKind.FiveHour, 90.0, 90.0, UsageLevel.Crit)]
    [InlineData(WindowKind.Weekly, 50.0, 24.9, UsageLevel.Ok)]
    [InlineData(WindowKind.Weekly, 50.0, 25.0, UsageLevel.Warn)]
    [InlineData(WindowKind.Weekly, 50.0, 50.0, UsageLevel.Crit)]
    [InlineData(WindowKind.FiveHour, 20.0, 0.0, UsageLevel.Ok)]
    [InlineData(WindowKind.FiveHour, 20.0, 5.0, UsageLevel.Warn)]
    [InlineData(WindowKind.FiveHour, 20.0, 20.0, UsageLevel.Crit)]
    public void An_own_threshold_turns_the_bar_red_there_and_yellow_25_points_before(WindowKind kind, double threshold, double percent, UsageLevel expected)
    {
        Assert.Equal(expected, RowAt(percent, threshold, kind).Level);
    }

    [Fact]
    public void No_threshold_keeps_the_old_levels()
    {
        Assert.Equal(UsageLevel.Ok, RowAt(60, null).Level);
        Assert.Equal(UsageLevel.Warn, RowAt(70, null).Level);
        Assert.Equal(UsageLevel.Crit, RowAt(90, null).Level);
    }

    [Fact]
    public void The_five_hour_default_is_not_the_weekly_one()
    {
        // 75 is the built-in value for the week but an own value for the five-hour window.
        Assert.Equal(UsageLevel.Warn, RowAt(70, 75, WindowKind.Weekly).Level);
        Assert.Equal(UsageLevel.Warn, RowAt(70, 75, WindowKind.FiveHour).Level);
        Assert.Equal(UsageLevel.Crit, RowAt(80, 75, WindowKind.FiveHour).Level);
        Assert.Equal(UsageLevel.Warn, RowAt(80, 75, WindowKind.Weekly).Level);
    }

    [Fact]
    public void Changing_the_threshold_relevels_the_row_and_its_texts()
    {
        var row = RowAt(70, 90);
        Assert.Equal(UsageLevel.Warn, row.Level);
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 70, resetsAt: null, windowMinutes: 300);

        row.Update(window, Now, TileDensity.Full, 60);

        Assert.Equal(UsageLevel.Crit, row.Level);
        Assert.Contains(nameof(UsageRowViewModel.LevelName), changed);
        Assert.Contains(nameof(UsageRowViewModel.BarAccessibleName), changed);

        row.Update(window, Now, TileDensity.Full, null);
        Assert.Equal(UsageLevel.Warn, row.Level);
    }

    [Fact]
    public void A_changed_threshold_alone_announces_nothing_and_a_rise_uses_the_own_levels()
    {
        var row = RowAt(70, 90);
        var same = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 70, resetsAt: null, windowMinutes: 300);
        Assert.Null(row.Update(same, Now, TileDensity.Full, 60));

        var risen = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 66, resetsAt: null, windowMinutes: 300);
        var low = RowAt(30, 90);
        Assert.Equal("A11y.Level.Warn", low.Update(risen, Now, TileDensity.Full, 90));
    }

    [Fact]
    public void Classify_turns_Warn_only_strictly_above_WarnFrom()
    {
        Assert.Equal(UsageLevel.Ok, UsageRowViewModel.Classify(UsageRowViewModel.WarnFrom));
        Assert.Equal(UsageLevel.Warn, UsageRowViewModel.Classify(UsageRowViewModel.WarnFrom + 0.1));
    }

    [Fact]
    public void AllowanceText_names_both_numbers_and_the_unit_when_an_allowance_exists()
    {
        var window = new UsageWindow(
            "Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300,
            allowance: new UsageAllowance(210, 500, "Window.Other"));

        var row = new UsageRowViewModel(window, Now);

        Assert.Contains("210", row.AllowanceText);
        Assert.Contains("500", row.AllowanceText);
        Assert.Contains("42", row.AllowanceText);
    }

    [Fact]
    public void AllowanceText_is_empty_when_the_window_carries_no_allowance()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);

        var row = new UsageRowViewModel(window, Now);

        Assert.Equal("", row.AllowanceText);
    }

    private static UsageRowViewModel RowAtPace(double used, int? windowMinutes, DateTimeOffset? resetsAt, UsageAllowance? allowance = null) =>
        new(new UsageWindow("Window_FiveHour", WindowKind.FiveHour, used, resetsAt, windowMinutes, allowance: allowance), Now);

    [Fact]
    public void PacePercent_is_the_elapsed_share_of_the_window()
    {
        var row = RowAtPace(50, 300, Now.AddHours(2));

        Assert.Equal(60, row.PacePercent!.Value, 6);
    }

    [Fact]
    public void PacePercent_is_null_without_a_window_length()
    {
        // A 5-hour window needs no figure from the provider (it lasts five hours), an unnamed other one does.
        var unknownLength = new UsageWindow("Some limit", WindowKind.Other, 50, Now.AddHours(2), null);
        Assert.Null(new UsageRowViewModel(unknownLength, Now).PacePercent);
        Assert.Null(RowAtPace(50, 300, null).PacePercent);
    }

    [Fact]
    public void PacePercent_falls_back_to_the_length_the_window_kind_has()
    {
        Assert.Equal(60, RowAtPace(50, null, Now.AddHours(2)).PacePercent!.Value, 6);
    }

    [Fact]
    public void PacePercent_is_null_once_the_reset_has_passed()
    {
        Assert.Null(RowAtPace(50, 300, Now.AddMinutes(-1)).PacePercent);
    }

    [Fact]
    public void PacePercent_follows_the_countdown_tick()
    {
        var row = RowAtPace(50, 300, Now.AddHours(2));

        row.RefreshCountdown(Now.AddHours(1), TileDensity.Full);

        Assert.Equal(80, row.PacePercent!.Value, 6);
    }

    [Theory]
    [InlineData(70, "Tile.Pace.Above")]
    [InlineData(62, "Tile.Pace.On")]
    [InlineData(58, "Tile.Pace.On")]
    [InlineData(40, "Tile.Pace.Below")]
    public void BarTooltipText_names_how_usage_compares_with_the_pace(double used, string key)
    {
        var row = RowAtPace(used, 300, Now.AddHours(2));

        Assert.Equal(LocalizationService.Instance.Format(key, "60"), row.BarTooltipText);
    }

    [Fact]
    public void BarTooltipText_puts_the_allowance_line_before_the_pace_line()
    {
        var row = RowAtPace(40, 300, Now.AddHours(2), new UsageAllowance(200, 500, "Unit.Requests"));

        var lines = row.BarTooltipText.Split(Environment.NewLine);

        Assert.Equal(2, lines.Length);
        Assert.Equal(row.AllowanceText, lines[0]);
        Assert.Equal(row.PaceText, lines[1]);
    }

    [Fact]
    public void BarTooltipText_is_empty_without_allowance_and_pace()
    {
        Assert.Equal("", RowAtPace(40, null, null).BarTooltipText);
    }

    [Fact]
    public void BarTooltipText_never_names_the_notification_threshold()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now, TileDensity.Full, thresholdPercent: 85);

        Assert.True(row.ShowThresholdMarker);
        Assert.Equal("", row.BarTooltipText);
    }

    [Fact]
    public void MiniTooltipText_joins_the_countdown_and_the_forecast_and_drops_empty_lines()
    {
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, Now.AddHours(2), windowMinutes: 300);
        var row = new UsageRowViewModel(window, Now, TileDensity.Mini);
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.NotEqual("", row.CountdownText);
        Assert.Equal(row.CountdownText, row.MiniTooltipText);

        row.ForecastText = "full in about 2h 5m";

        Assert.Equal(row.CountdownText + Environment.NewLine + "full in about 2h 5m", row.MiniTooltipText);
        Assert.Contains(nameof(UsageRowViewModel.MiniTooltipText), raised);

        var noReset = new UsageRowViewModel(
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42.0, resetsAt: null, windowMinutes: 300), Now, TileDensity.Mini);
        Assert.Equal("", noReset.MiniTooltipText);
        noReset.ForecastText = "full in about 2h 5m";
        Assert.Equal("full in about 2h 5m", noReset.MiniTooltipText);
    }

    [Fact]
    public void Tooltips_that_only_repeat_a_visible_name_are_gone_and_the_percent_carries_the_forecast()
    {
        var src = Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views");
        var bar = File.ReadAllText(Path.Combine(src, "Controls", "UsageBar.xaml"));
        var tile = File.ReadAllText(Path.Combine(src, "Controls", "ProviderTile.xaml"));
        var stats = File.ReadAllText(Path.Combine(src, "StatsWindow.xaml"));

        Assert.DoesNotContain("ToolTip=\"{Binding LabelText}\"", bar);
        Assert.DoesNotContain("ToolTip=\"{Binding HeaderDisplayName}\"", tile);
        Assert.DoesNotContain("Tip.Stats.Chart.ByProvider", stats);
        Assert.DoesNotContain("Tip.Stats.Chart.ByEffort", stats);
        Assert.DoesNotContain("Tip.Stats.BusiestDay", stats);

        var percentStart = bar.IndexOf("<TextBlock Text=\"{Binding PercentText}\"", StringComparison.Ordinal);
        var percentEnd = bar.IndexOf("<TextBlock Text=\"{Binding Tag", percentStart, StringComparison.Ordinal);
        var percent = bar[percentStart..percentEnd];
        Assert.Contains("ToolTip=\"{Binding ForecastText, Converter={StaticResource NullIfEmpty}}\"", percent);

        var mini = tile[tile.IndexOf("x:Key=\"MiniRowTemplate\"", StringComparison.Ordinal)..];
        mini = mini[..mini.IndexOf("</DataTemplate>", StringComparison.Ordinal)];
        Assert.Contains("ToolTip=\"{Binding MiniTooltipText, Converter={StaticResource NullIfEmpty}}\"", mini);
    }
}
