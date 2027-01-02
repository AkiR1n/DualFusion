using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace DualFusion;

// Zero-scroll 3-tab hardware precision telemetry & diagnostics view hosted inside the 476x556 Companion window.
// Tab 0: Sticks & Triggers (64-sector circularity discs + recenter scatter + 256-step trigger linearity)
// Tab 1: Polling & Link (Measured Hz / Jitter sigma / 3 MHz packet loss + 300-frame distribution + pipeline us)
// Tab 2: Buttons & Touch (Button capsule matrix + <15ms chatter badge + 52:23 touchpad trail + 6-axis IMU noise)
internal sealed class TelemetryView
{
    readonly App app;
    readonly Dashboard host;
    readonly TelemetrySnapshot snap = new();
    int activeTab;

    // Shared dynamic brushes (zero per-frame brush allocations)
    readonly SolidColorBrush inkBrush = new();
    readonly SolidColorBrush mutedBrush = new();
    readonly SolidColorBrush leftBrush = new();
    readonly SolidColorBrush leftFillBrush = new();
    readonly SolidColorBrush rightBrush = new();
    readonly SolidColorBrush rightFillBrush = new();
    readonly SolidColorBrush amberBrush = new();
    readonly SolidColorBrush amberFillBrush = new();
    readonly SolidColorBrush greenBrush = new();
    readonly SolidColorBrush pressedBgBrush = new();
    readonly SolidColorBrush normalBgBrush = new();
    readonly SolidColorBrush transparentBrush = new(Color.FromArgb(0, 0, 0, 0));
    readonly SolidColorBrush whiteBrush = new(Color.FromArgb(255, 255, 255, 255));

    // Tab 0 elements
    readonly Polygon[] envelopes = new Polygon[2];
    readonly Ellipse[] stickDots = new Ellipse[2];
    readonly Ellipse[][] scatterDots = new Ellipse[2][];
    readonly TextBlock[] stickMetricText = new TextBlock[2];
    readonly TextBlock[] stickSubText = new TextBlock[2];
    readonly Border[] trigLiveFill = new Border[2];
    readonly TextBlock[] trigValText = new TextBlock[2];
    readonly Border[][] trigBinCells = new Border[2][];
    Button? applyDeadzoneBtn;

    // Tab 1 elements
    TextBlock? hzValueText, jitterValueText, lossValueText, lossSubText;
    readonly Border[] histBars = new Border[4];
    readonly TextBlock[] histPctText = new TextBlock[4];
    TextBlock? intervalRangeText, linkTransportText, pipelineText, batteryStatusText, chargeEtaText;
    Polyline? sparkline;
    Button? usbOcBtn, btDiagBtn;
    bool btDiagBusy;
    BtPollingIssue lastBtIssue;
    int lastBtIssueRate;
    bool? lastBtIssueFull;
    long lastRenderedDevGen;
    bool? lastRenderedBt;
    bool lastRenderedConnected;

    // Tab 2 elements
    readonly Dictionary<int, Border> btnCapsules = new();
    readonly Dictionary<int, TextBlock> btnLabels = new();
    bool builtForEdge;
    TextBlock? pulseSummaryText;
    Border? padOutline, padLeftFill, padRightFill;
    Polyline? trail1Line, trail2Line;
    Ellipse? finger1Dot, finger2Dot;
    TextBlock? touchCoordText;
    TextBlock? gyroNoiseText, accelNoiseText, imuLiveText;
    Button? loadTestBtn, calibrateBtn;
    string tempFooterText = "";
    long tempFooterUntil;

    internal int ActiveTab => activeTab;
    internal TelemetrySnapshot LatestSnapshot => snap;
    internal BtPollingIssue LastBtIssueForSmoke => lastBtIssue;
    internal bool IsBtDiagVisibleForSmoke => btDiagBtn?.Visibility == Visibility.Visible;

    internal TelemetryView(App owner, Dashboard dashboard)
    {
        app = owner;
        host = dashboard;
        scatterDots[0] = new Ellipse[16];
        scatterDots[1] = new Ellipse[16];
        trigBinCells[0] = new Border[64];
        trigBinCells[1] = new Border[64];
    }

    void UpdateThemeBrushes()
    {
        bool dark = host.ActualTheme == ElementTheme.Dark;
        inkBrush.Color = dark ? Color.FromArgb(255, 240, 242, 246) : Color.FromArgb(255, 24, 28, 34);
        mutedBrush.Color = dark ? Color.FromArgb(64, 255, 255, 255) : Color.FromArgb(56, 0, 0, 0);
        leftBrush.Color = dark ? Color.FromArgb(255, 96, 198, 255) : Color.FromArgb(255, 0, 108, 184);
        leftFillBrush.Color = dark ? Color.FromArgb(44, 96, 198, 255) : Color.FromArgb(36, 0, 108, 184);
        rightBrush.Color = dark ? Color.FromArgb(255, 166, 138, 255) : Color.FromArgb(255, 102, 68, 210);
        rightFillBrush.Color = dark ? Color.FromArgb(44, 166, 138, 255) : Color.FromArgb(36, 102, 68, 210);
        amberBrush.Color = dark ? Color.FromArgb(255, 252, 186, 74) : Color.FromArgb(255, 180, 96, 0);
        amberFillBrush.Color = dark ? Color.FromArgb(56, 252, 186, 74) : Color.FromArgb(42, 180, 96, 0);
        greenBrush.Color = dark ? Color.FromArgb(255, 76, 217, 134) : Color.FromArgb(255, 16, 128, 66);
        pressedBgBrush.Color = dark ? Color.FromArgb(210, app.Accent.R, app.Accent.G, app.Accent.B) : Color.FromArgb(225, app.Accent.R, app.Accent.G, app.Accent.B);
        normalBgBrush.Color = dark ? Color.FromArgb(24, 255, 255, 255) : Color.FromArgb(16, 0, 0, 0);
    }

    internal void Build(int tabIndex, StackPanel page, TextBlock footerText, StackPanel footerActions)
    {
        activeTab = Math.Clamp(tabIndex, 0, 2);
        UpdateThemeBrushes();

        btnCapsules.Clear();
        btnLabels.Clear();
        applyDeadzoneBtn = null;
        usbOcBtn = null;
        btDiagBtn = null;
        loadTestBtn = null;
        calibrateBtn = null;
        footerActions.Children.Clear();

        switch (activeTab)
        {
            case 0: BuildSticksTab(page, footerText, footerActions); break;
            case 1: BuildLinkTab(page, footerText, footerActions); break;
            default: BuildInputsTab(page, footerText, footerActions); break;
        }
    }

    Border Card(UIElement child, Thickness? padding = null) => new()
    {
        Style = (Style)host.Resources["Card"],
        Padding = padding ?? new Thickness(11, 8, 11, 8),
        Child = child
    };

    Button FooterButton(string text, Action onClick, bool accent = false)
    {
        var btn = new Button
        {
            Content = text,
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 12
        };
        if (accent) btn.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        btn.Click += (_, _) => onClick();
        return btn;
    }

    Button ResetIconButton()
    {
        var btn = new Button
        {
            Height = 30,
            Width = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE72C", FontFamily = GlassBackdrop.IconFont, FontSize = 12 }
        };
        ToolTipService.SetToolTip(btn, L.T("清空本次测控采样", "Reset telemetry samples"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, L.T("重置采样", "Reset telemetry"));
        btn.Click += (_, _) => app.ActiveTelemetry.Reset();
        return btn;
    }

    // ==================== TAB 0: STICKS & TRIGGERS (Target <= 360 DIP) ====================
    void BuildSticksTab(StackPanel page, TextBlock footerText, StackPanel footerActions)
    {
        const double discSize = 132;
        const double center = discSize / 2.0;
        const double unitR = 46.0;

        var discsGrid = new Grid { ColumnSpacing = 12 };
        discsGrid.ColumnDefinitions.Add(new());
        discsGrid.ColumnDefinitions.Add(new());

        for (int i = 0; i < 2; i++)
        {
            var accent = i == 0 ? leftBrush : rightBrush;
            var fill = i == 0 ? leftFillBrush : rightFillBrush;

            var canvas = new Canvas { Width = discSize, Height = discSize, HorizontalAlignment = HorizontalAlignment.Center };
            // Outer bounding circle (1.414x diagonal) & unit circle (1.0x)
            var outerGuide = new Ellipse { Width = unitR * 2.38, Height = unitR * 2.38, Stroke = mutedBrush, StrokeThickness = 1, StrokeDashArray = new() { 2, 3 } };
            Canvas.SetLeft(outerGuide, center - unitR * 1.19);
            Canvas.SetTop(outerGuide, center - unitR * 1.19);
            canvas.Children.Add(outerGuide);

            var unitCircle = new Ellipse { Width = unitR * 2, Height = unitR * 2, Stroke = mutedBrush, StrokeThickness = 1.2 };
            Canvas.SetLeft(unitCircle, center - unitR);
            Canvas.SetTop(unitCircle, center - unitR);
            canvas.Children.Add(unitCircle);

            canvas.Children.Add(new Line { X1 = center - unitR * 1.15, Y1 = center, X2 = center + unitR * 1.15, Y2 = center, Stroke = mutedBrush, StrokeThickness = 1 });
            canvas.Children.Add(new Line { X1 = center, Y1 = center - unitR * 1.15, X2 = center, Y2 = center + unitR * 1.15, Stroke = mutedBrush, StrokeThickness = 1 });

            var poly = new Polygon { Stroke = accent, StrokeThickness = 1.8, Fill = fill, StrokeLineJoin = PenLineJoin.Round };
            envelopes[i] = poly;
            canvas.Children.Add(poly);

            for (int s = 0; s < scatterDots[i].Length; s++)
            {
                var sd = new Ellipse { Width = 3.2, Height = 3.2, Fill = amberBrush, Opacity = 0.8, Visibility = Visibility.Collapsed };
                scatterDots[i][s] = sd;
                canvas.Children.Add(sd);
            }

            var dot = new Ellipse { Width = 8, Height = 8, Fill = accent, Stroke = inkBrush, StrokeThickness = 1 };
            Canvas.SetLeft(dot, center - 4);
            Canvas.SetTop(dot, center - 4);
            stickDots[i] = dot;
            canvas.Children.Add(dot);

            var title = new TextBlock
            {
                Text = i == 0 ? L.T("左摇杆圆度", "Left Stick") : L.T("右摇杆圆度", "Right Stick"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            stickMetricText[i] = new TextBlock
            {
                Text = L.T("误差 -- · 回中 --", "Err -- · Center --"),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            stickSubText[i] = new TextBlock
            {
                Text = L.T("请转满一圈采样", "Rotate full circle"),
                FontSize = 11,
                Opacity = 0.66,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var col = new StackPanel { Spacing = 2, Children = { title, canvas, stickMetricText[i], stickSubText[i] } };
            Grid.SetColumn(col, i);
            discsGrid.Children.Add(col);
        }

        page.Children.Add(Card(discsGrid, new Thickness(10, 8, 10, 8)));

        // Bottom Card: L2 / R2 256-step native linearity
        var trigStack = new StackPanel { Spacing = 8 };
        trigStack.Children.Add(new TextBlock
        {
            Text = L.T("扳机 256 级线性覆盖（慢按至底检漏档）", "256-Step Trigger Linearity (Slow Press)"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.82
        });

        for (int i = 0; i < 2; i++)
        {
            var accent = i == 0 ? leftBrush : rightBrush;
            var headerRow = new Grid { ColumnSpacing = 8 };
            headerRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            headerRow.ColumnDefinitions.Add(new());
            headerRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

            var name = new TextBlock { Text = i == 0 ? "L2" : "R2", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = accent, VerticalAlignment = VerticalAlignment.Center };
            var liveTrack = new Grid { Height = 8, CornerRadius = new CornerRadius(4), Background = normalBgBrush, VerticalAlignment = VerticalAlignment.Center };
            var liveFill = new Border { Height = 8, CornerRadius = new CornerRadius(4), Background = accent, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            trigLiveFill[i] = liveFill;
            liveTrack.Children.Add(liveFill);
            int capIdx = i;
            liveTrack.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width > 0)
                    trigLiveFill[capIdx].Width = e.NewSize.Width * ((snap.HasFrame ? (capIdx == 0 ? snap.Latest.LT : snap.Latest.RT) : 0) / 255.0);
            };
            trigValText[i] = new TextBlock { Text = "0 / 255 · 0%", FontSize = 11.5, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center, MinWidth = 92, TextAlignment = TextAlignment.Right };

            headerRow.Children.Add(name);
            Grid.SetColumn(liveTrack, 1); headerRow.Children.Add(liveTrack);
            Grid.SetColumn(trigValText[i], 2); headerRow.Children.Add(trigValText[i]);

            // 64-bin micro coverage bar (each bin = 4 native steps out of 0..255)
            var binGrid = new Grid { ColumnSpacing = 1, Height = 8 };
            for (int b = 0; b < 64; b++)
            {
                binGrid.ColumnDefinitions.Add(new());
                var cell = new Border { CornerRadius = new CornerRadius(1), Background = normalBgBrush };
                Grid.SetColumn(cell, b);
                binGrid.Children.Add(cell);
                trigBinCells[i][b] = cell;
            }

            trigStack.Children.Add(new StackPanel { Spacing = 3, Children = { headerRow, binGrid } });
        }

        page.Children.Add(Card(trigStack, new Thickness(11, 8, 11, 9)));

        footerText.Text = L.T("建议死区：左 3% / 右 3%", "Suggested DZ: L 3% / R 3%");
        applyDeadzoneBtn = FooterButton(L.T("应用到当前方案", "Apply Deadzones"), () =>
        {
            app.ApplyRecommendedDeadzones(snap.RecLeftDeadzone, snap.RecRightDeadzone);
        }, accent: true);
        footerActions.Children.Add(ResetIconButton());
        footerActions.Children.Add(applyDeadzoneBtn);
    }

    // ==================== TAB 1: POLLING & LINK (Target <= 350 DIP) ====================
    void BuildLinkTab(StackPanel page, TextBlock footerText, StackPanel footerActions)
    {
        // Row 1: 3 Flat Metric Tiles
        var metrics = new Grid { ColumnSpacing = 8 };
        metrics.ColumnDefinitions.Add(new());
        metrics.ColumnDefinitions.Add(new());
        metrics.ColumnDefinitions.Add(new());

        Border Tile(string caption, out TextBlock val, out TextBlock sub, Brush accent)
        {
            val = new TextBlock { Text = "--", FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = accent };
            sub = new TextBlock { Text = caption, FontSize = 11, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis };
            return Card(new StackPanel { Spacing = 2, Children = { sub, val } }, new Thickness(10, 7, 10, 7));
        }

        var t0 = Tile(L.T("实测回报率", "Measured Rate"), out hzValueText, out _, leftBrush);
        var t1 = Tile(L.T("间隔抖动 σ", "Jitter σ"), out jitterValueText, out _, rightBrush);
        var t2 = Tile(L.T("3MHz 链路丢包", "Link Loss"), out lossValueText, out lossSubText, greenBrush);
        Grid.SetColumn(t0, 0); Grid.SetColumn(t1, 1); Grid.SetColumn(t2, 2);
        metrics.Children.Add(t0); metrics.Children.Add(t1); metrics.Children.Add(t2);
        page.Children.Add(metrics);

        // Row 2: 300-frame Distribution Histogram + Live Interval Sparkline
        var histStack = new StackPanel { Spacing = 7 };
        var histHead = new Grid();
        histHead.ColumnDefinitions.Add(new());
        histHead.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        histHead.Children.Add(new TextBlock { Text = L.T("最近 300 帧到达间隔分布", "Interval Distribution (300 frames)"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.84 });
        intervalRangeText = new TextBlock { Text = "-- ms", FontSize = 11, Opacity = 0.68, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(intervalRangeText, 1);
        histHead.Children.Add(intervalRangeText);
        histStack.Children.Add(histHead);

        string[] labels = ["≤ 1.5 ms (1000Hz)", "1.5–3 ms (500Hz)", "3–6 ms (250Hz)", "> 6 ms (波动/低速)"];
        string[] labelsEn = ["≤ 1.5 ms (1000Hz)", "1.5–3 ms (500Hz)", "3–6 ms (250Hz)", "> 6 ms (Slow/Spike)"];
        Brush[] barBrushes = [greenBrush, leftBrush, rightBrush, amberBrush];

        for (int i = 0; i < 4; i++)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(118) });
            row.ColumnDefinitions.Add(new());
            row.ColumnDefinitions.Add(new() { Width = new GridLength(38) });

            row.Children.Add(new TextBlock { Text = L.IsEnglish ? labelsEn[i] : labels[i], FontSize = 11.5, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center });
            var track = new Grid { Height = 9, CornerRadius = new CornerRadius(4), Background = normalBgBrush, VerticalAlignment = VerticalAlignment.Center };
            var bar = new Border { Height = 9, CornerRadius = new CornerRadius(4), Background = barBrushes[i], HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            histBars[i] = bar;
            track.Children.Add(bar);
            int hIdx = i;
            track.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width > 0 && snap.IntervalCount > 0)
                {
                    int cnt = hIdx switch { 0 => snap.Bucket1ms, 1 => snap.Bucket2ms, 2 => snap.Bucket4ms, _ => snap.Bucket8msPlus };
                    double ratio = cnt / (double)snap.IntervalCount;
                    histBars[hIdx].Width = Math.Max(ratio > 0 ? 3 : 0, e.NewSize.Width * ratio);
                }
            };
            Grid.SetColumn(track, 1);
            row.Children.Add(track);

            histPctText[i] = new TextBlock { Text = "0%", FontSize = 11.5, Opacity = 0.78, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(histPctText[i], 2);
            row.Children.Add(histPctText[i]);

            histStack.Children.Add(row);
        }

        // Compact sparkline canvas (380x58)
        var sparkCanvas = new Canvas { Height = 56, Margin = new Thickness(0, 3, 0, 0) };
        sparkCanvas.Children.Add(new Line { X1 = 0, Y1 = 28, X2 = 408, Y2 = 28, Stroke = mutedBrush, StrokeThickness = 1, StrokeDashArray = new() { 2, 3 } });
        sparkCanvas.Children.Add(new Line { X1 = 0, Y1 = 55, X2 = 408, Y2 = 55, Stroke = mutedBrush, StrokeThickness = 1 });
        sparkline = new Polyline { Stroke = leftBrush, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
        sparkCanvas.Children.Add(sparkline);
        histStack.Children.Add(sparkCanvas);

        page.Children.Add(Card(histStack, new Thickness(11, 8, 11, 8)));

        // Row 3: Transport, Pipeline Conversion Latency, and Battery / Charge ETA Strip
        var linkGrid = new Grid { ColumnSpacing = 10, RowSpacing = 4 };
        linkGrid.ColumnDefinitions.Add(new());
        linkGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        linkGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        linkGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        linkTransportText = new TextBlock { Text = L.T("等待手柄帧…", "Waiting for frames…"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        pipelineText = new TextBlock { Text = L.T("转换耗时 --", "Pipeline --"), FontSize = 12, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center };
        batteryStatusText = new TextBlock { Text = L.T("电池 · 需完整报告", "Battery · Full report required"), FontSize = 11.5, Opacity = 0.82, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        chargeEtaText = new TextBlock { Text = L.T("未在充电", "Not charging"), FontSize = 11.5, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center };
        linkGrid.Children.Add(linkTransportText);
        Grid.SetColumn(pipelineText, 1);
        linkGrid.Children.Add(pipelineText);
        Grid.SetRow(batteryStatusText, 1);
        linkGrid.Children.Add(batteryStatusText);
        Grid.SetRow(chargeEtaText, 1);
        Grid.SetColumn(chargeEtaText, 1);
        linkGrid.Children.Add(chargeEtaText);
        page.Children.Add(Card(linkGrid, new Thickness(11, 7, 11, 7)));

        footerText.Text = L.T("已采 0 帧 · 板载 3MHz 时钟校验", "0 frames · 3MHz clock sync");
        usbOcBtn = FooterButton(L.T("1000Hz 驱动页", "1000Hz Setup"), () => app.OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false));
        btDiagBtn = FooterButton(L.T("蓝牙低速排查", "BT Rate Guide"), async () =>
        {
            if (App.Testing || btDiagBusy) return;
            btDiagBusy = true;
            try
            {
                long capturedDevGen = lastRenderedDevGen;
                if (!lastRenderedConnected || lastBtIssue == BtPollingIssue.None)
                    return;
                string radio = await System.Threading.Tasks.Task.Run(BluetoothProbe.GetPrimaryRadioName);
                if (app.IsQuitting || host.Route != CompanionRoute.Telemetry || !ReferenceEquals(host.Telemetry, this) ||
                    activeTab != 1 || host.XamlRoot == null ||
                    !lastRenderedConnected || lastRenderedDevGen != capturedDevGen || lastBtIssue == BtPollingIssue.None)
                    return;
                var issue = lastBtIssue;
                int rate = lastBtIssueRate;
                bool? full = lastBtIssueFull;
                long ka = app.engine?.BtKeepAliveSent ?? 0;
                string title = BtPollingAdvisor.BuildTroubleshootingTitle(issue);
                string body = BtPollingAdvisor.BuildTroubleshootingBody(issue, rate, full, app.General.BtAntiSniff, ka, radio, StoreEnv.IsStoreBuild);
                await app.ShowMessageAsync(host.XamlRoot, host.RequestedTheme, title, body);
            }
            catch { }
            finally { btDiagBusy = false; }
        });
        btDiagBtn.Visibility = Visibility.Collapsed;
        footerActions.Children.Add(ResetIconButton());
        footerActions.Children.Add(usbOcBtn);
        footerActions.Children.Add(btDiagBtn);
    }

    // ==================== TAB 2: BUTTONS & TOUCH (Target <= 360 DIP) ====================
    // Standard DualSense buttons (18) — touchpad click & left/right pad are merged into the Touchpad visual below.
    static readonly (int Bit, string Zh, string En)[] StandardButtonDefs =
    [
        (0, "□", "□"), (1, "×", "×"), (2, "○", "○"), (3, "△", "△"),
        (4, "↑", "↑"), (5, "↓", "↓"), (6, "←", "←"), (7, "→", "→"),
        (10, "L1", "L1"), (11, "R1", "R1"), (14, "L2", "L2"), (15, "R2", "R2"),
        (12, "L3", "L3"), (13, "R3", "R3"), (8, "创建", "Cre"), (9, "选项", "Opt"),
        (16, "PS", "PS"), (18, "静音", "Mute")
    ];

    // DualSense Edge adds FnL, FnR, Left Paddle, Right Paddle (22 total).
    static readonly (int Bit, string Zh, string En)[] EdgeExtraButtonDefs =
    [
        (19, "FnL", "FnL"), (20, "FnR", "FnR"), (21, "左背", "LBk"), (22, "右背", "RBk")
    ];

    void BuildInputsTab(StackPanel page, TextBlock footerText, StackPanel footerActions)
    {
        bool isEdge = ProtocolTheme.IsEdge(app.CurrentStatusSnapshot.Model);
        builtForEdge = isEdge;
        var defs = isEdge ? [.. StandardButtonDefs, .. EdgeExtraButtonDefs] : StandardButtonDefs;
        int cols = isEdge ? 8 : 6;
        int rows = (defs.Length + cols - 1) / cols;

        // Top Card: Device-Aware Button Matrix + Chatter Status
        var btnStack = new StackPanel { Spacing = 6 };
        var btnHead = new Grid();
        btnHead.ColumnDefinitions.Add(new());
        btnHead.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        btnHead.Children.Add(new TextBlock { Text = L.T("按键", "Buttons"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.84 });
        pulseSummaryText = new TextBlock { Text = L.T("最短脉宽 -- · 0 项连击", "Min pulse -- · 0 chatter"), FontSize = 11.5, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(pulseSummaryText, 1);
        btnHead.Children.Add(pulseSummaryText);
        btnStack.Children.Add(btnHead);

        var matrix = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        for (int c = 0; c < cols; c++) matrix.ColumnDefinitions.Add(new());
        for (int r = 0; r < rows; r++) matrix.RowDefinitions.Add(new() { Height = GridLength.Auto });

        for (int i = 0; i < defs.Length; i++)
        {
            var def = defs[i];
            var lbl = new TextBlock
            {
                Text = L.IsEnglish ? def.En : def.Zh,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var cap = new Border
            {
                Height = 26,
                CornerRadius = new CornerRadius(5),
                Background = normalBgBrush,
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                Child = lbl
            };
            btnCapsules[def.Bit] = cap;
            btnLabels[def.Bit] = lbl;
            Grid.SetRow(cap, i / cols);
            Grid.SetColumn(cap, i % cols);
            matrix.Children.Add(cap);
        }
        btnStack.Children.Add(matrix);
        page.Children.Add(Card(btnStack, new Thickness(10, 8, 10, 8)));

        // Bottom 2-Column Row: Touchpad (merged press + left/right zone + 2-finger trace) + Gyro
        var bottomGrid = new Grid { ColumnSpacing = 8 };
        bottomGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1.22, GridUnitType.Star) });
        bottomGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1.0, GridUnitType.Star) });

        // Left: 52:23 Touchpad (208x92) with integrated Left/Right click highlight zones
        var touchCanvas = new Canvas { Width = 208, Height = 92, HorizontalAlignment = HorizontalAlignment.Center };
        padOutline = new Border
        {
            Width = 208, Height = 92, CornerRadius = new CornerRadius(7),
            Background = normalBgBrush, BorderBrush = mutedBrush, BorderThickness = new Thickness(1)
        };
        touchCanvas.Children.Add(padOutline);

        padLeftFill = new Border
        {
            Width = 103, Height = 90, CornerRadius = new CornerRadius(6, 0, 0, 6),
            Background = leftFillBrush, Opacity = 0
        };
        Canvas.SetLeft(padLeftFill, 1); Canvas.SetTop(padLeftFill, 1);
        touchCanvas.Children.Add(padLeftFill);

        padRightFill = new Border
        {
            Width = 103, Height = 90, CornerRadius = new CornerRadius(0, 6, 6, 0),
            Background = rightFillBrush, Opacity = 0
        };
        Canvas.SetLeft(padRightFill, 104); Canvas.SetTop(padRightFill, 1);
        touchCanvas.Children.Add(padRightFill);

        touchCanvas.Children.Add(new Line { X1 = 104, Y1 = 4, X2 = 104, Y2 = 88, Stroke = mutedBrush, StrokeThickness = 1, StrokeDashArray = new() { 2, 3 } });

        trail1Line = new Polyline { Stroke = leftBrush, StrokeThickness = 1.8, Opacity = 0.72, StrokeLineJoin = PenLineJoin.Round };
        trail2Line = new Polyline { Stroke = rightBrush, StrokeThickness = 1.8, Opacity = 0.72, StrokeLineJoin = PenLineJoin.Round };
        finger1Dot = new Ellipse { Width = 9, Height = 9, Fill = leftBrush, Visibility = Visibility.Collapsed };
        finger2Dot = new Ellipse { Width = 9, Height = 9, Fill = rightBrush, Visibility = Visibility.Collapsed };
        touchCanvas.Children.Add(trail1Line);
        touchCanvas.Children.Add(trail2Line);
        touchCanvas.Children.Add(finger1Dot);
        touchCanvas.Children.Add(finger2Dot);

        touchCoordText = new TextBlock { Text = L.T("触控板待机", "Touchpad idle"), FontSize = 11, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center };
        var touchCard = Card(new StackPanel
        {
            Spacing = 5,
            Children =
            {
                new TextBlock { Text = L.T("触控板", "Touchpad"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.84 },
                touchCanvas,
                touchCoordText
            }
        }, new Thickness(10, 8, 10, 8));
        Grid.SetColumn(touchCard, 0);
        bottomGrid.Children.Add(touchCard);

        // Right: 6-Axis IMU / Gyro
        gyroNoiseText = new TextBlock { Text = L.T("陀螺仪底噪：--", "Gyro RMS: --"), FontSize = 11.5 };
        accelNoiseText = new TextBlock { Text = L.T("加速度底噪：--", "Accel RMS: --"), FontSize = 11.5 };
        imuLiveText = new TextBlock { Text = "G (0, 0, 0)\nA (0, 0, 0)", FontSize = 11, Opacity = 0.68, LineHeight = 17 };
        var imuCard = Card(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = L.T("陀螺仪", "Gyro"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.84 },
                gyroNoiseText,
                accelNoiseText,
                imuLiveText
            }
        }, new Thickness(10, 8, 10, 8));
        Grid.SetColumn(imuCard, 1);
        bottomGrid.Children.Add(imuCard);

        page.Children.Add(bottomGrid);

        footerText.Text = L.T("陀螺仪偏置：默认", "Gyro bias: Default");
        var outTestMenu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight };
        void ShowTempFooter(string text, int ms = 2200)
        {
            tempFooterText = text;
            tempFooterUntil = Environment.TickCount64 + ms;
            footerText.Text = text;
        }
        void AddRumbleItem(string label, int mask)
        {
            var mi = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = "\uE877", FontFamily = GlassBackdrop.IconFont } };
            mi.Click += async (_, _) =>
            {
                var cur = app.engine?.Current;
                bool isBt = cur != null && (cur.Raw is Frame rf ? rf.BT : cur.ProbedBluetooth);
                var eff = app.engine?.Desired.ForTransport(isBt);
                if (app.Paused)
                {
                    ShowTempFooter(L.T("手柄已暂停，请先恢复后再测试震动", "Controller paused — resume to test rumble"), 2600);
                }
                else if (app.engine is { } eng && cur is { Virtual: true, Raw: not null } && eff is { Virtual: true })
                {
                    if (eff.Rumble == 0)
                    {
                        ShowTempFooter(L.T("震动强度为 0%，请先在主面板调高", "Rumble is 0%; raise on main flyout"));
                        return;
                    }
                    eng.TestRumble(mask);
                    app.quickView.Orb.TriggerRumbleShake(320);
                    ShowTempFooter($"{label} · {eff.Rumble}%");
                }
                else if (cur is { Connected: true } && eff is { Virtual: true })
                {
                    ShowTempFooter(cur.Warning.Length > 0
                        ? L.T("虚拟模式驱动或权限未就绪，请先打开功能体检", "Virtual mode not ready — open Setup Check")
                        : L.T("正在等待虚拟手柄就绪，请稍候重试", "Waiting for virtual controller to initialize"), 3500);
                }
                else if (cur is { Released: true, ProbedConnected: true, ProbedBluetooth: false } && eff?.Mode == OutputMode.Direct && !App.Testing)
                {
                    ShowTempFooter(L.T("正在触发直连触觉测试…", "Testing direct USB haptics…"), 3000);
                    long startGen = cur.DeviceGeneration;
                    try
                    {
                        ShowTempFooter(await System.Threading.Tasks.Task.Run(() => AudioGuard.PlayQuadHapticsTest(
                            () => app.engine?.TryWriteDirectUsbRestoreAudioHaptics(startGen) == true)));
                    }
                    catch (Exception ex) { ShowTempFooter(L.T("触觉测试失败：", "Haptics test failed: ") + ex.Message); }
                }
                else if (cur is { ProbedConnected: true, ProbedBluetooth: true })
                {
                    ShowTempFooter(cur.Warning.Length > 0
                        ? L.T("蓝牙全功能驱动/权限未就绪，请打开功能体检", "BT full mode not ready — open Setup Check")
                        : L.T("蓝牙直连暂不支持测震，请切至全功能（DS5 / Xbox）模式", "Switch to Wireless Full (DS5 / Xbox) to test BT rumble"), 3500);
                }
                else if (cur is { Connected: true } && eff?.Mode == OutputMode.Keyboard)
                {
                    ShowTempFooter(L.T("键盘模式不支持测震，请切至虚拟手柄模式", "Keyboard mode has no rumble; switch to a virtual controller mode"), 3000);
                }
                else
                {
                    ShowTempFooter(L.T("请先连接手柄后测试震动", "Connect a controller to test rumble"));
                }
            };
            outTestMenu.Items.Add(mi);
        }
        AddRumbleItem(L.T("左侧震动", "Left Rumble"), 0x7500);
        AddRumbleItem(L.T("右侧震动", "Right Rumble"), 0x0075);
        AddRumbleItem(L.T("双侧震动", "Both Motors"), 0x6565);
        outTestMenu.Items.Add(new MenuFlyoutSeparator());
        var chimeItem = new MenuFlyoutItem { Text = L.T("扬声器试听", "Speaker Chime"), Icon = new FontIcon { Glyph = "\uE767", FontFamily = GlassBackdrop.IconFont } };
        chimeItem.Click += async (_, _) =>
        {
            if (App.Testing) return;
            var cur = app.engine?.Current;
            bool preferVirtual = cur is { Virtual: true } && (cur.Raw is Frame rf ? rf.BT : cur.ProbedBluetooth);
            ShowTempFooter(L.T("正在播放提示音…", "Playing speaker chime…"), 3000);
            try { ShowTempFooter(await System.Threading.Tasks.Task.Run(() => AudioGuard.PlaySpeakerChime(preferVirtual, strictScope: preferVirtual))); }
            catch (Exception ex) { ShowTempFooter(L.T("试听失败：", "Chime failed: ") + ex.Message); }
        };
        outTestMenu.Items.Add(chimeItem);

        var outTestBtn = new Button
        {
            Content = L.T("震动 ▾", "Rumble ▾"),
            Height = 30,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            Flyout = outTestMenu
        };
        ToolTipService.SetToolTip(outTestBtn, L.T("左右马达震动与扬声器试听测试", "Left/Right/Dual motor rumble & speaker chime tests"));

        loadTestBtn = FooterButton(L.T("带载扳机", "Trigger Load"), () => app.engine?.TestTriggerLoad(2000));
        calibrateBtn = FooterButton(L.T("静置校准", "Calibrate"), () =>
        {
            if (app.engine != null) app.engine.Calibrate = true;
        }, accent: true);
        footerActions.Children.Add(ResetIconButton());
        footerActions.Children.Add(outTestBtn);
        footerActions.Children.Add(loadTestBtn);
        footerActions.Children.Add(calibrateBtn);
    }

    // ==================== 30 Hz ZERO-ALLOCATION LIVE RENDER ====================
    internal void Render(Status s, TextBlock footerText)
    {
        UpdateThemeBrushes();
        bool curBt = s.Raw is Frame rfCur ? rfCur.BT : s.ProbedBluetooth;
        if (!s.Connected)
        {
            if (lastRenderedConnected)
                app.ActiveTelemetry.Reset();
        }
        else
        {
            if (lastRenderedBt.HasValue && lastRenderedBt.Value != curBt)
                app.ActiveTelemetry.Reset();
            if (s.DeviceGeneration > 0)
                app.ActiveTelemetry.BindDeviceGeneration(s.DeviceGeneration);
        }
        lastRenderedDevGen = s.DeviceGeneration;
        lastRenderedBt = s.Connected ? curBt : null;
        lastRenderedConnected = s.Connected;
        app.ActiveTelemetry.CopyTo(snap);

        switch (activeTab)
        {
            case 0: RenderSticksTab(footerText); break;
            case 1: RenderLinkTab(s, footerText); break;
            default:
                if (ProtocolTheme.IsEdge(s.Model) != builtForEdge)
                {
                    host.SelectTelemetryTab(2);
                    return;
                }
                RenderInputsTab(footerText);
                break;
        }
    }

    void RenderSticksTab(TextBlock footerText)
    {
        const double center = 66.0;
        const double unitR = 46.0;

        RenderStickDisc(0, snap.HasFrame ? snap.Latest.LX : (byte)128, snap.HasFrame ? snap.Latest.LY : (byte)128,
            snap.LeftSectors, snap.LeftScatterX, snap.LeftScatterY, snap.LeftScatterCount,
            snap.LeftCircularityErrorPct, snap.LeftCoverageSectors, snap.LeftRestDriftPct, snap.LeftOverPct, center, unitR);

        RenderStickDisc(1, snap.HasFrame ? snap.Latest.RX : (byte)128, snap.HasFrame ? snap.Latest.RY : (byte)128,
            snap.RightSectors, snap.RightScatterX, snap.RightScatterY, snap.RightScatterCount,
            snap.RightCircularityErrorPct, snap.RightCoverageSectors, snap.RightRestDriftPct, snap.RightOverPct, center, unitR);

        RenderTrigger(0, snap.HasFrame ? snap.Latest.LT : (byte)0, snap.LtUniqueSteps, snap.LtBins, leftBrush);
        RenderTrigger(1, snap.HasFrame ? snap.Latest.RT : (byte)0, snap.RtUniqueSteps, snap.RtBins, rightBrush);

        footerText.Text = L.F("建议最小死区：左 {0}% / 右 {1}%", "Suggested DZ: L {0}% / R {1}%", snap.RecLeftDeadzone, snap.RecRightDeadzone);
    }

    void RenderStickDisc(int idx, byte rawX, byte rawY, float[] sectors, float[] sx, float[] sy, int sCount,
        double errPct, int covered, double restPct, double overPct, double center, double unitR)
    {
        double nx = (rawX - 127.5) / 127.5;
        double ny = (rawY - 127.5) / 127.5;
        Canvas.SetLeft(stickDots[idx], center + nx * unitR - 4);
        Canvas.SetTop(stickDots[idx], center + ny * unitR - 4);

        var pts = new PointCollection();
        if (covered >= 4)
        {
            for (int k = 0; k < TelemetryCollector.Sectors; k++)
            {
                double r = sectors[k];
                if (r < 0.05) continue;
                double ang = (k + 0.5) * (Math.PI * 2.0 / TelemetryCollector.Sectors);
                double clamped = Math.Min(r, 1.32);
                pts.Add(new Point(center + Math.Cos(ang) * clamped * unitR, center + Math.Sin(ang) * clamped * unitR));
            }
        }
        envelopes[idx].Points = pts;
        envelopes[idx].Stroke = overPct > 45 ? amberBrush : (idx == 0 ? leftBrush : rightBrush);
        envelopes[idx].Fill = overPct > 45 ? amberFillBrush : (idx == 0 ? leftFillBrush : rightFillBrush);

        int showScatter = Math.Min(sCount, scatterDots[idx].Length);
        int start = sCount - showScatter;
        for (int k = 0; k < scatterDots[idx].Length; k++)
        {
            var dot = scatterDots[idx][k];
            if (k < showScatter)
            {
                dot.Visibility = Visibility.Visible;
                Canvas.SetLeft(dot, center + sx[start + k] * unitR - 1.6);
                Canvas.SetTop(dot, center + sy[start + k] * unitR - 1.6);
            }
            else dot.Visibility = Visibility.Collapsed;
        }

        string errStr = covered >= 8 ? $"{errPct:F1}%" : "--";
        stickMetricText[idx].Text = L.F("误差 {0} · 回中 {1:F1}%", "Err {0} · Center {1:F1}%", errStr, restPct);
        stickSubText[idx].Text = covered >= 48
            ? L.F("已覆 {0}/64 扇区 · 坐标 ({1},{2})", "{0}/64 sectors · ({1},{2})", covered, rawX, rawY)
            : L.F("转满一圈 ({0}/64) · ({1},{2})", "Rotate full ({0}/64) · ({1},{2})", covered, rawX, rawY);
    }

    void RenderTrigger(int idx, byte val, int uniqueSteps, byte[] bins, SolidColorBrush accent)
    {
        if (trigLiveFill[idx].Parent is FrameworkElement parent && parent.ActualWidth > 0)
            trigLiveFill[idx].Width = parent.ActualWidth * (val / 255.0);
        int covPct = (int)Math.Round(uniqueSteps * 100.0 / 256.0);
        trigValText[idx].Text = $"{val,3}/255 · {covPct}%";

        for (int b = 0; b < 64; b++)
        {
            byte hits = bins[b];
            var cell = trigBinCells[idx][b];
            if (hits == 0) { cell.Background = normalBgBrush; cell.Opacity = 1.0; }
            else if (hits < 4) { cell.Background = amberBrush; cell.Opacity = 0.72; }
            else { cell.Background = accent; cell.Opacity = 0.92; }
        }
    }

    void RenderLinkTab(Status s, TextBlock footerText)
    {
        if (hzValueText == null || jitterValueText == null || lossValueText == null || intervalRangeText == null || linkTransportText == null || pipelineText == null || sparkline == null)
            return;

        bool isBt = s.Connected && (s.Raw is Frame rfBt ? rfBt.BT : s.ProbedBluetooth);
        bool snapGenMatches = s.DeviceGeneration <= 0 || snap.DeviceGeneration == s.DeviceGeneration;
        bool snapMatchesConn = s.Connected && snap.HasFrame && snap.Latest.BT == isBt && snapGenMatches;
        bool snapFresh = snapMatchesConn && (App.Testing || snap.LastSampleWallMs == 0 || Environment.TickCount64 - snap.LastSampleWallMs <= 5000);
        bool? isFull = !s.Connected
            ? null
            : s.Raw is Frame rfFull
                ? rfFull.Full
                : snapFresh
                    ? snap.Latest.Full
                    : (s.PassiveReportKnown ? s.PassiveFull : (bool?)null);
        int displayHz = !s.Connected ? 0 : (snapFresh && snap.MeasuredHz > 0 ? snap.MeasuredHz : s.Rate);
        var btIssue = BtPollingAdvisor.Evaluate(s.Connected, isBt, displayHz, isFull, s.Released);
        lastBtIssue = btIssue;
        lastBtIssueRate = displayHz;
        lastBtIssueFull = isFull;

        hzValueText.Text = displayHz > 0 ? $"{displayHz} Hz" : "--";
        hzValueText.Foreground = btIssue != BtPollingIssue.None ? amberBrush : leftBrush;
        jitterValueText.Text = snapFresh && snap.IntervalCount >= 4 ? $"{snap.JitterSigmaMs:F2} ms" : "--";
        lossValueText.Text = snapFresh && snap.HasSensorClock ? $"{snap.PacketLossPct:F2}%" : "--";
        lossValueText.Foreground = snapFresh && snap.PacketLossPct >= 1.0 ? amberBrush : greenBrush;

        int total = Math.Max(1, snap.IntervalCount);
        int[] counts = [snap.Bucket1ms, snap.Bucket2ms, snap.Bucket4ms, snap.Bucket8msPlus];
        for (int i = 0; i < 4; i++)
        {
            double ratio = snapFresh && snap.IntervalCount > 0 ? counts[i] / (double)total : 0;
            histPctText[i].Text = $"{(int)Math.Round(ratio * 100)}%";
            if (histBars[i].Parent is FrameworkElement track && track.ActualWidth > 0)
                histBars[i].Width = Math.Max(ratio > 0 ? 3 : 0, track.ActualWidth * ratio);
        }

        intervalRangeText.Text = snapFresh && snap.IntervalCount >= 2
            ? L.F("均 {0:F2} · 范围 {1:F2}–{2:F2} ms", "Avg {0:F2} · {1:F2}–{2:F2} ms", snap.AvgIntervalMs, snap.MinIntervalMs, snap.MaxIntervalMs)
            : L.T("等待连续帧…", "Waiting for frames…");

        var pts = new PointCollection();
        int n = snapFresh ? snap.IntervalCount : 0;
        if (n >= 2)
        {
            double maxScale = Math.Max(8.0, Math.Min(24.0, snap.MaxIntervalMs * 1.15));
            for (int i = 0; i < n; i++)
            {
                double x = i * (406.0 / Math.Max(1, n - 1));
                double y = 54.0 - Math.Min(1.0, snap.IntervalsMs[i] / maxScale) * 50.0;
                pts.Add(new Point(x, y));
            }
        }
        sparkline.Points = pts;

        string transport = !s.Connected
            ? L.T("未检测到手柄", "No controller")
            : isBt
                ? (isFull switch
                {
                    true => L.T("蓝牙 · 完整报告 (78B)", "Bluetooth · Full (78B)"),
                    false => L.T("蓝牙 · 基础报告 (10B)", "Bluetooth · Basic (10B)"),
                    null => L.T("蓝牙已连接", "Bluetooth Connected")
                })
                : (isFull == true ? L.T("USB · 完整报告 (64B)", "USB · Full (64B)") : L.T("USB 已连接", "USB Connected"));
        if (btIssue != BtPollingIssue.None)
            transport += BtPollingAdvisor.TelemetryTransportSuffix(btIssue);
        linkTransportText.Text = transport;
        linkTransportText.Foreground = btIssue != BtPollingIssue.None ? amberBrush : inkBrush;

        pipelineText.Text = snapFresh && snap.HasPipelineTiming
            ? L.F("转换耗时 {0:F0} µs（峰 {1:F0}）", "Pipeline {0:F0} µs (pk {1:F0})", snap.PipelineAvgUs, snap.PipelineMaxUs)
            : (s.Released ? L.T("直连模式 · 零转换", "Direct · Zero translation") : L.T("转换耗时 --", "Pipeline --"));

        if (batteryStatusText != null && chargeEtaText != null)
        {
            var eta = s.EffectiveChargeEta;
            batteryStatusText.Text = ChargeEtaFormatter.FormatTelemetrySummary(s.EffectiveBattery, eta);
            chargeEtaText.Text = ChargeEtaFormatter.FormatTelemetryEta(eta);
            bool activeCharge = eta.IsCharging || eta.IsCharged;
            chargeEtaText.Foreground = activeCharge ? greenBrush : inkBrush;
            chargeEtaText.Opacity = activeCharge ? 0.96 : 0.72;
        }

        footerText.Text = !snapFresh
            ? L.T("已采 0 帧 · 板载 3MHz 时钟校验", "0 frames · 3MHz clock sync")
            : snap.HasSensorClock
                ? L.F("已采 {0} 帧 · 丢帧 {1}/{2}", "{0} frames · Lost {1}/{2}", snap.TotalSamples, snap.DroppedFrames, snap.ExpectedFrames)
                : L.F("已采 {0} 帧 · 3MHz 同步中", "{0} frames · Syncing 3MHz", snap.TotalSamples);

        if (usbOcBtn != null)
            usbOcBtn.Visibility = isBt ? Visibility.Collapsed : Visibility.Visible;
        if (btDiagBtn != null)
            btDiagBtn.Visibility = isBt && btIssue != BtPollingIssue.None ? Visibility.Visible : Visibility.Collapsed;
    }

    void RenderInputsTab(TextBlock footerText)
    {
        if (pulseSummaryText == null || trail1Line == null || trail2Line == null || finger1Dot == null || finger2Dot == null || touchCoordText == null || gyroNoiseText == null || accelNoiseText == null || imuLiveText == null)
            return;

        int liveBits = snap.HasFrame ? snap.Latest.Bits : 0;
        foreach (var (bit, cap) in btnCapsules)
        {
            bool pressed = (liveBits & (1 << bit)) != 0;
            bool chatter = (snap.ChatterMask & (1 << bit)) != 0;
            cap.Background = pressed ? pressedBgBrush : (chatter ? amberFillBrush : normalBgBrush);
            cap.BorderBrush = chatter ? amberBrush : (pressed ? inkBrush : transparentBrush);
            btnLabels[bit].Foreground = pressed ? whiteBrush : (chatter ? amberBrush : inkBrush);
        }

        string pulseStr = snap.ShortestPulseMs > 0 ? $"{snap.ShortestPulseMs:F1} ms" : "--";
        pulseSummaryText.Text = snap.ChatterCount > 0
            ? L.F("最短 {0} · ⚠ {1} 项连击(<15ms)", "Min {0} · ⚠ {1} chatter", pulseStr, snap.ChatterCount)
            : L.F("最短脉宽 {0} · 0 项连击", "Min pulse {0} · 0 chatter", pulseStr);
        pulseSummaryText.Foreground = snap.ChatterCount > 0 ? amberBrush : inkBrush;

        // Touchpad 52:23 mapping (1920x1080 -> 208x92)
        static Point ToPad(int x, int y) => new(Math.Clamp(x / 1920.0, 0, 1) * 204.0 + 2, Math.Clamp(y / 1080.0, 0, 1) * 88.0 + 2);
        var t1 = new PointCollection();
        for (int i = 0; i < snap.Trail1Count; i++) t1.Add(ToPad(snap.Trail1X[i], snap.Trail1Y[i]));
        trail1Line.Points = t1;
        var t2 = new PointCollection();
        for (int i = 0; i < snap.Trail2Count; i++) t2.Add(ToPad(snap.Trail2X[i], snap.Trail2Y[i]));
        trail2Line.Points = t2;

        if (snap.HasFrame && snap.Latest.Finger >= 0)
        {
            var p1 = ToPad(snap.Latest.TouchX, snap.Latest.TouchY);
            Canvas.SetLeft(finger1Dot, p1.X - 4.5); Canvas.SetTop(finger1Dot, p1.Y - 4.5);
            finger1Dot.Visibility = Visibility.Visible;
        }
        else finger1Dot.Visibility = Visibility.Collapsed;

        if (snap.HasFrame && snap.Latest.Finger2 >= 0)
        {
            var p2 = ToPad(snap.Latest.TouchX2, snap.Latest.TouchY2);
            Canvas.SetLeft(finger2Dot, p2.X - 4.5); Canvas.SetTop(finger2Dot, p2.Y - 4.5);
            finger2Dot.Visibility = Visibility.Visible;
        }
        else finger2Dot.Visibility = Visibility.Collapsed;

        // Merged touchpad press + Left/Right half highlight directly inside the 52:23 Touchpad canvas
        bool padClick = (liveBits & (1 << 17)) != 0;
        bool padLeftClick = (liveBits & (1 << 23)) != 0;
        bool padRightClick = (liveBits & (1 << 24)) != 0;
        if (padOutline != null)
        {
            padOutline.BorderBrush = padClick ? pressedBgBrush : mutedBrush;
            padOutline.BorderThickness = new Thickness(padClick ? 1.8 : 1.0);
        }
        if (padLeftFill != null)
            padLeftFill.Opacity = padLeftClick ? 0.95 : (padClick && !padRightClick ? 0.45 : 0.0);
        if (padRightFill != null)
            padRightFill.Opacity = padRightClick ? 0.95 : (padClick && !padLeftClick ? 0.45 : 0.0);

        string pressPrefix = padLeftClick ? L.T("左按 · ", "L-Click · ")
            : padRightClick ? L.T("右按 · ", "R-Click · ")
            : padClick ? L.T("按下 · ", "Click · ")
            : "";
        if (snap.HasFrame && snap.Latest.Contacts > 0)
        {
            touchCoordText.Text = pressPrefix + (snap.Latest.Contacts == 2
                ? $"1({snap.Latest.TouchX},{snap.Latest.TouchY}) · 2({snap.Latest.TouchX2},{snap.Latest.TouchY2})"
                : $"({snap.Latest.TouchX}, {snap.Latest.TouchY})");
        }
        else if (padClick)
        {
            touchCoordText.Text = padLeftClick ? L.T("触控板左区按下", "Left Pad Clicked")
                : padRightClick ? L.T("触控板右区按下", "Right Pad Clicked")
                : L.T("触控板按下", "Touchpad Clicked");
        }
        else touchCoordText.Text = L.T("触控板待机", "Touchpad idle");

        // 6-Axis IMU
        if (snap.ImuSampleCount >= 8)
        {
            gyroNoiseText.Text = L.F("陀螺仪底噪：{0:F1}", "Gyro RMS: {0:F1}", snap.GyroNoiseRms);
            accelNoiseText.Text = L.F("加速度底噪：{0:F1}", "Accel RMS: {0:F1}", snap.AccelNoiseRms);
            imuLiveText.Text = $"G ({snap.Latest.Pitch}, {snap.Latest.Yaw}, {snap.Latest.Roll})\nA ({snap.Latest.AccelX}, {snap.Latest.AccelY}, {snap.Latest.AccelZ})";
        }
        else
        {
            gyroNoiseText.Text = L.T("陀螺仪底噪：--", "Gyro RMS: --");
            accelNoiseText.Text = L.T("加速度底噪：--", "Accel RMS: --");
            imuLiveText.Text = L.T("完整报告模式下可用", "Requires full report");
        }

        if (Environment.TickCount64 < tempFooterUntil && tempFooterText.Length > 0)
        {
            footerText.Text = tempFooterText;
            return;
        }
        bool cal = app.engine?.GyroCalibrating == true;
        bool calDone = app.engine?.GyroCalibrated == true;
        footerText.Text = cal
            ? L.T("正在静置校准陀螺仪…", "Calibrating gyro…")
            : calDone ? L.T("陀螺仪偏置：已校准", "Gyro bias: Calibrated") : L.T("陀螺仪偏置：默认", "Gyro bias: Default");
    }
}
