using System.Windows;
using System.Windows.Media;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;

namespace AiUsage.Views.Controls;

/// <summary>The one tile template for every provider. Almost no code-behind logic -
/// everything is bound through the inherited DataContext, a ViewModels.ProviderTileViewModel.</summary>
public partial class ProviderTile : UserControl
{
    public ProviderTile()
    {
        InitializeComponent();
    }

    /// <summary>Opens Settings on About at the help answer that matches this tile's problem.</summary>
    private void HelpMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main)
            main.OpenSettingsHelp(HelpEntryFor((DataContext as ProviderTileViewModel)?.Status));
    }

    /// <summary>The help entry for a tile status: a tile that has no numbers because nobody is signed in
    /// leads to the sign-in answer, every other problem to the "not answering" one.</summary>
    internal static string HelpEntryFor(ProviderStatus? status) =>
        status is ProviderStatus.NotSignedIn or ProviderStatus.NoLocalData ? HelpContent.NoNumbers : HelpContent.NotAnswering;

    /// <summary>The chart's own ClipToBounds is a square, so the weekly fill would poke out past the
    /// rounded frame around it. The clip follows the frame's inner corner instead: the card radius
    /// less the frame's border.</summary>
    private void HistoryChart_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var card = ((CornerRadius)FindResource("Radius.Card")).TopLeft;
        var inner = Math.Max(0, card - DiagramPlaceholder.BorderThickness.Left);
        ((FrameworkElement)sender).Clip = new RectangleGeometry(new Rect(e.NewSize), inner, inner);
    }
}
