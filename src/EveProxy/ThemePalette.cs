using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using EveProxy.Core;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;

namespace EveProxy;

// Baby Blue palette (OKLCH L 87.5%, C 0.066, H 236): 50 #EEF6FF · 100 #DBEAFE · 200 #BFDBFE · 300 #93C5FD · 400 #60A5FA
// 500 #3B82F6 · 600 #2563EB · 700 #1D4ED8 · 800 #1E40AF · 900 #172554. Values follow docs/work-orders/eveproxy-visual-redesign-v2.md §4.
internal static class ThemePalette
{
    public const string LightName = "晴空浅色";
    public const string DarkName = "夜空深色";

    public static string Name(bool dark) => dark ? DarkName : LightName;

    // Key, 晴空浅色 ARGB, 夜空深色 ARGB.
    private static readonly (string Key, uint Light, uint Dark)[] Solids =
    [
        // Tokens used by the current layout.
        ("EpChromeBg", 0xA3FFFFFF, 0x6B172554),
        ("EpTopBarBg", 0xA3FFFFFF, 0x6B172554),
        ("EpCanvasBg", 0x2EFFFFFF, 0x330A1022),
        ("EpSurfaceBg", 0xFFFFFFFF, 0xFF111A36),
        ("EpSubtleBg", 0xFFEEF6FF, 0x8C0A1022),
        ("EpHoverBg", 0x1F3B82F6, 0x1F93C5FD),
        ("EpSelectedBg", 0xFFDBEAFE, 0x2493C5FD),
        ("EpBorder", 0x8C93C5FD, 0x2993C5FD),
        ("EpBorderStrong", 0xFF93C5FD, 0x5293C5FD),
        ("EpText", 0xFF172554, 0xFFEEF6FF),
        ("EpSecondary", 0xFF3F495F, 0xFFBFCDE8),
        // Light tertiary text also sits on the 100 selection and the 200 glow behind the status
        // bar, so it is dark enough for 4.5:1 on #BFDBFE, not only on white.
        ("EpTertiary", 0xFF545E75, 0xFF929CB3),
        ("EpAccent", 0xFF3B82F6, 0xFF93C5FD),
        ("EpAccentText", 0xFF1D4ED8, 0xFF93C5FD),
        ("EpAccentSoft", 0xFFEEF6FF, 0x1793C5FD),
        ("EpPrimaryBtnText", 0xFFFFFFFF, 0xFF172554),
        ("EpStopBg", 0xFFFFF1F3, 0x24F43F5E),
        ("EpStopBorder", 0xFFFBC4CF, 0x66FB7185),
        ("EpStopText", 0xFFBE123C, 0xFFFECDD3),
        ("EpStopIcon", 0xFFE11D48, 0xFFFB7185),
        ("EpSuccess", 0xFF10B981, 0xFF34D399),
        ("EpSuccessSoft", 0xFFECFDF5, 0x1A34D399),
        ("EpSuccessText", 0xFF047857, 0xFFA7F3D0),
        ("EpWarn", 0xFF92400E, 0xFFFCD34D),
        ("EpWarnBg", 0xFFFFF7E6, 0x1FF59E0B),
        ("EpWarnBorder", 0xFFF7D9A0, 0x59F59E0B),
        ("EpDanger", 0xFFBE123C, 0xFFFECDD3),
        ("EpConsoleBg", 0xFF172554, 0xFF070D1E),
        ("EpConsoleBorder", 0xFF1E40AF, 0x2993C5FD),
        ("EpConsoleFg", 0xFFDBEAFE, 0xFFBFCDE8),

        // Glass panels, inset areas and inputs (§4.1).
        ("EpGlassBg", 0xA3FFFFFF, 0x6B172554),
        ("EpGlassBorder", 0x8C93C5FD, 0x2993C5FD),
        ("EpGlassHighlight", 0xE6FFFFFF, 0x0FFFFFFF),
        ("EpInsetBg", 0xCCEEF6FF, 0x8C0A1022),
        ("EpInsetBorder", 0x7393C5FD, 0x2193C5FD),
        ("EpExpanderBg", 0x8CFFFFFF, 0x06FFFFFF),
        ("EpInputBg", 0xFFFFFFFF, 0xFF111A36),
        ("EpInputBorder", 0xFFBFDBFE, 0x2E93C5FD),
        ("EpDashed", 0x8C60A5FA, 0x3893C5FD),
        ("EpSecondaryBtnBg", 0xFFEEF6FF, 0x1793C5FD),
        ("EpSecondaryBtnBorder", 0xFF93C5FD, 0x5293C5FD),
        ("EpSecondaryBtnText", 0xFF1D4ED8, 0xFF93C5FD),
        ("EpNavActiveBar", 0xFF3B82F6, 0xFF93C5FD),
        ("EpNavActiveBg", 0xFFDBEAFE, 0x2493C5FD),
        ("EpNavActiveText", 0xFF1D4ED8, 0xFFEEF6FF),
        ("EpNavText", 0xFF3F495F, 0xFFA9B9D9),
        ("EpSoftBtnBg", 0xA6FFFFFF, 0x0AFFFFFF),
        ("EpSoftBtnBorder", 0xFFBFDBFE, 0x2E93C5FD),
        ("EpEndpointBg", 0xCCFFFFFF, 0x990A1022),
        ("EpEndpointBorder", 0xFFBFDBFE, 0x2493C5FD),
        ("EpEndpointBtnBg", 0xFFDBEAFE, 0x1A93C5FD),

        // Channel rows, switches and the live scope.
        ("EpRowBg", 0x99FFFFFF, 0x08FFFFFF),
        ("EpRowBorder", 0x8093C5FD, 0x1A93C5FD),
        ("EpRowText", 0xFF172554, 0xFFDBEAFE),
        ("EpRowSelectedBorder", 0xFF60A5FA, 0x9993C5FD),
        ("EpRowSelectedText", 0xFF172554, 0xFFF5F9FF),
        ("EpRowEmptyBorder", 0x8C60A5FA, 0x2E93C5FD),
        ("EpRowEmptyText", 0xFF475A86, 0xFFA9B9D9),
        ("EpSwitchOn", 0xFF3B82F6, 0xFF60A5FA),
        ("EpSwitchOff", 0xFFC3CFE4, 0x4DA9B9D9),
        ("EpLed", 0xFF10B981, 0xFF34D399),
        ("EpScopeBg", 0xFF172554, 0xD9050A18),
        ("EpScopeLine", 0xFF93C5FD, 0xFF93C5FD),

        // Core orb, counters, connecting line and request dots.
        ("EpRing", 0x592563EB, 0x5993C5FD),
        ("EpOrbGlow", 0x9993C5FD, 0x4D93C5FD),
        ("EpBarTrack", 0x1F2563EB, 0x2493C5FD),
        ("EpBarTotal", 0xFF60A5FA, 0xFFBFDBFE),
        ("EpBarOk", 0xFF10B981, 0xFF34D399),
        ("EpBarFail", 0xFFFB7185, 0xFFFB7185),
        ("EpLineGlow", 0x4D60A5FA, 0x2E93C5FD),
        ("EpLineCore", 0xFF3B82F6, 0xCCBFDBFE),
        ("EpLineNode", 0xFF2563EB, 0xFFDBEAFE),
        ("EpPulse", 0xFF2563EB, 0xFFEEF6FF),
        ("EpPulseFail", 0xFFE11D48, 0xFFFECDD3),

        // Armillary decoration (docs/work-orders/eveproxy-visual-redesign-v3.md §4): corner marks, bezel ticks, orbits
        // and the starfield. Decoration only, so not held to the text contrast ratios.
        ("EpOrnament", 0x732563EB, 0x8093C5FD),
        ("EpTick", 0x663B82F6, 0x80BFDBFE),
        ("EpTickMajor", 0xCC1D4ED8, 0xE6DBEAFE),
        ("EpOrbit", 0x803B82F6, 0x8C93C5FD),
        ("EpOrbitSoft", 0x5960A5FA, 0x59DBEAFE),
        ("EpStar", 0x5960A5FA, 0xFFDBEAFE),
        ("EpConstellation", 0x1F3B82F6, 0x2493C5FD),

        // Toast.
        ("EpToastBg", 0xF0172554, 0xF5111A36),
        ("EpToastBorder", 0x6693C5FD, 0x4D93C5FD),
        ("EpToastText", 0xFFEEF6FF, 0xFFEEF6FF),

        // Service states (§4.3): background, border, text, dot.
        ("EpIdleBg", 0xFFEEF2F8, 0x1AA9B9D9),
        ("EpIdleBorder", 0xFFCBD5E1, 0x40A9B9D9),
        ("EpIdleText", 0xFF475A86, 0xFFBFCDE8),
        ("EpIdleDot", 0xFF94A3B8, 0xFF8A9CC4),
        ("EpBusyBg", 0xFFFFF7E6, 0x1FF59E0B),
        ("EpBusyBorder", 0xFFF7D9A0, 0x59F59E0B),
        ("EpBusyText", 0xFF92400E, 0xFFFCD34D),
        ("EpBusyDot", 0xFFF59E0B, 0xFFFBBF24),
        ("EpOkBg", 0xFFECFDF5, 0x1A34D399),
        ("EpOkBorder", 0xFFA7F3D0, 0x5234D399),
        ("EpOkText", 0xFF047857, 0xFFA7F3D0),
        ("EpOkDot", 0xFF10B981, 0xFF34D399),
        ("EpErrBg", 0xFFFFF1F3, 0x24F43F5E),
        ("EpErrBorder", 0xFFFBC4CF, 0x66FB7185),
        ("EpErrText", 0xFFBE123C, 0xFFFECDD3),
        ("EpErrDot", 0xFFF43F5E, 0xFFFB7185),
    ];

    // Pastel chips at the same lightness (§4.2); the colour follows the channel, not its position.
    private static readonly Dictionary<string, uint> ChannelColors = new(StringComparer.Ordinal)
    {
        [Providers.DeepSeek] = 0xFF93C5FD,  // Baby Blue
        [Providers.Qingyan] = 0xFFB6F7D4,   // Mint Breeze
        [Providers.Grok] = 0xFFD8C8FF,      // Lavender Mist
        [Providers.CodeBuddy] = 0xFFFFD28A, // Apricot
        [Providers.WorkBuddy] = 0xFFF9A8C4, // Rose Blush
        [Providers.DeepAi] = 0xFFA8CBA0     // Sage Green
    };

    public static Color ChannelColor(string provider) => Argb(ChannelColors.TryGetValue(provider, out var value) ? value : 0xFF93C5FD);

    private static readonly Dictionary<string, SolidColorBrush> ChipBrushes = new(StringComparer.Ordinal);

    // The chip colours are the same in both themes, so one frozen brush per channel serves every row.
    public static SolidColorBrush ChipBrush(string provider)
    {
        if (!ChipBrushes.TryGetValue(provider, out var brush))
        {
            brush = new SolidColorBrush(ChannelColor(provider));
            brush.Freeze();
            ChipBrushes[provider] = brush;
        }
        return brush;
    }

    public static void Apply(bool dark)
    {
        var resources = Application.Current?.Resources;
        if (resources == null) return;

        foreach (var dict in resources.MergedDictionaries)
        {
            if (dict is ThemesDictionary themes)
                themes.Theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        }

        try
        {
            ApplicationAccentColorManager.Apply(
                dark ? Argb(0xFF60A5FA) : Argb(0xFF2563EB),
                dark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        }
        catch (Exception)
        {
            // Headless layout checks have no active HWND; brush tokens below still apply cleanly.
        }

        foreach (var (key, light, darkValue) in Solids)
            resources[key] = Solid(dark ? darkValue : light);

        resources["EpWindowBg"] = dark ? NightSky() : ClearSky();
        resources["EpPrimaryBtnBg"] = dark ? Linear(0xFFBFDBFE, 0xFF93C5FD, vertical: true) : Linear(0xFF2563EB, 0xFF1D4ED8, vertical: true);
        resources["EpRowSelectedBg"] = dark ? Linear(0x2E93C5FD, 0x0D93C5FD, vertical: false) : Linear(0xFFDBEAFE, 0x73DBEAFE, vertical: false);
        resources["EpHairline"] = dark ? Linear(0x5993C5FD, 0x0093C5FD, vertical: false) : Linear(0x592563EB, 0x002563EB, vertical: false);
        resources["EpGlassShadowColor"] = dark ? Argb(0x4D000000) : Argb(0x142563EB);
        resources["EpGlassShadowBlur"] = dark ? 40.0 : 30.0;

        foreach (var (provider, color) in ChannelColors)
            resources["EpChip." + provider] = Solid(color);
        resources["EpChipInk"] = Solid(0xFF172554);

        // Glass panel edge: the top pixel row carries the highlight, the rest of the outline the panel border.
        resources["EpGlassEdge"] = Edge(dark ? 0x0FFFFFFF : 0xE6FFFFFF, dark ? 0x2993C5FD : 0x8C93C5FD);

        // Core orb layers (§5.2). The lit orb is the same in both themes; the off and fault layers replace the
        // prototype's CSS filters (grayscale / brightness / contrast, hue shift to rose) with fixed gradients.
        resources["EpOrbBrush"] = Orb(0xFFFFFFFF, 0xFFEEF6FF, 0xFFBFDBFE, 0xFF60A5FA, 0xFF2563EB, 0xFF1E40AF);
        resources["EpOrbOffBrush"] = dark
            ? Orb(0xFF808080, 0xFF7A7B7C, 0xFF696C71, 0xFF474F5A, 0xFF283041, 0xFF1C202E)
            : Orb(0xFFDFDFDF, 0xFFDFDFDF, 0xFFCCCFD3, 0xFF97A0AA, 0xFF666E7E, 0xFF505462);
        resources["EpOrbFaultBrush"] = Orb(0xFFFFFFFF, 0xFFFFF1F3, 0xFFFECDD3, 0xFFFB7185, 0xFFE11D48, 0xFF9F1239);
        resources["EpOrbShade"] = dark ? Shade(0xFF0A1022, 0xB3, from: 0.40) : Shade(0xFF172554, 0x4D, from: 0.45);
        // Background silk (§8): two large soft spots drifting behind the panels.
        resources["EpSilkA"] = Spot(dark ? 0x2960A5FAu : 0xD9FFFFFFu);
        resources["EpSilkB"] = Spot(dark ? 0x1A93C5FDu : 0x6B93C5FDu);
        resources["EpOrbHalo"] = Halo(dark ? 0xA693C5FD : 0x9960A5FA);
        resources["EpOrbHaloFault"] = Halo(0x73F43F5E);
        // Comet tails (v3 §5.6): the theme's pulse colour at 60% fading to nothing downwards.
        resources["EpPulseTail"] = Tail(Value("EpPulse", dark));
        resources["EpPulseFailTail"] = Tail(Value("EpPulseFail", dark));
    }

    private static uint Value(string key, bool dark)
    {
        foreach (var (name, light, darkValue) in Solids)
            if (name == key) return dark ? darkValue : light;
        throw new KeyNotFoundException(key);
    }

    private static LinearGradientBrush Tail(uint argb)
    {
        var color = Argb(argb);
        var brush = new LinearGradientBrush(Color.FromArgb((byte)Math.Round(color.A * 0.6), color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B), 90);
        brush.Freeze();
        return brush;
    }

    // The orb gradient: a circle centred at (36%, 30%) reaching the far corner of the box, like CSS
    // radial-gradient(circle at 36% 30%, …), with stops at 0, 12, 30, 58, 82 and 100%.
    private static RadialGradientBrush Orb(params uint[] colors)
    {
        double[] offsets = [0, 0.12, 0.30, 0.58, 0.82, 1.0];
        var brush = new RadialGradientBrush { Center = new Point(0.36, 0.30), GradientOrigin = new Point(0.36, 0.30), RadiusX = 0.948, RadiusY = 0.948 };
        for (int i = 0; i < offsets.Length; i++) brush.GradientStops.Add(new GradientStop(Argb(colors[i]), offsets[i]));
        brush.Freeze();
        return brush;
    }

    // Inner shadow towards the lower right, drawn over the orb instead of an inset box-shadow.
    private static RadialGradientBrush Shade(uint rgb, byte alpha, double from)
    {
        var color = Argb(rgb);
        var brush = new RadialGradientBrush { Center = new Point(0.36, 0.30), GradientOrigin = new Point(0.36, 0.30), RadiusX = 0.948, RadiusY = 0.948 };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), from));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, color.R, color.G, color.B), 0.80));
        brush.Freeze();
        return brush;
    }

    // Soft light around the orb, drawn by a larger ellipse behind it rather than a DropShadowEffect (§9).
    private static RadialGradientBrush Halo(uint argb)
    {
        var color = Argb(argb);
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(color, 0.58));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(color.A * 0.45), color.R, color.G, color.B), 0.72));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze();
        return brush;
    }

    // A soft spot that fades to nothing at the edge of its ellipse (CSS radial-gradient(closest-side, …) under a blur).
    private static RadialGradientBrush Spot(uint argb)
    {
        var color = Argb(argb);
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(color.A * 0.5), color.R, color.G, color.B), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush Edge(uint highlight, uint border)
    {
        var brush = new LinearGradientBrush(Argb(highlight), Argb(border), new Point(0, 0), new Point(0, 2)) { MappingMode = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }

    internal static Color Argb(uint value) =>
        Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static SolidColorBrush Solid(uint argb)
    {
        var brush = new SolidColorBrush(Argb(argb));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush Linear(uint from, uint to, bool vertical)
    {
        var brush = new LinearGradientBrush(Argb(from), Argb(to), vertical ? 90 : 0);
        brush.Freeze();
        return brush;
    }

    // 晴空浅色: 50→100 diagonal, a white highlight from the top left and a 200 glow at the bottom right.
    private static Brush ClearSky() => Layered(
        Linear(0xFFEEF6FF, 0xFFDBEAFE, new Point(0.32, 0), new Point(0.68, 1)),
        Glow(0xFFFFFFFF, center: new Point(0.12, -0.08), radius: new Size(1.24, 1.53), fadeAt: 0.46),
        Glow(0xFFBFDBFE, center: new Point(1.0, 1.05), radius: new Size(1.41, 1.48), fadeAt: 0.55));

    // 夜空深色: #0A1022 with a 300 @16% glow at the top right and a 600 @24% glow at the bottom left.
    private static Brush NightSky() => Layered(
        Solid(0xFF0A1022),
        Glow(0x2993C5FD, center: new Point(0.88, -0.10), radius: new Size(1.24, 1.56), fadeAt: 0.50),
        Glow(0x3D2563EB, center: new Point(0.0, 1.05), radius: new Size(1.41, 1.48), fadeAt: 0.55));

    private static LinearGradientBrush Linear(uint from, uint to, Point start, Point end)
    {
        var brush = new LinearGradientBrush(Argb(from), Argb(to), start, end);
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush Glow(uint argb, Point center, Size radius, double fadeAt)
    {
        var color = Argb(argb);
        var brush = new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = radius.Width,
            RadiusY = radius.Height
        };
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), fadeAt));
        brush.Freeze();
        return brush;
    }

    // One brush made of stacked full-size layers, so the window background stays a single resource.
    private static DrawingBrush Layered(params Brush[] layers)
    {
        var group = new DrawingGroup();
        var bounds = new RectangleGeometry(new Rect(0, 0, 1, 1));
        bounds.Freeze();
        foreach (var layer in layers) group.Children.Add(new GeometryDrawing(layer, null, bounds));
        var brush = new DrawingBrush(group) { Stretch = Stretch.Fill };
        // The background never changes while the window is open; caching keeps animated regions cheap to redraw.
        RenderOptions.SetCachingHint(brush, CachingHint.Cache);
        brush.Freeze();
        return brush;
    }
}
