using System.Globalization;
using AiUsage.Models;

namespace AiUsage.Stats.Pricing;

/// <summary>
/// The cost inputs as they stood at one moment: switch on, price table, currency, rate and culture,
/// all fixed. Work on another thread reads this instead of the live service, so a settings change or a
/// price download meanwhile cannot change a figure half way through.
/// </summary>
internal sealed class CostSnapshot(ModelPriceList prices, CostCurrency currency, double? usdPerEur, CultureInfo culture, double? perEur = null)
{
    /// <summary>The currency the figures show in: the chosen one when its rates are known, else the dollar.</summary>
    public CostCurrency Shown => CostFormatter.Convert(1, currency, usdPerEur, perEur).Currency;

    /// <summary>True when figures show in euros (a rate is known).</summary>
    public bool Euro => Shown == CostCurrency.Eur;

    public double? UsdPerEur => usdPerEur;

    /// <summary>Units of the shown currency per euro (1 for the euro itself), or null when the figures show in dollars.</summary>
    public double? PerEur => Shown switch
    {
        CostCurrency.Usd => null,
        CostCurrency.Eur => 1,
        _ => perEur,
    };

    public CostSummary Sum(IEnumerable<StatsRecord> records) => CostCalculator.Sum(records, prices);

    public CostSplit Split(IEnumerable<StatsRecord> records) => CostCalculator.Split(records, prices);

    public string Text(CostSummary summary) => CostFormatter.Format(summary, currency, usdPerEur, culture, perEur);

    public string Text(IEnumerable<StatsRecord> records) => Text(Sum(records));

    public string Label(CostSummary summary) =>
        summary.AnyPriced ? CostFormatter.Format(summary.Usd, currency, usdPerEur, culture, perEur) : "";

    public (string Usd, string Cost, string Currency) ExportFigures(CostSummary summary) =>
        CostService.ExportFigures(summary, currency, usdPerEur, perEur);
}
