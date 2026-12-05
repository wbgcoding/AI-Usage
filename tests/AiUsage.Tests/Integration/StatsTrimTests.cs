using AiUsage.Stats;
using Microsoft.Data.Sqlite;

namespace AiUsage.Tests;

/// <summary>Deleting stored token data by rule: the filters, the stored rules that keep other PCs' copies
/// and old session files from bringing it back, the safety copies and the undo of the newest deletion.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Integration")]
public sealed class StatsTrimTests : IDisposable
{
    private const string Own = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Foreign = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

    private static readonly DateOnly D1 = new(2026, 5, 1);
    private static readonly DateOnly D2 = new(2026, 5, 2);
    private static readonly DateOnly D3 = new(2026, 5, 3);
    private static readonly DateOnly D10 = new(2026, 5, 10);
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    private readonly List<DisposableTestDirectory> _directories = [];

    private string Temp()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-trim");
        _directories.Add(directory);
        return directory.Path;
    }

    public void Dispose()
    {
        foreach (var directory in _directories)
            IndexPools.ReleaseUnder(directory.Path);
        foreach (var directory in _directories)
            directory.Dispose();
    }

    private static StatsRecord Row(string provider, DateOnly day, string model, string project, long tokens, string machine = "") =>
        new(provider, day, model, project, tokens, 0, 0, 0, Hour: 1, Machine: machine);

    private static StatsSessionDelta Session(string provider, string id, string project, DateOnly day, string model, long tokens, string machine = "") =>
        new(provider, id, project, new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            new DateTimeOffset(day.ToDateTime(new TimeOnly(13, 0)), TimeSpan.Zero), tokens, 0, 0, 0, 0,
            new Dictionary<string, long> { [model] = tokens }, machine);

    /// <summary>Own rows: claude/A/projA D1 1000, claude/B/projB D2 200, codex/C/projA D3 30, codex/C/projB D10 4; one session each for the first three.</summary>
    private StatsStore Index(out string directory)
    {
        directory = Temp();
        var store = new StatsStore(directory);
        store.AddDelta(
        [
            Row("claude", D1, "modelA", "projA", 1000),
            Row("claude", D2, "modelB", "projB", 200),
            Row("codex", D3, "modelC", "projA", 30),
            Row("codex", D10, "modelC", "projB", 4),
        ]);
        store.ReplaceSessionsAndMarkBackfilled(
        [
            Session("claude", "s1", "projA", D1, "modelA", 1000),
            Session("claude", "s2", "projB", D2, "modelB", 200),
            Session("codex", "s3", "projA", D3, "modelC", 30),
        ]);
        return store;
    }

    private string ForeignIndexFile()
    {
        var directory = Temp();
        var store = new StatsStore(directory);
        store.AddDelta([Row("claude", D1, "modelA", "projA", 100), Row("codex", D2, "modelC", "projB", 50)]);
        store.ReplaceSessionsAndMarkBackfilled([Session("claude", "f1", "projA", D1, "modelA", 100), Session("codex", "f2", "projB", D2, "modelC", 50)]);
        IndexPools.Release(directory);
        return Path.Combine(directory, "stats.db");
    }

    private static long Total(StatsStore store) => store.LoadAll().Sum(r => r.TotalTokens);

    private static long Total(StatsStore store, string machine) => store.LoadAll().Where(r => r.Machine == machine).Sum(r => r.TotalTokens);

    private static List<string> Sessions(StatsStore store) => [.. store.LoadSessions().Select(s => s.SessionId).OrderBy(s => s)];

    private static string Snapshot(StatsStore store) =>
        string.Join("|", store.LoadAll().OrderBy(r => r.Machine).ThenBy(r => r.Provider).ThenBy(r => r.Day).ThenBy(r => r.Model)
            .Select(r => $"{r.Machine}/{r.Provider}/{r.Day:yyyy-MM-dd}/{r.Model}/{r.Project}={r.TotalTokens}"))
        + "#" + string.Join("|", store.LoadSessions().OrderBy(s => s.Machine).ThenBy(s => s.SessionId).Select(s => $"{s.Machine}/{s.SessionId}={s.TotalTokens}"));

    private static long Scalar(string dataDirectory, string sql)
    {
        var path = Path.Combine(dataDirectory, "stats.db");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string[] TrimCopies(string directory) =>
        Directory.Exists(Path.Combine(directory, "stats-backups"))
            ? Directory.GetFiles(Path.Combine(directory, "stats-backups"), "before-trim-*.db")
            : [];

    [Fact]
    public void Delete_by_provider_alone()
    {
        var store = Index(out _);
        var result = store.Delete(new TrimRule(Provider: "codex"));

        Assert.True(result.Succeeded);
        Assert.Equal(1200, Total(store));
        Assert.Equal(["s1", "s2"], Sessions(store));
    }

    [Fact]
    public void Delete_by_project_alone()
    {
        var store = Index(out _);
        store.Delete(new TrimRule(Project: "projA"));

        Assert.Equal(204, Total(store));
        Assert.Equal(["s2"], Sessions(store));
    }

    [Fact]
    public void Delete_by_model_alone_removes_the_model_rows_and_the_sessions_it_carried()
    {
        var store = Index(out var directory);
        store.Delete(new TrimRule(Model: "modelC"));

        Assert.Equal(1200, Total(store));
        Assert.Equal(["s1", "s2"], Sessions(store));
        Assert.Equal(0, Scalar(directory, "SELECT COUNT(*) FROM session_model WHERE model = 'modelC'"));
        Assert.Equal(2, Scalar(directory, "SELECT COUNT(*) FROM session_model"));
    }

    [Fact]
    public void Delete_by_machine_alone_separates_this_PC_from_an_imported_one()
    {
        var store = Index(out _);
        Assert.NotNull(store.ImportMachine(ForeignIndexFile(), Foreign, Own));

        store.Delete(new TrimRule(Machine: Foreign));
        Assert.Equal(0, Total(store, Foreign));
        Assert.Equal(1234, Total(store, ""));
        Assert.DoesNotContain("f1", Sessions(store));

        store.Delete(new TrimRule(Machine: ""));
        Assert.Equal(0, Total(store));
        Assert.Empty(Sessions(store));
    }

    [Fact]
    public void Delete_by_day_range_is_inclusive_and_either_end_may_be_open()
    {
        var store = Index(out _);
        store.Delete(new TrimRule(From: D2, To: D3));
        Assert.Equal(1004, Total(store));
        Assert.Equal(["s1"], Sessions(store));

        store = Index(out _);
        store.Delete(new TrimRule(From: D3));
        Assert.Equal(1200, Total(store));

        store = Index(out _);
        store.Delete(new TrimRule(To: D1));
        Assert.Equal(234, Total(store));
        Assert.Equal(["s2", "s3"], Sessions(store));
    }

    [Fact]
    public void Combined_fields_all_have_to_match()
    {
        var store = Index(out _);
        store.Delete(new TrimRule(Provider: "codex", Project: "projA", From: D1, To: D3));

        Assert.Equal(1204, Total(store));
        Assert.Equal(["s1", "s2"], Sessions(store));

        var none = store.Delete(new TrimRule(Provider: "claude", Model: "modelC"));
        Assert.True(none.Succeeded);
        Assert.Null(none.RuleId);
        Assert.Equal(1204, Total(store));
    }

    [Fact]
    public void An_empty_rule_matches_everything_and_blank_text_fields_count_as_empty()
    {
        var store = Index(out _);
        store.Delete(new TrimRule(Provider: " ", Project: "", Model: null));

        Assert.Equal(0, Total(store));
        Assert.Empty(Sessions(store));
    }

    [Fact]
    public void An_inverted_range_changes_nothing()
    {
        var store = Index(out _);
        var result = store.Delete(new TrimRule(From: D3, To: D1));

        Assert.False(result.Succeeded);
        Assert.Equal(1234, Total(store));
        Assert.Empty(store.ListTrimRules());
    }

    [Fact]
    public void The_preview_equals_what_the_deletion_removes()
    {
        var store = Index(out _);
        var rule = new TrimRule(Provider: "claude", To: D2);

        var preview = store.Count(rule);
        var before = Total(store);
        var result = store.Delete(rule);

        Assert.Equal(new TrimPreview(1200, 2, 2, 2), preview with { Bytes = 0 });
        Assert.True(preview.Bytes > 0);
        Assert.Equal(preview with { Bytes = 0 }, result.Removed);
        Assert.Equal(before - preview.Tokens, Total(store));
        Assert.Equal(preview.Tokens, Assert.Single(store.ListTrimRules()).DeletedTokens);
        Assert.Equal(default, store.Count(rule));
    }

    [Fact]
    public void The_estimated_space_matches_what_the_file_gives_back_after_the_deletion()
    {
        var directory = Temp();
        var store = new StatsStore(directory);
        var start = new DateOnly(2025, 1, 1);
        var rows = new List<StatsRecord>();
        var sessions = new List<StatsSessionDelta>();
        for (var i = 0; i < 3000; i++)
        {
            var day = start.AddDays(i % 300);
            var provider = i % 2 == 0 ? "claude" : "codex";
            rows.Add(new StatsRecord(provider, day, $"model-{i % 7}", $"C:\\work\\project-{i % 40}", 1000 + i, 10, 0, 0, Hour: i % 24));
            if (i % 3 == 0)
                sessions.Add(Session(provider, $"session-{i}", $"C:\\work\\project-{i % 40}", day, $"model-{i % 7}", 1000 + i));
        }

        store.AddDelta(rows);
        store.ReplaceSessionsAndMarkBackfilled(sessions);
        var file = Path.Combine(directory, "stats.db");
        StatsStore.CheckpointIndex(file);
        var before = new FileInfo(file).Length;

        var rule = new TrimRule(Provider: "claude");
        var estimate = store.Count(rule).Bytes;
        Assert.True(store.Delete(rule).Succeeded);
        IndexPools.Release(directory);
        var freed = before - new FileInfo(file).Length;

        Assert.True(freed > 0, $"the file did not shrink ({before} bytes before)");
        Assert.InRange(estimate, freed / 2, freed * 2);
    }

    [Fact]
    public void A_reimported_copy_of_another_PC_keeps_the_deleted_rows_out()
    {
        var store = Index(out _);
        var copy = ForeignIndexFile();
        store.ImportMachine(copy, Foreign, Own);
        Assert.Equal(150, Total(store, Foreign));

        store.Delete(new TrimRule(Provider: "codex", Machine: Foreign));
        Assert.Equal(100, Total(store, Foreign));

        store.ImportMachine(copy, Foreign, Own);
        Assert.Equal(100, Total(store, Foreign));
        Assert.Equal(1234, Total(store, ""));
        Assert.DoesNotContain("f2", Sessions(store));
        Assert.Contains("f1", Sessions(store));
    }

    [Fact]
    public void A_rule_for_all_machines_also_filters_a_new_import_but_never_this_PCs_own_rows()
    {
        var store = Index(out _);
        store.Delete(new TrimRule(Project: "projB"));
        Assert.Equal(1030, Total(store));

        store.ImportMachine(ForeignIndexFile(), Foreign, Own);

        Assert.Equal(100, Total(store, Foreign));
        Assert.Equal(1030, Total(store, ""));
    }

    [Fact]
    public void The_future_flag_drops_newly_indexed_matching_rows_and_without_it_new_rows_count()
    {
        var withFlag = Index(out _);
        withFlag.Delete(new TrimRule(Project: "projA", Future: true));
        var without = Index(out _);
        without.Delete(new TrimRule(Project: "projA"));

        var fresh = new[] { Row("claude", Today, "modelA", "projA", 7), Row("claude", Today, "modelA", "projB", 3) };
        var file = new StatsSourceFileState("a.jsonl", "claude", 1, 1, DateTime.UtcNow);
        var session = Session("claude", "n1", "projA", Today, "modelA", 7);

        Assert.True(withFlag.ApplyIndexResult(fresh, file, [session]));
        Assert.True(without.ApplyIndexResult(fresh, file, [session]));

        Assert.Equal(204 + 3, Total(withFlag));
        Assert.DoesNotContain("n1", Sessions(withFlag));
        Assert.Equal(204 + 10, Total(without));
        Assert.Contains("n1", Sessions(without));
        Assert.True(withFlag.GetSourceFile("a.jsonl") is not null);
    }

    [Fact]
    public void Rows_of_an_old_day_that_an_old_file_brings_in_stay_out_even_without_the_flag()
    {
        var store = Index(out _);
        store.Delete(new TrimRule(Project: "projA"));

        store.ApplyIndexResult([Row("claude", D1, "modelA", "projA", 500)], new StatsSourceFileState("old.jsonl", "claude", 1, 1, DateTime.UtcNow), []);

        Assert.Equal(204, Total(store));
    }

    [Fact]
    public void The_future_flag_keeps_days_outside_the_range_of_old_data()
    {
        var store = Index(out _);
        store.Delete(new TrimRule(From: D1, To: D1, Future: true));

        store.ApplyIndexResult(
            [Row("claude", D2, "modelA", "projA", 11), Row("claude", Today, "modelA", "projA", 13)],
            new StatsSourceFileState("x.jsonl", "claude", 1, 1, DateTime.UtcNow), []);

        // The old day 2 is outside the range and the rule is about to drop only what is new: today goes, D2 stays.
        Assert.Equal(234 + 11, Total(store));
    }

    [Fact]
    public void A_database_of_the_previous_schema_keeps_every_row_and_gains_the_rule_table()
    {
        var directory = Temp();
        var path = Path.Combine(directory, "stats.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE schema_version (id INTEGER PRIMARY KEY CHECK (id = 1), version INTEGER NOT NULL);
                INSERT INTO schema_version (id, version) VALUES (1, 9);
                CREATE TABLE usage (
                    provider TEXT NOT NULL, day TEXT NOT NULL, hour INTEGER NOT NULL DEFAULT 0, model TEXT NOT NULL, project TEXT NOT NULL,
                    effort TEXT NOT NULL DEFAULT '', machine TEXT NOT NULL DEFAULT '', subagent INTEGER NOT NULL DEFAULT 0,
                    input_tokens INTEGER NOT NULL DEFAULT 0, output_tokens INTEGER NOT NULL DEFAULT 0,
                    cache_creation_tokens INTEGER NOT NULL DEFAULT 0, cache_read_tokens INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (provider, day, hour, model, project, effort, machine, subagent)
                );
                CREATE TABLE source_file (
                    path TEXT PRIMARY KEY, provider TEXT NOT NULL, offset INTEGER NOT NULL, size INTEGER NOT NULL,
                    write_time_utc TEXT NOT NULL, current_model TEXT NOT NULL DEFAULT '',
                    cumulative_input_tokens INTEGER NOT NULL DEFAULT 0, cumulative_output_tokens INTEGER NOT NULL DEFAULT 0,
                    cumulative_cache_creation_tokens INTEGER NOT NULL DEFAULT 0, cumulative_cache_read_tokens INTEGER NOT NULL DEFAULT 0,
                    current_effort TEXT NOT NULL DEFAULT '', last_message_key TEXT NOT NULL DEFAULT '',
                    counted_input INTEGER, counted_output INTEGER, counted_cache_creation INTEGER, counted_cache_read INTEGER
                );
                CREATE TABLE session (
                    provider TEXT NOT NULL, machine TEXT NOT NULL DEFAULT '', session_id TEXT NOT NULL, project TEXT NOT NULL DEFAULT '',
                    first_utc TEXT NOT NULL, last_utc TEXT NOT NULL, input INTEGER NOT NULL DEFAULT 0, output INTEGER NOT NULL DEFAULT 0,
                    cache_creation INTEGER NOT NULL DEFAULT 0, cache_read INTEGER NOT NULL DEFAULT 0, main_model TEXT NOT NULL DEFAULT '',
                    subagent_tokens INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (provider, machine, session_id)
                );
                CREATE TABLE session_model (
                    provider TEXT NOT NULL, machine TEXT NOT NULL DEFAULT '', session_id TEXT NOT NULL, model TEXT NOT NULL,
                    tokens INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (provider, machine, session_id, model)
                );
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('sessions_backfilled', '1');
                INSERT INTO meta VALUES ('subagent_usage_backfilled', '1');
                INSERT INTO meta VALUES ('claude_copy_backfilled', '1');
                INSERT INTO meta VALUES ('claude_owner_pass', '1');
                CREATE TABLE claude_file (id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE);
                CREATE TABLE claude_message (hash INTEGER PRIMARY KEY, file INTEGER NOT NULL);
                INSERT INTO usage VALUES ('claude', '2026-01-01', 1, 'modelA', 'P', '', '', 0, 100, 20, 30, 40);
                INSERT INTO usage VALUES ('codex', '2026-01-03', 4, 'modelC', 'Q', '', '', 0, 11, 12, 13, 14);
                INSERT INTO session VALUES ('claude', '', 'sess-1', 'P', '2026-01-01T10:00:00.0000000Z', '2026-01-01T11:00:00.0000000Z', 100, 20, 30, 40, 'modelA', 0);
                INSERT INTO session_model VALUES ('claude', '', 'sess-1', 'modelA', 190);
                """;
            command.ExecuteNonQuery();
        }

        var store = new StatsStore(directory);

        Assert.Equal(2, store.LoadAll().Count);
        Assert.Equal(190 + 50, Total(store));
        Assert.Single(store.LoadSessions());
        Assert.Equal(10, Scalar(directory, "SELECT version FROM schema_version"));
        Assert.Equal(0, Scalar(directory, "SELECT COUNT(*) FROM trim_rule"));
        Assert.Equal(1, Scalar(directory, "SELECT COUNT(*) FROM session_model"));
        Assert.Empty(store.ListTrimRules());
    }

    [Fact]
    public void Every_deletion_writes_a_copy_first_and_only_the_newest_three_are_kept()
    {
        var store = Index(out var directory);
        var folder = Path.Combine(directory, "stats-backups");
        Directory.CreateDirectory(folder);
        var weekly = Path.Combine(folder, "stats-2026-01-01.db");
        File.WriteAllText(weekly, "weekly");

        var names = new List<string>();
        foreach (var provider in new[] { "claude", "codex" })
        {
            var result = store.Delete(new TrimRule(Provider: provider));
            names.Add(result.BackupFile!);
            // The rule would filter the rows added next, so the next deletion would have nothing to copy.
            Assert.True(store.RemoveTrimRule(result.RuleId!.Value));
            store.AddDelta([Row(provider, D1, "modelX", "projX", 5)]);
        }

        foreach (var day in new[] { D1, D2, D3 })
        {
            store.AddDelta([Row("claude", day, "modelX", "projX", 5)]);
            names.Add(store.Delete(new TrimRule(Provider: "claude", From: day, To: day)).BackupFile!);
        }

        Assert.Equal(5, names.Distinct().Count());
        Assert.All(names, name => Assert.Matches(@"^before-trim-\d{8}T\d{6}Z\.db$", name));
        var kept = TrimCopies(directory).Select(path => Path.GetFileName(path)).Order().ToList();
        Assert.Equal(names.TakeLast(3).Order().ToList(), kept);
        Assert.True(File.Exists(weekly));
        Assert.Equal("weekly", File.ReadAllText(weekly));
        // A copy is a complete index: the last one still holds the rows the last deletion took.
        Assert.Equal(1, Scalar(directory, "SELECT COUNT(*) FROM trim_rule WHERE backup_file = '" + names[^1] + "'"));
        var copyPath = Path.Combine(folder, names[^1]);
        Assert.Equal(StatsStore.SchemaVersion, StatsStore.TryReadSchemaVersion(copyPath, thorough: true));
    }

    [Fact]
    public void Undo_restores_exactly_the_deleted_rows_and_keeps_what_came_after()
    {
        var store = Index(out _);
        store.AddDelta([Row("claude", Today, "modelA", "projA", 10)]);

        var result = store.Delete(new TrimRule(Provider: "claude"));
        Assert.Equal(1210, result.Removed.Tokens);
        // New data of the same key as a deleted row, and of another key, arrives after the deletion.
        store.AddDelta([Row("claude", Today, "modelA", "projA", 5), Row("codex", Today, "modelC", "projA", 2)]);
        Assert.True(store.CanUndoLastTrim);

        Assert.True(store.UndoLastTrim());

        Assert.Equal(1234 + 10 + 5 + 2, Total(store));
        Assert.Equal(["s1", "s2", "s3"], Sessions(store));
        var restored = store.LoadAll().Single(r => r.Provider == "claude" && r.Day == Today);
        Assert.Equal(15, restored.TotalTokens);
        Assert.Equal(1000, store.LoadAll().Single(r => r.Provider == "claude" && r.Day == D1).TotalTokens);
        Assert.Empty(store.ListTrimRules());
        Assert.False(store.CanUndoLastTrim);
        Assert.False(store.UndoLastTrim());
    }

    [Fact]
    public void Undo_works_out_the_main_model_again_when_a_restored_session_meets_new_data_of_it()
    {
        static StatsSessionDelta Mixed(Dictionary<string, long> models) =>
            new("claude", "s1", "projA", new DateTimeOffset(Today.ToDateTime(new TimeOnly(0, 10))), new DateTimeOffset(Today.ToDateTime(new TimeOnly(0, 20))),
                models.Values.Sum(), 0, 0, 0, 0, models);

        var store = new StatsStore(Temp());
        store.ReplaceSessionsAndMarkBackfilled([Mixed(new() { ["modelA"] = 1000, ["modelB"] = 50 })]);
        Assert.True(store.Delete(new TrimRule(Provider: "claude")).Succeeded);
        // The same session goes on after the deletion, now only with the smaller model.
        Assert.True(store.ApplyIndexResult([], new StatsSourceFileState("file-a", "claude", 1, 1, DateTime.UtcNow),
            [Mixed(new() { ["modelB"] = 10 })]));
        Assert.Equal("modelB", store.LoadSessions().Single().MainModel);

        Assert.True(store.UndoLastTrim());

        Assert.Equal("modelA", store.LoadSessions().Single().MainModel);
    }

    [Fact]
    public void Undo_never_double_counts_rows_that_were_not_deleted()
    {
        var store = Index(out _);
        var before = Snapshot(store);
        store.Delete(new TrimRule(Provider: "codex"));

        Assert.True(store.UndoLastTrim());
        Assert.Equal(before, Snapshot(store));
        Assert.Equal(1234, Total(store));
        Assert.Equal(["s1", "s2", "s3"], Sessions(store));
    }

    [Fact]
    public void Undo_is_offered_for_the_newest_deletion_only()
    {
        var store = Index(out _);
        var first = store.Delete(new TrimRule(Provider: "codex"));
        var second = store.Delete(new TrimRule(Provider: "claude", Project: "projB"));

        var rules = store.ListTrimRules();
        Assert.Equal([second.RuleId, first.RuleId], rules.Select(r => (long?)r.Id));
        Assert.True(rules[0].Undoable);
        Assert.False(rules[1].Undoable);

        Assert.True(store.UndoLastTrim());
        Assert.Equal(1200, Total(store)); // the codex rows stay gone
        Assert.False(store.CanUndoLastTrim);
        Assert.False(store.UndoLastTrim());
        Assert.Equal(first.RuleId, Assert.Single(store.ListTrimRules()).Id);
    }

    [Fact]
    public void Removing_a_rule_deletes_the_rule_only_and_a_missing_copy_blocks_the_undo()
    {
        var store = Index(out var directory);
        var copy = Path.Combine(directory, "stats-backups");
        var result = store.Delete(new TrimRule(Provider: "codex"));
        var copyFile = Path.Combine(copy, result.BackupFile!);

        File.Delete(copyFile);
        Assert.False(store.CanUndoLastTrim);
        Assert.False(store.UndoLastTrim());
        Assert.Single(store.ListTrimRules());

        Assert.True(store.RemoveTrimRule(result.RuleId!.Value));
        Assert.False(store.RemoveTrimRule(result.RuleId!.Value));
        Assert.Empty(store.ListTrimRules());
        Assert.Equal(1200, Total(store));
    }

    [Fact]
    public void The_choices_list_what_is_present()
    {
        var store = Index(out _);
        store.ImportMachine(ForeignIndexFile(), Foreign, Own);

        var choices = store.ListTrimChoices();

        Assert.Equal(["claude", "codex"], choices.Providers);
        Assert.Equal(["projA", "projB"], choices.Projects);
        Assert.Equal(["modelA", "modelB", "modelC"], choices.Models);
        Assert.Equal(["", Foreign], choices.Machines);
        Assert.Equal(D1, choices.FirstDay);
        Assert.Equal(D10, choices.LastDay);
    }
}
