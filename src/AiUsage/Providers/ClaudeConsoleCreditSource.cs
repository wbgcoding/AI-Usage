using System.Text.Json;
using System.Text.RegularExpressions;
using AiUsage.Models;
using AiUsage.Providers.Parsing;
using AiUsage.Services;
using AiUsage.Web;

namespace AiUsage.Providers;

/// <summary>
/// Reads and remembers the API credit balance of the Claude Console behind one Claude account, apart
/// from the usage read: at most every <see cref="ReadInterval"/>, never awaited by the usage fetch,
/// and a failure never reaches the tile. The account's own claude.ai session is asked first (the same
/// login may already be a console login); when that does not deliver, a second hidden session on the
/// console's own site answers, created only then. A console that says "not signed in" is left alone
/// for <see cref="ConsoleBackoff"/> unless <see cref="ReadNowAsync"/> says the user just signed in there.
/// An account that is clearly known to have no API organization (see <see cref="NoApiOrganization"/>) is
/// not read at all, also after a restart, until <see cref="ReadNowAsync"/> or <see cref="ResumeAfterManualRefresh"/>.
/// </summary>
internal sealed class ClaudeConsoleCreditSource : IShutdownDisposable
{
    internal static readonly TimeSpan ReadInterval = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan KeepFor = TimeSpan.FromHours(2);
    internal static readonly TimeSpan ConsoleBackoff = TimeSpan.FromHours(6);

    /// <summary>A script runner on the console's own site and the thing to dispose with it.</summary>
    internal sealed record ConsoleRunner(Func<string, CancellationToken, Task<string>> Run, IAsyncDisposable Owner);

    private enum Step
    {
        Ok,
        NotSignedIn,
        /// <summary>The route was not asked at all (no session, no console route, signed out, shut down).</summary>
        NotAsked,
        NoApiOrganization,
        /// <summary>Every API organization refused the credit address with a JSON 401/403/404: nothing to read.</summary>
        CreditRefused,
        Blocked,
        Failed,
    }

    /// <summary>A route's step and whether its answer was a clear one: a JSON body from the site itself, not
    /// a challenge page. Only a clear answer counts towards <see cref="NoApiOrganization"/>.</summary>
    private readonly record struct RouteResult(Step Step, bool Clear = true);

    private enum Verdict
    {
        NotAsked,
        Negative,
        NotSignedIn,
        Unclear,
    }

    /// <summary>What each route answered during one read, plus whether this read marked the Console sign-in expired.</summary>
    private sealed class ReadVerdicts
    {
        public Verdict Site = Verdict.NotAsked;
        public Verdict Console = Verdict.NotAsked;
        public bool ExpiredMarkedNow;

        public void Set(ClaudeCreditRoute route, Verdict verdict)
        {
            if (route == ClaudeCreditRoute.Console)
                Console = verdict;
            else
                Site = verdict;
        }
    }

    /// <summary>The two requests of one read: the organisation list and the credit address of one
    /// organisation, each answering with the envelope of <see cref="ClaudeConsoleCreditScript"/>.</summary>
    private sealed record Requests(
        Func<CancellationToken, Task<string>> ListOrganizations, Func<string, CancellationToken, Task<string>> FetchCredits);

    private static Requests ViaScripts(Func<string, CancellationToken, Task<string>> run) => new(
        ct => run(ClaudeConsoleCreditScript.ListOrganizations(), ct),
        (path, ct) => run(ClaudeConsoleCreditScript.FetchCredits(path), ct));

    private static Requests ViaHeldSession(DirectWebHttp http) => new(
        ct => ClaudeConsoleCreditDirect.ListOrganizationsAsync(http, ct),
        (path, ct) => ClaudeConsoleCreditDirect.FetchCreditsAsync(http, path, ct));

    private readonly Func<string, CancellationToken, Task<string>>? _siteRun;
    private readonly Func<DirectWebHttp?>? _siteDirect;
    private readonly Func<ConsoleRunner>? _createConsoleRunner;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();

    private ClaudeApiCredit? _credit;
    private ClaudeCreditRoute _creditRoute;
    // The route that delivered last. Unlike _creditRoute it outlives the balance's age, so the next
    // read still knows where to ask first.
    private ClaudeCreditRoute _preferredRoute;
    private bool _consoleOff;
    private bool _noApiOrganization;
    private DateTimeOffset _creditReadAt;
    // The last good balance with its read time and route, kept beyond KeepFor for the status file.
    private (ClaudeApiCredit Credit, DateTimeOffset ReadAt, ClaudeCreditRoute Route)? _lastKnown;
    private bool _consoleSignInExpired;
    private DateTimeOffset? _lastAttemptAt;
    private DateTimeOffset? _consoleBlockedUntil;
    private ConsoleRunner? _console;
    private Task _running = Task.CompletedTask;
    private bool _disposed;
    private string? _lastOutcome;

    /// <param name="siteRun">Runs a script in the account's claude.ai session; null when the account
    /// has none in use.</param>
    /// <param name="createConsoleRunner">Builds the runner on the console's site, called at most once and
    /// only when the first route did not deliver; null when no console route exists.</param>
    /// <param name="hasProfile">False while the account has no browser profile at all: no sign-in exists on
    /// either site, so no hidden browser is started just to learn that.</param>
    /// <param name="loadNoApiOrganization">Whether the last run concluded that the account has no API organization.</param>
    /// <param name="saveNoApiOrganization">Hands that conclusion (or its end) to the settings.</param>
    /// <param name="siteDirect">The claude.ai session the usage read holds without a browser (see
    /// <see cref="WebUsageSource.HeldSessionHttp"/>); while it returns one, the claude.ai route asks
    /// through it and never through <paramref name="siteRun"/>, so the released browser stays closed.</param>
    internal ClaudeConsoleCreditSource(
        Func<string, CancellationToken, Task<string>>? siteRun, Func<ConsoleRunner>? createConsoleRunner, TimeProvider? time = null,
        Func<bool>? hasProfile = null, Func<StoredApiCredit?>? loadStored = null, Action<StoredApiCredit?>? saveStored = null,
        Func<DirectWebHttp?>? siteDirect = null, Func<bool>? loadNoApiOrganization = null, Action<bool>? saveNoApiOrganization = null)
    {
        _siteRun = siteRun;
        _siteDirect = siteDirect;
        _createConsoleRunner = createConsoleRunner;
        _time = time ?? TimeProvider.System;
        _hasProfile = hasProfile ?? (() => true);
        _saveStored = saveStored;
        _saveNoApiOrganization = saveNoApiOrganization;
        TakeStored(loadStored);
        try
        {
            _noApiOrganization = loadNoApiOrganization?.Invoke() == true;
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Reading the stored API organization state failed ({ex.GetType().Name}).");
        }
    }

    private readonly Action<StoredApiCredit?>? _saveStored;
    private readonly Action<bool>? _saveNoApiOrganization;

    /// <summary>True once the account was clearly found to have no API organization: no credit exists, so
    /// none is read until the user signs in to the Console, refreshes by hand or signs the account out and in again.</summary>
    internal bool NoApiOrganization
    {
        get
        {
            lock (_gate)
                return _noApiOrganization;
        }
    }

    private void PersistNoApiOrganization(bool value)
    {
        try
        {
            _saveNoApiOrganization?.Invoke(value);
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Storing the API organization state failed ({ex.GetType().Name}).");
        }
    }

    /// <summary>Takes over the balance of the last run: shown while it is younger than <see cref="KeepFor"/>,
    /// kept as <see cref="LastKnown"/> either way, and its route tells where to ask first. Anything unreadable is ignored.</summary>
    private void TakeStored(Func<StoredApiCredit?>? load)
    {
        StoredApiCredit? stored;
        try
        {
            stored = load?.Invoke();
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Reading the stored API credit failed ({ex.GetType().Name}).");
            return;
        }

        if (stored is null || stored.Route is not (ClaudeCreditRoute.ClaudeSignIn or ClaudeCreditRoute.Console)
            || !ClaudeConsoleCreditParser.IsCurrencyCode(stored.Currency) || Math.Abs(stored.Amount) > MaxStoredAmount)
            return;

        var now = _time.GetUtcNow();
        if (stored.ReadAt.ToUniversalTime() > now + TimeSpan.FromMinutes(5))
            return;

        _preferredRoute = stored.Route;
        ClaudeCreditGrant? grant = stored.Granted is { } granted && stored.Remaining is { } remaining
            ? new ClaudeCreditGrant(granted, remaining, stored.NextExpiry)
            : null;
        var credit = new ClaudeApiCredit(stored.Amount, stored.Currency!.ToUpperInvariant(), grant);
        _lastKnown = (credit, stored.ReadAt, stored.Route);
        if (now - stored.ReadAt >= KeepFor)
            return;

        _credit = credit;
        _creditRoute = stored.Route;
        _creditReadAt = stored.ReadAt;
    }

    private const decimal MaxStoredAmount = 1_000_000_000m;

    private static StoredApiCredit ToStored(ClaudeApiCredit credit, ClaudeCreditRoute route, DateTimeOffset readAt) => new()
    {
        Amount = credit.Amount,
        Currency = credit.Currency,
        Granted = credit.Grant?.Granted,
        Remaining = credit.Grant?.Remaining,
        NextExpiry = credit.Grant?.NextExpiry,
        ReadAt = readAt.ToUniversalTime(),
        Route = route,
    };

    /// <summary>Hands the new state to the settings; a failing write never reaches the read.</summary>
    private void Persist(StoredApiCredit? stored)
    {
        try
        {
            _saveStored?.Invoke(stored);
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Storing the API credit failed ({ex.GetType().Name}).");
        }
    }

    private readonly Func<bool> _hasProfile;

    /// <summary>Raised on the thread that finished a read, whenever the balance shown changed.</summary>
    internal event Action? Changed;

    /// <summary>The last good balance, kept while it is younger than <see cref="KeepFor"/>.</summary>
    internal ClaudeApiCredit? Current
    {
        get
        {
            lock (_gate)
                return _credit is not null && _time.GetUtcNow() - _creditReadAt < KeepFor ? _credit : null;
        }
    }

    /// <summary>True while the Console sign-in answered "not signed in" and no Console read has delivered since:
    /// the app still holds the profile, but the session behind it ended and only a new sign-in brings it back.</summary>
    internal bool ConsoleSignInExpired
    {
        get
        {
            lock (_gate)
                return _consoleSignInExpired;
        }
    }

    /// <summary>The last good balance with its read time, however old; null until one was read (or after the
    /// Console sign-out that delivered it). <see cref="Current"/> drops it after <see cref="KeepFor"/>, this stays.</summary>
    internal (ClaudeApiCredit Credit, DateTimeOffset ReadAt)? LastKnown
    {
        get
        {
            lock (_gate)
                return _lastKnown is { } known ? (known.Credit, known.ReadAt) : null;
        }
    }

    /// <summary>What the status file says about the balance: <see cref="LastKnown"/> with its read time,
    /// stale once older than <see cref="KeepFor"/> or while the Console sign-in is expired. Null without a reading.</summary>
    internal ApiCreditReading? StatusReading()
    {
        lock (_gate)
        {
            if (_lastKnown is not { } known)
                return null;

            return new ApiCreditReading(
                known.Credit, known.ReadAt, _consoleSignInExpired || _time.GetUtcNow() - known.ReadAt >= KeepFor, _consoleSignInExpired);
        }
    }

    /// <summary>Which sign-in delivered <see cref="Current"/>; <see cref="ClaudeCreditRoute.None"/> without one.</summary>
    internal ClaudeCreditRoute CurrentRoute
    {
        get
        {
            lock (_gate)
                return _credit is not null && _time.GetUtcNow() - _creditReadAt < KeepFor ? _creditRoute : ClaudeCreditRoute.None;
        }
    }

    /// <summary>Starts a read when one is due and none runs; returns at once with the running read's
    /// task (completed when nothing was started). Never throws.</summary>
    internal Task RefreshIfDueAsync()
    {
        TaskCompletionSource slot;
        lock (_gate)
        {
            if (_disposed || !_running.IsCompleted)
                return _running;
            // Known to have no API organization: nothing to read, no periodic retry.
            if (_noApiOrganization)
                return Task.CompletedTask;
            // A clock set back leaves the stamp in the future: that never holds a read off.
            var now = _time.GetUtcNow();
            if (_lastAttemptAt is { } last && now >= last && now - last < ReadInterval)
                return Task.CompletedTask;
            if (!_hasProfile())
                return Task.CompletedTask;

            // The slot is taken under the lock, the read starts after it: its first steps (runner
            // creation, script start, a change notice) never run while the lock is held.
            _lastAttemptAt = now;
            slot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _running = slot.Task;
        }

        _ = RunReadAsync(slot);
        return slot.Task;
    }

    private async Task RunReadAsync(TaskCompletionSource slot)
    {
        try
        {
            await ReadAsync();
        }
        finally
        {
            slot.SetResult();
        }
    }

    /// <summary>The plan changed, and with it the free credit: reads as soon as no read runs, without
    /// lifting a back-off or the pause after a Console sign-out.</summary>
    internal async Task RefreshAfterPlanChangeAsync()
    {
        Task pending;
        lock (_gate)
            pending = _running;

        // Cleared after the wait: the read that just ended stamped its own start, and a stamp cleared
        // before the wait would let the read started in between count as the due one.
        await pending;
        lock (_gate)
            _lastAttemptAt = null;
        await RefreshIfDueAsync();
    }

    /// <summary>The user just signed in on the console: forgets the back-off and the read pause and reads now.</summary>
    internal async Task ReadNowAsync()
    {
        Task pending;
        lock (_gate)
            pending = _running;

        // A read that began before the sign-in ends first: its not-signed-in answer must not set the
        // back-off again after the sign-in cleared it.
        await pending;

        var expiredCleared = ForgetConsoleHold(out var started, out var organizationStateCleared);
        if (organizationStateCleared)
            PersistNoApiOrganization(false);
        if (expiredCleared)
            Changed?.Invoke();

        // A read that started between the wait above and the clearing saw the back-off and skipped the
        // console. It ends first, then the clearing is repeated, so the sign-in is read by a read that
        // really asks the console.
        if (!started.IsCompleted)
        {
            await started;
            ForgetConsoleHold(out _, out organizationStateCleared);
            if (organizationStateCleared)
                PersistNoApiOrganization(false);
        }

        await RefreshIfDueAsync();
    }

    /// <summary>The user pressed a manual refresh: an account known to have no API organization is read
    /// again by the next fetch (once; the answer decides anew). Anything else is left as it is.</summary>
    internal void ResumeAfterManualRefresh()
    {
        lock (_gate)
        {
            if (_disposed || !_noApiOrganization)
                return;
            _noApiOrganization = false;
            _consoleBlockedUntil = null;
            _lastAttemptAt = null;
        }

        PersistNoApiOrganization(false);
    }

    /// <summary>Drops the console back-off, the sign-out mark, the read stamp and the no-API-organization
    /// conclusion; <paramref name="running"/> is the read that was running at that moment.</summary>
    private bool ForgetConsoleHold(out Task running, out bool organizationStateCleared)
    {
        lock (_gate)
        {
            organizationStateCleared = _noApiOrganization;
            _noApiOrganization = false;
            _consoleBlockedUntil = null;
            _consoleOff = false;
            _lastAttemptAt = null;
            var expiredCleared = _consoleSignInExpired;
            _consoleSignInExpired = false;
            running = _running;
            return expiredCleared;
        }
    }

    private async Task ReadAsync()
    {
        // A note about the console's answer is no reason for the usage tile to say its read changed.
        using var scope = ReadChangeLog.BeginReadScope();
        var outcome = new List<string>();
        var verdicts = new ReadVerdicts();
        var finished = false;
        try
        {
            var ct = _lifetime.Token;
            foreach (var route in RouteOrder())
            {
                RouteResult result;
                try
                {
                    result = route == ClaudeCreditRoute.Console
                        ? await ReadViaConsoleAsync(outcome, verdicts, ct)
                        : await ReadViaSiteAsync(outcome, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // A slow or challenged session on one site leaves the other route its turn.
                    outcome.Add(route + " failed (" + ex.GetType().Name + ")");
                    verdicts.Set(route, Verdict.Unclear);
                    continue;
                }

                if (result.Step is Step.Ok or Step.Blocked)
                    return;
                verdicts.Set(route, VerdictOf(result));
            }

            finished = true;
        }
        catch (Exception ex)
        {
            // A balance that cannot be read is simply not shown; the cache ages out by itself.
            outcome.Add("failed (" + ex.GetType().Name + ")");
        }
        finally
        {
            Conclude(verdicts, finished, outcome);
            LogOutcome(outcome);
        }
    }

    private static Verdict VerdictOf(RouteResult result) => result.Step switch
    {
        Step.NoApiOrganization or Step.CreditRefused => Verdict.Negative,
        Step.NotSignedIn when result.Clear => Verdict.NotSignedIn,
        Step.NotAsked => Verdict.NotAsked,
        _ => Verdict.Unclear,
    };

    /// <summary>Ends one read that delivered nothing: tells whether the account is now known to have no API
    /// organization, and raises the one change notice this read owes. The conclusion needs a clear negative
    /// answer and no unclear one: from the console (its own organization list holds no API organization, or
    /// every one refused the credit address), or from claude.ai together with a console that either was not
    /// asked or says "not signed in" without a balance ever having come through it (an expired console
    /// sign-in of an account that had one is no such answer). A timeout, a challenge page, a refused or
    /// changed answer never counts.</summary>
    private void Conclude(ReadVerdicts verdicts, bool finished, List<string> outcome)
    {
        var noOrganization = finished && !_lifetime.IsCancellationRequested && verdicts.Site != Verdict.Unclear && verdicts.Console != Verdict.Unclear;
        bool changed;
        lock (_gate)
        {
            if (noOrganization)
            {
                var consoleHistory = _preferredRoute == ClaudeCreditRoute.Console || _lastKnown is { Route: ClaudeCreditRoute.Console };
                var consoleSilent = verdicts.Console == Verdict.NotAsked || (verdicts.Console == Verdict.NotSignedIn && !consoleHistory);
                noOrganization = verdicts.Console == Verdict.Negative || (verdicts.Site == Verdict.Negative && consoleSilent);
            }

            if (!noOrganization || _disposed)
            {
                // The expired mark was set during this read and nothing took it back: say so now.
                changed = verdicts.ExpiredMarkedNow && _consoleSignInExpired;
            }
            else
            {
                // A balance that was shown is wrong now, an expired mark of an account that never had a
                // console balance was none: both go, the credit row with them.
                changed = _credit is not null || _lastKnown is not null || (_consoleSignInExpired && !verdicts.ExpiredMarkedNow);
                _noApiOrganization = true;
                _consoleSignInExpired = false;
                _credit = null;
                _creditRoute = ClaudeCreditRoute.None;
                _lastKnown = null;
                _preferredRoute = ClaudeCreditRoute.None;
            }
        }

        if (noOrganization && !_disposed)
        {
            outcome.Add("no API organization, no further reads until a console sign-in or a manual refresh");
            PersistNoApiOrganization(true);
            Persist(null);
        }

        if (changed)
            Changed?.Invoke();
    }

    /// <summary>The route that delivered last is asked first, the other one only when it did not
    /// deliver: an account whose claude.ai login is no console login would otherwise pay for a refused
    /// read on every round.</summary>
    private ClaudeCreditRoute[] RouteOrder()
    {
        lock (_gate)
        {
            return _preferredRoute == ClaudeCreditRoute.Console
                ? [ClaudeCreditRoute.Console, ClaudeCreditRoute.ClaudeSignIn]
                : [ClaudeCreditRoute.ClaudeSignIn, ClaudeCreditRoute.Console];
        }
    }

    private async Task<RouteResult> ReadViaSiteAsync(List<string> outcome, CancellationToken ct)
    {
        // The usage read released its browser and holds the cookies: the credit is asked the same way.
        if (_siteDirect?.Invoke() is { } http)
        {
            var direct = await TryReadAsync(ViaHeldSession(http), ClaudeCreditRoute.ClaudeSignIn, ct);
            outcome.Add("claude.ai direct " + Word(direct.Step) + direct.Stage);
            return new RouteResult(direct.Step, direct.Clear);
        }

        if (_siteRun is null)
            return new RouteResult(Step.NotAsked);

        var read = await TryReadAsync(ViaScripts(_siteRun), ClaudeCreditRoute.ClaudeSignIn, ct);
        outcome.Add("claude.ai " + Word(read.Step) + read.Stage);
        return new RouteResult(read.Step, read.Clear);
    }

    private async Task<RouteResult> ReadViaConsoleAsync(List<string> outcome, ReadVerdicts verdicts, CancellationToken ct)
    {
        if (_createConsoleRunner is null)
            return new RouteResult(Step.NotAsked);
        if (ConsoleIsOff())
        {
            outcome.Add("console signed out");
            return new RouteResult(Step.NotAsked);
        }
        if (ConsoleIsPaused())
        {
            outcome.Add("console paused after not_signed_in");
            return new RouteResult(Step.NotSignedIn);
        }

        ConsoleRunner console;
        lock (_gate)
        {
            if (_disposed || _consoleOff)
                return new RouteResult(Step.NotAsked);
            console = _console ??= _createConsoleRunner();
        }

        var read = await TryReadAsync(ViaScripts(console.Run), ClaudeCreditRoute.Console, ct);
        outcome.Add("console " + Word(read.Step) + read.Stage);
        if (read.Step == Step.NotSignedIn)
        {
            lock (_gate)
            {
                _consoleBlockedUntil = _time.GetUtcNow() + ConsoleBackoff;
                // A profile exists, so a sign-in did: its session ended. Not after a sign-out or a shutdown.
                // The change notice waits for the end of the read (see Conclude): this account may turn out
                // to have no API organization, and then there is no sign-in to call expired.
                if (!_disposed && !_consoleOff && _hasProfile() && !_consoleSignInExpired)
                    verdicts.ExpiredMarkedNow = _consoleSignInExpired = true;
            }
        }

        return new RouteResult(read.Step, read.Clear);
    }

    private static string Word(Step step) => step switch
    {
        Step.Ok => "ok",
        Step.NotSignedIn or Step.NotAsked => "not_signed_in",
        Step.NoApiOrganization => "no_api_organization",
        Step.Blocked => "blocked",
        _ => "failed",
    };

    /// <summary>One line per change of what each route answered, so a balance that never shows can be
    /// traced to its route; status words only, never a value or an id.</summary>
    private void LogOutcome(List<string> outcome)
    {
        if (outcome.Count == 0)
            return;
        var line = string.Join(", ", outcome);
        lock (_gate)
        {
            if (line == _lastOutcome)
                return;
            _lastOutcome = line;
        }
        LogService.Shared.LogInfo("Claude API credit read: " + line + ".");
    }

    private bool ConsoleIsOff()
    {
        lock (_gate)
            return _consoleOff;
    }

    private bool ConsoleIsPaused()
    {
        lock (_gate)
        {
            // A pause that lies further ahead than the pause is long was stamped by a clock that has
            // been set back since: it is over.
            var now = _time.GetUtcNow();
            return _consoleBlockedUntil is { } until && now < until && until <= now + ConsoleBackoff;
        }
    }

    /// <summary>One route's answer, and for a failure which of its two requests it came from (" at
    /// organizations" or " at credits"), for the log line.</summary>
    private async Task<(Step Step, string Stage, bool Clear)> TryReadAsync(
        Requests requests, ClaudeCreditRoute route, CancellationToken ct)
    {
        const string AtOrganizations = " at organizations";
        const string AtCredits = " at credits";
        const int MaxOrganizations = 5;
        var organizations = ReadEnvelope(await requests.ListOrganizations(ct));
        if (organizations.Step != Step.Ok)
            return (organizations.Step, AtOrganizations + CodeSuffix(organizations.Code), organizations.Clear);

        var pick = ClaudeConsoleCreditParser.PickOrganization(organizations.Body, organizations.LastActiveOrg);
        if (pick.Outcome == ClaudeConsoleOrgOutcome.NoApiOrganization)
            return (Step.NoApiOrganization, "", true);
        if (pick.Outcome != ClaudeConsoleOrgOutcome.Found || pick.OrganizationId is not { } organizationId)
        {
            Report(ClaudeConsoleCreditParser.ChangeNotes(organizations.Body, null));
            return (Step.Failed, AtOrganizations, false);
        }

        // Every API organisation in turn, the one the console has open first: a person can belong to
        // several, and one without prepaid billing refuses the credit address.
        var ids = pick.OrganizationIds is { Count: > 0 } list ? list : [organizationId];
        (Step Step, string Stage, bool Clear) last = (Step.Failed, AtCredits, false);
        // Every organization refused the credit address with a JSON "no" (a challenge page or a server error
        // is no such answer): the account has no balance to read.
        var allRefused = true;
        foreach (var id in ids.Take(MaxOrganizations))
        {
            var credits = ReadEnvelope(await requests.FetchCredits(ClaudeConsoleCreditScript.CreditPath(id), ct));
            if (credits.Step != Step.Ok)
            {
                allRefused &= credits.Step == Step.Failed && credits.Clear && credits.Code is "401" or "403" or "404";
                last = (credits.Step, AtCredits + CodeSuffix(credits.Code), credits.Clear);
                if (credits.Step is Step.Blocked or Step.NotSignedIn)
                    return last;
                continue;
            }

            var reading = ClaudeConsoleCreditParser.Parse(credits.Body, _time.GetUtcNow());
            // Also on success: the balance can read fine while the free credit grants changed shape.
            Report(ClaudeConsoleCreditParser.ChangeNotes(null, credits.Body));
            if (reading.Outcome != ClaudeConsoleCreditOutcome.Ok || reading.Credit is not { } credit)
            {
                allRefused = false;
                last = (Step.Failed, AtCredits, false);
                continue;
            }

            Store(credit, route);
            return (Step.Ok, "", true);
        }

        return allRefused && ids.Count > 0 ? (Step.CreditRefused, last.Stage, true) : last;
    }

    /// <summary>" (404)" for a failure that names its HTTP code or reason, else nothing.</summary>
    internal static string CodeSuffix(string? code) => string.IsNullOrEmpty(code) ? "" : $" ({code})";

    private void Store(ClaudeApiCredit credit, ClaudeCreditRoute route)
    {
        bool changed;
        StoredApiCredit stored;
        lock (_gate)
        {
            // A read that was already under way when the console was signed out must not bring its balance back.
            // Nor one that ends after the source was closed (the account signed out meanwhile).
            if (_disposed || (route == ClaudeCreditRoute.Console && _consoleOff))
                return;

            // Also when the balance was unchanged but had aged out of Current: it is shown again, and the
            // status file's read time moves on.
            changed = _credit != credit || _creditRoute != route || _time.GetUtcNow() - _creditReadAt >= KeepFor;
            if (route == ClaudeCreditRoute.Console && _consoleSignInExpired)
            {
                _consoleSignInExpired = false;
                changed = true;
            }

            _credit = credit;
            _creditRoute = route;
            _preferredRoute = route;
            _creditReadAt = _time.GetUtcNow();
            _lastKnown = (credit, _creditReadAt, route);
            stored = ToStored(credit, route, _creditReadAt);
        }

        // Once per good read: the read time is what keeps the stored balance honest after a restart.
        Persist(stored);
        if (changed)
            Changed?.Invoke();
    }

    private static void Report(IReadOnlyList<string> notes)
    {
        foreach (var note in notes)
            ReadChangeLog.Report("Claude", note);
    }

    private static readonly Regex EnvelopeCodePattern = new(@"\A[a-z0-9_]{1,16}\z", RegexOptions.Compiled);

    /// <summary>The script's answer: its step, the body for "ok", the console's open organisation, and
    /// for a failure the HTTP code or reason word the script names (only short plain words pass).</summary>
    private static (Step Step, string? Body, string? LastActiveOrg, string? Code, bool Clear) ReadEnvelope(string? envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson))
            return (Step.Failed, null, null, null, false);

        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                return (Step.Failed, null, null, null, false);

            var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String
                && EnvelopeCodePattern.IsMatch(codeEl.GetString()!) ? codeEl.GetString() : null;
            // "clear": the site itself answered with a JSON body (a refusal by name), not a challenge page.
            // A "not signed in" without any code comes from the app (no sign-in profile exists) and is clear too.
            var clearFlag = root.TryGetProperty("clear", out var clearEl) && clearEl.ValueKind == JsonValueKind.True;
            switch (status.GetString())
            {
                case "not_signed_in":
                    return (Step.NotSignedIn, null, null, code, clearFlag || code is null);
                case "blocked":
                    return (Step.Blocked, null, null, code, false);
                case "ok":
                    var body = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String ? bodyEl.GetString() : null;
                    var active = root.TryGetProperty("lastActiveOrg", out var activeEl) && activeEl.ValueKind == JsonValueKind.String
                        && ClaudeConsoleCreditParser.IsOrganizationId(activeEl.GetString()) ? activeEl.GetString() : null;
                    return body is null ? (Step.Failed, null, null, null, false) : (Step.Ok, body, active, null, true);
                default:
                    return (Step.Failed, null, null, code, clearFlag);
            }
        }
        catch (JsonException)
        {
            return (Step.Failed, null, null, null, false);
        }
    }

    /// <summary>The user signed out of the console: closes its session, forgets the balance and reads nothing
    /// through the console until <see cref="ReadNowAsync"/> says a new sign-in happened. The claude.ai route
    /// is left alone. A read under way ends first, so its answer cannot bring the balance back.</summary>
    internal async Task DisconnectConsoleAsync()
    {
        ConsoleRunner? console;
        Task pending;
        lock (_gate)
        {
            if (_disposed)
                return;
            _consoleOff = true;
            console = _console;
            _console = null;
            pending = _running;
        }

        if (console is not null)
        {
            try
            {
                await console.Owner.DisposeAsync();
            }
            catch (Exception ex)
            {
                LogService.Shared.LogError($"Disposing the console hidden browser failed ({ex.GetType().Name}).");
            }
        }

        await pending;
        bool changed;
        bool storedGoes;
        lock (_gate)
        {
            var creditGoes = _credit is not null && _creditRoute == ClaudeCreditRoute.Console;
            // A stored balance older than KeepFor is only in _lastKnown, but status readings still show it.
            var lastKnownGoes = _lastKnown is { Route: ClaudeCreditRoute.Console };
            changed = creditGoes || lastKnownGoes || _consoleSignInExpired;
            storedGoes = creditGoes || _preferredRoute == ClaudeCreditRoute.Console;
            _consoleSignInExpired = false;
            if (lastKnownGoes)
                _lastKnown = null;
            if (creditGoes)
            {
                _credit = null;
                _creditRoute = ClaudeCreditRoute.None;
            }

            if (_preferredRoute == ClaudeCreditRoute.Console)
                _preferredRoute = ClaudeCreditRoute.None;
        }

        if (storedGoes)
            Persist(null);
        if (changed)
            Changed?.Invoke();
    }

    public ValueTask DisposeAsync() => DisposeCoreAsync(forShutdown: false);

    /// <summary>App shutdown (UI thread blocked): the console's session is closed without waiting for a
    /// browser start that is still in flight, which could only finish on that thread.</summary>
    public ValueTask DisposeForShutdownAsync() => DisposeCoreAsync(forShutdown: true);

    private async ValueTask DisposeCoreAsync(bool forShutdown)
    {
        ConsoleRunner? console;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            console = _console;
            _console = null;
        }

        _lifetime.Cancel();
        if (console is null)
            return;

        try
        {
            if (forShutdown && console.Owner is IShutdownDisposable shutdownAware)
                await shutdownAware.DisposeForShutdownAsync();
            else
                await console.Owner.DisposeAsync();
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Disposing the console hidden browser failed ({ex.GetType().Name}).");
        }
    }
}
