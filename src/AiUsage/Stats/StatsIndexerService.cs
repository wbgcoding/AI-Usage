using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;

namespace AiUsage.Stats;

/// <summary>
/// Runs <see cref="StatsIndexer.IndexOnce"/> on its own low priority background thread, so a first
/// walk over years of session logs never competes with the UI thread for CPU time. One instance per
/// running app: a <see cref="StartInBackground"/> call while a walk is already running is a no op,
/// but a walk that already finished can be started again, so usage made while the app keeps running
/// still reaches the statistics without waiting for a restart. <see cref="IndexCompleted"/> fires
/// after a walk that changed something (or the first one) so an open statistics window can reload
/// right away.
/// </summary>
public sealed class StatsIndexerService : IDisposable
{
    // Null result: the walk's outcome is unknown (the test seam, or a cancelled/failed walk).
    private readonly Func<CancellationToken, Action<int, int>, StatsIndexResult?> _runIndexOnce;
    private readonly Func<StatsDataSnapshot>? _loadSnapshot;
    private readonly LogService? _logService;
    // Writes the weekly copy of the index; null for a service that keeps none.
    private readonly Action<DateTimeOffset>? _weeklyCopy;
    // Saves the CSV of the previous week into the folder; null for a stand-in service.
    private readonly Func<string, DateOnly, StatsWeeklyCsv.Outcome>? _weeklyCsv;
    // The folder of the weekly CSV; null or empty = off.
    private volatile string? _weeklyCsvFolder;
    private volatile int _weeklyCsvDay = (int)DayOfWeek.Monday;
    private volatile int _weeklyCsvHour;
    // The week whose failure was logged already, so a folder that stays away is reported once per week.
    private string? _weeklyCsvLoggedWeek;
    // Reads one folder once (see IndexFolderOnceAsync); null for a stand-in service.
    private readonly Func<string, CancellationToken, (int FilesRead, int FilesAdded)>? _indexFolderOnce;
    // The added folders as of now; replaced as a whole, so a walk in flight keeps the list it started with.
    private volatile IReadOnlyList<string> _extraClaudeRoots = [];
    // The added folders already reported as missing in this run of the app.
    private readonly HashSet<string> _reportedMissingRoots = [];
    private volatile bool _weeklyCopyEnabled = true;
    private readonly object _gate = new();
    private CancellationTokenSource? _cancellation;
    private Thread? _thread;
    // Cleared under _gate before IndexCompleted fires, in RunSafely's own finally block - checking
    // this instead of _thread.IsAlive closes a race a restart right after the walk's own delegate
    // returns could otherwise hit: IsAlive only flips to false once the whole thread body has
    // unwound, a moment after the delegate itself already returned.
    private bool _isRunning;

    // Set under _gate by Dispose: no run starts afterwards, and an import still waiting for the slot gives up.
    private bool _disposed;

    // Set once a walk has finished normally: that first one always signals, since the day grid and a
    // statistics window have nothing loaded before it.
    private bool _firstWalkDone;

    // The local date of the last announced walk: a new day is announced even when nothing was read,
    // since the day grid and the statistics window anchor "today" on the load they get.
    private DateOnly _lastRaisedDate;

    // The progress of the walk in flight; the last two fields throttle its events and belong to the
    // walk thread alone.
    private (int Done, int Total)? _progress;
    private int _lastReportedDone;
    private long _lastReportedTick;
    private const int ProgressEveryFiles = 25;
    private const long ProgressEveryMilliseconds = 250;
    private Func<DateOnly> _today = () => DateOnly.FromDateTime(DateTime.Now);

    // The prepared data of the last raising walk. Every change bumps the generation, so a slow load
    // that was overtaken by a newer one never replaces it.
    private StatsDataSnapshot? _latest;
    private int _snapshotGeneration;

    // Where the last data is kept between runs (see StatsSnapshotFile); null for a service that
    // keeps nothing. _persisted is the data last read from or written to that file, so an unchanged
    // snapshot is not written again.
    private readonly Func<string>? _snapshotPath;
    private StatsDataSnapshot? _persisted;
    private readonly object _persistGate = new();

    /// <summary>How far a big first read has come (files read, files to read), or null while there is
    /// no such read: a walk only reports when at least twenty files are new to the index.</summary>
    public (int Done, int Total)? Progress
    {
        get
        {
            lock (_gate)
                return _progress;
        }
    }

    /// <summary>Raised on the walk's thread when <see cref="Progress"/> changed: at most every 25 files or
    /// 250 ms, at the end of the read and once more when it is cleared. A subscriber that touches UI
    /// state must marshal back to its own dispatcher itself.</summary>
    public event EventHandler? ProgressChanged;

    /// <summary>Raised on a background thread after a walk finishes (cancelled or not) that read at
    /// least one file, after the first walk of the process whatever it read, after the first walk on a
    /// new local day, and after <see cref="RefreshSnapshotInBackground"/> has reloaded the data. A walk
    /// that found everything unchanged raises nothing otherwise: there is nothing new to load. A
    /// subscriber that touches UI state must marshal back to its own dispatcher itself.</summary>
    public event EventHandler? IndexCompleted;

    /// <summary>The instance <see cref="App"/> starts at launch and keeps for the app's whole
    /// lifetime. <see cref="Views.StatsWindow"/> has no constructor path back to <c>App.xaml.cs</c> -
    /// the same reason <see cref="Services.WindowPlacementService.Shared"/> exists - so it reads this
    /// static instead, to start a fresh walk when it opens and reload once one completes. Null in
    /// every test that never sets it, which then simply skips that wiring.</summary>
    public static StatsIndexerService? Shared { get; set; }

    /// <summary>The data as of the last walk that announced itself, or null before the first one and
    /// while a refresh is under way. A window that opens shows it at once instead of reading the
    /// store.</summary>
    public StatsDataSnapshot? Latest
    {
        get
        {
            lock (_gate)
                return _latest;
        }
    }

    public StatsIndexerService(StatsStore store, LogService? logService = null)
        : this(store, () => new StatsIndexer(store, logService), logService)
    {
    }

    /// <summary>Test seam: the walk runs on an indexer the test builds (fake roots), never on this
    /// machine's own session folders.</summary>
    internal StatsIndexerService(StatsStore store, Func<StatsIndexer> createIndexer, LogService? logService = null)
        : this(new IndexerLink(), store, createIndexer, logService)
    {
    }

    // The walk delegates need the service they belong to (for the added folders), which a constructor
    // call cannot hand them directly; the link is attached to the service once it exists.

    private StatsIndexerService(IndexerLink link, StatsStore store, Func<StatsIndexer> createIndexer, LogService? logService)
        : this((token, progress) => link.Prepare(createIndexer()).IndexOnce(progress, token), () => StatsDataSnapshot.Load(store), logService,
            () => store.FixedDirectory is { } fixedDirectory ? StatsSnapshotFile.PathIn(fixedDirectory) : StatsSnapshotFile.DefaultPath,
            now => store.WriteWeeklyCopy(store.DataDirectory, now),
            (folder, token) => link.Prepare(createIndexer()).IndexFolderOnce(folder, token),
            (folder, today) => StatsWeeklyCsv.Write(
                folder, today, () => link.Service?.WeeklyCsvData(store) ?? StatsDataSnapshot.Load(store), link.Service?.CostProvider?.Invoke()))
    {
        link.Service = this;
    }

    /// <summary>Hands a freshly created indexer the added folders as they are when the walk starts.</summary>
    private sealed class IndexerLink
    {
        public StatsIndexerService? Service { get; set; }

        public StatsIndexer Prepare(StatsIndexer indexer)
        {
            if (Service is { } service)
            {
                indexer.ExtraClaudeRoots = service._extraClaudeRoots;
                indexer.ReportedMissingRoots = service._reportedMissingRoots;
            }

            return indexer;
        }
    }

    /// <summary>The extra Claude session folders added in Settings, read on every walk from the next
    /// one on. A walk in flight keeps the list it started with.</summary>
    public IReadOnlyList<string> ExtraClaudeRoots
    {
        get => _extraClaudeRoots;
        set => _extraClaudeRoots = value is null ? [] : [.. value];
    }

    /// <summary>Reads one folder of Claude session files once: waits until a running walk is over, then
    /// reads only that folder through the same per-file path as a walk (a response another file already
    /// counted adds nothing) and refreshes the prepared data when something was added. Returns how many
    /// session files were read and how many of them added at least one new message. The files are only
    /// read, never moved or deleted. Throws <see cref="OperationCanceledException"/> when cancelled or
    /// when the service shuts down during the read, and <see cref="FolderImportDeferredException"/> when a
    /// one-time pass still waits for an unreadable file (nothing was read); a service shut down while
    /// this still waited for the slot returns (0, 0) without reading.</summary>
    public async Task<(int FilesRead, int FilesAdded)> IndexFolderOnceAsync(string folder, CancellationToken cancellationToken = default)
    {
        if (_indexFolderOnce is null)
            return (0, 0);

        CancellationToken token;
        while (!TryBeginRun(out token))
        {
            // A service shut down while the import waited for the slot never starts it.
            if (IsDisposed)
                return (0, 0);

            await Task.Delay(FolderImportPoll, cancellationToken).ConfigureAwait(false);
        }

        var finished = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
        var thread = new Thread(() =>
        {
            EcoQos.EnterForCurrentThread();
            var outcome = (FilesRead: 0, FilesAdded: 0);
            Exception? failure = null;
            try
            {
                outcome = _indexFolderOnce(folder, linked.Token);
                if (outcome.FilesAdded > 0 && !linked.IsCancellationRequested)
                {
                    RefreshSnapshot();
                    RaiseIndexCompleted();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = ex;
                if (ex is not (OperationCanceledException or FolderImportDeferredException))
                    _logService?.LogError($"Statistics folder import failed ({ex.GetType().Name}).");
            }
            finally
            {
                linked.Dispose();
                lock (_gate)
                    _isRunning = false;
            }

            if (failure is OperationCanceledException)
                finished.SetCanceled();
            else if (failure is not null)
                finished.SetException(failure);
            else
                finished.SetResult(outcome);
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "StatsFolderImport",
        };
        lock (_gate)
        {
            // A Dispose between taking the slot and here would not know this thread and not wait for it.
            if (_disposed)
            {
                _isRunning = false;
                linked.Dispose();
                return (0, 0);
            }

            _thread = thread;
            thread.Start();
        }

        return await finished.Task.ConfigureAwait(false);
    }

    private static readonly TimeSpan FolderImportPoll = TimeSpan.FromMilliseconds(100);

    private bool IsDisposed
    {
        get
        {
            lock (_gate)
                return _disposed;
        }
    }

    /// <summary>Takes the one run slot when no walk holds it; never once the service is disposed.</summary>
    private bool TryBeginRun(out CancellationToken token)
    {
        lock (_gate)
        {
            if (_isRunning || _disposed)
            {
                token = default;
                return false;
            }

            _isRunning = true;
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            token = _cancellation.Token;
            return true;
        }
    }

    /// <summary>Whether a finished walk also writes the weekly copy of the index. On unless the
    /// user switched it off in the settings.</summary>
    public bool WeeklyCopyEnabled
    {
        get => _weeklyCopyEnabled;
        set => _weeklyCopyEnabled = value;
    }

    /// <summary>The folder the CSV of the previous week is saved into after a walk; null or empty switches
    /// it off. The week's file is written once, when the folder exists and the file is not there yet.</summary>
    public string? WeeklyCsvFolder
    {
        get => _weeklyCsvFolder;
        set => _weeklyCsvFolder = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>The weekday from which the CSV of the previous week is due (see <see cref="StatsWeeklyCsv.IsDue"/>).</summary>
    public DayOfWeek WeeklyCsvDay
    {
        get => (DayOfWeek)_weeklyCsvDay;
        set => _weeklyCsvDay = (int)AppSettings.NormalizeWeeklyCsvDay(value);
    }

    /// <summary>The full hour of <see cref="WeeklyCsvDay"/> from which the CSV is due.</summary>
    public int WeeklyCsvHour
    {
        get => _weeklyCsvHour;
        set => _weeklyCsvHour = AppSettings.NormalizeWeeklyCsvHour(value);
    }

    /// <summary>The cost estimate the weekly CSV takes its costs from (null = none), asked on the walk's
    /// thread each time a file is written.</summary>
    internal Func<Pricing.CostService?>? CostProvider { get; set; }

    /// <summary>The clock of the weekly CSV; a test replaces it.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    /// <summary>Test seam: a controllable stand-in for the real walk, so the one-instance and
    /// cancel-aborts-it contracts can be driven and observed without touching this machine's own
    /// session history.</summary>
    internal StatsIndexerService(Action<CancellationToken> runIndexOnce, LogService? logService = null)
        : this((token, _) =>
        {
            runIndexOnce(token);
            return (StatsIndexResult?)null;
        }, null, logService)
    {
    }

    /// <summary>Test seam like the one above, but the stand-in reports what the walk did, so the
    /// "only announce a walk that read something" rule can be driven.</summary>
    internal static StatsIndexerService ForTest(
        Func<CancellationToken, StatsIndexResult> runIndexOnce, Func<DateOnly>? today = null,
        Func<StatsDataSnapshot>? loadSnapshot = null, LogService? logService = null, Func<string>? snapshotPath = null,
        Action<DateTimeOffset>? weeklyCopy = null, Func<string, DateOnly, StatsWeeklyCsv.Outcome>? weeklyCsv = null)
    {
        var service = new StatsIndexerService(
            (token, _) => runIndexOnce(token), loadSnapshot, logService, snapshotPath, weeklyCopy, weeklyCsv: weeklyCsv);
        if (today is not null)
            service._today = today;
        return service;
    }

    /// <summary>Test seam with a stand-in for the walk and one for the one-folder read, so the wait of a folder
    /// import for the run slot can be driven.</summary>
    internal static StatsIndexerService ForTest(
        Action<CancellationToken> runIndexOnce, Func<string, CancellationToken, (int FilesRead, int FilesAdded)> indexFolderOnce) =>
        new((token, _) =>
        {
            runIndexOnce(token);
            return null;
        }, null, null, indexFolderOnce: indexFolderOnce);

    /// <summary>Test seam whose stand-in also receives the progress callback of the real walk.</summary>
    internal static StatsIndexerService ForTest(
        Func<CancellationToken, Action<int, int>, StatsIndexResult> runIndexOnce, Func<StatsDataSnapshot>? loadSnapshot = null) =>
        new((token, progress) => runIndexOnce(token, progress), loadSnapshot, null);

    private StatsIndexerService(
        Func<CancellationToken, Action<int, int>, StatsIndexResult?> runIndexOnce, Func<StatsDataSnapshot>? loadSnapshot, LogService? logService,
        Func<string>? snapshotPath = null, Action<DateTimeOffset>? weeklyCopy = null,
        Func<string, CancellationToken, (int FilesRead, int FilesAdded)>? indexFolderOnce = null,
        Func<string, DateOnly, StatsWeeklyCsv.Outcome>? weeklyCsv = null)
    {
        _weeklyCopy = weeklyCopy;
        _weeklyCsv = weeklyCsv;
        _indexFolderOnce = indexFolderOnce;
        _runIndexOnce = runIndexOnce;
        _loadSnapshot = loadSnapshot;
        _logService = logService;
        _snapshotPath = snapshotPath;
    }

    /// <summary>Takes up the data the last run left behind as <see cref="Latest"/>, so a window opened
    /// before the first walk is over still has something to show at once. Reads on a pool thread. A
    /// walk that delivered newer data in the meantime wins; the file is then simply ignored.</summary>
    public Task LoadPersistedSnapshotInBackground()
    {
        if (_snapshotPath is null)
            return Task.CompletedTask;

        int generation;
        lock (_gate)
            generation = _snapshotGeneration;
        return Task.Run(() =>
        {
            var snapshot = StatsSnapshotFile.Load(_snapshotPath());
            if (snapshot is null)
                return;
            lock (_gate)
            {
                if (_latest is not null || generation != _snapshotGeneration)
                    return;
                // Marked as persisted in the same step it is published, so a save in between never
                // writes the file it was just loaded from, nor marks an older snapshot over a newer one.
                lock (_persistGate)
                    _persisted = snapshot;
                _latest = snapshot;
            }
        });
    }

    /// <summary>Writes <see cref="Latest"/> to the file for the next run, when it differs from what the
    /// file already holds. Runs on the caller's thread; a window close hands it to a pool thread.</summary>
    public void SavePersistedSnapshot()
    {
        if (_snapshotPath is null)
            return;

        lock (_persistGate)
        {
            // Read inside the save gate: two saves that cross (window close, exit) must not write an
            // older snapshot last. Not under _gate, which is taken first when the load publishes.
            var snapshot = Volatile.Read(ref _latest);
            if (snapshot is null || ReferenceEquals(_persisted, snapshot))
                return;
            if (StatsSnapshotFile.Save(_snapshotPath(), snapshot))
                _persisted = snapshot;
            else
                _logService?.LogError("Statistics snapshot could not be saved.");
        }
    }

    internal bool IsRunning
    {
        get
        {
            lock (_gate)
                return _isRunning;
        }
    }

    /// <summary>A walk is announced when it read at least one file - nothing in the index changed
    /// otherwise - when it is the first one to finish, or when the local date moved on since the last
    /// announcement. A walk without a result (cancelled or failed) may have read files, so it is
    /// announced too.</summary>
    internal static bool ShouldRaise(StatsIndexResult? result, bool firstWalkDone, bool dateChanged) =>
        result is not { } walk || !firstWalkDone || dateChanged || walk.Claude.FilesRead > 0 || walk.Codex.FilesRead > 0 || walk.Gemini.FilesRead > 0;

    public void StartInBackground()
    {
        lock (_gate)
        {
            if (!TryBeginRun(out var token))
                return;

            _thread = new Thread(() => RunSafely(token))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "StatsIndexer",
            };
            _thread.Start();
        }
    }

    private void RunSafely(CancellationToken token)
    {
        EcoQos.EnterForCurrentThread();
        var raise = true;
        var walkFinished = false;
        try
        {
            _lastReportedDone = 0;
            _lastReportedTick = Environment.TickCount64;
            var result = _runIndexOnce(token, OnWalkProgress);
            walkFinished = result is not null && !token.IsCancellationRequested;
            lock (_gate)
            {
                raise = ShouldRaise(result, _firstWalkDone, _today() != _lastRaisedDate);
                _firstWalkDone = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // This is a raw thread: anything escaping here would end the whole app.
            _logService?.LogError($"Statistics indexing failed ({ex.GetType().Name}).");
        }
        finally
        {
            try
            {
                ClearProgress();
                if (raise)
                {
                    lock (_gate)
                        _lastRaisedDate = _today();
                    // Before the event, so a window that reacts to it finds the new data waiting. A walk
                    // cancelled at shutdown skips it: nobody reads it, and it would hold up the exit.
                    if (!token.IsCancellationRequested)
                        RefreshSnapshot();
                    RaiseIndexCompleted();
                }

                // After the window has its data, so the copy never delays what the user sees.
                if (walkFinished && _weeklyCopyEnabled && !token.IsCancellationRequested)
                    WriteWeeklyCopy();
                if (walkFinished && !token.IsCancellationRequested && _weeklyCsvFolder is { } csvFolder)
                    WriteWeeklyCsv(csvFolder);
            }
            finally
            {
                // Last, so no second walk starts while this thread still loads the snapshot or
                // raises the event: Dispose then waits for the one thread that is left.
                lock (_gate)
                    _isRunning = false;
            }
        }
    }

    // Called by the walk after each file new to the index; passes on only every 25th file, a call 250 ms
    // after the last one, and the last file.
    private void OnWalkProgress(int done, int total)
    {
        var now = Environment.TickCount64;
        var atEnd = done >= total;
        if (done == _lastReportedDone
            || (!atEnd && done - _lastReportedDone < ProgressEveryFiles && now - _lastReportedTick < ProgressEveryMilliseconds))
            return;

        _lastReportedDone = done;
        _lastReportedTick = now;
        lock (_gate)
            _progress = (done, total);
        RaiseProgressChanged();
    }

    private void ClearProgress()
    {
        lock (_gate)
        {
            if (_progress is null)
                return;
            _progress = null;
        }

        RaiseProgressChanged();
    }

    private void RaiseProgressChanged()
    {
        foreach (var handler in ProgressChanged?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler)handler)(this, EventArgs.Empty);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logService?.LogError($"A statistics progress handler failed ({ex.GetType().Name}).");
            }
        }
    }

    private void WriteWeeklyCopy()
    {
        try
        {
            _weeklyCopy?.Invoke(DateTimeOffset.Now);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logService?.LogError($"Statistics weekly copy failed ({ex.GetType().Name}).");
        }
    }

    // The data every week of one catch-up is written from: loaded by the first file that is really
    // written and dropped when the walk's CSV pass is over (only the walk's own thread touches it).
    private StatsDataSnapshot? _weeklyCsvData;

    private StatsDataSnapshot WeeklyCsvData(StatsStore store) => _weeklyCsvData ??= StatsDataSnapshot.Load(store);

    // The failure of a week is logged once, whatever the number of walks that meet it.
    private void WriteWeeklyCsv(string folder)
    {
        string? failure = null;
        var week = "";
        try
        {
            var now = Clock().LocalDateTime;
            // A failure before the first due week (the folder cannot be listed) counts for this week.
            week = StatsWeeklyCsv.PreviousWeek(DateOnly.FromDateTime(now)).FileName;
            var existing = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "AI-Usage-*.csv").Select(path => Path.GetFileName(path))
                : [];
            foreach (var weekDay in StatsWeeklyCsv.DueWeeks(now, WeeklyCsvDay, _weeklyCsvHour, existing))
            {
                week = StatsWeeklyCsv.PreviousWeek(weekDay).FileName;
                if (_weeklyCsv?.Invoke(folder, weekDay) == StatsWeeklyCsv.Outcome.FolderMissing)
                {
                    failure = "the folder is not available";
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = $"it failed ({ex.GetType().Name})";
        }
        finally
        {
            _weeklyCsvData = null;
        }

        if (failure is null || week == _weeklyCsvLoggedWeek)
            return;

        _weeklyCsvLoggedWeek = week;
        _logService?.LogError($"Statistics weekly CSV: {failure}.");
    }

    /// <summary>Drops the prepared data at once and loads it again on a pool thread, for a change to
    /// the store that no walk announces (an imported or removed PC). The window reads the store itself
    /// while <see cref="Latest"/> is null. Raises <see cref="IndexCompleted"/> once the load is over,
    /// also when it failed, so an open window reloads.</summary>
    public void RefreshSnapshotInBackground()
    {
        if (_loadSnapshot is null)
            return;

        var generation = ClearSnapshot();
        Task.Run(() =>
        {
            LoadSnapshot(generation);
            RaiseIndexCompleted();
        });
    }

    private void RefreshSnapshot()
    {
        if (_loadSnapshot is null)
            return;

        int generation;
        lock (_gate)
            generation = ++_snapshotGeneration;
        LoadSnapshot(generation);
    }

    private int ClearSnapshot()
    {
        lock (_gate)
        {
            _latest = null;
            return ++_snapshotGeneration;
        }
    }

    private void LoadSnapshot(int generation)
    {
        try
        {
            var snapshot = _loadSnapshot!();
            lock (_gate)
            {
                if (generation == _snapshotGeneration)
                    _latest = snapshot;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The old snapshot stays; the window falls back to reading the store itself when it has none.
            _logService?.LogError($"Statistics snapshot failed ({ex.GetType().Name}).");
        }
    }

    private void RaiseIndexCompleted()
    {
        // Each subscriber on its own: one that throws must neither skip the others nor end the thread.
        foreach (var handler in IndexCompleted?.GetInvocationList() ?? [])
        {
            try
            {
                ((EventHandler)handler)(this, EventArgs.Empty);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logService?.LogError($"A statistics update handler failed ({ex.GetType().Name}).");
            }
        }
    }

    /// <summary>Stops the walk after whichever line it is currently on - the next <see
    /// cref="StartInBackground"/> call resumes from there, file granularity being the finest this
    /// class promises. Does not itself wait for the thread to actually exit; <see
    /// cref="Dispose"/> does, for at most five seconds.</summary>
    public void Cancel()
    {
        lock (_gate)
            _cancellation?.Cancel();
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            _disposed = true;
            _cancellation?.Cancel();
            thread = _thread;
        }

        // Bounded: the thread is a background thread, so the process can exit without it.
        if (thread is not null && !thread.Join(ShutdownWait))
        {
            // The thread still holds the token: the source stays undisposed, the process is going down anyway.
            _logService?.LogError("Statistics indexing did not stop in time at shutdown.");
            return;
        }

        lock (_gate)
        {
            _cancellation?.Dispose();
            _cancellation = null;
        }
    }

    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(5);
}
