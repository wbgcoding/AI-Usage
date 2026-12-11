namespace AiUsage.Services;

/// <summary>An axis-aligned screen rectangle in device pixels, edges Left/Top inclusive and Right/Bottom exclusive.</summary>
public readonly record struct ScreenBox(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;

    public double Height => Bottom - Top;

    /// <summary>True when the box encloses no area (also a reversed one).</summary>
    public bool IsEmpty => Right <= Left || Bottom <= Top;

    /// <summary>The box shrunk by <paramref name="amount"/> on every side; a box too small for it becomes empty.</summary>
    public ScreenBox Deflate(double amount) => new(Left + amount, Top + amount, Right - amount, Bottom - amount);

    public bool Intersects(ScreenBox other) =>
        !IsEmpty && !other.IsEmpty && Left < other.Right && other.Left < Right && Top < other.Bottom && other.Top < Bottom;
}

/// <summary>Whether a widget is hidden behind other windows. Pure geometry, so it is tested without a screen.</summary>
public static class WidgetCoverage
{
    /// <summary>True when <paramref name="blockers"/> together cover every pixel of <paramref name="target"/>.
    /// A target with no area is never covered (there is nothing to hide). The blockers may overlap and
    /// extend past the target; only their union inside it counts, so two windows that each cover half
    /// of it hide it, while two windows with a gap between them do not.</summary>
    public static bool IsCovered(ScreenBox target, IReadOnlyList<ScreenBox> blockers)
    {
        if (target.IsEmpty)
            return false;

        var clipped = new List<ScreenBox>(blockers.Count);
        foreach (var blocker in blockers)
        {
            var piece = new ScreenBox(
                Math.Max(blocker.Left, target.Left), Math.Max(blocker.Top, target.Top),
                Math.Min(blocker.Right, target.Right), Math.Min(blocker.Bottom, target.Bottom));
            if (piece.IsEmpty)
                continue;
            // One window already hides the whole target: nothing more to look at.
            if (piece.Left <= target.Left && piece.Top <= target.Top && piece.Right >= target.Right && piece.Bottom >= target.Bottom)
                return true;
            clipped.Add(piece);
        }

        if (clipped.Count == 0)
            return false;

        // Coordinate compression: the edges of the pieces cut the target into cells, each lying wholly
        // inside or outside every piece, so testing one cell's centre decides the whole cell.
        var xs = Edges(clipped.Select(b => b.Left).Concat(clipped.Select(b => b.Right)), target.Left, target.Right);
        var ys = Edges(clipped.Select(b => b.Top).Concat(clipped.Select(b => b.Bottom)), target.Top, target.Bottom);
        for (var i = 0; i + 1 < xs.Count; i++)
        {
            var cx = (xs[i] + xs[i + 1]) / 2;
            for (var j = 0; j + 1 < ys.Count; j++)
            {
                var cy = (ys[j] + ys[j + 1]) / 2;
                if (!clipped.Any(b => cx >= b.Left && cx < b.Right && cy >= b.Top && cy < b.Bottom))
                    return false;
            }
        }

        return true;
    }

    private static List<double> Edges(IEnumerable<double> values, double min, double max) =>
        values.Append(min).Append(max).Where(v => v >= min && v <= max).Distinct().Order().ToList();
}
