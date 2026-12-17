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
    string lastModel = "";
    InputPreview? embeddedLog;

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

        BackBtn.Click += async (_, _) => await CloseWithDraftGuardAsync();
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
    }

    async Task CloseWithDraftGuardAsync()
    {
        if (app.Busy) return;
        if (Route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping && app.Draft.IsDirty)
        {
            var choice = await app.ConfirmThreeWayAsync(
                XamlRoot,
                RequestedTheme,
                "有未保存的方案更改",
                $"「{Edited.Title}」有 {app.Draft.DirtyCount} 项未保存修改，关闭前要怎么处理？");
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
                "切换方案前有未保存更改",
                $"当前方案「{Edited.Title}」有 {app.Draft.DirtyCount} 项未保存修改。");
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
        Saved.Text = hasDraft ? $"{Edited.Title} · {dirtyCount} 项未保存" : "已保存";
        SaveDraftBtn.Visibility = hasDraft ? Visibility.Visible : Visibility.Collapsed;
        SaveDraftBtn.IsEnabled = hasDraft;
        DiscardDraftBtn.Visibility = hasDraft ? Visibility.Visible : Visibility.Collapsed;
        Reset.Visibility = hasDraft ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void PrepareEditor()
    {
        if (EditorPending) BuildEditor();
    }

    internal void ShowRoute(CompanionRoute route)
    {
        if (route == CompanionRoute.None)
        {
            FlushPendingTriggerCommit();
            Route = CompanionRoute.None;
            TearDownEmbeddedLog();
            Page.Children.Clear();
            EditorPending = true;
            return;
        }

        if (route == CompanionRoute.Log) route = CompanionRoute.SettingsDebug;

        navigating = true;
        Route = route;

        bool isMappingPair = (route is CompanionRoute.Mapping or CompanionRoute.Axes) && Edited.Mode != OutputMode.Keyboard;
        bool isKbdPair = route == CompanionRoute.KeyboardMapping || (route == CompanionRoute.Axes && Edited.Mode == OutputMode.Keyboard);
        bool isSettings = route is CompanionRoute.SettingsGeneral or CompanionRoute.SettingsAppearance
            or CompanionRoute.SettingsDrivers or CompanionRoute.SettingsDebug or CompanionRoute.SettingsAbout;
        bool isProfiles = route == CompanionRoute.Profiles;
        bool isDebug = route == CompanionRoute.SettingsDebug;

        SelectorRow.Visibility = isMappingPair || isKbdPair || isSettings ? Visibility.Visible : Visibility.Collapsed;
        MappingTabs.Visibility = isMappingPair ? Visibility.Visible : Visibility.Collapsed;
        KeyboardTabs.Visibility = isKbdPair ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabs.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;

        if (isMappingPair)
            MappingTabs.SelectedItem = MappingTabs.Items[route == CompanionRoute.Axes ? 1 : 0];
        else if (isKbdPair)
            KeyboardTabs.SelectedItem = KeyboardTabs.Items[route == CompanionRoute.Axes ? 1 : 0];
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
        Page.Margin = isSettings ? new Thickness(0) : new Thickness(0, 0, 8, 0);
        Page.Spacing = isSettings ? 5 : 10;
        if (!isDebug) TearDownEmbeddedLog();

        bool showEditorFooter = route is CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping;
        CompanionActions.Visibility = isProfiles || showEditorFooter ? Visibility.Visible : Visibility.Collapsed;
        ProfileFooterLeft.Visibility = Bind.Visibility = isProfiles ? Visibility.Visible : Visibility.Collapsed;
        Saved.Visibility = showEditorFooter ? Visibility.Visible : Visibility.Collapsed;
        if (!showEditorFooter)
        {
            Reset.Visibility = Visibility.Collapsed;
            SaveDraftBtn.Visibility = Visibility.Collapsed;
            DiscardDraftBtn.Visibility = Visibility.Collapsed;
        }

        navigating = false;
        Heading();
        BuildEditor();
        if (showEditorFooter) RefreshDraftFooter();
    }

    internal void Navigate(int tab)
    {
        var route = tab switch
        {
            0 => Edited.Mode == OutputMode.Keyboard ? CompanionRoute.KeyboardMapping : CompanionRoute.Mapping,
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
            CompanionRoute.Profiles => "自动方案与游戏绑定",
            CompanionRoute.Mapping or CompanionRoute.Axes => Edited.Mode == OutputMode.Keyboard ? "键盘映射与扳机" : "按键与摇杆配置",
            CompanionRoute.Feel => "高级手感与反馈",
            CompanionRoute.KeyboardMapping => "键盘映射配置",
            CompanionRoute.SettingsGeneral or CompanionRoute.SettingsAppearance
                or CompanionRoute.SettingsDrivers or CompanionRoute.SettingsDebug
                or CompanionRoute.SettingsAbout or CompanionRoute.Log => "软件设置",
            _ => "DualFusion"
        };

        RouteSubtitle.Text = Route switch
        {
            CompanionRoute.Profiles => $"{app.Config.Profiles.Count} 个方案 · {(app.Config.Auto ? "自动切换已开" : "自动切换已关")}",
            CompanionRoute.Mapping or CompanionRoute.Axes or CompanionRoute.Feel or CompanionRoute.KeyboardMapping
                => $"{Edited.Title} · {ProtocolTheme.OutputFullName(Edited.Mode)}",
            CompanionRoute.SettingsGeneral => "启动、轮盘、权限与快捷键",
            CompanionRoute.SettingsAppearance => "主题、玻璃透度与浮窗位置",
            CompanionRoute.SettingsDrivers => "驱动状态、1000Hz 与隐藏手柄",
            CompanionRoute.SettingsDebug or CompanionRoute.Log => "操作日志、实时诊断与调试包",
            CompanionRoute.SettingsAbout => $"DualFusion · v{DebugReport.Version}",
            _ => ""
        };
    }

    void MountEmbeddedLog()
    {
        BuildDebugPage();
    }

    void TearDownEmbeddedLog()
    {
        if (embeddedLog != null)
        {
            LogHost.Children.Clear();
            embeddedLog = null;
        }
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
        Describe(autoToggle, "按前台游戏自动切换");
        autoToggle.Toggled += (_, _) =>
        {
            if (syncing || app.Config.Auto == autoToggle.IsOn) return;
            app.Config.Auto = autoToggle.IsOn;
            app.Change();
            Heading();
        };
        SwitchRow(topCard, "按前台游戏自动切换", autoToggle);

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
            var quickBtn = new Button { Content = "+ 绑定", Height = 26, Padding = new(10, 0, 10, 0), CornerRadius = new(4), FontSize = 11.5 };
            ToolTipService.SetToolTip(quickBtn, "为最近前台游戏创建自动方案");
            quickBtn.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(capturedRecent) || !capturedRecent.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return;
                int idx = app.Config.Bind(capturedRecent);
                app.Reload(idx);
                app.Change();
                BuildEditor();
                app.NotifyHud($"已绑定「{app.Config.Profiles[idx].Title}」", ProtocolTheme.OutputFullName(app.Config.Profiles[idx].Mode), modeOverride: app.Config.Profiles[idx].Mode);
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
            var modeColor = ProtocolTheme.OutputColor(p.Mode, model, false, false);

            var iconImg = idx > 0 ? ExeIcon.Get(p.Exe, large: true) : null;
            FrameworkElement iconEl = iconImg != null
                ? new Image { Source = iconImg, Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center }
                : new FontIcon { Glyph = idx == 0 ? "\uE774" : "\uE7FC", FontSize = 16, Opacity = 0.84, VerticalAlignment = VerticalAlignment.Center };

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
                string badgeText = isPreviewing ? "试玩" : "生效";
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
            swatch.Update(p.Mode, model, isDark);
            subLine.Children.Add(swatch);
            string subInfo = idx == 0
                ? $"{ProtocolTheme.OutputShortName(p.Mode)} · 默认"
                : $"{ProtocolTheme.OutputShortName(p.Mode)} · {((p.WhileRunning ?? app.Config.KeepRunning) ? "运行期间" : "仅前台")}";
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
                Content = new FontIcon { Glyph = "\uE712", FontSize = 13 },
                Flyout = moreMenu
            };
            Describe(moreBtn, $"更多操作 · {p.Title}");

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
            ToolTipService.SetToolTip(selectBtn, idx == 0 ? "全局默认方案" : $"{p.Title}\n{p.Exe}");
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
                Text = stopPreview ? "停止临时试玩" : "临时试玩此方案",
                Icon = new FontIcon { Glyph = stopPreview ? "\uE71A" : "\uE768" }
            };
            previewItem.Click += (_, _) =>
            {
                if (app.index != idx) app.Select(idx);
                app.TogglePreviewProfile();
            };
            menu.Items.Add(previewItem);
        }

        var renameItem = new MenuFlyoutItem { Text = "重命名方案…", Icon = new FontIcon { Glyph = "\uE70F" } };
        renameItem.Click += async (_, _) => await Guard(async () =>
        {
            if (app.index != idx) app.Select(idx);
            await RenameCurrent();
        });
        menu.Items.Add(renameItem);

        if (idx > 0)
        {
            bool keep = p.WhileRunning ?? app.Config.KeepRunning;
            var lifeSub = new MenuFlyoutSubItem { Text = "生效时机", Icon = new FontIcon { Glyph = "\uE823" } };
            var fgOnly = new ToggleMenuFlyoutItem { Text = "仅在前台时生效", IsChecked = !keep };
            var whileRun = new ToggleMenuFlyoutItem { Text = "启动即生效，直到退出", IsChecked = keep };
            fgOnly.Click += (_, _) => { p.WhileRunning = false; app.Change(); BuildEditor(); };
            whileRun.Click += (_, _) => { p.WhileRunning = true; app.Change(); BuildEditor(); };
            lifeSub.Items.Add(fgOnly);
            lifeSub.Items.Add(whileRun);
            menu.Items.Add(lifeSub);
        }

        if (app.Config.Profiles.Count > 1)
        {
            var copySub = new MenuFlyoutSubItem { Text = "从其他方案复制参数", Icon = new FontIcon { Glyph = "\uE8C8" } };
            for (int j = 0; j < app.Config.Profiles.Count; j++)
            {
                if (j == idx) continue;
                var src = app.Config.Profiles[j];
                var item = new MenuFlyoutItem { Text = $"{src.Title} ({ProtocolTheme.OutputShortName(src.Mode)})" };
                item.Click += async (_, _) => await Guard(async () =>
                {
                    if (!await Confirm("复制参数", $"将「{src.Title}」的映射、摇杆、反馈与输出模式复制到「{p.Title}」？")) return;
                    app.Config.Profiles[idx] = p.WithParametersFrom(src);
                    app.Reload(idx);
                    app.Change();
                });
                copySub.Items.Add(item);
            }
            menu.Items.Add(copySub);
        }

        var exportOne = new MenuFlyoutItem { Text = "导出单个方案…", Icon = new FontIcon { Glyph = "\uEDE1" } };
        exportOne.Click += async (_, _) => await Guard(async () =>
        {
            var picker = new FileSavePicker(window.AppWindow.Id) { SuggestedFileName = p.Title };
            picker.FileTypeChoices.Add("单方案配置", new[] { ".json" });
            var file = await picker.PickSaveFileAsync();
            if (file != null) File.WriteAllText(file.Path, p.ToSingleJson());
        });
        menu.Items.Add(exportOne);

        var importOne = new MenuFlyoutItem { Text = "导入覆盖此方案…", Icon = new FontIcon { Glyph = "\uE8B5" } };
        importOne.Click += async (_, _) => await Guard(async () =>
        {
            var file = await Open(".json");
            if (file == null) return;
            var loaded = Profile.FromSingleJson(File.ReadAllText(file));
            if (!await Confirm("覆盖方案参数", $"用导入的参数覆盖「{p.Title}」的映射、摇杆与反馈设置？（保留应用绑定）")) return;
            app.Config.Profiles[idx] = p.WithParametersFrom(loaded);
            app.Reload(idx);
            app.Change();
        });
        menu.Items.Add(importOne);

        if (idx > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var unbind = new MenuFlyoutItem { Text = "解除游戏绑定", Icon = new FontIcon { Glyph = "\uE74D" } };
            unbind.Click += async (_, _) => await Guard(async () =>
            {
                if (!await Confirm("解除绑定", "删除 " + p.Title + " 的应用方案？")) return;
                app.Config.Profiles.RemoveAt(idx);
                app.Reload(0);
                app.Change();
            });
            menu.Items.Add(unbind);
        }
    }

    async Task ResetCurrentProfileAsync()
    {
        if (!await Confirm("恢复默认", "保留名称、输出模式和绑定，恢复当前方案的所有参数？")) return;
        app.Config.Profiles[app.index] = new() { Exe = Edited.Exe, Name = Edited.Name, Mode = Edited.Mode, WhileRunning = Edited.WhileRunning };
        app.Reload(app.index);
        app.Change();
    }

    async Task ImportAllAsync()
    {
        var file = await Open(".json");
        if (file == null) return;
        var imported = Settings.Load(file);
        if (!await Confirm("替换所有方案", "导入可能启用键盘、鼠标、反馈及音频控制。导入后会暂停，恢复后生效。")) return;
        app.Config = imported;
        app.Paused = true;
        app.Reload(0);
        app.Change();
    }

    async Task ExportAllAsync()
    {
        var picker = new FileSavePicker(window.AppWindow.Id) { SuggestedFileName = "DualFusion" };
        picker.FileTypeChoices.Add("配置文件", new[] { ".json" });
        var file = await picker.PickSaveFileAsync();
        if (file != null) app.Config.Save(file.Path);
    }

    async Task ToggleHidHideAsync()
    {
        if (!app.Manage && !App.Testing)
        {
            if (!Takeover.Available())
            {
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, "需要 HidHide 驱动",
                    "请先在「软件设置 → 驱动」安装官方 HidHide，关闭其配置器并确认没有开启反向名单。");
                return;
            }
            if (!await Confirm("开启全局接管", "允许 DualFusion 调整 HidHide 规则，隐藏当前实体手柄并允许本程序访问？已有白名单程序仍可访问。"))
                return;
        }
        app.SetManage(!app.Manage);
    }

    static readonly Windows.UI.ViewManagement.UISettings UiSettings = new();
    internal static void Rise(FrameworkElement view)
    {
        if (!view.IsLoaded || !UiSettings.AnimationsEnabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(view);
        var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(0, .32f); anim.InsertKeyFrame(1, 1);
        anim.Duration = TimeSpan.FromMilliseconds(160);
        visual.StartAnimation("Opacity", anim);
        var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0, new Vector3(0, 6, 0)); slide.InsertKeyFrame(1, Vector3.Zero);
        slide.Duration = TimeSpan.FromMilliseconds(180);
        ElementCompositionPreview.SetIsTranslationEnabled(view, true);
        visual.StartAnimation("Translation", slide);
    }

    async Task Guard(Func<Task> action)
    {
        if (app.Busy) return;
        app.Busy = true;
        app.quickView.IsEnabled = false;
        try { await action(); }
        catch (Exception e) { await app.ShowMessageAsync(XamlRoot, RequestedTheme, "操作未完成", e.Message); }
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
            Header = "方案名称",
            Text = Edited.Name,
            PlaceholderText = Edited.DefaultTitle,
            MaxLength = Profile.MaxNameLength,
            AcceptsReturn = false
        };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(field);
        Hint(content, "留空恢复为「" + Edited.DefaultTitle + "」。");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = RequestedTheme,
            Title = "重命名方案",
            Content = content,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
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
        if (motor != null) motor.Value = Edited.Rumble;
        Heading();
        if (window.AppWindow.IsVisible && Route == CompanionRoute.Profiles)
            BuildEditor();
        syncing = false;
    }

    int lastPressedBits;
    (Color Accent, bool Dark, bool Muted, bool HasPhoto)? lastBloomKey;

    internal void Render(Status s, string warning)
    {
        bool isDark = ActualTheme == ElementTheme.Dark;
        if (Route is CompanionRoute.Log or CompanionRoute.SettingsDebug) embeddedLog?.Drain();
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

        OutputReady = !app.Paused && !s.Released && s.Raw != null && s.Mode != OutputMode.Direct && s.Note != "键盘 · 等待前台";
        string current = app.Paused ? "已暂停" : s.Released ? "原生直连" : s.Raw == null ? "未连接" :
            s.Mode == OutputMode.Direct ? "转换未就绪" : s.Note;
        if (managedState != null) managedState.Text = FormatManagedState(s, current);

        if (Route is CompanionRoute.SettingsDebug or CompanionRoute.Log)
        {
            if (readings != null)
            {
                if (!app.Paused && !s.Released && s.Raw is Frame f)
                {
                    var o = s.Mapped;
                    readings.Text = $"摇杆 L({f.LX},{f.LY}) R({f.RX},{f.RY}) → ({o.LX},{o.LY}) ({o.RX},{o.RY}) · 键 0x{o.Buttons:X4} · 扳机 {o.LT}/{o.RT}";
                }
                else
                {
                    readings.Text = s.Released ? "原生直连 · 已停止采集" : "等待手柄输入";
                }
            }
            if (diag != null)
            {
                diag.Text = FormatDebugDiag(s);
            }
        }
    }

    internal void Dispose() => backdrop.Dispose();
}
