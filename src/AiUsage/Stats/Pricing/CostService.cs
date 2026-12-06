using System.Globalization;
using System.Net.Http;
using System.Text;
using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Stats.Pricing;

/// <summary>The downloads behind the cost estimate. Each goes through the app's one allow-listed
/// downloader, so the host is fixed, only https is used, redirects are checked per hop and the body is
/// capped.</summary>
internal static class PriceDownloader
{
    internal const string PriceListUrl = "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";
    internal const string PriceListHost = "raw.githubusercontent.com";
    internal const long PriceListMaxBytes = 16L * 1024 * 1024;

    internal const string FallbackUrl = "https://models.dev/api.json";
    internal const string FallbackHost = "models.dev";
    internal const long FallbackMaxBytes = 16L * 1024 * 1024;

    internal const string RateUrl = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-daily.xml";
    internal const string RateHost = "www.ecb.europa.eu";
    internal const long RateMaxBytes = 1L * 1024 * 1024;

    /// <summary>Name prefix of the temporary download file; the startup sweep of the cache folder matches it.</summary>
    internal const string TempFilePrefix = "download-";

    /// <summary>Downloads <paramref name="url"/> to a temporary file in <paramref name="directory"/>,
    /// reads it as text and removes the file. Null on any failure (one log line says which host).</summary>
    internal static async Task<string?> FetchTextAsync(
        string url, string host, long maxBytes, string directory, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        string? path = null;
        try
        {
            Directory.CreateDirectory(directory);
            path = Path.Combine(directory, TempFilePrefix + Guid.NewGuid().ToString("N") + ".tmp");
            await AllowListedDownloader.DownloadAsync(
                url, path, uri => string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase), handler,
                AllowListedDownloader.StallTimeout, AllowListedDownloader.OverallTimeout, maxBytes, null, ct);
            return await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException
            or UnauthorizedAccessException or OperationCanceledException or UriFormatException or NotSupportedException)
        {
            LogService.Shared.Log("WARN", $"Download from {host} failed: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            try
            {
                if (path is not null && File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temporary file is harmless.
            }
        }
    }
}

/// <summary>
/// What the statistics window asks for the cost estimate: the figure for a set of rows, the tooltip
/// lines around it, and the background refresh of the price list and the exchange rates. Everything is off
/// when the setting is off: no download, no text.
/// </summary>
public sealed class CostService
{
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

    private readonly Func<bool> _enabled;
    private readonly Func<CostCurrency> _currency;
    private readonly Func<CultureInfo> _culture;
    private readonly Func<RegionInfo> _region;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<bool> _networkAllowed;
    private readonly string _cacheDirectory;
    private readonly HttpMessageHandler? _handler;
    private DateTimeOffset _priceAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _rateAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _fallbackAttempt = DateTimeOffset.MinValue;
    private int _refreshing;
    private int _fallbackRefreshing;

    internal CostService(
        Func<bool> enabled, Func<CostCurrency> currency, string? cacheDirectory = null, Func<CultureInfo>? culture = null,
        Func<RegionInfo>? region = null, Func<DateTimeOffset>? now = null, Func<bool>? networkAllowed = null,
        HttpMessageHandler? handler = null, bool loadPricesInBackground = false)
    {
        _enabled = enabled;
        _currency = currency;
        _cacheDirectory = cacheDirectory ?? StartupProfile.CacheDirectory;
        _culture = culture ?? (() => CultureInfo.CurrentCulture);
        _region = region ?? (() => RegionInfo.CurrentRegion);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _networkAllowed = networkAllowed ?? (() => !FetchContext.NetworkHeld);
        _handler = handler;
        Prices = new ModelPriceList(() => _cacheDirectory);
        Rate = new EurRate(() => _cacheDirectory);
        Rate.Load();
        Prices.Fallback.WantedRaised += () => FallbackTask = Task.Run(() => RefreshFallbackAsync());
        // The cache is a megabyte of JSON: the app loads it off the UI thread, and a figure asked for
        // before it is in simply has no prices yet, as with an empty cache.
        if (loadPricesInBackground)
        {
            PricesLoaded = Task.Run(() =>
            {
                Prices.Load();
                if (!Prices.IsEmpty)
                    Changed?.Invoke();
            });
        }
        else
        {
            Prices.Load();
        }
    }

    /// <summary>Completes when the cached price list is loaded (and <see cref="Changed"/> raised for it).</summary>
    internal Task PricesLoaded { get; } = Task.CompletedTask;

    /// <summary>The latest background load of the second price table.</summary>
    internal Task FallbackTask { get; private set; } = Task.CompletedTask;

    public ModelPriceList Prices { get; }

    public EurRate Rate { get; }

    /// <summary>Raised on a background thread after a download changed what the figures say.</summary>
    public event Action? Changed;

    public bool Enabled => _enabled();

    /// <summary>The currency the figures are shown in right now.</summary>
    public CostCurrency EffectiveCurrency => CostFormatter.Effective(_currency(), _region());

    /// <summary>The cost of <paramref name="records"/>; <see cref="CostSummary.Empty"/> when the
    /// estimate is off or no prices are loaded.</summary>
    public CostSummary Sum(IEnumerable<StatsRecord> records) =>
        Enabled && !Prices.IsEmpty ? CostCalculator.Sum(records, Prices) : CostSummary.Empty;

    /// <summary>The cost of <paramref name="records"/> by token kind; empty when the estimate is off or no
    /// prices are loaded.</summary>
    public CostSplit Split(IEnumerable<StatsRecord> records) =>
        Enabled && !Prices.IsEmpty ? CostCalculator.Split(records, Prices) : CostSplit.Empty;

    /// <summary>The text for a cost figure: empty when off or nothing to say.</summary>
    public string Text(CostSummary summary) =>
        Enabled ? CostFormatter.Format(summary, EffectiveCurrency, Rate.UsdPerEur, _culture(), Rate.PerEur(CostCurrencies.Iso(EffectiveCurrency))) : "";

    public string Text(IEnumerable<StatsRecord> records) => Text(Sum(records));

    /// <summary>The short figure for an in-place label: the priced part only, never a star or a question
    /// mark; empty when off or nothing is priced. The tooltip names what was left out.</summary>
    public string Label(CostSummary summary) =>
        Enabled && summary.AnyPriced
            ? CostFormatter.Format(summary.Usd, EffectiveCurrency, Rate.UsdPerEur, _culture(), Rate.PerEur(CostCurrencies.Iso(EffectiveCurrency)))
            : "";

    /// <summary>The "no price known for ..." tooltip line, or null when every model is priced.</summary>
    public static string? UnpricedLine(CostSummary summary) => summary.HasUnpriced
        ? LocalizationService.Instance.Format("Stats.Cost.Unpriced", TextCompose.List(summary.UnpricedModels))
        : null;

    /// <summary>The explanation that goes under a cost figure: where the numbers come from and as of
    /// when, or that the prices are not loaded yet.</summary>
    public string Explanation()
    {
        var loc = LocalizationService.Instance;
        return Prices.FetchedAt is { } at && !Prices.IsEmpty
            ? loc.Format("Stats.Cost.Tip", at.ToLocalTime().ToString("d", _culture()))
            : loc["Stats.Cost.NoPrices"];
    }

    /// <summary>A cost figure as dollars for the export: invariant, up to six decimals without trailing
    /// zeros ("12" for twelve dollars); empty when no price is known.</summary>
    public static string UsdForExport(CostSummary summary) =>
        summary.AnyPriced ? summary.Usd.ToString("0.######", CultureInfo.InvariantCulture) : "";

    /// <summary>The cost for the export: dollars, the same amount in the shown currency (another currency needs
    /// its rates, else the dollars show) and that currency's ISO code. All empty when no price is known.</summary>
    public (string Usd, string Cost, string Currency) ExportFigures(CostSummary summary) =>
        ExportFigures(summary, EffectiveCurrency, Rate.UsdPerEur, Rate.PerEur(CostCurrencies.Iso(EffectiveCurrency)));

    internal static (string Usd, string Cost, string Currency) ExportFigures(CostSummary summary, CostCurrency currency, double? usdPerEur, double? perEur = null)
    {
        if (!summary.AnyPriced)
            return ("", "", "");

        var (shownCurrency, shown) = CostFormatter.Convert(summary.Usd, currency, usdPerEur, perEur);
        return (UsdForExport(summary), shown.ToString("0.######", CultureInfo.InvariantCulture), CostCurrencies.Iso(shownCurrency));
    }

    /// <summary>The inputs of the figures as they are now; null when the estimate is off or no prices
    /// are loaded. Call it on the thread that owns the settings, then hand it to background work.</summary>
    internal CostSnapshot? Snapshot() =>
        Enabled && !Prices.IsEmpty
            ? new CostSnapshot(Prices.Snapshot(), EffectiveCurrency, Rate.UsdPerEur, _culture(), Rate.PerEur(CostCurrencies.Iso(EffectiveCurrency)))
            : null;

    /// <summary>Called after the switch or the currency changed: open statistics redraw, then whatever
    /// is now needed (the rate after a change to another currency) is loaded in the background.</summary>
    internal void NotifySettingsChanged()
    {
        Changed?.Invoke();
        if (Enabled)
            _ = RefreshAsync();
    }

    /// <summary>Loads what is stale: the price list, and the exchange rates when another currency than the dollar is shown. Does nothing
    /// when the estimate is off or the network is held back. A failed download keeps the old cache and
    /// is tried again after an hour. Safe to call often.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!Enabled || !_networkAllowed() || Interlocked.Exchange(ref _refreshing, 1) == 1)
            return;

        try
        {
            // Download, the megabytes of JSON parse and the cache write run on the pool, whatever thread
            // asked: the caller is usually the UI thread, which must not carry any of it.
            await Task.Run(() => RefreshCoreAsync(ct), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Callers start this without awaiting it; the old prices stay and the next call tries again.
            LogService.Shared.Log("WARN", $"Price refresh failed: {ex.GetType().Name}");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    /// <summary>A failed download is retried after an hour; a clock set back puts the attempt in the
    /// future, which must not hold the retry off until the clock catches up.</summary>
    private static bool RetryDue(DateTimeOffset now, DateTimeOffset attempt) => now < attempt || now - attempt >= RetryAfterFailure;

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        // A download replaced by the older cache arriving late would lose its prices.
        await PricesLoaded;
        var changed = false;
        var now = _now();
        if (Prices.IsStale(now) && RetryDue(now, _priceAttempt))
        {
            _priceAttempt = now;
            var text = await PriceDownloader.FetchTextAsync(
                PriceDownloader.PriceListUrl, PriceDownloader.PriceListHost, PriceDownloader.PriceListMaxBytes, _cacheDirectory, ct, _handler);
            var parsed = text is null ? null : ModelPriceList.Parse(text);
            if (parsed is { Count: > 0 })
            {
                Prices.Replace(parsed, now);
                _priceAttempt = DateTimeOffset.MinValue;
                changed = true;
            }
            else if (text is not null)
            {
                LogService.Shared.Log("WARN", "The downloaded price list held no usable prices; the earlier one stays.");
            }
        }

        if (EffectiveCurrency != CostCurrency.Usd && Rate.IsStale(now) && RetryDue(now, _rateAttempt))
        {
            _rateAttempt = now;
            var xml = await PriceDownloader.FetchTextAsync(
                PriceDownloader.RateUrl, PriceDownloader.RateHost, PriceDownloader.RateMaxBytes, _cacheDirectory, ct, _handler);
            if (xml is not null && EurRate.ParseEcb(xml) is { } rates)
            {
                Rate.Set(rates, now);
                _rateAttempt = DateTimeOffset.MinValue;
                changed = true;
            }
            else if (xml is not null)
            {
                LogService.Shared.Log("WARN", "The downloaded exchange rate file held no usable rate; the earlier one stays.");
            }
        }

        if (changed)
            Changed?.Invoke();

        await RefreshFallbackAsync(ct);
    }

    /// <summary>Loads the second price table when it is stale, but only once the main list has met a
    /// model without a price this run. Does nothing when the estimate is off or the network is held back.
    /// A failed download keeps the old cache and is tried again after an hour.</summary>
    internal async Task RefreshFallbackAsync(CancellationToken ct = default)
    {
        var fallback = Prices.Fallback;
        if (!Enabled || !_networkAllowed() || !fallback.Wanted)
            return;

        var now = _now();
        if (!fallback.IsStale(now) || !RetryDue(now, _fallbackAttempt)
            || Interlocked.Exchange(ref _fallbackRefreshing, 1) == 1)
            return;

        try
        {
            _fallbackAttempt = now;
            var text = await PriceDownloader.FetchTextAsync(
                PriceDownloader.FallbackUrl, PriceDownloader.FallbackHost, PriceDownloader.FallbackMaxBytes, _cacheDirectory, ct, _handler);
            var parsed = text is null ? null : FallbackPriceList.Parse(text);
            if (parsed is { Count: > 0 })
            {
                Prices.ReplaceFallback(parsed, now);
                _fallbackAttempt = DateTimeOffset.MinValue;
                Changed?.Invoke();
            }
            else if (text is not null)
            {
                LogService.Shared.Log("WARN", "The downloaded second price list held no usable prices; the earlier one stays.");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _fallbackRefreshing, 0);
        }
    }
}
