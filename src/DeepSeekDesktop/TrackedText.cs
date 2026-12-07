using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Media;

namespace DeepSeekDesktop;

// A one-line label with letter spacing (CSS letter-spacing), which TextBlock cannot do: used for the small
// monospace captions such as "CORE · ONLINE". Screen readers get the plain text.
public sealed class TrackedText : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(TrackedText),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    // Extra space after each character, in em.
    public static readonly DependencyProperty TrackingProperty = DependencyProperty.Register(nameof(Tracking), typeof(double), typeof(TrackedText),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner(typeof(TrackedText),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontFamily, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(typeof(TrackedText),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontSize, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontWeightProperty = TextElement.FontWeightProperty.AddOwner(typeof(TrackedText),
        new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(TrackedText),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public double Tracking { get => (double)GetValue(TrackingProperty); set => SetValue(TrackingProperty, value); }
    public FontFamily FontFamily { get => (FontFamily)GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public FontWeight FontWeight { get => (FontWeight)GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, height = 0;
        foreach (var (_, advance, glyphHeight) in Layout(Brushes.Black))
        {
            x += advance;
            height = Math.Max(height, glyphHeight);
        }
        if (height == 0) height = Format("X", Brushes.Black).Height;
        return new Size(Math.Max(0, x - Tracking * FontSize), height);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double x = 0;
        foreach (var (text, advance, _) in Layout(Foreground))
        {
            drawingContext.DrawText(text, new Point(x, 0));
            x += advance;
        }
    }

    // One step per Unicode character, so a character outside the BMP (a surrogate pair) is never split.
    private IEnumerable<(FormattedText Text, double Advance, double Height)> Layout(Brush brush)
    {
        foreach (var rune in (Text ?? "").EnumerateRunes())
        {
            var text = Format(rune.ToString(), brush);
            yield return (text, text.WidthIncludingTrailingWhitespace + Tracking * FontSize, text.Height);
        }
    }

    // Unlike TextBlock, the glyphs here are laid out for the DPI read in MeasureOverride and OnRender; moving to a monitor
    // with another scale must lay them out again.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
        InvalidateVisual();
    }

    // Follows the inherited TextOptions.TextFormattingMode like a TextBlock does (Display in the window, Ideal on a
    // scaled stage).
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextOptions.TextFormattingModeProperty)
        {
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    private FormattedText Format(string text, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(FontFamily, FontStyles.Normal, FontWeight, FontStretches.Normal),
            FontSize, brush, null, TextOptions.GetTextFormattingMode(this), VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override AutomationPeer OnCreateAutomationPeer() => new TrackedTextAutomationPeer(this);

    private sealed class TrackedTextAutomationPeer(TrackedText owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override string GetClassNameCore() => nameof(TrackedText);
        protected override string GetNameCore() => ((TrackedText)Owner).Text ?? "";
    }
}
