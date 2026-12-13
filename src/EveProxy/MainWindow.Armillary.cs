using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using EveProxy.Core;

namespace EveProxy;

// The orbits and satellites round the core orb (docs/work-orders/eveproxy-visual-redesign-v3.md §5.2, §5.3, §6).
public partial class MainWindow
{
    // Each channel's satellite rides one orbit, at one end of an axis, by the default channel order: dragging the list
    // moves neither its colour nor its place. Orbit 0 is the outer, 1 the middle (the v2 ring), 2 the inner; the outer
    // and inner satellites sit at the ends of the long axis, the middle ones at the ends of the short axis.
    internal static readonly (string Provider, int Orbit, int End)[] SatelliteSeats =
    [
        (Providers.DeepSeek, 0, 1), (Providers.CodeBuddy, 0, -1),
        (Providers.Grok, 1, 1), (Providers.WorkBuddy, 1, -1),
        (Providers.Qingyan, 2, 1), (Providers.DeepAi, 2, -1)
    ];

    private const double SatelliteSize = 6, ActiveSatelliteSize = 9, HaloSize = 18, HaloOpacity = 0.6;
    private readonly Dictionary<string, (Grid Root, Ellipse Halo, Ellipse Body)> satellites = new(StringComparer.Ordinal);

    private static RotateTransform Turn(FrameworkElement orbit) => (RotateTransform)orbit.RenderTransform;

    private void InitializeArmillary()
    {
        var frames = new[] { (Orbit: OrbitOuter, Frame: SatelliteOuter), (Orbit: OrbitMid, Frame: SatelliteMid), (Orbit: OrbitInner, Frame: SatelliteInner) };
        // Each satellite frame shares its orbit's turn, so whatever turns the orbit (its loop, a settle, the resting
        // tilt) carries the satellites with it.
        foreach (var (orbit, frame) in frames) frame.RenderTransform = orbit.RenderTransform;
        foreach (var (provider, index, end) in SatelliteSeats)
        {
            var (orbit, frame) = frames[index];
            var at = index == 1
                ? new Point(orbit.Width / 2, end > 0 ? orbit.Height : 0)
                : new Point(end > 0 ? orbit.Width : 0, orbit.Height / 2);
            var halo = new Ellipse { Width = HaloSize, Height = HaloSize, StrokeThickness = 1, Opacity = 0 };
            var body = new Ellipse { Width = SatelliteSize, Height = SatelliteSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var root = new Grid { Width = HaloSize, Height = HaloSize, Tag = provider, Children = { halo, body } };
            Canvas.SetLeft(root, at.X - HaloSize / 2);
            Canvas.SetTop(root, at.Y - HaloSize / 2);
            // The middle satellites always lie over the orb: they show only while they pass in front of it.
            if (index == 1)
                root.SetBinding(OpacityProperty, new Binding(nameof(RotateTransform.Angle))
                {
                    Source = orbit.RenderTransform, Converter = FrontOfOrb.Instance, ConverterParameter = end > 0 ? 90.0 : -90.0
                });
            frame.Children.Add(root);
            satellites[provider] = (root, halo, body);
        }
    }

    // Outer and inner orbits turn while the service starts or runs and rest at their tilt otherwise; a failed start
    // draws them in rose. The satellites dim with a stopped service.
    private void ApplyOrbits(ServiceVisual visual, bool animate)
    {
        var look = ArmillaryLook.Of(visual);
        foreach (var (orbit, loop) in new[] { (OrbitOuter, orbitOuterLoop!), (OrbitInner, orbitInnerLoop!) })
        {
            double angle = Turn(orbit).Angle;
            bool turning = loop.IsWanted;
            if (look.Turn) loop.Play();
            else
            {
                loop.Stop();
                // Only an orbit that was turning starts settling; stopping → stopped lets a settle under way run on,
                // rather than braking it to a standstill for a second 800 ms. Unwatched, any settle ends at once.
                if (turning || !animate) Settle(orbit, angle, animate);
            }
            Fade(orbit, look.Orbits, animate);
        }
        OrbitOuterLine.SetResourceReference(Shape.StrokeProperty, look.Fault ? "EpErrDot" : "EpOrbit");
        OrbitInnerLine.SetResourceReference(Shape.StrokeProperty, look.Fault ? "EpErrDot" : "EpOrbitSoft");
        Fade(SatelliteLayer, look.Satellites, animate);
    }

    // An orbit that stops turning goes back to its tilt the shorter way round, in 800 ms while someone is watching,
    // rather than jumping there with its satellites.
    private void Settle(FrameworkElement orbit, double from, bool animate)
    {
        var turn = Turn(orbit);
        double rest = (double)turn.GetAnimationBaseValue(RotateTransform.AngleProperty), start = SettleStart(from, rest);
        if (!animate || Math.Abs(start - rest) < 0.01)
        {
            turn.BeginAnimation(RotateTransform.AngleProperty, null);
            return;
        }
        var settle = new DoubleAnimation(start, rest, Token<Duration>("Dur.Reveal"))
        {
            EasingFunction = Token<IEasingFunction>("EaseFn.Standard"),
            FillBehavior = FillBehavior.Stop
        };
        Timeline.SetDesiredFrameRate(settle, MotionHost.FrameRate);
        turn.BeginAnimation(RotateTransform.AngleProperty, settle);
    }

    // The angle equal to `from` (whole turns apart) that lies within half a turn of `rest`.
    private static double SettleStart(double from, double rest) => rest + (((from - rest) % 360 + 540) % 360 - 180);

    // Colour, hollowness and the active channel follow the same items as the list (v3 §5.3): a channel without accounts
    // is a hollow ring like its chip; the active one is larger, and while the service starts or runs it wears a halo of
    // its own colour (rose after a failed start).
    private void UpdateSatellites(IReadOnlyList<ProviderChannelItem> items)
    {
        var look = ArmillaryLook.Of(ServiceState);
        bool animate = Motion.IsActive;
        foreach (var item in items)
        {
            if (!satellites.TryGetValue(item.Provider, out var satellite)) continue;
            var chip = ThemePalette.ChipBrush(item.Provider);
            var body = satellite.Body;
            body.Width = body.Height = item.IsActive ? ActiveSatelliteSize : SatelliteSize;
            body.Fill = item.HasAccounts ? chip : Brushes.Transparent;
            body.Stroke = item.HasAccounts ? null : chip;
            body.StrokeThickness = item.HasAccounts ? 0 : 1.2;
            if (look.Fault) satellite.Halo.SetResourceReference(Shape.StrokeProperty, "EpErrDot");
            else satellite.Halo.Stroke = chip;
            Fade(satellite.Halo, item.IsActive && look.Halo ? HaloOpacity : 0, animate);
        }
    }

    // A middle satellite counts as behind the orb while it is in the card's upper half (v3 §5.3); it fades over the
    // 12° either side of the orb's equator instead of vanishing on the line.
    private sealed class FrontOfOrb : IValueConverter
    {
        public static readonly FrontOfOrb Instance = new();
        private static readonly double Edge = Math.Sin(12 * Math.PI / 180);

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double angle = ((double)value + (double)parameter) * Math.PI / 180;
            return Math.Clamp((Math.Sin(angle) + Edge) / (2 * Edge), 0, 1);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
