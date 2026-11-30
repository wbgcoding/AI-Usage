using System.Windows;
using System.Windows.Controls;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

/// <summary>A disabled slider dims like the other themed controls (the check box template dims to half
/// opacity), so a threshold slider whose "On" box is cleared does not look usable.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class SliderDisabledStyleTests
{
    [Fact]
    public void A_disabled_slider_is_dimmed_and_an_enabled_one_is_not()
    {
        var (enabled, disabled) = StaTestRunner.Run(() =>
        {
            ThemeService.Apply(AppTheme.Dark, Application.Current!.Resources.MergedDictionaries,
                uri => new ResourceDictionary { Source = new Uri("pack://application:,,,/AI-Usage;component/" + uri.OriginalString, UriKind.Absolute) },
                () => false);
            double OpacityOf(bool isEnabled)
            {
                var slider = new Slider { Style = (Style)Application.Current.FindResource(typeof(Slider)), IsEnabled = isEnabled };
                slider.Measure(new Size(200, 30));
                slider.ApplyTemplate();
                return slider.Opacity;
            }

            return (OpacityOf(true), OpacityOf(false));
        });

        Assert.Equal(1.0, enabled);
        Assert.Equal(0.5, disabled);
    }
}
