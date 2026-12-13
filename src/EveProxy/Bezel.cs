using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace EveProxy;

// The tick rings round the core orb (v3 §5.1): 60 fine ticks and 4 major ones whose centre lines lie on one circle.
// WPF measures dashes in stroke widths and strokes an ellipse clockwise from its right-hand point. Each ring starts
// half a gap before its first tick and is turned so that tick stands straight up; the seam where the stroke meets its
// start then falls in the middle of a gap, so the circle's length never has to divide exactly and the last tick can
// never crowd the first.
internal static class Bezel
{
    public const double Radius = 78;
    public const int Ticks = 60, MajorTicks = 4;
    // Tick widths in pixels along the circle.
    public const double TickWidth = 0.6, MajorWidth = 1.6;

    // Sets the ring's dashes and turn; `lit` shows only the first that many ticks, counted clockwise from the top.
    public static void Engrave(Shape ring, int ticks, double width, int lit = int.MaxValue)
    {
        ring.StrokeDashCap = PenLineCap.Flat;
        ring.RenderTransformOrigin = new Point(0.5, 0.5);
        var turn = new RotateTransform(-90 - 180.0 / ticks);
        turn.Freeze();
        ring.RenderTransform = turn;
        Light(ring, ticks, width, lit);
    }

    public static void Light(Shape ring, int ticks, double width, int lit)
    {
        double length = 2 * Math.PI * Radius / ring.StrokeThickness, dash = width / ring.StrokeThickness, gap = length / ticks - dash;
        var pattern = new DoubleCollection();
        if (lit >= ticks) { pattern.Add(dash); pattern.Add(gap); }
        else
        {
            // The offset passes over the pattern's first dash, so a partly lit ring lists one more; a final gap longer
            // than the circle keeps the pattern from starting again.
            for (int i = 0; i <= Math.Max(lit, 0); i++) { pattern.Add(dash); pattern.Add(gap); }
            pattern[^1] = 2 * length;
        }
        pattern.Freeze();
        ring.StrokeDashArray = pattern;
        ring.StrokeDashOffset = dash + gap / 2;
    }
}
