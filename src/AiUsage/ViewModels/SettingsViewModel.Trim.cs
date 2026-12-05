using System.Collections.ObjectModel;
using System.Globalization;
using AiUsage.Services;
using AiUsage.Stats;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiUsage.ViewModels;

/// <summary>One stored deletion as the list under "Trim data" shows it: what its selection was, and
/// the line under it (when it was made, how many tokens it removed, whether it also drops new data).</summary>
public sealed record TrimRuleRow(long Id, string Summary, string Meta);

/// <summary>"Trim data" on the token usage page: the dialog, the list of stored deletions with their
/// "revoke" buttons, and the undo of the newest one.</summary>
public sealed partial class SettingsViewModel
{
    /// <summary>The stored deletions, newest first.</summary>
    public ObservableCollection<TrimRuleRow> TrimRules { get; } = [];

    public bool HasTrimRules => TrimRules.Count > 0;

    /// <summary>True while the newest deletion can still be undone (its safety copy is there).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UndoTrimText))]
    private bool _canUndoTrim;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UndoTrimText))]
    private DateTimeOffset? _undoTrimDate;

    /// <summary>"Undo last deletion (12/5/2026)"; empty while there is nothing to undo.</summary>
    public string UndoTrimText =>
        CanUndoTrim && UndoTrimDate is { } date
            ? LocalizationService.Instance.Format("Settings.Trim.Undo", date.ToLocalTime().ToString("d", CultureInfo.CurrentCulture))
            : "";

    /// <summary>Shows the dialog and returns what the user confirmed (null: cancelled). Replaced in tests.</summary>
    internal Func<TrimDataModel, TrimRequest?> AskTrim { get; set; } =
        model => Views.TrimDataDialog.Ask(null, model);

    internal Task TrimListLoadTask { get; private set; } = Task.CompletedTask;

    private int _trimListSequence;

    private bool CanRunTrimAction() => !IsDataWorkBusy && !IsBackupBusy && !IsMovingData;

    /// <summary>The name of an imported PC (the label the rows were filed under) as the list of other PCs
    /// shows it; an unknown label reads "Unknown PC".</summary>
    private string MachineNameFor(string machine)
    {
        if (machine.Length == 0)
            return TrimRuleText.MachineLabel(machine);

        var known = _settings.ImportedMachines.FirstOrDefault(entry => entry.Id == machine);
        return known is not null ? known.Name : LocalizationService.Instance["Settings.Machine.Unknown"];
    }

    private TrimRuleRow ToRow(StoredTrimRule stored)
    {
        var loc = LocalizationService.Instance;
        var amount = StatsAggregator.ShortenTokenCount(
            stored.DeletedTokens, loc["Number.Thousand"], loc["Number.Million"], loc["Number.Billion"]);
        var parts = new List<string>
        {
            loc.Format("Settings.Trim.Deleted", stored.CreatedUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)),
            TextCompose.Tokens(amount, loc["Stats.TokenUnit"], stored.DeletedTokens),
        };
        if (stored.Rule.Future)
            parts.Add(loc["Settings.Trim.Future"]);
        return new TrimRuleRow(stored.Id, TrimRuleText.Summary(stored.Rule, MachineNameFor), TextCompose.PairAll(parts));
    }

    /// <summary>Shows the given deletions (and the undo button) as the page lists them.</summary>
    internal void ShowTrimRules(IReadOnlyList<StoredTrimRule> rules, bool canUndo)
    {
        TrimRules.Clear();
        foreach (var rule in rules)
            TrimRules.Add(ToRow(rule));
        UndoTrimDate = rules.Count > 0 ? rules[0].CreatedUtc : null;
        CanUndoTrim = canUndo && rules.Count > 0;
        OnPropertyChanged(nameof(HasTrimRules));
    }

    /// <summary>Reads the stored deletions off the UI thread; a later read wins over an earlier one.</summary>
    private async Task RebuildTrimListAsync()
    {
        if (!_readsMachineList)
            return;

        var sequence = ++_trimListSequence;
        var (rules, canUndo) = await Task.Run(() => (_statsStore.ListTrimRules(), _statsStore.CanUndoLastTrim));
        if (sequence == _trimListSequence)
            UiThread.Run(() => ShowTrimRules(rules, canUndo));
    }

    private void StartTrimList()
    {
        TrimListLoadTask = RebuildTrimListAsync();
    }

    /// <summary>Opens the dialog; a confirmed deletion runs after it closed (with the backup first when it asked for one).</summary>
    [RelayCommand(CanExecute = nameof(CanRunTrimAction))]
    private async Task OpenTrimDialogAsync()
    {
        if (!_readsMachineList)
            return;

        TrimChoices choices;
        IsDataWorkBusy = true;
        try
        {
            choices = await Task.Run(() => _statsStore.ListTrimChoices());
        }
        finally
        {
            IsDataWorkBusy = false;
        }

        var request = AskTrim(new TrimDataModel(choices, _statsStore.Count, MachineNameFor));
        if (request is not null)
            await RunTrimAsync(request);
    }

    /// <summary>The deletion itself. With a backup asked for, a cancelled picker or a failed write stops here:
    /// nothing is deleted.</summary>
    internal async Task RunTrimAsync(TrimRequest request)
    {
        IsDataWorkBusy = true;
        try
        {
            if (request.SaveBackup && await SaveBackupFileAsync("Settings.Trim.BackupFailed") != BackupOutcome.Saved)
                return;

            var result = await Task.Run(() => _statsStore.Delete(request.Rule));
            if (!result.Succeeded)
            {
                _showMessage(LocalizationService.Instance["Settings.Trim.Failed"]);
                return;
            }
        }
        finally
        {
            IsDataWorkBusy = false;
        }

        await AfterTrimChangeAsync();
    }

    /// <summary>Takes the new state of the index into the page and the open statistics window.</summary>
    private async Task AfterTrimChangeAsync()
    {
        await RebuildTrimListAsync();
        await LoadStatsIndexInfoAsync();
        StatsIndexerService.Shared?.RefreshSnapshotInBackground();
    }

    /// <summary>Removes one stored deletion (the rule only: the data it deleted does not come back, and new data it
    /// kept out is stored again).</summary>
    [RelayCommand(CanExecute = nameof(CanRunTrimAction))]
    private async Task RemoveTrimRuleAsync(long id)
    {
        if (!_readsMachineList)
            return;

        bool removed;
        IsDataWorkBusy = true;
        try
        {
            removed = await Task.Run(() => _statsStore.RemoveTrimRule(id));
        }
        finally
        {
            IsDataWorkBusy = false;
        }

        if (!removed)
            _showMessage(LocalizationService.Instance["Settings.Trim.Failed"]);
        await AfterTrimChangeAsync();
    }

    /// <summary>Puts the newest deletion's data back from its safety copy and removes its rule.</summary>
    [RelayCommand(CanExecute = nameof(CanRunTrimAction))]
    private async Task UndoLastTrimAsync()
    {
        if (!_readsMachineList)
            return;

        bool undone;
        IsDataWorkBusy = true;
        try
        {
            undone = await Task.Run(() => _statsStore.UndoLastTrim());
        }
        finally
        {
            IsDataWorkBusy = false;
        }

        if (!undone)
            _showMessage(LocalizationService.Instance["Settings.Trim.UndoFailed"]);
        await AfterTrimChangeAsync();
    }
}
