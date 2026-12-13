using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace EveProxy;

// Engraved corner marks (v3 §5.4): an L at each corner of a panel, 12 long and 1 wide, and a small diamond rivet on the
// top-left and bottom-right ones. One OnRender, no animation and no effect; it never takes the pointer and UI Automation
// does not see it.
public sealed class CornerOrnament : FrameworkElement
{
    public const double Arm = 12, Rivet = 4;

    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(nameof(Brush), typeof(Brush), typeof(CornerOrnament),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    // Distance of each corner from the panel's edge.
    public static readonly DependencyProperty InsetProperty = DependencyProperty.Register(nameof(Inset), typeof(double), typeof(CornerOrnament),
        new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public CornerOrnament()
    {
        IsHitTestVisible = false;
        Focusable = false;
    }

    public Brush? Brush { get => (Brush?)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public double Inset { get => (double)GetValue(InsetProperty); set => SetValue(InsetProperty, value); }

    protected override AutomationPeer? OnCreateAutomationPeer() => null;

    protected override void OnRender(DrawingContext drawingContext)
    {
        var brush = Brush;
        double width = ActualWidth, height = ActualHeight, inset = Inset;
        if (brush == null || width < 2 * (inset + Arm) || height < 2 * (inset + Arm)) return;
        var pen = new Pen(brush, 1) { LineJoin = PenLineJoin.Miter };
        pen.Freeze();
        // Lines run along pixel centres; the guidelines hold their edges on device pixels at any display scale.
        double left = inset + 0.5, top = inset + 0.5, right = width - inset - 0.5, bottom = height - inset - 0.5;
        var guides = new GuidelineSet([inset, width - inset], [inset, height - inset]);
        guides.Freeze();
        drawingContext.PushGuidelineSet(guides);

        var corners = new StreamGeometry();
        using (var context = corners.Open())
        {
            // Measured from the corner pixel's centre, so each arm covers exactly Arm whole pixels.
            const double reach = Arm - 0.5;
            void Corner(double x, double y, double dx, double dy)
            {
                context.BeginFigure(new Point(x, y + dy * reach), false, false);
                context.LineTo(new Point(x, y), true, false);
                context.LineTo(new Point(x + dx * reach, y), true, false);
            }
            Corner(left, top, 1, 1);
            Corner(right, top, -1, 1);
            Corner(left, bottom, 1, -1);
            Corner(right, bottom, -1, -1);
        }
        corners.Freeze();
        drawingContext.DrawGeometry(null, pen, corners);

        // A 4 × 4 square turned 45°, centred on the corner point (prototype: rect rotated about the corner).
        var rivets = new StreamGeometry();
        using (var context = rivets.Open())
        {
            double reach = Rivet / System.Math.Sqrt(2);
            foreach (var (x, y) in new[] { (left, top), (right, bottom) })
            {
                context.BeginFigure(new Point(x, y - reach), true, true);
                context.LineTo(new Point(x + reach, y), false, false);
                context.LineTo(new Point(x, y + reach), false, false);
                context.LineTo(new Point(x - reach, y), false, false);
            }
        }
        rivets.Freeze();
        drawingContext.DrawGeometry(brush, null, rivets);
        drawingContext.Pop();
    }
}

// A TextBlock that UI Automation does not see: the bezel numerals are engraving, not text a screen reader should read.
public sealed class EngravedText : TextBlock
{
    public EngravedText()
    {
        IsHitTestVisible = false;
        Focusable = false;
    }

    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}
