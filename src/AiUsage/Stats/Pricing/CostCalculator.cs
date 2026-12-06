using System.Globalization;
using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Stats.Pricing;

/// <summary>The cost of a set of usage rows: the dollar sum of the models that have a price and the
/// names of the models that have none (their tokens are not counted).</summary>
public sealed record CostSummary(double Usd, bool AnyPriced, IReadOnlyList<string> UnpricedModels)
{
    public static CostSummary Empty { get; } = new(0, false, []);

    public bool HasUnpriced => UnpricedModels.Count > 0;

    /// <summary>The sum of two summaries, with the unpriced names merged.</summary>
    public CostSummary Plus(CostSummary other) => new(
        Usd + other.Usd, AnyPriced || other.AnyPriced,
        UnpricedModels.Count == 0 ? other.UnpricedModels
        : other.UnpricedModels.Count == 0 ? UnpricedModels
        : [.. UnpricedModels.Union(other.UnpricedModels, StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
}

/// <summary>The cost of a set of usage rows kept apart by token kind, in the order the cache-share bar
/// draws them. <see cref="UnpricedModels"/> are left out of every part.</summary>
public sealed record CostSplit(
    double NewInput, double CacheWrite, double CacheRead, double Output, bool AnyPriced, IReadOnlyList<string> UnpricedModels)
{
    public static CostSplit Empty { get; } = new(0, 0, 0, 0, false, []);

    public double Total => NewInput + CacheWrite + CacheRead + Output;

    /// <summary>The four parts: new input, cache write, cache read, output.</summary>
    public IReadOnlyList<double> AsParts => [NewInput, CacheWrite, CacheRead, Output];
}

/// <summary>The price arithmetic, a pure function of a price and token counts. The stored input count
/// of every provider is already the uncached share (the parsers subtract the cache read), so it is
/// priced as is.</summary>
public static class CostCalculator
{
    /// <summary>The token counts of the rows with tokens, summed per model (a negative count is zero).</summary>
    private static Dictionary<string, (long Input, long Output, long Read, long Creation)> TokensByModel(IEnumerable<StatsRecord> records)
    {
        var byModel = new Dictionary<string, (long Input, long Output, long Read, long Creation)>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (record.TotalTokens <= 0)
                continue;
            byModel.TryGetValue(record.Model, out var sum);
            byModel[record.Model] = (
                sum.Input + Math.Max(0, record.InputTokens), sum.Output + Math.Max(0, record.OutputTokens),
                sum.Read + Math.Max(0, record.CacheReadTokens), sum.Creation + Math.Max(0, record.CacheCreationTokens));
        }
        return byModel;
    }

    /// <summary>The cost of the rows split by token kind: new input at the input price, cache write at the
    /// cache creation price, cache read at the cache read price, output at the output price.</summary>
    public static CostSplit Split(IEnumerable<StatsRecord> records, ModelPriceList prices)
    {
        var byModel = TokensByModel(records);

        double input = 0, output = 0, read = 0, creation = 0;
        var anyPriced = false;
        List<string>? unpriced = null;
        foreach (var (model, sum) in byModel)
        {
            if (prices.Find(model) is not { } price)
            {
                (unpriced ??= []).Add(ReadChangeLog.SafeName(model));
                continue;
            }

            anyPriced = true;
            input += sum.Input * price.Input;
            output += sum.Output * price.Output;
            read += sum.Read * (price.CacheRead ?? price.Input);
            creation += sum.Creation * (price.CacheCreation ?? price.Input);
        }

        unpriced?.Sort(StringComparer.Ordinal);
        return new CostSplit(input, creation, read, output, anyPriced, unpriced ?? []);
    }

    /// <summary>Sums the rows: the total of <see cref="Split"/>, so both figures come from one price formula.</summary>
    public static CostSummary Sum(IEnumerable<StatsRecord> records, ModelPriceList prices)
    {
        var split = Split(records, prices);
        return new CostSummary(split.Total, split.AnyPriced, split.UnpricedModels);
    }
}

/// <summary>Turns a dollar figure into the text shown next to the tokens.</summary>
public static class CostFormatter
{
    /// <summary>The currency in effect: the chosen one, or on <see cref="CostCurrency.Auto"/> the region's
    /// currency when it is one of the listed ones, else the dollar. Never returns <see cref="CostCurrency.Auto"/>.</summary>
    public static CostCurrency Effective(CostCurrency setting, RegionInfo region) => setting switch
    {
        CostCurrency.Auto => CostCurrencies.FromIso(region.ISOCurrencySymbol) ?? CostCurrency.Usd,
        _ => setting,
    };

    /// <summary>The amount in the shown currency and which currency that is: dollars stay as they are,
    /// every other currency goes through the euro (dollars divided by <paramref name="usdPerEur"/>, times
    /// <paramref name="perEur"/>, the units of the shown currency per euro; the euro needs no second rate).
    /// A missing rate gives the dollar figure.</summary>
    public static (CostCurrency Currency, double Value) Convert(double usd, CostCurrency effective, double? usdPerEur, double? perEur = null)
    {
        if (effective is CostCurrency.Usd or CostCurrency.Auto || usdPerEur is not > 0)
            return (CostCurrency.Usd, usd);

        var rate = effective == CostCurrency.Eur ? 1 : perEur;
        return rate is > 0 ? (effective, usd / usdPerEur.Value * rate.Value) : (CostCurrency.Usd, usd);
    }

    /// <summary>"~12,34 $" or "~12,34 €" in the currency format of <paramref name="culture"/> (position
    /// and separators of that culture, the symbol of the shown currency); exactly 0 (free models) shows
    /// as 0, anything under the smallest unit as that unit (a cent; a yen), a hundred or more without
    /// decimals. Another currency than the dollar needs <paramref name="usdPerEur"/> and <paramref name="perEur"/>
    /// (units of that currency per euro; the euro needs only the first); without a rate the dollar figure shows.</summary>
    public static string Format(double usd, CostCurrency effective, double? usdPerEur, CultureInfo culture, double? perEur = null)
    {
        var (currency, value) = Convert(usd, effective, usdPerEur, perEur);
        var numbers = (NumberFormatInfo)culture.NumberFormat.Clone();
        numbers.CurrencySymbol = CostCurrencies.Symbol(currency);
        // Cents on an estimate of a hundred or more are noise and only widen the figure.
        var whole = CostCurrencies.Decimals(currency) == 0;
        var shown = value <= 0 ? 0 : Math.Max(value, whole ? 1 : 0.01);
        var format = whole || shown >= 99.995 ? "C0" : "C2";
        // A no-break space keeps the figure and its symbol on one line.
        return "~" + shown.ToString(format, numbers).Replace(' ', '\u00a0');
    }

    /// <summary>The figure for a summary: the priced part, with a trailing <c>*</c> when some models
    /// have no price; "?*" when none has.</summary>
    public static string Format(CostSummary summary, CostCurrency effective, double? usdPerEur, CultureInfo culture, double? perEur = null)
    {
        if (!summary.AnyPriced)
            return summary.HasUnpriced ? "?*" : "";
        var text = Format(summary.Usd, effective, usdPerEur, culture, perEur);
        return summary.HasUnpriced ? text + "*" : text;
    }
}
