using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeepSeekDesktop;

// Hosts the core card and channel list (the "stage"). At or above the design height the stage keeps its natural
// size and stretches downwards; below it the whole stage scales down uniformly, so a 920×560 window shows it
// complete instead of cutting off the list (§9). Its width shrinks with the scale, leaving the rest to the details.
public sealed class StageScaler : Decorator
{
    private readonly ScaleTransform scale = new(1, 1);

    public double DesignHeight { get; set; } = 592;

    public double Scale => scale.ScaleX;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child == null) return new Size();
        double height = double.IsInfinity(constraint.Height) ? DesignHeight : constraint.Height;
        double factor = Factor(height);
        Child.Measure(new Size(double.PositiveInfinity, Math.Max(height, DesignHeight)));
        return new Size(Child.DesiredSize.Width * factor, double.IsInfinity(constraint.Height) ? Child.DesiredSize.Height : height);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child == null) return arrangeSize;
        double factor = Factor(arrangeSize.Height);
        if (scale.ScaleX != factor) { scale.ScaleX = factor; scale.ScaleY = factor; }
        if (!ReferenceEquals(Child.RenderTransform, scale)) Child.RenderTransform = scale;
        Child.Arrange(new Rect(0, 0, arrangeSize.Width / factor, arrangeSize.Height / factor));
        return arrangeSize;
    }

    private double Factor(double height) => height <= 0 ? 1 : Math.Min(1, height / DesignHeight);
}
