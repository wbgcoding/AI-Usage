using AiUsage.Providers;
using AiUsage.Providers.Parsing;
using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>
/// The Gemini subscription tier comes from the signed-in page as plain text (the usage answer has
/// none). Known names map to the tile's plan names, an unknown one stays visible as tidy text and is
/// reported once, and no text at all is no plan.
/// </summary>
[Trait("Layer", "Logic")]
public class GeminiPlanParserTests
{
    [Theory]
    [InlineData("Google AI Pro", "Pro")]
    [InlineData("Google AI Ultra", "Ultra")]
    [InlineData("Google AI Plus", "Plus")]
    [InlineData("google ai pro", "Pro")]
    [InlineData("Google AI Free", "Free")]
    public void A_known_tier_maps_to_the_plan_name_without_a_note(string raw, string expected)
    {
        var tidy = GeminiPlanParser.Tidy(raw);

        Assert.Equal(expected, PlanTier.Normalize(tidy));
        Assert.Empty(GeminiPlanParser.ChangeNotes(tidy));
    }

    /// <summary>The usage page names the tier as a bare, upper-case badge word next to its heading
    /// (measured on a live Pro account), not as "Google AI Pro".</summary>
    [Theory]
    [InlineData("PRO", "Pro")]
    [InlineData("ULTRA", "Ultra")]
    [InlineData("PLUS", "Plus")]
    [InlineData(" Pro ", "Pro")]
    public void A_bare_badge_word_maps_to_the_plan_name_without_a_note(string raw, string expected)
    {
        var tidy = GeminiPlanParser.Tidy(raw);

        Assert.Equal(expected, PlanTier.Normalize(tidy));
        Assert.Empty(GeminiPlanParser.ChangeNotes(tidy));
    }

    [Fact]
    public void An_unknown_bare_badge_shows_nothing_and_is_noted()
    {
        var tidy = GeminiPlanParser.Tidy("ELITE");

        Assert.Null(PlanTier.Normalize(tidy));
        var note = Assert.Single(GeminiPlanParser.ChangeNotes(tidy));
        Assert.Contains("ELITE", note);
    }

    [Fact]
    public void An_unknown_tier_stays_visible_as_tidy_text_and_is_noted()
    {
        var tidy = GeminiPlanParser.Tidy("Google   AI   Premium\n");

        Assert.Equal("Google AI Premium", tidy);
        Assert.Equal("Premium", PlanTier.Normalize(tidy));
        var note = Assert.Single(GeminiPlanParser.ChangeNotes(tidy));
        Assert.Contains("Google AI Premium", note);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void No_text_is_no_plan_and_no_note(string? raw)
    {
        var tidy = GeminiPlanParser.Tidy(raw);

        Assert.Null(tidy);
        Assert.Empty(GeminiPlanParser.ChangeNotes(tidy));
    }

    [Fact]
    public void A_long_text_is_cut_short_so_page_text_never_flows_through()
    {
        var tidy = GeminiPlanParser.Tidy("Google AI " + new string('x', 500));

        Assert.NotNull(tidy);
        Assert.True(tidy.Length <= 40);
    }

    [Fact]
    public void An_unknown_tier_with_an_address_in_it_is_logged_without_the_address()
    {
        var note = Assert.Single(GeminiPlanParser.ChangeNotes("Google AI someone" + "@" + "example.com"));

        Assert.DoesNotContain("example.com", note);
    }

    [Fact]
    public void The_endpoint_reports_an_unknown_tier_once_and_passes_the_text_on()
    {
        using var capture = ReadChangeLog.BeginCapture();
        var endpoint = new GeminiUsageEndpoint();

        Assert.Equal("Google AI Premium", endpoint.NormalizePlan(" Google AI Premium "));
        endpoint.NormalizePlan("Google AI Premium");
        Assert.Equal("Google AI Pro", endpoint.NormalizePlan("Google AI Pro"));
        Assert.Null(endpoint.NormalizePlan(null));

        var line = Assert.Single(capture.Lines);
        Assert.Contains("Google AI Premium", line);
    }
}
