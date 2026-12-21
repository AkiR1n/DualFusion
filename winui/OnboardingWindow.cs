using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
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

namespace DualFusion;

// Centered 596x336 landscape 2-step OOBE card matching DualFusion's native Fluent 2 styling:
// living DualCircleOrb anchor on the left, 1px hairline, frameless minimal rows on the right.
internal sealed class OnboardingWindow : IDisposable
{
    internal const int WidthDip = 596;
    internal const int HeightDip = 336;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    static extern nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);

    const uint WmNcLButtonDown = 0x00A1;
    const nint HtCaption = 2;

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
    readonly DualCircleOrb orb;
    readonly TextBlock leftTitle;
    readonly TextBlock leftSub;

    // Right header
    readonly TextBlock rightTitle;
    readonly Button closeBtn;

    // Right body container + 2 step panels
    readonly Grid bodyHost;
    readonly Grid step1Panel;
    readonly Grid step2Panel;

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
    bool hidInstalled;
    bool hidInitialized;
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

    internal bool IsVisible => !disposed && !closing && window.AppWindow.IsVisible;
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

        var leftCenter = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 0),
            IsHitTestVisible = false,
            Children = { orb, leftTitle, leftSub }
        };

        var leftColumn = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Children = { brandRow, leftCenter }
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
            hidDesiredOn = hidToggle.IsOn;
            UpdateVisuals();
            if (hidDesiredOn) orb.FireSignalPulse();
        };
        hidDownloadBtn = MakeActionButton(L.T("下载 ↗", "Get ↗"), () => StoreEnv.OpenUrl(StoreEnv.HidHideUrl));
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

        bodyHost = new Grid { Children = { step1Panel, step2Panel } };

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
            else SetStep(1);
        };

        pipsPager = new PipsPager
        {
            NumberOfPages = 2,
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
            if (!closing) app.OnOnboardingWindowClosedUnexpectedly();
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

    void AttachDrag(UIElement el)
    {
        el.PointerPressed += (_, e) =>
        {
            if (App.Testing || busy) return;
            var pt = e.GetCurrentPoint(el);
            if (!pt.Properties.IsLeftButtonPressed) return;
            if (e.OriginalSource is DependencyObject dep)
            {
                for (var cur = dep; cur != null; cur = VisualTreeHelper.GetParent(cur))
                {
                    if (cur is Button or ToggleSwitch or CheckBox) return;
                    if (ReferenceEquals(cur, el)) break;
                }
            }
            ReleaseCapture();
            SendMessageW(hwnd, WmNcLButtonDown, HtCaption, 0);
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
        if (disposed) return;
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
        pollTimer.Stop();
        orb.CancelFusionIntro();
        try { window.Close(); } catch { }
        Dispose();
    }

    internal void SetStep(int nextStep)
    {
        int clamped = nextStep == 2 ? 2 : 1;
        if (clamped != step) orb.CancelFusionIntro();
        step = clamped;
        lastError = null;
        step1Panel.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        step2Panel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (step == 2 && !App.Testing) RefreshEnvironmentAsync();
        UpdateVisuals();
    }

    internal void OnDeviceChanged()
    {
        if (!disposed && IsVisible && !App.Testing) RefreshEnvironmentAsync();
    }

    internal void ApplyLanguage()
    {
        usbTitle.Text = L.T("USB 有线", "USB Wired");
        usbSub.Text = L.T("插线即用 · 触觉与音频", "Plug & play · haptics & audio");
        btTitle.Text = L.T("蓝牙无线", "Bluetooth");
        hidTitle.Text = L.T("防双输入（HidHide）", "HidHide Cloaking");
        hidSub.Text = L.T("虚拟模式隐藏实体手柄", "Hide physical pad in virtual modes");
        hidDownloadBtn.Content = L.T("下载 ↗", "Get ↗");
        btFullTitle.Text = L.T("蓝牙全功能（DS5）", "Wireless Full (DS5)");
        vigemTitle.Text = "ViGEmBus";
        vigemSub.Text = L.T("Xbox / DS4 驱动", "Xbox / DS4 driver");
        vigemDownloadBtn.Content = L.T("下载 ↗", "Get ↗");
        ocTitle.Text = "USB 1000Hz";
        ocSub.Text = L.T("免关内存完整性", "HVCI-safe overclock");
        adminCheck.Content = L.T("启动时自动以管理员运行", "Always run as admin");
        uacTag.Text = L.T("1 次 UAC", "1 UAC");
        AutomationProperties.SetName(pipsPager, L.T("引导步骤", "Setup step"));
        busyTitle.Text = L.T("正在配置…", "Applying…");
        busySub.Text = L.T("单次 UAC 自动完成并打开主面板", "1 UAC prompt → DualFusion");
        UpdateVisuals();
    }

    internal void ApplyLook(bool isDark, GlassLevel level)
    {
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
        if (disposed) return;
        lastStatus = s;
        UpdateVisuals();
    }

    async void RefreshEnvironmentAsync()
    {
        if (probing || disposed || closing) return;
        probing = true;
        try
        {
            var (bt, hid, vigem, usbip, oc, ocUsb) = await Task.Run(() =>
            {
                var btRes = BluetoothProbe.Probe();
                bool hidOk = Takeover.Available();
                bool vigemOk = Components.IsDriverInstalled("ViGEmBus");
                bool usbipOk = VirtualSense.IsUsbipAvailable();
                bool ocOn = false;
                bool ocUsbPresent = false;
                try
                {
                    var ocHealth = Overclock.Inspect();
                    ocOn = ocHealth.FilterEnabled;
                    ocUsbPresent = ocHealth.DualSenseUsbFound;
                }
                catch { }
                return (btRes, hidOk, vigemOk, usbipOk, ocOn, ocUsbPresent);
            });
            if (disposed || closing) return;
            btEnv = bt;
            bool hidJustInstalled = !hidInstalled && hid;
            hidInstalled = hid;
            if (!hidInitialized)
            {
                hidInitialized = true;
                hidDesiredOn = hid && (app.Manage || !System.IO.File.Exists(Takeover.DisabledPreference));
            }
            else if (hidJustInstalled && !System.IO.File.Exists(Takeover.DisabledPreference))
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
        finally { probing = false; }
    }

    void UpdateVisuals()
    {
        if (disposed) return;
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

        // ---- Step 1 visuals ----
        rightTitle.Text = step == 1 ? L.T("连接手柄", "Connect Controller") : L.T("核心功能", "Core Features");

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
            // 1. HidHide
            hidDot.Fill = new SolidColorBrush(hidInstalled ? (hidDesiredOn ? green : muted) : amber);
            hidToggle.IsOn = hidDesiredOn;
            hidToggle.Visibility = hidInstalled ? Visibility.Visible : Visibility.Collapsed;
            hidDownloadBtn.Visibility = hidInstalled ? Visibility.Collapsed : Visibility.Visible;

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
            primaryBtn.Content = step == 1
                ? L.T("下一步", "Next")
                : (needUac ? L.T("一键完成", "Apply & Start") : L.T("开始使用", "Start"));
        }
        finally { syncing = false; }
    }

    async Task OnPrimaryClickedAsync()
    {
        if (busy || app.Busy || disposed || closing) return;
        if (step == 1)
        {
            SetStep(2);
            return;
        }

        lastError = null;
        bool isStore = IsStore;
        bool elevated = IsElevated;
        bool isEdge = ProtocolTheme.IsEdge(lastStatus.Model);
        bool btFullReady = usbipReady && elevated;
        bool showOc = !isStore && !isEdge && (ocUsbFound || ocActive);
        bool wantUsbip = !isStore && (btFullDesiredOn || pendingBtDs5Retry) && !usbipReady;
        bool wantBtDs5 = !isStore && (pendingBtDs5Retry || (btFullDesiredOn && !btFullReady));
        bool wantOc = !isStore && !isEdge && ((showOc && ocDesiredOn && !ocActive) || (pendingOcRetry && !ocActive));
        bool needAdmin = !isStore && !elevated && (wantUsbip || wantBtDs5 || wantOc);

        if (needAdmin && !alwaysAdminDesired && app.AlwaysAdmin != false && !App.Testing && !StoreEnv.IsPackaged && !StoreEnv.IsStoreBuild)
        {
            try { app.SetPermission(false); }
            catch (Exception ex)
            {
                lastError = ex.Message;
                UpdateVisuals();
                return;
            }
        }

        var plan = new ElevationSetupPlan(
            InstallUsbip: wantUsbip,
            EnableBtDs5: wantBtDs5,
            EnableOverclock: wantOc,
            SetHidHide: hidInstalled ? hidDesiredOn : null,
            SetAlwaysAdmin: needAdmin && alwaysAdminDesired,
            MarkOobeDone: true,
            ShowBtReadyHud: !isStore && wantBtDs5,
            ProfileIndex: app.index);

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
                pendingBtDs5Retry = wantBtDs5 && (!outcome.UsbipOk || app.HasPendingSave || app.Edited.ModeFor(true) != OutputMode.DS5);
                pendingOcRetry = wantOc && !outcome.OverclockOk;
                if (pendingOcRetry) ocDesiredOn = true;
                lastError = outcome.ErrorMessage ?? L.T("部分驱动配置失败，请重试", "Setup failed — please retry");
                RefreshEnvironmentAsync();
                UpdateVisuals();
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
        if (disposed) return;
        busyOverlay.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        primaryBtn.IsEnabled = !value;
        backOrSkipBtn.IsEnabled = !value;
        pipsPager.IsEnabled = !value;
        closeBtn.IsEnabled = !value;
    }

    // ---- Deterministic testing helpers for --smoke ----
    internal void SetTestEnvForSmoke(
        BluetoothProbeResult bt,
        bool hidOk,
        bool usbipOk,
        bool elevated,
        bool vigemOk,
        bool ocOn,
        bool isStoreBuild,
        bool ocUsbFound = true)
    {
        btEnv = bt;
        hidInstalled = hidOk;
        hidInitialized = true;
        hidDesiredOn = hidOk;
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
        var activePanel = step == 1 ? step1Panel : step2Panel;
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
