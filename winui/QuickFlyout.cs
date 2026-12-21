using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace DualFusion;

// Primary Tray-First Win11 Fluent 2 Flyout (392 DIP, bottom-right anchored across all modes):
// Frameless high-transparency acrylic surface with living Dual-Orb, progressive directional fill
// (1.0s hover / 0.2s leave), labeled hover protocol rail, borderless USB Hz + 1000Hz overclock
// indicator, compact icon-driven Direct/Virtual/Keyboard controls, and consolidated footer.
internal sealed class QuickFlyout : UserControl
{
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetCursorPos(out PointInt32 point);

    static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    static readonly Profile DefaultProfileRef = new();

    readonly App app;
    readonly Window window;
    readonly GlassBackdrop backdrop;
    readonly Border shellBorder;
    readonly Border bloomLayer;
    readonly Grid rootGrid;
    readonly Grid frameLayout;

    // Header (36 DIP)
    readonly Grid dragHeader;
    readonly Button profileButton;
    readonly ProtocolSwatch profileSwatch;
    readonly TextBlock profileNameText;
    readonly TextBlock profileAutoTag;
    internal readonly ToggleButton PinButton;
    readonly Button pauseButton;
    readonly FontIcon pauseIcon;
    readonly Button hideButton;

    // Hero Living Dual-Orb + Auto-Reveal Labeled Vertical Protocol Rail
    readonly Grid heroCanvasRow;
    internal readonly DualCircleOrb Orb;
    readonly StackPanel railPanel;
    OutputMode[] activeModes = [];
    Button[] railButtons = [];
    Border[] railRings = [];
    ProtocolSwatch[] railSwatches = [];
    TextBlock[] railLabels = [];
    bool railHovered;
    bool railFocused;
    bool orbOutputHovered;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer railHideTimer;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer fillTimer;

    // Mode Readout + Optional Profile Preview Line
    readonly StackPanel readoutBlock;
    readonly TextBlock readoutIn;
    readonly TextBlock readoutOut;
    readonly StackPanel previewStatusLine;
    readonly TextBlock previewStatusText;
    readonly Button inlinePreviewBtn;

    // Frameless Telemetry Strip (Unified USB Hz + 1000Hz Overclock Toggle + Virtual-only HidHide)
    readonly Grid telemetryRow;
    readonly ColumnDefinition telemetryShieldCol;
    readonly Grid hwContainer;
    readonly Button hwRateBtn;
    readonly Border hwDot;
    readonly FontIcon hwOcActiveIcon;
    readonly TextBlock hwText;
    readonly FontIcon hwOcHintIcon;
    readonly Button shieldPill;
    readonly FontIcon shieldGlyph;
    readonly TextBlock shieldText;

    readonly Border sectionDivider;
    readonly Border footerDivider;

    // Footer-left quiet notice badge + click-to-inspect Flyout (Scheme A: zero layout shift!)
    readonly Button noticeBadgeBtn;
    readonly FontIcon noticeBadgeIcon;
    readonly TextBlock noticeBadgeLabel;
    readonly Flyout noticeFlyout;
    readonly TextBlock noticeFlyoutBody;
    readonly Button noticeActionBtn;
    Action? noticeActionHandler;

    // Frameless Mode-Adaptive Inline Settings: Virtual (Xbox / DS4 / DS5)
    readonly Grid virtualSection;
    readonly TextBlock rumbleRowLabel;
    internal readonly PageSlider RumbleSlider;
    readonly TextBlock rumbleVal;
    readonly Button rumbleTestBtn;
    readonly TextBlock virtualVolLabel;
    readonly PageSlider virtualSpeakerSlider;
    readonly TextBlock virtualSpeakerVal;
    readonly Button virtualMicBtn;
    readonly FontIcon virtualMicIcon;
    readonly TextBlock touchStatusText;
    internal readonly ToggleSwitch TouchMouseToggle;
    internal readonly Button MappingPopoutBtn;
    readonly TextBlock mappingBtnText;
    internal readonly Button FeelPopoutBtn;
    readonly TextBlock feelBtnText;

    // Frameless Mode-Adaptive Inline Settings: Direct Mode (USB 4-row / BT centered 2-row)
    readonly Grid directSection;
    readonly Grid directUsbHost;
    readonly StackPanel directUsbPanel;
    readonly StackPanel directBtHost;
    readonly Grid directBtRow;
    readonly Border directBtStatusDot;
    readonly TextBlock directBtOnlyText;
    readonly Ellipse directBtBlueDot;
    readonly TextBlock directBtBtnText;
    readonly Button directBtHapticsBtn;
    readonly TextBlock directAutoMuteLabel;
    readonly ToggleSwitch directAutoMuteToggle;
    readonly Button directMapBtn;
    readonly TextBlock directMapBtnText;
    readonly Button directHwTestBtn;
    readonly TextBlock directHwTestBtnText;
    readonly Button directBtMapBtn;
    readonly TextBlock directBtMapBtnText;
    readonly Button directBtHwTestBtn;
    readonly TextBlock directBtHwTestBtnText;
    readonly MenuFlyout btAudioMenu;
    readonly ToggleMenuFlyoutItem btRouteSpeakerItem;
    readonly ToggleMenuFlyoutItem btRouteHeadphoneItem;
    readonly ToggleMenuFlyoutItem btAllowMicItem;
    bool lastBtCompositeUi;
    readonly Border ch4Dot;
    readonly TextBlock ch4Text;
    readonly Button directPrimaryActionBtn;
    readonly Button directMicBtn;
    readonly FontIcon directMicIcon;
    readonly Button directMoreBtn;
    readonly MenuFlyout directMoreMenu;
    readonly MenuFlyoutItem directChimeMenuItem;
    readonly MenuFlyoutItem directRefreshMenuItem;
    readonly MenuFlyoutItem directSoundMenuItem;
    readonly ToggleMenuFlyoutItem directAutoMuteMenuItem;
    readonly TextBlock directVolLabel;
    readonly PageSlider directSpeakerSlider;
    readonly TextBlock directSpeakerVal;
    readonly ToggleButton directFollowToggle;
    long directTempStatusUntil;
    string directTempStatus = "";

    // Frameless Mode-Adaptive Inline Settings: Keyboard Mode (Unified 4-row rhythm)
    readonly Grid keyboardSection;
    readonly TextBlock kbdStatusText;
    readonly Button kbdPresetBtn;
    readonly TextBlock kbdSpeedLabel;
    readonly PageSlider kbdSpeedSlider;
    readonly TextBlock kbdSpeedVal;
    readonly Button kbdSpeedResetBtn;
    readonly TextBlock kbdTouchLabel;
    readonly ToggleSwitch kbdTouchToggle;
    internal readonly Button KbdMappingPopoutBtn;
    readonly TextBlock kbdMapBtnText;
    readonly Button kbdPreviewBtn;
    readonly TextBlock kbdPreviewBtnText;

    // Lightweight Unified First-Run OOBE (in-place inside modeSlotHost, constant 496 DIP, zero scroll)
    readonly Grid modeSlotHost;
    readonly Grid oobeSection;
    readonly StackPanel oobeTopStack;
    readonly Grid oobeBottomBar;
    readonly FontIcon oobeUsbIcon;
    readonly TextBlock oobeUsbTitle;
    readonly TextBlock oobeUsbDesc;
    readonly FontIcon oobeBtIcon;
    readonly TextBlock oobeBtTitle;
    readonly TextBlock oobeBtDesc;
    readonly TextBlock oobeBtHint;
    readonly Border oobeStatusCard;
    readonly Border oobeStatusDot;
    readonly TextBlock oobeStatusText;
    internal readonly Button OobeBtSettingsBtn;
    readonly TextBlock oobeBtSettingsText;
    internal readonly Button OobeDismissBtn;

    // Consolidated Footer (Transient Save Indicator + Direct Icon Actions, Zero Overflow Menu)
    readonly Grid footer;
    readonly StackPanel savedBadge;
    readonly FontIcon savedIcon;
    internal readonly TextBlock SavedStatus;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer savedFadeTimer;
    readonly Button radialBtn;
    readonly Button reconnectBtn;
    internal readonly Button SettingsBtn;
    readonly Button quitBtn;

    bool syncing;
    bool dark = true;
    GlassLevel glassLevel = GlassLevel.Solid;
    Color accentColor = ProtocolTheme.DS5Light;
    OutputMode lastVirtualMode = OutputMode.XInput;
    OutputMode lastPreviewedMode = OutputMode.Direct;
    long lastRumbleShakeTick;
    long nextAudioCheckTick;
    long nextOcCheckTick;
    long nextBtEnvCheckTick;
    long lastAudioDeviceGen = -1;
    static readonly int[] AudioRetryBackoffMs = [400, 800, 1500, 3000, 6000];
    int audioCheckSeq;
    int audioRetryStep;
    bool checkingAudio;
    bool pendingAudioRefresh;
    bool audioPending = true;
    bool checkingOc;
    bool checkingBtEnv;
    bool btFullBusy;
    bool audioTestBusy;
    bool micToggleBusy;
    bool ocToggleBusy;
    bool windowDragging;
    BtEnvironmentSnapshot lastBtEnv = new(BtEnvStatus.Unknown);
    uint dragPointerId;
    FrameworkElement? dragElement;
    PointInt32 dragStartCursor;
    PointInt32 dragStartWinPos;
    long lastCompanionDragSync;
    AudioHealth lastAudio = new(false, false, false, 0, 0, false, 0, false, false, false, false, "");
    OverclockHealth? lastOc;

    Profile Edited => app.Edited;
    OutputMode CommittedMode => app.ModeOf(Edited);
    internal bool OutputReady { get; private set; }
    internal int RailCount => activeModes.Length;
    internal bool IsRailVisible => railPanel.Opacity > 0.5;
    internal Vector3 RailTranslation => railPanel.Translation;
    internal bool IsOutputOrRailHovered => orbOutputHovered || railHovered;

    internal QuickFlyout(App owner, Window host)
    {
        app = owner;
        window = host;

        backdrop = new GlassBackdrop(window, GlassRole.Flyout, dark, glassLevel);

        railHideTimer = window.DispatcherQueue.CreateTimer();
        railHideTimer.Interval = TimeSpan.FromMilliseconds(520);
        railHideTimer.IsRepeating = false;
        railHideTimer.Tick += (_, _) => UpdateRailVisibility();

        fillTimer = window.DispatcherQueue.CreateTimer();
        fillTimer.Interval = TimeSpan.FromMilliseconds(50);
        fillTimer.IsRepeating = true;
        fillTimer.Tick += (_, _) => OnFillTimerTick();

        savedFadeTimer = window.DispatcherQueue.CreateTimer();
        savedFadeTimer.Interval = TimeSpan.FromMilliseconds(1300);
        savedFadeTimer.IsRepeating = false;
        savedFadeTimer.Tick += (_, _) => { if (savedBadge != null) savedBadge.Opacity = 0.0; };

        var corner = GlassBackdrop.WindowCornerRadius(8);
        bloomLayer = new Border
        {
            CornerRadius = corner,
            IsHitTestVisible = false
        };

        // ---- Header (34 DIP, flush-aligned with body left edge and vertically centered with right controls) ----
        profileSwatch = new ProtocolSwatch(11, directBandWidth: 2.0, withGlint: false)
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0.5, 0, 0)
        };
        profileNameText = new TextBlock
        {
            Text = L.T("全局默认", "Global Default"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 136,
            VerticalAlignment = VerticalAlignment.Center
        };
        profileAutoTag = new TextBlock
        {
            Text = L.T("自动", "Auto"),
            FontSize = 10.5,
            Opacity = 0.62,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1.5, 0, 0)
        };
        profileButton = new Button
        {
            Height = 30,
            MinHeight = 30,
            MaxWidth = 234,
            Padding = new Thickness(6, 0, 8, 0),
            Margin = new Thickness(-6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    profileSwatch,
                    profileNameText,
                    profileAutoTag,
                    new FontIcon
                    {
                        Glyph = "\uE70D",
                        FontFamily = IconFont,
                        FontSize = 9,
                        Opacity = 0.60,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 1.5, 0, 0)
                    }
                }
            }
        };
        AutomationProperties.SetName(profileButton, L.T("打开游戏自动方案弹出面板", "Open game profiles panel"));
        ToolTipService.SetToolTip(profileButton, L.T("游戏方案", "Game Profiles"));
        profileButton.Click += (_, _) =>
        {
            app.CancelModeCandidate();
            app.OpenCompanion(CompanionRoute.Profiles);
        };

        PinButton = new ToggleButton
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Content = new FontIcon { Glyph = "\uE718", FontFamily = IconFont, FontSize = 12 }
        };
        AutomationProperties.SetName(PinButton, L.T("固定并置顶", "Pin on top"));
        ToolTipService.SetToolTip(PinButton, L.T("置顶", "Pin"));
        PinButton.Click += (_, _) => app.Coordinator.SetPinned(PinButton.IsChecked == true);

        pauseIcon = new FontIcon { Glyph = "\uE769", FontFamily = IconFont, FontSize = 12 };
        pauseButton = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = pauseIcon
        };
        AutomationProperties.SetName(pauseButton, L.T("暂停或恢复", "Pause or resume"));
        ToolTipService.SetToolTip(pauseButton, L.T("暂停", "Pause"));
        pauseButton.Click += (_, _) => app.TogglePause();

        hideButton = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE8BB", FontFamily = IconFont, FontSize = 11 }
        };
        AutomationProperties.SetName(hideButton, L.T("收至托盘", "Minimize to tray"));
        ToolTipService.SetToolTip(hideButton, L.T("隐藏", "Hide"));
        hideButton.Click += (_, _) => app.HideQuick();

        dragHeader = new Grid
        {
            Height = 34,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            ColumnSpacing = 4
        };
        dragHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dragHeader.ColumnDefinitions.Add(new ColumnDefinition());
        dragHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dragHeader.Children.Add(profileButton);
        var topRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { PinButton, pauseButton, hideButton }
        };
        Grid.SetColumn(topRight, 2);
        dragHeader.Children.Add(topRight);
        AttachWindowDrag(dragHeader);

        // ---- Hero Living Dual-Orb + Auto-Reveal Labeled Vertical Protocol Rail ----
        Orb = new DualCircleOrb(OrbSize.Hero) { ShowTooltips = false };
        Orb.OutputClicked += OnOutputOrbClicked;
        Orb.InputClicked += OnInputOrbClicked;
        Orb.ModeScrolled += OnOrbModeScrolled;
        Orb.OutputHoverChanged += hovered =>
        {
            orbOutputHovered = hovered;
            OnOrbOrRailHoverChanged();
        };

        railPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Padding = new Thickness(26, 8, 2, 8),
            Margin = new Thickness(0),
            Opacity = 0,
            IsHitTestVisible = false,
            Translation = new Vector3(6f, 0f, 0f),
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(140) },
            TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(160) }
        };
        railPanel.PointerEntered += (_, _) =>
        {
            railHovered = true;
            OnOrbOrRailHoverChanged();
        };
        railPanel.PointerExited += (_, _) =>
        {
            railHovered = false;
            OnOrbOrRailHoverChanged();
        };
        railPanel.GotFocus += (_, _) => { railFocused = true; UpdateRailVisibility(); };
        railPanel.LostFocus += (_, _) => { railFocused = false; railHideTimer.Start(); };
        RebuildProtocolRail(ProtocolTheme.StandardModes);

        heroCanvasRow = new Grid
        {
            Height = 146,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        heroCanvasRow.Children.Add(Orb);
        heroCanvasRow.Children.Add(railPanel);
        AttachWindowDrag(heroCanvasRow);

        // ---- Mode Readout ----
        readoutIn = new TextBlock { Text = L.T("等待手柄", "No controller"), FontSize = 14, FontWeight = FontWeights.SemiBold };
        readoutOut = new TextBlock { Text = L.T("原生直连", "Direct"), FontSize = 14, FontWeight = FontWeights.SemiBold };
        var readoutLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                readoutIn,
                new TextBlock { Text = "→", FontSize = 13.5, Opacity = 0.45 },
                readoutOut
            }
        };

        previewStatusText = new TextBlock
        {
            FontSize = 11.5,
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        inlinePreviewBtn = new Button
        {
            Content = L.T("试玩", "Preview"),
            Padding = new Thickness(8, 2, 8, 2),
            MinHeight = 22,
            FontSize = 11,
            CornerRadius = new CornerRadius(4),
            Visibility = Visibility.Collapsed
        };
        inlinePreviewBtn.Click += (_, _) => app.TogglePreviewProfile();

        previewStatusLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Children = { previewStatusText, inlinePreviewBtn }
        };

        readoutBlock = new StackPanel { Spacing = 3, Children = { readoutLine, previewStatusLine } };

        // ---- Frameless Unified USB Hz + 1000Hz Overclock + Virtual-only HidHide Strip ----
        hwDot = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.85
        };
        hwOcActiveIcon = new FontIcon
        {
            Glyph = "\uE945",
            FontFamily = IconFont,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        hwText = new TextBlock
        {
            Text = L.T("扫描 USB / 蓝牙…", "Scanning USB / Bluetooth…"),
            FontSize = 12,
            Opacity = 0.82,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        hwOcHintIcon = new FontIcon
        {
            Glyph = "\uE945",
            FontFamily = IconFont,
            FontSize = 10.5,
            Opacity = 0.62,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        hwRateBtn = new Button
        {
            Padding = new Thickness(7, 2, 7, 2),
            MinHeight = 26,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { hwDot, hwOcActiveIcon, hwText, hwOcHintIcon }
            }
        };
        AutomationProperties.SetName(hwRateBtn, L.T("USB 回报率与 1000Hz 超频切换（右键测控）", "USB polling rate & 1000Hz toggle (right-click for telemetry)"));
        hwRateBtn.Click += async (_, _) => await OnInlineOverclockClickedAsync();
        hwRateBtn.RightTapped += (_, e) => { e.Handled = true; app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Telemetry); };

        hwContainer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Children = { hwRateBtn }
        };
        hwContainer.RightTapped += (_, e) => { e.Handled = true; app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Telemetry); };

        shieldGlyph = new FontIcon { Glyph = "\uEA18", FontFamily = IconFont, FontSize = 11.5 };
        shieldText = new TextBlock { Text = L.T("未隐藏", "Visible"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        shieldPill = new Button
        {
            Padding = new Thickness(8, 3, 8, 3),
            MinHeight = 26,
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { shieldGlyph, shieldText } }
        };
        AutomationProperties.SetName(shieldPill, L.T("切换实体手柄隐藏（HidHide）", "Toggle HidHide cloaking"));
        ToolTipService.SetToolTip(shieldPill, L.T("隐藏实体手柄", "Hide physical controller"));
        shieldPill.Click += async (_, _) => await ToggleHidHideAsync();

        telemetryRow = new Grid { ColumnSpacing = 8, MinHeight = 26 };
        telemetryRow.ColumnDefinitions.Add(new ColumnDefinition());
        telemetryShieldCol = new ColumnDefinition { Width = GridLength.Auto };
        telemetryRow.ColumnDefinitions.Add(telemetryShieldCol);
        telemetryRow.Children.Add(hwContainer);
        Grid.SetColumn(shieldPill, 1);
        telemetryRow.Children.Add(shieldPill);

        sectionDivider = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 2) };
        footerDivider = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 0) };

        // Quiet footer-left notice badge + click-to-inspect Flyout (Scheme A: zero layout shift!)
        noticeFlyoutBody = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 260,
            FontSize = 12.5,
            LineHeight = 19
        };
        noticeActionBtn = new Button
        {
            Content = L.T("去处理", "Fix"),
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Visibility = Visibility.Collapsed
        };
        noticeActionBtn.Click += (_, _) =>
        {
            noticeFlyout?.Hide();
            noticeActionHandler?.Invoke();
        };
        noticeFlyout = new Flyout
        {
            Placement = FlyoutPlacementMode.TopEdgeAlignedLeft,
            Content = new StackPanel
            {
                Spacing = 10,
                Children = { noticeFlyoutBody, noticeActionBtn }
            }
        };
        noticeBadgeIcon = new FontIcon
        {
            Glyph = "\uE7BA",
            FontFamily = IconFont,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        noticeBadgeLabel = new TextBlock
        {
            Text = L.T("提示", "Notice"),
            FontSize = 11.5,
            MaxWidth = 148,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        noticeBadgeBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(6, 0, 7, 0),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Visibility = Visibility.Collapsed,
            Flyout = noticeFlyout,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { noticeBadgeIcon, noticeBadgeLabel }
            }
        };
        AutomationProperties.SetName(noticeBadgeBtn, L.T("查看状态提示", "View status notice"));
        ToolTipService.SetToolTip(noticeBadgeBtn, L.T("查看详情", "View details"));

        // ---- Frameless Section 1: Virtual Mode (Xbox / DS4 / DS5) ----
        RumbleSlider = new PageSlider { Minimum = 0, Maximum = 100, StepFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(RumbleSlider, L.T("震动强度", "Rumble intensity"));
        rumbleVal = new TextBlock { Text = "80%", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        rumbleTestBtn = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE877", FontFamily = IconFont, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) }
        };
        AutomationProperties.SetName(rumbleTestBtn, L.T("振动测试", "Rumble test"));
        ToolTipService.SetToolTip(rumbleTestBtn, L.T("振动测试", "Rumble test"));
        rumbleTestBtn.Click += (_, _) => TriggerVirtualRumbleTest();
        RumbleSlider.ValueChanged += (_, e) =>
        {
            int v = (int)e.NewValue;
            rumbleVal.Text = v + "%";
            if (!syncing && Edited.Rumble != v)
            {
                Edited.Rumble = v;
                app.ChangeLive();
                long now = Environment.TickCount64;
                if (v > 0 && now - lastRumbleShakeTick >= 110)
                {
                    lastRumbleShakeTick = now;
                    Orb.TriggerRumbleShake(140);
                }
            }
        };
        rumbleRowLabel = new TextBlock { Text = L.T("震动", "Rumble"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center };
        var vRow1 = MakeSliderActionRow(rumbleRowLabel, RumbleSlider, rumbleVal, rumbleTestBtn);

        virtualSpeakerSlider = new PageSlider { Minimum = -1, Maximum = 100, StepFrequency = 1, Value = -1, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(virtualSpeakerSlider, L.T("手柄音量", "Controller volume"));
        virtualSpeakerVal = new TextBlock { Text = L.T("跟随", "Auto"), FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        (virtualMicBtn, virtualMicIcon) = CreateMicIconButton();

        // Compact 3-item Bluetooth Composite Audio MenuFlyout (Speaker / 3.5mm Headphone / Allow Wireless Mic)
        btAudioMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        btRouteSpeakerItem = new ToggleMenuFlyoutItem { Text = L.T("手柄扬声器", "Controller Speaker") };
        btRouteSpeakerItem.Click += (_, _) =>
        {
            Edited.BtAudio = BtAudioRoute.Speaker;
            SyncBtAudioMenu();
            app.ChangeLive();
        };
        btRouteHeadphoneItem = new ToggleMenuFlyoutItem { Text = L.T("3.5mm 耳机", "3.5mm Headset") };
        btRouteHeadphoneItem.Click += (_, _) =>
        {
            Edited.BtAudio = BtAudioRoute.Headphone;
            SyncBtAudioMenu();
            app.ChangeLive();
        };
        btAllowMicItem = new ToggleMenuFlyoutItem { Text = L.T("允许无线麦克风（需 HidHide）", "Allow Wireless Mic (HidHide)") };
        btAllowMicItem.Click += (_, _) =>
        {
            Edited.AllowBtMic = btAllowMicItem.IsChecked;
            SyncBtAudioMenu();
            app.ChangeLive();
        };
        btAudioMenu.Items.Add(btRouteSpeakerItem);
        btAudioMenu.Items.Add(btRouteHeadphoneItem);
        btAudioMenu.Items.Add(new MenuFlyoutSeparator());
        btAudioMenu.Items.Add(btAllowMicItem);

        virtualSpeakerSlider.ValueChanged += (_, e) =>
        {
            int v = (int)e.NewValue;
            virtualSpeakerVal.Text = FormatVirtualVolumeText(v, lastBtCompositeUi);
            if (!syncing && Edited.Speaker != v)
            {
                Edited.Speaker = v;
                app.ChangeLive();
            }
        };
        virtualVolLabel = new TextBlock { Text = L.T("音量", "Volume"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center };
        virtualVolLabel.Tapped += (_, _) =>
        {
            if (lastBtCompositeUi) { SyncBtAudioMenu(); btAudioMenu.ShowAt(virtualVolLabel); }
        };
        virtualMicBtn.RightTapped += (_, e) =>
        {
            if (lastBtCompositeUi) { e.Handled = true; SyncBtAudioMenu(); btAudioMenu.ShowAt(virtualMicBtn); }
        };
        var vRow2 = MakeSliderActionRow(virtualVolLabel, virtualSpeakerSlider, virtualSpeakerVal, virtualMicBtn);

        touchStatusText = new TextBlock { Text = L.T("触控板鼠标", "Touchpad Mouse"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        TouchMouseToggle = new ToggleSwitch
        {
            OffContent = "",
            OnContent = "",
            MinWidth = 0,
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(TouchMouseToggle, L.T("启用触控板鼠标", "Enable touchpad mouse"));
        TouchMouseToggle.Toggled += (_, _) =>
        {
            if (syncing || Edited.TouchMouse == TouchMouseToggle.IsOn) return;
            Edited.TouchMouse = TouchMouseToggle.IsOn;
            app.Draft.Bind(Edited);
            app.ChangeLive();
            if (app.Coordinator.CurrentRoute == CompanionRoute.Feel) app.companion?.BuildEditor();
            Sync();
        };
        var vRow3 = new Grid { ColumnSpacing = 8, MinHeight = 28 };
        vRow3.ColumnDefinitions.Add(new ColumnDefinition());
        vRow3.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        vRow3.Children.Add(touchStatusText);
        Grid.SetColumn(TouchMouseToggle, 1);
        vRow3.Children.Add(TouchMouseToggle);

        mappingBtnText = new TextBlock { Text = L.T("按键与摇杆配置", "Buttons & Sticks"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        MappingPopoutBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Content = MakePopoutBtnContent("\uE765", mappingBtnText)
        };
        AutomationProperties.SetName(MappingPopoutBtn, L.T("打开按键与摇杆配置弹出菜单", "Open button and stick mappings"));
        MappingPopoutBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Mapping); };

        feelBtnText = new TextBlock { Text = L.T("高级手感", "Feel & Gyro"), FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        FeelPopoutBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Content = MakePopoutBtnContent("\uE9E9", feelBtnText)
        };
        AutomationProperties.SetName(FeelPopoutBtn, L.T("打开高级手感弹出菜单", "Open feel, touchpad, and gyro settings"));
        FeelPopoutBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Feel); };

        var vRow4 = new Grid { ColumnSpacing = 8 };
        vRow4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        vRow4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        vRow4.Children.Add(MappingPopoutBtn);
        Grid.SetColumn(FeelPopoutBtn, 1);
        vRow4.Children.Add(FeelPopoutBtn);

        virtualSection = MakeModeSection(
            new StackPanel { Spacing = 6, Children = { vRow1, vRow2, vRow3 } },
            vRow4);

        // ---- Frameless Section 2: Direct Mode (2 Compact Icon-Driven Rows) ----
        ch4Dot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(3.5), VerticalAlignment = VerticalAlignment.Center };
        ch4Text = new TextBlock { Text = L.T("正在检查声音…", "Checking audio…"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

        directPrimaryActionBtn = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            MinHeight = 30,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE877", FontFamily = IconFont, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) }
        };
        AutomationProperties.SetName(directPrimaryActionBtn, L.T("振动测试", "Rumble test"));
        ToolTipService.SetToolTip(directPrimaryActionBtn, L.T("振动测试", "Rumble test"));
        directPrimaryActionBtn.Click += async (_, _) => await OnDirectPrimaryActionAsync();

        (directMicBtn, directMicIcon) = CreateMicIconButton();

        directMoreMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        directChimeMenuItem = new MenuFlyoutItem { Text = L.T("试听扬声器", "Test Speaker Chime"), Icon = new FontIcon { Glyph = "\uE767" } };
        directChimeMenuItem.Click += async (_, _) => await RunSpeakerChimeAsync();
        directRefreshMenuItem = new MenuFlyoutItem { Text = L.T("重新检测", "Re-check Audio"), Icon = new FontIcon { Glyph = "\uE72C" } };
        directRefreshMenuItem.Click += (_, _) => { directTempStatusUntil = 0; nextAudioCheckTick = 0; RefreshAudioHealthAsync(force: true); };
        directSoundMenuItem = new MenuFlyoutItem { Text = L.T("Windows 声音设置", "Windows Sound Settings"), Icon = new FontIcon { Glyph = "\uE713" } };
        directSoundMenuItem.Click += (_, _) => OpenWindowsSound();
        directAutoMuteMenuItem = new ToggleMenuFlyoutItem { Text = L.T("直连时自动静音麦克风", "Auto-mute mic in Direct mode") };
        directAutoMuteMenuItem.Click += (_, _) =>
        {
            Edited.MuteMic = directAutoMuteMenuItem.IsChecked;
            app.ChangeLive();
            Sync();
        };
        directMoreMenu.Items.Add(directChimeMenuItem);
        directMoreMenu.Items.Add(directRefreshMenuItem);
        directMoreMenu.Items.Add(directSoundMenuItem);
        directMoreMenu.Items.Add(new MenuFlyoutSeparator());
        directMoreMenu.Items.Add(directAutoMuteMenuItem);

        directMoreBtn = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE767", FontFamily = IconFont, FontSize = 13, VerticalAlignment = VerticalAlignment.Center },
            Flyout = directMoreMenu
        };
        AutomationProperties.SetName(directMoreBtn, L.T("更多声音选项", "More audio options"));
        ToolTipService.SetToolTip(directMoreBtn, L.T("声音选项", "Audio options"));

        var dRow1 = new Grid { ColumnSpacing = 6, MinHeight = 30 };
        dRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dRow1.ColumnDefinitions.Add(new ColumnDefinition());
        dRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dRow1.Children.Add(ch4Dot);
        Grid.SetColumn(ch4Text, 1);
        Grid.SetColumn(directPrimaryActionBtn, 2);
        Grid.SetColumn(directMicBtn, 3);
        Grid.SetColumn(directMoreBtn, 4);
        dRow1.Children.Add(ch4Text);
        dRow1.Children.Add(directPrimaryActionBtn);
        dRow1.Children.Add(directMicBtn);
        dRow1.Children.Add(directMoreBtn);

        directSpeakerSlider = new PageSlider { Minimum = 0, Maximum = 100, StepFrequency = 1, Value = 100, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(directSpeakerSlider, L.T("手柄音量（同时影响扬声器和原生振动）", "Controller volume (speaker & native haptics)"));
        directSpeakerVal = new TextBlock { Text = "—", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        directSpeakerSlider.ValueChanged += (_, e) =>
        {
            int v = (int)e.NewValue;
            directSpeakerVal.Text = v + "%";
            if (!syncing && Edited.Speaker != v)
            {
                Edited.Speaker = v;
                app.ChangeLive();
                UpdateDirectFollowStyle();
            }
        };

        directFollowToggle = new ToggleButton
        {
            Content = L.T("跟随系统", "Sync Sys"),
            Padding = new Thickness(9, 4, 9, 4),
            Height = 28,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 11.5,
            CornerRadius = new CornerRadius(4)
        };
        AutomationProperties.SetName(directFollowToggle, L.T("切换音量跟随系统", "Toggle follow system volume"));
        ToolTipService.SetToolTip(directFollowToggle, L.T("跟随系统音量", "Follow system volume"));
        directFollowToggle.Click += (_, _) =>
        {
            bool follow = directFollowToggle.IsChecked == true;
            if (follow)
            {
                Edited.Speaker = -1;
            }
            else
            {
                int current = lastAudio.RenderState == EndpointState.Unique && lastAudio.VolumeValid
                    ? lastAudio.VolumePercent
                    : Math.Clamp((int)Math.Round(directSpeakerSlider.Value), 0, 100);
                Edited.Speaker = current;
            }
            app.ChangeLive();
            Sync();
            nextAudioCheckTick = Environment.TickCount64 + 350;
        };

        directVolLabel = new TextBlock { Text = L.T("音量", "Volume"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center };
        var dRow2 = MakeSliderActionRow(directVolLabel, directSpeakerSlider, directSpeakerVal, directFollowToggle);

        directAutoMuteLabel = new TextBlock { Text = L.T("直连自动静音麦", "Auto-mute Mic"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        directAutoMuteToggle = new ToggleSwitch
        {
            OffContent = "",
            OnContent = "",
            MinWidth = 0,
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(directAutoMuteToggle, L.T("直连时自动静音麦克风", "Auto-mute mic in Direct mode"));
        directAutoMuteToggle.Toggled += (_, _) =>
        {
            if (syncing || Edited.MuteMic == directAutoMuteToggle.IsOn) return;
            Edited.MuteMic = directAutoMuteToggle.IsOn;
            app.ChangeLive();
            Sync();
        };
        var dRow3 = new Grid { ColumnSpacing = 8, MinHeight = 28 };
        dRow3.ColumnDefinitions.Add(new ColumnDefinition());
        dRow3.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dRow3.Children.Add(directAutoMuteLabel);
        Grid.SetColumn(directAutoMuteToggle, 1);
        dRow3.Children.Add(directAutoMuteToggle);

        directUsbPanel = new StackPanel { Spacing = 6, Children = { dRow1, dRow2, dRow3 } };
        directBtStatusDot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            Background = new SolidColorBrush(ProtocolTheme.MutedGray),
            VerticalAlignment = VerticalAlignment.Center
        };
        directBtOnlyText = new TextBlock
        {
            Text = L.T("蓝牙直连", "BT Direct"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        directBtBlueDot = new Ellipse
        {
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(ProtocolTheme.DS5)
        };
        directBtBtnText = new TextBlock
        {
            Text = L.T("全功能模式", "Full Mode"),
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        directBtHapticsBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(9, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["DefaultButtonStyle"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { directBtBlueDot, directBtBtnText }
            }
        };
        AutomationProperties.SetName(directBtHapticsBtn, L.T("一键启用无线全功能模式（DS5）", "Enable Wireless Full Mode (DS5)"));
        ToolTipService.SetToolTip(directBtHapticsBtn, L.T("一键切换至 DS5 复合模式：启用无线高清触觉、自适应扳机、扬声器/3.5mm 耳机与无线麦", "One-click switch to Composite DS5 for wireless HD haptics, adaptive triggers, audio & mic"));
        directBtHapticsBtn.Click += async (_, _) =>
        {
            await app.RunBtFullSetupAsync(XamlRoot, RequestedTheme);
            Sync();
        };
        directBtRow = new Grid { ColumnSpacing = 8, MinHeight = 32 };
        directBtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        directBtRow.ColumnDefinitions.Add(new ColumnDefinition());
        directBtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        directBtRow.Children.Add(directBtStatusDot);
        Grid.SetColumn(directBtOnlyText, 1);
        Grid.SetColumn(directBtHapticsBtn, 2);
        directBtRow.Children.Add(directBtOnlyText);
        directBtRow.Children.Add(directBtHapticsBtn);

        (Button mapBtn, TextBlock mapText, Button hwBtn, TextBlock hwText, Grid row) MakeDirectActionBar()
        {
            var mt = new TextBlock { Text = L.T("按键与摇杆配置", "Buttons & Sticks"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var mb = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6, 8, 6),
                MinHeight = 32,
                CornerRadius = new CornerRadius(4),
                Content = MakePopoutBtnContent("\uE765", mt)
            };
            AutomationProperties.SetName(mb, L.T("打开按键与摇杆配置弹出菜单", "Open button and stick mappings"));
            mb.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Mapping); };

            var ht = new TextBlock { Text = L.T("硬件测试", "HW Test"), FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var hb = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6, 8, 6),
                MinHeight = 32,
                CornerRadius = new CornerRadius(4),
                Content = MakePopoutBtnContent("\uE9D9", ht)
            };
            AutomationProperties.SetName(hb, L.T("打开硬件测试面板", "Open hardware test panel"));
            hb.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Telemetry); };

            var bar = new Grid { ColumnSpacing = 8 };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
            bar.Children.Add(mb);
            Grid.SetColumn(hb, 1);
            bar.Children.Add(hb);
            return (mb, mt, hb, ht, bar);
        }

        Grid dRow4, dBtRow4;
        (directMapBtn, directMapBtnText, directHwTestBtn, directHwTestBtnText, dRow4) = MakeDirectActionBar();
        (directBtMapBtn, directBtMapBtnText, directBtHwTestBtn, directBtHwTestBtnText, dBtRow4) = MakeDirectActionBar();

        directUsbHost = MakeModeSection(directUsbPanel, dRow4);
        directBtHost = new StackPanel
        {
            Spacing = 14,
            Padding = new Thickness(2, 4, 2, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Children = { directBtRow, dBtRow4 }
        };
        directSection = new Grid
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            Children = { directUsbHost, directBtHost }
        };

        // ---- Frameless Section 3: Keyboard Mode (Unified 4-row rhythm) ----
        kbdStatusText = new TextBlock { Text = L.T("尚未配置键鼠", "No bindings yet"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        kbdPresetBtn = new Button
        {
            Content = L.T("桌面预设", "Desktop Preset"),
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            FontSize = 11.5,
            Style = (Style)Application.Current.Resources["DefaultButtonStyle"]
        };
        AutomationProperties.SetName(kbdPresetBtn, L.T("一键应用桌面键鼠预设", "Apply desktop mouse & keyboard preset"));
        ToolTipService.SetToolTip(kbdPresetBtn, L.T("一键配置桌面键鼠（左转盘滚轮 · 右鼠标 · ×/R2 左键）", "Apply desktop mouse & keyboard preset"));
        kbdPresetBtn.Click += (_, _) =>
        {
            app.CancelModeCandidate();
            Edited.ApplyDesktopKeyboardPreset();
            app.Draft.Bind(Edited);
            app.Change();
            Sync();
            app.NotifyHud(L.T("已应用桌面键鼠预设", "Desktop Preset Applied"), L.T("左摇杆转盘滚轮 · 右摇杆鼠标 · ×/R2 左键", "L-Stick Rotary Dial · R-Stick Mouse · ×/R2 LMB"), 1800, modeOverride: OutputMode.Keyboard);
        };
        var kRow1 = new Grid { ColumnSpacing = 8, MinHeight = 30 };
        kRow1.ColumnDefinitions.Add(new ColumnDefinition());
        kRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        kRow1.Children.Add(kbdStatusText);
        Grid.SetColumn(kbdPresetBtn, 1);
        kRow1.Children.Add(kbdPresetBtn);

        kbdSpeedLabel = new TextBlock { Text = L.T("灵敏度", "Speed"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center };
        kbdSpeedSlider = new PageSlider { Minimum = 20, Maximum = 250, StepFrequency = 5, Value = 100, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(kbdSpeedSlider, L.T("摇杆鼠标与滚轮灵敏度", "Stick mouse & scroll sensitivity"));
        kbdSpeedVal = new TextBlock { Text = "100%", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        kbdSpeedResetBtn = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            IsEnabled = false,
            Content = new FontIcon { Glyph = "\uE72C", FontFamily = IconFont, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) }
        };
        AutomationProperties.SetName(kbdSpeedResetBtn, L.T("重置灵敏度为 100%", "Reset sensitivity to 100%"));
        ToolTipService.SetToolTip(kbdSpeedResetBtn, L.T("重置为 100%", "Reset to 100%"));
        kbdSpeedResetBtn.Click += (_, _) =>
        {
            Edited.KeyboardMouseSpeed = 100;
            app.Draft.Bind(Edited);
            app.ChangeLive();
            Sync();
        };
        kbdSpeedSlider.ValueChanged += (_, e) =>
        {
            int v = Math.Clamp((int)Math.Round(e.NewValue), 20, 250);
            kbdSpeedVal.Text = v + "%";
            kbdSpeedResetBtn.IsEnabled = v != 100;
            if (!syncing && Edited.KeyboardMouseSpeed != v)
            {
                Edited.KeyboardMouseSpeed = v;
                app.Draft.Bind(Edited);
                app.ChangeLive();
            }
        };
        var kRow2 = MakeSliderActionRow(kbdSpeedLabel, kbdSpeedSlider, kbdSpeedVal, kbdSpeedResetBtn);

        kbdTouchLabel = new TextBlock { Text = L.T("触控板鼠标", "Touchpad Mouse"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        kbdTouchToggle = new ToggleSwitch
        {
            OffContent = "",
            OnContent = "",
            MinWidth = 0,
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(kbdTouchToggle, L.T("启用触控板鼠标", "Enable touchpad mouse"));
        kbdTouchToggle.Toggled += (_, _) =>
        {
            if (syncing || Edited.TouchMouse == kbdTouchToggle.IsOn) return;
            Edited.TouchMouse = kbdTouchToggle.IsOn;
            app.Draft.Bind(Edited);
            app.ChangeLive();
            if (app.Coordinator.CurrentRoute is CompanionRoute.KeyboardMapping or CompanionRoute.Feel) app.companion?.BuildEditor();
            Sync();
        };
        var kRow3 = new Grid { ColumnSpacing = 8, MinHeight = 28 };
        kRow3.ColumnDefinitions.Add(new ColumnDefinition());
        kRow3.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        kRow3.Children.Add(kbdTouchLabel);
        Grid.SetColumn(kbdTouchToggle, 1);
        kRow3.Children.Add(kbdTouchToggle);

        kbdMapBtnText = new TextBlock { Text = L.T("键鼠映射配置", "Key & Mouse Map"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        KbdMappingPopoutBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Content = MakePopoutBtnContent("\uE765", kbdMapBtnText)
        };
        KbdMappingPopoutBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.KeyboardMapping); };

        kbdPreviewBtnText = new TextBlock { Text = L.T("扳机与预览", "Triggers"), FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        kbdPreviewBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Content = MakePopoutBtnContent("\uE9D2", kbdPreviewBtnText)
        };
        kbdPreviewBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Axes); };

        var kRow4 = new Grid { ColumnSpacing = 8 };
        kRow4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        kRow4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        kRow4.Children.Add(KbdMappingPopoutBtn);
        Grid.SetColumn(kbdPreviewBtn, 1);
        kRow4.Children.Add(kbdPreviewBtn);

        keyboardSection = MakeModeSection(
            new StackPanel { Spacing = 6, Children = { kRow1, kRow2, kRow3 } },
            kRow4);
        keyboardSection.Visibility = Visibility.Collapsed;

        // ---- Lightweight Unified First-Run OOBE (USB Wired + Bluetooth, Constant 496 DIP, Zero Scroll) ----
        oobeUsbIcon = new FontIcon
        {
            Glyph = "\uE88E",
            FontFamily = IconFont,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        oobeUsbTitle = new TextBlock
        {
            Text = L.T("USB 有线", "USB Wired"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        oobeUsbDesc = new TextBlock
        {
            Text = L.T("插线即用，自动识别", "Plug in for instant play"),
            FontSize = 12,
            Opacity = 0.76,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var oobeUsbRow = new Grid { ColumnSpacing = 7, MinHeight = 20 };
        oobeUsbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        oobeUsbRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        oobeUsbRow.ColumnDefinitions.Add(new ColumnDefinition());
        oobeUsbRow.Children.Add(oobeUsbIcon);
        Grid.SetColumn(oobeUsbTitle, 1);
        Grid.SetColumn(oobeUsbDesc, 2);
        oobeUsbRow.Children.Add(oobeUsbTitle);
        oobeUsbRow.Children.Add(oobeUsbDesc);

        oobeBtIcon = new FontIcon
        {
            Glyph = "\uE702",
            FontFamily = IconFont,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };
        oobeBtTitle = new TextBlock
        {
            Text = L.T("蓝牙无线", "Bluetooth"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        oobeBtDesc = new TextBlock
        {
            Text = L.T("拔 USB 线 · 长按 Create+PS 3 秒", "Unplug USB · Hold Create+PS 3s"),
            FontSize = 12,
            Opacity = 0.86,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var oobeBtLine1 = new Grid { ColumnSpacing = 7 };
        oobeBtLine1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        oobeBtLine1.ColumnDefinitions.Add(new ColumnDefinition());
        oobeBtLine1.Children.Add(oobeBtTitle);
        Grid.SetColumn(oobeBtDesc, 1);
        oobeBtLine1.Children.Add(oobeBtDesc);

        oobeBtHint = new TextBlock
        {
            Text = L.T("至快速双闪蓝灯（慢闪为回连上次设备）", "Until rapid double blue flash (slow = reconnect)"),
            FontSize = 11,
            Opacity = 0.62,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var oobeBtTextCol = new StackPanel { Spacing = 1, Children = { oobeBtLine1, oobeBtHint } };
        var oobeBtRow = new Grid { ColumnSpacing = 7 };
        oobeBtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        oobeBtRow.ColumnDefinitions.Add(new ColumnDefinition());
        oobeBtRow.Children.Add(oobeBtIcon);
        Grid.SetColumn(oobeBtTextCol, 1);
        oobeBtRow.Children.Add(oobeBtTextCol);

        oobeStatusDot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4.5, 0, 0)
        };
        oobeStatusText = new TextBlock
        {
            Text = L.T("蓝牙已就绪：手柄快闪蓝灯后，在「蓝牙设置」中添加即可。", "Bluetooth ready: once flashing fast, add it in Bluetooth Settings."),
            FontSize = 11.5,
            LineHeight = 15.5,
            Opacity = 0.88,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var oobeStatusGrid = new Grid { ColumnSpacing = 8 };
        oobeStatusGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        oobeStatusGrid.ColumnDefinitions.Add(new ColumnDefinition());
        oobeStatusGrid.Children.Add(oobeStatusDot);
        Grid.SetColumn(oobeStatusText, 1);
        oobeStatusGrid.Children.Add(oobeStatusText);
        oobeStatusCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 6, 9, 6),
            Child = oobeStatusGrid
        };

        oobeTopStack = new StackPanel
        {
            Spacing = 7,
            Children = { oobeUsbRow, oobeBtRow, oobeStatusCard }
        };

        oobeBtSettingsText = new TextBlock
        {
            Text = L.T("蓝牙设置 ↗", "Bluetooth Settings ↗"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        OobeBtSettingsBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 32,
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE702", FontFamily = IconFont, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center },
                    oobeBtSettingsText
                }
            }
        };
        AutomationProperties.SetName(OobeBtSettingsBtn, L.T("打开 Windows 蓝牙设置", "Open Windows Bluetooth Settings"));
        ToolTipService.SetToolTip(OobeBtSettingsBtn, L.T("跳转至系统「蓝牙和其他设备」", "Open Windows Bluetooth & devices"));
        OobeBtSettingsBtn.Click += (_, _) =>
        {
            if (!App.Testing)
            {
                BtEnvironmentProbe.OpenBluetoothSettings();
                nextBtEnvCheckTick = Environment.TickCount64 + 1200;
            }
        };

        OobeDismissBtn = new Button
        {
            Content = L.T("知道了", "Got it"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 32,
            Padding = new Thickness(10, 5, 10, 5),
            CornerRadius = new CornerRadius(4),
            FontSize = 12.5,
            FontWeight = FontWeights.Medium
        };
        AutomationProperties.SetName(OobeDismissBtn, L.T("关闭新手引导", "Dismiss first-run guide"));
        ToolTipService.SetToolTip(OobeDismissBtn, L.T("跳过引导（连上任意手柄也会自动完成）", "Dismiss guide (also finishes automatically once connected)"));
        OobeDismissBtn.Click += (_, _) => app.CompleteOobe();

        oobeBottomBar = new Grid { ColumnSpacing = 8 };
        oobeBottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        oobeBottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        oobeBottomBar.Children.Add(OobeBtSettingsBtn);
        Grid.SetColumn(OobeDismissBtn, 1);
        oobeBottomBar.Children.Add(OobeDismissBtn);

        oobeSection = MakeModeSection(oobeTopStack, oobeBottomBar);
        oobeSection.Visibility = Visibility.Collapsed;

        // ---- Consolidated Footer (Transient Save Indicator + 5 Direct Icon Buttons, Zero Overflow Menu) ----
        savedIcon = new FontIcon
        {
            Glyph = "\uE73E",
            FontFamily = IconFont,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        SavedStatus = new TextBlock
        {
            Text = L.T("已同步", "Synced"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        savedBadge = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Opacity = 0.0,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(220) },
            Children = { savedIcon, SavedStatus }
        };

        radialBtn = FooterIcon(KeyVisual.RadialWheelIcon(14), L.T("快捷轮盘", "Radial Menu"), () => app.ToggleRadialOverlay(fromGamepad: false));
        reconnectBtn = FooterGlyph("\uE72C", L.T("重连手柄", "Reconnect controller"), () =>
        {
            if (app.engine != null) app.engine.Restart = true;
            nextOcCheckTick = 0;
            nextAudioCheckTick = 0;
            nextBtEnvCheckTick = 0;
            if (OobeVisible) RefreshBtEnvironmentAsync();
            app.RefreshInfo();
            ShowSaveFeedback(saving: false, error: false, customText: L.T("已重新扫描", "Rescanning"));
        });
        SettingsBtn = FooterGlyph("\uE713", L.T("软件设置", "Settings"), () => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.SettingsGeneral); });
        quitBtn = FooterGlyph("\uE7E8", L.T("退出", "Exit"), () => app.Quit());

        footer = new Grid { Height = 32, Margin = new Thickness(0, 2, 0, 0) };
        footer.Children.Add(savedBadge);
        footer.Children.Add(noticeBadgeBtn);
        footer.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { radialBtn, reconnectBtn, SettingsBtn, quitBtn }
        });

        // Fixed top hero section keeps the DualCircleOrb at an invariant Y-offset across all modes
        // so switching modes NEVER shifts the window or teleports the Output Orb away from the mouse.
        var topHeroStack = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                heroCanvasRow,
                readoutBlock,
                telemetryRow,
                sectionDivider
            }
        };

        // Stretch-hosted mode slot keeps inline controls top-aligned and the 32px dual popout bar
        // pinned to the exact same bottom Y-coordinate across Virtual, Direct (USB/BT), Keyboard, and First-Run OOBE.
        modeSlotHost = new Grid
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            Children =
            {
                virtualSection,
                directSection,
                keyboardSection,
                oobeSection
            }
        };

        frameLayout = new Grid { RowSpacing = 5, Padding = new Thickness(16, 10, 16, 8) };
        frameLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        frameLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        frameLayout.RowDefinitions.Add(new RowDefinition());
        frameLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        frameLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        frameLayout.Children.Add(dragHeader);
        Grid.SetRow(topHeroStack, 1);
        frameLayout.Children.Add(topHeroStack);
        Grid.SetRow(modeSlotHost, 2);
        frameLayout.Children.Add(modeSlotHost);
        Grid.SetRow(footerDivider, 3);
        frameLayout.Children.Add(footerDivider);
        Grid.SetRow(footer, 4);
        frameLayout.Children.Add(footer);

        rootGrid = new Grid { Children = { bloomLayer, frameLayout } };

        shellBorder = new Border
        {
            CornerRadius = corner,
            BorderThickness = new Thickness(0),
            Child = rootGrid
        };
        Content = shellBorder;

        KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && app.ModeCandidate.Active && !app.Busy)
            {
                app.ConfirmModeCandidateNow();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Escape && !app.Busy && !directMoreMenu.IsOpen && !noticeFlyout.IsOpen)
            {
                if (app.ModeCandidate.Active)
                {
                    app.CancelModeCandidate();
                    e.Handled = true;
                    return;
                }
                if (app.Coordinator.IsCompanionVisible)
                {
                    app.Coordinator.CloseCompanion();
                    e.Handled = true;
                    return;
                }
                app.HideQuick();
                e.Handled = true;
            }
        };

        ApplyLook(dark, glassLevel, app.Accent);
    }

    internal void ApplyLanguage()
    {
        AutomationProperties.SetName(profileButton, L.T("打开游戏自动方案弹出面板", "Open game profiles panel"));
        ToolTipService.SetToolTip(profileButton, L.T("游戏方案", "Game Profiles"));
        AutomationProperties.SetName(PinButton, L.T("固定并置顶", "Pin on top"));
        ToolTipService.SetToolTip(PinButton, L.T("置顶", "Pin"));
        AutomationProperties.SetName(pauseButton, L.T("暂停或恢复", "Pause or resume"));
        AutomationProperties.SetName(hideButton, L.T("收至托盘", "Minimize to tray"));
        ToolTipService.SetToolTip(hideButton, L.T("隐藏", "Hide"));
        AutomationProperties.SetName(hwRateBtn, L.T("USB 回报率与 1000Hz 超频切换", "USB polling rate and 1000Hz overclock toggle"));
        AutomationProperties.SetName(shieldPill, L.T("切换实体手柄隐藏（HidHide）", "Toggle HidHide cloaking"));
        ToolTipService.SetToolTip(shieldPill, L.T("隐藏实体手柄", "Hide physical controller"));
        AutomationProperties.SetName(noticeBadgeBtn, L.T("查看状态提示", "View status notice"));
        ToolTipService.SetToolTip(noticeBadgeBtn, L.T("查看详情", "View details"));
        AutomationProperties.SetName(RumbleSlider, L.T("震动强度", "Rumble intensity"));
        AutomationProperties.SetName(rumbleTestBtn, L.T("振动测试", "Rumble test"));
        ToolTipService.SetToolTip(rumbleTestBtn, L.T("振动测试", "Rumble test"));
        rumbleRowLabel.Text = L.T("震动", "Rumble");
        virtualVolLabel.Text = L.T("音量", "Volume");
        AutomationProperties.SetName(virtualSpeakerSlider, L.T("手柄音量", "Controller volume"));
        AutomationProperties.SetName(TouchMouseToggle, L.T("启用触控板鼠标", "Enable touchpad mouse"));
        AutomationProperties.SetName(MappingPopoutBtn, L.T("打开按键与摇杆配置弹出菜单", "Open button and stick mappings"));
        feelBtnText.Text = L.T("高级手感", "Feel & Gyro");
        AutomationProperties.SetName(FeelPopoutBtn, L.T("打开高级手感弹出菜单", "Open feel, touchpad, and gyro settings"));
        directChimeMenuItem.Text = L.T("试听扬声器", "Test Speaker Chime");
        directRefreshMenuItem.Text = L.T("重新检测", "Re-check Audio");
        directSoundMenuItem.Text = L.T("Windows 声音设置", "Windows Sound Settings");
        directAutoMuteMenuItem.Text = L.T("直连时自动静音麦克风", "Auto-mute mic in Direct mode");
        AutomationProperties.SetName(directMoreBtn, L.T("更多声音选项", "More audio options"));
        ToolTipService.SetToolTip(directMoreBtn, L.T("声音选项", "Audio options"));
        AutomationProperties.SetName(directSpeakerSlider, L.T("手柄音量（同时影响扬声器和原生振动）", "Controller volume (speaker & native haptics)"));
        directFollowToggle.Content = L.T("跟随系统", "Sync Sys");
        AutomationProperties.SetName(directFollowToggle, L.T("切换音量跟随系统", "Toggle follow system volume"));
        ToolTipService.SetToolTip(directFollowToggle, L.T("跟随系统音量", "Follow system volume"));
        directVolLabel.Text = L.T("音量", "Volume");
        directAutoMuteLabel.Text = L.T("直连自动静音麦", "Auto-mute Mic");
        AutomationProperties.SetName(directAutoMuteToggle, L.T("直连时自动静音麦克风", "Auto-mute mic in Direct mode"));
        directBtOnlyText.Text = L.T("蓝牙直连", "BT Direct");
        if (!btFullBusy) directBtBtnText.Text = L.T("全功能模式", "Full Mode");
        AutomationProperties.SetName(directBtHapticsBtn, L.T("一键启用无线全功能模式（DS5）", "Enable Wireless Full Mode (DS5)"));
        ToolTipService.SetToolTip(directBtHapticsBtn, L.T("一键切换至 DS5 复合模式：启用无线高清触觉、自适应扳机、扬声器/3.5mm 耳机与无线麦", "One-click switch to Composite DS5 for wireless HD haptics, adaptive triggers, audio & mic"));
        oobeUsbTitle.Text = L.T("USB 有线", "USB Wired");
        oobeUsbDesc.Text = L.T("插线即用，自动识别", "Plug in for instant play");
        oobeBtTitle.Text = L.T("蓝牙无线", "Bluetooth");
        oobeBtDesc.Text = L.T("拔 USB 线 · 长按 Create+PS 3 秒", "Unplug USB · Hold Create+PS 3s");
        oobeBtHint.Text = L.T("至快速双闪蓝灯（慢闪为回连上次设备）", "Until rapid double blue flash (slow = reconnect)");
        oobeBtSettingsText.Text = L.T("蓝牙设置 ↗", "Bluetooth Settings ↗");
        AutomationProperties.SetName(OobeBtSettingsBtn, L.T("打开 Windows 蓝牙设置", "Open Windows Bluetooth Settings"));
        ToolTipService.SetToolTip(OobeBtSettingsBtn, L.T("跳转至系统「蓝牙和其他设备」", "Open Windows Bluetooth & devices"));
        OobeDismissBtn.Content = L.T("知道了", "Got it");
        AutomationProperties.SetName(OobeDismissBtn, L.T("关闭新手引导", "Dismiss first-run guide"));
        ToolTipService.SetToolTip(OobeDismissBtn, L.T("跳过引导（连上任意手柄也会自动完成）", "Dismiss guide (also finishes automatically once connected)"));
        ApplyBtEnvironment();
        btRouteSpeakerItem.Text = L.T("手柄扬声器", "Controller Speaker");
        btRouteHeadphoneItem.Text = L.T("3.5mm 耳机", "3.5mm Headset");
        btAllowMicItem.Text = L.T("无线麦克风（需 HidHide）", "Wireless Mic (HidHide)");
        directMapBtnText.Text = directBtMapBtnText.Text = L.T("按键与摇杆配置", "Buttons & Sticks");
        directHwTestBtnText.Text = directBtHwTestBtnText.Text = L.T("硬件测试", "HW Test");
        AutomationProperties.SetName(directHwTestBtn, L.T("打开硬件测试面板", "Open hardware test panel"));
        AutomationProperties.SetName(directBtHwTestBtn, L.T("打开硬件测试面板", "Open hardware test panel"));
        kbdPresetBtn.Content = L.T("桌面预设", "Desktop Preset");
        AutomationProperties.SetName(kbdPresetBtn, L.T("一键应用桌面键鼠预设", "Apply desktop mouse & keyboard preset"));
        ToolTipService.SetToolTip(kbdPresetBtn, L.T("一键配置桌面键鼠（左转盘滚轮 · 右鼠标 · ×/R2 左键）", "Apply desktop mouse & keyboard preset"));
        kbdSpeedLabel.Text = L.T("灵敏度", "Speed");
        AutomationProperties.SetName(kbdSpeedSlider, L.T("摇杆鼠标与滚轮灵敏度", "Stick mouse & scroll sensitivity"));
        AutomationProperties.SetName(kbdSpeedResetBtn, L.T("重置灵敏度为 100%", "Reset sensitivity to 100%"));
        ToolTipService.SetToolTip(kbdSpeedResetBtn, L.T("重置为 100%", "Reset to 100%"));
        AutomationProperties.SetName(kbdTouchToggle, L.T("启用触控板鼠标", "Enable touchpad mouse"));
        kbdPreviewBtnText.Text = L.T("扳机与预览", "Triggers");
        AutomationProperties.SetName(radialBtn, L.T("快捷轮盘", "Radial Menu"));
        ToolTipService.SetToolTip(radialBtn, L.T("快捷轮盘", "Radial Menu"));
        AutomationProperties.SetName(reconnectBtn, L.T("重连手柄", "Reconnect controller"));
        ToolTipService.SetToolTip(reconnectBtn, L.T("重连手柄", "Reconnect controller"));
        AutomationProperties.SetName(SettingsBtn, L.T("软件设置", "Settings"));
        ToolTipService.SetToolTip(SettingsBtn, L.T("软件设置", "Settings"));
        AutomationProperties.SetName(quitBtn, L.T("退出", "Exit"));
        ToolTipService.SetToolTip(quitBtn, L.T("退出", "Exit"));

        for (int i = 0; i < activeModes.Length && i < railLabels.Length; i++)
        {
            railLabels[i].Text = ProtocolTheme.OutputShortName(activeModes[i]);
            AutomationProperties.SetName(railButtons[i], $"{ProtocolTheme.OutputFullName(activeModes[i])} ({i + 1}/{activeModes.Length})");
        }
        lastVisualKey = default;
        lastTelemetryKey = default;
        lastStatusKey = default;
        ApplyAudioHealth();
        ApplyMicButtons();
        Sync();
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
    }

    internal void ShowSaveFeedback(bool saving, bool error = false, string? customText = null, int holdMs = 1300)
    {
        savedFadeTimer.Stop();
        if (error)
        {
            savedIcon.Glyph = "\uE7BA";
            savedIcon.Foreground = new SolidColorBrush(dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
            SavedStatus.Text = customText ?? L.T("未保存", "Unsaved");
            SavedStatus.Foreground = savedIcon.Foreground;
            savedBadge.Opacity = 0.92;
            return;
        }
        if (saving)
        {
            savedIcon.Glyph = "\uE895";
            savedIcon.ClearValue(Control.ForegroundProperty);
            SavedStatus.Text = customText ?? L.T("保存中…", "Saving…");
            SavedStatus.ClearValue(TextBlock.ForegroundProperty);
            savedBadge.Opacity = 0.68;
            return;
        }
        savedIcon.Glyph = "\uE73E";
        savedIcon.Foreground = new SolidColorBrush(dark ? ProtocolTheme.XInputHi : ProtocolTheme.XInputDarkText);
        SavedStatus.Text = customText ?? L.T("已同步", "Synced");
        SavedStatus.ClearValue(TextBlock.ForegroundProperty);
        savedBadge.Opacity = 0.78;
        if (!App.Testing)
        {
            savedFadeTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(800, holdMs));
            savedFadeTimer.Start();
        }
    }

    internal bool OobeVisible => oobeSection.Visibility == Visibility.Visible;

    internal void SetBtFullBusy(bool busy, string? label = null)
    {
        btFullBusy = busy;
        directBtHapticsBtn.IsEnabled = !busy;
        directBtBtnText.Text = busy && !string.IsNullOrEmpty(label) ? label : L.T("全功能模式", "Full Mode");
    }

    internal void SetBtEnvironmentForTesting(BtEnvironmentSnapshot snapshot)
    {
        lastBtEnv = snapshot;
        ApplyBtEnvironment();
    }

    internal double MeasureOobeOverflowDip()
    {
        UpdateLayout();
        double slotH = modeSlotHost.ActualHeight;
        double slotW = modeSlotHost.ActualWidth;
        if (slotH <= 0 || slotW <= 0) return 0.0;
        oobeTopStack.Measure(new Windows.Foundation.Size(Math.Max(1.0, slotW - 4.0), double.PositiveInfinity));
        double barH = Math.Max(oobeBottomBar.ActualHeight, 32.0);
        double needed = oobeTopStack.DesiredSize.Height + 8.0 + barH + 6.0;
        return Math.Max(0.0, needed - slotH);
    }

    internal void NotifyDeviceChanged()
    {
        nextBtEnvCheckTick = 0;
        if (!App.Testing && OobeVisible && app.Coordinator?.IsPrimaryVisible == true)
            RefreshBtEnvironmentAsync();
    }

    async void RefreshBtEnvironmentAsync()
    {
        if (checkingBtEnv || App.Testing) return;
        checkingBtEnv = true;
        try
        {
            var snap = await Task.Run(BtEnvironmentProbe.Inspect);
            lastBtEnv = snap;
            ApplyBtEnvironment();
        }
        catch { }
        finally
        {
            checkingBtEnv = false;
            nextBtEnvCheckTick = Environment.TickCount64 + 3000;
        }
    }

    void ApplyBtEnvironment()
    {
        Color dotColor;
        string text;
        bool accentBtBtn = true;
        switch (lastBtEnv.Status)
        {
            case BtEnvStatus.NoAdapter:
                dotColor = dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText;
                text = L.T("未检测到蓝牙适配器：可插 USB 线即用，或接入蓝牙 5.0+ 适配器。", "No Bluetooth adapter found. Plug in USB or attach a BT 5.0+ adapter.");
                accentBtBtn = false;
                break;
            case BtEnvStatus.RadioOff:
                dotColor = dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText;
                text = L.T("Windows 蓝牙已关闭：点下方「蓝牙设置」开启后再配对。", "Bluetooth is off. Open Bluetooth Settings below to turn it on.");
                break;
            case BtEnvStatus.PairedDualSense:
                dotColor = dark ? ProtocolTheme.XInput : ProtocolTheme.XInputDarkText;
                string model = lastBtEnv.HasEdgePaired ? "DualSense Edge" : "DualSense";
                text = L.F("检测到已配对 {0}：短按 PS 键回连；若失败请在蓝牙设置中删除重配。", "Paired {0} found: tap PS to reconnect, or remove & re-pair in Settings.", model);
                break;
            default:
                dotColor = dark ? ProtocolTheme.DS5 : ProtocolTheme.DS5Light;
                text = L.T("蓝牙已就绪：手柄快闪蓝灯后，在「蓝牙设置」中添加即可。", "Bluetooth ready: once flashing fast, add it in Bluetooth Settings.");
                break;
        }
        oobeStatusDot.Background = new SolidColorBrush(dotColor);
        oobeStatusText.Text = text;
        OobeBtSettingsBtn.Style = (Style)Application.Current.Resources[accentBtBtn ? "AccentButtonStyle" : "DefaultButtonStyle"];
    }

    void UpdateModeSlotVisibility(bool showOobe)
    {
        oobeSection.Visibility = showOobe ? Visibility.Visible : Visibility.Collapsed;
        if (showOobe)
        {
            virtualSection.Visibility = Visibility.Collapsed;
            directSection.Visibility = Visibility.Collapsed;
            keyboardSection.Visibility = Visibility.Collapsed;
            return;
        }
        var mode = CommittedMode;
        bool isVirtual = mode is not (OutputMode.Direct or OutputMode.Keyboard);
        virtualSection.Visibility = isVirtual ? Visibility.Visible : Visibility.Collapsed;
        directSection.Visibility = mode == OutputMode.Direct ? Visibility.Visible : Visibility.Collapsed;
        keyboardSection.Visibility = mode == OutputMode.Keyboard ? Visibility.Visible : Visibility.Collapsed;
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
        app.Coordinator?.EndDrag();
        app.Coordinator?.SyncCompanionPosition();
    }

    // Pure non-blocking WinUI 3 pointer-capture drag using physical screen coordinates.
    // Avoids synchronous SendMessage(WM_NCLBUTTONDOWN, HTCAPTION) inside XAML PointerPressed,
    // which re-enters a nested Win32 modal move loop inside DesktopWindowXamlSource and deadlocks/freezes UI input.
    void AttachWindowDrag(FrameworkElement el)
    {
        el.PointerPressed += (_, e) =>
        {
            if (windowDragging) return;
            if (!ReferenceEquals(e.OriginalSource, el) || !e.GetCurrentPoint(el).Properties.IsLeftButtonPressed)
                return;
            if (!GetCursorPos(out var cursor)) return;
            windowDragging = true;
            dragPointerId = e.Pointer.PointerId;
            dragElement = el;
            dragStartCursor = cursor;
            dragStartWinPos = window.AppWindow.Position;
            lastCompanionDragSync = 0;
            app.Coordinator?.BeginDrag();
            el.CapturePointer(e.Pointer);
            e.Handled = true;
        };
        el.PointerMoved += (_, e) =>
        {
            if (!windowDragging || e.Pointer.PointerId != dragPointerId) return;
            if (!e.GetCurrentPoint(el).Properties.IsLeftButtonPressed)
            {
                EndWindowDrag(e.Pointer);
                return;
            }
            if (!GetCursorPos(out var cur)) return;
            int nx = dragStartWinPos.X + (cur.X - dragStartCursor.X);
            int ny = dragStartWinPos.Y + (cur.Y - dragStartCursor.Y);
            window.AppWindow.Move(new PointInt32(nx, ny));
            if (app.Coordinator?.IsCompanionVisible == true)
            {
                long now = Environment.TickCount64;
                if (now - lastCompanionDragSync >= 16)
                {
                    lastCompanionDragSync = now;
                    app.Coordinator.SyncCompanionPosition();
                }
            }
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

    static Grid MakeModeSection(FrameworkElement topControls, FrameworkElement bottomBar)
    {
        var g = new Grid { RowSpacing = 8, Padding = new Thickness(2, 4, 2, 2) };
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        topControls.VerticalAlignment = VerticalAlignment.Top;
        g.Children.Add(topControls);
        Grid.SetRow(bottomBar, 1);
        g.Children.Add(bottomBar);
        return g;
    }

    static Grid MakeSliderActionRow(TextBlock label, PageSlider slider, TextBlock valueText, FrameworkElement trailing)
    {
        var row = new Grid { ColumnSpacing = 7, MinHeight = 32 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        label.VerticalAlignment = VerticalAlignment.Center;
        slider.VerticalAlignment = VerticalAlignment.Center;
        valueText.VerticalAlignment = VerticalAlignment.Center;
        trailing.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(valueText, 2);
        Grid.SetColumn(trailing, 3);
        row.Children.Add(slider);
        row.Children.Add(valueText);
        row.Children.Add(trailing);
        return row;
    }

    static Grid MakePopoutBtnContent(string glyph, TextBlock label)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new FontIcon { Glyph = glyph, FontFamily = IconFont, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 });
        Grid.SetColumn(label, 1);
        g.Children.Add(label);
        var chev = new FontIcon { Glyph = "\uE76C", FontFamily = IconFont, FontSize = 10, Opacity = 0.56, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chev, 2);
        g.Children.Add(chev);
        return g;
    }

    (Button Button, FontIcon Icon) CreateMicIconButton()
    {
        var icon = new FontIcon { Glyph = "\uE720", FontFamily = IconFont, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) };
        var btn = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = icon
        };
        AutomationProperties.SetName(btn, L.T("切换手柄麦克风静音", "Toggle controller microphone mute"));
        ToolTipService.SetToolTip(btn, L.T("静音麦克风", "Mute mic"));
        btn.Click += async (_, _) => await ToggleRealMicAsync();
        return (btn, icon);
    }

    static Button FooterGlyph(string glyph, string tip, Action click) =>
        FooterIcon(new FontIcon { Glyph = glyph, FontFamily = IconFont, FontSize = 13.5 }, tip, click);

    static Button FooterIcon(FrameworkElement icon, string tip, Action click)
    {
        var btn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = icon
        };
        AutomationProperties.SetName(btn, tip);
        ToolTipService.SetToolTip(btn, tip);
        btn.Click += (_, _) => click();
        return btn;
    }

    // ---- Auto-Reveal Labeled Vertical Protocol Rail & 1.0s/0.2s Hover/Leave Coordination ----

    internal void SetRailRevealForTesting(bool reveal)
    {
        orbOutputHovered = reveal;
        UpdateRailVisibility();
    }

    internal void SetAudioHealthForTesting(AudioHealth health)
    {
        lastAudio = health;
        ApplyAudioHealth();
        ApplyMicButtons();
    }

    void OnOrbOrRailHoverChanged()
    {
        bool hovering = IsOutputOrRailHovered;
        if (hovering)
        {
            railHideTimer.Stop();
            UpdateRailVisibility();
            app.OnModeOrbPointerEntered();
        }
        else
        {
            railHideTimer.Stop();
            railHideTimer.Start();
            app.OnModeOrbPointerLeft();
        }
    }

    void UpdateRailVisibility()
    {
        bool show = orbOutputHovered || railHovered || railFocused || app.ModeCandidate.Active;
        railPanel.Opacity = show ? 1.0 : 0.0;
        railPanel.IsHitTestVisible = show;
        // Use WinUI 3 native UIElement.Translation + TranslationTransition to stay on the same
        // facade animation pipeline as OpacityTransition (never mix ElementCompositionPreview on it).
        railPanel.Translation = show ? Vector3.Zero : new Vector3(6f, 0f, 0f);
    }

    internal void OnPrimaryOpened()
    {
        Orb.ResetPointerState();
        orbOutputHovered = false;
        railHovered = false;
        railFocused = false;
        UpdateRailVisibility();
        nextAudioCheckTick = 0;
        audioRetryStep = 0;
        nextOcCheckTick = 0;
        nextBtEnvCheckTick = 0;
        Sync();
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
    }

    internal void OnPrimaryHidden()
    {
        EndWindowDrag();
        fillTimer.Stop();
        Orb.ClearPendingFill();
        Orb.ResetPointerState();
        orbOutputHovered = false;
        railHovered = false;
        railFocused = false;
        UpdateRailVisibility();
    }

    void RebuildProtocolRail(OutputMode[] modes)
    {
        if (ReferenceEquals(modes, activeModes)) return;
        activeModes = modes;
        railPanel.Children.Clear();
        railButtons = new Button[modes.Length];
        railRings = new Border[modes.Length];
        railSwatches = new ProtocolSwatch[modes.Length];
        railLabels = new TextBlock[modes.Length];

        for (int i = 0; i < modes.Length; i++)
        {
            int idx = i;
            var mode = modes[i];
            var swatch = railSwatches[i] = new ProtocolSwatch(12, directBandWidth: 2.1, withGlint: false)
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var ring = railRings[i] = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = swatch
            };
            var label = railLabels[i] = new TextBlock
            {
                Text = ProtocolTheme.OutputShortName(mode),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { ring, label }
            };
            // Curved arc dock offsets hugging the right perimeter of the Output Orb (uniform pill width keeps the 5 swatches on a true circular arc).
            double arcIndent = modes.Length == 5
                ? i switch { 0 or 4 => 12.0, 1 or 3 => 4.0, _ => 0.0 }
                : i == 0 || i == modes.Length - 1 ? 8.0 : 0.0;

            var btn = railButtons[i] = new Button
            {
                Width = 72,
                Height = 26,
                MinWidth = 72,
                MinHeight = 26,
                Padding = new Thickness(5, 0, 8, 0),
                Margin = new Thickness(0, 0, arcIndent, 0),
                CornerRadius = new CornerRadius(13),
                HorizontalAlignment = HorizontalAlignment.Right,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = row
            };
            AutomationProperties.SetName(btn, $"{ProtocolTheme.OutputFullName(mode)} ({i + 1}/{modes.Length})");
            btn.Click += (_, _) => SelectFromRail(idx, immediate: true);
            btn.KeyDown += (_, e) => OnRailKeyDown(idx, e);
            railPanel.Children.Add(btn);
        }
        lastVisualKey = default;
    }

    void OnRailKeyDown(int idx, KeyRoutedEventArgs e)
    {
        if (activeModes.Length == 0) return;
        int next = idx;
        switch (e.Key)
        {
            case VirtualKey.Down: next = (idx + 1) % activeModes.Length; break;
            case VirtualKey.Up: next = (idx - 1 + activeModes.Length) % activeModes.Length; break;
            case VirtualKey.Home: next = 0; break;
            case VirtualKey.End: next = activeModes.Length - 1; break;
            default: return;
        }
        e.Handled = true;
        railButtons[next].Focus(FocusState.Keyboard);
        SelectFromRail(next, immediate: false);
    }

    void SelectFromRail(int targetIdx, bool immediate = false)
    {
        if (targetIdx < 0 || targetIdx >= activeModes.Length || app.Paused) return;
        var chosen = activeModes[targetIdx];
        if (app.ModeCandidate.Active && app.ModeCandidate.TargetMode == chosen)
        {
            app.ConfirmModeCandidateNow();
            return;
        }
        var currentDisplayed = app.ModeCandidate.Active ? app.ModeCandidate.TargetMode : CommittedMode;
        int curIdx = Array.IndexOf(activeModes, currentDisplayed);
        int dir = curIdx < 0 || targetIdx >= curIdx ? 1 : -1;
        app.StepModeCandidate(chosen, dir, fromTray: false);
        if (immediate)
            app.ConfirmModeCandidateNow();
    }

    void OnOrbModeScrolled(int steps)
    {
        if (activeModes.Length == 0 || steps == 0 || app.Paused) return;
        var baseMode = app.ModeCandidate.Active ? app.ModeCandidate.TargetMode : CommittedMode;
        int cur = Array.IndexOf(activeModes, baseMode);
        int nextIdx = cur < 0
            ? (steps > 0 ? 0 : activeModes.Length - 1)
            : ((cur + steps) % activeModes.Length + activeModes.Length) % activeModes.Length;
        var nextMode = activeModes[nextIdx];
        int dir = steps > 0 ? 1 : -1;
        app.StepModeCandidate(nextMode, dir, fromTray: false);
    }

    void OnOutputOrbClicked()
    {
        if (app.ModeCandidate.Active)
        {
            app.ConfirmModeCandidateNow();
            return;
        }
        if (app.Paused)
        {
            app.TogglePause();
            return;
        }
        OutputMode next = CommittedMode == OutputMode.Direct ? lastVirtualMode : OutputMode.Direct;
        if (!activeModes.Contains(next)) next = activeModes.FirstOrDefault(m => m != OutputMode.Direct);
        int curIdx = Array.IndexOf(activeModes, CommittedMode);
        int nextIdx = Array.IndexOf(activeModes, next);
        int dir = curIdx >= 0 && nextIdx >= 0 && nextIdx < curIdx ? -1 : 1;
        app.StepModeCandidate(next, dir, fromTray: false);
    }

    void OnInputOrbClicked()
    {
        app.CancelModeCandidate();
        app.OpenCompanion(CompanionRoute.Telemetry);
    }

    internal void PreviewOrbTransition(OutputMode nextMode, int dir)
    {
        OutputMode prevMode = app.ModeCandidate.Active ? lastPreviewedMode : CommittedMode;
        if (prevMode == nextMode) prevMode = app.ModeCandidate.OriginMode;
        lastPreviewedMode = nextMode;
        lastVisualKey = default;
        lastTelemetryKey = default;
        UpdateRailVisibility();
        Orb.TriggerModeSweep(prevMode, nextMode, dir);
        if (!App.Testing && !fillTimer.IsRunning) fillTimer.Start();
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
    }

    void OnFillTimerTick()
    {
        if (!app.ModeCandidate.Active || app.ModeCandidate.FromTray || app.Paused)
        {
            fillTimer.Stop();
            return;
        }
        long now = Environment.TickCount64;
        if (app.ModeCandidate.TryConsumeDue(now, out var targetMode, out var profileKey, out _))
        {
            fillTimer.Stop();
            app.CommitModeCandidateFromUi(targetMode, profileKey);
        }
    }

    internal void RefreshCandidateVisuals(double? progressOverrideForTesting = null)
    {
        var cand = app.ModeCandidate;
        if (cand.Active && !cand.FromTray && !app.Paused)
        {
            if (progressOverrideForTesting.HasValue)
                Orb.SetPendingFill(cand.OriginMode, cand.TargetMode, cand.Direction, progressOverrideForTesting.Value);
            if (!App.Testing && !fillTimer.IsRunning) fillTimer.Start();
            UpdateRailVisibility();
        }
        else
        {
            if (fillTimer.IsRunning) fillTimer.Stop();
            lastPreviewedMode = CommittedMode;
            UpdateRailVisibility();
        }
    }

    internal void OnCandidateCanceled()
    {
        fillTimer.Stop();
        OutputMode prev = lastPreviewedMode;
        lastPreviewedMode = CommittedMode;
        if (prev != CommittedMode)
            Orb.TriggerModeSweep(prev, CommittedMode, -1);
        else
            Orb.ClearPendingFill();
        lastVisualKey = default;
        lastTelemetryKey = default;
        UpdateRailVisibility();
        Sync();
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
    }

    void TriggerVirtualRumbleTest()
    {
        if (app.engine is { Current: { Virtual: true, Raw: not null } } eng && !app.Paused && Edited.Rumble > 0)
        {
            eng.TestRumble(0x6565);
            Orb.TriggerRumbleShake(240);
        }
    }

    void OpenWindowsSound()
    {
        try
        {
            AudioGuard.OpenSoundControlPanel();
            SetDirectTempStatus(L.T("请在播放页选中手柄扬声器 → 配置 → 四声道", "Select DualSense Speaker → Configure → Quadraphonic"), 6500);
        }
        catch (Exception ex)
        {
            SetDirectTempStatus(L.T("无法打开声音设置：", "Cannot open Sound Settings: ") + ex.Message, 4000);
        }
    }

    async Task OnDirectPrimaryActionAsync()
    {
        if (audioPending)
        {
            RefreshAudioHealthAsync(force: true);
            return;
        }
        if (lastAudio.RenderState == EndpointState.Disabled || !lastAudio.Found || lastAudio.RenderState == EndpointState.Missing)
        {
            OpenWindowsSound();
            return;
        }
        if (lastAudio.RenderState == EndpointState.Ambiguous)
        {
            SetDirectTempStatus(L.T("请只连接一只 DualSense 手柄后再测试", "Connect only one DualSense controller to test"), 4000);
            return;
        }
        if (lastAudio.InspectFailed)
        {
            nextAudioCheckTick = 0;
            RefreshAudioHealthAsync(force: true);
            return;
        }
        if (!lastAudio.Quadraphonic)
        {
            OpenWindowsSound();
            return;
        }
        await RunQuadHapticTestAsync();
    }

    void SetDirectTempStatus(string msg, int durationMs = 3600)
    {
        directTempStatus = msg;
        directTempStatusUntil = Environment.TickCount64 + durationMs;
        ApplyAudioHealth();
    }

    internal async Task ToggleRealMicAsync()
    {
        if (micToggleBusy || App.Testing) return;
        micToggleBusy = true;
        try
        {
            bool targetMute = lastAudio.CaptureState == EndpointState.Unique && lastAudio.MicMuteValid
                ? !lastAudio.MicMuted
                : !Edited.MuteMic;
            var snap = app.CurrentStatusSnapshot;
            bool directUsb = snap.Released && !snap.ProbedBluetooth && snap.DevicePath.Length > 0;
            string devPath = snap.DevicePath;
            var (res, ledWritten) = await Task.Run(() =>
            {
                var r = AudioGuard.SetMicMuteExplicit(targetMute);
                bool wrote = r.Ok && directUsb && Reports.TryWriteMicLed(devPath, r.Muted, isBluetooth: false);
                return (r, wrote);
            });
            if (res.Ok)
            {
                app.engine?.NotifyManualMicToggle();
                app.engine?.SetMicLed(res.Muted, alreadyWritten: ledWritten, force: !ledWritten);
                lastAudio = lastAudio with { CaptureState = EndpointState.Unique, HasCapture = true, MicMuteValid = true, MicMuted = res.Muted };
                app.NotifyHud(
                    res.Muted ? L.T("手柄麦克风已静音", "Controller Mic Muted") : L.T("手柄麦克风已开启", "Controller Mic Unmuted"),
                    Edited.Title,
                    durationMs: 1400);
                ApplyMicButtons();
            }
            else
            {
                SetDirectTempStatus(res.Message, 3600);
            }
        }
        finally
        {
            micToggleBusy = false;
        }
    }

    internal void NotifyMicStateChanged(bool muted)
    {
        lastAudio = lastAudio with { CaptureState = EndpointState.Unique, HasCapture = true, MicMuteValid = true, MicMuted = muted };
        ApplyMicButtons();
    }

    async Task ToggleHidHideAsync()
    {
        if (app.Busy) return;
        if (!app.Manage && !App.Testing)
        {
            if (!Takeover.Available())
            {
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("需要 HidHide 驱动", "HidHide Driver Required"),
                    L.T("请先在「软件设置 → 驱动」安装官方 HidHide。", "Please install official HidHide in Settings → Drivers first."));
                return;
            }
            if (!await app.ConfirmAsync(XamlRoot, RequestedTheme, L.T("开启实体手柄隐藏", "Enable HidHide Cloaking"),
                L.T("允许 DualFusion 在虚拟输出时通过 HidHide 自动隐藏实体手柄，避免游戏双输入？", "Allow DualFusion to automatically hide the physical controller via HidHide during virtual output to prevent double input?")))
                return;
        }
        app.SetManage(!app.Manage);
    }

    async Task OnInlineOverclockClickedAsync()
    {
        if (ocToggleBusy || app.Busy || App.Testing) return;
        if (StoreEnv.IsStoreBuild || !VirtualSense.Elevated)
        {
            app.OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
            return;
        }
        bool turningOn = lastOc?.FilterEnabled != true;
        if (!await app.ConfirmAsync(XamlRoot, RequestedTheme,
            turningOn ? L.T("开启 USB 1000Hz 超频", "Enable USB 1000Hz Overclock") : L.T("恢复默认 250Hz", "Restore Stock 250Hz"),
            turningOn
                ? L.T("为标准 DualSense 开启微软签名 HIDUSBF NoPatch 1000Hz（免关内存完整性），手柄 USB 会短暂重连约 1 秒。继续？", "Enable Microsoft-signed HIDUSBF NoPatch 1000Hz for standard DualSense (HVCI compatible). USB will briefly reconnect for ~1s. Continue?")
                : L.T("移除 DualSense 1000Hz 滤镜并恢复原生 250Hz？", "Remove the DualSense 1000Hz filter and restore stock 250Hz?")))
            return;

        ocToggleBusy = true;
        hwRateBtn.IsEnabled = false;
        hwText.Text = L.T("USB · 切换中…", "USB · Switching…");
        try
        {
            string msg = await Task.Run(() => turningOn
                ? Overclock.Enable1000Hz(() => app.engine?.SuspendForRestart(1200))
                : Overclock.RestoreDefault(() => app.engine?.SuspendForRestart(1200)));
            nextOcCheckTick = 0;
            RefreshOverclockHealthAsync();
            app.NotifyHud(turningOn ? L.T("USB 1000Hz 已开启", "USB 1000Hz Enabled") : L.T("已恢复默认 250Hz", "Restored Stock 250Hz"), msg, durationMs: 2200);
        }
        catch (Exception ex)
        {
            await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("操作未完成", "Action Failed"), ex.Message);
        }
        finally
        {
            ocToggleBusy = false;
            hwRateBtn.IsEnabled = true;
            Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
        }
    }

    async Task RunQuadHapticTestAsync()
    {
        if (App.Testing || audioTestBusy) return;
        audioTestBusy = true;
        directPrimaryActionBtn.IsEnabled = false;
        Orb.TriggerRumbleShake(240);
        try
        {
            string msg = await Task.Run(AudioGuard.PlayQuadHapticsTest);
            SetDirectTempStatus(msg, 2400);
        }
        catch (Exception ex) { SetDirectTempStatus(L.T("振动测试失败：", "Rumble test failed: ") + ex.Message, 3800); }
        finally
        {
            audioTestBusy = false;
            directPrimaryActionBtn.IsEnabled = true;
        }
    }

    async Task RunSpeakerChimeAsync()
    {
        if (App.Testing || audioTestBusy) return;
        audioTestBusy = true;
        SetDirectTempStatus(L.T("正在试听扬声器…", "Playing speaker chime…"), 2800);
        try
        {
            string msg = await Task.Run(AudioGuard.PlaySpeakerChime);
            SetDirectTempStatus(msg, 2800);
        }
        catch (Exception ex) { SetDirectTempStatus(L.T("试听失败：", "Chime failed: ") + ex.Message, 3500); }
        finally { audioTestBusy = false; }
    }

    async void RefreshOverclockHealthAsync()
    {
        if (checkingOc || App.Testing) return;
        checkingOc = true;
        try
        {
            lastOc = await Task.Run(Overclock.Inspect);
            lastTelemetryKey = default;
            Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
        }
        catch { }
        finally { checkingOc = false; }
    }

    async void RefreshAudioHealthAsync(bool force = false)
    {
        if (App.Testing) return;
        if (checkingAudio)
        {
            pendingAudioRefresh = true;
            return;
        }
        checkingAudio = true;
        pendingAudioRefresh = false;
        int seq = ++audioCheckSeq;
        long devGen = app.CurrentStatusSnapshot.DeviceGeneration;
        bool shouldRetryFast = false;
        try
        {
            var result = await Task.Run(() => AudioGuard.Inspect(preferVirtual: false));
            if (seq != audioCheckSeq) return;
            long liveGen = app.CurrentStatusSnapshot.DeviceGeneration;
            if (!force && devGen != liveGen)
            {
                pendingAudioRefresh = true;
                return;
            }
            lastAudio = result;
            lastAudioDeviceGen = liveGen;
            audioPending = false;
            var snap = app.CurrentStatusSnapshot;
            bool isBtNow = snap.Connected && (snap.Raw is Frame rf ? rf.BT : snap.ProbedBluetooth);
            shouldRetryFast = snap.Connected && !isBtNow &&
                (result.RenderState == EndpointState.Missing || result.InspectFailed);
            if (result.CaptureState == EndpointState.Unique && result.MicMuteValid)
                app.engine?.SetMicLed(result.MicMuted);
            ApplyAudioHealth();
            ApplyMicButtons();
            if (!syncing && Edited.Speaker < 0 && lastAudio.RenderState == EndpointState.Unique && lastAudio.VolumeValid)
            {
                syncing = true;
                directSpeakerSlider.Value = lastAudio.VolumePercent;
                directSpeakerVal.Text = lastAudio.VolumePercent + "%";
                syncing = false;
            }
        }
        catch { shouldRetryFast = true; }
        finally
        {
            checkingAudio = false;
            if (pendingAudioRefresh)
            {
                pendingAudioRefresh = false;
                nextAudioCheckTick = 0;
                RefreshAudioHealthAsync(force: true);
            }
            else if (shouldRetryFast)
            {
                int delay = AudioRetryBackoffMs[Math.Min(audioRetryStep, AudioRetryBackoffMs.Length - 1)];
                audioRetryStep = Math.Min(audioRetryStep + 1, AudioRetryBackoffMs.Length - 1);
                nextAudioCheckTick = Environment.TickCount64 + delay;
            }
            else
            {
                audioRetryStep = 0;
                nextAudioCheckTick = Environment.TickCount64 + 6000;
            }
        }
    }

    void SetDirectActionMode(bool iconOnly, string labelOrGlyph, string tooltip, bool accent)
    {
        if (iconOnly)
        {
            directPrimaryActionBtn.Width = 32;
            directPrimaryActionBtn.Padding = new Thickness(0);
            directPrimaryActionBtn.Content = new FontIcon { Glyph = labelOrGlyph, FontFamily = IconFont, FontSize = 13.5 };
        }
        else
        {
            directPrimaryActionBtn.Width = double.NaN;
            directPrimaryActionBtn.Padding = new Thickness(9, 4, 9, 4);
            directPrimaryActionBtn.Content = new TextBlock { Text = labelOrGlyph, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        }
        directPrimaryActionBtn.Style = (Style)Application.Current.Resources[accent ? "AccentButtonStyle" : "SubtleButtonStyle"];
        AutomationProperties.SetName(directPrimaryActionBtn, tooltip);
        ToolTipService.SetToolTip(directPrimaryActionBtn, tooltip);
    }

    void ApplyAudioHealth()
    {
        bool tempActive = Environment.TickCount64 < directTempStatusUntil && !string.IsNullOrEmpty(directTempStatus);
        if (tempActive)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.DS5);
            ch4Text.Text = directTempStatus;
            return;
        }

        if (audioPending && !App.Testing)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.MutedGray);
            ch4Text.Text = L.T("正在检查声音…", "Checking audio…");
            SetDirectActionMode(iconOnly: true, "\uE72C", L.T("重新检测", "Re-check"), accent: false);
        }
        else if (lastAudio.InspectFailed)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = L.T("无法读取声音设置", "Cannot read audio settings");
            SetDirectActionMode(iconOnly: false, L.T("重试", "Retry"), L.T("重新检测", "Re-check"), accent: false);
        }
        else if (lastAudio.RenderState == EndpointState.Disabled)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = L.T("手柄扬声器已被系统禁用", "Controller speaker disabled");
            SetDirectActionMode(iconOnly: false, L.T("去启用 ↗", "Enable ↗"), L.T("打开声音控制面板启用扬声器", "Open Sound Control Panel to enable"), accent: true);
        }
        else if (lastAudio.RenderState == EndpointState.Ambiguous)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = L.T("检测到多个手柄扬声器", "Multiple controller speakers");
            SetDirectActionMode(iconOnly: false, L.T("请只连一只", "Connect 1"), L.T("请只连一只", "Connect only one"), accent: false);
        }
        else if (lastAudio.RenderState != EndpointState.Unique)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.MutedGray);
            ch4Text.Text = L.T("未找到手柄扬声器", "Controller speaker not found");
            SetDirectActionMode(iconOnly: false, L.T("声音设置", "Sound"), L.T("声音设置", "Sound settings"), accent: false);
        }
        else if (!lastAudio.Quadraphonic)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = lastAudio.Channels == 2 ? L.T("当前为双声道", "Stereo (2ch)") : L.F("当前 {0} 声道（需设四声道）", "{0}ch (Set Quad 4ch)", lastAudio.Channels);
            SetDirectActionMode(iconOnly: false, L.T("设四声道 ↗", "Set 4ch ↗"), L.T("设四声道", "Configure Quadraphonic"), accent: true);
        }
        else if (lastAudio.RenderMuted || (lastAudio.VolumeValid && lastAudio.VolumePercent == 0))
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = lastAudio.RenderMuted ? L.T("手柄扬声器已静音", "Controller speaker muted") : L.T("手柄音量为 0%", "Controller volume is 0%");
            SetDirectActionMode(iconOnly: true, "\uE877", L.T("振动测试", "Rumble test"), accent: false);
        }
        else
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.XInput);
            ch4Text.Text = lastAudio.ChannelMask == 0u ? L.T("检测到 4 声道", "4ch detected") : L.T("四声道已就绪", "Quad haptics ready");
            SetDirectActionMode(iconOnly: true, "\uE877", L.T("振动测试", "Rumble test"), accent: false);
        }
    }

    void ApplyMicButtons()
    {
        bool unique = lastAudio.CaptureState == EndpointState.Unique && lastAudio.MicMuteValid;
        bool ambiguous = lastAudio.CaptureState == EndpointState.Ambiguous;
        var curSnap = app.CurrentStatusSnapshot;
        bool isBt = curSnap.Connected && (curSnap.Raw is Frame curRf ? curRf.BT : curSnap.ProbedBluetooth);
        bool muted = unique ? lastAudio.MicMuted : Edited.MuteMic;

        string glyph = unique && muted ? "\uF781" : "\uE720";
        string tip = isBt && !unique ? L.T("蓝牙不支持手柄麦", "Mic unavailable over Bluetooth")
            : ambiguous ? L.T("多个麦克风", "Multiple mics detected")
            : !unique ? L.T("未检测到麦克风", "Controller mic not found")
            : muted ? L.T("取消静音", "Unmute mic")
            : L.T("静音麦克风", "Mute mic");

        foreach (var (btn, icon) in new[] { (virtualMicBtn, virtualMicIcon), (directMicBtn, directMicIcon) })
        {
            btn.IsEnabled = unique || App.Testing;
            icon.Glyph = glyph;
            if (unique && muted)
                icon.Foreground = new SolidColorBrush(dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
            else
                icon.ClearValue(Control.ForegroundProperty);
            AutomationProperties.SetName(btn, tip);
            ToolTipService.SetToolTip(btn, tip);
        }
        directAutoMuteMenuItem.IsChecked = Edited.MuteMic;
    }

    void UpdateDirectFollowStyle()
    {
        bool following = Edited.Speaker < 0;
        directFollowToggle.IsChecked = following;
    }

    static int CountVirtualModifiedKeys(Profile p)
    {
        int count = 0;
        for (int i = 0; i < Profile.Sources.Length; i++)
            if (p.Keys[i] != DefaultProfileRef.Keys[i] || p.Alternate[i] >= 0 || p.Hold[i] >= 0)
                count++;
        return count;
    }

    static int CountKeyboardBoundKeys(Profile p) => p.KeyboardKeys.Count(k => k > 0);

    internal void HighlightActiveRoute(CompanionRoute route)
    {
        bool isSettings = route is CompanionRoute.SettingsGeneral or CompanionRoute.SettingsAppearance
            or CompanionRoute.SettingsDrivers or CompanionRoute.SettingsDebug or CompanionRoute.SettingsAbout or CompanionRoute.Log;
        SettingsBtn.Style = (Style)Application.Current.Resources[isSettings ? "AccentButtonStyle" : "SubtleButtonStyle"];
    }

    void UpdateWindowTargetSize()
    {
        if (app.Coordinator == null) return;
        // Rock-solid invariant height across all modes & warnings (Scheme A: notices live quietly in the footer!).
        int baseH = TrayCoordinator.PrimaryBaseHeightDip;
        if (previewStatusLine.Visibility == Visibility.Visible) baseH += 22;
        app.Coordinator.SetPrimarySize(TrayCoordinator.PrimaryWidthDip, baseH);
    }

    internal void ApplyAccent(Color accent, bool isDark)
    {
        if (accentColor == accent && dark == isDark) return;
        accentColor = accent;
        dark = isDark;
        Dashboard.ApplyAccentResources(Resources, accentColor, dark);
        lastVisualKey = default;
        lastTelemetryKey = default;
    }

    internal void ApplyLook(bool isDark, GlassLevel level, Color? accent = null)
    {
        dark = isDark;
        glassLevel = level;
        if (accent.HasValue) accentColor = accent.Value;

        RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        Dashboard.ApplyAccentResources(Resources, accentColor, dark);
        backdrop.Apply(dark, level);

        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        bool hc = GlassBackdrop.IsHighContrast();
        var corner = GlassBackdrop.WindowCornerRadius(8);
        shellBorder.CornerRadius = corner;
        bloomLayer.CornerRadius = corner;
        shellBorder.Background = GlassBackdrop.WindowFallbackFill(dark, level, backdrop.Supported);
        shellBorder.BorderThickness = GlassBackdrop.WindowBorderThickness(hc, scale);
        shellBorder.BorderBrush = GlassBackdrop.WindowBorderBrush(dark, hc);

        var div = GlassBackdrop.SubtleDividerBrush(dark);
        sectionDivider.Background = div;
        footerDivider.Background = div;
        oobeStatusCard.Background = new SolidColorBrush(dark ? Color.FromArgb(18, 255, 255, 255) : Color.FromArgb(12, 0, 0, 0));
        oobeStatusCard.BorderBrush = div;
        oobeUsbIcon.Foreground = new SolidColorBrush(dark ? ProtocolTheme.Direct : ProtocolTheme.DirectDarkText);
        oobeBtIcon.Foreground = new SolidColorBrush(dark ? ProtocolTheme.DS5 : ProtocolTheme.DS5DarkText);

        lastVisualKey = default;
        lastTelemetryKey = default;
        ApplyBtEnvironment();
        ApplyAudioHealth();
        ApplyMicButtons();
    }

    static string FormatVirtualVolumeText(int v, bool btComposite) =>
        v < 0 ? L.T("跟随", "Auto")
        : (v == 0 && btComposite) ? L.T("仅触觉", "Haptics")
        : v + "%";

    void SyncBtAudioMenu()
    {
        btRouteSpeakerItem.IsChecked = Edited.BtAudio == BtAudioRoute.Speaker;
        btRouteHeadphoneItem.IsChecked = Edited.BtAudio == BtAudioRoute.Headphone;
        btAllowMicItem.IsChecked = Edited.AllowBtMic;
    }

    internal void Sync()
    {
        syncing = true;
        var p = Edited;
        var mode = CommittedMode;
        if (mode != OutputMode.Direct) lastVirtualMode = mode;

        profileNameText.Text = p.Title;
        profileAutoTag.Text = app.Config.Auto ? L.T("自动", "Auto") : L.T("手动", "Manual");

        RumbleSlider.Value = p.Rumble;
        rumbleVal.Text = p.Rumble + "%";

        virtualSpeakerSlider.Value = p.Speaker;
        virtualSpeakerVal.Text = FormatVirtualVolumeText(p.Speaker, lastBtCompositeUi);
        SyncBtAudioMenu();

        if (p.Speaker >= 0)
        {
            directSpeakerSlider.Value = p.Speaker;
            directSpeakerVal.Text = p.Speaker + "%";
        }
        else if (lastAudio.RenderState == EndpointState.Unique && lastAudio.VolumeValid)
        {
            directSpeakerSlider.Value = lastAudio.VolumePercent;
            directSpeakerVal.Text = lastAudio.VolumePercent + "%";
        }
        else
        {
            directSpeakerVal.Text = L.T("跟随", "Auto");
        }
        UpdateDirectFollowStyle();
        directAutoMuteToggle.IsOn = p.MuteMic;

        string dialTag = p.TouchDial switch
        {
            TouchDialMode.Full => L.T(" · 整块转盘", " · Full Dial"),
            TouchDialMode.Left => L.T(" · 左转盘", " · L-Dial"),
            TouchDialMode.Right => L.T(" · 右转盘", " · R-Dial"),
            _ => ""
        };
        string touchLabelText = p.TouchMouse
            ? L.F("触控板鼠标 · {0}%{1}", "Touchpad Mouse · {0}%{1}", p.TouchSensitivity, dialTag)
            : L.T("触控板鼠标", "Touchpad Mouse");
        touchStatusText.Text = touchLabelText;
        TouchMouseToggle.IsOn = p.TouchMouse;
        kbdTouchLabel.Text = touchLabelText;
        kbdTouchToggle.IsOn = p.TouchMouse;

        int modKeys = CountVirtualModifiedKeys(p);
        string mapBtnLabel = modKeys > 0 ? L.F("按键与摇杆 · {0} 改", "Mappings · {0}", modKeys) : L.T("按键与摇杆配置", "Buttons & Sticks");
        mappingBtnText.Text = mapBtnLabel;
        directMapBtnText.Text = mapBtnLabel;
        directBtMapBtnText.Text = mapBtnLabel;

        static string StickShort(StickKeyboardMode m) => m switch
        {
            StickKeyboardMode.Wasd => "WASD",
            StickKeyboardMode.Arrows => L.T("方向", "Arrows"),
            StickKeyboardMode.MouseMove => L.T("鼠标", "Mouse"),
            StickKeyboardMode.MouseScroll => L.T("滚轮", "Scroll"),
            StickKeyboardMode.WheelDial => L.T("转盘滚轮", "Rotary Dial"),
            _ => L.T("关", "Off")
        };
        int boundKeys = CountKeyboardBoundKeys(p);
        if (p.KeyboardLeftStick != StickKeyboardMode.Off || p.KeyboardRightStick != StickKeyboardMode.Off)
            kbdStatusText.Text = L.F("左 {0} · 右 {1}", "L {0} · R {1}", StickShort(p.KeyboardLeftStick), StickShort(p.KeyboardRightStick));
        else if (boundKeys > 0)
            kbdStatusText.Text = L.F("已绑定 {0} 个按键", "{0} key(s) bound", boundKeys);
        else
            kbdStatusText.Text = L.T("尚未配置键鼠", "No bindings yet");
        int spd = Math.Clamp(p.KeyboardMouseSpeed, 20, 250);
        kbdSpeedSlider.Value = spd;
        kbdSpeedVal.Text = spd + "%";
        kbdSpeedResetBtn.IsEnabled = spd != 100;
        kbdMapBtnText.Text = boundKeys > 0 ? L.F("键鼠映射 · {0} 键", "Bindings · {0}", boundKeys) : L.T("键鼠映射配置", "Key & Mouse Map");
        kbdPresetBtn.Style = (Style)Application.Current.Resources[!p.HasAnyKeyboardControl ? "AccentButtonStyle" : "DefaultButtonStyle"];

        pauseIcon.Glyph = app.Paused ? "\uE768" : "\uE769";
        ToolTipService.SetToolTip(pauseButton, app.Paused ? L.T("继续", "Resume") : L.T("暂停", "Pause"));

        bool showOobe = OobePolicy.ShouldShow(app.General.OobeCompleted, app.CurrentStatusSnapshot.Connected, app.Paused);
        UpdateModeSlotVisibility(showOobe);

        ApplyMicButtons();
        lastTelemetryKey = default;
        lastStatusKey = default;
        syncing = false;
        UpdateWindowTargetSize();
    }

    (string Model, bool Bt, OutputMode OrbMode, OutputMode Committed, bool Paused, bool Waiting, bool Direct, bool Dark, GlassLevel Glass, Color Accent)? lastVisualKey;
    (string Rate, bool CanOc, bool OcOn, bool OcBusy, bool Paused, bool Connected, bool ShowHid, bool Managed, bool ManageOn, string Model, OutputMode OrbMode, bool Dark, int Bat, bool Chg, Color Accent)? lastTelemetryKey;
    (bool Previewing, bool EditingOther, string ActiveTitle, string EditedTitle, string Message, bool Problem, bool BtNoUsb, bool CanRumble, bool ShowOobe, bool BtComposite)? lastStatusKey;

    internal void Render(Status s, string warning)
    {
        var committed = CommittedMode;
        bool candidatePending = app.ModeCandidate.Active && !app.ModeCandidate.FromTray && !app.Paused;
        var orbMode = candidatePending ? app.ModeCandidate.TargetMode : committed;
        bool paused = app.Paused;
        bool connected = s.Connected;
        bool waiting = !paused && !connected;
        bool isDirectOrb = !paused && connected && orbMode == OutputMode.Direct;
        string model = string.IsNullOrEmpty(s.Model) ? (connected ? "DualSense" : "") : s.Model;

        OutputReady = !paused && connected && !s.Released && s.Raw != null && s.Mode != OutputMode.Direct && !s.WaitingForeground;

        int bat = !paused && connected ? s.EffectiveBattery : -1;
        bool chg = !paused && connected && s.EffectiveCharging;
        Orb.Update(model, orbMode, paused, waiting, isDirectOrb, bat, chg, !paused && committed is not (OutputMode.Direct or OutputMode.Keyboard) && s.Managed, dark);

        bool isBtEarly = connected && (s.Raw is Frame rf0 ? rf0.BT : s.ProbedBluetooth);
        var modes = ProtocolTheme.ModesFor(model, orbMode, isBtEarly);
        if (!ReferenceEquals(modes, activeModes)) RebuildProtocolRail(modes);

        var visualKey = (model, isBtEarly, orbMode, committed, paused, waiting, isDirectOrb, dark, glassLevel, accentColor);
        if (lastVisualKey != visualKey)
        {
            lastVisualKey = visualKey;
            bloomLayer.Background = GlassBackdrop.ThemeAmbientBloom(accentColor, dark, paused || waiting);
            profileSwatch.Update(committed, model, dark);
            directBtBlueDot.Fill = new SolidColorBrush(ProtocolTheme.OutputColor(OutputMode.DS5, model, false, false, dark));

            for (int i = 0; i < activeModes.Length; i++)
            {
                var m = activeModes[i];
                bool selected = !paused && orbMode == m;
                var c = ProtocolTheme.OutputColor(m, model, false, false, dark);
                railSwatches[i].Update(m, model, dark);
                railRings[i].BorderBrush = selected
                    ? new SolidColorBrush(ProtocolTheme.WithAlpha(c, 228))
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                if (selected)
                {
                    railButtons[i].Background = new SolidColorBrush(ProtocolTheme.WithAlpha(c, dark ? (byte)42 : (byte)28));
                    railLabels[i].Foreground = new SolidColorBrush(ProtocolTheme.OutputTextColor(m, model, false, false, dark));
                }
                else
                {
                    railButtons[i].ClearValue(Button.BackgroundProperty);
                    railLabels[i].ClearValue(TextBlock.ForegroundProperty);
                }
                railLabels[i].FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                railButtons[i].Opacity = selected ? 1.0 : 0.74;
            }
        }

        // ---- Unified Frameless USB Hz + 1000Hz Overclock Telemetry (dirty-gated to avoid 40ms UI churn) ----
        bool isBt = s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth;
        bool isEdge = ProtocolTheme.IsEdge(model);
        string linkLabel = isBt ? L.T("蓝牙", "BT") : "USB";
        string rateText;
        if (ocToggleBusy)
            rateText = L.T("USB · 切换中…", "USB · Switching…");
        else if (paused)
            rateText = L.T("已暂停", "Paused");
        else if (!connected)
            rateText = L.T("扫描 USB / 蓝牙…", "Scanning USB / Bluetooth…");
        else if (s.Raw != null)
            rateText = s.Rate > 0 ? $"{linkLabel} · {s.Rate} Hz" : L.F("{0} · 测量中", "{0} · Measuring", linkLabel);
        else if (s.Released)
        {
            if (s.PassiveFresh && s.Rate > 0) rateText = $"{linkLabel} · {s.Rate} Hz";
            else if (s.PassiveMeasuring) rateText = L.F("{0} · 测量中", "{0} · Measuring", linkLabel);
            else if (s.PassiveUnavailable) rateText = L.F("{0} · 速率不可用", "{0} · Rate N/A", linkLabel);
            else rateText = L.F("{0} · 等待输入", "{0} · Idle", linkLabel);
        }
        else
            rateText = L.F("{0} · 连接中", "{0} · Connecting", linkLabel);

        bool canInlineOc = !paused && connected && !isBt && !isEdge;
        bool ocOn = canInlineOc && (lastOc?.FilterEnabled == true || s.Rate >= 700);
        bool showHidHide = !paused && connected && committed is not (OutputMode.Direct or OutputMode.Keyboard);

        var teleKey = (rateText, canInlineOc, ocOn, ocToggleBusy, paused, connected, showHidHide, s.Managed, app.Manage, model, orbMode, dark, bat, chg, accentColor);
        if (lastTelemetryKey != teleKey)
        {
            lastTelemetryKey = teleKey;
            hwText.Text = rateText;

            if (canInlineOc)
            {
                hwRateBtn.IsHitTestVisible = true;
                hwRateBtn.IsEnabled = !ocToggleBusy;
                hwDot.Visibility = ocOn ? Visibility.Collapsed : Visibility.Visible;
                hwDot.Background = new SolidColorBrush(ProtocolTheme.InputColor(model, false, false, dark));
                hwOcActiveIcon.Visibility = ocOn ? Visibility.Visible : Visibility.Collapsed;
                hwOcHintIcon.Visibility = ocOn ? Visibility.Collapsed : Visibility.Visible;

                var ocBrush = new SolidColorBrush(ocOn
                    ? (dark ? ProtocolTheme.XInput : ProtocolTheme.XInputDarkText)
                    : accentColor);
                hwOcActiveIcon.Foreground = ocBrush;
                hwOcHintIcon.Foreground = ocBrush;
                if (ocOn)
                {
                    hwText.Foreground = ocBrush;
                    hwText.Opacity = 0.94;
                    hwText.FontWeight = FontWeights.SemiBold;
                }
                else
                {
                    hwText.ClearValue(TextBlock.ForegroundProperty);
                    hwText.Opacity = 0.84;
                    hwText.FontWeight = FontWeights.Normal;
                }

                ToolTipService.SetToolTip(hwRateBtn, ocOn ? L.T("恢复 250Hz", "Restore 250Hz") : L.T("开启 1000Hz", "Enable 1000Hz"));
                ToolTipService.SetToolTip(hwContainer, null);
            }
            else
            {
                hwRateBtn.IsHitTestVisible = false;
                hwRateBtn.IsEnabled = true;
                hwDot.Visibility = Visibility.Visible;
                hwDot.Background = new SolidColorBrush(paused || !connected
                    ? ProtocolTheme.MutedGray
                    : ProtocolTheme.InputColor(model, false, false, dark));
                hwOcActiveIcon.Visibility = Visibility.Collapsed;
                hwOcHintIcon.Visibility = Visibility.Collapsed;
                hwText.ClearValue(TextBlock.ForegroundProperty);
                hwText.Opacity = 0.78;
                hwText.FontWeight = FontWeights.Normal;
                ToolTipService.SetToolTip(hwRateBtn, null);
                ToolTipService.SetToolTip(hwContainer, null);
            }

            shieldPill.Visibility = showHidHide ? Visibility.Visible : Visibility.Collapsed;
            telemetryShieldCol.Width = showHidHide ? GridLength.Auto : new GridLength(0);
            telemetryRow.ColumnSpacing = showHidHide ? 8 : 0;
            hwContainer.HorizontalAlignment = showHidHide ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            hwRateBtn.HorizontalAlignment = showHidHide ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            if (showHidHide)
            {
                shieldText.Text = s.Managed ? L.T("已隐藏实体手柄", "Physical hidden") : app.Manage ? L.T("正在隐藏…", "Hiding…") : L.T("未隐藏", "Visible");
                shieldPill.Style = (Style)Application.Current.Resources[s.Managed ? "AccentButtonStyle" : "SubtleButtonStyle"];
            }

            readoutIn.Text = !connected ? L.T("等待手柄", "No controller") : model;
            readoutOut.Text = paused ? L.T("已暂停", "Paused") : ProtocolTheme.OutputFullName(orbMode);
            readoutOut.Foreground = new SolidColorBrush(ProtocolTheme.OutputTextColor(orbMode, model, paused, waiting, dark));
        }

        if (canInlineOc && !App.Testing && Environment.TickCount64 >= nextOcCheckTick)
        {
            nextOcCheckTick = Environment.TickCount64 + 12000;
            RefreshOverclockHealthAsync();
        }

        bool editingOther = app.active != null && Edited != app.active;
        bool btNoUsbAudio = connected && isBt && lastAudio.RenderState == EndpointState.Missing && lastAudio.CaptureState == EndpointState.Missing;
        bool canRumble = !paused && !s.Released && s.Virtual && s.Raw != null && Edited.Rumble > 0;
        // Actionable-only footer badge (Scheme A): ignores transient reconnect/auto-switch chatter & never shifts window height!
        bool needDs5Admin = committed is OutputMode.DS5 or OutputMode.DSE && !VirtualSense.Elevated;
        bool problem = warning != "" || needDs5Admin;
        string message = warning != "" ? warning
            : needDs5Admin ? L.F("{0} 需要管理员权限与 HIDMaestro 驱动。", "{0} requires Administrator privileges and the HIDMaestro driver.", ProtocolTheme.OutputFullName(committed))
            : "";

        bool showOobe = OobePolicy.ShouldShow(app.General.OobeCompleted, connected, paused);
        bool btCompositeUi = connected && isBt && committed is OutputMode.DS5 or OutputMode.DSE;
        if (btCompositeUi != lastBtCompositeUi)
        {
            lastBtCompositeUi = btCompositeUi;
            rumbleRowLabel.Text = btCompositeUi ? L.T("触觉", "Haptics") : L.T("震动", "Rumble");
            virtualVolLabel.Text = btCompositeUi ? L.T("音量 ▾", "Vol ▾") : L.T("音量", "Volume");
            ToolTipService.SetToolTip(virtualVolLabel, btCompositeUi ? L.T("点击切换扬声器 / 3.5mm 耳机 / 无线麦", "Click to switch speaker / 3.5mm headset / wireless mic") : null);
            virtualSpeakerVal.Text = FormatVirtualVolumeText(Edited.Speaker, btCompositeUi);
        }

        var statusKey = (app.PreviewingProfile, editingOther, app.active?.Title ?? "", Edited.Title, message, problem, btNoUsbAudio, canRumble, showOobe, btCompositeUi);
        if (lastStatusKey != statusKey)
        {
            lastStatusKey = statusKey;
            UpdateModeSlotVisibility(showOobe);
            if (app.PreviewingProfile)
            {
                previewStatusText.Text = L.F("正在试玩「{0}」", "Previewing “{0}”", Edited.Title);
                inlinePreviewBtn.Content = L.T("停止", "Stop");
                inlinePreviewBtn.Visibility = Visibility.Visible;
                previewStatusLine.Visibility = Visibility.Visible;
            }
            else if (editingOther)
            {
                previewStatusText.Text = L.F("编辑中 · 当前生效：{0}", "Editing · Active: {0}", app.active!.Title);
                inlinePreviewBtn.Content = L.T("试玩", "Preview");
                inlinePreviewBtn.Visibility = Visibility.Visible;
                previewStatusLine.Visibility = Visibility.Visible;
            }
            else
            {
                inlinePreviewBtn.Visibility = Visibility.Collapsed;
                previewStatusLine.Visibility = Visibility.Collapsed;
            }

            directUsbHost.Visibility = btNoUsbAudio ? Visibility.Collapsed : Visibility.Visible;
            directBtHost.Visibility = btNoUsbAudio ? Visibility.Visible : Visibility.Collapsed;
            rumbleTestBtn.IsEnabled = canRumble;

            if (message != "")
            {
                var warnBrush = new SolidColorBrush(dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
                noticeBadgeIcon.Foreground = warnBrush;
                noticeBadgeLabel.Foreground = warnBrush;
                bool isUsbipMsg = message.Contains("USB/IP", StringComparison.OrdinalIgnoreCase);
                bool isDriverMsg = isUsbipMsg
                    || message.Contains("HidHide", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("ViGEm", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("HIDMaestro", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("驱动")
                    || message.Contains("driver", StringComparison.OrdinalIgnoreCase);
                bool isSaveMsg = message.Contains("保存") || message.Contains("save", StringComparison.OrdinalIgnoreCase);
                noticeBadgeLabel.Text = needDs5Admin ? L.T("需管理员权限", "Admin required")
                    : isDriverMsg ? L.T("驱动提示", "Driver notice")
                    : isSaveMsg ? L.T("保存失败", "Save failed")
                    : L.T("状态提示", "Notice");
                noticeFlyoutBody.Text = message;
                if (btCompositeUi && !StoreEnv.IsStoreBuild && (needDs5Admin || isUsbipMsg))
                {
                    noticeActionBtn.Content = L.T("一键启用全功能", "Enable Full Mode");
                    noticeActionHandler = () => { _ = app.RunBtFullSetupAsync(XamlRoot, RequestedTheme); };
                    noticeActionBtn.Visibility = Visibility.Visible;
                }
                else if (needDs5Admin || isDriverMsg)
                {
                    noticeActionBtn.Content = L.T("打开驱动设置", "Open Drivers");
                    noticeActionHandler = () => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false); };
                    noticeActionBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    noticeActionHandler = null;
                    noticeActionBtn.Visibility = Visibility.Collapsed;
                }
                noticeBadgeBtn.Visibility = Visibility.Visible;
                savedBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                noticeFlyout.Hide();
                noticeBadgeBtn.Visibility = Visibility.Collapsed;
                savedBadge.Visibility = Visibility.Visible;
            }
            UpdateWindowTargetSize();
        }

        if (showOobe && !App.Testing && app.Coordinator?.IsPrimaryVisible == true && !checkingBtEnv && Environment.TickCount64 >= nextBtEnvCheckTick)
        {
            RefreshBtEnvironmentAsync();
        }

        // Invalidate cached audio health when controller device generation changes!
        if (lastAudioDeviceGen != s.DeviceGeneration)
        {
            lastAudioDeviceGen = s.DeviceGeneration;
            lastAudio = new(false, false, false, 0, 0, false, 0, false, false, false, false, "");
            audioPending = connected && !isBt;
            audioRetryStep = 0;
            nextAudioCheckTick = 0;
            nextOcCheckTick = 0;
            ApplyAudioHealth();
            ApplyMicButtons();
        }

        bool needAudioRefresh = app.Coordinator?.IsPrimaryVisible == true && connected && !isBt &&
            (audioPending || committed == OutputMode.Direct ||
             (lastAudio.RenderState == EndpointState.Missing && lastAudio.CaptureState == EndpointState.Missing));
        if (needAudioRefresh && !checkingAudio && Environment.TickCount64 >= nextAudioCheckTick)
        {
            RefreshAudioHealthAsync();
        }

        RefreshCandidateVisuals();
    }

    internal void Dispose()
    {
        railHideTimer.Stop();
        fillTimer.Stop();
        savedFadeTimer.Stop();
        backdrop.Dispose();
    }
}
