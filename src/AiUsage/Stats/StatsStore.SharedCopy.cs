using Microsoft.Data.Sqlite;

namespace AiUsage.Stats;

/// <summary>
/// The copy of the token index that goes to a shared folder for other PCs. It is a scratch copy made
/// with <see cref="SnapshotIndex"/>; what only this PC needs is taken out of it before it leaves.
/// </summary>
public sealed partial class StatsStore
{
    /// <summary>Tables a copy for another PC leaves empty: they hold this PC's own bookkeeping (session
    /// file paths with the Windows user name, the deletion-rule backup names, internal markers) and
    /// <see cref="ImportMachine(string, string, string, out bool)"/> never reads them.</summary>
    private static readonly string[] LocalOnlyTables = ["source_file", "claude_file", "claude_message", "trim_rule", "meta"];

    /// <summary>Empties the tables of <see cref="LocalOnlyTables"/> in a scratch copy and vacuums it, so
    /// neither a row nor a freed page still carries a local path. Only ever for a copy that leaves this
    /// PC, never the live index and never a copy that restores this PC.</summary>
    internal static void StripLocalBookkeeping(string snapshotPath)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = snapshotPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        // No write-ahead file may hold old pages next to the copy.
        Execute(connection, "PRAGMA journal_mode = DELETE");
        Execute(connection, "PRAGMA secure_delete = ON");
        foreach (var table in LocalOnlyTables)
        {
            if (TableExists(connection, table))
                Execute(connection, $"DELETE FROM {table}");
        }

        Execute(connection, "VACUUM");
    }
}
