using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Providers.LocalLogin;
using AiUsage.Storage;
using AiUsage.Web;

namespace AiUsage.Services;

/// <summary>
/// The one place that creates every provider. A new provider also needs entries in
/// <see cref="AppSettings.KnownProviderIds"/>, <see cref="ProviderLinks"/> and <see cref="Stats.ChartPalette"/>.
/// <see cref="AppSettings.Accounts"/> decides how many Claude accounts exist: every entry gets its
/// own <see cref="ClaudeProvider"/> instance and its own web session.
/// </summary>
public static class ProviderRegistry
{
    /// <summary>The span between two reads of a provider's remote side (its web session or its network
    /// endpoint) when no settings exist (the test seam); with settings, the chosen value applies.</summary>
    internal static readonly TimeSpan RemoteReadFloor = TimeSpan.FromMinutes(5);

    private static readonly Lazy<IReadOnlyList<ProviderKind>> LazyKinds = new(() =>
    [
        .. AppSettings.KnownProviderIds.Select(id => new ProviderKind(id switch
        {
            "codex" => new CodexProvider(),
            "cursor" => new CursorProvider(),
            "gemini" => new GeminiProvider(),
            "copilot" => new CopilotProvider(),
            "claude" => CreatePrimaryClaudeAccount(),
            _ => throw new InvalidOperationException($"No display provider for the known id '{id}'."),
        })),
    ]);

    /// <summary>Every provider kind the app knows, in tile order: the one list the About page and the
    /// statistics read, so a provider added to <see cref="AppSettings.KnownProviderIds"/> shows up in both.</summary>
    public static IReadOnlyList<ProviderKind> Kinds => LazyKinds.Value;

    /// <summary>How often one account may be read at most: its own value when it has one, else the
    /// global one, down to
    /// <see cref="SettingsRanges.MinRemoteRefreshMinutes"/> on every route. A provider that pushes back
    /// (a 429, a blocked page) is slowed down by the scheduler's own backoff, not by a floor here.</summary>
    internal static TimeSpan ReadInterval(AppSettings? settings, string accountKey)
    {
        if (settings is null)
            return RemoteReadFloor;

        var own = settings.Providers.TryGetValue(accountKey, out var providerSettings)
            ? ProviderSettings.NormalizeRefreshMinutes(providerSettings.RefreshMinutes)
            : null;
        return TimeSpan.FromMinutes(own ?? SettingsRanges.ClampRemoteRefreshMinutes(settings.RemoteRefreshMinutes));
    }

    /// <summary>Codex's own session: the account page the sign-in window opens, the hosts its login
    /// may pass through, and its own browser profile subfolder. The login leaves chatgpt.com for the
    /// identity provider the user picked, so those hosts are listed; subdomains are covered by the
    /// host match (see <see cref="Web.SignInNavigationPolicy"/>).</summary>
    internal static readonly WebSessionDescriptor CodexWebSession = new(
        ProviderId: "codex",
        BaseUrl: "https://chatgpt.com/codex/settings/usage",
        // The login form itself: signed out, the usage page answers with a not-found page and the
        // front door with a landing page. This is the address the site's own sign-in link points at,
        // so the request carries the parameters the identity service expects.
        SignInUrl: "https://chatgpt.com/auth/login",
        // Google's two-factor step passes through gds.google.com, myaccount.google.com and
        // accounts.youtube.com before returning. They are named one by one, not as whole domains,
        // which would admit user-content hosts such as sites.google.com. Only top-level navigations
        // are checked, so scripts, styles and frames need no entry.
        AllowedHosts: ["chatgpt.com", "openai.com", .. Web.SignInNavigationPolicy.GoogleSignInHosts, "appleid.apple.com", "login.microsoftonline.com"],
        ProfileFolderName: "codex");

    /// <summary>Cursor's session. The sign-in address is its own field, never derived from the usage
    /// page. The login leaves cursor.com: workos.com is its identity service, cursor.sh covers
    /// authenticate. and authenticator., Google is named by its sign-in hosts (see
    /// <see cref="Web.SignInNavigationPolicy.GoogleSignInHosts"/>) and GitHub by github.com.</summary>
    internal static readonly WebSessionDescriptor CursorWebSession = new(
        ProviderId: "cursor",
        BaseUrl: "https://cursor.com/dashboard/usage",
        SignInUrl: "https://cursor.com/dashboard",
        AllowedHosts: ["cursor.com", "cursor.sh", "workos.com", .. Web.SignInNavigationPolicy.GoogleSignInHosts, Web.SignInNavigationPolicy.ExactPrefix + "github.com"],
        ProfileFolderName: "cursor");

    /// <summary>Gemini's own session: the usage page of the Gemini app, its own front door, and its
    /// own browser profile subfolder. The product's own host plus Google's sign-in hosts (see
    /// <see cref="Web.SignInNavigationPolicy.GoogleSignInHosts"/>): Google's two-factor confirmation
    /// travels through more of its own hosts than the front door alone.</summary>
    internal static readonly WebSessionDescriptor GeminiWebSession = new(
        ProviderId: "gemini",
        BaseUrl: "https://gemini.google.com/usage",
        // Google account sign-in with the usage page as its return address, not gemini.google.com
        // itself: signed out, the usage page redirects to the app's welcome page, which carries no
        // visible way in and is exactly the "just a Google page, no sign-in" a signed-out user would
        // see.
        SignInUrl: "https://accounts.google.com/ServiceLogin?continue=https%3A%2F%2Fgemini.google.com%2Fusage",
        // The sign-in hosts include the country account hosts: after the login Google sets the
        // session cookies through accounts.google.<the user's country domain>. gemini.google.com can
        // send a session to Google's unusual-traffic check first; the sign-in window lets the person
        // pass it, the hidden session reports it as "sign in again" (see WebSessionCheckRequiredException).
        AllowedHosts: ["gemini.google.com", .. Web.SignInNavigationPolicy.GoogleSignInHosts, Web.SignInNavigationPolicy.GoogleTrafficCheck],
        ProfileFolderName: "gemini");

    /// <summary>Which provider's fixed session shape a "&lt;provider&gt;#&lt;n&gt;"-style account key
    /// belongs to - everything before the first "#", or the whole key for a first/only account (see
    /// <see cref="Models.IUsageProvider.AccountKey"/>).</summary>
    internal static string BaseProviderId(string accountKey) =>
        accountKey.IndexOf('#') is var hashIndex && hashIndex >= 0 ? accountKey[..hashIndex] : accountKey;

    /// <summary>The session one account key signs into: Codex's, Cursor's, Gemini's or Claude's own
    /// fixed shape (base URL, sign-in page, allowed hosts), always with its OWN browser profile
    /// subfolder (see <see cref="AppPaths.SanitizeAccountKeyForFileName"/>) - a first/only account
    /// keeps the provider's plain folder name, a further one gets its own so two accounts of the same
    /// provider never share a session. The one place both the sign-in window and the sign-out path
    /// ask, so neither has to know which provider an account key belongs to.</summary>
    internal static WebSessionDescriptor WebSessionFor(string accountKey)
    {
        var baseDescriptor = BaseProviderId(accountKey) switch
        {
            "codex" => CodexWebSession,
            "cursor" => CursorWebSession,
            "gemini" => GeminiWebSession,
            _ => ClaudeWebSession,
        };

        return accountKey == baseDescriptor.ProviderId
            ? baseDescriptor
            : baseDescriptor with
            {
                ProviderId = accountKey,
                ProfileFolderName = AppPaths.SanitizeAccountKeyForFileName(accountKey),
            };
    }

    // "~" never occurs in an account key ("claude", "claude#2"), so no account can own this id.
    private const string ConsoleMarker = "~console";

    /// <summary>True for the id of a <see cref="ConsoleSessionFor"/> descriptor.</summary>
    internal static bool IsConsoleSession(string sessionId) => sessionId.EndsWith(ConsoleMarker, StringComparison.Ordinal);

    /// <summary>The Claude Console's session for one Claude account: its own site and sign-in page and its
    /// own browser profile folder next to the account's, so signing out of the console never touches the
    /// Claude sign-in (the account's sign-out and removal delete both folders). Its id carries a marker no
    /// account key can have, which tells the sign-in window which check to run.</summary>
    internal static WebSessionDescriptor ConsoleSessionFor(string accountKey) => new(
        ProviderId: accountKey + ConsoleMarker,
        BaseUrl: "https://platform.claude.com/settings/billing",
        SignInUrl: "https://platform.claude.com/login",
        AllowedHosts: ["platform.claude.com", "claude.com", "anthropic.com", .. Web.SignInNavigationPolicy.GoogleSignInHosts],
        ProfileFolderName: WebSessionFor(accountKey).ProfileFolderName + ConsoleMarker);

    /// <summary>The script the sign-in window runs on its landing page to ask the provider's own site
    /// whether the session is real: the account's own discovery script, which answers
    /// "not_signed_in" for a session the site rejects. None for Gemini: its script reads a value only
    /// the Gemini app page carries, so any other Google page it lands on would read as signed out.</summary>
    internal static string? SessionCheckScriptFor(string accountKey) => IsConsoleSession(accountKey)
        ? ClaudeConsoleCreditScript.ListOrganizations()
        : BaseProviderId(accountKey) switch
    {
        "codex" => new CodexUsageEndpoint().Discover(),
        "cursor" => new CursorUsageEndpoint().Discover(),
        "gemini" => null,
        _ => new ClaudeUsageEndpoint().Discover(),
    };

    /// <summary>Claude's own session shape - same fixed URL/allowed-hosts shape the other three
    /// providers' own constants above carry, kept as a plain descriptor (never itself handed out
    /// directly) so <see cref="WebSessionFor"/> can derive every Claude account's own descriptor from
    /// it the same way it derives a further Codex/Cursor/Gemini account's.</summary>
    private static readonly WebSessionDescriptor ClaudeWebSession = new(
        ProviderId: "claude",
        BaseUrl: "https://claude.ai/",
        SignInUrl: "https://claude.ai/login",
        // Google's sign-in hosts: Claude's own "Sign in with Google" button leaves claude.ai for
        // Google's real login/consent flow before returning - without them that whole path is
        // indistinguishable from a session hijack attempt and gets blocked outright. Several hosts
        // for the same reason as on Codex's list above: the two-factor confirmation travels through
        // more than one Google host.
        AllowedHosts: ["claude.ai", "anthropic.com", .. Web.SignInNavigationPolicy.GoogleSignInHosts],
        ProfileFolderName: "claude");

    /// <summary>The direct read of one account (see <see cref="DirectReadRoutes"/>): its own requests, the
    /// cookies taken from this runner's browser after a read that worked, and that browser released.</summary>
    private static WebUsageSource.DirectReadOptions DirectReadFor(IDirectWebReader reader, WebSessionScriptRunner runner) =>
        new(reader, runner.CaptureSessionAsync, runner.ReleaseBrowserAsync, () => runner.IsClosed);

    /// <summary>Builds exactly one Claude account's provider and its own web-session runner -
    /// <paramref name="settings"/>/<paramref name="store"/> back its web fallback (the cached usage
    /// endpoint, AppSettings.WebUsagePaths, and where a freshly discovered one is saved). The one
    /// body <see cref="CreateAll"/> loops over for every configured account, and what
    /// <see cref="ViewModels.MainViewModel.AddAccountCommand"/> calls again for an account added after
    /// startup - never duplicated between the two.</summary>
    internal static (IUsageProvider Provider, WebSessionScriptRunner Runner) CreateClaudeAccount(
        string accountKey, AppSettings settings, SettingsStore store, LogService? logService = null)
    {
        var descriptor = WebSessionFor(accountKey);
        var runner = new WebSessionScriptRunner(descriptor);
        return (BuildClaudeProvider(accountKey, settings, store.RequestSave, runner, logService), runner);
    }

    /// <summary>Every Claude account reads through the app's own web session for that account, plus the
    /// balance of its Claude Console.</summary>
    private static ClaudeProvider BuildClaudeProvider(
        string accountKey, AppSettings settings, Action<AppSettings> saveSettings, WebSessionScriptRunner runner,
        LogService? logService = null)
    {
        var webSource = new WebUsageSource(
            WebSessionFor(accountKey), new ClaudeUsageEndpoint(), runner.ExecuteScriptAsync, logService == null ? null : logService.LogInfo)
            .WithDirectRead(DirectReadFor(new ClaudeDirectReader(), runner));
        Func<TimeSpan> attentionMaxAge = () => TimeSpan.FromMinutes(settings.AttentionMaxAgeMinutes);

        // The balance of the account's Claude Console: asked through the claude.ai session first (with the
        // cookies the usage read holds while its browser is released, else in that browser), the console's
        // own session (built only when needed) second. It is closed with the account's runner.
        var credit = new ClaudeConsoleCreditSource(runner.ExecuteScriptAsync, () =>
        {
            var consoleRunner = new WebSessionScriptRunner(ConsoleSessionFor(accountKey));
            return new ClaudeConsoleCreditSource.ConsoleRunner(consoleRunner.ExecuteScriptAsync, consoleRunner);
        }, hasProfile: () => Web.WebViewHost.ProfileExists(WebSessionFor(accountKey).ProfileFolderName)
            || Web.WebViewHost.ProfileExists(ConsoleSessionFor(accountKey).ProfileFolderName),
        loadStored: () => settings.Providers.TryGetValue(accountKey, out var own) ? own.ApiCredit : null,
        saveStored: stored =>
        {
            // Only an entry that exists: this runs off the UI thread, which owns the dictionary itself.
            if (settings.Providers.TryGetValue(accountKey, out var own))
            {
                own.ApiCredit = stored;
                saveSettings(settings);
            }
        },
        siteDirect: webSource.HeldSessionHttp,
        loadNoApiOrganization: () => settings.Providers.TryGetValue(accountKey, out var own) && own.NoApiOrganization,
        saveNoApiOrganization: value =>
        {
            if (settings.Providers.TryGetValue(accountKey, out var own))
            {
                own.NoApiOrganization = value;
                saveSettings(settings);
            }
        });
        runner.AttachCompanion(credit);

        return new ClaudeProvider(accountKey, settings, saveSettings, webSource, attentionMaxAge)
        {
            CreditSource = credit,
        };
    }

    /// <summary>Codex's provider and its own web-session runner. <paramref name="accountKey"/>'s
    /// primary account ("codex") reads its local session files whether or not anyone ever signs in,
    /// the web session adding the live numbers on top (see <see cref="Providers.CodexProvider"/>); a
    /// further account ("codex#2", ...) is a web session only - the local files on this machine
    /// belong to whichever account is signed into the Codex CLI, never to a further account added
    /// here. Built the same way a Claude account is, so sign-out can rebuild either of them through
    /// one dispatch.</summary>
    internal static (IUsageProvider Provider, WebSessionScriptRunner Runner) CreateCodexAccount(
        string accountKey, AppSettings settings, SettingsStore store, LogService? logService = null)
    {
        var descriptor = WebSessionFor(accountKey);
        var runner = new WebSessionScriptRunner(descriptor);
        var webSource = new WebUsageSource(
            descriptor, new CodexUsageEndpoint(), runner.ExecuteScriptAsync, logService == null ? null : logService.LogInfo)
            .WithDirectRead(DirectReadFor(new CodexDirectReader(), runner));
        var provider = accountKey == CodexWebSession.ProviderId
            ? new CodexProvider(settings, store.RequestSave, webSource, () => TimeSpan.FromMinutes(settings.AttentionMaxAgeMinutes))
            : CodexProvider.ForWebOnlyAccount(accountKey, settings, store.RequestSave, webSource);
        return (provider, runner);
    }

    /// <summary>Cursor's provider and its own web-session runner for one account key - Cursor keeps
    /// no local usage file at all for any account (see <see cref="Providers.CursorProvider"/>), so
    /// every account, primary or further, is a web session only. Built the same way the Claude and
    /// Codex accounts above are, so sign-out can rebuild it through the same dispatch.</summary>
    internal static (IUsageProvider Provider, WebSessionScriptRunner Runner) CreateCursorAccount(
        string accountKey, AppSettings settings, SettingsStore store, LogService? logService = null)
    {
        var descriptor = WebSessionFor(accountKey);
        var runner = new WebSessionScriptRunner(descriptor);
        var provider = new CursorProvider(
            accountKey,
            new WebUsageSource(
                descriptor, new CursorUsageEndpoint(), runner.ExecuteScriptAsync,
                logService == null ? null : logService.LogInfo),
            settings, store.RequestSave);
        return (provider, runner);
    }

    /// <summary>Gemini's provider and its own web-session runner. Every account, the primary one
    /// ("gemini") included, reads through its own browser session and nothing else (see
    /// <see cref="Providers.GeminiProvider"/>). Built the same way the Codex account above is, so
    /// sign-out can rebuild it through the same dispatch.</summary>
    internal static (IUsageProvider Provider, WebSessionScriptRunner Runner) CreateGeminiAccount(
        string accountKey, AppSettings settings, SettingsStore store, LogService? logService = null)
    {
        var descriptor = WebSessionFor(accountKey);
        var runner = new WebSessionScriptRunner(descriptor);
        var webSource = new WebUsageSource(
            descriptor, new GeminiUsageEndpoint(), runner.ExecuteScriptAsync, logService == null ? null : logService.LogInfo);
        var provider = new GeminiProvider(
            accountKey, settings, store.RequestSave, webSource, () => TimeSpan.FromMinutes(settings.AttentionMaxAgeMinutes));
        return (provider, runner);
    }

    /// <summary>The primary account's own provider, built the one way <see cref="CreateAll"/> builds
    /// it (local session logs plus the web session) - shared with
    /// <see cref="Views.SettingsWindow"/>'s read-locations panel, so the panel names both sources.
    /// Nothing here is ever read: the runner behind the web source is never started.</summary>
    internal static IUsageProvider CreatePrimaryClaudeAccount(AppSettings? settings = null) =>
        BuildClaudeProvider(
            AppSettings.CreateDefaultAccounts().Keys.Single(), settings ?? new AppSettings(), _ => { },
            new WebSessionScriptRunner(WebSessionFor(AppSettings.CreateDefaultAccounts().Keys.Single())));

    /// <summary>Copilot's own primary provider and, for every account key <see
    /// cref="AppSettings.CopilotAccountLogins"/> names, a further one reading as that already
    /// signed-in GitHub user - never a new sign-in, never a web session (see <see
    /// cref="Providers.CopilotProvider"/>).</summary>
    internal static IUsageProvider CreateCopilotAccount(string accountKey, AppSettings settings) =>
        accountKey == "copilot"
            ? new CopilotProvider(settings)
            : new CopilotProvider(accountKey, settings.CopilotAccountLogins.GetValueOrDefault(accountKey, accountKey), settings);

    /// <summary>Every runner is handed back rather than only captured as a method group, so the
    /// caller can own and dispose it (sign-out needs to tear it down before it deletes the browser
    /// profile it still has open).</summary>
    public static (IReadOnlyList<IUsageProvider> Providers, IReadOnlyDictionary<string, WebSessionScriptRunner> Runners) CreateAll(
        AppSettings settings, SettingsStore store, LogService? logService = null)
    {
        var providers = new List<IUsageProvider>();
        var runners = new Dictionary<string, WebSessionScriptRunner>();

        foreach (var (accountKey, providerId) in settings.Accounts)
        {
            if (providerId != "claude")
                continue; // a further account of another provider - built below instead

            // The primary account reads the app's web session for live numbers plus the local session
            // logs; a further account reads the web session only. Both own a runner.
            var (provider, runner) = CreateClaudeAccount(accountKey, settings, store, logService);
            providers.Add(provider);
            runners[accountKey] = runner;
        }

        var (codexProvider, codexRunner) = CreateCodexAccount("codex", settings, store, logService);
        providers.Add(codexProvider);
        runners["codex"] = codexRunner;

        var (cursorProvider, cursorRunner) = CreateCursorAccount("cursor", settings, store, logService);
        providers.Add(cursorProvider);
        runners["cursor"] = cursorRunner;

        var (geminiProvider, geminiRunner) = CreateGeminiAccount("gemini", settings, store, logService);
        providers.Add(geminiProvider);
        runners["gemini"] = geminiRunner;

        providers.Add(CreateCopilotAccount("copilot", settings));

        // A further account of Codex, Cursor, Gemini (its own web session) or Copilot (another
        // already signed-in GitHub user) - every entry in settings.Accounts whose key differs from
        // its own provider id (a first/only account's key always equals it, see AppSettings.Accounts).
        foreach (var (accountKey, providerId) in settings.Accounts)
        {
            if (accountKey == providerId)
                continue;

            switch (providerId)
            {
                case "codex":
                    var (codexExtra, codexExtraRunner) = CreateCodexAccount(accountKey, settings, store, logService);
                    providers.Add(codexExtra);
                    runners[accountKey] = codexExtraRunner;
                    break;
                case "cursor":
                    var (cursorExtra, cursorExtraRunner) = CreateCursorAccount(accountKey, settings, store, logService);
                    providers.Add(cursorExtra);
                    runners[accountKey] = cursorExtraRunner;
                    break;
                case "gemini":
                    var (geminiExtra, geminiExtraRunner) = CreateGeminiAccount(accountKey, settings, store, logService);
                    providers.Add(geminiExtra);
                    runners[accountKey] = geminiExtraRunner;
                    break;
                case "copilot":
                    providers.Add(CreateCopilotAccount(accountKey, settings));
                    break;
                // "claude" is already fully covered by the loop above.
            }
        }

        return (providers, runners);
    }
}
