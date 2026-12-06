using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats.Pricing;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AiUsage.Stats;

/// <summary>The plan forecast section: the numbers are computed on a pool thread from the quota
/// history read for the limits section and kept until the records, the history, the plans or the
/// cost inputs change; the cards are drawn from them on the UI thread.</summary>
public sealed partial class StatsViewModel
{
    /// <summary>The account keys of a provider (<c>claude</c>, <c>claude#2</c>) - a seam the window fills
    /// from the settings. Called on a pool thread; a failure falls back to the provider's own key.</summary>
    internal Func<string, IReadOnlyList<string>> AccountKeysOf { get; set; } = id => [id];

    /// <summary>The normalized plan of an account (<c>Max</c>) from the live tiles; null when unknown.
    /// Called on the UI thread.</summary>
    internal Func<string, string?> PlanOf { get; set; } = _ => null;

    /// <summary>One account's quota history of the lookback.</summary>
    private sealed record AccountHistory(string Key, IReadOnlyList<HistoryPoint> Points);

    /// <summary>What a forecast was computed from, and the outcome.</summary>
    private sealed record ForecastState(
        IReadOnlyList<StatsRecord> Records, LimitInputs Inputs, string Signature,
        IReadOnlyDictionary<string, ProviderForecast> Forecasts, StatsCostView Cost);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasForecast))]
    [NotifyPropertyChangedFor(nameof(ShowPlanForecast))]
    private IReadOnlyList<StatsForecastProviderViewModel> forecastProviders = [];

    /// <summary>True when at least one shown provider has a forecast; the section is hidden otherwise.</summary>
    public bool HasForecast => ForecastProviders.Count > 0;

    /// <summary>The provider buttons above the forecast, one per provider with a forecast.</summary>
    public ObservableCollection<StatsForecastButtonViewModel> ForecastButtons { get; } = [];

    /// <summary>The buttons are only worth showing when there is a choice.</summary>
    public bool HasForecastChoice => ForecastButtons.Count > 1;

    /// <summary>With one provider only, a compact name and plan line stands in for the button row.</summary>
    public bool HasSingleForecast => ForecastButtons.Count == 1;

    /// <summary>The forecast key (<c>claude|Max</c>) the user picked in the forecast section; empty until one is
    /// picked, and again once it has no forecast. Kept only while the window is open.</summary>
    private string _pickedForecastProvider = "";

    /// <summary>The provider the forecast section shows: the picked one, else the one provider of the
    /// provider filter, else the first with a forecast. Empty without any forecast.</summary>
    public string SelectedForecastProvider { get; private set; } = "";

    /// <summary>The forecast (provider and plan) the section shows; empty without any forecast.</summary>
    public string SelectedForecastKey { get; private set; } = "";

    /// <summary>The one provider block the forecast section shows; none without a forecast.</summary>
    public IReadOnlyList<StatsForecastProviderViewModel> ShownForecast { get; private set; } = [];

    partial void OnForecastProvidersChanged(IReadOnlyList<StatsForecastProviderViewModel> value) => ResolveForecastProvider();

    private void PickForecastProvider(string key)
    {
        _pickedForecastProvider = key;
        ResolveForecastProvider();
    }

    /// <summary>Settles which provider the forecast section shows and refreshes the buttons and the block.</summary>
    private void ResolveForecastProvider()
    {
        var keys = ForecastProviders.Select(provider => provider.Key).ToList();
        if (!keys.Contains(_pickedForecastProvider))
            _pickedForecastProvider = "";

        SelectedForecastKey = _pickedForecastProvider.Length > 0 ? _pickedForecastProvider
            : _selectedProviders.Count == 1 && ForecastProviders.FirstOrDefault(provider => provider.ProviderId == _selectedProviders[0]) is { } filtered ? filtered.Key
            : keys.FirstOrDefault() ?? "";
        SelectedForecastProvider = ForecastProviders.FirstOrDefault(provider => provider.Key == SelectedForecastKey)?.ProviderId ?? "";
        ShownForecast = [.. ForecastProviders.Where(provider => provider.Key == SelectedForecastKey)];

        if (!ForecastButtons.Select(button => (button.Key, button.Name, button.ToolTipText, BrushColor(button.Brush)))
                .SequenceEqual(ForecastProviders.Select(provider => (provider.Key, provider.ButtonName, provider.OldUntilText, BrushColor(provider.Brush)))))
        {
            ForecastButtons.Clear();
            foreach (var provider in ForecastProviders)
            {
                ForecastButtons.Add(new StatsForecastButtonViewModel(
                    provider.ProviderId, provider.ButtonName, provider.Brush, PickForecastProvider, provider.Plan, provider.Key, !provider.IsCurrent,
                    provider.OldUntilText));
            }
        }

        foreach (var button in ForecastButtons)
        {
            button.Mark(button.Key == SelectedForecastKey);
            button.SetDetail(ForecastProviders.FirstOrDefault(provider => provider.Key == button.Key) is { IsCurrent: true } shown ? shown.Detail : "");
        }

        OnPropertyChanged(nameof(SelectedForecastKey));
        OnPropertyChanged(nameof(SelectedForecastProvider));
        OnPropertyChanged(nameof(ShownForecast));
        OnPropertyChanged(nameof(HasForecastChoice));
        OnPropertyChanged(nameof(HasSingleForecast));
    }

    private static Color? BrushColor(Brush brush) => (brush as SolidColorBrush)?.Color;

    /// <summary>Draws the forecast section again with the colors of the theme that is active now; its
    /// cards and buttons hold their brushes from the moment they were built.</summary>
    internal void RefreshForecastBrushes()
    {
        if (_forecastState is { } state)
            ForecastProviders = BuildForecastProviders(state, LocalizationService.Instance);
    }

    private ForecastState? _forecastState;
    private int _forecastGeneration;
    private Task _forecastRefresh = Task.CompletedTask;

    /// <summary>The forecast computation started by the last limits redraw, for a test to wait on.</summary>
    internal Task ForecastRefreshForTest => _forecastRefresh;

    /// <summary>The quota history of every account of the indexed providers, for the forecast.</summary>
    private Dictionary<string, IReadOnlyList<AccountHistory>> LoadAccountHistory(
        Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<HistoryPoint>> load, DateTimeOffset now,
        Dictionary<string, IReadOnlyList<HistoryPoint>> alreadyLoaded)
    {
        var since = now.AddDays(-StatsTokensPerPercent.LookbackDays);
        var result = new Dictionary<string, IReadOnlyList<AccountHistory>>();
        foreach (var id in ProviderCoverage.IndexedProviderIds)
        {
            IReadOnlyList<string> keys;
            try
            {
                keys = AccountKeysOf(id);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // The settings were changed while they were read; the provider's own history still counts.
                keys = [];
            }

            if (keys.Count == 0)
                keys = [id];
            result[id] = [.. keys.Select(key => new AccountHistory(
                key, key == id && alreadyLoaded.TryGetValue(id, out var held) ? held : load(key, since, now)))];
        }

        return result;
    }

    /// <summary>Draws the forecast section, computing the numbers first when what they depend on changed.</summary>
    private void RefreshForecast(LimitInputs held, LocalizationService loc)
    {
        var cost = new StatsCostView(_cost);
        var plans = held.Accounts.Values.SelectMany(accounts => accounts).ToDictionary(account => account.Key, account => PlanOf(account.Key));
        var signature = string.Join('|', plans.Select(pair => pair.Key + "=" + pair.Value))
            + "|" + cost.Active + "|" + cost.Text(new CostSummary(1000, true, [])) + "|" + _cost?.Prices.FetchedAt + "|" + _cost?.Prices.Fallback.FetchedAt;
        var records = _sourceRecords;
        if (_forecastState is { } state && ReferenceEquals(state.Records, records) && ReferenceEquals(state.Inputs, held) && state.Signature == signature)
        {
            ForecastProviders = BuildForecastProviders(state, loc);
            return;
        }

        var generation = ++_forecastGeneration;
        var previous = _forecastState;
        _forecastRefresh = ComputeForecastAsync(records, held, plans, signature, cost, previous, generation, loc);
    }

    private async Task ComputeForecastAsync(
        IReadOnlyList<StatsRecord> records, LimitInputs held, IReadOnlyDictionary<string, string?> plans, string signature,
        StatsCostView cost, ForecastState? previous, int generation, LocalizationService loc)
    {
        try
        {
            var state = await Task.Run(() =>
            {
                if (previous is not null && ReferenceEquals(previous.Records, records) && previous.Signature == signature
                    && previous.Inputs.SameAccountsAs(held))
                {
                    return previous with { Inputs = held };
                }

                return new ForecastState(records, held, signature, ComputeForecasts(records, held, plans, cost), cost);
            });
            if (generation != _forecastGeneration)
                return;

            _forecastState = state;
            ForecastProviders = BuildForecastProviders(state, loc);
        }
        catch (Exception ex)
        {
            // Nothing awaits this task: a failed computation leaves the section as it was.
            LogService.Shared.LogError($"Stats plan forecast could not be computed ({ex.GetType().Name}): {ex.Message}");
        }
    }

    private static Dictionary<string, ProviderForecast> ComputeForecasts(
        IReadOnlyList<StatsRecord> records, LimitInputs held, IReadOnlyDictionary<string, string?> plans, StatsCostView cost)
    {
        var since = DateOnly.FromDateTime(DateTime.Now.AddDays(-StatsTokensPerPercent.LookbackDays));
        var forecasts = new Dictionary<string, ProviderForecast>();
        Func<IReadOnlyList<StatsRecord>, CostSummary>? pricer = cost.Active ? rows => cost.Sum(rows) : null;
        foreach (var (providerId, accounts) in held.Accounts)
        {
            // Models of another vendor (a tool pointed at a foreign API) were not paid for by this provider's quota.
            var providerRecords = ProviderModelFilter.Own(providerId, records.Where(record => record.Provider == providerId && record.Day >= since));
            if (providerRecords.Count == 0)
                continue;

            var forecastAccounts = accounts.Select(account => new ForecastAccount(account.Key, plans.GetValueOrDefault(account.Key), account.Points)).ToList();
            var currentPlans = forecastAccounts.Select(StatsPlanForecast.CurrentPlanOf).Distinct().ToList();
            // One forecast per plan the accounts have readings for: readings taken on an old plan never mix into the current one.
            foreach (var plan in forecastAccounts.SelectMany(StatsPlanForecast.PlansOf).Distinct())
            {
                var forecast = StatsPlanForecast.BuildForPlan(
                    providerId, forecastAccounts, plan, providerRecords, pricer, DateTimeOffset.Now, TimeZoneInfo.Local);
                if (forecast is null || StatsPlanForecast.IsUselessPastPlan(forecast, currentPlans.Contains(plan)))
                    continue;

                var isCurrent = currentPlans.Contains(plan);
                forecasts[forecast.Key] = forecast with
                {
                    IsCurrent = isCurrent,
                    Verdict = isCurrent ? PlanVerdict.Evaluate(providerId, forecastAccounts, plan, DateTimeOffset.Now) : null,
                };
            }
        }

        return forecasts;
    }

    /// <summary>The forecasts to show, in button order: the plans in use now at their providers' usual places, then the
    /// plans left behind, newest first within a provider.</summary>
    private List<StatsForecastProviderViewModel> BuildForecastProviders(ForecastState state, LocalizationService loc)
    {
        var current = new List<StatsForecastProviderViewModel>();
        var old = new List<StatsForecastProviderViewModel>();
        foreach (var providerId in ProviderCoverage.IndexedProviderIds)
        {
            if (HasProviderFilter && !_selectedProviders.Contains(providerId))
                continue;

            var forecasts = state.Forecasts.Values.Where(forecast => forecast.ProviderId == providerId)
                .OrderByDescending(forecast => forecast.LastReading).ThenBy(forecast => forecast.Plan, StringComparer.Ordinal).ToList();
            var now = forecasts.Where(forecast => forecast.IsCurrent).ToList();
            var left = forecasts.Where(forecast => !forecast.IsCurrent).ToList();
            // Each plan is compared with the provider's other side: a current plan with the newest old one, an old plan with the current one.
            current.AddRange(now.Select(forecast => BuildForecastProvider(forecast, state.Cost, loc, left.FirstOrDefault())));
            old.AddRange(left.Select(forecast => BuildForecastProvider(forecast, state.Cost, loc, now.FirstOrDefault())));
        }

        return [.. current, .. old];
    }

    internal static StatsForecastProviderViewModel BuildForecastProvider(
        ProviderForecast forecast, StatsCostView cost, LocalizationService loc, ProviderForecast? other = null)
    {
        var brush = new SolidColorBrush(ChartPalette.ForProvider(forecast.ProviderId));
        brush.Freeze();
        var rangeNote = loc["Tip.Stats.Forecast"];
        var windows = new List<StatsForecastWindowViewModel>();
        if (forecast.FiveHour is { } fiveHour)
            windows.Add(ForecastWindowCard(fiveHour, loc["Stats.Forecast.Window.FiveHour"], cost, loc, rangeNote, brush));
        if (forecast.Weekly is { } weekly)
            windows.Add(ForecastWindowCard(weekly, loc["Stats.Forecast.Window.Week"], cost, loc, rangeNote, brush));

        var providerName = ProviderDisplayNames.GetValueOrDefault(forecast.ProviderId, forecast.ProviderId);
        var planText = string.Join(" + ", forecast.Plans);
        // The chip names the plan only; the end date of an old plan is the chip's tooltip.
        var oldLabel = "";
        var oldUntil = "";
        if (!forecast.IsCurrent)
        {
            oldLabel = planText.Length > 0 ? $"{providerName} {planText}" : providerName;
            if (forecast.LastReading is { } last)
            {
                oldUntil = loc.Format("Stats.Forecast.OldPlanUntil",
                    DateLabels.WeekdayDayMonthLong(DateOnly.FromDateTime(last.LocalDateTime), loc.DisplayCulture, DateOnly.FromDateTime(DateTime.Now)));
            }
        }

        var vsCurrent = other is null ? "" : CapacityComparison(forecast, other, loc);
        return new StatsForecastProviderViewModel(
            forecast.ProviderId, providerName, brush, planText,
            forecast.AccountCount > 1 ? loc.FormatCount("Stats.Forecast.Accounts", forecast.AccountCount, forecast.AccountCount) : "",
            windows, ForecastMonthCard(forecast, cost, loc, rangeNote, brush, other, vsCurrent), forecast.Key, forecast.Plan, forecast.IsCurrent, oldLabel,
            oldUntil, vsCurrent, VerdictTextOf(forecast.Verdict, loc));
    }

    /// <summary>The sentence of a plan verdict; empty without one.</summary>
    private static string VerdictTextOf(PlanVerdictResult? verdict, LocalizationService loc) => verdict?.Kind switch
    {
        PlanVerdictKind.UpWeekly => loc.Format("Stats.Forecast.Verdict.UpWeekly", verdict.Count, verdict.Total, verdict.OtherPlan),
        PlanVerdictKind.UpFiveHour => loc.Format("Stats.Forecast.Verdict.UpFiveHour", verdict.Count, verdict.OtherPlan),
        PlanVerdictKind.Down => loc.Format("Stats.Forecast.Verdict.Down", FormatLimitPercent(verdict.Highest), verdict.OtherPlan),
        _ => "",
    };

    /// <summary>The capacity sentence of two plans of one provider ("Ultra has 3.2x the capacity of Max"): the plan with more
    /// capacity first, from the week when both have one, else from the 5-hour window. Empty when no window can be compared,
    /// a plan is unnamed or the capacities are within 5 percent.</summary>
    private static string CapacityComparison(ProviderForecast self, ProviderForecast other, LocalizationService loc)
    {
        var selfName = self.Plan ?? string.Join(" + ", self.Plans);
        var otherName = other.Plan ?? string.Join(" + ", other.Plans);
        if (selfName.Length == 0 || otherName.Length == 0)
            return "";

        foreach (var (mine, theirs) in new[] { (self.Weekly, other.Weekly), (self.FiveHour, other.FiveHour) })
        {
            if (mine is { CapacityTokens: > 0 } && theirs is { CapacityTokens: > 0 })
            {
                var ratio = (double)theirs.CapacityTokens / mine.CapacityTokens;
                if (Math.Max(ratio, 1 / ratio) < 1.05)
                    return "";

                var (bigger, smaller) = ratio >= 1 ? (otherName, selfName) : (selfName, otherName);
                return loc.Format("Stats.Forecast.VsCurrent", bigger, Math.Max(ratio, 1 / ratio).ToString("0.0", CultureInfo.CurrentCulture) + "×", smaller);
            }
        }

        return "";
    }

    private static StatsForecastWindowViewModel ForecastWindowCard(
        ForecastWindow window, string caption, StatsCostView cost, LocalizationService loc, string rangeNote, Brush brush)
    {
        if (window.Result.Status == PerPercentStatus.TooFew)
            return new StatsForecastWindowViewModel(caption, false, loc["Stats.Forecast.TooFew"], "", 0, "", "", [], rangeNote, "", brush);

        var api = window.ApiUsdPerWindow is { } usd && Money(cost, usd) is { Length: > 0 } money ? loc.Format("Stats.Forecast.ApiCard", money) : "";
        var average = "";
        var averageFraction = 0.0;
        if (window.Average is { } found)
        {
            // The average is estimated from hours the limit was read for. When a period still cost more per
            // percent than the whole fit, its tokens can exceed the full-window capacity; the line then shows
            // the share of that capacity the tokens make up instead of a smaller measured peak.
            var percent = window.CapacityTokens > 0 && found.AverageTokens > window.CapacityTokens
                ? (double)found.AverageTokens / window.CapacityTokens * 100
                : found.AveragePeak;
            average = loc.Format("Stats.Forecast.AverageLine", ShortenTokens(found.AverageTokens, loc), FormatLimitPercent(percent));
            averageFraction = Math.Clamp(percent / 100, 0, 1);
        }

        // Each bar is what that model alone would fill the window with, so one can exceed the mixed
        // total above; the lengths are relative to the longest of them.
        var models = new List<StatsForecastModelBar>();
        if (window.Result.Status == PerPercentStatus.PerModel && window.Result.Items.Count > 0)
        {
            var longest = window.Result.Items.Max(item => item.TokensPerPercent);
            foreach (var item in window.Result.Items)
            {
                var name = item.IsOther ? loc["Stats.Other"] : item.Model;
                models.Add(new StatsForecastModelBar(
                    $"{name} · {ShortenTokens(item.TokensPerPercent * 100, loc)}",
                    longest > 0 ? (double)item.TokensPerPercent / longest : 0));
            }
        }

        var cached = window.Result.CacheReadPerPercent > 0 ? ShortenTokens(window.Result.CacheReadPerPercent, loc) : "–";
        var lines = new List<string> { loc.FormatCount("Stats.PerPercent.Tip", window.Result.IntervalCount, window.Result.IntervalCount, cached) };
        if (window.UnpricedModels.Count > 0 && CostService.UnpricedLine(new CostSummary(0, true, window.UnpricedModels)) is { } unpriced)
            lines.Add(unpriced);
        lines.Add(rangeNote);
        return new StatsForecastWindowViewModel(
            caption, true, loc.FormatCount("Stats.Forecast.Capacity", window.CapacityTokens, ShortenTokens(window.CapacityTokens, loc)), api,
            averageFraction, average, models.Count > 0 ? loc["Stats.Forecast.ModelsCaption"] : loc["Stats.Forecast.AllModels"], models,
            string.Join('\n', lines), loc["Tip.Stats.Forecast.Average"] + "\n" + rangeNote, brush);
    }

    private static StatsForecastMonthViewModel? ForecastMonthCard(
        ProviderForecast forecast, StatsCostView cost, LocalizationService loc, string rangeNote, Brush brush, ProviderForecast? other = null,
        string compareText = "")
    {
        if (forecast.MonthlyApiUsd is not { } monthly || Money(cost, monthly) is not { Length: > 0 } monthlyText)
            return null;

        // The plan price in the shown currency: in euros what a German customer pays (with VAT), in
        // dollars the advertised dollar price, in any other currency the euro figure converted; a price
        // in another currency is converted at the day's rate. The ratio compares net with net, as the
        // API value carries no VAT either.
        var planText = "";
        var planTip = "";
        string ratio = "";
        var rate = cost.UsdPerEur;
        var currency = cost.Shown;
        var symbol = CostCurrencies.Symbol(currency);
        var whole = CostCurrencies.Decimals(currency) == 0;
        if (forecast.PlanPrices is { Count: > 0 } prices
            && prices.All(price => ShownNet(price, cost) is not null))
        {
            var shown = ShownPrice(prices, cost)!.Value;
            planText = $"{string.Join(" + ", prices.Select(price => price.Plan))} {PlanPriceText(shown, symbol, whole)}";

            var lines = new List<string>();
            foreach (var price in prices.DistinctBy(price => price.Plan))
            {
                var net = ShownNet(price, cost)!.Value;
                lines.Add(loc.Format("Tip.Stats.Forecast.PlanPriceAdvertised", price.Plan,
                    PlanPriceText(price.Amount, price.IsEuro ? "€" : "$"),
                    loc[price.IncludesVat ? "Tip.Stats.Forecast.PlanPriceTaxIncluded" : "Tip.Stats.Forecast.PlanPriceTaxExcluded"]));
                lines.Add(loc.Format("Tip.Stats.Forecast.PlanPriceNetGross",
                    PlanPriceText(net, symbol, whole), PlanPriceText(net * (1 + PlanPrice.GermanVat), symbol, whole)));
                lines.Add(loc.Format("Tip.Stats.Forecast.PlanPriceSource", price.Source, price.CheckedOn.ToString("d", CultureInfo.CurrentCulture)));
            }

            lines.Add(loc["Tip.Stats.Forecast.PlanPriceNote"]);
            if (prices.Any(price => (price.IsEuro ? CostCurrency.Eur : CostCurrency.Usd) != currency))
                lines.Add(loc["Tip.Stats.Forecast.PlanPriceConverted"]);
            planTip = string.Join('\n', lines);

            var planUsd = prices.Sum(price => price.NetUsd(rate)!.Value);
            if (planUsd > 0)
                ratio = (monthly / planUsd).ToString("0.0", CultureInfo.CurrentCulture) + "×";
        }

        // An old plan against the current one: what the current one costs more or less per month, when both prices are known.
        var priceDiff = "";
        var current = forecast.IsCurrent ? null : other;
        if (current is { PlanPrices: { Count: > 0 } currentPrices, Plan.Length: > 0 }
            && forecast.PlanPrices is { Count: > 0 } oldPrices
            && ShownPrice(currentPrices, cost) is { } currentShown && ShownPrice(oldPrices, cost) is { } oldShown
            && Math.Abs(currentShown - oldShown) >= 0.005)
        {
            var difference = PlanPriceText(Math.Abs(currentShown - oldShown), symbol, whole);
            priceDiff = loc.Format(currentShown > oldShown ? "Stats.Forecast.PriceMore" : "Stats.Forecast.PriceLess", current.Plan, difference);
        }

        return new StatsForecastMonthViewModel(
            loc.Format("Stats.Forecast.MonthApi", monthlyText), planText, planTip,
            ratio, ratio.Length > 0 ? loc["Stats.Forecast.RatioCaption"] : "",
            loc["Tip.Stats.Forecast.Month"] + "\n" + rangeNote, brush, priceDiff, compareText);
    }

    /// <summary>The summed monthly price of the plans as the card shows it (with VAT in euros and the currencies
    /// converted from the euro, as advertised in dollars), or null when a rate is missing.</summary>
    private static double? ShownPrice(IReadOnlyList<PlanPrice> prices, StatsCostView cost)
    {
        if (prices.Any(price => ShownNet(price, cost) is null))
            return null;

        return prices.Sum(price => cost.Shown != CostCurrency.Usd
            ? ShownNet(price, cost)!.Value * (1 + PlanPrice.GermanVat)
            : price.IsEuro ? ShownNet(price, cost)!.Value : price.Amount);
    }

    /// <summary>A plan's price without VAT in the shown currency (other currencies through the euro), or null
    /// when it needs a rate and none is known.</summary>
    private static double? ShownNet(PlanPrice price, StatsCostView cost)
    {
        var usdPerEur = cost.UsdPerEur;
        if (cost.Shown == CostCurrency.Usd)
            return !price.IsEuro ? price.Net : usdPerEur is > 0 ? price.Net * usdPerEur.Value : null;

        if (cost.PerEur is not > 0)
            return null;

        if (price.IsEuro)
            return price.Net * cost.PerEur.Value;

        return usdPerEur is > 0 ? price.Net / usdPerEur.Value * cost.PerEur.Value : null;
    }

    /// <summary>A list price as it is published: whole amounts without cents, else with two decimals
    /// (<paramref name="whole"/>: a currency without decimals, always whole).</summary>
    internal static string PlanPriceText(double amount, string symbol, bool whole = false)
    {
        var numbers = (NumberFormatInfo)CultureInfo.CurrentCulture.NumberFormat.Clone();
        numbers.CurrencySymbol = symbol;
        return amount.ToString(whole || Math.Abs(amount - Math.Floor(amount + 0.5)) < 0.005 ? "C0" : "C2", numbers).Replace(' ', '\u00a0');
    }

    /// <summary>A dollar amount in the cost currency without the estimate tilde (the texts carry their own "≈"); empty when costs are off.</summary>
    private static string Money(StatsCostView cost, double usd) =>
        cost.Active ? cost.Text(new CostSummary(usd, true, [])).TrimStart('~') : "";
}
