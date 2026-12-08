using System.Text;
using AiUsage.Services;

namespace AiUsage.Storage;

/// <summary>
/// Resolves where this app's own data lives: in the user profile, whether the app was installed or
/// copied somewhere as a single file; only a portable copy with a "data" folder beside its exe keeps
/// its data there instead. Never throws: a permission problem just falls back to the next candidate,
/// down to %TEMP%.
/// </summary>
public static class AppPaths
{
    internal const string AppFolderName = AiUsage.Services.AppInfo.ProductName;

    // Names of the files the data directory holds beside the stats database.
    internal const string SettingsFileName = "settings.json";
    internal const string NotificationsFileName = "notifications.json";
    internal const string HistoryFilePrefix = "history-";
    internal const string HistoryFileExtension = ".jsonl";

    /// <summary>Name of the one small file that can redirect the whole data directory elsewhere -
    /// see <see cref="LocationPointerFile"/>.</summary>
    private const string PointerFileName = "location.txt";

    private static readonly Lazy<string> LazyDataDirectory = new(() =>
    {
        var directory = ResolveDataDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.GetTempPath(), out var unreachable,
            RunningExeFolder, AiUsage.Services.AppInfo.IsInstalled, _secondInstancePointer);
        _unreachableAtStart = unreachable;
        return directory;
    });

    /// <summary>The folder the pointer file named at start when it could not be used, else null.</summary>
    private static string? _unreachableAtStart;

    /// <summary>Set once by a completed "move my data" operation - see
    /// <see cref="ViewModels.SettingsViewModel"/>. Checked before the lazily-resolved default so a
    /// move takes effect for the rest of the running process without a restart.</summary>
    private static string? _overrideDirectory;

    /// <summary>The folder <see cref="SetStartRedirect"/> chose at start, so the note about an
    /// unreachable pointer target holds until a later move replaces it.</summary>
    private static string? _startRedirect;

    /// <summary>Test seam only: the floor <see cref="ClearOverrideForTests"/> falls back to instead of
    /// null - see that method for why null is never safe once a test process is running.</summary>
    private static string? _overrideFloorForTests;

    public static string DataDirectory => _overrideDirectory ?? LazyDataDirectory.Value;

    /// <summary>The folder the user chose for the data when the pointer file names one that was not
    /// available at start (a drive that is not plugged in, a share that is asleep), so this session
    /// runs in the default folder; null otherwise, and again once the data was moved in this session.</summary>
    public static string? UnreachableDataFolder
    {
        get
        {
            _ = DataDirectory;
            return _overrideDirectory is null || _overrideDirectory == _startRedirect ? _unreachableAtStart : null;
        }
    }

    /// <summary>How a folder is a poor home for the token index, which keeps a rollback journal
    /// beside it: a network share or a drive that can go away, and a folder a sync client uploads half written.</summary>
    public enum FolderRisk { None, Unc, NetworkDrive, RemovableDrive, CloudSync }

    private static readonly string[] CloudSyncFolderNames = ["Dropbox", "Google Drive", "My Drive", "iCloudDrive"];

    /// <summary>Classifies <paramref name="path"/> against the real drives and the OneDrive folders of
    /// this account.</summary>
    public static FolderRisk ClassifyFolderRisk(string path) => ClassifyFolderRisk(path, RealDriveType, RealCloudSyncRoots());

    /// <summary>The pure decision: <paramref name="driveTypeOf"/> answers for a drive root such as
    /// <c>D:\</c>, <paramref name="cloudRoots"/> are folders a sync client owns. A path that cannot be
    /// read counts as no risk, since the writability check right after refuses it anyway.</summary>
    internal static FolderRisk ClassifyFolderRisk(string path, Func<string, DriveType> driveTypeOf, IEnumerable<string> cloudRoots)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return FolderRisk.None;
        }

        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            return FolderRisk.Unc;
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            full = full[4..];
        else if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return FolderRisk.Unc;

        switch (driveTypeOf(Path.GetPathRoot(full) ?? ""))
        {
            case DriveType.Network:
                return FolderRisk.NetworkDrive;
            case DriveType.Removable:
                return FolderRisk.RemovableDrive;
        }

        foreach (var root in cloudRoots)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(root) && IsUnderRoot(full, root))
                    return FolderRisk.CloudSync;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                // A root that is no path says nothing about this folder.
            }
        }

        var segments = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(segment => CloudSyncFolderNames.Contains(segment, StringComparer.OrdinalIgnoreCase))
            ? FolderRisk.CloudSync
            : FolderRisk.None;
    }

    private static DriveType RealDriveType(string root)
    {
        try
        {
            return root.Length == 0 ? DriveType.Unknown : new DriveInfo(root).DriveType;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return DriveType.Unknown;
        }
    }

    private static readonly string[] CloudSyncEnvironmentVariables = ["OneDrive", "OneDriveConsumer", "OneDriveCommercial"];

    private static IEnumerable<string> RealCloudSyncRoots() =>
        CloudSyncEnvironmentVariables
            .Select(Environment.GetEnvironmentVariable)
            .Where(value => !string.IsNullOrWhiteSpace(value))!;

    /// <summary>Which of the three cases <see cref="DataDirectory"/> currently is, for
    /// <see cref="Views.SettingsWindow"/> to say alongside the path itself - see
    /// <see cref="ClassifyDataDirectory(string,string,string)"/> for how the three are told apart.</summary>
    public enum DataFolderKind { Default, Chosen, Fallback, PortableBeside }

    /// <summary>Classifies <see cref="DataDirectory"/> against the real ApplicationData and Temp
    /// folders.</summary>
    public static DataFolderKind ClassifyDataDirectory() => ClassifyDataDirectory(
        DataDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Path.GetTempPath(),
        AiUsage.Services.AppInfo.IsInstalled ? null : PortableDataFolder(RunningExeFolder));

    /// <summary>True while this portable copy keeps its data in the "data" folder next to its exe.</summary>
    internal static bool IsPortableBeside => ClassifyDataDirectory() == DataFolderKind.PortableBeside;

    /// <summary>
    /// Exposed for testing the decision itself against fake roots, without touching the real
    /// %APPDATA% or %TEMP% - the pure counterpart to <see cref="ResolveDataDirectory"/>: a directory
    /// that is neither the ordinary profile candidate nor the temp candidate can only be there because
    /// a pointer file sent it there, so it counts as chosen even though nothing here reads the pointer
    /// file itself.
    /// </summary>
    internal static DataFolderKind ClassifyDataDirectory(
        string dataDirectory, string appDataRoot, string tempRoot, string? portableFolder = null)
    {
        if (portableFolder is not null && SameDirectory(dataDirectory, portableFolder))
            return DataFolderKind.PortableBeside;
        if (SameDirectory(dataDirectory, Path.Combine(tempRoot, AppFolderName)))
            return DataFolderKind.Fallback;
        if (SameDirectory(dataDirectory, Path.Combine(appDataRoot, AppFolderName)))
            return DataFolderKind.Default;
        return DataFolderKind.Chosen;
    }

    /// <summary>True when both name the same folder: full paths, no case, a trailing separator ignored.</summary>
    internal static bool SameDirectory(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> itself or lies inside
    /// it - boundary-safe, so a sibling folder that merely shares the root as a string prefix
    /// (<c>C:\Temp2</c> against root <c>C:\Temp</c>) is never mistaken for being under it.</summary>
    internal static bool IsUnderRoot(string path, string root)
    {
        var fullPath = StripDevicePrefix(Path.GetFullPath(path));
        var fullRoot = StripDevicePrefix(Path.GetFullPath(root)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullPath.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Drops the <c>\\?\</c> or <c>\\.\</c> device prefix of a full path so it compares like the
    /// plain drive path it names; a UNC path under either prefix is left alone.</summary>
    private static string StripDevicePrefix(string full) =>
        (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
        && !full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
        && !full.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase)
            ? full[4..]
            : full;

    /// <summary>Test seam only: redirects <see cref="LocationPointerFile"/> under a fake root instead
    /// of the real ApplicationData folder, so a test never writes the real
    /// <c>%APPDATA%\AI-Usage\location.txt</c>.</summary>
    private static string? _pointerRootOverride;

    /// <summary>Always at the same, well-known place - <c>%APPDATA%\AI-Usage\location.txt</c> - never
    /// wherever the data currently lives, so a user (or this app) can always find it again even after
    /// the data itself moved somewhere else entirely.</summary>
    public static string LocationPointerFile => Path.Combine(
        _pointerRootOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        AppFolderName, _secondInstancePointer ? SecondInstanceMode.FolderName : "", PointerFileName);

    /// <summary>True once this process runs as the second instance: its pointer file then lives in its
    /// own subfolder, so moving its data never rewrites the everyday copy's pointer.</summary>
    private static bool _secondInstancePointer;

    /// <summary>Switches <see cref="LocationPointerFile"/> to the second instance's own file.</summary>
    internal static void UseSecondInstancePointer() => _secondInstancePointer = true;

    internal static bool IsSecondInstance => _secondInstancePointer;

    /// <summary>The folder the everyday copy keeps its data in: what its pointer file names, else the
    /// default profile folder. Read only, so it is safe to ask from the second instance.</summary>
    internal static string EverydayDataDirectory()
    {
        var candidate = Path.Combine(
            _pointerRootOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);
        return ResolvePointer(Path.Combine(candidate, PointerFileName), tempRoot: null, probeWritable: false, out var pointed)
            == PointerUse.Usable ? pointed : candidate;
    }

    /// <summary>Exposed so a test can name a fake temp root: the real one holds every test folder.</summary>
    internal static string? ReadPointedDirectory(string tempRoot) => ReadPointedDirectory(tempRoot, out _);

    /// <summary><paramref name="unreachableTarget"/> is the folder the pointer named when it could not
    /// be used (not writable right now), else null.</summary>
    internal static string? ReadPointedDirectory(string tempRoot, out string? unreachableTarget)
    {
        unreachableTarget = null;
        var use = ResolvePointer(LocationPointerFile, tempRoot, probeWritable: true, out var directory);
        if (use == PointerUse.Unwritable)
            unreachableTarget = directory;
        return use == PointerUse.Usable ? directory : null;
    }

    /// <summary>The start-time choice of a process that does not use the lazily resolved folder (the
    /// second instance): sets the folder and remembers the pointer target that could not be used, so
    /// it is reported like the everyday copy reports it.</summary>
    internal static void SetStartRedirect(string directory, string? unreachableTarget)
    {
        _overrideDirectory = _startRedirect = directory;
        _unreachableAtStart = unreachableTarget;
    }

    /// <summary>Test seam only: see <see cref="_pointerRootOverride"/>.</summary>
    internal static void SetPointerRootOverride(string root) => _pointerRootOverride = root;

    /// <summary>Test seam only: undoes <see cref="SetPointerRootOverride"/> so one test's fake pointer
    /// root does not leak into whichever test happens to run in this process next.</summary>
    internal static void ClearPointerRootOverrideForTests()
    {
        _pointerRootOverride = null;
        _secondInstancePointer = false;
        _startRedirect = null;
        _unreachableAtStart = null;
    }

    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>Written into a data folder that is not the default one. The uninstaller removes the
    /// app's files from a moved folder only when this file is there, so a pointer into a folder the
    /// app never used cannot make it delete anything.</summary>
    public const string DataMarkerFileName = "ai-usage-data.marker";

    private const string DataMarkerText = "AI-Usage data folder. The uninstaller removes the app's own files here when you choose to remove its data.";

    /// <summary>Writes the marker into <see cref="DataDirectory"/> when that is a folder the user chose.
    /// Best effort: a folder that cannot be written simply has none, and the uninstaller then leaves it alone.</summary>
    public static void EnsureDataMarker() => EnsureDataMarker(
        DataDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Path.GetTempPath(),
        AiUsage.Services.AppInfo.IsInstalled ? null : PortableDataFolder(RunningExeFolder));

    /// <summary>Exposed so a test can name fake roots. The "data" folder beside a portable exe is not a
    /// chosen folder (the exe's own folder owns it), so it gets no marker.</summary>
    internal static void EnsureDataMarker(string dataDirectory, string appDataRoot, string tempRoot, string? portableFolder = null)
    {
        try
        {
            if (ClassifyDataDirectory(dataDirectory, appDataRoot, tempRoot, portableFolder) != DataFolderKind.Chosen)
                return;

            var marker = Path.Combine(dataDirectory, DataMarkerFileName);
            if (File.Exists(marker))
                return;

            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(marker, DataMarkerText, Io.AppEncoding.Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    public static string HistoryFile(string accountKey) =>
        Path.Combine(DataDirectory, $"{HistoryFilePrefix}{SanitizeAccountKeyForFileName(accountKey)}{HistoryFileExtension}");

    /// <summary>An account key as a file name fragment: anything outside letters, digits, '-' and '_'
    /// becomes '-' ("claude#2" -> "claude-2"). A result with no letter or digit gets a short hash of
    /// the key appended, so it is never empty and two such keys never collide. History files and web
    /// profile folders all go through here.</summary>
    public static string SanitizeAccountKeyForFileName(string accountKey)
    {
        var sanitized = string.Concat(accountKey.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
        if (sanitized.Any(char.IsAsciiLetterOrDigit))
            return sanitized;

        var suffix = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(accountKey)))[..8].ToLowerInvariant();
        return sanitized.Length == 0 ? suffix : $"{sanitized}-{suffix}";
    }

    /// <summary>Makes <see cref="DataDirectory"/> return <paramref name="directory"/> for the rest of
    /// the running process, without touching <see cref="LazyDataDirectory"/> - a completed move
    /// writes the pointer file first (see <see cref="ViewModels.SettingsViewModel"/>), then calls this
    /// so every store already open in this process starts using the new location immediately.</summary>
    internal static void SetOverride(string directory) => _overrideDirectory = directory;

    /// <summary>Test seam only: undoes <see cref="SetOverride"/> so one test's completed "move my
    /// data" does not leak into the next test. Falls back to
    /// <see cref="_overrideFloorForTests"/>, never to null, so a test never resolves the real profile
    /// folder.</summary>
    internal static void ClearOverrideForTests() => _overrideDirectory = _overrideFloorForTests;

    /// <summary>Test seam only: installs the one safety net an entire test run relies on - see
    /// <see cref="ClearOverrideForTests"/> - called once, before the first test, by the test
    /// assembly's own module initializer.</summary>
    internal static void EstablishOverrideFloorForTests(string directory) =>
        _overrideDirectory = _overrideFloorForTests = directory;

    /// <summary>
    /// Exposed for testing the decision itself against fake roots, without touching the real
    /// %APPDATA% or %TEMP%. A pointer file naming a directory that is actually writable always wins,
    /// even over the ordinary profile folder - it exists only because a user or this app deliberately
    /// chose to move the data there.
    /// </summary>
    internal static string ResolveDataDirectory(string appDataRoot, string tempRoot) =>
        ResolveDataDirectory(appDataRoot, tempRoot, out _);

    /// <summary><paramref name="unreachablePointerTarget"/> is the folder the pointer file named when
    /// that folder could not be used (it is logged once, the path without the user's name), else null.</summary>
    internal static string ResolveDataDirectory(string appDataRoot, string tempRoot, out string? unreachablePointerTarget) =>
        ResolveDataDirectory(appDataRoot, tempRoot, out unreachablePointerTarget, exeFolder: null, installed: true, secondInstance: false);

    /// <summary>Name of the folder that makes a portable copy keep its data beside its exe.</summary>
    internal const string PortableFolderName = "data";

    private static string? RunningExeFolder =>
        Environment.ProcessPath is { Length: > 0 } exe ? Path.GetDirectoryName(exe) : null;

    /// <summary>The "data" folder next to the exe when it exists and this copy may use it: a portable
    /// copy only (an installed one never picks it up) and not the second instance, which keeps its own
    /// folder below the profile. Null otherwise. Nothing is created; the folder must already be there.</summary>
    internal static string? PortableDataFolder(string? exeFolder)
    {
        if (string.IsNullOrEmpty(exeFolder))
            return null;
        var folder = Path.Combine(exeFolder, PortableFolderName);
        return Directory.Exists(folder) ? folder : null;
    }

    /// <summary>
    /// The same decision with the running exe's folder, whether this copy is installed and whether it is
    /// the second instance as parameters. A portable, first-instance copy with a writable "data" folder
    /// next to its exe uses that folder before anything else: the pointer file is not read and nothing
    /// is written below the profile. A "data" folder that cannot be written is logged once into the
    /// profile folder and the usual rules apply.
    /// </summary>
    internal static string ResolveDataDirectory(
        string appDataRoot, string tempRoot, out string? unreachablePointerTarget,
        string? exeFolder, bool installed, bool secondInstance)
    {
        unreachablePointerTarget = null;
        var appDataCandidate = Path.Combine(appDataRoot, AppFolderName);

        if (!installed && !secondInstance && PortableDataFolder(exeFolder) is { } beside)
        {
            if (TryEnsureWritableDirectory(beside))
                return beside;
            LogService.AppendTo(Path.Combine(appDataCandidate, "logs"),
                "The data folder next to the program is not writable; this session uses the profile folder.");
        }

        switch (ResolvePointer(Path.Combine(appDataCandidate, PointerFileName), tempRoot, probeWritable: true, out var pointedDirectory))
        {
            case PointerUse.Usable:
                return pointedDirectory;
            case PointerUse.InTempRoot:
                LogService.AppendTo(Path.Combine(appDataCandidate, "logs"),
                    "Ignored a data-folder pointer into the temp directory.");
                break;
            case PointerUse.Unwritable:
                unreachablePointerTarget = pointedDirectory;
                LogService.AppendTo(Path.Combine(appDataCandidate, "logs"),
                    $"The data folder {pointedDirectory} is not available; this session uses the default folder.");
                break;
        }

        TryCreatePrivateDirectory(appDataCandidate);
        if (TryEnsureWritableDirectory(appDataCandidate))
            return appDataCandidate;

        var tempCandidate = Path.Combine(tempRoot, AppFolderName);
        TryEnsureWritableDirectory(tempCandidate); // best effort - this is already the last resort
        return tempCandidate;
    }

    /// <summary>The folder the headless <c>--status</c> call reads from, found without creating,
    /// probing or logging anything, since a status line runs it on every refresh. Same order as
    /// <see cref="ResolveDataDirectory"/>; the folder beside the exe and the pointer target count only
    /// when they hold a status file.</summary>
    internal static string StatusDataDirectory => FindStatusDirectory(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Path.GetTempPath(),
        RunningExeFolder, AiUsage.Services.AppInfo.IsInstalled);

    internal static string FindStatusDirectory(string appDataRoot, string tempRoot, string? exeFolder, bool installed)
    {
        var appDataCandidate = Path.Combine(appDataRoot, AppFolderName);
        if (!installed && PortableDataFolder(exeFolder) is { } beside && File.Exists(AiUsage.Services.StatusFileWriter.PathIn(beside)))
            return beside;
        if (ResolvePointer(Path.Combine(appDataCandidate, PointerFileName), tempRoot, probeWritable: false, out var pointed) == PointerUse.Usable
            && File.Exists(AiUsage.Services.StatusFileWriter.PathIn(pointed)))
            return pointed;
        if (Directory.Exists(appDataCandidate))
            return appDataCandidate;
        var tempCandidate = Path.Combine(tempRoot, AppFolderName);
        return Directory.Exists(tempCandidate) ? tempCandidate : appDataCandidate;
    }

    // What a pointer file amounts to: none (absent or unreadable), a target under the temp root (never
    // followed), a target no folder can be made at or written in, or a folder to use.
    private enum PointerUse { None, InTempRoot, Unwritable, Usable }

    /// <summary>The one reading of a pointer file every caller goes through. <paramref name="tempRoot"/>
    /// null skips the temp rule; <paramref name="probeWritable"/> false skips the writability check,
    /// which creates the folder when it is missing.</summary>
    private static PointerUse ResolvePointer(string pointerPath, string? tempRoot, bool probeWritable, out string directory)
    {
        if (!TryReadPointer(pointerPath, out directory))
            return PointerUse.None;
        if (tempRoot is not null && IsUnderRoot(directory, tempRoot))
            return PointerUse.InTempRoot;
        if (!probeWritable)
            return PointerUse.Usable;
        // A pointed folder that does not exist yet is made closed to other accounts, like the default one.
        TryCreatePrivateDirectory(directory);
        return TryEnsureWritableDirectory(directory) ? PointerUse.Usable : PointerUse.Unwritable;
    }

    private static bool TryReadPointer(string pointerPath, out string directory)
    {
        directory = "";
        try
        {
            if (!File.Exists(pointerPath))
                return false;

            var text = File.ReadAllText(pointerPath).Trim();
            if (text.Length == 0 || text.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(text))
                return false;

            // The full form is what the callers compare and create; a text that has none (a bare
            // "\\", a stream suffix, too long) is no pointer.
            directory = Path.GetFullPath(text);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the app's own leftover temp files under <see cref="DataDirectory"/>: the ones <see
    /// cref="SettingsStore.SaveNow"/>, <see cref="HistoryStore"/>'s atomic rewrite and the
    /// notification state write leave behind when the process dies before moving them into place.
    /// The data folder may be any folder the user picked, so a <c>*.tmp</c> file under another name
    /// is never touched. A file is deleted only once it is at least an hour old, so a write in
    /// progress right now is safe. Called once at startup, the same way <see
    /// cref="Providers.Parsing.AntigravityStateReader.CleanUpLeftoverSnapshots()"/> does for its own
    /// temp folder. The statistics snapshot and the project color cache in the machine-local cache
    /// folder are swept the same way.
    /// </summary>
    public static void CleanUpLeftoverTempFiles()
    {
        CleanUpLeftoverTempFiles(DataDirectory);
        CleanUpLeftoverTempFiles(Services.StartupProfile.CacheDirectory, IsOwnCacheTempFileName);
    }

    /// <summary>Exposed so a test can plant a leftover in a folder of its own.</summary>
    internal static void CleanUpLeftoverTempFiles(string directory) => CleanUpLeftoverTempFiles(directory, IsOwnTempFileName);

    internal static void CleanUpLeftoverTempFiles(string directory, Func<string, bool> isOwnTempFileName)
    {
        try
        {
            if (!Directory.Exists(directory))
                return;

            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);
            foreach (var path in Directory.EnumerateFiles(directory, "*.tmp"))
            {
                if (!isOwnTempFileName(Path.GetFileName(path)))
                    continue;

                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                        File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // best effort - a file still being written or held open is simply left for the
                    // next startup to try again.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static bool IsOwnCacheTempFileName(string name) =>
        name.StartsWith(Stats.StatsSnapshotFile.FileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(Stats.ProjectColorResolver.CacheFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(Stats.Pricing.ModelPriceList.CacheFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(Stats.Pricing.FallbackPriceList.CacheFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(Stats.Pricing.EurRate.CacheFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(Stats.Pricing.PriceDownloader.TempFilePrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsOwnTempFileName(string name) =>
        name.StartsWith(SettingsFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(SettingsIni.FileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("status.json.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(NotificationsFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(BackupService.PendingFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(BackupService.JournalFileName + ".", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(BackupService.PendingCopyFileName + ".", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith(HistoryFilePrefix, StringComparison.OrdinalIgnoreCase)
            && name.Contains(HistoryFileExtension + ".", StringComparison.OrdinalIgnoreCase))
        || (name.StartsWith("stats.v", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".bak.tmp", StringComparison.OrdinalIgnoreCase));

    /// <summary>Creates <paramref name="path"/> when it does not exist yet, open only to the current
    /// user, SYSTEM and the administrators: a folder made on another drive would otherwise inherit that
    /// drive's defaults, which commonly let every signed-in account read it. An existing folder is
    /// left as the user set it up. Best effort - the writability check that follows decides.</summary>
    internal static void TryCreatePrivateDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var directory = new DirectoryInfo(path);
            if (directory.Exists)
                return;
            if (directory.Parent is { } parent)
                Directory.CreateDirectory(parent.FullName);

            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var owners = new List<System.Security.Principal.SecurityIdentifier>
            {
                new(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
                new(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null),
            };
            using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                if (identity.User is not { } user)
                    return;
                owners.Insert(0, user);
            }

            foreach (var sid in owners)
            {
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    sid, System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
            }

            directory.Create(security);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException or InvalidOperationException)
        {
            // A drive without permissions (FAT, a share) or a refused ACL: the plain creation below
            // still applies.
        }
    }

    /// <summary>Internal, not private: <see cref="ViewModels.SettingsViewModel"/>'s own "change data
    /// folder" flow needs the exact same writability check before it trusts a user-picked folder.</summary>
    internal static bool TryEnsureWritableDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probePath = Path.Combine(path, $".write-probe-{Guid.NewGuid():N}");
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            // A pointer naming something no folder can be created at (an embedded NUL, say) counts
            // as unwritable, so the caller falls back instead of failing the whole start.
            return false;
        }
    }
}
