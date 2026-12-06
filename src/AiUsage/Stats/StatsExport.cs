using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiUsage.Services;

namespace AiUsage.Stats;

/// <summary>
/// One line of the statistics export. Every line belongs to a <see cref="Section"/>; a column that does
/// not apply to the section stays empty. <see cref="CostUsd"/> is always dollars, <see cref="Cost"/> is
/// the same amount in the currency the window shows (<see cref="Currency"/>); all three are empty when
/// the cost estimate is off or the line has no price. A "sessions" line prices all of the session's
/// tokens at its main model, so its cost can differ from the sum of the per-model lines of the same
/// session.
/// </summary>
public sealed record StatsExportRow(string Section)
{
    public string Label { get; init; } = "";
    public string Day { get; init; } = "";
    public string Hour { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    public string Project { get; init; } = "";
    public string ProjectMerged { get; init; } = "";
    public string Effort { get; init; } = "";
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? CacheCreationTokens { get; init; }
    public long? CacheReadTokens { get; init; }
    public long? TotalTokens { get; init; }
    public string CostUsd { get; init; } = "";
    public string Cost { get; init; } = "";
    public string Currency { get; init; } = "";

    /// <summary>The account key a "quota_history" line was read for (the provider id, with the account
    /// suffix of a second login).</summary>
    public string Account { get; init; } = "";

    /// <summary>The limit window of a "quota_history" line, e.g. "FiveHour", "Weekly", "Other".</summary>
    public string Window { get; init; } = "";

    /// <summary>When a "quota_history" reading was taken, ISO 8601 in UTC.</summary>
    public string TimestampUtc { get; init; } = "";

    /// <summary>The used share of the window at that moment, a plain number.</summary>
    public string Percent { get; init; } = "";

    /// <summary>When the window resets, ISO 8601 in UTC; empty when unknown.</summary>
    public string ResetsAtUtc { get; init; } = "";

    /// <summary>The name the user gave the merged project in the statistics window; empty when it has none.</summary>
    public string ProjectName { get; init; } = "";
}

/// <summary>
/// Turns the rows of the statistics export into one long-format CSV file: UTF 8 with a byte order mark so
/// a spreadsheet reads the umlauts of a project path, "\r\n" line ends, RFC 4180 quoting through <see
/// cref="CsvField"/> (which also guards against spreadsheet formulas), a dot as decimal separator and ISO
/// 8601 dates, whatever the interface language is. <see cref="ToJson"/> writes the same rows as one JSON
/// array for tools that would rather not guess columns.
/// </summary>
public static partial class StatsExport
{
    public const string Header =
        "section,label,day,hour,provider,model,project,project_merged,effort,input_tokens,output_tokens,"
        + "cache_creation_tokens,cache_read_tokens,total_tokens,cost_usd,cost,currency,"
        + "account,window,timestamp_utc,percent,resets_at_utc,project_name";

    /// <summary>The file encoding: UTF 8 with a byte order mark.</summary>
    public static UTF8Encoding FileEncoding { get; } = new(encoderShouldEmitUTF8Identifier: true);

    /// <summary>The JSON file encoding: UTF 8 without a byte order mark.</summary>
    public static UTF8Encoding JsonFileEncoding { get; } = new(encoderShouldEmitUTF8Identifier: false);

    public static string ToCsv(IEnumerable<StatsExportRow> rows)
    {
        var builder = new StringBuilder();
        builder.Append(Header).Append("\r\n");
        foreach (var row in rows)
        {
            builder.Append(row.Section).Append(',')
                .Append(CsvField.Escape(row.Label)).Append(',')
                .Append(row.Day).Append(',')
                .Append(row.Hour).Append(',')
                .Append(CsvField.Escape(row.Provider)).Append(',')
                .Append(CsvField.Escape(row.Model)).Append(',')
                .Append(CsvField.Escape(row.Project)).Append(',')
                .Append(CsvField.Escape(row.ProjectMerged)).Append(',')
                .Append(CsvField.Escape(row.Effort)).Append(',');
            AppendNumber(builder, row.InputTokens).Append(',');
            AppendNumber(builder, row.OutputTokens).Append(',');
            AppendNumber(builder, row.CacheCreationTokens).Append(',');
            AppendNumber(builder, row.CacheReadTokens).Append(',');
            AppendNumber(builder, row.TotalTokens).Append(',');
            builder.Append(row.CostUsd).Append(',').Append(row.Cost).Append(',').Append(row.Currency).Append(',')
                .Append(CsvField.Escape(row.Account)).Append(',')
                .Append(CsvField.Escape(row.Window)).Append(',')
                .Append(row.TimestampUtc).Append(',')
                .Append(row.Percent).Append(',')
                .Append(row.ResetsAtUtc).Append(',')
                .Append(CsvField.Escape(row.ProjectName)).Append("\r\n");
        }

        return builder.ToString();
    }

    /// <summary>The rows as an indented JSON array of objects, one per line of the CSV. Property names are the
    /// column names in camelCase; the token counts, the hour and the cost figures are JSON numbers, and a
    /// column that does not apply to the row is null. A cost text that is not a plain number stays a string
    /// rather than being altered.</summary>
    public static string ToJson(IEnumerable<StatsExportRow> rows)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartArray();
            foreach (var row in rows)
            {
                writer.WriteStartObject();
                writer.WriteString("section", row.Section);
                WriteText(writer, "label", row.Label);
                WriteText(writer, "day", row.Day);
                WriteNumberText(writer, "hour", row.Hour);
                WriteText(writer, "provider", row.Provider);
                WriteText(writer, "model", row.Model);
                WriteText(writer, "project", row.Project);
                WriteText(writer, "projectMerged", row.ProjectMerged);
                WriteText(writer, "effort", row.Effort);
                WriteTokens(writer, "inputTokens", row.InputTokens);
                WriteTokens(writer, "outputTokens", row.OutputTokens);
                WriteTokens(writer, "cacheCreationTokens", row.CacheCreationTokens);
                WriteTokens(writer, "cacheReadTokens", row.CacheReadTokens);
                WriteTokens(writer, "totalTokens", row.TotalTokens);
                WriteNumberText(writer, "costUsd", row.CostUsd);
                WriteNumberText(writer, "cost", row.Cost);
                WriteText(writer, "currency", row.Currency);
                WriteText(writer, "account", row.Account);
                WriteText(writer, "window", row.Window);
                WriteText(writer, "timestampUtc", row.TimestampUtc);
                WriteNumberText(writer, "percent", row.Percent);
                WriteText(writer, "resetsAtUtc", row.ResetsAtUtc);
                WriteText(writer, "projectName", row.ProjectName);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static void WriteText(Utf8JsonWriter writer, string name, string value)
    {
        if (value.Length == 0)
            writer.WriteNull(name);
        else
            writer.WriteString(name, value);
    }

    private static void WriteTokens(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number)
            writer.WriteNumber(name, number);
        else
            writer.WriteNull(name);
    }

    private static void WriteNumberText(Utf8JsonWriter writer, string name, string value)
    {
        if (value.Length == 0)
            writer.WriteNull(name);
        else if (PlainNumber().IsMatch(value))
        {
            writer.WritePropertyName(name);
            writer.WriteRawValue(value);
        }
        else
            writer.WriteString(name, value);
    }

    [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?$")]
    private static partial Regex PlainNumber();

    private static StringBuilder AppendNumber(StringBuilder builder, long? value) =>
        value is { } number ? builder.Append(number.ToString(CultureInfo.InvariantCulture)) : builder;
}
