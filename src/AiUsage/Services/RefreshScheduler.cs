using AiUsage.Models;
using AiUsage.Providers;

namespace AiUsage.Services;

/// <summary>
/// Ticks every registered provider on its own schedule and reports each result the moment it
/// arrives. Never awaits a provider before starting the next one, so one
/// slow or hanging provider never delays another provider's tile or the caller.
/// </summary>
public sealed class RefreshScheduler
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(10);
    private const string TimeoutDetailKey = "State.Failed.Detail.Timeout";

    /// <summary>The pause before the one quiet retry of a read that timed out.</summary>
    internal static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(20);

    // A mutable list, not the IReadOnlyList the constructor still accepts: AddProvider/RemoveProvider
    // (the Settings.AddAccount and Settings.RemoveAccount actions) change it after
    // construction - every read and write of it happens under _gate, same as _state below.
    private readonly List<IUsageProvider> _providers;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, ProviderState> _state;
    private readonly TimeSpan _minFetchTimeout;
    private readonly TimeSpan _maxFetchTimeout;
    private readonly Action<string>? _log;
    private readonly Action<string> _logInfo;
    private readonly TimeSpan _retryDelay;

    // Every read and write of a ProviderState's fields (and of _baseInterval) takes this - Tick's
    // one-second timer reads them from the UI thread while RunOneAsync writes them from whichever
    // pool thread a provider's fetch happened to complete on, and TimeSpan/DateTimeOffset are
    // multi-field structs that can be seen half-written without a lock. FetchAsync itself is always
    // awaited, and SnapshotReady always raised, outside the lock - neither may ever hold it.
    private readonly object _gate = new();
    private TimeSpan _baseInterval;

    // Which tiles are hidden and whether the window shows, set by the most recent Tick/RefreshNow(all)
    // on the caller's (UI) thread - the delegate behind them reads view-model state only that thread
    // may touch - and read by RunOneAsync, often on a pool thread, to resolve the interval a finished
    // fetch schedules its next one at. The one-second timer keeps them practically current.
    private readonly Dictionary<string, bool> _hiddenByAccount = [];
    private bool _windowVisible = true;

    /// <summary>The fewest time between two reads while nobody can see the widget (zero = no floor), set by
    /// <see cref="SetNotVisibleFloor"/>. Only touched under <see cref="_gate"/>.</summary>
    private TimeSpan _notVisibleFloor = HiddenRefresh.FloorOf(HiddenRefresh.DefaultMinutes);

    /// <summary>Same remembered-per-tick pattern as <see cref="_hiddenByAccount"/>: which accounts
    /// the Settings.SignOut action has disconnected, read by <see cref="RunOneCoreAsync"/> to skip a fetch entirely
    /// rather than only lengthen its interval.</summary>
    private Func<string, bool>? _isDisconnected;

    // Power and pause state, owned by the caller and read under _gate. The power state is only ever
    // pushed in (SetPower), never polled here, so a test drives it with a plain value.
    private PowerState _power;
    private bool _saveEnergyOnBattery;

    // Diagnostics for a refresh that seems to stand still: the last tick, and the reason the network
    // was last held. Only touched under _gate.
    private DateTimeOffset? _lastTickAt;
    private string? _lastHoldReason;

    /// <summary>A gap between two ticks longer than this is logged: the timer normally ticks every
    /// second (every 30 s while nobody looks), so a longer one means the app was suspended or the UI
    /// thread blocked.</summary>
    private static readonly TimeSpan TickGapToLog = TimeSpan.FromMinutes(2);
    private DateTimeOffset? _pausedUntil;

    /// <summary>
    /// <paramref name="minFetchTimeout"/>/<paramref name="maxFetchTimeout"/> default to the real
    /// 60s/5min floor and cap; a test can inject a much shorter pair so a "provider never completes"
    /// scenario does not have to wait out 60 real seconds - the timeout itself always fires on
    /// the real clock (CancellationTokenSource has no fake-time hook), only the configured duration is
    /// test-controlled. <paramref name="log"/> receives one line for each subscriber that throws.
    /// </summary>
    public RefreshScheduler(IReadOnlyList<IUsageProvider> providers, TimeSpan baseInterval, TimeProvider? timeProvider = null,
        TimeSpan? minFetchTimeout = null, TimeSpan? maxFetchTimeout = null, Action<string>? log = null,
        TimeSpan? retryDelay = null, Action<string>? logInfo = null)
    {
        _log = log;
        _retryDelay = retryDelay ?? DefaultRetryDelay;
        _logInfo = logInfo ?? (line => LogService.Shared.LogInfo(line));
        _providers = providers.ToList();
        _baseInterval = baseInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _minFetchTimeout = minFetchTimeout ?? TimeSpan.FromSeconds(60);
        _maxFetchTimeout = maxFetchTimeout ?? TimeSpan.FromMinutes(5);

        var now = _timeProvider.GetUtcNow();
        _state = _providers.ToDictionary(p => p.AccountKey,
            p => new ProviderState(ResolveInterval(baseInterval, p.MinRefreshInterval, isHidden: false, windowVisible: true), now));
    }

    /// <summary>Adds a provider that did not exist when this scheduler was built (the
    /// Settings.AddAccount action) - due for its first fetch immediately, same as any provider at
    /// construction.</summary>
    internal void AddProvider(IUsageProvider provider)
    {
        lock (_gate)
        {
            _providers.Add(provider);
            _state[provider.AccountKey] = new ProviderState(ResolveIntervalLocked(provider), _timeProvider.GetUtcNow());
        }
    }

    /// <summary>Removes a provider whose account was just removed (the Settings.RemoveAccount
    /// action) - it is simply never scheduled again afterward. Safe even while its fetch is still
    /// in flight: that fetch still runs to completion and still raises <see cref="FetchStarted"/>/
    /// <see cref="SnapshotReady"/> once more for it (every subscriber already tolerates an id it no
    /// longer knows, see <see cref="ViewModels.MainViewModel.IsTileHidden"/>).</summary>
    internal void RemoveProvider(string accountKey)
    {
        lock (_gate)
        {
            _providers.RemoveAll(p => p.AccountKey == accountKey);
            _state.Remove(accountKey);
        }
    }

    /// <summary>Tells one account's provider that a sign-in just finished (see <see
    /// cref="IUsageProvider.SignInCompleted"/>).</summary>
    internal void SignInCompleted(string accountKey)
    {
        IUsageProvider? provider;
        lock (_gate)
            provider = _providers.Find(p => p.AccountKey == accountKey);
        provider?.SignInCompleted();
    }

    /// <summary>Raised once per provider as soon as that provider's own fetch completes.</summary>
    public event Action<ProviderSnapshot>? SnapshotReady;

    /// <summary>Raised for a provider the instant its own fetch actually starts - before the await, so
    /// a caller can show "this one is working" immediately instead of waiting for the result. Not
    /// marshalled onto any particular thread here, same as <see cref="SnapshotReady"/> - a subscriber
    /// that needs the UI thread does its own dispatching.</summary>
    public event Action<string>? FetchStarted;

    /// <summary>Raised instead of <see cref="SnapshotReady"/> when the owner cancelled a fetch on
    /// purpose (<see cref="CancelProvider"/>): the attempt is over, but no reading comes out of it, so a
    /// caller that showed "working" at <see cref="FetchStarted"/> must end it here.</summary>
    public event Action<string>? FetchEnded;

    /// <summary>
    /// Changes the base interval the Settings window's refresh interval slider controls.
    /// Takes effect from each provider's next completed fetch onward (<see cref="RunOneAsync"/> reads
    /// <see cref="_baseInterval"/> fresh every time) - a provider already waiting keeps its current
    /// wait rather than being retroactively rescheduled.
    /// </summary>
    public void UpdateBaseInterval(TimeSpan interval)
    {
        lock (_gate)
            _baseInterval = interval;
    }

    /// <summary>The "when AI-Usage is not visible" setting: while nobody can see the widget a source is read
    /// at most this often (never faster than its normal pace); zero keeps the normal pace. Reads already
    /// waiting keep their wait until they complete, or until the widget's visibility changes.</summary>
    public void SetNotVisibleFloor(TimeSpan floor)
    {
        lock (_gate)
            _notVisibleFloor = floor < TimeSpan.Zero ? TimeSpan.Zero : floor;
    }

    /// <summary>Tells the scheduler what the machine's power looks like. The interval change shows from
    /// each provider's next completed fetch; the energy-saver skip applies at once.</summary>
    public void SetPower(PowerState power)
    {
        lock (_gate)
            _power = power;
    }

    /// <summary>The "save energy on battery" setting: on battery the intervals double, and while the
    /// energy saver is on only local sources are read.</summary>
    public void SetSaveEnergyOnBattery(bool enabled)
    {
        lock (_gate)
            _saveEnergyOnBattery = enabled;
    }

    /// <summary>Stops every fetch that uses the network for <paramref name="duration"/>, counted from
    /// now; local files keep updating. Returns the moment the pause ends. Not remembered across
    /// restarts.</summary>
    public DateTimeOffset PauseFor(TimeSpan duration)
    {
        lock (_gate)
        {
            var until = _timeProvider.GetUtcNow() + duration;
            _pausedUntil = until;
            return until;
        }
    }

    /// <summary>Ends a pause early.</summary>
    public void Resume()
    {
        lock (_gate)
            _pausedUntil = null;
    }

    /// <summary>When the running pause ends, or null when none runs (an expired one counts as over).</summary>
    public DateTimeOffset? PausedUntil
    {
        get
        {
            lock (_gate)
                return PausedUntilLocked(_timeProvider.GetUtcNow());
        }
    }

    /// <summary>Caller must already hold <see cref="_gate"/>.</summary>
    private DateTimeOffset? PausedUntilLocked(DateTimeOffset now) => _pausedUntil is { } until && now < until ? until : null;

    /// <summary>
    /// Starts every due, not-already-running provider in parallel - a hidden tile or a closed window
    /// never skips a provider outright, they only ever lengthen its interval (see <see
    /// cref="ResolveInterval"/>), so history stays continuous. Returns the tasks it just started so a
    /// caller (or a test) can await them explicitly; ignoring the return value is fine - each task
    /// reports itself via <see cref="SnapshotReady"/> regardless.
    /// </summary>
    public IReadOnlyList<Task> Tick(Func<string, bool>? isHidden = null, bool windowVisible = true,
        Func<string, bool>? isDisconnected = null, CancellationToken ct = default) =>
        TickCore(isHidden, windowVisible, isDisconnected, ignoreNetworkSkip: false, ct);

    private List<Task> TickCore(Func<string, bool>? isHidden, bool windowVisible,
        Func<string, bool>? isDisconnected, bool ignoreNetworkSkip, CancellationToken ct)
    {
        List<IUsageProvider> due;
        bool holdNetwork;
        List<string>? notes;
        lock (_gate)
        {
            // Remembered for RunOneAsync (including a later single-provider RefreshNow, which has no
            // fresher answer of its own) - see the fields' own doc comment. Refilled in place: this
            // runs every second.
            _hiddenByAccount.Clear();
            if (isHidden is not null)
            {
                foreach (var provider in _providers)
                    _hiddenByAccount[provider.AccountKey] = isHidden(provider.AccountKey);
            }
            var visibilityChanged = _windowVisible != windowVisible;
            _windowVisible = windowVisible;
            _isDisconnected = isDisconnected;

            // The due check and the InFlight claim happen inside the same lock acquisition - two
            // callers arriving together (the one-second timer and a manual refresh, say) must never
            // both see a provider as due and both start it.
            var now = _timeProvider.GetUtcNow();
            if (visibilityChanged)
                ApplyVisibilityChangeLocked(windowVisible);
            due = _providers.FindAll(p => IsDueLocked(p, now, ignoreNetworkSkip));
            notes = DiagnoseLocked(now, due, ignoreNetworkSkip);
            if (visibilityChanged)
                (notes ??= []).Insert(0, VisibilityNoteLocked(windowVisible));
            foreach (var provider in due)
            {
                var claimed = _state[provider.AccountKey];
                claimed.InFlight = true;
                claimed.InFlightSince = now;
                claimed.LongReadLogged = false;
            }

            // While the network is held back, a provider only runs because its last reading was
            // local: its fetch must leave out any network part (see FetchContext).
            holdNetwork = !ignoreNetworkSkip && NetworkIsOffLocked(now);
        }

        if (notes is not null)
        {
            foreach (var note in notes)
                _logInfo(note);
        }

        return due.ConvertAll(provider => RunOneAsync(provider, holdNetwork, ct));
    }

    /// <summary>The widget just became visible or invisible: re-times every waiting provider once, so the new
    /// pace shows at once instead of only after its next read. Hidden: a wait grows to the slower pace, counted
    /// from the last completed read. Visible again: a provider whose last read is older than its normal pace
    /// becomes due now (one that backed off after a failure keeps its backoff, capped at <see cref="MaxBackoff"/>). Caller must already hold <see
    /// cref="_gate"/>.</summary>
    private void ApplyVisibilityChangeLocked(bool visible)
    {
        foreach (var provider in _providers)
        {
            var state = _state[provider.AccountKey];
            if (state.InFlight || state.LastCompletedAt is not { } completed)
                continue;

            var resolved = ResolveIntervalLocked(provider);
            if (visible)
            {
                // A failing provider keeps its backoff, but no longer than the backoff cap: the slower
                // hidden pace it may have taken on while hidden must not outlast the widget showing again.
                state.CurrentInterval = state.BackedOff ? Max(resolved, Min(state.CurrentInterval, MaxBackoff)) : resolved;
                if (completed + state.CurrentInterval < state.NextDueAt)
                    state.NextDueAt = completed + state.CurrentInterval;
            }
            else
            {
                if (resolved > state.CurrentInterval)
                    state.CurrentInterval = resolved;
                if (completed + state.CurrentInterval > state.NextDueAt)
                    state.NextDueAt = completed + state.CurrentInterval;
            }
        }
    }

    /// <summary>The one log line for a change of the widget's visibility. Caller must already hold <see
    /// cref="_gate"/>.</summary>
    private string VisibilityNoteLocked(bool visible)
    {
        if (visible)
            return "Refresh: widget visible again";
        return _notVisibleFloor > TimeSpan.Zero
            ? $"Refresh: widget not visible, reads every {(int)_notVisibleFloor.TotalMinutes} min"
            : "Refresh: widget not visible, reads keep the normal pace";
    }

    /// <summary>The lines that would explain a refresh that seems to stand still, each once per
    /// occurrence: a long gap between ticks, a read that runs far past its timeout, and the network
    /// being held while providers are due (once per change of the reason). Caller must already hold
    /// <see cref="_gate"/>; the lines are logged after it is released.</summary>
    private List<string>? DiagnoseLocked(DateTimeOffset now, List<IUsageProvider> due, bool ignoreNetworkSkip)
    {
        List<string>? notes = null;

        if (_lastTickAt is { } last && now - last > TickGapToLog)
            (notes ??= []).Add($"Refresh tick: {(int)(now - last).TotalMinutes} min without a tick, the timer resumed");
        _lastTickAt = now;

        foreach (var provider in _providers)
        {
            var state = _state[provider.AccountKey];
            if (state.InFlight && !state.LongReadLogged && now - state.InFlightSince > _maxFetchTimeout + TimeSpan.FromMinutes(1))
            {
                state.LongReadLogged = true;
                (notes ??= []).Add($"Provider '{provider.AccountKey}': a read has been running for {(int)(now - state.InFlightSince).TotalMinutes} min, past its timeout");
            }
        }

        // A manual refresh reads past the hold, and a tick with nothing due says nothing about it: the
        // hold only counts as over once the network is no longer held back.
        var holdReason = _lastHoldReason;
        if (!NetworkIsOffLocked(now))
            holdReason = null;
        else if (!ignoreNetworkSkip
            && _providers.Any(p => !due.Contains(p) && !_state[p.AccountKey].InFlight && now >= _state[p.AccountKey].NextDueAt))
            holdReason = PausedUntilLocked(now) is not null ? "paused" : "energy saver";

        if (holdReason != _lastHoldReason)
        {
            (notes ??= []).Add(holdReason is not null
                ? $"Refresh: network reads are held while due ({holdReason})"
                : "Refresh: network reads are no longer held");
            _lastHoldReason = holdReason;
        }

        return notes;
    }

    /// <summary>
    /// Forces every not-already-running provider to fetch now, bypassing its remaining wait once
    /// (F5 / tray "refresh now"). Normal per-provider scheduling resumes
    /// right after this fetch completes.
    /// </summary>
    public IReadOnlyList<Task> RefreshNow(Func<string, bool>? isHidden = null, bool windowVisible = true,
        Func<string, bool>? isDisconnected = null, CancellationToken ct = default)
    {
        List<CancellationTokenSource> waits = [];
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            foreach (var state in _state.Values)
            {
                if (!state.InFlight)
                    state.NextDueAt = now;
                else if (state.RetryWait is { } wait)
                    waits.Add(wait);
            }
        }
        // A provider that only waits for its quiet retry retries now.
        CancelWaits(waits);
        // A manual refresh is a fetch the person asked for: it reads every source once, even
        // while paused or on the energy saver, and leaves both in place.
        return TickCore(isHidden, windowVisible, isDisconnected, ignoreNetworkSkip: true, ct);
    }

    /// <summary>
    /// The network came back: every provider whose last attempt failed for lack of a connection is
    /// read again right away with its backoff cleared, instead of waiting out a wait that was
    /// stretched while the machine was offline. Providers that failed for another reason, or read
    /// fine, keep their schedule. A pause or the energy saver still holds the fetch back.
    /// </summary>
    public IReadOnlyList<Task> RefreshNetworkFailed(Func<string, bool>? isHidden = null, bool windowVisible = true,
        Func<string, bool>? isDisconnected = null, CancellationToken ct = default)
    {
        List<CancellationTokenSource> waits = [];
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            foreach (var provider in _providers)
            {
                var state = _state[provider.AccountKey];
                if (state.InFlight)
                {
                    // Waiting for its quiet retry: the connection is back, so retry now.
                    if (state.RetryWait is { } wait)
                        waits.Add(wait);
                    continue;
                }
                if (state.LastFailureKind != FailureKind.Network)
                    continue;
                state.NextDueAt = now;
                state.CurrentInterval = ResolveIntervalLocked(provider);
            }
        }
        CancelWaits(waits);
        return TickCore(isHidden, windowVisible, isDisconnected, ignoreNetworkSkip: false, ct);
    }

    /// <summary>
    /// Forces exactly one provider to fetch now, bypassing its remaining wait once - including its own
    /// web floor - without touching any other provider's schedule. An unknown id is a no-op, never an
    /// exception; so is an in-flight one, except that a provider waiting for its quiet retry retries
    /// at once.
    /// </summary>
    public IReadOnlyList<Task> RefreshNow(string providerId, CancellationToken ct = default)
    {
        IUsageProvider? provider;
        CancellationTokenSource? wait;
        lock (_gate)
        {
            if (!_state.TryGetValue(providerId, out var state))
                return [];
            wait = state.InFlight ? state.RetryWait : null;
            provider = _providers.FirstOrDefault(p => p.AccountKey == providerId);
            if (state.InFlight || provider is null)
                provider = null;
            else
            {
                state.NextDueAt = _timeProvider.GetUtcNow();
                state.InFlight = true;
                state.InFlightSince = state.NextDueAt;
                state.LongReadLogged = false;
            }
        }
        if (provider is null)
        {
            CancelWait(wait);
            return [];
        }
        return [RunOneAsync(provider, holdNetwork: false, ct)];
    }

    /// <summary>Ends the pause before a quiet retry early; the run itself keeps going. Never called
    /// under the lock: cancelling can run the waiting code inline.</summary>
    private static void CancelWait(CancellationTokenSource? wait)
    {
        try
        {
            wait?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The wait ended on its own just before.
        }
    }

    private static void CancelWaits(List<CancellationTokenSource> waits)
    {
        foreach (var wait in waits)
            CancelWait(wait);
    }

    /// <summary>
    /// Cancels whichever fetch is currently in flight for one provider (sign-out: the browser
    /// profile folder it reads from must not be deleted out from under a still-running fetch) and
    /// waits for that fetch's own RunOneAsync to actually finish - not merely for the cancellation
    /// to be requested - before returning. A provider with nothing in flight returns immediately.
    /// </summary>
    internal async Task CancelProvider(string providerId)
    {
        CancellationTokenSource? cancellation;
        Task? running;
        lock (_gate)
        {
            if (!_state.TryGetValue(providerId, out var state))
                return;
            cancellation = state.RunCancellation;
            running = state.RunningTask;
            // Tells the running attempt this cancellation is the owner's, not a timeout.
            if (cancellation is not null)
                state.CancelledByOwner = true;
        }
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The fetch finished and disposed its token source between the lookup above and here -
            // nothing left to cancel.
        }
        if (running is not null)
        {
            try
            {
                await running;
            }
            catch
            {
                // RunOneAsync already turns every failure (including this cancellation) into a
                // reported Failed/NotSignedIn snapshot and never actually lets an exception escape
                // its own Task - this catch is defence in depth only.
            }
        }
    }

    /// <summary>Caller must already hold <see cref="_gate"/>.</summary>
    private bool IsDueLocked(IUsageProvider provider, DateTimeOffset now, bool ignoreNetworkSkip = false)
    {
        var state = _state[provider.AccountKey];
        // The due time is a wall-clock instant: after the clock moved back it can lie far beyond one
        // interval, so it is pulled in to the latest a fetch may wait from now.
        if (state.NextDueAt > now + state.CurrentInterval)
            state.NextDueAt = now + state.CurrentInterval;
        if (state.InFlight || now < state.NextDueAt)
            return false;
        // A skipped provider keeps its past due time, so it is fetched on the first tick after the
        // pause or the energy saver ends.
        return ignoreNetworkSkip || !NetworkIsOffLocked(now) || (provider.HasLocalSource && IsLocalSource(state));
    }

    /// <summary>Whether fetches that use the network are held back right now (a pause is running, or
    /// the energy saver is on and the setting asks to honour it). The downloads outside the provider
    /// reads (price lists, update check) follow this too.</summary>
    public bool NetworkIsOff()
    {
        lock (_gate)
            return NetworkIsOffLocked(_timeProvider.GetUtcNow());
    }

    /// <summary>Whether fetches that use the network are held back right now: a pause is running, or
    /// the energy saver is on and the setting asks to honour it. Caller must already hold <see
    /// cref="_gate"/>.</summary>
    private bool NetworkIsOffLocked(DateTimeOffset now) =>
        PausedUntilLocked(now) is not null || (_saveEnergyOnBattery && _power.EnergySaver);

    /// <summary>Local means the provider's last real reading came from a file or a database. A provider
    /// that has not delivered one yet counts as local, so it is fetched once to find out.</summary>
    private static bool IsLocalSource(ProviderState state) =>
        state.LastSource is null or SourceKind.LocalFile or SourceKind.LocalDatabase;

    /// <summary>CancelProvider stopped this attempt on purpose: report no reading and keep the
    /// interval (the owner is about to change or remove the account), but tell the subscribers the
    /// attempt is over, unless they were already told so (a cancel during the retry pause).</summary>
    private void EndOwnerCancelled(IUsageProvider provider, ProviderState state, bool fetchOpen = true)
    {
        lock (_gate)
            state.NextDueAt = _timeProvider.GetUtcNow() + state.CurrentInterval;
        if (fetchOpen)
            RaiseFetchEnded(provider.AccountKey);
    }

    private bool OwnerCancelled(ProviderState state)
    {
        lock (_gate)
            return state.CancelledByOwner;
    }

    private async Task RunOneAsync(IUsageProvider provider, bool holdNetwork, CancellationToken ct)
    {
        ProviderState? state;
        lock (_gate)
        {
            // RemoveProvider may have dropped this provider between the claim and this point.
            if (!_state.TryGetValue(provider.AccountKey, out state))
                return;
        }
        var attemptStartedAt = _timeProvider.GetUtcNow();
        var runTask = RunOneCoreAsync(provider, state, attemptStartedAt, holdNetwork, ct);
        lock (_gate)
            state.RunningTask = runTask;
        try
        {
            await runTask;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(state.RunningTask, runTask))
                    state.RunningTask = null;
            }
        }
    }

    private async Task RunOneCoreAsync(
        IUsageProvider provider, ProviderState state, DateTimeOffset attemptStartedAt, bool holdNetwork, CancellationToken ct)
    {
        // Disposed by hand in the finally below rather than with "using": when the caller's token is
        // cancelled synchronously, the WaitAsync continuation can run inline and reach this method's
        // end before the linked cancellation has been passed on - a "using" disposal at that point
        // unregistered the link, and the provider's own token was never cancelled at all.
        var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Published at once: a cancel from the owner that lands while the fetch is still being announced
        // must find this run.
        lock (_gate)
        {
            state.RunCancellation = runCts;
            state.CancelledByOwner = false;
        }

        // True between FetchStarted and the event that ends it (SnapshotReady or FetchEnded), so a
        // run the caller's token cuts short still ends what it started.
        var fetchOpen = false;
        try
        {
            // A disconnected account (the Settings.SignOut action) is read through no source at all - not
            // the web session, not a local file, not a CLI call - so this returns before even raising
            // FetchStarted, which would otherwise show the tile's spinner for a fetch that never runs.
            if (_isDisconnected?.Invoke(provider.AccountKey) == true)
            {
                lock (_gate)
                {
                    state.CurrentInterval = ResolveIntervalLocked(provider);
                    state.NextDueAt = _timeProvider.GetUtcNow() + state.CurrentInterval;
                }
                RaiseSnapshotReady(new ProviderSnapshot(provider.AccountKey, [], null, SourceKind.None,
                    attemptStartedAt, null, ProviderStatus.NotSignedIn, null));
                return;
            }

            RaiseFetchStarted(provider.AccountKey);
            fetchOpen = true;

            TimeSpan baseForTimeout;
            lock (_gate)
                baseForTimeout = ResolveIntervalLocked(provider);
            var timeout = Clamp(baseForTimeout * 2, _minFetchTimeout, _maxFetchTimeout);

            // Watches this read, retry included, for change notes, up to and including ReportReadChanges.
            using var readScope = ReadChangeLog.BeginReadScope();
            var attemptClock = _timeProvider.GetTimestamp();
            var snapshot = await FetchAttemptAsync(provider, attemptStartedAt, holdNetwork, timeout, runCts, state, ct);
            if (snapshot is not null && IsWorthARetry(snapshot))
            {
                // A timeout or a server's own error (503 and the like) is usually gone a moment later: the tile keeps its last
                // numbers (nothing is reported yet) and the same source is read once more. Only a second
                // failure in a row is shown. The pause runs under the same cancellation an owner can use.
                _logInfo($"Provider '{provider.AccountKey}': read failed ({snapshot.Error?.Kind}) after "
                    + $"{(long)_timeProvider.GetElapsedTime(attemptClock).TotalMilliseconds} ms, "
                    + $"last source {state.LastSource?.ToString() ?? "none"}, retrying once in {(int)_retryDelay.TotalSeconds} s.");
                // The tile shows no working state while it only waits; it comes back with the retry.
                fetchOpen = false;
                RaiseFetchEnded(provider.AccountKey);
                // The pause has its own token, so a refresh the person asks for can end it early
                // without cancelling the run.
                using var retryWait = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                lock (_gate)
                    state.RetryWait = retryWait;
                try
                {
                    await Task.Delay(_retryDelay, _timeProvider, retryWait.Token);
                }
                catch (OperationCanceledException) when (!runCts.IsCancellationRequested && retryWait.IsCancellationRequested)
                {
                    // Cut short: the retry starts now.
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && OwnerCancelled(state))
                {
                    EndOwnerCancelled(provider, state, fetchOpen: false);
                    return;
                }
                finally
                {
                    lock (_gate)
                        state.RetryWait = null;
                }

                RaiseFetchStarted(provider.AccountKey);
                fetchOpen = true;
                attemptClock = _timeProvider.GetTimestamp();
                // The retry is its own attempt: a failure it ends in is stamped with its own start.
                snapshot = await FetchAttemptAsync(provider, _timeProvider.GetUtcNow(), holdNetwork, timeout, runCts, state, ct);
                if (snapshot is not null && snapshot.Status == ProviderStatus.Failed)
                    _logInfo($"Provider '{provider.AccountKey}': retry failed too ({snapshot.Error?.Kind}) after "
                        + $"{(long)_timeProvider.GetElapsedTime(attemptClock).TotalMilliseconds} ms, reporting the failure.");
            }

            if (snapshot is null)
            {
                fetchOpen = false;
                EndOwnerCancelled(provider, state);
                return;
            }

            // A provider that swallowed the owner's cancellation and answered with a failure must not
            // be reported or backed off either: the answer belongs to an attempt that was abandoned.
            if (!ct.IsCancellationRequested && OwnerCancelled(state))
            {
                fetchOpen = false;
                EndOwnerCancelled(provider, state);
                return;
            }

            lock (_gate)
            {
                var baseForProvider = ResolveIntervalLocked(provider);
                // A shown timeout was already retried once, so the next try follows
                // the provider's normal cadence; any other failure keeps backing off.
                var backingOff = snapshot.Status == ProviderStatus.Failed && !IsTransientFailure(snapshot);
                state.CurrentInterval = backingOff
                    ? Max(baseForProvider, Min(state.CurrentInterval * 2, MaxBackoff))
                    : baseForProvider;
                state.BackedOff = backingOff && state.CurrentInterval > baseForProvider;
                state.LastCompletedAt = _timeProvider.GetUtcNow();
                // From completion, not attemptStartedAt: a fetch that itself took longer than its
                // own interval must not be immediately due again the moment it finishes.
                state.NextDueAt = _timeProvider.GetUtcNow() + state.CurrentInterval;
                // A failure carries no source; the last real one stays the answer.
                if (snapshot.SourceKind != SourceKind.None)
                    state.LastSource = snapshot.SourceKind;
                state.LastFailureKind = snapshot.Status == ProviderStatus.Failed ? snapshot.Error?.Kind : null;
            }

            ReportReadChanges(provider.DisplayName, snapshot);
            fetchOpen = false;
            RaiseSnapshotReady(snapshot with { ReadChanged = readScope.Noted });
        }
        finally
        {
            // Always clears, even if FetchAsync's own cancellation propagates past the catch above -
            // otherwise this provider would never be considered due again for the rest of the run.
            lock (_gate)
            {
                state.InFlight = false;
                state.RunCancellation = null;
            }

            // Whatever is still running under this run (an abandoned attempt, or one the
            // caller cancelled) is told to stop before the source goes away.
            runCts.Cancel();
            runCts.Dispose();

            if (fetchOpen)
                RaiseFetchEnded(provider.AccountKey);
        }
    }

    /// <summary>The checks every provider's snapshot passes on its way out, present and future ones
    /// alike: the address no longer exists, an answer that reads as a success yet holds no window, an
    /// answer that arrived but could not be read. Each is one change line in the log (see
    /// <see cref="ReadChangeLog"/>); network failures, timeouts, rate limits, a signed-out session
    /// and a held fetch never match any of them.</summary>
    internal static void ReportReadChanges(string providerName, ProviderSnapshot snapshot)
    {
        if (snapshot.Error is { Kind: FailureKind.EndpointMoved } moved)
            ReadChangeLog.ReportGeneral(providerName,
                $"the usage address no longer answers (HTTP {(moved.HttpStatus is { } status ? status.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown")}); the endpoint has probably moved.");
        else if (snapshot.UnreadableAnswer)
            ReadChangeLog.ReportGeneral(providerName,
                "the answer arrived but nothing in it could be read; its shape has probably changed.");
        else if (snapshot.Status == ProviderStatus.Ok && snapshot.Windows.Count == 0)
            ReadChangeLog.ReportGeneral(providerName,
                "the read counts as successful but the answer holds no usage window; its shape has probably changed.");
    }

    /// <summary>A failure that is worth one quiet retry: no answer in time, or the server answered with
    /// a 5xx of its own (overloaded, briefly unavailable). A lost connection (Network) is left to its own
    /// recovery, which reads the failed providers again once the network is back.</summary>
    private static bool IsWorthARetry(ProviderSnapshot snapshot) =>
        IsTransientFailure(snapshot)
        || snapshot.Status == ProviderStatus.Failed && snapshot.Error?.Kind == FailureKind.ServerError;

    /// <summary>A timeout: once retried and still shown, the next try follows the normal cadence.</summary>
    private static bool IsTransientFailure(ProviderSnapshot snapshot) =>
        snapshot.Status == ProviderStatus.Failed && snapshot.Error?.Kind == FailureKind.Timeout;

    /// <summary>One read of the provider under its own timeout. Null when the owner cancelled it; the
    /// caller's own cancellation propagates.</summary>
    private async Task<ProviderSnapshot?> FetchAttemptAsync(
        IUsageProvider provider, DateTimeOffset attemptStartedAt, bool holdNetwork, TimeSpan timeout,
        CancellationTokenSource runCts, ProviderState state, CancellationToken ct)
    {
        var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
        attemptCts.CancelAfter(timeout);
        Task<ProviderSnapshot>? fetchTask = null;
        try
        {
            // The timeout is enforced here, by the caller, rather than relying solely on the
            // provider observing attemptCts.Token - a provider whose returned task never
            // completes (and never checks its token) would otherwise hang this await forever,
            // leaving InFlight stuck and the provider never due again.
            //
            // Most providers do real synchronous work (a directory walk, reading session files)
            // before their first await, which would otherwise run on this method's own caller -
            // the UI thread's dispatcher timer. Starting the fetch on the thread pool keeps that
            // off the UI thread. The one provider that must not move is the web-session-backed
            // one: it already marshals its own work and expects to start on the calling thread.
            using (holdNetwork ? FetchContext.HoldNetwork() : null)
            {
                fetchTask = provider.RunsOnUiThread
                    ? provider.FetchAsync(attemptCts.Token)
                    : Task.Run(() => provider.FetchAsync(attemptCts.Token), attemptCts.Token);
            }
            return await fetchTask.WaitAsync(timeout, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && OwnerCancelled(state))
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our own timeout fired (the caller's own token was not cancelled) - a provider
            // whose fetch never completes must still free itself up for the next attempt instead
            // of staying InFlight forever.
            return new ProviderSnapshot(provider.AccountKey, [], null, SourceKind.None, attemptStartedAt, null,
                ProviderStatus.Failed, FailedError(TimeoutDetailKey, kind: FailureKind.Timeout));
        }
        catch (TimeoutException)
        {
            // WaitAsync's own timeout fired because the provider's task is still running and
            // ignored attemptCts.Token entirely. The task is abandoned here - observe its
            // eventual fault (if any) so it never surfaces as an unobserved task exception.
            _ = fetchTask?.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return new ProviderSnapshot(provider.AccountKey, [], null, SourceKind.None, attemptStartedAt, null,
                ProviderStatus.Failed, FailedError(TimeoutDetailKey, kind: FailureKind.Timeout));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // FetchAsync's contract is "never throws" - this is defence in depth against a violation.
            return new ProviderSnapshot(provider.AccountKey, [], null, SourceKind.None, attemptStartedAt, null,
                ProviderStatus.Failed, ex switch
                {
                    System.Net.Http.HttpRequestException { StatusCode: { } status } =>
                        FailedError(
                            "State.Failed.Detail.Http", ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ProviderError.KindForStatus((int)status), (int)status),
                    System.Net.Http.HttpRequestException => FailedError("State.Failed.Detail.Network", kind: FailureKind.Network),
                    _ => FailedError(),
                });
        }
        finally
        {
            // Whatever is still running under this token (an abandoned, timed-out fetch) is told to
            // stop before the source goes away.
            attemptCts.Cancel();
            attemptCts.Dispose();
        }
    }

    // The one point every provider's snapshot passes before tile, tray and history.
    private void RaiseSnapshotReady(ProviderSnapshot snapshot)
    {
        var carried = ProviderSnapshots.CarryWeeklyLimit(snapshot);
        RaiseEach(SnapshotReady, handler => handler(carried));
    }

    private void RaiseFetchStarted(string accountKey) => RaiseEach(FetchStarted, handler => handler(accountKey));

    private void RaiseFetchEnded(string accountKey) => RaiseEach(FetchEnded, handler => handler(accountKey));

    /// <summary>Calls each subscriber on its own: one that throws is logged and neither skips the
    /// others nor loses the snapshot or the fetch it was told about.</summary>
    private void RaiseEach<T>(T? handlers, Action<T> invoke) where T : Delegate
    {
        if (handlers is null)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                invoke((T)(object)handler);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log?.Invoke($"A refresh subscriber failed ({ex.GetType().Name}): {PathSanitizer.Sanitize(ex.Message)}");
            }
        }
    }

    /// <summary>How long this provider waits between reads right now (its resolved interval, or the
    /// backed-off one after failures); null for an unknown id.</summary>
    internal TimeSpan? CurrentIntervalOf(string accountKey)
    {
        lock (_gate)
            return _state.TryGetValue(accountKey, out var state) ? state.CurrentInterval : null;
    }

    /// <summary>How long this account waits between reads by the shared rule (<see
    /// cref="ResolveInterval"/>), without the backoff after failures; null for an unknown id.</summary>
    internal TimeSpan? ResolvedIntervalOf(string accountKey)
    {
        lock (_gate)
            return _providers.Find(p => p.AccountKey == accountKey) is { } provider ? ResolveIntervalLocked(provider) : null;
    }

    /// <summary>Caller must already hold <see cref="_gate"/>.</summary>
    private TimeSpan ResolveIntervalLocked(IUsageProvider provider) =>
        ResolveInterval(_baseInterval, provider.MinRefreshInterval, _hiddenByAccount.GetValueOrDefault(provider.AccountKey), _windowVisible,
            onBattery: _saveEnergyOnBattery && _power.OnBattery, notVisibleFloor: _notVisibleFloor);

    /// <summary>
    /// One shared rule for how long to wait before the next fetch, applied in order, each step only
    /// ever lengthening the wait: the base interval (Settings' slider) - a provider's own floor, e.g.
    /// the Claude web session's 5 min minimum - at least <paramref name="notVisibleFloor"/> (the "when AI-Usage
    /// is not visible" setting, none when zero) once nobody can see the widget - at least 15 min once the
    /// provider's own tile is hidden. A hidden, out-of-sight provider with a 5-minute floor lands on 15 min,
    /// not 5+5+15 - the rules raise a shared floor, they never add up. On battery (with the saving enabled)
    /// the result is then doubled.
    /// </summary>
    internal static TimeSpan ResolveInterval(TimeSpan baseInterval, TimeSpan? providerFloor, bool isHidden, bool windowVisible,
        bool onBattery = false, TimeSpan notVisibleFloor = default)
    {
        var interval = baseInterval;
        if (providerFloor is { } floor && floor > interval)
            interval = floor;
        if (!windowVisible && interval < notVisibleFloor)
            interval = notVisibleFloor;
        if (isHidden && interval < TimeSpan.FromMinutes(15))
            interval = TimeSpan.FromMinutes(15);
        return onBattery ? interval * 2 : interval;
    }

    /// <summary>The error of a read the scheduler itself gave up on: the generic failed wording, the
    /// retry action, and the cause and its kind when known.</summary>
    private static ProviderError FailedError(
        string? detailKey = null, string? detailArg = null, FailureKind kind = FailureKind.Other, int? httpStatus = null) =>
        new("Status_Failed_Reason", "Action_Retry", detailKey, detailArg, kind, httpStatus);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;

    private sealed class ProviderState(TimeSpan initialInterval, DateTimeOffset dueAt)
    {
        public TimeSpan CurrentInterval = initialInterval;
        public DateTimeOffset NextDueAt = dueAt;
        public bool InFlight;

        // When the running attempt was claimed, and whether its overlong run is already logged.
        public DateTimeOffset InFlightSince;
        public bool LongReadLogged;

        // The source of the last reading that had one; null until the first.
        public SourceKind? LastSource;

        // When the last attempt completed with an answer (a failure counts); null until the first.
        public DateTimeOffset? LastCompletedAt;

        // The wait is stretched beyond its normal length because the last attempts failed.
        public bool BackedOff;

        // Why the last attempt failed; null when it did not fail.
        public FailureKind? LastFailureKind;

        // Both set at the start of RunOneAsync/RunOneCoreAsync and cleared once that same attempt
        // finishes - CancelProvider reads them to cancel and wait for whichever attempt is currently
        // running, without either RunOneAsync or CancelProvider ever holding _gate across an await.
        public CancellationTokenSource? RunCancellation;
        public Task? RunningTask;

        // The pause before the quiet retry, while one is running; a user refresh cancels it (not the
        // run) so the retry starts at once.
        public CancellationTokenSource? RetryWait;

        // Set by CancelProvider, reset when the next attempt starts.
        public bool CancelledByOwner;
    }
}
