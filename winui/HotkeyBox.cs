using System;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace DualFusion;

internal static class HotkeyBox
{
    static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    static uint CurrentModifierMask()
    {
        uint mask = 0;
        if (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.LeftControl) || IsKeyDown(VirtualKey.RightControl)) mask |= 2; // MOD_CONTROL
        if (IsKeyDown(VirtualKey.Menu) || IsKeyDown(VirtualKey.LeftMenu) || IsKeyDown(VirtualKey.RightMenu)) mask |= 1;          // MOD_ALT
        if (IsKeyDown(VirtualKey.Shift) || IsKeyDown(VirtualKey.LeftShift) || IsKeyDown(VirtualKey.RightShift)) mask |= 4;      // MOD_SHIFT
        return mask;
    }

    static bool IsModifierKey(VirtualKey key) => key is
        VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or
        VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu or
        VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift or
        VirtualKey.LeftWindows or VirtualKey.RightWindows;

    internal static int NormalizeVirtualKey(VirtualKey key) => key switch
    {
        VirtualKey.LeftShift or VirtualKey.RightShift => 16,
        VirtualKey.LeftControl or VirtualKey.RightControl => 17,
        VirtualKey.LeftMenu or VirtualKey.RightMenu => 18,
        VirtualKey.LeftWindows or VirtualKey.RightWindows => 91,
        _ => (int)key
    };

    internal static ContentDialog CreateShortcutDialog(
        XamlRoot xamlRoot,
        ElementTheme theme,
        string title,
        Shortcut current,
        Func<Shortcut, string> onApply)
    {
        bool dark = theme == ElementTheme.Dark;
        bool syncing = false;
        bool recording = false;
        IDisposable? captureGuard = null;
        void SetRecording(bool active)
        {
            recording = active;
            if (active) captureGuard ??= Engine.EnterKeyboardCapture();
            else
            {
                captureGuard?.Dispose();
                captureGuard = null;
            }
        }

        var masks = new PageComboBox
        {
            ItemsSource = Shortcut.Masks.Select(Shortcut.ModifierName).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(Shortcut.Masks, current.Modifiers)),
            Width = 180
        };
        var keys = new PageComboBox
        {
            ItemsSource = Shortcut.Keys.Select(Shortcut.KeyName).ToArray(),
            SelectedIndex = Array.IndexOf(Shortcut.Keys, current.Key),
            PlaceholderText = L.T("选择按键", "Key"),
            Width = 112
        };
        AutomationProperties.SetName(masks, L.T("修饰键", "Modifiers"));
        AutomationProperties.SetName(keys, L.T("按键", "Key"));

        var recorderPrimary = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        var recorderHint = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.72,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        var recorderContent = new StackPanel
        {
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { recorderPrimary, recorderHint }
        };
        var recorder = new Button
        {
            Content = recorderContent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinHeight = 56,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.5)
        };
        AutomationProperties.SetName(recorder, L.T("按键盘录制快捷键", "Press keyboard to record hotkey"));

        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.86
        };

        Shortcut SelectedShortcut()
        {
            if (masks.SelectedIndex < 0 || keys.SelectedIndex < 0) return default;
            return new Shortcut(Shortcut.Masks[masks.SelectedIndex], Shortcut.Keys[keys.SelectedIndex]);
        }

        void RefreshRecorder(string? liveText = null)
        {
            var chosen = SelectedShortcut();
            if (recording)
            {
                recorderPrimary.Text = liveText ?? L.T("请直接按下组合键…", "Press key combination…");
                recorderHint.Text = L.T("需包含 Ctrl / Alt / Shift（按 Esc 退出录制）", "Include Ctrl / Alt / Shift (Esc to cancel)");
                recorder.BorderBrush = new SolidColorBrush(ProtocolTheme.DS5);
                recorder.Background = new SolidColorBrush(
                    ProtocolTheme.WithAlpha(ProtocolTheme.DS5, dark ? (byte)36 : (byte)22));
            }
            else if (chosen != default)
            {
                recorderPrimary.Text = chosen.ToString();
                recorderHint.Text = L.T("点击此处重新按键盘录入", "Click here to record a new hotkey");
                recorder.ClearValue(Control.BorderBrushProperty);
                recorder.ClearValue(Control.BackgroundProperty);
            }
            else
            {
                recorderPrimary.Text = L.T("点击此处后直接按下组合键（如 Ctrl + Alt + F12）", "Click here, then press a hotkey (e.g. Ctrl + Alt + F12)");
                recorderHint.Text = L.T("或在下方下拉框手动选择修饰键与按键", "Or choose modifiers and key below");
                recorder.ClearValue(Control.BorderBrushProperty);
                recorder.ClearValue(Control.BackgroundProperty);
            }
        }

        var fallbackRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { masks, keys }
        };

        var body = new StackPanel
        {
            Spacing = 12,
            MinWidth = 308,
            Children = { recorder, fallbackRow, message }
        };

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = theme,
            Title = title,
            PrimaryButtonText = L.T("保存", "Save"),
            SecondaryButtonText = L.T("清除", "Clear"),
            CloseButtonText = L.T("取消", "Cancel"),
            IsSecondaryButtonEnabled = current != default,
            IsPrimaryButtonEnabled = keys.SelectedIndex >= 0,
            Content = body
        };

        recorder.Click += (_, _) =>
        {
            SetRecording(!recording);
            message.Text = "";
            RefreshRecorder();
            if (recording) recorder.Focus(FocusState.Programmatic);
        };

        recorder.LostFocus += (_, _) =>
        {
            if (!recording) return;
            SetRecording(false);
            RefreshRecorder();
        };

        recorder.Unloaded += (_, _) => SetRecording(false);
        dialog.Closed += (_, _) => SetRecording(false);

        recorder.PreviewKeyDown += (_, e) =>
        {
            if (!recording) return;

            if (IsModifierKey(e.Key))
            {
                uint held = CurrentModifierMask();
                RefreshRecorder(held != 0 ? Shortcut.ModifierName(held) + " + …" : L.T("请直接按下组合键…", "Press key combination…"));
                e.Handled = true;
                return;
            }

            uint mods = CurrentModifierMask();
            if (e.Key == VirtualKey.Escape && mods == 0)
            {
                SetRecording(false);
                message.Text = "";
                RefreshRecorder();
                e.Handled = true;
                return;
            }

            e.Handled = true;
            uint vk = (uint)e.Key;
            int keyIndex = Array.IndexOf(Shortcut.Keys, vk);
            if (keyIndex < 0)
            {
                message.Text = L.T("仅支持 A–Z、0–9 与 F1–F12 作为主键。", "Only A–Z, 0–9, and F1–F12 are supported as primary keys.");
                return;
            }
            if (mods == 0)
            {
                message.Text = L.T("请配合 Ctrl、Alt 或 Shift 修饰键使用。", "Combine with Ctrl, Alt, or Shift.");
                return;
            }

            var candidate = new Shortcut(mods, vk);
            if (!candidate.Valid)
            {
                message.Text = L.T("请选择其他组合，避免影响正常输入或关闭窗口。", "Choose another combination to avoid typing or window conflicts.");
                return;
            }

            int maskIndex = Array.IndexOf(Shortcut.Masks, mods);
            if (maskIndex < 0)
            {
                message.Text = L.T("不支持该修饰键组合。", "This modifier combination is not supported.");
                return;
            }

            syncing = true;
            masks.SelectedIndex = maskIndex;
            keys.SelectedIndex = keyIndex;
            syncing = false;

            SetRecording(false);
            message.Text = "";
            dialog.IsPrimaryButtonEnabled = true;
            RefreshRecorder();
        };

        masks.SelectionChanged += (_, _) =>
        {
            if (syncing) return;
            SetRecording(false);
            message.Text = "";
            RefreshRecorder();
        };

        keys.SelectionChanged += (_, _) =>
        {
            if (syncing) return;
            SetRecording(false);
            message.Text = "";
            dialog.IsPrimaryButtonEnabled = keys.SelectedIndex >= 0;
            RefreshRecorder();
        };

        dialog.PrimaryButtonClick += (_, e) =>
        {
            if (masks.SelectedIndex < 0 || keys.SelectedIndex < 0)
            {
                e.Cancel = true;
                return;
            }
            message.Text = onApply(new Shortcut(Shortcut.Masks[masks.SelectedIndex], Shortcut.Keys[keys.SelectedIndex]));
            e.Cancel = message.Text != "";
        };

        dialog.SecondaryButtonClick += (_, e) =>
        {
            message.Text = onApply(default);
            e.Cancel = message.Text != "";
        };

        RefreshRecorder();
        return dialog;
    }

    internal sealed class ModifierBar
    {
        Color accent;
        readonly Action? onChanged;
        internal ToggleButton CtrlButton { get; }
        internal ToggleButton ShiftButton { get; }
        internal ToggleButton AltButton { get; }
        internal ToggleButton WinButton { get; }
        public Grid Root { get; }

        internal ModifierBar(Color accent, Action? onChanged = null)
        {
            this.accent = accent;
            this.onChanged = onChanged;

            var label = new TextBlock
            {
                Text = L.T("组合修饰", "Mods"),
                FontSize = 11,
                Opacity = 0.74,
                VerticalAlignment = VerticalAlignment.Center
            };

            ToggleButton MakeMod(string text)
            {
                var btn = new ToggleButton
                {
                    Content = text,
                    Height = 26,
                    MinWidth = 0,
                    Padding = new Thickness(4, 0, 4, 0),
                    FontSize = 11,
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetName(btn, L.F("组合修饰键 {0}", "Modifier {0}", text));
                btn.Click += (_, _) =>
                {
                    RefreshStyle(btn);
                    this.onChanged?.Invoke();
                };
                return btn;
            }

            CtrlButton = MakeMod("Ctrl");
            ShiftButton = MakeMod("Shift");
            AltButton = MakeMod("Alt");
            WinButton = MakeMod("Win");

            var pills = new Grid { ColumnSpacing = 4 };
            for (int c = 0; c < 4; c++) pills.ColumnDefinitions.Add(new());
            Grid.SetColumn(CtrlButton, 0); pills.Children.Add(CtrlButton);
            Grid.SetColumn(ShiftButton, 1); pills.Children.Add(ShiftButton);
            Grid.SetColumn(AltButton, 2); pills.Children.Add(AltButton);
            Grid.SetColumn(WinButton, 3); pills.Children.Add(WinButton);

            Root = new Grid { ColumnSpacing = 6 };
            Root.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Root.ColumnDefinitions.Add(new());
            Root.Children.Add(label);
            Grid.SetColumn(pills, 1);
            Root.Children.Add(pills);
            ToolTipService.SetToolTip(Root, L.T(
                "点亮修饰键后再点下方主键，可手动组合 Alt+Tab、Win+D、Alt+F4 等系统热键；不点亮则直接绑定单键（含 Win）",
                "Toggle modifiers then click a key below for system shortcuts (Alt+Tab, Win+D, Alt+F4); leave off for single keys (including Win)"));
        }

        void RefreshStyle(ToggleButton btn)
        {
            bool on = btn.IsChecked == true;
            btn.BorderThickness = new Thickness(on ? 1.5 : 1);
            if (on) btn.BorderBrush = new SolidColorBrush(accent);
            else btn.ClearValue(Control.BorderBrushProperty);
        }

        public int Mask =>
            (CtrlButton.IsChecked == true ? KeyboardOutput.ModCtrl : 0)
            | (ShiftButton.IsChecked == true ? KeyboardOutput.ModShift : 0)
            | (AltButton.IsChecked == true ? KeyboardOutput.ModAlt : 0)
            | (WinButton.IsChecked == true ? KeyboardOutput.ModWin : 0);

        public void SetFromCode(int code, Color? accentOverride = null)
        {
            if (accentOverride is Color nextAccent) accent = nextAccent;
            int mods = code & KeyboardOutput.ModMask;
            CtrlButton.IsChecked = (mods & KeyboardOutput.ModCtrl) != 0;
            ShiftButton.IsChecked = (mods & KeyboardOutput.ModShift) != 0;
            AltButton.IsChecked = (mods & KeyboardOutput.ModAlt) != 0;
            WinButton.IsChecked = (mods & KeyboardOutput.ModWin) != 0;
            RefreshStyle(CtrlButton);
            RefreshStyle(ShiftButton);
            RefreshStyle(AltButton);
            RefreshStyle(WinButton);
        }

        public int ApplyToKey(int vk) =>
            KeyboardOutput.Pack(
                vk,
                ctrl: CtrlButton.IsChecked == true,
                shift: ShiftButton.IsChecked == true,
                alt: AltButton.IsChecked == true,
                win: WinButton.IsChecked == true);
    }

    internal static Button CreateKeyboardCaptureButton(Action<int> onCaptured, bool allowCombos = true, FlyoutBase? hostFlyout = null)
    {
        bool capturing = false;
        int pendingBareModVk = 0;
        IDisposable? captureGuard = null;

        var icon = new FontIcon
        {
            Glyph = "\uE765",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 14
        };
        var label = new TextBlock
        {
            Text = allowCombos ? L.T("按键盘录入（支持组合键）…", "Press key or shortcut…") : L.T("按键盘直接录入…", "Press a key to bind…"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var content = new Grid
        {
            ColumnSpacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon);
        Grid.SetColumn(label, 1);
        content.Children.Add(label);

        var button = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.2)
        };
        AutomationProperties.SetName(button, L.T("按键盘直接录入", "Capture key from keyboard"));
        if (allowCombos)
        {
            ToolTipService.SetToolTip(button, L.T(
                "录入期间会暂停手柄键盘输出防止误触；Win、Alt+Tab 等系统保留热键可直接使用下方预设或勾选修饰键",
                "Controller key output pauses while capturing; use presets or modifier toggles below for Win, Alt+Tab, and other OS-reserved hotkeys"));
        }

        void SetCapturing(bool active, string? hint = null)
        {
            capturing = active;
            if (active)
            {
                captureGuard ??= Engine.EnterKeyboardCapture();
                label.Text = hint ?? (allowCombos
                    ? L.T("请按下按键（Win/Alt+Tab 请用下方预设或修饰键）…", "Press key (use presets/mods below for Win/Alt+Tab)…")
                    : L.T("请按下任意支持的键盘按键…", "Press any supported key…"));
                button.BorderBrush = new SolidColorBrush(ProtocolTheme.Keyboard);
                button.Background = new SolidColorBrush(ProtocolTheme.WithAlpha(ProtocolTheme.Keyboard, 34));
            }
            else
            {
                pendingBareModVk = 0;
                captureGuard?.Dispose();
                captureGuard = null;
                label.Text = allowCombos ? L.T("按键盘录入（支持组合键）…", "Press key or shortcut…") : L.T("按键盘直接录入…", "Press a key to bind…");
                button.ClearValue(Control.BorderBrushProperty);
                button.ClearValue(Control.BackgroundProperty);
            }
        }

        button.Click += (_, _) =>
        {
            SetCapturing(!capturing);
            if (capturing) button.Focus(FocusState.Programmatic);
        };

        button.LostFocus += (_, _) =>
        {
            if (capturing) SetCapturing(false);
        };

        button.Unloaded += (_, _) =>
        {
            if (capturing || captureGuard != null) SetCapturing(false);
        };

        if (hostFlyout != null)
        {
            hostFlyout.Closed += (_, _) =>
            {
                if (capturing || captureGuard != null) SetCapturing(false);
            };
        }

        button.PreviewKeyDown += (_, e) =>
        {
            if (!capturing) return;
            e.Handled = true;

            int vk = NormalizeVirtualKey(e.Key);
            bool ctrl = IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.LeftControl) || IsKeyDown(VirtualKey.RightControl);
            bool shift = IsKeyDown(VirtualKey.Shift) || IsKeyDown(VirtualKey.LeftShift) || IsKeyDown(VirtualKey.RightShift);
            bool alt = IsKeyDown(VirtualKey.Menu) || IsKeyDown(VirtualKey.LeftMenu) || IsKeyDown(VirtualKey.RightMenu);
            bool win = IsKeyDown(VirtualKey.LeftWindows) || IsKeyDown(VirtualKey.RightWindows);

            if (allowCombos && IsModifierKey(e.Key))
            {
                bool hasCtrl = ctrl || vk == 17;
                bool hasShift = shift || vk == 16;
                bool hasAlt = alt || vk == 18;
                bool hasWin = win || vk == 91;
                int modCount = (hasCtrl ? 1 : 0) + (hasShift ? 1 : 0) + (hasAlt ? 1 : 0) + (hasWin ? 1 : 0);
                pendingBareModVk = modCount == 1 && vk is 16 or 17 or 18 or 91 ? vk : 0;
                var mods = new System.Collections.Generic.List<string>(4);
                if (hasCtrl) mods.Add("Ctrl");
                if (hasShift) mods.Add("Shift");
                if (hasAlt) mods.Add("Alt");
                if (hasWin) mods.Add("Win");
                string prefix = string.Join("+", mods);
                SetCapturing(true, L.F("{0}+…（再按主键，松开绑单键）", "{0}+… (press key, or release for modifier)", prefix));
                return;
            }

            pendingBareModVk = 0;
            int packed = allowCombos ? KeyboardOutput.Pack(vk, ctrl, shift, alt, win) : vk;
            if (packed != 0 && KeyboardOutput.IsValidBinding(packed))
            {
                SetCapturing(false);
                onCaptured(packed);
            }
            else
            {
                SetCapturing(true, L.T("暂不支持该按键，请按其他键…", "Key not supported; press another…"));
            }
        };

        button.PreviewKeyUp += (_, e) =>
        {
            if (!capturing || !allowCombos || pendingBareModVk == 0) return;
            int vk = NormalizeVirtualKey(e.Key);
            if (vk == pendingBareModVk && KeyboardOutput.IsValidBinding(vk))
            {
                e.Handled = true;
                SetCapturing(false);
                onCaptured(vk);
            }
        };

        return button;
    }
}
