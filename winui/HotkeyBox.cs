using System;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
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

    static int NormalizeVirtualKey(VirtualKey key) => key switch
    {
        VirtualKey.LeftShift or VirtualKey.RightShift => 16,
        VirtualKey.LeftControl or VirtualKey.RightControl => 17,
        VirtualKey.LeftMenu or VirtualKey.RightMenu => 18,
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
            recording = !recording;
            message.Text = "";
            RefreshRecorder();
            if (recording) recorder.Focus(FocusState.Programmatic);
        };

        recorder.LostFocus += (_, _) =>
        {
            if (!recording) return;
            recording = false;
            RefreshRecorder();
        };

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
                recording = false;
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

            recording = false;
            message.Text = "";
            dialog.IsPrimaryButtonEnabled = true;
            RefreshRecorder();
        };

        masks.SelectionChanged += (_, _) =>
        {
            if (syncing) return;
            recording = false;
            message.Text = "";
            RefreshRecorder();
        };

        keys.SelectionChanged += (_, _) =>
        {
            if (syncing) return;
            recording = false;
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

    internal static Button CreateKeyboardCaptureButton(Action<int> onCaptured, bool allowCombos = true)
    {
        bool capturing = false;
        int pendingBareModVk = 0;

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
            VerticalAlignment = VerticalAlignment.Center
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, label }
        };

        var button = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1.2)
        };
        AutomationProperties.SetName(button, L.T("按键盘直接录入", "Capture key from keyboard"));

        void SetCapturing(bool active, string? hint = null)
        {
            capturing = active;
            if (!active) pendingBareModVk = 0;
            if (active)
            {
                label.Text = hint ?? (allowCombos
                    ? L.T("请按下单键或组合键（如 Alt+F10）…", "Press a key or combo (e.g. Alt+F10)…")
                    : L.T("请按下任意支持的键盘按键…", "Press any supported key…"));
                button.BorderBrush = new SolidColorBrush(ProtocolTheme.Keyboard);
                button.Background = new SolidColorBrush(ProtocolTheme.WithAlpha(ProtocolTheme.Keyboard, 34));
            }
            else
            {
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
            if (capturing) SetCapturing(false);
        };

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
                pendingBareModVk = vk is 16 or 17 or 18 ? vk : 0;
                var mods = new System.Collections.Generic.List<string>(4);
                if (ctrl || vk == 17) mods.Add("Ctrl");
                if (shift || vk == 16) mods.Add("Shift");
                if (alt || vk == 18) mods.Add("Alt");
                if (win || e.Key is VirtualKey.LeftWindows or VirtualKey.RightWindows) mods.Add("Win");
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
