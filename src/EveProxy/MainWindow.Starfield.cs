using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace EveProxy;

// The starfield behind the panels (docs/work-orders/eveproxy-visual-redesign-v3.md §5.5).
public partial class MainWindow
{
    // A star's centre is (FractionX × width + OffsetX, FractionY × height + OffsetY): stars in a gap next to a fixed-width
    // panel keep their distance from its edge, the others move in proportion when the window is resized. Stars in the
    // stage gap follow the gap itself (OffsetX from its middle), which moves as the stage scales on short windows.
    internal readonly record struct Star(double FractionX, double OffsetX, double FractionY, double OffsetY, double Size, double Opacity, bool Twinkles, bool InStageGap = false);

    // Each constellation lists the stars its line joins, in order.
    private static readonly (List<Star> Stars, List<int[]> Constellations) Sky = PlotSky();
    internal static IReadOnlyList<Star> Stars => Sky.Stars;
    internal static IReadOnlyList<int[]> Constellations => Sky.Constellations;
    private MotionLoop? twinkleLoop;
    // Middle of the 12 px gap between the stage and the detail panel; at the design size 12 + 144 + 12 + 380 + 6.
    private double stageGap = 554;
    private readonly List<(FrameworkElement Shape, Star Star)> placedStars = new();
    private readonly List<(Polyline Line, int[] Members)> placedLines = new();

    private void InitializeStarfield()
    {
        var board = new Storyboard();
        var twinkleDelay = TimeSpan.Zero;
        foreach (var star in Stars)
        {
            // A twinkling star rests where its twinkle starts, so the staggered starts do not jump.
            var dot = new Ellipse { Width = star.Size, Height = star.Size, Opacity = star.Twinkles ? 0.25 : star.Opacity };
            dot.SetResourceReference(Shape.FillProperty, "EpStar");
            (star.Twinkles ? StarFieldTwinkle : StarFieldStill).Children.Add(dot);
            placedStars.Add((dot, star));
            if (!star.Twinkles) continue;
            // 0.25 ↔ 0.9 over 4 s, each star starting 0.8 s after the one before.
            var twinkle = new DoubleAnimation(0.25, 0.9, TimeSpan.FromSeconds(2))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = twinkleDelay,
                EasingFunction = Token<IEasingFunction>("Ease.Float")
            };
            twinkleDelay += TimeSpan.FromSeconds(0.8);
            Storyboard.SetTarget(twinkle, dot);
            Storyboard.SetTargetProperty(twinkle, new PropertyPath(OpacityProperty));
            board.Children.Add(twinkle);
        }
        foreach (var members in Constellations)
        {
            var line = new Polyline { StrokeThickness = 0.8, StrokeLineJoin = PenLineJoin.Round };
            line.SetResourceReference(Shape.StrokeProperty, "EpConstellation");
            StarFieldStill.Children.Insert(0, line);
            placedLines.Add((line, members));
        }
        StarLayer.SizeChanged += (_, _) => PlaceStars();
        StageViewport.SizeChanged += (_, _) => PlaceStars();
        SyncStarCache();
        Loaded += (_, _) => SyncStarCache();
        DpiChanged += (_, _) => SyncStarCache();
        // Like the silk, the stars belong to the whole window: they keep twinkling on every page.
        twinkleLoop = Motion.Register(board, StarLayer, frameRate: 5);
        twinkleLoop.Play();
    }

    // A bitmap cache rasterises at 96 DPI unless told otherwise (RenderAtScale 1): at 150% or 200% the small stars and
    // 0.8 px lines would be stretched and blurred beside the sharp twinkling stars. Keep it at the monitor's scale.
    private void SyncStarCache()
    {
        if (StarFieldStill.CacheMode is not BitmapCache cache) return;
        double scale = VisualTreeHelper.GetDpi(StarFieldStill).DpiScaleX;
        if (cache.RenderAtScale != scale) cache.RenderAtScale = scale;
    }

    internal static Point StarCentre(Star star, Size size, double stageGap) =>
        new((star.InStageGap ? stageGap : star.FractionX * size.Width) + star.OffsetX, star.FractionY * size.Height + star.OffsetY);

    private void PlaceStars()
    {
        var size = StarLayer.RenderSize;
        // Only while the first page shows its stage; on other pages the gap keeps its last place.
        if (StageViewport.ActualWidth > 0 && StageViewport.FindCommonVisualAncestor(StarLayer) != null)
            stageGap = StageViewport.TranslatePoint(new Point(StageViewport.ActualWidth, 0), StarLayer).X + 6;
        foreach (var (shape, star) in placedStars)
        {
            var centre = StarCentre(star, size, stageGap);
            System.Windows.Controls.Canvas.SetLeft(shape, centre.X - star.Size / 2);
            System.Windows.Controls.Canvas.SetTop(shape, centre.Y - star.Size / 2);
        }
        foreach (var (line, members) in placedLines)
        {
            var points = new PointCollection(members.Select(i => StarCentre(Stars[i], size, stageGap)));
            points.Freeze();
            line.Points = points;
        }
    }

    // About forty stars from a fixed seed, so every start shows the same sky. The zones follow the window's layout at its
    // design size (1080 × 740): the title bar's empty middle, the gaps between the command bar, navigation, stage and
    // detail panel, the window's edges and the status bar; two sit behind the empty middle of the navigation, showing faintly
    // through its glass. None falls on the core card or the detail panel.
    private static (List<Star>, List<int[]>) PlotSky()
    {
        uint seed = 0x5EEDu;
        double Next() { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; return seed / 4294967296.0; }
        double Between(double from, double to) => from + (to - from) * Next();
        var stars = new List<Star>();
        void Zone(int count, Func<(double Fx, double Ox)> x, Func<(double Fy, double Oy)> y, int twinkling = 0, bool inStageGap = false)
        {
            for (int i = 0; i < count; i++)
            {
                var (fx, ox) = x();
                var (fy, oy) = y();
                stars.Add(new Star(fx, ox, fy, oy, Between(1.6, 2.4), Between(0.5, 1), i < twinkling, inStageGap));
            }
        }
        (double, double) Fraction(double from, double to) => (Between(from, to), 0);
        (double, double) FromStart(double from, double to) => (0, Between(from, to));
        (double, double) FromEnd(double from, double to) => (1, -Between(from, to));

        Zone(6, () => Fraction(0.24, 0.76), () => FromStart(8, 30));                    // title bar, between the name and the theme button
        Zone(5, () => Fraction(0.03, 0.97), () => FromStart(99, 105), twinkling: 1);    // under the command bar
        Zone(3, () => FromStart(3, 9), () => Fraction(0.16, 0.94), twinkling: 1);       // left edge
        Zone(3, () => FromEnd(3, 9), () => Fraction(0.16, 0.94));                       // right edge
        Zone(3, () => FromStart(158, 166), () => Fraction(0.18, 0.92));                 // between navigation and stage
        Zone(3, () => (0, Between(-4, 4)), () => Fraction(0.18, 0.92), twinkling: 1, inStageGap: true); // between stage and details
        Zone(2, () => Fraction(0.1, 0.9), () => FromEnd(30, 37));                       // above the status bar
        Zone(4, () => Fraction(0.48, 0.82), () => FromEnd(6, 22), twinkling: 1);        // status bar, between its texts
        Zone(2, () => FromStart(22, 140), () => Fraction(0.45, 0.75), twinkling: 1);    // behind the empty middle of the navigation

        // Three constellations, drawn as fixed figures: two in the title bar, one in the status bar.
        var figures = new List<int[]>();
        void Figure(double fx, double oy, bool fromBottom, params (double X, double Y)[] points)
        {
            var members = new List<int>();
            foreach (var (px, py) in points)
            {
                members.Add(stars.Count);
                stars.Add(new Star(fx, px, fromBottom ? 1 : 0, oy + py, Between(1.8, 2.4), Between(0.75, 1), false));
            }
            figures.Add(members.ToArray());
        }
        Figure(0.30, 8, false, (0, 8), (34, 2), (70, 14), (104, 6));
        Figure(0.63, 8, false, (0, 12), (42, 4), (80, 16));
        Figure(0.50, -24, true, (0, 2), (38, 12), (76, 4), (110, 14));
        return (stars, figures);
    }
}