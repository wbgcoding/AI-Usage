using System.Windows.Threading;
using AiUsage.Io;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;

namespace AiUsage.Stats;

/// <summary>
/// The shared folder for several PCs (a synced folder such as OneDrive): once a day this PC puts a copy
/// of its token index there as <c>AI-Usage-&lt;machine id&gt;.zip</c> (the layout of a backup, index only),
/// and at start, every six hours and when a copy in the folder changes it imports each other PC's copy
/// whose file time has changed. Its own copy is never read back. Scheduling runs on the UI
/// thread; the file and index work runs on a pool thread, one run at a time.
/// </summary>
public sealed class SharedFolderSync : IDisposable
{
    internal const string FilePrefix = "AI-Usage-";
    internal const string FileExtension = ".zip";

    /// <summary>A copy older than this is written again (and at exit).</summary>
    internal static readonly TimeSpan CopyInterval = TimeSpan.FromHours(24);

    /// <summary>The other PCs' copies are read at least this often, without a change notice too.</summary>
    internal static readonly TimeSpan ImportInterval = TimeSpan.FromHours(6);

    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
    // A sync client writes a file in several steps; the import waits until it has settled.
    private static readonly TimeSpan ChangeDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExitWriteWait = TimeSpan.FromSeconds(10);

    /// <summary>The instance of the running app, for the settings page; null in tests and before start.</summary>
    public static SharedFolderSync? Shared { get; set; }

    /// <summary>One other PC's copy that was imported: its id, its name from the copy, the file time of
    /// the copy and the number of days now filed under it.</summary>
    internal sealed record ImportedCopy(string Id, string Name, DateTimeOffset Written, int Days);

    /// <summary>What one run did; <paramref name="Refused"/> lists the copies that could not be read,
    /// with their file time, so the same copy is not tried again until it changes.</summary>
    internal sealed record CycleResult(bool Wrote, List<ImportedCopy> Imported, List<(string Id, DateTimeOffset Written)> Refused,
        string? Failure)
    {
        /// <summary>Copies another program held open (or the index was busy): tried again on the next pass.</summary>
        public List<(string Id, DateTimeOffset Written)> Held { get; } = [];
    }

    /// <summary>Everything one run needs, taken on the UI thread so the run never reads the live settings.</summary>
    internal sealed record CycleInput(string Folder, string DataDirectory, string OwnId, string MachineName, string AppVersion,
        IReadOnlyDictionary<string, DateTimeOffset> LastWritten, DateTimeOffset Now, bool Import);

    private readonly AppSettings _settings;
    private readonly Action _save;
    private readonly StatsStore _store;
    private readonly string _dataDirectory;
    private readonly LogService? _log;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _checkTimer;
    private readonly DispatcherTimer _changeTimer;
    // Copies that could not be read, by PC id: skipped until the file changes, and logged once.
    private readonly Dictionary<string, DateTimeOffset> _refused = new(StringComparer.Ordinal);

    // Each held copy is logged once per file time, so a copy that stays locked shows up in the log
    // without a line on every pass.
    private readonly Dictionary<string, DateTimeOffset> _heldLogged = new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;
    private Task? _running;

    // UI thread only. Set when a run starts and cleared in Finish, not when the task completes: a tick
    // between the two would start a cycle on the settings the finished run has not applied yet.
    private bool _cycleOpen;
    private bool _importAgain;
    private bool _writeAgain;
    private DateTimeOffset _lastImport = DateTimeOffset.MinValue;
    private string? _lastFailure;
    private int _watchVersion;
    private bool _disposed;

    public SharedFolderSync(AppSettings settings, Action save, StatsStore store, string dataDirectory, LogService? log = null)
    {
        _settings = settings;
        _save = save;
        _store = store;
        _dataDirectory = dataDirectory;
        _log = log;
        _dispatcher = Dispatcher.CurrentDispatcher;
        WatcherSource = OpenWatcher;
        _checkTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = CheckInterval };
        _checkTimer.Tick += (_, _) =>
        {
            // A clock set back after an import leaves a negative gap: that import is due too.
            var sinceImport = DateTimeOffset.Now - _lastImport;
            RunInBackground(import: sinceImport >= ImportInterval || sinceImport < TimeSpan.Zero);
        };
        _changeTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = ChangeDelay };
        _changeTimer.Tick += (_, _) =>
        {
            _changeTimer.Stop();
            _changeTimer.Interval = ChangeDelay;
            RunInBackground(import: true);
        };
    }

    /// <summary>Raised on the UI thread after another PC's copy was imported.</summary>
    public event EventHandler? MachinesImported;

    /// <summary>The folder as the settings hold it; "" when off.</summary>
    private string Folder => _settings.SharedFolder ?? "";

    /// <summary>Starts the schedule: a first run shortly after start, then the hourly check.</summary>
    public void Start()
    {
        _checkTimer.Start();
        FolderChanged(StartDelay);
    }

    /// <summary>The settings page chose another folder or switched it off: watches the new one and runs
    /// soon, so the other PCs' copies show without waiting for the next check.</summary>
    public void FolderChanged() => FolderChanged(TimeSpan.FromSeconds(2));

    private void FolderChanged(TimeSpan delay)
    {
        if (_disposed)
            return;

        Watch(Folder);
        _lastImport = DateTimeOffset.MinValue;
        if (Folder.Length == 0)
            return;

        _changeTimer.Stop();
        _changeTimer.Interval = delay;
        _changeTimer.Start();
    }

    /// <summary>Opens the change watcher of a folder; null when there is none (the folder is not there,
    /// or it refuses change notices). Runs on a pool thread, see <see cref="Watch"/>; a test replaces it.</summary>
    internal Func<string, FileSystemWatcher?> WatcherSource { get; set; }

    /// <summary>True while a change watcher is attached.</summary>
    internal bool IsWatching => _watcher is not null;

    // Both the existence check and the watcher setup go to the folder, and an offline network share
    // answers only after the SMB timeout: neither may run on the UI thread, which this is called on at
    // start and whenever the settings change the folder. The watcher is attached when the work returns;
    // until then the periodic check covers the folder, and a newer call or Dispose discards a late one.
    private void Watch(string folder)
    {
        _watcher?.Dispose();
        _watcher = null;
        var version = ++_watchVersion;
        if (folder.Length == 0)
            return;

        var source = WatcherSource;
        Task.Run(() => source(folder)).ContinueWith(
            task => _dispatcher.BeginInvoke(() => AttachWatcher(version, task.Result)),
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void AttachWatcher(int version, FileSystemWatcher? watcher)
    {
        if (_disposed || version != _watchVersion)
        {
            watcher?.Dispose();
            return;
        }

        _watcher = watcher;
    }

    private FileSystemWatcher? OpenWatcher(string folder)
    {
        if (!Directory.Exists(folder))
            return null;

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(folder, FilePrefix + "*" + FileExtension)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            watcher.Created += OnFolderChanged;
            watcher.Changed += OnFolderChanged;
            watcher.Renamed += OnFolderChanged;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // No change notices (a network drive may refuse them): the six-hour check still reads the folder.
            watcher?.Dispose();
            return null;
        }
    }

    // On a pool thread: only restarts the settle timer on the UI thread.
    private void OnFolderChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed || OwnFileName(e.Name))
            return;

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
                return;
            _changeTimer.Stop();
            _changeTimer.Interval = ChangeDelay;
            _changeTimer.Start();
        });
    }

    private bool OwnFileName(string? name) =>
        name is not null && string.Equals(name, FileNameFor(_settings.MachineId), StringComparison.OrdinalIgnoreCase);

    /// <summary>One run on a pool thread; a run asked for while one is going happens right after it.</summary>
    private void RunInBackground(bool import)
    {
        if (_disposed || Folder.Length == 0)
            return;

        if (_cycleOpen)
        {
            _importAgain |= import;
            _writeAgain = true;
            return;
        }

        var input = TakeInput(import);
        if (input is null)
            return;

        if (import)
            _lastImport = input.Now;
        _cycleOpen = true;
        var run = Task.Run(() => RunCycle(input, _store));
        _running = run;
        run.ContinueWith(task => Finish(task.IsCompletedSuccessfully
                ? task.Result
                : new CycleResult(false, [], [], $"the run failed ({task.Exception?.InnerException?.GetType().Name})")),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private CycleInput? TakeInput(bool import)
    {
        if (!BackupService.TryNormalizeMachineId(_settings.MachineId, out var ownId))
            return null;

        var lastWritten = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var machine in _settings.ImportedMachines)
        {
            if (machine.SharedCopyWritten is { } written)
                lastWritten[machine.Id] = written;
        }

        foreach (var (id, written) in _refused)
            lastWritten[id] = written;

        return new CycleInput(Folder, _dataDirectory, ownId, Environment.MachineName, AppInfo.Version, lastWritten,
            DateTimeOffset.Now, import);
    }

    // Back from the pool thread: the settings are only touched on the UI thread.
    private void Finish(CycleResult result) => _dispatcher.BeginInvoke(() =>
    {
        _cycleOpen = false;
        if (_disposed)
            return;

        foreach (var (id, written) in result.Refused)
        {
            if (!_refused.TryGetValue(id, out var known) || written != known)
            {
                _refused[id] = written;
                _log?.LogError("Shared folder: a copy of another PC could not be read and was skipped.");
            }
        }

        foreach (var (id, written) in result.Held)
        {
            if (!_heldLogged.TryGetValue(id, out var known) || written != known)
            {
                _heldLogged[id] = written;
                _log?.LogInfo("Shared folder: a copy of another PC is held open by another program; the next pass tries again.");
            }
        }

        if (result.Failure is { } failure && failure != _lastFailure)
            _log?.LogError($"Shared folder: {failure}.");
        _lastFailure = result.Failure;
        if (result.Wrote)
            _log?.LogInfo("Shared folder: this PC's copy was written.");

        if (result.Imported.Count > 0)
        {
            foreach (var copy in result.Imported)
                _refused.Remove(copy.Id);
            ApplyImported(_settings, result.Imported, DateTimeOffset.Now);
            _save();
            _log?.LogInfo($"Shared folder: imported the token history of {result.Imported.Count} other PC(s).");
            StatsIndexerService.Shared?.RefreshSnapshotInBackground();
            MachinesImported?.Invoke(this, EventArgs.Empty);
        }

        if (_importAgain || _writeAgain)
        {
            var import = _importAgain;
            _importAgain = _writeAgain = false;
            RunInBackground(import);
        }
    });

    /// <summary>At exit: writes this PC's copy when the last one is older than a day, waiting a few
    /// seconds at most (a copy cut short leaves only a temporary file, cleared by the next write).</summary>
    public void WriteAtExit()
    {
        if (_disposed || Folder.Length == 0 || _running is { IsCompleted: false })
            return;

        var input = TakeInput(import: false);
        if (input is null)
            return;

        try
        {
            Task.Run(() => RunCycle(input, _store)).Wait(ExitWriteWait);
        }
        catch (AggregateException)
        {
            // RunCycle reports its own failures; nothing else may stop the exit.
        }
    }

    /// <summary>Files an imported copy under its PC in the settings: the name from the copy, when it
    /// came in and the file time it had.</summary>
    internal static void ApplyImported(AppSettings settings, IEnumerable<ImportedCopy> imported, DateTimeOffset now)
    {
        foreach (var copy in imported)
        {
            settings.ImportedMachines.RemoveAll(machine => machine.Id == copy.Id);
            settings.ImportedMachines.Add(new ImportedMachine
            {
                Id = copy.Id,
                Name = copy.Name,
                Imported = now,
                SharedCopyWritten = copy.Written,
            });
        }
    }

    /// <summary>The file name of one PC's copy.</summary>
    internal static string FileNameFor(string machineId) => FilePrefix + machineId + FileExtension;

    /// <summary>The PC id a copy's file name carries; false for any other file name.</summary>
    internal static bool TryReadMachineId(string fileName, out string id)
    {
        id = "";
        if (!fileName.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase)
            || fileName.Length <= FilePrefix.Length + FileExtension.Length)
            return false;

        return BackupService.TryNormalizeMachineId(fileName[FilePrefix.Length..^FileExtension.Length], out id);
    }

    /// <summary>
    /// One run: writes this PC's copy when the last one is older than <see cref="CopyInterval"/> (or
    /// missing), then, when <see cref="CycleInput.Import"/> is set, imports each other PC's copy if its
    /// file time changed or the recorded time is in the future. A missing folder is left alone.
    /// </summary>
    internal static CycleResult RunCycle(CycleInput input, StatsStore store)
    {
        var result = new CycleResult(false, [], [], null);
        if (!Directory.Exists(input.Folder))
            return result with { Failure = "the folder is not there" };

        // An automatic update waits while the copy is written or read.
        using var activity = BackupActivity.Begin();
        var wrote = false;
        string? failure = null;
        try
        {
            wrote = WriteOwnCopyIfDue(input.Folder, input.DataDirectory, input.OwnId, input.MachineName, input.AppVersion, input.Now, CopyInterval);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            failure = $"this PC's copy could not be written ({ex.GetType().Name})";
        }

        if (input.Import)
            ImportOthers(input, store, result.Imported, result.Refused, result.Held);

        return result with { Wrote = wrote, Failure = failure };
    }

    /// <summary>Writes this PC's copy when the last one is older than <paramref name="maxAge"/>, missing
    /// or dated in the future (a clock that was wrong); true when it wrote one.</summary>
    internal static bool WriteOwnCopyIfDue(string folder, string dataDirectory, string machineId, string machineName, string appVersion,
        DateTimeOffset now, TimeSpan maxAge)
    {
        var path = Path.Combine(folder, FileNameFor(machineId));
        if (File.Exists(path))
        {
            var age = now - new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            if (age >= TimeSpan.Zero && age < maxAge)
                return false;
        }

        DeleteOwnLeftovers(folder, machineId);
        BackupService.CreateIndexOnly(dataDirectory, path, appVersion, machineId, machineName, now);
        return true;
    }

    // A write cut short (the app ended mid-copy) leaves its temporary file next to the copy.
    private static void DeleteOwnLeftovers(string folder, string machineId)
    {
        try
        {
            foreach (var leftover in Directory.EnumerateFiles(folder, FileNameFor(machineId) + ".*.tmp"))
                QuietDelete.Delete(leftover);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort: the next write tries again
        }
    }

    private static void ImportOthers(CycleInput input, StatsStore store, List<ImportedCopy> imported,
        List<(string Id, DateTimeOffset Written)> refused, List<(string Id, DateTimeOffset Written)> held)
    {
        List<string> files;
        try
        {
            files = [.. Directory.EnumerateFiles(input.Folder, FilePrefix + "*" + FileExtension)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var path in files.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!TryReadMachineId(Path.GetFileName(path), out var id) || id == input.OwnId)
                continue;

            DateTimeOffset written;
            try
            {
                // A link could point anywhere; only plain files are read.
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    continue;

                written = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (input.LastWritten.TryGetValue(id, out var last) && last <= input.Now && written == last)
                continue;

            try
            {
                // Opened first so a copy another program holds (a sync client still writing it) fails here
                // and is retried, instead of failing inside OpenForImport, which reports it as unreadable.
                // Held during the import so the file cannot change halfway.
                using var archive = File.OpenRead(path);
                using var source = BackupService.OpenForImport(path, out _);
                // The file name must match the PC the copy says it is from; a renamed copy is not trusted.
                if (source is null
                    || !BackupService.TryNormalizeMachineId(source.Manifest.MachineId, out var manifestId)
                    || manifestId != id)
                {
                    refused.Add((id, written));
                    continue;
                }

                if (store.ImportMachine(source.StatsDatabasePath, id, input.OwnId, out var busy) is { } days)
                    imported.Add(new ImportedCopy(id, BackupService.CleanMachineName(source.Manifest.MachineName, id), written, days));
                else if (!busy)
                    refused.Add((id, written));
                else
                    held.Add((id, written));
                // Busy (the index is locked by another write right now): the next pass tries the same copy.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still being synced or locked: the next change notice or check tries again.
                held.Add((id, written));
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _checkTimer.Stop();
        _changeTimer.Stop();
        _watcher?.Dispose();
        _watcher = null;
    }
}
