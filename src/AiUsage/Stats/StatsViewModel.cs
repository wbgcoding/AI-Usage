using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using AiUsage.Io;
using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Services;
using AiUsage.Stats.Pricing;
using AiUsage.Storage;
using AiUsage.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.Stats;

/// <summary>What the segments of a day or week column stand for.</summary>
public enum StatsColorBy
{
    Provider,
    Model,
    Agent,
}

/// <summary>One stacked series of the chart: its name and the key its color is looked up by (a
/// provider id, <c>model:provider:rank</c> for a model colored like its ring slice, <c>cat:N</c>
/// for the N-th categorical color, or <c>other</c> for the pooled remainder).</summary>
public sealed record ChartSeriesInfo(string Label, string ColorKey);

/// <summary>
/// Everything the statistics window shows: the period selector, the grouping selector (day, week,
/// model, project), the figures bar (total, per-day average, busiest day, change against the
/// previous period), the input/output/cached breakdown line and the chart. Reads
/// straight from <see cref="StatsStore"/> - nothing here writes back to it, so opening this window
/// twice, or leaving it open across a theme switch, never changes what is stored: it remembers
/// nothing of its own.
/// </summary>
public sealed partial class StatsViewModel : ObservableObject
{
    private readonly StatsStore _store;
    private readonly HistoryStore _history;
    private readonly string _projectColorsDirectory;
    private readonly Func<string, string?> _askForSavePath;
    private readonly Action<string> _showMessage;
    private readonly CostService? _cost;

    public ObservableCollection<Choice<string>> RangeChoices { get; } = [];
    public ObservableCollection<Choice<StatsGrouping>> GroupingChoices { get; } = [];
    public ObservableCollection<Choice<StatsColorBy>> ColorByChoices { get; } = [];
    public ObservableCollection<StatsProviderOption> ProviderChoices { get; } = [];

    /// <summary>The row a ComboBox binds <c>SelectedItem</c> to - <see cref="Choice{TValue}"/> itself
    /// carries no such property, only <see cref="Choice{TValue}.IsSelected"/> on each row, so this
    /// reads whichever row that flag is currently true on and, on a set, forwards to the same command
    /// a RadioButton group already calls. <see cref="SetRange"/> raises this property's own change
    /// notification too, so a command invoked some other way never leaves the two representations
    /// disagreeing.</summary>
    public Choice<string>? SelectedRangeChoice
    {
        get => RangeChoices.FirstOrDefault(choice => choice.IsSelected);
        set
        {
            if (value is null)
                return;
            // The custom range is not a period yet: picking it asks for the two dates first.
            if (value.Value == CustomRange)
                RequestCustomRange();
            else
                SetRangeCommand.Execute(value.Value);
        }
    }

    /// <summary>The range value that stands for the two dates the user picked.</summary>
    internal const string CustomRange = "Custom";

    /// <summary>The ranges the stats window offers, in list order: the resource key of each label and
    /// its range value. The export dialog offers the same list.</summary>
    internal static readonly IReadOnlyList<(string LabelKey, string Value)> RangeChoiceKeys =
    [
        ("Chart.Range.Week", "Week"),
        ("Chart.Range.Month", "Month"),
        ("Stats.Range.ThisMonth", "ThisMonth"),
        ("Stats.Range.LastMonth", "LastMonth"),
        ("StatsWindow.Range.TwelveMonths", "Year"),
        ("Chart.Range.All", "All"),
        ("Stats.Range.Custom", CustomRange),
    ];

    /// <summary>Raised when the custom range choice wants its date popup shown.</summary>
    public event EventHandler? CustomRangeRequested;

    /// <summary>Raised once a custom range was applied, so the popup can close.</summary>
    public event EventHandler? CustomRangeApplied;

    /// <summary>The first and last day of the applied custom range.</summary>
    private DateOnly _customFrom;
    private DateOnly _customTo;

    /// <summary>The day the date popup's "from" picker shows.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCustomRangeCommand))]
    private DateTime? customFromDate;

    /// <summary>The day the date popup's "to" picker shows.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCustomRangeCommand))]
    private DateTime? customToDate;

    /// <summary>Fills the popup's pickers (the applied range, or the last 30 days) and asks the window
    /// to show it.</summary>
    internal void RequestCustomRange()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var from = SelectedRange == CustomRange ? _customFrom : RangeStart("Month", today);
        var to = SelectedRange == CustomRange ? _customTo : today;
        CustomFromDate = from.ToDateTime(TimeOnly.MinValue);
        CustomToDate = to.ToDateTime(TimeOnly.MinValue);
        CustomRangeRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The applied custom range, for saving it.</summary>
    internal (DateOnly From, DateOnly To) CustomPeriod => (_customFrom, _customTo);

    /// <summary>Takes up what the window was left on. Anything unknown (a hand-edited or older
    /// settings file) keeps the default; a custom range without both dates counts as unknown. The
    /// records are read once the window loads, so nothing is read here.</summary>
    public void RestoreSelection(
        string? range, string? grouping, string? colorBy, DateOnly? customFrom, DateOnly? customTo, string? provider = null)
    {
        if (customFrom is { } first && customTo is { } last)
        {
            (_customFrom, _customTo) = ClampCustomRange(
                first <= last ? first : last, first <= last ? last : first, DateOnly.FromDateTime(DateTime.Now), EarliestRecordDay());
        }

        if (RangeChoices.Any(choice => choice.Value == range) && (range != CustomRange || (customFrom is not null && customTo is not null)))
            SelectedRange = range!;
        if (Enum.TryParse<StatsGrouping>(grouping, out var parsedGrouping) && Enum.IsDefined(parsedGrouping))
            SelectedGrouping = parsedGrouping;
        if (Enum.TryParse<StatsColorBy>(colorBy, out var parsedColorBy) && Enum.IsDefined(parsedColorBy))
            SelectedColorBy = parsedColorBy;

        if (provider is not null)
            _selectedProviders = StatsProviderSelection.Parse(provider, ProviderCoverage.IndexedProviderIds);

        UpdateCustomChoiceLabel();
        Choice.Select(RangeChoices, SelectedRange);
        Choice.Select(GroupingChoices, SelectedGrouping);
        Choice.Select(ColorByChoices, SelectedColorBy);
        SyncProviderOptions();
        OnPropertyChanged(nameof(SelectedRangeChoice));
        OnPropertyChanged(nameof(SelectedGroupingChoice));
        OnPropertyChanged(nameof(SelectedColorByChoice));
        OnPropertyChanged(nameof(IsStackedByProvider));
        if (_hasRebuildSource)
            RequestRebuild(_sourceRecords);
    }

    /// <summary>Puts the combo back on the range that is really applied - after the date popup was
    /// closed without applying anything.</summary>
    public void ResyncRangeChoice()
    {
        Choice.Select(RangeChoices, SelectedRange);
        OnPropertyChanged(nameof(SelectedRangeChoice));
    }

    private bool CanApplyCustomRange() => CustomFromDate is not null && CustomToDate is not null;

    [RelayCommand(CanExecute = nameof(CanApplyCustomRange))]
    private async Task ApplyCustomRange()
    {
        if (CustomFromDate is not { } from || CustomToDate is not { } to)
            return;

        var first = DateOnly.FromDateTime(from);
        var last = DateOnly.FromDateTime(to);
        await SetCustomRange(first <= last ? first : last, first <= last ? last : first);
        CustomRangeApplied?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies a custom range of the two days, whichever way round they come.</summary>
    internal async Task SetCustomRange(DateOnly from, DateOnly to)
    {
        (_customFrom, _customTo) = ClampCustomRange(from, to, DateOnly.FromDateTime(DateTime.Now), EarliestRecordDay());
        SelectedDay = null;
        SelectedRange = CustomRange;
        UpdateCustomChoiceLabel();
        ResyncRangeChoice();
        await RecomputeForSelectionAsync();
    }

    /// <summary>The custom choice names its dates while it is the applied range, and the plain
    /// "custom range" wording otherwise.</summary>
    private void UpdateCustomChoiceLabel()
    {
        var custom = RangeChoices.FirstOrDefault(choice => choice.Value == CustomRange);
        if (custom is null)
            return;

        custom.Label = SelectedRange == CustomRange
            ? LocalizationService.Instance.Format(
                "Stats.Range.CustomLabel",
                _customFrom.ToString("d", CultureInfo.CurrentCulture), _customTo.ToString("d", CultureInfo.CurrentCulture))
            : LocalizationService.Instance["Stats.Range.Custom"];
    }

    /// <summary>Same bridge as <see cref="SelectedRangeChoice"/>, for the grouping group.</summary>
    public Choice<StatsGrouping>? SelectedGroupingChoice
    {
        get => GroupingChoices.FirstOrDefault(choice => choice.IsSelected);
        set
        {
            if (value is not null)
                SetGroupingCommand.Execute(value.Value);
        }
    }

    /// <summary>Same bridge as <see cref="SelectedRangeChoice"/>, for the color-by group.</summary>
    public Choice<StatsColorBy>? SelectedColorByChoice
    {
        get => ColorByChoices.FirstOrDefault(choice => choice.IsSelected);
        set
        {
            if (value is not null)
                SetColorByCommand.Execute(value.Value);
        }
    }

    [ObservableProperty]
    private string selectedRange = "Week";

    /// <summary>The providers every figure is limited to, in the order of the provider list; empty
    /// for all providers.</summary>
    private List<string> _selectedProviders = [];

    /// <summary>The providers every figure is limited to; empty for all providers.</summary>
    public IReadOnlyList<string> SelectedProviders => _selectedProviders;

    /// <summary>The provider filter as it is remembered between sessions: the ids joined by commas,
    /// empty for all providers.</summary>
    public string SelectedProvider => StatsProviderSelection.Format(_selectedProviders);

    /// <summary>True while some providers, not all, are selected.</summary>
    public bool HasProviderFilter => _selectedProviders.Count > 0;

    /// <summary>Brings the provider pills and the remembered text in line with the selection.</summary>
    private void SyncProviderOptions()
    {
        foreach (var option in ProviderChoices)
            option.SetChecked(StatsProviderSelection.IsActive(_selectedProviders, option.Value));
        OnPropertyChanged(nameof(SelectedProviders));
        OnPropertyChanged(nameof(SelectedProvider));
        OnPropertyChanged(nameof(HasProviderFilter));
    }

    /// <summary>The model (its display name) a click narrowed every figure to; empty for none. Not
    /// remembered between sessions.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModelFilter), nameof(ModelFilterText), nameof(HasAnyFilter))]
    private string selectedModelFilter = "";

    /// <summary>The project (its grouping key) a click narrowed every figure to; empty for none. Not
    /// remembered between sessions.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProjectFilter), nameof(ProjectFilterText), nameof(HasAnyFilter))]
    private string selectedProjectFilter = "";

    public bool HasModelFilter => SelectedModelFilter.Length > 0;

    /// <summary>The PC (its grouping key: <see cref="ThisPcFilterKey"/> for this PC, else the stored label) a click
    /// narrowed every figure to; empty for none. Not remembered between sessions.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMachineFilter), nameof(MachineFilterText), nameof(HasAnyFilter))]
    private string selectedMachineFilter = "";

    public bool HasProjectFilter => SelectedProjectFilter.Length > 0;

    public bool HasMachineFilter => SelectedMachineFilter.Length > 0;

    public bool HasAnyFilter => HasModelFilter || HasProjectFilter || HasMachineFilter;

    /// <summary>The session table's combined "Project / Model" column header.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Bound from XAML, which needs an instance property.")]
    public string SessionProjectModelHeader => LocalizationService.Instance.Format(
        "Format.Pair", LocalizationService.Instance["Stats.Col.Project"], LocalizationService.Instance["Stats.Col.Model"]);

    /// <summary>The filter chip's text, for example "Model: Opus 4.5".</summary>
    public string ModelFilterText => LocalizationService.Instance.Format("Stats.Filter.Model", SelectedModelFilter);

    public string ProjectFilterText => LocalizationService.Instance.Format(
        "Stats.Filter.Project",
        SelectedProjectFilter == NoProjectFilterKey
            ? LocalizationService.Instance["Stats.NoProject"]
            : StatsAggregator.MiddleEllipsis(StatsAggregator.ShortenProjectLabel(SelectedProjectFilter, ProjectNames()), StatsAggregator.ProjectLabelMaxChars));

    /// <summary>The PC filter chip's text, for example "PC: Office".</summary>
    public string MachineFilterText => LocalizationService.Instance.Format(
        "Stats.Filter.Pc", MachineName(SelectedMachineFilter == ThisPcFilterKey ? "" : SelectedMachineFilter));

    /// <summary>What <see cref="SelectedMachineFilter"/> holds for this PC's own records (they carry an empty label): a
    /// value no PC label can have, so the filter keeps matching after the display language changes.</summary>
    internal const string ThisPcFilterKey = StatsAggregator.ThisPcKey;

    /// <summary>What <see cref="SelectedProjectFilter"/> holds for the records that carry no project: a
    /// value no folder can have, so the filter keeps matching after the display language (and with it
    /// the "no project" wording) changes.</summary>
    internal const string NoProjectFilterKey = StatsAggregator.NoProjectKey;

    /// <summary>True while the breakdown chart draws one bar per model or project, so a click on a bar
    /// can filter.</summary>
    [ObservableProperty]
    private bool barsFilterable;

    // What each drawn bar of the breakdown chart narrows to when clicked; null for a bar that names
    // neither a model nor a project (the pooled "other projects" bar).
    private List<(StatsFilterKind Kind, string Key)?> _barTargets = [];

    /// <summary>What the segments of a day or week column stand for.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsModelStack), nameof(IsAgentStack))]
    private StatsColorBy selectedColorBy = StatsColorBy.Provider;

    /// <summary>The series of the stacked chart, in stacking order; empty for the groupings that draw
    /// one plain series.</summary>
    [ObservableProperty]
    private IReadOnlyList<ChartSeriesInfo> chartSeries = [];

    /// <summary>The trailing 7-day mean drawn as a line across the day columns, one entry per
    /// column (the first six empty); empty unless the day grouping spans enough days.</summary>
    [ObservableProperty]
    private IReadOnlyList<double?> chartOverlay = [];

    /// <summary>The shortest day range the average line is drawn for.</summary>
    private const int OverlayMinDays = 14;

    /// <summary>True for the groupings whose colors can be chosen: the stacked day and week columns and
    /// the weekday by hour grid.</summary>
    public bool CanChooseColor => IsStackedByProvider || IsHeatmap;

    /// <summary>True while the stacked columns (or the grid's cells) are split by model.</summary>
    public bool IsModelStack => CanChooseColor && SelectedColorBy == StatsColorBy.Model;

    /// <summary>True while the stacked columns are split into main agent and subagents.</summary>
    public bool IsAgentStack => CanChooseColor && SelectedColorBy == StatsColorBy.Agent;

    /// <summary>The most models a stacked column names on its own; the rest are pooled.</summary>
    private const int MaxStackedModels = 6;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartMaxAxisLabels), nameof(IsHourAxis), nameof(ChartTooltip), nameof(IsHeatmap), nameof(IsBarChart), nameof(CanChooseColor), nameof(IsModelStack), nameof(IsAgentStack), nameof(IsSessionGrouping))]
    private StatsGrouping selectedGrouping = StatsGrouping.Day;

    /// <summary>True when the day grouping draws one column per calendar week instead of one per
    /// day: only for a whole history or a custom range that spans more than a year. Up to 366 days
    /// every day gets its own column, the 12 month range included. The exported rows under the day
    /// grouping stay per day regardless.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartTooltip))]
    private bool isWeeklyPerDay;

    private const int WeeklyPerDayThresholdDays = 366;

    /// <summary>The 24 hours pack into the width the other groupings draw 7-30 columns into, so the
    /// hour grouping keeps a tighter label spacing; every other grouping keeps the control's own
    /// default.</summary>
    public int ChartMaxAxisLabels => SelectedGrouping == StatsGrouping.Hour ? 8 : 10;

    /// <summary>True while the chart draws the 24 hours, which label their axis at fixed hours
    /// instead of by width.</summary>
    public bool IsHourAxis => SelectedGrouping == StatsGrouping.Hour;

    /// <summary>The breakdown section's header tooltip, following the grouping: what one column
    /// stands for. Empty for the groupings whose columns need no explanation.</summary>
    public string ChartTooltip => SelectedGrouping switch
    {
        StatsGrouping.Day => LocalizationService.Instance[IsWeeklyPerDay ? "Tip.Stats.Chart.PerWeek" : "Tip.Stats.Chart.PerDay"],
        StatsGrouping.Week => LocalizationService.Instance["Tip.Stats.Chart.PerWeek"],
        StatsGrouping.Weekday => LocalizationService.Instance["Tip.Stats.Chart.ByWeekday"],
        StatsGrouping.Hour => LocalizationService.Instance["Tip.Stats.Chart.ByHour"],
        StatsGrouping.WeekdayHour => LocalizationService.Instance["Tip.Stats.Chart.ByWeekdayHour"],
        StatsGrouping.Machine => LocalizationService.Instance["Tip.Stats.Chart.ByPc"],
        _ => "",
    };

    /// <summary>True while the chart area shows the weekday by hour grid instead of columns.</summary>
    public bool IsHeatmap => SelectedGrouping == StatsGrouping.WeekdayHour;

    /// <summary>True while the chart area shows columns (the session grouping draws horizontal bars instead).</summary>
    public bool IsBarChart => !IsHeatmap && !IsSessionGrouping;

    /// <summary>True while the breakdown lists sessions: the largest as horizontal bars, all of them in the table.</summary>
    public bool IsSessionGrouping => SelectedGrouping == StatsGrouping.Session;

    /// <summary>The most sessions the bars name; the table lists all of them.</summary>
    private const int MaxSessionBars = 20;

    /// <summary>The largest sessions of the range, as bars.</summary>
    [ObservableProperty]
    private IReadOnlyList<StatsProjectRow> sessionChartRows = [];

    /// <summary>Every session of the range, as table rows.</summary>
    [ObservableProperty]
    private IReadOnlyList<StatsSessionRowViewModel> sessionRows = [];

    /// <summary>The weekday by hour totals, 168 values row by row, the first row being <see
    /// cref="HeatmapFirstDay"/>.</summary>
    [ObservableProperty]
    private IReadOnlyList<long> heatmapValues = [];

    /// <summary>The chosen first day of the week (<see cref="FirstDayOfWeek"/>), the weekday of the grid's first row.</summary>
    [ObservableProperty]
    private DayOfWeek heatmapFirstDay = DayOfWeek.Monday;

    /// <summary>The color key (a <see cref="ChartSeriesInfo.ColorKey"/>) that leads each of the grid's
    /// 168 cells, in the order of <see cref="HeatmapValues"/>; empty for a cell with no tokens, and
    /// empty altogether outside the grid.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> heatmapLeaderKeys = [];

    /// <summary>The second hover line of each grid cell, naming its leader and the leader's share;
    /// empty for a cell with no tokens.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> heatmapLeaderTexts = [];

    /// <summary>The cost lines of each grid cell (the cost and the models without a price), in the order
    /// of <see cref="HeatmapValues"/>; empty for a cell without tokens or while the estimate is off.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> heatmapCostLines = [];

    // The figures bar's own five cards. BusiestDayDateText and the two Change properties are
    // "" / false whenever their underlying figure has nothing to show (an empty period, or - for the
    // change card only - no preceding period to compare against) - shown as an em dash by the view,
    // never a misleading zero. PerActiveDayFigureText follows the same rule for a period with no
    // active days at all.
    [ObservableProperty]
    private string totalFigureText = "";

    // The period's cost estimate beside the token total; empty while no estimate is shown.
    [ObservableProperty]
    private string totalCostText = "";

    [ObservableProperty]
    private string totalCostTooltip = "";

    public bool HasTotalCost => TotalCostText.Length > 0;

    partial void OnTotalCostTextChanged(string value) => OnPropertyChanged(nameof(HasTotalCost));

    // The cost beside the per-day, per-active-day and busiest-day figures; empty while no estimate is shown.
    [ObservableProperty]
    private string perDayCostText = "";

    [ObservableProperty]
    private string perActiveDayCostText = "";

    [ObservableProperty]
    private string busiestDayCostText = "";

    // The "* no price known for ..." line under a card's own tooltip while its cost carries a star;
    // empty when every model of that figure is priced.
    [ObservableProperty]
    private string periodCostNote = "";

    [ObservableProperty]
    private string busiestDayCostNote = "";

    [ObservableProperty]
    private string previousCostNote = "";

    [ObservableProperty]
    private string selectedDayCostNote = "";

    [ObservableProperty]
    private string perDayFigureText = "";

    [ObservableProperty]
    private string perActiveDayFigureText = "";

    [ObservableProperty]
    private string busiestDayFigureText = "";

    [ObservableProperty]
    private string busiestDayDateText = "";

    [ObservableProperty]
    private string changeFigureText = "";

    [ObservableProperty]
    private bool changeIsIncrease;

    [ObservableProperty]
    private bool hasPreviousPeriod;

    /// <summary>The change card's caption: names the previous period's own total when there is a
    /// previous period to compare against, otherwise the plain "vs. previous period".</summary>
    [ObservableProperty]
    private string vsPreviousCaption = "";

    // The figures bar's mini charts all draw from these raw numbers instead of the
    // already-formatted *FigureText strings above, which have long since lost the precision (and,
    // for DailyTotalsSeries, the whole daily shape) a chart needs.
    [ObservableProperty]
    private IReadOnlyList<long> dailyTotalsSeries = [];

    [ObservableProperty]
    private long periodTotalRaw;

    [ObservableProperty]
    private long previousPeriodTotalRaw;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPerActiveDay), nameof(FigureCardColumns))]
    private double activeDayCountRaw;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPerActiveDay), nameof(FigureCardColumns))]
    private double periodDayCountRaw = 1;

    /// <summary>Whether the "per active day" card earns its place: when every day of the period saw
    /// usage it would only repeat the "per day" card.</summary>
    public bool ShowPerActiveDay => ActiveDayCountRaw < PeriodDayCountRaw;

    /// <summary>The figure cards' column count: four, plus the "per active day" card and the subagent
    /// share card whenever they are shown.</summary>
    public int FigureCardColumns => 4 + (ShowPerActiveDay ? 1 : 0) + (HasSubagentShare ? 1 : 0);

    /// <summary>False when the range holds no Claude tokens: the subagent share card is then left out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FigureCardColumns))]
    private bool hasSubagentShare;

    /// <summary>The subagents' share of the Claude tokens in the range, as a percentage text.</summary>
    [ObservableProperty]
    private string subagentShareText = "";

    [ObservableProperty]
    private string subagentShareCaption = "";

    /// <summary>The raw numbers behind the share, for the card's progress bar.</summary>
    [ObservableProperty]
    private double subagentTokensRaw;

    [ObservableProperty]
    private double claudeTokensRaw;

    [ObservableProperty]
    private string activeDaysOfText = "";

    [ObservableProperty]
    private IReadOnlyList<Views.Controls.StatsBarChart.Bar> bars = [];

    /// <summary>The three donut charts.</summary>
    [ObservableProperty]
    private IReadOnlyList<Views.Controls.StatsRingChart.Slice> providerShareSlices = [];

    [ObservableProperty]
    private IReadOnlyList<Views.Controls.StatsRingChart.Slice> modelShareSlices = [];

    /// <summary>The "share per effort level" ring, beside the model ring - <see
    /// cref="Views.Controls.StatsRingChart.Slice.ProviderId"/> carries the raw, un-localized effort
    /// level here (never a real provider id) so the code-behind can resolve a stable brush by it
    /// regardless of which language <see cref="Views.Controls.StatsRingChart.Slice.Label"/> is
    /// currently shown in.</summary>
    [ObservableProperty]
    private IReadOnlyList<Views.Controls.StatsRingChart.Slice> effortShareSlices = [];

    /// <summary>The cache-share bar - always exactly four values, in the fixed order <see
    /// cref="Stats.StatsCacheShareRow.AsValues"/> returns them (new input, cache write, cache read,
    /// output).</summary>
    [ObservableProperty]
    private IReadOnlyList<long> cacheShareValues = [0, 0, 0, 0];

    [ObservableProperty]
    private IReadOnlyList<string> cacheShareLabels = [];

    /// <summary>The hover text of the cache-share bar: tokens and API cost per part. Empty without tokens.</summary>
    [ObservableProperty]
    private string cacheShareTooltip = "";

    /// <summary>The "top projects" panel - already sorted longest first, capped at twelve rows.</summary>
    [ObservableProperty]
    private IReadOnlyList<StatsProjectRow> topProjectRows = [];

    [ObservableProperty]
    private IReadOnlyList<StatsRowViewModel> rows = [];

    [ObservableProperty]
    private IReadOnlyList<StatsProviderRowViewModel> providerRows = [];

    /// <summary>The limits section: the quota windows of each shown provider, with the tokens-per-percent
    /// line under the provider's rows where there is one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLimitRows), nameof(HasNoLimitRows))]
    private IReadOnlyList<StatsLimitGroupViewModel> limitGroups = [];

    public bool HasLimitRows => LimitGroups.Count > 0;

    public bool HasNoLimitRows => LimitGroups.Count == 0;

    /// <summary>The provider buttons above the limits, one per provider with limit rows.</summary>
    public ObservableCollection<StatsForecastButtonViewModel> LimitButtons { get; } = [];

    /// <summary>The buttons are only worth showing when there is a choice.</summary>
    public bool HasLimitChoice => LimitButtons.Count > 1;

    /// <summary>With one provider only, a compact name line stands in for the button row.</summary>
    public bool HasSingleLimitProvider => LimitButtons.Count == 1;

    /// <summary>The provider the user picked in the limits section; empty until one is picked, and
    /// again once it has no rows. Kept only while the window is open.</summary>
    private string _pickedLimitProvider = "";

    /// <summary>The provider whose limit rows the section shows: the picked one, else the one provider
    /// of the provider filter, else the first provider with rows. Empty without any rows.</summary>
    public string SelectedLimitProvider { get; private set; } = "";

    /// <summary>The one provider block the limits section shows; none without rows.</summary>
    public IReadOnlyList<StatsLimitGroupViewModel> ShownLimitGroups { get; private set; } = [];

    private void PickLimitProvider(string providerId)
    {
        _pickedLimitProvider = providerId;
        ResolveLimitProvider();
    }

    partial void OnLimitGroupsChanged(IReadOnlyList<StatsLimitGroupViewModel> value) => ResolveLimitProvider();

    /// <summary>Settles which provider the limits section shows and refreshes the buttons and the block.</summary>
    private void ResolveLimitProvider()
    {
        var ids = LimitGroups.Select(group => group.ProviderId).ToList();
        if (!ids.Contains(_pickedLimitProvider))
            _pickedLimitProvider = "";

        SelectedLimitProvider = _pickedLimitProvider.Length > 0 ? _pickedLimitProvider
            : _selectedProviders.Count == 1 && ids.Contains(_selectedProviders[0]) ? _selectedProviders[0]
            : ids.FirstOrDefault() ?? "";
        ShownLimitGroups = [.. LimitGroups.Where(group => group.ProviderId == SelectedLimitProvider)];

        if (!LimitButtons.Select(button => button.ProviderId).SequenceEqual(ids))
        {
            LimitButtons.Clear();
            foreach (var group in LimitGroups)
            {
                var brush = new System.Windows.Media.SolidColorBrush(ChartPalette.ForProvider(group.ProviderId));
                brush.Freeze();
                LimitButtons.Add(new StatsForecastButtonViewModel(group.ProviderId, group.ProviderName, brush, PickLimitProvider));
            }
        }

        foreach (var button in LimitButtons)
            button.Mark(button.ProviderId == SelectedLimitProvider);

        OnPropertyChanged(nameof(SelectedLimitProvider));
        OnPropertyChanged(nameof(ShownLimitGroups));
        OnPropertyChanged(nameof(HasLimitChoice));
        OnPropertyChanged(nameof(HasSingleLimitProvider));
    }

    /// <summary>Reads one provider's quota history between two moments - a seam so a test can supply points.</summary>
    internal Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyList<HistoryPoint>> LoadHistory { get; set; }

    /// <summary>The account keys whose quota history the export can write (every tile of the main window);
    /// set by the window that owns the tiles, empty for a view model that has none.</summary>
    internal Func<IReadOnlyList<string>> QuotaHistoryAccounts { get; set; } = () => [];

    /// <summary>The names of the other PCs whose token history was imported into the index; set by the
    /// window that owns the settings, empty for a view model that has none.</summary>
    internal Func<IReadOnlyList<string>> ImportedMachineNames { get; set; } = () => [];

    /// <summary>The muted line under the selectors naming the PCs whose history is in the figures.</summary>
    public string ImportedFromText => ImportedMachineNames() is { Count: > 0 } names
        ? LocalizationService.Instance.Format("Stats.ImportedFrom", TextCompose.List(names))
        : "";

    public bool HasImportedFrom => ImportedFromText.Length > 0;

    /// <summary>The name a PC is shown under, from its stored label (empty: this PC); set by the window that
    /// owns the settings, which knows the imported PCs' names.</summary>
    internal Func<string, string> MachineName { get; set; } = TrimRuleText.MachineLabel;

    private static readonly IReadOnlyDictionary<string, string> NoProjectMap = new Dictionary<string, string>();

    /// <summary>The names the user gave projects (key -> shown name); set by the window that owns the settings,
    /// empty for a view model that has none. Display only: the rows keep their project paths.</summary>
    internal Func<IReadOnlyDictionary<string, string>> ProjectNames { get; set; } = () => NoProjectMap;

    /// <summary>The merges the user made by hand (project key -> target path), like <see cref="ProjectNames"/>.</summary>
    internal Func<IReadOnlyDictionary<string, string>> ProjectMerges { get; set; } = () => NoProjectMap;

    /// <summary>The display name of every known provider, from the same list the About page uses
    /// (<see cref="ProviderRegistry.Kinds"/>), never a second, hand-typed copy of the names.
    /// Public rather than internal: StatsWindow.xaml reaches it through <c>x:Static</c>, which only
    /// ever resolves a public static member, even from inside the same assembly.</summary>
    public static readonly IReadOnlyDictionary<string, string> ProviderDisplayNames =
        ProviderRegistry.Kinds.ToDictionary(kind => kind.Id, kind => kind.DisplayName);

    /// <summary>True only for Day/Week grouping - the chart needs two stacked series brushes then,
    /// one per provider, instead of the single series Model/Project grouping draws.</summary>
    public bool IsStackedByProvider => SelectedGrouping is StatsGrouping.Day or StatsGrouping.Week;

    /// <summary>The month grid's own input - every day from the grid's start up to today (local time):
    /// the last twelve months, reaching further back on a window wide enough to show more weeks than
    /// that at the normal cell size. Independent of <see cref="SelectedRange"/> and <see cref="SelectedGrouping"/> alike, each
    /// carrying every provider that contributed to it, largest first.</summary>
    [ObservableProperty]
    private IReadOnlyList<Views.Controls.StatsMonthGrid.DayValue> monthGridDays = [];

    /// <summary>Quantile boundaries of the grid's color scale over the whole recorded history, so
    /// resizing the window (which moves the start) never shifts a day's shade.</summary>
    [ObservableProperty]
    private IReadOnlyList<long> monthGridColorScale = [];

    [ObservableProperty]
    private DateOnly monthGridRangeStart;

    [ObservableProperty]
    private DateOnly monthGridRangeEnd;

    /// <summary>First and last day of the selected period for the grid to emphasise (everything
    /// else draws faded); both null for the whole history and for a period that already covers the
    /// entire grid.</summary>
    [ObservableProperty]
    private DateOnly? monthGridHighlightStart;

    [ObservableProperty]
    private DateOnly? monthGridHighlightEnd;

    /// <summary>Today's own local date - the grid's own future-day cutoff, computed once per
    /// rebuild rather than read from the clock inside the control itself, so the control's own
    /// drawing logic stays pure.</summary>
    [ObservableProperty]
    private DateOnly monthGridToday;

    /// <summary>The month grid's own selection - null for no day picked. Set from <see
    /// cref="ToggleSelectedDay"/>, the handler <see cref="Views.StatsWindow"/> wires to <see
    /// cref="Views.Controls.StatsMonthGrid.DaySelected"/>; also bound back to the grid itself, which
    /// draws the accent outline around whichever day this names.</summary>
    [ObservableProperty]
    private DateOnly? selectedDay;

    public bool HasSelectedDay => SelectedDay is not null;

    [ObservableProperty]
    private string selectedDayHeadText = "";

    /// <summary>The day-detail panel's four charts, largest first except <c>HourBars</c>, which run 0 to 23.</summary>
    public readonly record struct DayDetailView(
        IReadOnlyList<string> ProviderIds,
        IReadOnlyList<long> ProviderValues,
        IReadOnlyList<string> ProviderLabels,
        IReadOnlyList<StatsProjectRow> ModelRows,
        IReadOnlyList<StatsProjectRow> ProjectRows,
        IReadOnlyList<Views.Controls.StatsBarChart.Bar> HourBars)
    {
        public static readonly DayDetailView Empty = new([], [], [], [], [], []);
    }

    [ObservableProperty]
    private DayDetailView selectedDayDetail = DayDetailView.Empty;

    /// <summary>Every stored record, kept for the day detail: the day grid spans the whole year
    /// whatever period is selected, so a day clicked there must not be looked up in the selected
    /// period only (a colored day outside a seven-day period would otherwise show zero tokens).</summary>
    private IReadOnlyList<StatsRecord> _allRecords = [];

    /// <summary>Every stored record before the filters; <see cref="_allRecords"/> is what they let through.</summary>
    private IReadOnlyList<StatsRecord> _sourceRecords = [];
    // The first load can supply a filter's records while its own aggregation is still running.
    private bool _hasRebuildSource;

    // Set when the newest rebuild failed: what is shown no longer matches _sourceRecords, so the next
    // read must rebuild even when its data is unchanged.
    private bool _rebuildFailed;

    /// <summary>True when the selected day has any usage; the detail charts show only then.</summary>
    public bool SelectedDayHasUsage { get; private set; }

    /// <summary>True for a selected day without usage: one plain line replaces the empty charts.</summary>
    public bool SelectedDayIsEmpty => HasSelectedDay && !SelectedDayHasUsage;

    /// <summary>The month grid's own click handler: a second click on the already-selected day clears
    /// the selection again, any other day replaces it - the toggle <see cref="Views.StatsWindow"/>'s
    /// own <c>DaySelected</c> handler forwards every click to.</summary>
    public void ToggleSelectedDay(DateOnly day)
    {
        SelectedDay = SelectedDay == day ? null : day;
    }

    /// <summary>The day-detail box's close button: clears the selection, the same state a second
    /// click on the selected day reaches.</summary>
    [RelayCommand]
    private void CloseDayDetail() => SelectedDay = null;

    /// <summary>A day picked outside this window (the widget's own day grid). Like a click here it
    /// stays through the rebuilds that follow on their own - the first load of a window it just
    /// opened, an index refresh - until the user changes the period, the grouping or the day.</summary>
    public void SelectDay(DateOnly day) => SelectedDay = day;

    partial void OnSelectedDayChanged(DateOnly? value)
    {
        OnPropertyChanged(nameof(HasSelectedDay));
        RebuildSelectedDayDetail();
    }

    /// <summary>Builds the day detail from <see cref="_allRecords"/> - run on a changed selection and
    /// again whenever the records themselves change under an unchanged selection.</summary>
    private void RebuildSelectedDayDetail()
    {
        if (SelectedDay is not { } day)
        {
            SelectedDayHasUsage = false;
            OnPropertyChanged(nameof(SelectedDayHasUsage));
            OnPropertyChanged(nameof(SelectedDayIsEmpty));
            SelectedDayDetail = DayDetailView.Empty;
            SelectedDayHeadText = "";
            SelectedDayCostNote = "";
            return;
        }

        var detail = StatsAggregator.DayDetail(_allRecords, day, LocalizationService.Instance["Stats.NoProject"], CultureInfo.CurrentCulture);
        SelectedDayHasUsage = detail.ByProvider.Sum(slice => slice.Total) > 0;
        OnPropertyChanged(nameof(SelectedDayHasUsage));
        OnPropertyChanged(nameof(SelectedDayIsEmpty));
        var costView = new StatsCostView(_cost);
        var dayRecords = _allRecords.Where(record => record.Day == day).ToList();
        var dayModelCosts = costView.ByKey(dayRecords, record => ModelDisplayNames.Resolve(record.Model));
        var dayProjectCosts = costView.ByKey(dayRecords, record => StatsAggregator.ProjectGroupKey(record.Project), StringComparer.OrdinalIgnoreCase);
        var dayHourCosts = costView.ByKey(dayRecords, record => record.Hour.ToString(CultureInfo.InvariantCulture));
        SelectedDayDetail = new DayDetailView(
            detail.ByProvider.Select(slice => slice.Label).ToList(),
            detail.ByProvider.Select(slice => slice.Total).ToList(),
            detail.ByProvider.Select(slice => ProviderDisplayNames.GetValueOrDefault(slice.Label, slice.Label)).ToList(),
            ToModelRows(detail.ByModel, day, label => costView.LineFor(dayModelCosts, label)),
            ToDayProjectRows(detail.ByProject, day, ProjectColors, ProjectIconPaths, key => costView.LineFor(dayProjectCosts, key), ProjectNames()),
            ToHourBars(detail.ByHour, hour => costView.LineFor(dayHourCosts, hour.ToString(CultureInfo.InvariantCulture))));

        // The day's projects that have no resolved color yet are resolved in the background; the
        // detail is built again once they arrive (see OnProjectColorsChanged).
        _dayProjectKeys = detail.ByProject.Where(slice => !slice.IsPooled).Select(slice => slice.Label).ToList();
        var unrequested = _dayProjectKeys.Where(key => !ProjectColors.ContainsKey(key) && _requestedDayProjectKeys.Add(key)).ToList();
        if (unrequested.Count > 0)
            RefreshProjectColors(TopProjectRows, CurrentBarProjectKeys());

        var loc = LocalizationService.Instance;
        var dayTotal = detail.ByProvider.Sum(slice => slice.Total);
        var dateText = day.ToDateTime(TimeOnly.MinValue).ToString("D", LocalizationService.Instance.DisplayCulture);
        var shortened = StatsAggregator.ShortenTokenCount(dayTotal, loc["Number.Thousand"], loc["Number.Million"], loc["Number.Billion"]);
        var dayCost = costView.Sum(dayRecords);
        var dayCostText = costView.Text(dayCost);
        SelectedDayCostNote = dayCostText.Length > 0 ? CostService.UnpricedLine(dayCost) ?? "" : "";
        SelectedDayHeadText = string.Format(
            CultureInfo.CurrentCulture, loc["Stats.DayDetail.Title"],
            dayCostText.Length > 0
                ? TextCompose.Pair(TextCompose.Pair(dateText, TextCompose.Tokens(shortened, loc["Stats.TokenUnit"], dayTotal)), dayCostText)
                : TextCompose.Pair(dateText, TextCompose.Tokens(shortened, loc["Stats.TokenUnit"], dayTotal)));
    }

    // Bumped by every call, so a slow resolution from an earlier, already-superseded period can
    // never overwrite the rows a later one already put in TopProjectRows - the same "only the
    // newest request wins" guard RecomputeAsync applies to a whole rebuild.
    private int _projectColorGeneration;

    // The project folders of the selected day's detail, resolved together with the period's own so
    // that a newer request never discards the keys of an older one that is still running.
    private IReadOnlyList<string> _dayProjectKeys = [];
    private readonly HashSet<string> _requestedDayProjectKeys = new(StringComparer.OrdinalIgnoreCase);

    private List<string> CurrentBarProjectKeys() => SelectedGrouping == StatsGrouping.Project
        ? Bars.Select(bar => bar.ColorProviderId).Where(key => key.Length > 0 && key != OtherProjectsColorKey && key != NoProjectFilterKey).ToList()
        : [];

    partial void OnProjectColorsChanged(IReadOnlyDictionary<string, System.Windows.Media.Color> value)
    {
        if (SelectedDay is not null)
            RebuildSelectedDayDetail();
    }

    /// <summary>Resolves and merges each row's own <see cref="StatsProjectRow.Color"/>/<see
    /// cref="StatsProjectRow.IconPath"/> in the background, off this method's own caller's thread -
    /// <see cref="ProjectColorResolver"/> walks folders and decodes icon files, neither of which
    /// belongs on the thread that also has to keep the window drawing. <see cref="TopProjectRows"/>
    /// itself is set synchronously beforehand with every other field already filled in, so the panel
    /// never waits on this before showing anything - it just redraws a second time, in color, once
    /// this finishes.</summary>
    private void RefreshProjectColors(IReadOnlyList<StatsProjectRow> rows, IReadOnlyList<string> barProjects) =>
        LastProjectColorRefresh = RefreshProjectColorsAsync(rows, barProjects);

    /// <summary>The newest background color request, so a test can wait for it.</summary>
    internal Task LastProjectColorRefresh { get; private set; } = Task.CompletedTask;

    /// <summary>Test seam for the folder walk behind the project colors.</summary>
    internal Func<IReadOnlyList<string>, string, IReadOnlyDictionary<string, ProjectColorInfo>> ProjectColorResolve { get; init; } =
        ProjectColorResolver.ResolveAll;

    /// <summary>Each project folder's own color, the same one its "top projects" row shows - the
    /// project grouping's bars look their color up here, so a project never has two colors on this
    /// window. Filled in the background by <see cref="RefreshProjectColorsAsync"/>; a project not
    /// in here yet draws in a fallback hue until it is.</summary>
    [ObservableProperty]
    private IReadOnlyDictionary<string, System.Windows.Media.Color> projectColors = new Dictionary<string, System.Windows.Media.Color>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The icon file of each project folder that has one, keyed like <see cref="ProjectColors"/>
    /// (case-insensitive), so the day detail shows the same icon as the top projects. Set just before
    /// <see cref="ProjectColors"/>, whose change rebuilds the day detail.</summary>
    internal IReadOnlyDictionary<string, string> ProjectIconPaths { get; private set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private const string ProjectColorsFileName = ProjectColorResolver.CacheFileName;

    /// <summary>Where the project color cache lives: the machine-local cache folder, or the folder of a
    /// store that is pinned to one (a test).</summary>
    internal static string ProjectColorsDirectoryFor(string? fixedDirectory) => fixedDirectory ?? StartupProfile.CacheDirectory;

    /// <summary>The project color cache lists local folder paths, so it lives in the machine-local cache
    /// folder. A copy an earlier version kept in the roaming data folder moves there once; a file
    /// already in the cache wins and the old one is just removed. Best effort, never throws.</summary>
    internal static void MoveLegacyProjectColors(string legacyPath, string cachePath)
    {
        try
        {
            if (!File.Exists(legacyPath))
                return;

            if (File.Exists(cachePath))
            {
                File.Delete(legacyPath);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            File.Move(legacyPath, cachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The cache is rebuilt from the folders themselves.
        }
    }

    /// <summary>The actual work behind <see cref="RefreshProjectColors"/> - a plain <c>await</c>
    /// rather than <see cref="TaskScheduler.FromCurrentSynchronizationContext"/>, since the latter
    /// throws outright on any thread with no real <see cref="SynchronizationContext"/> installed (a
    /// unit test's own thread, most of the time) - <c>await</c> degrades gracefully there instead,
    /// simply resuming on a thread pool thread, while still marshalling back to the window's own UI
    /// thread in the real, running app.</summary>
    private async Task RefreshProjectColorsAsync(IReadOnlyList<StatsProjectRow> rows, IReadOnlyList<string> barProjects)
    {
        var generation = ++_projectColorGeneration;
        var dayKeys = _dayProjectKeys;
        var folders = rows.Where(row => !row.IsNoProject).Select(row => row.FullPath).Concat(barProjects).Concat(dayKeys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count == 0)
            return;

        var cacheFilePath = Path.Combine(_projectColorsDirectory, ProjectColorsFileName);
        var legacyFilePath = Path.Combine(AppPaths.DataDirectory, ProjectColorsFileName);
        IReadOnlyDictionary<string, ProjectColorInfo> resolved;
        try
        {
            resolved = await Task.Run(() =>
            {
                MoveLegacyProjectColors(legacyFilePath, cacheFilePath);
                return ProjectColorResolve(folders, cacheFilePath);
            });
        }
        catch (Exception ex)
        {
            LogService.Shared.Log("WARN", $"Project colors could not be resolved ({ex.GetType().Name}).");
            // Nothing arrived for the day's projects: they are asked for again the next time that day is shown.
            _requestedDayProjectKeys.ExceptWith(dayKeys);
            return;
        }

        if (generation != _projectColorGeneration)
        {
            // A newer request may not have covered this day's projects; let them be asked for again.
            _requestedDayProjectKeys.ExceptWith(dayKeys);
            return;
        }

        // One answer per project however its folder is spelled, so both views share color and icon.
        var byFolder = new Dictionary<string, ProjectColorInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, info) in resolved)
            byFolder[folder] = info;

        TopProjectRows = TopProjectRows
            .Select(row => byFolder.TryGetValue(row.FullPath, out var info)
                ? row with { Color = info.Color, IconPath = info.IconPath }
                : row)
            .ToList();

        var colors = new Dictionary<string, System.Windows.Media.Color>(ProjectColors, StringComparer.OrdinalIgnoreCase);
        var icons = new Dictionary<string, string>(ProjectIconPaths, StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, info) in byFolder)
        {
            colors[folder] = info.Color;
            if (info.IconPath is not null)
                icons[folder] = info.IconPath;
            else
                icons.Remove(folder);
        }

        ProjectIconPaths = icons;
        ProjectColors = colors;
    }

    /// <summary>The day-detail model slices recast as "top projects"-style rows - the day fills both
    /// <see cref="StatsProjectRow.FirstActivity"/> and <see cref="StatsProjectRow.LastActivity"/>
    /// since a single day's own breakdown has no real range to show, only the model's own share of
    /// that one day. Each model takes the color the model ring gives it: its provider's color, lighter
    /// by its rank among that provider's models in this list.</summary>
    private static List<StatsProjectRow> ToModelRows(IReadOnlyList<StatsShareSlice> slices, DateOnly day, Func<string, string?>? costLineOf = null)
    {
        var rankByProvider = new Dictionary<string, int>();
        return slices
            .Select(slice =>
            {
                var row = new StatsProjectRow(slice.Label, slice.Label, slice.Total, slice.Percent, day, day, CostLine: costLineOf?.Invoke(slice.Label));
                if (string.IsNullOrEmpty(slice.ProviderId))
                    return row;

                var rank = rankByProvider.GetValueOrDefault(slice.ProviderId);
                rankByProvider[slice.ProviderId] = rank + 1;
                return row with { Color = ChartPalette.ForModel(slice.ProviderId, rank) };
            })
            .ToList();
    }

    /// <summary>The day-detail project slices as rows, in the project's own color from <paramref
    /// name="projectColors"/> (the one its other panels show), or the fallback hue the project chart
    /// uses until that color is resolved, with its icon from <paramref name="projectIcons"/>.</summary>
    internal static List<StatsProjectRow> ToDayProjectRows(
        IReadOnlyList<StatsShareSlice> slices, DateOnly day, IReadOnlyDictionary<string, System.Windows.Media.Color> projectColors,
        IReadOnlyDictionary<string, string> projectIcons, Func<string, string?>? costLineOf = null,
        IReadOnlyDictionary<string, string>? names = null) =>
        slices
            .Select(slice =>
            {
                var shortened = slice.IsPooled
                    ? slice.Label
                    : StatsAggregator.MiddleEllipsis(StatsAggregator.ShortenProjectLabel(slice.Label, names), StatsAggregator.ProjectLabelMaxChars);
                var color = !slice.IsPooled && projectColors.TryGetValue(slice.Label, out var resolved) && resolved != default
                    ? resolved
                    : ChartPalette.ForProvider(slice.Label);
                var icon = !slice.IsPooled && projectIcons.TryGetValue(slice.Label, out var iconPath) ? iconPath : null;
                return new StatsProjectRow(shortened, slice.Label, slice.Total, slice.Percent, day, day, Color: color, IconPath: icon, IsNoProject: slice.IsPooled,
                    CostLine: costLineOf?.Invoke(slice.IsPooled ? StatsAggregator.NoProjectKey : slice.Label));
            })
            .ToList();

    /// <summary>The day-detail hour chart's own bars, re-sorted from <see
    /// cref="StatsAggregator.DayDetail"/>'s size-descending <c>ByHour</c> back into chronological
    /// order by each slice's hour number, whatever the culture's label looks like; every one of the 24 hours is always present (an unused one
    /// summing to zero) once the day has any record at all.</summary>
    private static List<Views.Controls.StatsBarChart.Bar> ToHourBars(IReadOnlyList<StatsShareSlice> byHour, Func<int, string?>? costLineOf = null) =>
        byHour
            .OrderBy(slice => slice.Hour)
            .Select(slice => new Views.Controls.StatsBarChart.Bar(slice.Label, [slice.Total], ExtraTooltipLine: costLineOf?.Invoke(slice.Hour)))
            .ToList();

    public StatsViewModel(
        StatsStore store, Func<string, string?>? askForSavePath = null, Action<string>? showMessage = null, HistoryStore? history = null,
        CostService? cost = null)
    {
        _store = store;
        _cost = cost;
        if (cost is not null)
        {
            // The service raises its change on a background thread; the rebuild belongs to the window's own.
            var context = SynchronizationContext.Current;
            _costChanged = () =>
            {
                if (context is null)
                    RefreshCost();
                else
                    context.Post(_ => _ = RefreshCostAsync(), null);
            };
            cost.Changed += _costChanged;
        }

        _history = history ?? (store.FixedDirectory is { } directory ? new HistoryStore(directory, now: null) : new HistoryStore());
        _projectColorsDirectory = ProjectColorsDirectoryFor(store.FixedDirectory);
        LoadHistory = (providerId, from, to) => _history.Load(providerId, from, to);
        LoadRecords = () => StatsDataSnapshot.LoadRecords(_store);
        LoadSessions = _store.LoadSessions;
        BuildAliases = ProjectAliasResolver.Build;
        _askForSavePath = askForSavePath ?? CsvSaveDialog.Show;
        _showMessage = showMessage ?? (message => Views.ConfirmWindow.ShowInfo(null, message));

        foreach (var (labelKey, value) in RangeChoiceKeys)
            RangeChoices.Add(new Choice<string>(labelKey, value));
        Choice.Select(RangeChoices, SelectedRange);

        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByDay", StatsGrouping.Day));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByWeek", StatsGrouping.Week));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByWeekday", StatsGrouping.Weekday));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByHour", StatsGrouping.Hour));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByWeekdayHour", StatsGrouping.WeekdayHour));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByModel", StatsGrouping.Model));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByProject", StatsGrouping.Project));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.BySession", StatsGrouping.Session));
        GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByEffort", StatsGrouping.Effort));
        Choice.Select(GroupingChoices, SelectedGrouping);

        ColorByChoices.Add(new Choice<StatsColorBy>("Stats.ColorBy.Provider", StatsColorBy.Provider));
        ColorByChoices.Add(new Choice<StatsColorBy>("Stats.ColorBy.Model", StatsColorBy.Model));
        ColorByChoices.Add(new Choice<StatsColorBy>("Stats.ColorBy.Agent", StatsColorBy.Agent));
        Choice.Select(ColorByChoices, SelectedColorBy);

        foreach (var id in ProviderCoverage.IndexedProviderIds)
            ProviderChoices.Add(new StatsProviderOption(id, ProviderDisplayNames.GetValueOrDefault(id, id)));
        SyncProviderOptions();

        // Nothing is read here: the window loads once it is shown (see StatsWindow), so opening it
        // never waits on the database.
        IsLoading = true;
    }

    /// <summary>True while the records for a newly picked period are still being read. Everything
    /// before the first await runs on the caller's own thread, so the selector and the busy flag are
    /// both already set by the time the command hands control back - only the read itself waits.</summary>
    [ObservableProperty]
    private bool isLoading;

    [RelayCommand]
    private async Task SetRange(string range)
    {
        if (range == SelectedRange)
            return;
        SelectedDay = null;
        SelectedRange = range;
        UpdateCustomChoiceLabel();
        Choice.Select(RangeChoices, SelectedRange);
        OnPropertyChanged(nameof(SelectedRangeChoice));
        await RecomputeForSelectionAsync();
    }

    [RelayCommand]
    private async Task SetGrouping(StatsGrouping grouping)
    {
        if (grouping == SelectedGrouping)
            return;
        SelectedDay = null;
        SelectedGrouping = grouping;
        Choice.Select(GroupingChoices, SelectedGrouping);
        OnPropertyChanged(nameof(SelectedGroupingChoice));
        OnPropertyChanged(nameof(IsStackedByProvider));
        await RecomputeForSelectionAsync();
    }

    /// <summary>Switches what the stacked columns stand for. The records are already in memory, so
    /// the chart is rebuilt from them without another read.</summary>
    [RelayCommand]
    private void SetColorBy(StatsColorBy colorBy)
    {
        if (colorBy == SelectedColorBy)
            return;
        SelectedColorBy = colorBy;
        Choice.Select(ColorByChoices, SelectedColorBy);
        OnPropertyChanged(nameof(SelectedColorByChoice));
        if (_hasRebuildSource)
            RequestRebuild(_sourceRecords);
    }

    /// <summary>Limits every figure to exactly the given provider (a stored selection text is
    /// accepted too), or back to all of them with an empty id. The records are already in memory,
    /// so everything is rebuilt from them.</summary>
    [RelayCommand]
    private void SetProvider(string provider) =>
        ApplyProviderSelection(StatsProviderSelection.Parse(provider, ProviderCoverage.IndexedProviderIds));

    /// <summary>A click on one provider pill (see <see cref="StatsProviderSelection.Toggle"/>).</summary>
    [RelayCommand]
    private void ToggleProvider(string provider) =>
        ApplyProviderSelection(StatsProviderSelection.Toggle(_selectedProviders, provider, [.. ProviderChoices.Select(option => option.Value)]));

    private void ApplyProviderSelection(List<string> selection)
    {
        var changed = !selection.SequenceEqual(_selectedProviders);
        _selectedProviders = selection;
        SyncProviderOptions();
        if (changed && _hasRebuildSource)
            RequestRebuild(_sourceRecords);
    }

    /// <summary>Keeps the sessions the active filters let through.</summary>
    private IReadOnlyList<StatsSessionRecord> ApplyFilters(IReadOnlyList<StatsSessionRecord> all) => CurrentFilter().Apply(Merged(all));

    private RowFilter CurrentFilter() => new([.. _selectedProviders], SelectedModelFilter, SelectedProjectFilter, SelectedMachineFilter);

    private bool MatchesProject(string project) => RowFilter.MatchesProject(project, SelectedProjectFilter);

    /// <summary>A click on a model or a project: narrows every figure to it, or lifts that filter
    /// when it is already the one applied.</summary>
    public void ToggleFilter(StatsFilterKind kind, string key)
    {
        if (key.Length == 0)
            return;

        switch (kind)
        {
            case StatsFilterKind.Model:
                SelectedModelFilter = SelectedModelFilter == key ? "" : key;
                break;
            case StatsFilterKind.Project:
                SelectedProjectFilter = string.Equals(SelectedProjectFilter, key, StringComparison.OrdinalIgnoreCase) ? "" : key;
                break;
            case StatsFilterKind.Machine:
                SelectedMachineFilter = SelectedMachineFilter == key ? "" : key;
                break;
            default:
                return;
        }

        if (_hasRebuildSource)
            RequestRebuild(_sourceRecords);
    }

    /// <summary>A click on bar <paramref name="index"/> of the breakdown chart.</summary>
    public void ActivateBar(int index)
    {
        if (index >= 0 && index < _barTargets.Count && _barTargets[index] is { } target)
            ToggleFilter(target.Kind, target.Key);
    }

    /// <summary>A click on slice <paramref name="index"/> of the model ring; the pooled "other" slice
    /// names no model and does nothing.</summary>
    public void ActivateModelSlice(int index)
    {
        if (index < 0 || index >= ModelShareSlices.Count)
            return;

        var slice = ModelShareSlices[index];
        // Every real model slice names the provider it belongs to; the pooled one names none.
        if (slice.ProviderId.Length > 0)
            ToggleFilter(StatsFilterKind.Model, slice.Label);
    }

    /// <summary>A click on row <paramref name="index"/> of the top projects panel.</summary>
    public void ActivateTopProject(int index)
    {
        if (index >= 0 && index < TopProjectRows.Count)
            ToggleFilter(StatsFilterKind.Project, TopProjectRows[index].IsNoProject ? NoProjectFilterKey : TopProjectRows[index].FullPath);
    }

    [RelayCommand]
    private void ClearModelFilter() => ToggleFilter(StatsFilterKind.Model, SelectedModelFilter);

    [RelayCommand]
    private void ClearProjectFilter() => ToggleFilter(StatsFilterKind.Project, SelectedProjectFilter);

    [RelayCommand]
    private void ClearMachineFilter() => ToggleFilter(StatsFilterKind.Machine, SelectedMachineFilter);

    // Every run takes the next number; only the newest run may publish its result or clear
    // IsLoading, so two overlapping runs can never leave the older one's data on screen.
    private int _recomputeGeneration;

    /// <summary>How long a run must take before <see cref="IsLoading"/> turns on, so a quick rebuild
    /// never flashes the "loading" state.</summary>
    internal TimeSpan LoadingDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Reads and resolves every stored record - a seam so a test can slow a run down.</summary>
    internal Func<IReadOnlyList<StatsRecord>> LoadRecords { get; set; }

    /// <summary>Reads every stored session - a seam like <see cref="LoadRecords"/>.</summary>
    internal Func<IReadOnlyList<StatsSessionRecord>> LoadSessions { get; set; }

    /// <summary>Works out which project paths are one moved project - a seam like <see cref="LoadRecords"/>;
    /// the default looks at the file system, so it runs on the load thread.</summary>
    internal Func<IReadOnlyList<StatsRecord>, IReadOnlyList<StatsSessionRecord>, ProjectAliases> BuildAliases { get; set; }

    /// <summary>The moved projects of the data on screen: the automatic ones with the user's own merges on top.</summary>
    internal ProjectAliases Aliases { get; private set; } = ProjectAliases.None;

    private ProjectAliases _automaticAliases = ProjectAliases.None;

    /// <summary>Takes the automatically found moved projects and lays the user's own merges over them.</summary>
    private void SetAliases(ProjectAliases automatic)
    {
        _automaticAliases = automatic;
        Aliases = automatic.WithManual(ProjectMerges());
        _aliasedFrom = null;
        _aliasedSessionsFrom = null;
    }

    private IReadOnlyList<StatsRecord>? _aliasedFrom;
    private IReadOnlyList<StatsRecord> _aliased = [];
    private IReadOnlyList<StatsSessionRecord>? _aliasedSessionsFrom;
    private IReadOnlyList<StatsSessionRecord> _aliasedSessions = [];

    /// <summary>The records with moved projects merged; the raw list when nothing moved. Kept for the
    /// list it was built from, so a rebuild without a reload does not copy every row again.</summary>
    private IReadOnlyList<StatsRecord> Merged(IReadOnlyList<StatsRecord> records)
    {
        if (Aliases.IsEmpty)
            return records;

        if (!ReferenceEquals(_aliasedFrom, records))
        {
            _aliased = Aliases.Apply(records);
            _aliasedFrom = records;
        }

        return _aliased;
    }

    private IReadOnlyList<StatsSessionRecord> Merged(IReadOnlyList<StatsSessionRecord> sessions)
    {
        if (Aliases.IsEmpty)
            return sessions;

        if (!ReferenceEquals(_aliasedSessionsFrom, sessions))
        {
            _aliasedSessions = Aliases.Apply(sessions);
            _aliasedSessionsFrom = sessions;
        }

        return _aliasedSessions;
    }

    /// <summary>The prepared data to open with, if the indexer has some (the window wires its service
    /// in); null means the window has to read the store itself.</summary>
    internal Func<StatsDataSnapshot?> TakeSnapshot { get; set; } = () => null;

    /// <summary>Fills the window from the first snapshot and schedules a rebuild for changed data.
    /// Returns false when the window needs to read the store.</summary>
    public bool TryShowSnapshot()
    {
        if (TakeSnapshot() is not { } snapshot)
            return false;

        if ((_rebuildFailed || !ReferenceEquals(snapshot, _shownSnapshot))
            && !(RecordsLoaded && MatchesShown(snapshot.Records, snapshot.Sessions)))
        {
            _allSessions = snapshot.Sessions;
            // A store read already under way started before this data and must not put older rows back.
            _recomputeGeneration++;
            SetAliases(snapshot.Aliases ?? ProjectAliases.None);
            // The first offscreen layout measures the populated charts as soon as this method returns.
            if (RecordsLoaded)
                RequestRebuild(snapshot.Records);
            else
                RecomputeFrom(snapshot.Records);
        }

        _shownSnapshot = snapshot;
        RecordsLoaded = true;
        IsLoading = false;
        return true;
    }

    private StatsDataSnapshot? _shownSnapshot;

    /// <summary>Every stored session, kept from the last load for the session grouping.</summary>
    private IReadOnlyList<StatsSessionRecord> _allSessions = [];

    /// <summary>A period or grouping pick: the records are already in memory once a load has finished
    /// (only a window open or an index update changes them), so the rebuild reuses them instead of
    /// reading the whole store again. Before that first load it is the normal read.</summary>
    private async Task RecomputeForSelectionAsync()
    {
        if (!RecordsLoaded)
        {
            await RecomputeAsync();
            return;
        }

        var rebuild = BeginRebuildRequest();

        var source = _sourceRecords;
        var (from, to) = LimitPeriod(SelectedRange, _customFrom, _customTo, source);
        if (HeldFor(from, to) is { } held && IsFresh(held))
        {
            await RecomputeFromAsync(source, rebuild);
            return;
        }

        // A period the quota history was not read for yet (or not lately): read it on a pool thread
        // first. A pick, an index snapshot or any rebuild that follows supersedes this load.
        var generation = ++_selectionGeneration;
        var inputs = await Task.Run(() => LoadLimitInputs(from, to));
        if (generation == _selectionGeneration && ReferenceEquals(source, _sourceRecords))
            await RecomputeFromAsync(source, rebuild, inputs);
    }

    // Bumped by every selection change and every rebuild (which is what replaces the source): a
    // history load still on its way publishes only if nothing happened since it started.
    private int _selectionGeneration;

    // Set once records read from the store have been shown; _allRecords is empty-but-valid before it.
    private bool _recordsLoaded;

    private bool RecordsLoaded
    {
        get => _recordsLoaded;
        set
        {
            if (_recordsLoaded == value)
                return;
            _recordsLoaded = value;
            OnPropertyChanged(nameof(EmptyChartText));
        }
    }

    private (int Done, int Total)? _indexProgress;

    /// <summary>How far the first read of the session logs has come, or null while no such read runs.</summary>
    public (int Done, int Total)? IndexProgress
    {
        get => _indexProgress;
        set
        {
            if (_indexProgress == value)
                return;
            _indexProgress = value;
            OnPropertyChanged(nameof(EmptyChartText));
            OnPropertyChanged(nameof(IndexProgressText));
            OnPropertyChanged(nameof(HasIndexProgress));
        }
    }

    /// <summary>The read progress as a line of its own under the top row, or null while no read runs.
    /// The empty-chart text alone is never seen on a large first read: the first stored records fill
    /// the charts within seconds.</summary>
    public string? IndexProgressText => IndexProgress is { } progress ? FormatProgress(progress) : null;

    public bool HasIndexProgress => IndexProgress is not null;

    private static string FormatProgress((int Done, int Total) progress) =>
        LocalizationService.Instance.Format(
            "Stats.Indexing.Progress", progress.Done.ToString("N0", CultureInfo.CurrentCulture), progress.Total.ToString("N0", CultureInfo.CurrentCulture));

    /// <summary>What an empty chart says: how far the first read of the session logs has come while
    /// there is one (the stored records are shown within moments, long before that read ends),
    /// otherwise that the data is still on its way until the first load has been shown, and only then
    /// that the period holds no tokens.</summary>
    public string EmptyChartText =>
        IndexProgress is { } progress
            ? FormatProgress(progress)
            : LocalizationService.Instance[RecordsLoaded ? "Stats.Chart.Empty" : "StatsWindow.Loading"];

    /// <summary>The same rebuild as <see cref="Recompute"/>, with the one part that can take real
    /// time - reading every stored record and the quota history - moved off the window's own thread, so picking the whole
    /// history keeps the window drawing and answering instead of standing still until it is done.
    /// Everything that touches a bound property still runs on the calling thread afterwards. The
    /// loading state only shows once the run has taken longer than <see cref="LoadingDelay"/>, and
    /// never with <paramref name="showLoading"/> off - then the data on screen is a prepared one, and
    /// a read that finds the same counts leaves it exactly as it is.</summary>
    public async Task RecomputeAsync(bool showLoading = true)
    {
        var generation = ++_recomputeGeneration;
        using var delayCancellation = new CancellationTokenSource();
        if (showLoading)
            _ = ShowLoadingAfterDelayAsync(generation, delayCancellation.Token);
        try
        {
            var (range, customFrom, customTo) = (SelectedRange, _customFrom, _customTo);
            var (all, sessions, inputs, aliases) = await Task.Run(() =>
            {
                var records = LoadRecords();
                var loadedSessions = LoadSessions();
                var loadedAliases = BuildAliases(records, loadedSessions);
                var (from, to) = LimitPeriod(range, customFrom, customTo, records);
                return (records, loadedSessions, LoadLimitInputs(from, to), loadedAliases);
            });
            if (generation == _recomputeGeneration)
            {
                if (showLoading || !RecordsLoaded || !MatchesShown(all, sessions))
                {
                    _allSessions = sessions;
                    SetAliases(aliases);
                    await RecomputeFromAsync(all, BeginRebuildRequest(), inputs);
                }
                else
                    AdoptFreshInputs(inputs);

                RecordsLoaded = true;
            }
        }
        finally
        {
            delayCancellation.Cancel();
            if (generation == _recomputeGeneration)
                IsLoading = false;
        }
    }

    /// <summary>True when a fresh read has the same row counts and the same token total as what is
    /// shown, both before any filter - a cheap stand-in for "nothing changed since the prepared data".</summary>
    private bool MatchesShown(IReadOnlyList<StatsRecord> records, IReadOnlyList<StatsSessionRecord> sessions) =>
        !_rebuildFailed
        && records.Count == _sourceRecords.Count
        && sessions.Count == _allSessions.Count
        && SameTokenTotal(records, _sourceRecords);

    private static bool SameTokenTotal(IReadOnlyList<StatsRecord> first, IReadOnlyList<StatsRecord> second)
    {
        long difference = 0;
        foreach (var record in first)
            difference += record.TotalTokens;
        foreach (var record in second)
            difference -= record.TotalTokens;
        return difference == 0;
    }

    private async Task ShowLoadingAfterDelayAsync(int generation, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(LoadingDelay, cancellation);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (generation == _recomputeGeneration && !cancellation.IsCancellationRequested)
            IsLoading = true;
    }

    /// <summary>Reads every stored record and rebuilds the chart, the session list and the headline
    /// figures for the currently selected period and grouping - the one place this view model
    /// touches <see cref="StatsStore"/>, called once when the window loads and again on every period or
    /// grouping change.</summary>
    public void Recompute()
    {
        _allSessions = LoadSessions();
        var records = LoadRecords();
        SetAliases(BuildAliases(records, _allSessions));
        var (from, to) = LimitPeriod(SelectedRange, _customFrom, _customTo, records);
        RecomputeFrom(records, LoadLimitInputs(from, to));
        RecordsLoaded = true;
        IsLoading = false;
    }

    private readonly Action? _costChanged;

    /// <summary>Stops following the cost service, which outlives this view model: called when the
    /// window that owns it closes for good.</summary>
    internal void Detach()
    {
        if (_costChanged is not null && _cost is not null)
            _cost.Changed -= _costChanged;
    }

    /// <summary>The prices, the exchange rate or the cost settings changed: every figure is rebuilt
    /// from the records already loaded.</summary>
    internal void RefreshCost()
    {
        if (_sourceRecords.Count > 0)
            RecomputeFrom(_sourceRecords);
    }

    private Task RefreshCostAsync() => _sourceRecords.Count > 0 ? RebuildLoggedAsync(_sourceRecords) : Task.CompletedTask;

    /// <summary>The most recent rebuild requested by a synchronous UI callback.</summary>
    internal Task LastRebuild { get; private set; } = Task.CompletedTask;

    private void RequestRebuild(IReadOnlyList<StatsRecord> source)
    {
        // Without a window context there is no dispatcher to return the bound updates to.
        if (SynchronizationContext.Current is null)
        {
            RecomputeFrom(source);
            LastRebuild = Task.CompletedTask;
        }
        else
            LastRebuild = RebuildLoggedAsync(source);
    }

    private async Task RebuildLoggedAsync(IReadOnlyList<StatsRecord> source)
    {
        var generation = BeginRebuildRequest();
        try
        {
            await RecomputeFromAsync(source, generation);
        }
        catch (Exception ex)
        {
            if (generation == _rebuildGeneration)
                _rebuildFailed = true;
            LogService.Shared.LogError($"Stats view could not be rebuilt ({ex.GetType().Name}): {ex.Message}");
        }
    }

    /// <summary>The rebuild itself, on records already read, all on the calling thread.</summary>
    private void RecomputeFrom(IReadOnlyList<StatsRecord> source, LimitInputs? inputs = null)
    {
        var started = Stopwatch.GetTimestamp();
        var input = PrepareRebuild(source, inputs, BeginRebuildRequest());
        ApplyRebuild(input, ComputeRebuild(input));
        ReportRebuildDuration(Stopwatch.GetElapsedTime(started));
    }

    /// <summary>The same rebuild with the aggregation on a pool thread, so a large history does not hold
    /// the window. Superseded by any rebuild started meanwhile; only the aggregation counts towards the
    /// slow-rebuild log. A failing aggregation is logged and dropped, the view keeps its previous state.</summary>
    private async Task RecomputeFromAsync(IReadOnlyList<StatsRecord> source, int generation, LimitInputs? inputs = null)
    {
        if (generation != _rebuildGeneration)
            return;

        var input = PrepareRebuild(source, inputs, generation);
        var started = Stopwatch.GetTimestamp();
        RebuildOutput output;
        try
        {
            output = await Task.Run(() =>
            {
                using var scope = LocalizationService.Enter(input.Text);
                BeforeAggregate?.Invoke(input.Generation);
                return ComputeRebuild(input);
            });
        }
        catch (Exception ex)
        {
            LogService.Shared.LogError($"Stats view could not be rebuilt ({ex.GetType().Name}): {ex.Message}");
            if (input.Generation == _rebuildGeneration)
                _rebuildFailed = true;
            return;
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        if (input.Generation != _rebuildGeneration)
            return;

        ApplyRebuild(input, output);
        ReportRebuildDuration(elapsed);
    }

    /// <summary>Test seam: runs on the pool thread right before an aggregation, with its generation, so a
    /// test can hold or fail one.</summary>
    internal Action<int>? BeforeAggregate { get; set; }

    /// <summary>Where a rebuild that took longer than <see cref="SlowRebuildThreshold"/> says so; the
    /// app log by default.</summary>
    internal Action<string> LogSlowRebuild { get; set; } = message => LogService.Shared.LogInfo(message);

    private static readonly TimeSpan SlowRebuildThreshold = TimeSpan.FromMilliseconds(500);

    /// <summary>Writes one log line for a rebuild over half a second, naming the view it was for, so a
    /// slow combination of grouping and range shows up in a bug report without a stopwatch.</summary>
    internal void ReportRebuildDuration(TimeSpan elapsed)
    {
        if (elapsed <= SlowRebuildThreshold)
            return;

        LogSlowRebuild(string.Create(
            CultureInfo.InvariantCulture, $"stats view {SelectedGrouping}/{SelectedRange}: {(long)elapsed.TotalMilliseconds} ms"));
    }

    /// <summary>Everything a rebuild reads from the view model, taken on the window's thread so the
    /// aggregation itself can run anywhere.</summary>
    private sealed record RebuildInput(
        IReadOnlyList<StatsRecord> Source,
        IReadOnlyList<StatsRecord> Records,
        IReadOnlyList<StatsSessionRecord> Sessions,
        RowFilter Filter,
        string Range,
        DateOnly CustomFrom,
        DateOnly CustomTo,
        StatsGrouping Grouping,
        bool IsStackedByProvider,
        bool IsHeatmap,
        bool CanChooseColor,
        bool IsModelStack,
        bool IsAgentStack,
        StatsCostView CostView,
        ProjectAliases Aliases,
        DateOnly Today,
        LocalizationService.Captured Text,
        DateOnly MonthGridFrom,
        DayOfWeek FirstDay,
        int Generation,
        IReadOnlyDictionary<string, string> MachineNames,
        IReadOnlyDictionary<string, string> ProjectNames);

    /// <summary>The filters as they stood when a rebuild started.</summary>
    private sealed record RowFilter(string[] Providers, string Model, string Project, string Machine = "")
    {
        private bool Open => Providers.Length == 0 && Model.Length == 0 && Project.Length == 0 && Machine.Length == 0;

        public IReadOnlyList<StatsRecord> Apply(IReadOnlyList<StatsRecord> all) =>
            Open ? all : all.Where(record => Keeps(record.Provider, record.Model, record.Project, record.Machine)).ToList();

        public IReadOnlyList<StatsSessionRecord> Apply(IReadOnlyList<StatsSessionRecord> all) =>
            Open ? all : all.Where(session => Keeps(session.Provider, session.MainModel, session.Project, session.Machine)).ToList();

        private bool Keeps(string provider, string model, string project, string machine) =>
            (Providers.Length == 0 || Providers.Contains(provider))
            && (Model.Length == 0 || ModelDisplayNames.Resolve(model) == Model)
            && (Project.Length == 0 || MatchesProject(project, Project))
            && (Machine.Length == 0 || StatsAggregator.MachineKey(machine) == Machine);

        public static bool MatchesProject(string project, string selectedKey) => string.Equals(
            string.IsNullOrEmpty(project) ? NoProjectFilterKey : StatsAggregator.ProjectKey(project),
            selectedKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What a rebuild computed, kept apart from the bound properties until the window's thread
    /// assigns it.</summary>
    private sealed class RebuildOutput
    {
        public IReadOnlyList<StatsRecord> All { get; set; } = [];
        public IReadOnlyList<StatsRecord> InRange { get; set; } = [];
        public IReadOnlyList<StatsRecord> Previous { get; set; } = [];
        public DateOnly From { get; set; }
        public DateOnly To { get; set; }
        public StatsHeadlineFigures Figures { get; set; }
        public int PeriodDayCount { get; set; }
        public StatsMonthGridBuilder.Result MonthGrid { get; set; }

        public bool IsWeeklyPerDay { get; set; }
        public IReadOnlyList<ChartSeriesInfo> ChartSeries { get; set; } = [];
        public IReadOnlyList<double?> ChartOverlay { get; set; } = [];
        public bool BarsFilterable { get; set; }
        public List<(StatsFilterKind Kind, string Key)?> BarTargets { get; set; } = [];
        public IReadOnlyList<Views.Controls.StatsBarChart.Bar> Bars { get; set; } = [];
        public IReadOnlyList<StatsRowViewModel> Rows { get; set; } = [];
        public IReadOnlyList<StatsSessionRowViewModel> SessionRows { get; set; } = [];
        public IReadOnlyList<StatsProjectRow> SessionChartRows { get; set; } = [];
        public IReadOnlyList<StatsProviderRowViewModel> ProviderRows { get; set; } = [];
        public IReadOnlyList<Views.Controls.StatsRingChart.Slice> ProviderShareSlices { get; set; } = [];
        public IReadOnlyList<Views.Controls.StatsRingChart.Slice> ModelShareSlices { get; set; } = [];
        public IReadOnlyList<Views.Controls.StatsRingChart.Slice> EffortShareSlices { get; set; } = [];
        public bool HasSubagentShare { get; set; }
        public double SubagentTokensRaw { get; set; }
        public double ClaudeTokensRaw { get; set; }
        public string SubagentShareText { get; set; } = "";
        public string SubagentShareCaption { get; set; } = "";
        public IReadOnlyList<long> CacheShareValues { get; set; } = [];
        public IReadOnlyList<string> CacheShareLabels { get; set; } = [];
        public string CacheShareTooltip { get; set; } = "";
        public IReadOnlyList<StatsProjectRow> TopProjectRows { get; set; } = [];
        public IReadOnlyList<StatsProjectRow> ProjectChoices { get; set; } = [];
        public DayOfWeek HeatmapFirstDay { get; set; }
        public IReadOnlyList<long> HeatmapValues { get; set; } = [];
        public IReadOnlyList<string> HeatmapCostLines { get; set; } = [];
        public IReadOnlyList<string> HeatmapLeaderKeys { get; set; } = [];
        public IReadOnlyList<string> HeatmapLeaderTexts { get; set; } = [];
        public string TotalFigureText { get; set; } = "";
        public string PerDayFigureText { get; set; } = "";
        public string PerActiveDayFigureText { get; set; } = "";
        public string BusiestDayFigureText { get; set; } = "";
        public string BusiestDayDateText { get; set; } = "";
        public string BusiestDayCostText { get; set; } = "";
        public string PerDayCostText { get; set; } = "";
        public string PerActiveDayCostText { get; set; } = "";
        public string PeriodCostNote { get; set; } = "";
        public string BusiestDayCostNote { get; set; } = "";
        public string PreviousCostNote { get; set; } = "";
        public bool HasPreviousPeriod { get; set; }
        public string VsPreviousCaption { get; set; } = "";
        public string ChangeFigureText { get; set; } = "";
        public bool ChangeIsIncrease { get; set; }
        public string TotalCostText { get; set; } = "";
        public string TotalCostTooltip { get; set; } = "";
        public IReadOnlyList<long> DailyTotalsSeries { get; set; } = [];
        public long PeriodTotalRaw { get; set; }
        public long PreviousPeriodTotalRaw { get; set; }
        public double ActiveDayCountRaw { get; set; }
        public double PeriodDayCountRaw { get; set; }
        public string ActiveDaysOfText { get; set; } = "";
    }

    // Bumped when a request that leads to a rebuild starts, before its first await: a rebuild is
    // assigned only when no newer request has started since.
    private int _rebuildGeneration;

    private int BeginRebuildRequest() => ++_rebuildGeneration;

    /// <summary>Takes the new source and everything the aggregation reads from this view model, on the
    /// window's thread.</summary>
    private RebuildInput PrepareRebuild(IReadOnlyList<StatsRecord> source, LimitInputs? inputs, int generation)
    {
        _sourceRecords = source;
        _hasRebuildSource = true;
        ++_selectionGeneration;
        SyncMachines(source);
        if (inputs is not null)
            AdoptLimitInputs(inputs);
        OnPropertyChanged(nameof(ImportedFromText));
        OnPropertyChanged(nameof(HasImportedFrom));
        // Days are bucketed in local time, so "today" is the local calendar day too.
        var today = DateOnly.FromDateTime(DateTime.Now);
        var grouping = SelectedGrouping;
        var text = LocalizationService.Instance.Capture();
        var firstDay = FirstDayOfWeek();
        return new RebuildInput(
            source, Merged(source), grouping == StatsGrouping.Session ? Merged(_allSessions) : [],
            CurrentFilter(), SelectedRange, _customFrom, _customTo, grouping,
            IsStackedByProvider, IsHeatmap, CanChooseColor, IsModelStack, IsAgentStack,
            new StatsCostView(_cost), Aliases, today, text,
            MonthGridStart(Views.Controls.StatsMonthGrid.ColumnsFitting(_monthGridAvailableWidth), today, firstDay),
            firstDay, generation, _machines.ToDictionary(machine => machine, machine => MachineName(machine)),
            new Dictionary<string, string>(ProjectNames(), StringComparer.OrdinalIgnoreCase));
    }

    private IReadOnlyList<StatsRecord>? _machinesFrom;
    private List<string> _machines = [];

    /// <summary>Offers the "by PC" grouping only while the records come from more than one PC, and drops what
    /// depends on it (the grouping itself, a PC filter) when they no longer do.</summary>
    private void SyncMachines(IReadOnlyList<StatsRecord> source)
    {
        if (!ReferenceEquals(_machinesFrom, source))
        {
            _machines = source.Select(record => record.Machine).Distinct().ToList();
            _machinesFrom = source;
        }

        var several = _machines.Count > 1;
        var choice = GroupingChoices.FirstOrDefault(entry => entry.Value == StatsGrouping.Machine);
        if (several && choice is null)
            GroupingChoices.Add(new Choice<StatsGrouping>("Stats.ByPc", StatsGrouping.Machine));
        else if (!several && choice is not null)
            GroupingChoices.Remove(choice);

        if (!several)
        {
            if (SelectedGrouping == StatsGrouping.Machine)
            {
                SelectedDay = null;
                SelectedGrouping = StatsGrouping.Day;
                OnPropertyChanged(nameof(IsStackedByProvider));
            }

            if (HasMachineFilter)
                SelectedMachineFilter = "";
        }

        Choice.Select(GroupingChoices, SelectedGrouping);
        OnPropertyChanged(nameof(SelectedGroupingChoice));
    }

    /// <summary>The aggregation of a rebuild: pure over <paramref name="input"/>, so it can run off the
    /// window's thread.</summary>
    private static RebuildOutput ComputeRebuild(RebuildInput input)
    {
        var o = new RebuildOutput();
        var grouping = input.Grouping;
        var all = input.Filter.Apply(input.Records);
        var today = input.Today;
        var period = ResolvePeriod(input.Range, today, input.CustomFrom, input.CustomTo, EarliestRecordDay(input.Source));
        var from = period.From;
        var to = period.To;

        var inRange = all.Where(record => record.Day >= from && record.Day <= to).ToList();
        var previous = PreviousPeriod(all, period);
        var costView = input.CostView;
        o.InRange = inRange;
        o.All = all;
        o.Previous = previous;
        o.From = from;
        o.To = to;

        // Starts at the earliest stored day: from an open lower bound it would build one bar per day
        // since year 1.
        var gapFillFrom = GapFillStart(from, inRange, to);

        var weeklyPerDay = input.Range is "All" or CustomRange && to.DayNumber - gapFillFrom.DayNumber + 1 > WeeklyPerDayThresholdDays;
        o.IsWeeklyPerDay = weeklyPerDay;

        // The exported rows under the day grouping stay per day; only the bars are bundled per week.
        var dayRows = grouping == StatsGrouping.Day
            ? StatsAggregator.Group(inRange, StatsGrouping.Day, gapFillFrom, to)
            : null;
        var weekRows = weeklyPerDay ? StatsAggregator.Group(inRange, StatsGrouping.Week, gapFillFrom, to) : null;

        // Week grouping keeps its empty weeks as zero rows, the same way the day bars keep empty days.
        var groupedRows = grouping switch
        {
            StatsGrouping.Day => weekRows ?? dayRows!,
            StatsGrouping.Week => weekRows ?? StatsAggregator.Group(inRange, StatsGrouping.Week, gapFillFrom, to),
            _ => StatsAggregator.Group(
                inRange, grouping, noProjectLabel: LocalizationService.Instance["Stats.NoProject"],
                machineName: machine => input.MachineNames.GetValueOrDefault(machine, machine)),
        };

        // A model/effort/project bar gets its own color - the same one its ring slice (or, once
        // project colors exist, its own swatch) uses - rather than the flat theme accent every other
        // grouping keeps. A model row's label is already its display name, so the provider map below
        // is keyed by the display name too.
        var barColorKeys = BuildBarColorKeys(grouping, groupedRows, inRange);

        // What each row costs, found by the key the row was grouped under (before the effort rows are relabeled).
        var rowKeys = groupedRows.Select(row => row.Key ?? row.Label).ToList();
        var groupCosts = costView.Active && grouping != StatsGrouping.Session
            ? costView.ByKey(
                inRange, record => BarCostKey(record, grouping, weeklyPerDay, input.Text.Display),
                grouping == StatsGrouping.Project ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : new Dictionary<string, CostSummary>();
        if (grouping == StatsGrouping.Effort)
            groupedRows = groupedRows.Select(row => row with { Label = ResolveEffortLabel(row.Label) }).ToList();
        // Only the bars are bundled: the exported rows keep every project.
        var barRows = groupedRows;
        var barKeys = barColorKeys;
        string? otherTooltipLine = null;
        string? otherCostLine = null;
        var barCostKeys = rowKeys;
        if (grouping == StatsGrouping.Project && groupedRows.Count > MaxProjectBars + 1)
        {
            var rest = groupedRows.Skip(MaxProjectBars).ToList();
            var restTotal = rest.Sum(row => row.Total);
            barRows = groupedRows.Take(MaxProjectBars)
                .Append(new StatsGroupedRow(LocalizationService.Instance["Stats.OtherProjects"], [restTotal], restTotal, Key: "")).ToList();
            barKeys = barColorKeys.Take(MaxProjectBars).Append(new BarColorKey(OtherProjectsColorKey, 0)).ToList();
            otherTooltipLine = BuildOtherProjectsTooltip(rest, row => costView.TextFor(groupCosts, row.Key ?? row.Label), input.ProjectNames);
            barCostKeys = rowKeys.Take(MaxProjectBars).ToList();
            otherCostLine = costView.Line(SumOf(groupCosts, rowKeys.Skip(MaxProjectBars)));
        }

        // Day and week columns are stacked by provider or, on request, by model.
        // The weekday by hour grid takes the same series for its cells' colors; its columns stay as they are.
        var series = new List<ChartSeriesInfo>();
        Func<StatsRecord, string>? heatmapKeyOf = null;
        if (input.CanChooseColor && !input.IsModelStack && !input.IsAgentStack)
        {
            series.AddRange(StatsAggregator.StackedProviderOrder.Select(id =>
                new ChartSeriesInfo(ProviderDisplayNames.GetValueOrDefault(id, id), id)));
            heatmapKeyOf = record => record.Provider;
        }
        else if (input.IsModelStack)
        {
            var modelOtherLabel = LocalizationService.Instance["Stats.Other"];
            if (input.IsStackedByProvider)
            {
                var stackGrouping = grouping == StatsGrouping.Week || weeklyPerDay ? StatsGrouping.Week : StatsGrouping.Day;
                barRows = StatsAggregator.GroupStackedByModel(inRange, stackGrouping, gapFillFrom, to, MaxStackedModels, modelOtherLabel).Rows;
                barCostKeys = barRows.Select(row => row.Label).ToList();
            }

            var ranking = StatsAggregator.RankModels(inRange, MaxStackedModels, modelOtherLabel);
            series.AddRange(ranking.Series.Select((name, index) => new ChartSeriesInfo(name, ranking.SlotKeys[index])));
            heatmapKeyOf = ranking.KeyFor;
        }
        else if (input.IsAgentStack)
        {
            var mainLabel = LocalizationService.Instance["Stats.Agent.Main"];
            var subagentLabel = LocalizationService.Instance["Stats.SubagentShare"];
            if (input.IsStackedByProvider)
            {
                var stackGrouping = grouping == StatsGrouping.Week || weeklyPerDay ? StatsGrouping.Week : StatsGrouping.Day;
                barRows = StatsAggregator.GroupStackedByAgent(inRange, stackGrouping, gapFillFrom, to, mainLabel, subagentLabel).Rows;
                barCostKeys = barRows.Select(row => row.Label).ToList();
            }

            series.Add(new ChartSeriesInfo(mainLabel, "cat:0"));
            series.Add(new ChartSeriesInfo(subagentLabel, "cat:1"));
            heatmapKeyOf = record => record.Subagent ? "cat:1" : "cat:0";
        }
        o.ChartSeries = series;
        o.ChartOverlay = grouping == StatsGrouping.Day && !weeklyPerDay && barRows.Count >= OverlayMinDays
            ? StatsAggregator.TrailingMean(barRows.Select(row => row.Total).ToList(), 7)
            : [];

        var filterKind = grouping switch
        {
            StatsGrouping.Model => StatsFilterKind.Model,
            StatsGrouping.Project => StatsFilterKind.Project,
            StatsGrouping.Machine => StatsFilterKind.Machine,
            _ => StatsFilterKind.None,
        };
        o.BarsFilterable = filterKind != StatsFilterKind.None && !input.IsModelStack && !input.IsAgentStack;
        // The bundled "other projects" bar carries an empty key and names nothing to filter by.
        o.BarTargets = o.BarsFilterable
            ? barRows.Select(row => row.Key is "" ? ((StatsFilterKind Kind, string Key)?)null : (filterKind, row.Key ?? row.Label)).ToList()
            : [];

        // A project bar is named by its folder; its tooltip opens with the full path.
        var barProjectLabels = grouping == StatsGrouping.Project
            ? ProjectLabels.For(barRows.Select(ProjectPathOf).OfType<string>(), input.ProjectNames)
            : null;
        o.Bars = barRows.Select((row, index) => new Views.Controls.StatsBarChart.Bar(
            barProjectLabels is not null && ProjectPathOf(row) is { } projectPath
                ? StatsAggregator.MiddleEllipsis(barProjectLabels[projectPath], StatsAggregator.ProjectLabelMaxChars)
                : row.Label,
            row.StackedValues, barKeys[index].ProviderId, barKeys[index].Rank,
            JoinLines(
                barKeys[index].ProviderId == OtherProjectsColorKey ? otherTooltipLine : null,
                barKeys[index].ProviderId == OtherProjectsColorKey
                    ? otherCostLine
                    : index < barCostKeys.Count ? costView.LineFor(groupCosts, barCostKeys[index]) : null,
                barProjectLabels is not null && barKeys[index].ProviderId != OtherProjectsColorKey && ProjectPathOf(row) is { } formerKey
                    ? FormerPathsLine(input.Aliases, formerKey)
                    : null),
            barProjectLabels is not null ? ProjectPathOf(row) : null)).ToList();

        // The month grid's own by-day list: the last twelve months up to today (local time), or further
        // back for a wide window (see MonthGridAvailableWidth), never the selected range or grouping. Built by
        // StatsMonthGridBuilder, the one place this computation lives - the widget's own day-grid tile
        // (DayGridTileViewModel) reads the same store through the same builder, so the two never
        // disagree about a day's color or total.
        o.MonthGrid = StatsMonthGridBuilder.Build(
            all, today, from: input.MonthGridFrom, colorScale: null,
            costLine: costView.Active ? records => costView.Line(records) : null);

        var exportCosts = dayRows is not null && weeklyPerDay && costView.Active
            ? costView.ByKey(inRange, record => BarCostKey(record, StatsGrouping.Day, false, input.Text.Display))
            : groupCosts;
        var rowProjectLabels = grouping == StatsGrouping.Project
            ? ProjectLabels.For(groupedRows.Select(ProjectPathOf).OfType<string>(), input.ProjectNames)
            : null;
        o.Rows = (dayRows ?? groupedRows)
            .Select((row, rowIndex) =>
            {
                var costKey = dayRows is not null ? row.Label : rowKeys[rowIndex];
                var usd = exportCosts.TryGetValue(costKey, out var rowCost) ? StatsCostView.UsdForExport(rowCost) : "";
                var totalText = row.Total.ToString("N0", CultureInfo.CurrentCulture);
                if (grouping == StatsGrouping.Model)
                    return new StatsRowViewModel(row.Label, row.Total, totalText, FilterKind: StatsFilterKind.Model, FilterKey: row.Label, CostUsd: usd);
                if (grouping == StatsGrouping.Machine)
                    return new StatsRowViewModel(row.Label, row.Total, totalText, FilterKind: StatsFilterKind.Machine, FilterKey: row.Key ?? "", CostUsd: usd);
                if (grouping != StatsGrouping.Project)
                    return new StatsRowViewModel(row.Label, row.Total, totalText, CostUsd: usd);

                if (row.Key == NoProjectFilterKey)
                    return new StatsRowViewModel(row.Label, row.Total, totalText, FilterKind: StatsFilterKind.Project, FilterKey: NoProjectFilterKey, CostUsd: usd);
                var shortened = StatsAggregator.MiddleEllipsis(rowProjectLabels![ProjectPathOf(row)!], StatsAggregator.ProjectLabelMaxChars);
                return new StatsRowViewModel(shortened, row.Total, totalText, ToolTip: row.Label, FilterKind: StatsFilterKind.Project, FilterKey: row.Label, CostUsd: usd);
            })
            .ToList();

        var loc = LocalizationService.Instance;

        if (grouping == StatsGrouping.Session)
        {
            var sessions = StatsAggregator.SessionsInRange(input.Filter.Apply(input.Sessions), from, to);
            (o.SessionRows, o.SessionChartRows, o.Rows) = BuildSessionViews(sessions, loc, costView, input.ProjectNames);
        }
        else
        {
            o.SessionChartRows = [];
            o.SessionRows = [];
        }

        // A provider without local token counts (Cursor, Copilot) is dropped
        // entirely rather than shown with an explanatory sentence - not here, and not in any chart,
        // legend or grouping either, since none of those ever aggregate a record this provider never
        // wrote to the store in the first place.
        var providerCosts = costView.ByKey(inRange, record => record.Provider);
        o.ProviderRows = ProviderCoverage.AllProviderIds
            .Where(ProviderCoverage.HasLocalTokenData)
            .Select(providerId =>
            {
                var displayName = ProviderDisplayNames.GetValueOrDefault(providerId, providerId);
                var providerTotal = inRange.Where(record => record.Provider == providerId).Sum(record => record.TotalTokens);
                return new StatsProviderRowViewModel(
                    displayName, ShortenTokens(providerTotal, loc), providerTotal.ToString("N0", CultureInfo.CurrentCulture),
                    costView.LabelFor(providerCosts, providerId), costView.LineFor(providerCosts, providerId) ?? "");
            })
            .ToList();

        // The share charts - provider stays in the fixed StackedProviderOrder (same color
        // convention the stacked charts already use), model is sorted by size with everything past
        // the largest six pooled into one "Other"/"Andere" entry.
        var million = loc["Number.Million"];
        var billion = loc["Number.Billion"];

        var providerShares = StatsAggregator.ShareByProvider(inRange);
        o.ProviderShareSlices = providerShares
            .Select(slice =>
            {
                var name = ProviderDisplayNames.GetValueOrDefault(slice.Label, slice.Label);
                return new Views.Controls.StatsRingChart.Slice(
                    name, slice.Percent, ProviderId: slice.Label, Total: slice.Total,
                    Tooltip: RingTooltip(name, slice, loc, costLine: costView.LineFor(providerCosts, slice.Label)),
                    CostText: costView.LabelFor(providerCosts, slice.Label));
            })
            .ToList();

        var otherLabel = loc["Stats.Other"];
        var modelShares = StatsAggregator.ShareByModel(inRange, topCount: 6, otherLabel);
        var modelCosts = costView.ByKey(inRange, record => ModelDisplayNames.Resolve(record.Model));
        // The pooled slice names what it holds; asking for every model with no pooling yields the same
        // ranking, so the pooled ones are simply the tail after the six shown.
        var pooledModels = modelShares.Count > 6
            ? StatsAggregator.ShareByModel(inRange, topCount: int.MaxValue, otherLabel).Skip(6).ToList()
            : [];
        o.ModelShareSlices = modelShares
            .Select(slice => new Views.Controls.StatsRingChart.Slice(
                slice.Label, slice.Percent, slice.ProviderId, Total: slice.Total,
                Tooltip: RingTooltip(
                    slice.Label, slice, loc, slice.IsPooled ? pooledModels : null,
                    slice.IsPooled ? costView.Line(SumOf(modelCosts, pooledModels.Select(member => member.Label))) : costView.LineFor(modelCosts, slice.Label),
                    member => costView.TextFor(modelCosts, member)),
                CostText: slice.IsPooled
                    ? costView.Label(SumOf(modelCosts, pooledModels.Select(member => member.Label)))
                    : costView.LabelFor(modelCosts, slice.Label)))
            .ToList();

        // The "share per effort level" ring, beside the model ring. ProviderId here carries the raw
        // effort level (never a real provider id) - the code-behind resolves a stable brush by it, the
        // same seam ShareByProvider's own ProviderId already serves for a provider slice.
        var effortShares = StatsAggregator.ShareByEffort(inRange);
        var effortCosts = costView.ByKey(inRange, record => record.Effort);
        o.EffortShareSlices = effortShares
            .Select(slice =>
            {
                var name = ResolveEffortLabel(slice.Label);
                return new Views.Controls.StatsRingChart.Slice(
                    name, slice.Percent, ProviderId: slice.Label, Total: slice.Total,
                    Tooltip: RingTooltip(name, slice, loc, costLine: costView.LineFor(effortCosts, slice.Label)),
                    CostText: costView.LabelFor(effortCosts, slice.Label));
            })
            .ToList();

        // The subagent share card: left out while the range holds no Claude tokens.
        var subagentShare = StatsAggregator.SubagentShare(inRange);
        o.HasSubagentShare = subagentShare.HasClaudeTokens;
        o.SubagentTokensRaw = subagentShare.SubagentTokens;
        o.ClaudeTokensRaw = subagentShare.ClaudeTokens;
        o.SubagentShareText = subagentShare.HasClaudeTokens
            ? StatusTextMap.FormatUsagePercent(subagentShare.Percent)
            : "";
        o.SubagentShareCaption = loc["Stats.SubagentShare.Caption"];

        var cacheShare = StatsAggregator.CacheShare(inRange);
        o.CacheShareValues = cacheShare.AsValues;
        o.CacheShareLabels = [loc["Stats.Cache.New"], loc["Stats.Cache.Write"], loc["Stats.Cache.Read"], loc["Stats.Cache.Output"]];
        o.CacheShareTooltip = costView.SplitTooltip(o.CacheShareLabels, o.CacheShareValues, inRange);

        var projectCosts = costView.ByKey(inRange, record => StatsAggregator.ProjectGroupKey(record.Project), StringComparer.OrdinalIgnoreCase);
        o.TopProjectRows = StatsAggregator.TopProjectsDetailed(
            inRange, limit: 12, loc["Stats.NoProject"], key => costView.LineFor(projectCosts, key), key => FormerPathsLine(input.Aliases, key),
            key => costView.LabelFor(projectCosts, key), input.ProjectNames);
        o.ProjectChoices = StatsAggregator.TopProjectsDetailed(
            inRange, limit: StatsViewModel.MergeChoiceCount + 1, "", names: input.ProjectNames);

        // The weekday by hour grid, in the chosen week order (as in Windows unless Settings says otherwise).
        o.HeatmapFirstDay = input.FirstDay;
        o.HeatmapValues = StatsAggregator.FlattenWeekdayHour(StatsAggregator.GroupByWeekdayHour(inRange), o.HeatmapFirstDay);
        var firstDay = o.HeatmapFirstDay;
        var cellCosts = costView.ByKey(
            inRange.Where(record => StatsAggregator.WeekdayHourCell(record, firstDay) >= 0),
            record => StatsAggregator.WeekdayHourCell(record, firstDay).ToString(CultureInfo.InvariantCulture));
        o.HeatmapCostLines = Enumerable.Range(0, 7 * 24)
            .Select(cell => costView.LineFor(cellCosts, cell.ToString(CultureInfo.InvariantCulture)) ?? "")
            .ToList();
        IReadOnlyList<StatsHeatmapCell> leaders = input.IsHeatmap && heatmapKeyOf is not null
            ? StatsAggregator.WeekdayHourLeaders(inRange, heatmapKeyOf, o.HeatmapFirstDay)
            : [];
        var seriesLabels = series.ToDictionary(item => item.ColorKey, item => item.Label);
        o.HeatmapLeaderKeys = leaders.Select(cell => cell.LeaderKey).ToList();
        o.HeatmapLeaderTexts = leaders
            .Select(cell => cell.LeaderKey.Length > 0 && seriesLabels.TryGetValue(cell.LeaderKey, out var label)
                ? string.Format(
                    CultureInfo.CurrentCulture, loc["Stats.Heatmap.Leader"], label,
                    StatusTextMap.FormatShare(cell.LeaderTotal * 100.0 / cell.Total, CultureInfo.CurrentCulture))
                : "")
            .ToList();

        var periodDayCount = PeriodDayCount(input.Range, from, to, all);
        // The preceding period always has the range's fixed length, unlike periodDayCount, which a
        // short history can cut down.
        var figures = StatsAggregator.ComputeHeadlineFigures(
            inRange, previous, periodDayCount, period.HasPrevious ? period.PreviousTo.DayNumber - period.PreviousFrom.DayNumber + 1 : 0);
        WriteHeadlineFigures(o, figures, previous.Sum(record => record.TotalTokens), loc, costView, inRange, previous, input.Text.Display);
        o.Figures = figures;
        o.PeriodDayCount = periodDayCount;
        var totalCost = costView.Sum(inRange);
        o.TotalCostText = costView.Text(totalCost);
        o.TotalCostTooltip = costView.Line(totalCost) ?? "";

        // The figures bar's mini charts - see the raw properties' own doc comments.
        // Always the period's own last periodDayCount days: "from" is DateOnly.MinValue for the whole
        // history, which would put every record outside the series.
        o.DailyTotalsSeries = StatsAggregator.DailyTotalsSeries(inRange, to.AddDays(-(Math.Max(1, periodDayCount) - 1)), periodDayCount);
        o.PeriodTotalRaw = figures.Total;
        o.PreviousPeriodTotalRaw = previous.Sum(record => record.TotalTokens);
        o.ActiveDayCountRaw = figures.ActiveDayCount;
        o.PeriodDayCountRaw = Math.Max(1, periodDayCount);
        o.ActiveDaysOfText = loc.FormatCount("Stats.ActiveDaysOf", periodDayCount, figures.ActiveDayCount, periodDayCount);
        return o;
    }

    /// <summary>Assigns a computed rebuild to the bound properties, on the window's thread.</summary>
    private void ApplyRebuild(RebuildInput input, RebuildOutput o)
    {
        _rebuildFailed = false;
        var loc = LocalizationService.Instance;
        _allRecords = o.All;
        RebuildSelectedDayDetail();
        IsWeeklyPerDay = o.IsWeeklyPerDay;
        ChartSeries = o.ChartSeries;
        ChartOverlay = o.ChartOverlay;
        BarsFilterable = o.BarsFilterable;
        _barTargets = o.BarTargets;
        Bars = o.Bars;

        MonthGridFirstDay = input.FirstDay;
        _monthGridToday = input.Today;
        _monthGridPeriodStart = o.From;
        _monthGridPeriodEnd = o.To;
        ShowMonthGrid(o.MonthGrid);
        // The window may have been resized while this was computed.
        if (DesiredMonthGridStart() != MonthGridRangeStart)
            RebuildMonthGrid(_allRecords, MonthGridColorScale);

        Rows = o.Rows;
        SessionChartRows = o.SessionChartRows;
        SessionRows = o.SessionRows;
        ProviderRows = o.ProviderRows;

        // The quota history is never read here: the inputs held for this period are used, and a period
        // without fresh ones is read on a pool thread and filled in when it arrives.
        _shownPeriod = (o.From, o.To);
        var held = HeldFor(o.From, o.To);
        if (held is not null)
        {
            LimitGroups = BuildLimitGroups(held, loc);
            RefreshForecast(held, loc);
        }
        if (held is null || !IsFresh(held))
            ScheduleLimitRefresh(input.Source, o.From, o.To);

        ProviderShareSlices = o.ProviderShareSlices;
        ModelShareSlices = o.ModelShareSlices;
        EffortShareSlices = o.EffortShareSlices;
        HasSubagentShare = o.HasSubagentShare;
        SubagentTokensRaw = o.SubagentTokensRaw;
        ClaudeTokensRaw = o.ClaudeTokensRaw;
        SubagentShareText = o.SubagentShareText;
        SubagentShareCaption = o.SubagentShareCaption;
        CacheShareValues = o.CacheShareValues;
        CacheShareLabels = o.CacheShareLabels;
        CacheShareTooltip = o.CacheShareTooltip;
        TopProjectRows = o.TopProjectRows;
        ProjectChoices = o.ProjectChoices;
        RefreshProjectColors(TopProjectRows, CurrentBarProjectKeys());
        HeatmapFirstDay = o.HeatmapFirstDay;
        HeatmapValues = o.HeatmapValues;
        HeatmapCostLines = o.HeatmapCostLines;
        HeatmapLeaderKeys = o.HeatmapLeaderKeys;
        HeatmapLeaderTexts = o.HeatmapLeaderTexts;

        TotalFigureText = o.TotalFigureText;
        PerDayFigureText = o.PerDayFigureText;
        PerActiveDayFigureText = o.PerActiveDayFigureText;
        BusiestDayFigureText = o.BusiestDayFigureText;
        BusiestDayDateText = o.BusiestDayDateText;
        BusiestDayCostText = o.BusiestDayCostText;
        PerDayCostText = o.PerDayCostText;
        PerActiveDayCostText = o.PerActiveDayCostText;
        PeriodCostNote = o.PeriodCostNote;
        BusiestDayCostNote = o.BusiestDayCostNote;
        PreviousCostNote = o.PreviousCostNote;
        HasPreviousPeriod = o.HasPreviousPeriod;
        VsPreviousCaption = o.VsPreviousCaption;
        ChangeFigureText = o.ChangeFigureText;
        ChangeIsIncrease = o.ChangeIsIncrease;
        TotalCostText = o.TotalCostText;
        TotalCostTooltip = o.TotalCostTooltip;
        DailyTotalsSeries = o.DailyTotalsSeries;
        PeriodTotalRaw = o.PeriodTotalRaw;
        PreviousPeriodTotalRaw = o.PreviousPeriodTotalRaw;
        ActiveDayCountRaw = o.ActiveDayCountRaw;
        PeriodDayCountRaw = o.PeriodDayCountRaw;
        ActiveDaysOfText = o.ActiveDaysOfText;
    }

    /// <summary>The quota history a rebuild draws, read ahead of it: every provider's points for one
    /// period (the limits section) and the recent points of the two providers with a
    /// tokens-per-percent estimate.</summary>
    private sealed record LimitInputs(
        DateOnly From, DateOnly To,
        IReadOnlyDictionary<string, IReadOnlyList<HistoryPoint>> Series,
        IReadOnlyDictionary<string, IReadOnlyList<HistoryPoint>> Weekly,
        IReadOnlyDictionary<string, IReadOnlyList<AccountHistory>> Accounts,
        DateTime LoadedUtc)
    {
        public bool SameDataAs(LimitInputs other) =>
            From == other.From && To == other.To && SameLists(Series, other.Series) && SameLists(Weekly, other.Weekly)
            && SameAccountsAs(other);

        /// <summary>True when both hold the same accounts with the same history, for the plan forecast.</summary>
        public bool SameAccountsAs(LimitInputs other) =>
            Accounts.Count == other.Accounts.Count
            && Accounts.All(pair => other.Accounts.TryGetValue(pair.Key, out var theirs) && pair.Value.Count == theirs.Count
                && pair.Value.Zip(theirs).All(both => both.First.Key == both.Second.Key && both.First.Points.SequenceEqual(both.Second.Points)));

        private static bool SameLists(
            IReadOnlyDictionary<string, IReadOnlyList<HistoryPoint>> a, IReadOnlyDictionary<string, IReadOnlyList<HistoryPoint>> b) =>
            a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var other) && pair.Value.SequenceEqual(other));
    }

    private LimitInputs? _limitInputs;

    // The period the last rebuild drew, for inputs that arrive later.
    private (DateOnly From, DateOnly To) _shownPeriod;

    /// <summary>How long quota history already read counts as current when a period is picked again.</summary>
    internal TimeSpan HeldInputsMaxAge { get; set; } = TimeSpan.FromSeconds(60);

    private LimitInputs? HeldFor(DateOnly from, DateOnly to) =>
        _limitInputs is { } held && held.From == from && held.To == to ? held : null;

    private bool IsFresh(LimitInputs inputs) => DateTime.UtcNow - inputs.LoadedUtc < HeldInputsMaxAge;

    private void AdoptLimitInputs(LimitInputs inputs)
    {
        _limitInputs = inputs;
    }

    /// <summary>A read made for a rebuild that was then skipped as unchanged: its inputs are newer than
    /// the held ones, so they replace them, and the limits are redrawn only when the history moved.</summary>
    private void AdoptFreshInputs(LimitInputs inputs)
    {
        if (inputs.From != _shownPeriod.From || inputs.To != _shownPeriod.To)
            return;

        var changed = _limitInputs is not { } held || !held.SameDataAs(inputs);
        AdoptLimitInputs(inputs);
        if (changed)
        {
            LimitGroups = BuildLimitGroups(inputs, LocalizationService.Instance);
            RefreshForecast(inputs, LocalizationService.Instance);
        }
    }

    /// <summary>Reads the quota history of a period on a pool thread and, if nothing has been rebuilt
    /// or picked meanwhile, redraws the limits section with it.</summary>
    private void ScheduleLimitRefresh(IReadOnlyList<StatsRecord> source, DateOnly from, DateOnly to) =>
        _limitRefresh = RefreshLimitsAsync(source, from, to, _selectionGeneration);

    private Task _limitRefresh = Task.CompletedTask;

    /// <summary>The refresh started by the last rebuild, for a test to wait on.</summary>
    internal Task LimitRefreshForTest => _limitRefresh;

    private async Task RefreshLimitsAsync(IReadOnlyList<StatsRecord> source, DateOnly from, DateOnly to, int generation)
    {
        try
        {
            var inputs = await Task.Run(() => LoadLimitInputs(from, to));
            if (generation != _selectionGeneration || !ReferenceEquals(source, _sourceRecords))
                return;

            AdoptLimitInputs(inputs);
            LimitGroups = BuildLimitGroups(inputs, LocalizationService.Instance);
            RefreshForecast(inputs, LocalizationService.Instance);
        }
        catch (Exception ex)
        {
            // Nothing awaits this task: a failed read leaves the limits as they were.
            LogService.Shared.LogError($"Stats limits could not be read ({ex.GetType().Name}): {ex.Message}");
        }
    }

    private static (DateTimeOffset Start, DateTimeOffset End) LimitWindow(DateOnly from, DateOnly to) =>
        (from == DateOnly.MinValue ? DateTimeOffset.MinValue : new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue)),
         new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue)));

    /// <summary>The first and last day a rebuild for this range would cover.</summary>
    private static (DateOnly From, DateOnly To) LimitPeriod(
        string range, DateOnly customFrom, DateOnly customTo, IReadOnlyList<StatsRecord> source)
    {
        var period = ResolvePeriod(range, DateOnly.FromDateTime(DateTime.Now), customFrom, customTo, EarliestRecordDay(source));
        return (period.From, period.To);
    }

    /// <summary>Reads the history files; meant for a pool thread.</summary>
    private LimitInputs LoadLimitInputs(DateOnly from, DateOnly to)
    {
        var (start, end) = LimitWindow(from, to);
        var load = LoadHistory;
        var series = ProviderCoverage.AllProviderIds.ToDictionary(id => id, id => load(id, start, end));
        var now = DateTimeOffset.Now;
        var weekly = new[] { StatsIndexer.ClaudeProviderId, StatsIndexer.CodexProviderId }
            .ToDictionary(id => id, id => load(id, now.AddDays(-StatsTokensPerPercent.LookbackDays), now));
        return new LimitInputs(from, to, series, weekly, LoadAccountHistory(load, now, weekly), DateTime.UtcNow);
    }

    /// <summary>The limits section: the quota history of the shown providers (the filtered one, else
    /// every provider) between the first and last day of the range, summed per window, grouped by
    /// provider.</summary>
    private List<StatsLimitGroupViewModel> BuildLimitGroups(LimitInputs held, LocalizationService loc) =>
        BuildLimitGroups(held, loc, HasProviderFilter ? _selectedProviders : ProviderCoverage.AllProviderIds);

    /// <summary>The limits section for the given providers (the export dialog's own choice, not the window's).</summary>
    private static List<StatsLimitGroupViewModel> BuildLimitGroups(LimitInputs held, LocalizationService loc, IEnumerable<string> providerIds)
    {
        var series = providerIds
            .Select(id => (id, held.Series.TryGetValue(id, out var points) ? points : []))
            .ToList();
        return StatsLimitsAggregator.Build(series)
            .GroupBy(row => row.ProviderId)
            .Select(group =>
            {
                var rows = group.Select(row =>
                {
                    var highest = FormatLimitPercent(row.Highest);
                    var averagePeak = FormatLimitPercent(row.AveragePeak);
                    return new StatsLimitRowViewModel(
                        StatusTextMap.Resolve(row.WindowLabelKey),
                        row.ReachedCount > 0
                            ? loc.Format("Stats.Limits.ReachedShare", row.ReachedCount, row.PeriodCount,
                                FormatLimitPercent(row.ReachedCount * 100.0 / row.PeriodCount))
                            : loc.FormatCount("Stats.Limits.NeverReachedOf", row.PeriodCount, row.PeriodCount),
                        highest,
                        averagePeak,
                        loc.Format("Stats.Limits.Detail2", averagePeak, highest),
                        Math.Clamp(row.Highest, 0, 100),
                        Math.Clamp(row.AveragePeak, 0, 100),
                        row.ReachedCount,
                        row.PeriodCount,
                        row.LastReachedAt is { } reached
                            ? loc.Format("Stats.Limits.LastReached", LimitDate(reached, loc), DurationFormatter.Describe(row.BlockedTime))
                            : "",
                        row.WindowLabelKey,
                        row.LastEarlyResetAt is { } lastReset
                            ? loc.FormatCount("Stats.Limits.ResetUsed", row.EarlyResetCount,
                                row.EarlyResetCount, LimitDate(lastReset, loc))
                            : "",
                        row.LastEarlyResetAt is null ? "" : loc["Tip.Stats.Limits.ResetUsed"]);
                }).ToList();
                var groupRows = group.ToList();
                return new StatsLimitGroupViewModel(
                    group.Key, ProviderDisplayNames.GetValueOrDefault(group.Key, group.Key), rows,
                    loc.Format("Stats.Limits.Period",
                        LimitDate(groupRows.Min(row => row.FirstReading), loc), LimitDate(groupRows.Max(row => row.LastReading), loc)));
            })
            .ToList();
    }

    private static string FormatLimitPercent(double percent) =>
        StatusTextMap.FormatUsagePercent(percent);

    private static string LimitDate(DateTimeOffset moment, LocalizationService loc) =>
        DateLabels.WeekdayDayMonthShort(DateOnly.FromDateTime(moment.LocalDateTime), loc.DisplayCulture);

    /// <summary>How many pooled models the "Other" ring slice names in its hover text.</summary>
    private const int OtherModelsTooltipNames = 8;

    /// <summary>The hover text of one ring slice: its name, token total and share (the share written
    /// the way the legend writes it), then, for a pooled slice, its largest members and how many more
    /// there are.</summary>
    private static string RingTooltip(
        string name, StatsShareSlice slice, LocalizationService loc, List<StatsShareSlice>? pooled = null,
        string? costLine = null, Func<string, string>? memberCost = null)
    {
        var lines = new List<string>
        {
            loc.FormatCount(
                "Stats.Ring.SliceTooltip", slice.Total, name,
                slice.Total.ToString("N0", CultureInfo.CurrentCulture),
                StatusTextMap.FormatShare(slice.Percent, CultureInfo.CurrentCulture)),
        };
        if (costLine is not null)
            lines.AddRange(costLine.Split('\n'));
        if (pooled is not null)
        {
            lines.AddRange(pooled.Take(OtherModelsTooltipNames).Select(member =>
            {
                var memberText = memberCost?.Invoke(member.Label) ?? "";
                return StatusTextMap.LabelValue(member.Label, member.Total.ToString("N0", CultureInfo.CurrentCulture)) + (memberText.Length > 0 ? "  " + memberText : "");
            }));
            if (pooled.Count > OtherModelsTooltipNames)
                lines.Add(loc.FormatCount("Stats.Ring.MoreCount", pooled.Count - OtherModelsTooltipNames, pooled.Count - OtherModelsTooltipNames));
        }

        return string.Join('\n', lines);
    }

    /// <summary>How many pooled projects the "Other projects" bar names in its hover text.</summary>
    private const int OtherProjectsTooltipNames = 15;

    /// <summary>The hover text of the pooled bar: how many projects it holds, then the largest of
    /// them with their totals, and how many more there are.</summary>
    internal static string BuildOtherProjectsTooltip(
        List<StatsGroupedRow> pooled, Func<StatsGroupedRow, string>? costOf = null, IReadOnlyDictionary<string, string>? names = null)
    {
        var loc = LocalizationService.Instance;
        var lines = new List<string>
        {
            loc.FormatCount("Stats.OtherProjects.Count", pooled.Count, pooled.Count),
        };
        foreach (var row in pooled.Take(OtherProjectsTooltipNames))
        {
            var name = StatsAggregator.MiddleEllipsis(StatsAggregator.ShortenProjectLabel(row.Label, names), StatsAggregator.ProjectLabelMaxChars);
            var costText = costOf?.Invoke(row) ?? "";
            lines.Add(StatusTextMap.LabelValue(name, row.Total.ToString("N0", CultureInfo.CurrentCulture)) + (costText.Length > 0 ? "  " + costText : ""));
        }

        if (pooled.Count > OtherProjectsTooltipNames)
            lines.Add(loc.FormatCount("Stats.Ring.MoreCount", pooled.Count - OtherProjectsTooltipNames, pooled.Count - OtherProjectsTooltipNames));
        return string.Join('\n', lines);
    }

    /// <summary>The session grouping's views of the range: the largest <see cref="MaxSessionBars"/>
    /// sessions as bars, every session as a table row (and as the exported rows), the largest
    /// first. A bar is named by its project and start; its hover text and the table's first column
    /// carry the details.</summary>
    private static (List<StatsSessionRowViewModel> Table, List<StatsProjectRow> Bars, List<StatsRowViewModel> Export) BuildSessionViews(
        IReadOnlyList<StatsSessionRecord> sessions, LocalizationService loc, StatsCostView costView, IReadOnlyDictionary<string, string> names)
    {
        var grandTotal = sessions.Sum(session => session.TotalTokens);

        var tableRows = new List<StatsSessionRowViewModel>(sessions.Count);
        var barRows = new List<StatsProjectRow>();
        var exportRows = new List<StatsRowViewModel>(sessions.Count);
        foreach (var session in sessions)
        {
            var project = string.IsNullOrEmpty(session.Project)
                ? loc["Stats.NoProject"]
                : StatsAggregator.ShortenProjectLabel(StatsAggregator.ProjectKey(session.Project), names);
            var start = session.FirstUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
            var duration = DurationFormatter.Describe(session.Duration);
            var model = string.IsNullOrEmpty(session.MainModel) ? "" : ModelDisplayNames.Resolve(session.MainModel);
            var totalText = session.TotalTokens.ToString("N0", CultureInfo.CurrentCulture);
            var tooltip = loc.FormatCount("Stats.Session.Tooltip", session.TotalTokens, project, start, duration, totalText, model);
            var (costText, costUsd, unpricedLine) = SessionCost(session, costView);
            if (costText.Length > 1)
                tooltip += "\n" + StatsCostView.ColumnLine(costText);
            if (unpricedLine is not null)
                tooltip += "\n" + unpricedLine;

            tableRows.Add(new StatsSessionRowViewModel(project, start, duration, totalText, model, tooltip, costText));
            exportRows.Add(new StatsRowViewModel(TextCompose.Pair(project, start), session.TotalTokens, totalText, tooltip, CostUsd: costUsd));
            if (barRows.Count < MaxSessionBars)
            {
                var label = TextCompose.Pair(StatsAggregator.MiddleEllipsis(project, SessionBarProjectChars), start);
                var startDay = session.StartDay;
                barRows.Add(new StatsProjectRow(
                    label, label, session.TotalTokens, grandTotal > 0 ? session.TotalTokens * 100.0 / grandTotal : 0,
                    startDay, DateOnly.FromDateTime(session.LastUtc.ToLocalTime().DateTime),
                    Color: ChartPalette.ForProvider(session.Provider), TooltipText: tooltip));
            }
        }

        return (tableRows, barRows, exportRows);
    }

    /// <summary>The key a record is counted under in the cost figures of <paramref name="grouping"/>: the
    /// same text the grouped row of <see cref="StatsAggregator.Group"/> carries as its key or label.</summary>
    private static string BarCostKey(StatsRecord record, StatsGrouping grouping, bool weeklyPerDay, CultureInfo displayCulture) => grouping switch
    {
        StatsGrouping.Day => weeklyPerDay
            ? StatsAggregator.IsoWeekLabel(record.Day)
            : record.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        StatsGrouping.Week => StatsAggregator.IsoWeekLabel(record.Day),
        StatsGrouping.Weekday or StatsGrouping.WeekdayHour =>
            displayCulture.DateTimeFormat.AbbreviatedDayNames[(int)record.Day.DayOfWeek],
        StatsGrouping.Hour => new DateTime(2000, 1, 1, record.Hour, 0, 0).ToString("t", CultureInfo.CurrentCulture),
        StatsGrouping.Model => ModelDisplayNames.Resolve(record.Model),
        StatsGrouping.Project => StatsAggregator.ProjectGroupKey(record.Project),
        StatsGrouping.Effort => record.Effort,
        StatsGrouping.Machine => StatsAggregator.MachineKey(record.Machine),
        _ => "",
    };

    private static CostSummary SumOf(Dictionary<string, CostSummary> byKey, IEnumerable<string> keys)
    {
        var total = CostSummary.Empty;
        foreach (var key in keys)
        {
            if (byKey.TryGetValue(key, out var part))
                total = total.Plus(part);
        }

        return total;
    }

    /// <summary>The folder path a project row stands for, or null for the pooled "no project" and "other
    /// projects" rows.</summary>
    private static string? ProjectPathOf(StatsGroupedRow row)
    {
        var key = row.Key ?? row.Label;
        return key.Length == 0 || key == NoProjectFilterKey ? null : key;
    }

    /// <summary>"Earlier also at: ..." for a project that moved folders and continues as <paramref name="project"/>;
    /// null when nothing was merged into it.</summary>
    private static string? FormerPathsLine(ProjectAliases aliases, string project) =>
        aliases.FormerPaths(project) is { Count: > 0 } former
            ? string.Format(CultureInfo.CurrentCulture, LocalizationService.Instance["Stats.Project.Tip.FormerPaths"], TextCompose.List(former))
            : null;

    /// <summary>The non-empty parts as tooltip lines, or null when there are none.</summary>
    private static string? JoinLines(params string?[] parts)
    {
        var present = parts.Where(part => !string.IsNullOrEmpty(part)).ToList();
        return present.Count == 0 ? null : string.Join('\n', present);
    }

    /// <summary>A session's cost: priced by its main model and its four token counts. "?*" when that model
    /// has no price (the tooltip line names it), "?" when the session names no model, empty when no
    /// estimate is shown or the session holds no tokens.</summary>
    private static (string Text, string Usd, string? Unpriced) SessionCost(StatsSessionRecord session, StatsCostView costView)
    {
        if (!costView.Active || session.TotalTokens == 0)
            return ("", "", null);

        var summary = string.IsNullOrEmpty(session.MainModel)
            ? CostSummary.Empty
            : costView.Sum([new StatsRecord(
                session.Provider, session.StartDay, session.MainModel, session.Project,
                session.InputTokens, session.OutputTokens, session.CacheCreationTokens, session.CacheReadTokens)]);
        if (summary.AnyPriced)
            return (costView.Text(summary), StatsCostView.UsdForExport(summary), CostService.UnpricedLine(summary));
        return summary.HasUnpriced ? (costView.Text(summary), "", CostService.UnpricedLine(summary)) : ("?", "", null);
    }

    /// <summary>How many characters of the project name a session bar's label keeps.</summary>
    private const int SessionBarProjectChars = 18;

    /// <summary>The current period's own calendar-day length that the figures bar's "per day"
    /// average divides by: the fixed length <see cref="RangeStart"/> used for every named range, but
    /// never longer than the span from the earliest record ever stored up to today - a 12 month
    /// range over three months of data averages over those three months, not over a full year. "All" has
    /// no fixed length and takes that span as is. With no records at all it falls back to one
    /// day.</summary>
    private static int PeriodDayCount(string range, DateOnly from, DateOnly to, IReadOnlyList<StatsRecord> all)
    {
        if (all.Count == 0)
            return 1;

        var sinceFirstRecord = Math.Max(1, to.DayNumber - all.Min(record => record.Day).DayNumber + 1);
        return range == "All" ? sinceFirstRecord : Math.Min(to.DayNumber - from.DayNumber + 1, sinceFirstRecord);
    }

    /// <summary>A language switch while the window is open: the choice labels are looked up again
    /// and every text this view model composes itself (figures, labels, the day heading) is rebuilt
    /// from the records already loaded - no new read.</summary>
    public void RefreshLanguage()
    {
        foreach (var choice in RangeChoices)
            choice.RefreshLabel();
        foreach (var choice in GroupingChoices)
            choice.RefreshLabel();
        foreach (var choice in ColorByChoices)
            choice.RefreshLabel();
        OnPropertyChanged(nameof(ModelFilterText));
        OnPropertyChanged(nameof(ProjectFilterText));
        OnPropertyChanged(nameof(MachineFilterText));
        OnPropertyChanged(nameof(SessionProjectModelHeader));
        UpdateCustomChoiceLabel();
        OnPropertyChanged(nameof(ChartTooltip));
        OnPropertyChanged(nameof(EmptyChartText));
        RequestRebuild(_sourceRecords);
    }

    private static string ShortenTokens(long value, LocalizationService loc) =>
        StatsAggregator.ShortenTokenCount(value, loc["Number.Thousand"], loc["Number.Million"], loc["Number.Billion"]);

    /// <summary>Formats <see cref="StatsAggregator.ComputeHeadlineFigures"/>'s pure result into the
    /// four bound strings the view shows - the only place a shortened number or the dash placeholder for "no
    /// figure to show" gets decided.</summary>
    private static void WriteHeadlineFigures(
        RebuildOutput o, StatsHeadlineFigures figures, long previousTotal, LocalizationService loc,
        StatsCostView costView, IReadOnlyList<StatsRecord> inRange, IReadOnlyList<StatsRecord> previous, CultureInfo displayCulture)
    {
        var thousand = loc["Number.Thousand"];
        var million = loc["Number.Million"];
        var billion = loc["Number.Billion"];

        o.TotalFigureText = StatsAggregator.ShortenTokenCount(figures.Total, thousand, million, billion);
        // Round-half-up by hand: figures.PerDayAverage is a token count divided by a positive day
        // count, so it is never negative, and every other rounding call in this codebase funnels
        // through one shared helper (StatusTextMapTests enforces it) - one built for a usage
        // percentage, not a plain token average, so it does not fit here.
        o.PerDayFigureText = StatsAggregator.ShortenTokenCount((long)(figures.PerDayAverage + 0.5), thousand, million, billion);

        o.PerActiveDayFigureText = figures.ActiveDayCount > 0
            ? StatsAggregator.ShortenTokenCount((long)((double)figures.Total / figures.ActiveDayCount + 0.5), thousand, million, billion)
            : "–";

        if (figures.BusiestDay is { } busiestDay)
        {
            o.BusiestDayFigureText = StatsAggregator.ShortenTokenCount(figures.BusiestDayTotal, thousand, million, billion);
            o.BusiestDayDateText = DateLabels.WeekdayDayMonthShort(busiestDay, displayCulture);
            var busiestCost = costView.Sum(inRange.Where(record => record.Day == busiestDay));
            o.BusiestDayCostText = costView.Text(busiestCost);
            o.BusiestDayCostNote = o.BusiestDayCostText.Length > 0 ? CostService.UnpricedLine(busiestCost) ?? "" : "";
        }
        else
        {
            o.BusiestDayFigureText = "–";
            o.BusiestDayDateText = "";
            o.BusiestDayCostText = "";
            o.BusiestDayCostNote = "";
        }

        // The averages carry the same share of the period's cost as of its tokens.
        var periodCost = costView.Sum(inRange);
        o.PerDayCostText = figures.Total > 0 ? costView.Text(Scaled(periodCost, figures.PerDayAverage / figures.Total)) : "";
        o.PerActiveDayCostText = figures.ActiveDayCount > 0 ? costView.Text(Scaled(periodCost, 1.0 / figures.ActiveDayCount)) : "";
        o.PeriodCostNote = o.PerDayCostText.Length > 0 || o.PerActiveDayCostText.Length > 0
            ? CostService.UnpricedLine(periodCost) ?? ""
            : "";
        var previousCost = costView.Sum(previous);
        var previousCostText = costView.Text(previousCost);
        o.PreviousCostNote = figures.HasPreviousPeriod && previousCostText.Length > 0
            ? CostService.UnpricedLine(previousCost) ?? ""
            : "";

        o.HasPreviousPeriod = figures.HasPreviousPeriod;
        if (figures.HasPreviousPeriod)
        {
            var tokens = StatsAggregator.ShortenTokenCount(previousTotal, thousand, million, billion);
            o.VsPreviousCaption = string.Format(CultureInfo.CurrentCulture, loc["Stats.VsPreviousValue"],
                previousCostText.Length > 0 ? TextCompose.Pair(tokens, previousCostText) : tokens);
            // The one shared percentage-rounding helper (StatusTextMap.UsagePercent) rounds away
            // from zero regardless of sign, which is exactly the "+12%"/"-8%" behaviour this figure
            // wants too.
            var rounded = StatusTextMap.UsagePercent(figures.ChangePercent);
            o.ChangeFigureText = StatusTextMap.FormatPercent(rounded.ToString("+0;-0;+0", CultureInfo.CurrentCulture));
            o.ChangeIsIncrease = rounded >= 0;
        }
        else
        {
            o.VsPreviousCaption = loc["Stats.VsPrevious"];
            o.ChangeFigureText = "–";
            o.ChangeIsIncrease = true;
        }
    }

    private static CostSummary Scaled(CostSummary summary, double factor) =>
        summary with { Usd = summary.Usd * factor };

    /// <summary>Every record from the period compared against - empty for "All", which has no
    /// defined length to mirror.</summary>
    private static List<StatsRecord> PreviousPeriod(IReadOnlyList<StatsRecord> all, StatsPeriod period) =>
        period.HasPrevious
            ? all.Where(record => record.Day >= period.PreviousFrom && record.Day <= period.PreviousTo).ToList()
            : [];

    /// <summary>The days a range covers and the days it is compared against.</summary>
    internal readonly record struct StatsPeriod(DateOnly From, DateOnly To, DateOnly PreviousFrom, DateOnly PreviousTo, bool HasPrevious);

    /// <summary>The days of <paramref name="range"/> as of <paramref name="today"/>. The rolling
    /// ranges end today and are compared with the period of the same length right before them. This
    /// month is compared with the same number of days from the start of the month before (capped at
    /// that month's end); last month is a full calendar month, compared with the full month before. A
    /// custom range runs between its two days (never past today), compared with the same number of
    /// days right before it. "All" has no comparison.</summary>
    internal static StatsPeriod ResolvePeriod(
        string range, DateOnly today, DateOnly customFrom, DateOnly customTo, DateOnly? earliestRecord = null)
    {
        switch (range)
        {
            case "ThisMonth":
            case "LastMonth":
            {
                var first = new DateOnly(today.Year, today.Month, 1);
                if (range == "LastMonth")
                    first = first.AddMonths(-1);
                var last = range == "LastMonth" ? first.AddMonths(1).AddDays(-1) : today;
                var previousFirst = first.AddMonths(-1);
                var previousLast = first.AddDays(-1);
                if (range == "ThisMonth")
                {
                    var sameLength = previousFirst.AddDays(today.DayNumber - first.DayNumber);
                    if (sameLength < previousLast)
                        previousLast = sameLength;
                }

                return new StatsPeriod(first, last, previousFirst, previousLast, true);
            }
            case CustomRange:
            {
                var (from, to) = ClampCustomRange(customFrom, customTo, today, earliestRecord);
                return SameLengthBefore(from, to);
            }
            case "All":
                return new StatsPeriod(DateOnly.MinValue, today, default, default, false);
            default:
                return SameLengthBefore(RangeStart(range, today), today);
        }
    }

    /// <summary>The first day a custom range may start on when nothing is stored yet; also what the
    /// date pickers offer as their earliest day.</summary>
    internal static readonly DateOnly CustomRangeFloor = new(2000, 1, 1);

    /// <summary>A custom range pulled into what can be drawn: no earlier than the earliest stored day
    /// (the first of January 2000 when nothing is stored) and no later than today. A typed date near
    /// the start of the calendar would otherwise reach the date and time conversions out of range or
    /// build one gap-filled bar for every day since. Every custom range passes through here.</summary>
    internal static (DateOnly From, DateOnly To) ClampCustomRange(DateOnly from, DateOnly to, DateOnly today, DateOnly? earliestRecord)
    {
        var floor = earliestRecord is { } earliest && earliest < today ? earliest : CustomRangeFloor < today ? CustomRangeFloor : today;
        var start = from < floor ? floor : from > today ? today : from;
        var end = to < floor ? floor : to > today ? today : to;
        return (start > end ? end : start, end);
    }

    private DateOnly? EarliestRecordDay() => EarliestRecordDay(_sourceRecords);

    private static DateOnly? EarliestRecordDay(IReadOnlyList<StatsRecord> records) =>
        records.Count > 0 ? records.Min(record => record.Day) : null;

    private static StatsPeriod SameLengthBefore(DateOnly from, DateOnly to)
    {
        var previousTo = from.AddDays(-1);
        return new StatsPeriod(from, to, previousTo.AddDays(-(to.DayNumber - from.DayNumber)), previousTo, true);
    }

    /// <summary>The first day a gap-filled by-day chart draws a bar for: the period's own start
    /// where it has one, and otherwise (the whole history, which has no lower bound) the earliest day
    /// actually stored. An empty store falls back to today, so the chart holds exactly one empty bar
    /// rather than a bar for every day since the year 1. Pure so it is unit testable without a
    /// store.</summary>
    internal static DateOnly GapFillStart(DateOnly from, IReadOnlyList<StatsRecord> inRange, DateOnly today)
    {
        // A range that starts at (or before) the custom-range floor has no real start of its own, just
        // like the whole history: its first bar is the earliest stored day.
        if (from > CustomRangeFloor)
            return from;

        return inRange.Count > 0 ? inRange.Min(record => record.Day) : today;
    }

    /// <summary>The text for a raw effort level as <see cref="StatsRecord.Effort"/> stores it: a known
    /// level (low, medium, high, xhigh, max, minimal) in the language, the empty level - a record whose
    /// own source line carried none - as the localized "unknown" text. A level this app does not know
    /// stays as the tool wrote it. Colors still key on the raw level.</summary>
    internal static string ResolveEffortLabel(string effort)
    {
        if (string.IsNullOrEmpty(effort))
            return LocalizationService.Instance["Stats.Effort.Unknown"];

        var key = effort.ToLowerInvariant() switch
        {
            "low" => "Stats.Effort.Low",
            "medium" => "Stats.Effort.Medium",
            "high" => "Stats.Effort.High",
            "xhigh" => "Stats.Effort.XHigh",
            "max" => "Stats.Effort.Max",
            "minimal" => "Stats.Effort.Minimal",
            _ => null,
        };
        return key is null ? effort : LocalizationService.Instance[key];
    }

    /// <summary>What <see cref="Views.Controls.StatsBarChart.Bar.ColorProviderId"/>/<see
    /// cref="Views.Controls.StatsBarChart.Bar.ColorRank"/> resolve into an actual color from, for the
    /// one grouping that produced this bar.</summary>
    private readonly record struct BarColorKey(string ProviderId, int Rank);

    /// <summary>Under project grouping the chart draws this many projects on their own bars and
    /// bundles the rest into one.</summary>
    private const int MaxProjectBars = 10;

    /// <summary>The fixed color key of the bundled "other projects" bar.</summary>
    internal const string OtherProjectsColorKey = "__other";

    /// <summary>One color key per row of <paramref name="groupedRows"/>, same order, same count.
    /// Day/Week stay ("", 0) - unused, since those bars keep the provider-stacked coloring <see
    /// cref="IsStackedByProvider"/> already drives. Effort keys on the raw effort level itself, the
    /// exact string <see cref="ChartPalette.ForProvider"/> already resolves the effort ring's own
    /// slices through. Project keys on the raw project folder, the key <see cref="ProjectColors"/> holds
    /// each project's own resolved color under. Model
    /// counts each model's rank within its own dominant provider across the FULL list, not just the
    /// ring's own top six - the same tie-break <see cref="StatsAggregator.ShareByModel"/> uses to pick
    /// that provider, and the same counting order <see cref="Views.StatsWindow"/>'s own ring-brush
    /// refresh uses, so a model inside the ring's top six always lands on the exact rank - and so the
    /// exact color - its slice already has.</summary>
    private static List<BarColorKey> BuildBarColorKeys(
        StatsGrouping grouping, IReadOnlyList<StatsGroupedRow> groupedRows, IReadOnlyList<StatsRecord> inRange)
    {
        if (grouping == StatsGrouping.Effort)
            return groupedRows.Select(row => new BarColorKey(row.Label, 0)).ToList();

        if (grouping == StatsGrouping.Project)
            return groupedRows.Select(row => new BarColorKey(row.Key ?? row.Label, 0)).ToList();

        if (grouping == StatsGrouping.Model)
        {
            var providerByModel = inRange
                .GroupBy(record => ModelDisplayNames.Resolve(record.Model))
                .ToDictionary(
                    group => group.Key,
                    group => StatsAggregator.DominantProvider(group));

            var rankByProvider = new Dictionary<string, int>();
            var keys = new List<BarColorKey>();
            foreach (var row in groupedRows)
            {
                var providerId = providerByModel.GetValueOrDefault(row.Label, "");
                var rank = rankByProvider.GetValueOrDefault(providerId);
                rankByProvider[providerId] = rank + 1;
                keys.Add(new BarColorKey(providerId, rank));
            }
            return keys;
        }

        return groupedRows.Select(_ => new BarColorKey("", 0)).ToList();
    }

    private DateOnly _monthGridToday;
    private DateOnly _monthGridPeriodStart;
    private DateOnly _monthGridPeriodEnd;
    private double _monthGridAvailableWidth;

    /// <summary>The width the grid has to lay its week columns in (the statistics window feeds its
    /// scroller's width here on every size change). A window that fits more weeks than the twelve
    /// months at the normal cell size makes the grid reach back that far; a change that leaves the
    /// start where it is does nothing, and none of it re-indexes or reloads the store.</summary>
    public double MonthGridAvailableWidth
    {
        get => _monthGridAvailableWidth;
        set
        {
            if (_monthGridAvailableWidth == value)
                return;
            _monthGridAvailableWidth = value;
            if (RecordsLoaded && DesiredMonthGridStart() != MonthGridRangeStart)
                RebuildMonthGrid(_allRecords, MonthGridColorScale);
        }
    }

    private DateOnly DesiredMonthGridStart() =>
        MonthGridStart(Views.Controls.StatsMonthGrid.ColumnsFitting(_monthGridAvailableWidth), _monthGridToday, MonthGridFirstDay);

    private static DateOnly MonthGridStart(int columns, DateOnly today, DayOfWeek firstDay)
    {
        var weekStart = StatsAggregator.WeekStart(today, firstDay);
        var widest = Math.Min(columns, Math.Max(1, (weekStart.DayNumber - DateOnly.MinValue.DayNumber) / 7));
        return StatsMonthGridBuilder.FirstDay(today, weekStart.AddDays(-(widest - 1) * 7));
    }

    private void RebuildMonthGrid(IReadOnlyList<StatsRecord> all, IReadOnlyList<long>? colorScale)
    {
        var costView = new StatsCostView(_cost);
        var monthGrid = StatsMonthGridBuilder.Build(
            all, _monthGridToday, from: DesiredMonthGridStart(), colorScale: colorScale,
            costLine: costView.Active ? records => costView.Line(records) : null);
        ShowMonthGrid(monthGrid);
    }

    private void ShowMonthGrid(StatsMonthGridBuilder.Result monthGrid)
    {
        MonthGridDays = monthGrid.Days;
        MonthGridColorScale = monthGrid.ColorScaleTotals;
        MonthGridRangeStart = monthGrid.RangeStart;
        MonthGridRangeEnd = monthGrid.RangeEnd;
        MonthGridToday = _monthGridToday;
        var (highlightStart, highlightEnd) = MonthGridHighlight(
            _monthGridPeriodStart, _monthGridPeriodEnd, monthGrid.RangeStart, monthGrid.RangeEnd);
        MonthGridHighlightStart = highlightStart;
        MonthGridHighlightEnd = highlightEnd;
    }

    /// <summary>The part of the grid the selected period covers, or none when there is nothing to
    /// tell apart: the whole history (no lower bound) and a period reaching over the entire grid.</summary>
    internal static (DateOnly? Start, DateOnly? End) MonthGridHighlight(
        DateOnly periodStart, DateOnly periodEnd, DateOnly gridStart, DateOnly gridEnd)
    {
        if (periodStart <= gridStart && periodEnd >= gridEnd)
            return (null, null);
        return (periodStart, periodEnd);
    }

    /// <summary>Pure so the boundary logic is unit testable without a store - "All" has no lower
    /// bound at all, everything else is exactly <paramref name="today"/> minus the period's day
    /// count.</summary>
    internal static DateOnly RangeStart(string range, DateOnly today) => range switch
    {
        "Week" => today.AddDays(-6),
        "Month" => today.AddDays(-29),
        "Year" => today.AddMonths(-12).AddDays(1),
        "ThisMonth" => new DateOnly(today.Year, today.Month, 1),
        "LastMonth" => new DateOnly(today.Year, today.Month, 1).AddMonths(-1),
        _ => DateOnly.MinValue,
    };
}
