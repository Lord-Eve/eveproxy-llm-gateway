using System.Windows;
using System.Windows.Media.Animation;

namespace DeepSeekDesktop;

// A cubic-bezier easing for From/To animations, so they can share the KeySpline curves the key frames use.
// The curve is applied as given; EasingMode stays EaseIn because EaseOut and EaseInOut would mirror it.
public sealed class SplineEase : EasingFunctionBase
{
    public static readonly DependencyProperty SplineProperty =
        DependencyProperty.Register(nameof(Spline), typeof(KeySpline), typeof(SplineEase), new PropertyMetadata(null));

    public SplineEase() => EasingMode = EasingMode.EaseIn;

    public KeySpline? Spline
    {
        get => (KeySpline?)GetValue(SplineProperty);
        set => SetValue(SplineProperty, value);
    }

    protected override double EaseInCore(double normalizedTime) => Spline?.GetSplineProgress(normalizedTime) ?? normalizedTime;

    protected override Freezable CreateInstanceCore() => new SplineEase();
}
