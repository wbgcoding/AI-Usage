using System.IO.Compression;
using AiUsage.Models;
using AiUsage.Stats;
using AiUsage.Storage;
using Microsoft.Data.Sqlite;

namespace AiUsage.Tests;

/// <summary>Two PCs sharing one folder: each writes a copy of its own token index there and reads the
/// other's, never its own, and a newer copy replaces the rows of the older one instead of adding to them.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Integration")]
public sealed class SharedFolderSyncTests : IDisposable
{
    private const string IdA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string IdB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string IdC = "cccccccc-cccc-cccc-cccc-cccccccccccc";

    private static readonly DateOnly Day1 = new(2026, 5, 1);
    private static readonly DateOnly Day2 = new(2026, 5, 2);

    private readonly List<DisposableTestDirectory> _directories = [];

    private string Temp()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-shared");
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

    private static StatsRecord Row(DateOnly day, long tokens, string machine = "") =>
        new("claude", day, "modelA", "projA", tokens, 0, 0, 0, Hour: 1, Machine: machine);

    private StatsStore Pc(out string dataDirectory, params StatsRecord[] rows)
    {
        dataDirectory = Temp();
        var store = new StatsStore(dataDirectory);
        store.AddDelta([.. rows]);
        return store;
    }

    private static SharedFolderSync.CycleInput Input(string folder, string dataDirectory, string ownId,
        IReadOnlyDictionary<string, DateTimeOffset>? lastWritten = null, bool import = true) =>
        new(folder, dataDirectory, ownId, "PC-" + ownId[..1].ToUpperInvariant(), "1.0.0",
            lastWritten ?? new Dictionary<string, DateTimeOffset>(), DateTimeOffset.Now, import);

    private static long TokensOf(StatsStore store, string machine) =>
        store.LoadAll().Where(row => row.Machine == machine).Sum(row => row.InputTokens);

    [Fact]
    public void Each_pc_sees_the_other_after_one_run_and_never_imports_its_own_copy()
    {
        var shared = Temp();
        var storeA = Pc(out var dataA, Row(Day1, 100));
        var storeB = Pc(out var dataB, Row(Day1, 40), Row(Day2, 2));

        var firstA = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);
        var firstB = SharedFolderSync.RunCycle(Input(shared, dataB, IdB), storeB);
        var secondA = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);

        Assert.True(firstA.Wrote);
        Assert.Empty(firstA.Imported); // only its own copy was there
        Assert.True(firstB.Wrote);
        Assert.Equal(IdA, Assert.Single(firstB.Imported).Id);
        Assert.Equal("PC-A", firstB.Imported[0].Name);
        Assert.False(secondA.Wrote); // its copy is less than a day old
        Assert.Equal(IdB, Assert.Single(secondA.Imported).Id);
        Assert.Null(secondA.Failure);

        Assert.Equal(42, TokensOf(storeA, IdB));
        Assert.Equal(100, TokensOf(storeA, ""));
        Assert.Equal(0, TokensOf(storeA, IdA));
        Assert.Equal(100, TokensOf(storeB, IdA));
        Assert.Equal(42, TokensOf(storeB, ""));
    }

    [Fact]
    public void A_newer_copy_replaces_the_rows_of_the_older_one()
    {
        var shared = Temp();
        var storeA = Pc(out var dataA, Row(Day1, 100));
        var storeB = Pc(out var dataB, Row(Day1, 40));
        SharedFolderSync.RunCycle(Input(shared, dataB, IdB, import: false), storeB);

        var first = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);
        var copy = Assert.Single(first.Imported);
        var settings = new AppSettings();
        SharedFolderSync.ApplyImported(settings, first.Imported, DateTimeOffset.Now);
        var known = settings.ImportedMachines.ToDictionary(machine => machine.Id, machine => machine.SharedCopyWritten!.Value);

        // The same file again: nothing new to read.
        var unchanged = SharedFolderSync.RunCycle(Input(shared, dataA, IdA, known), storeA);
        Assert.Empty(unchanged.Imported);

        // PC B worked on and wrote a newer copy.
        storeB.AddDelta([Row(Day1, 10)]);
        var pathB = Path.Combine(shared, SharedFolderSync.FileNameFor(IdB));
        File.Delete(pathB);
        SharedFolderSync.RunCycle(Input(shared, dataB, IdB, import: false), storeB);
        File.SetLastWriteTimeUtc(pathB, copy.Written.UtcDateTime.AddMinutes(5));

        var second = SharedFolderSync.RunCycle(Input(shared, dataA, IdA, known), storeA);

        Assert.Single(second.Imported);
        Assert.Equal(50, TokensOf(storeA, IdB)); // replaced, not 40 + 50
        Assert.Equal(100, TokensOf(storeA, ""));
    }

    [Fact]
    public void A_locked_copy_is_imported_on_the_next_pass_after_release()
    {
        var shared = Temp();
        var storeA = Pc(out var dataA, Row(Day1, 100));
        var storeB = Pc(out var dataB, Row(Day1, 40));
        SharedFolderSync.RunCycle(Input(shared, dataB, IdB, import: false), storeB);
        var path = Path.Combine(shared, SharedFolderSync.FileNameFor(IdB));
        var written = File.GetLastWriteTimeUtc(path);

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var busy = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);
            Assert.Empty(busy.Imported);
            Assert.Empty(busy.Refused);
            Assert.Equal(IdB, Assert.Single(busy.Held).Id);
        }

        var retry = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);
        var copy = Assert.Single(retry.Imported);
        Assert.Equal(IdB, copy.Id);
        Assert.Equal(written, copy.Written.UtcDateTime);
        Assert.Equal(40, TokensOf(storeA, IdB));
    }

    [Fact]
    public void A_copy_is_retried_after_the_local_database_write_lock_is_released()
    {
        var shared = Temp();
        var storeA = Pc(out var dataA, Row(Day1, 100));
        var storeB = Pc(out var dataB, Row(Day1, 40));
        SharedFolderSync.RunCycle(Input(shared, dataA, IdA, import: false), storeA);
        SharedFolderSync.RunCycle(Input(shared, dataB, IdB, import: false), storeB);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataA, "stats.db"),
            Pooling = false,
        };
        using (var writer = new SqliteConnection(connectionString.ToString()))
        {
            writer.Open();
            using var transaction = writer.BeginTransaction(deferred: false);
            var busy = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);
            Assert.Empty(busy.Imported);
            Assert.Empty(busy.Refused);
            Assert.Equal(IdB, Assert.Single(busy.Held).Id);
        }

        var retry = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);
        Assert.Equal(IdB, Assert.Single(retry.Imported).Id);
        Assert.Equal(40, TokensOf(storeA, IdB));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void A_future_last_written_does_not_block_an_import(int daysBeforeLast)
    {
        var shared = Temp();
        var storeA = Pc(out var dataA, Row(Day1, 100));
        var storeB = Pc(out var dataB, Row(Day1, 40));
        SharedFolderSync.RunCycle(Input(shared, dataB, IdB, import: false), storeB);
        var path = Path.Combine(shared, SharedFolderSync.FileNameFor(IdB));
        var now = new DateTimeOffset(2026, 5, 2, 12, 0, 0, TimeSpan.Zero);
        var last = now.AddDays(1);
        File.SetLastWriteTimeUtc(path, last.AddDays(-daysBeforeLast).UtcDateTime);
        var input = Input(shared, dataA, IdA, new Dictionary<string, DateTimeOffset> { [IdB] = last });

        var result = SharedFolderSync.RunCycle(input with { Now = now }, storeA);

        Assert.Equal(IdB, Assert.Single(result.Imported).Id);
        Assert.Equal(40, TokensOf(storeA, IdB));
    }

    [Fact]
    public void An_older_copy_with_a_different_written_time_is_imported()
    {
        var shared = Temp();
        var storeA = Pc(out var dataA, Row(Day1, 100));
        var storeB = Pc(out var dataB, Row(Day1, 40));
        SharedFolderSync.RunCycle(Input(shared, dataB, IdB, import: false), storeB);
        var path = Path.Combine(shared, SharedFolderSync.FileNameFor(IdB));
        var last = DateTimeOffset.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(path, last.AddDays(-1).UtcDateTime);
        var input = Input(shared, dataA, IdA, new Dictionary<string, DateTimeOffset> { [IdB] = last });

        var result = SharedFolderSync.RunCycle(input, storeA);

        Assert.Equal(IdB, Assert.Single(result.Imported).Id);
        Assert.Equal(40, TokensOf(storeA, IdB));
    }

    [Fact]
    public void The_copy_holds_only_the_manifest_and_the_token_index()
    {
        var shared = Temp();
        var store = Pc(out var data, Row(Day1, 100));
        File.WriteAllText(Path.Combine(data, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(data, "history.json"), "[]");
        _ = store;

        Assert.True(SharedFolderSync.WriteOwnCopyIfDue(shared, data, IdA, "PC-A", "1.0.0", DateTimeOffset.Now, SharedFolderSync.CopyInterval));

        using var zip = ZipFile.OpenRead(Path.Combine(shared, SharedFolderSync.FileNameFor(IdA)));
        Assert.Equal(["manifest.json", "stats.db"], zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_copy_whose_name_does_not_match_its_pc_is_refused()
    {
        var shared = Temp();
        var storeA = Pc(out var dataA, Row(Day1, 100));
        var storeB = Pc(out var dataB, Row(Day1, 40));
        SharedFolderSync.RunCycle(Input(shared, dataB, IdB, import: false), storeB);
        // B's copy renamed to look like a third PC's.
        File.Move(Path.Combine(shared, SharedFolderSync.FileNameFor(IdB)), Path.Combine(shared, SharedFolderSync.FileNameFor(IdC)));

        var result = SharedFolderSync.RunCycle(Input(shared, dataA, IdA), storeA);

        Assert.Empty(result.Imported);
        Assert.Equal(IdC, Assert.Single(result.Refused).Id);
        Assert.Equal(0, TokensOf(storeA, IdB));
        Assert.Equal(0, TokensOf(storeA, IdC));
    }

    [Fact]
    public void A_missing_folder_is_reported_and_never_created()
    {
        var store = Pc(out var data, Row(Day1, 100));
        var folder = Path.Combine(Temp(), "not-connected");

        var result = SharedFolderSync.RunCycle(Input(folder, data, IdA), store);

        Assert.False(result.Wrote);
        Assert.NotNull(result.Failure);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void An_own_copy_from_the_future_is_written_again()
    {
        var shared = Temp();
        Pc(out var data, Row(Day1, 100));
        var path = Path.Combine(shared, SharedFolderSync.FileNameFor(IdA));
        Assert.True(SharedFolderSync.WriteOwnCopyIfDue(shared, data, IdA, "PC-A", "1", DateTimeOffset.Now, SharedFolderSync.CopyInterval));
        Assert.False(SharedFolderSync.WriteOwnCopyIfDue(shared, data, IdA, "PC-A", "1", DateTimeOffset.Now, SharedFolderSync.CopyInterval));

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(3));

        Assert.True(SharedFolderSync.WriteOwnCopyIfDue(shared, data, IdA, "PC-A", "1", DateTimeOffset.Now, SharedFolderSync.CopyInterval));
    }
}
