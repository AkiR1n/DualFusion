using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DualFusion;

public sealed partial class Dashboard
{
    TextBlock? diag, diagDetail, readings, readSticks, readTriggers, readButtons, managedState;
    Grid? readingsGrid;
    readonly Dictionary<int, Border> sourceBadges = new();
    readonly Dictionary<int, Button> mappingTargetButtons = new();
    int mappingLayerIndex;
    bool onlyModifiedFilter;

    internal Button? GetMappingTargetButtonForSmoke(int sourceIndex) =>
        mappingTargetButtons.TryGetValue(sourceIndex, out var btn) ? btn : null;

    static readonly Profile DefaultProfileRef = new();

    static void Hint(Panel page, string label) => page.Children.Add(new TextBlock
    {
        Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Opacity = .72, LineHeight = 19
    });
    static void Header(Panel page, string label) => page.Children.Add(new TextBlock
    {
        Text = label, Tag = "section", FontSize = 15.5, FontWeight = FontWeights.SemiBold, Margin = new(0, 4, 0, 0)
    });
    void ButtonRow(Panel page, string label, Func<Task> action)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception e) { await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("操作失败", "Action Failed"), e.Message); }
        };
        page.Children.Add(button);
    }
    void ButtonRow(Panel page, string label, Action action) =>
        ButtonRow(page, label, () => { action(); return Task.CompletedTask; });

    Grid Row(Panel page, string text, int width, FrameworkElement control)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(width) });
        row.ColumnDefinitions.Add(new());
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -1, 0, 1) };
        row.Children.Add(label);
        if (control is Control) Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(control, label);
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        page.Children.Add(row);
        return row;
    }

    readonly Dictionary<string, KeyVisual> icons = new();
    KeyVisual Key(string name) => icons.TryGetValue(name, out var icon) ? icon : icons[name] = new(name);
    internal Grid? MappingTiles;
    internal ToggleSwitch? SwipeToggle;
    internal ToggleSwitch? PlayerLedBatteryToggle;
    internal ToggleSwitch? OverrideNativeTriggersToggle;
    internal int FeelLightingRowCountForSmoke { get; private set; }

    static void Describe(FrameworkElement view, string text)
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(view, text);
        ToolTipService.SetToolTip(view, text);
    }

    internal void HighlightPressedSources(int bits)
    {
        if (sourceBadges.Count == 0) return;
        bool isDark = ActualTheme == ElementTheme.Dark;
        var normalBg = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"];
        var activeBg = new SolidColorBrush(ProtocolTheme.WithAlpha(ProtocolTheme.InputColor(app.engine?.Current.Model, false, false), isDark ? (byte)110 : (byte)85));
        var activeBorder = new SolidColorBrush(ProtocolTheme.InputHiColor(app.engine?.Current.Model, false, false));
        foreach (var (idx, badge) in sourceBadges)
        {
            bool pressed = (bits & (1 << idx)) != 0;
            badge.Background = pressed ? activeBg : normalBg;
            badge.BorderBrush = pressed ? activeBorder : null;
            badge.BorderThickness = new Thickness(pressed ? 1.5 : 0);
        }
    }

    static Grid BuildShortcutPresetStrip(int currentCode, Color accent, Action<int> onPicked)
    {
        var presets = KeyboardOutput.Presets;
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new());
        int rowCount = (presets.Length + 1) / 2;
        for (int r = 0; r < rowCount; r++)
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (int i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            bool sel = currentCode == preset.Code;
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = preset.Label,
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                },
                Tag = preset.Code,
                Height = 28,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                BorderThickness = new Thickness(sel ? 2 : 1)
            };
            if (sel) btn.BorderBrush = new SolidColorBrush(accent);
            ToolTipService.SetToolTip(btn, preset.Desc);
            btn.Click += (_, _) => onPicked(preset.Code);
            Grid.SetRow(btn, i / 2);
            Grid.SetColumn(btn, i % 2);
            grid.Children.Add(btn);
        }
        return grid;
    }

    Button KeyPicker(string label, string[] values, int index, Action<int> update, bool modified = false, bool isModifier = false,
        Func<int>? getHybrid = null, Action<int>? setHybrid = null, Profile? turboProfile = null, int turboSource = -1, bool hasInheritOption = false)
    {
        var button = new Button
        {
            Height = 38, MinWidth = 0, Padding = new(0), CornerRadius = new(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var effMode = app.ModeOf(Edited);
        bool sony = effMode is OutputMode.DSE or OutputMode.DS5 or OutputMode.DS4;
        bool xbox = effMode == OutputMode.XInput && !isModifier;
        bool allowHybrid = getHybrid != null && setHybrid != null && !isModifier;
        bool allowCombo = !isModifier;
        bool allowTurbo = turboProfile != null && turboSource >= 0 && !isModifier;
        int EmptyTargetValue() => hasInheritOption ? -1 : 0;
        int ToListIndex(int rawVal) => hasInheritOption
            ? Math.Clamp(rawVal + 1, 0, values.Length - 1)
            : Math.Clamp(rawVal, 0, values.Length - 1);
        int FromListIndex(int listIdx) => hasInheritOption ? listIdx - 1 : listIdx;

        void Display(int selected, bool isMod)
        {
            index = selected;
            int hybridVk = allowHybrid ? getHybrid!() : 0;
            bool isCombo = hybridVk == 0 && allowCombo && GamepadCombo.IsCombo(selected);
            bool hasTurbo = allowTurbo && (turboProfile!.TurboMask & (1 << turboSource)) != 0;
            UIElement inner;
            if (hybridVk > 0)
            {
                string shortTxt = KeyboardOutput.ShortFormat(hybridVk);
                inner = new TextBlock
                {
                    Text = shortTxt,
                    FontSize = shortTxt.Length > 5 ? 10 : shortTxt.Length > 3 ? 11 : 12,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(3, 0, 3, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else if (isCombo)
            {
                string comboTxt = GamepadCombo.ShortFormat(selected, effMode);
                inner = new TextBlock
                {
                    Text = comboTxt,
                    FontSize = comboTxt.Length > 7 ? 9.5 : comboTxt.Length > 5 ? 10.5 : comboTxt.Length > 3 ? 11.5 : 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(3, 0, 3, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                inner = Key(values[ToListIndex(selected)]).Icon(xbox);
            }
            if (hasTurbo)
            {
                var overlay = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
                overlay.Children.Add(inner);
                overlay.Children.Add(new FontIcon
                {
                    Glyph = "\uE895",
                    FontSize = 8.5,
                    Foreground = new SolidColorBrush(app.Accent),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 3, 0)
                });
                button.Content = overlay;
            }
            else
            {
                button.Content = inner;
            }
            string targetDesc = hybridVk > 0
                ? L.T("键鼠 ", "Key ") + KeyboardOutput.Format(hybridVk)
                : isCombo
                    ? L.T("组合 ", "Combo ") + GamepadCombo.Format(selected, effMode)
                    : values[ToListIndex(selected)];
            if (hasTurbo) targetDesc += L.T(" · 连发", " · Turbo");
            Describe(button, label + " → " + targetDesc + (isMod ? L.T("（已修改）", " (Modified)") : ""));
            button.BorderThickness = new Thickness(isMod ? 1.6 : 1);
            if (isMod) button.BorderBrush = new SolidColorBrush(app.Accent);
            else button.ClearValue(Control.BorderBrushProperty);
        }
        Display(index, modified);
        var rootPanel = new StackPanel { Spacing = 8, Padding = new(10), CornerRadius = new(8) };
        var panel = new Grid { ColumnSpacing = 6, RowSpacing = 6, Tag = "panel-pad" };
        var comboPanel = new StackPanel { Spacing = 6, MaxWidth = 304, Visibility = Visibility.Collapsed, Tag = "panel-combo" };
        var hybridPanel = new StackPanel { Spacing = 6, MaxWidth = 304, Visibility = Visibility.Collapsed, Tag = "panel-kbd" };
        var hybridGrid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        Grid? presetStrip = null;
        HotkeyBox.ModifierBar? hybridModBar = null;
        Border? comboPreviewBox = null;
        Grid? xboxTouchHintBar = null;
        TextBlock? comboPreviewText = null, comboCountText = null;
        Button? comboClearBtn = null, comboApplyBtn = null;
        var comboToggles = new List<(int TargetId, ToggleButton Btn)>(22);
        int draftComboMask = 0;
        var flyout = new Flyout
        {
            Content = rootPanel,
            FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
            {
                Setters = { new Setter(Control.CornerRadiusProperty, new CornerRadius(8)), new Setter(Control.PaddingProperty, new Thickness(0)) }
            }
        };
        button.Flyout = flyout;
        int? pendingPick = null;
        int? pendingHybridVk = null;
        bool? pendingTurbo = null;
        ToggleButton? tabPadBtn = null, tabComboBtn = null, tabKbdBtn = null, turboBtn = null;

        void SwitchTab(int tabIdx)
        {
            panel.Visibility = tabIdx == 0 ? Visibility.Visible : Visibility.Collapsed;
            comboPanel.Visibility = tabIdx == 1 ? Visibility.Visible : Visibility.Collapsed;
            hybridPanel.Visibility = tabIdx == 2 ? Visibility.Visible : Visibility.Collapsed;
            if (tabPadBtn != null) tabPadBtn.IsChecked = tabIdx == 0;
            if (tabComboBtn != null) tabComboBtn.IsChecked = tabIdx == 1;
            if (tabKbdBtn != null) tabKbdBtn.IsChecked = tabIdx == 2;
        }

        void RefreshComboUi()
        {
            if (comboPreviewText == null || comboCountText == null || comboClearBtn == null || comboApplyBtn == null) return;
            int count = System.Numerics.BitOperations.PopCount((uint)(draftComboMask & GamepadCombo.ValidMaskBits));
            bool validCombo = count >= GamepadCombo.MinButtons && count <= GamepadCombo.MaxButtons
                && !GamepadCombo.HasOpposingDirections(draftComboMask);
            comboPreviewText.Text = count > 0
                ? GamepadCombo.FormatMask(draftComboMask, effMode, compact: false)
                : L.T("请选择 2~4 个手柄按键", "Pick 2–4 gamepad buttons");
            comboPreviewText.Opacity = count > 0 ? 1.0 : 0.62;
            comboCountText.Text = $"{count}/{GamepadCombo.MaxButtons}";
            if (validCombo) comboCountText.Foreground = new SolidColorBrush(app.Accent);
            else comboCountText.ClearValue(TextBlock.ForegroundProperty);
            comboClearBtn.IsEnabled = count > 0;
            comboApplyBtn.IsEnabled = validCombo;
            if (xboxTouchHintBar != null)
            {
                bool hasHiddenTouch = !sony && (draftComboMask & (1 << GamepadCombo.TargetTouchClick)) != 0;
                xboxTouchHintBar.Visibility = hasHiddenTouch ? Visibility.Visible : Visibility.Collapsed;
            }
            foreach (var (tid, tBtn) in comboToggles)
            {
                bool on = (draftComboMask & (1 << tid)) != 0;
                tBtn.IsChecked = on;
                tBtn.BorderThickness = new Thickness(on ? 2 : 1);
                if (on) tBtn.BorderBrush = new SolidColorBrush(app.Accent);
                else tBtn.ClearValue(Control.BorderBrushProperty);
            }
        }

        flyout.Opening += (_, _) =>
        {
            pendingPick = null;
            pendingHybridVk = null;
            pendingTurbo = null;
            rootPanel.RequestedTheme = ActualTheme;
            bool isDark = ActualTheme == ElementTheme.Dark;
            byte tone = isDark ? (byte)36 : (byte)246;
            rootPanel.Background = new SolidColorBrush(Color.FromArgb(255, tone, tone, tone));

            if (rootPanel.Children.Count == 0)
            {
                if (allowHybrid || allowCombo)
                {
                    var topBar = new Grid { ColumnSpacing = 6 };
                    topBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    topBar.ColumnDefinitions.Add(new());
                    topBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

                    var tabsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    tabPadBtn = new ToggleButton { Content = L.T("手柄键", "Pad"), Tag = "tab-pad", Height = 26, Padding = new(8, 0, 8, 0), FontSize = 11.5, CornerRadius = new(4) };
                    tabPadBtn.Click += (_, _) => SwitchTab(0);
                    tabsRow.Children.Add(tabPadBtn);
                    if (allowCombo)
                    {
                        tabComboBtn = new ToggleButton { Content = L.T("组合键", "Combo"), Tag = "tab-combo", Height = 26, Padding = new(8, 0, 8, 0), FontSize = 11.5, CornerRadius = new(4) };
                        tabComboBtn.Click += (_, _) => SwitchTab(1);
                        tabsRow.Children.Add(tabComboBtn);
                    }
                    if (allowHybrid)
                    {
                        tabKbdBtn = new ToggleButton { Content = L.T("键鼠", "Key"), Tag = "tab-kbd", Height = 26, Padding = new(8, 0, 8, 0), FontSize = 11.5, CornerRadius = new(4) };
                        tabKbdBtn.Click += (_, _) => SwitchTab(2);
                        tabsRow.Children.Add(tabKbdBtn);
                    }
                    topBar.Children.Add(tabsRow);

                    if (allowTurbo)
                    {
                        turboBtn = new ToggleButton
                        {
                            Height = 26, Padding = new(7, 0, 7, 0), FontSize = 11.5, CornerRadius = new(4),
                            Content = new StackPanel
                            {
                                Orientation = Orientation.Horizontal, Spacing = 4,
                                Children =
                                {
                                    new FontIcon { Glyph = "\uE895", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center },
                                    new TextBlock { Text = L.T("连发", "Turbo"), VerticalAlignment = VerticalAlignment.Center }
                                }
                            }
                        };
                        ToolTipService.SetToolTip(turboBtn, L.T("按住连发（12 Hz）", "Hold to rapid-fire (12 Hz)"));
                        turboBtn.Click += (_, _) => { pendingTurbo = turboBtn.IsChecked == true; };
                        Grid.SetColumn(turboBtn, 2);
                        topBar.Children.Add(turboBtn);
                    }
                    rootPanel.Children.Add(topBar);
                }

                const int columns = 5;
                for (int i = 0; i < columns; i++) panel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                for (int i = 0; i < values.Length; i++)
                {
                    int rawItem = FromListIndex(i);
                    if (i % columns == 0) panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    var tile = new Button { Width = 40, Height = 40, Padding = new(0), CornerRadius = new(8), Tag = $"pad-{rawItem}", Content = Key(values[i]).Icon(xbox) };
                    Describe(tile, values[i]);
                    tile.Click += (_, _) =>
                    {
                        pendingPick = rawItem;
                        pendingHybridVk = 0;
                        flyout.Hide();
                    };
                    Grid.SetRow(tile, i / columns); Grid.SetColumn(tile, i % columns);
                    panel.Children.Add(tile);
                }
                rootPanel.Children.Add(panel);

                if (allowCombo)
                {
                    comboPreviewText = new TextBlock
                    {
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Tag = "combo-preview"
                    };
                    comboCountText = new TextBlock
                    {
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Opacity = 0.85,
                        VerticalAlignment = VerticalAlignment.Center,
                        Tag = "combo-count"
                    };
                    var previewGrid = new Grid { ColumnSpacing = 8 };
                    previewGrid.ColumnDefinitions.Add(new());
                    previewGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    previewGrid.Children.Add(comboPreviewText);
                    Grid.SetColumn(comboCountText, 1);
                    previewGrid.Children.Add(comboCountText);
                    comboPreviewBox = new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(9, 5, 9, 5),
                        BorderThickness = new Thickness(1),
                        Child = previewGrid
                    };
                    comboPanel.Children.Add(comboPreviewBox);

                    if (effMode == OutputMode.Direct)
                    {
                        comboPanel.Children.Add(new TextBlock
                        {
                            Text = L.T("提示：原生直连无法改写手柄硬件输入，保存后切至 Xbox / DS5 / DS4 生效。",
                                "Note: Direct mode cannot rewrite controller HID; switch to Xbox / DS5 / DS4 to activate."),
                            FontSize = 11,
                            Opacity = 0.72,
                            TextWrapping = TextWrapping.Wrap
                        });
                    }

                    if (!sony)
                    {
                        var removeTouchBtn = new Button
                        {
                            Content = L.T("移除触板", "Remove"),
                            Tag = "combo-remove-touch",
                            Height = 24,
                            Padding = new Thickness(8, 0, 8, 0),
                            FontSize = 11,
                            CornerRadius = new CornerRadius(4),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        removeTouchBtn.Click += (_, _) =>
                        {
                            GamepadCombo.ToggleMask(draftComboMask, GamepadCombo.TargetTouchClick, out draftComboMask);
                            RefreshComboUi();
                        };
                        xboxTouchHintBar = new Grid
                        {
                            ColumnSpacing = 6,
                            Tag = "combo-xbox-touch-hint",
                            Visibility = Visibility.Collapsed
                        };
                        xboxTouchHintBar.ColumnDefinitions.Add(new());
                        xboxTouchHintBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                        xboxTouchHintBar.Children.Add(new TextBlock
                        {
                            Text = L.T("当前模式不支持「触板按下」，输出时将自动忽略。",
                                "Touchpad Click is ignored in this mode."),
                            FontSize = 11,
                            Opacity = 0.78,
                            TextWrapping = TextWrapping.Wrap,
                            VerticalAlignment = VerticalAlignment.Center
                        });
                        Grid.SetColumn(removeTouchBtn, 1);
                        xboxTouchHintBar.Children.Add(removeTouchBtn);
                        comboPanel.Children.Add(xboxTouchHintBar);
                    }

                    int[] mainTargets = sony
                        ? [1, 2, 3, 4, 5, 6, 7, 8, 11, 12, 15, 16, 13, 14, 9, 10, 17, GamepadCombo.TargetTouchClick]
                        : [1, 2, 3, 4, 5, 6, 7, 8, 11, 12, 15, 16, 13, 14, 9, 10, 17];
                    var mainGrid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
                    const int cCols = 6;
                    for (int c = 0; c < cCols; c++) mainGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    for (int i = 0; i < mainTargets.Length; i++)
                    {
                        int tid = mainTargets[i];
                        if (i % cCols == 0) mainGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                        var cTile = new ToggleButton
                        {
                            Content = GamepadCombo.ShortLabel(tid, effMode),
                            Tag = $"combo-{tid}",
                            Width = 44, Height = 30, Padding = new(0), FontSize = 11, CornerRadius = new(4)
                        };
                        Describe(cTile, GamepadCombo.FullLabel(tid, effMode));
                        cTile.Click += (_, _) =>
                        {
                            GamepadCombo.ToggleMask(draftComboMask, tid, out draftComboMask);
                            RefreshComboUi();
                        };
                        comboToggles.Add((tid, cTile));
                        Grid.SetRow(cTile, i / cCols); Grid.SetColumn(cTile, i % cCols);
                        mainGrid.Children.Add(cTile);
                    }
                    comboPanel.Children.Add(mainGrid);

                    comboPanel.Children.Add(new TextBlock
                    {
                        Text = L.T("左摇杆满偏方向（可选）", "Left Stick Direction (optional)"),
                        FontSize = 10.5,
                        Opacity = 0.68,
                        Margin = new Thickness(1, 2, 0, -2)
                    });
                    int[] stickTargets = [GamepadCombo.TargetStickUp, GamepadCombo.TargetStickDown, GamepadCombo.TargetStickLeft, GamepadCombo.TargetStickRight];
                    var stickGrid = new Grid { ColumnSpacing = 4 };
                    for (int c = 0; c < 4; c++) stickGrid.ColumnDefinitions.Add(new());
                    for (int i = 0; i < stickTargets.Length; i++)
                    {
                        int tid = stickTargets[i];
                        var sTile = new ToggleButton
                        {
                            Content = GamepadCombo.ShortLabel(tid, effMode),
                            Tag = $"combo-{tid}",
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            Height = 28, Padding = new(0), FontSize = 11, CornerRadius = new(4)
                        };
                        Describe(sTile, GamepadCombo.FullLabel(tid, effMode));
                        sTile.Click += (_, _) =>
                        {
                            GamepadCombo.ToggleMask(draftComboMask, tid, out draftComboMask);
                            RefreshComboUi();
                        };
                        comboToggles.Add((tid, sTile));
                        Grid.SetColumn(sTile, i);
                        stickGrid.Children.Add(sTile);
                    }
                    comboPanel.Children.Add(stickGrid);

                    comboClearBtn = new Button
                    {
                        Content = L.T("清空", "Clear"),
                        Tag = "combo-clear",
                        Height = 28, Padding = new(10, 0, 10, 0), FontSize = 11.5, CornerRadius = new(4)
                    };
                    comboClearBtn.Click += (_, _) =>
                    {
                        draftComboMask = 0;
                        RefreshComboUi();
                    };
                    comboApplyBtn = new Button
                    {
                        Content = L.T("应用组合", "Apply Combo"),
                        Tag = "combo-apply",
                        Height = 28, Padding = new(12, 0, 12, 0), FontSize = 11.5, CornerRadius = new(4),
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Style = (Style)Application.Current.Resources["AccentButtonStyle"]
                    };
                    comboApplyBtn.Click += (_, _) =>
                    {
                        int encoded = GamepadCombo.FromMask(draftComboMask);
                        if (GamepadCombo.IsCombo(encoded))
                        {
                            pendingPick = encoded;
                            pendingHybridVk = 0;
                            flyout.Hide();
                        }
                    };
                    var comboFooter = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 0) };
                    comboFooter.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    comboFooter.ColumnDefinitions.Add(new());
                    comboFooter.Children.Add(comboClearBtn);
                    Grid.SetColumn(comboApplyBtn, 1);
                    comboFooter.Children.Add(comboApplyBtn);
                    comboPanel.Children.Add(comboFooter);
                    rootPanel.Children.Add(comboPanel);
                }

                if (allowHybrid)
                {
                    void RefreshHybridTiles()
                    {
                        int cur = getHybrid!();
                        foreach (Button kTile in hybridGrid.Children)
                        {
                            int tileVk = (int)kTile.Tag;
                            bool sel = cur > 0 && tileVk > 0 && hybridModBar!.ApplyToKey(tileVk) == cur;
                            kTile.BorderThickness = new(sel ? 2 : 1);
                            if (sel) kTile.BorderBrush = new SolidColorBrush(app.Accent);
                            else kTile.ClearValue(Control.BorderBrushProperty);
                        }
                    }

                    var captureBtn = HotkeyBox.CreateKeyboardCaptureButton(vk =>
                    {
                        pendingHybridVk = vk;
                        pendingPick = EmptyTargetValue();
                        flyout.Hide();
                    }, hostFlyout: flyout);
                    hybridPanel.Children.Add(captureBtn);

                    presetStrip = BuildShortcutPresetStrip(getHybrid!(), app.Accent, code =>
                    {
                        pendingHybridVk = code;
                        pendingPick = EmptyTargetValue();
                        flyout.Hide();
                    });
                    hybridPanel.Children.Add(presetStrip);

                    var modBar = hybridModBar = new HotkeyBox.ModifierBar(app.Accent, RefreshHybridTiles);
                    hybridPanel.Children.Add(modBar.Root);

                    int[] quickVks =
                    [
                        1, 2, 4, 32, 13, 27,
                        9, 8, 16, 17, 18, 91,
                        44, 46, 112, 113, 114, 115,
                        116, 117, 118, 119, 120, 121,
                        122, 123, 'D', 'E', 'G', 0
                    ];
                    const int kCols = 6;
                    for (int c = 0; c < kCols; c++) hybridGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    for (int i = 0; i < quickVks.Length; i++)
                    {
                        int vk = quickVks[i];
                        if (i % kCols == 0) hybridGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                        var kTile = new Button
                        {
                            Content = vk == 0 ? L.T("清除", "Clear") : KeyboardOutput.Label(vk),
                            Tag = vk,
                            Width = 44, Height = 30, Padding = new(0), FontSize = 11, CornerRadius = new(4)
                        };
                        kTile.Click += (_, _) =>
                        {
                            int bound = modBar.ApplyToKey(vk);
                            pendingHybridVk = bound;
                            if (bound > 0) pendingPick = EmptyTargetValue();
                            flyout.Hide();
                        };
                        Grid.SetRow(kTile, i / kCols); Grid.SetColumn(kTile, i % kCols);
                        hybridGrid.Children.Add(kTile);
                    }
                    hybridPanel.Children.Add(hybridGrid);
                    rootPanel.Children.Add(hybridPanel);
                }
            }

            int curHybrid = allowHybrid ? getHybrid!() : 0;
            bool curIsCombo = curHybrid == 0 && allowCombo && GamepadCombo.IsCombo(index);
            if (allowCombo)
            {
                if (comboPreviewBox != null)
                {
                    comboPreviewBox.Background = GlassBackdrop.CardFill(isDark, app.Look.Glass);
                    comboPreviewBox.BorderBrush = GlassBackdrop.CardStroke(isDark);
                }
                draftComboMask = curIsCombo ? GamepadCombo.MaskOf(index) : 0;
                RefreshComboUi();
            }
            if (allowHybrid || allowCombo)
            {
                SwitchTab(curHybrid > 0 ? 2 : curIsCombo ? 1 : 0);
                if (turboBtn != null && allowTurbo) turboBtn.IsChecked = (turboProfile!.TurboMask & (1 << turboSource)) != 0;
            }
            if (allowHybrid)
            {
                hybridModBar?.SetFromCode(curHybrid, app.Accent);
                if (presetStrip != null)
                {
                    foreach (Button pBtn in presetStrip.Children)
                    {
                        bool sel = curHybrid > 0 && (int)pBtn.Tag == curHybrid;
                        pBtn.BorderThickness = new(sel ? 2 : 1);
                        if (sel) pBtn.BorderBrush = new SolidColorBrush(app.Accent);
                        else pBtn.ClearValue(Control.BorderBrushProperty);
                    }
                }
                foreach (Button kTile in hybridGrid.Children)
                {
                    int tileVk = (int)kTile.Tag;
                    bool sel = curHybrid > 0 && tileVk > 0 && (hybridModBar?.ApplyToKey(tileVk) ?? tileVk) == curHybrid;
                    kTile.BorderThickness = new(sel ? 2 : 1);
                    if (sel) kTile.BorderBrush = new SolidColorBrush(app.Accent);
                    else kTile.ClearValue(Control.BorderBrushProperty);
                }
            }

            int singleListIdx = !curIsCombo ? ToListIndex(index) : -1;
            for (int i = 0; i < values.Length; i++)
            {
                var tile = (Button)panel.Children[i];
                bool sel = curHybrid == 0 && !curIsCombo && i == singleListIdx;
                tile.BorderThickness = new(sel ? 2 : 1);
                if (sel) tile.BorderBrush = new SolidColorBrush(app.Accent);
                else tile.ClearValue(Control.BorderBrushProperty);
            }
        };
        // Defer profile mutation & editor rebuild until the Flyout finishes closing so WinUI never tears down the anchor mid-dismiss.
        var expectedDraft = app.Draft.Working;
        flyout.Closed += (_, _) =>
        {
            if (syncing || !ReferenceEquals(app.Draft.Working, expectedDraft))
            {
                pendingPick = null;
                pendingHybridVk = null;
                pendingTurbo = null;
                return;
            }
            bool changed = false;
            if (allowHybrid && pendingHybridVk is int chosenVk && chosenVk > 0)
            {
                // Apply gamepad clearing FIRST so setting TargetGamepad=0 never erases the newly picked shortcut (M1).
                if (pendingPick is int chosenPad && chosenPad != index)
                {
                    update(chosenPad);
                    changed = true;
                }
                if (chosenVk != getHybrid!())
                {
                    setHybrid!(chosenVk);
                    changed = true;
                }
            }
            else
            {
                if (allowHybrid && pendingHybridVk is int clearedVk && clearedVk != getHybrid!())
                {
                    setHybrid!(clearedVk);
                    changed = true;
                }
                if (pendingPick is int chosen && chosen != index)
                {
                    update(chosen);
                    changed = true;
                }
            }
            if (allowTurbo && pendingTurbo is bool nextTurbo)
            {
                int bit = 1 << turboSource;
                bool wasTurbo = (turboProfile!.TurboMask & bit) != 0;
                if (nextTurbo != wasTurbo)
                {
                    if (nextTurbo) turboProfile.TurboMask |= bit;
                    else turboProfile.TurboMask &= ~bit;
                    changed = true;
                }
            }
            pendingPick = null;
            pendingHybridVk = null;
            pendingTurbo = null;
            if (!changed) return;
            MarkDraftDirty();
            BuildEditor();
        };
        return button;
    }

    void MapRow(Panel page, int sourceIndex, string label, Button target)
    {
        var row = new Grid { ColumnSpacing = 3 };
        row.ColumnDefinitions.Add(new() { Width = new(38) });
        row.ColumnDefinitions.Add(new() { Width = new(16) });
        row.ColumnDefinitions.Add(new());
        var source = new Border
        {
            Height = 38, CornerRadius = new(8), Child = Key(label).Icon(),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
        };
        Describe(source, label);
        if (sourceIndex >= 0)
        {
            sourceBadges[sourceIndex] = source;
            mappingTargetButtons[sourceIndex] = target;
        }
        var arrow = new FontIcon { Glyph = "\uE72A", FontSize = 11, Opacity = .58, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 1); Grid.SetColumn(target, 2);
        row.Children.Add(source); row.Children.Add(arrow); row.Children.Add(target);
        page.Children.Add(row);
    }

    void Choice(Panel page, string label, string[] values, int index, Action<int> update, int width = 134, int sourceIndex = -1, bool modified = false, bool live = false, bool isModifier = false,
        Func<int>? getHybrid = null, Action<int>? setHybrid = null, Profile? turboProfile = null, bool hasInheritOption = false)
    {
        if (sourceIndex >= 0)
        {
            MapRow(page, sourceIndex, label, KeyPicker(label, values, index, update, modified,
                getHybrid: getHybrid, setHybrid: setHybrid, turboProfile: turboProfile, turboSource: turboProfile != null ? sourceIndex : -1, hasInheritOption: hasInheritOption));
            return;
        }
        if (isModifier)
        {
            var modifier = KeyPicker(label, values, index, update, isModifier: true);
            modifier.Width = 96; modifier.HorizontalAlignment = HorizontalAlignment.Left;
            Row(page, label, width, modifier);
            return;
        }
        var box = new PageComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, ItemsSource = values };
        box.SelectedIndex = index;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex >= 0 && !syncing)
            {
                update(box.SelectedIndex);
                if (live) app.ChangeLive(); else MarkDraftDirty();
            }
        };
        Row(page, label, width, box);
    }

    Grid SwitchRow(Panel page, string text, ToggleSwitch control)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -1, 0, 1) };
        row.Children.Add(label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(control, label);
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        page.Children.Add(row);
        return row;
    }

    // Unified right-aligned Settings Card ToggleSwitch across the entire application.
    ToggleSwitch Toggle(Panel page, string label, bool value, Action<bool> update, int width = 220, bool live = false)
    {
        var box = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, Width = 40, IsOn = value, HorizontalAlignment = HorizontalAlignment.Right };
        Describe(box, label);
        box.Toggled += (_, _) =>
        {
            if (!syncing)
            {
                update(box.IsOn);
                if (live) app.ChangeLive(); else MarkDraftDirty();
            }
        };
        SwitchRow(page, label, box);
        return box;
    }

    PageSlider SliderRow(Panel page, string label, int min, int max, int value, Action<int> update, bool live = false, bool bindMotor = false)
    {
        string Caption(int n) => n < 0 ? L.T("跟随", "Auto") : n + "%";
        var slider = new PageSlider { Minimum = min, Maximum = max, StepFrequency = 1, Value = value };
        var row = Row(page, label, 130, slider);
        var number = new TextBlock { Text = Caption(value), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new() { Width = new(54) }); Grid.SetColumn(number, 2); row.Children.Add(number);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, label);
        if (bindMotor) motor = slider;
        slider.ValueChanged += (_, e) =>
        {
            int n = (int)e.NewValue; number.Text = Caption(n);
            if (!syncing)
            {
                update(n);
                AxisView?.Refresh();
                if (live) app.ChangeLive(); else MarkDraftDirty();
            }
        };
        return slider;
    }

    static void ArrangeTiles(Grid grid, double width, int min = 124)
    {
        int count = Math.Clamp((int)((width + 12) / min), 2, 4);
        if (grid.ColumnDefinitions.Count == count) return;
        grid.ColumnDefinitions.Clear(); grid.RowDefinitions.Clear();
        for (int i = 0; i < count; i++) grid.ColumnDefinitions.Add(new());
        for (int k = 0; k < grid.Children.Count; k++)
        {
            if (k % count == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow((FrameworkElement)grid.Children[k], k / count); Grid.SetColumn((FrameworkElement)grid.Children[k], k % count);
        }
    }

    // ==================== DIRECT MODE: DUELSENSE NATIVE 4-CHANNEL AUDIO & HAPTICS GUARD ====================
    void DirectGuardPage(Profile p)
    {
        bool btDirect = app.CurrentTransportIsBt;
        var bannerCard = SupportGroup(
            btDirect ? L.T("原生直连已启用（蓝牙）", "Native Direct Mode Active (Bluetooth)") : L.T("原生直连已启用", "Native Direct Mode Active"),
            "\uE703");
        if (btDirect)
        {
            Hint(bannerCard, L.T("当前为蓝牙原生直连，DualFusion 不接管手柄 HID。Windows 原生蓝牙不支持 4ch 声学触觉，部分游戏在蓝牙直连下也没有震动反馈；如需无线高清触觉/震动与扳机，请切至「DS5 蓝牙全功能」或「Xbox」模式，或改用 USB 有线连接。",
                "Bluetooth Direct releases the physical HID interface. Native Windows Bluetooth does not provide 4ch USB acoustic haptics, and many PC games do not send rumble over native Bluetooth; switch to Wireless Full Mode (DS5) or Xbox, or connect via USB."));
            var btSwitchBtn = new Button
            {
                Content = L.T("切换至蓝牙全功能（DS5）", "Switch to Wireless Full (DS5)"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Left
            };
            btSwitchBtn.Click += async (_, _) =>
            {
                if (app.IsQuitting || !IsLoaded) return;
                try
                {
                    await app.EnableBluetoothFullModeAsync(XamlRoot, RequestedTheme);
                }
                catch { }
            };
            bannerCard.Children.Add(btSwitchBtn);
        }
        else
        {
            Hint(bannerCard, L.T("DualFusion 已完全释放实体手柄 HID 接口，零转换延迟，保留游戏原生自适应扳机、光条与声学触觉。下方音频与麦克风护航不占用 HID，直连期间可持续生效。",
                "DualFusion releases the physical DualSense HID interface with zero translation latency, preserving native adaptive triggers, lightbar, and acoustic haptics. Audio & mic guards run without locking HID."));
        }

        var refreshBtn = new Button { Content = L.T("刷新", "Refresh"), Height = 28, Padding = new(10, 0, 10, 0), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
        var audioCard = SupportGroup(L.T("DualSense 四声道触觉与音频护航（USB）", "DualSense Quad Haptics & Audio Guard (USB)"), "\uE767", refreshBtn);
        var statusLine = new TextBlock { Text = L.T("正在检测 Windows 音频端点…", "Checking Windows audio endpoints…"), FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var detailLine = new TextBlock { Text = "", FontSize = 12, Opacity = .76, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var hijackBar = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = false, IsOpen = false, Visibility = Visibility.Collapsed };
        audioCard.Children.Add(statusLine);
        audioCard.Children.Add(detailLine);
        audioCard.Children.Add(hijackBar);

        var testFeedback = new TextBlock { FontSize = 12, Opacity = .82, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var testQuadBtn = new Button { Content = L.T("测试 4ch 左右触觉", "Test 4ch Haptics"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var testChimeBtn = new Button { Content = L.T("试听扬声器双音", "Speaker Chime") };
        var openSoundBtn = new Button { Content = L.T("打开 Windows 扬声器配置", "Windows Sound") };

        async Task RefreshHealth()
        {
            if (App.Testing)
            {
                statusLine.Text = L.T("4 声道（Quadraphonic）检测就绪", "Quadraphonic (4ch) check ready");
                return;
            }
            refreshBtn.IsEnabled = false;
            try
            {
                var h = await Task.Run(() => AudioGuard.Inspect(preferVirtual: false));
                if (h.InspectFailed)
                {
                    statusLine.Text = L.T("无法读取音频设备状态", "Unable to inspect audio devices");
                    detailLine.Text = L.T("请点击重试，或打开 Windows 声音控制面板手动检查。", "Click Refresh to retry, or open Windows Sound Control Panel.");
                    detailLine.Visibility = Visibility.Visible;
                    hijackBar.IsOpen = false; hijackBar.Visibility = Visibility.Collapsed;
                }
                else if (h.RenderState == EndpointState.Disabled)
                {
                    statusLine.Text = L.T("⚠ DualSense 扬声器已在 Windows 中被禁用", "⚠ DualSense speaker is disabled in Windows");
                    detailLine.Text = L.T("请点击下方「打开 Windows 扬声器配置」→ 右键空白处勾选「显示禁用的设备」→ 启用 Wireless Controller。", "Click “Windows Sound” below → enable “Show Disabled Devices” → re-enable Wireless Controller.");
                    detailLine.Visibility = Visibility.Visible;
                    hijackBar.IsOpen = false; hijackBar.Visibility = Visibility.Collapsed;
                }
                else if (h.RenderState == EndpointState.Ambiguous)
                {
                    statusLine.Text = L.T("⚠ 检测到多个 DualSense 音频设备", "⚠ Multiple DualSense audio endpoints detected");
                    detailLine.Text = L.T("请只保留一只手柄连接 USB 后重试。", "Connect only one DualSense controller over USB and retry.");
                    detailLine.Visibility = Visibility.Visible;
                    hijackBar.IsOpen = false; hijackBar.Visibility = Visibility.Collapsed;
                }
                else if (!h.Found || !h.HasRender)
                {
                    statusLine.Text = L.T("未检测到 DualSense USB 音频设备", "DualSense USB audio device not found");
                    detailLine.Text = L.T("原生高精度触觉需要通过 USB 连接手柄；蓝牙模式下仅支持基础震动。", "Native high-definition haptics require a USB connection; Bluetooth supports basic rumble only.");
                    detailLine.Visibility = Visibility.Visible;
                    hijackBar.IsOpen = false; hijackBar.Visibility = Visibility.Collapsed;
                }
                else
                {
                    statusLine.Text = h.Quadraphonic
                        ? L.F("✓ 4 声道（Quadraphonic）已就绪 · 当前音量 {0}%{1}", "✓ Quadraphonic (4ch) ready · Volume {0}%{1}", h.VolumePercent, h.RenderMuted ? L.T("（已静音！）", " (Muted!)") : "")
                        : L.F("⚠ 当前为 {0} 声道立体声 — 游戏原生触觉可能失效！", "⚠ Currently {0}-channel — native game haptics may not work!", h.Channels);
                    detailLine.Text = h.Quadraphonic
                        ? L.F("{0} · 建议将触觉音量保持在 80%–100% 以获得完整音圈马达振幅。", "{0} · Keep volume at 80%–100% for full voice-coil haptic strength.", h.DeviceName)
                        : L.T("请点下方「打开 Windows 扬声器配置」→ 选中 Wireless Controller → 配置 → 选择「四声道」。", "Click “Windows Sound” below → select Wireless Controller → Configure → choose Quadraphonic.");
                    detailLine.Visibility = Visibility.Visible;

                    if (h.DefaultRenderHijacked || h.DefaultCaptureHijacked)
                    {
                        hijackBar.Message = h.DefaultRenderHijacked && h.DefaultCaptureHijacked
                            ? L.T("Windows 已将默认播放和录音设备切到了手柄，可能导致电脑主音箱无声或语音软件切麦。", "Windows switched both default speaker and mic to the controller.")
                            : h.DefaultRenderHijacked
                                ? L.T("Windows 已将默认播放设备切到了手柄，可能导致电脑主音箱无声。", "Windows switched default playback output to the controller speaker.")
                                : L.T("Windows 已将默认麦克风切到了手柄自带麦。", "Windows switched default microphone to the controller mic.");
                        hijackBar.IsOpen = true; hijackBar.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        hijackBar.IsOpen = false; hijackBar.Visibility = Visibility.Collapsed;
                    }
                }
            }
            catch (Exception ex) { statusLine.Text = L.T("音频检测失败：", "Audio inspection failed: ") + ex.Message; }
            finally { refreshBtn.IsEnabled = true; }
        }

        testQuadBtn.Click += async (_, _) =>
        {
            if (App.Testing) return;
            testQuadBtn.IsEnabled = false;
            testFeedback.Visibility = Visibility.Visible;
            testFeedback.Text = L.T("正在向 3/4 声道发送左 → 右触觉脉冲…", "Sending ch3/4 haptic pulse…");
            app.quickView.Orb.FireSignalPulse(false);
            long startGen = app.CurrentStatusSnapshot.DeviceGeneration;
            try
            {
                testFeedback.Text = await Task.Run(() => AudioGuard.PlayQuadHapticsTest(
                    () => app.engine?.TryWriteDirectUsbRestoreAudioHaptics(startGen) == true));
            }
            catch (Exception ex) { testFeedback.Text = L.T("测试失败：", "Test failed: ") + ex.Message; }
            finally { testQuadBtn.IsEnabled = true; }
        };
        testChimeBtn.Click += async (_, _) =>
        {
            if (App.Testing) return;
            testChimeBtn.IsEnabled = false;
            testFeedback.Visibility = Visibility.Visible;
            testFeedback.Text = L.T("正在播放双音…", "Playing chime…");
            try { testFeedback.Text = await Task.Run(AudioGuard.PlaySpeakerChime); }
            catch (Exception ex) { testFeedback.Text = L.T("试听失败：", "Chime failed: ") + ex.Message; }
            finally { testChimeBtn.IsEnabled = true; }
        };
        openSoundBtn.Click += async (_, _) =>
        {
            try { AudioGuard.OpenSoundControlPanel(); }
            catch (Exception ex) { await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("无法打开声音控制面板", "Cannot Open Sound Control Panel"), ex.Message); }
        };
        refreshBtn.Click += async (_, _) => await RefreshHealth();

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { testQuadBtn, testChimeBtn, openSoundBtn }
        };
        audioCard.Children.Add(actionRow);
        audioCard.Children.Add(testFeedback);

        var volSlider = SliderRow(audioCard, L.T("扬声器 / 触觉音量", "Speaker / Haptics"), -1, 100, p.Speaker, v => p.Speaker = v);
        var boostRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var boost100 = new Button { Content = L.T("一键拉满 100%（保障触觉振幅）", "Boost 100% (Full Haptics)"), Height = 28, Padding = new(10, 0, 10, 0), FontSize = 12 };
        var keepOrig = new Button { Content = L.T("保持系统原音量", "Follow System"), Height = 28, Padding = new(10, 0, 10, 0), FontSize = 12 };
        boost100.Click += (_, _) => { volSlider.Value = 100; };
        keepOrig.Click += (_, _) => { volSlider.Value = -1; };
        boostRow.Children.Add(boost100); boostRow.Children.Add(keepOrig);
        audioCard.Children.Add(boostRow);

        var micCard = SupportGroup(L.T("手柄麦克风护航", "Controller Microphone Guard"), "\uE720");
        Toggle(micCard, L.T("直连方案生效期间自动静音手柄麦克风", "Auto-mute controller mic in Direct mode"), p.MuteMic, v => p.MuteMic = v, 280);
        Hint(micCard, L.T("切出游戏或退出软件时自动恢复原静音状态。", "Restores the previous microphone state when switching apps or exiting."));

        _ = RefreshHealth();
    }

    static string[] StickKeyboardLabels =>
    [
        L.T("关闭", "Off"),
        "WASD",
        L.T("方向键", "Arrow Keys"),
        L.T("鼠标移动", "Mouse Move"),
        L.T("上下滚轮", "Mouse Scroll"),
        L.T("转盘滚轮", "Rotary Dial")
    ];
    static string[] TouchDialLabels =>
    [
        L.T("关闭", "Off"),
        L.T("整块触控板", "Full Touchpad"),
        L.T("左侧区域", "Left Zone"),
        L.T("右侧区域", "Right Zone")
    ];

    // ==================== KEYBOARD MAPPING WITH DIRECT KEY CAPTURE ====================
    void KeyboardPage(Profile p)
    {
        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var applyPresetBtn = new Button
        {
            Content = L.T("桌面预设", "Desktop Preset"),
            Height = 26,
            Padding = new(9, 0, 9, 0),
            CornerRadius = new(4),
            FontSize = 11.5,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        applyPresetBtn.Click += (_, _) =>
        {
            p.ApplyDesktopKeyboardPreset();
            MarkDraftDirty();
            BuildEditor();
        };
        var clearPresetBtn = new Button
        {
            Content = L.T("清空", "Clear"),
            Height = 26,
            Padding = new(9, 0, 9, 0),
            CornerRadius = new(4),
            FontSize = 11.5
        };
        clearPresetBtn.Click += (_, _) =>
        {
            p.ClearKeyboardPreset();
            MarkDraftDirty();
            BuildEditor();
        };
        presetRow.Children.Add(applyPresetBtn);
        presetRow.Children.Add(clearPresetBtn);
        SettingsSection(Page, L.T("摇杆与桌面键鼠", "Sticks & Desktop Mouse"), presetRow);

        static bool UsesStickMouse(Profile prof) =>
            prof.KeyboardLeftStick is StickKeyboardMode.MouseMove or StickKeyboardMode.MouseScroll or StickKeyboardMode.WheelDial ||
            prof.KeyboardRightStick is StickKeyboardMode.MouseMove or StickKeyboardMode.MouseScroll or StickKeyboardMode.WheelDial;

        var stickLabels = StickKeyboardLabels;
        var speedBox = new StackPanel { Spacing = 6, Visibility = UsesStickMouse(p) ? Visibility.Visible : Visibility.Collapsed };
        var leftChoice = new PageComboBox { ItemsSource = stickLabels, SelectedIndex = (int)p.KeyboardLeftStick, Width = 144 };
        var rightChoice = new PageComboBox { ItemsSource = stickLabels, SelectedIndex = (int)p.KeyboardRightStick, Width = 144 };
        leftChoice.SelectionChanged += (_, _) =>
        {
            if (leftChoice.SelectedIndex < 0 || syncing) return;
            p.KeyboardLeftStick = (StickKeyboardMode)leftChoice.SelectedIndex;
            speedBox.Visibility = UsesStickMouse(p) ? Visibility.Visible : Visibility.Collapsed;
            MarkDraftDirty();
        };
        rightChoice.SelectionChanged += (_, _) =>
        {
            if (rightChoice.SelectedIndex < 0 || syncing) return;
            p.KeyboardRightStick = (StickKeyboardMode)rightChoice.SelectedIndex;
            speedBox.Visibility = UsesStickMouse(p) ? Visibility.Visible : Visibility.Collapsed;
            MarkDraftDirty();
        };
        SliderRow(speedBox, L.T("指针 / 滚轮速度", "Pointer / Scroll Speed"), 20, 250, p.KeyboardMouseSpeed, v => p.KeyboardMouseSpeed = v);

        var kbTouchDialChoice = new PageComboBox { ItemsSource = TouchDialLabels, SelectedIndex = (int)p.TouchDial, Width = 144 };
        kbTouchDialChoice.SelectionChanged += (_, _) =>
        {
            if (kbTouchDialChoice.SelectedIndex < 0 || syncing) return;
            p.TouchDial = (TouchDialMode)kbTouchDialChoice.SelectedIndex;
            MarkDraftDirty();
        };
        var kbTouchDialRow = MakeInlineRow("\uE9D9", L.T("触控板转盘", "Touchpad Dial"), null, kbTouchDialChoice, compact: true);
        kbTouchDialRow.Visibility = p.TouchMouse ? Visibility.Visible : Visibility.Collapsed;

        var kbTouchToggle = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, Width = 40, IsOn = p.TouchMouse, HorizontalAlignment = HorizontalAlignment.Right };
        kbTouchToggle.Toggled += (_, _) =>
        {
            if (syncing) return;
            p.TouchMouse = kbTouchToggle.IsOn;
            kbTouchDialRow.Visibility = p.TouchMouse ? Visibility.Visible : Visibility.Collapsed;
            MarkDraftDirty();
        };

        var stickCardRows = new List<FrameworkElement>
        {
            MakeInlineRow("\uE7FC", L.T("左摇杆", "Left Stick"), null, leftChoice, compact: true),
            MakeInlineRow("\uE7FC", L.T("右摇杆", "Right Stick"), null, rightChoice, compact: true),
            speedBox,
            MakeInlineRow("\uE962", L.T("触控板鼠标", "Touchpad Mouse"), null, kbTouchToggle, compact: true),
            kbTouchDialRow
        };
        Page.Children.Add(SettingsGroupCardCompact(stickCardRows.ToArray()));
        Hint(Page, L.T("桌面预设：左摇杆转盘滚轮 · 右摇杆鼠标 · ×/R2 左键 · ○/L2 右键 · R3 中键。",
            "Desktop Preset: L-Stick Rotary Dial · R-Stick Mouse · ×/R2 LMB · ○/L2 RMB · R3 MMB."));

        SettingsSection(Page, L.T("按键与鼠标键映射", "Button & Mouse Bindings"));
        Hint(Page, L.T("点击右侧键帽，可按键盘录入，或通过预设与修饰键勾选组合（支持 Win、Alt+Tab 等系统热键）。",
            "Click any keycap to capture a key, or use presets and modifier toggles (supports Win, Alt+Tab, and system shortcuts)."));
        var grid = MappingTiles = new Grid { ColumnSpacing = 14, RowSpacing = 9 };
        Page.Children.Add(grid);
        for (int i = 0; i < Profile.Sources.Length; i++)
        {
            int source = i;
            string label = Profile.Sources[i];
            var button = new Button { Height = 38, Padding = new(0), MinWidth = 0, CornerRadius = new(8), HorizontalAlignment = HorizontalAlignment.Stretch };
            void Display()
            {
                int code = p.KeyboardKeys[source];
                string shortText = KeyboardOutput.ShortFormat(code);
                button.Content = new TextBlock
                {
                    Text = shortText,
                    FontSize = shortText.Length > 5 ? 10 : shortText.Length > 3 ? 11 : 12.5,
                    Opacity = code == 0 ? .62 : 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(3, 0, 3, 0)
                };
                Describe(button, label + " → " + KeyboardOutput.Format(code));
                button.BorderThickness = new Thickness(code != 0 ? 1.5 : 1);
                if (code != 0) button.BorderBrush = new SolidColorBrush(app.Accent);
                else button.ClearValue(Control.BorderBrushProperty);
            }
            Display();
            var container = new StackPanel { Spacing = 8, Padding = new(10), CornerRadius = new(8), MaxWidth = 424 };
            var choices = new Grid { RowSpacing = 4, ColumnSpacing = 4 };
            Grid? kbPresetStrip = null;
            HotkeyBox.ModifierBar? kbModBar = null;
            var flyout = new Flyout
            {
                Content = container,
                FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
                {
                    Setters = { new Setter(Control.CornerRadiusProperty, new CornerRadius(8)), new Setter(Control.PaddingProperty, new Thickness(0)) }
                }
            };
            button.Flyout = flyout;
            void RefreshKbTiles()
            {
                int cur = p.KeyboardKeys[source];
                foreach (Button tile in choices.Children)
                {
                    int tileVk = (int)tile.Tag;
                    bool selected = (cur == 0 && tileVk == 0) || (cur > 0 && tileVk > 0 && (kbModBar?.ApplyToKey(tileVk) ?? tileVk) == cur);
                    tile.BorderThickness = new(selected ? 2 : 1);
                    if (selected) tile.BorderBrush = new SolidColorBrush(app.Accent);
                    else tile.ClearValue(Control.BorderBrushProperty);
                }
            }
            flyout.Opening += (_, _) =>
            {
                container.RequestedTheme = ActualTheme;
                byte tone = ActualTheme == ElementTheme.Dark ? (byte)36 : (byte)246;
                container.Background = new SolidColorBrush(Color.FromArgb(255, tone, tone, tone));
                if (container.Children.Count == 0)
                {
                    var captureBtn = HotkeyBox.CreateKeyboardCaptureButton(vk =>
                    {
                        flyout.Hide();
                        if (syncing || p.KeyboardKeys[source] == vk) return;
                        p.KeyboardKeys[source] = vk; Display(); MarkDraftDirty();
                    }, hostFlyout: flyout);
                    container.Children.Add(captureBtn);
                    kbPresetStrip = BuildShortcutPresetStrip(p.KeyboardKeys[source], app.Accent, code =>
                    {
                        flyout.Hide();
                        if (syncing || p.KeyboardKeys[source] == code) return;
                        p.KeyboardKeys[source] = code; Display(); MarkDraftDirty();
                    });
                    container.Children.Add(kbPresetStrip);
                    var modBar = kbModBar = new HotkeyBox.ModifierBar(app.Accent, RefreshKbTiles);
                    container.Children.Add(modBar.Root);
                    const int cols = 8;
                    for (int col = 0; col < cols; col++) choices.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    foreach (var entry in KeyboardOutput.Labels)
                    {
                        int key = entry.Key, n = choices.Children.Count;
                        if (n % cols == 0) choices.RowDefinitions.Add(new() { Height = GridLength.Auto });
                        var tile = new Button { Content = entry.Value, Tag = key, Width = 46, Height = 31, Padding = new(0), FontSize = 11.5, CornerRadius = new(4) };
                        tile.Click += (_, _) =>
                        {
                            int bound = modBar.ApplyToKey(key);
                            flyout.Hide();
                            if (syncing || p.KeyboardKeys[source] == bound) return;
                            p.KeyboardKeys[source] = bound; Display(); MarkDraftDirty();
                        };
                        Grid.SetRow(tile, n / cols); Grid.SetColumn(tile, n % cols); choices.Children.Add(tile);
                    }
                    container.Children.Add(new ScrollViewer
                    {
                        MaxHeight = 330,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = choices
                    });
                }
                kbModBar?.SetFromCode(p.KeyboardKeys[source], app.Accent);
                if (kbPresetStrip != null)
                {
                    foreach (Button pBtn in kbPresetStrip.Children)
                    {
                        bool sel = (int)pBtn.Tag == p.KeyboardKeys[source];
                        pBtn.BorderThickness = new(sel ? 2 : 1);
                        if (sel) pBtn.BorderBrush = new SolidColorBrush(app.Accent);
                        else pBtn.ClearValue(Control.BorderBrushProperty);
                    }
                }
                RefreshKbTiles();
            };
            MapRow(grid, source, label, button);
        }
        ArrangeTiles(grid, Page.ActualWidth > 0 ? Page.ActualWidth : 396, 124);
        grid.SizeChanged += (_, args) => ArrangeTiles(grid, args.NewSize.Width, 124);
        Hint(Page, p.Exe == "" ? L.T("全局方案会向前台窗口发送按键。", "Global profile sends keys to the active foreground window.") : L.T("切出应用时自动松键。", "Held keys release automatically when switching windows."));
    }

    internal void SelectMappingLayer(int layerIdx)
    {
        mappingLayerIndex = Math.Clamp(layerIdx, 0, 2);
        if (Route == CompanionRoute.Mapping) BuildEditor(force: true);
    }

    // ==================== GAMEPAD MAPPING (WINUI 3 FLUENT 2: SELECTORBAR + FLAT CARDS) ====================
    void MappingPage(Profile p)
    {
        var sources = Profile.Sources;
        var effMode = app.ModeOf(p);
        var targets = effMode is OutputMode.DSE or OutputMode.DS5 or OutputMode.DS4
            ? (L.IsEnglish
                ? new[] { "None", "× Cross", "○ Circle", "□ Square", "△ Triangle", "↑", "↓", "←", "→", effMode == OutputMode.DS4 ? "Share" : "Create", "Options", "L1", "R1", "L3", "R3", "L2", "R2", "PS" }
                : new[] { "不输出", "× 叉", "○ 圆圈", "□ 方块", "△ 三角", "↑", "↓", "←", "→", effMode == OutputMode.DS4 ? "Share" : "创建", effMode == OutputMode.DS4 ? "Options" : "选项", "L1", "R1", "L3", "R3", "L2", "R2", "PS" })
            : Profile.Targets;

        int altCount = Enumerable.Range(0, sources.Length).Count(i => p.Alternate[i] >= 0 || p.AltHybridKeys[i] > 0) + p.Chords.Count;
        int holdCount = Enumerable.Range(0, sources.Length).Count(i => p.Hold[i] >= 0 || p.HoldHybridKeys[i] > 0);
        int normalModCount = Enumerable.Range(0, sources.Length).Count(i =>
            p.Keys[i] != DefaultProfileRef.Keys[i] || p.HybridKeys[i] > 0 || (p.TurboMask & (1 << i)) != 0);
        int activeModCount = mappingLayerIndex == 0 ? normalModCount : mappingLayerIndex == 1 ? altCount : holdCount;

        // Native WinUI 3 SelectorBar for mapping layers + standard 4px-radius Filter ToggleButton
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new());
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        var layerBar = new SelectorBar { HorizontalAlignment = HorizontalAlignment.Left };
        string[] layerNames =
        [
            normalModCount > 0 ? L.F("普通 ({0})", "Normal ({0})", normalModCount) : L.T("普通映射", "Normal"),
            altCount > 0 ? L.F("组合层 ({0})", "Shift ({0})", altCount) : L.T("组合层", "Shift"),
            holdCount > 0 ? L.F("长按 ({0})", "Hold ({0})", holdCount) : L.T("长按", "Hold")
        ];
        for (int i = 0; i < 3; i++)
            layerBar.Items.Add(new SelectorBarItem { Text = layerNames[i], Tag = i });
        layerBar.SelectedItem = layerBar.Items[Math.Clamp(mappingLayerIndex, 0, 2)];
        layerBar.SelectionChanged += (_, _) =>
        {
            if (layerBar.SelectedItem?.Tag is int next && next != mappingLayerIndex)
            {
                mappingLayerIndex = next;
                BuildEditor();
            }
        };

        var diffToggle = new ToggleButton
        {
            IsChecked = onlyModifiedFilter,
            Height = 30,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = "\uE71C", FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = activeModCount > 0 ? L.F("仅看已改 ({0})", "Edited ({0})", activeModCount) : L.T("仅看已改", "Edited"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        diffToggle.Click += (_, _) => { onlyModifiedFilter = diffToggle.IsChecked == true; BuildEditor(); };

        toolbar.Children.Add(layerBar);
        Grid.SetColumn(diffToggle, 1);
        toolbar.Children.Add(diffToggle);
        Page.Children.Add(toolbar);

        // Layer-specific options grouped cleanly in one flat Win11 SettingsGroupCardCompact
        var optionRows = new List<FrameworkElement>();
        if (mappingLayerIndex == 0)
        {
            if (p.Xbox)
            {
                GuideMethod[] methods = [GuideMethod.Auto, GuideMethod.Native, GuideMethod.GameBar, GuideMethod.Disabled];
                var guideBox = new PageComboBox
                {
                    ItemsSource = new[] { L.T("自动打开 Game Bar", "Auto Game Bar"), L.T("原生 Xbox Guide", "Native Xbox Guide"), L.T("兼容呼出 Game Bar", "Game Bar fallback"), L.T("关闭", "Disabled") },
                    SelectedIndex = Math.Max(0, Array.IndexOf(methods, p.Guide)),
                    Width = 172
                };
                guideBox.SelectionChanged += (_, _) =>
                {
                    if (guideBox.SelectedIndex < 0 || syncing) return;
                    p.Guide = methods[guideBox.SelectedIndex];
                    MarkDraftDirty();
                };
                optionRows.Add(MakeInlineRow("\uE7FC", L.T("PS / Guide 键", "PS / Guide Button"), null, guideBox, compact: true));
            }
            var touchBox = new PageComboBox
            {
                ItemsSource = new[] { L.T("整板按压", "Whole Pad"), L.T("左右分区", "Left / Right Split") },
                SelectedIndex = p.IsTouchSplit ? 1 : 0,
                Width = 172
            };
            touchBox.SelectionChanged += (_, _) =>
            {
                if (touchBox.SelectedIndex < 0 || syncing) return;
                bool split = touchBox.SelectedIndex == 1;
                if (split == p.IsTouchSplit) return;
                p.SetTouchSplit(split);
                MarkDraftDirty();
                BuildEditor();
            };
            optionRows.Add(MakeInlineRow("\uE962", L.T("触控板按压", "Touchpad Click"), null, touchBox, compact: true));
        }
        else if (mappingLayerIndex == 1)
        {
            var modifier = KeyPicker(L.T("修饰键", "Shift Key"), new[] { L.T("关闭组合层", "Layer Off") }.Concat(sources).ToArray(), p.Shift, v => p.Shift = v, isModifier: true);
            modifier.Width = 112;
            optionRows.Add(MakeInlineRow("\uE765", L.T("修饰键", "Shift Key"), L.T("普通映射设为「不输出」可防单按触发", "Set Normal to None to prevent single-press"), modifier, compact: true));
        }
        else
        {
            int[] msOptions = [200, 300, 400, 600, 800, 1000];
            var holdBox = new PageComboBox
            {
                ItemsSource = new[] { "200 ms", "300 ms", "400 ms", "600 ms", "800 ms", "1000 ms" },
                SelectedIndex = Math.Max(0, Array.IndexOf(msOptions, p.HoldMs)),
                Width = 112
            };
            holdBox.SelectionChanged += (_, _) =>
            {
                if (holdBox.SelectedIndex < 0 || syncing) return;
                p.HoldMs = msOptions[holdBox.SelectedIndex];
                MarkDraftDirty();
            };
            optionRows.Add(MakeInlineRow("\uE916", L.T("长按阈值", "Hold Delay"), L.T("配置长按后，短按改为松开时触发", "Short press fires on release when Hold is set"), holdBox, compact: true));
        }
        if (optionRows.Count > 0)
            Page.Children.Add(SettingsGroupCardCompact(optionRows.ToArray()));

        if (mappingLayerIndex == 1)
        {
            var addChordBtn = new Button
            {
                Content = L.T("+ 添加组合", "+ Add Chord"),
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(4),
                FontSize = 11.5,
                IsEnabled = p.Chords.Count < Profile.MaxChords
            };
            addChordBtn.Click += (_, _) =>
            {
                if (p.Chords.Count >= Profile.MaxChords) return;
                (int a, int b)[] defaults = [(12, 13), (10, 11), (8, 9), (14, 15), (0, 3), (1, 2)];
                var pick = defaults.FirstOrDefault(pair => !p.Chords.Any(c => (c.KeyA == pair.a && c.KeyB == pair.b) || (c.KeyA == pair.b && c.KeyB == pair.a)));
                if (pick.a == 0 && pick.b == 0) pick = (12, 13);
                p.Chords.Add(new ChordBinding(pick.a, pick.b, 0, KeyboardOutput.PresetSteamScreenshot));
                MarkDraftDirty();
                BuildEditor();
            };
            SettingsSection(Page, L.T("双键同时组合（Chord）", "Two-Key Chords"), addChordBtn);
            if (p.Chords.Count == 0)
            {
                Page.Children.Add(SettingsCard(new TextBlock
                {
                    Text = L.T("同时按下任意两键触发手柄键或电脑组合键（如 L3+R3 截图 / NVIDIA 即时回放，直连与虚拟模式均生效）。",
                        "Press any two buttons together to trigger a gamepad key or PC shortcut (e.g. L3+R3 screenshot / replay; works in Direct & virtual modes)."),
                    FontSize = 11.5,
                    Opacity = 0.70,
                    TextWrapping = TextWrapping.Wrap
                }, new Thickness(12, 8, 12, 8)));
            }
            else
            {
                var chordRows = new List<FrameworkElement>(p.Chords.Count);
                for (int cIdx = 0; cIdx < p.Chords.Count; cIdx++)
                {
                    int ci = cIdx;
                    var ch = p.Chords[ci];
                    var row = new Grid { ColumnSpacing = 5 };
                    row.ColumnDefinitions.Add(new() { Width = new GridLength(90) });
                    row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new() { Width = new GridLength(90) });
                    row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new());
                    row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

                    var boxA = new PageComboBox { ItemsSource = sources, SelectedIndex = Math.Clamp(ch.KeyA, 0, sources.Length - 1), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                    var boxB = new PageComboBox { ItemsSource = sources, SelectedIndex = Math.Clamp(ch.KeyB, 0, sources.Length - 1), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                    boxA.SelectionChanged += (_, _) =>
                    {
                        if (syncing || boxA.SelectedIndex < 0 || ci >= p.Chords.Count) return;
                        var cur = p.Chords[ci];
                        int na = boxA.SelectedIndex;
                        if (na == cur.KeyA) return;
                        int nb = na == cur.KeyB ? cur.KeyA : cur.KeyB;
                        p.Chords[ci] = cur with { KeyA = na, KeyB = nb };
                        MarkDraftDirty();
                        if (nb != cur.KeyB) BuildEditor();
                    };
                    boxB.SelectionChanged += (_, _) =>
                    {
                        if (syncing || boxB.SelectedIndex < 0 || ci >= p.Chords.Count) return;
                        var cur = p.Chords[ci];
                        int nb = boxB.SelectedIndex;
                        if (nb == cur.KeyB) return;
                        int na = nb == cur.KeyA ? cur.KeyB : cur.KeyA;
                        p.Chords[ci] = cur with { KeyA = na, KeyB = nb };
                        MarkDraftDirty();
                        if (na != cur.KeyA) BuildEditor();
                    };

                    var plus = new TextBlock { Text = "+", FontSize = 12, Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center };
                    var arrow = new FontIcon { Glyph = "\uE72A", FontSize = 10, Opacity = 0.58, VerticalAlignment = VerticalAlignment.Center };
                    var picker = KeyPicker(
                        $"{sources[ch.KeyA]} + {sources[ch.KeyB]}",
                        targets,
                        GamepadCombo.IsValid(ch.TargetGamepad) ? ch.TargetGamepad : 0,
                        v => { if (ci < p.Chords.Count && p.Chords[ci].KeyA == ch.KeyA && p.Chords[ci].KeyB == ch.KeyB) p.Chords[ci] = p.Chords[ci] with { TargetGamepad = v, TargetKey = 0 }; },
                        modified: ch.TargetGamepad > 0 || ch.TargetKey > 0,
                        getHybrid: () => ci < p.Chords.Count && p.Chords[ci].KeyA == ch.KeyA && p.Chords[ci].KeyB == ch.KeyB ? p.Chords[ci].TargetKey : 0,
                        setHybrid: vk => { if (ci < p.Chords.Count && p.Chords[ci].KeyA == ch.KeyA && p.Chords[ci].KeyB == ch.KeyB) p.Chords[ci] = p.Chords[ci] with { TargetKey = vk, TargetGamepad = vk > 0 ? 0 : p.Chords[ci].TargetGamepad }; });
                    picker.Height = 32;

                    var delBtn = new Button
                    {
                        Width = 28,
                        Height = 28,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(4),
                        Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                        Content = new FontIcon { Glyph = "\uE711", FontFamily = GlassBackdrop.IconFont, FontSize = 10.5 }
                    };
                    Describe(delBtn, L.T("删除组合", "Remove chord"));
                    delBtn.Click += (_, _) =>
                    {
                        if (ci < p.Chords.Count)
                        {
                            p.Chords.RemoveAt(ci);
                            MarkDraftDirty();
                            BuildEditor();
                        }
                    };

                    row.Children.Add(boxA);
                    Grid.SetColumn(plus, 1); row.Children.Add(plus);
                    Grid.SetColumn(boxB, 2); row.Children.Add(boxB);
                    Grid.SetColumn(arrow, 3); row.Children.Add(arrow);
                    Grid.SetColumn(picker, 4); row.Children.Add(picker);
                    Grid.SetColumn(delBtn, 5); row.Children.Add(delBtn);
                    chordRows.Add(row);
                }
                Page.Children.Add(SettingsGroupCardCompact(chordRows.ToArray()));
            }
        }

        bool IsModified(int idx) => mappingLayerIndex switch
        {
            0 => p.Keys[idx] != DefaultProfileRef.Keys[idx] || p.HybridKeys[idx] > 0 || (p.TurboMask & (1 << idx)) != 0,
            1 => p.Alternate[idx] >= 0 || p.AltHybridKeys[idx] > 0,
            _ => p.Hold[idx] >= 0 || p.HoldHybridKeys[idx] > 0
        };

        void AddKeyGroup(Panel host, string? title, int[] indices, bool setPrimaryTiles = false, FrameworkElement? trailing = null)
        {
            var filtered = onlyModifiedFilter ? indices.Where(IsModified).ToArray() : indices;
            if (filtered.Length == 0) return;
            if (!string.IsNullOrEmpty(title))
                SettingsSection(host, title, trailing);
            var grid = new Grid { ColumnSpacing = 14, RowSpacing = 8 };
            if (setPrimaryTiles) MappingTiles = grid;
            host.Children.Add(grid);
            foreach (int i in filtered)
            {
                int key = i;
                bool mod = IsModified(i);
                if (mappingLayerIndex == 0)
                {
                    var list = i == 17 && p.Virtual && !p.Xbox
                        ? targets.Select((t, n) => n == 9 ? L.T("触板按下", "Touchpad") : t).ToArray()
                        : targets;
                    Choice(grid, sources[i], list, p.Keys[i], v => p.Keys[key] = v, 84, sourceIndex: i, modified: mod,
                        getHybrid: () => p.HybridKeys[key], setHybrid: v => p.HybridKeys[key] = v, turboProfile: p);
                }
                else
                {
                    var map = mappingLayerIndex == 1 ? p.Alternate : p.Hold;
                    var hybridArr = mappingLayerIndex == 1 ? p.AltHybridKeys : p.HoldHybridKeys;
                    var list = new[] { mappingLayerIndex == 1 ? L.T("沿用普通", "Inherit") : L.T("无长按", "No Hold") }.Concat(targets).ToArray();
                    Choice(grid, sources[i], list, map[i], v => map[key] = v, 84, sourceIndex: i, modified: mod,
                        getHybrid: () => hybridArr[key], setHybrid: v => hybridArr[key] = v, hasInheritOption: true);
                }
            }
            ArrangeTiles(grid, Page.ActualWidth > 0 ? Page.ActualWidth : 396);
            grid.SizeChanged += (_, args) => ArrangeTiles(grid, args.NewSize.Width);
        }

        // Structured Ergonomic Groups
        AddKeyGroup(Page, L.T("面键与方向键", "Face & D-Pad"), [0, 1, 2, 3, 4, 5, 6, 7], setPrimaryTiles: true);
        AddKeyGroup(Page, L.T("肩键、扳机与摇杆", "Bumpers, Triggers & Sticks"), [10, 11, 14, 15, 12, 13]);
        int[] sysKeys = mappingLayerIndex == 0
            ? (p.IsTouchSplit ? [8, 9, 16, 18, 23, 24] : [8, 9, 16, 18, 17])
            : [8, 9, 16, 18, 17, 23, 24];
        AddKeyGroup(Page, L.T("系统与触控板", "System & Touchpad"), sysKeys);

        // Touchpad 4-Way Swipe Gestures (mapping-centric shortcuts; works in both Direct and Virtual modes!)
        SwipeToggle = null;
        if (mappingLayerIndex == 0)
        {
            var swipeDetails = new StackPanel { Spacing = 6, Visibility = p.TouchSwipe ? Visibility.Visible : Visibility.Collapsed };
            var swipeToggle = SwipeToggle = new ToggleSwitch
            {
                OffContent = "",
                OnContent = "",
                MinWidth = 0,
                Width = 40,
                IsOn = p.TouchSwipe,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Describe(swipeToggle, L.T("启用触控板四向轻扫手势", "Enable 4-way touchpad swipes"));
            swipeToggle.Toggled += (_, _) =>
            {
                if (syncing || p.TouchSwipe == swipeToggle.IsOn) return;
                p.TouchSwipe = swipeToggle.IsOn;
                if (p.TouchSwipe) p.TouchMouse = false; // mutually exclusive with Touchpad Mouse
                swipeDetails.Visibility = p.TouchSwipe ? Visibility.Visible : Visibility.Collapsed;
                MarkDraftDirty();
            };
            string swipeSub = p.TouchMouse
                ? L.T("当前启用了触控板鼠标，开启轻扫将自动关闭触控板鼠标", "Touchpad Mouse is active; enabling swipes turns it off")
                : effMode == OutputMode.Direct
                    ? L.T("直连模式下可触发电脑键盘/组合键；手柄按键需切至虚拟模式", "Direct mode triggers PC keys/shortcuts; gamepad buttons require a virtual mode")
                    : L.T("单指上/下/左/右轻扫触发手柄按键或电脑组合键", "1-finger swipes trigger gamepad keys or PC shortcuts");
            var swipeHeader = MakeInlineRow("\uE962", L.T("触控板四向轻扫", "4-Way Touchpad Swipes"), swipeSub, swipeToggle, compact: true);

            string[] swipeDirs = [L.T("↑ 上滑", "↑ Swipe Up"), L.T("↓ 下滑", "↓ Swipe Down"), L.T("← 左滑", "← Swipe Left"), L.T("→ 右滑", "→ Swipe Right")];
            var swipeGrid = new Grid { ColumnSpacing = 12, RowSpacing = 6 };
            swipeGrid.ColumnDefinitions.Add(new());
            swipeGrid.ColumnDefinitions.Add(new());
            swipeGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            swipeGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (int d = 0; d < 4; d++)
            {
                int dir = d;
                var cell = new Grid { ColumnSpacing = 6 };
                cell.ColumnDefinitions.Add(new() { Width = new GridLength(L.IsEnglish ? 86 : 62) });
                cell.ColumnDefinitions.Add(new());
                cell.Children.Add(new TextBlock { Text = swipeDirs[dir], FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                var picker = KeyPicker(
                    swipeDirs[dir],
                    targets,
                    GamepadCombo.IsValid(p.TouchSwipeTargets[dir]) ? p.TouchSwipeTargets[dir] : 0,
                    v => { p.TouchSwipeTargets[dir] = v; p.TouchSwipeKeys[dir] = 0; },
                    modified: p.TouchSwipeTargets[dir] > 0 || p.TouchSwipeKeys[dir] > 0,
                    getHybrid: () => p.TouchSwipeKeys[dir],
                    setHybrid: vk => { p.TouchSwipeKeys[dir] = vk; if (vk > 0) p.TouchSwipeTargets[dir] = 0; });
                picker.Height = 32;
                Grid.SetColumn(picker, 1);
                cell.Children.Add(picker);
                Grid.SetRow(cell, dir / 2);
                Grid.SetColumn(cell, dir % 2);
                swipeGrid.Children.Add(cell);
            }
            swipeDetails.Margin = new Thickness(RowIconIndent, 0, 0, 0);
            swipeDetails.Children.Add(swipeGrid);
            Page.Children.Add(SettingsCard(new StackPanel { Spacing = 8, Children = { swipeHeader, swipeDetails } }, new Thickness(12, 8, 12, 8)));
        }

        // Flat DualSense Edge Extension Section (zero heavy Win10 Expander box!)
        int[] edgeKeys = [19, 20, 21, 22];
        int[] visibleEdge = onlyModifiedFilter ? edgeKeys.Where(IsModified).ToArray() : edgeKeys;
        if (visibleEdge.Length > 0)
        {
            bool edgeConnected = ProtocolTheme.IsEdge(app.engine?.Current.Model);
            bool hasEdgeConfig = edgeKeys.Any(IsModified);
            bool expanded = edgeKeysExpanded ?? (edgeConnected || hasEdgeConfig);
            string edgeTitle = edgeConnected
                ? L.T("DualSense Edge · 背键与 Fn", "DualSense Edge · Paddles & Fn")
                : L.T("DualSense Edge 扩展键", "DualSense Edge Extra Keys");

            var edgeGridHost = new StackPanel { Spacing = 8, Visibility = expanded ? Visibility.Visible : Visibility.Collapsed };
            AddKeyGroup(edgeGridHost, null, visibleEdge);

            var toggleChevron = new FontIcon { Glyph = expanded ? "\uE70E" : "\uE70D", FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
            var toggleLabel = new TextBlock { Text = expanded ? L.T("收起", "Hide") : L.T("展开", "Show"), FontSize = 11.5, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center };
            var toggleBtn = new Button
            {
                Height = 24,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(4),
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { toggleLabel, toggleChevron } }
            };
            toggleBtn.Click += (_, _) =>
            {
                expanded = !expanded;
                edgeKeysExpanded = expanded;
                edgeGridHost.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                toggleChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
                toggleLabel.Text = expanded ? L.T("收起", "Hide") : L.T("展开", "Show");
            };
            SettingsSection(Page, edgeTitle, toggleBtn);
            Page.Children.Add(edgeGridHost);
        }

        if (onlyModifiedFilter && sourceBadges.Count == 0)
            Hint(Page, L.T("当前层级没有修改过任何按键。", "No modified bindings in this layer."));
        else
            Hint(Page, L.T("点击任意目标键可设为单键、2~4 键手柄组合（如 ↓+X）或键鼠快捷键；按下实体按键可高亮源键。",
                "Click any target tile to bind a single button, 2–4 button gamepad combo (e.g. ↓+X), or PC shortcut; press any physical button to highlight its source."));
    }

    // ==================== WIN11 SETTINGS FLAT ROW HELPERS (ZERO NESTED BOXES) ====================

    static TextBlock SettingsSection(Panel host, string title, FrameworkElement? trailing = null)
    {
        var label = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (trailing == null)
        {
            label.Margin = new Thickness(2, host.Children.Count == 0 ? 0 : 6, 0, 1);
            host.Children.Add(label);
        }
        else
        {
            var bar = new Grid
            {
                Margin = new Thickness(2, host.Children.Count == 0 ? 0 : 6, 0, 1),
                ColumnSpacing = 8
            };
            bar.ColumnDefinitions.Add(new());
            bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            bar.Children.Add(label);
            Grid.SetColumn(trailing, 1);
            bar.Children.Add(trailing);
            host.Children.Add(bar);
        }
        return label;
    }

    Border SettingsCard(FrameworkElement content, Thickness? padding = null)
    {
        bool isDark = ActualTheme == ElementTheme.Dark;
        return new Border
        {
            Padding = padding ?? new Thickness(12, 7, 12, 7),
            CornerRadius = new CornerRadius(6),
            Background = GlassBackdrop.CardFill(isDark, app.Look.Glass),
            BorderBrush = GlassBackdrop.CardStroke(isDark),
            BorderThickness = new Thickness(1),
            Child = content
        };
    }

    Border SettingsGroupCard(params FrameworkElement[] rows) => SettingsGroupCardStyled(5, new Thickness(12, 8, 12, 8), rows);

    Border SettingsGroupCardCompact(params FrameworkElement[] rows) => SettingsGroupCardStyled(3, new Thickness(12, 5, 12, 5), rows);

    Border SettingsGroupCardStyled(int dividerMarginY, Thickness padding, params FrameworkElement[] rows)
    {
        var stack = new StackPanel { Spacing = 0 };
        bool isDark = ActualTheme == ElementTheme.Dark;
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0)
            {
                var row = rows[i];
                var div = new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, dividerMarginY, 0, dividerMarginY),
                    Background = GlassBackdrop.SubtleDividerBrush(isDark),
                    Visibility = row.Visibility
                };
                row.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (s, _) => div.Visibility = ((UIElement)s).Visibility);
                stack.Children.Add(div);
            }
            stack.Children.Add(rows[i]);
        }
        return SettingsCard(stack, padding);
    }

    const double RowIconColWidth = 18;
    const double RowIconSpacing = 10;
    const double RowIconIndent = RowIconColWidth + RowIconSpacing;
    const double RowIconFontSize = 14;
    const double RowTitleFontSize = 12.5;
    const double RowSubtitleFontSize = 11;

    static Grid MakeInlineRow(string? glyph, string title, string? subtitle, FrameworkElement trailing, bool compact = false) =>
        MakeInlineRowIcon(
            string.IsNullOrEmpty(glyph)
                ? null
                : new FontIcon { Glyph = glyph, FontFamily = GlassBackdrop.IconFont, FontSize = RowIconFontSize, Opacity = 0.82, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center },
            title, subtitle, trailing, out _, compact);

    static Grid MakeInlineRowIcon(FrameworkElement? icon, string title, string? subtitle, FrameworkElement trailing, bool compact = false) =>
        MakeInlineRowIcon(icon, title, subtitle, trailing, out _, compact);

    static Grid MakeInlineRowIcon(FrameworkElement? icon, string title, string? subtitle, FrameworkElement trailing, out TextBlock? subtitleBlock, bool compact = false, double? minHeightOverride = null)
    {
        double minH = minHeightOverride ?? (compact ? (subtitle == null ? 26 : 32) : (subtitle == null ? 30 : 34));
        var grid = new Grid { ColumnSpacing = RowIconSpacing, MinHeight = minH };
        int col = 0;
        if (icon != null)
        {
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(RowIconColWidth) });
            icon.VerticalAlignment = VerticalAlignment.Center;
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(icon, col++);
            grid.Children.Add(icon);
        }
        grid.ColumnDefinitions.Add(new());
        // Compensate YaHei / Segoe UI top-heavy ascent metrics (~1 DIP) with net-zero height change so text aligns optically with icons & controls.
        var textCol = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -1, 0, 1) };
        textCol.Children.Add(new TextBlock { Text = title, FontSize = RowTitleFontSize, TextTrimming = TextTrimming.CharacterEllipsis });
        if (subtitle != null)
        {
            subtitleBlock = new TextBlock { Text = subtitle, FontSize = RowSubtitleFontSize, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis };
            textCol.Children.Add(subtitleBlock);
        }
        else
        {
            subtitleBlock = null;
        }
        Grid.SetColumn(textCol, col++);
        grid.Children.Add(textCol);
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        trailing.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(trailing, col);
        grid.Children.Add(trailing);
        return grid;
    }

    ToggleSwitch CreateBoundToggle(string label, bool enabled, Action<bool> apply)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = enabled,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Describe(toggle, label);
        bool rollback = false;
        toggle.Toggled += async (_, _) =>
        {
            if (rollback) return;
            try { apply(toggle.IsOn); }
            catch (Exception ex)
            {
                rollback = true; toggle.IsOn = !toggle.IsOn; rollback = false;
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("无法保存设置", "Cannot Save Setting"), ex.Message);
            }
        };
        return toggle;
    }

    Border SettingsRow(Panel host, string? glyph, string title, string? subtitle, FrameworkElement trailing, out TextBlock? subtitleBlock, double minHeight = 38)
    {
        var icon = string.IsNullOrEmpty(glyph)
            ? null
            : new FontIcon { Glyph = glyph, FontFamily = GlassBackdrop.IconFont, FontSize = RowIconFontSize, Opacity = 0.82, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var grid = MakeInlineRowIcon(icon, title, subtitle, trailing, out subtitleBlock, compact: false, minHeightOverride: Math.Max(24, minHeight - 12));
        var card = SettingsCard(grid, new Thickness(12, 6, 12, 6));
        host.Children.Add(card);
        return card;
    }

    Border SettingsRow(Panel host, string? glyph, string title, string? subtitle, FrameworkElement trailing, double minHeight = 38) =>
        SettingsRow(host, glyph, title, subtitle, trailing, out _, minHeight);

    ToggleSwitch SettingsToggleRow(Panel host, string? glyph, string title, string? subtitle, bool enabled, Action<bool> apply, FrameworkElement? extraAction = null)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = enabled,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Describe(toggle, title);
        FrameworkElement trailing = extraAction == null
            ? toggle
            : new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { extraAction, toggle }
            };
        SettingsRow(host, glyph, title, subtitle, trailing, minHeight: subtitle == null ? 36 : 42);
        bool rollback = false;
        toggle.Toggled += async (_, _) =>
        {
            if (rollback) return;
            try { apply(toggle.IsOn); }
            catch (Exception ex)
            {
                rollback = true; toggle.IsOn = !toggle.IsOn; rollback = false;
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("无法保存设置", "Cannot Save Setting"), ex.Message);
            }
        };
        return toggle;
    }

    internal void BuildEditor(bool force = false)
    {
        if (!editor) return;
        FlushPendingTriggerCommit();
        if (Route == CompanionRoute.None || (!force && !window.AppWindow.IsVisible))
        {
            EditorPending = true;
            return;
        }
        EditorPending = false;
        var p = Edited;
        if (!app.Draft.Matches(p)) app.Draft.Bind(p);
        var draft = app.Draft.Working;
        motor = null; componentRows = null; diag = null; diagDetail = null; readings = null; readSticks = null; readTriggers = null; readButtons = null; readingsGrid = null; managedState = null;
        CheckUpdate = null; InstallUpdate = null; updateText = null; AutoUpdate = null; UpdateChannel = null; DebugExport = null;
        LoginToggle = null; SilentToggle = null; AdminToggle = null; HudToggle = null; TrayScrollToggle = null; swatch = null;
        Array.Clear(BindingButtons);
        MappingTiles = null; SwipeToggle = null; PlayerLedBatteryToggle = null; OverrideNativeTriggersToggle = null; FeelLightingRowCountForSmoke = 0; AxisView = null;
        sourceBadges.Clear();
        mappingTargetButtons.Clear();
        AdaptiveSwitch = GlobalOverride = null; TriggerScope = null; EffectMode = new PageComboBox[2];
        Page.Children.Clear();
        Heading();

        if (Route is CompanionRoute.Log or CompanionRoute.SettingsDebug)
        {
            MountEmbeddedLog();
            return;
        }

        if (Route == CompanionRoute.Profiles)
        {
            ProfilesPage();
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }

        if (Route == CompanionRoute.Telemetry)
        {
            Telemetry ??= new TelemetryView(app, this);
            Telemetry.Build(telemetryTabIndex, Page, TelemetryFooterText, TelemetryFooterActions);
            Telemetry.Render(app.CurrentStatusSnapshot, TelemetryFooterText);
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }

        if (Route == CompanionRoute.BtDebug)
        {
            BtDebug ??= new BtDebugView(app, this);
            BtDebug.Build(Page);
            BtDebug.Render(app.CurrentStatusSnapshot);
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }

        if (Route == CompanionRoute.SettingsGeneral)
        {
            GeneralPage();
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }
        if (Route == CompanionRoute.SettingsAppearance)
        {
            ThemePage();
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }
        if (Route == CompanionRoute.SettingsDrivers)
        {
            DriversPage(p); app.RefreshInfo();
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }
        if (Route == CompanionRoute.SettingsAbout)
        {
            AboutPage();
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }

        var effMode = app.ModeOf(p);
        if (effMode == OutputMode.Direct && Route is not (CompanionRoute.Mapping or CompanionRoute.Axes))
        {
            DirectGuardPage(p);
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }

        if (effMode == OutputMode.Direct && Route is CompanionRoute.Mapping or CompanionRoute.Axes)
        {
            bool btNow = app.CurrentTransportIsBt;
            OutputMode switchTarget = btNow ? OutputMode.DS5 : OutputMode.XInput;
            var switchBtn = new Button
            {
                Content = btNow ? L.T("切至 DS5", "Switch to DS5") : L.T("切至虚拟手柄", "Switch to Xbox"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(4),
                FontSize = 11.5,
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };
            switchBtn.Click += (_, _) =>
            {
                app.Mode(switchTarget);
                BuildEditor(force: true);
            };
            Page.Children.Add(SettingsCard(
                MakeInlineRow("\uE946", L.T("当前为原生直连，手柄单键/组合键映射暂未生效", "Direct mode active — gamepad remaps & combos paused"),
                    L.T("原生直连无法改写手柄硬件输入，请切至 Xbox / DS5 / DS4 生效；键鼠快捷键直连下仍可用",
                        "Direct mode cannot rewrite controller HID; switch to Xbox / DS5 / DS4 for gamepad remaps & combos (PC shortcuts still work)"), switchBtn, compact: true),
                new Thickness(10, 6, 10, 6)));
        }

        if (effMode == OutputMode.Keyboard || Route == CompanionRoute.KeyboardMapping)
        {
            if (Route == CompanionRoute.Axes)
            {
                Header(Page, L.T("扳机触发阈值", "Trigger Threshold"));
                SliderRow(Page, L.T("扳机死区", "Trigger Deadzone"), 0, 90, draft.Trigger, v => draft.Trigger = v);
                AddPreview(draft, OutputMode.Keyboard);
                Hint(Page, L.T("预览仅显示扳机状态，点右下角「保存」生效。", "Preview shows live trigger bars. Click Save to apply."));
            }
            else
            {
                KeyboardPage(draft);
            }
            RefreshDraftFooter();
            Scroll.ChangeView(null, 0, null, true);
            Rise(Page);
            return;
        }

        if (Route == CompanionRoute.Mapping)
        {
            MappingPage(draft);
        }
        else if (Route == CompanionRoute.Axes)
        {
            SliderRow(Page, L.T("左摇杆死区", "L-Stick Deadzone"), 0, 50, draft.Left, v => draft.Left = v);
            SliderRow(Page, L.T("左摇杆外满偏", "L-Stick Outer"), 60, 100, draft.LeftOuter, v => draft.LeftOuter = v);
            SliderRow(Page, L.T("右摇杆死区", "R-Stick Deadzone"), 0, 50, draft.Right, v => draft.Right = v);
            SliderRow(Page, L.T("右摇杆外满偏", "R-Stick Outer"), 60, 100, draft.RightOuter, v => draft.RightOuter = v);
            SliderRow(Page, L.T("扳机死区", "Trigger Deadzone"), 0, 90, draft.Trigger, v => draft.Trigger = v);
            Toggle(Page, L.T("扳机快速触发 (Rapid Trigger)", "Trigger Rapid Trigger"), draft.RapidTrigger, v => { draft.RapidTrigger = v; AxisView?.Refresh(); });
            var curveSlider = SliderRow(Page, L.T("响应曲线", "Response Curve"), 50, 250, draft.Curve, v => draft.Curve = v);

            var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new(0, -2, 0, 2) };
            foreach (var (name, val) in new[] { (L.T("敏捷 75%", "Snappy 75%"), 75), (L.T("线性 100%", "Linear 100%"), 100), (L.T("微瞄 150%", "Precision 150%"), 150) })
            {
                var pill = new Button { Content = name, Height = 28, Padding = new(10, 0, 10, 0), CornerRadius = new(4), FontSize = 12 };
                pill.Click += (_, _) => { curveSlider.Value = val; };
                presets.Children.Add(pill);
            }
            Page.Children.Add(presets);

            AddPreview(draft, effMode);
            Toggle(Page, L.T("反转右摇杆 Y 轴", "Invert Right Stick Y"), draft.Flip, v => { draft.Flip = v; AxisView?.Refresh(); });
            Toggle(Page, L.T("交换左右摇杆", "Swap Left & Right Sticks"), draft.Swap, v => { draft.Swap = v; AxisView?.Refresh(); });
        }
        else if (Route == CompanionRoute.Feel)
        {
            // Section 1: Lighting & Audio (BT Composite DS5/DSE also exposes explicit BT audio route & mic)
            bool btCompositeFeel = app.CurrentTransportIsBt && effMode is OutputMode.DS5 or OutputMode.DSE;
            SettingsSection(Page, btCompositeFeel
                ? L.T("灯效与蓝牙音频", "Lighting & BT Audio")
                : L.T("灯效与麦克风", "Lighting & Mic"));
            var lightChoice = new PageComboBox
            {
                ItemsSource = new[] { L.T("不接管", "Default"), L.T("蓝色", "Blue"), L.T("青绿", "Teal"), L.T("紫色", "Purple"), L.T("橙色", "Orange"), L.T("熄灭", "Off") },
                SelectedIndex = p.Light,
                Width = 120
            };
            lightChoice.SelectionChanged += (_, _) =>
            {
                if (lightChoice.SelectedIndex < 0 || syncing) return;
                p.Light = lightChoice.SelectedIndex;
                app.ChangeLive();
            };
            var lightRow = MakeInlineRow("\uE793", L.T("灯条颜色", "Lightbar"), null, lightChoice, compact: true);

            var playerLedBatterySwitch = PlayerLedBatteryToggle = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, Width = 40, IsOn = p.PlayerLedBattery, HorizontalAlignment = HorizontalAlignment.Right };
            Describe(playerLedBatterySwitch, L.T("玩家指示灯显示电量", "Player LED battery"));
            playerLedBatterySwitch.Toggled += (_, _) =>
            {
                if (syncing) return;
                p.PlayerLedBattery = playerLedBatterySwitch.IsOn;
                app.ChangeLive();
            };
            var playerLedRow = MakeInlineRow(
                "\uE858",
                L.T("玩家指示灯显示电量", "Player LED battery"),
                L.T("1~5 颗白灯显示电量 · 充电闪烁 · 优先于游戏", "1–5 LEDs show battery · pulses charging · overrides games"),
                playerLedBatterySwitch,
                compact: true);
            ToolTipService.SetToolTip(playerLedRow, L.T(
                "触控板下方 5 颗白色玩家灯按稳定电量分 5 档显示（1~5 颗，81%–100% 亮 5 颗）；充电时当前档位呼吸闪烁，充满常亮；开启后将接管游戏自带玩家灯",
                "Maps stabilized battery into 5 bars (1–5 white player LEDs below the touchpad; 81%–100% lights all 5); pulses the top bar while charging, steady when full; overrides game player LEDs"));

            var autoMuteSwitch = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, Width = 40, IsOn = p.MuteMic, HorizontalAlignment = HorizontalAlignment.Right };
            autoMuteSwitch.Toggled += (_, _) =>
            {
                if (syncing) return;
                p.MuteMic = autoMuteSwitch.IsOn;
                app.ChangeLive();
            };
            var muteRow = MakeInlineRow("\uE720", L.T("切入自动静音麦克风", "Auto-mute mic"), L.T("方案激活时生效", "While profile is active"), autoMuteSwitch, compact: true);

            if (btCompositeFeel)
            {
                var btRouteBox = new PageComboBox
                {
                    ItemsSource = new[] { L.T("手柄扬声器", "Controller Speaker"), L.T("3.5mm 耳机", "3.5mm Headset") },
                    SelectedIndex = p.BtAudio == BtAudioRoute.Headphone ? 1 : 0,
                    Width = L.IsEnglish ? 160 : 136
                };
                btRouteBox.SelectionChanged += (_, _) =>
                {
                    if (btRouteBox.SelectedIndex < 0 || syncing) return;
                    p.BtAudio = btRouteBox.SelectedIndex == 1 ? BtAudioRoute.Headphone : BtAudioRoute.Speaker;
                    app.ChangeLive();
                    app.quickView?.Sync();
                };
                var btRouteRow = MakeInlineRow("\uE7F6", L.T("蓝牙音频输出", "BT Audio Output"),
                    L.T("耳机插在手柄 3.5mm 孔时切换至耳机", "Switch to Headset when 3.5mm headphones are plugged in"), btRouteBox, compact: true);

                var btMicToggle = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, Width = 40, IsOn = p.AllowBtMic, HorizontalAlignment = HorizontalAlignment.Right };
                btMicToggle.Toggled += (_, _) =>
                {
                    if (syncing) return;
                    p.AllowBtMic = btMicToggle.IsOn;
                    app.ChangeLive();
                    app.quickView?.Sync();
                };
                var btMicRow = MakeInlineRow("\uE720", L.T("允许蓝牙无线麦", "Wireless BT Mic"),
                    L.T("需启用 HidHide；录音时按需唤醒 0xD4 上行", "Requires HidHide; wakes 0xD4 uplink on demand"), btMicToggle, compact: true);

                FrameworkElement[] btLightingRows = [lightRow, playerLedRow, btRouteRow, btMicRow, muteRow];
                FeelLightingRowCountForSmoke = btLightingRows.Length;
                Page.Children.Add(SettingsGroupCard(btLightingRows));
            }
            else
            {
                FrameworkElement[] lightingRows = [lightRow, playerLedRow, muteRow];
                FeelLightingRowCountForSmoke = lightingRows.Length;
                Page.Children.Add(SettingsGroupCard(lightingRows));
            }

            // Section 2: Touchpad Mouse Feel (only shown when Touchpad Mouse is enabled; master toggle lives on QuickFlyout)
            if (draft.TouchMouse)
            {
                SettingsSection(Page, L.T("触控板鼠标手感", "Touchpad Mouse Feel"));
                var touchDetails = new StackPanel { Spacing = 6 };
                SliderRow(touchDetails, L.T("指针灵敏度", "Pointer Speed"), 5, 250, draft.TouchSensitivity, v => draft.TouchSensitivity = v);
                SliderRow(touchDetails, L.T("滑动惯性", "Glide Inertia"), 0, 100, draft.TouchInertia, v => draft.TouchInertia = v);
                Toggle(touchDetails, L.T("轻触点击（单指左键 / 双指右键）", "Tap to click (1F LMB / 2F RMB)"), draft.TouchTapClick, v => draft.TouchTapClick = v, 240);
                Toggle(touchDetails, L.T("双指滑动滚轮", "Two-finger scroll"), draft.TouchTwoFingerScroll, v => draft.TouchTwoFingerScroll = v, 240);
                Choice(touchDetails, L.T("转盘滚轮", "Rotary Dial"), TouchDialLabels, (int)draft.TouchDial, v => draft.TouchDial = (TouchDialMode)v, 140);
                Hint(touchDetails, L.T("开启转盘滚轮后，单指画圈顺时针下滚、逆时针上滚。", "Trace circles clockwise to scroll down, counter-clockwise to scroll up."));
                Page.Children.Add(SettingsCard(touchDetails, new Thickness(12, 8, 12, 8)));
            }

            // Section 3: Gyro Aim (single flat Win11 card, custom trigger key + mode, progressive disclosure when enabled)
            SettingsSection(Page, L.T("陀螺仪", "Gyro Aim"));
            var gyroDetails = new StackPanel { Spacing = 6, Margin = new Thickness(RowIconIndent, 0, 0, 0), Visibility = draft.Gyro != 0 ? Visibility.Visible : Visibility.Collapsed };
            int gyroTargetIdx = draft.Gyro == 0 ? 0 : (draft.Gyro <= 2 ? 1 : 2);
            var gyroTargetBox = new PageComboBox
            {
                ItemsSource = new[] { L.T("关闭", "Off"), L.T("右摇杆", "Right Stick"), L.T("鼠标", "Mouse") },
                SelectedIndex = gyroTargetIdx,
                Width = 140
            };
            var gyroModeBox = new PageComboBox
            {
                ItemsSource = new[] { L.T("按住开启", "Hold"), L.T("按住暂停", "Suppress"), L.T("点按切换", "Toggle"), L.T("始终开启", "Always") },
                SelectedIndex = (int)draft.EffectiveGyroMode,
                Width = 140
            };
            var gyroKeyBox = new PageComboBox
            {
                ItemsSource = Profile.GyroKeyLabels,
                SelectedIndex = Math.Clamp(draft.GyroKey, 0, Profile.GyroKeyTouchRight),
                Width = 156
            };
            var gyroKeyRow = MakeInlineRow(null, L.T("触发按键", "Activation Key"), L.T("支持所有按键与触控板触摸/按压", "Any button or touchpad touch/click"), gyroKeyBox, compact: true);
            gyroKeyRow.Visibility = draft.EffectiveGyroMode == GyroTriggerMode.Always ? Visibility.Collapsed : Visibility.Visible;

            void SyncGyroEncoding()
            {
                int tgt = gyroTargetBox.SelectedIndex;
                var m = (GyroTriggerMode)Math.Clamp(gyroModeBox.SelectedIndex, 0, 3);
                draft.GyroMode = m;
                draft.Gyro = tgt switch
                {
                    1 => m == GyroTriggerMode.Always ? 2 : 1,
                    2 => m == GyroTriggerMode.Always ? 4 : 3,
                    _ => 0
                };
                gyroDetails.Visibility = draft.Gyro != 0 ? Visibility.Visible : Visibility.Collapsed;
                gyroKeyRow.Visibility = m == GyroTriggerMode.Always ? Visibility.Collapsed : Visibility.Visible;
                MarkDraftDirty();
            }

            gyroTargetBox.SelectionChanged += (_, _) => { if (gyroTargetBox.SelectedIndex >= 0 && !syncing) SyncGyroEncoding(); };
            gyroModeBox.SelectionChanged += (_, _) => { if (gyroModeBox.SelectedIndex >= 0 && !syncing) SyncGyroEncoding(); };
            gyroKeyBox.SelectionChanged += (_, _) =>
            {
                if (gyroKeyBox.SelectedIndex < 0 || syncing) return;
                draft.GyroKey = gyroKeyBox.SelectedIndex;
                MarkDraftDirty();
            };

            var gyroHeaderRow = MakeInlineRow("\uE809", L.T("输出方式", "Output Target"), null, gyroTargetBox, compact: true);
            gyroDetails.Children.Add(MakeInlineRow(null, L.T("激活模式", "Activation Mode"), null, gyroModeBox, compact: true));
            gyroDetails.Children.Add(gyroKeyRow);
            SliderRow(gyroDetails, L.T("灵敏度", "Sensitivity"), 1, 400, draft.Gain, v => draft.Gain = v);
            SliderRow(gyroDetails, L.T("平滑", "Smoothing"), 0, 95, draft.Smooth, v => draft.Smooth = v);
            Toggle(gyroDetails, L.T("反转 Y 轴", "Invert Gyro Y"), draft.InvertGyro, v => draft.InvertGyro = v);
            var calBtn = new Button
            {
                Content = L.T("校准 (1.5s)", "Calibrate (1.5s)"),
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(4),
                FontSize = 12
            };
            calBtn.Click += async (_, _) =>
            {
                if (app.engine?.Current.Raw is { Full: true })
                {
                    app.engine.Calibrate = true;
                    app.NotifyHud(L.T("开始静置校准", "Gyro Calibration Started"), L.T("请将手柄平放保持静止 1.5 秒", "Place controller flat and still for 1.5s"));
                }
                else
                {
                    await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("无法校准", "Cannot Calibrate"), L.T("请连接支持完整报告的 DualSense 手柄。", "Connect a DualSense controller with full HID reports."));
                }
            };
            gyroDetails.Children.Add(MakeInlineRow(null, L.T("静置校准", "Gyro Calibration"), L.T("平放手柄保持静止", "Rest flat while calibrating"), calBtn, compact: true));
            var gyroStack = new StackPanel { Spacing = 8, Children = { gyroHeaderRow, gyroDetails } };
            Page.Children.Add(SettingsCard(gyroStack, new Thickness(12, 8, 12, 8)));

            // Section 4: Mode-Aware Adaptive Triggers (Native Passthrough on DS5/DSE; Xbox One GIP Impulse Triggers + custom resistance on Xbox)
            SettingsSection(Page, L.T("自适应扳机", "Adaptive Triggers"));
            var triggerStack = new StackPanel { Spacing = 8 };
            if (effMode == OutputMode.XInput)
            {
                var impulseDetails = new StackPanel { Spacing = 6, Margin = new Thickness(RowIconIndent, 0, 0, 0), Visibility = draft.XboxImpulseTriggers ? Visibility.Visible : Visibility.Collapsed };
                var impulseSetupBtn = new Button
                {
                    Content = L.T("配置环境", "Setup Env"),
                    Height = 26,
                    Padding = new Thickness(9, 0, 9, 0),
                    CornerRadius = new CornerRadius(4),
                    FontSize = 11.5,
                    Visibility = Visibility.Collapsed
                };
                impulseSetupBtn.Click += async (_, _) => await app.EnableXboxImpulseModeAsync(XamlRoot, RequestedTheme);
                var impulseToggle = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, Width = 40, IsOn = draft.XboxImpulseTriggers, HorizontalAlignment = HorizontalAlignment.Right };
                var impulseTrailing = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { impulseSetupBtn, impulseToggle }
                };
                var impulseRow = MakeInlineRow("\uE7FC",
                    L.T("Xbox One 扳机震动（实验性 GIP）", "Xbox One Impulse Triggers (Experimental GIP)"),
                    "",
                    impulseTrailing, compact: true);
                var impulseSub = (TextBlock)((StackPanel)impulseRow.Children[1]).Children[1];
                bool? probedUsbip = App.Testing ? true : null;
                bool? probedElev = App.Testing ? true : null;
                void RefreshImpulseStatusText()
                {
                    if (!draft.XboxImpulseTriggers)
                    {
                        impulseSub.Text = L.T("当前使用通用 Xbox 360 协议（需 ViGEmBus）；开启并保存后启用实验性扳机震动", "Using standard Xbox 360 (ViGEmBus); enable & save for experimental GIP impulse triggers");
                        impulseSetupBtn.Visibility = Visibility.Collapsed;
                        return;
                    }
                    if (probedUsbip == null || probedElev == null)
                    {
                        impulseSub.Text = L.T("正在检测 USB/IP 驱动与权限…", "Checking USB/IP driver & privileges…");
                        impulseSetupBtn.Visibility = Visibility.Collapsed;
                        return;
                    }
                    var snap = app.CurrentStatusSnapshot;
                    if (snap.XboxOneGipFallback)
                    {
                        impulseSub.Text = L.T("⚠ Xbox One GIP 运行时回退 Xbox 360（请检查驱动或关闭实验开关）", "⚠ Xbox One GIP fell back to Xbox 360 (check driver or disable toggle)");
                        impulseSetupBtn.Visibility = Visibility.Collapsed;
                    }
                    else if (snap.XboxOneGipActive)
                    {
                        impulseSub.Text = L.T("✓ 实验性 Xbox One GIP 运行中（地平线 / 赛博朋克等生效）", "✓ Experimental Xbox One GIP active (Forza, Cyberpunk, etc.)");
                        impulseSetupBtn.Visibility = Visibility.Collapsed;
                    }
                    else if (probedUsbip == true && probedElev == true)
                    {
                        impulseSub.Text = L.T("✓ USB/IP 与管理员权限已就绪（点击下方「保存」生效）", "✓ USB/IP & Admin ready (click Save below to apply)");
                        impulseSetupBtn.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        impulseSub.Text = L.T("需 USB/IP 驱动与管理员权限（未就绪时回退 Xbox 360）", "Needs USB/IP driver & Admin (falls back to Xbox 360 otherwise)");
                        impulseSetupBtn.Visibility = Visibility.Visible;
                    }
                }
                impulseToggle.Toggled += (_, _) =>
                {
                    if (syncing) return;
                    draft.XboxImpulseTriggers = impulseToggle.IsOn;
                    if (!draft.XboxImpulseTriggers) app.CancelXboxImpulseDebugTest();
                    impulseDetails.Visibility = draft.XboxImpulseTriggers ? Visibility.Visible : Visibility.Collapsed;
                    RefreshImpulseStatusText();
                    MarkDraftDirty();
                };
                RefreshImpulseStatusText();
                if (!App.Testing)
                {
                    _ = Task.Run(() => (VirtualSense.IsUsbipAvailable(), VirtualSense.Elevated)).ContinueWith(t =>
                    {
                        if (t.Status != TaskStatus.RanToCompletion) return;
                        var (usbipOk, elev) = t.Result;
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            probedUsbip = usbipOk;
                            probedElev = elev;
                            RefreshImpulseStatusText();
                        });
                    });
                }
                SliderRow(impulseDetails, L.T("扳机震动强度", "Impulse Strength"), 0, 100, draft.ImpulseStrength, v => draft.ImpulseStrength = v);
                var impulseTestStatus = new TextBlock
                {
                    Text = L.T("点右侧按钮可测真实 Windows GIP 0x09 扳机脉冲（保存启用前走本地手感预览）", "Test real Windows GIP 0x09 trigger pulses (local feel preview before Save)"),
                    FontSize = 11,
                    Opacity = 0.68,
                    TextWrapping = TextWrapping.Wrap
                };
                Button MakeImpulseTestBtn(string label, bool left, bool right)
                {
                    var b = new Button
                    {
                        Content = label,
                        Height = 26,
                        Padding = new Thickness(8, 0, 8, 0),
                        CornerRadius = new CornerRadius(4),
                        FontSize = 11.5
                    };
                    b.Click += async (_, _) =>
                    {
                        try
                        {
                            RefreshImpulseStatusText();
                            bool draftMasking = draft.Resistance != 0
                                || (draft.TriggerEffects is { Enabled: true } dp && (dp.Left.Style != TriggerStyle.Off || dp.Right.Style != TriggerStyle.Off));
                            await app.RunXboxImpulseDebugTestAsync(left, right, draft.ImpulseStrength, draftMasking, Edited.RuntimeKey, Edited.Title, msg => impulseTestStatus.Text = msg);
                        }
                        catch (Exception ex)
                        {
                            Log.Write("Xbox One 扳机调试异常：" + ex.Message);
                        }
                    };
                    return b;
                }
                var impulseTestBtns = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center
                };
                impulseTestBtns.Children.Add(MakeImpulseTestBtn(L.T("左 L2", "L2"), true, false));
                impulseTestBtns.Children.Add(MakeImpulseTestBtn(L.T("右 R2", "R2"), false, true));
                impulseTestBtns.Children.Add(MakeImpulseTestBtn(L.T("双侧", "Both"), true, true));
                var impulseTestRow = MakeInlineRow(null, L.T("震动测试", "Trigger Test"), null, impulseTestBtns, compact: true);
                impulseDetails.Children.Add(impulseTestRow);
                impulseDetails.Children.Add(impulseTestStatus);
                triggerStack.Children.Add(impulseRow);
                triggerStack.Children.Add(impulseDetails);
                triggerStack.Children.Add(new Border { Height = 1, Background = GlassBackdrop.SubtleDividerBrush(ActualTheme == ElementTheme.Dark) });
            }
            if (draft.SupportsNativeTriggersFor(app.CurrentTransportIsBt))
            {
                var overrideBody = new StackPanel { Spacing = 8, Margin = new Thickness(RowIconIndent, 0, 0, 0), Visibility = draft.OverrideNativeTriggers ? Visibility.Visible : Visibility.Collapsed };
                var overrideToggle = OverrideNativeTriggersToggle = new ToggleSwitch { OffContent = "", OnContent = "", MinWidth = 0, Width = 40, IsOn = draft.OverrideNativeTriggers, HorizontalAlignment = HorizontalAlignment.Right };
                overrideToggle.Toggled += (_, _) =>
                {
                    if (syncing) return;
                    draft.OverrideNativeTriggers = overrideToggle.IsOn;
                    if (draft.OverrideNativeTriggers && !app.Triggers.Enabled &&
                        (draft.TriggerEffects == null || !draft.TriggerEffects.Enabled ||
                         (draft.TriggerEffects.Left.Style == TriggerStyle.Off && draft.TriggerEffects.Right.Style == TriggerStyle.Off)))
                    {
                        var seeded = new TriggerSetting(TriggerStyle.Weapon, 20, 75, 15);
                        draft.Resistance = 0;
                        draft.TriggerEffects = new TriggerPair(true, seeded, seeded) { Synchronized = true };
                        overrideBody.Children.Clear();
                        AdaptiveControls(overrideBody, draft, includeScopeIcon: false);
                    }
                    overrideBody.Visibility = draft.OverrideNativeTriggers ? Visibility.Visible : Visibility.Collapsed;
                    MarkDraftDirty();
                };
                triggerStack.Children.Add(MakeInlineRow("\uE7FC",
                    L.T("手动覆盖游戏原生扳机", "Override native game triggers"),
                    L.T("关闭时 100% 透传游戏原生自适应扳机（推荐）；开启后可强制使用自定义阻尼/预设", "Off = full native game triggers (recommended); On = force custom resistance/presets"),
                    overrideToggle, compact: true));
                AdaptiveControls(overrideBody, draft, includeScopeIcon: false);
                triggerStack.Children.Add(overrideBody);
            }
            else
            {
                AdaptiveControls(triggerStack, draft);
            }
            Page.Children.Add(SettingsCard(triggerStack, new Thickness(12, 8, 12, 8)));
        }

        RefreshDraftFooter();
        Scroll.ChangeView(null, 0, null, true);
        Rise(Page);
    }

    string FormatManagedState(Status s, string? currentLabel = null)
    {
        if (!app.Manage) return L.T("已关闭", "Off");
        string cur = currentLabel ?? (app.Paused ? L.T("已暂停", "Paused") : !s.Connected ? L.T("未连接", "Disconnected") : s.Released ? L.T("原生直连", "Direct") :
            s.Mode == OutputMode.Direct ? L.T("转换未就绪", "Not ready") : s.DisplayNote);
        return !s.Connected ? L.T("等待连接", "Waiting for controller")
            : s.Released ? L.F("已释放（{0}）", "Released ({0})", cur)
            : s.Mode == OutputMode.Keyboard ? L.T("键盘模式（无需隐藏）", "Keyboard mode (no cloaking needed)")
            : s.Managed ? L.T("已隐藏实体手柄", "Physical controller hidden")
            : s.Raw == null ? s.DisplayNote
            : s.Warning == "" ? L.T("正在隐藏…", "Hiding…")
            : L.T("未隐藏 · ", "Visible · ") + s.Warning;
    }

    void AddOverclockRow()
    {
        if (StoreEnv.IsStoreBuild)
        {
            var guideBtn = new Button
            {
                Content = "HIDUSBF ↗",
                Height = 28,
                Padding = new(9, 0, 9, 0),
                CornerRadius = new(4),
                FontSize = 12
            };
            guideBtn.Click += (_, _) => StoreEnv.OpenUrl(StoreEnv.HidUsbfUrl);
            SettingsRow(Page, "\uE945", L.T("USB 1000Hz 超频", "USB 1000Hz Overclock"), L.T("正在检测…", "Checking…"), guideBtn, out var storeOcSub, minHeight: 46);
            _ = Task.Run(Overclock.Inspect).ContinueWith(t =>
            {
                if (t.Status != TaskStatus.RanToCompletion) return;
                var h = t.Result;
                string txt = h.DualSenseEdgeFound && !h.DualSenseUsbFound
                    ? L.T("DualSense Edge 原生 1000 Hz", "DualSense Edge native 1000 Hz")
                    : h.FilterEnabled
                        ? L.T("已检测到 1000 Hz · HVCI 兼容", "1000 Hz active · HVCI OK")
                        : L.T("可选外部签名驱动（标准 DualSense 250→1000Hz）", "Optional signed driver (Standard DS5 250→1000Hz)");
                DispatcherQueue.TryEnqueue(() => { if (storeOcSub != null) storeOcSub.Text = txt; });
            });
            return;
        }

        var primaryBtn = new Button
        {
            Content = L.T("开启 1000Hz", "Enable 1000Hz"),
            Height = 28,
            Padding = new(10, 0, 10, 0),
            CornerRadius = new(4),
            FontSize = 12,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        var uninstallBtn = new Button
        {
            Content = L.T("卸载", "Uninstall"),
            Height = 28,
            Padding = new(8, 0, 8, 0),
            CornerRadius = new(4),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { primaryBtn, uninstallBtn }
        };

        SettingsRow(Page, "\uE945", L.T("USB 1000Hz 超频", "USB 1000Hz Overclock"), L.T("正在检测…", "Checking…"), actions, out var ocSubtitle, minHeight: 46);
        TextBlock detailText = ocSubtitle!;

        OverclockHealth? latest = null;
        async Task RefreshOc()
        {
            if (App.Testing)
            {
                detailText.Text = L.T("标准 DualSense · 250 Hz · HVCI 兼容（免关内存完整性）", "Standard DualSense · 250 Hz · HVCI compatible");
                uninstallBtn.Visibility = Visibility.Collapsed;
                return;
            }
            primaryBtn.IsEnabled = uninstallBtn.IsEnabled = false;
            try
            {
                latest = await Task.Run(Overclock.Inspect);
                string baseState = latest.DualSenseEdgeFound && !latest.DualSenseUsbFound
                    ? L.T("DualSense Edge 原生 1000 Hz", "DualSense Edge native 1000 Hz")
                    : !latest.DualSenseUsbFound
                        ? L.T("未检测到 USB 标准 DualSense", "No USB DualSense detected")
                        : latest.FilterEnabled ? L.T("已开启 1000 Hz", "1000 Hz active") : L.T("标准 DualSense · 250 Hz", "Standard DualSense · 250 Hz");
                string hvci = latest.MemoryIntegrityOn ? L.T("HVCI 兼容", "HVCI OK") : L.T("HVCI 未开", "HVCI off");
                detailText.Text = $"{baseState} · {hvci}";

                bool canToggle = latest.DualSenseUsbFound || latest.FilterEnabled;
                primaryBtn.Content = !VirtualSense.Elevated
                    ? (latest.FilterEnabled ? L.T("提权恢复 250Hz", "Elevate · 250Hz") : L.T("提权开启 1000Hz", "Elevate · 1000Hz"))
                    : (latest.FilterEnabled ? L.T("恢复 250Hz", "Restore 250Hz") : L.T("开启 1000Hz", "Enable 1000Hz"));
                primaryBtn.Style = (Style)Application.Current.Resources[canToggle && !latest.FilterEnabled ? "AccentButtonStyle" : "DefaultButtonStyle"];
                primaryBtn.IsEnabled = true;
                ToolTipService.SetToolTip(primaryBtn, canToggle
                    ? L.T("通过微软签名 HIDUSBF NoPatch 切换 USB 回报率", "Toggle USB polling rate via signed HIDUSBF NoPatch")
                    : L.T("仅支持 USB 有线连接的标准版 DualSense（蓝牙与 Edge 无需超频）", "Requires standard DualSense over USB (Bluetooth & Edge don't need HIDUSBF)"));
                uninstallBtn.Visibility = latest.ServiceInstalled || latest.DriverFileExists ? Visibility.Visible : Visibility.Collapsed;
                uninstallBtn.IsEnabled = VirtualSense.Elevated && (latest.ServiceInstalled || latest.DriverFileExists);
            }
            catch (Exception ex) { detailText.Text = L.T("检测失败：", "Check failed: ") + ex.Message; }
            finally { primaryBtn.IsEnabled = true; }
        }

        primaryBtn.Click += async (_, _) => await Guard(async () =>
        {
            if (App.Testing) return;
            latest = await Task.Run(Overclock.Inspect);
            bool turningOn = latest.FilterEnabled != true;
            if (turningOn && !latest.DualSenseUsbFound)
            {
                string title = latest.DualSenseEdgeFound
                    ? L.T("DualSense Edge 无需超频", "No Overclock Needed for Edge")
                    : L.T("请先用 USB 线连接标准版 DualSense", "Connect Standard DualSense via USB");
                string body = latest.DualSenseEdgeFound
                    ? L.T("DualSense Edge 硬件原生已支持 USB 1000 Hz，无需安装 HIDUSBF。", "DualSense Edge already runs natively at 1000 Hz over USB and does not need HIDUSBF.")
                    : L.T("HIDUSBF 仅用于将有线标准版 DualSense 从 250 Hz 提升至 1000 Hz（蓝牙模式不使用此驱动）。请先插上 USB 数据线后再点开启。", "HIDUSBF only overclocks a wired standard DualSense from 250 Hz to 1000 Hz (not used over Bluetooth). Plug in via USB and try again.");
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, title, body);
                await RefreshOc();
                return;
            }
            if (!VirtualSense.Elevated)
            {
                if (!await Confirm(L.T("需要管理员权限", "Administrator Required"), L.T("配置 1000Hz 超频需要管理员权限，是否重启本程序？", "Configuring 1000Hz overclock requires Administrator privileges. Restart as admin?"))) return;
                if (turningOn)
                    await app.RequestAdminAsync(settings: false, setupPlan: new ElevationSetupPlan(EnableOverclock: true));
                else
                    await app.RequestAdminAsync(settings: true);
                return;
            }
            if (turningOn && !await Confirm(L.T("开启 USB 1000Hz", "Enable USB 1000Hz"), L.T("将部署微软签名 HIDUSBF NoPatch 并重启手柄 USB 约 1 秒。继续？", "Deploy Microsoft-signed HIDUSBF NoPatch and reconnect controller USB for ~1s. Continue?")))
                return;
            primaryBtn.IsEnabled = uninstallBtn.IsEnabled = false;
            detailText.Text = turningOn ? L.T("正在开启 1000Hz…", "Enabling 1000Hz…") : L.T("正在恢复 250Hz…", "Restoring 250Hz…");
            try
            {
                string msg = await Task.Run(() => turningOn
                    ? Overclock.Enable1000Hz(() => app.engine?.SuspendForRestart(2400))
                    : Overclock.RestoreDefault(() => app.engine?.SuspendForRestart(2400)));
                app.NotifyHud(turningOn ? L.T("USB 1000Hz 已开启", "USB 1000Hz Enabled") : L.T("已恢复默认 250Hz", "Restored Stock 250Hz"), msg);
                RefreshComponents(false);
            }
            catch (Exception ex)
            {
                Log.Write($"USB 1000Hz {(turningOn ? "开启" : "恢复")}失败：{ex}");
                await app.ShowMessageAsync(XamlRoot, RequestedTheme,
                    turningOn ? L.T("无法开启 1000Hz", "Failed to Enable 1000Hz") : L.T("无法恢复 250Hz", "Failed to Restore 250Hz"),
                    ex.Message);
            }
            finally { await RefreshOc(); }
        });

        uninstallBtn.Click += async (_, _) => await Guard(async () =>
        {
            if (App.Testing) return;
            if (!await Confirm(L.T("卸载超频驱动", "Uninstall Overclock Driver"), L.T("将恢复 250Hz；若无其他外设使用 hidusbf，同时卸载驱动服务。继续？", "Restore 250Hz and remove hidusbf if no other USB devices use it. Continue?")))
                return;
            primaryBtn.IsEnabled = uninstallBtn.IsEnabled = false;
            detailText.Text = L.T("正在卸载…", "Uninstalling…");
            try
            {
                string msg = await Task.Run(() => Overclock.UninstallDriver(() => app.engine?.SuspendForRestart(2400)));
                app.NotifyHud(L.T("超频驱动已卸载", "Overclock Driver Uninstalled"), msg);
                RefreshComponents(false);
            }
            catch (Exception ex)
            {
                Log.Write("卸载 HIDUSBF 失败：" + ex);
                await app.ShowMessageAsync(XamlRoot, RequestedTheme, L.T("卸载未完成", "Uninstall Failed"), ex.Message);
            }
            finally { await RefreshOc(); }
        });

        _ = RefreshOc();
    }

    void DriversPage(Profile p)
    {
        var cur = app.engine?.Current ?? new Status();

        CoreDriversSection();

        var setupCheckBtn = new Button
        {
            Height = 24,
            Padding = new(8, 0, 8, 0),
            CornerRadius = new(4),
            FontSize = 11.5,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = L.T("功能体检", "Setup Check")
        };
        Describe(setupCheckBtn, L.T("重新打开连接与功能体检引导", "Reopen connection & feature setup guide"));
        setupCheckBtn.Click += (_, _) => app.OpenOnboarding(manual: true);
        SettingsSection(Page, L.T("设备与接管", "Hardware & Cloaking"), setupCheckBtn);
        AddOverclockRow();

        var toggleHid = new Button
        {
            Content = app.Manage ? L.T("关闭", "Off") : L.T("开启", "On"),
            Height = 28,
            Padding = new(10, 0, 10, 0),
            CornerRadius = new(4),
            FontSize = 12,
            Style = (Style)Application.Current.Resources[app.Manage ? "DefaultButtonStyle" : "AccentButtonStyle"]
        };
        toggleHid.Click += async (_, _) => await ToggleHidHideAsync();
        var openHid = new Button
        {
            Content = "HidHide ↗",
            Height = 28,
            Padding = new(8, 0, 8, 0),
            CornerRadius = new(4),
            FontSize = 12
        };
        openHid.Click += (_, _) =>
        {
            if (App.Testing) return;
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Nefarius Software Solutions\HidHide\x64\HidHideClient.exe");
            Process.Start(new ProcessStartInfo(File.Exists(path) ? path : "https://github.com/nefarius/HidHide/releases/latest") { UseShellExecute = true });
        };
        string hidInit = FormatManagedState(cur);
        SettingsRow(Page, "\uEA18", L.T("隐藏实体手柄 (HidHide)", "Hide Physical (HidHide)"), hidInit,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { toggleHid, openHid } },
            out managedState, minHeight: 46);
        if (!App.Testing)
        {
            var capturedState = managedState;
            _ = Task.Run(Takeover.HasSteamAllowlisted).ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result)
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (capturedState != null && !capturedState.Text.Contains("Steam"))
                            capturedState.Text += L.T(" · 检测到 Steam 在白名单", " · Steam allowlisted");
                    });
            });
        }

        if (StoreEnv.IsStoreBuild)
        {
            var vigemBtn = new Button
            {
                Content = "ViGEmBus ↗",
                Height = 28,
                Padding = new(9, 0, 9, 0),
                CornerRadius = new(4),
                FontSize = 12
            };
            vigemBtn.Click += (_, _) => StoreEnv.OpenUrl(StoreEnv.ViGEmBusUrl);
            var usbipBtn = new Button
            {
                Content = "USB/IP ↗",
                Height = 28,
                Padding = new(9, 0, 9, 0),
                CornerRadius = new(4),
                FontSize = 12
            };
            usbipBtn.Click += (_, _) => StoreEnv.OpenUrl(StoreEnv.UsbipDriverUrl);
            var standaloneBtn = new Button
            {
                Content = L.T("独立版 ↗", "GitHub ↗"),
                Height = 28,
                Padding = new(8, 0, 8, 0),
                CornerRadius = new(4),
                FontSize = 12
            };
            Describe(standaloneBtn, L.T("前往 GitHub 发布页获取内置一键驱动与自动四声道的开源独立版", "Open GitHub Releases for the standalone edition with 1-click driver setup"));
            standaloneBtn.Click += (_, _) => StoreEnv.OpenUrl(StoreEnv.GitHubReleasesUrl);
            SettingsRow(Page, "\uE7FC", L.T("虚拟手柄可选驱动", "Optional Virtual Drivers"),
                L.T("安装官方 .msi/.exe，装完自动变绿", "Run .msi/.exe (auto-detects)"),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { vigemBtn, usbipBtn, standaloneBtn } }, minHeight: 46);
        }
        else
        {
            var installDs5 = new Button
            {
                Content = L.T("基础驱动", "Base"),
                Height = 28,
                Padding = new(9, 0, 9, 0),
                CornerRadius = new(4),
                FontSize = 12
            };
            installDs5.Click += async (_, _) => await Guard(async () =>
            {
                if (App.Testing) return;
                if (!await Confirm(L.T("安装驱动", "Install Driver"), L.T("将请求管理员权限安装 HIDMaestro 虚拟手柄驱动？", "Request Administrator privileges to install the HIDMaestro virtual controller driver?"))) return;
                using var setup = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--install-sony") { UseShellExecute = true, Verb = "runas" });
            });
            var installUsbip = new Button
            {
                Content = L.T("蓝牙全功能…", "BT Full…"),
                Height = 28,
                Padding = new(9, 0, 9, 0),
                CornerRadius = new(4),
                FontSize = 12
            };
            installUsbip.Click += async (_, _) => await Guard(async () =>
            {
                if (App.Testing) return;
                if (!await Confirm(L.T("安装蓝牙全功能驱动 (USB/IP)", "Install BT Full Features Driver (USB/IP)"),
                    L.T("将请求管理员权限安装微软签名的 USB/IP 复合设备驱动，用于在蓝牙下启用高清触觉、自适应扳机、扬声器/耳机与无线麦？",
                        "Request Administrator privileges to install the Microsoft-signed USB/IP composite driver for wireless HD haptics, adaptive triggers, audio & mic?"))) return;
                using var setup = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--install-usbip") { UseShellExecute = true, Verb = "runas" });
            });
            SettingsRow(Page, "\uE7FC", L.T("虚拟 DS5 (HIDMaestro)", "Virtual DS5 (HIDMaestro)"),
                L.T("Edge 降级与蓝牙全功能（触觉 / 扳机 / 音频）", "Edge spoof & wireless full features (haptics/triggers/audio)"),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { installDs5, installUsbip } }, minHeight: 46);
        }

        if (!app.Manage)
            SettingsToggleRow(Page, "\uE72E", L.T("虚拟输出时独占实体手柄", "Exclusive HID fallback"), L.T("未开启 HidHide 时的备用防双输入方案", "Fallback anti-double-input when HidHide is off"), p.Exclusive,
                v => { p.Exclusive = v; app.RefreshInfo(); });
    }
}
