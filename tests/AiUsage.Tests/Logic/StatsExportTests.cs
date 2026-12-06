using System.Globalization;
using System.Text;
using System.Text.Json;
using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>Fixture-based coverage for the universal long-format CSV export of the statistics window.</summary>
[Trait("Layer", "Logic")]
public class StatsExportTests
{
    internal static List<List<string>> Parse(string csv)
    {
        var records = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (c == '"')
                    quoted = false;
                else
                    field.Append(c);
            }
            else if (c == '"')
                quoted = true;
            else if (c == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                records.Add(row);
                row = [];
                i++;
            }
            else
                field.Append(c);
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            records.Add(row);
        }

        return records;
    }

    /// <summary>The JSON array as the cell rows the CSV parser gives: the header first, a null as an empty
    /// cell, a number as its own text.</summary>
    internal static List<List<string>> JsonCells(string json)
    {
        using var document = JsonDocument.Parse(json);
        var rows = new List<List<string>>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (rows.Count == 0)
                rows.Add(item.EnumerateObject().Select(property => property.Name).ToList());
            rows.Add(item.EnumerateObject().Select(property => property.Value.ValueKind switch
            {
                JsonValueKind.Null => "",
                JsonValueKind.String => property.Value.GetString()!,
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => throw new InvalidOperationException("Unexpected JSON value " + property.Value.ValueKind),
            }).ToList());
        }

        return rows;
    }

    private static List<List<string>> CsvWithCamelCaseHeader(string csv)
    {
        var rows = Parse(csv);
        rows[0] = rows[0].Select(name =>
        {
            var parts = name.Split('_');
            return parts[0] + string.Concat(parts.Skip(1).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
        }).ToList();
        return rows;
    }

    private static readonly StatsExportRow[] SampleRows =
    [
        new("total") { InputTokens = 5, OutputTokens = 6, CacheCreationTokens = 7, CacheReadTokens = 8, TotalTokens = 26, CostUsd = "0.5", Cost = "0.46", Currency = "EUR" },
        new("by_day") { Day = "2026-01-01", TotalTokens = 12345 },
        new("by_hour") { Hour = "7", TotalTokens = 0, CostUsd = "12", Cost = "12", Currency = "USD" },
        new("rows") { Provider = "claude", Model = "claude-sonnet-4-5", Project = "caf\u00e9 \"x\"\nline", ProjectMerged = "=HYPERLINK(\"x\")", Effort = "high" },
        new("figures") { Label = "average_per_day", TotalTokens = 9_000_000_000 },
    ];

    [Fact]
    public void The_json_parses_back_to_the_same_rows_as_the_csv()
    {
        var fromJson = JsonCells(StatsExport.ToJson(SampleRows));
        var fromCsv = CsvWithCamelCaseHeader(StatsExport.ToCsv(SampleRows));

        Assert.Equal(fromCsv.Count, fromJson.Count);
        Assert.Equal(fromCsv[0], fromJson[0]);
        for (var i = 1; i < fromCsv.Count; i++)
        {
            // The CSV writer defuses a leading formula character with an apostrophe; the JSON keeps the text.
            var expected = fromCsv[i].Select(cell => cell.StartsWith("'=", StringComparison.Ordinal) ? cell[1..] : cell).ToList();
            Assert.Equal(expected, fromJson[i]);
        }
    }

    [Fact]
    public void The_json_writes_numbers_as_numbers_and_what_does_not_apply_as_null()
    {
        using var document = JsonDocument.Parse(StatsExport.ToJson(SampleRows));
        var items = document.RootElement.EnumerateArray().ToList();

        Assert.Equal(JsonValueKind.Number, items[0].GetProperty("inputTokens").ValueKind);
        Assert.Equal(26, items[0].GetProperty("totalTokens").GetInt64());
        Assert.Equal(0.5m, items[0].GetProperty("costUsd").GetDecimal());
        Assert.Equal(0.46m, items[0].GetProperty("cost").GetDecimal());
        Assert.Equal("EUR", items[0].GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("day").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("inputTokens").ValueKind);
        Assert.Equal(7, items[2].GetProperty("hour").GetInt32());
        Assert.Equal(0, items[2].GetProperty("totalTokens").GetInt64());
        Assert.Equal(9_000_000_000, items[4].GetProperty("totalTokens").GetInt64());
    }

    [Fact]
    public void The_json_has_the_csv_columns_in_camel_case_and_nothing_else()
    {
        using var document = JsonDocument.Parse(StatsExport.ToJson([new StatsExportRow("total")]));
        var names = document.RootElement[0].EnumerateObject().Select(property => property.Name).ToList();

        Assert.Equal(CsvWithCamelCaseHeader(StatsExport.ToCsv([]))[0], names);
        Assert.Equal(23, names.Count);
    }

    [Fact]
    public void No_rows_give_an_empty_json_array()
    {
        using var document = JsonDocument.Parse(StatsExport.ToJson([]));

        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        Assert.Equal(0, document.RootElement.GetArrayLength());
    }

    [Fact]
    public void The_json_keeps_the_text_readable_and_the_file_encoding_has_no_byte_order_mark()
    {
        var json = StatsExport.ToJson([new StatsExportRow("rows") { Project = "Caf\u00e9" }]);

        Assert.Contains("Caf\u00e9", json);
        Assert.Empty(StatsExport.JsonFileEncoding.GetPreamble());
    }

    [Fact]
    public void A_cost_text_that_is_not_a_plain_number_stays_a_string()
    {
        using var document = JsonDocument.Parse(StatsExport.ToJson([new StatsExportRow("total") { CostUsd = "1e5", Cost = "1.50" }]));
        var item = document.RootElement[0];

        Assert.Equal(JsonValueKind.String, item.GetProperty("costUsd").ValueKind);
        Assert.Equal(1.50m, item.GetProperty("cost").GetDecimal());
    }

    [Fact]
    public void Numbers_use_a_dot_in_json_whatever_the_culture_is()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            using var document = JsonDocument.Parse(StatsExport.ToJson([new StatsExportRow("total") { TotalTokens = 1234567, Cost = "1.5" }]));
            Assert.Equal(1234567, document.RootElement[0].GetProperty("totalTokens").GetInt64());
            Assert.Equal(1.5m, document.RootElement[0].GetProperty("cost").GetDecimal());
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void The_header_row_names_the_twenty_three_columns_in_order()
    {
        var csv = StatsExport.ToCsv([]);

        Assert.Equal(
            "section,label,day,hour,provider,model,project,project_merged,effort,input_tokens,output_tokens,"
            + "cache_creation_tokens,cache_read_tokens,total_tokens,cost_usd,cost,currency,"
            + "account,window,timestamp_utc,percent,resets_at_utc,project_name\r\n",
            csv);
        Assert.Equal(23, Parse(csv)[0].Count);
    }

    [Fact]
    public void The_file_encoding_writes_a_byte_order_mark()
    {
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, StatsExport.FileEncoding.GetPreamble());
    }

    [Fact]
    public void A_row_round_trips_with_empty_cells_for_what_does_not_apply()
    {
        var csv = StatsExport.ToCsv([new StatsExportRow("by_day") { Day = "2026-01-01", TotalTokens = 12345, InputTokens = 5 }]);

        var cells = Parse(csv)[1];
        Assert.Equal(23, cells.Count);
        Assert.Equal("by_day", cells[0]);
        Assert.Equal("2026-01-01", cells[2]);
        Assert.Equal("", cells[3]);
        Assert.Equal("5", cells[9]);
        Assert.Equal("", cells[10]);
        Assert.Equal("12345", cells[13]);
        Assert.Equal("", cells[14]);
    }

    [Fact]
    public void A_text_with_quotes_line_breaks_or_a_formula_prefix_is_escaped()
    {
        var csv = StatsExport.ToCsv([
            new StatsExportRow("rows") { Project = "say \"hi\"" },
            new StatsExportRow("rows") { Project = "two\nlines" },
            new StatsExportRow("rows") { Project = "=HYPERLINK(\"x\")" },
        ]);

        var rows = Parse(csv);
        Assert.Equal(4, rows.Count);
        Assert.Equal("say \"hi\"", rows[1][6]);
        Assert.Equal("two\nlines", rows[2][6]);
        Assert.Equal("'=HYPERLINK(\"x\")", rows[3][6]);
        Assert.All(rows, cells => Assert.Equal(23, cells.Count));
    }

    [Fact]
    public void Numbers_use_a_dot_whatever_the_culture_is()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var csv = StatsExport.ToCsv([new StatsExportRow("total") { TotalTokens = 1234567, Cost = "1.5", Currency = "EUR" }]);
            var cells = Parse(csv)[1];
            Assert.Equal("1234567", cells[13]);
            Assert.Equal("1.5", cells[15]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
