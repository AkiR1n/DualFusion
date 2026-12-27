using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace DualFusion;

internal sealed class OverlayHud : IDisposable
{
    const int GwlExStyle = -20;
    const nint WsExTopmost = 0x00000008;
    const nint WsExTransparent = 0x00000020;
    const nint WsExToolWindow = 0x00000080;
    const nint WsExNoActivate = 0x08000000;
    const int SwHide = 0;
    const int SwShowNoActivate = 4;
    const uint SwpNoSize = 0x0001;
    const uint SwpNoMove = 0x0002;
    const uint SwpNoActivate = 0x0010;
    const uint SwpFrameChanged = 0x0020;
    const uint SwpShowWindow = 0x0040;
    const int HudWidthDip = 264;
    const int HudHeightDip = 52;
    const int EdgeMarginDip = 20;
    const int BottomLiftDip = 48;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern nint GetWindowLongPtrW(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    static extern nint SetWindowLongPtrW(nint hwnd, int index, nint newLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorPos(out PointInt32 point);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);

    static readonly UISettings UiSettings = new();

    readonly Window window;
    readonly nint hwnd;
    readonly GlassBackdrop backdrop;
    readonly Border shellBorder;
    readonly Border bloomLayer;
    readonly DualCircleOrb orb;
    readonly TextBlock titleText;
    readonly TextBlock subtitleText;
    readonly DispatcherQueueTimer hideTimer;

    bool dark;
    GlassLevel level;
    OverlayPosition position = OverlayPosition.BottomCenter;
    Windows.UI.Color accentColor = ProtocolTheme.DS5;
    bool pendingEntrance;
    bool disposed;

    internal nint Hwnd => hwnd;
    internal bool IsVisible { get; private set; }
    internal OverlayPosition Position => position;
    internal FrameworkElement VisualRoot => shellBorder;

    internal OverlayHud(bool dark = true, GlassLevel level = GlassLevel.Ultra)
    {
        this.dark = dark;
        this.level = level;

        window = new Window { Title = "DualFusion HUD" };
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

        var appWindow = window.AppWindow;
        try { appWindow.IsShownInSwitchers = false; } catch (NotImplementedException) { }

        appWindow.Closing += (_, e) =>
        {
            if (disposed) return;
            e.Cancel = true;
            Hide();
        };

        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }

        ApplyOverlayExStyles();

        backdrop = new GlassBackdrop(window, GlassRole.Hud, dark, level);
        GlassBackdrop.ApplyChrome(hwnd, dark);

        orb = new DualCircleOrb(OrbSize.Mini);
        titleText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            LineHeight = 18,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        subtitleText = new TextBlock
        {
            FontSize = 11.5,
            LineHeight = 16,
            Padding = new Thickness(0, 0, 0, 1),
            Opacity = 0.78,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };

        var labels = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleText, subtitleText }
        };

        var contentGrid = new Grid
        {
            ColumnSpacing = 10,
            Padding = new Thickness(14, 7, 16, 7),
            VerticalAlignment = VerticalAlignment.Center
        };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(orb, 0);
        Grid.SetColumn(labels, 1);
        contentGrid.Children.Add(orb);
        contentGrid.Children.Add(labels);

        var corner = GlassBackdrop.WindowCornerRadius(10);
        bloomLayer = new Border
        {
            CornerRadius = corner,
            IsHitTestVisible = false
        };

        var layers = new Grid { Children = { bloomLayer, contentGrid } };

        shellBorder = new Border
        {
            CornerRadius = corner,
            BorderThickness = new Thickness(0),
            RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light,
            Child = layers
        };
        shellBorder.Loaded += (_, _) =>
        {
            if (App.Testing) return;
            try
            {
                if (pendingEntrance && IsVisible)
                {
                    pendingEntrance = false;
                    PlayEntrance();
                }
            }
            catch { }
        };

        window.Content = shellBorder;
        ApplySurfaceTheme();

        hideTimer = window.DispatcherQueue.CreateTimer();
        hideTimer.Interval = TimeSpan.FromMilliseconds(1800);
        hideTimer.IsRepeating = false;
        hideTimer.Tick += (_, _) =>
        {
            if (App.Testing) { Hide(); return; }
            try { Hide(); }
            catch (Exception ex) { App.NotifyUiException(ex, "OverlayHudHideTimer"); }
        };
    }

    static bool SafeAnimationsEnabled()
    {
        try { return UiSettings.AnimationsEnabled; }
        catch { return false; }
    }

    void ApplyOverlayExStyles()
    {
        if (hwnd == 0) return;
        try
        {
            nint style = GetWindowLongPtrW(hwnd, GwlExStyle);
            nint next = style | WsExTopmost | WsExTransparent | WsExToolWindow | WsExNoActivate;
            SetWindowLongPtrW(hwnd, GwlExStyle, next);
            SetWindowPos(hwnd, new nint(-1), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged);
        }
        catch { }
    }

    internal void SetPosition(OverlayPosition next)
    {
        if (position == next) return;
        position = next;
        if (!disposed && IsVisible) PositionOverlay();
    }

    internal void SetTheme(bool dark, GlassLevel level, Windows.UI.Color? accent = null)
    {
        this.dark = dark;
        this.level = level;
        if (accent.HasValue) accentColor = accent.Value;
        if (disposed) return;

        backdrop.Apply(dark, level);
        shellBorder.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        ApplySurfaceTheme();
    }

    void ApplySurfaceTheme()
    {
        double scale = shellBorder.XamlRoot?.RasterizationScale ?? 1.0;
        bool hc = GlassBackdrop.IsHighContrast();
        shellBorder.Background = GlassBackdrop.WindowFallbackFill(dark, level, backdrop.Supported);
        shellBorder.BorderThickness = GlassBackdrop.WindowBorderThickness(hc, scale);
        shellBorder.BorderBrush = GlassBackdrop.WindowBorderBrush(dark, hc);
    }

    internal void Show(string title, string subtitle, Status s, bool paused = false, int durationMs = 1800)
    {
        bool connected = s.Connected;
        bool waiting = !paused && !connected;
        bool direct = !paused && connected && s.Released;
        Show(title, subtitle, s.Model, s.Released ? OutputMode.Direct : s.Mode, paused, waiting, direct, durationMs);
    }

    internal void Show(
        string title,
        string subtitle,
        string? model,
        OutputMode mode,
        bool paused = false,
        bool waiting = false,
        bool direct = false,
        int durationMs = 1800)
    {
        if (disposed) return;

        hideTimer.Stop();

        titleText.Text = title;
        subtitleText.Text = subtitle;
        subtitleText.Visibility = string.IsNullOrEmpty(subtitle) ? Visibility.Collapsed : Visibility.Visible;

        orb.Update(model, mode, paused, waiting, direct, dark: dark);

        bloomLayer.Background = GlassBackdrop.ThemeAmbientBloom(accentColor, dark, paused || waiting);

        PositionOverlay();
        ApplyOverlayExStyles();
        GlassBackdrop.ApplyChrome(hwnd, dark, GlassBackdrop.IsHighContrast(), round: true);

        IsVisible = true;
        pendingEntrance = false;
        window.AppWindow.Show(false);
        if (!App.Testing)
        {
            ApplyOverlayExStyles();
            GlassBackdrop.ApplyChrome(hwnd, dark, GlassBackdrop.IsHighContrast(), round: true);
            SetWindowPos(hwnd, new nint(-1), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow | SwpFrameChanged);
            if (shellBorder.IsLoaded) PlayEntrance();
            else pendingEntrance = true;
        }

        hideTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 400, 6000));
        hideTimer.Start();
    }

    internal void Hide()
    {
        if (disposed) return;
        hideTimer.Stop();
        pendingEntrance = false;
        if (!IsVisible) return;
        IsVisible = false;
        try
        {
            window.AppWindow.Hide();
        }
        catch
        {
            try { ShowWindow(hwnd, SwHide); } catch { }
        }
    }

    static RectInt32 ResolveTargetWorkArea()
    {
        nint fg = GetForegroundWindow();
        if (CoreRuntime.TryGetMonitorWorkAreaForWindow(fg, minSize: 200, out int fx, out int fy, out int fw, out int fh))
            return new RectInt32(fx, fy, fw, fh);
        GetCursorPos(out var cursor);
        try
        {
            var da = DisplayArea.GetFromPoint(cursor, DisplayAreaFallback.Primary);
            if (da != null && da.WorkArea.Width > 200 && da.WorkArea.Height > 200)
                return da.WorkArea;
        }
        catch { }
        try
        {
            var primary = DisplayArea.Primary;
            if (primary != null && primary.WorkArea.Width > 200 && primary.WorkArea.Height > 200)
                return primary.WorkArea;
        }
        catch { }
        if (CoreRuntime.TryGetMonitorBoundsForPoint(
                cursor.X, cursor.Y, minSize: 200, defaultToNearest: true,
                out int wx, out int wy, out int ww, out int wh,
                out _, out _, out _, out _))
            return new RectInt32(wx, wy, ww, wh);
        return new RectInt32(0, 0, 1920, 1080);
    }

    void PositionOverlay()
    {
        var area = ResolveTargetWorkArea();

        if (!App.Testing && !IsVisible)
        {
            try { window.AppWindow.Move(new PointInt32(area.X + 8, area.Y + 8)); } catch { }
        }

        double scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
        int w = Math.Min(area.Width - 16, (int)Math.Ceiling(HudWidthDip * scale));
        int h = Math.Min(area.Height - 16, (int)Math.Ceiling(HudHeightDip * scale));
        int margin = (int)Math.Round(EdgeMarginDip * scale);
        int lift = (int)Math.Round(BottomLiftDip * scale);
        var (x, y) = OverlayPlacement.Compute(area, w, h, position, margin, lift);

        var rect = new RectInt32(
            App.Testing ? -22000 : x,
            App.Testing ? -22000 : y,
            w,
            h);
        if (App.Testing)
            window.AppWindow.MoveAndResize(rect);
        else
            try { window.AppWindow.MoveAndResize(rect); } catch { }
    }

    void PlayEntrance()
    {
        if (!shellBorder.IsLoaded || !SafeAnimationsEnabled()) return;
        if (!CompositionMotion.TryEnableTranslation(shellBorder, out var visual)) return;
        try
        {
            var compositor = visual.Compositor;

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0.0f, 0.0f);
            fade.InsertKeyFrame(1.0f, 1.0f);
            fade.Duration = TimeSpan.FromMilliseconds(150);
            visual.StartAnimation("Opacity", fade);

            float startY = position is OverlayPosition.TopLeft or OverlayPosition.TopCenter or OverlayPosition.TopRight ? -8f
                : position == OverlayPosition.Center ? 0f
                : 10f;
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0.0f, new Vector3(0f, startY, 0f));
            slide.InsertKeyFrame(1.0f, Vector3.Zero,
                compositor.CreateCubicBezierEasingFunction(new Vector2(0.18f, 0.9f), new Vector2(0.24f, 1f)));
            slide.Duration = TimeSpan.FromMilliseconds(180);
            visual.StartAnimation("Translation", slide);
        }
        catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        hideTimer.Stop();
        IsVisible = false;
        backdrop.Dispose();
        try { window.Close(); } catch { }
    }
}
