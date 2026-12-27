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

    // Exact analytic intersection of Circle(x1, y1, r1) ∩ Circle(x2, y2, r2) for anti-aliased Iris Bloom reveals.
    internal static PathGeometry CircleIntersection(double x1, double y1, double r1, double x2, double y2, double r2)
    {
        const double eps = 1e-4;
        if (r1 <= eps || r2 <= eps) return new PathGeometry();

        double dx = x2 - x1;
        double dy = y2 - y1;
        double d = Math.Sqrt(dx * dx + dy * dy);

        if (d >= r1 + r2 - eps)
            return new PathGeometry();

        if (d + r2 <= r1 + eps)
            return FullCircle(x2, y2, r2, filled: true);

        if (d + r1 <= r2 + eps)
            return FullCircle(x1, y1, r1, filled: true);

        double a = (r1 * r1 - r2 * r2 + d * d) / (2.0 * d);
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
            IsLargeArc = a < 0,
            SweepDirection = SweepDirection.Counterclockwise
        });
        fig.Segments.Add(new ArcSegment
        {
            Point = p,
            Size = new Size(r2, r2),
            IsLargeArc = b < 0,
            SweepDirection = SweepDirection.Counterclockwise
        });
        geo.Figures.Add(fig);
        return geo;
    }

    // Rounded annular sector with mathematically exact uniform parallel inter-sector gap (used by RadialOverlay Scheme A).
    internal static PathGeometry AnnularSector(
        double cx,
        double cy,
        double rIn,
        double rOut,
        double aStartDeg,
        double aEndDeg,
        double cornerR = 10.0,
        double parallelHalfGap = 3.0)
    {
        static Point Polar(double ox, double oy, double r, double deg)
        {
            double rad = deg * Math.PI / 180.0;
            return new Point(ox + r * Math.Cos(rad), oy + r * Math.Sin(rad));
        }

        double gapOut = parallelHalfGap > 0 ? Math.Asin(Math.Clamp(parallelHalfGap / rOut, 0.0, 0.99)) * (180.0 / Math.PI) : 0.0;
        double gapIn = parallelHalfGap > 0 ? Math.Asin(Math.Clamp(parallelHalfGap / rIn, 0.0, 0.99)) * (180.0 / Math.PI) : 0.0;

        double aOut0 = aStartDeg + gapOut;
        double aOut1 = aEndDeg - gapOut;
        double aIn0 = aStartDeg + gapIn;
        double aIn1 = aEndDeg - gapIn;

        double padOut = (cornerR / rOut) * (180.0 / Math.PI);
        double padIn = (cornerR / rIn) * (180.0 / Math.PI);

        var cOut0 = Polar(cx, cy, rOut, aOut0);
        var cOut1 = Polar(cx, cy, rOut, aOut1);
        var cIn1 = Polar(cx, cy, rIn, aIn1);
        var cIn0 = Polar(cx, cy, rIn, aIn0);

        var ox0 = Polar(cx, cy, rOut, aOut0 + padOut);
        var ox1 = Polar(cx, cy, rOut, aOut1 - padOut);
        var ix1a = Polar(cx, cy, rIn, aIn1 - padIn);
        var ix0a = Polar(cx, cy, rIn, aIn0 + padIn);

        double d1x = cIn1.X - cOut1.X, d1y = cIn1.Y - cOut1.Y;
        double l1 = Math.Max(1e-6, Math.Sqrt(d1x * d1x + d1y * d1y));
        var rx1 = new Point(cOut1.X + (d1x / l1) * cornerR, cOut1.Y + (d1y / l1) * cornerR);
        var ix1 = new Point(cIn1.X - (d1x / l1) * cornerR, cIn1.Y - (d1y / l1) * cornerR);

        double d0x = cOut0.X - cIn0.X, d0y = cOut0.Y - cIn0.Y;
        double l0 = Math.Max(1e-6, Math.Sqrt(d0x * d0x + d0y * d0y));
        var ix0 = new Point(cIn0.X + (d0x / l0) * cornerR, cIn0.Y + (d0y / l0) * cornerR);
        var rx0 = new Point(cOut0.X - (d0x / l0) * cornerR, cOut0.Y - (d0y / l0) * cornerR);

        bool largeOut = (aOut1 - aOut0) > 180.0;
        bool largeIn = (aIn1 - aIn0) > 180.0;

        var fig = new PathFigure
        {
            StartPoint = ox0,
            IsClosed = true,
            IsFilled = true
        };
        fig.Segments.Add(new ArcSegment
        {
            Point = ox1,
            Size = new Size(rOut, rOut),
            IsLargeArc = largeOut,
            SweepDirection = SweepDirection.Clockwise
        });
        fig.Segments.Add(new QuadraticBezierSegment { Point1 = cOut1, Point2 = rx1 });
        fig.Segments.Add(new LineSegment { Point = ix1 });
        fig.Segments.Add(new QuadraticBezierSegment { Point1 = cIn1, Point2 = ix1a });
        fig.Segments.Add(new ArcSegment
        {
            Point = ix0a,
            Size = new Size(rIn, rIn),
            IsLargeArc = largeIn,
            SweepDirection = SweepDirection.Counterclockwise
        });
        fig.Segments.Add(new QuadraticBezierSegment { Point1 = cIn0, Point2 = ix0 });
        fig.Segments.Add(new LineSegment { Point = rx0 });
        fig.Segments.Add(new QuadraticBezierSegment { Point1 = cOut0, Point2 = ox0 });

        var geo = new PathGeometry();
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

    internal static PathGeometry ScrollChevrons(Point c, double offsetY)
    {
        var g = new PathGeometry();
        var up = new PathFigure { StartPoint = new Point(c.X - 4.0, c.Y - offsetY), IsClosed = false, IsFilled = false };
        up.Segments.Add(new LineSegment { Point = new Point(c.X, c.Y - offsetY - 3.6) });
        up.Segments.Add(new LineSegment { Point = new Point(c.X + 4.0, c.Y - offsetY) });
        var dn = new PathFigure { StartPoint = new Point(c.X - 4.0, c.Y + offsetY), IsClosed = false, IsFilled = false };
        dn.Segments.Add(new LineSegment { Point = new Point(c.X, c.Y + offsetY + 3.6) });
        dn.Segments.Add(new LineSegment { Point = new Point(c.X + 4.0, c.Y + offsetY) });
        g.Figures.Add(up);
        g.Figures.Add(dn);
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

// Unified Tactile Jewel protocol swatch used in the curved arc rail (12), header (11), and profile rows (11/14).
internal sealed partial class ProtocolSwatch : Canvas
{
    readonly double diameter;
    readonly double directBandWidth;

    readonly XamlPath bodyPath;
    readonly Ellipse? directDot;
    readonly PathGeometry solidGeo;
    readonly PathGeometry directGeo;

    (OutputMode Mode, bool IsEdge, bool Dark)? lastKey;

    internal ProtocolSwatch(double diameter, double directBandWidth, bool withGlint = false)
    {
        this.diameter = diameter;
        this.directBandWidth = directBandWidth;
        _ = withGlint;

        Width = diameter;
        Height = diameter;
        UseLayoutRounding = false;
        IsHitTestVisible = false;

        double r = diameter * 0.5;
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

        if (diameter >= 11.0)
        {
            double dotD = Math.Max(2.4, diameter * 0.24);
            directDot = new Ellipse
            {
                Width = dotD,
                Height = dotD,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            SetLeft(directDot, r - dotD * 0.5);
            SetTop(directDot, r - dotD * 0.5);
            Children.Add(directDot);
        }
    }

    internal void Update(OutputMode mode, string? model, bool dark)
    {
        bool isEdge = ProtocolTheme.IsEdge(model);
        var key = (mode, isEdge, dark);
        if (lastKey == key) return;
        lastKey = key;

        var brush = ProtocolTheme.CreateOutputCeramicBrush(mode, model, false, false, dark);
        if (mode == OutputMode.Direct)
        {
            bodyPath.Data = directGeo;
            bodyPath.Fill = brush;
            if (directDot != null)
            {
                directDot.Fill = new SolidColorBrush(ProtocolTheme.OutputColor(OutputMode.Direct, model, false, false, dark));
                directDot.Visibility = Visibility.Visible;
            }
        }
        else
        {
            bodyPath.Data = solidGeo;
            bodyPath.Fill = brush;
            if (directDot != null) directDot.Visibility = Visibility.Collapsed;
        }
    }
}

// Scheme 1: Tactile Jewel Ceramic Dual-Orb + Iris Bloom & Dual-Glyph Vertical Roll + Smooth Pause Crescent Healing + Rumble Ripple
internal sealed partial class DualCircleOrb : Grid
{
    sealed partial class StageHitOverlay : Grid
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

    const double IrisSweepDurationMs = 245.0;
    const double PauseSepDurationMs = 270.0;
    const double PauseSepDx = 9.5;
    const double PauseSepDy = 8.6;
    const double GlyphRollTravelDip = 13.0;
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

    // Cached immutable geometries
    PathGeometry inCrescentGeo = null!;
    PathGeometry inFullCircleGeo = null!;
    PathGeometry inWaitingGeo = null!;
    PathGeometry outSolidGeo = null!;
    PathGeometry outDirectGeo = null!;
    PathGeometry outWaitingGeo = null!;
    PathGeometry? inRimGeo, outRimGeo, outScrollHintGeo;
    PathGeometry? batteryTrackGeo, batteryFullValueGeo;
    readonly PathGeometry?[] outGlyphFills = new PathGeometry?[6];
    readonly PathGeometry?[] outGlyphStrokes = new PathGeometry?[6];
    readonly PathGeometry?[] outIncomingGlyphFills = new PathGeometry?[6];
    readonly PathGeometry?[] outIncomingGlyphStrokes = new PathGeometry?[6];

    // Persistent paint stack
    readonly Canvas stage;
    readonly Canvas inOrbGroup;
    readonly Canvas outOrbGroup;
    readonly XamlPath? batteryTrackPath, batteryValuePath;
    readonly Grid? batteryBadgeHost;
    readonly StackPanel? batteryBadgePanel;
    readonly FontIcon? batteryChargeIcon;
    readonly TextBlock? batteryPercentText;
    readonly TextBlock? batteryAlertText;
    readonly XamlPath inBodyPath;
    readonly XamlPath? inFullCirclePath;
    readonly XamlPath? inRimPath;
    readonly Ellipse? inHoverRing;

    // Output orb + Direct center dot + GPU Iris Bloom host + Rumble Ripple + Hover/Scroll affordances
    readonly Ellipse? rumbleRippleEllipse;
    readonly Ellipse? outHoverRing;
    readonly XamlPath? outScrollHintPath;
    readonly Ellipse? outDirectCoreFill;
    readonly Ellipse? outDirectCenterDot;
    readonly XamlPath outBodyPath;
    readonly XamlPath? irisFillPath;
    readonly Grid? gpuIrisHost;
    readonly XamlPath? outRimPath;

    // Dual-glyph rolling container (outgoing + incoming synchronously rolled in vertical travel direction)
    readonly Canvas? glyphClipHost;
    readonly Canvas? outGlyphLayer;
    readonly XamlPath? outGlyphFillPath, outGlyphStrokePath;
    readonly Canvas? outIncomingGlyphLayer;
    readonly XamlPath? outIncomingGlyphFillPath, outIncomingGlyphStrokePath;
    readonly SolidColorBrush outGlyphBrush = new(Color.FromArgb(255, 255, 255, 255));
    readonly SolidColorBrush inGlyphBrush = new(Color.FromArgb(255, 255, 255, 255));

    // Pure-GPU DualFusion Launch Intro host (120/144Hz DWM compositor thread, zero layout passes)
    readonly Grid? introHost;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? introWatchdog;
    int introGeneration;
    bool introActive;
    bool pendingFusionIntro;

    // Pure-GPU Pause Separation state
    bool pauseTarget;
    double pauseProgress;
    bool pauseInitialized;

    // Pure-GPU Iris Bloom + Aperture + Dual-Glyph Roll state (zero CPU timer ticks!)
    int gpuSweepGen;
    bool gpuSweepActive;
    OutputMode gpuSweepTarget = OutputMode.Direct;

    // Deterministic mid-transition state (used by --smoke midpoint capture)
    bool pendingFillActive;
    OutputMode pendingFromMode = OutputMode.Direct;
    OutputMode pendingTargetMode = OutputMode.Direct;
    int pendingDirection = 1;
    double pendingProgress;
    (OutputMode From, OutputMode To, bool Dark, bool IsEdge)? lastPendingPaintKey;

    readonly StageHitOverlay? hitOverlay;

    // Logical state
    string model = "";
    OutputMode mode = OutputMode.Direct;
    bool paused;
    bool waiting = true;
    bool direct;
    int battery = -1;
    bool charging;
    ChargeEtaEstimate chargeEta = ChargeEtaEstimate.None;
    bool managed;
    bool dark = true;
    bool stateApplied;

    (bool IsEdge, OutputMode Mode, OrbState State, bool Dark, bool HighContrast, double Scale)? lastPaletteKey;
    (int Battery, bool Charging, ChargeEtaState EtaState, int EtaMin, bool EtaCal, bool ShowBattery, bool IsEdge, bool Dark, bool HighContrast, bool IsEnglish)? lastBatteryKey;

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
    internal bool ShowInputTooltip { get; set; }
    internal string? InputTooltip { get; set; }
    internal string? OutputTooltip { get; set; }
    internal bool IsOutputHovered => hoveredZone == HitZone.Output;
    internal string InputTooltipTextForTesting => BuildInputTooltip();
    internal string BatteryEtaTextForTesting => CollectExtraStageTextForTesting(stage);

    string CollectExtraStageTextForTesting(Panel root)
    {
        var sb = new System.Text.StringBuilder();
        CollectExtraStageTextRecursive(root, sb);
        return sb.ToString();
    }

    void CollectExtraStageTextRecursive(Panel panel, System.Text.StringBuilder sb)
    {
        foreach (var child in panel.Children)
        {
            if (child is TextBlock tb)
            {
                if (ReferenceEquals(tb, batteryPercentText) || ReferenceEquals(tb, batteryAlertText)) continue;
                if (tb.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(tb.Text))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(tb.Text);
                }
            }
            else if (child is Panel nested && nested.Visibility == Visibility.Visible)
            {
                CollectExtraStageTextRecursive(nested, sb);
            }
        }
    }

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

        // ---- Input Orb Stack ----
        if (size == OrbSize.Hero)
        {
            batteryTrackPath = MakeStrokedLayer(3.2);
            batteryValuePath = MakeStrokedLayer(3.2);
            batteryChargeIcon = new FontIcon
            {
                Glyph = "\uE945",
                FontFamily = GlassBackdrop.IconFont,
                FontSize = 9.0,
                Opacity = 0.94,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            batteryPercentText = new TextBlock
            {
                Text = "",
                FontSize = 10.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Opacity = 0.90,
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
                Width = 44,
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

        inBodyPath = MakeFilledLayer();
        inOrbGroup.Children.Add(inBodyPath);

        if (size == OrbSize.Hero)
        {
            // GPU-faded full-circle overlay for butter-smooth crescent healing on pause separation
            inFullCirclePath = MakeFilledLayer();
            inOrbGroup.Children.Add(inFullCirclePath);

            inRimPath = MakeStrokedLayer(1.1);
            inOrbGroup.Children.Add(inRimPath);

            inHoverRing = new Ellipse
            {
                Fill = null,
                StrokeThickness = 1.4,
                Opacity = 0.0,
                OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(130) },
                IsHitTestVisible = false
            };
            inOrbGroup.Children.Add(inHoverRing);
        }

        // ---- Output Orb Stack ----
        if (size == OrbSize.Hero)
        {
            rumbleRippleEllipse = new Ellipse
            {
                Fill = null,
                StrokeThickness = 2.0,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            outOrbGroup.Children.Add(rumbleRippleEllipse);

            outHoverRing = new Ellipse
            {
                Fill = null,
                StrokeThickness = 1.5,
                Opacity = 0.0,
                OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(130) },
                IsHitTestVisible = false
            };
            outOrbGroup.Children.Add(outHoverRing);

            outScrollHintPath = MakeGlyphStrokeLayer(1.55);
            outScrollHintPath.Opacity = 0.0;
            outScrollHintPath.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(130) };
            outOrbGroup.Children.Add(outScrollHintPath);
        }

        if (size != OrbSize.Mini)
        {
            // Direct mode: clean translucent tinted core + single crisp center dot (no faint inner ring)
            outDirectCoreFill = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            outOrbGroup.Children.Add(outDirectCoreFill);

            outDirectCenterDot = new Ellipse { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            outOrbGroup.Children.Add(outDirectCenterDot);
        }

        outBodyPath = MakeFilledLayer();
        outOrbGroup.Children.Add(outBodyPath);

        if (size == OrbSize.Hero)
        {
            irisFillPath = MakeFilledLayer();
            irisFillPath.Visibility = Visibility.Collapsed;
            outOrbGroup.Children.Add(irisFillPath);

            gpuIrisHost = new Grid
            {
                Width = canvasW,
                Height = canvasH,
                IsHitTestVisible = false
            };
            outOrbGroup.Children.Add(gpuIrisHost);

            outRimPath = MakeStrokedLayer(1.1);
            outOrbGroup.Children.Add(outRimPath);
        }

        if (size != OrbSize.Mini)
        {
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

                glyphClipHost = new Canvas
                {
                    Width = canvasW,
                    Height = canvasH,
                    UseLayoutRounding = false,
                    IsHitTestVisible = false,
                    Children = { outGlyphLayer, outIncomingGlyphLayer }
                };
                outOrbGroup.Children.Add(glyphClipHost);

                // Pure-GPU DualFusion Launch Intro Host
                introHost = new Grid
                {
                    Width = canvasW,
                    Height = canvasH,
                    IsHitTestVisible = false
                };
                stage.Children.Add(introHost);
            }
            else
            {
                outOrbGroup.Children.Add(outGlyphLayer);
            }
        }

        // Analytic pointer hit overlay (Hero only)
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

    void OnLoaded(object sender, RoutedEventArgs e)
    {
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
        if (pendingFusionIntro && size == OrbSize.Hero)
        {
            pendingFusionIntro = false;
            PlayFusionIntro();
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
            cutR = 40.40;
            directBandW = 5.60;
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

        if (size != OrbSize.Mini)
        {
            if (outDirectCoreFill != null)
            {
                double coreR = Math.Max(2.0, orbR - directBandW * 0.5);
                outDirectCoreFill.Width = coreR * 2.0;
                outDirectCoreFill.Height = coreR * 2.0;
                Canvas.SetLeft(outDirectCoreFill, ox - coreR);
                Canvas.SetTop(outDirectCoreFill, oy - coreR);
            }
            if (outDirectCenterDot != null)
            {
                double dotR = size == OrbSize.Hero ? 4.4 : 2.3;
                outDirectCenterDot.Width = dotR * 2.0;
                outDirectCenterDot.Height = dotR * 2.0;
                Canvas.SetLeft(outDirectCenterDot, ox - dotR);
                Canvas.SetTop(outDirectCenterDot, oy - dotR);
            }
        }

        if (size == OrbSize.Hero)
        {
            // Subtle ceramic top-left 1px catch-light arcs
            inRimGeo = OrbGeometry.OpenArc(inPt, orbR - 0.85, -162.0, 96.0);
            outRimGeo = OrbGeometry.OpenArc(outPt, orbR - 0.85, -162.0, 96.0);
            if (inRimPath != null) inRimPath.Data = inRimGeo;
            if (outRimPath != null) outRimPath.Data = outRimGeo;

            if (inHoverRing != null)
            {
                double hr = orbR + 2.6;
                inHoverRing.Width = hr * 2.0;
                inHoverRing.Height = hr * 2.0;
                Canvas.SetLeft(inHoverRing, ix - hr);
                Canvas.SetTop(inHoverRing, iy - hr);
            }
            if (outHoverRing != null)
            {
                double hr = orbR + 4.2;
                outHoverRing.Width = hr * 2.0;
                outHoverRing.Height = hr * 2.0;
                Canvas.SetLeft(outHoverRing, ox - hr);
                Canvas.SetTop(outHoverRing, oy - hr);
            }
            if (rumbleRippleEllipse != null)
            {
                double rr = orbR + 1.5;
                rumbleRippleEllipse.Width = rr * 2.0;
                rumbleRippleEllipse.Height = rr * 2.0;
                Canvas.SetLeft(rumbleRippleEllipse, ox - rr);
                Canvas.SetTop(rumbleRippleEllipse, oy - rr);
            }
            if (outScrollHintPath != null)
            {
                outScrollHintGeo = OrbGeometry.ScrollChevrons(outPt, orbR + 9.2);
                outScrollHintPath.Data = outScrollHintGeo;
            }
            if (glyphClipHost != null)
            {
                glyphClipHost.Clip = new RectangleGeometry
                {
                    Rect = new Rect(ox - orbR + 1.5, oy - orbR + 1.5, (orbR - 1.5) * 2.0, (orbR - 1.5) * 2.0)
                };
            }

            double phiDeg = Math.Atan2(oy - iy, ox - ix) * 180.0 / Math.PI;
            batteryTrackGeo = OrbGeometry.OpenArc(inPt, 40.2, phiDeg + 58.0, 244.0);
            batteryFullValueGeo = OrbGeometry.OpenArc(inPt, 40.2, phiDeg + 58.0, 244.0);
            batteryTrackPath!.Data = batteryTrackGeo;

            if (batteryBadgeHost != null)
            {
                Canvas.SetLeft(batteryBadgeHost, 22.0);
                Canvas.SetTop(batteryBadgeHost, 101.0);
            }
            double badgeRad = (phiDeg + 180.0) * Math.PI / 180.0;
            double bx = ix + 48.0 * Math.Cos(badgeRad);
            double by = iy + 48.0 * Math.Sin(badgeRad);
            Canvas.SetLeft(batteryAlertText!, bx - 3.0);
            Canvas.SetTop(batteryAlertText!, by - 7.5);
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

    LinearGradientBrush CreateOrbCeramicBrush(double cy, double r, Color top, Color bottom)
    {
        var b = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0.0, cy - r),
            EndPoint = new Point(0.0, cy + r)
        };
        b.GradientStops.Add(new GradientStop { Color = top, Offset = 0.0 });
        b.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1.0 });
        return b;
    }

    internal void Update(Status s, bool paused, bool dark)
    {
        bool connected = s.Connected;
        bool isWaiting = !paused && !connected;
        bool isDirect = !paused && connected && s.Released;
        int bat = !paused && connected ? s.EffectiveBattery : -1;
        bool isCharging = !paused && connected && s.EffectiveCharging;
        var eta = !paused && connected ? s.EffectiveChargeEta : ChargeEtaEstimate.None;
        Update(
            s.Model,
            s.Released ? OutputMode.Direct : s.Mode,
            paused,
            isWaiting,
            isDirect,
            bat,
            isCharging,
            !paused && s.Managed,
            dark,
            eta);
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
        bool dark = true,
        ChargeEtaEstimate? chargeEta = null)
    {
        string nextModel = model ?? "";
        var nextEta = chargeEta ?? ChargeEtaEstimate.None;
        if (stateApplied &&
            this.model == nextModel &&
            this.mode == mode &&
            this.paused == paused &&
            this.waiting == waiting &&
            this.direct == direct &&
            this.battery == battery &&
            this.charging == charging &&
            this.chargeEta == nextEta &&
            this.managed == managed &&
            this.dark == dark)
        {
            return;
        }

        bool structuralChange = this.dark != dark || this.paused != paused || this.waiting != waiting || this.model != nextModel;

        stateApplied = true;
        this.model = nextModel;
        this.mode = mode;
        this.paused = paused;
        this.waiting = waiting;
        this.direct = direct;
        this.battery = battery;
        this.charging = charging;
        this.chargeEta = nextEta;
        this.managed = managed;
        this.dark = dark;

        if ((pendingFillActive || gpuSweepActive) && structuralChange)
            StopFastSweep(restoreVisual: false);

        if (pendingFillActive || gpuSweepActive)
        {
            if (size == OrbSize.Hero) UpdateTelemetryOnly();
            return;
        }

        ApplyAll(force: false);
    }

    internal void TransitionOutputMode(OutputMode nextMode, int direction)
    {
        OutputMode fromMode = this.mode;
        if (fromMode == nextMode || !MotionAllowed || size != OrbSize.Hero || paused || waiting)
        {
            StopFastSweep(restoreVisual: false);
            this.mode = nextMode;
            this.direct = nextMode == OutputMode.Direct;
            stateApplied = true;
            ApplyAll(force: true);
            return;
        }
        TriggerModeSweep(fromMode, nextMode, direction);
    }

    OrbState ResolveState() =>
        paused ? OrbState.Paused
        : waiting ? OrbState.Waiting
        : direct || mode == OutputMode.Direct ? OrbState.Direct
        : OrbState.Connected;

    static CompositionLinearGradientBrush CreateCompositionCeramicBrush(
        Compositor comp,
        double cy,
        double r,
        Color top,
        Color bottom,
        out CompositionColorGradientStop topStop,
        out CompositionColorGradientStop botStop)
    {
        var b = comp.CreateLinearGradientBrush();
        b.MappingMode = CompositionMappingMode.Absolute;
        b.StartPoint = new Vector2(0f, (float)(cy - r));
        b.EndPoint = new Vector2(0f, (float)(cy + r));
        topStop = comp.CreateColorGradientStop(0.0f, top);
        botStop = comp.CreateColorGradientStop(1.0f, bottom);
        b.ColorStops.Add(topStop);
        b.ColorStops.Add(botStop);
        return b;
    }

    // ---- Pure-GPU Signature DualFusion Launch Intro (144Hz DWM Compositor, Zero XAML Layout Passes) ----
    internal void PlayFusionIntro() => PlayFusionIntroCore(forceForSmoke: false);

    internal bool RunFusionIntroLifecycleForSmoke()
    {
        if (size != OrbSize.Hero || introHost == null) return false;
        PlayFusionIntroCore(forceForSmoke: true);
        bool armed = introActive && introWatchdog != null && introWatchdog.IsRunning;
        CancelFusionIntro();
        bool cleaned = !introActive && !pendingFusionIntro && (introWatchdog == null || !introWatchdog.IsRunning);
        return armed && cleaned;
    }

    void PlayFusionIntroCore(bool forceForSmoke)
    {
        if (size != OrbSize.Hero || (!forceForSmoke && App.Testing) || introHost == null)
            return;
        if (!forceForSmoke)
        {
            bool animEnabled = false;
            bool highContrast = false;
            try
            {
                animEnabled = UiSettings.AnimationsEnabled;
                highContrast = AccessSettings.HighContrast;
            }
            catch (Exception ex)
            {
                App.NotifyUiException(ex, "OrbIntroSettings");
                return;
            }
            if (!animEnabled || highContrast) return;
        }

        // Defer until the visual tree is loaded so ElementCompositionPreview / ScopedBatch never races
        // cold-start XAML Island bring-up (e.g. HeadlessHost -> WinUI handoff over a fullscreen game).
        if (!IsLoaded || !introHost.IsLoaded)
        {
            pendingFusionIntro = true;
            return;
        }

        CancelFusionIntro();
        introActive = true;
        int myGen = ++introGeneration;

        try
        {
            if (!CompositionMotion.TryGetVisual(introHost, out var vHost))
            {
                CancelFusionIntro();
                return;
            }
            var comp = vHost.Compositor;

            float midX = (float)((ix + ox) * 0.5);
            float midY = (float)((iy + oy) * 0.5);
            float hdx = (float)((ox - ix) * 0.5);
            float hdy = (float)((oy - iy) * 0.5);
            float ringR = (float)(orbR - directBandW * 0.5);

            Color neutralRing = dark ? Color.FromArgb(215, 0x9B, 0xA3, 0xB4) : Color.FromArgb(210, 0x6A, 0x71, 0x80);
            Color fusionBlue = dark ? ProtocolTheme.DS5 : ProtocolTheme.DS5Light;
            Color finalIn = ProtocolTheme.InputColor(model, paused, waiting, dark);
            Color finalOut = ProtocolTheme.OutputColor(mode, model, paused, waiting, dark);

            var easeInOut = comp.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0.05f), new Vector2(0.55f, 0.95f));
            var easeOut = comp.CreateCubicBezierEasingFunction(new Vector2(0.18f, 0.88f), new Vector2(0.28f, 1.0f));
            var easeBack = comp.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.28f), new Vector2(0.36f, 1.0f));
            var totalDur = TimeSpan.FromMilliseconds(1040);

            var rootVisual = comp.CreateShapeVisual();
            rootVisual.Size = new Vector2((float)canvasW, (float)canvasH);

            // Center pulse ring
            var pulseGeo = comp.CreateEllipseGeometry();
            pulseGeo.Center = new Vector2(midX, midY);
            pulseGeo.Radius = new Vector2((float)orbR, (float)orbR);
            var pulseBrush = comp.CreateColorBrush(Color.FromArgb(0, fusionBlue.R, fusionBlue.G, fusionBlue.B));
            var pulseShape = comp.CreateSpriteShape(pulseGeo);
            pulseShape.StrokeBrush = pulseBrush;
            pulseShape.StrokeThickness = 1.6f;

            // Ring A (Input) & Ring B (Output)
            var geoA = comp.CreateEllipseGeometry();
            geoA.Radius = new Vector2(ringR, ringR);
            var brushA = comp.CreateColorBrush(neutralRing);
            var shapeA = comp.CreateSpriteShape(geoA);
            shapeA.StrokeBrush = brushA;
            shapeA.StrokeThickness = (float)directBandW;

            var geoB = comp.CreateEllipseGeometry();
            geoB.Radius = new Vector2(ringR, ringR);
            var brushB = comp.CreateColorBrush(neutralRing);
            var shapeB = comp.CreateSpriteShape(geoB);
            shapeB.StrokeBrush = brushB;
            shapeB.StrokeThickness = (float)directBandW;

            rootVisual.Shapes.Add(pulseShape);
            rootVisual.Shapes.Add(shapeA);
            rootVisual.Shapes.Add(shapeB);
            if (!CompositionMotion.TrySetElementChildVisual(introHost, rootVisual)
                || !CompositionMotion.TryGetVisual(inOrbGroup, out var vIn)
                || !CompositionMotion.TryGetVisual(outOrbGroup, out var vOut))
            {
                CancelFusionIntro();
                return;
            }
            vIn.StopAnimation("Opacity");
            vOut.StopAnimation("Opacity");
            vIn.Opacity = 0f;
            vOut.Opacity = 0f;

            CompositionMotion.RunAnimationBatch(comp, () =>
            {
                // Positions: 0..0.36 converge -> 0.36..0.63 hold center -> 0.63..1.0 spring split
                var offA = comp.CreateVector2KeyFrameAnimation();
                offA.InsertKeyFrame(0.0f, new Vector2(midX - hdx * 1.40f, midY - hdy * 1.40f));
                offA.InsertKeyFrame(0.36f, new Vector2(midX, midY), easeInOut);
                offA.InsertKeyFrame(0.63f, new Vector2(midX, midY));
                offA.InsertKeyFrame(1.0f, new Vector2((float)ix, (float)iy), easeBack);
                offA.Duration = totalDur;
                shapeA.StartAnimation("Offset", offA);

                var offB = comp.CreateVector2KeyFrameAnimation();
                offB.InsertKeyFrame(0.0f, new Vector2(midX + hdx * 1.40f, midY + hdy * 1.40f));
                offB.InsertKeyFrame(0.36f, new Vector2(midX, midY), easeInOut);
                offB.InsertKeyFrame(0.63f, new Vector2(midX, midY));
                offB.InsertKeyFrame(1.0f, new Vector2((float)ox, (float)oy), easeBack);
                offB.Duration = totalDur;
                shapeB.StartAnimation("Offset", offB);

                // Center bloom scale
                var sc = comp.CreateVector2KeyFrameAnimation();
                sc.InsertKeyFrame(0.0f, Vector2.One);
                sc.InsertKeyFrame(0.36f, Vector2.One);
                sc.InsertKeyFrame(0.50f, new Vector2(1.08f, 1.08f), easeOut);
                sc.InsertKeyFrame(0.63f, Vector2.One, easeInOut);
                sc.InsertKeyFrame(1.0f, Vector2.One);
                sc.Duration = totalDur;
                shapeA.StartAnimation("Scale", sc);
                shapeB.StartAnimation("Scale", sc);

                // Color transitions
                var colAAnim = comp.CreateColorKeyFrameAnimation();
                colAAnim.InsertKeyFrame(0.0f, neutralRing);
                colAAnim.InsertKeyFrame(0.46f, fusionBlue, easeOut);
                colAAnim.InsertKeyFrame(0.63f, fusionBlue);
                colAAnim.InsertKeyFrame(1.0f, finalIn, easeOut);
                colAAnim.Duration = totalDur;
                brushA.StartAnimation("Color", colAAnim);

                var colBAnim = comp.CreateColorKeyFrameAnimation();
                colBAnim.InsertKeyFrame(0.0f, neutralRing);
                colBAnim.InsertKeyFrame(0.46f, fusionBlue, easeOut);
                colBAnim.InsertKeyFrame(0.63f, fusionBlue);
                colBAnim.InsertKeyFrame(1.0f, finalOut, easeOut);
                colBAnim.Duration = totalDur;
                brushB.StartAnimation("Color", colBAnim);

                // Expanding center pulse ring (0.36..0.68)
                var pRad = comp.CreateVector2KeyFrameAnimation();
                pRad.InsertKeyFrame(0.0f, new Vector2((float)orbR, (float)orbR));
                pRad.InsertKeyFrame(0.36f, new Vector2((float)orbR, (float)orbR));
                pRad.InsertKeyFrame(0.68f, new Vector2((float)(orbR + 23.0), (float)(orbR + 23.0)), easeOut);
                pRad.InsertKeyFrame(1.0f, new Vector2((float)(orbR + 23.0), (float)(orbR + 23.0)));
                pRad.Duration = totalDur;
                pulseGeo.StartAnimation("Radius", pRad);

                var pCol = comp.CreateColorKeyFrameAnimation();
                pCol.InsertKeyFrame(0.0f, Color.FromArgb(0, fusionBlue.R, fusionBlue.G, fusionBlue.B));
                pCol.InsertKeyFrame(0.36f, Color.FromArgb(0, fusionBlue.R, fusionBlue.G, fusionBlue.B));
                pCol.InsertKeyFrame(0.40f, Color.FromArgb(145, fusionBlue.R, fusionBlue.G, fusionBlue.B));
                pCol.InsertKeyFrame(0.68f, Color.FromArgb(0, fusionBlue.R, fusionBlue.G, fusionBlue.B), easeOut);
                pCol.InsertKeyFrame(1.0f, Color.FromArgb(0, fusionBlue.R, fusionBlue.G, fusionBlue.B));
                pCol.Duration = totalDur;
                pulseBrush.StartAnimation("Color", pCol);

                // Crossfade intro rings -> live orbs
                var rootOp = comp.CreateScalarKeyFrameAnimation();
                rootOp.InsertKeyFrame(0.0f, 0.0f);
                rootOp.InsertKeyFrame(0.10f, 1.0f, easeOut);
                rootOp.InsertKeyFrame(0.71f, 1.0f);
                rootOp.InsertKeyFrame(1.0f, 0.0f, easeOut);
                rootOp.Duration = totalDur;
                rootVisual.StartAnimation("Opacity", rootOp);

                var liveOp = comp.CreateScalarKeyFrameAnimation();
                liveOp.InsertKeyFrame(0.0f, 0.0f);
                liveOp.InsertKeyFrame(0.68f, 0.0f);
                liveOp.InsertKeyFrame(1.0f, 1.0f, easeOut);
                liveOp.Duration = totalDur;
                vIn.StartAnimation("Opacity", liveOp);
                vOut.StartAnimation("Opacity", liveOp);
            }, () =>
            {
                if (introGeneration != myGen) return;
                CancelFusionIntro();
            });
            try
            {
                if (introWatchdog == null && DispatcherQueue != null)
                {
                    introWatchdog = DispatcherQueue.CreateTimer();
                    introWatchdog.Interval = TimeSpan.FromMilliseconds(1600);
                    introWatchdog.IsRepeating = false;
                    introWatchdog.Tick += (_, _) =>
                    {
                        if (introActive) CancelFusionIntro();
                    };
                }
                introWatchdog?.Stop();
                introWatchdog?.Start();
            }
            catch { }
        }
        catch (Exception ex)
        {
            CancelFusionIntro();
            App.NotifyUiException(ex, "OrbFusionIntro");
        }
    }

    internal void CancelFusionIntro()
    {
        pendingFusionIntro = false;
        introGeneration++;
        try { introWatchdog?.Stop(); } catch { }
        if (!introActive) return;
        introActive = false;
        if (introHost != null)
            CompositionMotion.TrySetElementChildVisual(introHost, null);
        if (CompositionMotion.TryGetVisual(inOrbGroup, out var vIn))
        {
            try { vIn.StopAnimation("Opacity"); vIn.Opacity = 1.0f; } catch { }
        }
        if (CompositionMotion.TryGetVisual(outOrbGroup, out var vOut))
        {
            try { vOut.StopAnimation("Opacity"); vOut.Opacity = 1.0f; } catch { }
        }
    }

    // ---- Pure-GPU Smooth Pause Separation (144Hz DWM Compositor, Zero CPU Geometry Rebuild) ----
    void ApplyPauseSeparation(bool isPaused)
    {
        if (size != OrbSize.Hero) return;
        if (pauseInitialized && pauseTarget == isPaused) return;
        bool firstInit = !pauseInitialized;
        pauseInitialized = true;
        pauseTarget = isPaused;
        pauseProgress = isPaused ? 1.0 : 0.0;

        float dx = isPaused ? (float)PauseSepDx : 0f;
        float dy = isPaused ? (float)PauseSepDy : 0f;
        var targetIn = new Vector3(-dx, -dy, 0f);
        var targetOut = new Vector3(dx, dy, 0f);

        if (!CompositionMotion.TryEnableTranslation(inOrbGroup, out var vIn)
            || !CompositionMotion.TryEnableTranslation(outOrbGroup, out var vOut))
            return;
        CompositionMotion.TryGetVisual(inFullCirclePath, out var vFull);

        try
        {
            if (firstInit || !MotionAllowed)
            {
                vIn.StopAnimation("Translation");
                vOut.StopAnimation("Translation");
                vIn.Properties.InsertVector3("Translation", targetIn);
                vOut.Properties.InsertVector3("Translation", targetOut);
                if (inFullCirclePath != null && vFull != null)
                {
                    vFull.StopAnimation("Opacity");
                    if (App.Testing)
                        inFullCirclePath.Opacity = isPaused && !waiting ? 1.0 : 0.0;
                    else
                    {
                        inFullCirclePath.Opacity = 1.0;
                        vFull.Opacity = isPaused && !waiting ? 1.0f : 0.0f;
                    }
                }
                return;
            }

            if (inFullCirclePath != null) inFullCirclePath.Opacity = 1.0;

            var comp = vIn.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.20f, 0.88f), new Vector2(0.26f, 1.0f));
            var dur = TimeSpan.FromMilliseconds(PauseSepDurationMs);

            var animIn = comp.CreateVector3KeyFrameAnimation();
            animIn.InsertKeyFrame(1.0f, targetIn, ease);
            animIn.Duration = dur;

            var animOut = comp.CreateVector3KeyFrameAnimation();
            animOut.InsertKeyFrame(1.0f, targetOut, ease);
            animOut.Duration = dur;

            vIn.StartAnimation("Translation", animIn);
            vOut.StartAnimation("Translation", animOut);

            if (vFull != null && !waiting)
            {
                var op = comp.CreateScalarKeyFrameAnimation();
                if (isPaused)
                {
                    op.InsertKeyFrame(0.0f, 0.0f);
                    op.InsertKeyFrame(0.25f, 0.0f);
                    op.InsertKeyFrame(1.0f, 1.0f, ease);
                }
                else
                {
                    op.InsertKeyFrame(0.0f, 1.0f);
                    op.InsertKeyFrame(0.65f, 0.0f, ease);
                    op.InsertKeyFrame(1.0f, 0.0f);
                }
                op.Duration = dur;
                vFull.StartAnimation("Opacity", op);
            }
        }
        catch { }
    }

    // ---- Pure-GPU Iris Bloom + Aperture + Dual-Glyph Roll (144Hz Native DWM, Zero CPU Timer!) ----
    internal void TriggerModeSweep(OutputMode fromMode, OutputMode targetMode, int direction)
    {
        if (size != OrbSize.Hero || fromMode == targetMode || paused || waiting || gpuIrisHost == null)
        {
            StopFastSweep(restoreVisual: false);
            return;
        }
        if (introActive) CancelFusionIntro();
        if (pendingFillActive) ClearPendingFillInternal(restoreVisual: false);

        OutputMode startMode = gpuSweepActive ? gpuSweepTarget : fromMode;
        if (startMode == targetMode) startMode = fromMode;

        int dir = direction >= 0 ? 1 : -1;
        this.mode = targetMode;
        this.direct = targetMode == OutputMode.Direct;
        gpuSweepTarget = targetMode;

        if (!MotionAllowed)
        {
            StopFastSweep(restoreVisual: false);
            lastPaletteKey = null;
            ApplyAll(force: true);
            return;
        }

        int myGen = ++gpuSweepGen;
        gpuSweepActive = true;

        bool fromDirect = startMode == OutputMode.Direct;
        bool toDirect = targetMode == OutputMode.Direct;
        var (fromTop, fromBot) = ProtocolTheme.OutputCeramicColors(startMode, model, false, false, dark);
        var (toTop, toBot) = ProtocolTheme.OutputCeramicColors(targetMode, model, false, false, dark);

        try
        {
            if (!CompositionMotion.TryGetVisual(gpuIrisHost, out var hostVisual))
            {
                FinishGpuSweep();
                return;
            }
            var comp = hostVisual.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.18f, 0.88f), new Vector2(0.28f, 1.0f));
            var dur = TimeSpan.FromMilliseconds(IrisSweepDurationMs);

            // Prepare XAML base layer cleanly once (0 per-frame work!)
            if (irisFillPath != null) irisFillPath.Visibility = Visibility.Collapsed;
            if (outHoverRing != null) outHoverRing.Stroke = new SolidColorBrush(toTop);
            if (outScrollHintPath != null) outScrollHintPath.Stroke = new SolidColorBrush(toTop);
            if (rumbleRippleEllipse != null) rumbleRippleEllipse.Stroke = new SolidColorBrush(toTop);

            CompositionMotion.RunAnimationBatch(comp, () =>
            {
                if (!fromDirect && !toDirect)
                {
                    // Case 1: Solid -> Solid GPU Iris Bloom clipped cleanly to output circle
                    outBodyPath.Visibility = Visibility.Visible;
                    outBodyPath.Data = outSolidGeo;
                    outBodyPath.Fill = CreateOrbCeramicBrush(oy, orbR, fromTop, fromBot);
                    SetCoaxialDirectVisuals(show: false, opacity: 0.0, hc: false);
                    if (outRimPath != null) outRimPath.Visibility = Visibility.Visible;

                    var clipGeo = comp.CreateEllipseGeometry();
                    clipGeo.Center = new Vector2((float)ox, (float)oy);
                    clipGeo.Radius = new Vector2((float)orbR, (float)orbR);

                    var container = comp.CreateContainerVisual();
                    container.Size = new Vector2((float)canvasW, (float)canvasH);
                    container.Clip = comp.CreateGeometricClip(clipGeo);

                    var shapeVis = comp.CreateShapeVisual();
                    shapeVis.Size = new Vector2((float)canvasW, (float)canvasH);
                    var irisGeo = comp.CreateEllipseGeometry();
                    irisGeo.Center = new Vector2((float)ox, (float)(oy - dir * orbR * 0.48));
                    irisGeo.Radius = Vector2.Zero;
                    var irisShape = comp.CreateSpriteShape(irisGeo);
                    irisShape.FillBrush = CreateCompositionCeramicBrush(comp, oy, orbR, toTop, toBot, out _, out _);
                    shapeVis.Shapes.Add(irisShape);
                    container.Children.InsertAtTop(shapeVis);
                    CompositionMotion.TrySetElementChildVisual(gpuIrisHost, container);

                    float maxR = (float)(orbR * 1.50);
                    var radAnim = comp.CreateVector2KeyFrameAnimation();
                    radAnim.InsertKeyFrame(0.0f, Vector2.Zero);
                    radAnim.InsertKeyFrame(1.0f, new Vector2(maxR, maxR), ease);
                    radAnim.Duration = dur;
                    irisGeo.StartAnimation("Radius", radAnim);
                }
                else if (fromDirect && !toDirect)
                {
                    // Case 2: Direct -> Solid GPU Center Iris Bloom
                    outBodyPath.Visibility = Visibility.Visible;
                    outBodyPath.Data = outDirectGeo;
                    outBodyPath.Fill = CreateOrbCeramicBrush(oy, orbR, fromTop, fromBot);
                    SetCoaxialDirectVisuals(show: true, opacity: 1.0, hc: false);
                    AnimateDirectVisualsOpacity(comp, 1.0f, 0.0f, delayMs: 0, durMs: 135, ease);
                    if (outRimPath != null) outRimPath.Visibility = Visibility.Visible;

                    var shapeVis = comp.CreateShapeVisual();
                    shapeVis.Size = new Vector2((float)canvasW, (float)canvasH);
                    var irisGeo = comp.CreateEllipseGeometry();
                    irisGeo.Center = new Vector2((float)ox, (float)oy);
                    irisGeo.Radius = Vector2.Zero;
                    var irisShape = comp.CreateSpriteShape(irisGeo);
                    irisShape.FillBrush = CreateCompositionCeramicBrush(comp, oy, orbR, toTop, toBot, out _, out _);
                    shapeVis.Shapes.Add(irisShape);
                    CompositionMotion.TrySetElementChildVisual(gpuIrisHost, shapeVis);

                    var radAnim = comp.CreateVector2KeyFrameAnimation();
                    radAnim.InsertKeyFrame(0.0f, Vector2.Zero);
                    radAnim.InsertKeyFrame(1.0f, new Vector2((float)orbR, (float)orbR), ease);
                    radAnim.Duration = dur;
                    irisGeo.StartAnimation("Radius", radAnim);
                }
                else
                {
                    // Case 3: Solid -> Direct GPU Camera Aperture (StrokeThickness orbR -> directBandW, Radius orbR/2 -> orbR - directBandW/2)
                    // Keeps exact outer radius = orbR on every frame while opening a true Acrylic-transparent hole!
                    outBodyPath.Visibility = Visibility.Collapsed;
                    if (outRimPath != null) outRimPath.Visibility = Visibility.Collapsed;
                    SetCoaxialDirectVisuals(show: true, opacity: 1.0, hc: false);
                    AnimateDirectVisualsOpacity(comp, 0.0f, 1.0f, delayMs: 75, durMs: 165, ease);

                    var shapeVis = comp.CreateShapeVisual();
                    shapeVis.Size = new Vector2((float)canvasW, (float)canvasH);
                    var ringGeo = comp.CreateEllipseGeometry();
                    ringGeo.Center = new Vector2((float)ox, (float)oy);
                    float r0 = (float)(orbR * 0.5);
                    float r1 = (float)(orbR - directBandW * 0.5);
                    ringGeo.Radius = new Vector2(r0, r0);

                    var ringShape = comp.CreateSpriteShape(ringGeo);
                    ringShape.StrokeBrush = CreateCompositionCeramicBrush(comp, oy, orbR, fromTop, fromBot, out var stopTop, out var stopBot);
                    ringShape.StrokeThickness = (float)orbR;
                    shapeVis.Shapes.Add(ringShape);
                    CompositionMotion.TrySetElementChildVisual(gpuIrisHost, shapeVis);

                    var radAnim = comp.CreateVector2KeyFrameAnimation();
                    radAnim.InsertKeyFrame(0.0f, new Vector2(r0, r0));
                    radAnim.InsertKeyFrame(1.0f, new Vector2(r1, r1), ease);
                    radAnim.Duration = dur;
                    ringGeo.StartAnimation("Radius", radAnim);

                    var thickAnim = comp.CreateScalarKeyFrameAnimation();
                    thickAnim.InsertKeyFrame(0.0f, (float)orbR);
                    thickAnim.InsertKeyFrame(1.0f, (float)directBandW, ease);
                    thickAnim.Duration = dur;
                    ringShape.StartAnimation("StrokeThickness", thickAnim);

                    var cTopAnim = comp.CreateColorKeyFrameAnimation();
                    cTopAnim.InsertKeyFrame(0.0f, fromTop);
                    cTopAnim.InsertKeyFrame(1.0f, toTop, ease);
                    cTopAnim.Duration = dur;
                    stopTop.StartAnimation("Color", cTopAnim);

                    var cBotAnim = comp.CreateColorKeyFrameAnimation();
                    cBotAnim.InsertKeyFrame(0.0f, fromBot);
                    cBotAnim.InsertKeyFrame(1.0f, toBot, ease);
                    cBotAnim.Duration = dur;
                    stopBot.StartAnimation("Color", cBotAnim);
                }

                // GPU Dual-Glyph Synchronous Vertical Roll (runs in the same GPU batch!)
                StartGpuDualGlyphRoll(comp, startMode, targetMode, dir, dur, ease);

                // Tactile micro-breath synchronized with iris bloom (1.0 -> 0.96 -> 1.0)
                if (CompositionMotion.TryGetVisual(outOrbGroup, out var vOut))
                {
                    vOut.CenterPoint = new Vector3((float)ox, (float)oy, 0f);
                    var scaleAnim = comp.CreateVector3KeyFrameAnimation();
                    scaleAnim.InsertKeyFrame(0.0f, Vector3.One);
                    scaleAnim.InsertKeyFrame(0.38f, new Vector3(0.96f, 0.96f, 1f), ease);
                    scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);
                    scaleAnim.Duration = TimeSpan.FromMilliseconds(220);
                    vOut.StartAnimation("Scale", scaleAnim);
                }
            }, () =>
            {
                if (gpuSweepGen != myGen) return;
                FinishGpuSweep();
            });
        }
        catch
        {
            FinishGpuSweep();
        }
    }

    void AnimateDirectVisualsOpacity(Compositor comp, float from, float to, int delayMs, int durMs, CompositionEasingFunction ease)
    {
        void Run(UIElement? el)
        {
            if (!CompositionMotion.TryGetVisual(el, out var v)) return;
            v.StopAnimation("Opacity");
            v.Opacity = from;
            var a = comp.CreateScalarKeyFrameAnimation();
            a.InsertKeyFrame(0.0f, from);
            a.InsertKeyFrame(1.0f, to, ease);
            if (delayMs > 0)
            {
                a.DelayTime = TimeSpan.FromMilliseconds(delayMs);
                a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            }
            a.Duration = TimeSpan.FromMilliseconds(durMs);
            v.StartAnimation("Opacity", a);
        }
        Run(outDirectCoreFill);
        Run(outDirectCenterDot);
    }

    void StartGpuDualGlyphRoll(Compositor comp, OutputMode fromMode, OutputMode toMode, int dir, TimeSpan dur, CompositionEasingFunction ease)
    {
        if (outGlyphLayer == null || outIncomingGlyphLayer == null) return;

        bool hasFrom = fromMode != OutputMode.Direct && (outGlyphFills[(int)fromMode] != null || outGlyphStrokes[(int)fromMode] != null);
        bool hasTo = toMode != OutputMode.Direct && (outIncomingGlyphFills[(int)toMode] != null || outIncomingGlyphStrokes[(int)toMode] != null);
        float travel = (float)(dir * GlyphRollTravelDip);

        if (hasFrom)
        {
            outGlyphBrush.Color = ProtocolTheme.OutputGlyphInk(fromMode, model, false, false, dark);
            SetGlyphPair(outGlyphFillPath!, outGlyphStrokePath!, outGlyphFills[(int)fromMode], outGlyphStrokes[(int)fromMode], outGlyphBrush);
            outGlyphLayer.Visibility = Visibility.Visible;
            outGlyphLayer.Opacity = 1.0;

            if (CompositionMotion.TryEnableTranslation(outGlyphLayer, out var v))
            {
                v.CenterPoint = new Vector3((float)ox, (float)oy, 0f);
                v.StopAnimation("Translation");
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");

                var tr = comp.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(0.0f, Vector3.Zero);
                tr.InsertKeyFrame(0.52f, new Vector3(0f, travel, 0f), ease);
                tr.Duration = dur;

                var sc = comp.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(0.0f, Vector3.One);
                sc.InsertKeyFrame(0.52f, new Vector3(0.88f, 0.88f, 1f), ease);
                sc.Duration = dur;

                var op = comp.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0.0f, 1.0f);
                op.InsertKeyFrame(0.46f, 0.0f, ease);
                op.InsertKeyFrame(1.0f, 0.0f);
                op.Duration = dur;

                v.StartAnimation("Translation", tr);
                v.StartAnimation("Scale", sc);
                v.StartAnimation("Opacity", op);
            }
        }
        else
        {
            outGlyphLayer.Visibility = Visibility.Collapsed;
        }

        if (hasTo)
        {
            inGlyphBrush.Color = ProtocolTheme.OutputGlyphInk(toMode, model, false, false, dark);
            SetGlyphPair(outIncomingGlyphFillPath!, outIncomingGlyphStrokePath!, outIncomingGlyphFills[(int)toMode], outIncomingGlyphStrokes[(int)toMode], inGlyphBrush);
            outIncomingGlyphLayer.Visibility = Visibility.Visible;
            outIncomingGlyphLayer.Opacity = 1.0;

            if (CompositionMotion.TryEnableTranslation(outIncomingGlyphLayer, out var v))
            {
                v.CenterPoint = new Vector3((float)ox, (float)oy, 0f);
                v.StopAnimation("Translation");
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");

                var tr = comp.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(0.0f, new Vector3(0f, -travel, 0f));
                tr.InsertKeyFrame(0.22f, new Vector3(0f, -travel, 0f));
                tr.InsertKeyFrame(1.0f, Vector3.Zero, ease);
                tr.Duration = dur;

                var sc = comp.CreateVector3KeyFrameAnimation();
                sc.InsertKeyFrame(0.0f, new Vector3(0.86f, 0.86f, 1f));
                sc.InsertKeyFrame(0.22f, new Vector3(0.86f, 0.86f, 1f));
                sc.InsertKeyFrame(1.0f, Vector3.One, ease);
                sc.Duration = dur;

                var op = comp.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0.0f, 0.0f);
                op.InsertKeyFrame(0.22f, 0.0f);
                op.InsertKeyFrame(1.0f, 1.0f, ease);
                op.Duration = dur;

                v.StartAnimation("Translation", tr);
                v.StartAnimation("Scale", sc);
                v.StartAnimation("Opacity", op);
            }
        }
        else
        {
            outIncomingGlyphLayer.Visibility = Visibility.Collapsed;
        }
    }

    void FinishGpuSweep()
    {
        gpuSweepActive = false;
        DetachGpuSweepVisuals();
        lastPaletteKey = null;
        ApplyAll(force: true);
    }

    void DetachGpuSweepVisuals()
    {
        if (gpuIrisHost != null)
            CompositionMotion.TrySetElementChildVisual(gpuIrisHost, null);
        outBodyPath.Visibility = Visibility.Visible;

        void ResetDirectOp(UIElement? el)
        {
            if (!CompositionMotion.TryGetVisual(el, out var v)) return;
            try { v.StopAnimation("Opacity"); v.Opacity = 1.0f; } catch { }
        }
        ResetDirectOp(outDirectCoreFill);
        ResetDirectOp(outDirectCenterDot);

        if (outGlyphLayer != null)
        {
            if (CompositionMotion.TryGetVisual(outGlyphLayer, out var v))
            {
                try { v.StopAnimation("Opacity"); v.Opacity = 1.0f; } catch { }
            }
            SetLayerTransform(outGlyphLayer, 0f, 1f);
            outGlyphLayer.Visibility = Visibility.Visible;
            outGlyphLayer.Opacity = 1.0;
        }
        if (outIncomingGlyphLayer != null)
        {
            if (CompositionMotion.TryGetVisual(outIncomingGlyphLayer, out var v))
            {
                try { v.StopAnimation("Opacity"); v.Opacity = 0.0f; } catch { }
            }
            SetLayerTransform(outIncomingGlyphLayer, 0f, 1f);
            outIncomingGlyphLayer.Visibility = Visibility.Collapsed;
        }
    }

    void StopFastSweep(bool restoreVisual)
    {
        gpuSweepGen++;
        bool wasGpu = gpuSweepActive;
        gpuSweepActive = false;
        if (wasGpu) DetachGpuSweepVisuals();
        ClearPendingFillInternal(restoreVisual || wasGpu);
    }

    // Iris Bloom + Dual-Glyph Vertical Roll renderer (0..1 linear progress, eased internally; zero final-frame flash!)
    internal void SetPendingFill(OutputMode fromMode, OutputMode targetMode, int direction, double progress)
    {
        if (size != OrbSize.Hero || irisFillPath == null)
            return;
        if (introActive) CancelFusionIntro();
        if (paused || waiting || fromMode == targetMode)
        {
            ClearPendingFill();
            return;
        }

        int dir = direction >= 0 ? 1 : -1;
        double t = Math.Clamp(progress, 0.0, 1.0);
        double e = 1.0 - Math.Pow(1.0 - t, 2.0); // smooth ease-out quadratic so iris bloom spreads evenly across the full 245ms sweep

        OutputMode visualFrom = !pendingFillActive
            ? fromMode
            : (pendingTargetMode != targetMode ? pendingTargetMode : pendingFromMode);

        pendingFillActive = true;
        pendingFromMode = visualFrom;
        pendingTargetMode = targetMode;
        pendingDirection = dir;
        pendingProgress = t;
        this.mode = targetMode;
        this.direct = targetMode == OutputMode.Direct;

        bool isEdge = ProtocolTheme.IsEdge(model);
        bool hc = AccessSettings.HighContrast;
        var paintKey = (visualFrom, targetMode, dark, isEdge);
        bool fromDirect = visualFrom == OutputMode.Direct;
        bool toDirect = targetMode == OutputMode.Direct;

        var (fromTop, fromBot) = ProtocolTheme.OutputCeramicColors(visualFrom, model, false, false, dark);
        var (toTop, toBot) = ProtocolTheme.OutputCeramicColors(targetMode, model, false, false, dark);

        if (hc)
        {
            irisFillPath.Visibility = Visibility.Collapsed;
            outBodyPath.Data = toDirect ? outDirectGeo : outSolidGeo;
            outBodyPath.Fill = (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];
            SetCoaxialDirectVisuals(show: toDirect, opacity: 1.0, hc: true);
            ApplyRestingGlyphs(toDirect ? OrbState.Direct : OrbState.Connected,
                (Brush)Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"]);
            return;
        }

        if (lastPendingPaintKey != paintKey)
        {
            lastPendingPaintKey = paintKey;
            if (fromDirect && !toDirect)
            {
                outBodyPath.Data = outDirectGeo;
                outBodyPath.Fill = CreateOrbCeramicBrush(oy, orbR, fromTop, fromBot);
                irisFillPath.Fill = CreateOrbCeramicBrush(oy, orbR, toTop, toBot);
            }
            else if (!fromDirect && !toDirect)
            {
                outBodyPath.Data = outSolidGeo;
                outBodyPath.Fill = CreateOrbCeramicBrush(oy, orbR, fromTop, fromBot);
                irisFillPath.Fill = CreateOrbCeramicBrush(oy, orbR, toTop, toBot);
            }
            else
            {
                // Solid -> Direct: aperture hole opens dynamically on outBodyPath
                irisFillPath.Visibility = Visibility.Collapsed;
            }
        }

        // ---- 1. Iris Bloom Geometry ----
        if (!fromDirect && !toDirect)
        {
            // Solid -> Solid: circular iris expands from directional edge inside exact orb silhouette!
            SetCoaxialDirectVisuals(show: false, opacity: 0.0, hc: false);
            double originY = oy - dir * (orbR * 0.48);
            double bloomR = orbR * 1.50 * e;
            irisFillPath.Data = OrbGeometry.CircleIntersection(ox, oy, orbR, ox, originY, bloomR);
            irisFillPath.Visibility = bloomR > 0.4 ? Visibility.Visible : Visibility.Collapsed;
            if (outRimPath != null) outRimPath.Visibility = Visibility.Visible;
        }
        else if (fromDirect && !toDirect)
        {
            // Direct -> Solid: iris blooms outward from dead center covering the coaxial direct ring!
            double bloomR = orbR * e;
            SetCoaxialDirectVisuals(show: true, opacity: Math.Clamp(1.0 - e * 1.35, 0.0, 1.0), hc: false);
            irisFillPath.Data = OrbGeometry.FullCircle(ox, oy, bloomR, filled: true);
            irisFillPath.Visibility = bloomR > 0.4 ? Visibility.Visible : Visibility.Collapsed;
            if (outRimPath != null) outRimPath.Visibility = e > 0.55 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            // Solid -> Direct: true translucent camera aperture opens from center (works on Solid AND Acrylic!)
            irisFillPath.Visibility = Visibility.Collapsed;
            double holeR = (orbR - directBandW) * e;
            outBodyPath.Data = holeR <= 0.5 ? outSolidGeo : OrbGeometry.CircleBand(ox, oy, orbR, holeR);
            outBodyPath.Fill = CreateOrbCeramicBrush(
                oy,
                orbR,
                ProtocolTheme.Mix(fromTop, toTop, e),
                ProtocolTheme.Mix(fromBot, toBot, e));
            double coaxialFade = Math.Clamp((e - 0.38) / 0.62, 0.0, 1.0);
            SetCoaxialDirectVisuals(show: coaxialFade > 0.01, opacity: coaxialFade, hc: false);
            if (outRimPath != null) outRimPath.Visibility = e < 0.35 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- 2. Dual-Glyph Synchronous Vertical Roll ----
        ApplyRollingGlyphFrame(visualFrom, targetMode, dir, t, e);
    }

    void ApplyRollingGlyphFrame(OutputMode fromMode, OutputMode toMode, int dir, double t, double e)
    {
        if (outGlyphLayer == null || outIncomingGlyphLayer == null) return;

        bool hasFrom = fromMode != OutputMode.Direct && (outGlyphFills[(int)fromMode] != null || outGlyphStrokes[(int)fromMode] != null);
        bool hasTo = toMode != OutputMode.Direct && (outIncomingGlyphFills[(int)toMode] != null || outIncomingGlyphStrokes[(int)toMode] != null);

        // Outgoing glyph rolls out in travel direction (0..0.50)
        if (hasFrom && t < 0.52)
        {
            double op = Math.Clamp(1.0 - t / 0.48, 0.0, 1.0);
            double dy = dir * GlyphRollTravelDip * e;
            double sc = 1.0 - 0.12 * t;
            outGlyphBrush.Color = ProtocolTheme.OutputGlyphInk(fromMode, model, false, false, dark);
            SetGlyphPair(outGlyphFillPath!, outGlyphStrokePath!, outGlyphFills[(int)fromMode], outGlyphStrokes[(int)fromMode], outGlyphBrush);
            outGlyphLayer.Visibility = Visibility.Visible;
            outGlyphLayer.Opacity = op;
            SetLayerTransform(outGlyphLayer, (float)dy, (float)sc);
        }
        else
        {
            outGlyphLayer.Visibility = Visibility.Collapsed;
        }

        // Incoming glyph rolls in smoothly from opposite direction (0.24..1.0)
        if (hasTo && t > 0.22)
        {
            double p2 = Math.Clamp((t - 0.22) / 0.78, 0.0, 1.0);
            double e2 = 1.0 - Math.Pow(1.0 - p2, 3.0);
            double dy = -dir * GlyphRollTravelDip * (1.0 - e2);
            double sc = 0.86 + 0.14 * e2;
            inGlyphBrush.Color = ProtocolTheme.OutputGlyphInk(toMode, model, false, false, dark);
            SetGlyphPair(outIncomingGlyphFillPath!, outIncomingGlyphStrokePath!, outIncomingGlyphFills[(int)toMode], outIncomingGlyphStrokes[(int)toMode], inGlyphBrush);
            outIncomingGlyphLayer.Visibility = Visibility.Visible;
            outIncomingGlyphLayer.Opacity = e2;
            SetLayerTransform(outIncomingGlyphLayer, (float)dy, (float)sc);
        }
        else
        {
            outIncomingGlyphLayer.Visibility = Visibility.Collapsed;
        }
    }

    void SetLayerTransform(Canvas layer, float dy, float scale)
    {
        if (!CompositionMotion.TryEnableTranslation(layer, out var v)) return;
        try
        {
            v.StopAnimation("Translation");
            v.StopAnimation("Scale");
            v.CenterPoint = new Vector3((float)ox, (float)oy, 0f);
            v.Properties.InsertVector3("Translation", new Vector3(0f, dy, 0f));
            v.Scale = new Vector3(scale, scale, 1f);
        }
        catch { }
    }

    static void SetGlyphPair(XamlPath fillPath, XamlPath strokePath, PathGeometry? fillGeo, PathGeometry? strokeGeo, Brush brush)
    {
        fillPath.Visibility = fillGeo != null ? Visibility.Visible : Visibility.Collapsed;
        if (fillGeo != null)
        {
            fillPath.Data = fillGeo;
            fillPath.Fill = brush;
        }
        strokePath.Visibility = strokeGeo != null ? Visibility.Visible : Visibility.Collapsed;
        if (strokeGeo != null)
        {
            strokePath.Data = strokeGeo;
            strokePath.Stroke = brush;
        }
    }

    internal void ClearPendingFill() => StopFastSweep(restoreVisual: true);

    void ClearPendingFillInternal(bool restoreVisual)
    {
        bool was = pendingFillActive;
        pendingFillActive = false;
        pendingProgress = 0.0;
        lastPendingPaintKey = null;
        if (irisFillPath != null) irisFillPath.Visibility = Visibility.Collapsed;

        if (outGlyphLayer != null)
        {
            outGlyphLayer.Visibility = Visibility.Visible;
            outGlyphLayer.Opacity = 1.0;
            SetLayerTransform(outGlyphLayer, 0f, 1f);
        }
        if (outIncomingGlyphLayer != null)
        {
            outIncomingGlyphLayer.Visibility = Visibility.Collapsed;
            outIncomingGlyphLayer.Opacity = 0.0;
            SetLayerTransform(outIncomingGlyphLayer, 0f, 1f);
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
        hoveredZone = HitZone.None;
        pressedZone = HitZone.None;
        wheelRemainder = 0;
        AnimateOrbScale(inOrbGroup, ix, iy, 1.0f, 120);
        AnimateOrbScale(outOrbGroup, ox, oy, 1.0f, 120);
        UpdateHoverAffordances();
        hitOverlay?.SetHandCursor(false);
        if (wasOut) OutputHoverChanged?.Invoke(false);
    }

    void UpdateHoverAffordances()
    {
        if (size != OrbSize.Hero) return;
        bool inHov = hoveredZone == HitZone.Input;
        bool outHov = hoveredZone == HitZone.Output;
        if (inHoverRing != null) inHoverRing.Opacity = inHov ? 0.56 : 0.0;
        if (outHoverRing != null) outHoverRing.Opacity = outHov ? 0.54 : 0.0;
        if (outScrollHintPath != null)
            outScrollHintPath.Opacity = outHov && !paused && !waiting ? 0.68 : 0.0;
    }

    void SetCoaxialDirectVisuals(bool show, double opacity, bool hc)
    {
        if (outDirectCoreFill == null && outDirectCenterDot == null) return;
        if (!show || opacity <= 0.01)
        {
            if (outDirectCoreFill != null) outDirectCoreFill.Visibility = Visibility.Collapsed;
            if (outDirectCenterDot != null) outDirectCenterDot.Visibility = Visibility.Collapsed;
            return;
        }

        Color directCol = ProtocolTheme.OutputColor(OutputMode.Direct, model, paused, waiting, dark);
        if (outDirectCoreFill != null)
        {
            if (CompositionMotion.TryGetVisual(outDirectCoreFill, out var vCore))
            {
                try { vCore.StopAnimation("Opacity"); vCore.Opacity = 1.0f; } catch { }
            }
            outDirectCoreFill.Fill = hc
                ? new SolidColorBrush(Color.FromArgb(0, 0, 0, 0))
                : new SolidColorBrush(ProtocolTheme.WithAlpha(directCol, dark ? (byte)22 : (byte)18));
            outDirectCoreFill.Opacity = opacity;
            outDirectCoreFill.Visibility = hc ? Visibility.Collapsed : Visibility.Visible;
        }
        if (outDirectCenterDot != null)
        {
            if (CompositionMotion.TryGetVisual(outDirectCenterDot, out var vDot))
            {
                try { vDot.StopAnimation("Opacity"); vDot.Opacity = 1.0f; } catch { }
            }
            outDirectCenterDot.Fill = hc
                ? (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"]
                : new SolidColorBrush(directCol);
            outDirectCenterDot.Opacity = opacity;
            outDirectCenterDot.Visibility = Visibility.Visible;
        }
    }

    void UpdateTelemetryOnly()
    {
        OrbState state = ResolveState();
        bool isEdge = ProtocolTheme.IsEdge(model);
        bool hc = AccessSettings.HighContrast;

        bool showBat = state is OrbState.Connected or OrbState.Direct && battery >= 0;
        var batKey = (battery, charging, chargeEta.State, chargeEta.RemainingMinutes, chargeEta.IsCalibrated, showBat, isEdge, dark, hc, L.IsEnglish);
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
            RefreshHoveredInputTooltip();
        }

        if (size == OrbSize.Hero)
        {
            bool showBat = state is OrbState.Connected or OrbState.Direct && battery >= 0;
            var batKey = (battery, charging, chargeEta.State, chargeEta.RemainingMinutes, chargeEta.IsCalibrated, showBat, isEdge, dark, hc, L.IsEnglish);
            if (force || lastBatteryKey != batKey)
            {
                lastBatteryKey = batKey;
                ApplyBatteryTelemetry(showBat, hc);
                UpdateAccessibilityLabel(state);
            }
        }
    }

    void ApplyPaletteAndShapes(OrbState state, bool hc)
    {
        bool isPaused = state == OrbState.Paused;
        bool isWaiting = state == OrbState.Waiting;
        bool isDirect = state == OrbState.Direct;
        bool isDirectShape = !isWaiting && (isDirect || direct || mode == OutputMode.Direct);

        var (inTop, inBot) = ProtocolTheme.InputCeramicColors(model, isPaused, isWaiting, dark);
        var (outTop, outBot) = ProtocolTheme.OutputCeramicColors(mode, model, isPaused, isWaiting, dark);

        ApplyPauseSeparation(isPaused);

        if (hc)
        {
            Brush fg = (Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"];
            Brush bg = (Brush)Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"];

            inBodyPath.Data = isWaiting ? inWaitingGeo : inCrescentGeo;
            inBodyPath.Fill = fg;
            if (inFullCirclePath != null)
            {
                inFullCirclePath.Data = inFullCircleGeo;
                inFullCirclePath.Fill = fg;
                inFullCirclePath.Visibility = isWaiting ? Visibility.Collapsed : Visibility.Visible;
            }
            outBodyPath.Data = isWaiting ? outWaitingGeo : isDirectShape ? outDirectGeo : outSolidGeo;
            outBodyPath.Fill = fg;
            if (inRimPath != null) inRimPath.Visibility = Visibility.Collapsed;
            if (outRimPath != null) outRimPath.Visibility = Visibility.Collapsed;
            SetCoaxialDirectVisuals(show: isDirectShape, opacity: 1.0, hc: true);
            ApplyRestingGlyphs(state, bg);
            return;
        }

        // Input orb body (+ GPU full-circle overlay for smooth pause crescent healing)
        if (isWaiting)
        {
            inBodyPath.Data = inWaitingGeo;
            inBodyPath.Fill = ProtocolTheme.CreateWaitingBandBrush(new Point(ix, iy), orbR, dark);
            if (inFullCirclePath != null) inFullCirclePath.Visibility = Visibility.Collapsed;
        }
        else
        {
            var inBrush = CreateOrbCeramicBrush(iy, orbR, inTop, inBot);
            inBodyPath.Data = inCrescentGeo;
            inBodyPath.Fill = inBrush;
            if (inFullCirclePath != null)
            {
                inFullCirclePath.Data = inFullCircleGeo;
                inFullCirclePath.Fill = inBrush;
                inFullCirclePath.Visibility = Visibility.Visible;
                if (!MotionAllowed)
                {
                    if (CompositionMotion.TryGetVisual(inFullCirclePath, out var vFull))
                    {
                        try
                        {
                            vFull.StopAnimation("Opacity");
                            if (App.Testing) inFullCirclePath.Opacity = isPaused ? 1.0 : 0.0;
                            else { inFullCirclePath.Opacity = 1.0; vFull.Opacity = isPaused ? 1.0f : 0.0f; }
                        }
                        catch { }
                    }
                    else
                    {
                        inFullCirclePath.Opacity = isPaused ? 1.0 : 0.0;
                    }
                }
            }
        }

        // Output orb body + Direct ring (preserves hollow ring + center dot shape when paused in Direct mode!)
        if (isWaiting)
        {
            outBodyPath.Data = outWaitingGeo;
            outBodyPath.Fill = ProtocolTheme.CreateWaitingBandBrush(new Point(ox, oy), orbR, dark);
            SetCoaxialDirectVisuals(show: false, opacity: 0.0, hc: false);
        }
        else if (isDirectShape)
        {
            outBodyPath.Data = outDirectGeo;
            outBodyPath.Fill = CreateOrbCeramicBrush(oy, orbR, outTop, outBot);
            SetCoaxialDirectVisuals(show: true, opacity: 1.0, hc: false);
        }
        else
        {
            outBodyPath.Data = outSolidGeo;
            outBodyPath.Fill = CreateOrbCeramicBrush(oy, orbR, outTop, outBot);
            SetCoaxialDirectVisuals(show: false, opacity: 0.0, hc: false);
        }

        // Subtle 1px ceramic top-left catch-light rim (Hero only, non-gloss matte hardware edge)
        if (size == OrbSize.Hero)
        {
            var rimBrush = new SolidColorBrush(dark
                ? Color.FromArgb(56, 255, 255, 255)
                : Color.FromArgb(115, 255, 255, 255));
            if (inRimPath != null)
            {
                inRimPath.Stroke = rimBrush;
                inRimPath.Visibility = isWaiting ? Visibility.Collapsed : Visibility.Visible;
            }
            if (outRimPath != null)
            {
                outRimPath.Stroke = rimBrush;
                outRimPath.Visibility = !isWaiting && !isDirectShape ? Visibility.Visible : Visibility.Collapsed;
            }
            if (inHoverRing != null) inHoverRing.Stroke = new SolidColorBrush(inTop);
            if (outHoverRing != null) outHoverRing.Stroke = new SolidColorBrush(outTop);
            if (outScrollHintPath != null) outScrollHintPath.Stroke = new SolidColorBrush(outTop);
            if (rumbleRippleEllipse != null) rumbleRippleEllipse.Stroke = new SolidColorBrush(outTop);
            UpdateHoverAffordances();
        }

        outGlyphBrush.Color = ProtocolTheme.OutputGlyphInk(mode, model, isPaused, isWaiting, dark);
        ApplyRestingGlyphs(state, outGlyphBrush);
    }

    void ApplyRestingGlyphs(OrbState state, Brush glyphBrush)
    {
        if (size == OrbSize.Mini || outGlyphLayer == null) return;

        bool showOutputGlyph = (state == OrbState.Connected || state == OrbState.Paused) && mode != OutputMode.Direct;
        var fillGeo = showOutputGlyph ? outGlyphFills[(int)mode] : null;
        var strokeGeo = showOutputGlyph ? outGlyphStrokes[(int)mode] : null;

        outGlyphLayer.Visibility = Visibility.Visible;
        outGlyphLayer.Opacity = 1.0;
        if (size == OrbSize.Hero)
        {
            if (CompositionMotion.TryGetVisual(outGlyphLayer, out var vGlyph))
            {
                try { vGlyph.StopAnimation("Opacity"); vGlyph.Opacity = 1.0f; } catch { }
            }
            SetLayerTransform(outGlyphLayer, 0f, 1f);
        }
        SetGlyphPair(outGlyphFillPath!, outGlyphStrokePath!, fillGeo, strokeGeo, glyphBrush);

        if (outIncomingGlyphLayer != null)
            outIncomingGlyphLayer.Visibility = Visibility.Collapsed;
    }

    void RefreshHoveredInputTooltip()
    {
        if (hitOverlay != null && hoveredZone == HitZone.Input && (ShowTooltips || ShowInputTooltip))
            ToolTipService.SetToolTip(hitOverlay, BuildInputTooltip());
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
            RefreshHoveredInputTooltip();
            return;
        }

        batteryTrackPath.Visibility = Visibility.Visible;
        bool isCharged = chargeEta.IsCharged;
        bool isPowerActive = charging || isCharged;
        bool criticalLow = battery <= 10 && !isPowerActive;
        bool low = battery <= 20 && !isPowerActive;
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
                ? Color.FromArgb(34, 255, 255, 255)
                : Color.FromArgb(30, 0x17, 0x23, 0x37));

            Color valColor;
            if (criticalLow)
                valColor = criticalColor;
            else if (low)
                valColor = dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText;
            else if (isPowerActive)
                valColor = dark ? ProtocolTheme.ChargeGreen : ProtocolTheme.ChargeGreenLight;
            else
                valColor = ProtocolTheme.InputTextColor(model, false, false, dark);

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
            batteryChargeIcon.Visibility = isPowerActive ? Visibility.Visible : Visibility.Collapsed;
        if (batteryAlertText != null)
            batteryAlertText.Visibility = criticalLow ? Visibility.Visible : Visibility.Collapsed;

        RefreshHoveredInputTooltip();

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
            batteryValuePath.Data = OrbGeometry.OpenArc(new Point(ix, iy), 40.2, phiDeg + 58.0, 244.0 * pct / 100.0);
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
        string extra = "";
        if (state is OrbState.Connected or OrbState.Direct && battery >= 0)
        {
            if (chargeEta.IsCharged)
                extra = L.T(" · 已充满", " · Charged");
            else if (chargeEta.HasEta)
                extra = L.F(" · 约 {0}% · {1}", " · ~{0}% · {1}", battery, ChargeEtaFormatter.FormatTrayPhrase(chargeEta));
            else
                extra = L.F(" · 约 {0}%{1}", " · ~{0}%{1}", battery, charging ? L.T(" 正在充电", " charging") : "");
        }
        if (state == OrbState.Connected && managed) extra += L.T(" · 实体手柄已隐藏", " · Physical hidden");
        AutomationProperties.SetName(this, $"{inName} → {outName}{extra}");
    }

    // ---- Live Tactile Motion: Revived Rumble Ripple + Subtle Signal Pulse + Hover Press ----
    bool MotionAllowed => size == OrbSize.Hero && !App.Testing && IsLoaded && UiSettings.AnimationsEnabled && !AccessSettings.HighContrast;

    internal void FireSignalPulse(bool forwardOutput = true)
    {
        if (!MotionAllowed || pendingFillActive || !forwardOutput || rumbleRippleEllipse == null || paused || waiting) return;
        long now = Environment.TickCount64;
        if (now - lastPulseTick < 220) return;
        lastPulseTick = now;

        PlayRippleRing(maxScale: 1.18f, peakOpacity: 0.28f, durationMs: 240);
    }

    internal void TriggerRumbleShake(int durationMs = 240)
    {
        if (!MotionAllowed || pendingFillActive || rumbleRippleEllipse == null || paused || waiting) return;
        int dur = Math.Clamp(durationMs, 160, 420);
        PlayRippleRing(maxScale: 1.52f, peakOpacity: 0.64f, durationMs: dur + 110);

        // Crisp damped horizontal micro-tremor on output orb
        if (CompositionMotion.TryEnableTranslation(outOrbGroup, out var v))
        {
            try
            {
                var c = v.Compositor;
                float baseX = (float)(pauseProgress * PauseSepDx);
                float baseY = (float)(pauseProgress * PauseSepDy);
                var tr = c.CreateVector3KeyFrameAnimation();
                tr.InsertKeyFrame(0.0f, new Vector3(baseX, baseY, 0f));
                tr.InsertKeyFrame(0.16f, new Vector3(baseX + 2.2f, baseY, 0f));
                tr.InsertKeyFrame(0.36f, new Vector3(baseX - 1.9f, baseY, 0f));
                tr.InsertKeyFrame(0.56f, new Vector3(baseX + 1.2f, baseY, 0f));
                tr.InsertKeyFrame(0.76f, new Vector3(baseX - 0.6f, baseY, 0f));
                tr.InsertKeyFrame(1.0f, new Vector3(baseX, baseY, 0f));
                tr.Duration = TimeSpan.FromMilliseconds(Math.Min(260, dur));
                v.StartAnimation("Translation", tr);
            }
            catch { }
        }
    }

    void PlayRippleRing(float maxScale, float peakOpacity, int durationMs)
    {
        if (rumbleRippleEllipse == null) return;
        try
        {
            rumbleRippleEllipse.Visibility = Visibility.Visible;
            rumbleRippleEllipse.Opacity = 1.0;
            if (!CompositionMotion.TryGetVisual(rumbleRippleEllipse, out var v)) return;
            var c = v.Compositor;
            float half = (float)(rumbleRippleEllipse.Width * 0.5);
            v.CenterPoint = new Vector3(half, half, 0f);
            v.StopAnimation("Scale");
            v.StopAnimation("Opacity");

            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 0.85f), new Vector2(0.30f, 1.0f));
            var sc = c.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(0.0f, Vector3.One);
            sc.InsertKeyFrame(1.0f, new Vector3(maxScale, maxScale, 1f), ease);
            sc.Duration = TimeSpan.FromMilliseconds(durationMs);

            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(0.0f, peakOpacity);
            op.InsertKeyFrame(1.0f, 0.0f, ease);
            op.Duration = TimeSpan.FromMilliseconds(durationMs);

            v.StartAnimation("Scale", sc);
            v.StartAnimation("Opacity", op);
        }
        catch { }
    }

    void AnimateOrbScale(Canvas group, double cx, double cy, float targetScale, int durationMs = 140)
    {
        if (size != OrbSize.Hero || App.Testing) return;
        if (!CompositionMotion.TryGetVisual(group, out var v)) return;
        try
        {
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
        catch { }
    }

    void StopAllMotion()
    {
        if (size != OrbSize.Hero || App.Testing) return;
        if (CompositionMotion.TryGetVisual(inOrbGroup, out var iv))
        {
            try { iv.StopAnimation("Scale"); iv.Scale = Vector3.One; } catch { }
        }
        if (CompositionMotion.TryGetVisual(outOrbGroup, out var ov))
        {
            try { ov.StopAnimation("Scale"); ov.Scale = Vector3.One; } catch { }
        }
        if (rumbleRippleEllipse != null)
        {
            if (CompositionMotion.TryGetVisual(rumbleRippleEllipse, out var rv))
            {
                try
                {
                    rv.StopAnimation("Scale");
                    rv.StopAnimation("Opacity");
                    rv.Opacity = 0f;
                    rv.Scale = Vector3.One;
                }
                catch { }
            }
            rumbleRippleEllipse.Visibility = Visibility.Collapsed;
        }
    }

    // ---- Analytic Circular Hit Testing & Detent Wheel Accumulator (Hero Only) ----
    HitZone HitTest(Point pos)
    {
        double odx = pos.X - (ox + pauseProgress * PauseSepDx);
        double ody = pos.Y - (oy + pauseProgress * PauseSepDy);
        if (odx * odx + ody * ody <= (orbR + 3.0) * (orbR + 3.0))
            return HitZone.Output;

        double idx = pos.X - (ix - pauseProgress * PauseSepDx);
        double idy = pos.Y - (iy - pauseProgress * PauseSepDy);
        double inHitR = battery >= 0 ? 45.0 : orbR;
        if (idx * idx + idy * idy <= inHitR * inHitR && odx * odx + ody * ody >= cutR * cutR)
            return HitZone.Input;
        if (battery >= 0 && pos.X is >= 20 and <= 68 && pos.Y is >= 96 and <= 122)
            return HitZone.Input;

        return HitZone.None;
    }

    string BuildInputTooltip()
    {
        string head;
        if (string.IsNullOrEmpty(model))
        {
            head = L.T("等待手柄接入", "Waiting for controller");
        }
        else if (battery >= 0)
        {
            if (chargeEta.IsCharged)
                head = $"{model}{L.T(" · 电量 100%（已充满）", " · Battery 100% (Charged)")}";
            else
                head = $"{model}{L.F(" · 电量约 {0}%{1}", " · Battery ~{0}%{1}", battery, charging ? L.T("（充电中）", " (Charging)") : "")}";
        }
        else
        {
            head = model;
        }
        string etaLine = battery >= 0 ? ChargeEtaFormatter.FormatInputTooltipDetail(chargeEta) : "";
        string combined = string.IsNullOrEmpty(etaLine) ? head : $"{head}\n{etaLine}";
        return string.IsNullOrEmpty(InputTooltip) ? combined : $"{combined}\n{InputTooltip}";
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

        ToolTipService.SetToolTip(hitOverlay, zone switch
        {
            HitZone.Output when ShowTooltips => OutputTooltip,
            HitZone.Input when ShowTooltips || ShowInputTooltip => BuildInputTooltip(),
            _ => null
        });

        if (prev == HitZone.Input)
            AnimateOrbScale(inOrbGroup, ix, iy, 1.0f, 150);
        else if (prev == HitZone.Output)
        {
            AnimateOrbScale(outOrbGroup, ox, oy, 1.0f, 150);
            OutputHoverChanged?.Invoke(false);
        }

        if (zone == HitZone.Input)
            AnimateOrbScale(inOrbGroup, ix, iy, pressedZone == HitZone.Input ? 0.92f : 0.96f, 140);
        else if (zone == HitZone.Output)
        {
            AnimateOrbScale(outOrbGroup, ox, oy, pressedZone == HitZone.Output ? 0.92f : 0.965f, 140);
            OutputHoverChanged?.Invoke(true);
        }

        UpdateHoverAffordances();
    }

    void OnStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (hitOverlay == null) return;
        bool wasOut = hoveredZone == HitZone.Output;
        if (hoveredZone == HitZone.Input)
            AnimateOrbScale(inOrbGroup, ix, iy, 1.0f, 150);
        else if (hoveredZone == HitZone.Output)
            AnimateOrbScale(outOrbGroup, ox, oy, 1.0f, 150);
        hoveredZone = HitZone.None;
        wheelRemainder = 0;
        UpdateHoverAffordances();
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
        if (started == HitZone.Input) AnimateOrbScale(inOrbGroup, ix, iy, zone == HitZone.Input ? 0.96f : 1.0f, 130);
        else if (started == HitZone.Output) AnimateOrbScale(outOrbGroup, ox, oy, zone == HitZone.Output ? 0.965f : 1.0f, 130);
        if (zone != started) return;

        e.Handled = true;
        if (zone == HitZone.Output) OutputClicked?.Invoke();
        else if (zone == HitZone.Input) InputClicked?.Invoke();
    }

    void OnWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (size != OrbSize.Hero || hitOverlay == null) return;
        var pt = e.GetCurrentPoint(hitOverlay);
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
        ModeScrolled?.Invoke(-detents);
    }
}
