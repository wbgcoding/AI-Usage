using System.Collections;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AiUsage.Views.Controls;

/// <summary>A drop-down list of check boxes (see CheckListDropDown.xaml). The rows come from
/// <see cref="ItemsSource"/> through <see cref="ItemTemplate"/>, which brings its own check box and
/// binding; the closed box shows <see cref="Summary"/>. Keyboard: Space, Enter, F4 or Down
/// opens, arrows or Tab move between rows, Space ticks one, Escape closes and returns to the box.</summary>
public partial class CheckListDropDown : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(CheckListDropDown));

    public static readonly DependencyProperty ItemTemplateProperty =
        DependencyProperty.Register(nameof(ItemTemplate), typeof(DataTemplate), typeof(CheckListDropDown));

    public static readonly DependencyProperty SummaryProperty =
        DependencyProperty.Register(nameof(Summary), typeof(string), typeof(CheckListDropDown), new PropertyMetadata(""));

    public CheckListDropDown()
    {
        InitializeComponent();
    }

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public DataTemplate? ItemTemplate
    {
        get => (DataTemplate?)GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public string Summary
    {
        get => (string)GetValue(SummaryProperty);
        set => SetValue(SummaryProperty, value);
    }

    public bool IsDropDownOpen
    {
        get => DropDown.IsOpen;
        set => DropDown.IsOpen = value;
    }

    private bool _openedByKeyboard;

    private void Toggle_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var opens = key is Key.F4 or Key.Down;
        if (!opens || DropDown.IsOpen)
            return;
        _openedByKeyboard = true;
        DropDown.IsOpen = true;
        e.Handled = true;
    }

    // Opened by keyboard, the first row takes focus so the arrows and Space work at once. Opened by
    // mouse, the list frame takes it instead: Escape and Tab still work, but no row shows a focus
    // ring the mouse user never asked for. Either way focus sits inside the open list, so the
    // window's own Escape handler (EscapeKey) leaves the key to this list.
    private void DropDown_Opened(object? sender, EventArgs e)
    {
        var byKeyboard = _openedByKeyboard || InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        _openedByKeyboard = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!DropDown.IsOpen)
                return;
            if (byKeyboard && FirstFocusable(Items) is { } first)
                first.Focus();
            else
                ListFrame.Focus();
        }));
    }

    private void DropDown_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        CloseAndReturnFocus();
        e.Handled = true;
    }

    // A check box ticked with Space takes the mouse capture while the key is down and lets it go on
    // release, which closes a StaysOpen=False popup under the user's hands. Space flips the row here
    // instead, so the list stays open for the next row.
    private void DropDown_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && FlipRow(e.OriginalSource))
            e.Handled = true;
    }

    /// <summary>Flips an enabled row check box without a click (its binding takes the new value);
    /// false for anything else.</summary>
    internal static bool FlipRow(object? source)
    {
        if (source is not CheckBox { IsEnabled: true } row)
            return false;
        row.SetCurrentValue(ToggleButton.IsCheckedProperty, row.IsChecked != true);
        return true;
    }

    /// <summary>Closes the list and puts the keyboard focus back on the closed box.</summary>
    internal void CloseAndReturnFocus()
    {
        DropDown.IsOpen = false;
        Toggle.Focus();
    }

    private static UIElement? FirstFocusable(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { Focusable: true, IsEnabled: true, IsVisible: true } element)
                return element;
            if (FirstFocusable(child) is { } found)
                return found;
        }

        return null;
    }
}
