using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeepSeekDesktop;

// Hosts the core card and channel list (the "stage"). At or above the design height the stage keeps its natural
// size and stretches downwards; below it the whole stage scales down uniformly so it stays complete (§9), but never
// below MinScale, where text would become too small to read: from there on the stage keeps that size and the
// ScrollViewer around it scrolls. Its width shrinks with the scale, leaving the rest to the details.
public sealed class StageScaler : Decorator
{
    // Height of the area the stage is shown in; inside a ScrollViewer the measure constraint is unbounded, so the
    // viewport comes from outside.
    public static readonly DependencyProperty ViewportHeightProperty = DependencyProperty.Register(nameof(ViewportHeight), typeof(double), typeof(StageScaler),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private readonly ScaleTransform scale = new(1, 1);
    private double measuredFactor = 1;

    public double DesignHeight { get; set; } = 592;
    public double MinScale { get; set; } = 0.8;
    public double ViewportHeight { get => (double)GetValue(ViewportHeightProperty); set => SetValue(ViewportHeightProperty, value); }

    public double Scale => scale.ScaleX;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child == null) return new Size();
        double viewport = !double.IsInfinity(constraint.Height) ? constraint.Height
            : !double.IsNaN(ViewportHeight) && ViewportHeight > 0 ? ViewportHeight
            : DesignHeight;
        double factor = measuredFactor = Factor(viewport);
        // The window sets text in Display mode (glyphs snapped to the pixel grid), which distorts under a scale
        // transform; while the stage is shrunk its text goes back to Ideal mode. Set before measuring the child,
        // whose text metrics depend on it.
        var mode = factor < 1 ? TextFormattingMode.Ideal : TextFormattingMode.Display;
        if (TextOptions.GetTextFormattingMode(this) != mode) TextOptions.SetTextFormattingMode(this, mode);
        Child.Measure(new Size(double.PositiveInfinity, Math.Max(viewport / factor, DesignHeight)));
        return new Size(Child.DesiredSize.Width * factor, Math.Max(viewport, DesignHeight * factor));
    }

    // Arranging keeps the factor the measure chose: with layout rounding the arranged size is the desired size rounded
    // to whole pixels (473.6 → 474), and a factor recomputed from it would no longer fit the child's fixed width.
    // Rounding down can still take a fraction of a pixel, so the child never gets less than it asked for.
    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child == null) return arrangeSize;
        double factor = measuredFactor;
        if (scale.ScaleX != factor) { scale.ScaleX = factor; scale.ScaleY = factor; }
        if (!ReferenceEquals(Child.RenderTransform, scale)) Child.RenderTransform = scale;
        Child.Arrange(new Rect(0, 0, Math.Max(arrangeSize.Width / factor, Child.DesiredSize.Width), Math.Max(arrangeSize.Height / factor, Math.Min(Child.DesiredSize.Height, DesignHeight))));
        return arrangeSize;
    }

    private double Factor(double height) => height <= 0 ? 1 : Math.Clamp(height / DesignHeight, MinScale, 1);
}
