using System.Windows;
using AiUsage.Services;
using AiUsage.Stats;

namespace AiUsage.Views;

/// <summary>
/// The dialog behind "Trim data" in the token usage settings: what to delete from the stored token
/// usage (range, provider, project, model, PC), whether new data of that selection is dropped from now on
/// and whether a backup file is saved first, a live count of what the selection holds and the space it frees,
/// and the confirm question as a card over the dimmed form in the same window (no second dialog), so the
/// selection stays in view. Same chrome, spacing and buttons as <see cref="ExportDialog"/>.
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

    /// <summary>Widens the window before it shows when the two buttons of the form or of the question card
    /// do not fit side by side at the default width (long labels in a wide font), the same way
    /// <see cref="ExportDialog"/> does.</summary>
    private void FitWidthToButtons()
    {
        var border = ChromeBorder.BorderThickness;
        var form = RowWidth(ButtonRow) + Horizontal(FormPanel.Margin);
        var card = RowWidth(ConfirmButtonRow) + Horizontal(ConfirmCard.Margin) + Horizontal(ConfirmCard.Padding)
                   + Horizontal(ConfirmCard.BorderThickness);
        Width = Math.Max(MinWidth, Math.Ceiling(Math.Max(form, card) + Horizontal(border)));
    }

    private static double Horizontal(Thickness thickness) => thickness.Left + thickness.Right;

    private static double RowWidth(Panel row)
    {
        var infinite = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var width = 0.0;
        foreach (var button in row.Children.OfType<FrameworkElement>())
        {
            button.Measure(infinite);
            width += button.DesiredSize.Width + Horizontal(button.Margin);
        }

        return width;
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
