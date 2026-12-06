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

    /// <summary>The tile body carries one left double-click binding to the tile's own open-page command.
    /// WPF matches a gesture against the real keyboard state too (a held Ctrl or Shift on the machine
    /// running the suite would stop it), so the match is not driven through a raised event: the binding
    /// is checked as bound, and the command it names is run directly.</summary>
    [Fact]
    public void The_tile_body_binds_a_plain_left_double_click_to_opening_the_usage_page()
    {
        var (runs, gesture, command) = StaTestRunner.Run(() =>
        {
            var context = new CountingTile();
            var tile = LaidOut(new ProviderTile { DataContext = context });
            var binding = BodyBinding(tile);

            Assert.NotNull(binding.Command);
            binding.Command!.Execute(binding.CommandParameter);
            return (context.Runs, (MouseGesture)binding.Gesture, binding.Command == context.OpenUsagePageCommand);
        });

        Assert.Equal(1, runs);
        Assert.Equal(MouseAction.LeftDoubleClick, gesture.MouseAction);
        Assert.Equal(ModifierKeys.None, gesture.Modifiers);
        Assert.True(command);
    }

    /// <summary>No key state can make a single press match a double-click gesture, so the raised event is
    /// a safe proof here.</summary>
    [Fact]
    public void A_single_click_on_the_tile_body_does_not_open_the_usage_page()
    {
        var runs = StaTestRunner.Run(() =>
        {
            var context = new CountingTile();
            var tile = LaidOut(new ProviderTile { DataContext = context });

            ((Border)tile.FindName("TileRoot")).Child.RaiseEvent(LeftButtonDown(1));
            return context.Runs;
        });

        Assert.Equal(0, runs);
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
            return context.Runs;
        });

        Assert.Equal(0, runs);
    }

    private static MouseBinding BodyBinding(ProviderTile tile) =>
        ((Border)tile.FindName("TileRoot")).InputBindings.OfType<MouseBinding>().Single();

    /// <summary>A layout pass plus a drained dispatcher queue run the binding work WPF queued for the new
    /// tile (the input binding takes its data context later than the tile), as the window does before a
    /// first click can land.</summary>
    private static ProviderTile LaidOut(ProviderTile tile)
    {
        tile.Measure(new Size(340, 2000));
        tile.Arrange(new Rect(0, 0, 340, tile.DesiredSize.Height));
        tile.UpdateLayout();
        // The input binding resolves its data context through deferred work; under load that can come
        // later than one queue drain. Pump until the command is bound, then fail loudly if it never is.
        var binding = BodyBinding(tile);
        for (var i = 0; i < 100 && binding.Command is null; i++)
        {
            BindingOperations.GetBindingExpression(binding, InputBinding.CommandProperty)?.UpdateTarget();
            if (binding.Command is null)
                tile.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        Assert.NotNull(binding.Command);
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
