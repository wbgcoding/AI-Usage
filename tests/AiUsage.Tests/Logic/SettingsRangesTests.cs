using AiUsage.Models;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class SettingsRangesTests
{
    [Theory]
    [InlineData(14, 15)]
    [InlineData(16 * 60, 15 * 60)]
    [InlineData(60, 60)]
    public void ClampRefreshSecondsMatchesTheLiteralExamples(int input, int expected) =>
        Assert.Equal(expected, SettingsRanges.ClampRefreshSeconds(input));

    [Theory]
    [InlineData(40, 50)]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    [InlineData(150, 100)]
    public void ClampThresholdMatchesTheLiteralExamples(double input, double expected) =>
        Assert.Equal(expected, SettingsRanges.ClampThreshold(input));

    [Theory]
    [InlineData(6, 7)]
    [InlineData(4000, 3650)]
    [InlineData(365, 365)]
    [InlineData(1460, 1460)]
    [InlineData(1600, 1460)]
    public void SnapRetentionDaysMatchesTheLiteralExamples(int input, int expected) =>
        Assert.Equal(expected, SettingsRanges.SnapRetentionDays(input));

    [Fact]
    public void At30DaysRetentionOnlyYearIsNotOffered()
    {
        var available = SettingsRanges.AvailableChartRanges(30);

        Assert.Contains(available, o => o.Value == "Day");
        Assert.Contains(available, o => o.Value == "Week");
        Assert.Contains(available, o => o.Value == "Month");
        Assert.DoesNotContain(available, o => o.Value == "Year");
    }

    [Fact]
    public void AtMaxRetentionEveryRangeIsOffered()
    {
        var available = SettingsRanges.AvailableChartRanges(3650);

        Assert.Equal(5, available.Count);
    }

    // "All" means whatever history actually exists, so - unlike "Year" - it stays offered no
    // matter how short the retention setting is.
    [Fact]
    public void AllIsOfferedAtTheDefaultRetentionOfAYear()
    {
        var available = SettingsRanges.AvailableChartRanges(365);

        Assert.Contains(available, o => o.Value == "All");
    }

    [Fact]
    public void At30DaysRetentionYearIsExcludedButAllIsStillOffered()
    {
        var available = SettingsRanges.AvailableChartRanges(30);

        Assert.DoesNotContain(available, o => o.Value == "Year");
        Assert.Contains(available, o => o.Value == "All");
    }

    [Fact]
    public void ResolveThresholdReturnsTheDefaultOfTheWindowKindWhenTheAccountHasNoOwnValue()
    {
        var settings = new AppSettings
        {
            DefaultThreshold = 77, DefaultThresholdEnabled = false,
            DefaultThresholdWeekly = 66, DefaultThresholdWeeklyEnabled = true,
            DefaultThresholdOther = 58, DefaultThresholdOtherEnabled = false,
        };

        Assert.Equal((77.0, false), SettingsRanges.ResolveThreshold(settings, "claude", WindowKind.FiveHour));
        Assert.Equal((66.0, true), SettingsRanges.ResolveThreshold(settings, "claude", WindowKind.Weekly));
        Assert.Equal((58.0, false), SettingsRanges.ResolveThreshold(settings, "claude", WindowKind.Other));
    }

    [Fact]
    public void ResolveThresholdLetsAnOwnValueReplaceOnlyItsOwnWindowKind()
    {
        var settings = new AppSettings { DefaultThreshold = 90, DefaultThresholdWeekly = 70, DefaultThresholdOther = 80 };
        settings.Providers["claude"].ThresholdOverrides =
        [
            new ThresholdOverride { Kind = nameof(WindowKind.Weekly), Percent = 55, Enabled = false },
            new ThresholdOverride { Kind = nameof(WindowKind.Other), Percent = 95, Enabled = true },
        ];

        Assert.Equal((90.0, true), SettingsRanges.ResolveThreshold(settings, "claude", WindowKind.FiveHour));
        Assert.Equal((55.0, false), SettingsRanges.ResolveThreshold(settings, "claude", WindowKind.Weekly));
        Assert.Equal((95.0, true), SettingsRanges.ResolveThreshold(settings, "claude", WindowKind.Other));
        Assert.Equal((70.0, true), SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.Weekly));
        Assert.Equal((80.0, true), SettingsRanges.ResolveThreshold(settings, "codex", WindowKind.Other));
    }

    [Fact]
    public void ResolveThresholdFallsBackToTheDefaultsForAProviderWithNoOwnSettingsEntry()
    {
        var settings = new AppSettings
        {
            DefaultThreshold = 42, DefaultThresholdEnabled = true,
            DefaultThresholdWeekly = 61, DefaultThresholdWeeklyEnabled = false,
        };

        Assert.Equal((42.0, true), SettingsRanges.ResolveThreshold(settings, "not-registered", WindowKind.FiveHour));
        Assert.Equal((61.0, false), SettingsRanges.ResolveThreshold(settings, "not-registered", WindowKind.Weekly));
    }
}
