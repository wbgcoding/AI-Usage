using System.Text.Json.Serialization;

namespace AiUsage.Models;

/// <summary>The currency of the cost estimate in the token statistics. Prices are in US dollars; every
/// other currency converts with the European Central Bank's daily reference rates, <see cref="Auto"/>
/// picks the system region's currency when it is one of the listed ones, else US dollars.</summary>
[JsonConverter(typeof(CostCurrencyConverter))]
public enum CostCurrency
{
    Usd,
    Eur,
    Auto,
    Gbp,
    Jpy,
    Cny,
    Pln,
    Try,
    Brl,
    Ron,
}
