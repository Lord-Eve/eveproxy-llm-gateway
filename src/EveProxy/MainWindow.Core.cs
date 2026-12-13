using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using EveProxy.Core;

namespace EveProxy;

// The core card (§5.2): the orb follows the service state, single-click starts a stopped service, and a 0.6 s long
// press stops a running one. Also the counters under it and the toast for short notices.
public partial class MainWindow
{
    private MotionLoop? breatheLoop, breatheFastLoop, spinLoop, spinFastLoop, orbitOuterLoop, orbitInnerLoop;
    private readonly DispatcherTimer orbPressTimer = new();
    private readonly DispatcherTimer noticeTimer = new();
    private bool orbPressFired;

    private void InitializeCore()
    {
        // Frame rates follow how far each loop moves per frame: the slow breath and the 60 s ring change well under a pixel
        // a frame at 15–20 fps; the fast booting breath and 6 s ring keep the full 30 (§9 CPU budget).
        breatheLoop = Motion.Register(Breathe(TimeSpan.FromSeconds(1.5)), OrbBody, frameRate: 20);
        breatheFastLoop = Motion.Register(Breathe(TimeSpan.FromSeconds(0.45)), OrbBody);
        // The v2 ring is now the middle orbit and turns with its satellites (v3 §5.2); the outer and inner orbits move at
        // 3 and 15 px a second at their ends, so 15 and 20 frames a second keep them smooth.
        spinLoop = Motion.Register(Spin(TimeSpan.FromSeconds(60), OrbitMid, 38), OrbitMid, frameRate: 15);
        spinFastLoop = Motion.Register(Spin(TimeSpan.FromSeconds(6), OrbitMid, 38), OrbitMid);
        orbitOuterLoop = Motion.Register(Spin(Token<Duration>("Dur.Orbit.Outer").TimeSpan, OrbitOuter, -24), OrbitOuter, frameRate: 15);
        orbitInnerLoop = Motion.Register(Spin(Token<Duration>("Dur.Orbit.Inner").TimeSpan, OrbitInner, 90, reverse: true), OrbitInner, frameRate: 20);
        orbPressTimer.Interval = Token<Duration>("Dur.LongPress").TimeSpan;
        orbPressTimer.Tick += OrbPressElapsed;
        // The press follows IsPressed, which the mouse, touch and a held Space all set: pressing starts the long press,
        // and letting go or dragging the pointer off the orb ends it before the stop fires. The descriptor keeps its
        // listeners in a static table, so the window removes its own when it closes.
        var pressed = DependencyPropertyDescriptor.FromProperty(ButtonBase.IsPressedProperty, typeof(Button));
        pressed.AddValueChanged(CoreOrb, OrbPressedChanged);
        Closed += (_, _) => pressed.RemoveValueChanged(CoreOrb, OrbPressedChanged);
        noticeTimer.Tick += (_, _) => HideNotice();
        // The silk moves under 2 px a second, so 5 frames a second are plenty and keep its whole-window redraws rare.
        foreach (var (spot, duration) in new[] { (SilkA, "Dur.SilkA"), (SilkB, "Dur.SilkB") })
            Motion.Register(Drift(spot, Token<Duration>(duration)), spot, frameRate: 5).Play();
        InitializeBezel();
        InitializeArmillary();
    }

    // --- Bezel (v3 §5.1) -------------------------------------------------------------------------------------

    // Centre of the orb in the core card's canvas.
    private static readonly Point OrbCentre = new(90, 100);
    // The bezel numerals keep this far from the orb's centre: 00 stands on it above, 30 hangs from it below.
    private const double NumeralReach = 84;

    // Ticks lit by the start sweep; animated 0 → 60 once per start, every change redraws the sweep ring.
    private static readonly DependencyProperty SweepTicksProperty = DependencyProperty.Register("SweepTicks", typeof(int), typeof(MainWindow),
        new PropertyMetadata(0, (d, e) => ((MainWindow)d).LightSweep((int)e.NewValue)));
    private bool sweepLit, sweeping;
    private int sweepRun;

    private void InitializeBezel()
    {
        Bezel.Engrave(BezelTicks, Bezel.Ticks, Bezel.TickWidth);
        Bezel.Engrave(BezelMajor, Bezel.MajorTicks, Bezel.MajorWidth);
        Bezel.Engrave(BezelSweep, Bezel.Ticks, Bezel.TickWidth, lit: 0);
        var label = BezelLabelTop;
        var probe = new FormattedText(label.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
            label.FontSize, Brushes.Black, null, TextOptions.GetTextFormattingMode(label), VisualTreeHelper.GetDpi(label).PixelsPerDip);
        Canvas.SetTop(BezelLabelTop, OrbCentre.Y - NumeralReach - probe.Baseline);
        Canvas.SetTop(BezelLabelBottom, OrbCentre.Y + NumeralReach);
    }

    private void LightSweep(int lit) => Bezel.Light(BezelSweep, Bezel.Ticks, Bezel.TickWidth, lit);

    // 0 → 60 ticks in 800 ms. Ease.Standard rather than the work order's Ease.Enter (changed by the user on 2026-12-13):
    // Ease.Enter lit about 60% of the ticks in the first 80 ms, so the sweep read as a flash; Ease.Standard lights about 16%
    // by then and 88% by 400 ms, so the hand going round can be seen.
    private Int32Animation SweepAnimation() =>
        new(0, Bezel.Ticks, Token<Duration>("Dur.Reveal")) { EasingFunction = Token<IEasingFunction>("EaseFn.Standard") };

    // The ticks dim or light with the state; the sweep lights them clockwise once when a start begins (800 ms, Ease.Standard),
    // then rests at half strength, and fades with the ticks when the service stops.
    private void ApplyBezel(ServiceVisual visual, bool animate)
    {
        var look = ArmillaryLook.Of(visual);
        Fade(BezelTicks, look.Ticks, animate);
        Fade(BezelMajor, look.Ticks, animate);
        BezelTicks.SetResourceReference(Shape.StrokeProperty, look.TickBrush);
        BezelMajor.SetResourceReference(Shape.StrokeProperty, look.MajorBrush);
        if (look.Sweep <= 0)
        {
            sweepLit = sweeping = false;
            sweepRun++;
            // Keep the ticks lit so far while the ring fades out.
            int lit = (int)GetValue(SweepTicksProperty);
            BeginAnimation(SweepTicksProperty, null);
            SetValue(SweepTicksProperty, lit);
            Fade(BezelSweep, 0, animate);
            return;
        }
        if (sweepLit)
        {
            // Starting → running: a sweep still under way settles when it ends.
            if (!sweeping) Fade(BezelSweep, look.Sweep, animate);
            return;
        }
        sweepLit = true;
        int run = ++sweepRun;
        if (!animate)
        {
            BeginAnimation(SweepTicksProperty, null);
            SetValue(SweepTicksProperty, Bezel.Ticks);
            Fade(BezelSweep, look.Sweep, false);
            return;
        }
        sweeping = true;
        BezelSweep.BeginAnimation(OpacityProperty, null);
        BezelSweep.Opacity = 1;
        SetValue(SweepTicksProperty, 0);
        var sweep = SweepAnimation();
        Timeline.SetDesiredFrameRate(sweep, MotionHost.FrameRate);
        sweep.Completed += (_, _) =>
        {
            if (run != sweepRun) return;
            sweeping = false;
            BeginAnimation(SweepTicksProperty, null);
            SetValue(SweepTicksProperty, Bezel.Ticks);
            Fade(BezelSweep, ArmillaryLook.Of(ServiceState).Sweep, Motion.IsActive);
        };
        BeginAnimation(SweepTicksProperty, sweep);
    }

    // Prototype fuDrift: translate (0,0)→(36,-22) and rotate 0→4°, eased, alternating forever. The token is the whole
    // there-and-back period (§8: 40 s and 56 s), so each leg takes half of it, as with Breathe and Blink.
    private Storyboard Drift(FrameworkElement spot, Duration period)
    {
        var leg = new Duration(TimeSpan.FromTicks(period.TimeSpan.Ticks / 2));
        var board = new Storyboard();
        foreach (var (path, to) in new[]
        {
            ("(UIElement.RenderTransform).(TransformGroup.Children)[0].(RotateTransform.Angle)", 4.0),
            ("(UIElement.RenderTransform).(TransformGroup.Children)[1].(TranslateTransform.X)", 36.0),
            ("(UIElement.RenderTransform).(TransformGroup.Children)[1].(TranslateTransform.Y)", -22.0)
        })
        {
            var animation = new DoubleAnimation(0, to, leg) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = Token<IEasingFunction>("Ease.Float") };
            Storyboard.SetTarget(animation, spot);
            Storyboard.SetTargetProperty(animation, new PropertyPath(path));
            board.Children.Add(animation);
        }
        return board;
    }

    private T Token<T>(string key) => (T)FindResource(key);

    // Orb scale 0.98 ↔ 1.03 (§8); the full breath is twice the half period given here.
    private Storyboard Breathe(TimeSpan half)
    {
        var board = new Storyboard();
        foreach (string axis in new[] { "ScaleX", "ScaleY" })
        {
            var animation = new DoubleAnimation(0.98, 1.03, half)
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = Token<IEasingFunction>("Ease.Float")
            };
            Storyboard.SetTarget(animation, OrbBody);
            Storyboard.SetTargetProperty(animation, new PropertyPath($"(UIElement.RenderTransform).(TransformGroup.Children)[0].(ScaleTransform.{axis})"));
            board.Children.Add(animation);
        }
        return board;
    }

    // One turn of an orbit about the orb every `turn`, clockwise or (reverse) anticlockwise. `from` is the orbit's tilt,
    // where it rests while still. The animation adds a whole turn to wherever the orbit stands when it begins, so the
    // booting ring hands over to the running one, or a settling orbit starts again, without jumping back to the tilt.
    private static Storyboard Spin(TimeSpan turn, FrameworkElement target, double from, bool reverse = false)
    {
        ((RotateTransform)target.RenderTransform).Angle = from;
        var animation = new DoubleAnimation { By = reverse ? -360 : 360, Duration = turn, RepeatBehavior = RepeatBehavior.Forever };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
        return new Storyboard { Children = { animation } };
    }

    // Moves the card to a state. Off screen (hidden, minimized, or Windows animations off) it jumps straight there.
    private void ApplyCoreVisual(ServiceVisual visual, bool animate)
    {
        var look = CoreLook.Of(visual);
        Fade(OrbOff, look.Off, animate);
        Fade(OrbFault, look.Fault, animate);
        Fade(OrbDim, look.Dim, animate);
        Fade(CoreHalo, look.Halo, animate);
        Fade(CoreHaloFault, look.HaloFault, animate);
        Fade(CoreRing, look.Ring, animate);
        CoreRing.SetResourceReference(Shape.StrokeProperty, look.RingBrush);
        CoreStateLabel.Text = look.Label;
        CoreStateLabel.SetResourceReference(TrackedText.ForegroundProperty, look.LabelBrush);
        CoreHint.Text = look.Hint;
        AutomationProperties.SetName(CoreOrb, look.OrbName);
        if (look.Breathe) breatheLoop!.Play(); else breatheLoop!.Stop();
        if (look.BreatheFast) breatheFastLoop!.Play(); else breatheFastLoop!.Stop();
        double midAngle = Turn(OrbitMid).Angle;
        bool midTurning = spinLoop!.IsWanted || spinFastLoop!.IsWanted;
        if (look.Spin) spinLoop!.Play(); else spinLoop!.Stop();
        if (look.SpinFast) spinFastLoop!.Play(); else spinFastLoop!.Stop();
        // Settle only when the ring was turning: stopping → stopped must not restart a settle already under way.
        if (!look.Spin && !look.SpinFast && (midTurning || !animate)) Settle(OrbitMid, midAngle, animate);
        if (look.Shake && animate) Shake();
        ApplyBezel(visual, animate);
        ApplyOrbits(visual, animate);
        if (visual != ServiceVisual.Running) EndOrbPress();
    }

    private void Fade(UIElement element, double to, bool animate)
    {
        if (!animate)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = to;
            return;
        }
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(to, Token<Duration>("Dur.Reveal")) { EasingFunction = Token<IEasingFunction>("EaseFn.Enter") },
            HandoffBehavior.SnapshotAndReplace);
    }

    // One sideways shake on a failed start: ±4 px, 300 ms, no overshoot (§8).
    private void Shake()
    {
        var shake = (TranslateTransform)((TransformGroup)OrbBody.RenderTransform).Children[1];
        var frames = new DoubleAnimationUsingKeyFrames { Duration = Token<Duration>("Dur.Shake") };
        frames.KeyFrames.Add(new LinearDoubleKeyFrame(-4, KeyTime.FromPercent(0.25)));
        frames.KeyFrames.Add(new LinearDoubleKeyFrame(4, KeyTime.FromPercent(0.75)));
        frames.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        frames.Completed += (_, _) => shake.BeginAnimation(TranslateTransform.XProperty, null);
        shake.BeginAnimation(TranslateTransform.XProperty, frames);
    }

    // The mouse button goes down just before the button reports IsPressed; both start the same press once.
    private void CoreOrb_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => BeginOrbPress();

    private void OrbPressedChanged(object? sender, EventArgs e)
    {
        if (CoreOrb.IsPressed) { BeginOrbPress(); return; }
        EndOrbPress();
        // The release that ends a completed long press raises Click right after this; once that is handled the flag
        // must not swallow a later click (Enter clicks without ever pressing).
        if (orbPressFired) Dispatcher.BeginInvoke(() => orbPressFired = false, DispatcherPriority.Input);
    }

    private void BeginOrbPress()
    {
        if (orbPressTimer.IsEnabled) return;
        orbPressFired = false;
        if (ServiceState != ServiceVisual.Running || !StopButton.IsEnabled) return;
        double length = CorePressRing.StrokeDashArray[0];
        CorePressRing.Visibility = Visibility.Visible;
        CorePressRing.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(length, 0, Token<Duration>("Dur.PressRing")));
        orbPressTimer.Start();
    }

    private void OrbPressElapsed(object? sender, EventArgs e)
    {
        bool held = CoreOrb.IsPressed && ServiceState == ServiceVisual.Running && StopButton.IsEnabled;
        EndOrbPress();
        if (!held) return;
        orbPressFired = true;
        _ = StopServiceAsync();
    }

    private void EndOrbPress()
    {
        orbPressTimer.Stop();
        CorePressRing.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
        CorePressRing.Visibility = Visibility.Collapsed;
    }

    // Keyboard users and single clicks: start when stopped; while running only explain the long press,
    // so a stray click never stops the service.
    private void CoreOrb_Click(object sender, RoutedEventArgs e)
    {
        // The release (mouse, touch or Space) that ends a completed long press is not a click, even if the stop has
        // already finished by then.
        if (orbPressFired)
        {
            orbPressFired = false;
            return;
        }
        switch (ServiceState)
        {
            case ServiceVisual.Stopped or ServiceVisual.Error when StartButton.IsEnabled:
                _ = StartServiceAsync(true);
                break;
            case ServiceVisual.Stopped or ServiceVisual.Error:
                Tell("请先完成当前登录、查询或更新，再启动服务。");
                break;
            case ServiceVisual.Running:
                Tell("长按光球 0.6 秒可停止服务");
                break;
        }
    }

    private void ShowCounts(long total, long success, long failed)
    {
        TotalCount.Text = total.ToString("N0", CultureInfo.InvariantCulture);
        SuccessCount.Text = success.ToString("N0", CultureInfo.InvariantCulture);
        FailedCount.Text = failed.ToString("N0", CultureInfo.InvariantCulture);
        // Green and red only once there is something to report; a row of coloured zeros reads as an alarm.
        // Set only on a change, so the idle 2-second poll does not invalidate the text.
        if ((success > 0) != successShown)
        {
            successShown = success > 0;
            SuccessCount.SetResourceReference(TextBlock.ForegroundProperty, successShown ? "EpOkText" : "EpTertiary");
        }
        if ((failed > 0) != failedShown)
        {
            failedShown = failed > 0;
            FailedCount.SetResourceReference(TextBlock.ForegroundProperty, failedShown ? "EpErrText" : "EpTertiary");
        }
        // The 2-second poll repeats unchanged counts while idle; restarting the bars then would only wake the frame timer.
        var bars = CountBars.Of(total, success, failed);
        if (bars == shownBars) return;
        shownBars = bars;
        SetBar(TotalBar, bars.Total);
        SetBar(SuccessBar, bars.Success);
        SetBar(FailedBar, bars.Failed);
    }

    private (double Total, double Success, double Failed)? shownBars;
    private bool successShown, failedShown;

    private void SetBar(FrameworkElement bar, double value)
    {
        var scale = (ScaleTransform)bar.RenderTransform;
        if (!Motion.IsActive)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.ScaleX = value;
            return;
        }
        var grow = new DoubleAnimation(value, TimeSpan.FromMilliseconds(600)) { EasingFunction = Token<IEasingFunction>("EaseFn.Standard") };
        Timeline.SetDesiredFrameRate(grow, MotionHost.FrameRate);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow, HandoffBehavior.SnapshotAndReplace);
    }

    // Short notices rise in above the status bar and leave on their own; longer ones stay a little longer.
    private void Tell(string text)
    {
        Notice.Text = text;
        noticeTimer.Stop();
        noticeTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(Token<Duration>("Dur.Toast.Dwell").TimeSpan.TotalSeconds + Math.Max(0, text.Length - 24) * 0.06, 2.4, 8));
        var rise = (TranslateTransform)NoticeToast.RenderTransform;
        if (Motion.IsActive)
        {
            var enter = Token<IEasingFunction>("EaseFn.Enter");
            NoticeToast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Token<Duration>("Dur.Card")) { EasingFunction = enter }, HandoffBehavior.SnapshotAndReplace);
            rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, Token<Duration>("Dur.Card")) { EasingFunction = enter });
        }
        else
        {
            NoticeToast.BeginAnimation(OpacityProperty, null);
            rise.BeginAnimation(TranslateTransform.YProperty, null);
            NoticeToast.Opacity = 1;
        }
        noticeTimer.Start();
    }

    private void HideNotice()
    {
        noticeTimer.Stop();
        if (Motion.IsActive)
            NoticeToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, Token<Duration>("Dur.Card.Exit")) { EasingFunction = Token<IEasingFunction>("EaseFn.Exit") },
                HandoffBehavior.SnapshotAndReplace);
        else
        {
            NoticeToast.BeginAnimation(OpacityProperty, null);
            NoticeToast.Opacity = 0;
        }
    }
}
