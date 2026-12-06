using System.Globalization;
using System.Text.Json;
using AiUsage.Models;
using AiUsage.Stats.Pricing;

namespace AiUsage.Tests;

/// <summary>Reading and writing the cost currency setting: names in any case, anything unknown or
/// misshapen falling back to dollars without rejecting the surrounding file.</summary>
[Trait("Layer", "Logic")]
public class CostCurrencyTests
{
    private sealed class Holder
    {
        public CostCurrency Currency { get; set; } = CostCurrency.Auto;

        public string After { get; set; } = "";
    }

    private static Holder Read(string currencyJson) =>
        JsonSerializer.Deserialize<Holder>($$"""{ "Currency": {{currencyJson}}, "After": "kept" }""")!;

    [Theory]
    [InlineData("\"Usd\"", CostCurrency.Usd)]
    [InlineData("\"Eur\"", CostCurrency.Eur)]
    [InlineData("\"Auto\"", CostCurrency.Auto)]
    [InlineData("\"eur\"", CostCurrency.Eur)]
    [InlineData("\"EUR\"", CostCurrency.Eur)]
    [InlineData("\"aUtO\"", CostCurrency.Auto)]
    [InlineData("\" Eur \"", CostCurrency.Eur)]
    public void A_known_name_reads_in_any_case(string json, CostCurrency expected) =>
        Assert.Equal(expected, Read(json).Currency);

    [Theory]
    [InlineData("\"yen\"")]
    [InlineData("\"\"")]
    [InlineData("\"17\"")]
    [InlineData("\"-1\"")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("[\"Eur\"]")]
    [InlineData("{ \"a\": [1, 2] }")]
    public void Anything_unknown_or_misshapen_reads_as_dollars(string json) =>
        Assert.Equal(CostCurrency.Usd, Read(json).Currency);

    [Fact]
    public void A_skipped_value_does_not_disturb_the_properties_after_it()
    {
        Assert.Equal("kept", Read("{ \"deep\": { \"x\": [1, 2, 3] } }").After);
        Assert.Equal("kept", Read("[1, [2]]").After);
    }

    [Fact]
    public void An_undefined_numeric_name_is_not_accepted()
    {
        Assert.Equal(CostCurrency.Usd, Read("\"99\"").Currency);
    }

    [Theory]
    [InlineData(CostCurrency.Usd, "\"Usd\"")]
    [InlineData(CostCurrency.Eur, "\"Eur\"")]
    [InlineData(CostCurrency.Auto, "\"Auto\"")]
    [InlineData(CostCurrency.Gbp, "\"Gbp\"")]
    public void The_value_is_written_as_its_name(CostCurrency value, string expected) =>
        Assert.Equal(expected, JsonSerializer.Serialize(value));

    [Theory]
    [InlineData(CostCurrency.Usd)]
    [InlineData(CostCurrency.Eur)]
    [InlineData(CostCurrency.Auto)]
    public void Every_value_round_trips(CostCurrency value) =>
        Assert.Equal(value, JsonSerializer.Deserialize<CostCurrency>(JsonSerializer.Serialize(value)));

    [Fact]
    public void A_bare_unknown_value_reads_as_dollars_outside_an_object_too()
    {
        Assert.Equal(CostCurrency.Usd, JsonSerializer.Deserialize<CostCurrency>("\"yen\""));
        Assert.Equal(CostCurrency.Usd, JsonSerializer.Deserialize<CostCurrency>("12"));
    }

    [Theory]
    [InlineData("ja-JP", CostCurrency.Jpy)]
    [InlineData("zh-CN", CostCurrency.Cny)]
    [InlineData("pl-PL", CostCurrency.Pln)]
    [InlineData("tr-TR", CostCurrency.Try)]
    [InlineData("pt-BR", CostCurrency.Brl)]
    [InlineData("ro-RO", CostCurrency.Ron)]
    [InlineData("en-GB", CostCurrency.Gbp)]
    [InlineData("de-DE", CostCurrency.Eur)]
    [InlineData("en-US", CostCurrency.Usd)]
    [InlineData("ko-KR", CostCurrency.Usd)]
    public void Auto_takes_the_region_currency_when_it_is_listed(string region, CostCurrency expected) =>
        Assert.Equal(expected, CostFormatter.Effective(CostCurrency.Auto, new RegionInfo(region)));

    [Fact]
    public void A_chosen_currency_ignores_the_region()
    {
        Assert.Equal(CostCurrency.Gbp, CostFormatter.Effective(CostCurrency.Gbp, new RegionInfo("ja-JP")));
        Assert.Equal(CostCurrency.Usd, CostFormatter.Effective(CostCurrency.Usd, new RegionInfo("pl-PL")));
    }

    [Theory]
    [InlineData(CostCurrency.Gbp, 0.85, "~£1.70")]
    [InlineData(CostCurrency.Cny, 9.1, "~CN¥18.20")]
    [InlineData(CostCurrency.Brl, 6.9, "~R$13.80")]
    [InlineData(CostCurrency.Try, 52.5, "~₺105")]
    public void Each_currency_shows_its_symbol(CostCurrency currency, double perEur, string expected) =>
        Assert.Equal(expected, CostFormatter.Format(2.5, currency, 1.25, CultureInfo.GetCultureInfo("en-US"), perEur));

    [Fact]
    public void Yen_shows_without_decimals()
    {
        var en = CultureInfo.GetCultureInfo("en-US");

        Assert.Equal("~¥360", CostFormatter.Format(2.5, CostCurrency.Jpy, 1.25, en, 180.1));
        Assert.Equal("~¥1", CostFormatter.Format(0.001, CostCurrency.Jpy, 1.25, en, 180.1));
        Assert.Equal("~¥0", CostFormatter.Format(0, CostCurrency.Jpy, 1.25, en, 180.1));
        Assert.Equal(0, CostCurrencies.Decimals(CostCurrency.Jpy));
        Assert.Equal(2, CostCurrencies.Decimals(CostCurrency.Pln));
    }

    [Fact]
    public void Polish_and_romanian_symbols_follow_the_culture_pattern()
    {
        Assert.Equal("~10,40 zł", CostFormatter.Format(2.5, CostCurrency.Pln, 1.25, CultureInfo.GetCultureInfo("pl-PL"), 5.2));
        Assert.Equal("~10,16 lei", CostFormatter.Format(2.5, CostCurrency.Ron, 1.25, CultureInfo.GetCultureInfo("ro-RO"), 5.08));
    }

    [Theory]
    [InlineData("\"Gbp\"", CostCurrency.Gbp)]
    [InlineData("\"JPY\"", CostCurrency.Jpy)]
    [InlineData("\"cny\"", CostCurrency.Cny)]
    [InlineData("\"Pln\"", CostCurrency.Pln)]
    [InlineData("\"Try\"", CostCurrency.Try)]
    [InlineData("\"Brl\"", CostCurrency.Brl)]
    [InlineData("\"Ron\"", CostCurrency.Ron)]
    public void The_added_currencies_read_and_round_trip(string json, CostCurrency expected)
    {
        Assert.Equal(expected, Read(json).Currency);
        Assert.Equal(expected, JsonSerializer.Deserialize<CostCurrency>(JsonSerializer.Serialize(expected)));
    }
}
