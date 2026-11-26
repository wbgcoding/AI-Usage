using AiUsage.Models;
using AiUsage.Providers.LocalLogin;
using AiUsage.Providers.Parsing;
using AiUsage.Services;
using AiUsage.Web;

namespace AiUsage.Providers;

/// <summary>
/// One Gemini account. The live numbers come from the app's own browser session for gemini.google.com
/// and from nothing else: no other tool's sign-in is read and no token is ever used. Without a web
/// profile the tile asks the user to sign in. The primary account also notes, from the local
/// conversation files, whether the agent is waiting for the user. A further account is a web
/// session only. Never throws.
/// </summary>
public sealed class GeminiProvider : IUsageProvider
{
    private const string PrimaryId = "gemini";

    private readonly Func<DateTimeOffset> _now;
    private readonly WebUsageSource? _webSource;
    private readonly ThrottledWebReader? _webReader;
    private readonly AppSettings? _settings;
    private readonly string _accountKey;
    private readonly Func<string?> _readAccountLabel;
    private readonly Func<TimeSpan> _attentionMaxAge;
    private readonly IReadOnlyList<string> _conversationRoots;

    public GeminiProvider() : this(now: null, conversationRoots: AntigravityTurnReader.DefaultRoots())
    {
    }

    /// <summary>Real construction: <paramref name="webSource"/> reads the account's own usage endpoint,
    /// <paramref name="settings"/>/<paramref name="saveSettings"/> carry the discovered path across
    /// ticks (see <see cref="AppSettings.WebUsagePaths"/>). <paramref name="attentionMaxAge"/> is a
    /// delegate so a change to <see cref="AppSettings.AttentionMaxAgeMinutes"/> applies on the very next
    /// read; it defaults to <see cref="AttentionDetector.DefaultMaxAge"/>. Only the primary account
    /// ("gemini") has local conversation files: they never belong to a further, web-only account.</summary>
    public GeminiProvider(
        string accountKey, AppSettings settings, Action<AppSettings> saveSettings, WebUsageSource webSource,
        Func<TimeSpan>? attentionMaxAge = null)
        : this(now: null, webSource, settings, saveSettings, accountKey, attentionMaxAge: attentionMaxAge,
            conversationRoots: accountKey == PrimaryId ? AntigravityTurnReader.DefaultRoots() : [])
    {
    }

    /// <summary>Test seam: a fixed clock instead of the real one. <paramref name="conversationRoots"/>
    /// are the folders searched for the newest conversation: none by default, so a test never reads the
    /// tool's real folders.</summary>
    internal GeminiProvider(
        Func<DateTimeOffset>? now,
        WebUsageSource? webSource = null,
        AppSettings? settings = null,
        Action<AppSettings>? saveSettings = null,
        string? accountKey = null,
        Func<string?>? readAccountLabel = null,
        Func<TimeSpan>? attentionMaxAge = null,
        IReadOnlyList<string>? conversationRoots = null)
    {
        _now = now ?? (() => DateTimeOffset.Now);
        _webSource = webSource;
        _settings = settings;
        _accountKey = accountKey ?? PrimaryId;
        _attentionMaxAge = attentionMaxAge ?? (() => AttentionDetector.DefaultMaxAge);
        _conversationRoots = IsWebOnlyAccount ? [] : conversationRoots ?? [];
        if (webSource is not null && settings is not null && saveSettings is not null)
            _webReader = new ThrottledWebReader(_accountKey, webSource, settings, saveSettings, showsReportedPlan: false, pausesAfterFailedDiscovery: true);
        // Only the primary account has the CLI's own record of its active account; a further,
        // web-only account names itself through its own web read or not at all.
        _readAccountLabel = readAccountLabel ?? (IsWebOnlyAccount ? () => null : GeminiAccountLabelReader.Read);
    }

    public string Id => PrimaryId;

    /// <summary>This provider's own id for the primary account, or that id plus a "#2"/"#3"/... suffix
    /// for a further, web-only one - see <see cref="Services.IUsageProvider.AccountKey"/>.</summary>
    public string AccountKey => _accountKey;

    public string DisplayName => "Gemini";

    private bool IsWebOnlyAccount => _accountKey != PrimaryId;

    // The web session is the only live source, so it is also the only sign-in.
    public bool SupportsInAppSignIn => _webSource is not null;

    // The web read below marshals its own work onto the WebView2 thread it owns and expects to start
    // on the calling thread, so with a web session the fetch stays on the UI thread. The conversation
    // read hops to the pool itself.
    public bool RunsOnUiThread => _webSource is not null;

    // The conversation files only mark an agent that waits; the numbers have no local source.
    public bool HasLocalSource => !IsWebOnlyAccount;

    // A page read against a remote endpoint - hold to the same web-session floor Claude uses rather
    // than the local-file default, so it is not polled every tick; the user's own interval for this
    // account can only make it longer.
    public TimeSpan? MinRefreshInterval => ProviderRegistry.ReadInterval(_settings, _accountKey);

    // Only the primary account can hold a further, web-only account - that further account can never
    // itself sprout a third layer.
    public bool SupportsMultipleAccounts => !IsWebOnlyAccount;

    public IReadOnlyList<string> ReadLocations
    {
        get
        {
            var web = LocalizationService.Instance["About.ReadLocationWebSession"];
            if (_conversationRoots.Count == 0)
                return [web];

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return [.. _conversationRoots.Select(root => ClaudeProvider.DisplayPath(root, home)), web];
        }
    }

    /// <summary>A sign-in just finished: the cached answer from before it (usually "not signed in")
    /// must not stand for the rest of the throttle interval.</summary>
    public void SignInCompleted() => _webReader?.SignInCompleted();

    public async Task<ProviderSnapshot> FetchAsync(CancellationToken ct)
    {
        var snapshot = await FetchSourcesAsync(ct);
        if (IsWebOnlyAccount)
            return snapshot;

        // The conversation files answer whatever the web read did: the mark must not depend on a
        // sign-in or a network read that happened to fail this tick.
        var roots = _conversationRoots;
        var (kind, timestamp) = await Task.Run(() => AntigravityTurnReader.ReadNewestTurn(roots), ct);
        var waiting = AttentionDetector.IsWaiting(kind, timestamp, snapshot.FetchedAt, _attentionMaxAge());
        return snapshot with { IsWaitingForUser = waiting, WaitingSince = waiting ? timestamp : null };
    }

    private async Task<ProviderSnapshot> FetchSourcesAsync(CancellationToken ct)
    {
        var fetchedAt = _now();

        // The web read asks Google's servers: a held fetch (pause, energy saver) makes no request.
        if (FetchContext.NetworkHeld)
            return ProviderSnapshots.NoData(AccountKey, fetchedAt);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var web = _webReader is null ? null : await _webReader.ReadAsync(fetchedAt, ct);

        if (web is null)
        {
            // No web profile (or a signed-out one) is a plain "sign in"; a session that is signed in
            // (or not yet known) and gave no numbers is a failed read.
            var failed = _webReader is not null && _webReader.SessionSignedIn != false;
            if (failed)
                LogService.Shared.LogInfo($"{AccountKey}: web session read gave no numbers after {clock.ElapsedMilliseconds} ms.");
            return new ProviderSnapshot(
                ProviderId: AccountKey, Windows: [], PlanType: null, SourceKind: SourceKind.None,
                FetchedAt: fetchedAt, DataTimestamp: null,
                Status: failed ? ProviderStatus.Failed : ProviderStatus.NotSignedIn,
                Error: null, WebSessionSignedIn: _webReader?.SessionSignedIn,
                UnreadableAnswer: _webReader?.AnswerUnread == true);
        }

        return await WithAccountLabelAsync(web with
        {
            WebSessionSignedIn = _webReader?.SessionSignedIn,
            UnreadableAnswer = web.UnreadableAnswer || _webReader?.AnswerUnread == true,
        });
    }

    /// <summary>The account's address does not depend on how the numbers were read: the web
    /// session's own answer first, then the CLI's record of its active account (a plain profile
    /// field, no token).</summary>
    private async Task<ProviderSnapshot> WithAccountLabelAsync(ProviderSnapshot chosen)
    {
        var label = chosen.AccountLabel ?? _webReader?.LastAccountLabel;
        // The CLI record is a file read: only taken when nothing else named the account, and off the UI thread.
        label ??= await Task.Run(_readAccountLabel);
        return chosen with { AccountLabel = label };
    }
}
