using System.Windows.Data;
using System.Windows.Media.Animation;

namespace AiUsage.Views.Controls;

/// <summary>One percentage bar, bound through the inherited DataContext, a ViewModels.UsageRowViewModel.
/// The only code here lets the fill glide to a new value: the bar draws <see cref="ShownPercent"/>,
/// which follows the row's used percent over <see cref="GlideDuration"/>. The percent text is bound
/// to the row directly and changes at once.</summary>
public partial class UsageBar : UserControl
{
    internal static readonly TimeSpan GlideDuration = TimeSpan.FromMilliseconds(300);

    private static readonly DependencyProperty TargetPercentProperty = DependencyProperty.Register(
        nameof(TargetPercent), typeof(double), typeof(UsageBar),
        new PropertyMetadata(0.0, (bar, e) => ((UsageBar)bar).GlideTo((double)e.NewValue)));

    public static readonly DependencyProperty ShownPercentProperty = DependencyProperty.Register(
        nameof(ShownPercent), typeof(double), typeof(UsageBar), new PropertyMetadata(0.0));

    /// <summary>The fill the bar draws right now: the row's used percent, or a point on the way to it.</summary>
    public double ShownPercent => (double)GetValue(ShownPercentProperty);

    private double TargetPercent => (double)GetValue(TargetPercentProperty);

    /// <summary>Whether a value change may glide. Off with the Windows animation setting off and in
    /// high contrast; a test swaps it for a fixed answer.</summary>
    internal Func<bool> MotionAllowed { get; set; } =
        () => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    /// <summary>The running glide, null when the fill shows its target directly.</summary>
    internal AnimationClock? GlideClock { get; private set; }

    // The first value and any value before the bar was first laid out are set at once: a tile that
    // appears does not grow its bars from zero (its binding can resolve after the first layout).
    private bool _laidOut;
    private bool _hasValue;

    public UsageBar()
    {
        InitializeComponent();
        SetBinding(TargetPercentProperty, new Binding(nameof(ViewModels.UsageRowViewModel.UsedPercent)));
    }

    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        var size = base.ArrangeOverride(arrangeBounds);
        _laidOut = true;
        return size;
    }

    private void GlideTo(double target)
    {
        var from = ShownPercent;
        var first = !_hasValue;
        _hasValue = true;
        SetValue(ShownPercentProperty, target);
        if (first || !_laidOut || from == target || !MotionAllowed())
        {
            StopGlide();
            return;
        }

        var glide = new DoubleAnimation(from, target, GlideDuration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            // Afterwards the base value, already the target, shows again.
            FillBehavior = FillBehavior.Stop,
        };
        var clock = glide.CreateClock();
        clock.Completed += (_, _) =>
        {
            if (GlideClock == clock)
                GlideClock = null;
        };
        GlideClock = clock;
        ApplyAnimationClock(ShownPercentProperty, clock, HandoffBehavior.SnapshotAndReplace);
    }

    private void StopGlide()
    {
        if (GlideClock is null)
            return;
        GlideClock = null;
        ApplyAnimationClock(ShownPercentProperty, null);
    }
}
