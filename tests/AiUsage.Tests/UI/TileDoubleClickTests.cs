using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using AiUsage.Views.Controls;
using CommunityToolkit.Mvvm.Input;
using Xunit;

namespace AiUsage.Tests;

/// <summary>A left double-click on the tile body opens the provider's usage page; a single click and
/// a double-click on a button of the tile do not.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class TileDoubleClickTests
{
    /// <summary>Stands in for the tile view model under the same command name, so the test counts the
    /// runs instead of opening a browser.</summary>
    public sealed class CountingTile
    {
        public int Runs { get; private set; }

        public IRelayCommand OpenUsagePageCommand { get; }

        public CountingTile() => OpenUsagePageCommand = new RelayCommand(() => Runs++);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 0)]
    public void A_double_click_on_the_tile_body_opens_the_usage_page_once(int clickCount, int expectedRuns)
    {
        var runs = StaTestRunner.Run(() =>
        {
            var context = new CountingTile();
            var tile = LaidOut(new ProviderTile { DataContext = context });
            var body = (FrameworkElement)((Border)tile.FindName("TileRoot")).Child;

            body.RaiseEvent(LeftButtonDown(clickCount));
            return context.Runs;
        });

        Assert.Equal(expectedRuns, runs);
    }

    [Fact]
    public void A_double_click_on_a_button_of_the_tile_stays_with_the_button()
    {
        var runs = StaTestRunner.Run(() =>
        {
            var context = new CountingTile();
            var tile = LaidOut(new ProviderTile { DataContext = context });
            var button = Descendants((DependencyObject)tile.FindName("TileRoot")).OfType<Button>().First();

            button.RaiseEvent(LeftButtonDown(2));
            var onButton = context.Runs;
            // The same tile does open the page from its body, so the button case is no unbound command.
            ((Border)tile.FindName("TileRoot")).Child.RaiseEvent(LeftButtonDown(2));
            return (onButton, context.Runs);
        });

        Assert.Equal((0, 1), runs);
    }

    /// <summary>A layout pass plus a drained dispatcher queue run the binding work WPF queued for the new
    /// tile (the input binding takes its data context later than the tile), as the window does before a
    /// first click can land.</summary>
    private static ProviderTile LaidOut(ProviderTile tile)
    {
        tile.Measure(new Size(340, 2000));
        tile.Arrange(new Rect(0, 0, 340, tile.DesiredSize.Height));
        tile.UpdateLayout();
        // The input binding resolves its data context through deferred work; under load that can come
        // later than one queue drain. Pump until the command is bound (or give up and let the test fail).
        var binding = ((Border)tile.FindName("TileRoot")).InputBindings.OfType<MouseBinding>().Single();
        for (var i = 0; i < 100 && binding.Command is null; i++)
        {
            BindingOperations.GetBindingExpression(binding, InputBinding.CommandProperty)?.UpdateTarget();
            if (binding.Command is null)
                tile.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        return tile;
    }

    private static MouseButtonEventArgs LeftButtonDown(int clickCount)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Mouse.MouseDownEvent,
        };
        // WPF sets the click count from its own double-click timing; a raised event carries it by hand.
        typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!
            .GetSetMethod(nonPublic: true)!.Invoke(args, [clickCount]);
        return args;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in Descendants(child))
                yield return deeper;
        }
    }
}
