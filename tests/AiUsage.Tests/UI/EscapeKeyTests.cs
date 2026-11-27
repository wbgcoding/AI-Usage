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

    [Fact]
    public void An_open_combo_box_and_anything_inside_it_keeps_Escape_for_the_list() =>
        Assert.Equal((true, true, false), OnSta(() =>
        {
            // The drop-down only opens once the combo box is loaded, so it sits in a real window off screen.
            var inner = new TextBlock();
            var combo = new ComboBox { IsDropDownOpen = true };
            combo.Items.Add(inner);
            var closed = new ComboBox();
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
            var popup = new System.Windows.Controls.Primitives.Popup { Child = new StackPanel { Children = { inner } } };
            var closedInner = new TextBox();
            var closed = new System.Windows.Controls.Primitives.Popup { Child = new StackPanel { Children = { closedInner } } };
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
