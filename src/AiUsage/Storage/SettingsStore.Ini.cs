using System.Security.Cryptography;
using System.Text;
using AiUsage.Io;
using AiUsage.Models;

namespace AiUsage.Storage;

/// <summary>
/// settings.ini beside settings.json: written after every save, laid over the json at start when it
/// holds an edit, and watched while the app runs so a saved edit applies within two seconds.
/// The app's own writes are told apart from an edit by the content hash of the file.
/// </summary>
public sealed partial class SettingsStore
{
    private static readonly TimeSpan DefaultIniDebounce = TimeSpan.FromSeconds(2);

    /// <summary>Hash of the ini content the app already knows: its own last write or an edit it has
    /// applied. Null when nothing is known yet, so the next save writes the file whatever it holds.
    /// Guarded by <c>_writeGate</c>.</summary>
    private string? _iniHandledHash;

    /// <summary>Set while an edit is being applied: the save that follows may write the file even
    /// though it still holds the edit.</summary>
    private volatile bool _applyingIni;

    private readonly object _iniWatchGate = new();
    private FileSystemWatcher? _iniWatcher;
    private System.Threading.Timer? _iniDebounceTimer;
    private Action<string>? _onIniEdited;
    private TimeSpan _iniDebounce = DefaultIniDebounce;

    internal string IniFilePath => Path.Combine(_dataDirectory, SettingsIni.FileName);

    /// <summary>The lines of settings.ini the last <see cref="Load"/> could not use.</summary>
    public IReadOnlyList<IniError> LastIniErrors { get; private set; } = [];

    /// <summary>Writes settings.ini when it is missing or was not read at start, so there is always a
    /// file to open and edit. A whole save, so the json carries the new file's hash.</summary>
    public void EnsureIniFile(AppSettings settings)
    {
        if (_readOnly)
            return;

        lock (_writeGate)
        {
            if (_iniHandledHash is not null && File.Exists(IniFilePath))
                return;
            WriteSnapshot(settings);
        }
    }

    /// <summary>Starts watching settings.ini. <paramref name="onExternalEdit"/> gets the text of an edit
    /// once the file has been quiet for <paramref name="debounce"/> (2 s), on a timer thread, and must
    /// apply it before it returns. The app's own writes never reach it.</summary>
    public void WatchIni(Action<string> onExternalEdit, TimeSpan? debounce = null)
    {
        ArgumentNullException.ThrowIfNull(onExternalEdit);
        lock (_iniWatchGate)
        {
            _onIniEdited = onExternalEdit;
            _iniDebounce = debounce ?? DefaultIniDebounce;
            _iniDebounceTimer ??= new System.Threading.Timer(_ => CheckIniForEdit(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        RestartIniWatch();
    }

    private void RestartIniWatch()
    {
        lock (_iniWatchGate)
        {
            _iniWatcher?.Dispose();
            _iniWatcher = null;
            if (_onIniEdited is null)
                return;

            try
            {
                Directory.CreateDirectory(_dataDirectory);
                var watcher = new FileSystemWatcher(_dataDirectory, SettingsIni.FileName)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                };
                watcher.Changed += OnIniFileEvent;
                watcher.Created += OnIniFileEvent;
                watcher.Renamed += OnIniFileEvent;
                // A lost event (buffer overflow) still leads to one look at the file.
                watcher.Error += (_, _) => OnIniFileEvent(null, null);
                watcher.EnableRaisingEvents = true;
                _iniWatcher = watcher;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                _logService?.LogError($"Settings: settings.ini cannot be watched ({ex.GetType().Name}); edits apply at the next start.");
            }
        }
    }

    private void OnIniFileEvent(object? sender, EventArgs? e)
    {
        lock (_iniWatchGate)
            _iniDebounceTimer?.Change(_iniDebounce, Timeout.InfiniteTimeSpan);
    }

    private void StopIniWatch()
    {
        lock (_iniWatchGate)
        {
            _onIniEdited = null;
            _iniWatcher?.Dispose();
            _iniWatcher = null;
            _iniDebounceTimer?.Dispose();
            _iniDebounceTimer = null;
        }
    }

    /// <summary>Runs on the debounce timer: hands an edit the app has not seen yet to the callback.</summary>
    private void CheckIniForEdit()
    {
        Action<string>? callback;
        lock (_iniWatchGate)
            callback = _onIniEdited;
        if (callback is null)
            return;

        // Read and compare under the gate: a save that replaces the ini between an unguarded read and the
        // compare would make the stale bytes look like a user edit and lay old values over the live ones.
        byte[] bytes;
        string hash;
        string? before;
        lock (_writeGate)
        {
            if (!TryReadIni(out bytes))
                return;

            hash = HashOf(bytes);
            if (hash == _iniHandledHash)
                return;
            before = _iniHandledHash;
        }

        _applyingIni = true;
        try
        {
            callback(Decode(bytes));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A timer thread: anything uncaught would end the process.
            _logService?.LogError($"Settings: an edit of settings.ini could not be applied ({ex.GetType().Name}).");
        }
        finally
        {
            _applyingIni = false;
        }

        lock (_writeGate)
        {
            // No save rewrote the file while the edit applied (nothing changed): the edit is known now.
            if (_iniHandledHash == before)
                _iniHandledHash = hash;
        }
    }

    private bool IniIsAtLeastAsNewAsJson()
    {
        try
        {
            if (!File.Exists(IniFilePath))
                return false;
            if (!File.Exists(SettingsFilePath))
                return true;
            // Only asked for a json without an ini hash. Such a json is newer than the ini when it was
            // written by something that did not know the ini (an older version, a hand edit).
            return File.GetLastWriteTimeUtc(IniFilePath) >= File.GetLastWriteTimeUtc(SettingsFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Set by a start that had to fall back to settings.json.bak: the ini then belongs to a
    /// later save than the json, not to an edit, and is written again instead of read.</summary>
    private bool _loadedFromBackup;

    /// <summary>Lays an edited ini over the loaded settings. An ini the last save wrote itself (its hash
    /// is the one the json carries) holds no edit; without that hash (a json from a version without
    /// the ini) only an ini at least as new as the json counts.</summary>
    private void OverlayIni(AppSettings settings, bool iniIsCurrent)
    {
        LastIniErrors = [];
        lock (_writeGate)
            _iniHandledHash = null;
        if (_readOnly || _loadedFromBackup || !TryReadIni(out var bytes))
            return;

        var hash = HashOf(bytes);
        if (hash == settings.IniHash)
        {
            lock (_writeGate)
                _iniHandledHash = hash;
            return;
        }

        if (string.IsNullOrEmpty(settings.IniHash) && !iniIsCurrent)
            return;

        LastIniErrors = SettingsIni.Parse(Decode(bytes), settings);
        LogIniErrors(LastIniErrors);
        lock (_writeGate)
            _iniHandledHash = HashOf(bytes);
    }

    /// <summary>Logs the line numbers only: a value can be a folder path.</summary>
    internal void LogIniErrors(IReadOnlyList<IniError> errors)
    {
        foreach (var error in errors)
            _logService?.LogInfo($"Settings: settings.ini line {error.Line} ignored, the old value stays.");
    }

    /// <summary>Called under <c>_writeGate</c> right before the json is written. An edit that is still
    /// waiting for the watcher is never overwritten; it applies first and the save after it writes.</summary>
    private void TryWriteIni(byte[] bytes)
    {
        try
        {
            var path = IniFilePath;
            var exists = File.Exists(path);
            if (!_applyingIni && _iniHandledHash is { } handled && exists && HashOf(File.ReadAllBytes(path)) != handled)
                return;

            var hash = HashOf(bytes);
            if (exists && hash == _iniHandledHash)
                return;

            AtomicFile.WriteAllBytes(path, bytes);
            _iniHandledHash = hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logService?.LogError($"Settings: settings.ini could not be written ({ex.GetType().Name}).");
        }
    }

    private bool TryReadIni(out byte[] bytes)
    {
        byte[] read = [];
        try
        {
            ReadAllTextWithRetry(IniFilePath, ShortRetryDelays, ShortRetryDelays, path =>
            {
                read = File.ReadAllBytes(path);
                return "";
            });
            bytes = read;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            bytes = [];
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logService?.LogError($"Settings: settings.ini could not be read ({ex.GetType().Name}).");
            bytes = [];
            return false;
        }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>UTF-8 unless the editor saved a byte order mark of another encoding. A file that is not
    /// valid UTF-8 was saved in the system's ANSI code page (an older editor's default), so umlauts in a
    /// folder path are read as written instead of turning into replacement characters.</summary>
    internal static string Decode(byte[] bytes)
    {
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), StrictUtf8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            return AnsiEncoding().GetString(bytes);
        }
    }

    private static Encoding AnsiEncoding() =>
        CodePagesEncodingProvider.Instance.GetEncoding(0)
        ?? CodePagesEncodingProvider.Instance.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage)
        ?? Encoding.Latin1;

    private static string HashOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
