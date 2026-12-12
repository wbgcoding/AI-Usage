using System.IO.Compression;
using System.Text;
using AiUsage.Models;
using AiUsage.Stats;
using AiUsage.Storage;
using Microsoft.Data.Sqlite;

namespace AiUsage.Tests;

/// <summary>The copy of the token index for a shared (possibly cloud-synced) folder carries no local
/// file path, while another PC can still import its token rows.</summary>
[Trait("Layer", "Integration")]
public sealed class SharedCopyPrivacyTests : IDisposable
{
    private const string IdA = "11111111-1111-1111-1111-111111111111";
    private const string IdB = "22222222-2222-2222-2222-222222222222";
    // Built from parts so the source itself holds no literal user path (ShipCleanTests).
    private const string UserHome = @"C:\" + "Users" + @"\someone";
    private const string LocalFolder = UserHome + @"\proj";
    private const string SessionFile = LocalFolder + @"\.claude\projects\x\session-1.jsonl";
    private const string BackupFile = UserHome + @"\AppData\Roaming\AI-Usage\stats-backups\before-trim-20260101T000000Z.db";

    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly List<DisposableTestDirectory> _directories = [];

    private string Temp()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-shared-copy");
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

    private static void SeedWithLocalPaths(string directory, string machineId, long tokens)
    {
        File.WriteAllText(Path.Combine(directory, "settings.json"),
            System.Text.Json.JsonSerializer.Serialize(new AppSettings { MachineId = machineId }, SettingsStore.JsonOptions));
        var store = new StatsStore(directory);
        store.AddDelta([new StatsRecord("claude", new DateOnly(2026, 5, 1), "modelA", "projA", tokens, 2, 3, 4, Hour: 1)]);
        store.ReplaceSessionsAndMarkBackfilled([new StatsSessionDelta("claude", "s1", "projA", Now, Now, tokens, 2, 3, 4, 0, new Dictionary<string, long> { ["modelA"] = tokens })]);
        IndexPools.Release(directory);

        // The bookkeeping tables as the indexer leaves them: full session file paths, the deletion-rule
        // backup name and a marker value.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "stats.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO source_file (path, provider, offset, size, write_time_utc) VALUES ($file, 'claude', 10, 10, '2026-05-01T00:00:00Z');
            INSERT INTO claude_file (id, path) VALUES (1, $file);
            INSERT INTO claude_message (hash, file) VALUES (42, 1);
            INSERT INTO trim_rule (created_utc, backup_file) VALUES ('2026-05-02T00:00:00Z', $backup);
            INSERT INTO meta (key, value) VALUES ('last_folder', $folder);
            """;
        command.Parameters.AddWithValue("$file", SessionFile);
        command.Parameters.AddWithValue("$backup", BackupFile);
        command.Parameters.AddWithValue("$folder", LocalFolder);
        command.ExecuteNonQuery();
    }

    private static string ExtractStats(string zipPath, string folder)
    {
        var target = Path.Combine(folder, "extracted-stats.db");
        using var zip = ZipFile.OpenRead(zipPath);
        zip.GetEntry("stats.db")!.ExtractToFile(target);
        return target;
    }

    private static bool Contains(byte[] haystack, string needle) =>
        haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0
        || haystack.AsSpan().IndexOf(Encoding.Unicode.GetBytes(needle)) >= 0;

    [Fact]
    public void The_shared_folder_copy_holds_no_local_path_and_still_imports()
    {
        var data = Temp();
        SeedWithLocalPaths(data, IdA, 5);
        var zip = Path.Combine(Temp(), "AI-Usage-copy.zip");

        BackupService.CreateIndexOnly(data, zip, "1.2.3", IdA, "PC-A", Now, Temp());

        var extracted = ExtractStats(zip, Temp());
        var bytes = File.ReadAllBytes(extracted);
        foreach (var needle in new[] { LocalFolder, @"C:\Users", "someone", "session-1.jsonl", "before-trim-" })
            Assert.False(Contains(bytes, needle), $"the raw file still holds '{needle}'");

        var values = new List<string>();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = extracted, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            connection.Open();
            var tables = new List<string>();
            using (var list = connection.CreateCommand())
            {
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
                using var reader = list.ExecuteReader();
                while (reader.Read())
                    tables.Add(reader.GetString(0));
            }

            foreach (var table in new[] { "source_file", "claude_file", "claude_message", "trim_rule", "meta" })
            {
                using var count = connection.CreateCommand();
                count.CommandText = $"SELECT COUNT(*) FROM {table}";
                Assert.Equal(0L, count.ExecuteScalar());
            }

            foreach (var table in tables)
            {
                using var all = connection.CreateCommand();
                all.CommandText = $"SELECT * FROM {table}";
                using var reader = all.ExecuteReader();
                while (reader.Read())
                {
                    for (var i = 0; i < reader.FieldCount; i++)
                        values.Add(Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "");
                }
            }
        }

        SqliteConnection.ClearAllPools();
        Assert.DoesNotContain(values, v => v.Contains("someone", StringComparison.OrdinalIgnoreCase) || v.Contains(@"C:\", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(values);

        // The other PC still gets the token rows.
        var other = Temp();
        File.WriteAllText(Path.Combine(other, "settings.json"),
            System.Text.Json.JsonSerializer.Serialize(new AppSettings { MachineId = IdB }, SettingsStore.JsonOptions));
        var store = new StatsStore(other);
        Assert.NotNull(store.ImportMachine(extracted, IdA, IdB));
        var rows = store.LoadAll();
        IndexPools.Release(other);
        Assert.Contains(rows, r => r.Machine == IdA && r.Provider == "claude" && r.Model == "modelA" && r.InputTokens == 5);
    }

    [Fact]
    public void The_live_index_keeps_its_bookkeeping_after_a_shared_copy_is_written()
    {
        var data = Temp();
        SeedWithLocalPaths(data, IdA, 5);

        BackupService.CreateIndexOnly(data, Path.Combine(Temp(), "AI-Usage-copy.zip"), "1.2.3", IdA, "PC-A", Now, Temp());

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "stats.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM source_file WHERE path = $file)
                 + (SELECT COUNT(*) FROM claude_file WHERE path = $file)
                 + (SELECT COUNT(*) FROM trim_rule WHERE backup_file = $backup)
                 + (SELECT COUNT(*) FROM meta WHERE key = 'last_folder')
            """;
        command.Parameters.AddWithValue("$file", SessionFile);
        command.Parameters.AddWithValue("$backup", BackupFile);
        Assert.Equal(4L, command.ExecuteScalar());
    }

    [Fact]
    public void A_full_backup_still_carries_the_bookkeeping()
    {
        var data = Temp();
        SeedWithLocalPaths(data, IdA, 5);
        var zip = Path.Combine(Temp(), "full.zip");

        BackupService.Create(data, zip, "1.2.3", IdA, "PC-A", Now, Temp());

        var bytes = File.ReadAllBytes(ExtractStats(zip, Temp()));
        Assert.True(Contains(bytes, "session-1.jsonl"));
    }
}
