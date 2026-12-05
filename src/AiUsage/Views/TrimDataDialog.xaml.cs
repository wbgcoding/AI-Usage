using System.Windows;
using AiUsage.Services;
using AiUsage.Stats;

namespace AiUsage.Views;

/// <summary>
/// The dialog behind "Trim data" in the token usage settings: what to delete from the stored token
/// usage (range, provider, project, model, PC), whether new data of that selection is dropped from now on
/// and whether a backup file is saved first, a live count of what the selection holds, and a confirm step
/// in the same window (no second dialog). Same chrome, spacing and buttons as <see cref="ExportDialog"/>.
/// It only collects the choice; the deletion itself runs afterwards in the caller.
/// </summary>
public partial class TrimDataDialog : Window
{
    internal TrimDataModel Model { get; }

    internal TrimDataDialog(TrimDataModel model)
    {
        Model = model;

        InitializeComponent();
        WindowChromeNative.Bootstrap(this);
        DataContext = Model;
        var title = LocalizationService.Instance["Trim.Dialog.Title"];
        Title = title;
        TitleBarControl.TitleText = title;
        // No day after today, the same bound the export dialog's pickers have.
        CustomFromPicker.DisplayDateEnd = DateTime.Today;
        CustomToPicker.DisplayDateEnd = DateTime.Today;
        FitWidthToButtons();

        // In the confirm step Enter means "back", never "delete": the destructive button needs its own click.
        Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TrimDataModel.IsConfirming))
                SwitchStep();
        };
        SwitchStep();

        // Esc steps back from the question, then closes the dialog; keyboard-only throughout.
        PreviewKeyDown += (_, e) =>
        {
            if (!EscapeKey.ClosesWindow(e))
                return;
            if (Model.IsConfirming)
                Model.IsConfirming = false;
            else
                DialogResult = false;
            e.Handled = true;
        };
    }

    /// <summary>Shows the dialog owned by <paramref name="owner"/> (or the active window); returns the
    /// confirmed request, or null for cancel, Esc or the close button.</summary>
    internal static TrimRequest? Ask(Window? owner, TrimDataModel model)
    {
        var dialog = new TrimDataDialog(model);
        OwnerWindowResolver.ApplyOwner(dialog, owner);
        return dialog.ShowDialog() == true ? model.ToRequest() : null;
    }

    private void SwitchStep()
    {
        DeleteButton.IsDefault = !Model.IsConfirming;
        BackButton.IsDefault = Model.IsConfirming;
        if (Model.IsConfirming)
            BackButton.Focus();
        else
            DeleteButton.Focus();
    }

    /// <summary>Widens the window before it shows when the two buttons of a step do not fit side by side
    /// at the default width (long labels in a wide font), the same way <see cref="ExportDialog"/> does.</summary>
    private void FitWidthToButtons()
    {
        var infinite = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var widest = 0.0;
        foreach (var row in new[] { ButtonRow, ConfirmButtonRow })
        {
            var buttons = 0.0;
            foreach (var button in row.Children.OfType<FrameworkElement>())
            {
                button.Measure(infinite);
                buttons += button.DesiredSize.Width + button.Margin.Left + button.Margin.Right;
            }

            widest = Math.Max(widest, buttons);
        }

        var margin = ((FrameworkElement)ButtonRow.Parent).Margin;
        var panelMargin = ((FrameworkElement)((FrameworkElement)ButtonRow.Parent).Parent).Margin;
        var border = ChromeBorder.BorderThickness;
        Width = Math.Max(MinWidth, Math.Ceiling(widest + margin.Left + margin.Right + panelMargin.Left + panelMargin.Right + border.Left + border.Right));
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (Model.CanDelete)
            Model.IsConfirming = true;
    }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (Model.CanDelete)
            DialogResult = true;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => Model.IsConfirming = false;

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBarControl_CloseRequested(object? sender, EventArgs e) => DialogResult = false;
}
