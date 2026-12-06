using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class TaskbarButtonPolicyTests
{
    [Theory]
    [InlineData("Show", WindowLayers.Normal, true)]
    [InlineData("Show", WindowLayers.OnTop, true)]
    [InlineData("Show", WindowLayers.Overlay, true)]
    [InlineData("Hide", WindowLayers.Normal, false)]
    [InlineData("Hide", WindowLayers.OnTop, false)]
    [InlineData("Hide", WindowLayers.Overlay, false)]
    [InlineData("Auto", WindowLayers.Normal, true)]
    [InlineData("Auto", WindowLayers.OnTop, false)]
    [InlineData("Auto", WindowLayers.Overlay, false)]
    public void The_setting_and_the_window_level_decide_the_button(string setting, string layer, bool expected) =>
        Assert.Equal(expected, TaskbarButtonPolicy.IsVisible(setting, layer));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("nonsense", true)]
    public void An_unknown_setting_counts_as_Auto_in_a_normal_window(string? setting, bool expected) =>
        Assert.Equal(expected, TaskbarButtonPolicy.IsVisible(setting, WindowLayers.Normal));

    [Fact]
    public void An_unknown_setting_counts_as_Auto_on_top() =>
        Assert.False(TaskbarButtonPolicy.IsVisible("nonsense", WindowLayers.OnTop));

    [Fact]
    public void An_unknown_window_level_counts_as_a_normal_window() =>
        Assert.True(TaskbarButtonPolicy.IsVisible("Auto", "Desktop"));

    [Theory]
    [InlineData("show", "Show")]
    [InlineData("HIDE", "Hide")]
    [InlineData("auto", "Auto")]
    [InlineData(null, "Auto")]
    [InlineData("x", "Auto")]
    public void Normalize_keeps_one_of_the_three_values(string? value, string expected) =>
        Assert.Equal(expected, TaskbarButtonPolicy.Normalize(value));

    [Fact]
    public void A_new_settings_object_starts_on_Auto() =>
        Assert.Equal(TaskbarButtonPolicy.Auto, new AppSettings().TaskbarButton);
}
