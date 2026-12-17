using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    readonly StackPanel virtualSection;
    internal readonly PageSlider RumbleSlider;
    readonly TextBlock rumbleVal;
    readonly Button rumbleTestBtn;
    readonly PageSlider virtualSpeakerSlider;
    readonly TextBlock virtualSpeakerVal;
    readonly Button virtualMicBtn;
    readonly FontIcon virtualMicIcon;
    readonly TextBlock touchStatusText;
    internal readonly Button MappingPopoutBtn;
    readonly TextBlock mappingBtnText;
    internal readonly Button FeelPopoutBtn;

    // Frameless Mode-Adaptive Inline Settings: Direct Mode (2 compact rows)
    readonly StackPanel directSection;
    readonly StackPanel directUsbPanel;
    readonly TextBlock directBtOnlyText;
    readonly Border ch4Dot;
    readonly TextBlock ch4Text;
    readonly Button directPrimaryActionBtn;
    readonly Button directMicBtn;
    readonly FontIcon directMicIcon;
    readonly Button directMoreBtn;
    readonly MenuFlyout directMoreMenu;
    readonly ToggleMenuFlyoutItem directAutoMuteMenuItem;
    readonly PageSlider directSpeakerSlider;
    readonly TextBlock directSpeakerVal;
    readonly ToggleButton directFollowToggle;
    long directTempStatusUntil;
    string directTempStatus = "";

    // Frameless Mode-Adaptive Inline Settings: Keyboard Mode
    readonly StackPanel keyboardSection;
    readonly TextBlock kbdTriggerInfo;
    readonly Button kbdPresetBtn;
    readonly Button kbdMicBtn;
    readonly FontIcon kbdMicIcon;
    internal readonly Button KbdMappingPopoutBtn;
    readonly TextBlock kbdMapBtnText;
    readonly Button kbdPreviewBtn;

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
    GlassLevel glassLevel = GlassLevel.High;
    Color accentColor = ProtocolTheme.DS5Light;
    OutputMode lastVirtualMode = OutputMode.XInput;
    OutputMode lastPreviewedMode = OutputMode.Direct;
    long lastRumbleShakeTick;
    long nextAudioCheckTick;
    long nextOcCheckTick;
    long lastAudioDeviceGen = -1;
    int audioCheckSeq;
    bool checkingAudio;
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
    OutputMode CommittedMode => Edited.Mode;
    internal bool OutputReady { get; private set; }
    internal int RailCount => activeModes.Length;
    internal bool IsRailVisible => railPanel.Opacity > 0.5;
    internal bool IsOutputOrRailHovered => orbOutputHovered || railHovered;

    internal QuickFlyout(App owner, Window host)
    {
        app = owner;
        window = host;

        backdrop = new GlassBackdrop(window, GlassRole.Flyout, dark, glassLevel);

        railHideTimer = window.DispatcherQueue.CreateTimer();
        railHideTimer.Interval = TimeSpan.FromMilliseconds(260);
        railHideTimer.IsRepeating = false;
        railHideTimer.Tick += (_, _) => UpdateRailVisibility();

        fillTimer = window.DispatcherQueue.CreateTimer();
        fillTimer.Interval = TimeSpan.FromMilliseconds(16);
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

        // ---- Header (36 DIP) ----
        profileSwatch = new ProtocolSwatch(11, directBandWidth: 2.0, withGlint: false)
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        profileNameText = new TextBlock
        {
            Text = "全局默认",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 136,
            VerticalAlignment = VerticalAlignment.Center
        };
        profileAutoTag = new TextBlock
        {
            Text = "自动",
            FontSize = 10.5,
            Opacity = 0.62,
            VerticalAlignment = VerticalAlignment.Center
        };
        profileButton = new Button
        {
            Padding = new Thickness(8, 4, 8, 4),
            MinHeight = 30,
            MaxWidth = 228,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    profileSwatch,
                    profileNameText,
                    profileAutoTag,
                    new FontIcon { Glyph = "\uE70D", FontFamily = IconFont, FontSize = 9, Opacity = 0.60, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        AutomationProperties.SetName(profileButton, "打开游戏自动方案弹出面板");
        ToolTipService.SetToolTip(profileButton, "游戏方案");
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
        AutomationProperties.SetName(PinButton, "固定并置顶");
        ToolTipService.SetToolTip(PinButton, "置顶");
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
        AutomationProperties.SetName(pauseButton, "暂停或恢复");
        ToolTipService.SetToolTip(pauseButton, "暂停");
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
        AutomationProperties.SetName(hideButton, "收至托盘");
        ToolTipService.SetToolTip(hideButton, "隐藏");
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
            Margin = new Thickness(0, 0, 2, 0),
            Opacity = 0,
            IsHitTestVisible = false,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(140) }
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
        readoutIn = new TextBlock { Text = "等待手柄", FontSize = 14, FontWeight = FontWeights.SemiBold };
        readoutOut = new TextBlock { Text = "原生直连", FontSize = 14, FontWeight = FontWeights.SemiBold };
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
            Content = "试玩",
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
            Text = "扫描 USB / 蓝牙…",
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
        AutomationProperties.SetName(hwRateBtn, "USB 回报率与 1000Hz 超频切换");
        hwRateBtn.Click += async (_, _) => await OnInlineOverclockClickedAsync();

        hwContainer = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Children = { hwRateBtn }
        };

        shieldGlyph = new FontIcon { Glyph = "\uEA18", FontFamily = IconFont, FontSize = 11.5 };
        shieldText = new TextBlock { Text = "未隐藏", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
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
        AutomationProperties.SetName(shieldPill, "切换实体手柄隐藏（HidHide）");
        ToolTipService.SetToolTip(shieldPill, "隐藏实体手柄");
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
            Content = "去处理",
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
            Text = "提示",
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
        AutomationProperties.SetName(noticeBadgeBtn, "查看状态提示");
        ToolTipService.SetToolTip(noticeBadgeBtn, "查看详情");

        // ---- Frameless Section 1: Virtual Mode (Xbox / DS4 / DS5) ----
        RumbleSlider = new PageSlider { Minimum = 0, Maximum = 100, StepFrequency = 1, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(RumbleSlider, "震动强度");
        rumbleVal = new TextBlock { Text = "80%", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        rumbleTestBtn = new Button
        {
            Width = 32,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE877", FontFamily = IconFont, FontSize = 13.5 }
        };
        AutomationProperties.SetName(rumbleTestBtn, "振动测试");
        ToolTipService.SetToolTip(rumbleTestBtn, "振动测试");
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
        var vRow1 = MakeSliderActionRow("震动", RumbleSlider, rumbleVal, rumbleTestBtn);

        virtualSpeakerSlider = new PageSlider { Minimum = -1, Maximum = 100, StepFrequency = 1, Value = -1, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(virtualSpeakerSlider, "手柄音量");
        virtualSpeakerVal = new TextBlock { Text = "跟随", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        (virtualMicBtn, virtualMicIcon) = CreateMicIconButton();
        virtualSpeakerSlider.ValueChanged += (_, e) =>
        {
            int v = (int)e.NewValue;
            virtualSpeakerVal.Text = v < 0 ? "跟随" : v + "%";
            if (!syncing && Edited.Speaker != v)
            {
                Edited.Speaker = v;
                app.ChangeLive();
            }
        };
        var vRow2 = MakeSliderActionRow("音量", virtualSpeakerSlider, virtualSpeakerVal, virtualMicBtn);

        touchStatusText = new TextBlock { Text = "触控板鼠标 · 关", FontSize = 12, Opacity = 0.74, VerticalAlignment = VerticalAlignment.Center };
        var touchEditBtn = new Button
        {
            Content = "调整 ›",
            Padding = new Thickness(8, 3, 8, 3),
            MinHeight = 26,
            FontSize = 12,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        touchEditBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Feel); };
        var vRow3 = new Grid { ColumnSpacing = 8, MinHeight = 26 };
        vRow3.ColumnDefinitions.Add(new ColumnDefinition());
        vRow3.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        vRow3.Children.Add(touchStatusText);
        Grid.SetColumn(touchEditBtn, 1);
        vRow3.Children.Add(touchEditBtn);

        mappingBtnText = new TextBlock { Text = "按键与摇杆配置", FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        MappingPopoutBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Content = MakePopoutBtnContent("\uE765", mappingBtnText)
        };
        AutomationProperties.SetName(MappingPopoutBtn, "打开按键与摇杆配置弹出菜单");
        MappingPopoutBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Mapping); };

        FeelPopoutBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Content = MakePopoutBtnContent("\uE9E9", new TextBlock { Text = "高级手感", FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center })
        };
        AutomationProperties.SetName(FeelPopoutBtn, "打开高级手感弹出菜单");
        FeelPopoutBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Feel); };

        var vRow4 = new Grid { ColumnSpacing = 8 };
        vRow4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        vRow4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        vRow4.Children.Add(MappingPopoutBtn);
        Grid.SetColumn(FeelPopoutBtn, 1);
        vRow4.Children.Add(FeelPopoutBtn);

        virtualSection = new StackPanel
        {
            Spacing = 6,
            Padding = new Thickness(2, 2, 2, 2),
            Children = { vRow1, vRow2, vRow3, vRow4 }
        };

        // ---- Frameless Section 2: Direct Mode (2 Compact Icon-Driven Rows) ----
        ch4Dot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(3.5), VerticalAlignment = VerticalAlignment.Center };
        ch4Text = new TextBlock { Text = "正在检查声音…", FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

        directPrimaryActionBtn = new Button
        {
            Width = 32,
            Height = 30,
            Padding = new Thickness(0),
            MinHeight = 30,
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE877", FontFamily = IconFont, FontSize = 13.5 }
        };
        AutomationProperties.SetName(directPrimaryActionBtn, "振动测试");
        ToolTipService.SetToolTip(directPrimaryActionBtn, "振动测试");
        directPrimaryActionBtn.Click += async (_, _) => await OnDirectPrimaryActionAsync();

        (directMicBtn, directMicIcon) = CreateMicIconButton();

        directMoreMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var dChimeItem = new MenuFlyoutItem { Text = "试听扬声器", Icon = new FontIcon { Glyph = "\uE767" } };
        dChimeItem.Click += async (_, _) => await RunSpeakerChimeAsync();
        var dRefreshItem = new MenuFlyoutItem { Text = "重新检测", Icon = new FontIcon { Glyph = "\uE72C" } };
        dRefreshItem.Click += (_, _) => { directTempStatusUntil = 0; nextAudioCheckTick = 0; RefreshAudioHealthAsync(force: true); };
        var dSoundItem = new MenuFlyoutItem { Text = "Windows 声音设置", Icon = new FontIcon { Glyph = "\uE713" } };
        dSoundItem.Click += (_, _) => OpenWindowsSound();
        directAutoMuteMenuItem = new ToggleMenuFlyoutItem { Text = "直连时自动静音麦克风" };
        directAutoMuteMenuItem.Click += (_, _) =>
        {
            Edited.MuteMic = directAutoMuteMenuItem.IsChecked;
            app.ChangeLive();
            Sync();
        };
        directMoreMenu.Items.Add(dChimeItem);
        directMoreMenu.Items.Add(dRefreshItem);
        directMoreMenu.Items.Add(dSoundItem);
        directMoreMenu.Items.Add(new MenuFlyoutSeparator());
        directMoreMenu.Items.Add(directAutoMuteMenuItem);

        directMoreBtn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE767", FontFamily = IconFont, FontSize = 13 },
            Flyout = directMoreMenu
        };
        AutomationProperties.SetName(directMoreBtn, "更多声音选项");
        ToolTipService.SetToolTip(directMoreBtn, "声音选项");

        var dRow1 = new Grid { ColumnSpacing = 4, MinHeight = 32 };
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
        AutomationProperties.SetName(directSpeakerSlider, "手柄音量（同时影响扬声器和原生振动）");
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
            Content = "跟随系统",
            Padding = new Thickness(9, 4, 9, 4),
            MinHeight = 28,
            FontSize = 11.5,
            CornerRadius = new CornerRadius(4)
        };
        AutomationProperties.SetName(directFollowToggle, "切换音量跟随系统");
        ToolTipService.SetToolTip(directFollowToggle, "跟随系统音量");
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

        var dRow2 = new Grid { ColumnSpacing = 7, MinHeight = 32 };
        dRow2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dRow2.ColumnDefinitions.Add(new ColumnDefinition());
        dRow2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        dRow2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dRow2.Children.Add(new TextBlock { Text = "音量", FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(directSpeakerSlider, 1);
        Grid.SetColumn(directSpeakerVal, 2);
        Grid.SetColumn(directFollowToggle, 3);
        dRow2.Children.Add(directSpeakerSlider);
        dRow2.Children.Add(directSpeakerVal);
        dRow2.Children.Add(directFollowToggle);

        directUsbPanel = new StackPanel { Spacing = 11, Children = { dRow1, dRow2 } };
        directBtOnlyText = new TextBlock
        {
            Text = "使用 USB 连接可调节手柄声音与原生振动",
            FontSize = 12,
            Opacity = 0.72,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 6),
            Visibility = Visibility.Collapsed
        };

        directSection = new StackPanel
        {
            Spacing = 8,
            Padding = new Thickness(2, 2, 2, 2),
            Visibility = Visibility.Collapsed,
            Children = { directUsbPanel, directBtOnlyText }
        };

        // ---- Frameless Section 3: Keyboard Mode ----
        kbdTriggerInfo = new TextBlock { Text = "扳机触发死区 · 3%", FontSize = 12, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        kbdPresetBtn = new Button
        {
            Content = "桌面预设",
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11.5,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        AutomationProperties.SetName(kbdPresetBtn, "一键应用桌面键鼠预设");
        ToolTipService.SetToolTip(kbdPresetBtn, "桌面键鼠预设");
        kbdPresetBtn.Click += (_, _) =>
        {
            app.CancelModeCandidate();
            Edited.ApplyDesktopKeyboardPreset();
            app.Draft.Bind(Edited);
            app.Change();
            Sync();
            app.NotifyHud("已应用桌面键鼠预设", "左摇杆 iPod 转盘 · 右摇杆鼠标 · ×/R2 左键", 1800, modeOverride: OutputMode.Keyboard);
        };
        (kbdMicBtn, kbdMicIcon) = CreateMicIconButton();
        var kRow1 = new Grid { ColumnSpacing = 6, MinHeight = 30 };
        kRow1.ColumnDefinitions.Add(new ColumnDefinition());
        kRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        kRow1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        kRow1.Children.Add(kbdTriggerInfo);
        Grid.SetColumn(kbdPresetBtn, 1);
        Grid.SetColumn(kbdMicBtn, 2);
        kRow1.Children.Add(kbdPresetBtn);
        kRow1.Children.Add(kbdMicBtn);

        kbdMapBtnText = new TextBlock { Text = "键盘映射配置", FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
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

        kbdPreviewBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            MinHeight = 32,
            CornerRadius = new CornerRadius(4),
            Content = MakePopoutBtnContent("\uE9D2", new TextBlock { Text = "扳机与预览", FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center })
        };
        kbdPreviewBtn.Click += (_, _) => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.Axes); };

        var kRow2 = new Grid { ColumnSpacing = 8 };
        kRow2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        kRow2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        kRow2.Children.Add(KbdMappingPopoutBtn);
        Grid.SetColumn(kbdPreviewBtn, 1);
        kRow2.Children.Add(kbdPreviewBtn);

        keyboardSection = new StackPanel
        {
            Spacing = 11,
            Padding = new Thickness(2, 2, 2, 2),
            Visibility = Visibility.Collapsed,
            Children = { kRow1, kRow2 }
        };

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
            Text = "已同步",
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

        radialBtn = FooterGlyph("\uE762", "快捷轮盘", () => app.ToggleRadialOverlay(fromGamepad: false));
        reconnectBtn = FooterGlyph("\uE72C", "重连手柄", () =>
        {
            if (app.engine != null) app.engine.Restart = true;
            nextOcCheckTick = 0;
            nextAudioCheckTick = 0;
            app.RefreshInfo();
            ShowSaveFeedback(saving: false, error: false, customText: "已重新扫描");
        });
        SettingsBtn = FooterGlyph("\uE713", "软件设置", () => { app.CancelModeCandidate(); app.OpenCompanion(CompanionRoute.SettingsGeneral); });
        quitBtn = FooterGlyph("\uE7E8", "退出", () => app.Quit());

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

        var modeSlotStack = new StackPanel
        {
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                virtualSection,
                directSection,
                keyboardSection
            }
        };
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Content = modeSlotStack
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
        Grid.SetRow(scroller, 2);
        frameLayout.Children.Add(scroller);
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

    internal void ShowSaveFeedback(bool saving, bool error = false, string? customText = null)
    {
        savedFadeTimer.Stop();
        if (error)
        {
            savedIcon.Glyph = "\uE7BA";
            savedIcon.Foreground = new SolidColorBrush(dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
            SavedStatus.Text = customText ?? "未保存";
            SavedStatus.Foreground = savedIcon.Foreground;
            savedBadge.Opacity = 0.92;
            return;
        }
        if (saving)
        {
            savedIcon.Glyph = "\uE895";
            savedIcon.ClearValue(Control.ForegroundProperty);
            SavedStatus.Text = customText ?? "保存中…";
            SavedStatus.ClearValue(TextBlock.ForegroundProperty);
            savedBadge.Opacity = 0.68;
            return;
        }
        savedIcon.Glyph = "\uE73E";
        savedIcon.Foreground = new SolidColorBrush(dark ? ProtocolTheme.XInputHi : ProtocolTheme.XInputDarkText);
        SavedStatus.Text = customText ?? "已同步";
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

    static Grid MakeSliderActionRow(string label, PageSlider slider, TextBlock valueText, FrameworkElement trailing)
    {
        var row = new Grid { ColumnSpacing = 7, MinHeight = 30 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center });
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
        var g = new Grid { ColumnSpacing = 7 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new FontIcon { Glyph = glyph, FontFamily = IconFont, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 });
        Grid.SetColumn(label, 1);
        g.Children.Add(label);
        var chev = new FontIcon { Glyph = "\uE76C", FontFamily = IconFont, FontSize = 10, Opacity = 0.56, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chev, 2);
        g.Children.Add(chev);
        return g;
    }

    (Button Button, FontIcon Icon) CreateMicIconButton()
    {
        var icon = new FontIcon { Glyph = "\uE720", FontFamily = IconFont, FontSize = 13.5 };
        var btn = new Button
        {
            Width = 32,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = icon
        };
        AutomationProperties.SetName(btn, "切换手柄麦克风静音");
        ToolTipService.SetToolTip(btn, "静音麦克风");
        btn.Click += async (_, _) => await ToggleRealMicAsync();
        return (btn, icon);
    }

    static Button FooterGlyph(string glyph, string tip, Action click)
    {
        var btn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = glyph, FontFamily = IconFont, FontSize = 13.5 }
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
    }

    internal void OnPrimaryOpened()
    {
        Orb.ResetPointerState();
        orbOutputHovered = false;
        railHovered = false;
        railFocused = false;
        UpdateRailVisibility();
        nextAudioCheckTick = 0;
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
            var btn = railButtons[i] = new Button
            {
                Height = 27,
                MinWidth = 68,
                MinHeight = 27,
                Padding = new Thickness(5, 0, 8, 0),
                CornerRadius = new CornerRadius(13.5),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = row
            };
            AutomationProperties.SetName(btn, $"{ProtocolTheme.OutputFullName(mode)} ({i + 1}/{modes.Length})");
            btn.Click += (_, _) => SelectFromRail(idx);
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
        SelectFromRail(next);
    }

    void SelectFromRail(int targetIdx)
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
        app.OpenCompanion(CompanionRoute.SettingsDrivers);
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
            SetDirectTempStatus("请在播放页选中手柄扬声器 → 配置 → 四声道", 6500);
        }
        catch (Exception ex)
        {
            SetDirectTempStatus("无法打开声音设置：" + ex.Message, 4000);
        }
    }

    async Task OnDirectPrimaryActionAsync()
    {
        if (!lastAudio.Found || lastAudio.RenderState == EndpointState.Missing)
        {
            OpenWindowsSound();
            return;
        }
        if (lastAudio.RenderState == EndpointState.Ambiguous)
        {
            SetDirectTempStatus("请只连接一只 DualSense 手柄后再测试", 4000);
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
                    res.Muted ? "手柄麦克风已静音" : "手柄麦克风已开启",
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
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, "需要 HidHide 驱动",
                    "请先在「软件设置 → 驱动」安装官方 HidHide。");
                return;
            }
            if (!await app.ConfirmAsync(XamlRoot, RequestedTheme, "开启实体手柄隐藏",
                "允许 DualFusion 在虚拟输出时通过 HidHide 自动隐藏实体手柄，避免游戏双输入？"))
                return;
        }
        app.SetManage(!app.Manage);
    }

    async Task OnInlineOverclockClickedAsync()
    {
        if (ocToggleBusy || app.Busy || App.Testing) return;
        if (!VirtualSense.Elevated)
        {
            app.OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
            return;
        }
        bool turningOn = lastOc?.FilterEnabled != true;
        if (!await app.ConfirmAsync(XamlRoot, RequestedTheme,
            turningOn ? "开启 USB 1000Hz 超频" : "恢复默认 250Hz",
            turningOn
                ? "为标准 DualSense 开启微软签名 HIDUSBF NoPatch 1000Hz（免关内存完整性），手柄 USB 会短暂重连约 1 秒。继续？"
                : "移除 DualSense 1000Hz 滤镜并恢复原生 250Hz？"))
            return;

        ocToggleBusy = true;
        hwRateBtn.IsEnabled = false;
        hwText.Text = "USB · 切换中…";
        try
        {
            string msg = await Task.Run(() => turningOn
                ? Overclock.Enable1000Hz(() => app.engine?.SuspendForRestart(1200))
                : Overclock.RestoreDefault(() => app.engine?.SuspendForRestart(1200)));
            nextOcCheckTick = 0;
            RefreshOverclockHealthAsync();
            app.NotifyHud(turningOn ? "USB 1000Hz 已开启" : "已恢复默认 250Hz", msg, durationMs: 2200);
        }
        catch (Exception ex)
        {
            await app.ShowMessageAsync(XamlRoot, RequestedTheme, "操作未完成", ex.Message);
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
        catch (Exception ex) { SetDirectTempStatus("振动测试失败：" + ex.Message, 3800); }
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
        SetDirectTempStatus("正在试听扬声器…", 2800);
        try
        {
            string msg = await Task.Run(AudioGuard.PlaySpeakerChime);
            SetDirectTempStatus(msg, 2800);
        }
        catch (Exception ex) { SetDirectTempStatus("试听失败：" + ex.Message, 3500); }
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
        if (checkingAudio || App.Testing) return;
        checkingAudio = true;
        int seq = ++audioCheckSeq;
        long devGen = app.CurrentStatusSnapshot.DeviceGeneration;
        try
        {
            var result = await Task.Run(AudioGuard.Inspect);
            if (seq != audioCheckSeq) return;
            if (!force && devGen != app.CurrentStatusSnapshot.DeviceGeneration) return;
            lastAudio = result;
            lastAudioDeviceGen = devGen;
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
        catch { }
        finally { checkingAudio = false; }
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

        if (lastAudio.InspectFailed)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = "无法读取声音设置";
            SetDirectActionMode(iconOnly: false, "重试", "重新检测", accent: false);
        }
        else if (lastAudio.RenderState == EndpointState.Ambiguous)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = "检测到多个手柄扬声器";
            SetDirectActionMode(iconOnly: false, "请只连一只", "请只连一只", accent: false);
        }
        else if (lastAudio.RenderState != EndpointState.Unique)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.MutedGray);
            ch4Text.Text = "未找到手柄扬声器";
            SetDirectActionMode(iconOnly: false, "声音设置", "声音设置", accent: false);
        }
        else if (!lastAudio.Quadraphonic)
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = lastAudio.Channels == 2 ? "当前为双声道" : $"当前 {lastAudio.Channels} 声道（需设四声道）";
            SetDirectActionMode(iconOnly: false, "设四声道 ↗", "设四声道", accent: true);
        }
        else if (lastAudio.RenderMuted || (lastAudio.VolumeValid && lastAudio.VolumePercent == 0))
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.AmberWarn);
            ch4Text.Text = lastAudio.RenderMuted ? "手柄扬声器已静音" : "手柄音量为 0%";
            SetDirectActionMode(iconOnly: true, "\uE877", "振动测试", accent: false);
        }
        else
        {
            ch4Dot.Background = new SolidColorBrush(ProtocolTheme.XInput);
            ch4Text.Text = lastAudio.ChannelMask == 0u ? "检测到 4 声道" : "四声道已就绪";
            SetDirectActionMode(iconOnly: true, "\uE877", "振动测试", accent: false);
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
        string tip = isBt && !unique ? "蓝牙不支持手柄麦"
            : ambiguous ? "多个麦克风"
            : !unique ? "未检测到麦克风"
            : muted ? "取消静音"
            : "静音麦克风";

        foreach (var (btn, icon) in new[] { (virtualMicBtn, virtualMicIcon), (directMicBtn, directMicIcon), (kbdMicBtn, kbdMicIcon) })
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

        lastVisualKey = default;
        lastTelemetryKey = default;
        ApplyAudioHealth();
        ApplyMicButtons();
    }

    internal void Sync()
    {
        syncing = true;
        var p = Edited;
        var mode = CommittedMode;
        if (mode != OutputMode.Direct) lastVirtualMode = mode;

        profileNameText.Text = p.Title;
        profileAutoTag.Text = app.Config.Auto ? "自动" : "手动";

        RumbleSlider.Value = p.Rumble;
        rumbleVal.Text = p.Rumble + "%";

        virtualSpeakerSlider.Value = p.Speaker;
        virtualSpeakerVal.Text = p.Speaker < 0 ? "跟随" : p.Speaker + "%";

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
            directSpeakerVal.Text = "跟随";
        }
        UpdateDirectFollowStyle();

        string dialTag = p.TouchDial switch
        {
            TouchDialMode.Full => " · 整块转盘",
            TouchDialMode.Left => " · 左转盘",
            TouchDialMode.Right => " · 右转盘",
            _ => ""
        };
        touchStatusText.Text = p.TouchMouse ? $"触控板鼠标 · 开（{p.TouchSensitivity}%{dialTag}）" : "触控板鼠标 · 关";

        int modKeys = CountVirtualModifiedKeys(p);
        mappingBtnText.Text = modKeys > 0 ? $"按键与摇杆 · {modKeys} 改" : "按键与摇杆配置";

        static string StickShort(StickKeyboardMode m) => m switch
        {
            StickKeyboardMode.Wasd => "WASD",
            StickKeyboardMode.Arrows => "方向",
            StickKeyboardMode.MouseMove => "鼠标",
            StickKeyboardMode.MouseScroll => "滚轮",
            StickKeyboardMode.WheelDial => "iPod转盘",
            _ => "关"
        };
        if (p.KeyboardLeftStick != StickKeyboardMode.Off || p.KeyboardRightStick != StickKeyboardMode.Off)
            kbdTriggerInfo.Text = $"左: {StickShort(p.KeyboardLeftStick)} · 右: {StickShort(p.KeyboardRightStick)}";
        else
            kbdTriggerInfo.Text = $"扳机死区 · {p.Trigger}%";
        int boundKeys = CountKeyboardBoundKeys(p);
        kbdMapBtnText.Text = boundKeys > 0 ? $"键鼠映射 · {boundKeys} 键" : "键鼠映射配置";
        kbdPresetBtn.Style = (Style)Application.Current.Resources[!p.HasAnyKeyboardControl ? "AccentButtonStyle" : "SubtleButtonStyle"];

        pauseIcon.Glyph = app.Paused ? "\uE768" : "\uE769";
        ToolTipService.SetToolTip(pauseButton, app.Paused ? "继续" : "暂停");

        bool isVirtual = mode is not (OutputMode.Direct or OutputMode.Keyboard);
        virtualSection.Visibility = isVirtual ? Visibility.Visible : Visibility.Collapsed;
        directSection.Visibility = mode == OutputMode.Direct ? Visibility.Visible : Visibility.Collapsed;
        keyboardSection.Visibility = mode == OutputMode.Keyboard ? Visibility.Visible : Visibility.Collapsed;

        ApplyMicButtons();
        lastTelemetryKey = default;
        lastStatusKey = default;
        syncing = false;
        UpdateWindowTargetSize();
    }

    (string Model, OutputMode OrbMode, OutputMode Committed, bool Paused, bool Waiting, bool Direct, bool Dark, GlassLevel Glass, Color Accent)? lastVisualKey;
    (string Rate, bool CanOc, bool OcOn, bool OcBusy, bool Paused, bool Connected, bool ShowHid, bool Managed, bool ManageOn, string Model, OutputMode OrbMode, bool Dark, int Bat, bool Chg, Color Accent)? lastTelemetryKey;
    (bool Previewing, bool EditingOther, string ActiveTitle, string EditedTitle, string Message, bool Problem, bool BtNoUsb, bool CanRumble)? lastStatusKey;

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

        OutputReady = !paused && connected && !s.Released && s.Raw != null && s.Mode != OutputMode.Direct && s.Note != "键盘 · 等待前台";

        int bat = !paused && connected ? s.EffectiveBattery : -1;
        bool chg = !paused && connected && s.EffectiveCharging;
        Orb.Update(model, orbMode, paused, waiting, isDirectOrb, bat, chg, !paused && committed is not (OutputMode.Direct or OutputMode.Keyboard) && s.Managed, dark);

        var modes = ProtocolTheme.ModesFor(model, orbMode);
        if (!ReferenceEquals(modes, activeModes)) RebuildProtocolRail(modes);

        var visualKey = (model, orbMode, committed, paused, waiting, isDirectOrb, dark, glassLevel, accentColor);
        if (lastVisualKey != visualKey)
        {
            lastVisualKey = visualKey;
            bloomLayer.Background = GlassBackdrop.ThemeAmbientBloom(accentColor, dark, paused || waiting);
            profileSwatch.Update(committed, model, dark);

            for (int i = 0; i < activeModes.Length; i++)
            {
                var m = activeModes[i];
                bool selected = !paused && orbMode == m;
                var c = m == OutputMode.Direct
                    ? ProtocolTheme.InputColor(model, false, false, dark)
                    : ProtocolTheme.OutputColor(m, model, false, false, dark);
                railSwatches[i].Update(m, model, dark);
                railRings[i].BorderBrush = selected
                    ? new SolidColorBrush(ProtocolTheme.WithAlpha(c, 228))
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                railLabels[i].FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                if (selected)
                    railLabels[i].Foreground = new SolidColorBrush(ProtocolTheme.OutputTextColor(m, model, false, false, dark));
                else
                    railLabels[i].ClearValue(TextBlock.ForegroundProperty);
                railButtons[i].Opacity = selected ? 1.0 : 0.72;
            }
        }

        // ---- Unified Frameless USB Hz + 1000Hz Overclock Telemetry (dirty-gated to avoid 40ms UI churn) ----
        bool isBt = s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth;
        bool isEdge = ProtocolTheme.IsEdge(model);
        string linkLabel = isBt ? "蓝牙" : "USB";
        string rateText;
        if (ocToggleBusy)
            rateText = "USB · 切换中…";
        else if (paused)
            rateText = "已暂停";
        else if (!connected)
            rateText = "扫描 USB / 蓝牙…";
        else if (s.Raw != null)
            rateText = s.Rate > 0 ? $"{linkLabel} · {s.Rate} Hz" : $"{linkLabel} · 测量中";
        else if (s.Released)
        {
            if (s.PassiveFresh && s.Rate > 0) rateText = $"{linkLabel} · {s.Rate} Hz";
            else if (s.PassiveMeasuring) rateText = $"{linkLabel} · 测量中";
            else if (s.PassiveUnavailable) rateText = $"{linkLabel} · 速率不可用";
            else rateText = $"{linkLabel} · 等待输入";
        }
        else
            rateText = $"{linkLabel} · 连接中";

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

                ToolTipService.SetToolTip(hwRateBtn, ocOn ? "恢复 250Hz" : "开启 1000Hz");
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
                shieldText.Text = s.Managed ? "已隐藏实体手柄" : app.Manage ? "正在隐藏…" : "未隐藏";
                shieldPill.Style = (Style)Application.Current.Resources[s.Managed ? "AccentButtonStyle" : "SubtleButtonStyle"];
            }

            readoutIn.Text = !connected ? "等待手柄" : model;
            readoutOut.Text = paused ? "已暂停" : ProtocolTheme.OutputFullName(orbMode);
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
            : needDs5Admin ? $"{ProtocolTheme.OutputFullName(committed)} 需要管理员权限与 HIDMaestro 驱动。"
            : "";

        var statusKey = (app.PreviewingProfile, editingOther, app.active?.Title ?? "", Edited.Title, message, problem, btNoUsbAudio, canRumble);
        if (lastStatusKey != statusKey)
        {
            lastStatusKey = statusKey;
            if (app.PreviewingProfile)
            {
                previewStatusText.Text = $"正在试玩「{Edited.Title}」";
                inlinePreviewBtn.Content = "停止";
                inlinePreviewBtn.Visibility = Visibility.Visible;
                previewStatusLine.Visibility = Visibility.Visible;
            }
            else if (editingOther)
            {
                previewStatusText.Text = $"编辑中 · 当前生效：{app.active!.Title}";
                inlinePreviewBtn.Content = "试玩";
                inlinePreviewBtn.Visibility = Visibility.Visible;
                previewStatusLine.Visibility = Visibility.Visible;
            }
            else
            {
                inlinePreviewBtn.Visibility = Visibility.Collapsed;
                previewStatusLine.Visibility = Visibility.Collapsed;
            }

            directUsbPanel.Visibility = btNoUsbAudio ? Visibility.Collapsed : Visibility.Visible;
            directBtOnlyText.Visibility = btNoUsbAudio ? Visibility.Visible : Visibility.Collapsed;
            rumbleTestBtn.IsEnabled = canRumble;

            if (message != "")
            {
                var warnBrush = new SolidColorBrush(dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
                noticeBadgeIcon.Foreground = warnBrush;
                noticeBadgeLabel.Foreground = warnBrush;
                noticeBadgeLabel.Text = needDs5Admin ? "需管理员权限"
                    : message.Contains("HidHide", StringComparison.OrdinalIgnoreCase) || message.Contains("驱动") ? "驱动提示"
                    : message.Contains("保存") ? "保存失败"
                    : "状态提示";
                noticeFlyoutBody.Text = message;
                if (needDs5Admin || message.Contains("HidHide", StringComparison.OrdinalIgnoreCase) || message.Contains("驱动") || message.Contains("ViGEm", StringComparison.OrdinalIgnoreCase))
                {
                    noticeActionBtn.Content = "打开驱动设置";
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

        // Invalidate cached audio health when controller device generation changes!
        if (lastAudioDeviceGen != s.DeviceGeneration)
        {
            lastAudioDeviceGen = s.DeviceGeneration;
            lastAudio = new(false, false, false, 0, 0, false, 0, false, false, false, false, "");
            nextAudioCheckTick = 0;
            nextOcCheckTick = 0;
            ApplyAudioHealth();
            ApplyMicButtons();
        }

        bool needAudioRefresh = app.Coordinator?.IsPrimaryVisible == true && connected && !isBt &&
            (committed == OutputMode.Direct ||
             (lastAudio.RenderState == EndpointState.Missing && lastAudio.CaptureState == EndpointState.Missing));
        if (needAudioRefresh && Environment.TickCount64 >= nextAudioCheckTick)
        {
            nextAudioCheckTick = Environment.TickCount64 + 6000;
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
