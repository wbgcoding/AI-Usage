using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AiUsage.Io;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.ViewModels;

namespace AiUsage.Storage;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> under a data directory. Never lets
/// a persistence failure reach the caller as an exception - the worst case is running on defaults.
/// </summary>
public sealed partial class SettingsStore : IDisposable
{
    /// <summary>Internal, not private: <see cref="ViewModels.SettingsViewModel"/>'s own settings
    /// export writes through exactly these same options, so an exported file round-trips through
    /// <see cref="Validate"/> the same way the primary file does.</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DefaultFailedSaveRetryDelay = TimeSpan.FromSeconds(5);
    private const int MaxFlushAttempts = 3;
    private string _dataDirectory;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _failedSaveRetryDelay;
    private readonly ITimer _debounceTimer;
    private readonly LogService? _logService;
    private bool _backupFailureLogged;

    // Guards only the pending snapshot, the retry counter and the timer. Held for a few instructions,
    // never across file I/O, so RequestSave on the UI thread never waits for a disk write.
    private readonly object _saveGate = new();
    private AppSettings? _pendingSave;

    // Serializes the file write itself. The UI thread calls SaveNow while the debounce timer fires
    // FlushPendingSave on a pool thread; without this two writers can be inside the same
    // settings.json.tmp at once, and the loser of that race silently drops a setting. Always taken
    // before _saveGate, never the other way round.
    private readonly object _writeGate = new();

    /// <summary>Test seam: runs inside the write gate right before the file is written.</summary>
    internal Action? BeforeWrite { get; set; }

    // How many times FlushPendingSave has already tried (and failed) to save the current
    // _pendingSave snapshot - reset whenever a fresh RequestSave replaces it, or once a save finally
    // lands. See FlushPendingSave for the retry/give-up policy this drives.
    private int _flushAttempts;

    /// <summary>Set by <see cref="Load"/> when the file came from a newer schema version - saving is
    /// refused for the rest of this session so an older build never destroys the newer file.</summary>
    private bool _readOnly;

    /// <summary>Set by <see cref="Load"/> when a corrupt settings.json could not be moved aside and the
    /// session runs on the backup: the backup must not be overwritten with that corrupt file until a
    /// json write has landed. Guarded by <c>_writeGate</c>.</summary>
    private bool _primaryUnusable;

    /// <param name="failedSaveRetryDelay">Test seam: a shorter delay so a test proving the
    /// retry-then-give-up path does not have to wait out the real 5 seconds between attempts.</param>
    /// <param name="timeProvider">Test seam: a fake clock so a test proving the debounce or retry
    /// path does not have to wait out the real delay either - see <see cref="Services.RefreshScheduler"/>
    /// for the same pattern.</param>
    public SettingsStore(string? dataDirectory = null, TimeSpan? debounceDelay = null, LogService? logService = null,
        TimeSpan? failedSaveRetryDelay = null, TimeProvider? timeProvider = null)
    {
        _dataDirectory = dataDirectory ?? AppPaths.DataDirectory;
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        _failedSaveRetryDelay = failedSaveRetryDelay ?? DefaultFailedSaveRetryDelay;
        _logService = logService;
        var clock = timeProvider ?? TimeProvider.System;
        _debounceTimer = clock.CreateTimer(_ => FlushPendingSave(), state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Internal, not private: <see cref="ViewModels.SettingsViewModel"/>'s own "change data
    /// folder" flow needs to know exactly where this store is reading and writing today, rather than
    /// re-deriving it from <see cref="AppPaths.DataDirectory"/> - the two are expected to agree in
    /// production, but only this store's own field is the one a test can seed independently.</summary>
    internal string DataDirectory => _dataDirectory;

    private string SettingsFilePath => Path.Combine(_dataDirectory, AppPaths.SettingsFileName);

    /// <summary>Called once a "move my data" operation has already copied <c>settings.json</c> and
    /// its backup to <paramref name="dataDirectory"/> - every save from this point on lands in the
    /// new location.</summary>
    internal void Redirect(string dataDirectory)
    {
        lock (_writeGate)
        {
            _dataDirectory = dataDirectory;
            // The ini in the new folder is a copy of this one, never an edit waiting to be applied.
            _iniHandledHash = null;
        }

        RestartIniWatch();
    }

    /// <summary>The last-known-good copy, written just before every save overwrites the primary
    /// file - a valid file carrying a value nobody wanted still has somewhere to recover from,
    /// which "the primary parses fine" alone cannot catch.</summary>
    private string BackupFilePath => $"{SettingsFilePath}.bak";

    /// <summary>Set by the most recent <see cref="Load"/> when the file was newer than this app understands.</summary>
    public bool LastLoadWasFromNewerVersion { get; private set; }

    /// <summary>Set by the most recent <see cref="Load"/> when neither the settings file nor its backup
    /// existed: the very first start on this profile, not a damaged or unreadable file.</summary>
    public bool LastLoadWasFresh { get; private set; }

    /// <summary>True when the last <see cref="Load"/> had to create this PC's machine id: the caller
    /// saves once so the id survives the session.</summary>
    public bool MachineIdWasCreated { get; private set; }

    public AppSettings Load()
    {
        // Decided before the json is read: a damaged file is moved aside while loading.
        var iniIsCurrent = IniIsAtLeastAsNewAsJson();
        var settings = LoadCore();
        OverlayIni(settings, iniIsCurrent);
        MachineIdWasCreated = string.IsNullOrEmpty(settings.MachineId);
        if (MachineIdWasCreated)
            settings.MachineId = Guid.NewGuid().ToString("D");
        return settings;
    }

    private AppSettings LoadCore()
    {
        LastLoadWasFromNewerVersion = false;
        LastLoadWasFresh = false;
        _readOnly = false;
        _loadedFromBackup = false;
        _primaryUnusable = false;
        var path = SettingsFilePath;
        if (!File.Exists(path))
        {
            LastLoadWasFresh = !File.Exists(BackupFilePath);
            return LoadBackupOrDefault();
        }

        try
        {
            // File.ReadAllText, not AppEncoding.Utf8NoBom.GetString(File.ReadAllBytes(...)): the latter decodes a
            // leading BOM (if the file was ever saved by an external editor) as a literal U+FEFF
            // character, which then fails to parse as JSON and quarantines a perfectly good file.
            // File.ReadAllText auto-detects and strips a BOM, falling back to UTF-8 when there is none.
            var text = ReadAllTextWithRetry(path);
            var (loaded, refusal) = Validate(text, LogDroppedAccount);

            if (refusal == ImportRefusal.NewerVersion)
            {
                LastLoadWasFromNewerVersion = true;
                _readOnly = true;
                return CreateDefaultSettings();
            }

            if (loaded is null)
            {
                if (!QuarantineCorruptFile(path))
                    _primaryUnusable = true;
                return LoadBackupOrDefault();
            }

            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file could not be read, which says nothing about its content: it stays untouched and
            // nothing is saved over it this session, so a later start still finds the real settings.
            _readOnly = true;
            _logService?.LogError($"Settings: the file could not be read ({ex.GetType().Name}); running on defaults without saving.");
            return CreateDefaultSettings();
        }
    }

    /// <summary>The waits between the read attempts at start while another process holds the file
    /// (sharing or lock violation): about five seconds in all, because a session that gives up too
    /// early runs on defaults and would read accounts the user signed out.</summary>
    private static readonly TimeSpan[] ReadRetryDelays =
        [.. new[] { 150, 300, 600, 1200, 1200, 1500 }.Select(ms => TimeSpan.FromMilliseconds(ms))];

    /// <summary>Any other failure (denied access never heals by waiting) gets only a short second
    /// chance, so the start is not held up before a window exists.</summary>
    private static readonly TimeSpan[] ShortRetryDelays = [TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150)];

    private const int ErrorSharingViolation = unchecked((int)0x80070020);
    private const int ErrorLockViolation = unchecked((int)0x80070021);

    /// <summary>A sync client or virus scanner can hold the file for a moment. That is not corruption,
    /// so a retry with growing waits comes before the caller's quarantine-and-fall-back path.</summary>
    private static string ReadAllTextWithRetry(string path) =>
        ReadAllTextWithRetry(path, ReadRetryDelays, ShortRetryDelays, File.ReadAllText);

    /// <summary>Exposed so a test can use short waits and count the attempts.</summary>
    internal static string ReadAllTextWithRetry(
        string path, IReadOnlyList<TimeSpan> sharingDelays, IReadOnlyList<TimeSpan> otherDelays, Func<string, string> read)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return read(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var delays = ex is IOException { HResult: ErrorSharingViolation or ErrorLockViolation } ? sharingDelays : otherDelays;
                if (attempt >= delays.Count)
                    throw;
                Thread.Sleep(delays[attempt]);
            }
        }
    }

    /// <summary>Called once the primary file is gone or unusable - recovers from the last good save
    /// instead of falling straight back to defaults, when a usable backup exists.</summary>
    private AppSettings LoadBackupOrDefault()
    {
        var backupPath = BackupFilePath;
        if (!File.Exists(backupPath))
            return CreateDefaultSettings();

        try
        {
            // The primary read already waited out a held file; the backup gets only the short retries.
            var text = ReadAllTextWithRetry(backupPath, ShortRetryDelays, ShortRetryDelays, File.ReadAllText);
            var (loaded, refusal) = Validate(text, LogDroppedAccount);

            if (refusal == ImportRefusal.NewerVersion)
            {
                // Same refusal as the primary file's own newer-version path (see Load) - a backup
                // from a build ahead of this one must never be overwritten by this session's
                // defaults either.
                LastLoadWasFromNewerVersion = true;
                _readOnly = true;
                return CreateDefaultSettings();
            }

            if (loaded is null)
                return CreateDefaultSettings();

            _logService?.LogInfo("Settings: primary file missing or unusable, restored from settings.json.bak.");
            _loadedFromBackup = true;
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The backup may be the only good copy left: a session on defaults must not save over it.
            _readOnly = true;
            _logService?.LogError($"Settings: the backup could not be read ({ex.GetType().Name}); running on defaults without saving.");
            return CreateDefaultSettings();
        }
    }

    /// <summary>A brand new <see cref="AppSettings"/> is already valid for every other field via its
    /// own initializers, but <see cref="ProviderSettings.Order"/> needs its owning id to mean
    /// anything - every fallback path in <see cref="LoadBackupOrDefault"/> goes through this so tile
    /// order always matches <see cref="AppSettings.KnownProviderIds"/> instead of only one path
    /// remembering to fill it in.</summary>
    private static AppSettings CreateDefaultSettings()
    {
        var settings = new AppSettings { WindowLayer = WindowLayers.Normal };
        FillMissingProviders(settings);
        return settings;
    }

    /// <summary>Why <see cref="Validate"/> refused a file - both cases are shown to the user with the
    /// same generic message (<c>Settings.ImportRefused</c>); the distinction exists so <see cref="Load"/>
    /// can still tell "too new, never overwrite it" apart from "garbage, quarantine and recover".</summary>
    internal enum ImportRefusal { NewerVersion, Unparseable }

    /// <summary>
    /// The one gate every settings file goes through before the app trusts it - <see cref="Load"/>
    /// for the primary file and its backup, and <see cref="ViewModels.SettingsViewModel"/>'s own
    /// settings import for a file the user picked by hand. A schema version newer than this build
    /// understands, or anything that fails to parse into an <see cref="AppSettings"/> at all, is
    /// refused rather than trusted; anything else is filled in (<see cref="FillMissingProviders"/>)
    /// and clamped (<see cref="ClampToValidRanges"/>) exactly the way a good primary file always was.
    /// </summary>
    internal static (AppSettings? Settings, ImportRefusal? Refusal) Validate(string json, Action<string>? onDroppedAccount = null)
    {
        AppSettings? loaded;
        try
        {
            loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return (null, ImportRefusal.Unparseable);
        }

        if (loaded is null)
            return (null, ImportRefusal.Unparseable);

        if (loaded.SchemaVersion > AppSettings.CurrentSchemaVersion)
            return (null, ImportRefusal.NewerVersion);

        FillMissingProviders(loaded, onDroppedAccount);
        LegacyWindowLabels.Migrate(loaded, MainViewModel.TrayWindowLabelPrefix);
        MigrateThresholds(loaded, HasProperty(json, nameof(AppSettings.DefaultThresholdWeekly)),
            HasProperty(json, nameof(AppSettings.DefaultThresholdWeeklyEnabled)));
        MigrateOtherThreshold(loaded, HasProperty(json, nameof(AppSettings.DefaultThresholdOther)),
            HasProperty(json, nameof(AppSettings.DefaultThresholdOtherEnabled)));
        MigrateWindowLayer(loaded);
        MigrateStatsPerDayView(loaded);
        MigrateQuietWeekend(loaded);
        MigrateShowAttentionMark(loaded);
        MigrateRetiredLocalOnly(loaded);
        ClampToValidRanges(loaded);
        return (loaded, null);
    }

    /// <summary>Keeps the first own threshold per window kind, clamps its percentage and drops an entry
    /// that is missing or names no window kind.</summary>
    internal static List<ThresholdOverride> CleanThresholdOverrides(List<ThresholdOverride>? overrides)
    {
        var clean = new List<ThresholdOverride>();
        foreach (var own in overrides ?? [])
        {
            if (own?.KindValue is not { } kind || clean.Any(kept => kept.KindValue == kind))
                continue;
            clean.Add(new ThresholdOverride { Kind = kind.ToString(), Percent = SettingsRanges.ClampThreshold(own.Percent), Enabled = own.Enabled });
        }

        return clean;
    }

    private static bool HasProperty(string json, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.EnumerateObject().Any(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A file from before the two thresholds: the weekly default (and its switch) takes the
    /// old single default, so every window keeps firing where it did; each account that had its own
    /// values switched on keeps the kinds that differ from the default of that kind as own thresholds,
    /// and the old block is cleared so it is never written back.</summary>
    internal static void MigrateThresholds(AppSettings settings, bool hasWeeklyDefault, bool hasWeeklyDefaultEnabled)
    {
        if (!hasWeeklyDefault)
            settings.DefaultThresholdWeekly = settings.DefaultThreshold;
        if (!hasWeeklyDefaultEnabled)
            settings.DefaultThresholdWeeklyEnabled = settings.DefaultThresholdEnabled;

        var fiveHour = SettingsRanges.ClampThreshold(settings.DefaultThreshold);
        var weekly = SettingsRanges.ClampThreshold(settings.DefaultThresholdWeekly);
        foreach (var provider in settings.Providers.Values)
        {
            var legacy = provider.LegacyThresholds;
            provider.LegacyThresholds = null;
            if (legacy is not { UseCustom: true })
                continue;

            provider.ThresholdOverrides ??= [];
            AddOwnIfDiffers(provider, WindowKind.FiveHour, legacy.FiveHour, legacy.FiveHourEnabled, fiveHour, settings.DefaultThresholdEnabled);
            AddOwnIfDiffers(provider, WindowKind.Weekly, legacy.Weekly, legacy.WeeklyEnabled, weekly, settings.DefaultThresholdWeeklyEnabled);
            AddOwnIfDiffers(provider, WindowKind.Other, legacy.Other, legacy.OtherEnabled, weekly, settings.DefaultThresholdWeeklyEnabled);
        }
    }

    /// <summary>A file from before the own default for other windows: it takes the weekly default (and
    /// its switch), which those windows used until then, so nothing fires earlier or later.</summary>
    internal static void MigrateOtherThreshold(AppSettings settings, bool hasOtherDefault, bool hasOtherDefaultEnabled)
    {
        if (!hasOtherDefault)
            settings.DefaultThresholdOther = settings.DefaultThresholdWeekly;
        if (!hasOtherDefaultEnabled)
            settings.DefaultThresholdOtherEnabled = settings.DefaultThresholdWeeklyEnabled;
    }

    private static void AddOwnIfDiffers(
        ProviderSettings provider, WindowKind kind, double percent, bool enabled, double defaultPercent, bool defaultEnabled)
    {
        var clamped = SettingsRanges.ClampThreshold(percent);
        if (Math.Abs(clamped - defaultPercent) < 0.001 && enabled == defaultEnabled)
            return;
        if (provider.ThresholdOverrides.Any(own => own.KindValue == kind))
            return;
        provider.ThresholdOverrides.Add(new ThresholdOverride { Kind = kind.ToString(), Percent = clamped, Enabled = enabled });
    }

    /// <summary>A file that does not name a window level yet takes it from the old always-on-top flag
    /// (no flag either: a normal window); the flag is cleared so it is never written back. A named level
    /// that is not one of the three (the retired desktop level among them) falls back to a normal window.
    /// A file that had click-through on opens with the overlay level, which is what that switch became.</summary>
    internal static void MigrateWindowLayer(AppSettings settings)
    {
        settings.WindowLayer = WindowLayers.Normalize(settings.WindowLayer ?? WindowLayers.FromLegacy(settings.LegacyAlwaysOnTop));
        settings.LegacyAlwaysOnTop = null;
        if (settings.LegacyClickThrough == true)
            settings.WindowLayer = WindowLayers.Overlay;
        settings.LegacyClickThrough = null;
    }

    /// <summary>A file with the old "quiet all weekend" switch on opens with Saturday and Sunday unchecked
    /// in the weekday list; the old key is cleared so it is never written back.</summary>
    /// <summary>Only Codex still has a local source next to its web session. A Claude or Gemini account
    /// that an older version set to "local sources only" read no live numbers at all, so it becomes an
    /// account that is not read (sign-in kept) instead of silently starting web reads again.</summary>
    internal static void MigrateRetiredLocalOnly(AppSettings settings)
    {
        foreach (var (accountId, provider) in settings.Providers)
        {
            if (!provider.LocalOnly)
                continue;
            var providerId = settings.Accounts.TryGetValue(accountId, out var real) ? real : accountId;
            if (providerId == "codex")
                continue;
            provider.ReadingOff = true;
            provider.LocalOnly = false;
        }
    }

    /// <summary>The old global "show the waiting mark" switch, when it was off, switches the mark off for
    /// every provider the file already has; the old key is cleared so it is never written back.</summary>
    internal static void MigrateShowAttentionMark(AppSettings settings)
    {
        if (settings.LegacyShowAttentionMark == false)
        {
            foreach (var provider in settings.Providers.Values)
                provider.AttentionDisabled = true;
        }

        settings.LegacyShowAttentionMark = null;
    }

    internal static void MigrateQuietWeekend(AppSettings settings)
    {
        if (settings.LegacyQuietWeekend == true)
        {
            settings.AllDaysAllowed = false;
            settings.QuietDays = QuietHours.NormalizeDays([.. settings.QuietDays ?? [], nameof(DayOfWeek.Saturday), nameof(DayOfWeek.Sunday)]);
        }

        settings.LegacyQuietWeekend = null;
    }

    /// <summary>A file that left the statistics on a weekday or hour chart (the old day-grouping switch, or
    /// the weekday or hour grouping of a later version) opens on the weekday by hour grid now, which holds
    /// both; the old key is cleared.</summary>
    internal static void MigrateStatsPerDayView(AppSettings settings)
    {
        if (settings.StatsGrouping == "Day" && settings.LegacyStatsPerDayView is "Weekday" or "Hour")
            settings.StatsGrouping = "WeekdayHour";
        settings.LegacyStatsPerDayView = null;
        if (settings.StatsGrouping is "Weekday" or "Hour")
            settings.StatsGrouping = "WeekdayHour";
    }

    /// <summary>Debounced entry point: a burst of changes (a dragged slider) collapses into one write.</summary>
    public void RequestSave(AppSettings settings)
    {
        if (_readOnly)
            return; // loaded from a newer version - never overwrite it with this session's defaults

        var snapshot = SnapshotForSave(settings);
        if (snapshot is null)
            return; // the previous file stays as it is

        lock (_saveGate)
        {
            _pendingSave = snapshot;
            _flushAttempts = 0;
            _debounceTimer.Change(_debounceDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// A deep copy the debounce timer can serialize later without racing whatever the caller (almost
    /// always the UI thread, right after this same call returns) does to <paramref name="settings"/>
    /// next. It goes through the same JSON form that gets saved, taken on the calling thread, so every
    /// nested collection (providers, accounts, window sizes, path maps) is private to the snapshot.
    /// A number that is not finite (the file format has no spelling for it) is first reset to its
    /// default. Null, after a log line, when the copy cannot be made at all - a collection changed
    /// under it, say - so the caller keeps the previous file instead of throwing into the UI.
    /// </summary>
    private AppSettings? SnapshotForSave(AppSettings settings)
    {
        try
        {
            NonFiniteNumbers.Reset(settings);
            return JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, JsonOptions), JsonOptions);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NotSupportedException or JsonException)
        {
            _logService?.LogError($"Settings: save skipped, the settings could not be copied ({ex.GetType().Name}).");
            return null;
        }
    }

    /// <summary>Resets every NaN or infinite <c>double</c> / <c>double?</c> in a settings object graph
    /// to the value a fresh instance of the same class has.</summary>
    private static class NonFiniteNumbers
    {
        private const int MaxDepth = 8;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo[]> PropertiesByType = new();

        private static PropertyInfo[] PropertiesOf(Type type) =>
            PropertiesByType.GetOrAdd(type, static t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance));

        public static void Reset(object target, int depth = 0)
        {
            if (depth > MaxDepth)
                return;

            object? defaults = null;
            foreach (var property in PropertiesOf(target.GetType()))
            {
                if (!property.CanRead || property.GetIndexParameters().Length > 0)
                    continue;

                var type = property.PropertyType;
                if (type == typeof(double) || type == typeof(double?))
                {
                    if (property.CanWrite && property.GetValue(target) is double value && !double.IsFinite(value))
                    {
                        defaults ??= CreateDefaults(target.GetType());
                        property.SetValue(target, defaults is null ? (type == typeof(double) ? 0.0 : null) : property.GetValue(defaults));
                    }
                }
                else if (!type.IsValueType && type != typeof(string))
                {
                    ResetChildren(property.GetValue(target), depth + 1);
                }
            }
        }

        private static void ResetChildren(object? value, int depth)
        {
            if (value is null)
                return;

            if (value is System.Collections.IDictionary dictionary)
            {
                foreach (var item in dictionary.Values)
                    ResetChild(item, depth);
            }
            else if (value is System.Collections.IEnumerable items)
            {
                foreach (var item in items)
                    ResetChild(item, depth);
            }
            else
            {
                Reset(value, depth);
            }
        }

        private static void ResetChild(object? item, int depth)
        {
            if (item is not null && item is not string && !item.GetType().IsValueType)
                ResetChildren(item, depth);
        }

        private static object? CreateDefaults(Type type)
        {
            try
            {
                return Activator.CreateInstance(type);
            }
            catch (Exception ex) when (ex is MissingMethodException or TargetInvocationException)
            {
                return null;
            }
        }
    }

    /// <summary>For a destructive step that must not wait for the debounce: saves a snapshot of
    /// <paramref name="settings"/> now and drops any queued save, which is older than this state and
    /// would otherwise write it back over this one. Returns whether the write landed.</summary>
    public bool SaveImmediately(AppSettings settings)
    {
        if (_readOnly)
            return false;

        var snapshot = SnapshotForSave(settings);
        if (snapshot is null)
            return false;

        return SaveNow(snapshot);
    }

    /// <summary>Writes immediately - atomic (tmp file + move), never throws outward. Returns whether
    /// the write actually landed, so <see cref="FlushPendingSave"/> can tell a failed save apart from
    /// a successful one instead of discarding the snapshot either way.</summary>
    public bool SaveNow(AppSettings settings)
    {
        if (_readOnly)
            return false; // loaded from a newer version - never overwrite it with this session's defaults

        lock (_writeGate)
        {
            // Whatever RequestSave queued earlier is older than this state and must not land after it.
            lock (_saveGate)
            {
                _pendingSave = null;
                _flushAttempts = 0;
                _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            return WriteSnapshot(settings);
        }
    }

    /// <summary>The raw atomic write. Callers hold <c>_writeGate</c>.</summary>
    private bool WriteSnapshot(AppSettings settings)
    {
        if (_readOnly)
            return false;

        try
        {
            BeforeWrite?.Invoke();
            Directory.CreateDirectory(_dataDirectory);
            NonFiniteNumbers.Reset(settings);
            settings.SchemaVersion = AppSettings.CurrentSchemaVersion;

            // The ini goes first, so the json records the hash of the ini that is really on disk: a
            // write the ini lock or a pending hand edit stopped keeps the hash of the file still there,
            // and the next start does not take that older file for a new hand edit.
            var ini = AppEncoding.Utf8NoBom.GetBytes(SettingsIni.Write(settings));
            TryWriteIni(ini);
            settings.IniHash = _iniHandledHash ?? "";
            var json = JsonSerializer.Serialize(settings, JsonOptions);

            // Snapshot the previous state before it is overwritten - a valid file carrying a
            // value nobody wanted has no other way back once the new one lands.
            // A corrupt primary that could not be moved aside never becomes the backup.
            if (!_primaryUnusable && File.Exists(SettingsFilePath))
                TryBackUpCurrentFile();

            AtomicFile.WriteAllBytes(SettingsFilePath, AppEncoding.Utf8NoBom.GetBytes(json));
            _primaryUnusable = false;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            // A caller that hands this its own still-mutable AppSettings directly (every SaveNow
            // call outside RequestSave's own snapshot) can still race a concurrent change to
            // Accounts or Providers while this serializes it. Logged rather than silently dropped
            // like the cases below, since it means a setting change was lost, not merely delayed.
            _logService?.LogError($"Settings: save failed, a collection changed while writing: {ex.Message}");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // A save that cannot land must not take the app down with it - the caller decides
            // whether and how to retry. ArgumentException covers a NaN/Infinity value the
            // serializer refuses; this runs on a timer thread, where anything uncaught ends the process.
            // The exception's own message often carries the file path (IOException,
            // UnauthorizedAccessException), so only its type is named here, never that message
            // verbatim - otherwise a save that cannot land would stay invisible instead of merely
            // silent about where.
            _logService?.LogError($"Settings: save did not land ({ex.GetType().Name}).");
            return false;
        }
    }

    /// <summary>Copies the current file over the backup. The backup is a courtesy: a locked or
    /// read-only one is logged once and the save goes on without it. Called under <c>_writeGate</c>.</summary>
    private void TryBackUpCurrentFile()
    {
        // Copied beside it first, so a copy that breaks off halfway never truncates the last good backup.
        var temporary = BackupFilePath + ".tmp";
        try
        {
            File.Copy(SettingsFilePath, temporary, overwrite: true);
            File.Move(temporary, BackupFilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Io.QuietDelete.Delete(temporary);

            if (_backupFailureLogged)
                return;
            _backupFailureLogged = true;
            _logService?.LogError($"Settings: the backup copy could not be written ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Writes whatever <see cref="RequestSave"/> last queued. A failed write keeps the snapshot
    /// pending and re-arms the debounce timer at a longer, fixed delay instead of the normal
    /// debounce one, for up to <see cref="MaxFlushAttempts"/> attempts total - a setting changed
    /// right before the disk briefly becomes unwritable (a sync client, an antivirus scan) is not
    /// silently dropped the moment that happens. Once every attempt has failed, the snapshot is
    /// dropped and one line is logged; the change stays lost for this session rather than retrying
    /// forever against a disk that is simply gone.
    /// <paramref name="allowRetry"/> is false only from <see cref="Dispose"/>, which flushes once on
    /// the way out and must not re-arm a timer it is about to dispose.
    /// </summary>
    private void FlushPendingSave(bool allowRetry = true)
    {
        lock (_writeGate)
        {
            AppSettings? settings;
            lock (_saveGate)
                settings = _pendingSave;
            if (settings is null)
                return;

            var saved = WriteSnapshot(settings);

            lock (_saveGate)
            {
                // A RequestSave that arrived during the write replaced the snapshot and re-armed the
                // timer itself; this outcome then belongs to a snapshot nobody waits for any more.
                if (!ReferenceEquals(_pendingSave, settings))
                    return;

                if (saved)
                {
                    _pendingSave = null;
                    _flushAttempts = 0;
                    return;
                }

                _flushAttempts++;
                if (!allowRetry || _flushAttempts >= MaxFlushAttempts)
                {
                    _pendingSave = null;
                    _flushAttempts = 0;
                    _logService?.LogError("Settings: giving up on a pending save after repeated failures.");
                    return;
                }

                _debounceTimer.Change(_failedSaveRetryDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>Adds a fresh entry for any account key missing one entirely or carrying a JSON
    /// <c>null</c> (a hand-edited <c>"codex": null</c> deserializes fine despite the property's
    /// non-nullable C# type - nullable reference types are a compile-time check only), then gives
    /// every entry still carrying the -1 sentinel (a brand new entry, or an older settings.json saved
    /// before <see cref="ProviderSettings.Order"/> existed) its position from this key's own index in
    /// the combined list below - an explicit order already on disk is never touched. The key set is
    /// <see cref="AppSettings.KnownProviderIds"/> (every provider's own first account) plus whatever
    /// <see cref="AppSettings.Accounts"/> adds beyond that (a further account of any provider) - for a settings
    /// file with no extra accounts the two lists hold the same keys, so this changes nothing for
    /// the common case.</summary>
    private static void FillMissingProviders(AppSettings settings, Action<string>? onDroppedAccount = null)
    {
        settings.Accounts ??= AppSettings.CreateDefaultAccounts();
        // A hand-edited entry such as "codex": "claude" would build a second provider under a key
        // another one already owns, which the scheduler cannot start with.
        foreach (var badKey in settings.Accounts.Where(kv => !IsValidAccountEntry(kv.Key, kv.Value)).Select(kv => kv.Key).ToList())
        {
            settings.Accounts.Remove(badKey);
            onDroppedAccount?.Invoke(badKey);
        }

        if (settings.Accounts.Count == 0)
            settings.Accounts = AppSettings.CreateDefaultAccounts();

        settings.Providers ??= [];
        settings.WebUsagePaths ??= [];
        settings.CopilotAccountLogins ??= [];
        settings.StatsSectionsCollapsed ??= [];
        settings.StatsProjectNames = Stats.ProjectMaps.Names(settings.StatsProjectNames);
        settings.StatsProjectMerges = Stats.ProjectMaps.Merges(settings.StatsProjectMerges);
        settings.StatsExtraFolders ??= [];
        settings.StatsHiddenSections ??= [];
        // A hand-edited "someId": null for a key that is neither known nor an account would otherwise
        // survive to the clamping below and every later lookup.
        foreach (var nullKey in settings.Providers.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList())
            settings.Providers.Remove(nullKey);
        var keys = AppSettings.KnownProviderIds.Concat(settings.Accounts.Keys).Distinct().ToList();
        for (var i = 0; i < keys.Count; i++)
        {
            var id = keys[i];
            if (!settings.Providers.TryGetValue(id, out var provider) || provider is null)
            {
                provider = new ProviderSettings();
                settings.Providers[id] = provider;
            }
        }

        AssignMissingOrders(settings);
    }

    /// <summary>Gives every provider entry still carrying the -1 sentinel its position from the key's
    /// own index in the known providers followed by the extra accounts; an explicit order is kept.</summary>
    internal static void AssignMissingOrders(AppSettings settings)
    {
        var keys = AppSettings.KnownProviderIds.Concat(settings.Accounts.Keys).Distinct().ToList();
        for (var i = 0; i < keys.Count; i++)
        {
            if (settings.Providers.TryGetValue(keys[i], out var provider) && provider is not null && provider.Order < 0)
                provider.Order = i;
        }
    }

    /// <summary>An account key is its provider id (the first account) or the provider id, a hash and a
    /// number of 2 or more (a further account).</summary>
    private static bool IsValidAccountEntry(string key, string? providerId)
    {
        if (providerId is null || !AppSettings.KnownProviderIds.Contains(providerId))
            return false;
        if (key == providerId)
            return true;

        return key.StartsWith(providerId + "#", StringComparison.Ordinal)
            && int.TryParse(key.AsSpan(providerId.Length + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var number)
            && number >= 2;
    }

    // The key text is never logged: a hand-edited file can hold anything in it.
    private void LogDroppedAccount(string key) =>
        _logService?.LogInfo("Settings: ignored an account entry with an invalid key.");

    /// <summary>
    /// A hand-edited or older settings.json can carry a value outside what the UI would ever
    /// produce (e.g. "refreshSeconds": 0, or a retention short enough that no chart range covers
    /// it) - every consumer (the scheduler, the Settings window's range picker) assumes an
    /// already-valid value, so this is the one place that guarantees it.
    /// </summary>
    private static void ClampToValidRanges(AppSettings settings)
    {
        settings.RefreshSeconds = SettingsRanges.ClampRefreshSeconds(settings.RefreshSeconds);
        settings.RemoteRefreshMinutes = SettingsRanges.ClampRemoteRefreshMinutes(settings.RemoteRefreshMinutes);
        settings.HiddenRefreshMinutes = HiddenRefresh.Normalize(settings.HiddenRefreshMinutes);
        settings.HistoryRetentionDays = SettingsRanges.SnapRetentionDays(settings.HistoryRetentionDays);
        settings.DefaultThreshold = SettingsRanges.ClampThreshold(settings.DefaultThreshold);
        settings.DefaultThresholdWeekly = SettingsRanges.ClampThreshold(settings.DefaultThresholdWeekly);
        settings.DefaultThresholdOther = SettingsRanges.ClampThreshold(settings.DefaultThresholdOther);

        var availableRanges = SettingsRanges.AvailableChartRanges(settings.HistoryRetentionDays);
        if (availableRanges.Count > 0 && availableRanges.All(option => option.Value != settings.ChartRange))
            settings.ChartRange = availableRanges[0].Value;

        // Case-insensitive like the startup parse of the same value, and stored under the canonical
        // spelling, so a hand-edited "dark" means Dark instead of silently becoming Nebula.
        settings.Theme = CanonicalEnumName<AppTheme>(settings.Theme, nameof(AppTheme.Nebula));

        // "Auto" is not an AppTheme-style enum member - it is the sentinel meaning "no manual override".
        // A value that is not a defined member (such as a dropped stage) loads as "Auto".
        if (settings.TileDensity != "Auto")
            settings.TileDensity = CanonicalEnumName<TileDensity>(settings.TileDensity, "Auto");

        settings.QuietDays = QuietHours.NormalizeDays(settings.QuietDays);
        settings.ForecastLeadMinutes = AppSettings.NormalizeForecastLeadMinutes(settings.ForecastLeadMinutes);
        settings.StatsOpenRange = StatsDisplayChoices.NormalizeOpenRange(settings.StatsOpenRange);
        settings.StatsWeekStart = StatsDisplayChoices.NormalizeWeekStart(settings.StatsWeekStart);
        settings.StatsHiddenSections = StatsDisplayChoices.NormalizeHiddenSections(settings.StatsHiddenSections);
        settings.ZoomPercent = WindowZoom.Normalize(settings.ZoomPercent);
        settings.TaskbarButton = TaskbarButtonPolicy.Normalize(settings.TaskbarButton);
        settings.HideProviderAction = HideProviderActions.Normalize(settings.HideProviderAction);

        settings.TileOrderMode = string.Equals(settings.TileOrderMode, "ByUsage", StringComparison.OrdinalIgnoreCase)
            ? "ByUsage"
            : "Custom";

        settings.Window ??= new WindowSettings();
        ClampWindow(settings.Window);

        settings.MachineId = BackupService.TryNormalizeMachineId(settings.MachineId, out var machineId) ? machineId : "";
        settings.ImportedMachines = CleanImportedMachines(settings.ImportedMachines);

        foreach (var provider in settings.Providers.Values)
        {
            provider.ThresholdOverrides = CleanThresholdOverrides(provider.ThresholdOverrides);
            provider.HiddenWindows ??= [];
            provider.AccountName = ProviderSettings.NormalizeAccountName(provider.AccountName);
            provider.DensityPin = ProviderSettings.NormalizeDensityPin(provider.DensityPin);
            provider.RefreshMinutes = ProviderSettings.NormalizeRefreshMinutes(provider.RefreshMinutes);
            provider.UnusedEarlyDays = SettingsRanges.ClampUnusedEarlyDays(provider.UnusedEarlyDays);
        }

        // Keyed by account key; a mode the provider behind it does not offer reads back as Level.
        foreach (var (accountKey, provider) in settings.Providers)
            provider.BarColorMode = BarColorModes.Normalize(provider.BarColorMode, ProviderRegistry.BaseProviderId(accountKey));
    }

    private const int MaxImportedMachines = 50;

    /// <summary>The imported-PC list from a file: valid distinct ids only, tidy names, a sane length.</summary>
    private static List<ImportedMachine> CleanImportedMachines(List<ImportedMachine>? list)
    {
        var clean = new List<ImportedMachine>();
        foreach (var item in list ?? [])
        {
            if (item is null || !BackupService.TryNormalizeMachineId(item.Id, out var id) || clean.Any(m => m.Id == id))
                continue;
            clean.Add(new ImportedMachine
            {
                Id = id,
                Name = BackupService.CleanMachineName(item.Name, id),
                Imported = item.Imported,
                SharedCopyWritten = item.SharedCopyWritten,
            });
            if (clean.Count == MaxImportedMachines)
                break;
        }

        return clean;
    }

    private static string CanonicalEnumName<TEnum>(string? value, string fallback) where TEnum : struct, Enum =>
        Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed.ToString() : fallback;

    /// <summary>A hand-edited window block can carry a negative size or a non-finite position - every
    /// consumer downstream (MainWindow's Width/Height setters, WindowPlacementService) assumes a sane
    /// rectangle to start from.</summary>
    private static void ClampWindow(WindowSettings window)
    {
        window.Vertical ??= new LayoutSizes();
        window.Horizontal ??= new LayoutSizes();
        ClampLayoutSizes(window.Vertical);
        ClampLayoutSizes(window.Horizontal);
        window.SettingsWidth = ClampDimension(window.SettingsWidth, 480);
        window.Left = double.IsFinite(window.Left) ? window.Left : 100;
        window.Top = double.IsFinite(window.Top) ? window.Top : 100;
    }

    private static void ClampLayoutSizes(LayoutSizes sizes)
    {
        // The floor of the smallest zoom: a size remembered at 90 % must survive a restart.
        sizes.Width = ClampDimension(sizes.Width, WindowPlacementService.MinWidthFor(WindowZoom.MinFactor));
        sizes.Height = sizes.Height is { } height ? ClampDimension(height, WindowPlacementService.MinWindowHeight * WindowZoom.MinFactor) : null;
    }

    private static double ClampDimension(double value, double min) =>
        double.IsFinite(value) ? Math.Max(min, value) : min;

    /// <summary>How many quarantined copies of a settings file stay in the data folder.</summary>
    private const int KeptCorruptCopies = 2;

    /// <summary>Moves a corrupt file aside. Returns whether the move landed.</summary>
    private static bool QuarantineCorruptFile(string path)
    {
        try
        {
            File.Move(path, $"{path}.corrupt-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort - the caller runs on defaults either way
            return false;
        }

        try
        {
            DeleteOlderCorruptCopies(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the move landed; an older copy that cannot be listed or deleted stays
        }

        return true;
    }

    /// <summary>Keeps the newest <see cref="KeptCorruptCopies"/> quarantined copies of
    /// <paramref name="path"/> and deletes the rest. The stamp in the name sorts by time.</summary>
    internal static void DeleteOlderCorruptCopies(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
            return;

        var older = Directory.EnumerateFiles(directory, Path.GetFileName(path) + ".corrupt-*")
            .OrderByDescending(file => file, StringComparer.OrdinalIgnoreCase)
            .Skip(KeptCorruptCopies);
        foreach (var file in older)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a copy held open stays for the next time
            }
        }
    }

    /// <summary>Flushes a still-pending debounced save before disposing the timer - otherwise a
    /// setting changed just before app exit (e.g. a slider drag followed immediately by "Exit" from
    /// the tray) would be silently lost.</summary>
    public void Dispose()
    {
        // One attempt only, never the retry-with-a-longer-delay FlushPendingSave otherwise
        // uses: the app is exiting either way, and re-arming a timer this method is about to
        // dispose would just be discarded, not actually retried.
        FlushPendingSave(allowRetry: false);
        StopIniWatch();

        lock (_saveGate)
        {
            // Does not wait for a callback already in flight, so this cannot deadlock against a
            // timer thread queued on the gate: that callback finds nothing pending and returns.
            _debounceTimer.Dispose();
        }
    }
}
