using System;
using System.Windows;
using System.Windows.Controls;

namespace EveProxy;

// Lays out the top command bar from exactly three children: leading info, the middle endpoint/key segment and the
// trailing service action. When all three fit they share one line, with the middle segment right-aligned next to
// the action. Otherwise the leading info and the action keep the first line and the middle segment moves to a
// full-width second line, measured against the real width so its trimmable key text shrinks instead of pushing
// the copy and start buttons past the window edge.
public sealed class CommandBarPanel : Panel
{
    private static readonly Size Unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    public double MinimumGap { get; set; } = 16;
    public double RowGap { get; set; } = 8;
    public bool IsCompact { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (leading, middle, trailing) = Parts();
        leading.Measure(Unbounded);
        middle.Measure(Unbounded);
        trailing.Measure(Unbounded);
        double lead = leading.DesiredSize.Width, mid = middle.DesiredSize.Width, trail = trailing.DesiredSize.Width;
        double oneLine = lead + MinimumGap + mid + trail;
        double width = availableSize.Width;
        IsCompact = !double.IsInfinity(width) && oneLine > width;
        if (!IsCompact)
            return new Size(oneLine, Math.Max(leading.DesiredSize.Height, Math.Max(middle.DesiredSize.Height, trailing.DesiredSize.Height)));

        leading.Measure(new Size(Math.Max(0, width - trail - MinimumGap), double.PositiveInfinity));
        middle.Measure(new Size(width, double.PositiveInfinity));
        double firstRow = Math.Max(leading.DesiredSize.Height, trailing.DesiredSize.Height);
        return new Size(width, firstRow + RowGap + middle.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (leading, middle, trailing) = Parts();
        double width = finalSize.Width, trail = trailing.DesiredSize.Width;
        if (!IsCompact)
        {
            double height = finalSize.Height, mid = middle.DesiredSize.Width;
            leading.Arrange(new Rect(0, 0, leading.DesiredSize.Width, height));
            middle.Arrange(new Rect(Math.Max(0, width - trail - mid), 0, mid, height));
            trailing.Arrange(new Rect(Math.Max(0, width - trail), 0, trail, height));
            return finalSize;
        }

        double firstRow = Math.Max(leading.DesiredSize.Height, trailing.DesiredSize.Height);
        leading.Arrange(new Rect(0, 0, Math.Min(leading.DesiredSize.Width, Math.Max(0, width - trail - MinimumGap)), firstRow));
        trailing.Arrange(new Rect(Math.Max(0, width - trail), 0, trail, firstRow));
        middle.Arrange(new Rect(0, firstRow + RowGap, Math.Min(middle.DesiredSize.Width, width), middle.DesiredSize.Height));
        return finalSize;
    }

    private (UIElement Leading, UIElement Middle, UIElement Trailing) Parts() =>
        InternalChildren.Count == 3
            ? (InternalChildren[0], InternalChildren[1], InternalChildren[2])
            : throw new InvalidOperationException("CommandBarPanel requires exactly three children: leading, middle and trailing.");
}
