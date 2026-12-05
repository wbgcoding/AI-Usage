using System.Globalization;
using AiUsage.Services;
using AiUsage.Stats;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The state behind the trim dialog: the rule the form builds, the live preview and what it
/// allows, and the readable summary of a stored rule.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class TrimDataModelTests
{
    private static readonly DateOnly Today = new(2026, 12, 5);

    private static TrimChoices Choices() => new(
        ["claude", "codex"], [@"C:\work\alpha", @"D:\other\alpha", "plain"], ["model-a", "model-b"], ["", "pc-2"],
        new DateOnly(2026, 1, 10), new DateOnly(2026, 11, 30));

    private static TrimDataModel Build(Func<TrimRule, TrimPreview>? count = null, Func<string, string>? machineLabel = null)
    {
        var model = new TrimDataModel(Choices(), count ?? (_ => new TrimPreview(12_400_000, 300, 37, 214)), machineLabel, () => Today);
        model.PreviewTask.GetAwaiter().GetResult();
        return model;
    }

    private static string Loc(string key) => LocalizationService.Instance[key];

    [Fact]
    public void The_form_starts_on_all_time_and_every_provider_project_model_and_pc()
    {
        var model = Build();

        Assert.Equal(new TrimRule(null, null, null, null, null, null, false), model.BuildRule());
        Assert.False(model.Future);
        Assert.True(model.SaveBackup);
        Assert.False(model.IsConfirming);
        Assert.All(new[] { model.ProviderPicks, model.ProjectPicks, model.ModelPicks, model.MachinePicks }, picks =>
        {
            Assert.Null(picks[0].Value);
            Assert.Equal(Loc("Trim.Dialog.All"), picks[0].Label);
        });
    }

    [Fact]
    public void The_pickers_list_the_values_of_the_index_with_readable_names()
    {
        var model = Build(machineLabel: id => "Laptop of " + id);

        Assert.Equal(["claude", "codex"], model.ProviderPicks.Skip(1).Select(p => p.Value));
        Assert.Equal(["model-a", "model-b"], model.ModelPicks.Skip(1).Select(p => p.Value));
        Assert.Equal(model.ModelPicks.Skip(1).Select(p => ModelDisplayNames.Resolve(p.Value!)), model.ModelPicks.Skip(1).Select(p => p.Label));
        // Two projects share a folder name, so the parent folder tells them apart.
        var projects = model.ProjectPicks.Skip(1).ToDictionary(p => p.Value!, p => p.Label);
        Assert.Contains("alpha (", projects[@"C:\work\alpha"]);
        Assert.Contains("alpha (", projects[@"D:\other\alpha"]);
        Assert.NotEqual(projects[@"C:\work\alpha"], projects[@"D:\other\alpha"]);
        Assert.Equal("plain", projects["plain"]);
    }

    [Fact]
    public void This_PC_shows_as_this_pc_and_another_one_under_the_name_the_caller_gives()
    {
        var model = Build(machineLabel: id => id.Length == 0 ? "?" : "Laptop");

        Assert.Equal("?", model.MachinePicks[1].Label);
        Assert.Equal("", model.MachinePicks[1].Value);
        Assert.Equal("Laptop", model.MachinePicks[2].Label);

        var defaults = Build();
        Assert.Equal(Loc("Trim.Dialog.ThisPc"), defaults.MachinePicks[1].Label);
    }

    [Fact]
    public void The_picked_values_reach_the_rule_and_the_machine_keeps_its_empty_string()
    {
        var model = Build();
        model.SelectedProvider = model.ProviderPicks[2];
        model.SelectedProject = model.ProjectPicks.First(p => p.Value == "plain");
        model.SelectedModel = model.ModelPicks[1];
        model.SelectedMachine = model.MachinePicks[1];
        model.Future = true;

        Assert.Equal(new TrimRule("codex", null, null, "plain", "model-a", "", true), model.BuildRule());
    }

    [Fact]
    public void A_preset_range_covers_the_days_up_to_today()
    {
        var model = Build();
        model.SelectedRangeChoice = model.RangeChoices.First(c => c.Value == "Week");

        var rule = model.BuildRule()!;

        Assert.Equal(Today.AddDays(-6), rule.From);
        Assert.Equal(Today, rule.To);
    }

    [Fact]
    public void A_custom_range_needs_both_days_and_puts_them_in_order()
    {
        var model = Build();
        model.SelectedRangeChoice = model.RangeChoices.First(c => c.Value == "Custom");
        Assert.True(model.IsCustomRange);
        Assert.NotNull(model.CustomFromDate);

        model.CustomFromDate = null;
        Assert.Null(model.BuildRule());
        Assert.False(model.CanDelete);

        model.CustomFromDate = new DateTime(2026, 3, 31);
        model.CustomToDate = new DateTime(2026, 3, 1);
        var rule = model.BuildRule()!;
        Assert.Equal(new DateOnly(2026, 3, 1), rule.From);
        Assert.Equal(new DateOnly(2026, 3, 31), rule.To);
    }

    [Fact]
    public void The_preview_names_tokens_days_and_sessions()
    {
        var model = Build();

        var text = model.PreviewText;

        Assert.True(model.HasMatch);
        Assert.Contains((12.4).ToString("0.0", CultureInfo.CurrentCulture), text);
        Assert.Contains("37", text);
        Assert.Contains("214", text);
        Assert.True(model.CanDelete);
    }

    [Fact]
    public void An_empty_selection_says_so_and_cannot_be_deleted()
    {
        var model = Build(_ => default);

        Assert.Equal(Loc("Trim.Preview.None"), model.PreviewText);
        Assert.False(model.HasMatch);
        Assert.False(model.CanDelete);
        Assert.Null(model.ToRequest());
    }

    [Fact]
    public void An_empty_selection_can_still_be_deleted_when_it_also_blocks_new_data()
    {
        var model = Build(_ => default);

        model.Future = true;
        model.PreviewTask.GetAwaiter().GetResult();

        Assert.True(model.CanDelete);
        Assert.True(model.ToRequest()!.Rule.Future);
    }

    [Fact]
    public void Nothing_can_be_deleted_before_the_selection_was_counted()
    {
        using var release = new ManualResetEventSlim();
        var model = new TrimDataModel(Choices(), _ => { release.Wait(TimeSpan.FromSeconds(10)); return new TrimPreview(5, 1, 1, 0); }, null, () => Today);

        Assert.False(model.IsPreviewReady);
        Assert.False(model.CanDelete);
        Assert.Equal("", model.PreviewText);

        release.Set();
        model.PreviewTask.GetAwaiter().GetResult();
        Assert.True(model.IsPreviewReady);
        Assert.True(model.CanDelete);
    }

    [Fact]
    public void A_count_that_a_newer_change_outdated_is_dropped()
    {
        using var firstStarted = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        var calls = 0;
        var model = new TrimDataModel(Choices(), rule =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstStarted.Set();
                releaseFirst.Wait(TimeSpan.FromSeconds(10));
                return new TrimPreview(111, 1, 1, 1);
            }

            return new TrimPreview(222, 2, 2, 2);
        }, null, () => Today);
        Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(10)));
        var firstTask = model.PreviewTask;

        model.SelectedProvider = model.ProviderPicks[1];
        var secondTask = model.PreviewTask;
        secondTask.GetAwaiter().GetResult();
        releaseFirst.Set();
        firstTask.GetAwaiter().GetResult();

        Assert.Equal(222, model.Preview!.Value.Tokens);
    }

    [Fact]
    public void The_confirm_text_names_the_amount_the_safety_copy_and_what_the_options_add()
    {
        var model = Build();
        model.SaveBackup = false;

        var plain = model.ConfirmText;
        model.Future = true;
        model.PreviewTask.GetAwaiter().GetResult();
        model.SaveBackup = true;
        var full = model.ConfirmText;

        Assert.Contains("214", plain);
        Assert.Contains(Loc("Trim.Confirm.Undo"), plain);
        Assert.DoesNotContain(Loc("Trim.Confirm.Future"), plain);
        Assert.DoesNotContain(Loc("Trim.Confirm.Backup"), plain);
        Assert.Contains(Loc("Trim.Confirm.Future"), full);
        Assert.Contains(Loc("Trim.Confirm.Backup"), full);
    }

    [Fact]
    public void The_space_text_names_the_freed_size_in_the_form_and_in_the_question()
    {
        var model = Build(_ => new TrimPreview(12_400_000, 300, 37, 214, 3 * 1024 * 1024 + 300 * 1024));
        model.PreviewTask.GetAwaiter().GetResult();
        var tiny = Build(_ => new TrimPreview(5, 1, 1, 0, 200));
        tiny.PreviewTask.GetAwaiter().GetResult();
        var unknown = Build(_ => new TrimPreview(5, 1, 1, 0));
        unknown.PreviewTask.GetAwaiter().GetResult();

        Assert.Matches(@"3[.,]3 MB", model.SpaceText);
        Assert.True(model.HasSpace);
        Assert.Contains(model.SpaceText, model.ConfirmText);
        Assert.Matches(@"\b1 kB", tiny.SpaceText);
        Assert.Equal("", unknown.SpaceText);
        Assert.False(unknown.HasSpace);
    }

    [Fact]
    public void The_request_carries_the_rule_and_the_backup_choice()
    {
        var model = Build();
        model.SelectedProvider = model.ProviderPicks[1];
        model.PreviewTask.GetAwaiter().GetResult();
        model.SaveBackup = false;

        var request = model.ToRequest()!;

        Assert.Equal("claude", request.Rule.Provider);
        Assert.False(request.SaveBackup);
    }

    [Fact]
    public void A_model_shows_its_readable_name_and_two_ids_with_the_same_name_keep_their_id()
    {
        var picks = TrimDataModel.ModelPicksFor(["claude-opus-4-8", "claude-sonnet-5", "claude-sonnet-5-20260101"]).ToList();

        Assert.Equal("Opus 4.8", picks.Single(p => p.Value == "claude-opus-4-8").Label);
        Assert.Equal("Sonnet 5 (claude-sonnet-5)", picks.Single(p => p.Value == "claude-sonnet-5").Label);
        Assert.Equal("Sonnet 5 (claude-sonnet-5-20260101)", picks.Single(p => p.Value == "claude-sonnet-5-20260101").Label);
        Assert.Contains("Opus 4.8", TrimRuleText.Summary(new TrimRule(Model: "claude-opus-4-8")));
    }

    [Fact]
    public void A_stored_rule_reads_as_provider_range_project_model_and_pc()
    {
        var rule = new TrimRule("codex", new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), @"C:\work\alpha", "model-a", "", true);

        var text = TrimRuleText.Summary(rule);

        var from = new DateOnly(2026, 3, 1).ToString("d", CultureInfo.CurrentCulture);
        var to = new DateOnly(2026, 3, 31).ToString("d", CultureInfo.CurrentCulture);
        Assert.Contains("Codex", text);
        Assert.Contains(from, text);
        Assert.Contains(to, text);
        Assert.Contains("alpha", text);
        Assert.DoesNotContain(@"C:\work", text);
        Assert.Contains(ModelDisplayNames.Resolve("model-a"), text);
        Assert.Contains(Loc("Trim.Dialog.ThisPc"), text);
    }

    [Fact]
    public void A_rule_that_names_nothing_reads_as_all_data_and_open_ends_read_from_and_until()
    {
        Assert.Equal(Loc("Trim.Summary.Everything"), TrimRuleText.Summary(new TrimRule()));

        var day = new DateOnly(2026, 3, 1).ToString("d", CultureInfo.CurrentCulture);
        Assert.Equal(LocalizationService.Instance.Format("Trim.Summary.From", day), TrimRuleText.Summary(new TrimRule(From: new DateOnly(2026, 3, 1))));
        Assert.Equal(LocalizationService.Instance.Format("Trim.Summary.To", day), TrimRuleText.Summary(new TrimRule(To: new DateOnly(2026, 3, 1))));
    }

    [Fact]
    public void A_picker_entry_reads_as_its_label_for_screen_readers()
    {
        Assert.Equal("Claude", new TrimPick("claude", "Claude").ToString());
    }
}
