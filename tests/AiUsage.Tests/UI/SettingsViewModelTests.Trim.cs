using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>"Trim data" on the token usage page: the list of stored deletions, the dialog hand-off, the
/// backup that must succeed before anything is deleted, undo and revoke.</summary>
public partial class SettingsViewModelTests
{
    private static readonly DateOnly TrimDay = new(2026, 5, 1);

    /// <summary>A real index with two providers' rows; returns the data folder and the store.</summary>
    private (string Data, StatsStore Store) BuildTrimStore()
    {
        var data = TempDirectory();
        var store = new StatsStore(data);
        store.AddDelta(
        [
            new StatsRecord("claude", TrimDay, "modelA", "projA", 1000, 0, 0, 0, Machine: ""),
            new StatsRecord("codex", TrimDay, "modelB", "projB", 500, 0, 0, 0, Machine: ""),
        ]);
        return (data, store);
    }

    private static TrimRequest ClaudeRequest(bool backup) =>
        new(new TrimRule(Provider: "claude"), backup);

    private (SettingsViewModel Vm, StatsStore Store, string Data, List<string> Messages) BuildTrim(
        Func<string, string?>? askForBackupSavePath = null, Func<TrimDataModel, TrimRequest?>? askTrim = null)
    {
        var (data, store) = BuildTrimStore();
        var messages = new List<string>();
        var (vm, _) = Build(new AppSettings { MachineId = OwnPc }, dataDirectory: data, statsStore: store,
            askForBackupSavePath: askForBackupSavePath, showMessage: messages.Add);
        if (askTrim is not null)
            vm.AskTrim = askTrim;
        vm.TrimListLoadTask.GetAwaiter().GetResult();
        return (vm, store, data, messages);
    }

    private static long Remaining(StatsStore store, string provider) => store.Count(new TrimRule(Provider: provider)).Tokens;

    [Fact]
    public void Without_a_stored_deletion_the_list_is_empty_and_nothing_can_be_undone()
    {
        var (vm, _, data, _) = BuildTrim();
        IndexPools.Release(data);

        Assert.Empty(vm.TrimRules);
        Assert.False(vm.HasTrimRules);
        Assert.False(vm.CanUndoTrim);
        Assert.Equal("", vm.UndoTrimText);
    }

    [Fact]
    public async Task A_confirmed_deletion_without_a_backup_removes_the_data_and_lists_it()
    {
        var (vm, store, data, messages) = BuildTrim();

        await vm.RunTrimAsync(ClaudeRequest(backup: false));
        await vm.TrimListLoadTask;
        var left = (Remaining(store, "claude"), Remaining(store, "codex"));
        IndexPools.Release(data);

        Assert.Equal((0L, 500L), left);
        Assert.Empty(messages);
        var row = Assert.Single(vm.TrimRules);
        Assert.Contains("Claude", row.Summary);
        Assert.True(vm.HasTrimRules);
        Assert.True(vm.CanUndoTrim);
        Assert.Contains(vm.UndoTrimDate!.Value.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture), vm.UndoTrimText);
        Assert.False(vm.IsDataWorkBusy);
    }

    [Fact]
    public async Task A_cancelled_backup_picker_deletes_nothing()
    {
        var (vm, store, data, messages) = BuildTrim(askForBackupSavePath: _ => null);

        await vm.RunTrimAsync(ClaudeRequest(backup: true));
        var left = Remaining(store, "claude");
        IndexPools.Release(data);

        Assert.Equal(1000L, left);
        Assert.Empty(vm.TrimRules);
        Assert.Empty(messages);
        Assert.False(vm.IsDataWorkBusy);
    }

    [Fact]
    public async Task A_backup_that_cannot_be_written_deletes_nothing_and_says_so()
    {
        var blocker = Path.Combine(TempDirectory(), "file.txt");
        File.WriteAllText(blocker, "x");
        var (vm, store, data, messages) = BuildTrim(askForBackupSavePath: _ => Path.Combine(blocker, "b.zip"));

        await vm.RunTrimAsync(ClaudeRequest(backup: true));
        var left = Remaining(store, "claude");
        IndexPools.Release(data);

        Assert.Equal(1000L, left);
        Assert.Empty(vm.TrimRules);
        Assert.Equal([Loc("Settings.Trim.BackupFailed")], messages);
        Assert.False(vm.IsDataWorkBusy);
    }

    [Fact]
    public async Task A_saved_backup_comes_first_and_the_deletion_then_runs()
    {
        var zip = Path.Combine(TempDirectory(), "trim.zip");
        var (vm, store, data, messages) = BuildTrim(askForBackupSavePath: _ => zip);

        await vm.RunTrimAsync(ClaudeRequest(backup: true));
        await vm.TrimListLoadTask;
        var left = Remaining(store, "claude");
        IndexPools.Release(data);

        Assert.True(File.Exists(zip));
        Assert.Equal(0L, left);
        Assert.Empty(messages);
        Assert.Single(vm.TrimRules);
    }

    [Fact]
    public async Task Undo_puts_the_data_back_and_empties_the_list()
    {
        var (vm, store, data, _) = BuildTrim();
        await vm.RunTrimAsync(ClaudeRequest(backup: false));
        Assert.True(vm.UndoLastTrimCommand.CanExecute(null));

        await vm.UndoLastTrimCommand.ExecuteAsync(null);
        var back = Remaining(store, "claude");
        IndexPools.Release(data);

        Assert.Equal(1000L, back);
        Assert.Empty(vm.TrimRules);
        Assert.False(vm.CanUndoTrim);
    }

    [Fact]
    public async Task Revoking_a_rule_keeps_the_data_deleted_and_empties_the_list()
    {
        var (vm, store, data, _) = BuildTrim();
        await vm.RunTrimAsync(ClaudeRequest(backup: false));
        var id = store.ListTrimRules().Single().Id;

        await vm.RemoveTrimRuleCommand.ExecuteAsync(id);
        var left = Remaining(store, "claude");
        IndexPools.Release(data);

        Assert.Equal(0L, left);
        Assert.Empty(vm.TrimRules);
        Assert.False(vm.HasTrimRules);
    }

    [Fact]
    public async Task A_dialog_that_was_cancelled_changes_nothing()
    {
        TrimDataModel? shown = null;
        var (vm, store, data, _) = BuildTrim(askTrim: model => { shown = model; return null; });

        await vm.OpenTrimDialogCommand.ExecuteAsync(null);
        var left = Remaining(store, "claude");
        IndexPools.Release(data);

        Assert.NotNull(shown);
        Assert.Equal(["claude", "codex"], shown!.ProviderPicks.Skip(1).Select(p => p.Value));
        Assert.Equal(1000L, left);
        Assert.Empty(vm.TrimRules);
    }

    [Fact]
    public async Task A_dialog_that_was_confirmed_runs_the_deletion()
    {
        var (vm, store, data, _) = BuildTrim(askTrim: _ => ClaudeRequest(backup: false));

        await vm.OpenTrimDialogCommand.ExecuteAsync(null);
        var left = Remaining(store, "claude");
        IndexPools.Release(data);

        Assert.Equal(0L, left);
        Assert.Single(vm.TrimRules);
    }

    [Fact]
    public void A_row_reads_selection_date_amount_and_the_future_mark()
    {
        var (vm, _, data, _) = BuildTrim();
        IndexPools.Release(data);
        var created = new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);

        vm.ShowTrimRules(
        [
            new StoredTrimRule(2, created, new TrimRule("codex", Future: true), 12_400_000, "b.zip", true),
            new StoredTrimRule(1, created.AddDays(-9), new TrimRule(Project: "plain"), 900, "a.zip", false),
        ], canUndo: true);

        Assert.Equal(2, vm.TrimRules.Count);
        var first = vm.TrimRules[0];
        Assert.Equal(2, first.Id);
        Assert.Contains("Codex", first.Summary);
        Assert.Contains(Loc("Settings.Trim.Future"), first.Meta);
        Assert.Contains(created.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture), first.Meta);
        Assert.DoesNotContain(Loc("Settings.Trim.Future"), vm.TrimRules[1].Meta);
        Assert.True(vm.CanUndoTrim);
        Assert.Contains(created.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture), vm.UndoTrimText);

        vm.ShowTrimRules([], canUndo: true);
        Assert.False(vm.CanUndoTrim);
        Assert.Equal("", vm.UndoTrimText);
    }

    [Fact]
    public void Project_map_rows_list_and_revoke()
    {
        var settings = new AppSettings();
        settings.StatsProjectNames[@"C:\Work\App"] = "The app";
        settings.StatsProjectMerges[@"C:\Work\Old"] = @"C:\Work\App";
        var (vm, _) = Build(settings);
        var changed = 0;
        vm.StatsDisplayChanged += (_, _) => changed++;

        Assert.True(vm.HasProjectMapRows);
        Assert.Equal(2, vm.ProjectMapRows.Count);
        Assert.Contains("App", vm.ProjectMapRows[0].Text);
        Assert.Contains("The app", vm.ProjectMapRows[0].Text);
        Assert.False(vm.ProjectMapRows[0].IsMerge);
        Assert.True(vm.ProjectMapRows[1].IsMerge);

        vm.RemoveProjectMapRowCommand.Execute(vm.ProjectMapRows[1]);
        Assert.Empty(settings.StatsProjectMerges);
        Assert.Single(vm.ProjectMapRows);

        vm.RemoveProjectMapRowCommand.Execute(vm.ProjectMapRows[0]);
        Assert.Empty(settings.StatsProjectNames);
        Assert.False(vm.HasProjectMapRows);
        Assert.Equal(2, changed);
    }
}
