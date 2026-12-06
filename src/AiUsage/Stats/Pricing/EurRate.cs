using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using AiUsage.Services;

namespace AiUsage.Stats.Pricing;

/// <summary>
/// The euro reference rates (units of a currency per euro: US dollar, pound, yen, yuan, zloty, lira,
/// real, leu) used to show the cost estimate in another currency. Read from the European Central Bank's
/// daily XML, cached in the machine-local cache folder. The XML is foreign text: no DTD, no external
/// entities, a size limit, and a rate outside a sane range is dropped.
/// </summary>
public sealed class EurRate
{
    internal const string CacheFileName = "ecb-rates.json";

    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    private readonly Func<string> _cacheDirectory;

    public EurRate(Func<string> cacheDirectory) => _cacheDirectory = cacheDirectory;

    // One immutable pair behind one field: Set runs on a pool thread, readers on the UI thread, and
    // two separate nullable properties would not change together.
    private sealed record Reading(IReadOnlyDictionary<string, double> PerEur, DateTimeOffset FetchedAt);

    private volatile Reading? _reading;

    /// <summary>The range a rate may have per code; a figure outside it is a damaged file, not a rate. The
    /// dollar rate is the one every conversion needs, so a file without a usable one is rejected whole.</summary>
    private static readonly Dictionary<string, (double Low, double High)> Ranges = new(StringComparer.Ordinal)
    {
        ["USD"] = (0.2, 5),
        ["GBP"] = (0.2, 3),
        ["JPY"] = (20, 1000),
        ["CNY"] = (1, 30),
        ["PLN"] = (1, 15),
        ["TRY"] = (1, 5000),
        ["BRL"] = (1, 30),
        ["RON"] = (1, 15),
    };

    /// <summary>US dollars per euro, or null before the first successful download.</summary>
    public double? UsdPerEur => PerEur("USD");

    /// <summary>Units of the currency with this ISO code per euro (1 for the euro itself), or null when no rate is known.</summary>
    public double? PerEur(string iso)
    {
        if (string.Equals(iso, "EUR", StringComparison.OrdinalIgnoreCase))
            return 1;

        return _reading is { } reading && reading.PerEur.TryGetValue(iso.ToUpperInvariant(), out var value) ? value : null;
    }

    public DateTimeOffset? FetchedAt => _reading?.FetchedAt;

    public bool IsStale(DateTimeOffset now) =>
        _reading is not { } reading || now - reading.FetchedAt >= MaxAge || reading.FetchedAt > now;

    /// <summary>The rates of the listed currencies in the ECB daily file (code to units per euro); a code that
    /// is missing or outside its range is left out. Null when the text is not that file or has no usable dollar rate.</summary>
    public static IReadOnlyDictionary<string, double>? ParseEcb(string xml)
    {
        var rates = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1_000_000,
            };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Cube")
                    continue;
                if (reader.GetAttribute("currency") is not { } code || !Ranges.ContainsKey(code))
                    continue;
                if (double.TryParse(reader.GetAttribute("rate"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate)
                    && InRange(code, rate))
                    rates.TryAdd(code, rate);
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return null;
        }

        return rates.ContainsKey("USD") ? rates : null;
    }

    private static bool InRange(string code, double rate) =>
        Ranges.TryGetValue(code, out var range) && double.IsFinite(rate) && rate > range.Low && rate < range.High;

    /// <summary>Stores a dollar rate alone (the other currencies then show as dollars until a download).</summary>
    public void Set(double usdPerEur, DateTimeOffset fetchedAt, bool persist = true) =>
        Set(new Dictionary<string, double> { ["USD"] = usdPerEur }, fetchedAt, persist);

    public void Set(IReadOnlyDictionary<string, double> perEur, DateTimeOffset fetchedAt, bool persist = true)
    {
        _reading = new Reading(new Dictionary<string, double>(perEur, StringComparer.Ordinal), fetchedAt);
        if (!persist)
            return;

        try
        {
            var json = JsonSerializer.Serialize(new { rates = perEur, fetchedAt = fetchedAt.ToString("O", CultureInfo.InvariantCulture) });
            PriceListKeys.WriteCache(_cacheDirectory(), CacheFileName, Encoding.UTF8.GetBytes(json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LogService.Shared.Log("WARN", "Exchange rate cache could not be written: " + ex.GetType().Name);
        }
    }

    public void Load()
    {
        try
        {
            var path = Path.Combine(_cacheDirectory(), CacheFileName);
            if (!File.Exists(path))
                return;

            using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("rates", out var table) && table.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("fetchedAt", out var stamp) && stamp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
            {
                var rates = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var entry in table.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDouble(out var value) && InRange(entry.Name, value))
                        rates[entry.Name] = value;
                }

                if (rates.ContainsKey("USD"))
                    Set(rates, at, persist: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or InvalidOperationException)
        {
            // A damaged cache means dollars until the next download.
        }
    }
}
