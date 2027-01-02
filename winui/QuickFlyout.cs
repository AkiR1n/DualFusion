using System;
using System.Collections.Generic;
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
internal sealed partial class QuickFlyout : UserControl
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
    readonly StackPanel noticeFlyoutStack;
    readonly StackPanel noticeBtnRow;
    readonly TextBlock noticeFlyoutBody;
    readonly Button noticeActionBtn;
    readonly Button noticeRecheckBtn;
    readonly Button noticeDismissBtn;
    readonly FooterNoticeDismissState noticeDismiss = new();
    FooterNoticeDismissKey? currentNoticeKey;
    Action? noticeActionHandler;

    // Frameless Mode-Adaptive Inline Settings: Virtual (Xbox / DS4 / DS5)
    readonly Grid virtualSection;
    readonly TextBlock rumbleRowLabel;
    internal readonly PageSlider RumbleSlider;
    readonly TextBlock rumbleVal;
    readonly Button rumbleTestBtn;
    readonly Button virtualVolBtn;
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
    readonly TextBlock directAutoMuteLabel;
    readonly ToggleSwitch directAutoMuteToggle;
    readonly Button directMapBtn;
    readonly TextBlock directMapBtnText;
    readonly Button directFullModeBtn;
    readonly TextBlock directFullModeBtnText;
    readonly Button directBtMapBtn;
    readonly TextBlock directBtMapBtnText;
    readonly Button directBtFullModeBtn;
    readonly TextBlock directBtFullModeBtnText;
    readonly MenuFlyout btAudioMenu;
    readonly ToggleMenuFlyoutItem btRouteSpeakerItem;
    readonly ToggleMenuFlyoutItem btRouteHeadphoneItem;
    readonly ToggleMenuFlyoutItem btMuteSpeakerItem;
    readonly ToggleMenuFlyoutItem btFollowSystemVolItem;
    readonly ToggleMenuFlyoutItem btAllowMicItem;
    readonly Dictionary<string, int> lastNonZeroVirtualSpeakerByProfile = new(StringComparer.OrdinalIgnoreCase);
    bool lastBtCompositeUi;
    readonly Border ch4Dot;
    readonly TextBlock ch4Text;
    readonly Button directPrimaryActionBtn;
    readonly Button directMicBtn;
    readonly FontIcon directMicIcon;
    readonly Button directMoreBtn;
    readonly MenuFlyout directMoreMenu;
    internal MenuFlyout BtAudioMenuForSmoke => btAudioMenu;
    internal Button VirtualVolButtonForSmoke => virtualVolBtn;
    internal PageSlider VirtualSpeakerSliderForSmoke => virtualSpeakerSlider;
    internal ToggleMenuFlyoutItem BtMuteSpeakerItemForSmoke => btMuteSpeakerItem;
    internal ToggleMenuFlyoutItem BtFollowSystemVolItemForSmoke => btFollowSystemVolItem;
    internal ToggleMenuFlyoutItem BtRouteHeadphoneItemForSmoke => btRouteHeadphoneItem;
    internal ToggleMenuFlyoutItem BtRouteSpeakerItemForSmoke => btRouteSpeakerItem;
    internal MenuFlyout DirectMoreMenuForSmoke => directMoreMenu;
    internal Button DirectMoreButtonForSmoke => directMoreBtn;
    internal Button HideButtonForSmoke => hideButton;
    internal FrameworkElement DirectBtHostForSmoke => directBtHost;
    internal TextBlock DirectBtOnlyTextForSmoke => directBtOnlyText;
    internal Button DirectBtFullModeBtnForSmoke => directBtFullModeBtn;
    internal TextBlock DirectBtFullModeBtnTextForSmoke => directBtFullModeBtnText;
    readonly MenuFlyoutItem directChimeMenuItem;
    readonly MenuFlyoutItem directRefreshMenuItem;
    readonly MenuFlyoutItem directSoundMenuItem;
    readonly ToggleMenuFlyoutItem directHeadphoneCapMenuItem;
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
    long lastAudioDeviceGen = -1;
    static readonly int[] AudioRetryBackoffMs = [400, 800, 1500, 3000, 6000];
    int audioCheckSeq;
    int audioRetryStep;
    bool checkingAudio;
    bool pendingAudioRefresh;
    bool audioPending = true;
    bool checkingOc;
    bool audioTestBusy;
    bool micToggleBusy;
    bool ocToggleBusy;
    bool windowDragging;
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
    internal bool IsHardwareOperationBusy => ocToggleBusy || audioTestBusy || micToggleBusy;
    internal Button NoticeBadgeBtnForSmoke => noticeBadgeBtn;
    internal Flyout NoticeFlyoutForSmoke => noticeFlyout;
    internal StackPanel NoticeFlyoutStackForSmoke => noticeFlyoutStack;
    internal StackPanel NoticeBtnRowForSmoke => noticeBtnRow;
    internal Button NoticeDismissBtnForSmoke => noticeDismissBtn;
    internal Button NoticeRecheckBtnForSmoke => noticeRecheckBtn;
    internal Button NoticeActionBtnForSmoke => noticeActionBtn;
    internal string NoticeBadgeTextForSmoke => noticeBadgeLabel.Text;
    internal bool IsSavedBadgeVisibleForSmoke => savedBadge.Visibility == Visibility.Visible;
    internal double GetLayoutOverflowDipForSmoke()
    {
        UpdateLayout();
        frameLayout.UpdateLayout();
        double maxScroll = 0.0;
        static void WalkScroll(DependencyObject root, ref double maxSv)
        {
            if (root is ScrollViewer sv)
            {
                if (sv.ScrollableHeight > maxSv) maxSv = sv.ScrollableHeight;
                if (sv.ScrollableWidth > maxSv) maxSv = sv.ScrollableWidth;
            }
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
                WalkScroll(VisualTreeHelper.GetChild(root, i), ref maxSv);
        }
        WalkScroll(this, ref maxScroll);
        double w = ActualWidth > 0 ? ActualWidth : TrayCoordinator.PrimaryWidthDip;
        double h = ActualHeight > 0 ? ActualHeight : TrayCoordinator.PrimaryBaseHeightDip;
        double desiredOverY = Math.Max(0.0, frameLayout.DesiredSize.Height - h);
        double desiredOverX = Math.Max(0.0, frameLayout.DesiredSize.Width - w);
        return Math.Max(maxScroll, Math.Max(desiredOverY, desiredOverX));
    }
    internal void ResetNoticeDismissal()
    {
        noticeDismiss.Reset();
        lastStatusKey = default;
    }

    internal QuickFlyout(App owner, Window host)
    {
        app = owner;
        window = host;

        backdrop = new GlassBackdrop(window, GlassRole.Flyout, dark, glassLevel);

        railHideTimer = window.DispatcherQueue.CreateTimer();
        railHideTimer.Interval = TimeSpan.FromMilliseconds(520);
        railHideTimer.IsRepeating = false;
        railHideTimer.Tick += (_, _) => app.SafeUi(UpdateRailVisibility, "QuickRailHideTimer");

        fillTimer = window.DispatcherQueue.CreateTimer();
        fillTimer.Interval = TimeSpan.FromMilliseconds(50);
        fillTimer.IsRepeating = true;
        fillTimer.Tick += (_, _) => app.SafeUi(OnFillTimerTick, "QuickFillTimer");

        savedFadeTimer = window.DispatcherQueue.CreateTimer();
        savedFadeTimer.Interval = TimeSpan.FromMilliseconds(1300);
        savedFadeTimer.IsRepeating = false;
        savedFadeTimer.Tick += (_, _) => app.SafeUi(() => { if (savedBadge != null) savedBadge.Opacity = 0.0; }, "QuickSavedFadeTimer");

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
        Orb = new DualCircleOrb(OrbSize.Hero) { ShowTooltips = false, ShowInputTooltip = true };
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
        AutomationProperties.SetName(hwRateBtn, L.T("回报率与超频或蓝牙排查（右键测控）", "Polling rate, 1000Hz toggle, or BT rate guide (right-click for telemetry)"));
        hwRateBtn.Click += async (_, _) =>
        {
            if (btLowPollingActive)
            {
                app.CancelModeCandidate();
                app.OpenTelemetryLinkTab();
                return;
            }
            await OnInlineOverclockClickedAsync();
        };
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
        shieldText = new TextBlock { Text = L.T("未隐藏", "Visible"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 1) };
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
            MaxWidth = 280,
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
        noticeRecheckBtn = new Button
        {
            Content = L.T("重新检测", "Re-check"),
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };
        noticeRecheckBtn.Click += (_, _) =>
        {
            noticeDismiss.Reset();
            noticeFlyout?.Hide();
            AudioGuard.InvalidateCache();
            app.engine?.RecheckCompositeAudio();
            nextAudioCheckTick = 0;
            RefreshAudioHealthAsync(force: true);
        };
        noticeDismissBtn = new Button
        {
            Content = L.T("隐藏提示", "Hide"),
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 12,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        AutomationProperties.SetName(noticeDismissBtn, L.T("隐藏此状态提示", "Hide this status notice"));
        noticeDismissBtn.Click += (_, _) =>
        {
            if (currentNoticeKey is { } key)
                noticeDismiss.Dismiss(key);
            noticeFlyout?.Hide();
            noticeBadgeBtn.Visibility = Visibility.Collapsed;
            savedBadge.Visibility = Visibility.Visible;
            lastStatusKey = default;
        };
        noticeBtnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { noticeDismissBtn, noticeRecheckBtn, noticeActionBtn }
        };
        noticeFlyoutStack = new StackPanel
        {
            Spacing = 10,
            Children = { noticeFlyoutBody, noticeBtnRow }
        };
        noticeFlyout = new Flyout
        {
            Placement = FlyoutPlacementMode.TopEdgeAlignedLeft,
            Content = noticeFlyoutStack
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
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 1)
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

        // Compact Bluetooth Composite Audio MenuFlyout (Speaker / 3.5mm Headphone / Mute Audio / Follow System / Wireless Mic)
        btAudioMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        btRouteSpeakerItem = new ToggleMenuFlyoutItem { Text = L.T("手柄扬声器", "Controller Speaker") };
        btRouteSpeakerItem.Click += (_, _) =>
        {
            Edited.BtAudio = BtAudioRoute.Speaker;
            SyncBtAudioMenu();
            app.ChangeLive();
            if (app.Coordinator.CurrentRoute == CompanionRoute.Feel) app.companion?.BuildEditor();
        };
        btRouteHeadphoneItem = new ToggleMenuFlyoutItem { Text = L.T("3.5mm 耳机", "3.5mm Headset") };
        btRouteHeadphoneItem.Click += (_, _) =>
        {
            Edited.BtAudio = BtAudioRoute.Headphone;
            SyncBtAudioMenu();
            app.ChangeLive();
            if (app.Coordinator.CurrentRoute == CompanionRoute.Feel) app.companion?.BuildEditor();
        };
        btMuteSpeakerItem = new ToggleMenuFlyoutItem { Text = FormatBtMuteMenuText(BtAudioRoute.Speaker) };
        btMuteSpeakerItem.Click += (_, _) =>
        {
            if (Edited.Speaker == 0)
            {
                int restore = GetLastNonZeroVirtualSpeaker(Edited);
                Edited.Speaker = restore > 0 ? restore : -1;
            }
            else
            {
                SetLastNonZeroVirtualSpeaker(Edited, Edited.Speaker);
                Edited.Speaker = 0;
            }
            SyncBtAudioMenu();
            app.ChangeLive();
        };
        btFollowSystemVolItem = new ToggleMenuFlyoutItem { Text = L.T("跟随系统音量", "Follow System Volume") };
        btFollowSystemVolItem.Click += (_, _) =>
        {
            if (Edited.Speaker < 0)
            {
                int restore = GetLastNonZeroVirtualSpeaker(Edited);
                Edited.Speaker = restore > 0 ? restore : Math.Clamp((int)Math.Round(virtualSpeakerSlider.Value), 0, 100);
            }
            else
            {
                if (Edited.Speaker > 0) SetLastNonZeroVirtualSpeaker(Edited, Edited.Speaker);
                Edited.Speaker = -1;
            }
            SyncBtAudioMenu();
            app.ChangeLive();
        };
        btAllowMicItem = new ToggleMenuFlyoutItem { Text = L.T("允许无线麦克风（需 HidHide）", "Allow Wireless Mic (HidHide)") };
        btAllowMicItem.Click += (_, _) =>
        {
            Edited.AllowBtMic = btAllowMicItem.IsChecked;
            SyncBtAudioMenu();
            app.ChangeLive();
            if (app.Coordinator.CurrentRoute == CompanionRoute.Feel) app.companion?.BuildEditor();
        };
        btAudioMenu.Items.Add(btRouteSpeakerItem);
        btAudioMenu.Items.Add(btRouteHeadphoneItem);
        btAudioMenu.Items.Add(new MenuFlyoutSeparator());
        btAudioMenu.Items.Add(btMuteSpeakerItem);
        btAudioMenu.Items.Add(btFollowSystemVolItem);
        btAudioMenu.Items.Add(new MenuFlyoutSeparator());
        btAudioMenu.Items.Add(btAllowMicItem);

        virtualSpeakerSlider.ValueChanged += (_, e) =>
        {
            int min = lastBtCompositeUi ? 0 : -1;
            int v = Math.Clamp((int)Math.Round(e.NewValue), min, 100);
            if (syncing) return;
            virtualSpeakerVal.Text = FormatVirtualVolumeText(v, lastBtCompositeUi);
            if (v > 0) SetLastNonZeroVirtualSpeaker(Edited, v);
            if (Edited.Speaker != v)
            {
                Edited.Speaker = v;
                SyncBtAudioMenu();
                app.ChangeLive();
            }
        };
        virtualVolLabel = new TextBlock { Text = L.T("音量", "Volume"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center };
        virtualVolBtn = new Button
        {
            Content = virtualVolLabel,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            BorderThickness = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            IsHitTestVisible = false
        };
        virtualVolBtn.Click += (_, _) =>
        {
            if (lastBtCompositeUi) { SyncBtAudioMenu(); btAudioMenu.ShowAt(virtualVolBtn); }
        };
        virtualMicBtn.RightTapped += (_, e) =>
        {
            if (lastBtCompositeUi) { e.Handled = true; SyncBtAudioMenu(); btAudioMenu.ShowAt(virtualMicBtn); }
        };
        var vRow2 = MakeSliderActionRow(virtualVolBtn, virtualSpeakerSlider, virtualSpeakerVal, virtualMicBtn);

        touchStatusText = new TextBlock { Text = L.T("触控板鼠标", "Touchpad Mouse"), FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        touchStatusText.Tapped += (_, _) =>
        {
            app.CancelModeCandidate();
            bool openSwipes = (!Edited.TouchMouse && Edited.TouchSwipe) || (!Edited.TouchMouse && !Edited.TouchSwipe && GetPreferTouchSwipe(Edited));
            if (openSwipes)
            {
                app.OpenCompanion(CompanionRoute.Mapping, toggleIfSame: false);
                app.companion?.SelectMappingLayer(0);
            }
            else
            {
                app.OpenCompanion(CompanionRoute.Feel);
            }
        };
        TouchMouseToggle = new ToggleSwitch
        {
            OffContent = "",
            OnContent = "",
            MinWidth = 0,
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(TouchMouseToggle, L.T("启用触控板功能", "Enable touchpad feature"));
        TouchMouseToggle.Toggled += (_, _) =>
        {
            if (syncing) return;
            bool wasActive = Edited.TouchMouse || Edited.TouchSwipe;
            if (TouchMouseToggle.IsOn == wasActive) return;
            if (TouchMouseToggle.IsOn)
            {
                if (GetPreferTouchSwipe(Edited))
                {
                    Edited.TouchSwipe = true;
                    Edited.TouchMouse = false;
                }
                else
                {
                    Edited.TouchMouse = true;
                    Edited.TouchSwipe = false;
                }
            }
            else
            {
                SetPreferTouchSwipe(Edited, Edited.TouchSwipe && !Edited.TouchMouse);
                Edited.TouchMouse = false;
                Edited.TouchSwipe = false;
            }
            app.Draft.SyncTouchToggleFrom(Edited);
            app.ChangeLive();
            if (app.Coordinator.CurrentRoute is CompanionRoute.Feel or CompanionRoute.Mapping) app.companion?.BuildEditor();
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
        ch4Text = new TextBlock { Text = L.T("正在检查声音…", "Checking audio…"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 1) };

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
        directHeadphoneCapMenuItem = new ToggleMenuFlyoutItem { Text = L.T("3.5mm 插入自动限幅 (35%)", "3.5mm Plug-in Auto Cap (35%)"), IsChecked = app.General.EffectiveHeadphoneSafeCap };
        directHeadphoneCapMenuItem.Click += (_, _) =>
        {
            app.SaveGeneral(app.General with { HeadphoneSafeCap = directHeadphoneCapMenuItem.IsChecked });
            Sync();
        };
        directMoreMenu.Items.Add(directChimeMenuItem);
        directMoreMenu.Items.Add(directRefreshMenuItem);
        directMoreMenu.Items.Add(directSoundMenuItem);
        directMoreMenu.Items.Add(new MenuFlyoutSeparator());
        directMoreMenu.Items.Add(directHeadphoneCapMenuItem);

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
            Text = L.T("蓝牙直连 · 无高清触觉（切 DS5 / Xbox）", "BT Direct · No HD haptics (DS5 / Xbox)"),
            FontSize = 12.5,
            Opacity = 0.86,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 1),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        directBtRow = new Grid { ColumnSpacing = 8, MinHeight = 30 };
        directBtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        directBtRow.ColumnDefinitions.Add(new ColumnDefinition());
        directBtRow.Children.Add(directBtStatusDot);
        Grid.SetColumn(directBtOnlyText, 1);
        directBtRow.Children.Add(directBtOnlyText);

        (Button mapBtn, TextBlock mapText, Button fullBtn, TextBlock fullText, Grid row) MakeDirectActionBar(bool isBtBar)
        {
            var mt = new TextBlock { Text = L.T("快捷键与映射", "Shortcuts & Map"), FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var mb = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 6, 8, 6),
                MinHeight = 32,
                CornerRadius = new CornerRadius(4),
                Content = MakePopoutBtnContent("\uE765", mt)
            };
            AutomationProperties.SetName(mb, L.T("打开按键与快捷键配置弹出菜单", "Open shortcuts and button mappings"));
            mb.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Mapping); };

            var ft = new TextBlock
            {
                Text = isBtBar
                    ? L.T("切至全功能 DS5", "DS5 Full Mode")
                    : (StoreEnv.IsStoreBuild ? L.T("设四声道 ↗", "Set 4ch ↗") : L.T("一键四声道", "Auto 4ch")),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var fb = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(9, 6, 9, 6),
                MinHeight = 32,
                CornerRadius = new CornerRadius(4),
                Style = (Style)Application.Current.Resources[isBtBar ? "AccentButtonStyle" : "DefaultButtonStyle"],
                Content = ft
            };
            AutomationProperties.SetName(fb, isBtBar
                ? L.T("切换至无线全功能模式（DS5）", "Switch to Wireless Full Mode (DS5)")
                : L.T("一键配置有线直连 Windows 四声道与安全音量", "Configure Windows Quadraphonic (4ch) and safe volume for wired Direct mode"));
            ToolTipService.SetToolTip(fb, isBtBar
                ? L.T("切至蓝牙复合 DS5：启用高清触觉、自适应扳机、扬声器/3.5mm 耳机与无线麦", "Switch to Composite DS5 for wireless HD haptics, adaptive triggers, audio & mic")
                : L.T("自动配置 Windows 四声道并设置合适音量（扬声器 80% / 3.5mm 耳机 ≤35%）", "Configure Windows Quadraphonic (4ch) and safe volume (80% speaker / ≤35% headset)"));
            fb.Click += async (_, _) =>
            {
                if (isBtBar)
                {
                    await app.EnableBluetoothFullModeAsync(XamlRoot, RequestedTheme);
                    Sync();
                }
                else
                {
                    await OnDirectQuadSetupClickedAsync();
                }
            };

            var bar = new Grid { ColumnSpacing = 8 };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
            bar.Children.Add(mb);
            Grid.SetColumn(fb, 1);
            bar.Children.Add(fb);
            return (mb, mt, fb, ft, bar);
        }

        Grid dRow4, dBtRow4;
        (directMapBtn, directMapBtnText, directFullModeBtn, directFullModeBtnText, dRow4) = MakeDirectActionBar(isBtBar: false);
        (directBtMapBtn, directBtMapBtnText, directBtFullModeBtn, directBtFullModeBtnText, dBtRow4) = MakeDirectActionBar(isBtBar: true);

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
            if (Edited.TouchMouse)
            {
                Edited.TouchSwipe = false;
                SetPreferTouchSwipe(Edited, false);
            }
            app.Draft.SyncTouchToggleFrom(Edited);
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
            noticeDismiss.Reset();
            lastStatusKey = default;
            app.RequestStartupTakeoverRecovery();
            if (app.engine != null)
            {
                app.engine.Restart = true;
                app.engine.Wake();
            }
            nextOcCheckTick = 0;
            nextAudioCheckTick = 0;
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
        // pinned to the exact same bottom Y-coordinate across Virtual, Direct (USB/BT), and Keyboard modes.
        var modeSlotHost = new Grid
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            Children =
            {
                virtualSection,
                directSection,
                keyboardSection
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
        AutomationProperties.SetName(hwRateBtn, L.T("回报率与超频或蓝牙排查（右键测控）", "Polling rate, 1000Hz toggle, or BT rate guide (right-click for telemetry)"));
        AutomationProperties.SetName(shieldPill, L.T("切换实体手柄隐藏（HidHide）", "Toggle HidHide cloaking"));
        ToolTipService.SetToolTip(shieldPill, L.T("隐藏实体手柄", "Hide physical controller"));
        AutomationProperties.SetName(noticeBadgeBtn, L.T("查看状态提示", "View status notice"));
        ToolTipService.SetToolTip(noticeBadgeBtn, L.T("查看详情", "View details"));
        noticeRecheckBtn.Content = L.T("重新检测", "Re-check");
        noticeDismissBtn.Content = L.T("隐藏提示", "Hide");
        AutomationProperties.SetName(noticeDismissBtn, L.T("隐藏此状态提示", "Hide this status notice"));
        AutomationProperties.SetName(RumbleSlider, L.T("震动强度", "Rumble intensity"));
        AutomationProperties.SetName(rumbleTestBtn, L.T("振动测试", "Rumble test"));
        ToolTipService.SetToolTip(rumbleTestBtn, L.T("振动测试", "Rumble test"));
        rumbleRowLabel.Text = lastBtCompositeUi ? L.T("触觉", "Haptics") : L.T("震动", "Rumble");
        virtualVolLabel.Text = lastBtCompositeUi ? L.T("音量 ▾", "Vol ▾") : L.T("音量", "Volume");
        ToolTipService.SetToolTip(virtualVolBtn, lastBtCompositeUi ? L.T("点击静音扬声器或切换耳机 / 无线麦", "Click to mute speaker or switch headset / wireless mic") : null);
        AutomationProperties.SetName(virtualSpeakerSlider, L.T("手柄音量", "Controller volume"));
        AutomationProperties.SetName(TouchMouseToggle, L.T("启用触控板功能", "Enable touchpad feature"));
        AutomationProperties.SetName(MappingPopoutBtn, L.T("打开按键与摇杆配置弹出菜单", "Open button and stick mappings"));
        feelBtnText.Text = L.T("高级手感", "Feel & Gyro");
        AutomationProperties.SetName(FeelPopoutBtn, L.T("打开高级手感弹出菜单", "Open feel, touchpad, and gyro settings"));
        directChimeMenuItem.Text = L.T("试听扬声器", "Test Speaker Chime");
        directRefreshMenuItem.Text = L.T("重新检测", "Re-check Audio");
        directSoundMenuItem.Text = L.T("Windows 声音设置", "Windows Sound Settings");
        directHeadphoneCapMenuItem.Text = L.T("3.5mm 插入自动限幅 (35%)", "3.5mm Plug-in Auto Cap (35%)");
        directHeadphoneCapMenuItem.IsChecked = app.General.EffectiveHeadphoneSafeCap;
        AutomationProperties.SetName(directMoreBtn, L.T("更多声音选项", "More audio options"));
        ToolTipService.SetToolTip(directMoreBtn, L.T("声音选项", "Audio options"));
        AutomationProperties.SetName(directSpeakerSlider, L.T("手柄音量（同时影响扬声器和原生振动）", "Controller volume (speaker & native haptics)"));
        directFollowToggle.Content = L.T("跟随系统", "Sync Sys");
        AutomationProperties.SetName(directFollowToggle, L.T("切换音量跟随系统", "Toggle follow system volume"));
        ToolTipService.SetToolTip(directFollowToggle, L.T("跟随系统音量", "Follow system volume"));
        directVolLabel.Text = L.T("音量", "Volume");
        directAutoMuteLabel.Text = L.T("直连自动静音麦", "Auto-mute Mic");
        AutomationProperties.SetName(directAutoMuteToggle, L.T("直连时自动静音麦克风", "Auto-mute mic in Direct mode"));
        directBtOnlyText.Text = L.T("蓝牙直连 · 无高清触觉（切 DS5 / Xbox）", "BT Direct · No HD haptics (DS5 / Xbox)");
        directBtFullModeBtnText.Text = L.T("切至全功能 DS5", "DS5 Full Mode");
        AutomationProperties.SetName(directBtFullModeBtn, L.T("切换至无线全功能模式（DS5）", "Switch to Wireless Full Mode (DS5)"));
        ToolTipService.SetToolTip(directBtFullModeBtn, L.T("切至蓝牙复合 DS5：启用高清触觉、自适应扳机、扬声器/3.5mm 耳机与无线麦", "Switch to Composite DS5 for wireless HD haptics, adaptive triggers, audio & mic"));
        UpdateDirectUsbSetupButton();
        btRouteSpeakerItem.Text = L.T("手柄扬声器", "Controller Speaker");
        btRouteHeadphoneItem.Text = L.T("3.5mm 耳机", "3.5mm Headset");
        btMuteSpeakerItem.Text = FormatBtMuteMenuText(Edited.BtAudio);
        btFollowSystemVolItem.Text = L.T("跟随系统音量", "Follow System Volume");
        btAllowMicItem.Text = L.T("无线麦克风（需 HidHide）", "Wireless Mic (HidHide)");
        directMapBtnText.Text = directBtMapBtnText.Text = L.T("快捷键与映射", "Shortcuts & Map");
        string directMapA11y = L.T("打开按键与快捷键配置弹出菜单", "Open shortcuts and button mappings");
        AutomationProperties.SetName(directMapBtn, directMapA11y);
        AutomationProperties.SetName(directBtMapBtn, directMapA11y);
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

        bool tipBt = app.CurrentTransportIsBt;
        for (int i = 0; i < activeModes.Length && i < railLabels.Length; i++)
        {
            railLabels[i].Text = ProtocolTheme.OutputShortName(activeModes[i]);
            AutomationProperties.SetName(railButtons[i], $"{ProtocolTheme.OutputFullName(activeModes[i])} ({i + 1}/{activeModes.Length})");
            ToolTipService.SetToolTip(railButtons[i], ModePlainTooltip(activeModes[i], tipBt));
        }
        lastVisualKey = default;
        lastTelemetryKey = default;
        lastStatusKey = default;
        ApplyAudioHealth();
        ApplyMicButtons();
        Sync();
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
    }

    internal void ShowSaveFeedback(bool saving, bool error = false, string? customText = null)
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
        if (!App.Testing) savedFadeTimer.Start();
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
            PointInt32 startPos;
            try { startPos = window.AppWindow.Position; }
            catch { return; }
            windowDragging = true;
            dragPointerId = e.Pointer.PointerId;
            dragElement = el;
            dragStartCursor = cursor;
            dragStartWinPos = startPos;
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
            try { window.AppWindow.Move(new PointInt32(nx, ny)); }
            catch
            {
                EndWindowDrag(e.Pointer);
                return;
            }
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

    static Grid MakeSliderActionRow(FrameworkElement label, PageSlider slider, TextBlock valueText, FrameworkElement trailing)
    {
        var row = new Grid { ColumnSpacing = 7, MinHeight = 32 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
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
        g.Children.Add(new FontIcon { Glyph = glyph, FontFamily = IconFont, FontSize = 13.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 });
        label.Margin = new Thickness(0, -1, 0, 1);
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
            ToolTipService.SetToolTip(btn, ModePlainTooltip(mode, app.CurrentTransportIsBt));
            btn.Click += (_, _) => SelectFromRail(idx, immediate: true);
            btn.KeyDown += (_, e) => OnRailKeyDown(idx, e);
            railPanel.Children.Add(btn);
        }
        lastVisualKey = default;
    }

    static string ModePlainTooltip(OutputMode mode, bool isBt) => mode switch
    {
        OutputMode.XInput => L.T("Xbox 360 · 老游戏与绝大多数 PC 游戏通用", "Xbox 360 · Best compatibility for PC & older games"),
        OutputMode.Direct => L.T("原生直连 · 原生支持 PS5 手柄的新游戏", "Native Direct · Games with built-in DualSense support"),
        OutputMode.DS5 or OutputMode.DSE => isBt
            ? L.T("蓝牙全功能 · 无线高清触觉、扳机与音频", "Wireless Full Mode · HD haptics, adaptive triggers & audio")
            : L.T("虚拟 DualSense · 支持改键映射与自适应扳机透传", "Virtual DualSense · Custom remapping with adaptive trigger passthrough"),
        OutputMode.Keyboard => L.T("键鼠映射 · 桌面操控与无手柄支持游戏", "Keyboard & Mouse · Desktop & non-controller games"),
        OutputMode.DS4 => L.T("DualShock 4 · 仅支持 PS4 手柄的老游戏", "DualShock 4 · Older games supporting PS4 controllers only"),
        _ => ProtocolTheme.OutputFullName(mode)
    };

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
        if (immediate && !App.Testing && chosen is OutputMode.DS5 or OutputMode.DSE && app.CurrentTransportIsBt)
        {
            _ = app.EnableBluetoothFullModeAsync(XamlRoot, RequestedTheme);
            return;
        }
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

    internal void AnimateExternalModeChange(OutputMode prevMode, OutputMode nextMode, int dir)
    {
        lastPreviewedMode = nextMode;
        lastVisualKey = default;
        lastTelemetryKey = default;
        if (prevMode != nextMode)
            Orb.TriggerModeSweep(prevMode, nextMode, dir);
        Sync();
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
    }

    void OnFillTimerTick()
    {
        if (!app.ModeCandidate.Active || app.ModeCandidate.FromTray || app.Paused)
        {
            fillTimer.Stop();
            return;
        }
        if (app.TryCommitDueModeCandidateFromUi() || !app.ModeCandidate.Active)
            fillTimer.Stop();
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
            if (StoreEnv.IsStoreBuild) OpenWindowsSound();
            else await ConfigureDirectQuadAudioAsync(playTestPulse: false);
            return;
        }
        await RunQuadHapticTestAsync();
    }

    async Task OnDirectQuadSetupClickedAsync()
    {
        if (App.Testing || IsClosed) return;
        if (audioPending)
        {
            RefreshAudioHealthAsync(force: true);
            return;
        }
        if (lastAudio.RenderState == EndpointState.Disabled || lastAudio.RenderState == EndpointState.Missing || !lastAudio.Found)
        {
            OpenWindowsSound();
            return;
        }
        if (lastAudio.RenderState == EndpointState.Ambiguous)
        {
            SetDirectTempStatus(L.T("请只连接一只 DualSense 手柄后再配置", "Connect only one DualSense controller first"), 4000);
            return;
        }
        if (lastAudio.InspectFailed)
        {
            nextAudioCheckTick = 0;
            RefreshAudioHealthAsync(force: true);
            return;
        }
        await ConfigureDirectQuadAudioAsync(playTestPulse: lastAudio.Quadraphonic);
    }

    async Task ConfigureDirectQuadAudioAsync(bool playTestPulse)
    {
        if (App.Testing || audioTestBusy || IsClosed) return;
        audioTestBusy = true;
        directPrimaryActionBtn.IsEnabled = false;
        directFullModeBtn.IsEnabled = false;
        var targetProfile = Edited;
        long startGen = app.CurrentStatusSnapshot.DeviceGeneration;
        var savedDefaults = app.engine?.LastNonDualSenseAudioDefaults ?? default;
        try
        {
            var res = await Task.Run(() => AudioGuard.ConfigurePhysicalDirectAudio(
                () => app.CurrentStatusSnapshot.EffectiveHeadphoneState,
                savedDefaults,
                expectedDeviceGen: startGen,
                getDeviceGen: () => app.CurrentStatusSnapshot.DeviceGeneration,
                restoreUsbAudioHaptics: () => app.engine?.TryWriteDirectUsbRestoreAudioHaptics(startGen) == true));
            if (IsClosed) return;
            if (!res.Ok)
            {
                SetDirectTempStatus(res.Message, 4200);
                return;
            }
            bool stillSameDevice = startGen == 0 || app.CurrentStatusSnapshot.DeviceGeneration == startGen;
            bool sameEndpoint = string.IsNullOrEmpty(lastAudio.RenderId) || string.Equals(lastAudio.RenderId, res.RenderId, StringComparison.OrdinalIgnoreCase);
            bool confirmedSpeakerOnly = app.CurrentStatusSnapshot.EffectiveHeadphoneState == false && AudioGuard.PhysicalHeadphoneSafetyState == 0;
            bool safeToRaise = res.FinalVolume <= AudioGuard.SafeHeadphoneMaxPercent || confirmedSpeakerOnly;
            if (stillSameDevice && sameEndpoint)
            {
                app.engine?.NotifyPersistentRenderBaseline(res.FinalVolume, clampOnly: !safeToRaise);
                if (Edited == targetProfile && targetProfile.Speaker >= 0 && targetProfile.Speaker != res.FinalVolume && safeToRaise)
                {
                    targetProfile.Speaker = res.FinalVolume;
                    app.ChangeLive();
                }
            }
            nextAudioCheckTick = 0;
            RefreshAudioHealthAsync(force: true);

            if (!res.IsQuad)
            {
                OpenWindowsSound();
                SetDirectTempStatus(res.Message, 6500);
                return;
            }

            SetDirectTempStatus(res.Message, 3200);
            app.NotifyHud(L.T("四声道配置完成", "Quad 4ch Configured"), res.Message, 2200, OutputMode.Direct);
            if (playTestPulse)
            {
                Orb.TriggerRumbleShake(240);
                string testMsg = await Task.Run(() => AudioGuard.PlayQuadHapticsTest());
                if (!IsClosed && (testMsg.Contains("出错") || testMsg.Contains("failed", StringComparison.OrdinalIgnoreCase)))
                    SetDirectTempStatus(testMsg, 3600);
            }
        }
        catch (Exception ex)
        {
            if (!IsClosed) SetDirectTempStatus(L.T("四声道配置失败：", "Quad 4ch setup failed: ") + ex.Message, 4200);
        }
        finally
        {
            audioTestBusy = false;
            if (!IsClosed)
            {
                directPrimaryActionBtn.IsEnabled = true;
                directFullModeBtn.IsEnabled = true;
                Sync();
            }
        }
    }

    internal void RefreshAudioNow()
    {
        if (IsClosed || App.Testing) return;
        nextAudioCheckTick = 0;
        RefreshAudioHealthAsync(force: true);
    }

    void SetDirectTempStatus(string msg, int durationMs = 3600)
    {
        if (IsClosed) return;
        directTempStatus = msg;
        directTempStatusUntil = Environment.TickCount64 + durationMs;
        ApplyAudioHealth();
    }

    internal async Task ToggleRealMicAsync()
    {
        if (micToggleBusy || App.Testing || IsClosed) return;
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
            if (IsClosed) return;
            if (res.Ok)
            {
                app.engine?.NotifyManualMicToggle();
                app.engine?.SetMicLed(res.Muted, alreadyWritten: ledWritten, force: !ledWritten, directWrite: !ledWritten);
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
        if (IsClosed) return;
        lastAudio = lastAudio with { CaptureState = EndpointState.Unique, HasCapture = true, MicMuteValid = true, MicMuted = muted };
        ApplyMicButtons();
    }

    async Task ToggleHidHideAsync()
    {
        if (app.Busy || IsClosed) return;
        if (App.Testing)
        {
            app.SetManage(!app.Manage);
            return;
        }
        if (app.Manage)
        {
            // HidHide defaults ON in virtual modes; clicking the quiet shield opens Drivers to adjust or disable.
            app.CancelModeCandidate();
            app.OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
            return;
        }
        var probe = await Task.Run(Takeover.Inspect);
        if (IsClosed) return;
        if (!probe.Usable)
        {
            if (probe.Installed)
            {
                await app.ShowMessageAsync(XamlRoot, RequestedTheme,
                    L.T("HidHide 暂不可用", "HidHide Temporarily Unavailable"),
                    Takeover.DescribeUnavailable(probe));
            }
            else
            {
                app.OpenOnboarding(manual: true);
            }
            return;
        }
        app.SetManage(true);
    }

    async Task OnInlineOverclockClickedAsync()
    {
        if (ocToggleBusy || app.Busy || App.Testing || IsClosed) return;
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
        if (IsClosed) return;

        ocToggleBusy = true;
        hwRateBtn.IsEnabled = false;
        hwText.Text = L.T("USB · 切换中…", "USB · Switching…");
        try
        {
            string msg = await Task.Run(() => turningOn
                ? Overclock.Enable1000Hz(() => app.engine?.SuspendForRestart(2400))
                : Overclock.RestoreDefault(() => app.engine?.SuspendForRestart(2400)));
            if (IsClosed) return;
            nextOcCheckTick = 0;
            RefreshOverclockHealthAsync();
            app.NotifyHud(turningOn ? L.T("USB 1000Hz 已开启", "USB 1000Hz Enabled") : L.T("已恢复默认 250Hz", "Restored Stock 250Hz"), msg, durationMs: 2200);
        }
        catch (Exception ex)
        {
            if (!IsClosed)
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("操作未完成", "Action Failed"), ex.Message);
        }
        finally
        {
            ocToggleBusy = false;
            if (!IsClosed)
            {
                hwRateBtn.IsEnabled = true;
                Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
            }
        }
    }

    async Task RunQuadHapticTestAsync()
    {
        if (App.Testing || audioTestBusy || IsClosed) return;
        audioTestBusy = true;
        directPrimaryActionBtn.IsEnabled = false;
        Orb.TriggerRumbleShake(240);
        long startGen = app.CurrentStatusSnapshot.DeviceGeneration;
        try
        {
            string msg = await Task.Run(() => AudioGuard.PlayQuadHapticsTest(
                () => app.engine?.TryWriteDirectUsbRestoreAudioHaptics(startGen) == true));
            if (!IsClosed) SetDirectTempStatus(msg, 2400);
        }
        catch (Exception ex)
        {
            if (!IsClosed) SetDirectTempStatus(L.T("振动测试失败：", "Rumble test failed: ") + ex.Message, 3800);
        }
        finally
        {
            audioTestBusy = false;
            if (!IsClosed) directPrimaryActionBtn.IsEnabled = true;
        }
    }

    async Task RunSpeakerChimeAsync()
    {
        if (App.Testing || audioTestBusy || IsClosed) return;
        audioTestBusy = true;
        SetDirectTempStatus(L.T("正在试听扬声器…", "Playing speaker chime…"), 2800);
        try
        {
            string msg = await Task.Run(AudioGuard.PlaySpeakerChime);
            if (!IsClosed) SetDirectTempStatus(msg, 2800);
        }
        catch (Exception ex)
        {
            if (!IsClosed) SetDirectTempStatus(L.T("试听失败：", "Chime failed: ") + ex.Message, 3500);
        }
        finally { audioTestBusy = false; }
    }

    async void RefreshOverclockHealthAsync()
    {
        if (checkingOc || App.Testing || IsClosed) return;
        checkingOc = true;
        try
        {
            lastOc = await Task.Run(Overclock.Inspect);
            if (IsClosed) return;
            lastTelemetryKey = default;
            Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
        }
        catch { }
        finally { checkingOc = false; }
    }

    async void RefreshAudioHealthAsync(bool force = false)
    {
        if (App.Testing || IsClosed) return;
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
            if (IsClosed || seq != audioCheckSeq) return;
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
            if (IsClosed)
            {
                pendingAudioRefresh = false;
            }
            else if (pendingAudioRefresh)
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
            ch4Text.Text = lastAudio.HasUnpluggedRender
                ? L.T("手柄扬声器未插线（请插 USB）", "Controller speaker unplugged (use USB)")
                : L.T("未找到手柄扬声器", "Controller speaker not found");
            SetDirectActionMode(iconOnly: false, L.T("声音设置", "Sound"), L.T("声音设置", "Sound settings"), accent: false);
        }
        else if (!lastAudio.Quadraphonic)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = lastAudio.Channels == 2 ? L.T("当前为双声道", "Stereo (2ch)") : L.F("当前 {0} 声道（需设四声道）", "{0}ch (Set Quad 4ch)", lastAudio.Channels);
            SetDirectActionMode(iconOnly: false,
                StoreEnv.IsStoreBuild ? L.T("设四声道 ↗", "Set 4ch ↗") : L.T("一键四声道", "Auto 4ch"),
                StoreEnv.IsStoreBuild ? L.T("打开 Windows 声音设置配置四声道", "Open Sound Settings to configure Quadraphonic") : L.T("一键自动配置四声道与合适音量", "Auto-configure Quadraphonic (4ch) and safe volume"),
                accent: true);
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
        UpdateDirectUsbSetupButton();
    }

    void UpdateDirectUsbSetupButton()
    {
        bool hp = app.CurrentStatusSnapshot.EffectiveHeadphonePlugged;
        bool missing = lastAudio.RenderState == EndpointState.Missing || (!lastAudio.Found && !App.Testing);
        bool disabled = lastAudio.RenderState == EndpointState.Disabled;
        bool needsSetup = !lastAudio.Quadraphonic || lastAudio.RenderMuted || (lastAudio.VolumeValid && lastAudio.VolumePercent == 0) || (!hp && lastAudio.DefaultRenderHijacked);

        string label;
        string tip;
        bool accent;
        if (disabled)
        {
            label = L.T("启用声卡 ↗", "Enable ↗");
            tip = L.T("手柄扬声器已在 Windows 中禁用，点击打开声音控制面板启用", "Controller speaker is disabled in Windows; click to open Sound Control Panel");
            accent = true;
        }
        else if (missing || lastAudio.RenderState == EndpointState.Ambiguous)
        {
            label = L.T("声音设置 ↗", "Sound ↗");
            tip = L.T("打开 Windows 声音控制面板检查 DualSense USB 声卡", "Open Windows Sound Control Panel to check DualSense USB audio");
            accent = false;
        }
        else if (StoreEnv.IsStoreBuild)
        {
            if (!lastAudio.Quadraphonic)
            {
                label = L.T("设四声道 ↗", "Set 4ch ↗");
                tip = L.T("调节安全音量并打开 Windows 声音控制面板选择四声道", "Apply safe volume and open Sound Control Panel to choose Quadraphonic");
                accent = true;
            }
            else
            {
                label = L.T("校准与测试", "Test 4ch");
                tip = L.T("校准合适音量（扬声器 80% / 耳机 ≤35%）并测试四声道触觉", "Calibrate safe volume (80% speaker / ≤35% headset) and test 4ch haptics");
                accent = needsSetup;
            }
        }
        else if (needsSetup)
        {
            label = L.T("一键四声道", "Auto 4ch");
            tip = L.T("免管理员一键设为 Windows 四声道、调节合适音量（扬声器 80% / 耳机 ≤35%）并还原被占用的系统默认声卡", "1-click Windows Quadraphonic (4ch), safe volume (80% speaker / ≤35% headset), and default-audio restore");
            accent = true;
        }
        else
        {
            label = L.T("四声道校准", "Calibrate 4ch");
            tip = L.T("重新校准四声道与合适音量（扬声器 80% / 耳机 ≤35%）并发送原生触觉测试脉冲", "Recalibrate Quad 4ch & safe volume (80% speaker / ≤35% headset) with haptic test pulse");
            accent = false;
        }

        directFullModeBtnText.Text = label;
        directFullModeBtn.Style = (Style)Application.Current.Resources[accent ? "AccentButtonStyle" : "DefaultButtonStyle"];
        AutomationProperties.SetName(directFullModeBtn, label);
        ToolTipService.SetToolTip(directFullModeBtn, tip);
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
            if (p.Keys[i] != DefaultProfileRef.Keys[i]
                || p.HybridKeys[i] > 0
                || p.Alternate[i] >= 0 || p.AltHybridKeys[i] > 0
                || p.Hold[i] >= 0 || p.HoldHybridKeys[i] > 0
                || (p.TurboMask & (1 << i)) != 0)
                count++;
        if (p.Chords is { Count: > 0 }) count += p.Chords.Count;
        if (p.TouchSwipe)
        {
            for (int d = 0; d < 4; d++)
                if (p.TouchSwipeTargets[d] > 0 || p.TouchSwipeKeys[d] > 0) count++;
        }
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

        lastVisualKey = default;
        lastTelemetryKey = default;
        lastStatusKey = default;
        ApplyAudioHealth();
        ApplyMicButtons();
    }

    static string FormatVirtualVolumeText(int v, bool btComposite) =>
        v < 0 ? L.T("跟随", "Auto")
        : (v == 0 && btComposite) ? L.T("仅触觉", "Haptics")
        : v + "%";

    static string FormatBtMuteMenuText(BtAudioRoute route) =>
        route == BtAudioRoute.Headphone
            ? L.T("静音耳机（仅保留触觉）", "Mute Headset (Haptics Only)")
            : L.T("静音扬声器（仅保留触觉）", "Mute Speaker (Haptics Only)");

    int GetLastNonZeroVirtualSpeaker(Profile p) =>
        lastNonZeroVirtualSpeakerByProfile.TryGetValue(ModeCandidateController.KeyFor(p), out int v) && v > 0 ? v : -1;

    void SetLastNonZeroVirtualSpeaker(Profile p, int value)
    {
        string key = ModeCandidateController.KeyFor(p);
        if (value > 0) lastNonZeroVirtualSpeakerByProfile[key] = value;
        else lastNonZeroVirtualSpeakerByProfile.Remove(key);
    }

    void SyncVirtualSpeakerSlider(Profile p, bool btComposite)
    {
        // Only BT Composite DS5/DSE uses 0..100 (left edge = 0% Haptics-only mute, Follow System in btAudioMenu);
        // non-BT modes keep -1..100 so dragging left still restores -1 (Follow System / release physical endpoint).
        double targetMin = btComposite ? 0 : -1;
        if (virtualSpeakerSlider.Minimum != targetMin)
            virtualSpeakerSlider.Minimum = targetMin;
        virtualSpeakerSlider.Value = btComposite
            ? (p.Speaker < 0 ? 100 : Math.Clamp(p.Speaker, 0, 100))
            : Math.Clamp(p.Speaker, -1, 100);
        virtualSpeakerVal.Text = FormatVirtualVolumeText(p.Speaker, btComposite);
    }

    void SyncBtAudioMenu()
    {
        btRouteSpeakerItem.IsChecked = Edited.BtAudio == BtAudioRoute.Speaker;
        btRouteHeadphoneItem.IsChecked = Edited.BtAudio == BtAudioRoute.Headphone;
        btMuteSpeakerItem.Text = FormatBtMuteMenuText(Edited.BtAudio);
        btMuteSpeakerItem.IsChecked = Edited.Speaker == 0;
        btFollowSystemVolItem.IsChecked = Edited.Speaker < 0;
        btAllowMicItem.IsChecked = Edited.AllowBtMic;
    }

    readonly Dictionary<string, bool> preferTouchSwipeByProfile = new(StringComparer.OrdinalIgnoreCase);

    bool GetPreferTouchSwipe(Profile p) =>
        preferTouchSwipeByProfile.TryGetValue(ModeCandidateController.KeyFor(p), out bool v) && v;

    void SetPreferTouchSwipe(Profile p, bool value) =>
        preferTouchSwipeByProfile[ModeCandidateController.KeyFor(p)] = value;

    internal void ClearTouchSwipePreference(Profile p) =>
        preferTouchSwipeByProfile.Remove(ModeCandidateController.KeyFor(p));

    internal void Sync()
    {
        syncing = true;
        try
        {
        var p = Edited;
        var mode = CommittedMode;
        if (mode != OutputMode.Direct) lastVirtualMode = mode;

        profileNameText.Text = p.Title;
        profileAutoTag.Text = app.Config.Auto ? L.T("自动", "Auto") : L.T("手动", "Manual");

        RumbleSlider.Value = p.Rumble;
        rumbleVal.Text = p.Rumble + "%";

        if (p.Speaker > 0) SetLastNonZeroVirtualSpeaker(p, p.Speaker);
        SyncVirtualSpeakerSlider(p, lastBtCompositeUi);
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
        directHeadphoneCapMenuItem.IsChecked = app.General.EffectiveHeadphoneSafeCap;

        string dialTag = p.TouchDial switch
        {
            TouchDialMode.Full => L.T(" · 整块转盘", " · Full Dial"),
            TouchDialMode.Left => L.T(" · 左转盘", " · L-Dial"),
            TouchDialMode.Right => L.T(" · 右转盘", " · R-Dial"),
            _ => ""
        };
        if (p.TouchMouse)
            SetPreferTouchSwipe(p, false);
        else if (p.TouchSwipe)
            SetPreferTouchSwipe(p, true);
        bool preferSwipe = GetPreferTouchSwipe(p);

        string touchLabelText = p.TouchMouse
            ? L.F("触控板鼠标 · {0}%{1}", "Touchpad Mouse · {0}%{1}", p.TouchSensitivity, dialTag)
            : (p.TouchSwipe || preferSwipe)
                ? L.T("触控板 · 四向轻扫", "Touchpad · 4-Way Swipes")
                : L.T("触控板鼠标", "Touchpad Mouse");
        touchStatusText.Text = touchLabelText;
        TouchMouseToggle.IsOn = p.TouchMouse || p.TouchSwipe;
        kbdTouchLabel.Text = p.TouchMouse
            ? L.F("触控板鼠标 · {0}%{1}", "Touchpad Mouse · {0}%{1}", p.TouchSensitivity, dialTag)
            : L.T("触控板鼠标", "Touchpad Mouse");
        kbdTouchToggle.IsOn = p.TouchMouse;

        int modKeys = CountVirtualModifiedKeys(p);
        string mapBtnLabel = modKeys > 0 ? L.F("按键与摇杆 · {0} 改", "Mappings · {0}", modKeys) : L.T("按键与摇杆配置", "Buttons & Sticks");
        string directMapLabel = modKeys > 0 ? L.F("快捷键与映射 · {0} 改", "Shortcuts · {0}", modKeys) : L.T("快捷键与映射", "Shortcuts & Map");
        mappingBtnText.Text = mapBtnLabel;
        directMapBtnText.Text = directMapLabel;
        directBtMapBtnText.Text = directMapLabel;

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

        bool isVirtual = mode is not (OutputMode.Direct or OutputMode.Keyboard);
        virtualSection.Visibility = isVirtual ? Visibility.Visible : Visibility.Collapsed;
        directSection.Visibility = mode == OutputMode.Direct ? Visibility.Visible : Visibility.Collapsed;
        keyboardSection.Visibility = mode == OutputMode.Keyboard ? Visibility.Visible : Visibility.Collapsed;

        ApplyMicButtons();
        lastTelemetryKey = default;
        lastStatusKey = default;
        }
        finally
        {
            syncing = false;
        }
        UpdateWindowTargetSize();
    }

    bool btLowPollingActive;
    (string Model, bool Bt, OutputMode OrbMode, OutputMode Committed, bool Paused, bool Waiting, bool Direct, bool Dark, GlassLevel Glass, Color Accent)? lastVisualKey;
    (string Rate, bool CanOc, bool OcOn, bool OcBusy, BtPollingIssue BtIssue, bool AntiSniff, bool Paused, bool Connected, bool ShowHid, bool Managed, bool ManageOn, string Model, OutputMode OrbMode, bool Dark, int Bat, bool Chg, Color Accent)? lastTelemetryKey;
    (bool Previewing, bool EditingOther, string ActiveTitle, string EditedTitle, string Message, FooterNoticeKind Kind, OutputMode Mode, bool IsBt, bool Problem, bool BtNoUsb, bool CanRumble, bool Dark)? lastStatusKey;

    internal void Render(Status s, string warning)
    {
        if (IsClosed) return;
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
        var eta = !paused && connected ? s.EffectiveChargeEta : ChargeEtaEstimate.None;
        Orb.Update(model, orbMode, paused, waiting, isDirectOrb, bat, chg, !paused && committed is not (OutputMode.Direct or OutputMode.Keyboard) && s.Managed, dark, eta);

        bool isBtEarly = connected ? (s.Raw is Frame rf0 ? rf0.BT : s.ProbedBluetooth) : app.CurrentTransportIsBt;
        var modes = ProtocolTheme.ModesFor(model, orbMode, isBtEarly);
        if (!ReferenceEquals(modes, activeModes)) RebuildProtocolRail(modes);

        var visualKey = (model, isBtEarly, orbMode, committed, paused, waiting, isDirectOrb, dark, glassLevel, accentColor);
        if (lastVisualKey != visualKey)
        {
            lastVisualKey = visualKey;
            bloomLayer.Background = GlassBackdrop.ThemeAmbientBloom(accentColor, dark, paused || waiting);
            profileSwatch.Update(committed, model, dark);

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
                ToolTipService.SetToolTip(railButtons[i], ModePlainTooltip(m, isBtEarly));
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
        bool? reportFull = s.Raw is Frame rfFull ? rfFull.Full : (s.PassiveReportKnown ? s.PassiveFull : (bool?)null);
        BtPollingIssue btIssue = !paused && connected && isBt && s.Rate > 0
            ? BtPollingAdvisor.Evaluate(connected: true, isBluetooth: true, s.Rate, reportFull, s.Released)
            : BtPollingIssue.None;
        bool antiSniffOn = app.General.BtAntiSniff;
        btLowPollingActive = !canInlineOc && btIssue != BtPollingIssue.None;

        var teleKey = (rateText, canInlineOc, ocOn, ocToggleBusy, btIssue, antiSniffOn, paused, connected, showHidHide, s.Managed, app.Manage, model, orbMode, dark, bat, chg, accentColor);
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
            else if (btIssue != BtPollingIssue.None)
            {
                var warnBrush = new SolidColorBrush(dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
                hwRateBtn.IsHitTestVisible = true;
                hwRateBtn.IsEnabled = true;
                hwDot.Visibility = Visibility.Visible;
                hwDot.Background = warnBrush;
                hwOcActiveIcon.Visibility = Visibility.Collapsed;
                hwOcHintIcon.Visibility = Visibility.Collapsed;
                hwText.Foreground = warnBrush;
                hwText.Opacity = 0.94;
                hwText.FontWeight = FontWeights.SemiBold;
                ToolTipService.SetToolTip(hwRateBtn, BtPollingAdvisor.QuickFlyoutTooltip(btIssue, s.Rate, antiSniffOn));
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
        bool btDirectUi = isBtEarly;
        bool canRumble = !paused && !s.Released && s.Virtual && s.Raw != null && Edited.Rumble > 0;
        // Actionable-only footer badge (Scheme A): classify the exact displayed warning cleanly so save/audio/driver/optional
        // notices always receive their matching remedy, working pure-HID/HidHide advisories are not labeled "Setup needed",
        // and users can dismiss any persistent notice cleanly for the current session/condition.
        var noticeDecision = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
            Warning: warning,
            CommittedMode: committed,
            IsBluetooth: isBtEarly,
            IsElevated: VirtualSense.Elevated,
            IsStoreBuild: StoreEnv.IsStoreBuild,
            IsPaused: paused,
            OutputActive: OutputReady,
            ActiveMode: s.Mode));
        bool noticeSuppressed = noticeDismiss.ReconcileAndCheckSuppressed(
            noticeDecision.Kind, noticeDecision.Message, committed, isBtEarly, s.DeviceGeneration);
        currentNoticeKey = noticeDecision.Kind != FooterNoticeKind.None
            ? new FooterNoticeDismissKey(noticeDecision.Kind, noticeDecision.Message, committed, isBtEarly, s.DeviceGeneration)
            : null;
        FooterNoticeKind noticeKind = noticeSuppressed ? FooterNoticeKind.None : noticeDecision.Kind;
        string message = noticeSuppressed ? "" : noticeDecision.Message;
        bool problem = noticeKind != FooterNoticeKind.None;

        bool btCompositeUi = isBtEarly && committed is OutputMode.DS5 or OutputMode.DSE;
        if (btCompositeUi != lastBtCompositeUi)
        {
            lastBtCompositeUi = btCompositeUi;
            rumbleRowLabel.Text = btCompositeUi ? L.T("触觉", "Haptics") : L.T("震动", "Rumble");
            virtualVolLabel.Text = btCompositeUi ? L.T("音量 ▾", "Vol ▾") : L.T("音量", "Volume");
            virtualVolBtn.IsHitTestVisible = btCompositeUi;
            virtualVolBtn.Padding = btCompositeUi ? new Thickness(4, 0, 4, 0) : new Thickness(0);
            virtualVolBtn.Margin = btCompositeUi ? new Thickness(-4, 0, 0, 0) : new Thickness(0);
            ToolTipService.SetToolTip(virtualVolBtn, btCompositeUi ? L.T("点击静音扬声器或切换耳机 / 无线麦", "Click to mute speaker or switch headset / wireless mic") : null);
            bool prevSyncing = syncing;
            syncing = true;
            try
            {
                SyncVirtualSpeakerSlider(Edited, btCompositeUi);
                SyncBtAudioMenu();
            }
            finally
            {
                syncing = prevSyncing;
            }
        }

        var statusKey = (app.PreviewingProfile, editingOther, app.active?.Title ?? "", Edited.Title, message, noticeKind, committed, isBtEarly, problem, btDirectUi, canRumble, dark);
        if (lastStatusKey != statusKey)
        {
            lastStatusKey = statusKey;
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

            directUsbHost.Visibility = btDirectUi ? Visibility.Collapsed : Visibility.Visible;
            directBtHost.Visibility = btDirectUi ? Visibility.Visible : Visibility.Collapsed;
            rumbleTestBtn.IsEnabled = canRumble;

            if (noticeKind != FooterNoticeKind.None)
            {
                var warnBrush = new SolidColorBrush(dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
                noticeBadgeIcon.Glyph = noticeKind == FooterNoticeKind.OptionalFeature ? "\uE946" : "\uE7BA";
                noticeBadgeIcon.Foreground = warnBrush;
                noticeBadgeLabel.Foreground = warnBrush;
                noticeBadgeLabel.Text = noticeKind switch
                {
                    FooterNoticeKind.StoreDs5Admin or FooterNoticeKind.DriverSetup => L.T("功能未就绪", "Setup needed"),
                    FooterNoticeKind.OptionalFeature => L.T("可选功能", "Optional"),
                    FooterNoticeKind.Audio => L.T("音频提醒", "Audio notice"),
                    FooterNoticeKind.SaveError => L.T("保存失败", "Save failed"),
                    _ => L.T("状态提示", "Notice")
                };
                noticeFlyoutBody.Text = message;
                if (noticeKind == FooterNoticeKind.StoreDs5Admin)
                {
                    var capturedMode = committed;
                    bool capturedBt = isBtEarly;
                    noticeActionBtn.Content = L.T("如何开启", "How to enable");
                    noticeActionHandler = () =>
                    {
                        _ = app.OpenStoreDs5PrereqDialogAsync(capturedMode, capturedBt, XamlRoot, RequestedTheme);
                    };
                    noticeActionBtn.Visibility = Visibility.Visible;
                    noticeRecheckBtn.Visibility = Visibility.Collapsed;
                }
                else if (noticeKind == FooterNoticeKind.DriverSetup)
                {
                    noticeActionBtn.Content = L.T("打开功能体检", "Open Setup");
                    noticeActionHandler = () => { app.CancelModeCandidate(); app.OpenOnboarding(manual: true); };
                    noticeActionBtn.Visibility = Visibility.Visible;
                    noticeRecheckBtn.Visibility = Visibility.Collapsed;
                }
                else if (noticeKind == FooterNoticeKind.OptionalFeature)
                {
                    noticeActionBtn.Content = L.T("驱动设置", "Drivers");
                    noticeActionHandler = () => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false); };
                    noticeActionBtn.Visibility = Visibility.Visible;
                    noticeRecheckBtn.Visibility = Visibility.Collapsed;
                }
                else if (noticeKind == FooterNoticeKind.Audio)
                {
                    noticeActionBtn.Content = L.T("打开声音设置", "Sound Settings");
                    noticeActionHandler = () => AudioGuard.OpenSoundControlPanel();
                    noticeActionBtn.Visibility = Visibility.Visible;
                    noticeRecheckBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    noticeActionBtn.Content = L.T("打开调试", "Open Debug");
                    noticeActionHandler = () => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.SettingsDebug, toggleIfSame: false); };
                    noticeActionBtn.Visibility = Visibility.Visible;
                    noticeRecheckBtn.Visibility = Visibility.Collapsed;
                }
                noticeBadgeBtn.Visibility = Visibility.Visible;
                savedBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (noticeFlyout.IsOpen) noticeFlyout.Hide();
                noticeBadgeBtn.Visibility = Visibility.Collapsed;
                savedBadge.Visibility = Visibility.Visible;
            }
            UpdateWindowTargetSize();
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

    bool disposed;
    bool IsClosed => disposed || app.IsQuitting;

    internal void Dispose()
    {
        disposed = true;
        railHideTimer.Stop();
        fillTimer.Stop();
        savedFadeTimer.Stop();
        backdrop.Dispose();
    }
}
