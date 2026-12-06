using System.Globalization;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Views.Controls;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AiUsage.ViewModels;

/// <summary>The slice of the local token index one window row shows: everything since <paramref
/// name="Start"/>, narrowed to the models containing <paramref name="ModelContains"/> (lower case)
/// when set. Rows with an equal key share one query and one answer.</summary>
internal readonly record struct WindowTokenKey(DateTimeOffset Start, string? ModelContains);

/// <summary>One percentage bar on a tile - the 5-hour window, the weekly
/// window, or an "Other" one a provider adds beyond those two.</summary>
public partial class UsageRowViewModel : ObservableObject
{
    private DateTimeOffset? _resetsAt;

    /// <summary>Length of this window in minutes (see <see cref="WindowLengths.MinutesFor"/>), null when
    /// it is unknown - the other half (next to <see cref="_resetsAt"/>) of what <see cref="PacePercent"/>
    /// is computed from.</summary>
    private int? _windowMinutes;

    /// <summary>Which provider the window belongs to (the real one, never an account key), for the window
    /// length: a Copilot or Cursor window is monthly, a Claude model window weekly.</summary>
    private readonly string _providerId;

    /// <summary>The global "show the time marker" setting. Off keeps <see cref="PacePercent"/> null.</summary>
    private bool _showPace = true;

    /// <summary>The global "say when usage is below the time" setting. Off blanks <see cref="PaceText"/>
    /// for the below case only.</summary>
    private bool _showPaceBelowHint = true;

    /// <summary>The tile's own density, mirrored here only because <see cref="ClockText"/> depends on
    /// it (Full only) - this row never decides its own density, it is always handed in by <see
    /// cref="ProviderTileViewModel"/> through the constructor or <see cref="Update"/>.</summary>
    private TileDensity _density;

    /// <summary>The "now" the clock text was last computed for, so a switch of <see cref="UseShortClock"/>
    /// and the tooltip's full text refer to the same moment as the visible text.</summary>
    private DateTimeOffset _clockNow;

    private bool _useShortClock;

    /// <summary>True on the small tile: <see cref="ClockText"/> then reads "21:15" within 24 hours and
    /// only the short date beyond (<see cref="CountdownFormatter.FormatClockShort(DateTimeOffset?, DateTimeOffset)"/>),
    /// the full text moves to <see cref="MiniTooltipText"/>. Follows the density the tile hands in
    /// (true only for <see cref="TileDensity.Mini"/>) and can be set on its own.</summary>
    public bool UseShortClock
    {
        get => _useShortClock;
        set
        {
            if (_useShortClock == value)
                return;
            _useShortClock = value;
            ClockText = ComputeClockText(_clockNow == default ? DateTimeOffset.Now : _clockNow);
            OnPropertyChanged(nameof(MiniTooltipText));
        }
    }

    public string LabelText { get; private set; }

    /// <summary>The row's raw identity (<see cref="UsageWindow.Label"/>, a resource key or a literal
    /// provider-supplied name), next to the already-localized <see cref="LabelText"/> - <see
    /// cref="Views.MainWindow.TryComputeTraySummary"/> matches a "Label:&lt;label&gt;" tray window
    /// choice against this, since two Other rows share the same <see cref="Kind"/> and can only be
    /// told apart by their label. <see cref="Update"/> moves it along with the window it shows.</summary>
    public string Label { get; private set; }

    /// <summary>When this window resets, null when the provider does not say.</summary>
    public DateTimeOffset? ResetsAt => _resetsAt;

    /// <summary>Raw window kind, next to the already-localized <see cref="LabelText"/> - the tray
    /// tooltip needs "5h"/"7d" as fixed short tokens, not whatever the active
    /// language's full label happens to say. Never reassigned after construction: it is this row's
    /// identity, matched against the incoming window order before an in-place <see cref="Update"/>
    /// is even attempted.</summary>
    public WindowKind Kind { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightLabelText))]
    [NotifyPropertyChangedFor(nameof(PercentText))]
    [NotifyPropertyChangedFor(nameof(AllowanceText))]
    [NotifyPropertyChangedFor(nameof(PaceText))]
    [NotifyPropertyChangedFor(nameof(BarTooltipText))]
    [NotifyPropertyChangedFor(nameof(MiniPercentText))]
    [NotifyPropertyChangedFor(nameof(MiniAccessibleName))]
    private double usedPercent;

    /// <summary>"63 %" - the Mini tile row's own percentage text, rounded through the same <see
    /// cref="StatusTextMap.UsagePercent"/> as <see cref="RightLabelText"/> and the notification
    /// balloon, so a mid-point value never reads one number on the tile and another in the popup.</summary>
    public string MiniPercentText => RoundedPercentText();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightLabelText))]
    [NotifyPropertyChangedFor(nameof(LevelName))]
    [NotifyPropertyChangedFor(nameof(ShowAlertIcon))]
    [NotifyPropertyChangedFor(nameof(BarAccessibleName))]
    [NotifyPropertyChangedFor(nameof(MiniAccessibleName))]
    private UsageLevel level;

    /// <summary>The level in words for a screen reader ("running low", "almost at the limit"),
    /// empty while the window is fine - colour and icon alone must not carry the warning.</summary>
    public string LevelName => Level switch
    {
        UsageLevel.Warn => Loc["Level.WarnName"],
        UsageLevel.Crit => Loc["Level.CritName"],
        _ => "",
    };

    /// <summary>Whether the alert glyph shows: the Warn level only, since Crit carries its own warning
    /// triangle.</summary>
    public bool ShowAlertIcon => Level == UsageLevel.Warn;

    /// <summary>The bar's automation name: the window label, plus the level name once it is not Ok.</summary>
    public string BarAccessibleName => TextCompose.List([LabelText, LevelName]);

    /// <summary>The Mini row's automation name: label and percentage, plus the level name once it is not Ok.</summary>
    public string MiniAccessibleName => TextCompose.List([LabelText, SpokenPercentText, LevelName]);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightLabelText))]
    [NotifyPropertyChangedFor(nameof(DetailText))]
    [NotifyPropertyChangedFor(nameof(MiniTooltipText))]
    private string countdownText = "";

    /// <summary>The reset instant's local wall-clock time ("21:15"/"Mi 21:15"), on top of the bare
    /// relative <see cref="CountdownText"/> - only ever non-empty at <see cref="TileDensity.Full"/>
    /// (the Mini tooltip and the tray balloon both want the short relative text alone, not this).
    /// Recomputed everywhere <see cref="CountdownText"/> is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightLabelText))]
    [NotifyPropertyChangedFor(nameof(DetailText))]
    [NotifyPropertyChangedFor(nameof(MiniTooltipText))]
    private string clockText = "";

    /// <summary>"full in about 2h 5m" - empty whenever <see cref="UsageForecast.TimeToFull"/> has no
    /// confident answer, or the caller decided a forecast does not belong on this row at all (not
    /// Full density, or the provider is stale/silent/failed). Set only through <see
    /// cref="UpdateForecast"/>/<see cref="ClearForecast"/>, never computed here directly - this row
    /// has no access to the chart history or the tile's own density/status.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MiniTooltipText))]
    private string forecastText = "";

    /// <summary>Real token count read alongside this window, or null when the
    /// provider has no local source for it - never a placeholder, the row simply omits the segment.</summary>
    public long? TokenCount { get; private set; }

    /// <summary>The tokens since this window's own last reset, read from the local index and handed
    /// in by the tile; null until answered, and for a row with no <see cref="TokenKey"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InlineTokensText))]
    [NotifyPropertyChangedFor(nameof(InlineTokensToolTip))]
    private long? windowTokens;

    /// <summary>Which slice of the index <see cref="WindowTokens"/> counts; set by the tile, null
    /// when the provider has no local index or the window has no known reset.</summary>
    internal WindowTokenKey? TokenKey { get; set; }

    /// <summary>Whether this row may show the cost of its tokens: the five-hour and weekly windows over
    /// the whole provider, never a per-model window or an "Other" row.</summary>
    internal bool CostEligible => TokenKey is { ModelContains: null } && Kind is WindowKind.FiveHour or WindowKind.Weekly;

    /// <summary>The estimated API value of <see cref="WindowTokens"/> ("~3,10 $"), handed in by the tile
    /// while the tile cost switch is on; empty when off, unpriced or not asked yet, which leaves the
    /// token text as it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InlineTokensText))]
    private string windowCost = "";

    /// <summary>The index slice a window shows, or null: only providers with a local token index
    /// (<see cref="ProviderCoverage.HasLocalTokenData"/>) and only windows with a known reset. The
    /// start is the reset minus the window length (five hours, a week for the weekly window and a
    /// Claude model window when the provider names none). A Claude model window counts only its own
    /// model's tokens, matched by the window's name.</summary>
    internal static WindowTokenKey? TokenKeyFor(UsageWindow window, string providerId)
    {
        if (!ProviderCoverage.HasLocalTokenData(providerId) || window.ResetsAt is not { } resetsAt)
            return null;

        // Only the two main windows and a Claude model window count tokens; any other window kind
        // (a monthly quota, say) has no slice of the index. A label that is one of our own text keys
        // (the reached limit read from the session log) names no model, so it has no slice either.
        string? model = null;
        if (window.Kind == WindowKind.Other)
        {
            if (providerId != StatsIndexer.ClaudeProviderId || window.Label.Length == 0
                || window.Label.StartsWith("Window_", StringComparison.Ordinal))
                return null;
            // The index keeps model ids ("claude-sonnet-4-5"), the window a display name ("Sonnet 4.5").
            model = window.Label.ToLowerInvariant().Replace(' ', '-').Replace('.', '-');
        }

        if (WindowLengths.MinutesFor(window, providerId) is not { } minutes)
            return null;
        // The nearest whole minute: a reset instant that wobbles by seconds between fetches (also
        // across a minute boundary, as an on-the-hour reset does) keeps the same slice, so the
        // figure is not dropped and asked again (the index is hour-grained anyway).
        var start = resetsAt - TimeSpan.FromMinutes(minutes);
        var rounded = start.Ticks + TimeSpan.TicksPerMinute / 2;
        start = new DateTimeOffset(rounded - rounded % TimeSpan.TicksPerMinute, start.Offset);
        return new WindowTokenKey(start, model);
    }

    /// <summary>This window's notification threshold, in percent - null when that window's
    /// notification is switched off in Settings, in which case the bar shows no marker at all.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowThresholdMarker))]
    private double? thresholdPercent;

    /// <summary>The marker only ever shows at Full density: Mini has no bar left to put a
    /// marker on.</summary>
    public bool ShowThresholdMarker => ThresholdPercent is not null && _density == TileDensity.Full;

    /// <summary>Assigns <see cref="_density"/> and, only when it actually changes, raises the
    /// notification for the property that depends on it (<see cref="ShowThresholdMarker"/>) - a plain
    /// field write raises nothing on its own, which left the marker stuck at its old visibility
    /// across a density switch until the row was rebuilt.</summary>
    private void SetDensity(TileDensity density)
    {
        if (density == _density)
            return;
        _density = density;
        UseShortClock = density == TileDensity.Mini;
        OnPropertyChanged(nameof(ShowThresholdMarker));
    }

    /// <summary>Mirrors <see cref="UsageWindow.Allowance"/> for <see cref="AllowanceText"/> - null
    /// when the provider's response carries no used/total denominator.</summary>
    private UsageAllowance? _allowance;

    /// <summary>"42 % of 500 requests used (210 so far)" - the bar's own tooltip once the provider's
    /// response carries a real denominator; empty (no tooltip at all) when it does not, never a
    /// placeholder dash.</summary>
    public string AllowanceText => _allowance is { } allowance
        ? Loc.Format(
            "Window.Allowance",
            StatusTextMap.UsagePercent(UsedPercent),
            allowance.Used.ToString("N0", CultureInfo.CurrentCulture),
            allowance.Total.ToString("N0", CultureInfo.CurrentCulture),
            Loc[allowance.UnitKey])
        : "";

    /// <summary>How far through its window the clock is, in percent (0-100 exclusive), or null when the
    /// window length or the reset instant is unknown or the result falls outside the window (a reset
    /// that already passed). The bar draws it as a tick; usage beyond it means the window is being
    /// used faster than time passes.</summary>
    public double? PacePercent { get; private set; }

    /// <summary>"60 % of the time has passed, usage is ahead of it." - how the used percentage compares
    /// with <see cref="PacePercent"/>; empty when there is no pace.</summary>
    public string PaceText
    {
        get
        {
            if (PacePercent is not { } pace)
                return "";
            var difference = UsedPercent - pace;
            var below = difference < -PaceTolerance;
            if (below && !_showPaceBelowHint)
                return "";
            var key = difference > PaceTolerance ? "Tile.Pace.Above" : below ? "Tile.Pace.Below" : "Tile.Pace.On";
            return Loc.Format(key, StatusTextMap.UsagePercent(pace).ToString(CultureInfo.CurrentCulture));
        }
    }

    /// <summary>Percentage points the usage may sit away from the pace before it counts as ahead or below.</summary>
    private const double PaceTolerance = 3;

    /// <summary>The colored parts of the bar's filled section (see <see cref="WindowShares"/>), set by
    /// the tile from the window's token shares; empty draws the bar in its level color. The bar's
    /// tooltip names each part.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BarTooltipText))]
    [NotifyPropertyChangedFor(nameof(HasBarSegments))]
    private IReadOnlyList<BarSegment> barSegments = [];

    /// <summary>Whether the bar draws its filled part in colored shares instead of the level color.</summary>
    public bool HasBarSegments => BarSegments.Count > 0;

    /// <summary>Replaces the colored parts only when they differ, so the once-a-minute token answer
    /// does not redraw an unchanged bar.</summary>
    internal void SetBarSegments(IReadOnlyList<BarSegment> segments)
    {
        if (!BarSegments.SequenceEqual(segments))
            BarSegments = segments;
    }

    /// <summary>"Opus 4.8 · 62 %" for each colored part of the bar, one line each.</summary>
    private IEnumerable<string> SegmentLines => BarSegments.Select(segment => Loc.Format(
        "Tile.BarSegment",
        segment.Label,
        StatusTextMap.FormatUsagePercent(segment.SharePercent)));

    /// <summary>The bar's tooltip: the allowance line, then the pace line, then one line per colored
    /// part; empty (no tooltip) when all are.</summary>
    public string BarTooltipText => string.Join(
        Environment.NewLine,
        new[] { AllowanceText, PaceText }.Concat(SegmentLines).Append(_ownToolTip?.Invoke() ?? "").Where(line => line.Length > 0));

    // A row that is no usage window (the console's free credit) brings its own label, its own tooltip
    // line and its own forecast wording. Functions, so a language switch reads them anew.
    private Func<string>? _ownLabelText;
    private Func<string>? _ownToolTip;
    private Func<string>? _ownInlineText;
    private string _forecastKey = "Window.ForecastFull";

    /// <summary>Gives this row its own label, tooltip line and forecast wording (see <see cref="_ownLabelText"/>);
    /// its own figure (if any) takes the place of the token figure.</summary>
    internal void SetOwnTexts(Func<string> labelText, Func<string> toolTip, string forecastKey, Func<string>? inlineText = null)
    {
        _ownLabelText = labelText;
        _ownToolTip = toolTip;
        _ownInlineText = inlineText;
        _forecastKey = forecastKey;
        RefreshOwnTexts();
    }

    /// <summary>Raises the own texts again: the figures behind them or the language changed.</summary>
    internal void RefreshOwnTexts()
    {
        if (_ownLabelText is { } label)
        {
            LabelText = label();
            OnPropertyChanged(nameof(LabelText));
            OnPropertyChanged(nameof(BarAccessibleName));
            OnPropertyChanged(nameof(MiniAccessibleName));
        }

        OnPropertyChanged(nameof(InlineTokensText));
        OnPropertyChanged(nameof(InlineTokensToolTip));
        OnPropertyChanged(nameof(BarTooltipText));
    }

    /// <summary>The Mini row's tooltip: the countdown, then the forecast, then the full reset time when the
    /// row only shows the short one; empty lines are dropped and the tooltip stays off while all are empty.</summary>
    public string MiniTooltipText => string.Join(
        Environment.NewLine,
        new[] { CountdownText, ForecastText, FullClockLine }.Where(line => line.Length > 0));

    private string FullClockLine
    {
        get
        {
            if (!_useShortClock || _clockNow == default)
                return "";
            var full = CountdownFormatter.FormatClock(_resetsAt, _clockNow);
            return full == ClockText ? "" : full;
        }
    }

    private double? ComputePacePercent(DateTimeOffset now)
    {
        if (!_showPace || _resetsAt is not { } reset || _windowMinutes is null or <= 0)
            return null;
        var pace = 100 * (1 - (reset - now).TotalMinutes / _windowMinutes.Value);
        return pace is > 0 and < 100 ? pace : null;
    }

    /// <summary>The global time marker switch changed: the marker and its tooltip line appear or go at once.</summary>
    internal void SetShowPace(bool show, DateTimeOffset now)
    {
        _showPace = show;
        UpdatePace(now);
    }

    /// <summary>The below-the-time sentence switch changed: the tooltip line appears or goes at once.</summary>
    internal void SetShowPaceBelowHint(bool show)
    {
        _showPaceBelowHint = show;
        OnPropertyChanged(nameof(PaceText));
        OnPropertyChanged(nameof(BarTooltipText));
    }

    /// <summary>Recomputes <see cref="PacePercent"/> and raises the dependent properties only when the
    /// marker would visibly move (a tenth of a percent), so the once-a-second tick does not churn bindings.</summary>
    private void UpdatePace(DateTimeOffset now)
    {
        var pace = ComputePacePercent(now);
        var sameState = pace is null ? PacePercent is null : PacePercent is { } old && Math.Abs(pace.Value - old) < 0.1;
        if (sameState)
            return;
        PacePercent = pace;
        OnPropertyChanged(nameof(PacePercent));
        OnPropertyChanged(nameof(PaceText));
        OnPropertyChanged(nameof(BarTooltipText));
    }

    /// <summary>"42 %" - the bare rounded percentage in the active language's percent convention.
    /// The first part of <see cref="RightLabelText"/>.</summary>
    public string PercentText => RoundedPercentText();

    /// <summary>"42 % genutzt" - the percentage named as what it is, for the screen reader name only;
    /// the visible text stays the bare number.</summary>
    private string SpokenPercentText => Loc.Format("Window.UsedPercent", StatusTextMap.UsagePercent(UsedPercent).ToString(CultureInfo.CurrentCulture));

    /// <summary>"42 % · resets in 2h 14m" - the percent text itself carries no glyph; colour, plus the
    /// separate warning icon `UsageBar.xaml` shows next to it, carry the Crit warning instead. Token
    /// count and forecast sit beside the window label instead (<see cref="InlineTokensText"/>,
    /// <see cref="ForecastText"/>), so this part never loses the percent or the countdown to make
    /// room for either.</summary>
    public string RightLabelText => DetailText.Length > 0 ? TextCompose.Pair(PercentText, DetailText) : PercentText;

    /// <summary>"resets in 2h 14m · 21:15" - the countdown and the reset clock time, without the
    /// percentage, so the header can set them smaller and greyer than the number. Empty when neither
    /// is known.</summary>
    public string DetailText
    {
        get
        {
            var segments = new List<string>();
            if (CountdownText.Length > 0)
                segments.Add(CountdownText);
            // A row with its own figure beside the label (the free credit's amount) keeps that figure
            // instead of the end date; its tooltip names the date.
            if (ClockText.Length > 0 && _ownInlineText is null)
                segments.Add(ClockText);
            return TextCompose.PairAll(segments);
        }
    }

    /// <summary>"1,8 Mio Token" - the tokens since the window's last reset from the local index, else
    /// the count the provider reported with the window, shortened and in the OS regional number
    /// format. Empty when neither exists, which hides the segment; the exact figure is <see
    /// cref="InlineTokensToolTip"/>.</summary>
    public string InlineTokensText => _ownLabelText is not null
        ? _ownInlineText?.Invoke() ?? ""
        : InlineTokens is { } tokens
            ? WithCost(Loc.FormatCount(
                "Window.TokensInline", tokens,
                StatsAggregator.ShortenTokenCount(tokens, Loc["Number.Thousand"], Loc["Number.Million"], Loc["Number.Billion"])))
            : "";

    // "42k tokens · ~3,10 $": the cost joins the token text, so the row's fit-or-drop rule treats both as one.
    private string WithCost(string tokenText) =>
        WindowCost.Length > 0 && WindowTokens is not null ? TextCompose.Pair(tokenText, WindowCost) : tokenText;

    /// <summary>The exact count behind <see cref="InlineTokensText"/> with what it covers ("since this
    /// window last reset" or "in this window"); empty when the text is.</summary>
    public string InlineTokensToolTip
    {
        get
        {
            if (_ownLabelText is not null || InlineTokens is not { } tokens)
                return "";
            return Loc.FormatCount(WindowTokens is null ? "Window.TokensThisSession" : "Window.TokensSinceReset", tokens, tokens.ToString("N0", CultureInfo.CurrentCulture));
        }
    }

    // From 1 token on; a zero count shows nothing instead of "0 tokens".
    private long? InlineTokens => (WindowTokens ?? TokenCount) is > 0 and var tokens ? tokens : null;

    private string RoundedPercentText() =>
        StatusTextMap.FormatUsagePercent(UsedPercent);

    public UsageRowViewModel(
        UsageWindow window, DateTimeOffset now, TileDensity density = TileDensity.Full, double? thresholdPercent = null,
        string providerId = "", bool showPace = true, bool showPaceBelowHint = true)
    {
        LabelText = StatusTextMap.Resolve(window.Label);
        Label = window.Label;
        Kind = window.Kind;
        _providerId = providerId;
        _showPace = showPace;
        _showPaceBelowHint = showPaceBelowHint;
        _resetsAt = window.ResetsAt;
        _windowMinutes = WindowLengths.MinutesFor(window, providerId);
        _density = density;
        _useShortClock = density == TileDensity.Mini;
        _allowance = window.Allowance;
        PacePercent = ComputePacePercent(now);
        UsedPercent = window.UsedPercent;
        Level = Classify(window.UsedPercent, thresholdPercent, Kind);
        CountdownText = ComputeCountdownText(now);
        ClockText = ComputeClockText(now);
        TokenCount = window.Tokens?.TotalTokens;
        ThresholdPercent = thresholdPercent;
    }

    private static LocalizationService Loc => LocalizationService.Instance;

    /// <summary>Matches the display rounding that shows "100 %" - the row reports itself as at its
    /// limit exactly when the number on screen would already read 100, never at the merely-Crit 95%,
    /// which must look different.</summary>
    internal const double LimitReachedPercent = 99.5;

    private bool IsAtLimit => UsedPercent >= LimitReachedPercent;

    /// <summary>The countdown text is the one place a row is at its limit becomes visible in the
    /// running UI text: once there, it names that state and, when a reset instant is actually known,
    /// also says when the window frees again - a bare "limit reached" with no known reset time would
    /// otherwise look identical to one that will never lift.</summary>
    private string ComputeCountdownText(DateTimeOffset now)
    {
        if (!IsAtLimit)
            return CountdownFormatter.Format(_resetsAt, now);

        var limitText = Loc["State.LimitReached"];
        if (_resetsAt is not { } reset)
            return limitText;

        // The bare duration, not "free again in 45m": at the limit the row already carries the
        // percentage, the state and the wall-clock time of the reset, and the whole line has to fit
        // without anything being cut off - the sentence around the number is what goes.
        return TextCompose.Pair(limitText, CountdownFormatter.FormatElapsed(reset - now));
    }

    /// <summary>Non-empty at every density once a reset instant is known - whether it actually fits
    /// next to the percent value is a layout question now, answered by the tile's own width
    /// (<see cref="Views.Controls.AtLeastWidthConverter"/> on the Mini row), not by the
    /// density this row was handed. Shows through the limit too: the clock is the one segment that
    /// answers "when exactly" regardless of whether the row also names the limit.</summary>
    private string ComputeClockText(DateTimeOffset now)
    {
        _clockNow = now;
        return _useShortClock
            ? CountdownFormatter.FormatClockShort(_resetsAt, now)
            : CountdownFormatter.FormatClock(_resetsAt, now);
    }

    /// <summary>Called once a second by <see cref="ProviderTileViewModel.TickCountdowns"/>, and once
    /// more whenever the tile's own density changes (a density switch is the only other event that
    /// can flip <see cref="ClockText"/> between empty and not, with no new snapshot involved). Both
    /// texts only actually change once a minute (they carry no seconds), so most calls would
    /// otherwise reassign the same string and rebuild <see cref="RightLabelText"/> for nothing -
    /// computed first and assigned only when they differ from what the row already holds.</summary>
    public void RefreshCountdown(DateTimeOffset now, TileDensity density)
    {
        SetDensity(density);
        UpdatePace(now);
        var countdownText = ComputeCountdownText(now);
        if (countdownText != CountdownText)
            CountdownText = countdownText;
        var clockText = ComputeClockText(now);
        if (clockText != ClockText)
            ClockText = clockText;
    }

    /// <summary>Recomputes <see cref="ForecastText"/> from this row's own chart history, using the
    /// reset instant already held in <see cref="_resetsAt"/> - the caller (<see
    /// cref="ProviderTileViewModel.UpdateHistory"/>) decides whether a forecast belongs on this row
    /// at all (density, staleness, silence) and simply does not call this when it does not.</summary>
    internal void UpdateForecast(IReadOnlyList<HistoryChart.ChartPoint> points, DateTimeOffset now, TimeSpan? lookback)
    {
        // A window at its limit has nothing left to forecast; the bar already says the limit is reached.
        var forecast = IsAtLimit ? null : UsageForecast.TimeToFull(points, now, _resetsAt, lookback: lookback);
        ForecastText = forecast is { } duration
            ? Loc.Format(_forecastKey, CountdownFormatter.FormatElapsed(duration))
            : "";
    }

    internal void ClearForecast() => ForecastText = "";

    /// <summary>Reassigns every field the constructor sets, without replacing the instance - keeps
    /// this same row (and any live focus/tooltip inside its bound `UsageBar` visual) across a refresh
    /// whose window kinds did not change. Caller (<see cref="ProviderTileViewModel.Apply"/>) only
    /// calls this once it has already confirmed <paramref name="window"/>.Kind matches <see cref="Kind"/>.</summary>
    /// <returns>The screen reader announcement key when this refresh moved the row up a color level
    /// (see <see cref="AnnouncementKeyFor"/>), otherwise null.</returns>
    internal string? Update(UsageWindow window, DateTimeOffset now, TileDensity density, double? thresholdPercent)
    {
        var previousPercent = UsedPercent;
        // Rows are matched by kind alone, so two "other" rows (one per model) can swap their labels
        // between refreshes - the raw label must follow, or the tray's label choice reads the wrong row.
        Label = window.Label;
        LabelText = StatusTextMap.Resolve(window.Label);
        OnPropertyChanged(nameof(LabelText));
        OnPropertyChanged(nameof(LevelName));
        OnPropertyChanged(nameof(BarAccessibleName));
        OnPropertyChanged(nameof(MiniAccessibleName));
        _resetsAt = window.ResetsAt;
        _windowMinutes = WindowLengths.MinutesFor(window, _providerId);
        SetDensity(density);
        _allowance = window.Allowance;
        PacePercent = ComputePacePercent(now);
        UsedPercent = window.UsedPercent;
        Level = Classify(window.UsedPercent, thresholdPercent, Kind);
        CountdownText = ComputeCountdownText(now);
        ClockText = ComputeClockText(now);
        TokenCount = window.Tokens?.TotalTokens;
        ThresholdPercent = thresholdPercent;
        OnPropertyChanged(nameof(TokenCount));
        // A language switch re-applies the same snapshot: the percent is unchanged, so its own setter
        // raises nothing, yet the texts built around it follow the language.
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(MiniPercentText));
        OnPropertyChanged(nameof(RightLabelText));
        OnPropertyChanged(nameof(InlineTokensText));
        OnPropertyChanged(nameof(InlineTokensToolTip));
        OnPropertyChanged(nameof(AllowanceText));
        OnPropertyChanged(nameof(PacePercent));
        OnPropertyChanged(nameof(PaceText));
        OnPropertyChanged(nameof(BarTooltipText));
        return AnnouncementKeyFor(previousPercent, window.UsedPercent, thresholdPercent, Kind);
    }

    /// <summary>What a screen reader should hear when a window moves from <paramref name="previousPercent"/>
    /// to <paramref name="percent"/>: the resource key of the text for a rise into yellow, red or full,
    /// null for anything else (no change, a fall, a rise inside one level).</summary>
    internal static string? AnnouncementKeyFor(
        double previousPercent, double percent, double? thresholdPercent = null, WindowKind kind = WindowKind.FiveHour)
    {
        if (percent >= LimitReachedPercent && previousPercent < LimitReachedPercent)
            return "A11y.Level.Full";

        // Both with the current threshold: a changed notification value alone never announces a rise.
        var before = Classify(previousPercent, thresholdPercent, kind);
        var after = Classify(percent, thresholdPercent, kind);
        if (after <= before)
            return null;

        return after == UsageLevel.Crit ? "A11y.Level.Critical" : "A11y.Level.Warn";
    }

    /// <summary>The colour boundaries, also shown to the user next to the notification threshold
    /// (a separately configurable value) so "yellow"/"red" never means a hidden number nobody can
    /// see - <c>SettingsViewModel.LevelExplainerText</c> renders both into a sentence.</summary>
    public const double WarnFrom = 60;

    public const double CritFrom = 85;

    /// <summary>The yellow band opens this many points before the notification value.</summary>
    public const double WarnBeforeThreshold = 25;

    /// <summary>0-60% Ok, &gt;60-85% Warn, &gt;85-100% Crit. The chart dots use this fixed scale.</summary>
    public static UsageLevel Classify(double usedPercent) => usedPercent switch
    {
        <= WarnFrom => UsageLevel.Ok,
        <= CritFrom => UsageLevel.Warn,
        _ => UsageLevel.Crit,
    };

    /// <summary>The bar's level. Without an own notification value, or while it still equals the built-in
    /// default for this kind of window (85 for the five-hour window, 75 for the others), the fixed 60/85
    /// scale of <see cref="Classify(double)"/> applies. With an own value the bar turns red from it
    /// and yellow <see cref="WarnBeforeThreshold"/> points before it (from 0 at the lowest; an unused window stays Ok).</summary>
    public static UsageLevel Classify(double usedPercent, double? thresholdPercent, WindowKind kind)
    {
        if (thresholdPercent is not { } threshold || threshold == DefaultThresholdFor(kind))
            return Classify(usedPercent);

        var warnFrom = Math.Max(0, threshold - WarnBeforeThreshold);
        return usedPercent switch
        {
            _ when usedPercent >= threshold => UsageLevel.Crit,
            _ when usedPercent >= warnFrom && usedPercent > 0 => UsageLevel.Warn,
            _ => UsageLevel.Ok,
        };
    }

    private static double DefaultThresholdFor(WindowKind kind) =>
        kind == WindowKind.FiveHour ? AppSettings.DefaultThresholdPercent : AppSettings.DefaultThresholdWeeklyPercent;
}
