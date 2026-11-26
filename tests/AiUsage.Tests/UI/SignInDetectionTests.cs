using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Providers.LocalLogin;
using AiUsage.Services;
using AiUsage.Views;
using AiUsage.Web;

namespace AiUsage.Tests;

[Trait("Layer", "UI")]
public class SignInDetectionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-29T10:00:00Z");

    [Theory]
    [InlineData("""{"status":"not_signed_in"}""", "NotSignedIn")]
    [InlineData("""{"status":"ok","results":[]}""", "SignedIn")]
    [InlineData("""{"status":"blocked"}""", "Unknown")]
    [InlineData("""{"status":"failed"}""", "Unknown")]
    [InlineData("""{"offOrigin":"https://accounts.google.com/"}""", "Unknown")]
    [InlineData("""[]""", "Unknown")]
    [InlineData("not json", "Unknown")]
    [InlineData("", "Unknown")]
    [InlineData(null, "Unknown")]
    public void The_session_check_counts_only_a_clear_answer(string? envelope, string expected) =>
        Assert.Equal(Enum.Parse<SignInSessionState>(expected), SignInSessionCheck.Read(envelope));

    [Theory]
    // A login page that bounced straight back on a session the site rejects: start over once without it.
    [InlineData("NotSignedIn", true, false, "RetryWithoutSession")]
    [InlineData("NotSignedIn", true, true, "StayOpen")]
    // Mid-flow on a page that only looks finished: the window stays open.
    [InlineData("NotSignedIn", false, false, "StayOpen")]
    [InlineData("SignedIn", true, false, "Finish")]
    [InlineData("SignedIn", false, false, "Finish")]
    // No clear answer keeps the address-based verdict.
    [InlineData("Unknown", false, false, "Finish")]
    [InlineData("Unknown", true, false, "Finish")]
    public void A_landing_finishes_only_when_the_site_does_not_reject_the_session(
        string state, bool quickBounce, bool alreadyCleared, string expected) =>
        Assert.Equal(
            Enum.Parse<SignInLandingStep>(expected),
            SignInWindow.NextStep(Enum.Parse<SignInSessionState>(state), quickBounce, alreadyCleared));

    [Fact]
    public void A_real_sign_in_gets_more_time_to_settle_than_a_quick_bounce()
    {
        Assert.True(SignInWindow.SessionCheckAttempts(quickBounce: true) >= 2);
        Assert.True(SignInWindow.SessionCheckAttempts(quickBounce: false) * SignInWindow.SessionCheckPause >= TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("https://platform.claude.com/login", 5, true)]
    [InlineData("https://platform.claude.com/login?returnTo=%2Fsettings", 30, true)]
    [InlineData("https://platform.claude.com/login", 1, false)]
    [InlineData("https://platform.claude.com/settings/billing", 30, false)]
    [InlineData("https://accounts.google.com/signin", 30, false)]
    public void The_login_page_is_asked_now_and_then_only_while_it_stands(string page, int secondsOpen, bool expected)
    {
        Assert.Equal(expected, SignInWindow.ShouldPollLoginPage(new Uri(page), "platform.claude.com", TimeSpan.FromSeconds(secondsOpen)));
    }

    [Theory]
    [InlineData("https://platform.claude.com/dashboard", true)]
    [InlineData("https://platform.claude.com/settings/billing", true)]
    [InlineData("https://platform.claude.com/login", false)]
    [InlineData("https://platform.claude.com/auth/google/callback", false)]
    [InlineData("https://accounts.google.com/v3/signin/identifier", false)]
    [InlineData("https://claude.ai/new", false)]
    public void A_popup_that_lands_on_the_provider_app_ends_the_sign_in(string landing, bool expected)
    {
        Assert.Equal(expected, SignInWindow.PopupFinishedOnProvider(new Uri(landing), "platform.claude.com"));
    }

    [Fact]
    public void The_console_sign_in_checks_its_session()
    {
        Assert.NotNull(ProviderRegistry.SessionCheckScriptFor("claude~console"));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("claude#2")]
    [InlineData("codex")]
    [InlineData("cursor")]
    public void Providers_with_a_clear_signed_out_answer_check_the_session(string accountKey)
    {
        var script = ProviderRegistry.SessionCheckScriptFor(accountKey);

        Assert.False(string.IsNullOrWhiteSpace(script));
        Assert.Contains("not_signed_in", script);
    }

    [Fact]
    public void Gemini_signs_in_without_a_session_check() =>
        Assert.Null(ProviderRegistry.SessionCheckScriptFor("gemini"));

}
