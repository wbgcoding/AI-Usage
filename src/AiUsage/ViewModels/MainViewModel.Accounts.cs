using System.Collections.ObjectModel;
using System.Linq;
using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Storage;
using AiUsage.Web;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.ViewModels;

/// <summary>What <see cref="MainViewModel.RemoveAccountAsync"/> did: nothing to remove (the primary
/// account, an unknown key), the account is gone, its sign-in files could not be deleted so it
/// was left exactly as it was, the removal broke off with an error (the account is kept the
/// same way), or the account is gone but its history, which was asked to go too, could not be
/// deleted.</summary>
internal enum RemoveAccountResult { NotRemoved, Removed, SignInFilesLocked, Failed, RemovedHistoryKept }

public sealed partial class MainViewModel
{
    /// <summary>Test seam for the sign-out folder delete: production deletes the real profile folder
    /// for whichever account key is asked, a test substitutes a delegate that records the call
    /// without touching disk.</summary>
    internal Func<string, SignOutResult> SignOutWebView { get; set; } =
        accountKey =>
        {
            // A Claude account's Console sign-in lives in a folder of its own: it goes with the account.
            var console = new WebViewHost(ProviderRegistry.ConsoleSessionFor(accountKey)).SignOut();
            var account = new WebViewHost(ProviderRegistry.WebSessionFor(accountKey)).SignOut();
            return account != SignOutResult.Removed ? account : console;
        };

    /// <summary>Test seam for the Console-only sign-out: production deletes the account's own Claude Console
    /// profile folder and nothing else.</summary>
    internal Func<string, SignOutResult> SignOutConsoleWebView { get; set; } =
        accountKey => new WebViewHost(ProviderRegistry.ConsoleSessionFor(accountKey)).SignOut();

    /// <summary>Test seam: whether the account has a Claude Console profile folder on disk.</summary>
    internal Func<string, bool> ConsoleProfileExists { get; set; } =
        accountKey => WebViewHost.ProfileExists(ProviderRegistry.ConsoleSessionFor(accountKey).ProfileFolderName);

    /// <summary>How long <see cref="SignOutAsync"/> waits between two attempts at the same folder.
    /// The browser process does not disappear the moment its last wrapper is released, so the first
    /// delete after a sign-out regularly still finds one of its own files open - which would leave the
    /// session on disk and the account signed in. A test seam so proving the retry does not cost
    /// real seconds.</summary>
    internal TimeSpan SignOutRetryDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>Test seam for building one web-backed account's provider and runner: production
    /// calls the real registry (a live WebView2-backed runner) for whichever provider the account key
    /// names, a test substitutes a delegate returning a fake provider/runner pair instead. Used by
    /// both <see cref="AddAccount"/> and <see cref="SignOutAsync"/>, which rebuilds the account's
    /// provider fresh rather than reusing one whose runner a prior sign-out already disposed.</summary>
    internal Func<string, (IUsageProvider Provider, IAsyncDisposable Runner)> CreateWebAccount { get; set; }

    /// <summary>Copilot has no web session to add - a further account is another GitHub user the CLI
    /// already lists as signed in (see <see cref="ListAvailableCopilotLoginsAsync"/>), so this is a
    /// separate flow the view opens a small picker for rather than adding anything straight away. An
    /// empty list means no further candidate exists at all (every signed-in user is already an
    /// account here, or none is signed in) - the view's own message names the "gh auth login" way to
    /// add one. Raised only from the Copilot branch of <see cref="AddAccount"/>.</summary>
    public event EventHandler<IReadOnlyList<string>>? CopilotLoginChoiceRequested;

    /// <summary>The Settings.AddAccount action - builds and wires a new tile
    /// for one further account the same way the constructor does for every provider at startup,
    /// without touching any of the others. <paramref name="providerId"/> is which provider this
    /// account signs into: every web-backed provider (Claude, Codex, Cursor, Gemini) goes through
    /// <see cref="CreateWebAccount"/> below; Copilot has no web session at all and is routed to
    /// <see cref="AddCopilotAccountAsync"/> instead.</summary>
    [RelayCommand]
    private async Task AddAccount(string providerId)
    {
        if (providerId == "copilot")
        {
            await AddCopilotAccountAsync();
            return;
        }

        var accountKey = NextAccountKey(providerId);
        var (provider, runner) = CreateWebAccount(accountKey);

        _settings.Accounts[accountKey] = providerId;
        GetOrCreateProviderSettings(accountKey).AccountNameIsAuto = true;
        _webRunners[accountKey] = runner;

        CompleteAddedAccount(provider);
    }

    /// <summary>The steps both ways of adding an account share once its settings entry exists: tile,
    /// scheduler entry, row order and counters (an added tile ends an "everything hidden" state).</summary>
    private void CompleteAddedAccount(IUsageProvider provider)
    {
        BuildTile(provider);
        _scheduler.AddProvider(provider);
        RenumberRowOrders();
        ApplyTileOrder();
        RefreshMoveEligibility();
        RefreshHiddenCount();

        _settingsStore.RequestSave(_settings);
    }

    /// <summary>Every GitHub login the CLI already lists as signed in (see
    /// <see cref="Providers.LocalLogin.GitHubCliUsage.ListSignedInUsersAsync"/>) that is not already
    /// one of this app's Copilot accounts. The primary account always reads as the CLI's active
    /// github.com user, so that login is shown already and is never offered again (offering it made
    /// a second tile that only duplicated the first).</summary>
    internal async Task<IReadOnlyList<string>> ListAvailableCopilotLoginsAsync(CancellationToken ct = default)
    {
        var signedIn = await GetGitHubAccountsAsync(ct);
        var alreadyAdded = _settings.CopilotAccountLogins.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var primary in signedIn.Where(IsPrimaryCopilotLogin))
            alreadyAdded.Add(primary.Login);
        // Only github.com users: the read asks github.com for the token and the usage, so a user from
        // another host would stay "not signed in" for good.
        return Providers.LocalLogin.GitHubCliUsage.OnlyGitHubDotCom(signedIn)
            .Select(a => a.Login)
            .Where(login => !alreadyAdded.Contains(login))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The status file's balance for <paramref name="accountKey"/> follows the provider's current one.</summary>
    private void RefreshStatusCredit(string accountKey, ClaudeProvider claude)
    {
        if (!_statusReadings.TryGetValue(accountKey, out var reading))
            return;

        var now = DateTimeOffset.Now;
        _statusReadings[accountKey] = reading with { ApiCredit = StatusCreditOf(claude, now) };
        QueueStatusFile(now);
    }

    private static bool IsPrimaryCopilotLogin(Providers.LocalLogin.GitHubAccount account) =>
        account.Active && string.Equals(account.Host, Providers.LocalLogin.GitHubCliUsage.GitHubHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Test seam for <see cref="ListAvailableCopilotLoginsAsync"/> - production asks the real
    /// GitHub CLI, a test injects a canned list instead.</summary>
    internal Func<CancellationToken, Task<IReadOnlyList<Providers.LocalLogin.GitHubAccount>>> GetGitHubAccountsAsync { get; set; }
        = ct => Providers.LocalLogin.GitHubCliUsage.ListSignedInUsersAsync(ct);

    private async Task AddCopilotAccountAsync()
    {
        var candidates = await ListAvailableCopilotLoginsAsync();
        if (candidates.Count == 0)
        {
            // Nothing to offer: every signed-in user is already an account here, or none exists yet -
            // either way the view's own message names the "gh auth login" way to add one.
            CopilotLoginChoiceRequested?.Invoke(this, []);
            return;
        }

        if (candidates.Count == 1)
        {
            FinishAddingCopilotAccount(candidates[0]);
            return;
        }

        CopilotLoginChoiceRequested?.Invoke(this, candidates);
    }

    /// <summary>Called back once the view's picker (or the single-candidate shortcut above) has
    /// settled on one GitHub login - builds and wires this account's tile exactly the way a web
    /// account's own <see cref="AddAccount"/> branch does, minus the runner neither this provider nor
    /// its settings entry ever has.</summary>
    internal void FinishAddingCopilotAccount(string githubLogin)
    {
        var accountKey = NextAccountKey("copilot");
        _settings.Accounts[accountKey] = "copilot";
        _settings.CopilotAccountLogins[accountKey] = githubLogin;
        GetOrCreateProviderSettings(accountKey).AccountNameIsAuto = true;

        CompleteAddedAccount(ProviderRegistry.CreateCopilotAccount(accountKey, _settings));
    }

    /// <summary>The first account-key suffix not already taken, so removing "claude#2" and adding
    /// again never collides with an account key a still-untouched history file or browser profile
    /// still refers to: a key whose history file or sign-in folder is still on disk (an account
    /// removed with its history kept) is skipped, so a new account never inherits that history.</summary>
    private string NextAccountKey(string providerId)
    {
        var n = 2;
        while (KeyIsTaken($"{providerId}#{n}"))
            n++;
        return $"{providerId}#{n}";
    }

    private bool KeyIsTaken(string accountKey) =>
        _settings.Accounts.ContainsKey(accountKey)
        || SharesFolderNameWithAnotherAccount(accountKey)
        || HistoryIdsOf(accountKey).Any(_historyStore.HasHistory)
        || ConsoleProfileExists(accountKey)
        || Directory.Exists(WebViewHost.ProfileFolderPath(ProviderRegistry.WebSessionFor(accountKey).ProfileFolderName));

    // Accounts whose removal is under way: the scheduler skips them (see IsAccountDisconnected) so no
    // new fetch starts while the running one is cancelled and its browser session is torn down.
    private readonly HashSet<string> _removingAccounts = [];

    // Accounts whose sign-out is under way: skipped by the scheduler the same way, so a tick cannot
    // start a fetch between the cancel and the persisted Disconnected flag.
    private readonly HashSet<string> _signingOutAccounts = [];

    // The running sign-out per account, so a removal started meanwhile waits for it instead of
    // tearing the same session and folder down a second time.
    private readonly Dictionary<string, Task> _signOutTasks = [];

    /// <summary>Raised when an account's sign-out starts or ends, so a control that must not act
    /// meanwhile (the Settings remove button) can re-check <see cref="IsSigningOut"/>.</summary>
    internal event EventHandler? SigningOutChanged;

    /// <summary>The Settings.RemoveAccount action for a second (or later) account -
    /// first stops its running fetch and shuts its browser session down, deletes the account's own
    /// browser sign-in folder through the same path the sign-out uses (with its guard against ever
    /// deleting the shared profile root), then stops it being scheduled and drops its tile and its
    /// settings entries. The account's recorded history is deleted only when <paramref
    /// name="alsoHistory"/> is set. Nothing outside the app's own per-account folder and history file
    /// is ever touched. When the sign-in folder cannot be deleted the removal is abandoned: the
    /// account keeps its tile, its settings and its history, and gets a fresh browser session
    /// (<see cref="RemoveAccountResult.SignInFilesLocked"/>). Changes nothing for the one account every
    /// provider always has: that tile never shows a "remove" button to begin with, so this is defence
    /// in depth only.</summary>
    internal async Task<RemoveAccountResult> RemoveAccountAsync(string accountKey, bool alsoHistory = false)
    {
        // A sign-out of this account that is still running finishes first (and rebuilds its runner),
        // so the removal never finds a half torn down session.
        if (_signOutTasks.TryGetValue(accountKey, out var signOutTask))
        {
            try
            {
                await signOutTask;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The sign-out's own caller logs it.
            }
        }

        if (!_tilesById.TryGetValue(accountKey, out var tile) || !tile.IsExtraAccount)
            return RemoveAccountResult.NotRemoved;
        if (SharesFolderNameWithAnotherAccount(accountKey))
        {
            _logService?.LogError($"Removing {accountKey}: its folder name is the same as another account's, nothing is deleted.");
            return RemoveAccountResult.NotRemoved;
        }

        if (!_removingAccounts.Add(accountKey))
            return RemoveAccountResult.NotRemoved;

        var hadWebSession = false;
        var accountGone = false;
        var historyKept = false;
        try
        {
            // The runner must not be torn down underneath a fetch that still uses it.
            await _scheduler.CancelProvider(accountKey);

            hadWebSession = _webRunners.Remove(accountKey, out var runner);
            if (hadWebSession)
            {
                try
                {
                    await runner!.DisposeAsync();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logService?.LogError($"Removing {accountKey}: the browser session did not close cleanly ({ex.GetType().Name}).");
                }
            }

            var folderResult = await DeleteWebProfileAsync(accountKey);
            if (folderResult != SignOutResult.Removed)
            {
                _logService?.LogError($"Removing {accountKey}: the sign-in folder was not deleted ({folderResult}), the account stays.");
                // The Console folder goes first, so it may be gone although the account stays.
                RefreshConsoleSession(tile, accountKey);
                return RemoveAccountResult.SignInFilesLocked;
            }

            accountGone = true;
            _scheduler.RemoveProvider(accountKey);
            UnregisterProvider(accountKey);
            _tilesById.Remove(accountKey);
            Tiles.Remove(tile);
            DisplayRows.Remove(tile);
            _ownRows.Remove(tile);
            _fetchStartedAt.Remove(accountKey);
            _pendingFetchClear.Remove(accountKey);
            _forecastInputs.Remove(accountKey);
            _lastStatusById.TryRemove(accountKey, out _);
            _readingStopTasks.Remove(accountKey);
            _notifications.RemoveAccount(accountKey);
            _signInAlerted.Remove(accountKey);
            RenumberRowOrders();
            RefreshHiddenCount();
            RefreshMoveEligibility();

            _settings.Accounts.Remove(accountKey);
            _settings.Providers.Remove(accountKey);
            _settings.CopilotAccountLogins.Remove(accountKey);
            _settings.WebUsagePaths.Remove(accountKey);
            // Not the debounced save: a queued older one must not write the account back, and a
            // failure has to show up in the log.
            if (!_settingsStore.SaveImmediately(_settings))
            {
                // The removal is already done in memory, so the queued save writes it as soon as the
                // disk allows, instead of leaving the account to come back after a restart.
                _settingsStore.RequestSave(_settings);
                _logService?.LogError($"Removing {accountKey}: the settings could not be saved, the account may reappear after a restart.");
            }

            // After the tile and the scheduler entry are gone, so no late snapshot writes the file
            // again; the store only ever deletes this account's own history file.
            if (alsoHistory)
                historyKept = !_historyStore.DeleteAll(HistoryIdsOf(accountKey));
        }
        finally
        {
            // The old runner is gone however the removal ended, and a provider left on it could never
            // read again: a kept account (locked folder, or an error part-way) gets a fresh one.
            // Done before the account counts as live again so no sign-in sees it half-built.
            try
            {
                if (!accountGone && (hadWebSession || (IsWebBackedAccount(accountKey) && !_webRunners.ContainsKey(accountKey))))
                {
                    RebuildWebAccount(accountKey);
                }
            }
            finally
            {
                _removingAccounts.Remove(accountKey);
            }
        }

        return historyKept ? RemoveAccountResult.RemovedHistoryKept : RemoveAccountResult.Removed;
    }

    // Swaps the account's provider and runner for freshly built ones.
    private void RebuildWebAccount(string accountKey)
    {
        _scheduler.RemoveProvider(accountKey);
        var (freshProvider, freshRunner) = CreateWebAccount(accountKey);
        _webRunners[accountKey] = freshRunner;
        _scheduler.AddProvider(freshProvider);
        RegisterProvider(freshProvider);
    }

    // Copilot has no web session, so a removal that keeps its account has no runner to rebuild.
    private static bool IsWebBackedAccount(string accountKey) =>
        ProviderRegistry.BaseProviderId(accountKey) != "copilot";

    // Whether the Console row still has a sign-in to offer a sign-out for, read from disk again.
    private void RefreshConsoleSession(ProviderTileViewModel tile, string accountKey)
    {
        if (ProviderRegistry.BaseProviderId(accountKey) == "claude")
            tile.HasConsoleSession = ConsoleProfileExists(accountKey);
    }

    /// <summary>Whether another account (or a built-in provider id) cleans down to the same sign-in
    /// folder and history file name as <paramref name="accountKey"/>, compared without case because
    /// Windows paths are case-insensitive: a hand-edited key such as "Codex" or "claude#a.b" would
    /// otherwise delete a different account's files.</summary>
    private bool SharesFolderNameWithAnotherAccount(string accountKey)
    {
        var cleaned = AppPaths.SanitizeAccountKeyForFileName(accountKey);
        return _settings.Accounts.Keys.Concat(AppSettings.KnownProviderIds).Any(other =>
            !string.Equals(other, accountKey, StringComparison.Ordinal)
            && string.Equals(AppPaths.SanitizeAccountKeyForFileName(other), cleaned, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What the Settings window's remove button calls from its event handler: an unexpected
    /// failure is logged and reported as <see cref="RemoveAccountResult.Failed"/> instead of escaping an
    /// async event handler and ending the app.</summary>
    internal async Task<RemoveAccountResult> TryRemoveAccountAsync(string accountKey, bool alsoHistory = false)
    {
        try
        {
            return await RemoveAccountAsync(accountKey, alsoHistory);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logService?.LogError($"Removing {accountKey} failed: {ex.GetType().Name}: {PathSanitizer.Sanitize(ex.Message)}");
            return RemoveAccountResult.Failed;
        }
    }

    /// <summary>Deletes one account's browser session folder through <see cref="SignOutWebView"/>.
    /// Up to four further attempts over roughly a second and a half, only while a file inside the
    /// folder is still open: a refusal repeats itself however often it is asked, and a folder already
    /// gone has nothing left to delete.</summary>
    private Task<SignOutResult> DeleteWebProfileAsync(string accountKey) => DeleteProfileWithRetryAsync(SignOutWebView, accountKey);

    private async Task<SignOutResult> DeleteProfileWithRetryAsync(Func<string, SignOutResult> delete, string accountKey)
    {
        // A browser profile holds thousands of cache files: deleting it on the UI thread froze the
        // widget for seconds.
        var result = await Task.Run(() => delete(accountKey));
        for (var attempt = 0; result == SignOutResult.StillOpen && attempt < 4; attempt++)
        {
            await Task.Delay(SignOutRetryDelay);
            result = await Task.Run(() => delete(accountKey));
        }

        return result;
    }

    /// <summary>The Settings action "Sign out" of a Claude account's Console row: closes only the Console
    /// session, deletes only the app's own Console profile folder of this account, drops the balance and
    /// stops Console reads until the next Console sign-in. The Claude sign-in itself stays. False when the
    /// folder could not be fully cleared or the account is no Claude account.</summary>
    internal async Task<bool> SignOutConsoleAsync(string accountKey)
    {
        if (!IsLiveAccount(accountKey) || _providersByKey[accountKey] is not ClaudeProvider claude
            || _signingOutAccounts.Contains(accountKey) || !_consoleSigningOut.Add(accountKey))
            return false;

        try
        {
            SignOutResult result;
            try
            {
                await claude.DisconnectConsoleAsync();
                result = await DeleteProfileWithRetryAsync(SignOutConsoleWebView, accountKey);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logService?.LogError($"{accountKey}: Claude Console sign-out failed: {ex.GetType().Name}: {PathSanitizer.Sanitize(ex.Message)}");
                result = SignOutResult.Refused;
            }

            if (_tilesById.TryGetValue(accountKey, out var tile))
            {
                tile.HasConsoleSession = ConsoleProfileExists(accountKey);
                // A full sign-out that ran meanwhile rebuilt the provider: the old one's balance must
                // not go back onto the signed-out tile or into the status file; a switched-off account shows none.
                if (_providersByKey.TryGetValue(accountKey, out var current) && ReferenceEquals(current, claude)
                    && !IsAccountReadingOff(accountKey))
                {
                    ApplyApiCredit(tile, accountKey, claude);
                    RefreshStatusCredit(accountKey, claude);
                }
            }

            (_logService ?? LogService.Shared).LogInfo(result == SignOutResult.Removed
                ? $"{accountKey}: Claude Console signed out"
                : $"{accountKey}: Claude Console sign-out incomplete ({result})");
            return result == SignOutResult.Removed;
        }
        finally
        {
            _consoleSigningOut.Remove(accountKey);
        }
    }

    // Accounts whose Console sign-out is under way; a second request for the same account has nothing to add.
    private readonly HashSet<string> _consoleSigningOut = [];

    /// <summary>True while a sign-out of <paramref name="accountKey"/> is still clearing its session; a
    /// second request for the same account then has nothing to add.</summary>
    internal bool IsSigningOut(string accountKey) => _signingOutAccounts.Contains(accountKey);

    /// <summary>What the sign-out buttons call from their event handlers: an unexpected failure (a
    /// browser process that will not shut down cleanly) is logged and reported as an incomplete
    /// sign-out instead of escaping an async event handler and ending the app.</summary>
    internal async Task<bool> TrySignOutAsync(string accountKey)
    {
        try
        {
            return await SignOutAsync(accountKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logService?.LogError($"Sign-out failed for {accountKey}: {ex.GetType().Name}: {PathSanitizer.Sanitize(ex.Message)}");
            return false;
        }
    }

    /// <summary>Disposes the live session, then deletes its profile, then rebuilds provider and runner
    /// (a disposed <see cref="WebSessionScriptRunner"/> stays disabled). False when the folder could
    /// not be fully cleared.</summary>
    internal async Task<bool> SignOutAsync(string accountKey)
    {
        // An account that is gone or on its way out must not get a runner, a provider or a profile
        // folder back from a sign-out that was started before the removal.
        if (!IsLiveAccount(accountKey) || !_signingOutAccounts.Add(accountKey))
            return false;

        try
        {
            var signOut = SignOutCoreAsync(accountKey);
            _signOutTasks[accountKey] = signOut;
            SigningOutChanged?.Invoke(this, EventArgs.Empty);
            return await signOut;
        }
        finally
        {
            _signOutTasks.Remove(accountKey);
            _signingOutAccounts.Remove(accountKey);
            SigningOutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<bool> SignOutCoreAsync(string accountKey)
    {
        // The profile folder SignOutWebView is about to delete must not still be read by a fetch
        // that is currently in flight for this account - cancel it and wait for RunOneAsync to
        // actually finish before touching the folder.
        await _scheduler.CancelProvider(accountKey);

        var hadWebSession = _webRunners.Remove(accountKey, out var runner);
        SignOutResult result;
        try
        {
            if (hadWebSession)
            {
                try
                {
                    await runner!.DisposeAsync();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The profile is deleted and the account disconnected all the same.
                    _logService?.LogError($"Sign-out of {accountKey}: the browser session did not close cleanly ({ex.GetType().Name}).");
                }
            }

            result = await DeleteWebProfileAsync(accountKey);
        }
        finally
        {
            // The balance goes with the sign-in: the provider built next must not load it back.
            if (_settings.Providers.TryGetValue(accountKey, out var storedOf))
            {
                storedOf.ApiCredit = null;
                storedOf.NoApiOrganization = false;
            }

            // Only a web-backed account gets a fresh provider, and it gets one even when the teardown
            // above failed halfway: its old runner is gone either way, and a provider left on it
            // could never read again. The primary Claude account is rebuilt the same way; an account
            // without any web session (Copilot) keeps its own provider.
            // Unless a removal overtook this sign-out meanwhile: that account must stay gone.
            if (hadWebSession && IsLiveAccount(accountKey))
            {
                RebuildWebAccount(accountKey);
            }
        }

        if (!IsLiveAccount(accountKey))
            return false;

        var signedOut = result == SignOutResult.Removed;

        _settings.WebUsagePaths.Remove(accountKey);

        // The one line that actually stops this account's reads (see IsAccountDisconnected): every
        // source, not only the web session this method already tore down above - a local file or a
        // CLI call would otherwise keep being read for a provider that has no web session at all.
        GetOrCreateProviderSettings(accountKey).Disconnected = true;
        _settingsStore.RequestSave(_settings);

        if (_tilesById.TryGetValue(accountKey, out var tile))
        {
            var now = DateTimeOffset.Now;
            tile.Apply(new ProviderSnapshot(accountKey, [], null, SourceKind.None, now, null, ProviderStatus.NotSignedIn, null), now, keepLastValues: false);
            // The status file must not keep the numbers of an account that is no longer connected.
            _statusReadings[accountKey] = (ProviderStatus.NotSignedIn, [], null, null);
            // Nor may a chart refresh before the next read raise a forecast on its old numbers.
            _forecastInputs.Remove(accountKey);
            QueueStatusFile(now);
            // The sign-out deletes the Console folder too: its row must not offer a sign-out for it.
            RefreshConsoleSession(tile, accountKey);
            if (ProviderRegistry.BaseProviderId(accountKey) == "claude")
                tile.SetConsoleSignInExpired(false);
        }

        return signedOut;
    }

    /// <summary>The Settings.SignIn action: the opposite of the flag <see cref="SignOutAsync"/> sets - resumes every
    /// read for this account (web session, local file, or CLI, whichever it actually uses) and
    /// refreshes it right away rather than waiting for the next scheduled tick. A web-backed provider
    /// still needs its own <see cref="Views.WebSignInFlow"/> afterward when its session was deleted
    /// on sign-out; a local-login or CLI-backed one needs nothing further at all.</summary>
    public void Reconnect(string accountKey)
    {
        if (!IsLiveAccount(accountKey))
            return;

        GetOrCreateProviderSettings(accountKey).Disconnected = false;
        _settingsStore.RequestSave(_settings);
        _scheduler.RefreshNow(accountKey, _lifetimeCts.Token);
    }

    /// <summary>What the sign-in window's close does for the account it was opened for, the one place
    /// both entry points (a tile's button, the settings button) call. Only a sign-in that finished
    /// resumes the account's reads: until then a signed-out account stays unread, so no local source
    /// can put numbers or a chart on a tile whose sign-in the user is still in the middle of. A
    /// window closed part-way changes nothing for that account. Every account refreshes afterwards
    /// either way.</summary>
    public void CompleteSignIn(string accountKey, bool signedIn)
    {
        if (!IsLiveAccount(accountKey))
            return;

        if (signedIn)
        {
            // Marked first: the provider must know a sign-in finished before the read that
            // Reconnect starts, or that read would still be throttled to the old answer.
            MarkSignedIn(accountKey);
            Reconnect(accountKey);
            _ = ReadAgainAfterSignInAsync(accountKey);
        }

        RefreshNow();
    }

    /// <summary>The sign-in window of the account's Claude Console closed: the balance is read at once
    /// instead of at the next due time, also when the window closed without seeing the end of the
    /// sign-in - the session may already be there, and one read costs little.</summary>
    public void CompleteConsoleSignIn(string accountKey)
    {
        if (!IsLiveAccount(accountKey) || _providersByKey[accountKey] is not ClaudeProvider claude)
            return;

        if (_tilesById.TryGetValue(accountKey, out var tile))
            tile.HasConsoleSession = ConsoleProfileExists(accountKey);
        _ = claude.ReadApiCreditNowAsync();
    }

    /// <summary>How long after a finished sign-in a read that still says "not signed in" is tried
    /// once more: a fresh session can take a moment to reach the hidden reader.</summary>
    internal static readonly TimeSpan SignInFollowUpDelay = TimeSpan.FromSeconds(5);

    private async Task ReadAgainAfterSignInAsync(string accountKey)
    {
        try
        {
            await Task.Delay(SignInFollowUpDelay, _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!IsLiveAccount(accountKey) || IsAccountDisconnected(accountKey)
            || !_lastStatusById.TryGetValue(accountKey, out var status) || status == ProviderStatus.Ok)
            return;

        _logService?.LogInfo($"Provider '{accountKey}' still {status} {SignInFollowUpDelay.TotalSeconds:0} s after the sign-in, reading again.");
        _scheduler.RefreshNow(accountKey, _lifetimeCts.Token);
    }

    // Set while the app itself names an account, so SetAccountName does not take it for a rename.
    private bool _applyingAutoAccountName;

    /// <summary>Names a newly added account after its plan ("Max", shown after the provider name) on
    /// its first read that carries one, while <see cref="ProviderSettings.AccountNameIsAuto"/> is still
    /// set and the account has no name yet. A person's own name is never replaced.</summary>
    private void ApplyAutoAccountName(ProviderTileViewModel tile, ProviderSnapshot snapshot)
    {
        if (snapshot.Status != ProviderStatus.Ok || tile.HasOwnAccountName
            || PlanTier.Normalize(snapshot.PlanType) is not { Length: > 0 } plan)
            return;
        if (!_settings.Providers.TryGetValue(tile.ProviderId, out var providerSettings) || !providerSettings.AccountNameIsAuto)
            return;

        var taken = Tiles.Where(other => other != tile && other.RealProviderId == tile.RealProviderId).Select(other => other.AccountName);
        _applyingAutoAccountName = true;
        try
        {
            tile.AccountName = AutoAccountName(plan, taken);
        }
        finally
        {
            _applyingAutoAccountName = false;
        }
    }

    /// <summary>The plan text as a name, with " 2", " 3", ... added when another account of the same
    /// provider already carries it (case does not count), cut to the allowed length.</summary>
    internal static string AutoAccountName(string plan, IEnumerable<string> takenNames)
    {
        var taken = new HashSet<string>(takenNames, StringComparer.OrdinalIgnoreCase);
        var name = ProviderSettings.NormalizeAccountName(plan);
        for (var number = 2; taken.Contains(name); number++)
        {
            var suffix = $" {number}";
            var stem = ProviderSettings.NormalizeAccountName(plan);
            if (stem.Length + suffix.Length > ProviderSettings.MaxAccountNameLength)
                stem = stem[..(ProviderSettings.MaxAccountNameLength - suffix.Length)].TrimEnd();
            name = stem + suffix;
        }

        return name;
    }
}
