using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Storage;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// An account whose Claude Console clearly has no API organization has no credit to read: after one clear
/// answer its credit is not read again (no periodic retry, not after a restart) until the user signs in to
/// the Console, refreshes by hand or signs the account out and in again. A timeout, a challenge page or any
/// other unclear answer never counts as that conclusion.
/// </summary>
[Trait("Layer", "Logic")]
public class ClaudeConsoleCreditNoOrganizationTests
{
    private const string OrgId = "2f1c8a90-4b3e-4c1a-9d77-0b6a5e3f21cc";

    private const string OrgsOk =
        "{\"status\":\"ok\",\"body\":\"[{\\\"uuid\\\":\\\"" + OrgId + "\\\",\\\"capabilities\\\":[\\\"api\\\"]}]\",\"lastActiveOrg\":null}";

    // A personal organization only: signed in, but no API organization.
    private const string ChatOnlyOrgs =
        "{\"status\":\"ok\",\"body\":\"[{\\\"uuid\\\":\\\"" + OrgId + "\\\",\\\"capabilities\\\":[\\\"chat\\\"]}]\",\"lastActiveOrg\":null}";

    private const string NoOrgsAtAll = "{\"status\":\"ok\",\"body\":\"[]\"}";
    private static string CreditsOk(int cents) => "{\"status\":\"ok\",\"body\":\"{\\\"amount\\\":" + cents + "}\"}";

    // The site said no in JSON: a real refusal.
    private const string CreditsRefused403 = "{\"status\":\"failed\",\"code\":\"403\",\"clear\":true}";
    private const string ConsoleNotSignedIn403 = "{\"status\":\"not_signed_in\",\"code\":\"403\",\"clear\":true}";

    // The site answered with a page that is no JSON (a challenge): no clear answer.
    private const string CreditsChallenge403 = "{\"status\":\"failed\",\"code\":\"403\"}";
    private const string ConsoleChallenge403 = "{\"status\":\"not_signed_in\",\"code\":\"403\"}";

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan span) => _now += span;
    }

    private sealed class FakeRunner
    {
        public string Organizations = OrgsOk;
        public string Credits = CreditsOk(1840);
        public int Calls;

        public Task<string> Run(string script, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(script.Contains("'/api/organizations'", StringComparison.Ordinal) ? Organizations : Credits);
        }

        public ClaudeConsoleCreditSource.ConsoleRunner AsConsole() => new(Run, new NoOwner());

        private sealed class NoOwner : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>The state the settings would hold, and a source wired to it.</summary>
    private sealed class Rig
    {
        public readonly ManualTime Time = new();
        public readonly FakeRunner Site = new();
        public readonly FakeRunner Console = new();
        public bool Stored;
        public int StoredWrites;
        public int StoredCreditWrites;
        public ClaudeConsoleCreditSource Source;
        public int Changes;

        public Rig(bool stored = false, bool withConsole = true, Func<StoredApiCredit?>? loadCredit = null)
        {
            Stored = stored;
            Source = new ClaudeConsoleCreditSource(
                Site.Run, withConsole ? Console.AsConsole : null, Time, hasProfile: () => true, loadStored: loadCredit,
                saveStored: _ => StoredCreditWrites++,
                loadNoApiOrganization: () => Stored,
                saveNoApiOrganization: value => { Stored = value; StoredWrites++; });
            Source.Changed += () => Changes++;
        }

        public int TotalCalls => Site.Calls + Console.Calls;

        public async Task ReadsOverHoursAsync(int hours)
        {
            for (var minutes = 0; minutes < hours * 60; minutes += 31)
            {
                Time.Advance(TimeSpan.FromMinutes(31));
                await Source.RefreshIfDueAsync();
            }
        }
    }

    [Fact]
    public async Task A_console_that_is_not_signed_in_and_a_refused_credit_address_end_the_reads_for_good()
    {
        // The log sample: "console not_signed_in at organizations (403), claude.ai failed at credits (403)".
        var rig = new Rig();
        rig.Site.Credits = CreditsRefused403;
        rig.Console.Organizations = ConsoleNotSignedIn403;

        await rig.Source.RefreshIfDueAsync();

        Assert.True(rig.Source.NoApiOrganization);
        Assert.True(rig.Stored);
        Assert.Null(rig.Source.Current);
        Assert.False(rig.Source.ConsoleSignInExpired);
        var calls = rig.TotalCalls;

        await rig.ReadsOverHoursAsync(48);

        Assert.Equal(calls, rig.TotalCalls);
    }

    [Fact]
    public async Task The_conclusion_survives_a_restart_without_a_single_probe()
    {
        var rig = new Rig(stored: true);

        await rig.Source.RefreshIfDueAsync();
        await rig.ReadsOverHoursAsync(24);

        Assert.True(rig.Source.NoApiOrganization);
        Assert.Equal(0, rig.TotalCalls);
    }

    [Fact]
    public async Task An_organization_list_without_an_api_organization_from_the_console_is_enough()
    {
        var rig = new Rig();
        rig.Site.Organizations = "{\"status\":\"not_signed_in\"}";
        rig.Console.Organizations = ChatOnlyOrgs;

        await rig.Source.RefreshIfDueAsync();

        Assert.True(rig.Source.NoApiOrganization);
    }

    [Fact]
    public async Task Claude_alone_saying_there_is_no_api_organization_counts_when_no_console_route_exists()
    {
        var rig = new Rig(withConsole: false);
        rig.Site.Organizations = NoOrgsAtAll;

        await rig.Source.RefreshIfDueAsync();

        Assert.True(rig.Source.NoApiOrganization);
    }

    [Fact]
    public async Task Claude_alone_does_not_count_while_the_console_session_is_unreadable()
    {
        var rig = new Rig();
        rig.Site.Organizations = NoOrgsAtAll;
        rig.Console.Organizations = "{\"status\":\"failed\",\"code\":\"500\",\"clear\":true}";

        await rig.Source.RefreshIfDueAsync();

        Assert.False(rig.Source.NoApiOrganization);
    }

    [Fact]
    public async Task A_conclusion_hides_a_balance_that_was_shown_before()
    {
        var rig = new Rig();
        await rig.Source.RefreshIfDueAsync();
        Assert.Equal(18.40m, rig.Source.Current!.Amount);
        var changes = rig.Changes;

        rig.Site.Organizations = ChatOnlyOrgs;
        rig.Console.Organizations = ChatOnlyOrgs;
        rig.Time.Advance(TimeSpan.FromMinutes(31));
        await rig.Source.RefreshIfDueAsync();

        Assert.True(rig.Source.NoApiOrganization);
        Assert.Null(rig.Source.Current);
        Assert.Null(rig.Source.LastKnown);
        Assert.True(rig.Changes > changes);
        Assert.True(rig.StoredCreditWrites >= 2);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("server_error")]
    [InlineData("challenge_credits")]
    [InlineData("challenge_console")]
    [InlineData("network")]
    [InlineData("blocked")]
    [InlineData("unreadable_list")]
    [InlineData("throws")]
    public async Task An_unclear_answer_is_no_conclusion_and_the_reads_go_on(string failure)
    {
        var rig = new Rig();
        var source = rig.Source;
        rig.Site.Credits = CreditsRefused403;
        rig.Console.Organizations = ConsoleNotSignedIn403;
        switch (failure)
        {
            case "timeout":
                source = Rebuild(rig, (_, _) => throw new TimeoutException());
                break;
            case "server_error":
                rig.Site.Credits = "{\"status\":\"failed\",\"code\":\"500\",\"clear\":true}";
                break;
            case "challenge_credits":
                rig.Site.Credits = CreditsChallenge403;
                break;
            case "challenge_console":
                rig.Console.Organizations = ConsoleChallenge403;
                break;
            case "network":
                rig.Site.Credits = "{\"status\":\"failed\",\"code\":\"network\"}";
                break;
            case "blocked":
                rig.Site.Credits = "{\"status\":\"blocked\",\"code\":\"429\"}";
                break;
            case "unreadable_list":
                rig.Site.Organizations = "{\"status\":\"ok\",\"body\":\"{\\\"unexpected\\\":1}\"}";
                break;
            case "throws":
                source = Rebuild(rig, (_, _) => throw new InvalidOperationException("boom"));
                break;
        }

        await source.RefreshIfDueAsync();

        Assert.False(source.NoApiOrganization);
        Assert.False(rig.Stored);
    }

    private static ClaudeConsoleCreditSource Rebuild(Rig rig, Func<string, CancellationToken, Task<string>> site) =>
        new(site, rig.Console.AsConsole, rig.Time, hasProfile: () => true,
            saveNoApiOrganization: value => rig.Stored = value);

    [Fact]
    public async Task An_unclear_first_read_does_not_stop_the_next_one()
    {
        var rig = new Rig();
        rig.Site.Credits = CreditsChallenge403;
        rig.Console.Organizations = ConsoleNotSignedIn403;
        await rig.Source.RefreshIfDueAsync();
        Assert.False(rig.Source.NoApiOrganization);

        rig.Site.Credits = CreditsRefused403;
        rig.Time.Advance(TimeSpan.FromMinutes(31));
        await rig.Source.RefreshIfDueAsync();

        Assert.True(rig.Source.NoApiOrganization);
    }

    [Fact]
    public async Task An_expired_console_sign_in_of_an_account_that_had_a_console_balance_is_no_conclusion()
    {
        var rig = new Rig();
        rig.Site.Credits = CreditsRefused403;
        // The console delivers once: it is the account's own console from now on.
        await rig.Source.RefreshIfDueAsync();
        Assert.Equal(ClaudeCreditRoute.Console, rig.Source.CurrentRoute);

        rig.Console.Organizations = ConsoleNotSignedIn403;
        rig.Time.Advance(TimeSpan.FromHours(3));
        await rig.Source.RefreshIfDueAsync();

        Assert.False(rig.Source.NoApiOrganization);
        Assert.True(rig.Source.ConsoleSignInExpired);
    }

    [Fact]
    public async Task A_console_that_never_delivered_is_not_called_expired_once_the_account_has_no_api_organization()
    {
        var rig = new Rig();
        rig.Site.Credits = CreditsRefused403;
        rig.Console.Organizations = ConsoleNotSignedIn403;

        await rig.Source.RefreshIfDueAsync();

        Assert.False(rig.Source.ConsoleSignInExpired);
        Assert.Equal(0, rig.Changes);
    }

    [Fact]
    public async Task A_console_sign_in_resumes_the_reads_and_clears_the_stored_conclusion()
    {
        var rig = new Rig();
        rig.Site.Credits = CreditsRefused403;
        rig.Console.Organizations = ConsoleNotSignedIn403;
        await rig.Source.RefreshIfDueAsync();
        Assert.True(rig.Source.NoApiOrganization);

        // The user signed in to the Console and has an API organization there.
        rig.Console.Organizations = OrgsOk;
        rig.Console.Credits = CreditsOk(500);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Source.ReadNowAsync();

        Assert.False(rig.Source.NoApiOrganization);
        Assert.False(rig.Stored);
        Assert.Equal(5.00m, rig.Source.Current!.Amount);
        Assert.Equal(ClaudeCreditRoute.Console, rig.Source.CurrentRoute);
    }

    [Fact]
    public async Task A_console_sign_in_without_an_api_organization_ends_in_the_conclusion_again()
    {
        var rig = new Rig();
        rig.Site.Credits = CreditsRefused403;
        rig.Console.Organizations = ConsoleNotSignedIn403;
        await rig.Source.RefreshIfDueAsync();

        rig.Console.Organizations = ChatOnlyOrgs;
        await rig.Source.ReadNowAsync();

        Assert.True(rig.Source.NoApiOrganization);
        Assert.True(rig.Stored);
        var calls = rig.TotalCalls;
        await rig.ReadsOverHoursAsync(12);
        Assert.Equal(calls, rig.TotalCalls);
    }

    [Fact]
    public async Task A_manual_refresh_asks_once_more_and_the_answer_decides_anew()
    {
        var rig = new Rig();
        rig.Site.Credits = CreditsRefused403;
        rig.Console.Organizations = ConsoleNotSignedIn403;
        await rig.Source.RefreshIfDueAsync();
        Assert.True(rig.Source.NoApiOrganization);
        var calls = rig.TotalCalls;

        // Pressed within the half hour of the last probe: it still reads, because the refresh asks for it.
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        rig.Source.ResumeAfterManualRefresh();
        Assert.False(rig.Source.NoApiOrganization);
        Assert.False(rig.Stored);
        await rig.Source.RefreshIfDueAsync();

        Assert.True(rig.TotalCalls > calls);
        Assert.True(rig.Source.NoApiOrganization);
        Assert.True(rig.Stored);

        // The account got an API organization since: the manual refresh finds the balance.
        rig.Site.Credits = CreditsOk(700);
        rig.Source.ResumeAfterManualRefresh();
        await rig.Source.RefreshIfDueAsync();

        Assert.False(rig.Source.NoApiOrganization);
        Assert.Equal(7.00m, rig.Source.Current!.Amount);
    }

    [Fact]
    public async Task A_manual_refresh_changes_nothing_for_an_account_that_is_not_given_up()
    {
        var rig = new Rig();
        await rig.Source.RefreshIfDueAsync();
        var calls = rig.TotalCalls;

        rig.Source.ResumeAfterManualRefresh();
        await rig.Source.RefreshIfDueAsync();

        Assert.Equal(calls, rig.TotalCalls);
        Assert.Equal(0, rig.StoredWrites);
    }

    [Fact]
    public async Task The_conclusion_is_written_once_per_change_not_per_read()
    {
        var rig = new Rig();
        rig.Site.Credits = CreditsRefused403;
        rig.Console.Organizations = ConsoleNotSignedIn403;

        await rig.Source.RefreshIfDueAsync();
        await rig.ReadsOverHoursAsync(10);

        Assert.Equal(1, rig.StoredWrites);
    }

    [Fact]
    public async Task A_changed_organization_list_is_no_conclusion_and_stays_a_change_note()
    {
        // Entries without uuid and capabilities are a changed answer, not an account without the API.
        var rig = new Rig();
        rig.Site.Organizations = "{\"status\":\"ok\",\"body\":\"[{\\\"id\\\":\\\"x\\\",\\\"name\\\":\\\"y\\\"}]\"}";
        rig.Console.Organizations = rig.Site.Organizations;

        await rig.Source.RefreshIfDueAsync();

        Assert.False(rig.Source.NoApiOrganization);
    }

    [Fact]
    public void The_conclusion_survives_the_settings_file_and_is_left_out_while_false()
    {
        var settings = new AppSettings();
        settings.Providers["claude"] = new ProviderSettings { NoApiOrganization = true };

        var json = System.Text.Json.JsonSerializer.Serialize(settings, SettingsStore.JsonOptions);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions)!;

        Assert.True(back.Providers["claude"].NoApiOrganization);

        settings.Providers["claude"].NoApiOrganization = false;
        Assert.DoesNotContain("noApiOrganization", System.Text.Json.JsonSerializer.Serialize(settings, SettingsStore.JsonOptions), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_scripts_mark_a_refusal_with_a_json_body_as_clear()
    {
        Assert.Contains("clear:", ClaudeConsoleCreditScript.ListOrganizations());
        Assert.Contains("clear:", ClaudeConsoleCreditScript.FetchCredits(ClaudeConsoleCreditScript.CreditPath(OrgId)));
    }
}
