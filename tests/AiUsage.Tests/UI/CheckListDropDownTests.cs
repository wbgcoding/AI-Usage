using System.Threading;
using System.Windows.Controls;
using System.Windows.Data;
using AiUsage.Views.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "UI")]
public partial class CheckListDropDownTests
{
    private sealed partial class Row : ObservableObject
    {
        [ObservableProperty]
        private bool _shown = true;
    }

    private static T OnSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(10)), "did not finish");
        if (failure is not null)
            throw failure;
        return result!;
    }

    // Space on a row flips it without the press-and-release that would close the open list.
    [Fact]
    public void Space_flips_a_row_and_its_binding_takes_the_value_twice()
    {
        var (handled, afterFirst, afterSecond, stillBound) = OnSta(() =>
        {
            var row = new Row();
            var box = new CheckBox { DataContext = row };
            box.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(Row.Shown)) { Mode = BindingMode.TwoWay });
            var handled = CheckListDropDown.FlipRow(box);
            var afterFirst = row.Shown;
            CheckListDropDown.FlipRow(box);
            var afterSecond = row.Shown;
            row.Shown = false;
            return (handled, afterFirst, afterSecond, box.IsChecked == false);
        });

        Assert.True(handled);
        Assert.False(afterFirst);
        Assert.True(afterSecond);
        Assert.True(stillBound);
    }

    [Fact]
    public void Space_leaves_anything_but_an_enabled_row_alone()
    {
        var (disabled, other, unchanged) = OnSta(() =>
        {
            var box = new CheckBox { IsChecked = true, IsEnabled = false };
            return (CheckListDropDown.FlipRow(box), CheckListDropDown.FlipRow(new Button()), box.IsChecked == true);
        });

        Assert.False(disabled);
        Assert.False(other);
        Assert.True(unchanged);
    }
}
