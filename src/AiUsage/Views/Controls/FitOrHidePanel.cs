using System.Windows;
using System.Windows.Controls;

namespace AiUsage.Views.Controls;

/// <summary>A horizontal row whose first child always stays and trims itself, and whose later
/// children each appear only when they fit entirely next to what is already shown. A child that
/// does not fit is arranged at zero size (never collapsed), so the row's layout can never feed back
/// into its own visibility. Children are measured only in MeasureOverride: measuring one again
/// during arrange changes its desired size, which invalidates this panel and loops the layout
/// forever, so nothing around it (such as a progress bar's fill) ever settles.</summary>
public sealed class FitOrHidePanel : Panel
{
    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap), typeof(double), typeof(FitOrHidePanel),
        new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>The space between two shown children.</summary>
    public double Gap
    {
        get => (double)GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    public static readonly DependencyProperty IsFallbackProperty = DependencyProperty.RegisterAttached(
        "IsFallback", typeof(bool), typeof(FitOrHidePanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>A fallback child stands in for the child right before it: it shows only when that
    /// one is not empty but did not fit (and is hidden), and the fallback itself fits whole. While the
    /// child before it fits, the fallback stays hidden. Ignored on the first child.</summary>
    public static bool GetIsFallback(DependencyObject element) => (bool)element.GetValue(IsFallbackProperty);

    public static void SetIsFallback(DependencyObject element, bool value) => element.SetValue(IsFallbackProperty, value);

    // Each child's untrimmed width from the last measure pass, reused by arrange.
    private double[] _natural = [];

    /// <summary>The first child's width with no trimming, from the last measure pass; 0 before one.</summary>
    internal double FirstChildWidth => _natural.Length > 0 ? _natural[0] : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = InternalChildren;
        var desired = new double[children.Count];
        for (var i = 0; i < children.Count; i++)
        {
            children[i].Measure(new Size(double.PositiveInfinity, availableSize.Height));
            desired[i] = children[i].DesiredSize.Width;
        }

        _natural = desired;
        var (shown, width) = Fit(desired, FallbackFlags(), availableSize.Width, Gap);
        var height = 0.0;
        for (var i = 0; i < children.Count; i++)
        {
            if (!shown[i])
            {
                // Measured at zero too, so it is truly empty rather than only clipped.
                children[i].Measure(new Size(0, 0));
                continue;
            }

            // The first child trims to what the others leave it, measured at a finite width so a text
            // formats its line for the width it is arranged at. Only when it really has to trim: a
            // child last measured at a fixed width keeps that width as its constraint, so a text that
            // grows later (an empty name filled in by its binding) would never tell this panel.
            if (i == 0 && FirstWidth(desired, shown, width, Gap) is var first && first < desired[0])
                children[i].Measure(new Size(first, availableSize.Height));
            height = Math.Max(height, children[i].DesiredSize.Height);
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = InternalChildren;
        var desired = _natural.Length == children.Count ? _natural : new double[children.Count];
        var (shown, _) = Fit(desired, FallbackFlags(), finalSize.Width, Gap);
        // A smaller text beside the label sits on the label's baseline, not on its bottom edge.
        double? labelBaseline = children.Count > 0 && children[0] is TextBlock label
            ? finalSize.Height - Math.Min(label.DesiredSize.Height, finalSize.Height) + TextBaseline.Of(label)
            : null;
        var x = 0.0;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (!shown[i])
            {
                child.Arrange(new Rect(x, finalSize.Height, 0, 0));
                continue;
            }

            var width = i == 0 ? FirstWidth(desired, shown, finalSize.Width, Gap) : desired[i];
            // Centred when the child asks for it, like the tile header's balance beside the name; a later
            // text on the label's baseline; anything else bottom aligned.
            var height = Math.Min(child.DesiredSize.Height, finalSize.Height);
            var top = child switch
            {
                FrameworkElement { VerticalAlignment: VerticalAlignment.Center } => (finalSize.Height - height) / 2,
                TextBlock text when i > 0 && labelBaseline is { } baseline => baseline - TextBaseline.Of(text),
                _ => finalSize.Height - height,
            };
            child.Arrange(new Rect(x, Math.Max(0, top), width, height));
            x += width + Gap;
        }

        return finalSize;
    }

    private bool[] FallbackFlags()
    {
        var children = InternalChildren;
        var flags = new bool[children.Count];
        for (var i = 1; i < flags.Length; i++)
            flags[i] = GetIsFallback(children[i]);
        return flags;
    }

    /// <summary>Which children show, and the width the shown ones take together (gaps included).</summary>
    private static (bool[] Shown, double Width) Fit(double[] desired, bool[] fallback, double available, double gap)
    {
        var shown = new bool[desired.Length];
        if (desired.Length == 0)
            return (shown, 0);

        shown[0] = true;
        var used = Math.Min(desired[0], available);
        for (var i = 1; i < desired.Length; i++)
        {
            // An empty (collapsed) child takes no gap either.
            if (desired[i] <= 0)
                continue;
            // A fallback replaces a child that is there but did not fit; it never shows beside one that did.
            if (fallback[i] && (shown[i - 1] || desired[i - 1] <= 0))
                continue;
            var needed = used + gap + desired[i];
            if (needed > available)
                continue;
            shown[i] = true;
            used = needed;
        }

        return (shown, used);
    }

    /// <summary>The first child's width: its own unless the others leave it less. Subtracting the
    /// others back out of a sum they were added to can land a hair below its own width, which would
    /// trim a text that fits, so a shortfall under a hundredth of a pixel counts as none.</summary>
    private static double FirstWidth(double[] desired, bool[] shown, double total, double gap)
    {
        var room = Math.Max(0, total - OthersWidth(desired, shown, gap));
        return room > desired[0] - 0.01 ? desired[0] : room;
    }

    private static double OthersWidth(double[] desired, bool[] shown, double gap)
    {
        var sum = 0.0;
        for (var i = 1; i < desired.Length; i++)
        {
            if (shown[i])
                sum += gap + desired[i];
        }

        return sum;
    }
}
