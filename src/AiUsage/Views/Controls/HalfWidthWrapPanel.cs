using System.Windows;
using System.Windows.Controls;

namespace AiUsage.Views.Controls;

/// <summary>Lays its visible children out in two equal columns, two per row, with <see cref="ColumnGap"/>
/// between them. When one child's natural (single line) width does not fit half the row, every child
/// takes a full row of its own instead, so nothing is clipped. A collapsed child takes no cell, so a
/// single visible child sits alone in the left column.</summary>
public sealed class HalfWidthWrapPanel : Panel
{
    public static readonly DependencyProperty ColumnGapProperty = DependencyProperty.Register(
        nameof(ColumnGap), typeof(double), typeof(HalfWidthWrapPanel),
        new FrameworkPropertyMetadata(8d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty RowGapProperty = DependencyProperty.Register(
        nameof(RowGap), typeof(double), typeof(HalfWidthWrapPanel),
        new FrameworkPropertyMetadata(4d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ColumnGap
    {
        get => (double)GetValue(ColumnGapProperty);
        set => SetValue(ColumnGapProperty, value);
    }

    public double RowGap
    {
        get => (double)GetValue(RowGapProperty);
        set => SetValue(RowGapProperty, value);
    }

    /// <summary>The width of one column when the children fit two to a row, or null when they must
    /// stack. Unlimited room always fits, at the widest child's natural width.</summary>
    internal static double? ColumnWidth(IReadOnlyList<double> naturalWidths, double available, double gap)
    {
        var widest = naturalWidths.Count == 0 ? 0 : naturalWidths.Max();
        if (double.IsInfinity(available))
            return widest;
        var column = Math.Max(0, (available - gap) / 2);
        return widest <= column ? column : null;
    }

    private List<UIElement> Visible() =>
        InternalChildren.OfType<UIElement>().Where(child => child.Visibility != Visibility.Collapsed).ToList();

    // Natural widths of the visible children from the last measure; the arrange decides on them again
    // for the width it finally gets.
    private List<double> _naturalWidths = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = Visible();
        foreach (var child in children)
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        _naturalWidths = children.Select(child => child.DesiredSize.Width).ToList();
        var columnWidth = ColumnWidth(_naturalWidths, availableSize.Width, ColumnGap);

        var cellWidth = columnWidth ?? availableSize.Width;
        foreach (var child in children)
            child.Measure(new Size(cellWidth, availableSize.Height));

        var perRow = columnWidth is null ? 1 : 2;
        var height = RowHeights(children, perRow).Sum() + RowGap * Math.Max(0, RowCount(children.Count, perRow) - 1);
        var width = columnWidth is { } column
            ? (children.Count > 1 ? column * 2 + ColumnGap : column)
            : children.Select(child => child.DesiredSize.Width).DefaultIfEmpty(0).Max();
        if (!double.IsInfinity(availableSize.Width))
            width = Math.Min(width, availableSize.Width);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = Visible();
        var column = _naturalWidths.Count == children.Count ? ColumnWidth(_naturalWidths, finalSize.Width, ColumnGap) : null;
        var perRow = column is null ? 1 : 2;
        var heights = RowHeights(children, perRow);

        var y = 0d;
        for (var i = 0; i < children.Count; i++)
        {
            var row = i / perRow;
            if (i > 0 && i % perRow == 0)
                y += heights[row - 1] + RowGap;
            var x = column is { } width ? (i % perRow) * (width + ColumnGap) : 0;
            children[i].Arrange(new Rect(x, y, column ?? finalSize.Width, heights[row]));
        }

        return finalSize;
    }

    private static int RowCount(int children, int perRow) => (children + perRow - 1) / perRow;

    private static List<double> RowHeights(List<UIElement> children, int perRow) =>
        Enumerable.Range(0, RowCount(children.Count, perRow))
            .Select(row => children.Skip(row * perRow).Take(perRow).Max(child => child.DesiredSize.Height))
            .ToList();
}
