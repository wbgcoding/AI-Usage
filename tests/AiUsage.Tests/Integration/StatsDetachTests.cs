using AiUsage.Stats;
using Microsoft.Data.Sqlite;

namespace AiUsage.Tests;

/// <summary>A failed DETACH must not hand the next user of a pooled connection a database that is
/// still attached.</summary>
[Trait("Layer", "Integration")]
public sealed class StatsDetachTests
{
    [Fact]
    public void A_failed_detach_does_not_return_the_attached_connection_to_the_pool()
    {
        using var directory = TestPaths.CreateDisposableDirectory("ai-usage-detach");
        var main = Path.Combine(directory.Path, "main.db");
        var other = Path.Combine(directory.Path, "other.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = main }.ToString();
        using (var seed = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = other, Pooling = false }.ToString()))
        {
            seed.Open();
            Run(seed, "CREATE TABLE t (x INTEGER)");
        }

        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            Run(connection, $"ATTACH DATABASE '{other.Replace("'", "''")}' AS imported_source");
            // SQLite refuses to detach inside a transaction, the way a failed rollback leaves one.
            Run(connection, "BEGIN IMMEDIATE");
            StatsStore.DetachOrDiscard(connection, "imported_source");
        }

        // Pooled again, the next open would still have the schema attached.
        using var next = new SqliteConnection(connectionString);
        try
        {
            next.Open();
            Run(next, $"ATTACH DATABASE '{other.Replace("'", "''")}' AS imported_source");
            StatsStore.DetachOrDiscard(next, "imported_source");
        }
        finally
        {
            SqliteConnection.ClearPool(next);
        }
    }

    [Fact]
    public void A_clean_detach_leaves_the_connection_without_the_schema()
    {
        using var directory = TestPaths.CreateDisposableDirectory("ai-usage-detach");
        var other = Path.Combine(directory.Path, "other.db");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ":memory:" }.ToString());
        connection.Open();
        Run(connection, $"ATTACH DATABASE '{other.Replace("'", "''")}' AS imported_source");

        StatsStore.DetachOrDiscard(connection, "imported_source");

        // Attaching the same name again only works when the first one is gone.
        Run(connection, $"ATTACH DATABASE '{other.Replace("'", "''")}' AS imported_source");
        Run(connection, "DETACH DATABASE imported_source");
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
