using System.Threading;
using System.Windows.Controls;
using AiUsage.Views;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class EscapeKeyTests
{
    // WPF objects are thread-affine, so each case builds and reads them on one STA thread.
    private static T OnSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                WpfShutdownState.Clear();
                result = work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null)
            throw new InvalidOperationException("STA work failed.", failure);
        return result!;
    }

    // A popup is a window of its own that WPF keeps on the screen, so an off-screen host does not hide
    // it: these are fully transparent and one pixel large, and nothing shows on the desktop.
    private static System.Windows.Controls.Primitives.Popup InvisiblePopup(System.Windows.UIElement content)
    {
        content.Opacity = 0;
        return new System.Windows.Controls.Primitives.Popup
        {
            AllowsTransparency = true,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Absolute,
            Child = new System.Windows.Controls.Border { Width = 1, Height = 1, Opacity = 0, Child = content },
        };
    }

    // The default template's drop-down would be an opaque list; this one keeps a real popup bound to
    // IsDropDownOpen, but invisible.
    private static ControlTemplate InvisibleDropDownTemplate()
    {
        var popup = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Primitives.Popup), "PART_Popup");
        popup.SetValue(System.Windows.Controls.Primitives.Popup.AllowsTransparencyProperty, true);
        popup.SetValue(System.Windows.Controls.Primitives.Popup.PlacementProperty, System.Windows.Controls.Primitives.PlacementMode.Absolute);
        popup.SetBinding(System.Windows.Controls.Primitives.Popup.IsOpenProperty, new System.Windows.Data.Binding(nameof(ComboBox.IsDropDownOpen))
        {
            RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent,
            Mode = System.Windows.Data.BindingMode.TwoWay,
        });
        var box = new System.Windows.FrameworkElementFactory(typeof(System.Windows.Controls.Border));
        box.SetValue(System.Windows.FrameworkElement.WidthProperty, 1.0);
        box.SetValue(System.Windows.FrameworkElement.HeightProperty, 1.0);
        box.SetValue(System.Windows.UIElement.OpacityProperty, 0.0);
        popup.AppendChild(box);
        return new ControlTemplate(typeof(ComboBox)) { VisualTree = popup };
    }

    [Fact]
    public void An_open_combo_box_and_anything_inside_it_keeps_Escape_for_the_list() =>
        Assert.Equal((true, true, false), OnSta(() =>
        {
            // The drop-down only opens once the combo box is loaded, so it sits in a real window off screen.
            var inner = new TextBlock();
            var combo = new ComboBox { IsDropDownOpen = true, Template = InvisibleDropDownTemplate() };
            combo.Items.Add(inner);
            var closed = new ComboBox { Template = InvisibleDropDownTemplate() };
            var innerClosed = new TextBlock();
            closed.Items.Add(innerClosed);
            var window = new System.Windows.Window
            {
                Left = -10000,
                Top = -10000,
                Width = 200,
                Height = 100,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                Content = new StackPanel { Children = { combo, closed } },
            };
            try
            {
                window.Show();
                combo.IsDropDownOpen = true;
                return (EscapeKey.InOpenComboBox(combo), EscapeKey.InOpenComboBox(inner), EscapeKey.InOpenComboBox(innerClosed));
            }
            finally
            {
                window.Close();
            }
        }));

    [Fact]
    public void Elements_outside_any_combo_box_do_not_block_Escape() =>
        Assert.False(OnSta(() => EscapeKey.InOpenComboBox(new StackPanel { Children = { new Button() } }.Children[0])));

    [Fact]
    public void Content_of_an_open_popup_finds_that_popup_and_a_closed_one_does_not() =>
        Assert.Equal((true, false, false), OnSta(() =>
        {
            var inner = new TextBox();
            var popup = InvisiblePopup(new StackPanel { Children = { inner } });
            var closedInner = new TextBox();
            var closed = InvisiblePopup(new StackPanel { Children = { closedInner } });
            popup.IsOpen = true;
            try
            {
                return (EscapeKey.OpenPopupOf(inner) == popup, EscapeKey.OpenPopupOf(closedInner) is not null,
                    EscapeKey.OpenPopupOf(new Button()) is not null);
            }
            finally
            {
                popup.IsOpen = false;
            }
        }));
}
