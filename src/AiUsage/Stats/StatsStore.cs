using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using AiUsage.Storage;
using Microsoft.Data.Sqlite;

namespace AiUsage.Stats;

/// <summary>
/// The token usage index's own store: <c>%APPDATA%\AI-Usage\stats.db</c>, read once by <see
/// cref="StatsIndexer"/> and by <see cref="StatsAggregator"/>'s caller, written incrementally as new
/// session lines are found. Own schema version, in its own table - a database written by a future
/// build with a higher version is left alone rather than risking a rewrite that silently drops
/// whatever that version added, the same contract <see cref="Storage.HistoryStore"/> already keeps
/// for its own file. Never throws: every operation degrades to "nothing indexed yet" rather than
/// crashing the window that shows it.
/// </summary>
public sealed partial class StatsStore
{
    // Bumped with every schema change; EnsureSchema migrates v4 and newer in place and rebuilds anything older.
    internal const int SchemaVersion = 10;

    // Null for the production store, which follows AppPaths.DataDirectory on every open, so a moved
    // data folder takes the index along without rebuilding any store that already exists.
    private readonly string? _fixedDirectory;

    private string DatabasePath => DatabasePathIn(_fixedDirectory ?? AppPaths.DataDirectory);

    /// <summary>The data folder of a test store; null for the production store.</summary>
    internal string? FixedDirectory => _fixedDirectory;

    /// <summary>The index's file name inside the data folder.</summary>
    internal const string DatabaseFileName = "stats.db";

    private static string DatabasePathIn(string dataDirectory) => Path.Combine(dataDirectory, DatabaseFileName);
    private readonly int _busyTimeoutMs;

    // Where a damaged index is reported; the production store writes to the app log.
    private readonly Action<string>? _logError;

    public StatsStore()
    {
        _busyTimeoutMs = 2000;
        _logError = message => Services.LogService.Shared.LogError(message);
    }

    /// <summary>Test seam: a temp directory instead of the real data folder, and optionally a
    /// shorter busy timeout than the production default of 2000 ms - see <see cref="EnsureSchema"/>
    /// - so a test that deliberately holds the write lock does not have to wait out the real one.</summary>
    internal StatsStore(string dataDirectory, int busyTimeoutMs = 2000, Action<string>? logError = null)
    {
        _fixedDirectory = dataDirectory;
        _busyTimeoutMs = busyTimeoutMs;
        _logError = logError;
    }

    /// <summary>Copies the index from one data folder into another through SQLite's own backup, which
    /// stays consistent even while the indexer is writing. Nothing to copy is not an error. Throws
    /// <see cref="SqliteException"/> or an IO exception when the copy cannot be made, so the caller
    /// can keep the old folder.</summary>
    internal static void CopyIndex(string sourceDirectory, string destinationDirectory)
    {
        var sourcePath = DatabasePathIn(sourceDirectory);
        if (!File.Exists(sourcePath))
            return;

        var destinationPath = DatabasePathIn(destinationDirectory);
        var sourceConnectionString = new SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        var destinationConnectionString = new SqliteConnectionStringBuilder { DataSource = destinationPath, Pooling = false }.ToString();
        using var source = new SqliteConnection(sourceConnectionString);
        using var destination = new SqliteConnection(destinationConnectionString);
        // The copy replaces whatever schema the destination file had.
        ForgetDatabase(Path.GetFullPath(destinationPath));
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
    }

    /// <summary>A consistent copy of the index file at <paramref name="sourcePath"/> through SQLite's own
    /// backup (never a raw file copy, which can catch a write half done), for a backup zip. The source
    /// is opened read-only and the destination file must not exist yet. With <paramref name="pagesPerStep"/>
    /// above zero the copy runs in steps of that many pages and calls <paramref name="betweenSteps"/>
    /// between them, so the source is free for a writer in the gaps (a write in between restarts the
    /// copy); otherwise it is one step that holds the source for the whole copy.</summary>
    internal static void SnapshotIndex(string sourcePath, string destinationPath, int pagesPerStep = -1, Action? betweenSteps = null)
    {
        var sourceConnectionString = new SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        var destinationConnectionString = new SqliteConnectionStringBuilder { DataSource = destinationPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var source = new SqliteConnection(sourceConnectionString);
        using var destination = new SqliteConnection(destinationConnectionString);
        source.Open();
        destination.Open();
        if (pagesPerStep <= 0)
        {
            source.BackupDatabase(destination);
            return;
        }

        var backup = SQLitePCL.raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup is null || backup.IsInvalid)
            SqliteException.ThrowExceptionForRC(SQLitePCL.raw.sqlite3_errcode(destination.Handle), destination.Handle);

        try
        {
            var waits = 0;
            while (true)
            {
                var result = SQLitePCL.raw.sqlite3_backup_step(backup, pagesPerStep);
                if (result == SQLitePCL.raw.SQLITE_DONE)
                    break;
                if (result == SQLitePCL.raw.SQLITE_BUSY || result == SQLitePCL.raw.SQLITE_LOCKED)
                {
                    // A writer holds the source: wait for it, but not for ever.
                    if (++waits > MaxSnapshotWaits)
                        SqliteException.ThrowExceptionForRC(result, destination.Handle);
                }
                else if (result == SQLitePCL.raw.SQLITE_OK)
                    waits = 0;
                else
                    SqliteException.ThrowExceptionForRC(result, destination.Handle);

                betweenSteps?.Invoke();
            }
        }
        finally
        {
            SQLitePCL.raw.sqlite3_backup_finish(backup);
        }
    }

    private const int MaxSnapshotWaits = 400;

    /// <summary>Test seam: runs in an open that met damage, after it let go of the store gate and before
    /// it asks for the quarantine.</summary>
    internal Action? BeforeQuarantine { get; init; }

    /// <summary>Test seam: runs between the copy of a weekly copy and its move into place.</summary>
    internal Action? BeforeRestoreMove { get; init; }

    /// <summary>The data folder this store keeps its index in.</summary>
    internal string DataDirectory => _fixedDirectory ?? AppPaths.DataDirectory;

    /// <summary>Folder inside the data folder that holds the weekly copies of the index.</summary>
    internal const string WeeklyCopyFolder = "stats-backups";

    private const int KeptWeeklyCopies = 3;
    private const int WeeklyCopyPagesPerStep = 200;
    private const int WeeklyCopyIntervalDays = 7;
    private const string WeeklyCopyDateFormat = "yyyy-MM-dd";

    private static string WeeklyCopyPath(string folder, DateOnly date) =>
        Path.Combine(folder, "stats-" + date.ToString(WeeklyCopyDateFormat, CultureInfo.InvariantCulture) + ".db");

    // The copies named stats-yyyy-MM-dd.db, newest first; anything else in the folder is ignored. A copy
    // dated after today (the clock was set back) counts as dated today, the write time tells it from a
    // real copy of today.
    private static List<(DateOnly Date, string Path)> ListWeeklyCopies(string folder, DateOnly today)
    {
        var copies = new List<(DateOnly, string)>();
        if (!Directory.Exists(folder))
            return copies;

        foreach (var path in Directory.EnumerateFiles(folder, "stats-*.db"))
        {
            var name = Path.GetFileName(path);
            if (name.Length == "stats-yyyy-MM-dd.db".Length
                && DateOnly.TryParseExact(name.AsSpan(6, WeeklyCopyDateFormat.Length), WeeklyCopyDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                copies.Add((date, path));
        }

        return copies
            .OrderByDescending(copy => copy.Item1 > today ? today : copy.Item1)
            .ThenByDescending(copy => File.GetLastWriteTimeUtc(copy.Item2))
            .ToList();
    }

    /// <summary>Writes a consistent copy of the index into <c>stats-backups</c> when the newest copy is a
    /// week old or there is none, and keeps the three newest. The copy is made under a temporary name
    /// and moved into place, so a half written file never counts as a copy. Reads the index through
    /// SQLite's backup API, so the running app is not held up. Every IO failure is logged and swallowed.</summary>
    internal void WriteWeeklyCopy(string dataDirectory, DateTimeOffset now)
    {
        try
        {
            var folder = Path.Combine(dataDirectory, WeeklyCopyFolder);
            if (Directory.Exists(folder))
            {
                // The sidecars of a failed snapshot (-journal, -wal, -shm) share the prefix.
                foreach (var leftover in Directory.EnumerateFiles(folder, "stats-*.db.tmp*").ToList())
                    TryRemoveOldCopy(leftover);
            }

            var source = DatabasePathIn(dataDirectory);
            if (!File.Exists(source))
                return;

            var today = DateOnly.FromDateTime(now.DateTime);
            // A copy dated in the future (the clock was set back) is no reason to skip this week.
            var newest = ListWeeklyCopies(folder, today).FirstOrDefault(copy => copy.Date <= today);
            if (newest.Path is not null && today.DayNumber - newest.Date.DayNumber < WeeklyCopyIntervalDays)
                return;

            Directory.CreateDirectory(folder);
            var finalPath = WeeklyCopyPath(folder, today);
            var temporaryPath = finalPath + ".tmp";
            try
            {
                SnapshotIndex(source, temporaryPath, WeeklyCopyPagesPerStep, () => Thread.Sleep(5));
                // The backup API copies pages as they are: a damaged index would be kept (and restored)
                // as damaged as it is. The copy is checked in full, the source is not held for it.
                if (TryReadSchemaVersion(temporaryPath, thorough: true) is null)
                {
                    DeleteRestoreLeftovers(temporaryPath);
                    _logError?.Invoke("Statistics: the weekly copy of the index failed its check and was not kept.");
                    return;
                }

                File.Move(temporaryPath, finalPath, overwrite: false);
            }
            catch
            {
                // Guarded: a leftover that cannot be deleted must not hide the failure that got us here.
                DeleteRestoreLeftovers(temporaryPath);
                throw;
            }

            foreach (var older in ListWeeklyCopies(folder, today).Skip(KeptWeeklyCopies))
                TryRemoveOldCopy(older.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            _logError?.Invoke($"Statistics: the weekly copy of the index could not be written ({ex.GetType().Name}).");
        }
    }

    private enum CopyVerdict { Usable, Corrupt, Transient, Unsupported }

    private readonly record struct PreparedRestore(DateOnly Date, string CopyPath, string TemporaryPath);

    private const int SqliteError = 1;
    private const int CopyCheckBusyMilliseconds = 250;

    // The oldest schema EnsureSchema migrates without dropping rows (v4 keeps them, older ones are rebuilt).
    private const int OldestMigratableSchema = 4;

    /// <summary>Reads a weekly copy through SQLite's full integrity check. Corrupt only when the copy
    /// itself is proven bad (not a database, failed check, no version row); a lock or an IO hiccup is
    /// Transient, the copy may be perfectly fine a moment later. Unsupported: sound, but this build
    /// cannot use it (a newer or a too old schema, or a table that holds rows is missing).</summary>
    private static CopyVerdict JudgeWeeklyCopy(string copyPath)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = copyPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                // Whole seconds, and the ADO default is 30: a locked copy must not hold the restore for minutes.
                DefaultTimeout = 1,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            Execute(connection, "PRAGMA trusted_schema = OFF");
            Execute(connection, $"PRAGMA busy_timeout = {CopyCheckBusyMilliseconds}");
            using (var check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA integrity_check(1)";
                if (!string.Equals(check.ExecuteScalar() as string, "ok", StringComparison.OrdinalIgnoreCase))
                    return CopyVerdict.Corrupt;
            }

            using var version = connection.CreateCommand();
            version.CommandText = "SELECT MAX(version) FROM schema_version";
            var value = version.ExecuteScalar();
            if (value is null or DBNull
                || !long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                return CopyVerdict.Corrupt;
            if (number < OldestMigratableSchema || number > SchemaVersion)
                return CopyVerdict.Unsupported;

            // Tables whose rows exist nowhere else; the rest (meta, claude_*) the next open creates again.
            var required = number >= 7 ? RowTablesFromV7 : RowTablesFromV4;
            return required.All(table => TableExists(connection, table)) ? CopyVerdict.Usable : CopyVerdict.Unsupported;
        }
        catch (SqliteException ex)
        {
            return ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase or SqliteError ? CopyVerdict.Corrupt : CopyVerdict.Transient;
        }
    }

    private static readonly string[] RowTablesFromV4 = ["schema_version", "usage", "source_file"];
    private static readonly string[] RowTablesFromV7 = ["schema_version", "usage", "source_file", "session", "session_model"];

    private enum RestorePlan { NoCopy, Ready, Wait }

    /// <summary>Chooses the newest usable weekly copy and copies it next to the target (the index file
    /// never appears half written). Runs before the damaged file is touched. A copy is marked tried only
    /// when it is proven corrupt; a lock or IO error is retried a few times and then ends the attempt as
    /// <see cref="RestorePlan.Wait"/>, never falling back to an older copy (a week of rows lost for a
    /// lock that passes).</summary>
    private RestorePlan PrepareWeeklyRestore(string fullPath, out PreparedRestore prepared)
    {
        prepared = default;
        RemoveStaleRestoreLeftovers(fullPath);
        try
        {
            var directory = Path.GetDirectoryName(fullPath)!;
            foreach (var (date, copyPath) in ListWeeklyCopies(Path.Combine(directory, WeeklyCopyFolder), DateOnly.FromDateTime(DateTime.Now)))
            {
                // A copy that carried a flaw (or was restored already) gets no second try per process.
                if (WasTried(copyPath))
                    continue;

                var verdict = CopyVerdict.Transient;
                for (var attempt = 1; attempt <= RestoreMoveAttempts && verdict == CopyVerdict.Transient; attempt++)
                {
                    verdict = JudgeWeeklyCopy(copyPath);
                    if (verdict == CopyVerdict.Transient && attempt < RestoreMoveAttempts)
                        Thread.Sleep(RestoreMoveRetryMilliseconds);
                }

                if (verdict == CopyVerdict.Corrupt)
                {
                    MarkTried(copyPath);
                    continue;
                }

                if (verdict == CopyVerdict.Unsupported)
                    continue;

                if (verdict == CopyVerdict.Transient)
                {
                    _logError?.Invoke("Statistics: a weekly copy of the index is busy and could not be checked; the restore waits.");
                    return RestorePlan.Wait;
                }

                var temporaryPath = $"{fullPath}.restore-{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Delete(temporaryPath);
                    SnapshotIndex(copyPath, temporaryPath, WeeklyCopyPagesPerStep, () => Thread.Sleep(5));
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
                {
                    DeleteRestoreLeftovers(temporaryPath);
                    MarkTried(copyPath);
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
                {
                    DeleteRestoreLeftovers(temporaryPath);
                    _logError?.Invoke("Statistics: a weekly copy of the index could not be copied; the restore waits.");
                    return RestorePlan.Wait;
                }

                prepared = new PreparedRestore(date, copyPath, temporaryPath);
                return RestorePlan.Ready;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No readable copy folder: the caller falls back to a rebuild.
        }

        return RestorePlan.NoCopy;
    }

    /// <summary>Moves the prepared copy to the (now free) index path. False when the move failed: the
    /// copy itself is fine and stays beside the index path, the next open moves it into place (see
    /// <see cref="AdoptKeptRestore"/>).</summary>
    private bool FinishWeeklyRestore(string fullPath, PreparedRestore prepared)
    {
        if (!MoveRestoreIntoPlace(fullPath, prepared.TemporaryPath))
        {
            _logError?.Invoke("Statistics: the weekly copy of the index could not be moved into place; it is tried again at the next open.");
            return false;
        }

        // Restored once per process: the same flaw would come back with the same copy.
        MarkTried(prepared.CopyPath);
        RecentlyRestored.Add(fullPath);
        _logError?.Invoke($"Statistics: the index was restored from the weekly copy of {prepared.Date.ToString(WeeklyCopyDateFormat, CultureInfo.InvariantCulture)}.");
        return true;
    }

    // The copy is good; only the move can fail now (a scanner holding the target for a moment). A few
    // tries, then stop: an older copy would give up a week of rows for a lock that passes.
    private bool MoveRestoreIntoPlace(string fullPath, string temporaryPath)
    {
        for (var attempt = 1; attempt <= RestoreMoveAttempts; attempt++)
        {
            try
            {
                BeforeRestoreMove?.Invoke();
                // The copy may hold an older schema: the next open has to bring it up to date.
                ForgetDatabase(fullPath);
                File.Move(temporaryPath, fullPath, overwrite: false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < RestoreMoveAttempts)
                    Thread.Sleep(RestoreMoveRetryMilliseconds);
            }
        }

        return false;
    }

    /// <summary>A restore whose move failed leaves the prepared copy next to the missing index. The next
    /// open of the index moves it into place, so the rows of the weekly copy are not swapped for an
    /// empty index. True when nothing waits or the copy is in place now; false when a copy waits that
    /// could not be moved yet (the open then fails and tries again later).</summary>
    private bool AdoptKeptRestore(string fullPath)
    {
        string? kept;
        try
        {
            kept = Directory.EnumerateFiles(Path.GetDirectoryName(fullPath)!, Path.GetFileName(fullPath) + ".restore-*.tmp")
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        if (kept is null)
            return true;

        var prepareLock = PrepareLocks.GetOrAdd(fullPath, _ => new object());
        if (!Monitor.TryEnter(prepareLock, PrepareWaitMilliseconds))
            return false;
        try
        {
            StoreGate.EnterWriteLock();
            try
            {
                // Another open moved it already, or the index came back some other way.
                if (File.Exists(fullPath))
                    return true;

                var verdict = JudgeWeeklyCopy(kept);
                if (verdict == CopyVerdict.Transient)
                    return false;
                if (verdict != CopyVerdict.Usable)
                {
                    // Half written or unusable for this build: nothing is lost by dropping it, the damaged
                    // index it came from is kept beside the folder.
                    DeleteRestoreLeftovers(kept);
                    return true;
                }

                if (!MoveRestoreIntoPlace(fullPath, kept))
                {
                    _logError?.Invoke("Statistics: the weekly copy of the index could not be moved into place; it is tried again at the next open.");
                    return false;
                }

                FileGenerations[fullPath] = FileGenerations.GetValueOrDefault(fullPath) + 1;
                RecentlyRestored.Add(fullPath);
                _logError?.Invoke("Statistics: the index was restored from the weekly copy kept by an earlier attempt.");
                return true;
            }
            finally
            {
                StoreGate.ExitWriteLock();
            }
        }
        finally
        {
            Monitor.Exit(prepareLock);
        }
    }

    // A copy that cannot be deleted (held by a scanner) is logged apart from a failed write and stays for
    // the next week's pass; it never stops the new copy.
    private void TryRemoveOldCopy(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logError?.Invoke($"Statistics: an old copy of the index could not be removed ({ex.GetType().Name}).");
        }
    }

    private const int RestoreMoveAttempts = 3;
    private const int RestoreMoveRetryMilliseconds = 100;

    private static void DeleteRestoreLeftovers(string temporaryPath)
    {
        foreach (var path in new[] { temporaryPath }.Concat(SidecarSuffixes.Select(suffix => temporaryPath + suffix)))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>The schema version a database file names, read without changing the file; null when
    /// it is no SQLite file, fails SQLite's own quick check (the full integrity check with
    /// <paramref name="thorough"/>) or has no version row.</summary>
    internal static int? TryReadSchemaVersion(string databasePath, bool thorough = false)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            Execute(connection, "PRAGMA trusted_schema = OFF");
            using (var check = connection.CreateCommand())
            {
                check.CommandText = thorough ? "PRAGMA integrity_check(1)" : "PRAGMA quick_check(1)";
                if (!string.Equals(check.ExecuteScalar() as string, "ok", StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            using var version = connection.CreateCommand();
            version.CommandText = "SELECT MAX(version) FROM schema_version";
            var value = version.ExecuteScalar();
            // SQLite keeps whatever type was stored in an INTEGER column (text, a blob, a real): only a
            // whole number counts as a version.
            return value is null or DBNull
                || !long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                ? null
                : (int)Math.Clamp(number, int.MinValue, int.MaxValue);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static readonly string[] UsageColumns =
        ["provider", "day", "hour", "model", "project", "effort", "machine", "subagent", "input_tokens", "output_tokens", "cache_creation_tokens", "cache_read_tokens"];

    private static readonly string[] SessionColumns =
        ["provider", "machine", "session_id", "project", "first_utc", "last_utc", "input", "output", "cache_creation", "cache_read", "main_model", "subagent_tokens"];

    private static readonly string[] SessionModelColumns = ["provider", "machine", "session_id", "model", "tokens"];

    /// <summary>True when the foreign file is a token index this build can read: a version this build
    /// knows (not newer) that already has the machine column, and the three tables with every column
    /// the import copies. Checked before a single row is read.</summary>
    private static bool HasImportableSchema(string databasePath)
    {
        if (TryReadSchemaVersion(databasePath) is not { } version || version < 7 || version > SchemaVersion)
            return false;

        try
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            Execute(connection, "PRAGMA trusted_schema = OFF");
            return TableHasColumns(connection, "usage", UsageColumns)
                && TableHasColumns(connection, "session", SessionColumns)
                && TableHasColumns(connection, "session_model", SessionModelColumns);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static bool TableHasColumns(SqliteConnection connection, string table, string[] columns)
    {
        using (var type = connection.CreateCommand())
        {
            type.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
            type.Parameters.AddWithValue("$name", table);
            if (Convert.ToInt64(type.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
                return false;
        }

        using var info = connection.CreateCommand();
        info.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = info.ExecuteReader();
        while (reader.Read())
            present.Add(reader.GetString(0));
        return columns.All(present.Contains);
    }

    private const string DayGlob = "[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]";

    // A foreign or restored file is data, not code: values outside what this app writes (a text or
    // negative number where a count belongs, an hour off the clock, a megabyte-long label) are never
    // taken over, so no later reader has to guard against them.
    private const string ValidUsageRow =
        "typeof(hour) = 'integer' AND hour BETWEEN 0 AND 23 AND typeof(subagent) = 'integer' "
        + "AND typeof(input_tokens) = 'integer' AND input_tokens >= 0 AND typeof(output_tokens) = 'integer' AND output_tokens >= 0 "
        + "AND typeof(cache_creation_tokens) = 'integer' AND cache_creation_tokens >= 0 AND typeof(cache_read_tokens) = 'integer' AND cache_read_tokens >= 0 "
        + "AND day GLOB '" + DayGlob + "' AND length(provider) <= 512 AND length(model) <= 512 AND length(project) <= 4096 "
        + "AND length(effort) <= 512 AND length(machine) <= 64";

    private const string ValidSessionRow =
        "typeof(input) = 'integer' AND input >= 0 AND typeof(output) = 'integer' AND output >= 0 "
        + "AND typeof(cache_creation) = 'integer' AND cache_creation >= 0 AND typeof(cache_read) = 'integer' AND cache_read >= 0 "
        + "AND typeof(subagent_tokens) = 'integer' AND subagent_tokens >= 0 AND length(provider) <= 512 AND length(session_id) <= 512 "
        + "AND length(project) <= 4096 AND length(main_model) <= 512 AND length(first_utc) <= 64 AND length(last_utc) <= 64 AND length(machine) <= 64";

    private const string ValidSessionModelRow =
        "typeof(tokens) = 'integer' AND tokens >= 0 AND length(provider) <= 512 AND length(session_id) <= 512 "
        + "AND length(model) <= 512 AND length(machine) <= 64";

    /// <summary>Canonical lower-case GUID text, as a SQLite GLOB pattern.</summary>
    private const string GuidGlob =
        "[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-"
        + "[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f]-[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]";

    /// <summary>
    /// Brings another PC's token history in from <paramref name="foreignDatabasePath"/> (a backup's
    /// index, already extracted to a file of its own). Its own rows (machine column empty there)
    /// are filed here under <paramref name="foreignId"/>; rows it holds for third PCs (canonical GUID
    /// labels only) come along only for a PC this index has no rows for yet; rows carrying
    /// <paramref name="ownId"/> (its copy of this PC's history) are skipped. Whatever rows this index
    /// already holds for <paramref name="foreignId"/> are replaced first, in the same transaction, so
    /// importing the same PC again changes nothing. Rows of this PC (machine column empty here) are
    /// never touched, and rows that do not look like what this app writes are left out.
    /// Returns the number of distinct days now filed under the PC, or null when nothing was imported:
    /// an id that is not a GUID or is this PC's own (in any letter case), a foreign file of an unknown
    /// or newer schema, a damaged file, or this index being unusable.
    /// </summary>
    internal int? ImportMachine(string foreignDatabasePath, string foreignId, string ownId) =>
        ImportMachine(foreignDatabasePath, foreignId, ownId, out _);

    /// <summary>As <see cref="ImportMachine(string, string, string)"/>; <paramref name="busy"/> tells a
    /// null that only means this index was locked by another write right now (worth trying again soon)
    /// from one that means the copy cannot be imported.</summary>
    internal int? ImportMachine(string foreignDatabasePath, string foreignId, string ownId, out bool busy)
    {
        busy = false;
        if (!BackupService.TryNormalizeMachineId(foreignId, out var id)
            || !BackupService.TryNormalizeMachineId(ownId, out var own)
            || id == own
            || !HasImportableSchema(foreignDatabasePath))
            return null;

        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            // The attached file is a foreign schema: nothing it declares (views, triggers, functions) may run.
            Execute(connection, "PRAGMA trusted_schema = OFF");
            using (var attach = connection.CreateCommand())
            {
                attach.CommandText = "ATTACH DATABASE $path AS imported_source";
                attach.Parameters.AddWithValue("$path", foreignDatabasePath);
                attach.ExecuteNonQuery();
            }

            try
            {
                Execute(connection, "BEGIN IMMEDIATE");
                try
                {
                    var usage = string.Join(", ", UsageColumns);
                    var usageFromSource = string.Join(", ", UsageColumns.Select(c => c == "machine" ? "$id" : c));
                    var session = string.Join(", ", SessionColumns);
                    var sessionFromSource = string.Join(", ", SessionColumns.Select(c => c == "machine" ? "$id" : c));
                    var model = string.Join(", ", SessionModelColumns);
                    var modelFromSource = string.Join(", ", SessionModelColumns.Select(c => c == "machine" ? "$id" : c));
                    var third = $"machine GLOB '{GuidGlob}' AND machine <> $id AND machine <> $own AND machine NOT IN (SELECT machine FROM temp.known_machines)";

                    ExecuteWith(connection, $"""
                        DELETE FROM session_model WHERE machine = $id;
                        DELETE FROM session WHERE machine = $id;
                        DELETE FROM usage WHERE machine = $id;
                        CREATE TEMP TABLE known_machines AS SELECT machine FROM main.usage UNION SELECT machine FROM main.session UNION SELECT machine FROM main.session_model;
                        INSERT INTO usage ({usage}) SELECT {usageFromSource} FROM imported_source.usage WHERE machine = '' AND {ValidUsageRow};
                        INSERT INTO session ({session}) SELECT {sessionFromSource} FROM imported_source.session WHERE machine = '' AND {ValidSessionRow};
                        INSERT INTO session_model ({model}) SELECT {modelFromSource} FROM imported_source.session_model WHERE machine = '' AND {ValidSessionModelRow};
                        INSERT OR IGNORE INTO session ({session}) SELECT {session} FROM imported_source.session WHERE {third} AND {ValidSessionRow};
                        INSERT OR IGNORE INTO session_model ({model}) SELECT {model} FROM imported_source.session_model WHERE {third} AND {ValidSessionModelRow};
                        INSERT OR IGNORE INTO usage ({usage}) SELECT {usage} FROM imported_source.usage WHERE {third} AND {ValidUsageRow};
                        DROP TABLE temp.known_machines;
                        """, id, own);
                    ReapplyTrimRulesWithinImport(connection);

                    int days;
                    using (var count = connection.CreateCommand())
                    {
                        count.CommandText = "SELECT COUNT(DISTINCT day) FROM usage WHERE machine = $id";
                        count.Parameters.AddWithValue("$id", id);
                        days = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
                    }

                    Execute(connection, "COMMIT");
                    return days;
                }
                catch
                {
                    TryExecute(connection, "ROLLBACK");
                    throw;
                }
            }
            finally
            {
                TryExecute(connection, "DETACH DATABASE imported_source");
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED)
        {
            busy = true;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>The number of usage rows in the index and the size of its file, for the "Token usage"
    /// page of Settings; null when the index cannot be read.</summary>
    internal (long Entries, long Bytes)? IndexInfo()
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM usage";
            var entries = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            var file = new FileInfo(DatabasePath);
            return (entries, file.Exists ? file.Length : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>Every machine label other than this PC's own (the empty one) that has rows in the
    /// index, whoever put it there: imported PCs and whatever came along with them.</summary>
    internal IReadOnlyList<string> ListMachines()
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return [];

            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT machine FROM usage WHERE machine <> '' AND length(machine) <= 64
                UNION SELECT machine FROM session WHERE machine <> '' AND length(machine) <= 64
                UNION SELECT machine FROM session_model WHERE machine <> '' AND length(machine) <= 64
                ORDER BY 1 LIMIT 200
                """;
            var found = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
                found.Add(reader.GetString(0));
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return [];
        }
    }

    /// <summary>Deletes every row filed under one other machine label (see <see cref="ListMachines"/>).
    /// Any non-empty label is accepted, exactly as listed; the empty label that marks this PC's own
    /// rows can never be named here. False when the label is not valid or the index could not be changed.</summary>
    internal bool RemoveMachine(string machineId)
    {
        if (string.IsNullOrEmpty(machineId) || machineId.Length > 64)
            return false;
        var id = machineId;

        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            Execute(connection, "BEGIN IMMEDIATE");
            try
            {
                ExecuteWith(connection, """
                    DELETE FROM session_model WHERE machine = $id;
                    DELETE FROM session WHERE machine = $id;
                    DELETE FROM usage WHERE machine = $id;
                    """, id, null);
                Execute(connection, "COMMIT");
                return true;
            }
            catch
            {
                TryExecute(connection, "ROLLBACK");
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gets an index file taken from a backup ready to become this PC's: rows that do not look like what
    /// this app writes are dropped, and every row filed under one of <paramref name="machineIdsToOwn"/>
    /// (the backup PC's own id and this PC's id) becomes a row of this PC (machine column empty), counts
    /// added up where such a row exists already. Rows of every other imported PC keep their label.
    /// Works on the file directly, in one transaction; the live index is not involved.
    /// </summary>
    internal static void PrepareRestoredIndex(string databasePath, IReadOnlyCollection<string> machineIdsToOwn)
    {
        var ids = machineIdsToOwn.Select(i => i.ToLowerInvariant()).Distinct().ToList();
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Execute(connection, "PRAGMA trusted_schema = OFF");
        Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            // First, so nothing a backup declares can react to the statements below or to later writes.
            DropForeignSchemaObjects(connection);
            using var command = connection.CreateCommand();
            var names = ids.Count == 0 ? "NULL" : string.Join(", ", ids.Select((_, i) => "$m" + i));
            for (var i = 0; i < ids.Count; i++)
                command.Parameters.AddWithValue("$m" + i, ids[i]);

            var usage = string.Join(", ", UsageColumns);
            var usageKeys = "provider, day, hour, model, project, effort, subagent";
            var usageKeysConflict = "provider, day, hour, model, project, effort, machine, subagent";
            var session = string.Join(", ", SessionColumns);
            var sessionAsOwn = string.Join(", ", SessionColumns.Select(c => c == "machine" ? "''" : c));
            var model = string.Join(", ", SessionModelColumns);
            var modelAsOwn = string.Join(", ", SessionModelColumns.Select(c => c == "machine" ? "''" : c));
            command.CommandText = $"""
                DELETE FROM usage WHERE NOT COALESCE(({ValidUsageRow}), 0);
                DELETE FROM session WHERE NOT COALESCE(({ValidSessionRow}), 0);
                DELETE FROM session_model WHERE NOT COALESCE(({ValidSessionModelRow}), 0);
                INSERT INTO usage ({usage})
                    SELECT provider, day, hour, model, project, effort, '', subagent,
                           SUM(input_tokens), SUM(output_tokens), SUM(cache_creation_tokens), SUM(cache_read_tokens)
                    FROM usage WHERE lower(machine) IN ({names}) GROUP BY {usageKeys}
                    ON CONFLICT ({usageKeysConflict}) DO UPDATE SET
                        input_tokens = input_tokens + excluded.input_tokens,
                        output_tokens = output_tokens + excluded.output_tokens,
                        cache_creation_tokens = cache_creation_tokens + excluded.cache_creation_tokens,
                        cache_read_tokens = cache_read_tokens + excluded.cache_read_tokens;
                DELETE FROM usage WHERE lower(machine) IN ({names});
                INSERT OR IGNORE INTO session ({session}) SELECT {sessionAsOwn} FROM session WHERE lower(machine) IN ({names});
                DELETE FROM session WHERE lower(machine) IN ({names});
                INSERT OR IGNORE INTO session_model ({model}) SELECT {modelAsOwn} FROM session_model WHERE lower(machine) IN ({names});
                DELETE FROM session_model WHERE lower(machine) IN ({names});
                """;
            command.ExecuteNonQuery();
            Execute(connection, "COMMIT");
        }
        catch
        {
            TryExecute(connection, "ROLLBACK");
            throw;
        }

        // The file leaves this method as one plain database file, no journal beside it.
        TryExecute(connection, "PRAGMA wal_checkpoint(TRUNCATE)");
        TryExecute(connection, "PRAGMA journal_mode = DELETE");
    }

    private static readonly string[] OwnTables = ["schema_version", "usage", "source_file", "session", "session_model", "meta", "claude_message", "claude_file", "trim_rule"];

    /// <summary>Drops everything in the file's schema that this app did not create: triggers and views,
    /// tables other than its own, and every explicit index (including the app's own lookup index, which
    /// the next open creates again from a known definition; the indexes that belong to its primary keys
    /// are internal and stay).</summary>
    private static void DropForeignSchemaObjects(SqliteConnection connection)
    {
        var objects = new List<(string Type, string Name)>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT type, name FROM sqlite_master";
            using var reader = list.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(1);
                if (!name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
                    objects.Add((reader.GetString(0), name));
            }
        }

        foreach (var kind in new[] { "trigger", "view", "index", "table" })
        {
            foreach (var (type, name) in objects)
            {
                if (type != kind || (kind == "table" && OwnTables.Contains(name, StringComparer.OrdinalIgnoreCase)))
                    continue;

                Execute(connection, $"DROP {kind.ToUpperInvariant()} IF EXISTS \"{name.Replace("\"", "\"\"")}\"");
            }
        }
    }

    /// <summary>Folds the write-ahead log of the index at <paramref name="databasePath"/> into the
    /// database file and closes it again, so the file is complete by itself and can be moved alone.
    /// Failing (no such file, not a database) is not an error here.</summary>
    internal static void CheckpointIndex(string databasePath)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            TryExecute(connection, "PRAGMA trusted_schema = OFF");
            TryExecute(connection, "PRAGMA wal_checkpoint(TRUNCATE)");
        }
        catch (SqliteException)
        {
        }
    }

    private static void ExecuteWith(SqliteConnection connection, string sql, string id, string? own)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        if (own is not null)
            command.Parameters.AddWithValue("$own", own);
        command.ExecuteNonQuery();
    }

    private static void TryExecute(SqliteConnection connection, string sql)
    {
        try
        {
            Execute(connection, sql);
        }
        catch (SqliteException)
        {
        }
    }

    /// <summary>False once an existing database names a schema version newer than <see
    /// cref="SchemaVersion"/> - every read answers empty and every write is refused rather than
    /// touching a file a newer build understands better than this one does.</summary>
    public bool IsUsable
    {
        get => Volatile.Read(ref _usable);
        private set => Volatile.Write(ref _usable, value);
    }

    private bool _usable = true;

    // Set once a migration backup could not be written: this instance then stays unusable instead of
    // copying the whole database again on every later open (the indexer opens once per file).
    private bool BackupFailed
    {
        get => Volatile.Read(ref _backupFailed);
        set => Volatile.Write(ref _backupFailed, value);
    }

    private bool _backupFailed;

    private SqliteConnection Open()
    {
        // A damage report that lost the race to another open's restore reads the restored file once more.
        return OpenOnce(mayRetry: true) ?? OpenOnce(mayRetry: false)!;
    }

    private SqliteConnection? OpenOnce(bool mayRetry)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        // Microsoft.Data.Sqlite retries a busy statement itself, bounded by "Default Timeout"
        // (whole seconds) rather than by the PRAGMA below - both are set so a contended write gives
        // up after the same, short window instead of the connection's 30 s ADO default.
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            DefaultTimeout = Math.Max(1, (int)Math.Ceiling(_busyTimeoutMs / 1000.0)),
        }.ToString();
        var connection = new SqliteConnection(connectionString);
        var fullPath = Path.GetFullPath(DatabasePath);
        if (CleanedRestoreLeftovers.TryAdd(fullPath, true))
            RemoveStaleRestoreLeftovers(fullPath);
        if (!File.Exists(fullPath) && !AdoptKeptRestore(fullPath))
        {
            connection.Dispose();
            throw new IOException("The weekly copy of the index is waiting to be moved into place.");
        }

        SqliteException? damaged = null;
        FileIdentity? identity = null;
        long generation;
        // Shared with every other open and exclusive against setting a damaged file aside and putting a
        // copy in its place: an open that came in between would create an empty index right where the
        // restore moves the copy to.
        StoreGate.EnterReadLock();
        try
        {
            // Which incarnation of the file this open looks at: a damage report for an older one is stale.
            generation = FileGenerations.GetValueOrDefault(fullPath);
            // Checked before the connection creates the file: a deleted database has to be rebuilt.
            var schemaKnown = EnsuredDatabases.ContainsKey(fullPath) && File.Exists(fullPath);
            try
            {
                connection.Open();
                // Nothing a database file declares (views, triggers, functions) may run with the app's rights.
                Execute(connection, "PRAGMA trusted_schema = OFF");
                VerifyStructureOnce(connection, fullPath);
                if (schemaKnown)
                {
                    SetBusyTimeout(connection);
                }
                else
                {
                    // First opens of one file take turns: a migration can outlast the busy timeout
                    // (a large file, a slow disk), and an open that gave up would read an empty index.
                    // A schema that is already current costs only the version check. Per file, so an
                    // open that waits on one locked file never holds up the opens of another.
                    lock (SchemaLocks.GetOrAdd(fullPath, _ => new object()))
                    {
                        if (EnsureSchemaReportsUsable(connection))
                            EnsuredDatabases[fullPath] = true;
                    }
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
            {
                connection.Dispose();
                damaged = ex;
                identity = IdentityOf(fullPath);
            }
            catch
            {
                // The caller never sees this connection, so it would otherwise keep the file open.
                connection.Dispose();
                throw;
            }
        }
        finally
        {
            StoreGate.ExitReadLock();
        }

        if (damaged is not null)
        {
            // Outside the shared hold: the quarantine takes the exclusive one.
            BeforeQuarantine?.Invoke();
            if (QuarantineDamagedDatabase(connection, fullPath, damaged.SqliteErrorCode, generation, identity) && mayRetry)
                return null;
            ExceptionDispatchInfo.Capture(damaged).Throw();
        }

        return connection;
    }

    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    // Damaged copies kept beside the rebuilt index, the one just set aside included.
    private const int KeptDamagedCopies = 3;

    private static readonly string[] SidecarSuffixes = ["-wal", "-shm", "-journal"];

    /// <summary>A damaged index never heals and would leave the statistics empty for good. It is set
    /// aside (one copy is kept for inspection) so the next walk rebuilds it from the session logs.
    /// Best effort: a file another process still holds stays where it is until the next attempt.</summary>
    /// <returns>True when opening again can succeed: the damage report is stale (another open set the
    /// file aside, or it was replaced meanwhile) or this call set the file aside and put a copy (or
    /// nothing, to be rebuilt) in its place. False when the damaged file is still there.</returns>
    private bool QuarantineDamagedDatabase(SqliteConnection connection, string fullPath, int errorCode, long generation, FileIdentity? identity)
    {
        SqliteConnection.ClearPool(connection);
        ForgetDatabase(fullPath);
        // The copy is chosen and copied before the gate: a locked copy is waited for (seconds), and no
        // open of another file may wait with it. An open of this file queues behind the one preparing
        // (bounded) and then reads what it restored.
        var prepareLock = PrepareLocks.GetOrAdd(fullPath, _ => new object());
        if (!Monitor.TryEnter(prepareLock, PrepareWaitMilliseconds))
            return false;
        var plan = RestorePlan.NoCopy;
        PreparedRestore prepared = default;
        try
        {
            if (!IsCurrentGeneration(fullPath, generation))
                return true;
            plan = PrepareWeeklyRestore(fullPath, out prepared);
            StoreGate.EnterWriteLock();
            try
            {
                // The file is the one the damage was seen on: another thread's restore or a swap from
                // outside (backup restore, settings copy) during the prepare leaves a different file.
                if (IdentityOf(fullPath) != identity)
                    return true;
                // A bouncing open may have pooled a handle since the clear above; none may stay on the file.
                SqliteConnection.ClearAllPools();
                return SetAsideAndRestore(fullPath, errorCode, plan, prepared);
            }
            finally
            {
                StoreGate.ExitWriteLock();
            }
        }
        finally
        {
            // Whatever ended the attempt, the index-sized temporary copy never stays (absent after a move),
            // except beside a missing index: it is the restore the next open completes.
            if (plan == RestorePlan.Ready && File.Exists(fullPath))
                DeleteRestoreLeftovers(prepared.TemporaryPath);
            Monitor.Exit(prepareLock);
        }
    }

    // How long an open of a damaged file waits for the restore another open is preparing.
    internal int PrepareWaitMilliseconds { get; init; } = 8000;

    private readonly record struct FileIdentity(long Length, long WriteTicks, long CreateTicks);

    private static FileIdentity? IdentityOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileIdentity(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly ConcurrentDictionary<string, bool> CleanedRestoreLeftovers = new(StringComparer.OrdinalIgnoreCase);

    // A crash between the prepare and the move leaves an index-sized temporary copy (and maybe its
    // journal); one an hour old belongs to no running restore.
    private static void RemoveStaleRestoreLeftovers(string fullPath)
    {
        try
        {
            // A missing index means such a copy waits to be moved into place (see AdoptKeptRestore).
            if (!File.Exists(fullPath))
                return;

            var directory = Path.GetDirectoryName(fullPath)!;
            var limit = DateTime.UtcNow.AddHours(-1);
            foreach (var path in Directory.EnumerateFiles(directory, Path.GetFileName(fullPath) + ".restore-*"))
            {
                if (File.GetLastWriteTimeUtc(path) < limit)
                    File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the next process tries again.
        }
    }

    // Every open holds it shared; setting a damaged index aside and restoring a copy holds it exclusive.
    private static readonly ReaderWriterLockSlim StoreGate = new(LockRecursionPolicy.NoRecursion);
    // Per path, counts the times the file was set aside (guarded by the gate: written exclusive, read shared).
    private static readonly Dictionary<string, long> FileGenerations = new(StringComparer.OrdinalIgnoreCase);
    // Paths this process put a weekly copy back at.
    private static readonly HashSet<string> RecentlyRestored = new(StringComparer.OrdinalIgnoreCase);
    // Weekly copies this process already tried to restore (guarded by its own monitor: the copy is chosen outside the gate).
    private static readonly HashSet<string> TriedCopies = new(StringComparer.OrdinalIgnoreCase);

    private static bool WasTried(string copyPath)
    {
        lock (TriedCopies)
            return TriedCopies.Contains(copyPath);
    }

    private static void MarkTried(string copyPath)
    {
        lock (TriedCopies)
            TriedCopies.Add(copyPath);
    }

    // One restore preparation per index file at a time; a second damaged open does not wait for it.
    private static readonly ConcurrentDictionary<string, object> PrepareLocks = new(StringComparer.OrdinalIgnoreCase);

    // False when the file was set aside since the damage was seen (a report about an older incarnation).
    private static bool IsCurrentGeneration(string fullPath, long generation)
    {
        StoreGate.EnterReadLock();
        try
        {
            return FileGenerations.GetValueOrDefault(fullPath) == generation;
        }
        finally
        {
            StoreGate.ExitReadLock();
        }
    }

    // True when the damaged file was moved away: the index is then restored or empty, and an open works again.
    private bool SetAsideAndRestore(string fullPath, int errorCode, RestorePlan plan, PreparedRestore prepared)
    {
        try
        {
            var directory = Path.GetDirectoryName(fullPath)!;
            // The copy was chosen and copied before the damaged file moves: a copy that is only busy
            // leaves the index where it is, the next open meets the damage again and retries.
            if (plan == RestorePlan.Wait)
                return false;
            // The index is the only copy of usage whose session logs are gone, so earlier copies are
            // kept too: only those beyond the newest few are removed.
            // After a restore in this process the file set aside first holds the newest rows: a repeat
            // of the damage must never rotate it out, so nothing is removed then.
            if (!RecentlyRestored.Contains(fullPath))
            {
                // Best effort per file: an old copy a scanner holds never stops the restore.
                List<string> beyond;
                try
                {
                    beyond = Directory.EnumerateFiles(directory, DatabaseFileName + ".corrupt-*")
                        .Where(path => !SidecarSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
                        .OrderByDescending(File.GetLastWriteTimeUtc).Skip(KeptDamagedCopies - 1).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    beyond = [];
                }

                foreach (var older in beyond)
                {
                    TryRemoveOldCopy(older);
                    foreach (var suffix in SidecarSuffixes)
                        TryRemoveOldCopy(older + suffix);
                }
            }
            var setAside = $"{fullPath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            for (var counter = 2; File.Exists(setAside); counter++)
                setAside = $"{fullPath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}-{counter}";
            if (!MoveAsGroup(fullPath, setAside))
            {
                // Everything is back where it was: the damaged index stays and the next open tries again.
                if (plan == RestorePlan.Ready)
                    DeleteRestoreLeftovers(prepared.TemporaryPath);
                _logError?.Invoke($"Statistics: the index is damaged (SQLite error {errorCode}) and could not be set aside (a file is in use).");
                return false;
            }
            FileGenerations[fullPath] = FileGenerations.GetValueOrDefault(fullPath) + 1;
            if (plan == RestorePlan.Ready)
            {
                // A move that failed leaves the copy waiting; the index stays unusable until the next
                // open moves it into place, instead of starting an empty one that would never be restored.
                return FinishWeeklyRestore(fullPath, prepared);
            }

            _logError?.Invoke($"Statistics: the index was damaged (SQLite error {errorCode}) and is rebuilt from the session logs.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logError?.Invoke($"Statistics: the index is damaged (SQLite error {errorCode}) and could not be set aside ({ex.GetType().Name}).");
            return false;
        }
    }

    /// <summary>Moves the index and its sidecars next to the set-aside name as one unit. The sidecars go
    /// first and the index last, so a failure never leaves the index absent with its journal or WAL in
    /// place; whatever moved before the failure is moved back.</summary>
    private bool MoveAsGroup(string fullPath, string setAside)
    {
        var done = new List<(string From, string To)>();
        try
        {
            foreach (var suffix in SidecarSuffixes)
            {
                // A journal or WAL holds pages the copy may need to be read back; it moves along with
                // the index, and a new index never picks it up.
                if (!File.Exists(fullPath + suffix))
                    continue;
                File.Move(fullPath + suffix, setAside + suffix, overwrite: true);
                done.Add((fullPath + suffix, setAside + suffix));
            }
            File.Move(fullPath, setAside);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            for (var index = done.Count - 1; index >= 0; index--)
            {
                try
                {
                    File.Move(done[index].To, done[index].From);
                }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                {
                    _logError?.Invoke($"Statistics: {Path.GetFileName(done[index].From)} could not be moved back ({back.GetType().Name}).");
                }
            }
            return false;
        }
    }

    // Files whose page structure this process already checked (once per process, at the first open).
    private static readonly ConcurrentDictionary<string, bool> VerifiedDatabases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A flipped page that no query happens to read would sit in the index until the day a
    /// query does. One <c>quick_check</c> at the first open of a file per process routes such damage
    /// through the same set-aside and weekly-copy restore as damage found any other way.</summary>
    private void VerifyStructureOnce(SqliteConnection connection, string fullPath)
    {
        if (VerifiedDatabases.ContainsKey(fullPath))
            return;
        SetBusyTimeout(connection);
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA quick_check(1)";
        var result = Convert.ToString(check.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            throw new SqliteException("The index failed its structure check.", SqliteCorrupt);
        VerifiedDatabases[fullPath] = true;
    }

    // The file at this path is about to be replaced: its schema and structure are unknown again.
    internal static void ForgetDatabase(string fullPath)
    {
        EnsuredDatabases.TryRemove(fullPath, out _);
        VerifiedDatabases.TryRemove(fullPath, out _);
    }

    // Database files whose schema this process already brought up to date; later opens (the indexer
    // opens once per file) skip the schema work. Files a newer build wrote are never listed.
    private static readonly ConcurrentDictionary<string, bool> EnsuredDatabases = new(StringComparer.OrdinalIgnoreCase);

    // One lock per database file for its first opens in this process (see Open).
    private static readonly ConcurrentDictionary<string, object> SchemaLocks = new(StringComparer.OrdinalIgnoreCase);

    private bool EnsureSchemaReportsUsable(SqliteConnection connection)
    {
        EnsureSchema(connection);
        return IsUsable;
    }

    private void SetBusyTimeout(SqliteConnection connection)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA busy_timeout = {_busyTimeoutMs};";
        pragma.ExecuteNonQuery();
    }

    /// <summary>Brings the file up to <see cref="SchemaVersion"/> in one <c>BEGIN IMMEDIATE</c>
    /// transaction, so two first opens (the indexer and the window) cannot both create the version
    /// row: the second waits for the write lock and then finds the first one's work already done.
    /// A database at v4 keeps its Codex rows; older ones are rebuilt from the session files; from v5
    /// on every row stays. A file from a newer build is left entirely alone.</summary>
    private void EnsureSchema(SqliteConnection connection)
    {
        SetBusyTimeout(connection);
        Execute(connection, "BEGIN IMMEDIATE");
        // True while an older file is migrated; an exception then marks the instance as done with
        // migrating for this session, so a failed step (a full disk, a damaged page) is not retried
        // with another full copy of the database on every later open. Local to this call because
        // several opens run EnsureSchema at once.
        var migrating = false;
        try
        {
            if (!ApplySchema(connection, ref migrating))
            {
                Execute(connection, "ROLLBACK");
                return;
            }

            Execute(connection, "COMMIT");
            IsUsable = true;
        }
        catch
        {
            if (migrating)
                BackupFailed = true;

            try
            {
                Execute(connection, "ROLLBACK");
            }
            catch (SqliteException)
            {
            }

            throw;
        }
    }

    /// <summary>The schema work itself, run inside <see cref="EnsureSchema"/>'s transaction. False
    /// means nothing may change: a newer build's file, or a migration backup that could not be written
    /// (this instance then sits out the session instead of changing rows that exist nowhere else).</summary>
    private bool ApplySchema(SqliteConnection connection, ref bool migrating)
    {
        Execute(connection, "CREATE TABLE IF NOT EXISTS schema_version (id INTEGER PRIMARY KEY CHECK (id = 1), version INTEGER NOT NULL);");

        long? existingVersion;
        using (var versionCommand = connection.CreateCommand())
        {
            // MAX rather than the first row: a file written before the single-row constraint
            // can hold two rows from the old open race.
            versionCommand.CommandText = "SELECT MAX(version) FROM schema_version";
            var existing = versionCommand.ExecuteScalar();
            existingVersion = existing is null or DBNull ? null : Convert.ToInt64(existing, CultureInfo.InvariantCulture);
        }

        if (existingVersion > SchemaVersion)
        {
            // A future build's own database - left alone entirely, including whatever shape its
            // tables are actually in, since this build might not even recognise it.
            IsUsable = false;
            return false;
        }

        // From here to the COMMIT an older file is being changed: a failure anywhere in that span
        // ends migrating for this session.
        migrating = existingVersion is { } version && version < SchemaVersion;

        // Older files hold a plain version table without the id column; rebuild it as the
        // single-row table. The version itself is written again at the end.
        bool hasIdColumn;
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM pragma_table_info('schema_version') WHERE name = 'id'";
            hasIdColumn = info.ExecuteScalar() is not null;
        }

        if (!hasIdColumn)
        {
            Execute(connection, """
                CREATE TABLE schema_version_new (id INTEGER PRIMARY KEY CHECK (id = 1), version INTEGER NOT NULL);
                DROP TABLE schema_version;
                ALTER TABLE schema_version_new RENAME TO schema_version;
                """);
        }

        // Future version jumps migrate and keep the rows that stay valid; they never wipe the
        // tables wholesale again (the index is the only copy of past usage).
        var originalVersion = existingVersion;
        if (existingVersion == 4)
        {
            if (BackupFailed || !MigrateFromV4(connection))
            {
                BackupFailed = true;
                IsUsable = false;
                return false;
            }

            existingVersion = 5;
        }

        // The v4 step already left a backup of the untouched file; v5 and v6 files get theirs here.
        // A v7 or v8 file gets one too: the owner pass subtracts from rows that exist nowhere else.
        if (existingVersion is 7 or 8 && (BackupFailed || !BackUpBeforeMigration(originalVersion!.Value)))
        {
            BackupFailed = true;
            IsUsable = false;
            return false;
        }

        if (existingVersion is 5 or 6)
        {
            if (BackupFailed || (originalVersion != 4 && !BackUpBeforeMigration(originalVersion!.Value)))
            {
                BackupFailed = true;
                IsUsable = false;
                return false;
            }

            MigrateToV7(connection);
        }

        // A database written at an older schema version has usage rows this version cannot
        // trust (v1's rows carry no hour at all, the column itself did not exist yet) - rather than
        // guess a value for them, every usage row and every source_file marker is dropped here, so
        // StatsIndexer treats every session file as new again and rebuilds the index with whatever
        // this version's own schema needs. A brand new database (existingVersion is null) never hits
        // this - CREATE TABLE IF NOT EXISTS below is what builds its tables for the first time.
        if (existingVersion < 4)
            Execute(connection, "DROP TABLE IF EXISTS usage; DROP TABLE IF EXISTS source_file;");

        // A database written by an intermediate development build holds claude_message keyed by path;
        // the claims are rebuilt (the pass is offered again), every other table stays.
        var rebuildClaims = TableExists(connection, "claude_message") && !ColumnExists(connection, "claude_message", "hash");
        if (rebuildClaims)
            Execute(connection, "DROP TABLE claude_message; DROP TABLE IF EXISTS claude_file;");

        Execute(connection, """
            CREATE TABLE IF NOT EXISTS usage (
                provider TEXT NOT NULL,
                day TEXT NOT NULL,
                hour INTEGER NOT NULL DEFAULT 0,
                model TEXT NOT NULL,
                project TEXT NOT NULL,
                effort TEXT NOT NULL DEFAULT '',
                machine TEXT NOT NULL DEFAULT '',
                subagent INTEGER NOT NULL DEFAULT 0,
                input_tokens INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0,
                cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
                cache_read_tokens INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (provider, day, hour, model, project, effort, machine, subagent)
            );
            CREATE TABLE IF NOT EXISTS source_file (
                path TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                offset INTEGER NOT NULL,
                size INTEGER NOT NULL,
                write_time_utc TEXT NOT NULL,
                current_model TEXT NOT NULL DEFAULT '',
                cumulative_input_tokens INTEGER NOT NULL DEFAULT 0,
                cumulative_output_tokens INTEGER NOT NULL DEFAULT 0,
                cumulative_cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
                cumulative_cache_read_tokens INTEGER NOT NULL DEFAULT 0,
                current_effort TEXT NOT NULL DEFAULT '',
                last_message_key TEXT NOT NULL DEFAULT '',
                counted_input INTEGER,
                counted_output INTEGER,
                counted_cache_creation INTEGER,
                counted_cache_read INTEGER
            );
            CREATE INDEX IF NOT EXISTS source_file_path_nocase ON source_file(path COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS session (
                provider TEXT NOT NULL,
                machine TEXT NOT NULL DEFAULT '',
                session_id TEXT NOT NULL,
                project TEXT NOT NULL DEFAULT '',
                first_utc TEXT NOT NULL,
                last_utc TEXT NOT NULL,
                input INTEGER NOT NULL DEFAULT 0,
                output INTEGER NOT NULL DEFAULT 0,
                cache_creation INTEGER NOT NULL DEFAULT 0,
                cache_read INTEGER NOT NULL DEFAULT 0,
                main_model TEXT NOT NULL DEFAULT '',
                subagent_tokens INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (provider, machine, session_id)
            );
            CREATE TABLE IF NOT EXISTS session_model (
                provider TEXT NOT NULL,
                machine TEXT NOT NULL DEFAULT '',
                session_id TEXT NOT NULL,
                model TEXT NOT NULL,
                tokens INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (provider, machine, session_id, model)
            );
            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS claude_file (
                id INTEGER PRIMARY KEY,
                path TEXT NOT NULL UNIQUE COLLATE NOCASE
            );
            CREATE TABLE IF NOT EXISTS claude_message (
                hash INTEGER PRIMARY KEY,
                file INTEGER NOT NULL
            );
            """);

        // Version 10 added the deletion rules; a file from v4 on keeps every row and only gains the table.
        Execute(connection, TrimRuleSchema);

        if (rebuildClaims)
            Execute(connection, $"DELETE FROM meta WHERE key = '{ClaudeOwnerPassKey}'");

        // Files from before v8 lack the counted token columns (new, unset: NULL).
        foreach (var column in CountedColumns)
        {
            if (!ColumnExists(connection, "source_file", column))
                Execute(connection, $"ALTER TABLE source_file ADD COLUMN {column} INTEGER");
        }

        // A database that held no usage has nothing to backfill: the walk fills the sessions in
        // together with the usage. Only a migrated one needs the one-time pass.
        if (originalVersion is null or < 4)
        {
            Execute(connection, $"INSERT OR IGNORE INTO meta (key, value) VALUES ('{SessionsBackfilledKey}', '1')");
            Execute(connection, $"INSERT OR IGNORE INTO meta (key, value) VALUES ('{SubagentUsageBackfilledKey}', '1')");
        }

        // A version 4 file has its Claude rows cleared above and rebuilt by the walk with the fullest
        // copy of every response, so only rows kept from version 5 on can be short.
        if (originalVersion is null or <= 4)
            Execute(connection, $"INSERT OR IGNORE INTO meta (key, value) VALUES ('{ClaudeCopyBackfilledKey}', '1')");

        // Same for the owner pass: a rebuilt or brand new index claims every response while it walks.
        if (originalVersion is null or <= 4)
            Execute(connection, $"INSERT OR IGNORE INTO meta (key, value) VALUES ('{ClaudeOwnerPassKey}', '1')");

        // Builds before this one required a cache-write total that older Codex versions never write, so
        // every file of theirs was walked to its end without counting a line. Such a file still has all four running
        // totals at zero and is read again from the start, once - only while this PC has no Codex
        // usage at all, so nothing that was counted can be counted a second time.
        Execute(connection, $"""
            DELETE FROM source_file WHERE provider = 'codex'
                AND cumulative_input_tokens = 0 AND cumulative_output_tokens = 0
                AND cumulative_cache_creation_tokens = 0 AND cumulative_cache_read_tokens = 0
                AND NOT EXISTS (SELECT 1 FROM usage WHERE provider = 'codex' AND machine = '')
                AND NOT EXISTS (SELECT 1 FROM meta WHERE key = '{CodexRereadKey}');
            INSERT OR IGNORE INTO meta (key, value) VALUES ('{CodexRereadKey}', '1');
            """);

        using (var writeVersion = connection.CreateCommand())
        {
            writeVersion.CommandText = "INSERT OR REPLACE INTO schema_version (id, version) VALUES (1, $version)";
            writeVersion.Parameters.AddWithValue("$version", SchemaVersion);
            writeVersion.ExecuteNonQuery();
        }

        return true;
    }

    private const string SessionsBackfilledKey = "sessions_backfilled";
    private const string SubagentUsageBackfilledKey = "subagent_usage_backfilled";
    private const string ClaudeCopyBackfilledKey = "claude_copy_backfilled";
    private const string ClaudeOwnerPassKey = "claude_owner_pass";

    // One meta row per file whose offset moved without a read while the owner pass was still to run:
    // the value is the offset from which its content was really counted.
    private const string ClaudeOwnerSkipPrefix = "claude_owner_skip|";

    private static readonly string[] CountedColumns = ["counted_input", "counted_output", "counted_cache_creation", "counted_cache_read"];

    private static bool TableExists(SqliteConnection connection, string table)
    {
        using var info = connection.CreateCommand();
        info.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name";
        info.Parameters.AddWithValue("$name", table);
        return info.ExecuteScalar() is not null;
    }

    private static bool ColumnExists(SqliteConnection connection, string table, string column)
    {
        using var info = connection.CreateCommand();
        info.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = $name";
        info.Parameters.AddWithValue("$name", column);
        return info.ExecuteScalar() is not null;
    }
    private const string CodexRereadKey = "codex_uncounted_files_reread";

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Version 4 to 5: copies the database next to itself as <c>stats.v4.bak</c> (written
    /// under a temporary name and swapped in, so an earlier good copy survives a failing one), adds
    /// the <c>last_message_key</c> column and clears only the Claude rows, so the next indexer run
    /// reads every Claude file again without counting repeated responses. Codex rows stay untouched.
    /// Runs inside <see cref="EnsureSchema"/>'s write transaction, so the write lock is held while
    /// the file is copied. Returns false and changes nothing when the backup cannot be written.</summary>
    private bool MigrateFromV4(SqliteConnection connection)
    {
        if (!BackUpBeforeMigration(4))
            return false;

        bool hasColumn;
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "SELECT 1 FROM pragma_table_info('source_file') WHERE name = 'last_message_key'";
            hasColumn = info.ExecuteScalar() is not null;
        }

        Execute(connection, (hasColumn ? "" : "ALTER TABLE source_file ADD COLUMN last_message_key TEXT NOT NULL DEFAULT '';")
            + "DELETE FROM usage WHERE provider = 'claude';"
            + "DELETE FROM source_file WHERE provider = 'claude';");
        return true;
    }

    /// <summary>Copies the database next to itself as <c>stats.v{old}.bak</c> before a migration
    /// changes it. False when the copy cannot be written.</summary>
    private bool BackUpBeforeMigration(long oldVersion)
    {
        var backupPath = Path.Combine(Path.GetDirectoryName(DatabasePath)!, $"stats.v{oldVersion}.bak");
        // Written under a temporary name and swapped in only when complete, so a copy that fails
        // halfway (a full disk) never destroys the good backup an earlier attempt left.
        var temporaryPath = backupPath + ".tmp";
        try
        {
            File.Copy(DatabasePath, temporaryPath, overwrite: true);
            File.Move(temporaryPath, backupPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            return false;
        }
    }

    /// <summary>Version 5 or 6 to 7: rebuilds the usage table with the <c>machine</c> and
    /// <c>subagent</c> key columns, keeping every row and every token count. Claude rows filed under
    /// the project "subagents" (a transcript of a subagent that carried no path of its own) become
    /// subagent rows and keep that label. Runs inside <see cref="EnsureSchema"/>'s write
    /// transaction; the session tables come from the table creation that follows.</summary>
    private static void MigrateToV7(SqliteConnection connection) => Execute(connection, """
        CREATE TABLE usage_v7 (
            provider TEXT NOT NULL,
            day TEXT NOT NULL,
            hour INTEGER NOT NULL DEFAULT 0,
            model TEXT NOT NULL,
            project TEXT NOT NULL,
            effort TEXT NOT NULL DEFAULT '',
            machine TEXT NOT NULL DEFAULT '',
            subagent INTEGER NOT NULL DEFAULT 0,
            input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
            cache_read_tokens INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (provider, day, hour, model, project, effort, machine, subagent)
        );
        INSERT INTO usage_v7 (provider, day, hour, model, project, effort, machine, subagent,
            input_tokens, output_tokens, cache_creation_tokens, cache_read_tokens)
        SELECT provider, day, hour, model, project, effort, '',
            CASE WHEN provider = 'claude' AND project = 'subagents' THEN 1 ELSE 0 END,
            input_tokens, output_tokens, cache_creation_tokens, cache_read_tokens
        FROM usage;
        DROP TABLE usage;
        ALTER TABLE usage_v7 RENAME TO usage;
        """);

    /// <summary>Test fixture helper: seeds usage rows the way a finished index walk would. Adds every
    /// record's token counts to whatever is already stored under its key - never replaces a row, so
    /// calling this twice with the same records doubles the totals. The indexer itself writes through
    /// <see cref="ApplyIndexResult"/>.</summary>
    internal void AddDelta(IReadOnlyList<StatsRecord> records)
    {
        if (records.Count == 0)
            return;

        try
        {
            using var connection = Open();
            if (!IsUsable)
                return;

            using var transaction = connection.BeginTransaction();
            AddDeltaWithinTransaction(connection, transaction, records);
            transaction.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            // best effort, same contract as HistoryStore - a missed write is never worth crashing over
        }
    }

    /// <summary>What <see cref="StatsIndexer"/> actually calls: a walk's new usage rows, the session
    /// totals they belong to and its source file's new offset, written in one transaction over one connection - so a crash between
    /// the two writes can never leave a range counted without its marker having moved, which would
    /// count that same range again on the next run. False when nothing was stored (the index is
    /// locked, full or unusable): the caller must not count the file as read.</summary>
    public bool ApplyIndexResult(
        IReadOnlyList<StatsRecord> records, StatsSourceFileState sourceFileState, IReadOnlyList<StatsSessionDelta>? sessions = null,
        IReadOnlyCollection<string>? claimedClaudeKeys = null)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var transaction = connection.BeginTransaction();
            var trimRules = LoadOwnTrimRules(connection, transaction);
            AddDeltaWithinTransaction(connection, transaction, WithoutTrimmedRecords(records, trimRules));
            if (sessions is { Count: > 0 })
            {
                AddSessionDeltasWithinTransaction(connection, transaction, sessions, replace: false);
                TrimOwnSessions(connection, transaction, trimRules, sessions);
            }
            // In the same transaction as the counts, so a response is never counted without being
            // claimed (a second file would then count it again) or claimed without being counted.
            if (claimedClaudeKeys is { Count: > 0 })
                ClaimClaudeKeysWithinTransaction(connection, transaction, sourceFileState.Path, claimedClaudeKeys);
            SetSourceFileWithinTransaction(connection, transaction, sourceFileState);
            transaction.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    private static void AddDeltaWithinTransaction(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<StatsRecord> records)
    {
        if (records.Count == 0)
            return;

        // One command for the whole batch: only the parameter values change per record.
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO usage (provider, day, hour, model, project, effort, machine, subagent, input_tokens, output_tokens, cache_creation_tokens, cache_read_tokens)
            VALUES ($provider, $day, $hour, $model, $project, $effort, $machine, $subagent, $input, $output, $cacheCreation, $cacheRead)
            ON CONFLICT (provider, day, hour, model, project, effort, machine, subagent) DO UPDATE SET
                input_tokens = input_tokens + excluded.input_tokens,
                output_tokens = output_tokens + excluded.output_tokens,
                cache_creation_tokens = cache_creation_tokens + excluded.cache_creation_tokens,
                cache_read_tokens = cache_read_tokens + excluded.cache_read_tokens
            """;
        var key = AddUsageKey(command);
        var input = AddParameter(command, "$input", SqliteType.Integer);
        var output = AddParameter(command, "$output", SqliteType.Integer);
        var cacheCreation = AddParameter(command, "$cacheCreation", SqliteType.Integer);
        var cacheRead = AddParameter(command, "$cacheRead", SqliteType.Integer);
        command.Prepare();

        foreach (var record in records)
        {
            key.Set(record);
            input.Value = record.InputTokens;
            output.Value = record.OutputTokens;
            cacheCreation.Value = record.CacheCreationTokens;
            cacheRead.Value = record.CacheReadTokens;
            command.ExecuteNonQuery();
        }
    }

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Adds each session delta to its stored session (or, with <paramref name="replace"/>,
    /// replaces the stored session by it) and brings the session's main model up to date from the
    /// per-model totals. A delta without main agent tokens never replaces a project that is already
    /// known.</summary>
    private static void AddSessionDeltasWithinTransaction(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<StatsSessionDelta> deltas, bool replace)
    {
        using var clear = connection.CreateCommand();
        clear.Transaction = transaction;
        clear.CommandText = """
            DELETE FROM session_model WHERE provider = $provider AND machine = $machine AND session_id = $session;
            DELETE FROM session WHERE provider = $provider AND machine = $machine AND session_id = $session;
            """;

        using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO session (provider, machine, session_id, project, first_utc, last_utc,
                input, output, cache_creation, cache_read, main_model, subagent_tokens)
            VALUES ($provider, $machine, $session, $project, $first, $last, $input, $output, $cacheCreation, $cacheRead, '', $subagent)
            ON CONFLICT (provider, machine, session_id) DO UPDATE SET
                project = CASE WHEN excluded.project <> '' AND ($main = 1 OR session.project = '')
                               THEN excluded.project ELSE session.project END,
                first_utc = MIN(first_utc, excluded.first_utc),
                last_utc = MAX(last_utc, excluded.last_utc),
                input = input + excluded.input,
                output = output + excluded.output,
                cache_creation = cache_creation + excluded.cache_creation,
                cache_read = cache_read + excluded.cache_read,
                subagent_tokens = subagent_tokens + excluded.subagent_tokens
            """;

        using var model = connection.CreateCommand();
        model.Transaction = transaction;
        model.CommandText = """
            INSERT INTO session_model (provider, machine, session_id, model, tokens)
            VALUES ($provider, $machine, $session, $model, $tokens)
            ON CONFLICT (provider, machine, session_id, model) DO UPDATE SET tokens = tokens + excluded.tokens
            """;

        using var mainModel = connection.CreateCommand();
        mainModel.Transaction = transaction;
        mainModel.CommandText = """
            UPDATE session SET main_model = COALESCE((
                SELECT model FROM session_model
                WHERE provider = $provider AND machine = $machine AND session_id = $session
                ORDER BY tokens DESC, model LIMIT 1), '')
            WHERE provider = $provider AND machine = $machine AND session_id = $session
            """;

        var clearKey = AddSessionKey(clear);
        var upsertKey = AddSessionKey(upsert);
        var project = AddParameter(upsert, "$project", SqliteType.Text);
        var first = AddParameter(upsert, "$first", SqliteType.Text);
        var last = AddParameter(upsert, "$last", SqliteType.Text);
        var input = AddParameter(upsert, "$input", SqliteType.Integer);
        var output = AddParameter(upsert, "$output", SqliteType.Integer);
        var cacheCreation = AddParameter(upsert, "$cacheCreation", SqliteType.Integer);
        var cacheRead = AddParameter(upsert, "$cacheRead", SqliteType.Integer);
        var subagent = AddParameter(upsert, "$subagent", SqliteType.Integer);
        var main = AddParameter(upsert, "$main", SqliteType.Integer);
        var modelKey = AddSessionKey(model);
        var modelName = AddParameter(model, "$model", SqliteType.Text);
        var modelTokens = AddParameter(model, "$tokens", SqliteType.Integer);
        var mainModelKey = AddSessionKey(mainModel);
        foreach (var statement in new[] { clear, upsert, model, mainModel })
            statement.Prepare();

        foreach (var delta in deltas)
        {
            clearKey.Set(delta);
            upsertKey.Set(delta);
            modelKey.Set(delta);
            mainModelKey.Set(delta);

            if (replace)
                clear.ExecuteNonQuery();

            project.Value = delta.Project;
            first.Value = FormatUtc(delta.FirstUtc);
            last.Value = FormatUtc(delta.LastUtc);
            input.Value = delta.InputTokens;
            output.Value = delta.OutputTokens;
            cacheCreation.Value = delta.CacheCreationTokens;
            cacheRead.Value = delta.CacheReadTokens;
            subagent.Value = delta.SubagentTokens;
            main.Value = delta.HasMainThreadTokens ? 1 : 0;
            upsert.ExecuteNonQuery();

            foreach (var (name, tokens) in delta.ModelTokens)
            {
                modelName.Value = name;
                modelTokens.Value = tokens;
                model.ExecuteNonQuery();
            }

            mainModel.ExecuteNonQuery();
        }
    }

    /// <summary>The three parameters that name one session (provider, machine, session id), added to
    /// <paramref name="command"/> once so each delta only sets their values.</summary>
    private static SessionKeyParameters AddSessionKey(SqliteCommand command) => new(
        AddParameter(command, "$provider", SqliteType.Text),
        AddParameter(command, "$machine", SqliteType.Text),
        AddParameter(command, "$session", SqliteType.Text));

    /// <summary>The eight parameters that name one usage row, added to <paramref name="command"/> once
    /// so each record only sets their values.</summary>
    private static UsageKeyParameters AddUsageKey(SqliteCommand command) => new(
        AddParameter(command, "$provider", SqliteType.Text),
        AddParameter(command, "$day", SqliteType.Text),
        AddParameter(command, "$hour", SqliteType.Integer),
        AddParameter(command, "$model", SqliteType.Text),
        AddParameter(command, "$project", SqliteType.Text),
        AddParameter(command, "$effort", SqliteType.Text),
        AddParameter(command, "$machine", SqliteType.Text),
        AddParameter(command, "$subagent", SqliteType.Integer));

    private readonly record struct UsageKeyParameters(
        SqliteParameter Provider, SqliteParameter Day, SqliteParameter Hour, SqliteParameter Model,
        SqliteParameter Project, SqliteParameter Effort, SqliteParameter Machine, SqliteParameter Subagent)
    {
        public void Set(StatsRecord record)
        {
            Provider.Value = record.Provider;
            Day.Value = record.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Hour.Value = record.Hour;
            Model.Value = record.Model;
            Project.Value = record.Project;
            Effort.Value = record.Effort;
            Machine.Value = record.Machine;
            Subagent.Value = record.Subagent ? 1 : 0;
        }
    }

    private readonly record struct SessionKeyParameters(SqliteParameter Provider, SqliteParameter Machine, SqliteParameter Session)
    {
        public void Set(StatsSessionDelta delta)
        {
            Provider.Value = delta.Provider;
            Machine.Value = delta.Machine;
            Session.Value = delta.SessionId;
        }
    }

    /// <summary>True when the index holds at least one usage row. False too when it cannot be read.</summary>
    public bool HasUsageRows()
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS (SELECT 1 FROM usage)";
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    /// <summary>True once the sessions of the usage rows an older version left behind were filled in.</summary>
    public bool IsSessionBackfillDone() =>
        // Unreadable: do not start a pass that could not be written either.
        ReadMetaFlag(SessionsBackfilledKey, onError: true);

    /// <summary>True when the meta flag <paramref name="key"/> is set to "1". An index that is not
    /// usable or cannot be read answers <paramref name="onError"/>, which each caller chooses so that
    /// a failed read errs on its safe side.</summary>
    private bool ReadMetaFlag(string key, bool onError)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return onError;

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM meta WHERE key = $key";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string == "1";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return onError;
        }
    }

    /// <summary>Writes the sessions found by the one-time backfill, replacing whatever the store holds
    /// for the same sessions, and marks the backfill done - in one transaction, so a failed write
    /// leaves the pass to be repeated. The usage rows are not touched. False when nothing was written.</summary>
    public bool ReplaceSessionsAndMarkBackfilled(IReadOnlyList<StatsSessionDelta> sessions)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var transaction = connection.BeginTransaction();
            AddSessionDeltasWithinTransaction(connection, transaction, sessions, replace: true);
            using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, '1')";
            mark.Parameters.AddWithValue("$key", SessionsBackfilledKey);
            mark.ExecuteNonQuery();
            transaction.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    /// <summary>True once the usage rows written before the subagent flag existed were corrected.</summary>
    public bool IsSubagentUsageBackfillDone() => ReadMetaFlag(SubagentUsageBackfilledKey, onError: true);

    /// <summary>Moves tokens from the main agent rows to the matching subagent rows of this machine,
    /// so each key ends up with at least the subagent totals in <paramref name="subagentTotals"/>
    /// (records flagged as subagent, summed per key from the source files). Per key and token column
    /// the move is the missing part of the subagent row, never more than the main row holds, so no
    /// token is created or lost and rows indexed after the flag existed stay as they are. A main
    /// row left with no tokens is deleted. Marks the pass done in the same transaction. Returns the
    /// moved token total, or null when nothing was written (the pass is then repeated).</summary>
    public long? MoveSubagentUsageAndMarkBackfilled(IReadOnlyList<StatsRecord> subagentTotals)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var transaction = connection.BeginTransaction();
            long movedTotal = 0;
            foreach (var wanted in subagentTotals)
            {
                var main = ReadUsageRow(connection, transaction, wanted, subagent: false);
                if (main is null)
                    continue;

                var flagged = ReadUsageRow(connection, transaction, wanted, subagent: true);
                var move = new StatsRecord(
                    wanted.Provider, wanted.Day, wanted.Model, wanted.Project,
                    MissingPart(wanted.InputTokens, flagged?.InputTokens ?? 0, main.InputTokens),
                    MissingPart(wanted.OutputTokens, flagged?.OutputTokens ?? 0, main.OutputTokens),
                    MissingPart(wanted.CacheCreationTokens, flagged?.CacheCreationTokens ?? 0, main.CacheCreationTokens),
                    MissingPart(wanted.CacheReadTokens, flagged?.CacheReadTokens ?? 0, main.CacheReadTokens),
                    wanted.Hour, wanted.Effort, Subagent: true);
                if (move.TotalTokens == 0)
                    continue;

                var remaining = new StatsRecord(
                    main.Provider, main.Day, main.Model, main.Project,
                    -move.InputTokens, -move.OutputTokens, -move.CacheCreationTokens, -move.CacheReadTokens,
                    main.Hour, main.Effort);
                AddDeltaWithinTransaction(connection, transaction, [remaining, move]);
                if (main.TotalTokens - move.TotalTokens == 0)
                    DeleteUsageRow(connection, transaction, main);
                movedTotal += move.TotalTokens;
            }

            using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, '1')";
            mark.Parameters.AddWithValue("$key", SubagentUsageBackfilledKey);
            mark.ExecuteNonQuery();
            transaction.Commit();
            return movedTotal;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>True once the Claude tokens that earlier builds missed (a response's later, fuller
    /// copies) were added.</summary>
    public bool IsClaudeCopyBackfillDone() => ReadMetaFlag(ClaudeCopyBackfilledKey, onError: true);

    /// <summary>Adds the tokens the one-time Claude pass found to the usage rows and the session
    /// totals (additive, like <see cref="ApplyIndexResult"/>), records the counted tokens of each
    /// file's last response, and marks the pass done - all in one transaction. Returns the added
    /// output tokens, or null when nothing was written (the pass is then repeated).</summary>
    public long? ApplyClaudeCopyBackfill(
        IReadOnlyList<StatsRecord> records, IReadOnlyList<StatsSessionDelta> sessions,
        IReadOnlyList<(string Path, string MessageKey, ClaudeCopyTokens Counted)> lastMessages)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var transaction = connection.BeginTransaction();
            AddDeltaWithinTransaction(connection, transaction, records);
            if (sessions.Count > 0)
                AddSessionDeltasWithinTransaction(connection, transaction, sessions, replace: false);

            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE source_file
                    SET counted_input = $input, counted_output = $output, counted_cache_creation = $cacheCreation, counted_cache_read = $cacheRead
                    WHERE path = $path AND last_message_key = $key AND counted_output IS NULL
                    """;
                foreach (var (path, key, counted) in lastMessages)
                {
                    update.Parameters.Clear();
                    update.Parameters.AddWithValue("$path", path);
                    update.Parameters.AddWithValue("$key", key);
                    update.Parameters.AddWithValue("$input", counted.Input);
                    update.Parameters.AddWithValue("$output", counted.Output);
                    update.Parameters.AddWithValue("$cacheCreation", counted.CacheCreation);
                    update.Parameters.AddWithValue("$cacheRead", counted.CacheRead);
                    update.ExecuteNonQuery();
                }
            }

            using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, '1')";
            mark.Parameters.AddWithValue("$key", ClaudeCopyBackfilledKey);
            mark.ExecuteNonQuery();
            transaction.Commit();
            return records.Sum(record => record.OutputTokens);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>True once the Claude responses that two transcripts both counted were corrected.</summary>
    public bool IsClaudeOwnerPassDone() => ReadMetaFlag(ClaudeOwnerPassKey, onError: true);

    /// <summary>True only when the index was read successfully and the owner pass is marked done. Any
    /// error answers false: switching claims on before the pass ran loses tokens for good, while
    /// leaving them off merely counts the old way for one more walk.</summary>
    public bool IsClaudeOwnerPassConfirmedDone() => ReadMetaFlag(ClaudeOwnerPassKey, onError: false);

    /// <summary>Remembers that <paramref name="path"/> was counted only from <paramref name="countedFrom"/>
    /// on: its offset was moved to the end of a replaced file without reading it, so the owner pass
    /// must not take that unread part into account. False when nothing was written.</summary>
    public bool SetClaudeOwnerSkip(string path, long countedFrom)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value)";
            command.Parameters.AddWithValue("$key", ClaudeOwnerSkipPrefix + path);
            command.Parameters.AddWithValue("$value", countedFrom.ToString(CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    /// <summary>The offsets set by <see cref="SetClaudeOwnerSkip"/>, per file. Null when they cannot be
    /// read: the pass is then left for the next walk.</summary>
    public Dictionary<string, long>? LoadClaudeOwnerSkips()
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            var skips = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT key, value FROM meta WHERE substr(key, 1, $length) = $prefix";
            command.Parameters.AddWithValue("$length", ClaudeOwnerSkipPrefix.Length);
            command.Parameters.AddWithValue("$prefix", ClaudeOwnerSkipPrefix);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (long.TryParse(reader.GetString(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var from))
                    skips[reader.GetString(0)[ClaudeOwnerSkipPrefix.Length..]] = from;
            }

            return skips;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>Records <paramref name="path"/> as the file that counted each of <paramref name="keys"/>;
    /// a key another file already owns stays with it. False when nothing was written.</summary>
    public bool ClaimClaudeKeys(string path, IReadOnlyCollection<string> keys)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var transaction = connection.BeginTransaction();
            ClaimClaudeKeysWithinTransaction(connection, transaction, path, keys);
            transaction.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    /// <summary>Replaces every claim with the given ones in one transaction: the files in the order
    /// given (the first to hold a response owns it). Used by the one-time owner pass, which runs
    /// before the walk writes any claim, so a claim found here is a leftover of an earlier unfinished
    /// pass. False when nothing was written.</summary>
    public bool ReplaceClaudeClaims(IReadOnlyList<(string Path, IReadOnlyCollection<long> Hashes)> claims)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var transaction = connection.BeginTransaction();
            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = transaction;
                clear.CommandText = "DELETE FROM claude_message";
                clear.ExecuteNonQuery();
            }

            foreach (var (path, hashes) in claims)
                ClaimClaudeHashesWithinTransaction(connection, transaction, path, hashes);
            transaction.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    /// <summary>How many runs in a row the one-time pass <paramref name="pass"/> has now waited for an
    /// unreadable file, this one included; null when the count cannot be stored.</summary>
    public int? NoteBlockedRun(string pass)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var transaction = connection.BeginTransaction();
            using var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT value FROM meta WHERE key = $key";
            read.Parameters.AddWithValue("$key", BlockedRunsPrefix + pass);
            var runs = int.TryParse(read.ExecuteScalar() as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var before) ? before + 1 : 1;
            using var write = connection.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, $value)";
            write.Parameters.AddWithValue("$key", BlockedRunsPrefix + pass);
            write.Parameters.AddWithValue("$value", runs.ToString(CultureInfo.InvariantCulture));
            write.ExecuteNonQuery();
            transaction.Commit();
            return runs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>How many runs in a row the one-time pass <paramref name="pass"/> has waited for an
    /// unreadable file so far, without counting a run; 0 when none, null when the count cannot be read.</summary>
    public int? PeekBlockedRuns(string pass)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var read = connection.CreateCommand();
            read.CommandText = "SELECT value FROM meta WHERE key = $key";
            read.Parameters.AddWithValue("$key", BlockedRunsPrefix + pass);
            return int.TryParse(read.ExecuteScalar() as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var runs) ? runs : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    // One meta row per one-time pass that waited for an unreadable file: the number of runs so far.
    private const string BlockedRunsPrefix = "pass_blocked_runs|";

    private static void ClaimClaudeKeysWithinTransaction(
        SqliteConnection connection, SqliteTransaction transaction, string path, IReadOnlyCollection<string> keys) =>
        ClaimClaudeHashesWithinTransaction(connection, transaction, path, keys.Select(ClaudeKeyHash));

    private static void ClaimClaudeHashesWithinTransaction(
        SqliteConnection connection, SqliteTransaction transaction, string path, IEnumerable<long> hashes)
    {
        // Rows are never pruned: a resumed copy of a transcript that is gone must still be recognised.
        using (var add = connection.CreateCommand())
        {
            add.Transaction = transaction;
            add.CommandText = "INSERT OR IGNORE INTO claude_file (path) VALUES ($path)";
            add.Parameters.AddWithValue("$path", path);
            add.ExecuteNonQuery();
        }

        long file;
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT id FROM claude_file WHERE path = $path";
            find.Parameters.AddWithValue("$path", path);
            file = Convert.ToInt64(find.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO claude_message (hash, file) VALUES ($hash, $file)";
        var hash = AddParameter(command, "$hash", SqliteType.Integer);
        command.Parameters.AddWithValue("$file", file);
        command.Prepare();
        foreach (var value in hashes)
        {
            hash.Value = value;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>A stable 64-bit digest of a Claude message key: the first eight bytes of its SHA-256.
    /// Two different responses meet only by a chance of about one in 10^19 per pair.</summary>
    internal static long ClaudeKeyHash(string key) =>
        BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>Opens a lookup of which file counted a Claude response first; null when the index
    /// cannot be read. Holds one connection and prepared statements, and reads a file's responses in
    /// one read transaction (<see cref="ClaudeOwnerLookup.EndRead"/> ends it), so a file with thousands
    /// of responses is checked without a lock round trip each.</summary>
    internal ClaudeOwnerLookup? OpenClaudeOwners()
    {
        try
        {
            var connection = Open();
            if (!IsUsable)
            {
                connection.Dispose();
                return null;
            }

            return new ClaudeOwnerLookup(connection);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    internal sealed class ClaudeOwnerLookup : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly SqliteCommand _command;
        private readonly SqliteParameter _hash;
        private readonly SqliteCommand _fileCommand;
        private readonly SqliteParameter _path;
        private SqliteTransaction? _transaction;
        private bool _prepared;
        private int _reads;

        // A read transaction keeps other connections from committing; a large transcript would hold
        // it for the whole read, so it ends after this many lookups and the next one starts anew.
        private const int LookupsPerTransaction = 500;

        internal ClaudeOwnerLookup(SqliteConnection connection)
        {
            _connection = connection;
            _command = connection.CreateCommand();
            _command.CommandText = "SELECT file FROM claude_message WHERE hash = $hash";
            _hash = AddParameter(_command, "$hash", SqliteType.Integer);
            _fileCommand = connection.CreateCommand();
            _fileCommand.CommandText = "SELECT id FROM claude_file WHERE path = $path";
            _path = AddParameter(_fileCommand, "$path", SqliteType.Text);
        }

        private void BeginRead()
        {
            if (_transaction is not null)
                return;

            _transaction = _connection.BeginTransaction(deferred: true);
            _command.Transaction = _transaction;
            _fileCommand.Transaction = _transaction;
            if (!_prepared)
            {
                _command.Prepare();
                _fileCommand.Prepare();
                _prepared = true;
            }
        }

        private void CountLookup()
        {
            if (++_reads >= LookupsPerTransaction)
                EndRead();
        }

        /// <summary>Ends the read transaction of the file just read. It must end before anything is
        /// written to the index: an open read blocks the commit of another connection.</summary>
        public void EndRead()
        {
            var transaction = _transaction;
            _transaction = null;
            _reads = 0;
            if (transaction is null)
                return;

            try
            {
                transaction.Dispose();
            }
            catch (SqliteException)
            {
                Failed = true;
            }

            _command.Transaction = null;
            _fileCommand.Transaction = null;
        }

        /// <summary>True once a lookup failed: the answers so far cannot be trusted and the file being
        /// read must be left for the next walk.</summary>
        public bool Failed { get; private set; }

        /// <summary>The file (its number, see <see cref="FileIdOf"/>) that counted <paramref name="key"/>
        /// first; null when none did (or the lookup failed).</summary>
        public long? OwnerOf(string key)
        {
            try
            {
                BeginRead();
                _hash.Value = ClaudeKeyHash(key);
                var owner = _command.ExecuteScalar() is long file ? file : (long?)null;
                CountLookup();
                return owner;
            }
            catch (SqliteException)
            {
                Failed = true;
                return null;
            }
        }

        /// <summary>The number of a file that owns at least one response; null for a file that owns
        /// none (or when the lookup failed).</summary>
        public long? FileIdOf(string path)
        {
            try
            {
                BeginRead();
                _path.Value = path;
                var id = _fileCommand.ExecuteScalar() is long file ? file : (long?)null;
                CountLookup();
                return id;
            }
            catch (SqliteException)
            {
                Failed = true;
                return null;
            }
        }

        public void Dispose()
        {
            EndRead();
            _command.Dispose();
            _fileCommand.Dispose();
            _connection.Dispose();
        }
    }

    /// <summary>What <see cref="ApplyClaudeOwnerCorrection"/> took out: the token total, and how many
    /// usage records were left alone because their row is missing or holds less than the record.</summary>
    public readonly record struct ClaudeOwnerCorrection(long Removed, int Skipped);

    /// <summary>Takes the tokens of Claude responses that a second transcript counted again out of the
    /// usage rows and session totals they were added to and marks the one-time pass done - in one
    /// transaction. A usage record whose row is gone or holds less than the record (the machine's time
    /// zone moved since the tokens were filed) is skipped, never clamped into another hour; a row left
    /// empty is removed. Null when nothing was written (the pass is then repeated).</summary>
    public ClaudeOwnerCorrection? ApplyClaudeOwnerCorrection(IReadOnlyList<StatsRecord> duplicates, IReadOnlyList<StatsSessionDelta> sessions)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var transaction = connection.BeginTransaction();
            var correction = SubtractUsageWithinTransaction(connection, transaction, duplicates);
            SubtractSessionsWithinTransaction(connection, transaction, sessions);
            using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText = "INSERT OR REPLACE INTO meta (key, value) VALUES ($key, '1')";
            mark.Parameters.AddWithValue("$key", ClaudeOwnerPassKey);
            mark.ExecuteNonQuery();
            using var clearSkips = connection.CreateCommand();
            clearSkips.Transaction = transaction;
            clearSkips.CommandText = "DELETE FROM meta WHERE substr(key, 1, $length) = $prefix";
            clearSkips.Parameters.AddWithValue("$length", ClaudeOwnerSkipPrefix.Length);
            clearSkips.Parameters.AddWithValue("$prefix", ClaudeOwnerSkipPrefix);
            clearSkips.ExecuteNonQuery();
            transaction.Commit();
            return correction;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    private static ClaudeOwnerCorrection SubtractUsageWithinTransaction(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<StatsRecord> records)
    {
        if (records.Count == 0)
            return new ClaudeOwnerCorrection(0, 0);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE usage SET
                input_tokens = input_tokens - $input,
                output_tokens = output_tokens - $output,
                cache_creation_tokens = cache_creation_tokens - $cacheCreation,
                cache_read_tokens = cache_read_tokens - $cacheRead
            WHERE provider = $provider AND day = $day AND hour = $hour AND model = $model AND project = $project
              AND effort = $effort AND machine = $machine AND subagent = $subagent
              AND input_tokens >= $input AND output_tokens >= $output
              AND cache_creation_tokens >= $cacheCreation AND cache_read_tokens >= $cacheRead
            """;
        using var remove = connection.CreateCommand();
        remove.Transaction = transaction;
        remove.CommandText = """
            DELETE FROM usage
            WHERE provider = $provider AND day = $day AND hour = $hour AND model = $model AND project = $project
              AND effort = $effort AND machine = $machine AND subagent = $subagent
              AND input_tokens = 0 AND output_tokens = 0 AND cache_creation_tokens = 0 AND cache_read_tokens = 0
            """;
        var commandKey = AddUsageKey(command);
        var input = AddParameter(command, "$input", SqliteType.Integer);
        var output = AddParameter(command, "$output", SqliteType.Integer);
        var cacheCreation = AddParameter(command, "$cacheCreation", SqliteType.Integer);
        var cacheRead = AddParameter(command, "$cacheRead", SqliteType.Integer);
        var removeKey = AddUsageKey(remove);
        command.Prepare();
        remove.Prepare();

        long removed = 0;
        var skipped = 0;
        foreach (var record in records)
        {
            commandKey.Set(record);
            removeKey.Set(record);
            input.Value = record.InputTokens;
            output.Value = record.OutputTokens;
            cacheCreation.Value = record.CacheCreationTokens;
            cacheRead.Value = record.CacheReadTokens;
            if (command.ExecuteNonQuery() == 0)
            {
                skipped++;
                continue;
            }

            removed += record.TotalTokens;
            remove.ExecuteNonQuery();
        }

        return new ClaudeOwnerCorrection(removed, skipped);
    }

    private static void SubtractSessionsWithinTransaction(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<StatsSessionDelta> deltas)
    {
        if (deltas.Count == 0)
            return;

        using var session = connection.CreateCommand();
        session.Transaction = transaction;
        session.CommandText = """
            UPDATE session SET
                input = MAX(0, input - $input),
                output = MAX(0, output - $output),
                cache_creation = MAX(0, cache_creation - $cacheCreation),
                cache_read = MAX(0, cache_read - $cacheRead),
                subagent_tokens = MAX(0, subagent_tokens - $subagent)
            WHERE provider = $provider AND machine = $machine AND session_id = $session
            """;
        using var model = connection.CreateCommand();
        model.Transaction = transaction;
        model.CommandText = """
            UPDATE session_model SET tokens = MAX(0, tokens - $tokens)
            WHERE provider = $provider AND machine = $machine AND session_id = $session AND model = $model
            """;
        // Only what this correction touched: a model or session it brought to zero tokens is not listed any more.
        using var dropModel = connection.CreateCommand();
        dropModel.Transaction = transaction;
        dropModel.CommandText = """
            DELETE FROM session_model
            WHERE provider = $provider AND machine = $machine AND session_id = $session AND model = $model AND tokens = 0
            """;
        using var mainModel = connection.CreateCommand();
        mainModel.Transaction = transaction;
        mainModel.CommandText = """
            UPDATE session SET main_model = COALESCE((
                SELECT model FROM session_model
                WHERE provider = $provider AND machine = $machine AND session_id = $session
                ORDER BY tokens DESC, model LIMIT 1), '')
            WHERE provider = $provider AND machine = $machine AND session_id = $session
            """;
        using var dropSession = connection.CreateCommand();
        dropSession.Transaction = transaction;
        dropSession.CommandText = """
            DELETE FROM session
            WHERE provider = $provider AND machine = $machine AND session_id = $session
              AND input = 0 AND output = 0 AND cache_creation = 0 AND cache_read = 0
            """;
        using var dropSessionModels = connection.CreateCommand();
        dropSessionModels.Transaction = transaction;
        dropSessionModels.CommandText = """
            DELETE FROM session_model
            WHERE provider = $provider AND machine = $machine AND session_id = $session
              AND NOT EXISTS (SELECT 1 FROM session
                              WHERE provider = $provider AND machine = $machine AND session_id = $session)
            """;
        var sessionKey = AddSessionKey(session);
        var input = AddParameter(session, "$input", SqliteType.Integer);
        var output = AddParameter(session, "$output", SqliteType.Integer);
        var cacheCreation = AddParameter(session, "$cacheCreation", SqliteType.Integer);
        var cacheRead = AddParameter(session, "$cacheRead", SqliteType.Integer);
        var subagent = AddParameter(session, "$subagent", SqliteType.Integer);
        var modelKey = AddSessionKey(model);
        var modelName = AddParameter(model, "$model", SqliteType.Text);
        var modelTokens = AddParameter(model, "$tokens", SqliteType.Integer);
        var dropModelKey = AddSessionKey(dropModel);
        var dropModelName = AddParameter(dropModel, "$model", SqliteType.Text);
        var mainModelKey = AddSessionKey(mainModel);
        var dropSessionKey = AddSessionKey(dropSession);
        var dropSessionModelsKey = AddSessionKey(dropSessionModels);
        foreach (var statement in new[] { session, model, dropModel, mainModel, dropSession, dropSessionModels })
            statement.Prepare();

        foreach (var delta in deltas)
        {
            sessionKey.Set(delta);
            modelKey.Set(delta);
            dropModelKey.Set(delta);
            mainModelKey.Set(delta);
            dropSessionKey.Set(delta);
            dropSessionModelsKey.Set(delta);

            input.Value = delta.InputTokens;
            output.Value = delta.OutputTokens;
            cacheCreation.Value = delta.CacheCreationTokens;
            cacheRead.Value = delta.CacheReadTokens;
            subagent.Value = delta.SubagentTokens;
            session.ExecuteNonQuery();

            foreach (var (name, tokens) in delta.ModelTokens)
            {
                modelName.Value = name;
                modelTokens.Value = tokens;
                model.ExecuteNonQuery();
                dropModelName.Value = name;
                dropModel.ExecuteNonQuery();
            }

            mainModel.ExecuteNonQuery();
            if (dropSession.ExecuteNonQuery() > 0)
                dropSessionModels.ExecuteNonQuery();
        }
    }

    private static long MissingPart(long wanted, long already, long available) =>
        Math.Min(Math.Max(wanted - already, 0), available);

    private static StatsRecord? ReadUsageRow(SqliteConnection connection, SqliteTransaction transaction, StatsRecord key, bool subagent)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT input_tokens, output_tokens, cache_creation_tokens, cache_read_tokens FROM usage
            WHERE provider = $provider AND day = $day AND hour = $hour AND model = $model AND project = $project
              AND effort = $effort AND machine = '' AND subagent = $subagent
            """;
        BindUsageKey(command, key, subagent);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new StatsRecord(key.Provider, key.Day, key.Model, key.Project,
                reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), key.Hour, key.Effort, Subagent: subagent)
            : null;
    }

    private static void DeleteUsageRow(SqliteConnection connection, SqliteTransaction transaction, StatsRecord key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM usage
            WHERE provider = $provider AND day = $day AND hour = $hour AND model = $model AND project = $project
              AND effort = $effort AND machine = '' AND subagent = $subagent
            """;
        BindUsageKey(command, key, key.Subagent);
        command.ExecuteNonQuery();
    }

    private static void BindUsageKey(SqliteCommand command, StatsRecord key, bool subagent)
    {
        command.Parameters.AddWithValue("$provider", key.Provider);
        command.Parameters.AddWithValue("$day", key.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$hour", key.Hour);
        command.Parameters.AddWithValue("$model", key.Model);
        command.Parameters.AddWithValue("$project", key.Project);
        command.Parameters.AddWithValue("$effort", key.Effort);
        command.Parameters.AddWithValue("$subagent", subagent ? 1 : 0);
    }

    /// <summary>Every stored session, unfiltered; the window filters them by their start day.</summary>
    public IReadOnlyList<StatsSessionRecord> LoadSessions()
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return [];

            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT provider, machine, session_id, project, first_utc, last_utc,
                       input, output, cache_creation, cache_read, main_model, subagent_tokens
                FROM session
                """;
            using var reader = command.ExecuteReader();

            var results = new List<StatsSessionRecord>();
            while (reader.Read())
            {
                if (!DateTimeOffset.TryParse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var first)
                    || !DateTimeOffset.TryParse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last))
                    continue;

                results.Add(new StatsSessionRecord(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), first, last,
                    reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetString(10), reader.GetInt64(11)));
            }

            return results;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or FormatException)
        {
            return [];
        }
    }

    private static SqliteParameter AddParameter(SqliteCommand command, string name, SqliteType type)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.SqliteType = type;
        command.Parameters.Add(parameter);
        return parameter;
    }

    /// <summary>Every stored row, unfiltered - the raw material <c>StatsAggregator</c> groups by
    /// whatever the window's period/grouping selection currently is.</summary>
    public IReadOnlyList<StatsRecord> LoadAll()
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return [];

            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT provider, day, model, project, input_tokens, output_tokens, cache_creation_tokens, cache_read_tokens, hour, effort, machine, subagent FROM usage";
            using var reader = command.ExecuteReader();

            var results = new List<StatsRecord>();
            // The text columns repeat across thousands of rows; one instance per distinct value.
            var interned = new Dictionary<string, string>(StringComparer.Ordinal);
            string Intern(string value) => interned.TryGetValue(value, out var known) ? known : interned[value] = value;
            while (reader.Read())
            {
                // A row a future build wrote in some shape this one no longer parses is skipped
                // rather than failing the whole load - the statistics window still opens with
                // whatever else is readable.
                if (!DateOnly.TryParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    continue;

                results.Add(new StatsRecord(
                    Provider: Intern(reader.GetString(0)),
                    Day: day,
                    Model: Intern(reader.GetString(2)),
                    Project: Intern(reader.GetString(3)),
                    InputTokens: reader.GetInt64(4),
                    OutputTokens: reader.GetInt64(5),
                    CacheCreationTokens: reader.GetInt64(6),
                    CacheReadTokens: reader.GetInt64(7),
                    Hour: reader.GetInt32(8),
                    Effort: Intern(reader.GetString(9)),
                    Machine: Intern(reader.GetString(10)),
                    Subagent: reader.GetInt32(11) != 0));
            }

            return results;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or FormatException)
        {
            return [];
        }
    }

    /// <summary>The sum of every token column across every row for <paramref name="providerId"/> from
    /// the local hour containing <paramref name="localStart"/> onward (the index keeps a local day
    /// plus hour), computed directly in SQL rather than through <see cref="LoadAll"/> - a caller that
    /// only wants one provider's running window total should never pay for pulling and summing every
    /// row of every provider first. <paramref name="modelContains"/> narrows it to the models whose
    /// name contains that text, case-insensitively and literally (no wildcards). Null when the index
    /// could not be read, which is not the same as no tokens.</summary>
    public long? SumTokensSince(string providerId, DateTime localStart, string? modelContains = null)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT SUM(input_tokens + output_tokens + cache_creation_tokens + cache_read_tokens)
                FROM usage WHERE {WindowSliceFilter(command, providerId, localStart, modelContains)}
                """;
            var result = command.ExecuteScalar();
            return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>The WHERE condition of one window slice, with its parameters added to
    /// <paramref name="command"/>: a provider, everything from the local hour of
    /// <paramref name="localStart"/> on, and optionally the models whose name contains
    /// <paramref name="modelContains"/> (case-insensitive, literal). One place for both token sums,
    /// which must always agree.</summary>
    private static string WindowSliceFilter(SqliteCommand command, string providerId, DateTime localStart, string? modelContains)
    {
        command.Parameters.AddWithValue("$provider", providerId);
        command.Parameters.AddWithValue("$day", localStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$hour", localStart.Hour);
        var filter = "provider = $provider AND (day > $day OR (day = $day AND hour >= $hour))";
        if (modelContains is not { Length: > 0 })
            return filter;

        var escaped = modelContains.ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        command.Parameters.AddWithValue("$model", "%" + escaped + "%");
        return filter + " AND lower(model) LIKE $model ESCAPE '\\'";
    }

    /// <summary>The same window slice as <see cref="SumTokensSince"/>, kept apart by model and by main
    /// agent or subagent: one row per pair with its token sum, empty pairs left out. Their sum is
    /// what <see cref="SumTokensSince"/> answers for the same arguments. Null when the index could not
    /// be read.</summary>
    public IReadOnlyList<WindowShareRow>? SumTokensByModelSince(string providerId, DateTime localStart, string? modelContains = null)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT model, subagent, SUM(input_tokens + output_tokens + cache_creation_tokens + cache_read_tokens)
                FROM usage WHERE {WindowSliceFilter(command, providerId, localStart, modelContains)} GROUP BY model, subagent
                """;

            var rows = new List<WindowShareRow>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var tokens = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                if (tokens > 0)
                    rows.Add(new WindowShareRow(reader.GetString(0), reader.GetInt64(1) != 0, tokens));
            }

            return rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>The per-file lookup; matches the <c>source_file_path_nocase</c> index, so a lookup is
    /// a seek and not a scan of every remembered file.</summary>
    internal const string SourceFileLookupSql = """
        SELECT path, provider, offset, size, write_time_utc, current_model,
               cumulative_input_tokens, cumulative_output_tokens, cumulative_cache_creation_tokens, cumulative_cache_read_tokens,
               current_effort, last_message_key, counted_input, counted_output, counted_cache_creation, counted_cache_read
        FROM source_file WHERE path = $path COLLATE NOCASE ORDER BY offset DESC LIMIT 1
        """;

    /// <summary>The same lookup by the snapshot's rule (ordinal, ignoring case for every letter);
    /// a scan, so only asked after <see cref="SourceFileLookupSql"/> found nothing for a path with
    /// non-ASCII characters. Needs the <c>path_equals_ignore_case</c> function on the connection.</summary>
    internal const string SourceFileFoldedLookupSql = """
        SELECT path, provider, offset, size, write_time_utc, current_model,
               cumulative_input_tokens, cumulative_output_tokens, cumulative_cache_creation_tokens, cumulative_cache_read_tokens,
               current_effort, last_message_key, counted_input, counted_output, counted_cache_creation, counted_cache_read
        FROM source_file WHERE path_equals_ignore_case(path, $path) ORDER BY offset DESC LIMIT 1
        """;

    public StatsSourceFileState? GetSourceFile(string path) =>
        TryGetSourceFile(path, out var state) ? state : null;

    /// <summary>False when the index could not be read at all, which is not the same as "no row":
    /// the indexer must then leave the file alone for this walk, because reading it as a new file
    /// would add all of its usage a second time.</summary>
    public bool TryGetSourceFile(string path, out StatsSourceFileState? state)
    {
        state = null;
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var command = connection.CreateCommand();
            command.CommandText = SourceFileLookupSql;
            command.Parameters.AddWithValue("$path", path);
            using (var reader = command.ExecuteReader())
            {
                if (reader.Read())
                {
                    state = ReadSourceFileState(reader, reader.GetString(0), firstColumn: 1);
                    return true;
                }
            }

            // NOCASE folds ASCII letters only, while the in-memory snapshot of the same rows matches
            // with OrdinalIgnoreCase: a path that differs in the case of a non-ASCII letter (an umlaut
            // in the user's folder) is found here by the same rule, so the file is not read again.
            // A pure ASCII path has nothing more to find, so it never pays for the scan.
            if (path.Any(character => character > 127))
            {
                connection.CreateFunction<string?, string?, long>(
                    "path_equals_ignore_case",
                    (left, right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
                using var folded = connection.CreateCommand();
                folded.CommandText = SourceFileFoldedLookupSql;
                folded.Parameters.AddWithValue("$path", path);
                using var foldedReader = folded.ExecuteReader();
                if (foldedReader.Read())
                    state = ReadSourceFileState(foldedReader, foldedReader.GetString(0), firstColumn: 1);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or FormatException)
        {
            return false;
        }
    }

    /// <summary>Every remembered source file in one query, keyed by path without regard to case (the
    /// state itself keeps the path as stored). The indexer
    /// reads this once per walk instead of opening the database once for each of several thousand
    /// unchanged session files. Empty when the index cannot be read, so the caller falls back to
    /// asking per file.</summary>
    public Dictionary<string, StatsSourceFileState> LoadSourceFiles()
    {
        TryLoadSourceFiles(out var states);
        return states;
    }

    /// <summary>The same snapshot, saying whether it could be read: false when the index is locked,
    /// unreadable or from a newer build - an empty result is then a failed read, not an index without
    /// files, which a one-time pass must never mistake for "nothing to do".</summary>
    public bool TryLoadSourceFiles(out Dictionary<string, StatsSourceFileState> states)
    {
        states = new Dictionary<string, StatsSourceFileState>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT path, provider, offset, size, write_time_utc, current_model,
                       cumulative_input_tokens, cumulative_output_tokens, cumulative_cache_creation_tokens, cumulative_cache_read_tokens,
                       current_effort, last_message_key, counted_input, counted_output, counted_cache_creation, counted_cache_read
                FROM source_file
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var path = reader.GetString(0);
                var state = ReadSourceFileState(reader, path, firstColumn: 1);
                // Rows that differ only by case: the one that has read furthest is the one to resume from.
                if (!states.TryGetValue(path, out var twin) || state.Offset > twin.Offset)
                    states[path] = state;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or FormatException)
        {
            states = new Dictionary<string, StatsSourceFileState>(StringComparer.OrdinalIgnoreCase);
            return false;
        }
    }

    // A time that does not parse (a future build's format, a hand-edited file) reads as the oldest
    // possible one: it never matches the file on disk, so the file is read on from its stored offset
    // and the row is rewritten with a good time.
    private static DateTime ParseWriteTime(string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? time : DateTime.MinValue;

    private static StatsSourceFileState ReadSourceFileState(SqliteDataReader reader, string path, int firstColumn) => new(
        Path: path,
        Provider: reader.GetString(firstColumn),
        Offset: reader.GetInt64(firstColumn + 1),
        Size: reader.GetInt64(firstColumn + 2),
        WriteTimeUtc: ParseWriteTime(reader.GetString(firstColumn + 3)),
        CurrentModel: reader.GetString(firstColumn + 4),
        CumulativeInputTokens: reader.GetInt64(firstColumn + 5),
        CumulativeOutputTokens: reader.GetInt64(firstColumn + 6),
        CumulativeCacheCreationTokens: reader.GetInt64(firstColumn + 7),
        CumulativeCacheReadTokens: reader.GetInt64(firstColumn + 8),
        CurrentEffort: reader.GetString(firstColumn + 9),
        LastMessageKey: reader.GetString(firstColumn + 10),
        CountedInputTokens: reader.IsDBNull(firstColumn + 11) ? null : reader.GetInt64(firstColumn + 11),
        CountedOutputTokens: reader.IsDBNull(firstColumn + 12) ? null : reader.GetInt64(firstColumn + 12),
        CountedCacheCreationTokens: reader.IsDBNull(firstColumn + 13) ? null : reader.GetInt64(firstColumn + 13),
        CountedCacheReadTokens: reader.IsDBNull(firstColumn + 14) ? null : reader.GetInt64(firstColumn + 14));

    /// <summary>Takes over the row of a file that was moved: when <paramref name="provider"/> has a
    /// row whose file name equals <paramref name="newPath"/>'s and whose path no longer exists on
    /// disk, that row is re-keyed to <paramref name="newPath"/> (offset and running totals kept) and
    /// returned. A same-name file that still exists at its old path is a different file and is never
    /// taken over. Null when there is nothing to adopt.</summary>
    public StatsSourceFileState? TryAdoptMovedSourceFile(string newPath, string provider)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            var fileName = Path.GetFileName(newPath);
            var candidates = new List<string>();
            using (var list = connection.CreateCommand())
            {
                // Only paths ending in the file's name come back; the exact name match below stays.
                list.CommandText = @"SELECT path FROM source_file WHERE provider = $provider AND path <> $path COLLATE NOCASE
                    AND path LIKE $suffix ESCAPE '\'";
                list.Parameters.AddWithValue("$provider", provider);
                list.Parameters.AddWithValue("$path", newPath);
                list.Parameters.AddWithValue("$suffix", "%" + fileName.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_"));
                using var reader = list.ExecuteReader();
                while (reader.Read())
                    candidates.Add(reader.GetString(0));
            }

            var oldPath = candidates.FirstOrDefault(candidate =>
                string.Equals(Path.GetFileName(candidate), fileName, StringComparison.OrdinalIgnoreCase) && !File.Exists(candidate));
            if (oldPath is null)
                return null;

            // The row is read inside the transaction that re-keys it, so nothing can change it in between.
            using var transaction = connection.BeginTransaction();
            StatsSourceFileState? old = null;
            using (var lookup = connection.CreateCommand())
            {
                lookup.Transaction = transaction;
                lookup.CommandText = SourceFileLookupSql;
                lookup.Parameters.AddWithValue("$path", oldPath);
                using var row = lookup.ExecuteReader();
                if (row.Read())
                    old = ReadSourceFileState(row, row.GetString(0), firstColumn: 1);
            }

            if (old is null)
                return null;

            var moved = old with { Path = newPath };
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM source_file WHERE path = $path";
                delete.Parameters.AddWithValue("$path", oldPath);
                delete.ExecuteNonQuery();
            }

            // What the old path counted stays its own under the new path.
            using (var follow = connection.CreateCommand())
            {
                follow.Transaction = transaction;
                follow.CommandText = """
                    UPDATE OR IGNORE claude_file SET path = $new WHERE path = $old;
                    UPDATE OR REPLACE meta SET key = $skipPrefix || $new WHERE key = $skipPrefix || $old;
                    """;
                follow.Parameters.AddWithValue("$new", newPath);
                follow.Parameters.AddWithValue("$old", oldPath);
                follow.Parameters.AddWithValue("$skipPrefix", ClaudeOwnerSkipPrefix);
                follow.ExecuteNonQuery();
            }

            SetSourceFileWithinTransaction(connection, transaction, moved);
            transaction.Commit();
            return moved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Stores one file's marker; false when nothing was stored.</summary>
    public bool SetSourceFile(StatsSourceFileState state)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var transaction = connection.BeginTransaction();
            SetSourceFileWithinTransaction(connection, transaction, state);
            transaction.Commit();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    private static void SetSourceFileWithinTransaction(SqliteConnection connection, SqliteTransaction transaction, StatsSourceFileState state)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO source_file (path, provider, offset, size, write_time_utc, current_model,
                cumulative_input_tokens, cumulative_output_tokens, cumulative_cache_creation_tokens, cumulative_cache_read_tokens,
                current_effort, last_message_key, counted_input, counted_output, counted_cache_creation, counted_cache_read)
            VALUES ($path, $provider, $offset, $size, $writeTime, $model, $cumInput, $cumOutput, $cumCacheCreation, $cumCacheRead, $effort, $lastKey,
                $countedInput, $countedOutput, $countedCacheCreation, $countedCacheRead)
            ON CONFLICT (path) DO UPDATE SET
                provider = excluded.provider,
                offset = excluded.offset,
                size = excluded.size,
                write_time_utc = excluded.write_time_utc,
                current_model = excluded.current_model,
                cumulative_input_tokens = excluded.cumulative_input_tokens,
                cumulative_output_tokens = excluded.cumulative_output_tokens,
                cumulative_cache_creation_tokens = excluded.cumulative_cache_creation_tokens,
                cumulative_cache_read_tokens = excluded.cumulative_cache_read_tokens,
                current_effort = excluded.current_effort,
                last_message_key = excluded.last_message_key,
                counted_input = excluded.counted_input,
                counted_output = excluded.counted_output,
                counted_cache_creation = excluded.counted_cache_creation,
                counted_cache_read = excluded.counted_cache_read
            """;
        command.Parameters.AddWithValue("$path", state.Path);
        command.Parameters.AddWithValue("$provider", state.Provider);
        command.Parameters.AddWithValue("$offset", state.Offset);
        command.Parameters.AddWithValue("$size", state.Size);
        command.Parameters.AddWithValue("$writeTime", state.WriteTimeUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$model", state.CurrentModel);
        command.Parameters.AddWithValue("$cumInput", state.CumulativeInputTokens);
        command.Parameters.AddWithValue("$cumOutput", state.CumulativeOutputTokens);
        command.Parameters.AddWithValue("$cumCacheCreation", state.CumulativeCacheCreationTokens);
        command.Parameters.AddWithValue("$cumCacheRead", state.CumulativeCacheReadTokens);
        command.Parameters.AddWithValue("$effort", state.CurrentEffort);
        command.Parameters.AddWithValue("$lastKey", state.LastMessageKey);
        command.Parameters.AddWithValue("$countedInput", (object?)state.CountedInputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$countedOutput", (object?)state.CountedOutputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$countedCacheCreation", (object?)state.CountedCacheCreationTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("$countedCacheRead", (object?)state.CountedCacheReadTokens ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}
