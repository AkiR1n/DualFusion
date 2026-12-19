using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace DualFusion;

internal enum OrbSize
{
    Mini,
    Core,
    Hero
}

internal enum OrbState
{
    Connected,
    Direct,
    Waiting,
    Paused
}

internal static class OrbGeometry
{
    internal static double RoundHalfUp(double value) => Math.Floor(value + 0.5);

    internal static PathGeometry FullCircle(double cx, double cy, double r, bool filled = true)
    {
        var geo = new PathGeometry();
        if (r <= 1e-6) return geo;
        var fig = new PathFigure
        {
            StartPoint = new Point(cx - r, cy),
            IsClosed = true,
            IsFilled = filled
        };
        fig.Segments.Add(new ArcSegment
        {
            Point = new Point(cx + r, cy),
            Size = new Size(r, r),
            IsLargeArc = false,
            SweepDirection = SweepDirection.Clockwise
        });
        fig.Segments.Add(new ArcSegment
        {
            Point = new Point(cx - r, cy),
            Size = new Size(r, r),
            IsLargeArc = false,
            SweepDirection = SweepDirection.Clockwise
        });
        geo.Figures.Add(fig);
        return geo;
    }

    internal static PathGeometry Crescent(double x1, double y1, double r1, double x2, double y2, double rCut)
    {
        const double eps = 1e-6;
        if (r1 <= eps) return new PathGeometry();

        double dx = x2 - x1;
        double dy = y2 - y1;
        double d = Math.Sqrt(dx * dx + dy * dy);

        if (d + r1 <= rCut + eps)
            return new PathGeometry();

        if (d >= r1 + rCut - eps)
            return FullCircle(x1, y1, r1, filled: true);

        if (d + rCut <= r1 + eps)
        {
            var outer = FullCircle(x1, y1, r1, filled: true);
            outer.FillRule = FillRule.EvenOdd;
            if (rCut > eps)
            {
                var hole = FullCircle(x2, y2, rCut, filled: true);
                MoveFigures(hole, outer);
            }
            return outer;
        }

        double a = (r1 * r1 - rCut * rCut + d * d) / (2.0 * d);
        double b = d - a;
        double h = Math.Sqrt(Math.Max(0.0, r1 * r1 - a * a));
        double ux = dx / d;
        double uy = dy / d;
        double mx = x1 + a * ux;
        double my = y1 + a * uy;

        var p = new Point(mx - h * uy, my + h * ux);
        var q = new Point(mx + h * uy, my - h * ux);

        var geo = new PathGeometry();
        var fig = new PathFigure
        {
            StartPoint = p,
            IsClosed = true,
            IsFilled = true
        };
        fig.Segments.Add(new ArcSegment
        {
            Point = q,
            Size = new Size(r1, r1),
            IsLargeArc = a > 0,
            SweepDirection = SweepDirection.Clockwise
        });
        fig.Segments.Add(new ArcSegment
        {
            Point = p,
            Size = new Size(rCut, rCut),
            IsLargeArc = b < 0,
            SweepDirection = SweepDirection.Counterclockwise
        });
        geo.Figures.Add(fig);
        return geo;
    }

    internal static PathGeometry Band(double outer, double width, Func<double, PathGeometry> body)
    {
        if (width <= 0 || width >= outer) return body(outer);
        var g = body(outer);
        g.FillRule = FillRule.EvenOdd;
        var hole = body(outer - width);
        MoveFigures(hole, g);
        return g;
    }

    internal static PathGeometry CircleBand(double cx, double cy, double outerR, double innerR)
    {
        var g = FullCircle(cx, cy, outerR, filled: true);
        g.FillRule = FillRule.EvenOdd;
        if (innerR > 1e-6 && innerR < outerR)
            MoveFigures(FullCircle(cx, cy, innerR, filled: true), g);
        return g;
    }

    internal static PathGeometry Glint(Point c, double q, double delta, double halfDeg)
    {
        double t = Math.Atan2(ProtocolTheme.LightY, ProtocolTheme.LightX);
        double g = halfDeg * Math.PI / 180.0;
        double den = q * (1.0 - Math.Cos(g)) - delta;
        if (den <= 1e-6 || delta <= 0 || halfDeg <= 0 || halfDeg >= 90)
            return new PathGeometry();

        double s = (2.0 * q * delta - delta * delta) / (2.0 * den);
        double ri = q + s - delta;
        Point At(double a) => new(c.X + q * Math.Cos(a), c.Y + q * Math.Sin(a));

        var p = At(t - g);
        var fig = new PathFigure
        {
            StartPoint = p,
            IsClosed = true,
            IsFilled = true
        };
        fig.Segments.Add(new ArcSegment
        {
            Point = At(t + g),
            Size = new Size(q, q),
            IsLargeArc = false,
            SweepDirection = SweepDirection.Clockwise
        });
        fig.Segments.Add(new ArcSegment
        {
            Point = p,
            Size = new Size(ri, ri),
            IsLargeArc = false,
            SweepDirection = SweepDirection.Counterclockwise
        });
        var path = new PathGeometry();
        path.Figures.Add(fig);
        return path;
    }

    internal static PathGeometry OpenArc(Point c, double r, double startDeg, double sweepDeg)
    {
        var g = new PathGeometry();
        if (sweepDeg <= 0.01) return g;
        double clamped = Math.Min(sweepDeg, 359.5);
        Point At(double deg)
        {
            double a = deg * Math.PI / 180.0;
            return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
        }
        var f = new PathFigure
        {
            StartPoint = At(startDeg),
            IsClosed = false,
            IsFilled = false
        };
        f.Segments.Add(new ArcSegment
        {
            Point = At(startDeg + clamped),
            Size = new Size(r, r),
            IsLargeArc = clamped > 180.0,
            SweepDirection = SweepDirection.Clockwise
        });
        g.Figures.Add(f);
        return g;
    }

    internal static PathGeometry MultiOpenArcs(Point c, double r, params (double StartDeg, double SweepDeg)[] arcs)
    {
        var g = new PathGeometry();
        foreach (var (start, sweep) in arcs)
        {
            var single = OpenArc(c, r, start, sweep);
            MoveFigures(single, g);
        }
        return g;
    }

    internal static PathGeometry Cross(double cx, double cy, double arm)
    {
        var geo = new PathGeometry();
        var d1 = new PathFigure { StartPoint = new Point(cx - arm, cy - arm), IsClosed = false, IsFilled = false };
        d1.Segments.Add(new LineSegment { Point = new Point(cx + arm, cy + arm) });
        var d2 = new PathFigure { StartPoint = new Point(cx + arm, cy - arm), IsClosed = false, IsFilled = false };
        d2.Segments.Add(new LineSegment { Point = new Point(cx - arm, cy + arm) });
        geo.Figures.Add(d1);
        geo.Figures.Add(d2);
        return geo;
    }

    internal static PathGeometry? OutputGlyphFill(OutputMode mode, Point o, bool isCore)
    {
        double scale = isCore ? 0.50 : 1.0;
        switch (mode)
        {
            case OutputMode.XInput:
            {
                var origin = new Point(o.X, o.Y - 0.45 * scale);
                var g = new PathGeometry { FillRule = FillRule.EvenOdd };
                AddPolygon(g, origin, scale,
                    (-10.0, 9.0), (-2.25, -10.0), (2.25, -10.0), (10.0, 9.0),
                    (6.25, 9.0), (4.55, 4.60), (-4.55, 4.60), (-6.25, 9.0));
                if (isCore)
                {
                    AddPolygon(g, origin, scale,
                        (-3.60, 1.55), (-0.85, -5.90), (0.85, -5.90), (3.60, 1.55));
                }
                else
                {
                    AddPolygon(g, origin, scale,
                        (-3.38, 1.55), (-0.45, -6.05), (0.45, -6.05), (3.38, 1.55));
                }
                return g;
            }
            case OutputMode.DS4:
            {
                double outerR = isCore ? 5.10 : 10.15;
                double innerR = isCore ? 3.45 : 7.05;
                return CircleBand(o.X, o.Y, outerR, innerR);
            }
            case OutputMode.DSE:
            {
                var origin = new Point(o.X + 0.55 * scale, o.Y);
                var g = new PathGeometry();
                AddPolygon(g, origin, scale,
                    (-7.2, -9.4), (7.2, -9.4), (7.2, -6.3), (-3.8, -6.3),
                    (-3.8, -1.65), (5.55, -1.65), (5.55, 1.45), (-3.8, 1.45),
                    (-3.8, 6.3), (7.2, 6.3), (7.2, 9.4), (-7.2, 9.4));
                return g;
            }
            case OutputMode.Keyboard:
            {
                var origin = new Point(o.X + 0.35 * scale, o.Y);
                var g = new PathGeometry();
                AddPolygon(g, origin, scale,
                    (-8.1, -9.4), (-4.7, -9.4), (-4.7, -0.85), (3.9, -9.4),
                    (8.4, -9.4), (0.15, -1.12), (8.75, 9.4), (4.32, 9.4),
                    (-2.25, 1.25), (-4.7, 3.68), (-4.7, 9.4), (-8.1, 9.4));
                return g;
            }
            default:
                return null;
        }
    }

    internal static PathGeometry? OutputGlyphStroke(OutputMode mode, Point o, bool isCore)
    {
        if (mode != OutputMode.DS5) return null;
        double scale = isCore ? 0.50 : 1.0;
        var origin = new Point(o.X, o.Y - 0.25 * scale);
        var g = new PathGeometry();
        var fig = new PathFigure
        {
            StartPoint = new Point(origin.X, origin.Y - 10.4 * scale),
            IsClosed = true,
            IsFilled = false
        };
        fig.Segments.Add(new LineSegment { Point = new Point(origin.X + 10.15 * scale, origin.Y + 7.35 * scale) });
        fig.Segments.Add(new LineSegment { Point = new Point(origin.X - 10.15 * scale, origin.Y + 7.35 * scale) });
        g.Figures.Add(fig);
        return g;
    }

    static void AddPolygon(PathGeometry g, Point origin, double scale, params (double X, double Y)[] pts)
    {
        var f = new PathFigure
        {
            StartPoint = new Point(origin.X + pts[0].X * scale, origin.Y + pts[0].Y * scale),
            IsClosed = true,
            IsFilled = true
        };
        for (int i = 1; i < pts.Length; i++)
            f.Segments.Add(new LineSegment { Point = new Point(origin.X + pts[i].X * scale, origin.Y + pts[i].Y * scale) });
        g.Figures.Add(f);
    }

    static void MoveFigures(PathGeometry from, PathGeometry to)
    {
        while (from.Figures.Count > 0)
        {
            var f = from.Figures[0];
            from.Figures.RemoveAt(0);
            to.Figures.Add(f);
        }
    }
}

// Unified satin-enamel protocol orb swatch used in the vertical rail (14/18), RadialOverlay (24), and profile rows (11/14).
internal sealed class ProtocolSwatch : Canvas
{
    readonly double diameter;
    readonly double directBandWidth;
    readonly bool withGlint;

    readonly XamlPath bodyPath;
    readonly XamlPath? glintPath;

    readonly PathGeometry solidGeo;
    readonly PathGeometry directGeo;
    readonly PathGeometry? glintGeo;

    (OutputMode Mode, bool IsEdge, bool Dark)? lastKey;

    internal ProtocolSwatch(double diameter, double directBandWidth, bool withGlint = false)
    {
        this.diameter = diameter;
        this.directBandWidth = directBandWidth;
        this.withGlint = withGlint;

        Width = diameter;
        Height = diameter;
        UseLayoutRounding = false;
        IsHitTestVisible = false;

        double r = diameter * 0.5;
        var c = new Point(r, r);

        solidGeo = OrbGeometry.FullCircle(r, r, r, filled: true);
        directGeo = OrbGeometry.Band(r, directBandWidth, rad => OrbGeometry.FullCircle(r, r, rad, filled: true));

        bodyPath = new XamlPath
        {
            Width = diameter,
            Height = diameter,
            Stretch = Stretch.None,
            StrokeThickness = 0,
            IsHitTestVisible = false
        };
        Children.Add(bodyPath);

        if (withGlint)
        {
            glintGeo = OrbGeometry.Glint(c, r - 0.45, 0.80, 42.0);
            glintPath = new XamlPath
            {
                Width = diameter,
                Height = diameter,
                Stretch = Stretch.None,
                StrokeThickness = 0,
                Data = glintGeo,
                IsHitTestVisible = false
            };
            Children.Add(glintPath);
        }
    }

    internal void Update(OutputMode mode, string? model, bool dark)
    {
        bool isEdge = ProtocolTheme.IsEdge(model);
        var key = (mode, isEdge, dark);
        if (lastKey == key) return;
        lastKey = key;

        double r = diameter * 0.5;
        var c = new Point(r, r);
        Color baseColor = mode == OutputMode.Direct
            ? ProtocolTheme.InputColor(model, false, false, dark)
            : ProtocolTheme.OutputColor(mode, model, false, false, dark);

        if (glintPath != null) glintPath.Visibility = Visibility.Collapsed;
        if (mode == OutputMode.Direct)
        {
            bodyPath.Data = directGeo;
            bodyPath.Fill = new SolidColorBrush(baseColor);
        }
        else
        {
            bodyPath.Data = solidGeo;
            bodyPath.Fill = new SolidColorBrush(baseColor);
        }
    }
}

internal sealed class DualCircleOrb : Grid
{
    sealed class StageHitOverlay : Grid
    {
        internal StageHitOverlay(double width, double height)
        {
            Width = width;
            Height = height;
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        internal void SetHandCursor(bool hand)
        {
            try
            {
                ProtectedCursor = hand ? InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
            }
            catch { }
        }
    }

    enum HitZone { None, Input, Output }

    const double WipeFeatherDip = 14.0;
    const int WipeDurationMs = 210;
    const double GlyphRollDip = 4.5;
    const int WheelDetentUnits = 120;
    const int WheelIdleResetMs = 250;

    static readonly UISettings UiSettings = new();
    static readonly AccessibilitySettings AccessSettings = new();

    readonly OrbSize size;
    readonly double canvasW, canvasH;

    // Live geometry metrics (fixed for Hero/Core; DPI-snapped for Mini)
    double ix, iy, ox, oy, orbR, cutR, directBandW, waitBandW;
    double miniBuiltScale = -1;
    XamlRoot? subscribedRoot;

    // Cached immutable geometries for current size/scale
    PathGeometry inCrescentGeo = null!;
    PathGeometry inFullCircleGeo = null!;
    PathGeometry inWaitingGeo = null!;
    PathGeometry outSolidGeo = null!;
    PathGeometry outDirectGeo = null!;
    PathGeometry outWaitingGeo = null!;
    PathGeometry? wipeSolidGeo, wipeGlintGeo;
    PathGeometry? pendingGlintGeo;
    PathGeometry? inContactGeo, inGlintGeo, inGlintPulseGeo, outSolidGlintGeo, outDirectGlintGeo, outSolidPulseGlintGeo, outDirectPulseGlintGeo;
    PathGeometry? batteryTrackGeo, batteryFullValueGeo;
    readonly PathGeometry?[] outGlyphFills = new PathGeometry?[6];
    readonly PathGeometry?[] outGlyphStrokes = new PathGeometry?[6];
    readonly PathGeometry?[] outIncomingGlyphFills = new PathGeometry?[6];
    readonly PathGeometry?[] outIncomingGlyphStrokes = new PathGeometry?[6];

    // Persistent paint stack (grouped into input/output canvases for diagonal pause separation + fusion intro)
    readonly Canvas stage;
    readonly Canvas inOrbGroup;
    readonly Canvas outOrbGroup;
    readonly Ellipse? rearShadowEllipse, frontShadowEllipse;
    readonly XamlPath? batteryTrackPath, batteryValuePath;
    readonly Grid? batteryBadgeHost;
    readonly StackPanel? batteryBadgePanel;
    readonly FontIcon? batteryChargeIcon;
    readonly TextBlock? batteryPercentText;
    readonly TextBlock? batteryAlertText;
    readonly XamlPath inBodyPath;
    readonly XamlPath? inContactPath, inGlintPath, inGlintPulsePath;
    readonly XamlPath outBodyPath;
    readonly XamlPath? outGlintPath, outGlintPulsePath;
    readonly Canvas? pendingFillLayer;
    readonly Ellipse? pendingBodyPath, pendingShadePath, pendingEdgeGlowPath;
    readonly XamlPath? pendingGlintPath;
    readonly Canvas? outGlyphLayer;
    readonly XamlPath? outGlyphFillPath, outGlyphStrokePath;
    readonly Canvas? outIncomingGlyphLayer;
    readonly XamlPath? outIncomingGlyphFillPath, outIncomingGlyphStrokePath;

    // Signature DualFusion launch animation layer (two diagonal rings -> center blue fusion -> live state)
    readonly Canvas? introLayer;
    readonly Ellipse? introRingA, introRingB;
    readonly SolidColorBrush? introBrushA, introBrushB;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? introTimer;
    long introStartMs;
    bool introActive;
    bool? lastPauseSeparated;

    // Pre-allocated zero-GC brushes for 60fps directional color-melt (identical final color => zero flash!)
    readonly LinearGradientBrush? reusableMeltBrush;
    readonly GradientStop[]? meltStops;
    readonly LinearGradientBrush? reusableDirectBrush;
    readonly GradientStop[]? directStops;
    readonly LinearGradientBrush? reusableWaveBrush;
    readonly GradientStop[]? waveStops;
    readonly SolidColorBrush reusableGlyphBrush = new(Color.FromArgb(255, 255, 255, 255));

    // Hero directional vertical gradient wipe staging (off-view sampled source + compositor mask overlay)
    readonly Canvas? wipeSourceHost;
    readonly XamlPath? wipeBodyPath, wipeGlintPath;
    readonly Grid? wipeOverlayHost;
    int wipeGeneration;
    bool wipeActive;
    (OutputMode Mode, int Direction)? queuedWipe;

    // Fast 170ms Win11 Fluent directional sweep + micro-spring state
    const double FastSweepDurationMs = 170.0;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? sweepTimer;
    bool sweepActive;
    long sweepStartMs;
    OutputMode sweepFromMode = OutputMode.Direct;
    OutputMode sweepTargetMode = OutputMode.Direct;
    int sweepDirection = 1;

    // Directional color-melt rendering state (driven by 170ms Fluent sweep or --smoke midpoint capture)
    bool pendingFillActive;
    OutputMode pendingFromMode = OutputMode.Direct;
    OutputMode pendingTargetMode = OutputMode.Direct;
    int pendingDirection = 1;
    double pendingProgress;
    (OutputMode From, OutputMode To, bool Dark, bool IsEdge)? lastPendingPaintKey;

    readonly StageHitOverlay? hitOverlay;

    // State
    string model = "";
    OutputMode mode = OutputMode.Direct;
    bool paused;
    bool waiting = true;
    bool direct;
    int battery = -1;
    bool charging;
    bool managed;
    bool dark = true;
    bool stateApplied;

    (bool IsEdge, OutputMode Mode, OrbState State, bool Dark, bool HighContrast, double Scale)? lastPaletteKey;
    (int Battery, bool Charging, bool ShowBattery, bool IsEdge, bool Dark, bool HighContrast)? lastBatteryKey;

    HitZone hoveredZone = HitZone.None;
    HitZone pressedZone = HitZone.None;
    int wheelRemainder;
    long lastWheelTick;
    long lastPulseTick;

    internal event Action? InputClicked;
    internal event Action? OutputClicked;
    internal event Action<int>? ModeScrolled;
    internal event Action<bool>? OutputHoverChanged;
    internal bool ShowTooltips { get; set; }
    internal string? InputTooltip { get; set; }
    internal string? OutputTooltip { get; set; }
    internal bool IsOutputHovered => hoveredZone == HitZone.Output;

    internal DualCircleOrb(OrbSize size = OrbSize.Hero)
    {
        this.size = size;
        switch (size)
        {
            case OrbSize.Mini:
                canvasW = 24;
                canvasH = 24;
                break;
            case OrbSize.Core:
                canvasW = 64;
                canvasH = 56;
                break;
            default:
                canvasW = 174;
                canvasH = 146;
                break;
        }

        Width = canvasW;
        Height = canvasH;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        stage = new Canvas
        {
            Width = canvasW,
            Height = canvasH,
            UseLayoutRounding = false,
            IsHitTestVisible = false
        };
        inOrbGroup = new Canvas
        {
            Width = canvasW,
            Height = canvasH,
            UseLayoutRounding = false,
            IsHitTestVisible = false
        };
        outOrbGroup = new Canvas
        {
            Width = canvasW,
            Height = canvasH,
            UseLayoutRounding = false,
            IsHitTestVisible = false
        };
        stage.Children.Add(inOrbGroup);
        stage.Children.Add(outOrbGroup);
        Children.Add(stage);

        // Layer 1: Hero local depth pools (collapsed in flat MD3E look)
        if (size == OrbSize.Hero)
        {
            rearShadowEllipse = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            frontShadowEllipse = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            inOrbGroup.Children.Add(rearShadowEllipse);
            outOrbGroup.Children.Add(frontShadowEllipse);

            // Layer 2: Sole Hero outer battery halo around the input orb (240°, 3.5 DIP) + tucked numeric % badge
            batteryTrackPath = MakeStrokedLayer(3.5);
            batteryValuePath = MakeStrokedLayer(3.5);
            batteryChargeIcon = new FontIcon
            {
                Glyph = "\uE945",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 9.0,
                Opacity = 0.90,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            batteryPercentText = new TextBlock
            {
                Text = "",
                FontSize = 10.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Opacity = 0.86,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            batteryBadgePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Children = { batteryChargeIcon, batteryPercentText }
            };
            batteryBadgeHost = new Grid
            {
                Width = 42,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Children = { batteryBadgePanel }
            };
            batteryAlertText = new TextBlock
            {
                Text = "!",
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            inOrbGroup.Children.Add(batteryTrackPath);
            inOrbGroup.Children.Add(batteryValuePath);
            inOrbGroup.Children.Add(batteryBadgeHost);
            inOrbGroup.Children.Add(batteryAlertText);
        }

        // Layer 3: Input body (flat MD3E crescent / full circle on pause / waiting ring)
        inBodyPath = MakeFilledLayer();
        inOrbGroup.Children.Add(inBodyPath);

        if (size == OrbSize.Hero)
        {
            inContactPath = MakeFilledLayer();
            inContactPath.Visibility = Visibility.Collapsed;
            inOrbGroup.Children.Add(inContactPath);
        }
        if (size != OrbSize.Mini)
        {
            inGlintPath = MakeFilledLayer();
            inGlintPath.Visibility = Visibility.Collapsed;
            inOrbGroup.Children.Add(inGlintPath);
            if (size == OrbSize.Hero)
            {
                inGlintPulsePath = MakeFilledLayer();
                inGlintPulsePath.Visibility = Visibility.Collapsed;
                inOrbGroup.Children.Add(inGlintPulsePath);
            }
        }

        // Layer 6: Output body (flat MD3E circle or Direct hollow ring)
        outBodyPath = MakeFilledLayer();
        outOrbGroup.Children.Add(outBodyPath);

        if (size != OrbSize.Mini)
        {
            outGlintPath = MakeFilledLayer();
            outGlintPath.Visibility = Visibility.Collapsed;
            outOrbGroup.Children.Add(outGlintPath);
            if (size == OrbSize.Hero)
            {
                outGlintPulsePath = MakeFilledLayer();
                outGlintPulsePath.Visibility = Visibility.Collapsed;
                outOrbGroup.Children.Add(outGlintPulsePath);

                // Off-view clipped source surface for smooth Composition vertical gradient wipe
                wipeBodyPath = MakeFilledLayer();
                wipeGlintPath = MakeFilledLayer();
                wipeSourceHost = new Canvas
                {
                    Width = canvasW,
                    Height = canvasH,
                    UseLayoutRounding = false,
                    IsHitTestVisible = false,
                    Children = { wipeBodyPath, wipeGlintPath }
                };
                var clipContainer = new Canvas
                {
                    Width = canvasW,
                    Height = canvasH,
                    IsHitTestVisible = false,
                    Clip = new RectangleGeometry { Rect = new Rect(0, 0, 0, 0) },
                    Children = { wipeSourceHost }
                };
                outOrbGroup.Children.Add(clipContainer);

                wipeOverlayHost = new Grid
                {
                    Width = canvasW,
                    Height = canvasH,
                    IsHitTestVisible = false
                };
                outOrbGroup.Children.Add(wipeOverlayHost);

                // Pre-allocated zero-GC directional color-melt layer (exact-sized Ellipses, pure matte MD3E color match)
                reusableMeltBrush = new LinearGradientBrush { MappingMode = BrushMappingMode.RelativeToBoundingBox };
                meltStops = new GradientStop[5];
                for (int i = 0; i < 5; i++) { meltStops[i] = new GradientStop(); reusableMeltBrush.GradientStops.Add(meltStops[i]); }

                reusableDirectBrush = new LinearGradientBrush { MappingMode = BrushMappingMode.RelativeToBoundingBox };
                directStops = new GradientStop[4];
                for (int i = 0; i < 4; i++) { directStops[i] = new GradientStop(); reusableDirectBrush.GradientStops.Add(directStops[i]); }

                reusableWaveBrush = new LinearGradientBrush { MappingMode = BrushMappingMode.RelativeToBoundingBox };
                waveStops = new GradientStop[3];
                for (int i = 0; i < 3; i++) { waveStops[i] = new GradientStop(); reusableWaveBrush.GradientStops.Add(waveStops[i]); }

                pendingBodyPath = new Ellipse { IsHitTestVisible = false };
                pendingShadePath = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                pendingEdgeGlowPath = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                pendingGlintPath = MakeFilledLayer();
                pendingGlintPath.Visibility = Visibility.Collapsed;
                pendingFillLayer = new Canvas
                {
                    Width = canvasW,
                    Height = canvasH,
                    UseLayoutRounding = false,
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed,
                    Children = { pendingBodyPath, pendingShadePath, pendingEdgeGlowPath, pendingGlintPath }
                };
                outOrbGroup.Children.Add(pendingFillLayer);
            }

            // Layer 8: Crisp geometric vector inlays (primary + incoming for smooth vertical roll)
            outGlyphFillPath = MakeFilledLayer();
            outGlyphStrokePath = MakeGlyphStrokeLayer(size == OrbSize.Hero ? 3.0 : 1.65);
            outGlyphLayer = new Canvas
            {
                Width = canvasW,
                Height = canvasH,
                UseLayoutRounding = false,
                IsHitTestVisible = false,
                Children = { outGlyphFillPath, outGlyphStrokePath }
            };
            outOrbGroup.Children.Add(outGlyphLayer);

            if (size == OrbSize.Hero)
            {
                outIncomingGlyphFillPath = MakeFilledLayer();
                outIncomingGlyphStrokePath = MakeGlyphStrokeLayer(3.0);
                outIncomingGlyphLayer = new Canvas
                {
                    Width = canvasW,
                    Height = canvasH,
                    UseLayoutRounding = false,
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed,
                    Children = { outIncomingGlyphFillPath, outIncomingGlyphStrokePath }
                };
                outOrbGroup.Children.Add(outIncomingGlyphLayer);

                // Signature DualFusion Launch Intro Layer (two diagonal rings -> center blue fusion -> live state)
                introBrushA = new SolidColorBrush(ProtocolTheme.DS5);
                introBrushB = new SolidColorBrush(ProtocolTheme.DS5);
                introRingA = new Ellipse { Fill = null, Stroke = introBrushA, StrokeThickness = 5.4, IsHitTestVisible = false };
                introRingB = new Ellipse { Fill = null, Stroke = introBrushB, StrokeThickness = 5.4, IsHitTestVisible = false };
                introLayer = new Canvas
                {
                    Width = canvasW,
                    Height = canvasH,
                    UseLayoutRounding = false,
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed,
                    Children = { introRingA, introRingB }
                };
                stage.Children.Add(introLayer);
            }
        }

        // Layer 9: Hero analytic pointer hit overlay (Output priority including Direct hole; neutral gap)
        if (size == OrbSize.Hero)
        {
            hitOverlay = new StageHitOverlay(canvasW, canvasH);
            hitOverlay.PointerMoved += OnStagePointerMoved;
            hitOverlay.PointerExited += OnStagePointerExited;
            hitOverlay.PointerPressed += OnStagePointerPressed;
            hitOverlay.PointerReleased += OnStagePointerReleased;
            hitOverlay.PointerCaptureLost += (_, _) => pressedZone = HitZone.None;
            hitOverlay.PointerWheelChanged += OnWheelChanged;
            Children.Add(hitOverlay);

            InitHeroGlintOpacities();
        }

        BuildGeometry(scale: 1.0);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        ApplyAll(force: true);
    }

    XamlPath MakeFilledLayer() => new()
    {
        Width = canvasW,
        Height = canvasH,
        Stretch = Stretch.None,
        Stroke = null,
        StrokeThickness = 0,
        IsHitTestVisible = false
    };

    XamlPath MakeStrokedLayer(double thickness) => new()
    {
        Width = canvasW,
        Height = canvasH,
        Stretch = Stretch.None,
        Fill = null,
        StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        IsHitTestVisible = false
    };

    XamlPath MakeGlyphStrokeLayer(double thickness) => new()
    {
        Width = canvasW,
        Height = canvasH,
        Stretch = Stretch.None,
        Fill = null,
        StrokeThickness = thickness,
        StrokeLineJoin = PenLineJoin.Round,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        IsHitTestVisible = false
    };

    void InitHeroGlintOpacities()
    {
        if (App.Testing)
        {
            if (inGlintPath != null) inGlintPath.Opacity = 0.85;
            if (outGlintPath != null) outGlintPath.Opacity = 0.85;
            if (inGlintPulsePath != null) inGlintPulsePath.Opacity = 0.0;
            if (outGlintPulsePath != null) outGlintPulsePath.Opacity = 0.0;
            return;
        }
        SetCompositionOpacity(inGlintPath, 0.85f);
        SetCompositionOpacity(outGlintPath, 0.85f);
        SetCompositionOpacity(inGlintPulsePath, 0.0f);
        SetCompositionOpacity(outGlintPulsePath, 0.0f);
    }

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (size == OrbSize.Hero && !App.Testing)
            InitHeroGlintOpacities();

        if (size == OrbSize.Mini && XamlRoot != null)
        {
            if (subscribedRoot != null) subscribedRoot.Changed -= OnXamlRootChanged;
            subscribedRoot = XamlRoot;
            subscribedRoot.Changed += OnXamlRootChanged;
            double s = XamlRoot.RasterizationScale;
            if (Math.Abs(s - miniBuiltScale) > 0.001)
            {
                BuildGeometry(s);
                ApplyAll(force: true);
            }
        }
    }

    void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (subscribedRoot != null)
        {
            subscribedRoot.Changed -= OnXamlRootChanged;
            subscribedRoot = null;
        }
        CancelFusionIntro();
        StopFastSweep(restoreVisual: false);
        CancelWipe(restoreFinal: true);
        StopAllMotion();
    }

    void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (size != OrbSize.Mini) return;
        double s = sender.RasterizationScale;
        if (Math.Abs(s - miniBuiltScale) > 0.001)
        {
            BuildGeometry(s);
            ApplyAll(force: true);
        }
    }

    void BuildGeometry(double scale)
    {
        if (size == OrbSize.Mini)
        {
            scale = scale > 0.2 ? scale : 1.0;
            miniBuiltScale = scale;
            double nPx = OrbGeometry.RoundHalfUp(24.0 * scale);
            double aPx = OrbGeometry.RoundHalfUp(8.0 * scale);
            double rPx = OrbGeometry.RoundHalfUp(7.0 * scale);
            double kPx = rPx + Math.Max(1.75, rPx / 4.0);
            double directPx = Math.Max(2.0, OrbGeometry.RoundHalfUp(2.0 * 2.50 * scale) / 2.0);
            double waitPx = Math.Max(1.5, OrbGeometry.RoundHalfUp(2.0 * 1.75 * scale) / 2.0);

            ix = aPx / scale;
            iy = aPx / scale;
            ox = (nPx - aPx) / scale;
            oy = (nPx - aPx) / scale;
            orbR = rPx / scale;
            cutR = kPx / scale;
            directBandW = directPx / scale;
            waitBandW = waitPx / scale;
        }
        else if (size == OrbSize.Core)
        {
            ix = 23.20;
            iy = 19.68;
            ox = 40.80;
            oy = 36.32;
            orbR = 15.84;
            cutR = 19.20;
            directBandW = 3.20;
            waitBandW = 2.00;
        }
        else // Hero
        {
            ix = 68.30;
            iy = 55.32;
            ox = 105.70;
            oy = 90.68;
            orbR = 33.66;
            cutR = 40.80;
            directBandW = 5.40;
            waitBandW = 3.00;
        }

        var inPt = new Point(ix, iy);
        var outPt = new Point(ox, oy);

        inCrescentGeo = OrbGeometry.Crescent(ix, iy, orbR, ox, oy, cutR);
        inFullCircleGeo = OrbGeometry.FullCircle(ix, iy, orbR, filled: true);
        inWaitingGeo = OrbGeometry.Band(orbR, waitBandW, r => OrbGeometry.Crescent(ix, iy, r, ox, oy, cutR));
        outSolidGeo = OrbGeometry.FullCircle(ox, oy, orbR, filled: true);
        outDirectGeo = OrbGeometry.Band(orbR, directBandW, r => OrbGeometry.FullCircle(ox, oy, r, filled: true));
        outWaitingGeo = OrbGeometry.Band(orbR, waitBandW, r => OrbGeometry.FullCircle(ox, oy, r, filled: true));

        if (size == OrbSize.Hero)
        {
            wipeSolidGeo = OrbGeometry.FullCircle(ox, oy, orbR, filled: true);
            wipeGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.58, 1.25, 48.0);
            wipeBodyPath!.Data = wipeSolidGeo;
            wipeGlintPath!.Data = wipeGlintGeo;

            pendingGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.58, 1.25, 48.0);
            pendingGlintPath!.Data = pendingGlintGeo;
            double orbDiam = orbR * 2.0;
            foreach (var el in new[] { pendingBodyPath!, pendingShadePath!, pendingEdgeGlowPath! })
            {
                el.Width = orbDiam;
                el.Height = orbDiam;
                Canvas.SetLeft(el, ox - orbR);
                Canvas.SetTop(el, oy - orbR);
            }

            double rRx = 0.45 * orbR, rRy = 0.45 * orbR;
            double rCx = ix - 0.62 * orbR, rCy = iy + 0.48 * orbR;
            rearShadowEllipse!.Width = rRx * 2;
            rearShadowEllipse.Height = rRy * 2;
            Canvas.SetLeft(rearShadowEllipse, rCx - rRx);
            Canvas.SetTop(rearShadowEllipse, rCy - rRy);

            double fRx = 0.93 * orbR, fRy = 0.67 * orbR;
            double fCx = ox + 0.36 * orbR, fCy = oy + 0.67 * orbR;
            frontShadowEllipse!.Width = fRx * 2;
            frontShadowEllipse.Height = fRy * 2;
            Canvas.SetLeft(frontShadowEllipse, fCx - fRx);
            Canvas.SetTop(frontShadowEllipse, fCy - fRy);

            inContactGeo = OrbGeometry.Crescent(ix, iy, orbR - 0.35, ox, oy, cutR + 0.35);
            inContactPath!.Data = inContactGeo;

            inGlintGeo = OrbGeometry.Glint(inPt, orbR - 0.58, 1.25, 48.0);
            inGlintPulseGeo = OrbGeometry.Glint(inPt, orbR - 0.58, 1.25, 48.0);
            outSolidGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.58, 1.25, 48.0);
            outDirectGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.55, 0.95, 44.0);
            outSolidPulseGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.58, 1.25, 48.0);
            outDirectPulseGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.55, 0.95, 44.0);
            inGlintPath!.Data = inGlintGeo;
            inGlintPulsePath!.Data = inGlintPulseGeo;

            double phiDeg = Math.Atan2(oy - iy, ox - ix) * 180.0 / Math.PI;
            batteryTrackGeo = OrbGeometry.OpenArc(inPt, 40.0, phiDeg + 60.0, 240.0);
            batteryFullValueGeo = OrbGeometry.OpenArc(inPt, 40.0, phiDeg + 60.0, 240.0);
            batteryTrackPath!.Data = batteryTrackGeo;

            // Tucked neatly inside the lower-left curve pocket directly below the battery arc start cap (59, 94),
            // staying strictly inside the dual-orb silhouette (right edge = 66, 9.7 DIP clear of the Output Orb).
            if (batteryBadgeHost != null)
            {
                Canvas.SetLeft(batteryBadgeHost, 24.0);
                Canvas.SetTop(batteryBadgeHost, 101.0);
            }
            double badgeRad = (phiDeg + 180.0) * Math.PI / 180.0;
            double bx = ix + 48.0 * Math.Cos(badgeRad);
            double by = iy + 48.0 * Math.Sin(badgeRad);
            Canvas.SetLeft(batteryAlertText!, bx - 3.0);
            Canvas.SetTop(batteryAlertText!, by - 7.5);
        }
        else if (size == OrbSize.Core)
        {
            inGlintGeo = OrbGeometry.Glint(inPt, orbR - 0.45, 0.90, 43.0);
            outSolidGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.45, 0.90, 43.0);
            outDirectGlintGeo = OrbGeometry.Glint(outPt, orbR - 0.40, 0.72, 41.0);
            inGlintPath!.Data = inGlintGeo;
        }

        if (size != OrbSize.Mini)
        {
            bool isCore = size == OrbSize.Core;
            for (int i = 0; i < ProtocolTheme.AllModes.Length; i++)
            {
                var m = ProtocolTheme.AllModes[i];
                outGlyphFills[(int)m] = OrbGeometry.OutputGlyphFill(m, outPt, isCore);
                outGlyphStrokes[(int)m] = OrbGeometry.OutputGlyphStroke(m, outPt, isCore);
                if (size == OrbSize.Hero)
                {
                    outIncomingGlyphFills[(int)m] = OrbGeometry.OutputGlyphFill(m, outPt, isCore: false);
                    outIncomingGlyphStrokes[(int)m] = OrbGeometry.OutputGlyphStroke(m, outPt, isCore: false);
                }
            }
        }
    }

    internal void Update(Status s, bool paused, bool dark)
    {
        bool connected = s.Connected;
        bool isWaiting = !paused && !connected;
        bool isDirect = !paused && connected && s.Released;
        int bat = !paused && connected ? s.EffectiveBattery : -1;
        bool isCharging = !paused && connected && s.EffectiveCharging;
        Update(
            s.Model,
            s.Released ? OutputMode.Direct : s.Mode,
            paused,
            isWaiting,
            isDirect,
            bat,
            isCharging,
            !paused && s.Managed,
            dark);
    }

    internal void Update(
        string? model,
        OutputMode mode,
        bool paused,
        bool waiting,
        bool direct,
        int battery = -1,
        bool charging = false,
        bool managed = false,
        bool dark = true)
    {
        string nextModel = model ?? "";
        if (stateApplied &&
            this.model == nextModel &&
            this.mode == mode &&
            this.paused == paused &&
            this.waiting == waiting &&
            this.direct == direct &&
            this.battery == battery &&
            this.charging == charging &&
            this.managed == managed &&
            this.dark == dark)
        {
            return;
        }

        // If theme/pause/waiting changed mid-wipe or mid-fill, abort overlay immediately so colors never desync.
        bool structuralChange = this.dark != dark || this.paused != paused || this.waiting != waiting || this.model != nextModel;
        if (wipeActive && structuralChange)
            CancelWipe(restoreFinal: false);
        if ((pendingFillActive || sweepActive) && structuralChange)
            StopFastSweep(restoreVisual: false);

        stateApplied = true;
        this.model = nextModel;
        this.mode = mode;
        this.paused = paused;
        this.waiting = waiting;
        this.direct = direct;
        this.battery = battery;
        this.charging = charging;
        this.managed = managed;
        this.dark = dark;

        if (wipeActive || pendingFillActive)
        {
            // Keep telemetry updated without clobbering the active output wipe or progressive fill visuals.
            if (size == OrbSize.Hero) UpdateTelemetryOnly();
            return;
        }

        ApplyAll(force: false);
    }

    // Directional top-to-bottom (direction = +1) or bottom-to-top (direction = -1) vertical gradient wipe
    // across the Hero Output Orb when rolling between output protocols.
    internal void TransitionOutputMode(OutputMode nextMode, int direction)
    {
        int dir = direction >= 0 ? 1 : -1;
        OutputMode fromMode = this.mode;
        bool nextDirect = nextMode == OutputMode.Direct;

        if (!MotionAllowed || size != OrbSize.Hero || paused || waiting || fromMode == nextMode)
        {
            CancelWipe(restoreFinal: false);
            this.mode = nextMode;
            this.direct = nextDirect;
            stateApplied = true;
            ApplyAll(force: true);
            return;
        }

        // Coalesce rapid scrolls: finish current wipe, then glide directly to the latest destination.
        if (wipeActive)
        {
            queuedWipe = (nextMode, dir);
            return;
        }

        StartVerticalGradientWipe(fromMode, nextMode, dir);
    }

    void StartVerticalGradientWipe(OutputMode fromMode, OutputMode toMode, int dir)
    {
        if (wipeOverlayHost == null || wipeSourceHost == null || wipeBodyPath == null || wipeGlintPath == null)
        {
            this.mode = toMode;
            this.direct = toMode == OutputMode.Direct;
            ApplyAll(force: true);
            return;
        }

        wipeActive = true;
        queuedWipe = null;
        int myGen = ++wipeGeneration;

        bool fromDirect = fromMode == OutputMode.Direct;
        bool toDirect = toMode == OutputMode.Direct;
        var outPt = new Point(ox, oy);

        // Update logical destination immediately so external reads reflect the target.
        this.mode = toMode;
        this.direct = toDirect;
        lastPaletteKey = null;

        try
        {
            // Case A: Solid -> Ring (Direct): place final Direct hollow ring underneath, and ERASE the
            // outgoing solid disc top->bottom (or bottom->top) so the true translucent backdrop opens up!
            // Case B: Solid -> Solid or Ring -> Solid: keep old underneath, REVEAL incoming solid over it!
            bool eraseMode = !fromDirect && toDirect;
            OutputMode baseMode = eraseMode ? toMode : fromMode;
            OutputMode fgMode = eraseMode ? fromMode : toMode;

            // 1. Paint base layer directly on native XAML outBodyPath / outGlintPath
            if (baseMode == OutputMode.Direct)
            {
                Color inBase = ProtocolTheme.InputColor(model, false, false);
                Color inHi = ProtocolTheme.InputHiColor(model, false, false);
                outBodyPath.Data = outDirectGeo;
                outBodyPath.Fill = ProtocolTheme.CreateDirectBandBrush(outPt, orbR, inBase, inHi, dark);
                outGlintPath!.Visibility = Visibility.Visible;
                outGlintPath.Data = outDirectGlintGeo;
                outGlintPath.Fill = ProtocolTheme.CreateGlintBrush(inHi, CompensateRestingAlpha(dark ? (byte)90 : (byte)70));
            }
            else
            {
                Color bCol = ProtocolTheme.OutputColor(baseMode, model, false, false);
                Color bHi = ProtocolTheme.OutputHiColor(baseMode, model, false, false);
                outBodyPath.Data = outSolidGeo;
                outBodyPath.Fill = ProtocolTheme.CreateFaceBrush(outPt, orbR, bCol, false, dark);
                outGlintPath!.Visibility = Visibility.Visible;
                outGlintPath.Data = outSolidGlintGeo;
                outGlintPath.Fill = ProtocolTheme.CreateGlintBrush(bHi, CompensateRestingAlpha(dark ? (byte)112 : (byte)88));
            }

            // 2. Paint masked foreground solid disc into off-view sampled wipeSourceHost
            Color fgCol = ProtocolTheme.OutputColor(fgMode, model, false, false);
            Color fgHi = ProtocolTheme.OutputHiColor(fgMode, model, false, false);
            wipeBodyPath.Data = wipeSolidGeo;
            wipeBodyPath.Fill = ProtocolTheme.CreateFaceBrush(outPt, orbR, fgCol, false, dark);
            wipeGlintPath.Data = wipeGlintGeo;
            wipeGlintPath.Fill = ProtocolTheme.CreateGlintBrush(fgHi, dark ? (byte)112 : (byte)88);

            // 3. Build CompositionMaskBrush with animated vertical LinearGradientBrush
            var hostVisual = ElementCompositionPreview.GetElementVisual(wipeOverlayHost);
            var comp = hostVisual.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.75f), new Vector2(0.25f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(WipeDurationMs);

            var srcVisual = ElementCompositionPreview.GetElementVisual(wipeSourceHost);
            var srcSurface = comp.CreateVisualSurface();
            srcSurface.SourceVisual = srcVisual;
            srcSurface.SourceOffset = Vector2.Zero;
            srcSurface.SourceSize = new Vector2((float)canvasW, (float)canvasH);
            var srcBrush = comp.CreateSurfaceBrush(srcSurface);
            srcBrush.Stretch = CompositionStretch.None;

            var grad = comp.CreateLinearGradientBrush();
            grad.MappingMode = CompositionMappingMode.Absolute;
            grad.ExtendMode = CompositionGradientExtendMode.Clamp;
            // Reveal: trailing side opaque (255), leading side transparent (0).
            // Erase (Solid -> Direct): trailing side erased (0), remaining side opaque (255).
            byte trailAlpha = eraseMode ? (byte)0 : (byte)255;
            byte leadAlpha = eraseMode ? (byte)255 : (byte)0;
            grad.ColorStops.Add(comp.CreateColorGradientStop(0.0f, Color.FromArgb(trailAlpha, 255, 255, 255)));
            grad.ColorStops.Add(comp.CreateColorGradientStop(0.5f, Color.FromArgb(128, 255, 255, 255)));
            grad.ColorStops.Add(comp.CreateColorGradientStop(1.0f, Color.FromArgb(leadAlpha, 255, 255, 255)));

            float halfF = (float)(WipeFeatherDip * 0.5);
            float travel = (float)(orbR + halfF);
            float yStart = (float)oy - dir * travel;
            float yEnd = (float)oy + dir * travel;

            var startPt0 = new Vector2((float)ox, yStart - dir * halfF);
            var endPt0 = new Vector2((float)ox, yStart + dir * halfF);
            var startPt1 = new Vector2((float)ox, yEnd - dir * halfF);
            var endPt1 = new Vector2((float)ox, yEnd + dir * halfF);

            grad.StartPoint = startPt0;
            grad.EndPoint = endPt0;

            var maskVisual = comp.CreateSpriteVisual();
            maskVisual.Size = new Vector2((float)canvasW, (float)canvasH);
            maskVisual.Brush = grad;

            var maskSurface = comp.CreateVisualSurface();
            maskSurface.SourceVisual = maskVisual;
            maskSurface.SourceOffset = Vector2.Zero;
            maskSurface.SourceSize = new Vector2((float)canvasW, (float)canvasH);
            var maskBrush = comp.CreateSurfaceBrush(maskSurface);
            maskBrush.Stretch = CompositionStretch.None;

            var compositeMask = comp.CreateMaskBrush();
            compositeMask.Source = srcBrush;
            compositeMask.Mask = maskBrush;

            var overlaySprite = comp.CreateSpriteVisual();
            overlaySprite.Size = new Vector2((float)canvasW, (float)canvasH);
            overlaySprite.Brush = compositeMask;
            ElementCompositionPreview.SetElementChildVisual(wipeOverlayHost, overlaySprite);

            // 4. Animate vertical gradient sweep + subtle ±4.5 DIP glyph roll + front shadow/contact fade
            var batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);

            var animStart = comp.CreateVector2KeyFrameAnimation();
            animStart.InsertKeyFrame(0.0f, startPt0);
            animStart.InsertKeyFrame(1.0f, startPt1, ease);
            animStart.Duration = duration;

            var animEnd = comp.CreateVector2KeyFrameAnimation();
            animEnd.InsertKeyFrame(0.0f, endPt0);
            animEnd.InsertKeyFrame(1.0f, endPt1, ease);
            animEnd.Duration = duration;

            grad.StartAnimation("StartPoint", animStart);
            grad.StartAnimation("EndPoint", animEnd);

            AnimateGlyphRoll(comp, fromMode, toMode, dir, duration, ease);

            if (fromDirect != toDirect)
            {
                float targetShadow = toDirect ? 0f : 1f;
                if (!toDirect)
                {
                    frontShadowEllipse!.Visibility = Visibility.Visible;
                    frontShadowEllipse.Fill = ProtocolTheme.CreateLocalShadowBrush(ProtocolTheme.OutputColor(toMode, model, false, false), isFront: true, dark);
                    inContactPath!.Visibility = Visibility.Visible;
                    inContactPath.Fill = ProtocolTheme.CreateContactShadeBrush(outPt, cutR, dark);
                }
                AnimateElementOpacity(frontShadowEllipse!, toDirect ? 1f : 0f, targetShadow, duration, ease);
                AnimateElementOpacity(inContactPath!, toDirect ? 1f : 0f, targetShadow, duration, ease);
            }
            else if (!toDirect && frontShadowEllipse != null)
            {
                frontShadowEllipse.Fill = ProtocolTheme.CreateLocalShadowBrush(ProtocolTheme.OutputColor(toMode, model, false, false), isFront: true, dark);
            }

            batch.End();
            batch.Completed += (_, _) =>
            {
                if (wipeGeneration != myGen) return;
                CompleteWipe();
            };
        }
        catch
        {
            // Graceful deterministic fallback if visual surface creation fails
            CompleteWipe();
        }
    }

    void AnimateGlyphRoll(Compositor comp, OutputMode fromMode, OutputMode toMode, int dir, TimeSpan duration, CompositionEasingFunction ease)
    {
        if (outGlyphLayer == null || outIncomingGlyphLayer == null) return;

        var white = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        float shift = (float)(dir * GlyphRollDip);

        // Outgoing glyph rolls gently in travel direction and fades out by mid-wipe
        var outFill = fromMode != OutputMode.Direct ? outGlyphFills[(int)fromMode] : null;
        var outStroke = fromMode != OutputMode.Direct ? outGlyphStrokes[(int)fromMode] : null;
        outGlyphFillPath!.Visibility = outFill != null ? Visibility.Visible : Visibility.Collapsed;
        if (outFill != null) { outGlyphFillPath.Data = outFill; outGlyphFillPath.Fill = white; }
        outGlyphStrokePath!.Visibility = outStroke != null ? Visibility.Visible : Visibility.Collapsed;
        if (outStroke != null) { outGlyphStrokePath.Data = outStroke; outGlyphStrokePath.Stroke = white; }

        ElementCompositionPreview.SetIsTranslationEnabled(outGlyphLayer, true);
        var outV = ElementCompositionPreview.GetElementVisual(outGlyphLayer);
        var outOp = comp.CreateScalarKeyFrameAnimation();
        outOp.InsertKeyFrame(0.0f, 1.0f);
        outOp.InsertKeyFrame(0.48f, 0.0f, ease);
        outOp.InsertKeyFrame(1.0f, 0.0f);
        outOp.Duration = duration;
        var outTr = comp.CreateVector3KeyFrameAnimation();
        outTr.InsertKeyFrame(0.0f, Vector3.Zero);
        outTr.InsertKeyFrame(0.55f, new Vector3(0f, shift, 0f), ease);
        outTr.Duration = duration;
        outV.StartAnimation("Opacity", outOp);
        outV.StartAnimation("Translation", outTr);

        // Incoming glyph enters from -shift and settles cleanly to 0 in second half
        var inFill = toMode != OutputMode.Direct ? outIncomingGlyphFills[(int)toMode] : null;
        var inStroke = toMode != OutputMode.Direct ? outIncomingGlyphStrokes[(int)toMode] : null;
        if (inFill != null || inStroke != null)
        {
            outIncomingGlyphLayer.Visibility = Visibility.Visible;
            outIncomingGlyphFillPath!.Visibility = inFill != null ? Visibility.Visible : Visibility.Collapsed;
            if (inFill != null) { outIncomingGlyphFillPath.Data = inFill; outIncomingGlyphFillPath.Fill = white; }
            outIncomingGlyphStrokePath!.Visibility = inStroke != null ? Visibility.Visible : Visibility.Collapsed;
            if (inStroke != null) { outIncomingGlyphStrokePath.Data = inStroke; outIncomingGlyphStrokePath.Stroke = white; }

            ElementCompositionPreview.SetIsTranslationEnabled(outIncomingGlyphLayer, true);
            var inV = ElementCompositionPreview.GetElementVisual(outIncomingGlyphLayer);
            var inOp = comp.CreateScalarKeyFrameAnimation();
            inOp.InsertKeyFrame(0.0f, 0.0f);
            inOp.InsertKeyFrame(0.42f, 0.0f);
            inOp.InsertKeyFrame(1.0f, 1.0f, ease);
            inOp.Duration = duration;
            var inTr = comp.CreateVector3KeyFrameAnimation();
            inTr.InsertKeyFrame(0.0f, new Vector3(0f, -shift, 0f));
            inTr.InsertKeyFrame(0.42f, new Vector3(0f, -shift, 0f));
            inTr.InsertKeyFrame(1.0f, Vector3.Zero, ease);
            inTr.Duration = duration;
            inV.StartAnimation("Opacity", inOp);
            inV.StartAnimation("Translation", inTr);
        }
        else
        {
            outIncomingGlyphLayer.Visibility = Visibility.Collapsed;
        }
    }

    static void AnimateElementOpacity(UIElement el, float from, float to, TimeSpan duration, CompositionEasingFunction ease)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0.0f, from);
        a.InsertKeyFrame(1.0f, to, ease);
        a.Duration = duration;
        v.StartAnimation("Opacity", a);
    }

    void CompleteWipe()
    {
        DetachWipeVisuals();
        wipeActive = false;

        if (queuedWipe is { } next && next.Mode != this.mode && MotionAllowed && !paused && !waiting)
        {
            queuedWipe = null;
            StartVerticalGradientWipe(this.mode, next.Mode, next.Direction);
            return;
        }
        queuedWipe = null;
        ApplyAll(force: true);
    }

    void CancelWipe(bool restoreFinal)
    {
        wipeGeneration++;
        queuedWipe = null;
        if (!wipeActive) return;
        wipeActive = false;
        DetachWipeVisuals();
        if (restoreFinal) ApplyAll(force: true);
    }

    void DetachWipeVisuals()
    {
        if (wipeOverlayHost != null)
            ElementCompositionPreview.SetElementChildVisual(wipeOverlayHost, null);

        if (outGlyphLayer != null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(outGlyphLayer, true);
            var v = ElementCompositionPreview.GetElementVisual(outGlyphLayer);
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = 1.0f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        if (outIncomingGlyphLayer != null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(outIncomingGlyphLayer, true);
            var v = ElementCompositionPreview.GetElementVisual(outIncomingGlyphLayer);
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            outIncomingGlyphLayer.Visibility = Visibility.Collapsed;
        }
        if (frontShadowEllipse != null) SetCompositionOpacity(frontShadowEllipse, 1.0f);
        if (inContactPath != null) SetCompositionOpacity(inContactPath, 1.0f);
    }

    OrbState ResolveState() =>
        paused ? OrbState.Paused
        : waiting ? OrbState.Waiting
        : direct || mode == OutputMode.Direct ? OrbState.Direct
        : OrbState.Connected;

    // Signature DualFusion launch choreography:
    // 0..420ms:  Two diagonal hollow rings converge smoothly toward dead center and overlap.
    // 420..700ms: Merged center ring blooms into DualFusion signature MD3E blue.
    // 700..1120ms: Fused ring splits smoothly out along the diagonal into the real connected device & mode state.
    internal void PlayFusionIntro()
    {
        if (size != OrbSize.Hero || App.Testing || introLayer == null || introRingA == null || introRingB == null || introBrushA == null || introBrushB == null)
            return;
        if (!UiSettings.AnimationsEnabled || AccessSettings.HighContrast) return;

        CancelFusionIntro();
        introActive = true;
        introStartMs = Environment.TickCount64;
        inOrbGroup.Opacity = 0.0;
        outOrbGroup.Opacity = 0.0;
        introLayer.Visibility = Visibility.Visible;
        introLayer.Opacity = 1.0;

        if (introTimer == null)
        {
            introTimer = DispatcherQueue.CreateTimer();
            introTimer.Interval = TimeSpan.FromMilliseconds(16);
            introTimer.IsRepeating = true;
            introTimer.Tick += (_, _) => StepFusionIntro();
        }
        StepFusionIntro();
        introTimer.Start();
    }

    internal void CancelFusionIntro()
    {
        if (!introActive) return;
        introActive = false;
        introTimer?.Stop();
        if (introLayer != null) introLayer.Visibility = Visibility.Collapsed;
        inOrbGroup.Opacity = 1.0;
        outOrbGroup.Opacity = 1.0;
    }

    void StepFusionIntro()
    {
        if (!introActive || introLayer == null || introRingA == null || introRingB == null || introBrushA == null || introBrushB == null)
            return;
        const double totalMs = 1120.0;
        double elapsed = Environment.TickCount64 - introStartMs;
        if (elapsed >= totalMs)
        {
            CancelFusionIntro();
            return;
        }

        static double EaseInOut(double t) => t < 0.5 ? 2.0 * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 2.0) / 2.0;
        static double EaseOut(double t) => 1.0 - Math.Pow(1.0 - t, 3.0);

        double midX = (ix + ox) * 0.5;
        double midY = (iy + oy) * 0.5;
        double halfDx = (ox - ix) * 0.5;
        double halfDy = (oy - iy) * 0.5;

        Color neutralRing = dark ? Color.FromArgb(215, 0xA8, 0xAE, 0xBC) : Color.FromArgb(210, 0x6D, 0x73, 0x82);
        Color fusionBlue = dark ? ProtocolTheme.DS5 : ProtocolTheme.DS5Light;
        Color finalIn = ProtocolTheme.InputColor(model, paused, waiting, dark);
        Color finalOut = ProtocolTheme.OutputColor(mode, model, paused, waiting, dark);

        double sepFactor;
        double scaleBoost = 1.0;
        Color colA, colB;
        double ringAlpha = 1.0;
        double liveAlpha = 0.0;

        if (elapsed < 420.0)
        {
            double t = EaseInOut(elapsed / 420.0);
            sepFactor = 1.38 * (1.0 - t);
            colA = ProtocolTheme.Mix(neutralRing, fusionBlue, t * 0.25);
            colB = ProtocolTheme.Mix(neutralRing, fusionBlue, t * 0.25);
            ringAlpha = Math.Min(1.0, elapsed / 110.0);
        }
        else if (elapsed < 700.0)
        {
            double t = (elapsed - 420.0) / 280.0;
            sepFactor = 0.0;
            scaleBoost = 1.0 + 0.075 * Math.Sin(t * Math.PI);
            Color blue = ProtocolTheme.Mix(neutralRing, fusionBlue, 0.25 + 0.75 * EaseOut(Math.Min(1.0, t * 1.45)));
            colA = blue;
            colB = blue;
        }
        else
        {
            double t = EaseOut((elapsed - 700.0) / 420.0);
            sepFactor = t;
            colA = ProtocolTheme.Mix(fusionBlue, finalIn, t);
            colB = ProtocolTheme.Mix(fusionBlue, finalOut, t);
            liveAlpha = Math.Clamp((t - 0.18) / 0.82, 0.0, 1.0);
            ringAlpha = Math.Clamp(1.0 - (t - 0.25) / 0.75, 0.0, 1.0);
        }

        double r = orbR * scaleBoost;
        double diam = r * 2.0;
        double ax = midX - halfDx * sepFactor;
        double ay = midY - halfDy * sepFactor;
        double bx = midX + halfDx * sepFactor;
        double by = midY + halfDy * sepFactor;

        introRingA.Width = diam;
        introRingA.Height = diam;
        introRingA.StrokeThickness = directBandW;
        Canvas.SetLeft(introRingA, ax - r);
        Canvas.SetTop(introRingA, ay - r);
        introBrushA.Color = colA;

        introRingB.Width = diam;
        introRingB.Height = diam;
        introRingB.StrokeThickness = directBandW;
        Canvas.SetLeft(introRingB, bx - r);
        Canvas.SetTop(introRingB, by - r);
        introBrushB.Color = colB;

        introLayer.Opacity = ringAlpha;
        inOrbGroup.Opacity = liveAlpha;
        outOrbGroup.Opacity = liveAlpha;
    }

    void ApplyPauseSeparation(bool isPaused)
    {
        if (size != OrbSize.Hero) return;
        if (lastPauseSeparated == isPaused) return;
        lastPauseSeparated = isPaused;

        // Pull the two orbs gently apart along the diagonal axis when paused, and glide back together on resume.
        var targetIn = isPaused ? new Vector3(-8.5f, -7.8f, 0f) : Vector3.Zero;
        var targetOut = isPaused ? new Vector3(8.5f, 7.8f, 0f) : Vector3.Zero;

        ElementCompositionPreview.SetIsTranslationEnabled(inOrbGroup, true);
        ElementCompositionPreview.SetIsTranslationEnabled(outOrbGroup, true);
        var vIn = ElementCompositionPreview.GetElementVisual(inOrbGroup);
        var vOut = ElementCompositionPreview.GetElementVisual(outOrbGroup);

        if (!MotionAllowed)
        {
            vIn.StopAnimation("Translation");
            vOut.StopAnimation("Translation");
            vIn.Properties.InsertVector3("Translation", targetIn);
            vOut.Properties.InsertVector3("Translation", targetOut);
            return;
        }

        var comp = vIn.Compositor;
        var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.85f), new Vector2(0.25f, 1.0f));
        var dur = TimeSpan.FromMilliseconds(280);

        var animIn = comp.CreateVector3KeyFrameAnimation();
        animIn.InsertKeyFrame(1.0f, targetIn, ease);
        animIn.Duration = dur;

        var animOut = comp.CreateVector3KeyFrameAnimation();
        animOut.InsertKeyFrame(1.0f, targetOut, ease);
        animOut.Duration = dur;

        vIn.StartAnimation("Translation", animIn);
        vOut.StartAnimation("Translation", animOut);
    }

    // Fast, crisp 170ms Win11 Fluent 2 directional sweep + tactile micro-spring on mode scroll/select.
    internal void TriggerModeSweep(OutputMode fromMode, OutputMode targetMode, int direction)
    {
        if (size != OrbSize.Hero || fromMode == targetMode || paused || waiting)
        {
            StopFastSweep(restoreVisual: false);
            return;
        }
        if (introActive) CancelFusionIntro();
        if (wipeActive) CancelWipe(restoreFinal: false);

        OutputMode startMode = sweepActive ? sweepTargetMode : fromMode;
        if (startMode == targetMode) startMode = fromMode;

        sweepFromMode = startMode;
        sweepTargetMode = targetMode;
        sweepDirection = direction >= 0 ? 1 : -1;
        sweepStartMs = Environment.TickCount64;
        sweepActive = true;

        if (!MotionAllowed)
        {
            sweepActive = false;
            this.mode = targetMode;
            this.direct = targetMode == OutputMode.Direct;
            ClearPendingFillInternal(restoreVisual: true);
            return;
        }

        // Tactile Win11 Fluent micro-spring on the output orb (0.93 -> 1.015 -> 1.0 in 185ms)
        try
        {
            var vOut = ElementCompositionPreview.GetElementVisual(outOrbGroup);
            var comp = vOut.Compositor;
            vOut.CenterPoint = new Vector3((float)ox, (float)oy, 0f);
            var easeOut = comp.CreateCubicBezierEasingFunction(new Vector2(0.0f, 0.0f), new Vector2(0.0f, 1.0f));
            var scale = comp.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0.0f, new Vector3(0.93f, 0.93f, 1f));
            scale.InsertKeyFrame(0.62f, new Vector3(1.016f, 1.016f, 1f), easeOut);
            scale.InsertKeyFrame(1.0f, Vector3.One, easeOut);
            scale.Duration = TimeSpan.FromMilliseconds(185);
            vOut.StartAnimation("Scale", scale);
        }
        catch { }

        SetPendingFill(sweepFromMode, sweepTargetMode, sweepDirection, 0.06);

        if (sweepTimer == null && DispatcherQueue != null)
        {
            sweepTimer = DispatcherQueue.CreateTimer();
            sweepTimer.Interval = TimeSpan.FromMilliseconds(16);
            sweepTimer.IsRepeating = true;
            sweepTimer.Tick += (_, _) => OnFastSweepTick();
        }
        if (sweepTimer != null && !sweepTimer.IsRunning)
            sweepTimer.Start();
    }

    void OnFastSweepTick()
    {
        if (!sweepActive)
        {
            sweepTimer?.Stop();
            return;
        }
        double raw = Math.Clamp((Environment.TickCount64 - sweepStartMs) / FastSweepDurationMs, 0.0, 1.0);
        if (raw >= 1.0)
        {
            sweepActive = false;
            sweepTimer?.Stop();
            this.mode = sweepTargetMode;
            this.direct = sweepTargetMode == OutputMode.Direct;
            ClearPendingFillInternal(restoreVisual: true);
            return;
        }
        // Win11 Fluent 2 FastInvoke ease-out cubic (immediate launch, silky settle)
        double eased = 1.0 - Math.Pow(1.0 - raw, 3.0);
        SetPendingFill(sweepFromMode, sweepTargetMode, sweepDirection, eased);
    }

    void StopFastSweep(bool restoreVisual)
    {
        sweepActive = false;
        sweepTimer?.Stop();
        ClearPendingFillInternal(restoreVisual);
    }

    // Zero-allocation, zero-final-frame-flash MD3E directional color-melt (+1 = top->bottom, -1 = bottom->top).
    internal void SetPendingFill(OutputMode fromMode, OutputMode targetMode, int direction, double progress)
    {
        if (size != OrbSize.Hero || pendingFillLayer == null || pendingBodyPath == null ||
            reusableMeltBrush == null || meltStops == null || reusableDirectBrush == null || directStops == null)
            return;
        if (introActive) CancelFusionIntro();
        if (paused || waiting || fromMode == targetMode)
        {
            ClearPendingFill();
            return;
        }

        if (wipeActive) CancelWipe(restoreFinal: false);

        int dir = direction >= 0 ? 1 : -1;
        double p = Math.Clamp(progress, 0.0, 1.0);

        bool stepChanged = !pendingFillActive || pendingTargetMode != targetMode;
        OutputMode visualFrom = !pendingFillActive
            ? fromMode
            : (pendingTargetMode != targetMode ? pendingTargetMode : pendingFromMode);

        pendingFillActive = true;
        pendingFromMode = visualFrom;
        pendingTargetMode = targetMode;
        pendingDirection = dir;
        pendingProgress = p;
        this.mode = targetMode;
        this.direct = targetMode == OutputMode.Direct;

        bool isEdge = ProtocolTheme.IsEdge(model);
        bool hc = AccessSettings.HighContrast;
        var paintKey = (visualFrom, targetMode, dark, isEdge);
        bool fromDirect = visualFrom == OutputMode.Direct;
        bool toDirect = targetMode == OutputMode.Direct;

        if (lastPendingPaintKey != paintKey)
        {
            lastPendingPaintKey = paintKey;
            bool needDirectBase = fromDirect || toDirect;

            if (needDirectBase)
            {
                Color inBase = ProtocolTheme.InputColor(model, false, false, dark);
                outBodyPath.Data = outDirectGeo;
                outBodyPath.Fill = hc
                    ? (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"]
                    : new SolidColorBrush(inBase);
            }
            else
            {
                Color bCol = ProtocolTheme.OutputColor(visualFrom, model, false, false, dark);
                outBodyPath.Data = outSolidGeo;
                outBodyPath.Fill = hc
                    ? (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"]
                    : new SolidColorBrush(bCol);
            }

            if (stepChanged && MotionAllowed)
                TriggerPendingStepMotion(dir);
        }

        if (hc)
        {
            pendingFillLayer.Visibility = Visibility.Collapsed;
            ApplyGlyphs(toDirect ? OrbState.Direct : OrbState.Connected,
                (Brush)Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"]);
            return;
        }

        // Smooth symmetric S-curve: at p=1.0 every stop reaches the exact flat MD3E target color => ZERO flash on commit!
        double smooth = p * p * (3.0 - 2.0 * p);
        double e = p * 0.55 + smooth * 0.45;
        const double halfBand = 0.28;
        double front = -0.24 + e * 1.48;
        static double S(double offset) => Math.Clamp(offset, 0.0, 1.0);

        var gStart = dir > 0 ? new Point(0.41, 0.0) : new Point(0.59, 1.0);
        var gEnd = dir > 0 ? new Point(0.59, 1.0) : new Point(0.41, 0.0);

        Color fromCol = ProtocolTheme.OutputColor(visualFrom, model, false, false, dark);
        Color toCol = ProtocolTheme.OutputColor(targetMode, model, false, false, dark);

        Color fromInk = ProtocolTheme.OutputGlyphInk(visualFrom, model, false, false, dark);
        Color toInk = ProtocolTheme.OutputGlyphInk(targetMode, model, false, false, dark);
        reusableGlyphBrush.Color = ProtocolTheme.Mix(fromInk, toInk, e);
        ApplyGlyphs(toDirect ? OrbState.Direct : OrbState.Connected, reusableGlyphBrush);

        if (!fromDirect && !toDirect)
        {
            Color bridge = ProtocolTheme.Mix(ProtocolTheme.Mix(toCol, fromCol, 0.50), Color.FromArgb(255, 255, 255, 255), dark ? 0.14 : 0.10);
            Color toEdge = ProtocolTheme.Mix(toCol, bridge, 0.35);
            Color fromEdge = ProtocolTheme.Mix(fromCol, bridge, 0.35);

            reusableMeltBrush.StartPoint = gStart;
            reusableMeltBrush.EndPoint = gEnd;
            meltStops[0].Offset = S(front - halfBand); meltStops[0].Color = toCol;
            meltStops[1].Offset = S(front - 0.10);     meltStops[1].Color = toEdge;
            meltStops[2].Offset = S(front);            meltStops[2].Color = bridge;
            meltStops[3].Offset = S(front + 0.10);     meltStops[3].Color = fromEdge;
            meltStops[4].Offset = S(front + halfBand); meltStops[4].Color = fromCol;
            if (!ReferenceEquals(pendingBodyPath.Fill, reusableMeltBrush))
                pendingBodyPath.Fill = reusableMeltBrush;
        }
        else if (fromDirect && !toDirect)
        {
            reusableDirectBrush.StartPoint = gStart;
            reusableDirectBrush.EndPoint = gEnd;
            directStops[0].Offset = S(front - halfBand); directStops[0].Color = toCol;
            directStops[1].Offset = S(front - 0.08);     directStops[1].Color = ProtocolTheme.WithAlpha(toCol, 224);
            directStops[2].Offset = S(front + 0.08);     directStops[2].Color = ProtocolTheme.WithAlpha(toCol, 96);
            directStops[3].Offset = S(front + halfBand); directStops[3].Color = ProtocolTheme.WithAlpha(toCol, 0);
            if (!ReferenceEquals(pendingBodyPath.Fill, reusableDirectBrush))
                pendingBodyPath.Fill = reusableDirectBrush;
        }
        else
        {
            reusableDirectBrush.StartPoint = gStart;
            reusableDirectBrush.EndPoint = gEnd;
            directStops[0].Offset = S(front - halfBand); directStops[0].Color = ProtocolTheme.WithAlpha(fromCol, 0);
            directStops[1].Offset = S(front - 0.08);     directStops[1].Color = ProtocolTheme.WithAlpha(fromCol, 96);
            directStops[2].Offset = S(front + 0.08);     directStops[2].Color = ProtocolTheme.WithAlpha(fromCol, 224);
            directStops[3].Offset = S(front + halfBand); directStops[3].Color = fromCol;
            if (!ReferenceEquals(pendingBodyPath.Fill, reusableDirectBrush))
                pendingBodyPath.Fill = reusableDirectBrush;
        }

        if (pendingEdgeGlowPath != null && reusableWaveBrush != null && waveStops != null)
        {
            if (e > 0.03 && e < 0.97)
            {
                double env = Math.Sin(e * Math.PI);
                Color waveTint = Color.FromArgb(255, 255, 255, 255);
                byte peakAlpha = (byte)Math.Round((dark ? 48 : 42) * env);
                reusableWaveBrush.StartPoint = gStart;
                reusableWaveBrush.EndPoint = gEnd;
                waveStops[0].Offset = S(front - 0.20); waveStops[0].Color = ProtocolTheme.WithAlpha(waveTint, 0);
                waveStops[1].Offset = S(front);        waveStops[1].Color = ProtocolTheme.WithAlpha(waveTint, peakAlpha);
                waveStops[2].Offset = S(front + 0.20); waveStops[2].Color = ProtocolTheme.WithAlpha(waveTint, 0);
                if (!ReferenceEquals(pendingEdgeGlowPath.Fill, reusableWaveBrush))
                    pendingEdgeGlowPath.Fill = reusableWaveBrush;
                pendingEdgeGlowPath.Visibility = Visibility.Visible;
            }
            else
            {
                pendingEdgeGlowPath.Visibility = Visibility.Collapsed;
            }
        }

        pendingFillLayer.Visibility = Visibility.Visible;
    }

    void TriggerPendingStepMotion(int dir)
    {
        if (outGlyphLayer != null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(outGlyphLayer, true);
            var v = ElementCompositionPreview.GetElementVisual(outGlyphLayer);
            var comp = v.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.18f, 0.82f), new Vector2(0.25f, 1.0f));
            var dur = TimeSpan.FromMilliseconds(165);

            var tr = comp.CreateVector3KeyFrameAnimation();
            tr.InsertKeyFrame(0.0f, new Vector3(0f, -dir * 5.0f, 0f));
            tr.InsertKeyFrame(1.0f, Vector3.Zero, ease);
            tr.Duration = dur;

            var op = comp.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(0.0f, 0.35f);
            op.InsertKeyFrame(1.0f, 1.0f, ease);
            op.Duration = dur;

            v.StartAnimation("Translation", tr);
            v.StartAnimation("Opacity", op);
        }
        if (outGlintPulsePath is { Visibility: Visibility.Visible })
            PlayGlintPulse(outGlintPulsePath, delayMs: 0, durationMs: 170);
    }

    internal void ClearPendingFill() => StopFastSweep(restoreVisual: true);

    void ClearPendingFillInternal(bool restoreVisual)
    {
        bool was = pendingFillActive;
        pendingFillActive = false;
        pendingProgress = 0.0;
        lastPendingPaintKey = null;
        if (pendingFillLayer != null) pendingFillLayer.Visibility = Visibility.Collapsed;
        if (pendingEdgeGlowPath != null) pendingEdgeGlowPath.Visibility = Visibility.Collapsed;
        if (was && outGlyphLayer != null)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(outGlyphLayer, true);
            var v = ElementCompositionPreview.GetElementVisual(outGlyphLayer);
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = 1.0f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        if (was && restoreVisual)
        {
            lastPaletteKey = null;
            ApplyAll(force: true);
        }
    }

    internal void ResetPointerState()
    {
        bool wasOut = hoveredZone == HitZone.Output;
        if (hoveredZone == HitZone.Input) AnimateHoverGlint(inGlintPath, false);
        else if (hoveredZone == HitZone.Output) AnimateHoverGlint(outGlintPath, false);
        AnimateOrbScale(inOrbGroup, ix, iy, 1.0f, 120);
        AnimateOrbScale(outOrbGroup, ox, oy, 1.0f, 120);
        hoveredZone = HitZone.None;
        pressedZone = HitZone.None;
        wheelRemainder = 0;
        hitOverlay?.SetHandCursor(false);
        if (wasOut) OutputHoverChanged?.Invoke(false);
    }

    void UpdateTelemetryOnly()
    {
        OrbState state = ResolveState();
        bool isEdge = ProtocolTheme.IsEdge(model);
        bool hc = AccessSettings.HighContrast;

        bool showBat = state is OrbState.Connected or OrbState.Direct && battery >= 0;
        var batKey = (battery, charging, showBat, isEdge, dark, hc);
        if (lastBatteryKey != batKey)
        {
            lastBatteryKey = batKey;
            ApplyBatteryTelemetry(showBat, hc);
        }
    }

    void ApplyAll(bool force)
    {
        OrbState state = ResolveState();
        bool isEdge = ProtocolTheme.IsEdge(model);
        bool hc = AccessSettings.HighContrast;
        double scaleKey = size == OrbSize.Mini ? miniBuiltScale : 1.0;

        var palKey = (isEdge, mode, state, dark, hc, scaleKey);
        if (force || lastPaletteKey != palKey)
        {
            lastPaletteKey = palKey;
            ApplyPaletteAndShapes(state, hc);
            UpdateAccessibilityLabel(state);
        }

        if (size == OrbSize.Hero)
        {
            bool showBat = state is OrbState.Connected or OrbState.Direct && battery >= 0;
            var batKey = (battery, charging, showBat, isEdge, dark, hc);
            if (force || lastBatteryKey != batKey)
            {
                lastBatteryKey = batKey;
                ApplyBatteryTelemetry(showBat, hc);
            }
        }
    }

    void ApplyPaletteAndShapes(OrbState state, bool hc)
    {
        var inPt = new Point(ix, iy);
        var outPt = new Point(ox, oy);

        bool isPaused = state == OrbState.Paused;
        bool isWaiting = state == OrbState.Waiting;
        bool isDirect = state == OrbState.Direct;
        bool isConnected = state == OrbState.Connected;

        Color inBase = ProtocolTheme.InputColor(model, isPaused, isWaiting, dark);
        Color outBase = ProtocolTheme.OutputColor(mode, model, isPaused, isWaiting, dark);

        ApplyPauseSeparation(isPaused);

        if (hc)
        {
            Brush fg = (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];
            Brush bg = (Brush)Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"];

            inBodyPath.Data = isWaiting ? inWaitingGeo : isPaused ? inFullCircleGeo : inCrescentGeo;
            inBodyPath.Fill = fg;
            outBodyPath.Data = isWaiting ? outWaitingGeo : isDirect ? outDirectGeo : outSolidGeo;
            outBodyPath.Fill = fg;

            ApplyGlyphs(state, bg);
            return;
        }

        if (isWaiting)
        {
            inBodyPath.Data = inWaitingGeo;
            inBodyPath.Fill = ProtocolTheme.CreateWaitingBandBrush(inPt, orbR, dark);
        }
        else
        {
            // When paused and separated along the diagonal, use a full circle for the Input Orb so no floating crescent notch appears!
            inBodyPath.Data = isPaused && size == OrbSize.Hero ? inFullCircleGeo : inCrescentGeo;
            inBodyPath.Fill = new SolidColorBrush(inBase);
        }

        if (isWaiting)
        {
            outBodyPath.Data = outWaitingGeo;
            outBodyPath.Fill = ProtocolTheme.CreateWaitingBandBrush(outPt, orbR, dark);
        }
        else if (isDirect)
        {
            outBodyPath.Data = outDirectGeo;
            outBodyPath.Fill = new SolidColorBrush(inBase);
        }
        else
        {
            outBodyPath.Data = outSolidGeo;
            outBodyPath.Fill = new SolidColorBrush(outBase);
        }

        // Pure matte MD3E surface: no glossy crescents or heavy drop shadows.
        if (rearShadowEllipse != null) rearShadowEllipse.Visibility = Visibility.Collapsed;
        if (frontShadowEllipse != null) frontShadowEllipse.Visibility = Visibility.Collapsed;
        if (inContactPath != null) inContactPath.Visibility = Visibility.Collapsed;
        if (inGlintPath != null) inGlintPath.Visibility = Visibility.Collapsed;
        if (outGlintPath != null) outGlintPath.Visibility = Visibility.Collapsed;
        if (inGlintPulsePath != null) inGlintPulsePath.Visibility = Visibility.Collapsed;
        if (outGlintPulsePath != null) outGlintPulsePath.Visibility = Visibility.Collapsed;

        Color glyphInk = ProtocolTheme.OutputGlyphInk(mode, model, isPaused, isWaiting, dark);
        reusableGlyphBrush.Color = glyphInk;
        ApplyGlyphs(state, reusableGlyphBrush);
    }

    void ApplyGlyphs(OrbState state, Brush glyphBrush)
    {
        if (size == OrbSize.Mini) return;

        bool showOutputGlyph = (state == OrbState.Connected || state == OrbState.Paused) && mode != OutputMode.Direct;
        var fillGeo = showOutputGlyph ? outGlyphFills[(int)mode] : null;
        var strokeGeo = showOutputGlyph ? outGlyphStrokes[(int)mode] : null;

        outGlyphFillPath!.Visibility = fillGeo != null ? Visibility.Visible : Visibility.Collapsed;
        if (fillGeo != null)
        {
            outGlyphFillPath.Data = fillGeo;
            outGlyphFillPath.Fill = glyphBrush;
        }

        outGlyphStrokePath!.Visibility = strokeGeo != null ? Visibility.Visible : Visibility.Collapsed;
        if (strokeGeo != null)
        {
            outGlyphStrokePath.Data = strokeGeo;
            outGlyphStrokePath.Stroke = glyphBrush;
        }
    }

    void ApplyBatteryTelemetry(bool showBattery, bool hc)
    {
        if (batteryTrackPath == null || batteryValuePath == null) return;
        if (!showBattery)
        {
            batteryTrackPath.Visibility = Visibility.Collapsed;
            batteryValuePath.Visibility = Visibility.Collapsed;
            if (batteryBadgeHost != null) batteryBadgeHost.Visibility = Visibility.Collapsed;
            if (batteryChargeIcon != null) batteryChargeIcon.Visibility = Visibility.Collapsed;
            if (batteryAlertText != null) batteryAlertText.Visibility = Visibility.Collapsed;
            return;
        }

        batteryTrackPath.Visibility = Visibility.Visible;
        bool criticalLow = battery <= 10 && !charging;
        bool low = battery <= 20 && !charging;
        Color criticalColor = dark ? Color.FromArgb(255, 0xF0, 0x62, 0x68) : Color.FromArgb(255, 0xC4, 0x2B, 0x1C);

        if (hc)
        {
            var fg = (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];
            batteryTrackPath.Stroke = fg;
            batteryTrackPath.StrokeDashArray = new DoubleCollection { 2.0, 2.0 };
            batteryValuePath.Stroke = fg;
            if (batteryChargeIcon != null) batteryChargeIcon.Foreground = fg;
            if (batteryPercentText != null) batteryPercentText.Foreground = fg;
            if (batteryAlertText != null) batteryAlertText.Foreground = fg;
        }
        else
        {
            batteryTrackPath.StrokeDashArray = null;
            batteryTrackPath.Stroke = new SolidColorBrush(dark
                ? Color.FromArgb(56, 255, 255, 255)
                : Color.FromArgb(46, 0x17, 0x23, 0x37));

            Color valColor;
            if (criticalLow)
                valColor = criticalColor;
            else if (low)
                valColor = dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText;
            else if (dark)
                valColor = ProtocolTheme.WithAlpha(ProtocolTheme.InputHiColor(model, false, false), 228);
            else
                valColor = ProtocolTheme.WithAlpha(ProtocolTheme.InputTextColor(model, false, false, dark: false), 232);

            var valBrush = new SolidColorBrush(valColor);
            batteryValuePath.Stroke = valBrush;
            if (batteryChargeIcon != null) batteryChargeIcon.Foreground = valBrush;
            if (batteryPercentText != null) batteryPercentText.Foreground = valBrush;
            if (batteryAlertText != null) batteryAlertText.Foreground = new SolidColorBrush(criticalColor);
        }

        int pct = Math.Clamp(battery, 0, 100);
        if (batteryBadgeHost != null && batteryPercentText != null)
        {
            batteryPercentText.Text = pct + "%";
            batteryBadgeHost.Visibility = Visibility.Visible;
        }
        if (batteryChargeIcon != null)
            batteryChargeIcon.Visibility = charging ? Visibility.Visible : Visibility.Collapsed;
        if (batteryAlertText != null)
            batteryAlertText.Visibility = criticalLow ? Visibility.Visible : Visibility.Collapsed;

        if (pct <= 0)
        {
            batteryValuePath.Visibility = Visibility.Collapsed;
            return;
        }

        batteryValuePath.Visibility = Visibility.Visible;
        if (pct >= 100)
        {
            batteryValuePath.Data = batteryFullValueGeo;
        }
        else
        {
            double phiDeg = Math.Atan2(oy - iy, ox - ix) * 180.0 / Math.PI;
            batteryValuePath.Data = OrbGeometry.OpenArc(new Point(ix, iy), 40.0, phiDeg + 60.0, 240.0 * pct / 100.0);
        }
    }

    void UpdateAccessibilityLabel(OrbState state)
    {
        string inName = string.IsNullOrEmpty(model) ? L.T("未连接手柄", "No controller") : model;
        string outName = state switch
        {
            OrbState.Paused => L.T("已暂停", "Paused"),
            OrbState.Waiting => L.T("等待连接", "Waiting"),
            OrbState.Direct => L.T("原生直连", "Direct"),
            _ => ProtocolTheme.OutputFullName(mode)
        };
        string extra = state is OrbState.Connected or OrbState.Direct && battery >= 0
            ? L.F(" · 约 {0}%{1}", " · ~{0}%{1}", battery, charging ? L.T(" 正在充电", " charging") : "")
            : "";
        if (state == OrbState.Connected && managed) extra += L.T(" · 实体手柄已隐藏", " · Physical hidden");
        AutomationProperties.SetName(this, $"{inName} → {outName}{extra}");
    }

    // ---- Motion: Restrained Glint Pulses & Hover Brightening ----

    bool MotionAllowed => size == OrbSize.Hero && !App.Testing && IsLoaded && UiSettings.AnimationsEnabled && !AccessSettings.HighContrast;

    internal void FireSignalPulse(bool forwardOutput = true)
    {
        if (!MotionAllowed || wipeActive || pendingFillActive) return;
        long now = Environment.TickCount64;
        if (now - lastPulseTick < 120) return;
        lastPulseTick = now;

        if (inGlintPulsePath is { Visibility: Visibility.Visible })
            PlayGlintPulse(inGlintPulsePath, delayMs: 0, durationMs: 180);
        if (forwardOutput && outGlintPulsePath is { Visibility: Visibility.Visible })
            PlayGlintPulse(outGlintPulsePath, delayMs: 55, durationMs: 180);
    }

    internal void TriggerRumbleShake(int durationMs = 180)
    {
        if (!MotionAllowed || wipeActive || pendingFillActive) return;
        if (outGlintPulsePath is { Visibility: Visibility.Visible })
            PlayGlintPulse(outGlintPulsePath, delayMs: 0, durationMs: Math.Clamp(durationMs, 100, 260));
    }

    static void PlayGlintPulse(UIElement overlay, int delayMs, int durationMs)
    {
        var v = ElementCompositionPreview.GetElementVisual(overlay);
        v.StopAnimation("Opacity");
        v.Opacity = 0f;

        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0.0f, 0.0f);
        a.InsertKeyFrame(Math.Clamp(40f / durationMs, 0.1f, 0.5f), 0.45f);
        a.InsertKeyFrame(1.0f, 0.0f);
        if (delayMs > 0)
        {
            a.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        a.Duration = TimeSpan.FromMilliseconds(durationMs);
        v.StartAnimation("Opacity", a);
    }

    void AnimateHoverGlint(UIElement? glint, bool active)
    {
        if (glint == null || !MotionAllowed || wipeActive) return;
        var v = ElementCompositionPreview.GetElementVisual(glint);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1.0f, active ? 1.0f : 0.85f);
        a.Duration = TimeSpan.FromMilliseconds(100);
        v.StartAnimation("Opacity", a);
    }

    void AnimateOrbScale(Canvas group, double cx, double cy, float targetScale, int durationMs = 150)
    {
        if (size != OrbSize.Hero || App.Testing) return;
        var v = ElementCompositionPreview.GetElementVisual(group);
        v.CenterPoint = new Vector3((float)cx, (float)cy, 0f);
        if (!MotionAllowed)
        {
            v.StopAnimation("Scale");
            v.Scale = new Vector3(targetScale, targetScale, 1f);
            return;
        }
        var c = v.Compositor;
        var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        var a = c.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1.0f, new Vector3(targetScale, targetScale, 1f), ease);
        a.Duration = TimeSpan.FromMilliseconds(durationMs);
        v.StartAnimation("Scale", a);
    }

    void StopAllMotion()
    {
        if (size != OrbSize.Hero || App.Testing) return;
        SetCompositionOpacity(inGlintPath, 0.85f);
        SetCompositionOpacity(outGlintPath, 0.85f);
        SetCompositionOpacity(inGlintPulsePath, 0.0f);
        SetCompositionOpacity(outGlintPulsePath, 0.0f);
        var iv = ElementCompositionPreview.GetElementVisual(inOrbGroup);
        iv.StopAnimation("Scale");
        iv.Scale = Vector3.One;
        var ov = ElementCompositionPreview.GetElementVisual(outOrbGroup);
        ov.StopAnimation("Scale");
        ov.Scale = Vector3.One;
    }

    static void SetCompositionOpacity(UIElement? el, float opacity)
    {
        if (el == null) return;
        var v = ElementCompositionPreview.GetElementVisual(el);
        v.StopAnimation("Opacity");
        v.Opacity = opacity;
    }

    static byte CompensateRestingAlpha(byte tableAlpha) =>
        (byte)Math.Min(255, (int)Math.Round(tableAlpha / 0.85));

    // ---- Analytic Circular Hit Testing & Detent Wheel Accumulator (Hero Only) ----

    HitZone HitTest(Point pos)
    {
        double odx = pos.X - ox, ody = pos.Y - oy;
        if (odx * odx + ody * ody <= orbR * orbR)
            return HitZone.Output;

        double idx = pos.X - ix, idy = pos.Y - iy;
        // Include the 40 DIP outer battery ring + numeric badge so hovering the battery ring reliably reveals tooltip!
        double inHitR = battery >= 0 ? 45.0 : orbR;
        if (idx * idx + idy * idy <= inHitR * inHitR && odx * odx + ody * ody >= cutR * cutR)
            return HitZone.Input;
        if (battery >= 0 && pos.X is >= 22 and <= 68 && pos.Y is >= 96 and <= 120)
            return HitZone.Input;

        return HitZone.None;
    }

    string BuildInputTooltip()
    {
        string head = string.IsNullOrEmpty(model)
            ? L.T("等待手柄接入", "Waiting for controller")
            : $"{model}{(battery >= 0 ? L.F(" · 电量 {0}%{1}", " · Battery {0}%{1}", battery, charging ? L.T("（充电中）", " (Charging)") : "") : "")}";
        return string.IsNullOrEmpty(InputTooltip) ? head : $"{head}\n{InputTooltip}";
    }

    void OnStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (hitOverlay == null) return;
        var zone = HitTest(e.GetCurrentPoint(hitOverlay).Position);
        if (zone == hoveredZone) return;

        var prev = hoveredZone;
        hoveredZone = zone;
        if (zone != HitZone.Output) wheelRemainder = 0;
        hitOverlay.SetHandCursor(zone != HitZone.None);

        ToolTipService.SetToolTip(hitOverlay, !ShowTooltips ? null : zone switch
        {
            HitZone.Output => OutputTooltip,
            HitZone.Input => BuildInputTooltip(),
            _ => null
        });

        if (prev == HitZone.Input)
        {
            AnimateHoverGlint(inGlintPath, false);
            AnimateOrbScale(inOrbGroup, ix, iy, 1.0f, 150);
        }
        else if (prev == HitZone.Output)
        {
            AnimateHoverGlint(outGlintPath, false);
            AnimateOrbScale(outOrbGroup, ox, oy, 1.0f, 150);
            OutputHoverChanged?.Invoke(false);
        }

        if (zone == HitZone.Input)
        {
            AnimateHoverGlint(inGlintPath, true);
            AnimateOrbScale(inOrbGroup, ix, iy, pressedZone == HitZone.Input ? 0.92f : 0.955f, 140);
        }
        else if (zone == HitZone.Output)
        {
            AnimateHoverGlint(outGlintPath, true);
            AnimateOrbScale(outOrbGroup, ox, oy, pressedZone == HitZone.Output ? 0.92f : 0.955f, 140);
            OutputHoverChanged?.Invoke(true);
        }
    }

    void OnStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (hitOverlay == null) return;
        bool wasOut = hoveredZone == HitZone.Output;
        if (hoveredZone == HitZone.Input)
        {
            AnimateHoverGlint(inGlintPath, false);
            AnimateOrbScale(inOrbGroup, ix, iy, 1.0f, 150);
        }
        else if (hoveredZone == HitZone.Output)
        {
            AnimateHoverGlint(outGlintPath, false);
            AnimateOrbScale(outOrbGroup, ox, oy, 1.0f, 150);
        }
        hoveredZone = HitZone.None;
        wheelRemainder = 0;
        hitOverlay.SetHandCursor(false);
        if (wasOut) OutputHoverChanged?.Invoke(false);
    }

    void OnStagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (hitOverlay == null) return;
        var pt = e.GetCurrentPoint(hitOverlay);
        if (!pt.Properties.IsLeftButtonPressed) return;

        var zone = HitTest(pt.Position);
        if (zone != HitZone.None)
        {
            if (introActive) CancelFusionIntro();
            pressedZone = zone;
            if (zone == HitZone.Input) AnimateOrbScale(inOrbGroup, ix, iy, 0.92f, 90);
            else if (zone == HitZone.Output) AnimateOrbScale(outOrbGroup, ox, oy, 0.92f, 90);
            hitOverlay.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    void OnStagePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (hitOverlay == null || pressedZone == HitZone.None) return;
        var started = pressedZone;
        pressedZone = HitZone.None;
        hitOverlay.ReleasePointerCapture(e.Pointer);

        var zone = HitTest(e.GetCurrentPoint(hitOverlay).Position);
        if (started == HitZone.Input) AnimateOrbScale(inOrbGroup, ix, iy, zone == HitZone.Input ? 0.955f : 1.0f, 130);
        else if (started == HitZone.Output) AnimateOrbScale(outOrbGroup, ox, oy, zone == HitZone.Output ? 0.955f : 1.0f, 130);
        if (zone != started) return;

        e.Handled = true;
        if (zone == HitZone.Output) OutputClicked?.Invoke();
        else if (zone == HitZone.Input) InputClicked?.Invoke();
    }

    void OnWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (size != OrbSize.Hero || hitOverlay == null) return;
        var pt = e.GetCurrentPoint(hitOverlay);
        // Only consume vertical wheel over the Output Orb (including Direct hole); let outer ScrollViewer scroll elsewhere!
        if (pt.Properties.IsHorizontalMouseWheel || HitTest(pt.Position) != HitZone.Output) return;

        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;

        e.Handled = true;
        long now = Environment.TickCount64;
        if (now - lastWheelTick > WheelIdleResetMs || (wheelRemainder != 0 && Math.Sign(wheelRemainder) != Math.Sign(delta)))
            wheelRemainder = 0;
        lastWheelTick = now;

        wheelRemainder += delta;
        int detents = wheelRemainder / WheelDetentUnits;
        if (detents == 0) return;

        wheelRemainder -= detents * WheelDetentUnits;
        // Negative wheel delta (scroll down) = +1 (next mode, top->bottom wipe);
        // Positive wheel delta (scroll up) = -1 (previous mode, bottom->top wipe).
        ModeScrolled?.Invoke(-detents);
    }
}
