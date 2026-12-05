using System.Windows.Controls;
using System.Windows.Media;

namespace AiUsage.Views.Controls;

/// <summary>Where a single-line text's baseline sits below the top of its layout box, so texts of
/// different sizes in one row can share a baseline instead of a bottom edge (a smaller font has a
/// shorter descent, so bottom-aligned it sits visibly low).</summary>
internal static class TextBaseline
{
    public static double Of(TextBlock text) => text.Margin.Top + text.FontFamily.Baseline * text.FontSize;

    /// <summary>How far the capital letters and digits of <paramref name="text"/> reach above its
    /// baseline: the band an icon beside the text has to be centred on, since the layout box adds the
    /// font's ascent above and descent below it.</summary>
    public static double CapHeight(TextBlock text) =>
        new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch).CapsHeight * text.FontSize;
}
