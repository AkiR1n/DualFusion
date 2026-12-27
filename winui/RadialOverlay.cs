using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace DualFusion;

internal sealed partial class RadialOverlay : IDisposable
{
    const int WindowWidthDip = 528;
    const int WindowHeightDip = 364;
    const double WheelSize = 328;
    const double WheelCenter = 164;
    const double SectorInnerRadius = 70;
    const double SectorOuterRadius = 142;
    const double SectorPopOut = 7.5;
    const double SectorParallelHalfGap = 3.2;
    const double SectorCornerRadius = 10.5;
    const double SectorGlyphRadius = 107;
    const double HubRadius = 60;
    const double HubDiameter = HubRadius * 2;
    const double MeterSliderHeight = 196;
    const int GamepadIdleTimeoutMs = 12000;

    const int GwlExStyle = -20;
    const nint WsExTopmost = 0x00000008;
    const nint WsExToolWindow = 0x00000080;
    const nint WsExNoActivate = 0x08000000;
    const uint WmMouseActivate = 0x0021;
    const uint WmDpiChanged = 0x02E0;
    const nint MaNoActivate = 3;
    const int SwHide = 0;
    const int SwShowNoActivate = 4;
    const uint SwpNoSize = 0x0001;
    const uint SwpNoMove = 0x0002;
    const uint SwpNoActivate = 0x0010;
    const uint SwpFrameChanged = 0x0020;
    const uint SwpShowWindow = 0x0040;

    static readonly double[] FourModeAngles = [-90, 0, 90, 180];
    static readonly double[] FiveModeAngles = [-90, -18, 54, 126, 198];
    static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    static readonly UISettings UiSettings = new();

    delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorPos(out PointInt32 point);

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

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

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);

    [DllImport("comctl32.dll")]
    static extern nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);

    enum PsSymbol { Triangle, Square, Circle, Cross }

    sealed partial class WheelHitOverlay : Grid
    {
        internal WheelHitOverlay(double size)
        {
            Width = size;
            Height = size;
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

    sealed class ModeNode
    {
        internal required OutputMode Mode { get; init; }
        internal required double AngleDeg { get; init; }
        internal required Canvas Layer { get; init; }
        internal required XamlPath SectorPath { get; init; }
        internal required XamlPath GlyphFill { get; init; }
        internal required XamlPath GlyphStroke { get; init; }
        internal required ScaleTransform GlyphScale { get; init; }
        internal bool Popped { get; set; }
    }

    sealed class FaceActionButton
    {
        internal required Button Button { get; init; }
        internal required XamlPath SymbolPath { get; init; }
        internal required TextBlock Caption { get; init; }
        internal required SolidColorBrush HoverBg { get; init; }
        internal required SolidColorBrush HoverBorder { get; init; }
        internal required SolidColorBrush PressedBg { get; init; }
    }

    readonly Window window;
    readonly nint hwnd;
    readonly SubclassProc subclassProc;
    readonly bool subclassed;
    readonly GlassBackdrop backdrop;
    readonly Border shellBorder;
    readonly Border bloomLayer;
    readonly Grid rootGrid;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer drainTimer;

    // Left column: native WinUI vertical Slider (always tied to committed mode, never preview)
    readonly FontIcon meterIcon;
    readonly Slider meterSlider;
    readonly TextBlock meterReadout;
    readonly StackPanel leftColumn;
    bool syncingSlider;

    // Center column: Scheme A Segmented Donut Sectors Wheel (Tactile Jewel ceramic slices + sleek hub arc)
    readonly Canvas wheelCanvas;
    readonly Canvas sectorsHost;
    readonly Border coreBorder;
    readonly Ellipse coreAccentDot;
    readonly TextBlock coreModeName;
    readonly TextBlock coreSubCaption;
    readonly XamlPath hubDirectionArc;
    readonly WheelHitOverlay wheelHitOverlay;
    readonly List<ModeNode> modeNodes = new();
    OutputMode[] activeModes = [];
    OutputMode? pressedSectorMode;

    // Right column: R1 bumper cap + spacious PlayStation diamond (△ Pause, □ HidHide, ○ Exit, × Save)
    readonly Button remapBtn;
    readonly TextBlock remapTag, remapCaption;
    readonly FaceActionButton pauseAction, hidHideAction, exitAction, saveGameAction;

    // Bottom-right colored battery icon + percentage indicator (inside right column footer)
    readonly StackPanel batteryRow;
    readonly Border batteryShell;
    readonly Border batteryNub;
    readonly Border batteryFill;
    readonly ScaleTransform batteryScale;
    readonly FontIcon batteryBolt;
    readonly TextBlock batteryText;

    // Local test reducer (used by --smoke synthetic feed)
    readonly RadialReducer testReducer = new();
    readonly List<RadialAction> drainBuffer = new(16);
    RadialReducer? boundReducer;

    // State
    bool dark;
    GlassLevel level;
    OverlayPosition position = OverlayPosition.Center;
    Color accentColor;
    string model = "";
    bool bluetoothMode;
    string profileName = "";
    OutputMode currentMode = OutputMode.Direct;
    OutputMode previewMode = OutputMode.Direct;
    bool paused;
    bool waiting;
    bool managed;
    int intensity = 80; // -1 allowed in Direct mode ("保持")
    int battery = -1;
    bool charging;
    bool gamepadMode;
    bool stickArmed = true;
    long activeEpoch;
    long openedAt;
    long lastActivityAt;
    nint anchorForegroundHwnd;
    bool pendingEntrance;
    bool disposed;

    internal nint Hwnd => hwnd;
    internal bool IsOpen { get; private set; }
    internal OverlayPosition Position => position;
    internal bool OpenedByGamepad => gamepadMode;
    internal long ActiveEpoch => activeEpoch;
    internal OutputMode PreviewMode => previewMode;
    internal bool StickArmed => stickArmed;
    internal nint AnchorForegroundHwnd => anchorForegroundHwnd;
    internal FrameworkElement VisualRoot => shellBorder;

    internal event Action<long, OutputMode>? ModeChosen;
    internal event Action<long, int>? IntensityChanged;
    internal event Action<long>? PauseToggled;
    internal event Action<long>? HidHideToggled;
    internal event Action<long, OutputMode>? SaveGameProfileRequested;
    internal event Action<long>? OpenMappingRequested;
    internal event Action<long>? Closed;

    internal RadialOverlay(bool dark = true, GlassLevel level = GlassLevel.Ultra, Color? accent = null)
    {
        this.dark = dark;
        this.level = level;
        this.accentColor = accent ?? ResolveDefaultAccent();

        window = new Window { Title = L.T("DualFusion · 快捷轮盘", "DualFusion · Radial Menu") };
        hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

        subclassProc = HandleWindowMessage;
        subclassed = hwnd != 0 && SetWindowSubclass(hwnd, subclassProc, 2, 0);

        var appWindow = window.AppWindow;
        try { appWindow.IsShownInSwitchers = false; } catch (NotImplementedException) { }

        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }

        appWindow.Closing += (_, e) =>
        {
            if (disposed) return;
            e.Cancel = true;
            Close();
        };

        window.Activated += (_, e) =>
        {
            if (App.Testing) return;
            try
            {
                if (!disposed && IsOpen && !gamepadMode &&
                    e.WindowActivationState == WindowActivationState.Deactivated &&
                    Environment.TickCount64 - openedAt > 200)
                {
                    Close();
                }
            }
            catch (Exception ex)
            {
                Log.Write("轮盘窗口失焦处理异常：" + ex.Message);
                App.NotifyUiException(ex, "RadialActivated", alreadyLogged: true);
            }
        };

        backdrop = new GlassBackdrop(window, GlassRole.Radial, dark, level);
        GlassBackdrop.ApplyChrome(hwnd, dark);

        // --- Left column: native WinUI Vertical Slider ---
        meterIcon = new FontIcon
        {
            Glyph = "\uE877",
            FontFamily = IconFont,
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        meterSlider = new Slider
        {
            Orientation = Orientation.Vertical,
            Height = MeterSliderHeight,
            Minimum = 0,
            Maximum = 100,
            Value = intensity,
            StepFrequency = 1,
            SmallChange = 5,
            LargeChange = 10,
            IsThumbToolTipEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(meterSlider, L.T("音量 / 震动强度", "Volume / Rumble Intensity"));
        ToolTipService.SetToolTip(meterSlider, L.T("拖动或滚轮调节震动 / 音量强度（左摇杆上下）", "Drag or scroll to adjust volume / rumble (Left Stick Up/Down)"));
        meterSlider.ValueChanged += OnMeterSliderValueChanged;
        meterSlider.PointerWheelChanged += (_, e) =>
        {
            if (gamepadMode || currentMode == OutputMode.Keyboard) return;
            int delta = e.GetCurrentPoint(meterSlider).Properties.MouseWheelDelta;
            if (delta == 0) return;
            e.Handled = true;
            AdjustIntensity(delta > 0 ? 5 : -5);
        };

        meterReadout = new TextBlock
        {
            Text = "80%",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        leftColumn = new StackPanel
        {
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { meterIcon, meterSlider, meterReadout }
        };

        // --- Center column: Scheme A Segmented Donut Sectors Wheel ---
        wheelCanvas = new Canvas
        {
            Width = WheelSize,
            Height = WheelSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        sectorsHost = new Canvas
        {
            Width = WheelSize,
            Height = WheelSize,
            UseLayoutRounding = false,
            IsHitTestVisible = false
        };
        wheelCanvas.Children.Add(sectorsHost);

        coreAccentDot = new Ellipse
        {
            Width = 9,
            Height = 9,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
            IsHitTestVisible = false
        };
        coreModeName = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        coreSubCaption = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.62,
            MaxWidth = 102,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        coreBorder = new Border
        {
            Width = HubDiameter,
            Height = HubDiameter,
            CornerRadius = new CornerRadius(HubRadius),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                Spacing = 3,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { coreAccentDot, coreModeName, coreSubCaption }
            }
        };
        Canvas.SetLeft(coreBorder, WheelCenter - HubRadius);
        Canvas.SetTop(coreBorder, WheelCenter - HubRadius);
        wheelCanvas.Children.Add(coreBorder);

        hubDirectionArc = new XamlPath
        {
            Width = WheelSize,
            Height = WheelSize,
            Stretch = Stretch.None,
            Fill = null,
            StrokeThickness = 3.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        wheelCanvas.Children.Add(hubDirectionArc);

        wheelHitOverlay = new WheelHitOverlay(WheelSize);
        wheelHitOverlay.PointerMoved += OnWheelPointerMoved;
        wheelHitOverlay.PointerExited += OnWheelPointerExited;
        wheelHitOverlay.PointerPressed += OnWheelPointerPressed;
        wheelHitOverlay.PointerReleased += OnWheelPointerReleased;
        wheelHitOverlay.PointerCaptureLost += (_, _) => pressedSectorMode = null;
        wheelHitOverlay.PointerWheelChanged += OnWheelPointerWheelChanged;
        wheelCanvas.Children.Add(wheelHitOverlay);

        RebuildWheelNodes(ProtocolTheme.StandardModes);

        // --- Right column: R1 Bumper Pill + Spacious PlayStation Diamond (△ □ ○ ×) ---
        remapTag = new TextBlock
        {
            Text = "R1",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        remapCaption = new TextBlock
        {
            Text = L.T("改键", "Keys"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.88,
            VerticalAlignment = VerticalAlignment.Center
        };
        remapBtn = new Button
        {
            Width = 96,
            Height = 32,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { remapTag, remapCaption }
            }
        };
        AutomationProperties.SetName(remapBtn, L.T("按键映射配置 (R1)", "Button Mappings (R1)"));
        ToolTipService.SetToolTip(remapBtn, L.T("按键映射配置 (R1)", "Button Mappings (R1)"));
        remapBtn.Click += (_, _) =>
        {
            if (gamepadMode || currentMode == OutputMode.Direct) return;
            long closing = activeEpoch;
            HideInternal();
            OpenMappingRequested?.Invoke(closing);
            Closed?.Invoke(closing);
        };

        var bumperSlot = new Grid
        {
            Height = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { remapBtn }
        };

        pauseAction = CreateFaceActionButton(PsSymbol.Triangle, L.T("暂停", "Pause"), L.T("暂停 / 恢复 (△)", "Pause / Resume (△)"),
            () => { if (!gamepadMode) PauseToggled?.Invoke(activeEpoch); });
        hidHideAction = CreateFaceActionButton(PsSymbol.Square, L.T("隐藏", "Hide"), L.T("HidHide 隐藏实体手柄 (□)", "Toggle HidHide cloaking (□)"),
            () => { if (!gamepadMode && !paused && !waiting && currentMode is not (OutputMode.Direct or OutputMode.Keyboard)) HidHideToggled?.Invoke(activeEpoch); });
        exitAction = CreateFaceActionButton(PsSymbol.Circle, L.T("退出", "Exit"), L.T("关闭轮盘 (○)", "Close Radial Menu (○)"),
            () => { if (!gamepadMode) Close(); });
        saveGameAction = CreateFaceActionButton(PsSymbol.Cross, L.T("方案", "Save"), L.T("为当前游戏保存当前方案 (×)", "Save profile for current game (×)"),
            () => { if (!gamepadMode) SaveGameProfileRequested?.Invoke(activeEpoch, previewMode); });

        // Authentic PlayStation diamond geometry: 44x44 buttons inside 110x128 canvas (zero overlap, 7+ DIP breathing gap)
        var diamondCanvas = new Canvas
        {
            Width = 110,
            Height = 128,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Canvas.SetLeft(pauseAction.Button, 33);    Canvas.SetTop(pauseAction.Button, 0);
        Canvas.SetLeft(hidHideAction.Button, 0);   Canvas.SetTop(hidHideAction.Button, 42);
        Canvas.SetLeft(exitAction.Button, 66);     Canvas.SetTop(exitAction.Button, 42);
        Canvas.SetLeft(saveGameAction.Button, 33); Canvas.SetTop(saveGameAction.Button, 84);
        diamondCanvas.Children.Add(pauseAction.Button);
        diamondCanvas.Children.Add(hidHideAction.Button);
        diamondCanvas.Children.Add(exitAction.Button);
        diamondCanvas.Children.Add(saveGameAction.Button);

        // Colored vector battery icon (approximate fill + positive nub + charging bolt) + percentage,
        // placed in a 36 DIP slot symmetrically mirroring the 36 DIP R1 bumper slot above the diamond
        // so the PlayStation diamond sits on the exact horizontal centerline of the main wheel.
        batteryScale = new ScaleTransform { ScaleX = 0, ScaleY = 1 };
        batteryFill = new Border
        {
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = batteryScale
        };
        batteryShell = new Border
        {
            Width = 24,
            Height = 12,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1.35),
            Padding = new Thickness(1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = batteryFill
        };
        batteryNub = new Border
        {
            Width = 2,
            Height = 5.5,
            CornerRadius = new CornerRadius(0, 1, 1, 0),
            Margin = new Thickness(1, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var batteryGlyph = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { batteryShell, batteryNub }
        };
        batteryBolt = new FontIcon
        {
            FontFamily = IconFont,
            Glyph = "\uE945",
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        batteryText = new TextBlock
        {
            Text = "",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        batteryRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Children = { batteryGlyph, batteryBolt, batteryText }
        };

        var batterySlot = new Grid
        {
            Height = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { batteryRow }
        };

        var rightColumn = new StackPanel
        {
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { bumperSlot, diamondCanvas, batterySlot }
        };

        var mainColumns = new Grid();
        mainColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        mainColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });

        Grid.SetColumn(leftColumn, 0);
        Grid.SetColumn(wheelCanvas, 1);
        Grid.SetColumn(rightColumn, 2);
        mainColumns.Children.Add(leftColumn);
        mainColumns.Children.Add(wheelCanvas);
        mainColumns.Children.Add(rightColumn);

        rootGrid = new Grid
        {
            Padding = new Thickness(12, 14, 12, 14),
            IsTabStop = true,
            Children = { mainColumns }
        };

        rootGrid.PreviewKeyDown += OnKeyDown;

        var corner = GlassBackdrop.WindowCornerRadius(8);
        bloomLayer = new Border
        {
            CornerRadius = corner,
            IsHitTestVisible = false
        };

        shellBorder = new Border
        {
            CornerRadius = corner,
            BorderThickness = new Thickness(0),
            RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light,
            Child = new Grid { Children = { bloomLayer, rootGrid } }
        };
        shellBorder.Loaded += (_, _) =>
        {
            if (App.Testing) return;
            try
            {
                if (pendingEntrance && IsOpen)
                {
                    pendingEntrance = false;
                    PlayEntrance();
                }
            }
            catch { ResetVisualTransform(); }
        };

        Dashboard.ApplyAccentResources(shellBorder.Resources, accentColor, dark);
        window.Content = shellBorder;

        drainTimer = window.DispatcherQueue.CreateTimer();
        drainTimer.Interval = TimeSpan.FromMilliseconds(16);
        drainTimer.Tick += (_, _) =>
        {
            if (App.Testing) { DrainBoundReducer(); return; }
            try { DrainBoundReducer(); }
            catch (Exception ex)
            {
                Log.Write("轮盘定时器刷新异常：" + ex.Message);
                App.NotifyUiException(ex, "RadialDrainTimer", alreadyLogged: true);
            }
        };

        RefreshVisuals();
    }

    static bool SafeAnimationsEnabled()
    {
        try { return UiSettings.AnimationsEnabled; }
        catch { return false; }
    }

    static Color ResolveDefaultAccent()
    {
        try { return UiSettings.GetColorValue(UIColorType.Accent); }
        catch { return ProtocolTheme.DS5Light; }
    }

    nint HandleWindowMessage(nint h, uint msg, nint w, nint l, nuint id, nuint data)
    {
        if (msg == WmMouseActivate && gamepadMode)
            return MaNoActivate;
        if (msg == WmDpiChanged && !disposed && IsOpen)
        {
            window.DispatcherQueue.TryEnqueue(() =>
            {
                if (disposed || !IsOpen) return;
                try { PositionOverlay(anchorForegroundHwnd); }
                catch (Exception ex)
                {
                    Log.Write("轮盘 DPI 变更重定位异常：" + ex.Message);
                    App.NotifyUiException(ex, "RadialDpiChanged", alreadyLogged: true);
                }
            });
        }
        return DefSubclassProc(h, msg, w, l);
    }

    void ApplyExStyles(bool noActivate)
    {
        if (hwnd == 0) return;
        try
        {
            nint style = GetWindowLongPtrW(hwnd, GwlExStyle);
            nint next = (style | WsExTopmost | WsExToolWindow) & ~WsExNoActivate;
            if (noActivate) next |= WsExNoActivate;
            SetWindowLongPtrW(hwnd, GwlExStyle, next);
            SetWindowPos(hwnd, new nint(-1), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged);
        }
        catch { }
    }

    static FaceActionButton CreateFaceActionButton(PsSymbol symbol, string captionText, string tooltip, Action onClick)
    {
        var symbolPath = new XamlPath
        {
            Width = 18,
            Height = 18,
            Stretch = Stretch.None,
            StrokeThickness = 2.35,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = BuildPsSymbolGeometry(symbol),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var caption = new TextBlock
        {
            Text = captionText,
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.80,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 0)
        };

        var hoverBg = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255));
        var hoverBorder = new SolidColorBrush(Color.FromArgb(145, 255, 255, 255));
        var pressedBg = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255));

        var btn = new Button
        {
            Width = 44,
            Height = 44,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Spacing = 1,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { symbolPath, caption }
            }
        };
        btn.Resources["ButtonBackgroundPointerOver"] = hoverBg;
        btn.Resources["ButtonBorderBrushPointerOver"] = hoverBorder;
        btn.Resources["ButtonBackgroundPressed"] = pressedBg;
        btn.Resources["ButtonBorderBrushPressed"] = hoverBorder;

        AutomationProperties.SetName(btn, tooltip);
        ToolTipService.SetToolTip(btn, tooltip);
        btn.Click += (_, _) => onClick();

        return new FaceActionButton
        {
            Button = btn,
            SymbolPath = symbolPath,
            Caption = caption,
            HoverBg = hoverBg,
            HoverBorder = hoverBorder,
            PressedBg = pressedBg
        };
    }

    static PathGeometry BuildPsSymbolGeometry(PsSymbol symbol)
    {
        var geo = new PathGeometry();
        switch (symbol)
        {
            case PsSymbol.Triangle:
            {
                var fig = new PathFigure { StartPoint = new Point(9.0, 2.2), IsClosed = true, IsFilled = false };
                fig.Segments.Add(new LineSegment { Point = new Point(15.6, 14.8) });
                fig.Segments.Add(new LineSegment { Point = new Point(2.4, 14.8) });
                geo.Figures.Add(fig);
                break;
            }
            case PsSymbol.Square:
            {
                var fig = new PathFigure { StartPoint = new Point(3.0, 3.0), IsClosed = true, IsFilled = false };
                fig.Segments.Add(new LineSegment { Point = new Point(15.0, 3.0) });
                fig.Segments.Add(new LineSegment { Point = new Point(15.0, 15.0) });
                fig.Segments.Add(new LineSegment { Point = new Point(3.0, 15.0) });
                geo.Figures.Add(fig);
                break;
            }
            case PsSymbol.Circle:
                return OrbGeometry.FullCircle(9.0, 9.0, 6.4, filled: false);
            case PsSymbol.Cross:
                return OrbGeometry.Cross(9.0, 9.0, 5.6);
        }
        return geo;
    }

    internal void SetPosition(OverlayPosition next)
    {
        if (position == next) return;
        position = next;
        if (!disposed && IsOpen) PositionOverlay(anchorForegroundHwnd);
    }

    internal void SetTheme(bool dark, GlassLevel level, Color? accent = null)
    {
        this.dark = dark;
        this.level = level;
        if (accent.HasValue) accentColor = accent.Value;
        if (disposed) return;

        backdrop.Apply(dark, level);
        shellBorder.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        Dashboard.ApplyAccentResources(shellBorder.Resources, accentColor, dark);
        RefreshVisuals();
    }

    internal void ApplyLanguage()
    {
        if (disposed) return;
        window.Title = L.T("DualFusion · 快捷轮盘", "DualFusion · Radial Menu");
        AutomationProperties.SetName(meterSlider, L.T("音量 / 震动强度", "Volume / Rumble Intensity"));
        ToolTipService.SetToolTip(meterSlider, L.T("拖动或滚轮调节震动 / 音量强度（左摇杆上下）", "Drag or scroll to adjust volume / rumble (Left Stick Up/Down)"));
        remapCaption.Text = L.T("改键", "Keys");
        AutomationProperties.SetName(remapBtn, L.T("按键映射配置 (R1)", "Button Mappings (R1)"));
        ToolTipService.SetToolTip(remapBtn, L.T("按键映射配置 (R1)", "Button Mappings (R1)"));
        AutomationProperties.SetName(pauseAction.Button, L.T("暂停 / 恢复 (△)", "Pause / Resume (△)"));
        ToolTipService.SetToolTip(pauseAction.Button, L.T("暂停 / 恢复 (△)", "Pause / Resume (△)"));
        hidHideAction.Caption.Text = L.T("隐藏", "Hide");
        AutomationProperties.SetName(hidHideAction.Button, L.T("HidHide 隐藏实体手柄 (□)", "Toggle HidHide cloaking (□)"));
        ToolTipService.SetToolTip(hidHideAction.Button, L.T("HidHide 隐藏实体手柄 (□)", "Toggle HidHide cloaking (□)"));
        exitAction.Caption.Text = L.T("退出", "Exit");
        AutomationProperties.SetName(exitAction.Button, L.T("关闭轮盘 (○)", "Close Radial Menu (○)"));
        ToolTipService.SetToolTip(exitAction.Button, L.T("关闭轮盘 (○)", "Close Radial Menu (○)"));
        saveGameAction.Caption.Text = L.T("方案", "Save");
        AutomationProperties.SetName(saveGameAction.Button, L.T("为当前游戏保存当前方案 (×)", "Save profile for current game (×)"));
        ToolTipService.SetToolTip(saveGameAction.Button, L.T("为当前游戏保存当前方案 (×)", "Save profile for current game (×)"));
        RefreshVisuals();
    }

    internal void SyncState(
        string? model,
        OutputMode currentMode,
        string? profileName,
        bool paused,
        bool waiting,
        bool managed,
        int intensity,
        int battery = -1,
        bool charging = false,
        bool bluetooth = false)
    {
        string nextModel = model ?? "";
        string nextProfile = string.IsNullOrWhiteSpace(profileName) ? "" : profileName;
        int nextIntensity = currentMode == OutputMode.Direct ? Math.Clamp(intensity, -1, 100) : Math.Clamp(intensity, 0, 100);
        int nextBattery = battery < 0 ? -1 : Math.Clamp(battery, 0, 100);
        bool transportFlipped = this.bluetoothMode != bluetooth;
        OutputMode nextPreview = (IsOpen && !transportFlipped) ? previewMode : currentMode;

        if (this.model == nextModel &&
            this.currentMode == currentMode &&
            this.previewMode == nextPreview &&
            this.profileName == nextProfile &&
            this.paused == paused &&
            this.waiting == waiting &&
            this.managed == managed &&
            this.intensity == nextIntensity &&
            this.battery == nextBattery &&
            this.charging == charging &&
            !transportFlipped)
        {
            return;
        }

        this.model = nextModel;
        this.bluetoothMode = bluetooth;
        this.currentMode = currentMode;
        this.previewMode = nextPreview;
        this.profileName = nextProfile;
        this.paused = paused;
        this.waiting = waiting;
        this.managed = managed;
        this.intensity = nextIntensity;
        this.battery = nextBattery;
        this.charging = charging;

        if (transportFlipped) boundReducer?.SyncPreview(activeEpoch, nextPreview);
        boundReducer?.SyncIntensity(nextIntensity < 0 ? 100 : nextIntensity, currentMode != OutputMode.Keyboard);
        RefreshVisuals();
    }

    internal void Open(
        string? model,
        OutputMode currentMode,
        string? profileName,
        bool paused,
        bool waiting,
        bool managed,
        int intensity,
        bool fromGamepad = false,
        long epoch = 0,
        RadialReducer? reducer = null,
        nint foregroundHwnd = 0,
        bool bluetooth = false,
        int battery = -1,
        bool charging = false)
    {
        if (disposed) return;

        long now = Environment.TickCount64;
        activeEpoch = epoch;
        gamepadMode = fromGamepad;
        boundReducer = reducer;
        anchorForegroundHwnd = fromGamepad ? (foregroundHwnd != 0 ? foregroundHwnd : GetForegroundWindow()) : 0;
        openedAt = now;
        lastActivityAt = now;
        stickArmed = !fromGamepad;

        this.model = model ?? "";
        this.bluetoothMode = bluetooth;
        this.currentMode = currentMode;
        this.previewMode = currentMode;
        this.profileName = string.IsNullOrWhiteSpace(profileName) ? "" : profileName;
        this.paused = paused;
        this.waiting = waiting;
        this.managed = managed;
        this.intensity = currentMode == OutputMode.Direct ? Math.Clamp(intensity, -1, 100) : Math.Clamp(intensity, 0, 100);
        this.battery = battery < 0 ? -1 : Math.Clamp(battery, 0, 100);
        this.charging = charging;

        if (reducer == null)
        {
            var modes = ProtocolTheme.ModesFor(this.model, this.currentMode, this.bluetoothMode);
            testReducer.Begin(epoch, modes, this.currentMode, this.intensity < 0 ? 100 : this.intensity,
                this.currentMode != OutputMode.Keyboard, 0, now);
        }

        rootGrid.IsHitTestVisible = !fromGamepad;

        RefreshVisuals();
        ApplyExStyles(noActivate: fromGamepad);
        GlassBackdrop.ApplyChrome(hwnd, dark, GlassBackdrop.IsHighContrast(), round: true);
        PositionOverlay(anchorForegroundHwnd);

        IsOpen = true;
        pendingEntrance = false;

        if (App.Testing)
        {
            window.AppWindow.Show(false);
            ResetVisualTransform();
            return;
        }

        if (fromGamepad)
        {
            // WinUI 3 requires AppWindow.Show(false) (not raw Win32 ShowWindow) to initialize
            // the XAML Island / Composition visual root on cold start without stealing game focus.
            window.AppWindow.Show(false);
            ApplyExStyles(noActivate: true);
            GlassBackdrop.ApplyChrome(hwnd, dark, GlassBackdrop.IsHighContrast(), round: true);
            SetWindowPos(hwnd, new nint(-1), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow | SwpFrameChanged);
        }
        else
        {
            window.AppWindow.Show(true);
            window.Activate();
            Shell.SetForegroundWindow(hwnd);
            rootGrid.Focus(FocusState.Programmatic);
        }

        if (shellBorder.IsLoaded) PlayEntrance();
        else pendingEntrance = true;

        drainTimer.Start();
    }

    internal void WakeFromReducer()
    {
        if (!IsOpen || disposed) return;
        DrainBoundReducer();
    }

    void DrainBoundReducer()
    {
        if (!IsOpen || disposed) return;

        var source = boundReducer;
        if (source != null)
        {
            drainBuffer.Clear();
            var snap = source.Drain(drainBuffer);
            if (snap.Epoch == activeEpoch)
            {
                ApplySnapshotAndActions(snap, drainBuffer);
            }
        }

        if (IsOpen && gamepadMode && !App.Testing &&
            Environment.TickCount64 - lastActivityAt >= GamepadIdleTimeoutMs)
        {
            Close();
        }
    }

    void ApplySnapshotAndActions(RadialVisualSnapshot snap, List<RadialAction> actions)
    {
        bool visualDirty = false;
        if (snap.PreviewMode != previewMode)
        {
            previewMode = snap.PreviewMode;
            visualDirty = true;
        }
        if (snap.StickArmed != stickArmed)
        {
            stickArmed = snap.StickArmed;
            visualDirty = true;
        }
        if (snap.LastActivityMs > lastActivityAt)
            lastActivityAt = snap.LastActivityMs;

        if (visualDirty) RefreshVisuals();

        for (int i = 0; i < actions.Count; i++)
        {
            var act = actions[i];
            if (act.Epoch != activeEpoch) continue;
            switch (act.Kind)
            {
                case RadialActionKind.Cancel:
                    Close();
                    return;
                case RadialActionKind.Confirm:
                    ConfirmMode(act.Mode);
                    return;
                case RadialActionKind.TogglePause:
                    PauseToggled?.Invoke(activeEpoch);
                    break;
                case RadialActionKind.ToggleHidHide:
                    if (!paused && !waiting && currentMode is not (OutputMode.Direct or OutputMode.Keyboard))
                        HidHideToggled?.Invoke(activeEpoch);
                    break;
                case RadialActionKind.SaveGameProfile:
                    SaveGameProfileRequested?.Invoke(activeEpoch, act.Mode);
                    break;
                case RadialActionKind.OpenMapping:
                    if (!paused && currentMode != OutputMode.Direct)
                    {
                        long closingEpoch = activeEpoch;
                        HideInternal();
                        OpenMappingRequested?.Invoke(closingEpoch);
                        Closed?.Invoke(closingEpoch);
                        return;
                    }
                    break;
                case RadialActionKind.SetIntensity:
                    if (currentMode != OutputMode.Keyboard)
                    {
                        intensity = act.Intensity;
                        UpdateMeterVisual();
                        IntensityChanged?.Invoke(activeEpoch, intensity);
                    }
                    break;
            }
        }
    }

    internal void FeedGamepad(Frame frame, long? nowMs = null)
    {
        if (!IsOpen || disposed) return;
        var source = boundReducer ?? testReducer;
        source.Feed(frame, nowMs ?? Environment.TickCount64, out _);
        drainBuffer.Clear();
        var snap = source.Drain(drainBuffer);
        ApplySnapshotAndActions(snap, drainBuffer);
    }

    internal void Close(long? expectedEpoch = null)
    {
        if (disposed || !IsOpen) return;
        if (expectedEpoch.HasValue && expectedEpoch.Value != 0 && expectedEpoch.Value != activeEpoch) return;
        long closingEpoch = activeEpoch;
        HideInternal();
        Closed?.Invoke(closingEpoch);
    }

    void HideInternal()
    {
        IsOpen = false;
        pendingEntrance = false;
        pressedSectorMode = null;
        wheelHitOverlay.SetHandCursor(false);
        boundReducer = null;
        drainTimer.Stop();
        ResetVisualTransform();
        try
        {
            window.AppWindow.Hide();
        }
        catch
        {
            try { ShowWindow(hwnd, SwHide); } catch { }
        }
    }

    void ResetVisualTransform()
    {
        if (!CompositionMotion.TryGetVisual(shellBorder, out var v)) return;
        try
        {
            v.StopAnimation("Scale");
            v.StopAnimation("Opacity");
            v.Scale = Vector3.One;
            v.Opacity = 1f;
        }
        catch { }
    }

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsOpen || gamepadMode) return;
        switch (e.Key)
        {
            case VirtualKey.Right:
            case VirtualKey.D:
            case VirtualKey.Down:
            case VirtualKey.S:
                e.Handled = true;
                StepPreview(+1);
                break;

            case VirtualKey.Left:
            case VirtualKey.A:
            case VirtualKey.Up:
            case VirtualKey.W:
                e.Handled = true;
                StepPreview(-1);
                break;

            case VirtualKey.Enter:
            case VirtualKey.Space:
                e.Handled = true;
                ConfirmMode(previewMode);
                break;

            case VirtualKey.Q:
                if (currentMode != OutputMode.Keyboard)
                {
                    e.Handled = true;
                    AdjustIntensity(-5);
                }
                break;

            case VirtualKey.E:
                if (currentMode != OutputMode.Keyboard)
                {
                    e.Handled = true;
                    AdjustIntensity(+5);
                }
                break;

            case VirtualKey.Escape:
                e.Handled = true;
                Close();
                break;
        }
    }

    void OnMeterSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (syncingSlider || gamepadMode || currentMode == OutputMode.Keyboard) return;
        int next = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        if (next == intensity) return;
        intensity = next;
        boundReducer?.SyncIntensity(intensity, currentMode != OutputMode.Keyboard);
        meterReadout.Text = intensity + "%";
        IntensityChanged?.Invoke(activeEpoch, intensity);
    }

    void AdjustIntensity(int delta)
    {
        if (currentMode == OutputMode.Keyboard) return;
        int baseVal = intensity < 0 ? 100 : intensity;
        int next = Math.Clamp(baseVal + delta, 0, 100);
        if (next == intensity) return;
        intensity = next;
        boundReducer?.SyncIntensity(intensity, currentMode != OutputMode.Keyboard);
        UpdateMeterVisual();
        IntensityChanged?.Invoke(activeEpoch, intensity);
    }

    void SetPreview(OutputMode next)
    {
        if (previewMode == next) return;
        previewMode = next;
        boundReducer?.SyncPreview(activeEpoch, next);
        RefreshVisuals();
    }

    void RebuildWheelNodes(OutputMode[] modes)
    {
        if (ReferenceEquals(modes, activeModes)) return;
        sectorsHost.Children.Clear();
        modeNodes.Clear();
        activeModes = modes;

        double[] angles = modes.Length == 5 ? FiveModeAngles : FourModeAngles;
        double halfSectorDeg = 180.0 / modes.Length;

        for (int i = 0; i < modes.Length; i++)
        {
            OutputMode m = modes[i];
            double angle = angles[i];
            double rad = angle * Math.PI / 180.0;
            double gx = WheelCenter + SectorGlyphRadius * Math.Cos(rad);
            double gy = WheelCenter + SectorGlyphRadius * Math.Sin(rad);

            var sectorPath = new XamlPath
            {
                Width = WheelSize,
                Height = WheelSize,
                Stretch = Stretch.None,
                StrokeThickness = 1.1,
                Data = OrbGeometry.AnnularSector(
                    WheelCenter,
                    WheelCenter,
                    SectorInnerRadius,
                    SectorOuterRadius,
                    angle - halfSectorDeg,
                    angle + halfSectorDeg,
                    SectorCornerRadius,
                    SectorParallelHalfGap),
                IsHitTestVisible = false
            };

            var glyphScale = new ScaleTransform { ScaleX = 1.0, ScaleY = 1.0, CenterX = 17.0, CenterY = 17.0 };
            var glyphCanvas = new Canvas
            {
                Width = 34,
                Height = 34,
                UseLayoutRounding = false,
                RenderTransform = glyphScale,
                IsHitTestVisible = false
            };

            var glyphFill = new XamlPath
            {
                Width = 34,
                Height = 34,
                Stretch = Stretch.None,
                StrokeThickness = 0,
                Data = BuildNodeGlyphFill(m),
                IsHitTestVisible = false
            };
            var glyphStroke = new XamlPath
            {
                Width = 34,
                Height = 34,
                Stretch = Stretch.None,
                StrokeThickness = 2.75,
                StrokeLineJoin = PenLineJoin.Round,
                Data = BuildNodeGlyphStroke(m),
                IsHitTestVisible = false
            };
            glyphCanvas.Children.Add(glyphFill);
            glyphCanvas.Children.Add(glyphStroke);
            Canvas.SetLeft(glyphCanvas, gx - 17.0);
            Canvas.SetTop(glyphCanvas, gy - 17.0);

            var layer = new Canvas
            {
                Width = WheelSize,
                Height = WheelSize,
                UseLayoutRounding = false,
                IsHitTestVisible = false,
                Children = { sectorPath, glyphCanvas }
            };
            CompositionMotion.TryEnableTranslation(layer, out _);
            sectorsHost.Children.Add(layer);

            modeNodes.Add(new ModeNode
            {
                Mode = m,
                AngleDeg = angle,
                Layer = layer,
                SectorPath = sectorPath,
                GlyphFill = glyphFill,
                GlyphStroke = glyphStroke,
                GlyphScale = glyphScale
            });
        }
    }

    ModeNode? HitTestSector(Point pt)
    {
        if (modeNodes.Count == 0) return null;
        double dx = pt.X - WheelCenter;
        double dy = pt.Y - WheelCenter;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < SectorInnerRadius - 4.0 || dist > SectorOuterRadius + SectorPopOut + 8.0)
            return null;

        double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        ModeNode? best = null;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < modeNodes.Count; i++)
        {
            double diff = Math.Abs((((deg - modeNodes[i].AngleDeg) + 540.0) % 360.0) - 180.0);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = modeNodes[i];
            }
        }
        return best;
    }

    void OnWheelPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (gamepadMode) return;
        var hit = HitTestSector(e.GetCurrentPoint(wheelHitOverlay).Position);
        wheelHitOverlay.SetHandCursor(hit != null);
        if (hit != null) SetPreview(hit.Mode);
    }

    void OnWheelPointerExited(object sender, PointerRoutedEventArgs e)
    {
        wheelHitOverlay.SetHandCursor(false);
    }

    void OnWheelPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (gamepadMode) return;
        var pt = e.GetCurrentPoint(wheelHitOverlay);
        if (!pt.Properties.IsLeftButtonPressed) return;
        var hit = HitTestSector(pt.Position);
        if (hit == null) return;
        pressedSectorMode = hit.Mode;
        SetPreview(hit.Mode);
        wheelHitOverlay.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    void OnWheelPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (gamepadMode || !pressedSectorMode.HasValue) return;
        var started = pressedSectorMode.Value;
        pressedSectorMode = null;
        wheelHitOverlay.ReleasePointerCapture(e.Pointer);
        var hit = HitTestSector(e.GetCurrentPoint(wheelHitOverlay).Position);
        if (hit != null && hit.Mode == started)
        {
            e.Handled = true;
            ConfirmMode(started);
        }
    }

    void OnWheelPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (gamepadMode) return;
        int delta = e.GetCurrentPoint(wheelHitOverlay).Properties.MouseWheelDelta;
        if (delta == 0) return;
        e.Handled = true;
        StepPreview(delta > 0 ? -1 : +1);
    }

    void ApplySectorPop(ModeNode node, bool popped, bool immediate)
    {
        if (node.Popped == popped && !immediate) return;
        node.Popped = popped;

        double rad = node.AngleDeg * Math.PI / 180.0;
        var target = popped
            ? new Vector3((float)(SectorPopOut * Math.Cos(rad)), (float)(SectorPopOut * Math.Sin(rad)), 0f)
            : Vector3.Zero;

        if (!CompositionMotion.TryEnableTranslation(node.Layer, out var v)) return;
        try
        {
            if (immediate || App.Testing || !SafeAnimationsEnabled() || !node.Layer.IsLoaded)
            {
                v.StopAnimation("Translation");
                v.Properties.InsertVector3("Translation", target);
                return;
            }
            var c = v.Compositor;
            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
            var anim = c.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(1.0f, target, ease);
            anim.Duration = TimeSpan.FromMilliseconds(165);
            v.StartAnimation("Translation", anim);
        }
        catch { }
    }

    internal static PathGeometry? BuildNodeGlyphFill(OutputMode mode)
    {
        var origin = new Point(17.0, 17.0);
        if (mode == OutputMode.Direct)
        {
            // Target/concentric ring + center dot (◎) so Direct is unmistakable from DS4's hollow circle (○) by shape too!
            var geo = OrbGeometry.CircleBand(17.0, 17.0, 9.8, 6.7);
            var dot = OrbGeometry.FullCircle(17.0, 17.0, 3.3, filled: true);
            while (dot.Figures.Count > 0)
            {
                var f = dot.Figures[0];
                dot.Figures.RemoveAt(0);
                geo.Figures.Add(f);
            }
            return geo;
        }
        return OrbGeometry.OutputGlyphFill(mode, origin, isCore: false);
    }

    internal static PathGeometry? BuildNodeGlyphStroke(OutputMode mode) =>
        OrbGeometry.OutputGlyphStroke(mode, new Point(17.0, 17.0), isCore: false);

    void StepPreview(int delta)
    {
        if (activeModes.Length == 0) return;
        int idx = Array.IndexOf(activeModes, previewMode);
        if (idx < 0) idx = 0;
        int nextIdx = (idx + delta + activeModes.Length) % activeModes.Length;
        SetPreview(activeModes[nextIdx]);
    }

    // Commit choice BEFORE firing Closed so App still owns the captured radialTarget for foreground-only profiles!
    void ConfirmMode(OutputMode chosen)
    {
        if (!IsOpen) return;
        long closingEpoch = activeEpoch;
        currentMode = chosen;
        previewMode = chosen;
        HideInternal();
        ModeChosen?.Invoke(closingEpoch, chosen);
        Closed?.Invoke(closingEpoch);
    }

    void RefreshVisuals()
    {
        double scale = shellBorder.XamlRoot?.RasterizationScale ?? 1.0;
        bool hc = GlassBackdrop.IsHighContrast();
        var corner = GlassBackdrop.WindowCornerRadius(8);
        shellBorder.CornerRadius = corner;
        bloomLayer.CornerRadius = corner;
        shellBorder.Background = GlassBackdrop.WindowFallbackFill(dark, level, backdrop.Supported);
        shellBorder.BorderThickness = GlassBackdrop.WindowBorderThickness(hc, scale);
        shellBorder.BorderBrush = GlassBackdrop.WindowBorderBrush(dark, hc);

        Color previewColor = ProtocolTheme.OutputColor(previewMode, model, false, false, dark);
        Color previewText = ProtocolTheme.OutputTextColor(previewMode, model, false, false, dark);

        // Theme-harmonized ambient wash (zero forced blue cast!)
        bloomLayer.Background = GlassBackdrop.ThemeAmbientBloom(accentColor, dark, paused);

        var modes = ProtocolTheme.ModesFor(model, currentMode, bluetoothMode);
        if (!ReferenceEquals(modes, activeModes)) RebuildWheelNodes(modes);

        ModeNode? previewNode = modeNodes.Find(n => n.Mode == previewMode);
        if (previewNode != null)
        {
            hubDirectionArc.Visibility = Visibility.Visible;
            hubDirectionArc.Data = OrbGeometry.OpenArc(
                new Point(WheelCenter, WheelCenter),
                HubRadius,
                previewNode.AngleDeg - 20.0,
                40.0);
            hubDirectionArc.Stroke = new SolidColorBrush(previewColor);
        }
        else
        {
            hubDirectionArc.Visibility = Visibility.Collapsed;
        }

        // Center hub: clean neutral surface with accent dot + bold mode name + subtle game caption
        coreBorder.Background = new SolidColorBrush(dark
            ? Color.FromArgb(242, 29, 30, 33)
            : Color.FromArgb(246, 251, 251, 252));
        coreBorder.BorderBrush = new SolidColorBrush(dark
            ? Color.FromArgb(24, 255, 255, 255)
            : Color.FromArgb(22, 0, 0, 0));
        coreAccentDot.Fill = new SolidColorBrush(previewColor);
        coreModeName.Text = ProtocolTheme.OutputFullName(previewMode);
        coreModeName.Foreground = new SolidColorBrush(previewText);
        coreSubCaption.Text = gamepadMode && !stickArmed
            ? L.T("右摇杆回中选模式", "Center R-Stick first")
            : previewMode != currentMode
                ? (gamepadMode
                    ? L.T("松开右摇杆确认", "Release R-Stick to apply")
                    : L.T("点击确认切换", "Click to switch"))
                : string.IsNullOrEmpty(profileName) ? L.T("全局默认", "Global Default") : L.ProfileName(profileName);

        // Bottom-right colored battery icon + percentage
        if (battery >= 0 && !waiting)
        {
            int pct = Math.Clamp(battery, 0, 100);
            // Color-coded approximate battery level: <=20% coral-red/amber, 21-50% warm amber-gold, >50% fresh green, charging teal-green
            Color fillColor = charging
                ? (dark ? Color.FromArgb(255, 78, 224, 168) : Color.FromArgb(255, 14, 152, 98))
                : pct <= 20
                    ? (dark ? Color.FromArgb(255, 255, 112, 102) : Color.FromArgb(255, 206, 46, 38))
                    : pct <= 50
                        ? (dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText)
                        : (dark ? Color.FromArgb(255, 98, 214, 142) : Color.FromArgb(255, 22, 148, 78));
            Color shellColor = ProtocolTheme.WithAlpha(fillColor, dark ? (byte)205 : (byte)215);
            batteryFill.Background = new SolidColorBrush(fillColor);
            batteryShell.BorderBrush = new SolidColorBrush(shellColor);
            batteryNub.Background = new SolidColorBrush(shellColor);
            batteryScale.ScaleX = Math.Clamp(pct / 100.0, 0.08, 1.0);
            batteryBolt.Foreground = new SolidColorBrush(fillColor);
            batteryBolt.Visibility = charging ? Visibility.Visible : Visibility.Collapsed;
            batteryText.Foreground = new SolidColorBrush(pct <= 20 && !charging
                ? fillColor
                : (dark ? Color.FromArgb(228, 240, 242, 246) : Color.FromArgb(228, 24, 28, 34)));
            batteryText.Text = $"{pct}%";
            batteryRow.Visibility = Visibility.Visible;
        }
        else
        {
            batteryRow.Visibility = Visibility.Collapsed;
        }

        // Scheme A Segmented Donut Sectors (Tactile Jewel ceramic fills + radial 7.5 DIP pop-out)
        var restFill = new SolidColorBrush(dark
            ? Color.FromArgb(15, 255, 255, 255)
            : Color.FromArgb(12, 0, 0, 0));
        var restStroke = new SolidColorBrush(dark
            ? Color.FromArgb(22, 255, 255, 255)
            : Color.FromArgb(19, 0, 0, 0));

        foreach (var node in modeNodes)
        {
            Color nodeColor = ProtocolTheme.OutputColor(node.Mode, model, false, false, dark);
            Color nodeReadable = ProtocolTheme.OutputTextColor(node.Mode, model, false, false, dark);
            Color inkOnFill = ProtocolTheme.OutputGlyphInk(node.Mode, model, false, false, dark);
            bool isPreview = node.Mode == previewMode;
            bool isCurrent = node.Mode == currentMode;

            ApplySectorPop(node, isPreview, immediate: !IsOpen);

            if (isPreview)
            {
                node.SectorPath.Fill = ProtocolTheme.CreateOutputCeramicBrush(node.Mode, model, false, false, dark);
                node.SectorPath.Stroke = new SolidColorBrush(nodeColor);
                node.SectorPath.StrokeThickness = 1.2;
                var inkBrush = new SolidColorBrush(inkOnFill);
                node.GlyphFill.Fill = inkBrush;
                node.GlyphStroke.Stroke = inkBrush;
                node.GlyphScale.ScaleX = 1.12;
                node.GlyphScale.ScaleY = 1.12;
            }
            else if (isCurrent)
            {
                node.SectorPath.Fill = new SolidColorBrush(
                    ProtocolTheme.WithAlpha(nodeColor, dark ? (byte)42 : (byte)28));
                node.SectorPath.Stroke = new SolidColorBrush(
                    ProtocolTheme.WithAlpha(nodeColor, dark ? (byte)150 : (byte)135));
                node.SectorPath.StrokeThickness = 1.1;
                var tintBrush = new SolidColorBrush(nodeReadable);
                node.GlyphFill.Fill = tintBrush;
                node.GlyphStroke.Stroke = tintBrush;
                node.GlyphScale.ScaleX = 1.02;
                node.GlyphScale.ScaleY = 1.02;
            }
            else
            {
                node.SectorPath.Fill = restFill;
                node.SectorPath.Stroke = restStroke;
                node.SectorPath.StrokeThickness = 1.0;
                var tintBrush = new SolidColorBrush(ProtocolTheme.WithAlpha(nodeReadable, dark ? (byte)230 : (byte)228));
                node.GlyphFill.Fill = tintBrush;
                node.GlyphStroke.Stroke = tintBrush;
                node.GlyphScale.ScaleX = 0.96;
                node.GlyphScale.ScaleY = 0.96;
            }
        }

        UpdateMeterVisual();
        UpdateActionClusterVisuals();
    }

    void UpdateMeterVisual()
    {
        bool directMode = currentMode == OutputMode.Direct;
        bool kbdMode = currentMode == OutputMode.Keyboard;
        leftColumn.Opacity = kbdMode ? 0.36 : 1.0;
        meterIcon.Glyph = directMode ? "\uE767" : "\uE877";
        meterSlider.IsEnabled = !kbdMode;

        int displayVal = intensity < 0 ? 100 : Math.Clamp(intensity, 0, 100);
        syncingSlider = true;
        meterSlider.Value = displayVal;
        syncingSlider = false;

        meterReadout.Text = kbdMode ? "—" : intensity < 0 ? L.T("保持", "Keep") : intensity + "%";
    }

    void UpdateActionClusterVisuals()
    {
        // △ Pause / Resume
        pauseAction.Caption.Text = paused ? L.T("继续", "Play") : L.T("暂停", "Pause");
        StyleFaceAction(pauseAction, active: paused, enabled: true,
            activeColor: ProtocolTheme.OutputColor(OutputMode.Keyboard, model, false, false, dark),
            restSymbolColor: dark ? Color.FromArgb(240, 0x7A, 0xD9, 0xA8) : Color.FromArgb(240, 0x1E, 0x8E, 0x5A));

        // □ HidHide (keeps authentic PlayStation diamond intact; dimmed when Direct or Keyboard)
        bool allowHidHide = !paused && !waiting && currentMode is not (OutputMode.Direct or OutputMode.Keyboard);
        StyleFaceAction(hidHideAction, active: allowHidHide && managed, enabled: allowHidHide,
            activeColor: ProtocolTheme.OutputColor(OutputMode.DS5, model, false, false, dark),
            restSymbolColor: dark ? Color.FromArgb(240, 0xE6, 0x9F, 0xC6) : Color.FromArgb(240, 0xB8, 0x4B, 0x8A));

        // ○ Exit
        StyleFaceAction(exitAction, active: false, enabled: true,
            activeColor: ProtocolTheme.OutputColor(OutputMode.DS4, model, false, false, dark),
            restSymbolColor: dark ? Color.FromArgb(240, 0xFF, 0x94, 0x98) : Color.FromArgb(240, 0xCF, 0x44, 0x4E));

        // × Save current profile for foreground game
        StyleFaceAction(saveGameAction, active: false, enabled: true,
            activeColor: accentColor,
            restSymbolColor: dark ? Color.FromArgb(240, 0x8B, 0xBC, 0xFF) : Color.FromArgb(240, 0x35, 0x6F, 0xCC));

        // R1 Bumper pill (visible in mapping/virtual modes)
        bool showRemap = !paused && currentMode != OutputMode.Direct;
        remapBtn.Visibility = showRemap ? Visibility.Visible : Visibility.Collapsed;
        remapBtn.IsEnabled = showRemap;
        if (showRemap)
        {
            remapBtn.Background = GlassBackdrop.CardFill(dark, level);
            remapBtn.BorderBrush = GlassBackdrop.CardStroke(dark);
            remapTag.Foreground = new SolidColorBrush(accentColor);
        }
    }

    void StyleFaceAction(FaceActionButton action, bool active, bool enabled, Color activeColor, Color restSymbolColor)
    {
        action.Button.IsEnabled = enabled;
        action.Button.Opacity = enabled ? 1.0 : 0.28;

        action.HoverBg.Color = ProtocolTheme.WithAlpha(activeColor, dark ? (byte)54 : (byte)36);
        action.HoverBorder.Color = ProtocolTheme.WithAlpha(activeColor, dark ? (byte)190 : (byte)170);
        action.PressedBg.Color = ProtocolTheme.WithAlpha(activeColor, dark ? (byte)84 : (byte)56);

        if (active)
        {
            action.Button.Background = new SolidColorBrush(
                ProtocolTheme.WithAlpha(activeColor, dark ? (byte)64 : (byte)42));
            action.Button.BorderBrush = new SolidColorBrush(
                ProtocolTheme.WithAlpha(activeColor, dark ? (byte)215 : (byte)185));
            action.SymbolPath.Stroke = new SolidColorBrush(activeColor);
        }
        else
        {
            action.Button.Background = GlassBackdrop.CardFill(dark, level);
            action.Button.BorderBrush = GlassBackdrop.CardStroke(dark);
            action.SymbolPath.Stroke = new SolidColorBrush(restSymbolColor);
        }
    }

    RectInt32 ResolveTargetWorkArea(nint targetHwnd)
    {
        if (CoreRuntime.TryGetMonitorWorkAreaForWindow(targetHwnd, minSize: 200, out int fx, out int fy, out int fw, out int fh))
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

    void PositionOverlay(nint targetHwnd)
    {
        if (disposed) return;
        var area = ResolveTargetWorkArea(targetHwnd);

        if (!App.Testing && !IsOpen)
        {
            try { window.AppWindow.Move(new PointInt32(area.X + 8, area.Y + 8)); } catch { }
        }

        double scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
        int w = Math.Min(area.Width - 16, (int)Math.Ceiling(WindowWidthDip * scale));
        int h = Math.Min(area.Height - 16, (int)Math.Ceiling(WindowHeightDip * scale));
        int margin = (int)Math.Round(24 * scale);
        int bottomLift = (int)Math.Round(28 * scale);
        var (x, y) = OverlayPlacement.Compute(area, w, h, position, margin, bottomLift);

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
        if (!shellBorder.IsLoaded || !SafeAnimationsEnabled()) { ResetVisualTransform(); return; }
        if (!CompositionMotion.TryGetVisual(shellBorder, out var visual)) return;
        try
        {
            var compositor = visual.Compositor;

            visual.CenterPoint = new Vector3(
                (float)(shellBorder.ActualWidth > 0 ? shellBorder.ActualWidth * 0.5 : WindowWidthDip * 0.5),
                (float)(shellBorder.ActualHeight > 0 ? shellBorder.ActualHeight * 0.5 : WindowHeightDip * 0.5),
                0f);

            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.18f, 0.9f), new Vector2(0.24f, 1f));

            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0.0f, new Vector3(0.94f, 0.94f, 1f));
            scale.InsertKeyFrame(1.0f, Vector3.One, ease);
            scale.Duration = TimeSpan.FromMilliseconds(180);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0.0f, 0.0f);
            fade.InsertKeyFrame(1.0f, 1.0f, ease);
            fade.Duration = TimeSpan.FromMilliseconds(150);

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", fade);
        }
        catch { ResetVisualTransform(); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        IsOpen = false;
        drainTimer.Stop();
        if (subclassed && hwnd != 0) RemoveWindowSubclass(hwnd, subclassProc, 2);
        backdrop.Dispose();
        try { window.Close(); } catch { }
    }
}
