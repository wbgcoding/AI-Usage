using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Providers.Parsing;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Storage;
using AiUsage.Views;

namespace AiUsage;

public partial class App : Application, IDisposable
{
    private SettingsStore? _settingsStore;
    private MainWindow? _mainWindow;
    private SingleInstanceService? _singleInstance;
    private RestoreOutcome _restoreOutcome;
    private string? _restoredFrom;
    private LogService? _logService;
    private StatsIndexerService? _statsIndexerService;
    private SharedFolderSync? _sharedFolderSync;
    private DispatcherTimer? _statsIndexerReindexTimer;
    private DispatcherTimer? _startupDelayTimer;

    protected override void OnStartup(StartupEventArgs e)
    {
        // First, before any window or service exists: the multi-core JIT replays the methods the last
        // runs compiled while this one is still starting up.
        StartupProfile.Start();

        base.OnStartup(e);

        // FrameworkElement.Language defaults to en-US for the whole element tree regardless of the
        // thread's culture, so any XAML StringFormat (dates, numbers) would always render US-style.
        // Deliberately CurrentCulture (regional number/date format) here, not CurrentUICulture
        // (display language, driven separately by LocalizationService) - the two are independent.
        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));

        // --set-autostart: the installer's own autostart task runs the just-installed exe with this
        // switch instead of writing the registry value itself, so there is exactly one place -
        // AutostartService.Enable - that decides what the value looks like. Headless: no window, no
        // log service, no single-instance check, gone before any of that would matter.
        if (e.Args.Contains("--set-autostart", StringComparer.OrdinalIgnoreCase))
        {
            AutostartService.Enable(Environment.ProcessPath ?? AppContext.BaseDirectory);
            Shutdown();
            return;
        }

        // --create-desktop-shortcut: the installer's finish-page checkbox runs the just-installed
        // exe with this switch instead of writing the .lnk itself, for the same
        // originaluser-context reason as --set-autostart above. Headless like that switch too; the
        // one difference is a failure gets logged, since a missing shortcut is otherwise invisible
        // until the user goes looking for it - a minimal log service is enough for that one line.
        if (DesktopShortcutService.IsRequested(e.Args))
        {
            if (!DesktopShortcutService.Create(Environment.ProcessPath ?? AppContext.BaseDirectory))
                LogService.Shared.LogInfo("Desktop shortcut creation failed.");
            Shutdown();
            return;
        }

        // --second-instance: another copy alongside the one already running, for trying a fresh build
        // without closing the everyday one. Redirected before the log service opens its first file,
        // so settings, history, logs and the browser sign-ins all land in this copy's own folders and
        // the running copy's data is never written from here.
        var secondInstance = SecondInstanceMode.IsRequested(e.Args);
        if (secondInstance)
            SecondInstanceMode.Redirect();

        // Wired before anything else can throw, so every failure below
        // is caught and logged instead of surfacing a native Windows crash dialog.
        _logService = LogService.Shared;
        ToastRegistration.SetProcessId();
        _logService.LogInfo($"Start: version {AppInfo.Version}, {RuntimeInformation.ProcessArchitecture}.");
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // A portable update restarts through this switch while the old copy is still shutting down; the
        // new one waits for it so the single-instance check below does not hand over to a dying copy.
        // The downloaded update files are cleaned up here too; the previous program file stays until
        // the new copy has shown its window.
        UpdateHost.WaitForPreviousCopy(e.Args);
        UpdateHost.CleanUpStaleFiles();

        // The single-instance check is the one thing a second instance must skip - it exists so a
        // second start hands the running window to the front instead of opening another one, which is
        // exactly what this switch asks for. Every ordinary start still goes through it.
        if (secondInstance)
        {
            _logService.LogInfo($"Second instance: data folder {AppPaths.DataDirectory}.");
        }
        else
        {
            _singleInstance = new SingleInstanceService();
            if (!_singleInstance.AcquireOrRequestShow(e.Args))
            {
                Shutdown();
                return;
            }
        }

        AppPaths.EnsureDataMarker();

        // A restore asked for in the previous run happens here: this process owns the single-instance
        // lock and the previous copy is gone, so no data file is open anywhere yet.
        _restoreOutcome = BackupService.ApplyPendingRestore(AppPaths.DataDirectory, DateTime.Now, _logService.LogInfo, out _restoredFrom);
        // The statistics kept from the last run describe the index the backup just replaced.
        if (_restoreOutcome == RestoreOutcome.Restored)
            StatsSnapshotFile.Delete(StatsSnapshotFile.DefaultPath);
        // Earlier versions kept the file in the roaming data folder.
        StatsSnapshotFile.DeleteLegacy(AppPaths.DataDirectory);

        // Best-effort: a copy the reader could not delete last run (file still locked, app killed
        // mid-read) should not sit in the cache folder forever waiting for another lookup to fail.
        AntigravityStateReader.CleanUpLeftoverSnapshots();

        // Same reasoning, for a settings/history temp file a process killed mid-save left behind.
        AppPaths.CleanUpLeftoverTempFiles();
        BackupService.CleanUpStaleScratch();

        _settingsStore = new SettingsStore(logService: _logService);
        var settings = _settingsStore.Load();
        // The very first start shows only the agents found on this PC; the rest stay in the eye menu.
        if (_settingsStore.LastLoadWasFresh)
        {
            var detected = InstalledAgents.Detect();
            InstalledAgents.ApplyFirstStartVisibility(settings, detected);
            _logService.LogInfo($"First start: agents found on this PC: {(detected.Count > 0 ? string.Join(", ", detected.Order()) : "none, showing Claude")}.");
        }
        // The id that names this PC in a backup is created once and kept.
        if (_settingsStore.MachineIdWasCreated)
            _settingsStore.RequestSave(settings);

        // The Run value itself decides, not the settings mirror (the installer switches autostart on
        // without touching it): an entry whose program file is gone would start nothing at logon.
        if (Environment.ProcessPath is { } ownPath && AutostartService.RepairIfMoved(ownPath))
            _logService.LogInfo("Autostart: the entry pointed at a program file that no longer exists and now names this copy.");

        // StatsWindow has no constructor path back here, so this static seam hands it the same live
        // settings instance and store every other window already reads and saves through -
        // see WindowPlacementService.Shared.
        WindowPlacementService.Shared = new WindowPlacementService(settings, _settingsStore);

        // One class handler for the whole element tree, not a style or a per-element ToolTip
        // suppression: WPF resolves an implicit style by an element's own concrete type, so a style
        // targeting FrameworkElement would never apply to a Button or ComboBox, and
        // ToolTipService.IsEnabled does not inherit down the tree either. The tooltip-opening event
        // does bubble through every framework element, so one handler registered once here covers
        // every tooltip in every window, including ones a later window adds - reading
        // settings.ShowTooltips live (the same mutable instance SettingsViewModel writes straight
        // into) rather than a value captured at startup, so flipping the setting takes effect at once.
        // The actual decision lives in HandleToolTipOpening below, a plain static method a test can
        // call directly - OnStartup itself needs a live WPF Application no test project has.
        EventManager.RegisterClassHandler(typeof(FrameworkElement), ToolTipService.ToolTipOpeningEvent,
            new ToolTipEventHandler((_, args) => HandleToolTipOpening(settings, args)));

        LocalizationService.Instance.SetLanguage(settings.Language);
        ThemeService.Apply(ThemeService.ParseTheme(settings.Theme));
        MicaBackdrop.SetEnabled(settings.MicaEnabled);
        _logService.LogInfo($"Language {settings.Language}, theme {settings.Theme} applied.");

        // Autostart starts the tray copy while the desktop is still loading: everything below this point
        // (indexer, window, tray, first fetches) waits so logon stays quick. Ownership of the single-
        // instance lock and its show event are already held, so a second start during the wait is not
        // lost: its request stays signalled and is answered the moment the handler is registered.
        LogService logService = _logService;
        SettingsStore settingsStore = _settingsStore;
        var delay = StartupMode.StartDelay(e.Args);
        if (delay > TimeSpan.Zero)
        {
            logService.LogInfo($"Autostart: waiting {delay.TotalSeconds:0} s before the window, tray and background work start.");
            var timer = new DispatcherTimer { Interval = delay };
            _startupDelayTimer = timer;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _startupDelayTimer = null;
                if (!Dispatcher.HasShutdownStarted)
                    CompleteStartup(e.Args, settings, settingsStore, logService);
            };
            timer.Start();
        }
        else
        {
            CompleteStartup(e.Args, settings, settingsStore, logService);
        }
    }

    /// <summary>The second half of the start: the stats indexer, the main window with its tray icon and
    /// first fetches, and the handler that answers a later start. Runs at once for an ordinary start and
    /// after the autostart delay for a <c>--tray</c> start.</summary>
    private void CompleteStartup(string[] args, AppSettings settings, SettingsStore settingsStore, LogService logService)
    {
        // One instance for the whole app's lifetime, walking session logs on its own background
        // thread so a fresh install with years of history never blocks startup - never built per
        // window, since a StartInBackground call while a walk is already running is a no op. Shared
        // hands the same instance to StatsWindow (own no constructor path back here, same reason as
        // WindowPlacementService.Shared) so opening it also starts a fresh walk and reloads once it
        // finishes. The ten-minute timer below covers the case where the window never gets reopened:
        // the tiles' week token figures read this same database, so without it usage made while the
        // app just keeps running would only show up after the next start or the next time the
        // statistics window opens.
        _statsIndexerService = new StatsIndexerService(new StatsStore(), logService)
        {
            WeeklyCopyEnabled = settings.StatsWeeklyCopy,
            ExtraClaudeRoots = settings.StatsExtraFolders,
        };
        StatsIndexerService.Shared = _statsIndexerService;
        // The data the last run left behind, so a statistics window opened before the first walk is
        // over has numbers to show at once.
        _ = _statsIndexerService.LoadPersistedSnapshotInBackground();
        _statsIndexerService.StartInBackground();
        _statsIndexerReindexTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(10),
        };
        _statsIndexerReindexTimer.Tick += (_, _) => _statsIndexerService?.StartInBackground();
        _statsIndexerReindexTimer.Start();

        // The shared folder for several PCs; idle while none is chosen, the settings page starts it.
        _sharedFolderSync = new SharedFolderSync(settings, () => settingsStore.RequestSave(settings), new StatsStore(),
            AppPaths.DataDirectory, logService);
        SharedFolderSync.Shared = _sharedFolderSync;
        _sharedFolderSync.Start();

        // Kept in a field (not a local) so the running instance has an explicit GC root regardless
        // of Show() being called.
        _mainWindow = new MainWindow(settingsStore, settings, logService);
        var mainViewModel = _mainWindow.ViewModel;
        // The previous program a portable update left beside the exe is the way back if this copy
        // cannot run, so it goes only once the window has rendered.
        if (Environment.ProcessPath is { } runningExe)
        {
            var window = _mainWindow;
            void DeleteLeftoverOnce(object? sender, EventArgs args)
            {
                window.ContentRendered -= DeleteLeftoverOnce;
                PortableSwap.DeleteLeftover(runningExe);
            }

            window.ContentRendered += DeleteLeftoverOnce;
        }

        // --tray (Autostart): the tray icon and background polling
        // already start inside MainWindow's own constructor - only the visible window is skipped.
        if (!args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
        {
            // Shown once, on the very first real start on a fresh profile - before the widget itself
            // appears, so the very first thing shown is an explanation rather than a wall of empty
            // placeholder tiles. Skipped entirely for a --tray-only start (no window is shown then
            // either), so it still appears the next time the window is actually shown.
            if (StartupMode.ShouldShowWelcome(settings))
            {
                var welcome = new WelcomeWindow(_mainWindow.ViewModel.Tiles.Where(tile => !tile.IsHidden), offerAutostart: !AutostartService.IsEnabled());
                welcome.ShowDialog();
                if (welcome.AutostartChosen && !WelcomeWindow.ApplyAutostartChoice(true, settings, Environment.ProcessPath, AutostartService.Enable))
                    logService.LogInfo("Autostart: the welcome window's choice could not be written.");
                settings.WelcomeShown = true;
                settingsStore.SaveNow(settings);
            }

            // A crash mid-startup (e.g. during the modal welcome dialog above) can already have run
            // Shutdown() by the time execution gets back here - Show() on a window WPF has already
            // closed as part of that shutdown throws InvalidOperationException instead of quietly
            // doing nothing.
            if (ShouldShowMainWindow(Dispatcher.HasShutdownStarted))
                _mainWindow.Show();
        }
        else
        {
            // Nothing is on screen until the window is first asked for, so reads keep the slower
            // cadence of a hidden window until then.
            _mainWindow.ViewModel.WindowVisible = false;
        }

        _mainWindow.StartSettingsIniWatch();

        // The one visible trace of a restore: where the previous data went, or that nothing changed.
        if (_restoreOutcome != RestoreOutcome.NoPending)
        {
            var loc = LocalizationService.Instance;
            var notice = _restoreOutcome == RestoreOutcome.Restored && _restoredFrom is not null
                ? loc.Format("Backup.Restored", _restoredFrom)
                : loc["Backup.RestoreFailed"];
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                () => Views.ConfirmWindow.ShowInfo(null, notice));
        }

        // A later start (window hidden into the tray, or a --tray instance with no window at all)
        // signals this instead of exiting silently; the callback runs on a pool thread and marshals
        // itself to the UI thread. A second instance holds no such service on purpose: an ordinary
        // start has to reach the everyday copy, never this one.
        _singleInstance?.RegisterShowRequestHandler(() =>
            Dispatcher.BeginInvoke(() => _mainWindow?.ShowAndActivate()));
        // Setup about to replace the program file: quit the ordinary way so nothing keeps it open.
        _singleInstance?.RegisterExitRequestHandler(() =>
            Dispatcher.BeginInvoke(() =>
            {
                _logService?.LogInfo("Setup asked this copy to quit.");
                RequestShutdown();
            }));

#if DEBUG
        // Test-only, undocumented: forces a real DispatcherUnhandledException after startup so the
        // crash dialog and logging path can be proven end-to-end. Debug-only - a product has no
        // business shipping its own crash switch.
        if (args.Contains("--force-crash-for-test", StringComparer.OrdinalIgnoreCase))
            Dispatcher.BeginInvoke(() => throw new InvalidOperationException(
                "Forced crash for end-to-end crash-dialog verification (test-only)."));
#endif
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _logService?.LogInfo("Exit.");
        Dispose();
        base.OnExit(e);
    }

    /// <summary>Pure enough to unit-test: Show() on a window WPF has already closed as part of an
    /// in-flight Shutdown() throws InvalidOperationException instead of doing nothing, so OnStartup
    /// checks the dispatcher's own shutdown state first instead of finding out the hard way.</summary>
    internal static bool ShouldShowMainWindow(bool dispatcherHasShutdownStarted) => !dispatcherHasShutdownStarted;

    /// <summary>The one place that decides whether a tooltip is allowed to open at all - see the
    /// class-handler registration in OnStartup above. Marking the event handled here, rather than
    /// hiding the tooltip after the fact, means it never appears at all while the setting is off, not
    /// even for one frame. Takes the base RoutedEventArgs, not the concrete ToolTipEventArgs the real
    /// event carries - ToolTipEventArgs has no public constructor, so a test proving this decision
    /// needs the base type to build one at all.</summary>
    internal static void HandleToolTipOpening(AppSettings settings, RoutedEventArgs args)
    {
        if (!settings.ShowTooltips)
            args.Handled = true;
    }

    public void Dispose()
    {
        _startupDelayTimer?.Stop();
        _statsIndexerReindexTimer?.Stop();
        if (ReferenceEquals(StatsIndexerService.Shared, _statsIndexerService))
            StatsIndexerService.Shared = null;
        if (_statsIndexerService is { } indexer)
        {
            // Serializing the whole index can take a while: it runs off the UI thread and exit waits
            // for it only briefly. The file is a cache, so a save cut short costs nothing.
            try
            {
                Task.Run(indexer.SavePersistedSnapshot).Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // Saving failed; the next run rebuilds from the index.
            }
        }
        _statsIndexerService?.Dispose();
        if (_sharedFolderSync is { } sync)
        {
            // After the indexer stopped, so the copy is taken from a quiet index.
            sync.WriteAtExit();
            sync.Dispose();
            if (ReferenceEquals(SharedFolderSync.Shared, sync))
                SharedFolderSync.Shared = null;
        }
        _settingsStore?.Dispose();
        _singleInstance?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        HandleFatal(e.Exception);
        e.Handled = true;
        RequestShutdown();
    }

    // The quit waits this long for a portable update swap between its two renames to end.
    private static readonly TimeSpan SwapWaitOnQuit = TimeSpan.FromSeconds(10);

    /// <summary>Set once the app is on its way out (exit, logoff), so a window that closes as part of
    /// the teardown does not start follow-up work such as showing the widget again.</summary>
    internal static bool ShutdownRequested { get; private set; }

    internal static void MarkShutdownRequested() => ShutdownRequested = true;

    /// <summary>The one way to end the running app once the main window may exist: the window is marked
    /// as really closing first, because WPF ignores a cancelled Closing during a shutdown and would
    /// otherwise hide into the tray instead of saving and disposing. Shutdown calls made before the
    /// window exists (headless switches, the single-instance hand-over) use Shutdown directly.</summary>
    internal static void RequestShutdown()
    {
        MarkShutdownRequested();
        if (Current is App app)
            app._mainWindow?.PrepareForShutdown();
        PortableSwap.WaitForSwapEnd(SwapWaitOnQuit);
        Current?.Shutdown();
    }

    /// <summary>A background task nobody awaited failed: on record in the log, not fatal.</summary>
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        var inner = e.Exception.Flatten().InnerExceptions.FirstOrDefault() ?? e.Exception;
        _logService?.LogError($"A background task failed ({inner.GetType().Name}): {inner.Message}");
        e.SetObserved();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            HandleFatal(ex);
    }

    /// <summary>Logs first, then shows the dialog - a background-thread crash
    /// (AppDomain.UnhandledException can fire on any thread) must still reach the user instead of
    /// throwing InvalidOperationException from creating a window off the UI thread and being seen
    /// nowhere. The whole show attempt stays inside the try, so a dead dispatcher costs only the
    /// dialog, never a second crash.</summary>
    private void HandleFatal(Exception ex)
    {
        var details = PathSanitizer.Sanitize(ex.ToString());
        _logService?.LogError(details);

        try
        {
            FatalHandler.Show(
                () => new CrashWindow(details, AppPaths.LogsDirectory).ShowDialog(),
                Dispatcher.CheckAccess,
                action =>
                {
                    if (!FatalHandler.InvokeWhenResponsive(Dispatcher, action, TimeSpan.FromSeconds(5)))
                        _logService?.LogError("Crash dialog skipped: the interface did not respond.");
                },
                () => Dispatcher.HasShutdownStarted,
                () => _logService?.LogError("Crash dialog skipped: the application is already shutting down."));
        }
        catch (Exception dialogEx)
        {
            // The crash dialog itself must never mask the original error path.
            _logService?.LogError(dialogEx.ToString());
        }
    }
}
