using AiUsage.Storage;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class StatsSettingsMigrationTests
{
    [Theory]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"Day\",\"statsPerDayView\":\"Weekday\"}", "WeekdayHour")]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"Day\",\"statsPerDayView\":\"Hour\"}", "WeekdayHour")]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"Day\",\"statsPerDayView\":\"Day\"}", "Day")]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"Model\",\"statsPerDayView\":\"Hour\"}", "Model")]
    [InlineData("{\"schemaVersion\":1,\"statsPerDayView\":\"Weekday\"}", "WeekdayHour")]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"Week\"}", "Week")]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"Weekday\"}", "WeekdayHour")]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"Hour\"}", "WeekdayHour")]
    [InlineData("{\"schemaVersion\":1,\"statsGrouping\":\"WeekdayHour\"}", "WeekdayHour")]
    public void The_old_chart_switch_carries_into_the_grouping(string json, string expected)
    {
        var (settings, refusal) = SettingsStore.Validate(json);

        Assert.Null(refusal);
        Assert.Equal(expected, settings!.StatsGrouping);
        Assert.Null(settings.LegacyStatsPerDayView);
    }
}
