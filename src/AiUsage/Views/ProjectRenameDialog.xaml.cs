using System.Windows;
using AiUsage.Services;

namespace AiUsage.Views;

/// <summary>
/// The small dialog behind a project's "Rename…" menu entry in the statistics window: one text box
/// prefilled with the name shown now, and the buttons of <see cref="ExportDialog"/>. An empty answer
/// means "show the folder name again". Same chrome and spacing as the export dialog.
/// </summary>
public partial class ProjectRenameDialog : Window
{
    private ProjectRenameDialog(string current)
    {
        InitializeComponent();
        WindowChromeNative.Bootstrap(this);
        var title = LocalizationService.Instance["Stats.Project.RenameTitle"];
        Title = title;
        TitleBarControl.TitleText = title;
        NameBox.Text = current;
        NameBox.SelectAll();
        Loaded += (_, _) => NameBox.Focus();
        FitWidthToButtons();

        // Esc closes dialogs, keyboard-only throughout.
        PreviewKeyDown += (_, e) => { if (EscapeKey.ClosesWindow(e)) DialogResult = false; };
    }

    /// <summary>Shows the dialog owned by <paramref name="owner"/> (or the active window) and returns the
    /// typed name (empty: the folder name again), or null for cancel, Esc or the close button.</summary>
    internal static string? Ask(Window? owner, string current)
    {
        var dialog = new ProjectRenameDialog(current);
        OwnerWindowResolver.ApplyOwner(dialog, owner);
        return dialog.ShowDialog() == true ? dialog.NameBox.Text.Trim() : null;
    }

    /// <summary>Widens the window before it shows when the two buttons do not fit side by side at the
    /// default width, the same way <see cref="ExportDialog"/> does.</summary>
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

    private void OkButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBarControl_CloseRequested(object? sender, EventArgs e) => DialogResult = false;
}
