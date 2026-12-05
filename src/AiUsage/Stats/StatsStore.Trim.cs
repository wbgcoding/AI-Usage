using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace AiUsage.Stats;

/// <summary>
/// Targeted deletion of stored token data ("trim"). Every deletion is kept as a rule in
/// <c>trim_rule</c>, so data of other PCs (shared folder copy, backup import) and old session files
/// read later do not bring it back; the rules are applied again inside the transaction of every such
/// import. Before each deletion a consistent copy of the index is written to
/// <c>stats-backups/before-trim-&lt;utc&gt;.db</c> (newest three kept) and only the newest deletion can
/// be undone from its copy. The source file markers (<c>source_file</c>, <c>claude_*</c>) are never
/// touched: they are what stops this PC's own files from being read again.
/// </summary>
public sealed partial class StatsStore
{
    private const string TrimRuleSchema = """
        CREATE TABLE IF NOT EXISTS trim_rule (
            id INTEGER PRIMARY KEY,
            created_utc TEXT NOT NULL,
            provider TEXT,
            day_from TEXT,
            day_to TEXT,
            project TEXT,
            model TEXT,
            machine TEXT,
            future INTEGER NOT NULL DEFAULT 0,
            deleted_tokens INTEGER NOT NULL DEFAULT 0,
            backup_file TEXT NOT NULL DEFAULT '',
            undoable INTEGER NOT NULL DEFAULT 1
        );
        """;

    private const string TrimBackupPrefix = "before-trim-";
    private const int KeptTrimCopies = 3;
    private const string TrimBackupAlias = "trim_backup";
    private static readonly Regex TrimBackupName = new(@"^before-trim-\d{8}T\d{6}Z\.db$", RegexOptions.CultureInvariant);

    // How a rule is read: Delete = the data that exists now (up to and including the deletion day);
    // Import = rows of other PCs an import just wrote (also the future part of the rule); Own = rows this
    // PC just indexed (old days stay out, today and later only with the future flag).
    private enum TrimMode { Delete, Import, Own }

    // The SQL below is composed from constant fragments only; every value (rule fields, days, ids)
    // travels as a bound parameter.
    private static string DayRange(string day) => $"($from IS NULL OR {day} >= $from) AND ($to IS NULL OR {day} <= $to)";

    private static string DayCondition(string day, TrimMode mode) => mode switch
    {
        TrimMode.Delete => $"{day} <= $delDay AND {DayRange(day)}",
        TrimMode.Import => $"(({day} <= $delDay AND {DayRange(day)}) OR ($future = 1 AND {day} > $delDay))",
        _ => $"(({day} < $delDay AND {DayRange(day)}) OR ($future = 1 AND {day} >= $delDay))",
    };

    private static string MachineScope(string prefix, TrimMode mode) => mode switch
    {
        TrimMode.Import => $" AND {prefix}machine <> ''",
        TrimMode.Own => $" AND {prefix}machine = ''",
        _ => "",
    };

    private static string UsageMatch(string prefix, TrimMode mode) =>
        $"($provider IS NULL OR {prefix}provider = $provider) AND ($project IS NULL OR {prefix}project = $project) "
        + $"AND ($machine IS NULL OR {prefix}machine = $machine) AND ($model IS NULL OR {prefix}model = $model) "
        + $"AND {DayCondition(prefix + "day", mode)}{MachineScope(prefix, mode)}";

    // A session belongs to the local day it started on, the day the statistics window judges it by.
    private static string SessionDay(string prefix) => $"date({prefix}first_utc, 'localtime')";

    private static string SessionNoModel(string prefix, TrimMode mode) =>
        $"($provider IS NULL OR {prefix}provider = $provider) AND ($project IS NULL OR {prefix}project = $project) "
        + $"AND ($machine IS NULL OR {prefix}machine = $machine) AND {DayCondition(SessionDay(prefix), mode)}{MachineScope(prefix, mode)}";

    // A session is removed whole when its main model is the rule's model (or the rule names no model).
    private static string SessionHit(string prefix, TrimMode mode) =>
        $"{SessionNoModel(prefix, mode)} AND ($model IS NULL OR {prefix}main_model = $model)";

    private static string SessionKeyJoin(string outer) =>
        $"s.provider = {outer}provider AND s.machine = {outer}machine AND s.session_id = {outer}session_id";

    private static string SessionIdFilter(string prefix, bool single) =>
        single ? $" AND {prefix}session_id = $sid AND {prefix}provider = $sprov" : "";

    private static string UsageDeleteSql(TrimMode mode) =>
        $"DELETE FROM usage WHERE {UsageMatch("", mode)};";

    private static string SessionDeleteSql(TrimMode mode, bool single) => $"""
        DELETE FROM session_model WHERE $model IS NOT NULL AND model = $model AND EXISTS (
            SELECT 1 FROM session s WHERE {SessionKeyJoin("session_model.")} AND {SessionNoModel("s.", mode)}{SessionIdFilter("s.", single)});
        DELETE FROM session_model WHERE EXISTS (
            SELECT 1 FROM session s WHERE {SessionKeyJoin("session_model.")} AND {SessionHit("s.", mode)}{SessionIdFilter("s.", single)});
        DELETE FROM session WHERE {SessionHit("", mode)}{SessionIdFilter("", single)};
        """;

    private static readonly string UsageDeleteDelete = UsageDeleteSql(TrimMode.Delete);
    private static readonly string UsageDeleteImport = UsageDeleteSql(TrimMode.Import);
    private static readonly string SessionDeleteDelete = SessionDeleteSql(TrimMode.Delete, false);
    private static readonly string SessionDeleteImport = SessionDeleteSql(TrimMode.Import, false);
    private static readonly string SessionDeleteOwnOne = SessionDeleteSql(TrimMode.Own, true);

    private static readonly string UsageColumnList = string.Join(", ", UsageColumns);
    private static readonly string SessionColumnList = string.Join(", ", SessionColumns);
    private static readonly string SessionModelColumnList = string.Join(", ", SessionModelColumns);

    // Puts back what a deletion took, from the attached copy: rows that are missing now are inserted, a
    // row that exists again (new data of the same key arrived since) gets the deleted tokens added. A
    // restored session's main model is worked out again from its merged models.
    private static readonly string UndoSql = $"""
        INSERT INTO main.usage ({UsageColumnList})
            SELECT {UsageColumnList} FROM {TrimBackupAlias}.usage WHERE {UsageMatch("", TrimMode.Delete)}
            ON CONFLICT (provider, day, hour, model, project, effort, machine, subagent) DO UPDATE SET
                input_tokens = input_tokens + excluded.input_tokens,
                output_tokens = output_tokens + excluded.output_tokens,
                cache_creation_tokens = cache_creation_tokens + excluded.cache_creation_tokens,
                cache_read_tokens = cache_read_tokens + excluded.cache_read_tokens;
        INSERT INTO main.session ({SessionColumnList})
            SELECT {SessionColumnList} FROM {TrimBackupAlias}.session WHERE {SessionHit("", TrimMode.Delete)}
            ON CONFLICT (provider, machine, session_id) DO UPDATE SET
                first_utc = MIN(first_utc, excluded.first_utc),
                last_utc = MAX(last_utc, excluded.last_utc),
                input = input + excluded.input,
                output = output + excluded.output,
                cache_creation = cache_creation + excluded.cache_creation,
                cache_read = cache_read + excluded.cache_read,
                subagent_tokens = subagent_tokens + excluded.subagent_tokens;
        INSERT INTO main.session_model ({SessionModelColumnList})
            SELECT {SessionModelColumnList} FROM {TrimBackupAlias}.session_model WHERE EXISTS (
                SELECT 1 FROM {TrimBackupAlias}.session s WHERE {SessionKeyJoin($"{TrimBackupAlias}.session_model.")} AND {SessionHit("s.", TrimMode.Delete)})
            ON CONFLICT (provider, machine, session_id, model) DO UPDATE SET tokens = tokens + excluded.tokens;
        INSERT INTO main.session_model ({SessionModelColumnList})
            SELECT {SessionModelColumnList} FROM {TrimBackupAlias}.session_model WHERE $model IS NOT NULL AND model = $model AND EXISTS (
                SELECT 1 FROM {TrimBackupAlias}.session s WHERE {SessionKeyJoin($"{TrimBackupAlias}.session_model.")}
                    AND {SessionNoModel("s.", TrimMode.Delete)} AND NOT ({SessionHit("s.", TrimMode.Delete)}))
            ON CONFLICT (provider, machine, session_id, model) DO UPDATE SET tokens = tokens + excluded.tokens;
        UPDATE main.session AS t SET main_model = COALESCE((
                SELECT model FROM main.session_model m
                WHERE m.provider = t.provider AND m.machine = t.machine AND m.session_id = t.session_id
                ORDER BY tokens DESC, model LIMIT 1), t.main_model)
            WHERE EXISTS (
                SELECT 1 FROM {TrimBackupAlias}.session s
                WHERE s.provider = t.provider AND s.machine = t.machine AND s.session_id = t.session_id
                    AND {SessionNoModel("s.", TrimMode.Delete)});
        """;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // Empty provider, project and model mean any (null); the machine keeps its empty string (this PC).
    private static TrimRule NormalizeRule(TrimRule rule) =>
        rule with { Provider = Clean(rule.Provider), Project = Clean(rule.Project), Model = Clean(rule.Model) };

    private static string IsoDay(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly LocalDayOf(DateTimeOffset moment) => DateOnly.FromDateTime(moment.ToLocalTime().DateTime);

    private static object Db(string? value) => value is null ? DBNull.Value : value;

    private static void BindRule(SqliteCommand command, TrimRule rule, DateOnly deletionDay)
    {
        command.Parameters.AddWithValue("$provider", Db(rule.Provider));
        command.Parameters.AddWithValue("$from", Db(rule.From is { } from ? IsoDay(from) : null));
        command.Parameters.AddWithValue("$to", Db(rule.To is { } to ? IsoDay(to) : null));
        command.Parameters.AddWithValue("$project", Db(rule.Project));
        command.Parameters.AddWithValue("$model", Db(rule.Model));
        command.Parameters.AddWithValue("$machine", Db(rule.Machine));
        command.Parameters.AddWithValue("$future", rule.Future ? 1 : 0);
        command.Parameters.AddWithValue("$delDay", IsoDay(deletionDay));
    }

    private static int RunRule(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, TrimRule rule, DateOnly deletionDay,
        string? sessionId = null, string? sessionProvider = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        BindRule(command, rule, deletionDay);
        if (sessionId is not null)
        {
            command.Parameters.AddWithValue("$sid", sessionId);
            command.Parameters.AddWithValue("$sprov", sessionProvider ?? "");
        }

        return command.ExecuteNonQuery();
    }

    private static TrimPreview CountWithin(SqliteConnection connection, SqliteTransaction? transaction, TrimRule rule, DateOnly deletionDay)
    {
        long tokens, rows;
        int days, sessions;
        using (var usage = connection.CreateCommand())
        {
            usage.Transaction = transaction;
            usage.CommandText =
                "SELECT COALESCE(SUM(input_tokens + output_tokens + cache_creation_tokens + cache_read_tokens), 0), COUNT(*), COUNT(DISTINCT day) "
                + $"FROM usage WHERE {UsageMatch("", TrimMode.Delete)}";
            BindRule(usage, rule, deletionDay);
            using var reader = usage.ExecuteReader();
            reader.Read();
            tokens = reader.GetInt64(0);
            rows = reader.GetInt64(1);
            days = (int)reader.GetInt64(2);
        }

        using (var session = connection.CreateCommand())
        {
            session.Transaction = transaction;
            session.CommandText = $"SELECT COUNT(*) FROM session WHERE {SessionHit("", TrimMode.Delete)}";
            BindRule(session, rule, deletionDay);
            sessions = Convert.ToInt32(session.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new TrimPreview(tokens, rows, days, sessions);
    }

    private static readonly string[] TrimmedTables = ["usage", "session", "session_model"];

    // The session model rows a deletion takes along: every model row of a removed session, plus the
    // rule's own model in sessions that stay.
    private static string SessionModelCountSql() => $"""
        SELECT COUNT(*) FROM session_model WHERE EXISTS (
            SELECT 1 FROM session s WHERE {SessionKeyJoin("session_model.")} AND {SessionHit("s.", TrimMode.Delete)})
        OR ($model IS NOT NULL AND model = $model AND EXISTS (
            SELECT 1 FROM session s WHERE {SessionKeyJoin("session_model.")} AND {SessionNoModel("s.", TrimMode.Delete)}))
        """;

    private static readonly string SessionModelCount = SessionModelCountSql();

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() is { } value and not DBNull ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>The bytes one row of each trimmed table takes on disk, its indexes included. Read from
    /// SQLite's page statistics; without them the used part of the file is shared out evenly over all rows.</summary>
    private static Dictionary<string, double> BytesPerRow(SqliteConnection connection)
    {
        var rows = TrimmedTables.ToDictionary(table => table, table => ScalarLong(connection, $"SELECT COUNT(*) FROM {table}"));
        var perRow = new Dictionary<string, double>();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT m.tbl_name, SUM(d.pgsize) FROM dbstat d JOIN sqlite_master m ON m.name = d.name
                WHERE m.tbl_name IN ('usage', 'session', 'session_model') GROUP BY m.tbl_name
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var table = reader.GetString(0);
                if (rows.GetValueOrDefault(table) is > 0 and var count)
                    perRow[table] = reader.GetInt64(1) / (double)count;
            }

            return perRow;
        }
        catch (SqliteException)
        {
            var used = (ScalarLong(connection, "PRAGMA page_count") - ScalarLong(connection, "PRAGMA freelist_count"))
                       * ScalarLong(connection, "PRAGMA page_size");
            var all = rows.Values.Sum();
            foreach (var table in TrimmedTables)
                perRow[table] = all > 0 ? used / (double)all : 0;
            return perRow;
        }
    }

    // The space a deletion gives back once the file is compacted: the rows it removes times what one row
    // of their table takes.
    private static long EstimateFreedBytes(SqliteConnection connection, TrimRule rule, DateOnly deletionDay, TrimPreview preview)
    {
        if (preview.IsEmpty)
            return 0;

        long modelRows;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = SessionModelCount;
            BindRule(command, rule, deletionDay);
            modelRows = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        var perRow = BytesPerRow(connection);
        var bytes = preview.UsageRows * perRow.GetValueOrDefault("usage")
                    + preview.Sessions * perRow.GetValueOrDefault("session")
                    + modelRows * perRow.GetValueOrDefault("session_model");
        return (long)bytes;
    }

    /// <summary>What <paramref name="rule"/> would remove right now, with the space it frees; all zero
    /// when the index cannot be read.</summary>
    public TrimPreview Count(TrimRule rule)
    {
        rule = NormalizeRule(rule);
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return default;

            var day = LocalDayOf(DateTimeOffset.UtcNow);
            var preview = CountWithin(connection, null, rule, day);
            return preview with { Bytes = EstimateFreedBytes(connection, rule, day, preview) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return default;
        }
    }

    /// <summary>Writes the safety copy for a deletion made at <paramref name="now"/> and prunes the
    /// older ones; returns its file name, or null when the copy could not be made or failed its check.</summary>
    private string? WriteTrimBackup(DateTimeOffset now)
    {
        try
        {
            var folder = Path.Combine(DataDirectory, WeeklyCopyFolder);
            Directory.CreateDirectory(folder);
            foreach (var leftover in Directory.EnumerateFiles(folder, TrimBackupPrefix + "*.db.tmp*").ToList())
                TryRemoveOldCopy(leftover);

            // Names sort by time: a new copy is always newer than every copy there, however fast deletions follow.
            var stamp = now.UtcDateTime;
            if (TrimBackupFiles(folder).FirstOrDefault() is { } newest
                && DateTime.TryParseExact(Path.GetFileNameWithoutExtension(newest)[TrimBackupPrefix.Length..], "yyyyMMdd'T'HHmmss'Z'",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var newestStamp)
                && newestStamp >= stamp)
                stamp = newestStamp.AddSeconds(1);
            string name, finalPath;
            do
            {
                name = TrimBackupPrefix + stamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + ".db";
                finalPath = Path.Combine(folder, name);
                stamp = stamp.AddSeconds(1);
            }
            while (File.Exists(finalPath));

            var temporaryPath = finalPath + ".tmp";
            try
            {
                SnapshotIndex(DatabasePath, temporaryPath, WeeklyCopyPagesPerStep, () => Thread.Sleep(5));
                if (TryReadSchemaVersion(temporaryPath, thorough: true) is null)
                {
                    DeleteRestoreLeftovers(temporaryPath);
                    _logError?.Invoke("Statistics: the copy of the index before a deletion failed its check and was not kept.");
                    return null;
                }

                File.Move(temporaryPath, finalPath, overwrite: false);
            }
            catch
            {
                DeleteRestoreLeftovers(temporaryPath);
                throw;
            }

            foreach (var older in TrimBackupFiles(folder).Skip(KeptTrimCopies))
                TryRemoveOldCopy(older);
            return name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            _logError?.Invoke($"Statistics: the copy of the index before a deletion could not be written ({ex.GetType().Name}).");
            return null;
        }
    }

    // The deletion copies, newest first (the stamp in the name sorts by time); only names this feature wrote.
    private static List<string> TrimBackupFiles(string folder) =>
        !Directory.Exists(folder)
            ? []
            : Directory.EnumerateFiles(folder, TrimBackupPrefix + "*.db")
                .Where(path => TrimBackupName.IsMatch(Path.GetFileName(path)))
                .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
                .ToList();

    /// <summary>Deletes what <paramref name="rule"/> matches (usage rows, sessions and their models) after
    /// writing a safety copy, and stores the rule. All or nothing: without the copy nothing is deleted.</summary>
    public TrimResult Delete(TrimRule rule)
    {
        rule = NormalizeRule(rule);
        var failed = new TrimResult(false, default, null, null);
        if (rule.From is { } from && rule.To is { } to && from > to)
            return failed;

        try
        {
            using var connection = Open();
            if (!IsUsable)
                return failed;

            for (var attempt = 1; ; attempt++)
            {
                var now = DateTimeOffset.UtcNow;
                var today = LocalDayOf(now);
                var copied = CountWithin(connection, null, rule, today);
                var backup = "";
                if (!copied.IsEmpty)
                {
                    backup = WriteTrimBackup(now);
                    if (backup is null)
                        return failed;
                }
                else if (!rule.Future)
                {
                    return new TrimResult(true, copied, null, null);
                }

                Execute(connection, "BEGIN IMMEDIATE");
                // Counted again under the write lock. A read that wrote matching rows between the copy and
                // the lock would delete rows the copy does not hold, so undo could not bring them back:
                // the copy is taken again instead.
                var preview = CountWithin(connection, null, rule, today);
                if (preview != copied)
                {
                    TryExecute(connection, "ROLLBACK");
                    if (backup.Length > 0)
                        TryRemoveOldCopy(Path.Combine(DataDirectory, WeeklyCopyFolder, backup));
                    if (attempt >= 3)
                        return failed;
                    continue;
                }

                return DeleteUnderLock(connection, rule, today, now, preview, backup);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return failed;
        }
    }

    // Runs inside the BEGIN IMMEDIATE that Delete opened; commits or rolls back.
    private TrimResult DeleteUnderLock(SqliteConnection connection, TrimRule rule, DateOnly today, DateTimeOffset now, TrimPreview preview, string backup)
    {
        try
        {
            RunRule(connection, null, UsageDeleteDelete, rule, today);
            RunRule(connection, null, SessionDeleteDelete, rule, today);
            Execute(connection, "UPDATE trim_rule SET undoable = 0");

            long id;
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = """
                    INSERT INTO trim_rule (created_utc, provider, day_from, day_to, project, model, machine, future, deleted_tokens, backup_file, undoable)
                    VALUES ($created, $provider, $from, $to, $project, $model, $machine, $future, $tokens, $backup, 1);
                    SELECT last_insert_rowid();
                    """;
                BindRule(insert, rule, today);
                insert.Parameters.AddWithValue("$created", FormatUtc(now));
                insert.Parameters.AddWithValue("$tokens", preview.Tokens);
                insert.Parameters.AddWithValue("$backup", backup);
                id = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            Execute(connection, "COMMIT");
            if (!preview.IsEmpty)
                CompactAfterTrim(connection);
            return new TrimResult(true, preview, id, backup.Length == 0 ? null : backup);
        }
        catch
        {
            TryExecute(connection, "ROLLBACK");
            throw;
        }
    }

    // A deletion only marks pages as free; rebuilding the file hands them back to the disk, which is what
    // the dialog promised. Best effort: a busy index (a read in progress) stays as it is until the next one.
    private void CompactAfterTrim(SqliteConnection connection)
    {
        try
        {
            Execute(connection, "VACUUM");
            Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE)");
        }
        catch (SqliteException ex)
        {
            _logError?.Invoke($"Statistics: the index could not be compacted after a deletion (SQLite {ex.SqliteErrorCode}).");
        }
    }

    private sealed record RuleRow(long Id, DateTimeOffset Created, TrimRule Rule, long DeletedTokens, string BackupFile, bool Undoable)
    {
        public DateOnly DeletionDay => LocalDayOf(Created);
    }

    private static List<RuleRow> ReadRules(SqliteConnection connection, SqliteTransaction? transaction, string orderBy = "id DESC")
    {
        var rules = new List<RuleRow>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT id, created_utc, provider, day_from, day_to, project, model, machine, future, deleted_tokens, backup_file, undoable "
            + $"FROM trim_rule ORDER BY {orderBy}";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var created))
                continue;

            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            DateOnly? Day(int i) =>
                Text(i) is { } text && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

            var rule = new TrimRule(Text(2), Day(3), Day(4), Text(5), Text(6), Text(7), reader.GetInt64(8) != 0);
            rules.Add(new RuleRow(reader.GetInt64(0), created, rule, reader.GetInt64(9), reader.GetString(10), reader.GetInt64(11) != 0));
        }

        return rules;
    }

    /// <summary>The stored rules, newest first.</summary>
    public IReadOnlyList<StoredTrimRule> ListTrimRules()
    {
        try
        {
            using var connection = Open();
            return !IsUsable
                ? []
                : ReadRules(connection, null).Select(r => new StoredTrimRule(r.Id, r.Created, r.Rule, r.DeletedTokens, r.BackupFile, r.Undoable)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return [];
        }
    }

    /// <summary>Removes the rule only: data it deleted does not come back, later imports and indexing
    /// are no longer filtered by it. False when there is no such rule or the index could not be changed.</summary>
    public bool RemoveTrimRule(long id)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM trim_rule WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery() > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    // The copy of a rule, when its name is one this feature wrote and the file is there.
    private string? TrimBackupPathFor(RuleRow row)
    {
        if (!TrimBackupName.IsMatch(row.BackupFile))
            return null;
        var path = Path.Combine(DataDirectory, WeeklyCopyFolder, row.BackupFile);
        return File.Exists(path) ? path : null;
    }

    private bool CanUndo(RuleRow? newest) =>
        newest is { Undoable: true } row && (row.BackupFile.Length == 0 || TrimBackupPathFor(row) is not null);

    /// <summary>True when the newest deletion can still be undone: it is the newest rule, nothing newer
    /// replaced it, and its safety copy is still there.</summary>
    public bool CanUndoLastTrim
    {
        get
        {
            try
            {
                using var connection = Open();
                return IsUsable && CanUndo(ReadRules(connection, null).FirstOrDefault());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                return false;
            }
        }
    }

    /// <summary>Brings back the rows the newest deletion removed (rows missing now are inserted, rows that
    /// exist are left as they are, with the deleted part added where new data of the same key arrived)
    /// and removes its rule. Older deletions cannot be undone afterwards. False when nothing was changed.</summary>
    public bool UndoLastTrim()
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return false;

            var newest = ReadRules(connection, null).FirstOrDefault();
            if (!CanUndo(newest))
                return false;

            var attached = false;
            if (newest!.BackupFile.Length > 0)
            {
                Execute(connection, "PRAGMA trusted_schema = OFF");
                using var attach = connection.CreateCommand();
                attach.CommandText = $"ATTACH DATABASE $path AS {TrimBackupAlias}";
                attach.Parameters.AddWithValue("$path", TrimBackupPathFor(newest)!);
                attach.ExecuteNonQuery();
                attached = true;
            }

            try
            {
                Execute(connection, "BEGIN IMMEDIATE");
                try
                {
                    if (attached)
                        RunRule(connection, null, UndoSql, newest.Rule, newest.DeletionDay);

                    using var remove = connection.CreateCommand();
                    remove.CommandText = "DELETE FROM trim_rule WHERE id = $id";
                    remove.Parameters.AddWithValue("$id", newest.Id);
                    remove.ExecuteNonQuery();
                    Execute(connection, "COMMIT");
                    return true;
                }
                catch
                {
                    TryExecute(connection, "ROLLBACK");
                    throw;
                }
            }
            finally
            {
                if (attached)
                    TryExecute(connection, $"DETACH DATABASE {TrimBackupAlias}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return false;
        }
    }

    // After an import wrote rows of other PCs: remove again whatever a stored rule covers, in the
    // import's own transaction, so a committed import never shows a deleted row.
    private static void ReapplyTrimRulesWithinImport(SqliteConnection connection)
    {
        foreach (var row in ReadRules(connection, null, "id"))
        {
            RunRule(connection, null, UsageDeleteImport, row.Rule, row.DeletionDay);
            RunRule(connection, null, SessionDeleteImport, row.Rule, row.DeletionDay);
        }
    }

    /// <summary>The rules that can apply to rows this PC indexes (machine any or empty), oldest first.</summary>
    private static List<RuleRow> LoadOwnTrimRules(SqliteConnection connection, SqliteTransaction transaction) =>
        ReadRules(connection, transaction, "id").Where(r => r.Rule.Machine is null or "").ToList();

    private static bool MatchesOwnRow(RuleRow row, string provider, string project, string? model, DateOnly day)
    {
        var rule = row.Rule;
        if ((rule.Provider is not null && rule.Provider != provider)
            || (rule.Project is not null && rule.Project != project)
            || (model is not null && rule.Model is not null && rule.Model != model))
            return false;

        var inRange = (rule.From is null || day >= rule.From) && (rule.To is null || day <= rule.To);
        return (day < row.DeletionDay && inRange) || (rule.Future && day >= row.DeletionDay);
    }

    // Drops the freshly indexed usage records a rule covers before they are written.
    private static IReadOnlyList<StatsRecord> WithoutTrimmedRecords(IReadOnlyList<StatsRecord> records, List<RuleRow> rules) =>
        rules.Count == 0 || records.Count == 0
            ? records
            : records.Where(record => record.Machine.Length != 0
                || !rules.Any(rule => MatchesOwnRow(rule, record.Provider, record.Project, record.Model, record.Day))).ToList();

    // After this walk's session deltas were stored: removes the sessions (and model rows) a rule covers.
    private static void TrimOwnSessions(
        SqliteConnection connection, SqliteTransaction transaction, List<RuleRow> rules, IReadOnlyList<StatsSessionDelta>? sessions)
    {
        if (rules.Count == 0 || sessions is not { Count: > 0 })
            return;

        foreach (var delta in sessions)
        {
            if (delta.Machine.Length != 0)
                continue;
            foreach (var rule in rules)
                RunRule(connection, transaction, SessionDeleteOwnOne, rule.Rule, rule.DeletionDay, delta.SessionId, delta.Provider);
        }
    }

    /// <summary>The distinct providers, projects, models and machines present, and the first and last
    /// day with usage, for the pickers of a deletion dialog.</summary>
    public TrimChoices ListTrimChoices()
    {
        var empty = new TrimChoices([], [], [], [], null, null);
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return empty;

            List<string> Column(string sql)
            {
                var found = new List<string>();
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                    found.Add(reader.GetString(0));
                return found;
            }

            var providers = Column("SELECT DISTINCT provider FROM usage ORDER BY 1 LIMIT 200");
            var projects = Column("SELECT DISTINCT project FROM usage WHERE project <> '' ORDER BY 1 LIMIT 5000");
            var models = Column("SELECT DISTINCT model FROM usage WHERE model <> '' ORDER BY 1 LIMIT 1000");
            var machines = Column("""
                SELECT machine FROM usage UNION SELECT machine FROM session UNION SELECT machine FROM session_model
                ORDER BY 1 LIMIT 200
                """);

            DateOnly? first = null, last = null;
            using (var range = connection.CreateCommand())
            {
                range.CommandText = "SELECT MIN(day), MAX(day) FROM usage";
                using var reader = range.ExecuteReader();
                if (reader.Read() && !reader.IsDBNull(0)
                    && DateOnly.TryParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var min)
                    && DateOnly.TryParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var max))
                {
                    first = min;
                    last = max;
                }
            }

            return new TrimChoices(providers, projects, models, machines, first, last);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return empty;
        }
    }
}
