using System.Runtime.CompilerServices;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// Both drop-down boxes (the ComboBox template and the check-list drop-down) draw their arrow with the
/// one shared stroked chevron style, so the mark cannot drift apart again or fall back to a filled glyph.
/// </summary>
[Trait("Layer", "UI")]
public class DropDownChevronTests
{
    private static readonly string SrcDir = FindSrcDir();

    private static string FindSrcDir([CallerFilePath] string here = "")
    {
        var testsDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(here)))!;
        return Path.Combine(Path.GetDirectoryName(testsDir)!, "src", "AiUsage");
    }

    [Theory]
    [InlineData("Themes/Controls.xaml")]
    [InlineData("Views/Controls/CheckListDropDown.xaml")]
    public void A_drop_down_draws_its_arrow_with_the_shared_chevron_style(string relativePath)
    {
        var text = File.ReadAllText(Path.Combine(SrcDir, relativePath));

        Assert.Contains("Style=\"{StaticResource DropDownChevron}\"", text, StringComparison.Ordinal);
        Assert.Contains("Property=\"Stroke\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("12.983,16.313", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_chevron_is_a_thin_round_capped_stroke()
    {
        var text = File.ReadAllText(Path.Combine(SrcDir, "Themes", "Controls.xaml"));
        var start = text.IndexOf("x:Key=\"DropDownChevron\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "the shared chevron style is missing");
        var style = text[start..text.IndexOf("</Style>", start, StringComparison.Ordinal)];

        Assert.Contains("Property=\"StrokeThickness\" Value=\"1.5\"", style, StringComparison.Ordinal);
        Assert.Contains("Property=\"StrokeStartLineCap\" Value=\"Round\"", style, StringComparison.Ordinal);
        Assert.Contains("Property=\"StrokeEndLineCap\" Value=\"Round\"", style, StringComparison.Ordinal);
        Assert.DoesNotContain("Property=\"Fill\"", style, StringComparison.Ordinal);
    }
}
