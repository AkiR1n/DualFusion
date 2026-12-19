using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DualFusion;

// Zero-scroll Bluetooth Composite DS5 & HD Haptics diagnostic & hardware self-test panel (476x556 Companion).
internal sealed class BtDebugView
{
    readonly App app;
    readonly Dashboard host;

    readonly SolidColorBrush okBrush = new();
    readonly SolidColorBrush warnBrush = new();
    readonly SolidColorBrush mutedBrush = new();
    readonly SolidColorBrush hapBrush = new();
    readonly SolidColorBrush audBrush = new();
    readonly SolidColorBrush micBrush = new();
    readonly SolidColorBrush trackBrush = new();

    TextBlock? stateLine, driverLine, hid02Line, audioLine, micLine, pacerLine, errorLine, endpointLine;
    ScaleTransform? hapScale, audScale, micScale;
    TextBlock? hapPctText, audPctText, micPctText;
    long nextAudioPollTick;

    internal BtDebugView(App owner, Dashboard dashboard)
    {
        app = owner;
        host = dashboard;
    }

    void UpdateBrushes()
    {
        bool dark = host.ActualTheme == ElementTheme.Dark;
        okBrush.Color = dark ? ProtocolTheme.XInput : ProtocolTheme.XInputDarkText;
        warnBrush.Color = dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText;
        mutedBrush.Color = dark ? Color.FromArgb(180, 220, 224, 232) : Color.FromArgb(180, 45, 50, 60);
        hapBrush.Color = dark ? Color.FromArgb(255, 96, 198, 255) : Color.FromArgb(255, 0, 108, 184);
        audBrush.Color = dark ? Color.FromArgb(255, 166, 138, 255) : Color.FromArgb(255, 102, 68, 210);
        micBrush.Color = dark ? Color.FromArgb(255, 76, 214, 148) : Color.FromArgb(255, 16, 138, 76);
        trackBrush.Color = dark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0);
    }

    Border Card(UIElement child, Thickness? pad = null) => new()
    {
        Style = (Style)host.Resources["Card"],
        Padding = pad ?? new Thickness(11, 7, 11, 7),
        Child = child
    };

    static Grid MetricRow(string label, out TextBlock value)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new() { Width = new GridLength(98) });
        g.ColumnDefinitions.Add(new());
        g.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center });
        value = new TextBlock { Text = "--", FontSize = 11.5, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(value, 1);
        g.Children.Add(value);
        return g;
    }

    Grid LevelRow(string label, Brush fill, out ScaleTransform scale, out TextBlock pct)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new() { Width = new GridLength(98) });
        g.ColumnDefinitions.Add(new());
        g.ColumnDefinitions.Add(new() { Width = new GridLength(36) });
        g.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center });
        var track = new Grid { Height = 7, CornerRadius = new CornerRadius(3.5), Background = trackBrush, VerticalAlignment = VerticalAlignment.Center };
        scale = new ScaleTransform { ScaleX = 0, ScaleY = 1 };
        var bar = new Border
        {
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            Background = fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5),
            RenderTransform = scale
        };
        track.Children.Add(bar);
        Grid.SetColumn(track, 1);
        g.Children.Add(track);
        pct = new TextBlock { Text = "0%", FontSize = 11.5, Opacity = 0.78, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(pct, 2);
        g.Children.Add(pct);
        return g;
    }

    internal void Build(StackPanel page)
    {
        UpdateBrushes();
        nextAudioPollTick = 0;

        // Card 1: Composite Pipeline & Driver Status
        var s1 = new StackPanel { Spacing = 4 };
        s1.Children.Add(new TextBlock { Text = L.T("蓝牙复合链路状态", "Bluetooth Composite Link"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.86 });
        s1.Children.Add(MetricRow(L.T("复合起搏器", "BT Pacer"), out stateLine));
        s1.Children.Add(MetricRow(L.T("编码与缓冲", "Opus & Pad"), out driverLine));
        s1.Children.Add(MetricRow(L.T("虚拟 4ch 声卡", "Virtual 4ch"), out endpointLine));
        page.Children.Add(Card(s1));

        // Card 2: Live Counters & Peak Meters
        var s2 = new StackPanel { Spacing = 4 };
        s2.Children.Add(new TextBlock { Text = L.T("实时帧流与电平", "Live Packet Flow & Levels"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.86 });
        s2.Children.Add(MetricRow(L.T("游戏 0x02 输出", "Game 0x02"), out hid02Line));
        s2.Children.Add(MetricRow(L.T("4ch 音频回调", "4ch Audio"), out audioLine));
        s2.Children.Add(LevelRow(L.T("ch3/4 触觉峰值", "ch3/4 Haptics"), hapBrush, out hapScale, out hapPctText));
        s2.Children.Add(LevelRow(L.T("ch1/2 音频峰值", "ch1/2 Audio"), audBrush, out audScale, out audPctText));
        s2.Children.Add(MetricRow(L.T("无线麦 0xD4", "Mic 0xD4"), out micLine));
        s2.Children.Add(LevelRow(L.T("无线麦电平", "Mic Level"), micBrush, out micScale, out micPctText));
        s2.Children.Add(MetricRow(L.T("BT 已发报告", "BT Sent"), out pacerLine));
        s2.Children.Add(MetricRow(L.T("最近写入状态", "Last Write"), out errorLine));
        page.Children.Add(Card(s2));

        // Card 3: Direct Hardware Self-Tests (Bypass Game Audio to Verify Physical BT Link)
        var s3 = new StackPanel { Spacing = 6 };
        s3.Children.Add(new TextBlock { Text = L.T("绕过游戏 · 直发物理蓝牙硬件自检", "Direct Physical Bluetooth Self-Tests"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.86 });

        Button TestBtn(string text, Action act, bool accent = false)
        {
            var b = new Button
            {
                Content = text,
                Height = 30,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(4),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            b.Click += (_, _) => act();
            return b;
        }

        var rowA = new Grid { ColumnSpacing = 6 };
        rowA.ColumnDefinitions.Add(new());
        rowA.ColumnDefinitions.Add(new());
        rowA.ColumnDefinitions.Add(new());
        var bHap = TestBtn(L.T("测 0x32 触觉", "0x32 Haptics"), () => app.engine?.InjectBtHapticsTest(900), accent: true);
        var bSpk = TestBtn(L.T("测 0x36 扬声器", "0x36 Speaker"), () => app.engine?.InjectBtSpeakerTest(900));
        var bTrg = TestBtn(L.T("测强阻尼扳机", "Full Triggers"), () => app.engine?.InjectBtTriggerTest(2500));
        rowA.Children.Add(bHap);
        Grid.SetColumn(bSpk, 1); rowA.Children.Add(bSpk);
        Grid.SetColumn(bTrg, 2); rowA.Children.Add(bTrg);
        s3.Children.Add(rowA);

        var rowB = new Grid { ColumnSpacing = 6 };
        rowB.ColumnDefinitions.Add(new());
        rowB.ColumnDefinitions.Add(new());
        rowB.ColumnDefinitions.Add(new());
        var bRum = TestBtn(L.T("测 0x31 传统震动", "0x31 Rumble"), () => app.engine?.TestRumble(0x8080));
        var bInit = TestBtn(L.T("重发音圈唤醒", "Re-init DSP"), () => app.engine?.ForceBtVoiceCoilInit());
        var bVol = TestBtn(L.T("虚拟声卡 100%", "Set Audio 100%"), () =>
        {
            if (App.Testing) return;
            _ = Task.Run(() =>
            {
                try { using var ag = new AudioGuard(); ag.Apply(100, false); } catch { }
            });
            nextAudioPollTick = 0;
        });
        rowB.Children.Add(bRum);
        Grid.SetColumn(bInit, 1); rowB.Children.Add(bInit);
        Grid.SetColumn(bVol, 2); rowB.Children.Add(bVol);
        s3.Children.Add(rowB);

        page.Children.Add(Card(s3));
    }

    internal void Render(Status s)
    {
        if (stateLine == null || driverLine == null || hid02Line == null || audioLine == null || micLine == null || pacerLine == null || errorLine == null || endpointLine == null || hapScale == null || audScale == null || micScale == null || hapPctText == null || audPctText == null || micPctText == null)
            return;
        UpdateBrushes();

        var snap = app.engine?.GetBtDebugSnapshot() ?? default;
        if (!snap.Active)
        {
            stateLine.Text = L.T("未激活（请先用蓝牙连手柄并切到 DS5）", "Inactive (connect over BT and switch to DS5)");
            stateLine.Foreground = warnBrush;
            driverLine.Text = $"libopus={(NativeOpusEncoder.EnsureLoaded() ? "OK" : "Missing")}";
            hid02Line.Text = "--";
            audioLine.Text = "--";
            micLine.Text = "--";
            pacerLine.Text = "--";
            errorLine.Text = "--";
            hapScale.ScaleX = audScale.ScaleX = micScale.ScaleX = 0;
            hapPctText.Text = audPctText.Text = micPctText.Text = "0%";
        }
        else
        {
            stateLine.Text = L.F("运行中 · 音圈={0} · 音频流={1} · 麦双工={2}",
                "Active · VoiceCoil={0} · Stream={1} · Mic={2}",
                snap.VoiceCoilActive ? "ON" : "Wait",
                snap.AudioStreaming ? "ON" : "Idle",
                snap.MicDuplexActive ? "ON" : "OFF");
            stateLine.Foreground = okBrush;
            driverLine.Text = $"{(snap.IsOpusAvailable ? snap.OpusVersion : "Opus OFF")} · Write={snap.BtWriteLen}B (MaxOut={snap.MaxOutLen}B)";
            hid02Line.Text = $"{snap.Hid02Count} ({snap.LastHid02})";
            audioLine.Text = snap.AudioChunks > 0 ? $"{snap.AudioChunks} chunks ({snap.AudioChannels}ch 48kHz)" : L.T("0（等待游戏播放音频）", "0 (waiting for game audio)");
            micLine.Text = !snap.AllowBtMic
                ? L.T("已关闭（在主面板「音量 ▾」开启无线麦）", "Disabled (enable in Vol ▾ menu)")
                : !snap.MicStreaming
                    ? L.T("待机（有程序录音时自动唤醒）", "Standby (wakes when app records)")
                    : $"rx={snap.MicPackets} dec={snap.MicDecoded} ({snap.MicInfo})";
            pacerLine.Text = $"0x31={snap.Packets31} · 0x32={snap.Packets32} · 0x36={snap.Packets36}";
            if (snap.WriteErrors > 0)
            {
                errorLine.Text = $"ERR x{snap.WriteErrors}: {snap.LastWriteError}";
                errorLine.Foreground = warnBrush;
            }
            else
            {
                errorLine.Text = L.T("正常（0 错误）", "OK (0 errors)");
                errorLine.Foreground = okBrush;
            }

            hapPctText.Text = $"{snap.HapticPeakPct}%";
            audPctText.Text = $"{snap.AudioPeakPct}%";
            micPctText.Text = $"{snap.MicPeakPct}%";
            hapScale.ScaleX = Math.Clamp(snap.HapticPeakPct / 100.0, 0, 1);
            audScale.ScaleX = Math.Clamp(snap.AudioPeakPct / 100.0, 0, 1);
            micScale.ScaleX = Math.Clamp(snap.MicPeakPct / 100.0, 0, 1);
        }

        long now = Environment.TickCount64;
        if (!App.Testing && now >= nextAudioPollTick)
        {
            nextAudioPollTick = now + 2000;
            var targetText = endpointLine;
            _ = Task.Run(AudioGuard.Inspect).ContinueWith(t =>
            {
                if (t.Status != TaskStatus.RanToCompletion) return;
                var h = t.Result;
                host.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!h.Found || !h.HasRender)
                        targetText.Text = L.T("未检测到 DualSense 声卡", "DualSense audio device not found");
                    else
                        targetText.Text = $"{h.Channels}ch · {(h.Quadraphonic ? "Quad OK" : "Not Quad!")} · {h.VolumePercent}%{(h.RenderMuted ? " (Muted)" : "")}";
                });
            });
        }
        else if (App.Testing)
        {
            endpointLine.Text = "4ch · Quad OK · 100%";
        }
    }
}
