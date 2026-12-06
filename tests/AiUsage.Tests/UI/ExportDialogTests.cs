using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AiUsage.Stats;
using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The statistics export dialog, built off screen (no dialog loop, like the other window tests
/// of this suite): CSV and every part ticked on the first open, the export button disabled while no
/// part is ticked, and the ticks reaching the choice the dialog hands back.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class ExportDialogTests
{
    private sealed record State(bool Csv, bool Json, bool Totals, bool Timeline, bool Sessions, bool Rows, bool ExportEnabled, bool ExportIsDefault);

    /// <summary>The bindings of a window that is not shown attach on the dispatcher; one pass at data
    /// binding priority settles them, as the first frame of a shown dialog does.</summary>
    private static ExportDialog Settled(ExportDialog dialog)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        return dialog;
    }

    private static State Read(ExportDialog dialog)
    {
        Settled(dialog);
        return new State(
            dialog.CsvChoice.IsChecked == true, dialog.JsonChoice.IsChecked == true,
            dialog.TotalsChoice.IsChecked == true, dialog.TimelineChoice.IsChecked == true,
            dialog.SessionsChoice.IsChecked == true, dialog.RowsChoice.IsChecked == true,
            dialog.ExportButton.IsEnabled, dialog.ExportButton.IsDefault);
    }

    [Fact]
    public void The_first_open_offers_csv_with_every_part_ticked()
    {
        var state = RunOnSta(() => Read(new ExportDialog(StatsExportChoice.Default)));

        Assert.Equal(new State(true, false, true, true, true, true, ExportEnabled: true, ExportIsDefault: true), state);
    }

    [Fact]
    public void The_export_button_is_disabled_while_no_part_is_ticked()
    {
        var (none, one) = RunOnSta(() =>
        {
            var dialog = Settled(new ExportDialog(StatsExportChoice.Default));
            foreach (var box in new[] { dialog.TotalsChoice, dialog.TimelineChoice, dialog.SessionsChoice, dialog.RowsChoice })
                box.IsChecked = false;
            var noneTicked = Read(dialog);

            dialog.SessionsChoice.IsChecked = true;
            return (noneTicked, Read(dialog));
        });

        Assert.False(none.ExportEnabled);
        Assert.True(one.ExportEnabled);
    }

    [Fact]
    public void The_ticks_and_the_format_reach_the_choice()
    {
        var choice = RunOnSta(() =>
        {
            var dialog = Settled(new ExportDialog(StatsExportChoice.Default));
            dialog.JsonChoice.IsChecked = true;
            dialog.TotalsChoice.IsChecked = false;
            dialog.RowsChoice.IsChecked = false;
            return dialog.Model.ToChoice();
        });

        Assert.Equal(new StatsExportChoice(StatsExportFormat.Json, StatsExportParts.Timeline | StatsExportParts.Sessions), choice with { Scope = null });
    }

    [Fact]
    public void A_remembered_choice_shows_again()
    {
        var state = RunOnSta(() => Read(new ExportDialog(new StatsExportChoice(StatsExportFormat.Json, StatsExportParts.Rows))));

        Assert.Equal(new State(false, true, false, false, false, true, ExportEnabled: true, ExportIsDefault: true), state);
    }

    [Fact]
    public void The_dialog_shows_the_range_and_providers_it_was_given()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var scope = new StatsExportScope("Month", today, today, ["codex"]);
        var (range, lit, customVisible) = RunOnSta(() =>
        {
            var dialog = Settled(new ExportDialog(new StatsExportChoice(StatsExportFormat.Csv, StatsExportParts.All, scope)));
            return (
                (dialog.RangeChoice.SelectedItem as AiUsage.ViewModels.Choice<string>)?.Value,
                dialog.Model.ProviderOptions.Where(option => option.IsChecked).Select(option => option.Value).ToList(),
                dialog.CustomDays.Visibility == Visibility.Visible);
        });

        Assert.Equal("Month", range);
        Assert.Equal(["codex"], lit);
        Assert.False(customVisible);
    }

    [Fact]
    public void The_day_pickers_show_for_a_custom_range_only()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var (before, after) = RunOnSta(() =>
        {
            var dialog = Settled(new ExportDialog(
                new StatsExportChoice(StatsExportFormat.Csv, StatsExportParts.All, new StatsExportScope("Custom", today.AddDays(-3), today, []))));
            var shown = dialog.CustomDays.Visibility == Visibility.Visible;
            dialog.RangeChoice.SelectedItem = dialog.Model.RangeChoices.First(choice => choice.Value == "Week");
            Settled(dialog);
            return (shown, dialog.CustomDays.Visibility == Visibility.Visible);
        });

        Assert.True(before);
        Assert.False(after);
    }

    [Fact]
    public void The_export_button_is_disabled_while_no_provider_is_lit()
    {
        var (none, one) = RunOnSta(() =>
        {
            var dialog = Settled(new ExportDialog(StatsExportChoice.Default));
            foreach (var option in dialog.Model.ProviderOptions.Where(option => option.IsChecked).ToList())
                dialog.Model.ToggleProviderCommand.Execute(option.Value);
            var noneLit = Read(dialog);

            dialog.Model.ToggleProviderCommand.Execute(dialog.Model.ProviderOptions[0].Value);
            return (noneLit, Read(dialog));
        });

        Assert.False(none.ExportEnabled);
        Assert.True(one.ExportEnabled);
    }

    [Fact]
    public void The_quota_history_is_off_at_first_and_its_note_shows_only_while_it_is_ticked()
    {
        var (offFirst, noteOff, noteOn, parts) = RunOnSta(() =>
        {
            var dialog = Settled(new ExportDialog(StatsExportChoice.Default));
            var off = dialog.QuotaHistoryChoice.IsChecked == true;
            var hidden = dialog.QuotaNote.Visibility;
            dialog.QuotaHistoryChoice.IsChecked = true;
            Settled(dialog);
            return (off, hidden, dialog.QuotaNote.Visibility, dialog.Model.ToChoice().Parts);
        });

        Assert.False(offFirst);
        Assert.NotEqual(Visibility.Visible, noteOff);
        Assert.Equal(Visibility.Visible, noteOn);
        Assert.Equal(StatsExportParts.All | StatsExportParts.QuotaHistory, parts);
    }

    [Fact]
    public void Every_text_of_the_dialog_comes_from_the_resources()
    {
        var texts = RunOnSta(() =>
        {
            var dialog = new ExportDialog(StatsExportChoice.Default);
            return new[]
            {
                dialog.Title, dialog.FormatHeading.Text, dialog.ContentHeading.Text, dialog.RangeHeading.Text, dialog.ProvidersHeading.Text,
                dialog.FiltersHint.Text, dialog.QuotaNote.Text,
                (string)dialog.ExportButton.Content, (string)dialog.CancelButton.Content,
            };
        });

        var loc = AiUsage.Services.LocalizationService.Instance;
        Assert.Equal(
            new[]
            {
                loc["Stats.ExportDialog.Title"], loc["Stats.ExportDialog.Format"], loc["Stats.ExportDialog.Content"],
                loc["Stats.ExportDialog.Range"], loc["Stats.ExportDialog.Providers"], loc["Stats.ExportDialog.Filters"],
                loc["Stats.ExportDialog.QuotaNote"], loc["Stats.ExportDialog.Export"], loc["Action.Cancel"],
            },
            texts);
    }

    private static T RunOnSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            using var appGate = TestApplication.BeginNew();
            var app = TestApplication.Create();
            app.InitializeComponent();
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Application.Current?.Shutdown();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
            }
        })
        { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (!worker.Join(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("export dialog test did not finish");
        if (failure is not null)
            throw new InvalidOperationException("export dialog test failed", failure);
        return result!;
    }
}
