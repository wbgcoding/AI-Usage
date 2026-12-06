using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AiUsage.Stats;

/// <summary>The tokens one provider used in one local hour of one day (every model, project and machine summed).</summary>
public sealed record HourTokens(DateOnly Day, int Hour, long Tokens);

public sealed partial class StatsStore
{
    /// <summary>The tokens of <paramref name="providerId"/> per local day and hour from
    /// <paramref name="fromDay"/> to <paramref name="toDay"/>, both included: one row per hour that has
    /// tokens, the same token total as <see cref="SumTokensSince"/>. An hour without use has no row. Null
    /// when the index could not be read, which is not the same as no usage.</summary>
    public IReadOnlyList<HourTokens>? HourlyTokenTotals(string providerId, DateOnly fromDay, DateOnly toDay)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT day, hour, SUM(input_tokens + output_tokens + cache_creation_tokens + cache_read_tokens)
                FROM usage WHERE provider = $provider AND day >= $from AND day <= $to GROUP BY day, hour
                """;
            command.Parameters.AddWithValue("$provider", providerId);
            command.Parameters.AddWithValue("$from", fromDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$to", toDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

            var rows = new List<HourTokens>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var tokens = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                if (tokens > 0 && DateOnly.TryParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                    rows.Add(new HourTokens(day, reader.GetInt32(1), tokens));
            }

            return rows;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    /// <summary>The oldest day <paramref name="providerId"/> has any record for, null when it has none
    /// or the index could not be read. Asked apart from <see cref="HourlyTokenTotals"/>: a day without
    /// use inside a window yields no hourly row although older history exists.</summary>
    public DateOnly? EarliestDay(string providerId)
    {
        try
        {
            using var connection = Open();
            if (!IsUsable)
                return null;

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT MIN(day) FROM usage WHERE provider = $provider";
            command.Parameters.AddWithValue("$provider", providerId);
            return command.ExecuteScalar() is string text
                && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? day
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }
}
