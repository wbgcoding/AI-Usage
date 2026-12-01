using System.Globalization;
using AiUsage.Models;
using AiUsage.Providers.Parsing;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// Cursor answers in a different shape per plan: the usage summary current plans are billed by, and
/// the request counters of the old request-based plans. Anything else stays silent - proven here
/// against fixtures shaped like each.
/// </summary>
[Trait("Layer", "Logic")]
public class CursorUsageParserTests
{
    // Instants are built from the machine clock: the parser drops a date more than a year away from it,
    // so a fixed date would turn these tests red once the calendar passes it.
    private static DateTimeOffset InDays(int days) => new(DateTime.UtcNow.Date.AddDays(days), TimeSpan.Zero);

    private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    [Fact]
    public void A_usage_summary_without_a_model_split_reads_the_plans_own_percent_and_resets_at_the_cycle_end()
    {
        var end = InDays(10);
        var json = """
            {"billingCycleStart": "START", "billingCycleEnd": "END",
             "membershipType": "pro", "isUnlimited": false,
             "individualUsage": {"plan": {"enabled": true, "used": 1250, "limit": 2000, "remaining": 750,
                                          "totalPercentUsed": 62.5},
                                 "onDemand": {"enabled": false, "used": 0, "limit": null, "remaining": null}}}
            """.Replace("START", Iso(InDays(-20)), StringComparison.Ordinal).Replace("END", Iso(end), StringComparison.Ordinal);

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal("Window_Month", window.Label);
        Assert.Equal(WindowKind.Other, window.Kind);
        Assert.Equal(62.5, window.UsedPercent, precision: 3);
        Assert.Equal(end, window.ResetsAt);
    }

    [Fact]
    public void A_usage_summary_with_a_model_split_emits_a_window_per_bar_instead_of_the_combined_one()
    {
        // Sanitised shape of the live 2026-09-26 probe: /api/usage-summary with both
        // autoPercentUsed and apiPercentUsed present, no grokBot merged in.
        var end = InDays(10);
        var json = """
            {"billingCycleStart": "START", "billingCycleEnd": "END",
             "membershipType": "pro", "limitType": "user", "isUnlimited": false,
             "individualUsage": {"plan": {"enabled": true, "used": 2000, "limit": 2000,
                                          "remaining": 0,
                                          "breakdown": {"included": 2000, "bonus": 15376, "total": 17376},
                                          "autoPercentUsed": 29.491111111111113, "apiPercentUsed": 91.22222222222223,
                                          "totalPercentUsed": 35.1030303030303},
                                 "onDemand": {"enabled": false, "used": 0, "limit": null, "remaining": null}},
             "teamUsage": {}}
            """.Replace("START", Iso(InDays(-20)), StringComparison.Ordinal).Replace("END", Iso(end), StringComparison.Ordinal);

        var windows = CursorUsageParser.Parse(json);

        Assert.Equal(2, windows.Count);
        Assert.Equal("Window_CursorModels", windows[0].Label);
        Assert.Equal(WindowKind.Other, windows[0].Kind);
        Assert.Equal(29.491111111111113, windows[0].UsedPercent, precision: 6);
        Assert.Equal(end, windows[0].ResetsAt);
        Assert.Equal("Window_OtherModels", windows[1].Label);
        Assert.Equal(WindowKind.Other, windows[1].Kind);
        Assert.Equal(91.22222222222223, windows[1].UsedPercent, precision: 6);
        Assert.Equal(end, windows[1].ResetsAt);
    }

    [Fact]
    public void A_usage_summary_whose_plan_block_counts_in_cents_reads_the_spend_against_the_allowance()
    {
        const string json = """
            {"billingCycleEnd": "2026-10-05T10:00:00.000Z",
             "individualUsage": {"plan": {"enabled": true, "usedIncludedUsageCents": 750, "includedUsageCents": 2000}}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal("Window_Month", window.Label);
        Assert.Equal(37.5, window.UsedPercent, precision: 3);
    }

    [Fact]
    public void A_merged_in_grok_bot_object_becomes_a_third_weekly_window_after_the_split()
    {
        var grokReset = InDays(3);
        var json = """
            {"billingCycleEnd": "END",
             "individualUsage": {"plan": {"autoPercentUsed": 29.5, "apiPercentUsed": 91.2}},
             "grokBot": {"usagePercent": 0, "nextResetTimestampUtc": "GROK"}}
            """.Replace("END", Iso(InDays(10)), StringComparison.Ordinal).Replace("GROK", Iso(grokReset), StringComparison.Ordinal);

        var windows = CursorUsageParser.Parse(json);

        Assert.Equal(3, windows.Count);
        Assert.Equal("Window_CursorModels", windows[0].Label);
        Assert.Equal("Window_OtherModels", windows[1].Label);
        Assert.Equal("Window_GrokBotWeekly", windows[2].Label);
        Assert.Equal(WindowKind.Other, windows[2].Kind);
        Assert.Equal(0, windows[2].UsedPercent);
        Assert.Equal(10080, windows[2].WindowMinutes);
        Assert.Equal(grokReset, windows[2].ResetsAt);
    }

    [Fact]
    public void A_merged_in_grok_bot_object_rides_along_even_without_a_model_split()
    {
        const string json = """
            {"billingCycleEnd": "2026-10-18T20:25:48.000Z",
             "individualUsage": {"plan": {"totalPercentUsed": 35.1}},
             "grokBot": {"usagePercent": 12.5, "nextResetTimestampUtc": "2026-10-02T20:35:33.260Z"}}
            """;

        var windows = CursorUsageParser.Parse(json);

        Assert.Equal(2, windows.Count);
        Assert.Equal("Window_Month", windows[0].Label);
        Assert.Equal("Window_GrokBotWeekly", windows[1].Label);
        Assert.Equal(12.5, windows[1].UsedPercent, precision: 3);
    }

    [Fact]
    public void A_grok_bot_object_without_a_numeric_percent_is_ignored()
    {
        const string json = """
            {"individualUsage": {"plan": {"totalPercentUsed": 10}}, "grokBot": {"usagePercent": null}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));
        Assert.Equal("Window_Month", window.Label);
    }

    [Fact]
    public void A_usage_summary_without_a_percent_field_divides_used_by_limit()
    {
        const string json = """
            {"billingCycleEnd": "2026-10-05T10:00:00Z",
             "individualUsage": {"plan": {"used": 500, "limit": 2000}}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(25, window.UsedPercent, precision: 3);
    }

    [Fact]
    public void An_unlimited_usage_summary_without_numbers_reads_as_nothing_used()
    {
        const string json = """
            {"isUnlimited": true, "individualUsage": {"plan": {"enabled": true}}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(0, window.UsedPercent);
    }

    [Fact]
    public void A_usage_summary_whose_plan_carries_no_numbers_yields_no_window()
    {
        const string json = """
            {"isUnlimited": false, "individualUsage": {"plan": {"enabled": true, "limit": 0}}}
            """;

        Assert.Empty(CursorUsageParser.Parse(json));
    }

    [Fact]
    public void The_request_counters_of_a_usage_based_plan_carry_no_limit_and_yield_no_window()
    {
        // The live shape of /api/usage on a current plan: one model, a request count, no limit.
        const string json = """
            {"gpt-4": {"numRequests": 12, "numRequestsTotal": 40, "numTokens": 9000, "maxTokenUsage": null, "maxRequestUsage": null},
             "startOfMonth": "2026-09-05T10:00:00.000Z"}
            """;

        Assert.Empty(CursorUsageParser.Parse(json));
    }

    [Fact]
    public void A_root_level_request_pair_with_an_iso_reset_becomes_one_month_window()
    {
        var start = InDays(-10);
        var json = """
            {"numRequests": 420, "maxRequestUsage": 500, "startOfMonth": "START", "totalTokens": 12345}
            """.Replace("START", Iso(start), StringComparison.Ordinal);

        var windows = CursorUsageParser.Parse(json);

        var window = Assert.Single(windows);
        Assert.Equal("Window_Month", window.Label);
        Assert.Equal(WindowKind.Other, window.Kind);
        Assert.Equal(84, window.UsedPercent, precision: 3);
        Assert.Equal(start.AddMonths(1), window.ResetsAt);
        Assert.Equal(12345, window.Tokens?.TotalTokens);
    }

    [Fact]
    public void A_cycle_start_at_the_end_of_the_calendar_reads_as_no_reset_instead_of_throwing()
    {
        const string json = """
            {"numRequests": 420, "maxRequestUsage": 500, "startOfMonth": "9999-12-31T00:00:00Z"}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(84, window.UsedPercent, precision: 3);
        Assert.Null(window.ResetsAt);
    }

    [Fact]
    public void A_request_pair_nested_under_a_model_key_with_a_unix_reset_is_read_too()
    {
        // A cycle that started ten days ago, so the reset stays plausible whenever the test runs.
        var start = DateTimeOffset.UtcNow.AddDays(-10).ToUnixTimeSeconds();
        var json = "{\"gpt-4-1\": {\"numRequests\": 30, \"maxRequestUsage\": 120, \"inputTokens\": 100, \"outputTokens\": 50}, \"startOfMonth\": " + start + "}";

        var windows = CursorUsageParser.Parse(json);

        var window = Assert.Single(windows);
        Assert.Equal(25, window.UsedPercent, precision: 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(start).AddMonths(1), window.ResetsAt);
        Assert.Equal(150, window.Tokens?.TotalTokens);
    }

    [Fact]
    public void A_used_included_usage_cents_pair_becomes_one_month_window()
    {
        const string json = """{"usedIncludedUsageCents": 750, "includedUsageCents": 2000}""";

        var windows = CursorUsageParser.Parse(json);

        var window = Assert.Single(windows);
        Assert.Equal(37.5, window.UsedPercent, precision: 3);
        Assert.Null(window.ResetsAt);
        Assert.Null(window.Tokens);
    }

    [Fact]
    public void The_same_pair_without_the_cents_suffix_is_read_too()
    {
        const string json = """{"usedIncludedUsage": 5, "includedUsage": 20}""";

        var windows = CursorUsageParser.Parse(json);

        Assert.Equal(25, Assert.Single(windows).UsedPercent, precision: 3);
    }

    [Fact]
    public void A_limit_of_zero_yields_no_window()
    {
        const string json = """{"numRequests": 10, "maxRequestUsage": 0}""";

        Assert.Empty(CursorUsageParser.Parse(json));
    }

    [Fact]
    public void A_foreign_json_object_yields_no_window()
    {
        const string json = """{"unrelated": true, "count": 5}""";

        Assert.Empty(CursorUsageParser.Parse(json));
    }

    [Fact]
    public void Non_json_text_yields_no_window()
    {
        Assert.Empty(CursorUsageParser.Parse("<html>not json</html>"));
    }

    [Fact]
    public void Several_models_without_a_request_limit_yield_no_month_window()
    {
        const string json = """
            {"gpt-4-1": {"numRequests": 10, "maxRequestUsage": null, "numTokens": 1000},
             "gpt-5": {"numRequests": 20, "maxRequestUsage": null, "numTokens": 2500}}
            """;

        var windows = CursorUsageParser.Parse(json);

        Assert.DoesNotContain(windows, window => window.Label == "Window_Month");
        Assert.Empty(windows);
    }

    [Fact]
    public void Several_models_with_one_limit_still_carry_the_token_sum_of_all_of_them()
    {
        const string json = """
            {"gpt-4-1": {"numRequests": 10, "maxRequestUsage": 100, "numTokens": 1000},
             "gpt-5": {"numRequests": 20, "maxRequestUsage": null, "numTokens": 2500}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(10, window.UsedPercent, precision: 3);
        Assert.Equal(3500, window.Tokens?.TotalTokens);
    }

    [Fact]
    public void Several_models_with_request_limits_are_summed_not_read_from_the_first_alone()
    {
        const string json = """
            {"gpt-4-1": {"numRequests": 10, "maxRequestUsage": 100},
             "gpt-5": {"numRequests": 30, "maxRequestUsage": 200}}
            """;

        var windows = CursorUsageParser.Parse(json);

        var window = Assert.Single(windows);
        // 40 of 300, not 10 of 100 (the first model alone).
        Assert.Equal(40.0 / 3, window.UsedPercent, precision: 3);
        Assert.Equal(40, window.Allowance?.Used);
        Assert.Equal(300, window.Allowance?.Total);
        Assert.Equal("Unit.Requests", window.Allowance?.UnitKey);
    }

    [Fact]
    public void A_model_with_a_negative_request_count_or_limit_is_left_out()
    {
        const string json = """
            {"gpt-4": {"numRequests": 50, "maxRequestUsage": 500, "numTokens": 100},
             "gpt-5": {"numRequests": -50, "maxRequestUsage": 500, "numTokens": 900},
             "o3": {"numRequests": 5, "maxRequestUsage": -500, "numTokens": 900}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(50, window.Allowance?.Used);
        Assert.Equal(500, window.Allowance?.Total);
        Assert.Equal(100, window.Tokens?.TotalTokens);
        Assert.Contains(CursorUsageParser.ChangeNotes(json), note => note.Contains("negative"));
    }

    [Theory]
    [InlineData("""{"numRequests": -50, "maxRequestUsage": 500}""")]
    [InlineData("""{"gpt-5": {"numRequests": 50, "maxRequestUsage": -500}}""")]
    public void A_lone_negative_request_block_yields_no_window_and_a_note(string json)
    {
        Assert.Empty(CursorUsageParser.Parse(json));
        Assert.Contains(CursorUsageParser.ChangeNotes(json), note => note.Contains("negative"));
    }

    [Fact]
    public void Token_sums_drop_negative_counts_and_never_overflow()
    {
        const string json = """
            {"gpt-4": {"numRequests": 1, "maxRequestUsage": 10, "numTokens": 9223372036854775807},
             "gpt-5": {"numRequests": 1, "maxRequestUsage": 10, "numTokens": 500},
             "o3": {"numRequests": 1, "maxRequestUsage": 10, "numTokens": -7}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(long.MaxValue, window.Tokens?.TotalTokens);

        const string pair = """{"individualUsage":null,"inputTokens":9223372036854775807,"outputTokens":9223372036854775807,"numRequests":1,"maxRequestUsage":10}""";
        Assert.Equal(long.MaxValue, Assert.Single(CursorUsageParser.Parse(pair)).Tokens?.TotalTokens);

        const string negative = """{"inputTokens":-5,"outputTokens":3,"numRequests":1,"maxRequestUsage":10}""";
        Assert.Null(Assert.Single(CursorUsageParser.Parse(negative)).Tokens);
    }

    // The older usage shape lists unlimited models with a null limit next to the limited one; their
    // requests used to land on the limited model's share and push it toward 100 %.
    [Fact]
    public void Requests_to_a_model_without_a_limit_do_not_count_against_the_limited_one()
    {
        const string json = """
            {"gpt-4": {"numRequests": 50, "maxRequestUsage": 500},
             "gpt-3.5-turbo": {"numRequests": 400, "maxRequestUsage": null},
             "gpt-4-32k": {"numRequests": 0, "maxRequestUsage": null}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(10, window.UsedPercent, precision: 3);
        Assert.Equal(50, window.Allowance?.Used);
        Assert.Equal(500, window.Allowance?.Total);
    }

    [Fact]
    public void Exactly_one_model_object_still_reads_as_it_always_has()
    {
        const string json = """{"gpt-4-1": {"numRequests": 30, "maxRequestUsage": 120}}""";

        var windows = CursorUsageParser.Parse(json);

        Assert.Equal(25, Assert.Single(windows).UsedPercent, precision: 3);
    }

    [Fact]
    public void A_body_with_none_of_the_recognised_fields_still_yields_no_window()
    {
        const string json = """{"gpt-4-1": {"somethingElse": 1}, "gpt-5": {"somethingElse": 2}}""";

        Assert.Empty(CursorUsageParser.Parse(json));
    }

    [Fact]
    public void A_cycle_end_in_the_year_58000_shows_no_countdown()
    {
        // Milliseconds since the epoch, but ten thousand times too large.
        const string json = """
            {"billingCycleEnd": 1770000000000000, "individualUsage": {"plan": {"totalPercentUsed": 40}}}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Equal(40, window.UsedPercent, precision: 3);
        Assert.Null(window.ResetsAt);
    }

    [Fact]
    public void A_start_of_month_far_in_the_past_shows_no_countdown()
    {
        const string json = """
            {"gpt-4": {"numRequests": 12, "maxRequestUsage": 100}, "startOfMonth": "1971-01-05T10:00:00.000Z"}
            """;

        var window = Assert.Single(CursorUsageParser.Parse(json));

        Assert.Null(window.ResetsAt);
    }
}
