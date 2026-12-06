using AiUsage.Models;

namespace AiUsage.Stats.Pricing;

/// <summary>What the app knows about each currency the cost estimate can show: its ISO code (the key of
/// the European Central Bank's daily file), the symbol put into the culture's currency pattern, and the
/// decimals. Every currency except the dollar converts through the euro.</summary>
public static class CostCurrencies
{
    private static readonly (CostCurrency Currency, string Iso, string Symbol, int Decimals)[] Known =
    [
        (CostCurrency.Usd, "USD", "$", 2),
        (CostCurrency.Eur, "EUR", "€", 2),
        (CostCurrency.Gbp, "GBP", "£", 2),
        (CostCurrency.Jpy, "JPY", "¥", 0),
        (CostCurrency.Cny, "CNY", "CN¥", 2),
        (CostCurrency.Pln, "PLN", "zł", 2),
        (CostCurrency.Try, "TRY", "₺", 2),
        (CostCurrency.Brl, "BRL", "R$", 2),
        (CostCurrency.Ron, "RON", "lei", 2),
    ];

    /// <summary>The ISO codes whose rate against the euro is read from the daily file (all but the euro itself).</summary>
    public static IReadOnlyList<string> RateCodes { get; } = Known.Where(entry => entry.Currency != CostCurrency.Eur).Select(entry => entry.Iso).ToArray();

    /// <summary>The code of a concrete currency ("USD"); "USD" for <see cref="CostCurrency.Auto"/>, which is never shown itself.</summary>
    public static string Iso(CostCurrency currency) =>
        Known.FirstOrDefault(entry => entry.Currency == currency).Iso ?? "USD";

    public static string Symbol(CostCurrency currency) =>
        Known.FirstOrDefault(entry => entry.Currency == currency).Symbol ?? "$";

    public static int Decimals(CostCurrency currency) =>
        Known.Any(entry => entry.Currency == currency) ? Known.First(entry => entry.Currency == currency).Decimals : 2;

    /// <summary>The listed currency with this ISO code, or null when it is not one of them.</summary>
    public static CostCurrency? FromIso(string? iso) =>
        Known.Where(entry => string.Equals(entry.Iso, iso, StringComparison.OrdinalIgnoreCase)).Select(entry => (CostCurrency?)entry.Currency).FirstOrDefault();
}
