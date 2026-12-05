using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The trim dialog, built off screen: delete disabled without a match, the confirm step in the
/// same window, back to the form, the checkbox defaults and the automation ids.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class TrimDataDialogTests
{
    private static TrimChoices Choices() => new(
        ["claude", "codex"], ["proj"], ["model-a"], ["", "pc-2"], new DateOnly(2026, 1, 1), new DateOnly(2026, 11, 1));

    private static TrimDataDialog Settled(Func<TrimRule, TrimPreview> count)
    {
        var dialog = new TrimDataDialog(new TrimDataModel(Choices(), count));
        dialog.Model.PreviewTask.GetAwaiter().GetResult();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        return dialog;
    }

    private static readonly TrimPreview Match = new(12_400_000, 300, 37, 214);

    [Fact]
    public void The_defaults_keep_the_future_box_off_and_the_backup_box_on()
    {
        var (future, backup, form, confirm) = RunOnSta(() =>
        {
            var dialog = Settled(_ => Match);
            return (dialog.FutureChoice.IsChecked, dialog.BackupChoice.IsChecked,
                dialog.FormPanel.Visibility, dialog.ConfirmPanel.Visibility);
        });

        Assert.False(future);
        Assert.True(backup);
        Assert.Equal(Visibility.Visible, form);
        Assert.Equal(Visibility.Collapsed, confirm);
    }

    [Fact]
    public void Delete_is_disabled_without_a_match_and_the_preview_says_so()
    {
        var (enabled, text) = RunOnSta(() =>
        {
            var dialog = Settled(_ => default);
            return (dialog.DeleteButton.IsEnabled, dialog.PreviewLine.Text);
        });

        Assert.False(enabled);
        Assert.Equal(LocalizationService.Instance["Trim.Preview.None"], text);
    }

    [Fact]
    public void Delete_is_enabled_for_a_match_and_leads_to_the_confirm_step_and_back()
    {
        var (enabled, confirming, formWhileConfirming, deleteDefault, backDefault, afterBack) = RunOnSta(() =>
        {
            var dialog = Settled(_ => Match);
            var canDelete = dialog.DeleteButton.IsEnabled;
            dialog.DeleteButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            var inConfirm = (dialog.ConfirmPanel.Visibility, dialog.FormPanel.Visibility, dialog.DeleteButton.IsDefault, dialog.BackButton.IsDefault);
            dialog.BackButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            return (canDelete, inConfirm.Item1, inConfirm.Item2, inConfirm.Item3, inConfirm.Item4, dialog.FormPanel.Visibility);
        });

        Assert.True(enabled);
        Assert.Equal(Visibility.Visible, confirming);
        Assert.Equal(Visibility.Collapsed, formWhileConfirming);
        Assert.False(deleteDefault);
        Assert.True(backDefault);
        Assert.Equal(Visibility.Visible, afterBack);
    }

    [Fact]
    public void Every_control_has_an_automation_id()
    {
        var ids = RunOnSta(() =>
        {
            var dialog = Settled(_ => Match);
            return new FrameworkElement[]
            {
                dialog.RangeChoice, dialog.ProviderChoice, dialog.ProjectChoice, dialog.ModelChoice, dialog.MachineChoice,
                dialog.CustomFromPicker, dialog.CustomToPicker, dialog.FutureChoice, dialog.BackupChoice, dialog.PreviewLine,
                dialog.DeleteButton, dialog.CancelButton, dialog.ConfirmButton, dialog.BackButton,
            }.Select(element => AutomationProperties.GetAutomationId(element)).ToList();
        });

        Assert.All(ids, id => Assert.False(string.IsNullOrWhiteSpace(id)));
        Assert.Equal(ids.Count, ids.Distinct().Count());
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
            throw new TimeoutException("trim dialog test did not finish");
        if (failure is not null)
            throw new InvalidOperationException("trim dialog test failed", failure);
        return result!;
    }
}
