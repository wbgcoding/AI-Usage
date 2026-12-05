using System.Windows;
using AiUsage.Services;
using AiUsage.Stats;

namespace AiUsage.Views;

/// <summary>
/// The small dialog behind the statistics window's export button: format (CSV or JSON), the parts
/// to write, and the range and providers they cover (offered as the window has them set, changed here
/// without touching the window). Same chrome, spacing and buttons as <see cref="ConfirmWindow"/>. Format
/// and parts are kept for as long as the app runs and offered again on the next open; it is no setting.
/// </summary>
public partial class ExportDialog : Window
{
    /// <summary>The last confirmed choice of this app run (UI thread only).</summary>
    private static StatsExportChoice _remembered = StatsExportChoice.Default;

    internal StatsExportChoiceModel Model { get; }

    internal ExportDialog(StatsExportChoice initial)
    {
        Model = new StatsExportChoiceModel(initial);

        InitializeComponent();
        WindowChromeNative.Bootstrap(this);
        DataContext = Model;
        var title = LocalizationService.Instance["Stats.ExportDialog.Title"];
        Title = title;
        TitleBarControl.TitleText = title;
        // No day after today, the same bound the statistics window's pickers have.
        CustomFromPicker.DisplayDateEnd = DateTime.Today;
        CustomToPicker.DisplayDateEnd = DateTime.Today;
        FitWidthToButtons();

        // Esc closes dialogs, keyboard-only throughout.
        PreviewKeyDown += (_, e) => { if (EscapeKey.ClosesWindow(e)) DialogResult = false; };
    }

    /// <summary>Shows the dialog owned by <paramref name="owner"/> (or the active window) with the last
    /// format and parts of this app run and the range and providers of <paramref name="windowScope"/>
    /// (null: the default range, every provider); returns the confirmed choice, or null for cancel, Esc or
    /// the close button.</summary>
    internal static StatsExportChoice? Ask(Window? owner, StatsExportScope? windowScope = null)
    {
        var dialog = new ExportDialog(_remembered with { Scope = windowScope });
        OwnerWindowResolver.ApplyOwner(dialog, owner);
        if (dialog.ShowDialog() != true)
            return null;

        var choice = dialog.Model.ToChoice();
        _remembered = choice with { Scope = null };
        return choice;
    }

    /// <summary>Widens the window before it shows when the two buttons do not fit side by side at the
    /// default width (long labels in a wide font), the same way <see cref="ConfirmWindow"/> does.</summary>
    private void FitWidthToButtons()
    {
        var infinite = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var buttons = 0.0;
        foreach (var button in ButtonRow.Children.OfType<FrameworkElement>())
        {
            button.Measure(infinite);
            buttons += button.DesiredSize.Width + button.Margin.Left + button.Margin.Right;
        }

        var margin = ((FrameworkElement)ButtonRow.Parent).Margin;
        var border = ChromeBorder.BorderThickness;
        Width = Math.Max(MinWidth, Math.Ceiling(buttons + margin.Left + margin.Right + border.Left + border.Right));
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (Model.CanExport)
            DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBarControl_CloseRequested(object? sender, EventArgs e) => DialogResult = false;
}
