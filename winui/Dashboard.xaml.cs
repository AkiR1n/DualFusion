using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;

namespace DualFusion;

// Reusable 448x552 Companion Acrylic Popout Host owned by the Primary Tray Popover.
// Serves Per-Game Auto-Profiles, Button & Stick Mapping, Advanced Feel, Keyboard Mapping,
// Software Settings (General / Drivers + 1000Hz Overclock / Appearance & About), and Operation Log.
public sealed partial class Dashboard : UserControl
{
    readonly App app;
    readonly Window window;
    internal readonly GlassBackdrop backdrop;
    readonly bool editor = true;

    bool syncing;
    bool navigating;
    bool? edgeKeysExpanded;
    string lastModel = "";
    InputPreview? embeddedLog;
    internal TelemetryView? Telemetry;
    internal BtDebugView? BtDebug;
    int telemetryTabIndex;

    internal void SelectTelemetryTab(int idx)
    {
        telemetryTabIndex = Math.Clamp(idx, 0, 2);
        if (Route == CompanionRoute.Telemetry)
        {
            navigating = true;
            TelemetryTabs.SelectedItem = TelemetryTabs.Items[telemetryTabIndex];
            navigating = false;
            BuildEditor(force: true);
        }
    }

    internal CompanionRoute Route { get; private set; } = CompanionRoute.None;
    internal bool EditorPending { get; private set; }
    internal Slider? motor;
    internal bool OutputReady { get; private set; }

    internal double SettingsScrollableHeight
    {
        get { Scroll.UpdateLayout(); return Scroll.ScrollableHeight; }
    }

    internal int Tab => Route switch
    {
        CompanionRoute.Mapping or CompanionRoute.KeyboardMapping => 0,
        CompanionRoute.Axes => 1,
        CompanionRoute.Feel => 2,
        CompanionRoute.SettingsDrivers => 4,
        CompanionRoute.SettingsAppearance => 5,
        CompanionRoute.SettingsAbout => 6,
        CompanionRoute.SettingsGeneral => 7,
        CompanionRoute.SettingsDebug or CompanionRoute.Log => 8,
        CompanionRoute.Telemetry => 9,
        CompanionRoute.BtDebug => 10,
        _ => 0
    };

    Profile Edited => app.Edited;
    string CurrentModelName => !string.IsNullOrEmpty(app.engine?.Current.Model) ? app.engine.Current.Model : lastModel;

    internal Dashboard(App owner, Window host)
    {
        app = owner;
        window = host;
        InitializeComponent();

        backdrop = new GlassBackdrop(window, GlassRole.Flyout, true, app.Look.Glass);

        BackBtn.Click += async (_, _) =>
        {
            if (app.Coordinator.GoBack()) return;
            await CloseWithDraftGuardAsync();
        };
        CloseBtn.Click += async (_, _) => await CloseWithDraftGuardAsync();

        MappingTabs.SelectionChanged += (_, _) =>
        {
            if (navigating) return;
            int idx = MappingTabs.Items.IndexOf(MappingTabs.SelectedItem);
            var next = idx == 1 ? CompanionRoute.Axes : CompanionRoute.Mapping;
            if (next != Route) ShowRoute(next);
        };
        KeyboardTabs.SelectionChanged += (_, _) =>
        {
            if (navigating) return;
            int idx = KeyboardTabs.Items.IndexOf(KeyboardTabs.SelectedItem);
            var next = idx == 1 ? CompanionRoute.Axes : CompanionRoute.KeyboardMapping;
            if (next != Route) ShowRoute(next);
        };
        TelemetryTabs.SelectionChanged += (_, _) =>
        {
            if (navigating) return;
            int idx = TelemetryTabs.Items.IndexOf(TelemetryTabs.SelectedItem);
            if (idx >= 0 && idx != telemetryTabIndex)
            {
                telemetryTabIndex = idx;
                if (Route == CompanionRoute.Telemetry) BuildEditor(force: true);
            }
        };
        SettingsTabs.SelectionChanged += (_, _) =>
        {
            if (navigating) return;
            int idx = SettingsTabs.Items.IndexOf(SettingsTabs.SelectedItem);
            var next = idx switch
            {
                1 => CompanionRoute.SettingsAppearance,
                2 => CompanionRoute.SettingsDrivers,
                3 => CompanionRoute.SettingsDebug,
                4 => CompanionRoute.SettingsAbout,
                _ => CompanionRoute.SettingsGeneral
            };
            if (next != Route) ShowRoute(next);
        };

        Bind.Click += async (_, _) => await Guard(Pick);
        Reset.Click += async (_, _) => await Guard(ResetCurrentProfileAsync);
        SaveDraftBtn.Click += (_, _) => app.SaveDraft();
        DiscardDraftBtn.Click += (_, _) => app.DiscardDraft();
        Import.Click += async (_, _) => await Guard(ImportAllAsync);
        Export.Click += async (_, _) => await Guard(ExportAllAsync);

        KeyDown += async (_, e) =>
        {
            if (e.Key == VirtualKey.S && !app.Busy &&
                Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                if (app.Draft.IsDirty) app.SaveDraft();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Escape && !app.Busy)
            {
                e.Handled = true;
                await CloseWithDraftGuardAsync();
            }
        };

        Loaded += (_, _) =>
        {
            Rise(Root);
        };
        ApplyStaticLanguage();
    }

    internal void ApplyStaticLanguage()
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BackBtn, L.T("关闭弹出面板", "Close panel"));
        ToolTipService.SetToolTip(BackBtn, L.T("关闭弹出面板 (Alt + ← / Esc)", "Close panel (Alt + ← / Esc)"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloseBtn, L.T("收起面板", "Close panel"));
        ToolTipService.SetToolTip(CloseBtn, L.T("收起弹出面板", "Close panel"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MappingTabs, L.T("配置分类", "Mapping categories"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(KeyboardTabs, L.T("键盘配置分类", "Keyboard categories"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TelemetryTabs, L.T("硬件测试", "Hardware Test"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SettingsTabs, L.T("软件设置", "Settings"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Scroll, L.T("弹出配置内容", "Configuration content"));
        TabMapButtons.Text = L.T("按键映射", "Buttons");
        TabMapAxes.Text = L.T("摇杆与曲线", "Sticks & Curves");
        TabKbdMap.Text = L.T("键鼠映射", "Key & Mouse");
        TabKbdTrig.Text = L.T("扳机预览", "Triggers");
        TabTelSticks.Text = L.T("摇杆与扳机", "Sticks & Triggers");
        TabTelLink.Text = L.T("回报率与链路", "Polling & Link");
        TabTelInputs.Text = L.T("按键与触控", "Buttons & Touch");
        TabSetGeneral.Text = L.T("通用", "General");
        TabSetAppearance.Text = L.T("外观", "Appearance");
        TabSetDrivers.Text = L.T("驱动", "Drivers");
        TabSetDebug.Text = L.T("调试", "Debug");
        TabSetAbout.Text = L.T("关于", "About");
        Import.Content = L.T("导入全部", "Import All");
        Export.Content = L.T("导出全部", "Export All");
        Reset.Content = L.T("恢复默认", "Reset");
        DiscardDraftBtn.Content = L.T("取消", "Cancel");
        SaveDraftBtn.Content = L.T("保存", "Save");
        BindText.Text = L.T("绑定新游戏", "Bind Game");
    }

    internal void ApplyLanguage()
    {
        window.Title = L.T("DualFusion · 配置", "DualFusion · Settings");
        ApplyStaticLanguage();
        lastComponents = null;
        Heading();
        if (Route != CompanionRoute.None)
        {
            BuildEditor();
            RefreshDraftFooter();
        }
        embeddedLog?.ApplyLanguage();
    }

    async Task CloseWithDraftGuardAsync()
    {
        if (app.Busy) return;
        if (Route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping && app.Draft.IsDirty)
        {
            var choice = await app.ConfirmThreeWayAsync(
                XamlRoot,
                RequestedTheme,
                L.T("有未保存的方案更改", "Unsaved Profile Changes"),
                L.F("「{0}」有 {1} 项未保存修改，关闭前要怎么处理？", "“{0}” has {1} unsaved change(s). What would you like to do?", Edited.Title, app.Draft.DirtyCount));
            if (choice == App.ThreeWayChoice.Cancel) return;
            if (choice == App.ThreeWayChoice.Save && !app.SaveDraft()) return;
            if (choice == App.ThreeWayChoice.Discard) app.DiscardDraft();
        }
        app.Coordinator.CloseCompanion();
    }

    async Task SelectProfileWithGuardAsync(int idx)
    {
        if (idx == app.index || app.Busy) return;
        if (app.Draft.IsDirty)
        {
            var choice = await app.ConfirmThreeWayAsync(
                XamlRoot,
                RequestedTheme,
                L.T("切换方案前有未保存更改", "Unsaved Changes Before Switching"),
                L.F("当前方案「{0}」有 {1} 项未保存修改。", "Current profile “{0}” has {1} unsaved change(s).", Edited.Title, app.Draft.DirtyCount));
            if (choice == App.ThreeWayChoice.Cancel) return;
            if (choice == App.ThreeWayChoice.Save && !app.SaveDraft()) return;
            if (choice == App.ThreeWayChoice.Discard) app.DiscardDraft();
        }
        app.Select(idx);
        if (Route == CompanionRoute.Profiles) BuildEditor();
    }

    internal void MarkDraftDirty()
    {
        RefreshDraftFooter();
    }

    internal void RefreshDraftFooter()
    {
        bool isEditor = Route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping;
        if (!isEditor) return;
        int dirtyCount = app.Draft.Matches(Edited) ? app.Draft.DirtyCount : 0;
        bool hasDraft = dirtyCount > 0;
        Saved.Text = hasDraft ? L.F("{0} · {1} 项未保存", "{0} · {1} unsaved", Edited.Title, dirtyCount) : L.T("已保存", "Saved");
        SaveDraftBtn.Visibility = hasDraft ? Visibility.Visible : Visibility.Collapsed;
        SaveDraftBtn.IsEnabled = hasDraft;
        DiscardDraftBtn.Visibility = hasDraft ? Visibility.Visible : Visibility.Collapsed;
        Reset.Visibility = hasDraft ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void WarmUpTemplates()
    {
        if (Route != CompanionRoute.None || Page.Children.Count > 0) return;
        // Inflate WinUI 3 ToggleSwitch, PageComboBox, and Button templates once while off-screen
        // so the very first visible click on Settings / Mapping / Profiles renders in ~15 ms.
        Page.Children.Add(new StackPanel
        {
            Opacity = 0,
            IsHitTestVisible = false,
            Children =
            {
                new ToggleSwitch { OnContent = "", OffContent = "" },
                new PageComboBox { ItemsSource = new[] { "A" }, SelectedIndex = 0 },
                new Button { Content = "W" }
            }
        });
    }

    internal void ClearWarmUpTemplates()
    {
        if (Route != CompanionRoute.None) return;
        Page.Children.Clear();
    }

    internal void PrepareEditor()
    {
        if (EditorPending) BuildEditor();
    }

    internal void ShowRoute(CompanionRoute route)
    {
        if (route != CompanionRoute.Feel)
            app.CancelXboxImpulseDebugTest();
        if (route == CompanionRoute.None)
        {
            FlushPendingTriggerCommit();
            Route = CompanionRoute.None;
            TearDownEmbeddedLog();
            Page.Children.Clear();
            TelemetryFooterActions.Children.Clear();
            Telemetry = null;
            BtDebug = null;
            AxisView = null;
            MappingTiles = null;
            SwipeToggle = null;
            PlayerLedBatteryToggle = null;
            OverrideNativeTriggersToggle = null;
            FeelLightingRowCountForSmoke = 0;
            lastComponents = null;
            EditorPending = true;
            return;
        }

        if (route == CompanionRoute.Log) route = CompanionRoute.SettingsDebug;

        navigating = true;
        Route = route;

        var editedMode = app.ModeOf(Edited);
        bool isMappingPair = (route is CompanionRoute.Mapping or CompanionRoute.Axes) && editedMode != OutputMode.Keyboard;
        bool isKbdPair = route == CompanionRoute.KeyboardMapping || (route == CompanionRoute.Axes && editedMode == OutputMode.Keyboard);
        bool isTelemetry = route == CompanionRoute.Telemetry;
        bool isSettings = route is CompanionRoute.SettingsGeneral or CompanionRoute.SettingsAppearance
            or CompanionRoute.SettingsDrivers or CompanionRoute.SettingsDebug or CompanionRoute.SettingsAbout;
        bool isProfiles = route == CompanionRoute.Profiles;
        bool isDebug = route == CompanionRoute.SettingsDebug;

        SelectorRow.Visibility = isMappingPair || isKbdPair || isTelemetry || isSettings ? Visibility.Visible : Visibility.Collapsed;
        MappingTabs.Visibility = isMappingPair ? Visibility.Visible : Visibility.Collapsed;
        KeyboardTabs.Visibility = isKbdPair ? Visibility.Visible : Visibility.Collapsed;
        TelemetryTabs.Visibility = isTelemetry ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabs.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;

        if (isMappingPair)
            MappingTabs.SelectedItem = MappingTabs.Items[route == CompanionRoute.Axes ? 1 : 0];
        else if (isKbdPair)
            KeyboardTabs.SelectedItem = KeyboardTabs.Items[route == CompanionRoute.Axes ? 1 : 0];
        else if (isTelemetry)
            TelemetryTabs.SelectedItem = TelemetryTabs.Items[Math.Clamp(telemetryTabIndex, 0, 2)];
        else if (isSettings)
            SettingsTabs.SelectedItem = SettingsTabs.Items[route switch
            {
                CompanionRoute.SettingsAppearance => 1,
                CompanionRoute.SettingsDrivers => 2,
                CompanionRoute.SettingsDebug => 3,
                CompanionRoute.SettingsAbout => 4,
                _ => 0
            }];

        Scroll.Visibility = isDebug ? Visibility.Collapsed : Visibility.Visible;
        LogHost.Visibility = isDebug ? Visibility.Visible : Visibility.Collapsed;
        Page.Margin = isSettings || isTelemetry || route == CompanionRoute.BtDebug ? new Thickness(0) : new Thickness(0, 0, 8, 0);
        Page.Spacing = isSettings ? 5 : (isTelemetry || route == CompanionRoute.BtDebug) ? 7 : 10;
        if (!isDebug) TearDownEmbeddedLog();

        bool showEditorFooter = route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping;
        CompanionActions.Visibility = isProfiles || showEditorFooter || isTelemetry ? Visibility.Visible : Visibility.Collapsed;
        ProfileFooterLeft.Visibility = Bind.Visibility = isProfiles ? Visibility.Visible : Visibility.Collapsed;
        Saved.Visibility = showEditorFooter ? Visibility.Visible : Visibility.Collapsed;
        TelemetryFooterText.Visibility = TelemetryFooterActions.Visibility = isTelemetry ? Visibility.Visible : Visibility.Collapsed;
        if (!showEditorFooter)
        {
            Reset.Visibility = Visibility.Collapsed;
            SaveDraftBtn.Visibility = Visibility.Collapsed;
            DiscardDraftBtn.Visibility = Visibility.Collapsed;
        }

        navigating = false;
        Heading();
        BuildEditor(force: true);
        if (showEditorFooter) RefreshDraftFooter();
    }

    internal void Navigate(int tab)
    {
        var route = tab switch
        {
            0 => app.ModeOf(Edited) == OutputMode.Keyboard ? CompanionRoute.KeyboardMapping : CompanionRoute.Mapping,
            1 => CompanionRoute.Axes,
            2 => CompanionRoute.Feel,
            4 => CompanionRoute.SettingsDrivers,
            5 => CompanionRoute.SettingsAppearance,
            6 => CompanionRoute.SettingsAbout,
            7 => CompanionRoute.SettingsGeneral,
            8 => CompanionRoute.SettingsDebug,
            _ => CompanionRoute.Mapping
        };
        ShowRoute(route);
    }

    void Heading()
    {
        RouteTitle.Text = Route switch
        {
            CompanionRoute.Profiles => L.T("自动方案与游戏绑定", "Game Profiles"),
            CompanionRoute.Mapping or CompanionRoute.Axes => app.ModeOf(Edited) == OutputMode.Keyboard ? L.T("键鼠映射与扳机", "Keyboard & Mouse") : L.T("按键与摇杆配置", "Buttons & Sticks"),
            CompanionRoute.Feel => L.T("高级手感与反馈", "Feel, Touchpad & Gyro"),
            CompanionRoute.KeyboardMapping => L.T("键鼠映射配置", "Keyboard & Mouse"),
            CompanionRoute.Telemetry => L.T("硬件测试", "Hardware Test"),
            CompanionRoute.BtDebug => L.T("蓝牙调试", "Bluetooth Debug"),
            CompanionRoute.SettingsGeneral or CompanionRoute.SettingsAppearance
                or CompanionRoute.SettingsDrivers or CompanionRoute.SettingsDebug
                or CompanionRoute.SettingsAbout or CompanionRoute.Log => L.T("软件设置", "Settings"),
            _ => "DualFusion"
        };

        RouteSubtitle.Text = Route switch
        {
            CompanionRoute.Profiles => L.F("{0} 个方案 · {1}", "{0} profile(s) · {1}", app.Config.Profiles.Count, app.Config.Auto ? L.T("自动切换已开", "Auto-switch on") : L.T("自动切换已关", "Auto-switch off")),
            CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping
                => $"{Edited.Title} · {ProtocolTheme.OutputFullName(app.ModeOf(Edited))}",
            CompanionRoute.Telemetry => string.IsNullOrEmpty(CurrentModelName)
                ? L.T("摇杆、扳机、链路与按键实时检测", "Sticks, triggers, link & button tests")
                : L.F("{0} · 摇杆、扳机、链路与按键实时检测", "{0} · Sticks, triggers, link & button tests", CurrentModelName),
            CompanionRoute.BtDebug => L.T("无线全功能链路状态、实时电平与硬件自检", "Wireless full-feature link, live levels & self-tests"),
            CompanionRoute.SettingsGeneral => L.T("启动、语言、轮盘、权限与快捷键", "Startup, language, radial, admin & hotkeys"),
            CompanionRoute.SettingsAppearance => L.T("主题、玻璃透度与浮窗位置", "Theme, glass translucency & overlays"),
            CompanionRoute.SettingsDrivers => L.T("驱动状态、1000Hz 与隐藏手柄", "Drivers, 1000Hz overclock & HidHide"),
            CompanionRoute.SettingsDebug or CompanionRoute.Log => L.T("操作日志、实时诊断与调试包", "Input log, diagnostics & debug report"),
            CompanionRoute.SettingsAbout => $"DualFusion · v{DebugReport.Version}",
            _ => ""
        };
        RouteSubtitle.Visibility = string.IsNullOrEmpty(RouteSubtitle.Text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void MountEmbeddedLog()
    {
        BuildDebugPage();
    }

    (bool Warn, bool Dark)? lastDiagWarnKey;
    (string Note, string Name, string Title, string Warn, string Audio)? lastDiagTextKey;
    (byte LX, byte LY, byte RX, byte RY, byte LT, byte RT, int Btn, bool IsVirtual)? lastReadingsKey;
    bool? lastReadingsLive;
    bool? lastReadingsReleased;

    void TearDownEmbeddedLog()
    {
        if (embeddedLog != null)
        {
            LogHost.Children.Clear();
            embeddedLog = null;
        }
        DebugExport = null;
        diag = null;
        diagDetail = null;
        readings = null;
        readSticks = null;
        readTriggers = null;
        readButtons = null;
        readingsGrid = null;
        lastDiagWarnKey = null;
        lastDiagTextKey = null;
        lastReadingsKey = null;
        lastReadingsLive = null;
        lastReadingsReleased = null;
    }

    // ---- Per-Game Auto-Switch Profiles Popout Route (Streamlined) ----
    void ProfilesPage()
    {
        bool isDark = ActualTheme == ElementTheme.Dark;
        string model = CurrentModelName;

        var topCard = new StackPanel { Spacing = 8 };
        var autoToggle = new ToggleSwitch
        {
            IsOn = app.Config.Auto,
            OffContent = "",
            OnContent = "",
            MinWidth = 0,
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        Describe(autoToggle, L.T("按前台游戏自动切换", "Auto-switch by foreground game"));
        autoToggle.Toggled += (_, _) =>
        {
            if (syncing || app.Config.Auto == autoToggle.IsOn) return;
            app.Config.Auto = autoToggle.IsOn;
            app.Change();
            Heading();
        };
        SwitchRow(topCard, L.T("按前台游戏自动切换", "Auto-switch by foreground game"), autoToggle);

        string capturedRecent = app.Recent;
        bool unboundRecent = !string.IsNullOrEmpty(capturedRecent) &&
            !app.Config.Profiles.Any(p => p.Exe.Equals(capturedRecent, StringComparison.OrdinalIgnoreCase));
        if (unboundRecent)
        {
            var quickRow = new Grid { ColumnSpacing = 8 };
            quickRow.ColumnDefinitions.Add(new());
            quickRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var recentLabel = new TextBlock
            {
                Text = Path.GetFileName(capturedRecent),
                FontSize = 12,
                Opacity = 0.78,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTipService.SetToolTip(recentLabel, capturedRecent);
            quickRow.Children.Add(recentLabel);
            var quickBtn = new Button { Content = L.T("+ 绑定", "+ Bind"), Height = 26, Padding = new(10, 0, 10, 0), CornerRadius = new(4), FontSize = 11.5 };
            ToolTipService.SetToolTip(quickBtn, L.T("为最近前台游戏创建自动方案", "Create auto profile for recent foreground app"));
            quickBtn.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(capturedRecent) || !capturedRecent.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
                int idx = app.Config.Bind(capturedRecent);
                app.Reload(idx);
                app.Change();
                BuildEditor();
                var boundProfile = app.Config.Profiles[idx];
                var boundMode = app.ModeOf(boundProfile);
                app.NotifyHud(L.F("已绑定「{0}」", "Bound “{0}”", boundProfile.Title), ProtocolTheme.OutputFullName(boundMode), modeOverride: boundMode);
            };
            Grid.SetColumn(quickBtn, 1);
            quickRow.Children.Add(quickBtn);
            topCard.Children.Add(quickRow);
        }

        Page.Children.Add(new Border
        {
            Style = (Style)Resources["Card"],
            Padding = new Thickness(12, 9, 12, 9),
            Background = GlassBackdrop.CardFill(isDark, app.Look.Glass),
            BorderBrush = GlassBackdrop.CardStroke(isDark),
            Child = topCard
        });

        for (int i = 0; i < app.Config.Profiles.Count; i++)
        {
            int idx = i;
            var p = app.Config.Profiles[i];
            bool selected = idx == app.index;
            bool isLive = p == app.active;
            bool isPreviewing = selected && app.PreviewingProfile;
            var effMode = app.ModeOf(p);
            var modeColor = ProtocolTheme.OutputColor(effMode, model, false, false);

            var iconImg = idx > 0 ? ExeIcon.Get(p.Exe, large: true) : null;
            FrameworkElement iconEl = iconImg != null
                ? new Image { Source = iconImg, Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center }
                : new FontIcon { Glyph = idx == 0 ? "\uE774" : "\uE7FC", FontFamily = GlassBackdrop.IconFont, FontSize = 16, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center };

            var iconBox = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(7),
                Background = GlassBackdrop.CardFill(isDark, app.Look.Glass),
                Child = iconEl
            };

            var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            nameLine.Children.Add(new TextBlock
            {
                Text = p.Title,
                FontSize = 13,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 185,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (isPreviewing || isLive)
            {
                string badgeText = isPreviewing ? L.T("试玩", "Preview") : L.T("生效", "Active");
                Color badgeColor = isPreviewing ? ProtocolTheme.XInput : modeColor;
                nameLine.Children.Add(new Border
                {
                    Padding = new Thickness(5, 1, 5, 1),
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(ProtocolTheme.WithAlpha(badgeColor, isDark ? (byte)48 : (byte)32)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = badgeText, FontSize = 10, FontWeight = FontWeights.SemiBold }
                });
            }

            var subLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            var swatch = new ProtocolSwatch(10, directBandWidth: 1.9, withGlint: false) { VerticalAlignment = VerticalAlignment.Center };
            swatch.Update(effMode, model, isDark);
            subLine.Children.Add(swatch);
            string modeLabel = p.BluetoothMode is { } btMode && btMode != p.Mode
                ? $"USB {ProtocolTheme.OutputShortName(p.Mode)} · {L.T("蓝牙", "BT")} {ProtocolTheme.OutputShortName(btMode)}"
                : ProtocolTheme.OutputShortName(p.Mode);
            string subInfo = idx == 0
                ? $"{modeLabel} · {L.T("默认", "Default")}"
                : $"{modeLabel} · {((p.WhileRunning ?? app.Config.KeepRunning) ? L.T("运行期间", "While running") : L.T("仅前台", "Foreground only"))}";
            subLine.Children.Add(new TextBlock { Text = subInfo, FontSize = 11.5, Opacity = 0.68, TextTrimming = TextTrimming.CharacterEllipsis });

            var textCol = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { nameLine, subLine } };

            var moreMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
            PopulateProfileRowMenu(moreMenu, idx);
            var moreBtn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = new FontIcon { Glyph = "\uE712", FontFamily = GlassBackdrop.IconFont, FontSize = 13 },
                Flyout = moreMenu
            };
            Describe(moreBtn, L.F("更多操作 · {0}", "More actions · {0}", p.Title));

            var rowGrid = new Grid { ColumnSpacing = 9 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition());
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.Children.Add(iconBox);
            Grid.SetColumn(textCol, 1);
            Grid.SetColumn(moreBtn, 2);
            rowGrid.Children.Add(textCol);
            rowGrid.Children.Add(moreBtn);

            var selectBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(9, 7, 7, 7),
                MinHeight = 48,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Background = selected
                    ? new SolidColorBrush(ProtocolTheme.WithAlpha(modeColor, isDark ? (byte)36 : (byte)22))
                    : GlassBackdrop.CardFill(isDark, app.Look.Glass),
                BorderBrush = selected
                    ? new SolidColorBrush(ProtocolTheme.WithAlpha(modeColor, 140))
                    : GlassBackdrop.CardStroke(isDark),
                Content = rowGrid
            };
            ToolTipService.SetToolTip(selectBtn, idx == 0 ? L.T("全局默认方案", "Global default profile") : $"{p.Title}\n{p.Exe}");
            selectBtn.Click += async (_, _) => await SelectProfileWithGuardAsync(idx);
            Page.Children.Add(selectBtn);
        }
    }

    void PopulateProfileRowMenu(MenuFlyout menu, int idx)
    {
        var p = app.Config.Profiles[idx];

        if (p != app.active || (idx == app.index && app.PreviewingProfile))
        {
            bool stopPreview = idx == app.index && app.PreviewingProfile;
            var previewItem = new MenuFlyoutItem
            {
                Text = stopPreview ? L.T("停止临时试玩", "Stop Preview") : L.T("临时试玩此方案", "Preview This Profile"),
                Icon = new FontIcon { Glyph = stopPreview ? "\uE71A" : "\uE768" }
            };
            previewItem.Click += (_, _) =>
            {
                if (app.index != idx) app.Select(idx);
                app.TogglePreviewProfile();
            };
            menu.Items.Add(previewItem);
        }

        var renameItem = new MenuFlyoutItem { Text = L.T("重命名方案…", "Rename Profile…"), Icon = new FontIcon { Glyph = "\uE70F" } };
        renameItem.Click += async (_, _) => await Guard(async () =>
        {
            if (app.index != idx) app.Select(idx);
            await RenameCurrent();
        });
        menu.Items.Add(renameItem);

        if (idx > 0)
        {
            bool keep = p.WhileRunning ?? app.Config.KeepRunning;
            var lifeSub = new MenuFlyoutSubItem { Text = L.T("生效时机", "Activation"), Icon = new FontIcon { Glyph = "\uE823" } };
            var fgOnly = new ToggleMenuFlyoutItem { Text = L.T("仅在前台时生效", "Only when focused"), IsChecked = !keep };
            var whileRun = new ToggleMenuFlyoutItem { Text = L.T("启动即生效，直到退出", "Active while running"), IsChecked = keep };
            fgOnly.Click += (_, _) => { p.WhileRunning = false; app.Change(); BuildEditor(); };
            whileRun.Click += (_, _) => { p.WhileRunning = true; app.Change(); BuildEditor(); };
            lifeSub.Items.Add(fgOnly);
            lifeSub.Items.Add(whileRun);
            menu.Items.Add(lifeSub);
        }

        if (app.Config.Profiles.Count > 1)
        {
            var copySub = new MenuFlyoutSubItem { Text = L.T("从其他方案复制参数", "Copy Settings From"), Icon = new FontIcon { Glyph = "\uE8C8" } };
            for (int j = 0; j < app.Config.Profiles.Count; j++)
            {
                if (j == idx) continue;
                var src = app.Config.Profiles[j];
                string srcModes = src.BluetoothMode is { } sbt && sbt != src.Mode
                    ? $"USB {ProtocolTheme.OutputShortName(src.Mode)} / {L.T("蓝牙", "BT")} {ProtocolTheme.OutputShortName(sbt)}"
                    : ProtocolTheme.OutputShortName(src.Mode);
                var item = new MenuFlyoutItem { Text = $"{src.Title} ({srcModes})" };
                item.Click += async (_, _) => await Guard(async () =>
                {
                    if (!await Confirm(L.T("复制参数", "Copy Settings"), L.F("将「{0}」的映射、摇杆、反馈与输出模式复制到「{1}」？", "Copy mappings, sticks, feedback, and output mode from “{0}” to “{1}”?", src.Title, p.Title))) return;
                    app.Config.Profiles[idx] = p.WithParametersFrom(src);
                    app.Reload(idx);
                    app.Change();
                });
                copySub.Items.Add(item);
            }
            menu.Items.Add(copySub);
        }

        var exportOne = new MenuFlyoutItem { Text = L.T("导出单个方案…", "Export Profile…"), Icon = new FontIcon { Glyph = "\uEDE1" } };
        exportOne.Click += async (_, _) => await Guard(async () =>
        {
            var picker = new FileSavePicker(window.AppWindow.Id) { SuggestedFileName = p.Title };
            picker.FileTypeChoices.Add(L.T("单方案配置", "Profile JSON"), new[] { ".json" });
            var file = await picker.PickSaveFileAsync();
            if (file != null) File.WriteAllText(file.Path, p.ToSingleJson());
        });
        menu.Items.Add(exportOne);

        var importOne = new MenuFlyoutItem { Text = L.T("导入覆盖此方案…", "Import Over Profile…"), Icon = new FontIcon { Glyph = "\uE8B5" } };
        importOne.Click += async (_, _) => await Guard(async () =>
        {
            var file = await Open(".json");
            if (file == null) return;
            var loaded = Profile.FromSingleJson(File.ReadAllText(file));
            if (!await Confirm(L.T("覆盖方案参数", "Overwrite Profile"), L.F("用导入的参数覆盖「{0}」的映射、摇杆与反馈设置？（保留应用绑定）", "Overwrite mappings, sticks, and feedback of “{0}”? (Game binding is kept.)", p.Title))) return;
            app.Config.Profiles[idx] = p.WithParametersFrom(loaded);
            app.Reload(idx);
            app.Change();
        });
        menu.Items.Add(importOne);

        if (idx > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var unbind = new MenuFlyoutItem { Text = L.T("解除游戏绑定", "Unbind Game"), Icon = new FontIcon { Glyph = "\uE74D" } };
            unbind.Click += async (_, _) => await Guard(async () =>
            {
                if (!await Confirm(L.T("解除绑定", "Unbind Game"), L.F("删除 {0} 的应用方案？", "Delete the profile for {0}?", p.Title))) return;
                app.Config.Profiles.RemoveAt(idx);
                app.Reload(0);
                app.Change();
            });
            menu.Items.Add(unbind);
        }
    }

    async Task ResetCurrentProfileAsync()
    {
        if (!await Confirm(L.T("恢复默认", "Reset Profile"), L.T("保留名称、输出模式和绑定，恢复当前方案的所有参数？", "Reset all settings in this profile while keeping its name, output mode, and game binding?"))) return;
        app.Config.Profiles[app.index] = new() { Exe = Edited.Exe, Name = Edited.Name, Mode = Edited.Mode, BluetoothMode = Edited.BluetoothMode, WhileRunning = Edited.WhileRunning };
        app.Reload(app.index);
        app.Change();
    }

    async Task ImportAllAsync()
    {
        var file = await Open(".json");
        if (file == null) return;
        var imported = Settings.Load(file);
        if (!await Confirm(L.T("替换所有方案", "Replace All Profiles"), L.T("导入可能启用键盘、鼠标、反馈及音频控制。导入后会暂停，恢复后生效。", "Importing may enable keyboard, mouse, feedback, and audio rules. Output will pause until you resume."))) return;
        app.Config = imported;
        app.Paused = true;
        app.Reload(0);
        app.Change();
    }

    async Task ExportAllAsync()
    {
        var picker = new FileSavePicker(window.AppWindow.Id) { SuggestedFileName = "DualFusion" };
        picker.FileTypeChoices.Add(L.T("配置文件", "Config JSON"), new[] { ".json" });
        var file = await picker.PickSaveFileAsync();
        if (file != null) app.Config.Save(file.Path);
    }

    async Task ToggleHidHideAsync()
    {
        if (!app.Manage && !App.Testing)
        {
            var probe = await Task.Run(Takeover.Inspect);
            if (!probe.Usable)
            {
                string title = probe.Installed
                    ? L.T("HidHide 暂不可用", "HidHide Temporarily Unavailable")
                    : L.T("需要 HidHide 驱动", "HidHide Driver Required");
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, title, Takeover.DescribeUnavailable(probe));
                return;
            }
        }
        app.SetManage(!app.Manage);
    }

    static readonly Windows.UI.ViewManagement.UISettings UiSettings = new();
    internal static void Rise(FrameworkElement view)
    {
        if (!view.IsLoaded || !UiSettings.AnimationsEnabled) return;
        if (!CompositionMotion.TryEnableTranslation(view, out var visual)) return;
        try
        {
            var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(0, .32f); anim.InsertKeyFrame(1, 1);
            anim.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation("Opacity", anim);
            var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0, new Vector3(0, 6, 0)); slide.InsertKeyFrame(1, Vector3.Zero);
            slide.Duration = TimeSpan.FromMilliseconds(180);
            visual.StartAnimation("Translation", slide);
        }
        catch { }
    }

    async Task Guard(Func<Task> action)
    {
        if (app.Busy) return;
        app.Busy = true;
        app.quickView.IsEnabled = false;
        try { await action(); }
        catch (Exception e) { await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("操作未完成", "Action Failed"), e.Message); }
        finally { app.quickView.IsEnabled = true; app.Busy = false; }
    }

    internal FileOpenPicker CreatePicker(params string[] extensions)
    {
        var picker = new FileOpenPicker(window.AppWindow.Id);
        foreach (var ext in extensions) picker.FileTypeFilter.Add(ext);
        return picker;
    }
    async Task<string?> Open(params string[] extensions) =>
        (await CreatePicker(extensions).PickSingleFileAsync())?.Path;

    async Task<bool> Confirm(string heading, string message) =>
        await app.ConfirmAsync(XamlRoot, RequestedTheme, heading, message);

    internal ContentDialog RenameDialog(out TextBox input)
    {
        var field = input = new TextBox
        {
            Header = L.T("方案名称", "Profile Name"),
            Text = Edited.Name,
            PlaceholderText = Edited.DefaultTitle,
            MaxLength = Profile.MaxNameLength,
            AcceptsReturn = false
        };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(field);
        Hint(content, L.F("留空恢复为「{0}」。", "Leave empty to use “{0}”.", Edited.DefaultTitle));
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = RequestedTheme,
            Title = L.T("重命名方案", "Rename Profile"),
            Content = content,
            PrimaryButtonText = L.T("保存", "Save"),
            CloseButtonText = L.T("取消", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Opened += (_, _) => { field.Focus(FocusState.Programmatic); field.SelectAll(); };
        return dialog;
    }

    async Task RenameCurrent()
    {
        var dialog = RenameDialog(out var field);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) app.RenameProfile(field.Text);
    }

    async Task Pick() => await app.PickGameAsync(window, XamlRoot, RequestedTheme);

    internal void Sync()
    {
        syncing = true;
        try
        {
            if (motor != null) motor.Value = Edited.Rumble;
            Heading();
            if (window.AppWindow.IsVisible && Route == CompanionRoute.Profiles)
                BuildEditor();
        }
        finally
        {
            syncing = false;
        }
    }

    int lastPressedBits;
    (Color Accent, bool Dark, bool Muted, bool HasPhoto)? lastBloomKey;

    internal void Render(Status s, string warning)
    {
        if (disposed || app.IsQuitting) return;
        bool isDark = ActualTheme == ElementTheme.Dark;
        if (Route is CompanionRoute.Log or CompanionRoute.SettingsDebug) embeddedLog?.Drain();
        if (Route == CompanionRoute.Telemetry) Telemetry?.Render(s, TelemetryFooterText);
        if (Route == CompanionRoute.BtDebug) BtDebug?.Render(s);
        AxisView?.Render(s.Released || app.Paused ? null : s.Raw);

        int bits = !app.Paused && !s.Released && s.Raw is Frame rf ? rf.Bits : 0;
        if (bits != lastPressedBits)
        {
            lastPressedBits = bits;
            HighlightPressedSources(bits);
        }

        string modelNow = s.Model ?? "";
        if (modelNow != lastModel)
        {
            lastModel = modelNow;
            if (window.AppWindow.IsVisible && Route == CompanionRoute.Profiles) BuildEditor();
        }

        bool waiting = !app.Paused && !s.Released && (s.Raw == null || s.Mode == OutputMode.Direct);
        var bloomKey = (app.Accent, isDark, app.Paused || waiting, app.BackgroundPhoto != null);
        if (lastBloomKey != bloomKey)
        {
            lastBloomKey = bloomKey;
            BloomLayer.Background = app.BackgroundPhoto == null
                ? GlassBackdrop.ThemeAmbientBloom(app.Accent, isDark, app.Paused || waiting)
                : null;
        }

        OutputReady = !app.Paused && !s.Released && s.Raw != null && s.Mode != OutputMode.Direct && !s.WaitingForeground;
        string current = app.Paused ? L.T("已暂停", "Paused") : s.Released ? L.T("原生直连", "Direct") : s.Raw == null ? L.T("未连接", "Disconnected") :
            s.Mode == OutputMode.Direct ? L.T("转换未就绪", "Not ready") : s.DisplayNote;
        if (managedState != null) managedState.Text = FormatManagedState(s, current);

        if (Route is CompanionRoute.SettingsDebug or CompanionRoute.Log)
        {
            if (readings != null && readingsGrid != null)
            {
                if (!app.Paused && !s.Released && s.Raw is Frame f)
                {
                    if (lastReadingsLive != true)
                    {
                        lastReadingsLive = true;
                        lastReadingsReleased = null;
                        readingsGrid.Visibility = Visibility.Visible;
                        readings.Visibility = Visibility.Collapsed;
                    }
                    bool virt = s.Virtual;
                    int btnBits = virt ? s.Mapped.Buttons : f.Bits;
                    var rk = (f.LX, f.LY, f.RX, f.RY, f.LT, f.RT, btnBits, virt);
                    if (lastReadingsKey != rk)
                    {
                        lastReadingsKey = rk;
                        readSticks!.Text = $"L {f.LX,3},{f.LY,3}  R {f.RX,3},{f.RY,3}";
                        readTriggers!.Text = $"LT {f.LT,3}  RT {f.RT,3}";
                        readButtons!.Text = virt ? $"BTN 0x{btnBits:X4}" : $"RAW 0x{btnBits:X6}";
                    }
                }
                else if (lastReadingsLive != false || lastReadingsReleased != s.Released)
                {
                    lastReadingsLive = false;
                    lastReadingsReleased = s.Released;
                    lastReadingsKey = null;
                    readingsGrid.Visibility = Visibility.Collapsed;
                    readings.Visibility = Visibility.Visible;
                    readings.Text = s.Released ? L.T("原生直连 · 未采集输入", "Direct · Capture paused") : L.T("等待手柄输入", "Waiting for input");
                }
            }
            if (diag != null && diagDetail != null)
            {
                string activeWarn = !string.IsNullOrWhiteSpace(warning) ? warning : s.Warning;
                var dk = (s.DisplayNote, s.Name, Edited.Title, activeWarn, app.Audio ?? "");
                if (lastDiagTextKey != dk)
                {
                    lastDiagTextKey = dk;
                    var (left, right, _) = FormatDebugDiagParts(s, warning);
                    diag.Text = left;
                    diagDetail.Text = right;
                }
                var warnKey = (!string.IsNullOrWhiteSpace(activeWarn), ActualTheme == ElementTheme.Dark);
                if (lastDiagWarnKey != warnKey)
                {
                    lastDiagWarnKey = warnKey;
                    if (warnKey.Item1)
                        diagDetail.Foreground = new SolidColorBrush(warnKey.Item2 ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText);
                    else
                        diagDetail.ClearValue(TextBlock.ForegroundProperty);
                }
            }
        }
    }

    bool disposed;

    internal void Dispose()
    {
        disposed = true;
        FlushPendingTriggerCommit();
        triggerDebounce?.Stop();
        triggerDebounce = null;
        Telemetry = null;
        BtDebug = null;
        embeddedLog = null;
        backdrop.Dispose();
    }
}
