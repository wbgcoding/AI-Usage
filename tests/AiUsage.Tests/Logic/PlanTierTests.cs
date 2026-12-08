using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class PlanTierTests
{
    [Theory]
    [InlineData("max", "Max")]
    [InlineData("MAX", "Max")]
    [InlineData("max_5x", "Max")]
    [InlineData("max_20x", "Ultra")]
    [InlineData("max default_claude_max_5x", "Max")]
    [InlineData("max default_claude_max_20x", "Ultra")]
    [InlineData("default_claude_max_5x", "Max")]
    [InlineData("claude_max5x", "Max")]
    [InlineData("claude_max20x", "Ultra")]
    [InlineData("pro", "Pro")]
    [InlineData("claude_pro chat", "Pro")]
    [InlineData("plus", "Plus")]
    [InlineData("Plus", "Plus")]
    [InlineData("team", "Team")]
    [InlineData("free", "Free")]
    [InlineData("business", "Business")]
    [InlineData("enterprise", "Enterprise")]
    [InlineData("individual", "Pro")]
    [InlineData("individual_pro", "Pro")]
    [InlineData("pro_plus", "Pro+")]
    [InlineData("Google AI Pro", "Pro")]
    [InlineData("Google AI Ultra", "Ultra")]
    public void A_known_tier_maps_to_its_product_name(string raw, string expected) =>
        Assert.Equal(expected, PlanTier.Normalize(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("default_claude_ai")]
    [InlineData("mystery-tier")]
    [InlineData("unknown")]
    public void An_unknown_tier_shows_nothing(string? raw) =>
        Assert.Null(PlanTier.Normalize(raw));

    [Theory]
    [InlineData("Google AI Premium", "Premium")]
    [InlineData("google  ai  advanced plan", "Advanced Plan")]
    public void A_new_Google_AI_step_stays_visible_as_its_own_name(string raw, string expected) =>
        Assert.Equal(expected, PlanTier.Normalize(raw));

    [Theory]
    [InlineData("Google AI")]
    [InlineData("Google")]
    [InlineData("AI Premium")]
    public void Only_the_full_Google_AI_wording_is_kept_raw(string raw) =>
        Assert.Null(PlanTier.Normalize(raw));
}
