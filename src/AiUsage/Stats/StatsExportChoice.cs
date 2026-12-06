using System.Collections.ObjectModel;
using AiUsage.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.Stats;

/// <summary>The file format of the statistics export.</summary>
public enum StatsExportFormat
{
    Csv,
    Json,
}

/// <summary>The parts of the statistics export the user can pick; each covers a fixed set of section
/// names (see <see cref="StatsExportBuilder.PartOf"/>).</summary>
[Flags]
public enum StatsExportParts
{
    None = 0,

    /// <summary>total, by_provider, by_model, by_project, by_effort, top_projects, cache_split, figures, limits.</summary>
    Totals = 1,

    /// <summary>by_day, by_hour, by_weekday_hour.</summary>
    Timeline = 2,

    /// <summary>sessions.</summary>
    Sessions = 4,

    /// <summary>rows: one line per stored record.</summary>
    Rows = 8,

    /// <summary>quota_history: one line per recorded quota reading. Not part of <see cref="All"/>: it is
    /// a different kind of figure, so the dialog starts with it off.</summary>
    QuotaHistory = 16,

    All = Totals | Timeline | Sessions | Rows,
}

/// <summary>The days and providers an export covers: a range of the statistics window (its value, and for
/// the custom range the two days) and the providers to count, empty for all of them. The export dialog
/// starts from the window's own and hands back what the user set; it never changes the window.</summary>
public sealed record StatsExportScope(string Range, DateOnly CustomFrom, DateOnly CustomTo, IReadOnlyList<string> Providers)
{
    /// <summary>The week range, every provider; the custom days start on the last 30 days.</summary>
    public static StatsExportScope CreateDefault()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return new StatsExportScope("Week", StatsViewModel.RangeStart("Month", today), today, []);
    }
}

/// <summary>What the export dialog hands back: the format, the parts to write and the days and providers
/// they cover (null: the statistics window's own range and providers).</summary>
public sealed record StatsExportChoice(StatsExportFormat Format, StatsExportParts Parts, StatsExportScope? Scope = null)
{
    /// <summary>CSV with every part, what the dialog shows on its first open.</summary>
    public static StatsExportChoice Default { get; } = new(StatsExportFormat.Csv, StatsExportParts.All);
}

/// <summary>The state behind the export dialog's controls: one format, any set of parts, a range (with
/// two days for the custom one), the providers to count, and whether the export button is enabled (a part
/// and a provider picked, both days set for a custom range).</summary>
public sealed partial class StatsExportChoiceModel : ObservableObject
{
    private string _range;

    public StatsExportChoiceModel(StatsExportChoice choice)
    {
        _format = choice.Format;
        _totals = choice.Parts.HasFlag(StatsExportParts.Totals);
        _timeline = choice.Parts.HasFlag(StatsExportParts.Timeline);
        _sessions = choice.Parts.HasFlag(StatsExportParts.Sessions);
        _rows = choice.Parts.HasFlag(StatsExportParts.Rows);
        _quotaHistory = choice.Parts.HasFlag(StatsExportParts.QuotaHistory);

        var scope = choice.Scope ?? StatsExportScope.CreateDefault();
        foreach (var (labelKey, value) in StatsViewModel.RangeChoiceKeys)
            RangeChoices.Add(new Choice<string>(labelKey, value));
        _range = RangeChoices.Any(item => item.Value == scope.Range) ? scope.Range : StatsExportScope.CreateDefault().Range;
        Choice.Select(RangeChoices, _range);
        _customFromDate = scope.CustomFrom.ToDateTime(TimeOnly.MinValue);
        _customToDate = scope.CustomTo.ToDateTime(TimeOnly.MinValue);

        foreach (var id in ProviderCoverage.IndexedProviderIds)
        {
            var option = new StatsProviderOption(id, StatsViewModel.ProviderDisplayNames.GetValueOrDefault(id, id));
            option.SetChecked(StatsProviderSelection.IsActive(scope.Providers, id));
            ProviderOptions.Add(option);
        }
    }

    /// <summary>The ranges of the statistics window, each row with its own selected flag; the dialog's own
    /// copy, so picking one never moves the window's range.</summary>
    public ObservableCollection<Choice<string>> RangeChoices { get; } = [];

    /// <summary>One pill per provider, lit while the provider counts; the dialog's own copy of the
    /// window's provider filter.</summary>
    public ObservableCollection<StatsProviderOption> ProviderOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCsv), nameof(IsJson))]
    private StatsExportFormat _format;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _totals;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _timeline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _sessions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _rows;

    /// <summary>The quota history; the model and project filters never apply to it, which the dialog says.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private bool _quotaHistory;

    /// <summary>The first day of the custom range, as the date picker holds it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private DateTime? _customFromDate;

    /// <summary>The last day of the custom range, as the date picker holds it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    private DateTime? _customToDate;

    /// <summary>The range row a ComboBox binds its selected item to.</summary>
    public Choice<string>? SelectedRangeChoice
    {
        get => RangeChoices.FirstOrDefault(item => item.IsSelected);
        set
        {
            if (value is null || value.Value == _range)
                return;

            _range = value.Value;
            Choice.Select(RangeChoices, _range);
            OnPropertyChanged(nameof(SelectedRangeChoice));
            OnPropertyChanged(nameof(IsCustomRange));
            OnPropertyChanged(nameof(CanExport));
        }
    }

    /// <summary>True while the two day pickers are needed.</summary>
    public bool IsCustomRange => _range == StatsViewModel.CustomRange;

    /// <summary>True while every provider counts (every pill lit).</summary>
    public bool AllProvidersChecked => ProviderOptions.All(option => option.IsChecked);

    /// <summary>True while some provider is switched off, so the "all" button has something to do.</summary>
    public bool CanSelectAllProviders => !AllProvidersChecked;

    /// <summary>A click on one provider pill: switches that provider on or off.</summary>
    [RelayCommand]
    private void ToggleProvider(string provider)
    {
        if (ProviderOptions.FirstOrDefault(option => option.Value == provider) is { } option)
            option.SetChecked(!option.IsChecked);
        ProvidersChanged();
    }

    /// <summary>A click on the "all" pill: every provider counts.</summary>
    [RelayCommand]
    private void SelectAllProviders()
    {
        foreach (var option in ProviderOptions)
            option.SetChecked(true);
        ProvidersChanged();
    }

    private void ProvidersChanged()
    {
        OnPropertyChanged(nameof(AllProvidersChecked));
        OnPropertyChanged(nameof(CanSelectAllProviders));
        OnPropertyChanged(nameof(CanExport));
    }

    /// <summary>Bound to the CSV radio button; only a check changes the format, the uncheck that
    /// follows a click on the other button is ignored.</summary>
    public bool IsCsv
    {
        get => Format == StatsExportFormat.Csv;
        set
        {
            if (value)
                Format = StatsExportFormat.Csv;
        }
    }

    /// <summary>Bound to the JSON radio button, see <see cref="IsCsv"/>.</summary>
    public bool IsJson
    {
        get => Format == StatsExportFormat.Json;
        set
        {
            if (value)
                Format = StatsExportFormat.Json;
        }
    }

    public StatsExportParts Parts =>
        (Totals ? StatsExportParts.Totals : 0)
        | (Timeline ? StatsExportParts.Timeline : 0)
        | (Sessions ? StatsExportParts.Sessions : 0)
        | (Rows ? StatsExportParts.Rows : 0)
        | (QuotaHistory ? StatsExportParts.QuotaHistory : 0);

    /// <summary>False with nothing picked (an export with no section would be a header only), with no
    /// provider counting, or with a custom range that lacks a day.</summary>
    public bool CanExport =>
        Parts != StatsExportParts.None
        && ProviderOptions.Any(option => option.IsChecked)
        && (!IsCustomRange || (CustomFromDate is not null && CustomToDate is not null));

    /// <summary>The picked range and providers; every provider lit is the empty list (all).</summary>
    public StatsExportScope ToScope()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var first = CustomFromDate is { } from ? DateOnly.FromDateTime(from) : today;
        var last = CustomToDate is { } to ? DateOnly.FromDateTime(to) : today;
        return new StatsExportScope(
            _range,
            first <= last ? first : last,
            first <= last ? last : first,
            AllProvidersChecked ? [] : [.. ProviderOptions.Where(option => option.IsChecked).Select(option => option.Value)]);
    }

    public StatsExportChoice ToChoice() => new(Format, Parts, ToScope());
}
