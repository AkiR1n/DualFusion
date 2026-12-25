using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;

using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace DualFusion;

// Centered 596x336 landscape 3-step OOBE card matching DualFusion's native Fluent 2 styling:
// living DualCircleOrb anchor on the left (morphing into an interactive 5-mode radial wheel on Step 3),
// 1px hairline, frameless minimal rows on the right.
internal sealed class OnboardingWindow : IDisposable
{
    internal const int WidthDip = 596;
    internal const int HeightDip = 336;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorPos(out PointInt32 point);

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);

    readonly App app;
    readonly Window window;
    readonly GlassBackdrop backdrop;
    readonly nint hwnd;

    readonly Border shellBorder;
    readonly Grid rootGrid;
    readonly Border vDivider;
    readonly Border hDivider;

    // Left anchor
    readonly Ellipse brandDot;
    readonly StackPanel leftCenter;
    readonly DualCircleOrb orb;
    readonly TextBlock leftTitle;
    readonly TextBlock leftSub;

    // Step 3 interactive mini radial wheel (1:1 miniature Tactile Jewel twin of RadialOverlay)
    static readonly UISettings UiSettings = new();
    static readonly OutputMode[] GuideModes = [OutputMode.XInput, OutputMode.Direct, OutputMode.DS5, OutputMode.Keyboard, OutputMode.DS4];
    static readonly double[] GuideAngles = [-90, -18, 54, 126, 198];
    const double MiniWheelSize = 184;
    const double MiniWheelCenter = 92;
    const double MiniHubRadius = 34;
    const double MiniHubDiameter = MiniHubRadius * 2;
    const double MiniInnerR = 40;
    const double MiniOuterR = 82;
    const double MiniGlyphR = 61;
    const double MiniPopOut = 4.5;

    sealed class WheelGuideSector
    {
        public OutputMode Mode;
        public double AngleDeg;
        public Canvas Layer = null!;
        public XamlPath Path = null!;
        public XamlPath GlyphFill = null!;
        public XamlPath GlyphStroke = null!;
        public ScaleTransform GlyphScale = null!;
        public bool Popped;
    }
    sealed class GuideModeRow
    {
        public OutputMode Mode;
        public Border Container = null!;
        public Ellipse Dot = null!;
        public TextBlock Name = null!;
        public TextBlock Desc = null!;
    }

    readonly StackPanel modeWheelCenter;
    readonly Grid modeWheelHitHost;
    readonly Border modeWheelHub;
    readonly Ellipse wheelHubDot;
    readonly TextBlock wheelHubModeLabel;
    readonly XamlPath wheelHubArc;
    readonly TextBlock wheelHintLabel;
    readonly WheelGuideSector[] wheelSectors = new WheelGuideSector[5];
    readonly GuideModeRow[] modeGuideRows = new GuideModeRow[5];
    readonly TextBlock step3FooterTip;
    OutputMode step3SelectedMode = OutputMode.DS5;
    OutputMode? step3HoveredMode;
    bool step3UserPicked;
    int leftTransitionGen;

    // Right header
    readonly TextBlock rightTitle;
    readonly Button closeBtn;

    // Right body container + 3 step panels
    readonly Grid bodyHost;
    readonly Grid step1Panel;
    readonly Grid step2Panel;
    readonly Grid step3Panel;

    // Step 1 controls
    readonly Ellipse usbDot;
    readonly TextBlock usbTitle;
    readonly TextBlock usbSub;
    readonly TextBlock usbStatusText;

    readonly Ellipse btDot;
    readonly TextBlock btTitle;
    readonly TextBlock btSub;
    readonly TextBlock btConnectedText;
    readonly Button btSettingsBtn;

    // Step 2 controls
    readonly Grid hidRow;
    readonly Ellipse hidDot;
    readonly TextBlock hidTitle;
    readonly TextBlock hidSub;
    readonly ToggleSwitch hidToggle;
    readonly Button hidDownloadBtn;

    readonly Grid btFullRow;
    readonly Ellipse btFullDot;
    readonly TextBlock btFullTitle;
    readonly TextBlock btFullSub;
    readonly ToggleSwitch btFullToggle;
    readonly TextBlock btFullReadyText;
    readonly Button btFullDownloadBtn;

    readonly Grid vigemRow;
    readonly Ellipse vigemDot;
    readonly TextBlock vigemTitle;
    readonly TextBlock vigemSub;
    readonly Button vigemDownloadBtn;

    readonly Grid ocRow;
    readonly Ellipse ocDot;
    readonly TextBlock ocTitle;
    readonly TextBlock ocSub;
    readonly ToggleSwitch ocToggle;
    readonly TextBlock ocReadyText;

    readonly Grid step2QuietRow;
    readonly CheckBox adminCheck;
    readonly TextBlock uacTag;
    readonly TextBlock step2ErrorText;

    // Footer (WinUI 3 native PipsPager centered between back/skip and primary CTA)
    readonly Button backOrSkipBtn;
    readonly PipsPager pipsPager;
    readonly Button primaryBtn;

    // Busy overlay during single-UAC handoff
    readonly Grid busyOverlay;
    readonly TextBlock busyTitle;
    readonly TextBlock busySub;

    readonly DispatcherQueueTimer pollTimer;
    bool disposed;
    bool closing;
    bool dark;
    bool syncing;
    int step = 1;
    bool busy;

    // Live hardware & environment state
    BluetoothProbeResult btEnv = BluetoothProbeResult.Unknown;
    HidHideProbe hidProbe = new(HidHideState.Unknown, false, false, 0);
    bool hidInitialized;
    bool hidUserEdited;
    bool hidDesiredOn = true;
    bool vigemInstalled = true;
    bool usbipReady;
    bool ocActive;
    bool ocUsbFound;
    bool ocDesiredOn;
    bool btFullDesiredOn = true;
    bool pendingBtDs5Retry;
    bool pendingOcRetry;
    bool alwaysAdminDesired = true;
    bool probing;
    bool refreshPending;
    bool holdsAppBusy;
    bool introPlayedOnOpen;
    bool pendingOpenIntro;
    bool hasOrbState;
    bool lastOrbConn;
    bool lastOrbWaiting;
    OutputMode lastOrbMode = OutputMode.Direct;
    string? lastError;
    bool? testStoreOverride;
    bool? testElevatedOverride;
    Status lastStatus = new();
    bool windowDragging;
    uint dragPointerId;
    FrameworkElement? dragElement;
    PointInt32 dragStartCursor;
    PointInt32 dragStartWinPos;

    internal bool IsVisible
    {
        get
        {
            if (disposed || closing || app.IsQuitting) return false;
            try { return window.AppWindow.IsVisible; }
            catch { return false; }
        }
    }
    internal FrameworkElement CaptureRoot => shellBorder;
    internal Window HostWindow => window;
    internal int PipsPagerPageIndex => pipsPager.SelectedPageIndex;

    bool IsStore => testStoreOverride ?? StoreEnv.IsStoreBuild;
    bool IsElevated => testElevatedOverride ?? VirtualSense.Elevated;

    internal OnboardingWindow(App owner, bool isDark, GlassLevel glass)
    {
        app = owner;
        dark = isDark;
        alwaysAdminDesired = owner.AlwaysAdmin != false;
        window = new Window { Title = "DualFusion" };
        hwnd = App.Handle(window);

        var appWin = window.AppWindow;
        appWin.SetIcon(Shell.Icon);
        try { appWin.IsShownInSwitchers = true; } catch (NotImplementedException) { }
        var presenter = (OverlappedPresenter)appWin.Presenter;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(false, false);

        backdrop = new GlassBackdrop(window, GlassRole.Flyout, dark, glass);

        // ---- Left visual anchor (212 DIP) ----
        brandDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        var brandRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(16, 14, 0, 0),
            IsHitTestVisible = false,
            Children =
            {
                brandDot,
                new TextBlock { Text = "DualFusion", FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center }
            }
        };

        orb = new DualCircleOrb(OrbSize.Hero)
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        orb.Loaded += (_, _) =>
        {
            if (pendingOpenIntro && !disposed && !closing)
            {
                pendingOpenIntro = false;
                TryPlayOpeningIntro();
            }
        };

        leftTitle = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        leftSub = new TextBlock
        {
            FontSize = 11.5,
            Opacity = 0.76,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        leftCenter = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 0),
            IsHitTestVisible = false,
            Children = { orb, leftTitle, leftSub }
        };

        // ---- Step 3 interactive 5-sector mini radial wheel (1:1 miniature Tactile Jewel twin of RadialOverlay) ----
        var sectorsHost = new Canvas { Width = MiniWheelSize, Height = MiniWheelSize, UseLayoutRounding = false, IsHitTestVisible = false };
        double halfSectorDeg = 180.0 / GuideModes.Length;
        for (int i = 0; i < GuideModes.Length; i++)
        {
            OutputMode m = GuideModes[i];
            double angle = GuideAngles[i];
            double rad = angle * Math.PI / 180.0;
            double gx = MiniWheelCenter + MiniGlyphR * Math.Cos(rad);
            double gy = MiniWheelCenter + MiniGlyphR * Math.Sin(rad);

            var sectorPath = new XamlPath
            {
                Width = MiniWheelSize,
                Height = MiniWheelSize,
                Stretch = Stretch.None,
                StrokeThickness = 1.0,
                Data = OrbGeometry.AnnularSector(
                    MiniWheelCenter, MiniWheelCenter,
                    MiniInnerR, MiniOuterR,
                    angle - halfSectorDeg, angle + halfSectorDeg,
                    cornerR: 6.4, parallelHalfGap: 2.2),
                IsHitTestVisible = false
            };

            var glyphFill = new XamlPath
            {
                Width = 34,
                Height = 34,
                Stretch = Stretch.None,
                StrokeThickness = 0,
                Data = RadialOverlay.BuildNodeGlyphFill(m),
                IsHitTestVisible = false
            };
            var glyphStroke = new XamlPath
            {
                Width = 34,
                Height = 34,
                Stretch = Stretch.None,
                StrokeThickness = 2.75,
                StrokeLineJoin = PenLineJoin.Round,
                Data = RadialOverlay.BuildNodeGlyphStroke(m),
                IsHitTestVisible = false
            };
            var glyphScale = new ScaleTransform { ScaleX = 0.62, ScaleY = 0.62, CenterX = 17, CenterY = 17 };
            var glyphCanvas = new Canvas
            {
                Width = 34,
                Height = 34,
                UseLayoutRounding = false,
                RenderTransform = glyphScale,
                IsHitTestVisible = false,
                Children = { glyphFill, glyphStroke }
            };
            Canvas.SetLeft(glyphCanvas, gx - 17.0);
            Canvas.SetTop(glyphCanvas, gy - 17.0);

            var layer = new Canvas
            {
                Width = MiniWheelSize,
                Height = MiniWheelSize,
                UseLayoutRounding = false,
                IsHitTestVisible = false,
                Children = { sectorPath, glyphCanvas }
            };
            sectorsHost.Children.Add(layer);
            wheelSectors[i] = new WheelGuideSector
            {
                Mode = m,
                AngleDeg = angle,
                Layer = layer,
                Path = sectorPath,
                GlyphFill = glyphFill,
                GlyphStroke = glyphStroke,
                GlyphScale = glyphScale
            };
        }

        wheelHubDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2),
            IsHitTestVisible = false
        };
        wheelHubModeLabel = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            MaxWidth = 60,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsHitTestVisible = false
        };
        modeWheelHub = new Border
        {
            Width = MiniHubDiameter,
            Height = MiniHubDiameter,
            CornerRadius = new CornerRadius(MiniHubRadius),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { wheelHubDot, wheelHubModeLabel }
            }
        };
        wheelHubArc = new XamlPath
        {
            Width = MiniWheelSize,
            Height = MiniWheelSize,
            Stretch = Stretch.None,
            Fill = null,
            StrokeThickness = 2.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        modeWheelHitHost = new Grid
        {
            Width = MiniWheelSize,
            Height = MiniWheelSize,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { sectorsHost, modeWheelHub, wheelHubArc }
        };
        modeWheelHitHost.PointerMoved += (_, e) =>
        {
            PreviewGuideMode(TryHitTestWheelSector(e.GetCurrentPoint(modeWheelHitHost).Position, out var hovered) ? hovered : null);
        };
        modeWheelHitHost.PointerExited += (_, _) => PreviewGuideMode(null);
        modeWheelHitHost.PointerPressed += (_, e) =>
        {
            if (TryHitTestWheelSector(e.GetCurrentPoint(modeWheelHitHost).Position, out var clicked))
            {
                SelectGuideMode(clicked);
                e.Handled = true;
            }
        };

        wheelHintLabel = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.68,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        modeWheelCenter = new StackPanel
        {
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 22, 0, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Children = { modeWheelHitHost, wheelHintLabel }
        };

        var leftColumn = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Children = { brandRow, leftCenter, modeWheelCenter }
        };
        AttachDrag(leftColumn);

        vDivider = new Border { Width = 1, VerticalAlignment = VerticalAlignment.Stretch };
        hDivider = new Border { Height = 1, HorizontalAlignment = HorizontalAlignment.Stretch };

        // ---- Right header (44 DIP) ----
        rightTitle = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        closeBtn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE8BB", FontFamily = GlassBackdrop.IconFont, FontSize = 11 }
        };
        AutomationProperties.SetName(closeBtn, L.T("跳过并关闭", "Skip and close"));
        closeBtn.Click += (_, _) =>
        {
            if (busy) return;
            app.CloseOnboarding(markDone: true, openQuickAfter: true);
        };

        var rightHeader = new Grid
        {
            Height = 44,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            ColumnSpacing = 8
        };
        rightHeader.ColumnDefinitions.Add(new ColumnDefinition());
        rightHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rightHeader.Children.Add(rightTitle);
        Grid.SetColumn(closeBtn, 1);
        rightHeader.Children.Add(closeBtn);
        AttachDrag(rightHeader);

        // ---- Step 1: Connect Controller (frameless 2 centered rows) ----
        usbStatusText = new TextBlock
        {
            FontSize = 12,
            TextAlignment = TextAlignment.Right,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var usbRow = MakeRow(out usbDot, out usbTitle, out usbSub, usbStatusText);

        btConnectedText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Right,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        btSettingsBtn = MakeActionButton(L.T("蓝牙设置", "BT Settings"), () =>
        {
            if (!App.Testing) BluetoothProbe.OpenWindowsSettings();
        });
        var btRight = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { btConnectedText, btSettingsBtn } };
        var btRow = MakeRow(out btDot, out btTitle, out btSub, btRight);

        var step1Rows = new StackPanel
        {
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { usbRow, btRow }
        };
        step1Panel = new Grid { Padding = new Thickness(0, 4, 0, 8), Children = { step1Rows } };

        // ---- Step 2: Core Features (uniformly aligned frameless rows) ----
        hidToggle = MakeToggle(L.T("虚拟模式自动隐藏实体手柄", "Auto-hide physical controller in virtual modes"));
        hidToggle.Toggled += (_, _) =>
        {
            if (syncing) return;
            lastError = null;
            hidUserEdited = true;
            hidDesiredOn = hidToggle.IsOn;
            UpdateVisuals();
            if (hidDesiredOn) orb.FireSignalPulse();
        };
        hidDownloadBtn = MakeActionButton(L.T("下载 ↗", "Get ↗"), OnHidHideActionClicked);
        hidRow = MakeRow(out hidDot, out hidTitle, out hidSub, new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { hidToggle, hidDownloadBtn } });

        btFullToggle = MakeToggle(L.T("蓝牙全功能模式", "Wireless Full Mode"));
        btFullToggle.Toggled += (_, _) =>
        {
            if (syncing) return;
            lastError = null;
            btFullDesiredOn = btFullToggle.IsOn;
            if (!btFullDesiredOn) pendingBtDs5Retry = false;
            UpdateVisuals();
        };
        btFullReadyText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Right,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        btFullDownloadBtn = MakeActionButton("USB/IP ↗", () => StoreEnv.OpenUrl(StoreEnv.UsbipDriverUrl));
        btFullRow = MakeRow(out btFullDot, out btFullTitle, out btFullSub, new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { btFullToggle, btFullReadyText, btFullDownloadBtn } });

        vigemDownloadBtn = MakeActionButton(L.T("下载 ↗", "Get ↗"), () => StoreEnv.OpenUrl(StoreEnv.ViGEmBusUrl));
        vigemRow = MakeRow(out vigemDot, out vigemTitle, out vigemSub, vigemDownloadBtn);

        ocToggle = MakeToggle(L.T("USB 1000Hz 超频", "USB 1000Hz Overclock"));
        ocToggle.Toggled += (_, _) =>
        {
            if (syncing) return;
            lastError = null;
            ocDesiredOn = ocToggle.IsOn;
            if (!ocDesiredOn) pendingOcRetry = false;
            UpdateVisuals();
            if (ocDesiredOn) orb.FireSignalPulse();
        };
        ocReadyText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Right,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        ocRow = MakeRow(out ocDot, out ocTitle, out ocSub, new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { ocToggle, ocReadyText } });

        var step2Rows = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { hidRow, btFullRow, vigemRow, ocRow }
        };

        adminCheck = new CheckBox
        {
            IsChecked = true,
            MinWidth = 0,
            MinHeight = 22,
            Padding = new Thickness(6, 0, 0, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        adminCheck.Checked += (_, _) => { if (!syncing) alwaysAdminDesired = true; };
        adminCheck.Unchecked += (_, _) => { if (!syncing) alwaysAdminDesired = false; };
        uacTag = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.56,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        step2ErrorText = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.95,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed
        };

        step2QuietRow = new Grid { ColumnSpacing = 8, MinHeight = 22, Visibility = Visibility.Collapsed };
        step2QuietRow.ColumnDefinitions.Add(new ColumnDefinition());
        step2QuietRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        step2QuietRow.Children.Add(adminCheck);
        step2QuietRow.Children.Add(step2ErrorText);
        Grid.SetColumn(uacTag, 1);
        step2QuietRow.Children.Add(uacTag);

        step2Panel = new Grid { RowSpacing = 4, Padding = new Thickness(0, 2, 0, 6), Visibility = Visibility.Collapsed };
        step2Panel.RowDefinitions.Add(new RowDefinition());
        step2Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        step2Panel.Children.Add(step2Rows);
        Grid.SetRow(step2QuietRow, 1);
        step2Panel.Children.Add(step2QuietRow);

        // ---- Step 3: Mode Guide (5 interactive frameless rows linked with left radial wheel) ----
        var step3Rows = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < GuideModes.Length; i++)
        {
            OutputMode m = GuideModes[i];
            var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Width = 54,
                VerticalAlignment = VerticalAlignment.Center
            };
            var desc = new TextBlock
            {
                FontSize = 11.5,
                Opacity = 0.78,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var rowGrid = new Grid { ColumnSpacing = 8 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition());
            rowGrid.Children.Add(dot);
            Grid.SetColumn(name, 1);
            rowGrid.Children.Add(name);
            Grid.SetColumn(desc, 2);
            rowGrid.Children.Add(desc);

            var border = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 6, 9, 6),
                MinHeight = 34,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = rowGrid
            };
            OutputMode capturedMode = m;
            border.PointerEntered += (_, _) => PreviewGuideMode(capturedMode);
            border.PointerPressed += (_, e) => { SelectGuideMode(capturedMode); e.Handled = true; };

            modeGuideRows[i] = new GuideModeRow { Mode = m, Container = border, Dot = dot, Name = name, Desc = desc };
            step3Rows.Children.Add(border);
        }
        step3Rows.PointerExited += (_, _) => PreviewGuideMode(null);
        step3FooterTip = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.62,
            Margin = new Thickness(9, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        step3Panel = new Grid { RowSpacing = 2, Padding = new Thickness(0, 2, 0, 4), Visibility = Visibility.Collapsed };
        step3Panel.RowDefinitions.Add(new RowDefinition());
        step3Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        step3Panel.Children.Add(step3Rows);
        Grid.SetRow(step3FooterTip, 1);
        step3Panel.Children.Add(step3FooterTip);

        bodyHost = new Grid { Children = { step1Panel, step2Panel, step3Panel } };

        // ---- Right footer (44 DIP): Back/Skip (left) + native WinUI PipsPager (center) + Primary CTA (right) ----
        backOrSkipBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(10, 0, 10, 1),
            Margin = new Thickness(-10, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        backOrSkipBtn.Click += (_, _) =>
        {
            if (busy) return;
            if (step == 1) app.CloseOnboarding(markDone: true, openQuickAfter: true);
            else SetStep(step - 1);
        };

        pipsPager = new PipsPager
        {
            NumberOfPages = 3,
            SelectedPageIndex = 0,
            Orientation = Orientation.Horizontal,
            PreviousButtonVisibility = PipsPagerButtonVisibility.Collapsed,
            NextButtonVisibility = PipsPagerButtonVisibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(pipsPager, L.T("引导步骤", "Setup step"));
        pipsPager.SelectedIndexChanged += (_, _) =>
        {
            if (syncing) return;
            if (busy)
            {
                syncing = true;
                try { pipsPager.SelectedPageIndex = step - 1; }
                finally { syncing = false; }
                return;
            }
            int target = pipsPager.SelectedPageIndex + 1;
            if (target != step) SetStep(target);
        };

        primaryBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(12, 0, 12, 1),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        primaryBtn.Click += async (_, _) => await OnPrimaryClickedAsync();

        var rightFooter = new Grid
        {
            Height = 44,
            Padding = new Thickness(0, 6, 0, 0),
            Children = { backOrSkipBtn, pipsPager, primaryBtn }
        };

        var rightColumn = new Grid { Padding = new Thickness(20, 4, 20, 6) };
        rightColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightColumn.RowDefinitions.Add(new RowDefinition());
        rightColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightColumn.Children.Add(rightHeader);
        Grid.SetRow(bodyHost, 1);
        rightColumn.Children.Add(bodyHost);
        Grid.SetRow(hDivider, 2);
        rightColumn.Children.Add(hDivider);
        Grid.SetRow(rightFooter, 3);
        rightColumn.Children.Add(rightFooter);

        // ---- Busy overlay ----
        busyTitle = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        busySub = new TextBlock { FontSize = 11.5, Opacity = 0.72, HorizontalAlignment = HorizontalAlignment.Center };
        busyOverlay = new Grid
        {
            Visibility = Visibility.Collapsed,
            Children =
            {
                new StackPanel
                {
                    Spacing = 9,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new ProgressRing { IsActive = true, Width = 24, Height = 24 },
                        busyTitle,
                        busySub
                    }
                }
            }
        };

        rootGrid = new Grid();
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(212) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition());
        rootGrid.Children.Add(leftColumn);
        Grid.SetColumn(vDivider, 1);
        rootGrid.Children.Add(vDivider);
        Grid.SetColumn(rightColumn, 2);
        rootGrid.Children.Add(rightColumn);
        Grid.SetColumnSpan(busyOverlay, 3);
        rootGrid.Children.Add(busyOverlay);

        shellBorder = new Border
        {
            CornerRadius = GlassBackdrop.WindowCornerRadius(10),
            BorderThickness = new Thickness(0),
            Child = rootGrid
        };
        shellBorder.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape && !busy)
            {
                app.CloseOnboarding(markDone: true, openQuickAfter: true);
                e.Handled = true;
            }
        };

        window.Content = shellBorder;
        appWin.Closing += (_, e) =>
        {
            if (busy && !closing) e.Cancel = true;
        };
        window.Closed += (_, _) =>
        {
            bool unexpected = !closing;
            closing = true;
            if (unexpected) app.OnOnboardingWindowClosedUnexpectedly();
            Dispose();
        };

        pollTimer = window.DispatcherQueue.CreateTimer();
        pollTimer.Interval = TimeSpan.FromMilliseconds(1200);
        pollTimer.Tick += (_, _) => app.SafeUi(() =>
        {
            if (IsVisible && !App.Testing) RefreshEnvironmentAsync();
        }, "OobeEnvPoll");

        ApplyLanguage();
        ApplyLook(dark, glass);
        SizeAndCenter();
    }

    static Button MakeActionButton(string label, Action onClick)
    {
        var b = new Button
        {
            Content = label,
            MinWidth = 76,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["DefaultButtonStyle"]
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    static ToggleSwitch MakeToggle(string name)
    {
        var t = new ToggleSwitch
        {
            OffContent = "",
            OnContent = "",
            MinWidth = 0,
            Width = 40,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(t, name);
        return t;
    }

    static Grid MakeRow(out Ellipse dot, out TextBlock title, out TextBlock sub, FrameworkElement right)
    {
        dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        title = new TextBlock
        {
            FontSize = 13,
            LineHeight = 18,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        sub = new TextBlock
        {
            FontSize = 11.5,
            LineHeight = 15,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Opacity = 0.68,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var textCol = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, sub } };
        right.VerticalAlignment = VerticalAlignment.Center;
        right.HorizontalAlignment = HorizontalAlignment.Right;

        var g = new Grid { ColumnSpacing = 10, Height = 40 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(dot);
        Grid.SetColumn(textCol, 1);
        g.Children.Add(textCol);
        Grid.SetColumn(right, 2);
        g.Children.Add(right);
        return g;
    }

    void EndWindowDrag(Pointer? pointer = null)
    {
        if (!windowDragging) return;
        windowDragging = false;
        var el = dragElement;
        dragElement = null;
        if (el != null)
        {
            try
            {
                if (pointer != null) el.ReleasePointerCapture(pointer);
                else el.ReleasePointerCaptures();
            }
            catch { }
        }
    }

    // Pure non-blocking WinUI 3 pointer-capture drag using physical screen coordinates.
    // Avoids synchronous SendMessageW(WM_NCLBUTTONDOWN, HTCAPTION) inside XAML PointerPressed,
    // which re-enters a nested Win32 modal move loop inside DesktopWindowXamlSource.
    void AttachDrag(FrameworkElement el)
    {
        el.PointerPressed += (_, e) =>
        {
            if (App.Testing || busy || windowDragging) return;
            var pt = e.GetCurrentPoint(el);
            if (!pt.Properties.IsLeftButtonPressed) return;
            if (e.OriginalSource is DependencyObject dep)
            {
                for (var cur = dep; cur != null; cur = VisualTreeHelper.GetParent(cur))
                {
                    if (cur is Button or ToggleSwitch or CheckBox || ReferenceEquals(cur, modeWheelHitHost)) return;
                    if (ReferenceEquals(cur, el)) break;
                }
            }
            if (!GetCursorPos(out var cursor)) return;
            windowDragging = true;
            dragPointerId = e.Pointer.PointerId;
            dragElement = el;
            dragStartCursor = cursor;
            dragStartWinPos = window.AppWindow.Position;
            el.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        el.PointerMoved += (_, e) =>
        {
            if (!windowDragging || e.Pointer.PointerId != dragPointerId) return;
            if (busy || !e.GetCurrentPoint(el).Properties.IsLeftButtonPressed)
            {
                EndWindowDrag(e.Pointer);
                return;
            }
            if (!GetCursorPos(out var cur)) return;
            int nx = dragStartWinPos.X + (cur.X - dragStartCursor.X);
            int ny = dragStartWinPos.Y + (cur.Y - dragStartCursor.Y);
            window.AppWindow.Move(new PointInt32(nx, ny));
            e.Handled = true;
        };
        el.PointerReleased += (_, e) =>
        {
            if (windowDragging && e.Pointer.PointerId == dragPointerId)
            {
                EndWindowDrag(e.Pointer);
                e.Handled = true;
            }
        };
        el.PointerCanceled += (_, e) =>
        {
            if (windowDragging && e.Pointer.PointerId == dragPointerId)
                EndWindowDrag(e.Pointer);
        };
        el.PointerCaptureLost += (_, _) =>
        {
            if (windowDragging) EndWindowDrag();
        };
    }

    void SizeAndCenter()
    {
        double scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
        int pxW = (int)Math.Round(WidthDip * scale);
        int pxH = (int)Math.Round(HeightDip * scale);
        var appWin = window.AppWindow;
        appWin.Resize(new SizeInt32(pxW, pxH));
        try
        {
            var area = DisplayArea.GetFromWindowId(appWin.Id, DisplayAreaFallback.Primary);
            var work = area.WorkArea;
            int x = work.X + Math.Max(0, (work.Width - pxW) / 2);
            int y = work.Y + Math.Max(0, (work.Height - pxH) / 2);
            appWin.Move(new PointInt32(x, y));
        }
        catch { }
    }

    internal void ShowCentered()
    {
        if (disposed || closing || app.IsQuitting) return;
        SizeAndCenter();
        Render(app.CurrentStatusSnapshot);
        window.AppWindow.Show(true);
        window.Activate();
        if (!App.Testing)
        {
            if (orb.IsLoaded) TryPlayOpeningIntro();
            else pendingOpenIntro = true;
            RefreshEnvironmentAsync();
            pollTimer.Start();
        }
    }

    void TryPlayOpeningIntro()
    {
        if (introPlayedOnOpen || App.Testing || disposed || closing || !app.General.LaunchAnimation) return;
        introPlayedOnOpen = true;
        window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!disposed && !closing) orb.PlayFusionIntro();
        });
    }

    internal void HideAndClose()
    {
        if (disposed || closing) return;
        closing = true;
        EndWindowDrag();
        pollTimer.Stop();
        orb.CancelFusionIntro();
        try { window.Close(); } catch { }
        Dispose();
    }

    internal void SetStep(int nextStep)
    {
        if (disposed || closing || app.IsQuitting) return;
        int prevStep = step;
        int clamped = Math.Clamp(nextStep, 1, 3);
        bool stepChanged = clamped != prevStep;
        if (stepChanged) orb.CancelFusionIntro();
        step = clamped;
        step3HoveredMode = null;
        lastError = null;

        bool animate = stepChanged && !App.Testing && UiSettings.AnimationsEnabled && rootGrid.IsLoaded;

        Grid activeRight = step switch { 1 => step1Panel, 2 => step2Panel, _ => step3Panel };
        ResetPanelVisual(step1Panel);
        ResetPanelVisual(step2Panel);
        ResetPanelVisual(step3Panel);
        step1Panel.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        step2Panel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        step3Panel.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        if (animate) AnimateRightStepIn(activeRight, forward: clamped > prevStep);

        bool enteringWheel = clamped == 3 && prevStep != 3;
        bool leavingWheel = prevStep == 3 && clamped != 3;
        TransitionLeftStage(enteringWheel, leavingWheel, animate);

        if (step == 2 && !App.Testing) RefreshEnvironmentAsync();
        UpdateVisuals(immediateWheelPop: enteringWheel || !animate);
    }

    static void ResetPanelVisual(UIElement el)
    {
        if (!CompositionMotion.TryEnableTranslation(el, out var v)) return;
        try
        {
            v.StopAnimation("Translation");
            v.StopAnimation("Opacity");
            v.StopAnimation("Scale");
            v.Properties.InsertVector3("Translation", Vector3.Zero);
            v.Opacity = 1f;
            v.Scale = Vector3.One;
        }
        catch { }
    }

    static void AnimateRightStepIn(FrameworkElement panel, bool forward)
    {
        if (!CompositionMotion.TryEnableTranslation(panel, out var v)) return;
        try
        {
            var c = v.Compositor;
            float dx = forward ? 16f : -16f;
            var decel = c.CreateCubicBezierEasingFunction(new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.0f));

            var slide = c.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0f, new Vector3(dx, 0f, 0f));
            slide.InsertKeyFrame(1f, Vector3.Zero, decel);
            slide.Duration = TimeSpan.FromMilliseconds(200);

            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, decel);
            fade.Duration = TimeSpan.FromMilliseconds(160);

            v.StartAnimation("Translation", slide);
            v.StartAnimation("Opacity", fade);
        }
        catch { }
    }

    void TransitionLeftStage(bool enteringWheel, bool leavingWheel, bool animate)
    {
        int gen = ++leftTransitionGen;
        modeWheelCenter.IsHitTestVisible = step == 3;

        if (!animate || (!enteringWheel && !leavingWheel))
        {
            ResetPanelVisual(leftCenter);
            ResetPanelVisual(modeWheelCenter);
            leftCenter.Visibility = step == 3 ? Visibility.Collapsed : Visibility.Visible;
            modeWheelCenter.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        FrameworkElement outgoing = enteringWheel ? leftCenter : modeWheelCenter;
        FrameworkElement incoming = enteringWheel ? modeWheelCenter : leftCenter;
        float outScale = enteringWheel ? 0.88f : 0.86f;
        float inScale = enteringWheel ? 0.84f : 0.88f;
        int inMs = enteringWheel ? 220 : 200;

        incoming.Visibility = Visibility.Visible;
        outgoing.Visibility = Visibility.Visible;

        if (CompositionMotion.TryGetVisual(outgoing, out var outV))
        {
            try
            {
                var c = outV.Compositor;
                outV.StopAnimation("Scale");
                outV.StopAnimation("Opacity");
                outV.CenterPoint = new Vector3(
                    outgoing.ActualWidth > 1 ? (float)(outgoing.ActualWidth * 0.5) : 96f,
                    outgoing.ActualHeight > 1 ? (float)(outgoing.ActualHeight * 0.5) : 104f,
                    0f);

                var easeOut = c.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));
                var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
                var sAnim = c.CreateVector3KeyFrameAnimation();
                sAnim.InsertKeyFrame(1f, new Vector3(outScale, outScale, 1f), easeOut);
                sAnim.Duration = TimeSpan.FromMilliseconds(135);
                var oAnim = c.CreateScalarKeyFrameAnimation();
                oAnim.InsertKeyFrame(1f, 0f, easeOut);
                oAnim.Duration = TimeSpan.FromMilliseconds(125);
                outV.StartAnimation("Scale", sAnim);
                outV.StartAnimation("Opacity", oAnim);
                batch.End();
                batch.Completed += (_, _) =>
                {
                    if (disposed || closing || gen != leftTransitionGen) return;
                    outgoing.Visibility = Visibility.Collapsed;
                    ResetPanelVisual(outgoing);
                };
            }
            catch
            {
                outgoing.Visibility = Visibility.Collapsed;
                ResetPanelVisual(outgoing);
            }
        }
        else
        {
            outgoing.Visibility = Visibility.Collapsed;
        }

        if (CompositionMotion.TryGetVisual(incoming, out var inV))
        {
            try
            {
                var c = inV.Compositor;
                inV.StopAnimation("Scale");
                inV.StopAnimation("Opacity");
                inV.CenterPoint = new Vector3(
                    incoming.ActualWidth > 1 ? (float)(incoming.ActualWidth * 0.5) : 96f,
                    incoming.ActualHeight > 1 ? (float)(incoming.ActualHeight * 0.5) : 104f,
                    0f);

                var easeIn = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
                var sAnim = c.CreateVector3KeyFrameAnimation();
                sAnim.InsertKeyFrame(0f, new Vector3(inScale, inScale, 1f));
                sAnim.InsertKeyFrame(1f, Vector3.One, easeIn);
                sAnim.Duration = TimeSpan.FromMilliseconds(inMs);

                var oAnim = c.CreateScalarKeyFrameAnimation();
                oAnim.InsertKeyFrame(0f, 0f);
                oAnim.InsertKeyFrame(1f, 1f, easeIn);
                oAnim.Duration = TimeSpan.FromMilliseconds(175);

                inV.StartAnimation("Scale", sAnim);
                inV.StartAnimation("Opacity", oAnim);
            }
            catch { ResetPanelVisual(incoming); }
        }
    }

    internal OutputMode Step3SelectedMode => step3SelectedMode;
    internal OutputMode? Step3HoveredMode => step3HoveredMode;
    internal bool Step3UserPicked => step3UserPicked;

    bool TryHitTestWheelSector(Point pt, out OutputMode mode)
    {
        mode = default;
        double dx = pt.X - MiniWheelCenter;
        double dy = pt.Y - MiniWheelCenter;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < MiniInnerR || dist > MiniOuterR + MiniPopOut) return false;
        double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        double halfSectorDeg = 180.0 / GuideModes.Length;
        double gapDeg = Math.Atan2(2.2, Math.Max(dist, MiniInnerR)) * 180.0 / Math.PI;
        int bestIdx = -1;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < GuideAngles.Length; i++)
        {
            double diff = Math.Abs(((deg - GuideAngles[i] + 540.0) % 360.0) - 180.0);
            if (diff < bestDiff) { bestDiff = diff; bestIdx = i; }
        }
        if (bestIdx < 0 || bestDiff > halfSectorDeg - gapDeg) return false;
        OutputMode displayMode = step3HoveredMode ?? step3SelectedMode;
        bool isPopped = GuideModes[bestIdx] == displayMode;
        if (!isPopped && dist > MiniOuterR) return false;
        mode = GuideModes[bestIdx];
        return true;
    }

    // Accurate sector hit-test matching painted annular ring [MiniInnerR, MiniOuterR] and excluding hub + inter-sector gaps.
    internal bool HitTestWheelPointForSmoke(Point pt)
    {
        if (!TryHitTestWheelSector(pt, out var hitMode)) return false;
        SelectGuideMode(hitMode);
        return true;
    }

    internal void PreviewGuideMode(OutputMode? mode)
    {
        if (step3HoveredMode == mode) return;
        step3HoveredMode = mode;
        UpdateModeWheelVisuals();
    }

    internal void SelectGuideMode(OutputMode mode)
    {
        bool changed = step3SelectedMode != mode || step3HoveredMode != null || !step3UserPicked;
        step3SelectedMode = mode;
        step3HoveredMode = null;
        step3UserPicked = true;
        if (changed) UpdateModeWheelVisuals();
    }

    static string CompactWheelModeName(OutputMode mode) => mode switch
    {
        OutputMode.XInput => "Xbox 360",
        OutputMode.Direct => L.T("原生直连", "Direct"),
        OutputMode.DS5 => "DualSense",
        OutputMode.Keyboard => L.T("键盘模式", "Keyboard"),
        OutputMode.DS4 => "DS4",
        _ => ProtocolTheme.OutputFullName(mode)
    };

    void ApplyWheelSectorPop(WheelGuideSector s, bool popped, bool immediate)
    {
        if (s.Popped == popped && !immediate) return;
        s.Popped = popped;

        double rad = s.AngleDeg * Math.PI / 180.0;
        var target = popped
            ? new Vector3((float)(MiniPopOut * Math.Cos(rad)), (float)(MiniPopOut * Math.Sin(rad)), 0f)
            : Vector3.Zero;

        if (!CompositionMotion.TryEnableTranslation(s.Layer, out var v)) return;
        try
        {
            if (immediate || App.Testing || !UiSettings.AnimationsEnabled || !s.Layer.IsLoaded)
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

    void UpdateModeWheelVisuals(bool immediatePop = false)
    {
        if (disposed || closing || app.IsQuitting) return;
        OutputMode displayMode = step3HoveredMode ?? step3SelectedMode;
        string model = string.IsNullOrEmpty(lastStatus.Model) ? "DualSense" : lastStatus.Model;
        Color displayColor = ProtocolTheme.OutputColor(displayMode, model, paused: false, waiting: false, dark: dark);
        Color displayText = ProtocolTheme.OutputTextColor(displayMode, model, paused: false, waiting: false, dark: dark);

        // Center hub matches RadialOverlay: clean neutral disc + rotating colored arc + dot + bold mode name
        modeWheelHub.Background = new SolidColorBrush(dark
            ? Color.FromArgb(242, 29, 30, 33)
            : Color.FromArgb(246, 251, 251, 252));
        modeWheelHub.BorderBrush = new SolidColorBrush(dark
            ? Color.FromArgb(24, 255, 255, 255)
            : Color.FromArgb(22, 0, 0, 0));
        wheelHubDot.Fill = new SolidColorBrush(displayColor);
        wheelHubModeLabel.Text = CompactWheelModeName(displayMode);
        wheelHubModeLabel.Foreground = new SolidColorBrush(displayText);
        wheelHintLabel.Text = L.T("长按静音键呼出轮盘", "Hold Mute for wheel");

        WheelGuideSector? activeSector = null;
        for (int i = 0; i < wheelSectors.Length; i++)
        {
            if (wheelSectors[i].Mode == displayMode) { activeSector = wheelSectors[i]; break; }
        }
        if (activeSector != null)
        {
            wheelHubArc.Visibility = Visibility.Visible;
            wheelHubArc.Data = OrbGeometry.OpenArc(
                new Point(MiniWheelCenter, MiniWheelCenter),
                MiniHubRadius,
                activeSector.AngleDeg - 20.0,
                40.0);
            wheelHubArc.Stroke = new SolidColorBrush(displayColor);
        }
        else
        {
            wheelHubArc.Visibility = Visibility.Collapsed;
        }

        // Scheme A Segmented Donut Sectors matching RadialOverlay 1:1 (Tactile Jewel ceramic fills + 5-color resting glyphs)
        var restFill = new SolidColorBrush(dark
            ? Color.FromArgb(15, 255, 255, 255)
            : Color.FromArgb(12, 0, 0, 0));
        var restStroke = new SolidColorBrush(dark
            ? Color.FromArgb(22, 255, 255, 255)
            : Color.FromArgb(19, 0, 0, 0));

        for (int i = 0; i < wheelSectors.Length; i++)
        {
            var s = wheelSectors[i];
            bool active = s.Mode == displayMode;
            bool committed = step3UserPicked && s.Mode == step3SelectedMode;
            Color modeCol = ProtocolTheme.OutputColor(s.Mode, model, paused: false, waiting: false, dark: dark);
            Color modeText = ProtocolTheme.OutputTextColor(s.Mode, model, paused: false, waiting: false, dark: dark);
            Color inkOnFill = ProtocolTheme.OutputGlyphInk(s.Mode, model, paused: false, waiting: false, dark: dark);

            ApplyWheelSectorPop(s, active, immediatePop);

            if (active)
            {
                s.Path.Fill = ProtocolTheme.CreateOutputCeramicBrush(s.Mode, model, paused: false, waiting: false, dark: dark);
                s.Path.Stroke = new SolidColorBrush(modeCol);
                s.Path.StrokeThickness = 1.2;
                var inkBrush = new SolidColorBrush(inkOnFill);
                s.GlyphFill.Fill = inkBrush;
                s.GlyphStroke.Stroke = inkBrush;
                s.GlyphScale.ScaleX = 0.72;
                s.GlyphScale.ScaleY = 0.72;
            }
            else if (committed)
            {
                s.Path.Fill = new SolidColorBrush(ProtocolTheme.WithAlpha(modeCol, dark ? (byte)42 : (byte)28));
                s.Path.Stroke = new SolidColorBrush(ProtocolTheme.WithAlpha(modeCol, dark ? (byte)150 : (byte)135));
                s.Path.StrokeThickness = 1.1;
                var tintBrush = new SolidColorBrush(modeText);
                s.GlyphFill.Fill = tintBrush;
                s.GlyphStroke.Stroke = tintBrush;
                s.GlyphScale.ScaleX = 0.66;
                s.GlyphScale.ScaleY = 0.66;
            }
            else
            {
                s.Path.Fill = restFill;
                s.Path.Stroke = restStroke;
                s.Path.StrokeThickness = 1.0;
                var tintBrush = new SolidColorBrush(ProtocolTheme.WithAlpha(modeText, dark ? (byte)230 : (byte)228));
                s.GlyphFill.Fill = tintBrush;
                s.GlyphStroke.Stroke = tintBrush;
                s.GlyphScale.ScaleX = 0.62;
                s.GlyphScale.ScaleY = 0.62;
            }
        }

        for (int i = 0; i < modeGuideRows.Length; i++)
        {
            var r = modeGuideRows[i];
            bool active = r.Mode == displayMode;
            bool committed = step3UserPicked && r.Mode == step3SelectedMode;
            Color modeCol = ProtocolTheme.OutputColor(r.Mode, model, paused: false, waiting: false, dark: dark);
            r.Dot.Fill = new SolidColorBrush(modeCol);
            r.Container.Background = new SolidColorBrush(active
                ? ProtocolTheme.WithAlpha(modeCol, (byte)(dark ? 36 : 24))
                : committed
                    ? ProtocolTheme.WithAlpha(modeCol, (byte)(dark ? 18 : 12))
                    : Color.FromArgb(0, 0, 0, 0));
            r.Container.BorderBrush = new SolidColorBrush(active
                ? ProtocolTheme.WithAlpha(modeCol, (byte)(dark ? 115 : 95))
                : committed
                    ? ProtocolTheme.WithAlpha(modeCol, (byte)(dark ? 78 : 64))
                    : Color.FromArgb(0, 0, 0, 0));
            r.Name.Opacity = active || committed ? 1.0 : 0.86;
            r.Desc.Opacity = active ? 0.94 : (committed ? 0.82 : 0.68);
        }
    }

    internal void OnDeviceChanged()
    {
        if (!disposed && IsVisible && !App.Testing) RefreshEnvironmentAsync();
    }

    internal void ApplyLanguage()
    {
        if (disposed || closing || app.IsQuitting) return;
        usbTitle.Text = L.T("USB 有线", "USB Wired");
        usbSub.Text = L.T("插线即用 · 触觉与音频", "Plug & play · haptics & audio");
        btTitle.Text = L.T("蓝牙无线", "Bluetooth");
        hidTitle.Text = L.T("防双输入（HidHide）", "HidHide Cloaking");
        hidSub.Text = L.T("虚拟模式防双输入（建议安装）", "Prevent double input (recommended)");
        hidDownloadBtn.Content = L.T("下载 ↗", "Get ↗");
        btFullTitle.Text = L.T("蓝牙全功能（DS5）", "Wireless Full (DS5)");
        vigemTitle.Text = "ViGEmBus";
        vigemSub.Text = L.T("Xbox / DS4 驱动（建议与 HidHide 都装）", "Xbox / DS4 driver (install with HidHide)");
        vigemDownloadBtn.Content = L.T("下载 ↗", "Get ↗");
        ocTitle.Text = "USB 1000Hz";
        ocSub.Text = L.T("免关内存完整性", "HVCI-safe overclock");
        adminCheck.Content = L.T("启动时自动以管理员运行", "Always run as admin");
        uacTag.Text = L.T("1 次 UAC", "1 UAC");
        AutomationProperties.SetName(pipsPager, L.T("引导步骤", "Setup step"));
        busyTitle.Text = L.T("正在配置…", "Applying…");
        busySub.Text = L.T("单次 UAC 自动完成并打开主面板", "1 UAC prompt → DualFusion");

        string[] modeNames = [L.T("Xbox", "Xbox"), L.T("直连", "Direct"), "DS5", L.T("键盘", "Keys"), "DS4"];
        string[] modeDescs =
        [
            L.T("最通用 · 兼容绝大部分游戏与扳机震动", "Universal · most PC games & impulse"),
            L.T("原生零延迟 · 有线满血触觉与喇叭", "Zero latency · native wired haptics"),
            L.T("蓝牙满血 / 有线改键 · 触觉喇叭陀螺仪", "BT full / wired remap · haptics & gyro"),
            L.T("鼠键映射 · 无手柄游戏与桌面操控", "Key & mouse · desktop or non-pad games"),
            L.T("经典兼容 · 老款 PS 移植（含触控/陀螺）", "Classic · older PS ports (touch & gyro)")
        ];
        for (int i = 0; i < modeGuideRows.Length; i++)
        {
            modeGuideRows[i].Name.Text = modeNames[i];
            modeGuideRows[i].Desc.Text = modeDescs[i];
        }
        step3FooterTip.Text = L.T("有线与蓝牙独立记住模式 · 主面板也可随时切换", "Wired & BT remember modes separately");
        UpdateVisuals();
    }

    internal void ApplyLook(bool isDark, GlassLevel level)
    {
        if (disposed || closing || app.IsQuitting) return;
        dark = isDark;
        shellBorder.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;
        backdrop.Apply(isDark, level);
        GlassBackdrop.ApplyChrome(hwnd, isDark, GlassBackdrop.IsHighContrast(), round: true);
        shellBorder.Background = GlassBackdrop.WindowFallbackFill(isDark, level, backdrop.Supported);
        double scale = Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0);
        shellBorder.BorderThickness = GlassBackdrop.WindowBorderThickness(GlassBackdrop.IsHighContrast(), scale);
        shellBorder.BorderBrush = GlassBackdrop.WindowBorderBrush(isDark, GlassBackdrop.IsHighContrast());
        var divBrush = GlassBackdrop.SubtleDividerBrush(isDark);
        vDivider.Background = divBrush;
        hDivider.Background = divBrush;
        busyOverlay.Background = new SolidColorBrush(isDark ? Color.FromArgb(228, 32, 32, 34) : Color.FromArgb(236, 243, 243, 243));
        brandDot.Fill = new SolidColorBrush(isDark ? ProtocolTheme.Direct : ProtocolTheme.DirectLight);
        UpdateVisuals();
    }

    internal void Render(Status s)
    {
        if (disposed || closing || app.IsQuitting) return;
        lastStatus = s;
        UpdateVisuals();
    }

    void OnHidHideActionClicked()
    {
        if (App.Testing) return;
        switch (hidProbe.State)
        {
            case HidHideState.InverseMode:
            case HidHideState.AccessDenied:
                try
                {
                    string path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Nefarius Software Solutions\HidHide\x64\HidHideClient.exe");
                    if (System.IO.File.Exists(path))
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                    else
                        StoreEnv.OpenUrl(StoreEnv.HidHideUrl);
                }
                catch { StoreEnv.OpenUrl(StoreEnv.HidHideUrl); }
                break;
            case HidHideState.Busy:
            case HidHideState.Stopped:
            case HidHideState.Unknown:
                RefreshEnvironmentAsync();
                break;
            default:
                StoreEnv.OpenUrl(StoreEnv.HidHideUrl);
                break;
        }
    }

    async void RefreshEnvironmentAsync()
    {
        if (disposed || closing || app.IsQuitting) return;
        if (probing) { refreshPending = true; return; }
        probing = true;
        refreshPending = false;
        try
        {
            var (bt, hid, vigem, usbip, oc, ocUsb) = await Task.Run(() =>
            {
                BluetoothProbeResult btRes = BluetoothProbeResult.Unknown;
                HidHideProbe hidRes = new(HidHideState.Unknown, false, false, 0);
                bool vigemOk = true;
                bool usbipOk = false;
                bool ocOn = false;
                bool ocUsbPresent = false;
                try { btRes = BluetoothProbe.Probe(); } catch { }
                try { hidRes = Takeover.Inspect(); } catch { }
                try { vigemOk = Components.IsDriverInstalled("ViGEmBus"); } catch { }
                try { usbipOk = VirtualSense.IsUsbipAvailable(); } catch { }
                try
                {
                    var ocHealth = Overclock.Inspect();
                    ocOn = ocHealth.FilterEnabled;
                    ocUsbPresent = ocHealth.DualSenseUsbFound;
                }
                catch { }
                return (btRes, hidRes, vigemOk, usbipOk, ocOn, ocUsbPresent);
            });
            if (disposed || closing || app.IsQuitting) return;
            btEnv = bt;
            bool wasReady = hidProbe.Usable;
            hidProbe = hid;
            if (!hidInitialized)
            {
                hidInitialized = true;
                hidDesiredOn = hid.Usable && Takeover.ResolvePreference(
                    System.IO.File.Exists(Takeover.Preference),
                    System.IO.File.Exists(Takeover.DisabledPreference),
                    driverAvailable: true);
            }
            else if (!wasReady && hid.Usable && !hidUserEdited && !System.IO.File.Exists(Takeover.DisabledPreference))
            {
                hidDesiredOn = true;
            }
            vigemInstalled = vigem;
            usbipReady = usbip;
            ocActive = oc;
            ocUsbFound = ocUsb;
            UpdateVisuals();
        }
        catch { }
        finally
        {
            probing = false;
            if (refreshPending && !disposed && !closing && !app.IsQuitting)
                RefreshEnvironmentAsync();
        }
    }

    void UpdateVisuals(bool immediateWheelPop = false)
    {
        if (disposed || closing || app.IsQuitting) return;
        bool conn = lastStatus.Connected;
        bool isBt = conn && (lastStatus.Raw is Frame rf ? rf.BT : lastStatus.ProbedBluetooth);
        bool isUsb = conn && !isBt;
        string model = string.IsNullOrEmpty(lastStatus.Model) ? (conn ? "DualSense" : "") : lastStatus.Model;
        bool isEdge = ProtocolTheme.IsEdge(model);
        bool isStore = IsStore;
        bool elevated = IsElevated;
        bool btFullReady = usbipReady && elevated;

        var green = dark ? ProtocolTheme.XInput : ProtocolTheme.XInputDarkText;
        var cyan = dark ? ProtocolTheme.Direct : ProtocolTheme.DirectLight;
        var blue = dark ? ProtocolTheme.DS5 : ProtocolTheme.DS5Light;
        var amber = dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText;
        var muted = dark ? ProtocolTheme.MutedGray : ProtocolTheme.MutedGrayLight;

        // ---- Left anchor DualCircleOrb (reusing pure-GPU Iris Bloom, Fusion Intro & Signal Pulse) ----
        bool previewDs5 = step == 2 && ((!isStore && btFullDesiredOn) || btFullReady);
        OutputMode orbOutMode = previewDs5 ? OutputMode.DS5 : OutputMode.Direct;
        bool waiting = !conn && !previewDs5;
        bool directStyle = orbOutMode == OutputMode.Direct;
        int bat = conn ? lastStatus.EffectiveBattery : -1;
        bool chg = conn && lastStatus.EffectiveCharging;
        string orbModel = conn ? model : "DualSense";

        bool justConnected = hasOrbState && !lastOrbConn && conn;
        bool modeChangedWhileActive = hasOrbState && !lastOrbWaiting && !waiting && lastOrbMode != orbOutMode;
        bool waitingToPreview = hasOrbState && lastOrbWaiting && !waiting && !conn;

        if (modeChangedWhileActive && !App.Testing && orb.IsLoaded)
        {
            orb.CancelFusionIntro();
            orb.Update(orbModel, lastOrbMode, paused: false, waiting: false, direct: lastOrbMode == OutputMode.Direct,
                battery: bat, charging: chg, managed: false, dark: dark);
            orb.TransitionOutputMode(orbOutMode, orbOutMode == OutputMode.DS5 ? 1 : -1);
        }
        else
        {
            orb.Update(orbModel, orbOutMode, paused: false, waiting: waiting, direct: directStyle,
                battery: bat, charging: chg, managed: false, dark: dark);
            if (!App.Testing && orb.IsLoaded)
            {
                if (justConnected && app.General.LaunchAnimation)
                    orb.PlayFusionIntro();
                else if (waitingToPreview)
                    orb.FireSignalPulse();
            }
        }
        hasOrbState = true;
        lastOrbConn = conn;
        lastOrbWaiting = waiting;
        lastOrbMode = orbOutMode;

        if (conn)
        {
            leftTitle.Text = model;
            leftSub.Text = lastStatus.Rate > 0
                ? (isBt ? L.F("蓝牙 · {0} Hz", "BT · {0} Hz", lastStatus.Rate) : $"USB · {lastStatus.Rate} Hz")
                : (isBt ? L.T("蓝牙 · 已连接", "BT · Connected") : L.T("USB · 已连接", "USB · Connected"));
            leftSub.Foreground = new SolidColorBrush(isEdge ? (dark ? ProtocolTheme.DSE : ProtocolTheme.DSEDarkText) : (previewDs5 ? blue : cyan));
            leftSub.Opacity = 1.0;
        }
        else
        {
            leftTitle.Text = step == 1 ? L.T("等待手柄", "Waiting") : L.T("准备就绪", "Ready");
            leftSub.Text = step == 1 ? L.T("USB / 蓝牙", "USB / Bluetooth") : L.T("有线与蓝牙独立记忆", "Per-link modes");
            leftSub.ClearValue(TextBlock.ForegroundProperty);
            leftSub.Opacity = 0.65;
        }

        // ---- Step header ----
        rightTitle.Text = step switch
        {
            1 => L.T("连接手柄", "Connect Controller"),
            2 => L.T("核心功能", "Core Features"),
            _ => L.T("模式怎么选", "Choose Your Mode")
        };

        usbDot.Fill = new SolidColorBrush(isUsb ? green : cyan);
        usbStatusText.Text = isUsb ? L.T("✓ 已连接", "✓ Connected") : L.T("即插即用", "Instant");
        usbStatusText.Foreground = isUsb ? new SolidColorBrush(green) : new SolidColorBrush(ProtocolTheme.WithAlpha(dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 0, 0, 0), 150));
        usbStatusText.FontWeight = isUsb ? FontWeights.SemiBold : FontWeights.Normal;

        if (isBt)
        {
            btDot.Fill = new SolidColorBrush(green);
            btSub.Text = L.T("已连上 · 下一步开启全功能", "Connected · enable full mode next");
            btSub.ClearValue(TextBlock.ForegroundProperty);
            btSub.Opacity = 0.72;
            btConnectedText.Text = L.T("✓ 已连接", "✓ Connected");
            btConnectedText.Foreground = new SolidColorBrush(green);
            btConnectedText.Visibility = Visibility.Visible;
            btSettingsBtn.Visibility = Visibility.Collapsed;
        }
        else if (btEnv.Radio == BluetoothRadioState.NoAdapter)
        {
            btDot.Fill = new SolidColorBrush(amber);
            btSub.Text = L.T("未检测到蓝牙适配器", "No Bluetooth adapter");
            btSub.Foreground = new SolidColorBrush(amber);
            btSub.Opacity = 0.95;
            btConnectedText.Visibility = Visibility.Collapsed;
            btSettingsBtn.Visibility = Visibility.Collapsed;
        }
        else if (btEnv.Radio == BluetoothRadioState.Off)
        {
            btDot.Fill = new SolidColorBrush(amber);
            btSub.Text = L.T("Windows 蓝牙未开启", "Windows Bluetooth is off");
            btSub.Foreground = new SolidColorBrush(amber);
            btSub.Opacity = 0.95;
            btSettingsBtn.Content = L.T("打开蓝牙", "Open BT");
            btConnectedText.Visibility = Visibility.Collapsed;
            btSettingsBtn.Visibility = Visibility.Visible;
        }
        else if (btEnv.PairedConnected)
        {
            btDot.Fill = new SolidColorBrush(green);
            btSub.Text = isUsb
                ? L.T("蓝牙已连接 · 当前优先使用 USB", "BT connected · USB has priority")
                : L.T("蓝牙已连接 · 正在读取手柄", "Bluetooth connected · initializing");
            btSub.ClearValue(TextBlock.ForegroundProperty);
            btSub.Opacity = 0.78;
            btConnectedText.Text = L.T("✓ 已连接", "✓ Connected");
            btConnectedText.Foreground = new SolidColorBrush(green);
            btConnectedText.Visibility = Visibility.Visible;
            btSettingsBtn.Visibility = Visibility.Collapsed;
        }
        else if (btEnv.HasPairedDualSense)
        {
            btDot.Fill = new SolidColorBrush(blue);
            btSub.Text = L.T("已配对 · 按 PS 回连（支持 PS+△○×□ 切主机）", "Paired · tap PS (PS+△○×□ switches host)");
            btSub.ClearValue(TextBlock.ForegroundProperty);
            btSub.Opacity = 0.72;
            btSettingsBtn.Content = L.T("蓝牙设置", "BT Settings");
            btConnectedText.Visibility = Visibility.Collapsed;
            btSettingsBtn.Visibility = Visibility.Visible;
        }
        else
        {
            btDot.Fill = new SolidColorBrush(blue);
            btSub.Text = L.T("长按 Create+PS 3 秒配对 · 支持多设备切换", "Hold Create+PS 3s · multi-host ready");
            btSub.ClearValue(TextBlock.ForegroundProperty);
            btSub.Opacity = 0.72;
            btSettingsBtn.Content = L.T("蓝牙设置", "BT Settings");
            btConnectedText.Visibility = Visibility.Collapsed;
            btSettingsBtn.Visibility = Visibility.Visible;
        }

        // ---- Step 2 visuals ----
        syncing = true;
        try
        {
            // 1. HidHide (distinguishes installed-but-inverse/busy/stopped from genuinely not installed)
            switch (hidProbe.State)
            {
                case HidHideState.Ready:
                    hidDot.Fill = new SolidColorBrush(hidDesiredOn ? green : muted);
                    hidSub.Text = L.T("虚拟模式防双输入（建议安装）", "Prevent double input (recommended)");
                    hidToggle.IsOn = hidDesiredOn;
                    hidToggle.Visibility = Visibility.Visible;
                    hidDownloadBtn.Visibility = Visibility.Collapsed;
                    break;
                case HidHideState.InverseMode:
                    hidDot.Fill = new SolidColorBrush(amber);
                    hidSub.Text = L.T("已安装 · 请关闭 HidHide 反向名单", "Installed · disable Inverse mode");
                    hidToggle.Visibility = Visibility.Collapsed;
                    hidDownloadBtn.Content = L.T("打开配置 ↗", "Configure ↗");
                    hidDownloadBtn.Visibility = Visibility.Visible;
                    break;
                case HidHideState.Busy:
                    hidDot.Fill = new SolidColorBrush(amber);
                    hidSub.Text = L.T("已安装 · 请关闭 HidHide 配置器", "Installed · close HidHide Client");
                    hidToggle.Visibility = Visibility.Collapsed;
                    hidDownloadBtn.Content = L.T("重试", "Retry");
                    hidDownloadBtn.Visibility = Visibility.Visible;
                    break;
                case HidHideState.Stopped:
                    hidDot.Fill = new SolidColorBrush(amber);
                    hidSub.Text = L.T("已安装 · 服务未运行（重插手柄）", "Installed · service stopped");
                    hidToggle.Visibility = Visibility.Collapsed;
                    hidDownloadBtn.Content = L.T("重试", "Retry");
                    hidDownloadBtn.Visibility = Visibility.Visible;
                    break;
                case HidHideState.AccessDenied:
                    hidDot.Fill = new SolidColorBrush(amber);
                    hidSub.Text = L.T("已安装 · 控制接口访问被拒", "Installed · control access denied");
                    hidToggle.Visibility = Visibility.Collapsed;
                    hidDownloadBtn.Content = L.T("打开配置 ↗", "Configure ↗");
                    hidDownloadBtn.Visibility = Visibility.Visible;
                    break;
                case HidHideState.Unknown:
                    hidDot.Fill = new SolidColorBrush(muted);
                    hidSub.Text = L.T("正在检测 HidHide 状态…", "Checking HidHide status…");
                    hidToggle.Visibility = Visibility.Collapsed;
                    hidDownloadBtn.Content = L.T("刷新", "Refresh");
                    hidDownloadBtn.Visibility = Visibility.Visible;
                    break;
                default: // NotInstalled
                    hidDot.Fill = new SolidColorBrush(amber);
                    hidSub.Text = L.T("虚拟模式防双输入（建议安装）", "Prevent double input (recommended)");
                    hidToggle.Visibility = Visibility.Collapsed;
                    hidDownloadBtn.Content = L.T("下载 ↗", "Get ↗");
                    hidDownloadBtn.Visibility = Visibility.Visible;
                    break;
            }

            // 2. BT Full Features
            btFullDot.Fill = new SolidColorBrush(btFullReady ? green : blue);
            if (btFullReady)
            {
                btFullSub.Text = L.T("触觉 · 扳机 · 音频与麦", "Haptics · Triggers · Audio");
                btFullReadyText.Text = L.T("✓ 已就绪", "✓ Ready");
                btFullReadyText.Foreground = new SolidColorBrush(green);
                btFullReadyText.Visibility = Visibility.Visible;
                btFullToggle.Visibility = Visibility.Collapsed;
                btFullDownloadBtn.Visibility = Visibility.Collapsed;
            }
            else if (!isStore)
            {
                btFullSub.Text = L.T("触觉 · 扳机 · 音频与麦", "Haptics · Triggers · Audio");
                btFullToggle.IsOn = btFullDesiredOn;
                btFullToggle.Visibility = Visibility.Visible;
                btFullReadyText.Visibility = Visibility.Collapsed;
                btFullDownloadBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                btFullToggle.Visibility = Visibility.Collapsed;
                if (!usbipReady)
                {
                    btFullSub.Text = L.T("下载运行 .msi 安装包 + 管理员启动", "Install .msi package + run as admin");
                    btFullDownloadBtn.Visibility = Visibility.Visible;
                    btFullReadyText.Visibility = Visibility.Collapsed;
                }
                else
                {
                    btFullSub.Text = L.T("先退出，再管理员运行", "Exit first, run as admin");
                    btFullDownloadBtn.Visibility = Visibility.Collapsed;
                    btFullReadyText.Text = L.T("需管理员", "Admin req.");
                    btFullReadyText.Foreground = new SolidColorBrush(amber);
                    btFullReadyText.Visibility = Visibility.Visible;
                }
            }

            // 3. ViGEmBus (ONLY visible if missing!)
            vigemDot.Fill = new SolidColorBrush(amber);
            vigemRow.Visibility = vigemInstalled ? Visibility.Collapsed : Visibility.Visible;

            // 4. USB 1000Hz (ONLY visible on GitHub non-Edge when standard DualSense USB detected or already active)
            bool showOc = !isStore && !isEdge && (ocUsbFound || ocActive);
            ocRow.Visibility = showOc ? Visibility.Visible : Visibility.Collapsed;
            ocDot.Fill = new SolidColorBrush(ocActive ? green : cyan);
            ocToggle.IsOn = ocDesiredOn;
            ocToggle.Visibility = ocActive ? Visibility.Collapsed : Visibility.Visible;
            ocReadyText.Text = L.T("✓ 已开启", "✓ Active");
            ocReadyText.Foreground = new SolidColorBrush(green);
            ocReadyText.Visibility = ocActive ? Visibility.Visible : Visibility.Collapsed;

            bool needUac = !isStore && !elevated && ((btFullDesiredOn && !btFullReady) || pendingBtDs5Retry || (showOc && ocDesiredOn && !ocActive) || (pendingOcRetry && !ocActive));
            adminCheck.IsChecked = alwaysAdminDesired;
            if (!string.IsNullOrEmpty(lastError))
            {
                step2Panel.RowSpacing = 4;
                step2QuietRow.Visibility = Visibility.Visible;
                adminCheck.Visibility = Visibility.Collapsed;
                uacTag.Visibility = Visibility.Collapsed;
                step2ErrorText.Text = lastError;
                step2ErrorText.Foreground = new SolidColorBrush(amber);
                step2ErrorText.Visibility = Visibility.Visible;
            }
            else if (needUac)
            {
                step2Panel.RowSpacing = 4;
                step2QuietRow.Visibility = Visibility.Visible;
                adminCheck.Visibility = Visibility.Visible;
                uacTag.Visibility = Visibility.Visible;
                step2ErrorText.Visibility = Visibility.Collapsed;
            }
            else
            {
                step2Panel.RowSpacing = 0;
                step2QuietRow.Visibility = Visibility.Collapsed;
                adminCheck.Visibility = Visibility.Collapsed;
                uacTag.Visibility = Visibility.Collapsed;
                step2ErrorText.Visibility = Visibility.Collapsed;
            }

            // Footer controls + native WinUI PipsPager sync
            if (pipsPager.SelectedPageIndex != step - 1)
                pipsPager.SelectedPageIndex = step - 1;
            backOrSkipBtn.Content = step == 1 ? L.T("跳过", "Skip") : L.T("上一步", "Back");
            primaryBtn.Content = step < 3
                ? L.T("下一步", "Next")
                : (needUac ? L.T("一键完成", "Apply & Start") : L.T("开始使用", "Start"));
        }
        finally { syncing = false; }
        if (step == 3) UpdateModeWheelVisuals(immediatePop: immediateWheelPop);
    }

    internal ElevationSetupPlan BuildSetupPlanForSmoke()
    {
        bool isStore = IsStore;
        bool elevated = IsElevated;
        bool isEdge = ProtocolTheme.IsEdge(lastStatus.Model);
        bool btFullReady = usbipReady && elevated;
        bool showOc = !isStore && !isEdge && (ocUsbFound || ocActive);
        bool wantUsbip = !isStore && (btFullDesiredOn || pendingBtDs5Retry) && !usbipReady;
        bool wantBtDs5 = !isStore && (pendingBtDs5Retry || (btFullDesiredOn && !btFullReady));
        bool wantOc = !isStore && !isEdge && ((showOc && ocDesiredOn && !ocActive) || (pendingOcRetry && !ocActive));
        bool needAdmin = !isStore && !elevated && (wantUsbip || wantBtDs5 || wantOc);
        bool isBtConnected = lastStatus.Connected && (lastStatus.Raw is Frame rf ? rf.BT : lastStatus.ProbedBluetooth);
        OutputMode? initialMode = step3UserPicked ? step3SelectedMode : null;
        bool initialModeBt = step3UserPicked && isBtConnected;
        return new ElevationSetupPlan(
            InstallUsbip: wantUsbip,
            EnableBtDs5: wantBtDs5,
            EnableOverclock: wantOc,
            SetHidHide: hidProbe.Usable ? hidDesiredOn : null,
            SetAlwaysAdmin: needAdmin && alwaysAdminDesired,
            MarkOobeDone: true,
            ShowBtReadyHud: !isStore && wantBtDs5 && !(initialModeBt && initialMode != OutputMode.DS5),
            ProfileIndex: app.index,
            InitialMode: initialMode,
            InitialModeBluetooth: initialModeBt);
    }

    async Task OnPrimaryClickedAsync()
    {
        if (busy || app.Busy || disposed || closing) return;
        if (step < 3)
        {
            SetStep(step + 1);
            return;
        }

        lastError = null;
        bool isStore = IsStore;
        bool elevated = IsElevated;
        var plan = BuildSetupPlanForSmoke();
        bool wantBtDs5 = plan.EnableBtDs5;
        bool wantOc = plan.EnableOverclock;
        bool needAdmin = !isStore && !elevated && (plan.InstallUsbip || wantBtDs5 || wantOc);

        if (needAdmin && !alwaysAdminDesired && app.AlwaysAdmin != false && !App.Testing && !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild)
        {
            try { app.SetPermission(false); }
            catch (Exception ex)
            {
                ShowStep2WithError(ex.Message);
                return;
            }
        }

        if (App.Testing)
        {
            app.CloseOnboarding(markDone: true, openQuickAfter: false);
            return;
        }

        if (needAdmin)
        {
            SetBusy(true);
            try
            {
                bool handedOff = await app.RequestAdminAsync(tray: false, settings: false, setupPlan: plan);
                if (disposed || closing || !ReferenceEquals(app.onboarding, this)) return;
                if (!handedOff) SetBusy(false);
            }
            catch
            {
                if (!disposed && !closing) SetBusy(false);
            }
            return;
        }

        SetBusy(true);
        try
        {
            var outcome = await app.ApplySetupPlanInPlaceAsync(plan);
            if (disposed || closing || !ReferenceEquals(app.onboarding, this)) return;
            SetBusy(false);
            if (outcome.AllOk)
            {
                pendingBtDs5Retry = false;
                pendingOcRetry = false;
                app.CloseOnboarding(markDone: true, openQuickAfter: true);
            }
            else
            {
                bool expectBtDs5 = wantBtDs5 && !(plan.InitialMode.HasValue && plan.InitialModeBluetooth && plan.InitialMode != OutputMode.DS5);
                bool retryBt = wantBtDs5 && (!outcome.UsbipOk || (expectBtDs5 && (app.HasPendingSave || app.Edited.ModeFor(true) != OutputMode.DS5)));
                bool retryOc = wantOc && !outcome.OverclockOk;
                RefreshEnvironmentAsync();
                ShowStep2WithError(outcome.ErrorMessage ?? L.T("部分驱动配置失败，请重试", "Setup failed — please retry"), retryBtDs5: retryBt, retryOc: retryOc);
            }
        }
        finally
        {
            if (holdsAppBusy) SetBusy(false);
        }
    }

    internal void ShowStep2WithError(string message, bool retryBtDs5 = false, bool retryOc = false)
    {
        if (disposed || closing) return;
        SetStep(2);
        pendingBtDs5Retry = retryBtDs5;
        pendingOcRetry = retryOc;
        if (retryBtDs5) btFullDesiredOn = true;
        if (retryOc) ocDesiredOn = true;
        lastError = message;
        UpdateVisuals();
    }

    void SetBusy(bool value)
    {
        busy = value;
        if (value)
        {
            EndWindowDrag();
            if (!holdsAppBusy)
            {
                holdsAppBusy = true;
                app.Busy = true;
            }
        }
        else if (holdsAppBusy)
        {
            holdsAppBusy = false;
            app.Busy = false;
        }
        if (disposed || closing || app.IsQuitting) return;
        busyOverlay.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        primaryBtn.IsEnabled = !value;
        backOrSkipBtn.IsEnabled = !value;
        pipsPager.IsEnabled = !value;
        closeBtn.IsEnabled = !value;
    }

    // ---- Deterministic testing helpers for --smoke ----
    internal HidHideState CurrentHidHideStateForSmoke => hidProbe.State;
    internal string HidActionButtonTextForSmoke => hidDownloadBtn.Content?.ToString() ?? "";

    internal void SetTestEnvForSmoke(
        BluetoothProbeResult bt,
        bool hidOk,
        bool usbipOk,
        bool elevated,
        bool vigemOk,
        bool ocOn,
        bool isStoreBuild,
        bool ocUsbFound = true,
        HidHideState? hidStateOverride = null)
    {
        btEnv = bt;
        var st = hidStateOverride ?? (hidOk ? HidHideState.Ready : HidHideState.NotInstalled);
        hidProbe = new HidHideProbe(st, Installed: st is not (HidHideState.NotInstalled or HidHideState.Unknown), Usable: st == HidHideState.Ready);
        hidInitialized = true;
        hidUserEdited = false;
        hidDesiredOn = hidProbe.Usable;
        usbipReady = usbipOk;
        testElevatedOverride = elevated;
        vigemInstalled = vigemOk;
        ocActive = ocOn;
        this.ocUsbFound = ocUsbFound;
        testStoreOverride = isStoreBuild;
        lastError = null;
        UpdateVisuals();
    }

    internal double GetRightBodyOverflowDip()
    {
        var activePanel = step == 1 ? step1Panel : step == 2 ? step2Panel : step3Panel;
        activePanel.UpdateLayout();
        bodyHost.UpdateLayout();
        double w = bodyHost.ActualWidth > 0 ? bodyHost.ActualWidth : 343;
        activePanel.Measure(new Size(w, double.PositiveInfinity));
        double availH = bodyHost.ActualHeight > 0 ? bodyHost.ActualHeight : 234;
        return Math.Max(0, activePanel.DesiredSize.Height - availH);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        EndWindowDrag();
        pendingOpenIntro = false;
        orb.CancelFusionIntro();
        if (holdsAppBusy)
        {
            holdsAppBusy = false;
            app.Busy = false;
        }
        pollTimer.Stop();
        backdrop.Dispose();
    }
}
