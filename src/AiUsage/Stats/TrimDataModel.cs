using System.Collections.ObjectModel;
using System.Globalization;
using AiUsage.Services;
using AiUsage.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AiUsage.Stats;

/// <summary>What the trim dialog hands back on a confirmed deletion: the rule and whether a backup file is
/// saved first.</summary>
public sealed record TrimRequest(TrimRule Rule, bool SaveBackup);

/// <summary>One entry of a picker: the value the rule gets (null = any) and the text shown for it.</summary>
public sealed record TrimPick(string? Value, string Label)
{
    // Screen readers name a combo box item by its text, which is the label, not the record dump.
    public override string ToString() => Label;
}

/// <summary>
/// The state behind the "Trim data" dialog: a time range (a preset or two own days), one provider, project,
/// model and PC (each "all" or a value present in the index), the two option boxes, a live preview of what
/// the rule would delete, and the confirm step. The preview is counted off the UI thread; a count that
/// is outdated by a newer change is dropped. Deleting needs a counted, non-empty preview (a rule that also
/// covers the future needs none).
/// </summary>
public sealed partial class TrimDataModel : ObservableObject
{
    private readonly Func<TrimRule, TrimPreview> _count;
    private readonly Func<DateOnly> _today;
    private string _range;
    private int _sequence;

    public TrimDataModel(
        TrimChoices choices, Func<TrimRule, TrimPreview> count, Func<string, string>? machineLabel = null, Func<DateOnly>? today = null)
    {
        _count = count;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        var todayValue = _today();

        var loc = LocalizationService.Instance;
        foreach (var (labelKey, value) in StatsViewModel.RangeChoiceKeys)
            RangeChoices.Add(new Choice<string>(labelKey, value));
        _range = "All";
        Choice.Select(RangeChoices, _range);
        _customFromDate = (choices.FirstDay ?? StatsViewModel.RangeStart("Month", todayValue)).ToDateTime(TimeOnly.MinValue);
        _customToDate = (choices.LastDay ?? todayValue).ToDateTime(TimeOnly.MinValue);

        var all = loc["Trim.Dialog.All"];
        ProviderPicks = [new TrimPick(null, all), .. choices.Providers.Select(id => new TrimPick(id, StatsViewModel.ProviderDisplayNames.GetValueOrDefault(id, id)))];
        var projectLabels = ProjectLabels.For(choices.Projects);
        ProjectPicks = [new TrimPick(null, all), .. choices.Projects.Select(project => new TrimPick(project, projectLabels.GetValueOrDefault(project, project))).OrderBy(pick => pick.Label, StringComparer.CurrentCultureIgnoreCase)];
        ModelPicks = [new TrimPick(null, all), .. ModelPicksFor(choices.Models)];
        var label = machineLabel ?? TrimRuleText.MachineLabel;
        MachinePicks = [new TrimPick(null, all), .. choices.Machines.Select(machine => new TrimPick(machine, label(machine)))];
        _selectedProvider = ProviderPicks[0];
        _selectedProject = ProjectPicks[0];
        _selectedModel = ModelPicks[0];
        _selectedMachine = MachinePicks[0];

        RefreshPreview();
    }

    /// <summary>The ranges of the statistics window (the dialog's own copy), "All" first picked.</summary>
    public ObservableCollection<Choice<string>> RangeChoices { get; } = [];

    public IReadOnlyList<TrimPick> ProviderPicks { get; }

    /// <summary>Each model under the name the statistics window shows; two raw ids that share a
    /// name (dated variants) keep the raw id in brackets so the user can still tell them apart.</summary>
    internal static IEnumerable<TrimPick> ModelPicksFor(IEnumerable<string> models)
    {
        var named = models.Select(model => (Model: model, Name: ModelDisplayNames.Resolve(model))).ToList();
        var shared = named.GroupBy(pick => pick.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        return named
            .Select(pick => new TrimPick(pick.Model, shared.Contains(pick.Name) ? $"{pick.Name} ({pick.Model})" : pick.Name))
            .OrderBy(pick => pick.Label, StringComparer.CurrentCultureIgnoreCase);
    }

    public IReadOnlyList<TrimPick> ProjectPicks { get; }

    public IReadOnlyList<TrimPick> ModelPicks { get; }

    public IReadOnlyList<TrimPick> MachinePicks { get; }

    [ObservableProperty]
    private TrimPick _selectedProvider;

    [ObservableProperty]
    private TrimPick _selectedProject;

    [ObservableProperty]
    private TrimPick _selectedModel;

    [ObservableProperty]
    private TrimPick _selectedMachine;

    /// <summary>The first day of the custom range, as the date picker holds it.</summary>
    [ObservableProperty]
    private DateTime? _customFromDate;

    /// <summary>The last day of the custom range, as the date picker holds it.</summary>
    [ObservableProperty]
    private DateTime? _customToDate;

    /// <summary>Also drop new data of this provider, project and model from now on (default off).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private bool _future;

    /// <summary>Ask for a place to save a full backup before deleting (default on).</summary>
    [ObservableProperty]
    private bool _saveBackup = true;

    /// <summary>True while the confirm question lies over the form (which stays visible, but locked).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsForm), nameof(ConfirmText))]
    private bool _isConfirming;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewText), nameof(HasMatch), nameof(CanDelete), nameof(IsPreviewReady), nameof(ConfirmText), nameof(SpaceText), nameof(HasSpace))]
    private TrimPreview? _preview;

    public bool IsForm => !IsConfirming;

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
            RefreshPreview();
        }
    }

    /// <summary>True while the two day pickers are needed.</summary>
    public bool IsCustomRange => _range == StatsViewModel.CustomRange;

    /// <summary>The counting of the latest change (for tests: awaiting it settles the preview).</summary>
    internal Task PreviewTask { get; private set; } = Task.CompletedTask;

    /// <summary>True once the current selection has been counted.</summary>
    public bool IsPreviewReady => Preview is not null;

    /// <summary>True when the selection matches stored data.</summary>
    public bool HasMatch => Preview is { IsEmpty: false };

    /// <summary>The line under the options: what the selection holds, or that it holds nothing.</summary>
    public string PreviewText => Preview is { } preview ? FormatPreview(preview) : "";

    /// <summary>The line under the preview: about how much disk space the deletion frees; empty when it
    /// frees nothing.</summary>
    public string SpaceText => Preview is { IsEmpty: false, Bytes: > 0 } preview ? FormatSpace(preview.Bytes) : "";

    /// <summary>True while <see cref="SpaceText"/> has something to say.</summary>
    public bool HasSpace => SpaceText.Length > 0;

    /// <summary>Delete is possible when the selection holds data, or when it also covers the future
    /// (a rule that only blocks what comes later).</summary>
    public bool CanDelete => IsPreviewReady && (HasMatch || Future);

    /// <summary>The question of the confirm step: the amount, the space it frees, and what else happens.</summary>
    public string ConfirmText
    {
        get
        {
            var loc = LocalizationService.Instance;
            var text = HasMatch
                ? loc.Format("Trim.Confirm.Body", FormatPreview(Preview!.Value))
                : loc["Trim.Confirm.BodyNone"];
            if (HasSpace)
                text = TextCompose.Sentences(text, SpaceText);
            if (Future)
                text = TextCompose.Sentences(text, loc["Trim.Confirm.Future"]);
            if (SaveBackup)
                text = TextCompose.Sentences(text, loc["Trim.Confirm.Backup"]);
            return TextCompose.Sentences(text, loc["Trim.Confirm.Undo"]);
        }
    }

    partial void OnSelectedProviderChanged(TrimPick value) => RefreshPreview();

    partial void OnSelectedProjectChanged(TrimPick value) => RefreshPreview();

    partial void OnSelectedModelChanged(TrimPick value) => RefreshPreview();

    partial void OnSelectedMachineChanged(TrimPick value) => RefreshPreview();

    partial void OnCustomFromDateChanged(DateTime? value) => RefreshPreview();

    partial void OnCustomToDateChanged(DateTime? value) => RefreshPreview();

    partial void OnSaveBackupChanged(bool value) => OnPropertyChanged(nameof(ConfirmText));

    partial void OnFutureChanged(bool value)
    {
        OnPropertyChanged(nameof(ConfirmText));
        RefreshPreview();
    }

    /// <summary>The days of the picked range: both null for "all time".</summary>
    private (DateOnly? From, DateOnly? To)? Days()
    {
        if (_range == "All")
            return (null, null);

        if (_range == StatsViewModel.CustomRange)
        {
            if (CustomFromDate is not { } from || CustomToDate is not { } to)
                return null;
            var first = DateOnly.FromDateTime(from);
            var last = DateOnly.FromDateTime(to);
            return first <= last ? (first, last) : (last, first);
        }

        var period = StatsViewModel.ResolvePeriod(_range, _today(), default, default);
        return (period.From, period.To);
    }

    /// <summary>The rule the form describes; null while it is incomplete (a custom range with a day missing).</summary>
    internal TrimRule? BuildRule() =>
        Days() is { } days
            ? new TrimRule(SelectedProvider.Value, days.From, days.To, SelectedProject.Value, SelectedModel.Value, SelectedMachine.Value, Future)
            : null;

    private void RefreshPreview()
    {
        var sequence = ++_sequence;
        Preview = null;
        if (BuildRule() is not { } rule)
        {
            PreviewTask = Task.CompletedTask;
            return;
        }

        PreviewTask = CountAsync(rule, sequence);
    }

    private async Task CountAsync(TrimRule rule, int sequence)
    {
        var preview = await Task.Run(() => _count(rule)).ConfigureAwait(false);
        UiThread.Run(() =>
        {
            if (sequence == _sequence)
                Preview = preview;
        });
    }

    /// <summary>"12.4 M tokens, on 37 days, 214 sessions", or that nothing matches.</summary>
    internal static string FormatPreview(TrimPreview preview)
    {
        var loc = LocalizationService.Instance;
        if (preview.IsEmpty)
            return loc["Trim.Preview.None"];

        var amount = StatsAggregator.ShortenTokenCount(
            preview.Tokens, loc["Number.Thousand"], loc["Number.Million"], loc["Number.Billion"]);
        var parts = new List<string> { TextCompose.Tokens(amount, loc["Stats.TokenUnit"], preview.Tokens) };
        if (preview.Days > 0)
            parts.Add(loc.FormatCount("Trim.Preview.Days", preview.Days, preview.Days.ToString("N0", CultureInfo.CurrentCulture)));
        if (preview.Sessions > 0)
            parts.Add(loc.FormatCount("Trim.Preview.Sessions", preview.Sessions, preview.Sessions.ToString("N0", CultureInfo.CurrentCulture)));
        return TextCompose.List(parts);
    }

    /// <summary>"Frees about 3.1 MB of disk space"; anything under a kilobyte reads as one.</summary>
    internal static string FormatSpace(long bytes) =>
        LocalizationService.Instance.Format("Trim.Preview.Space", SettingsViewModel.FormatHistorySize(Math.Max(bytes, 1024)));

    /// <summary>The request a confirmed deletion hands back; null while the form cannot delete.</summary>
    public TrimRequest? ToRequest() =>
        CanDelete && BuildRule() is { } rule ? new TrimRequest(rule, SaveBackup) : null;
}
