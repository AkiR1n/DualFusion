using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DualFusion;

// Zero-scroll Win11 Fluent 2 Bluetooth full-feature diagnostic & hardware self-test panel (476x556 Companion).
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
    readonly SolidColorBrush errBgBrush = new();

    TextBlock? linkValText, linkSubText;
    TextBlock? audioEpValText, audioEpSubText;
    TextBlock? writeValText, writeSubText;
    Border? errBanner;
    TextBlock? errBannerText;

    TextBlock? hid02Text, streamText, pacerSummaryText;
    ScaleTransform? hapScale, audScale, micScale;
    TextBlock? hapPctText, audPctText, micPctText, micTagText;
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
        errBgBrush.Color = dark ? Color.FromArgb(36, 252, 186, 74) : Color.FromArgb(28, 180, 96, 0);
    }

    Border Card(UIElement child, Thickness? pad = null) => new()
    {
        Style = (Style)host.Resources["Card"],
        Padding = pad ?? new Thickness(12, 9, 12, 9),
        Child = child
    };

    Border KpiTile(string caption, out TextBlock val, out TextBlock sub)
    {
        var cap = new TextBlock { Text = caption, FontSize = 11, Opacity = 0.68, TextTrimming = TextTrimming.CharacterEllipsis };
        val = new TextBlock { Text = "--", FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        sub = new TextBlock { Text = "--", FontSize = 10.5, Opacity = 0.68, TextTrimming = TextTrimming.CharacterEllipsis };
        return Card(new StackPanel { Spacing = 2, Children = { cap, val, sub } }, new Thickness(10, 8, 10, 8));
    }

    Grid MeterRow(string glyph, string label, Brush fill, out ScaleTransform scale, out TextBlock pct, TextBlock? extraTag = null)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new() { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new());
        g.ColumnDefinitions.Add(new() { Width = new GridLength(36) });

        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new FontIcon { Glyph = glyph, FontFamily = GlassBackdrop.IconFont, FontSize = 12, Foreground = fill, VerticalAlignment = VerticalAlignment.Center });
        left.Children.Add(new TextBlock { Text = label, FontSize = 12, Opacity = 0.86, VerticalAlignment = VerticalAlignment.Center });
        g.Children.Add(left);

        var trackWrap = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var track = new Grid { Height = 8, CornerRadius = new CornerRadius(4), Background = trackBrush };
        scale = new ScaleTransform { ScaleX = 0, ScaleY = 1 };
        var bar = new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5),
            RenderTransform = scale
        };
        track.Children.Add(bar);
        trackWrap.Children.Add(track);
        if (extraTag != null) trackWrap.Children.Add(extraTag);
        Grid.SetColumn(trackWrap, 1);
        g.Children.Add(trackWrap);

        pct = new TextBlock { Text = "0%", FontSize = 11.5, FontWeight = FontWeights.Medium, Opacity = 0.82, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(pct, 2);
        g.Children.Add(pct);
        return g;
    }

    internal void Build(StackPanel page)
    {
        UpdateBrushes();
        nextAudioPollTick = 0;

        // Section 1: 3 Compact KPI Status Tiles (Link / Virtual 4ch Audio / Write Health)
        var kpiRow = new Grid { ColumnSpacing = 8 };
        kpiRow.ColumnDefinitions.Add(new());
        kpiRow.ColumnDefinitions.Add(new());
        kpiRow.ColumnDefinitions.Add(new());

        var t0 = KpiTile(L.T("蓝牙链路", "BT Link"), out linkValText, out linkSubText);
        var t1 = KpiTile(L.T("虚拟声卡", "Virtual Audio"), out audioEpValText, out audioEpSubText);
        var t2 = KpiTile(L.T("写入状态", "HID Write"), out writeValText, out writeSubText);
        Grid.SetColumn(t0, 0); Grid.SetColumn(t1, 1); Grid.SetColumn(t2, 2);
        kpiRow.Children.Add(t0); kpiRow.Children.Add(t1); kpiRow.Children.Add(t2);
        page.Children.Add(kpiRow);

        // Conditional inline error banner (collapsed when 0 errors)
        errBannerText = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = warnBrush };
        errBanner = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = errBgBrush,
            Padding = new Thickness(10, 5, 10, 5),
            Visibility = Visibility.Collapsed,
            Child = errBannerText
        };
        page.Children.Add(errBanner);

        // Section 2: Live 3-Channel Level Meters & Compact Frame Flow
        var s2 = new StackPanel { Spacing = 8 };
        var head2 = new Grid { ColumnSpacing = 8 };
        head2.ColumnDefinitions.Add(new());
        head2.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head2.Children.Add(new TextBlock { Text = L.T("实时电平与帧流", "Live Levels & Stream"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.86 });
        pacerSummaryText = new TextBlock { Text = "0x31 0 · 0x32 0 · 0x39 0", FontSize = 11, Opacity = 0.64, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(pacerSummaryText, 1);
        head2.Children.Add(pacerSummaryText);
        s2.Children.Add(head2);

        micTagText = new TextBlock { Text = "--", FontSize = 10.5, Opacity = 0.66, TextTrimming = TextTrimming.CharacterEllipsis };
        s2.Children.Add(MeterRow("\uE877", L.T("触觉 ch3/4", "Haptics"), hapBrush, out hapScale, out hapPctText));
        s2.Children.Add(MeterRow("\uE767", L.T("音频 ch1/2", "Audio"), audBrush, out audScale, out audPctText));
        s2.Children.Add(MeterRow("\uE720", L.T("无线麦", "BT Mic"), micBrush, out micScale, out micPctText, micTagText));

        var flowGrid = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 2, 0, 0) };
        flowGrid.ColumnDefinitions.Add(new());
        flowGrid.ColumnDefinitions.Add(new());
        hid02Text = new TextBlock { Text = L.T("游戏指令：--", "Game 0x02: --"), FontSize = 11, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis };
        streamText = new TextBlock { Text = L.T("4ch 流：--", "4ch Stream: --"), FontSize = 11, Opacity = 0.72, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Right };
        flowGrid.Children.Add(hid02Text);
        Grid.SetColumn(streamText, 1); flowGrid.Children.Add(streamText);
        s2.Children.Add(flowGrid);

        page.Children.Add(Card(s2, new Thickness(12, 10, 12, 10)));

        // Section 3: Direct Hardware Self-Tests (2x3 Balanced Icon Grid)
        var s3 = new StackPanel { Spacing = 8 };
        s3.Children.Add(new TextBlock { Text = L.T("物理硬件直发自检", "Direct Hardware Self-Tests"), FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.86 });

        Button TestBtn(string glyph, string text, string tip, Action act, bool accent = false)
        {
            var inner = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = glyph, FontFamily = GlassBackdrop.IconFont, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = text, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center }
                }
            };
            var b = new Button
            {
                Content = inner,
                Height = 34,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(5),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            ToolTipService.SetToolTip(b, tip);
            b.Click += (_, _) => act();
            return b;
        }

        var rowA = new Grid { ColumnSpacing = 7 };
        rowA.ColumnDefinitions.Add(new());
        rowA.ColumnDefinitions.Add(new());
        rowA.ColumnDefinitions.Add(new());
        var bHap = TestBtn("\uE877", L.T("声学触觉", "Haptics"), L.T("直发 190Hz 左右扫频触觉（绕过游戏，随当前 0x32/0x39 流下发）", "Send direct 190Hz L→R haptics test over active 0x32/0x39 stream"), () => app.engine?.InjectBtHapticsTest(900), accent: true);
        var bSpk = TestBtn("\uE767", L.T("扬声器", "Speaker"), L.T("直发 0x39 440Hz Opus 测试音", "Send direct 0x39 440Hz Opus test tone"), () => app.engine?.InjectBtSpeakerTest(900));
        var bTrg = TestBtn("\uE7FC", L.T("强阻尼扳机", "Triggers"), L.T("锁定 L2/R2 满阻尼 2.5 秒后自动释放", "Lock L2/R2 full resistance for 2.5s"), () => app.engine?.InjectBtTriggerTest(2500));
        rowA.Children.Add(bHap);
        Grid.SetColumn(bSpk, 1); rowA.Children.Add(bSpk);
        Grid.SetColumn(bTrg, 2); rowA.Children.Add(bTrg);
        s3.Children.Add(rowA);

        var rowB = new Grid { ColumnSpacing = 7 };
        rowB.ColumnDefinitions.Add(new());
        rowB.ColumnDefinitions.Add(new());
        rowB.ColumnDefinitions.Add(new());
        var bRum = TestBtn("\uE7F5", L.T("传统震动", "Rumble"), L.T("直发 0x31 传统双马达震动", "Send 0x31 classic dual-motor rumble"), () => app.engine?.TestRumble(0x8080));
        var bInit = TestBtn("\uE72C", L.T("重发音圈", "Re-init DSP"), L.T("重新下发 0x31 音频路由与音圈唤醒", "Re-send 0x31 audio route & voice-coil init"), () => app.engine?.ForceBtVoiceCoilInit());
        var bVol = TestBtn("\uE995", L.T("声卡 100%", "Audio 100%"), L.T("将虚拟 DualSense 4ch 声卡重置为 100% 且取消静音", "Reset virtual 4ch DualSense endpoint to 100% unmuted"), () =>
        {
            if (App.Testing) return;
            _ = Task.Run(() =>
            {
                try { AudioGuard.SetRenderVolumePersistent(100, unmute: true, preferVirtual: true, strictScope: true); } catch { }
            });
            nextAudioPollTick = 0;
        });
        rowB.Children.Add(bRum);
        Grid.SetColumn(bInit, 1); rowB.Children.Add(bInit);
        Grid.SetColumn(bVol, 2); rowB.Children.Add(bVol);
        s3.Children.Add(rowB);

        page.Children.Add(Card(s3, new Thickness(12, 10, 12, 11)));
    }

    internal void Render(Status s)
    {
        if (linkValText == null || linkSubText == null || audioEpValText == null || audioEpSubText == null ||
            writeValText == null || writeSubText == null || errBanner == null || errBannerText == null ||
            hid02Text == null || streamText == null || pacerSummaryText == null ||
            hapScale == null || audScale == null || micScale == null ||
            hapPctText == null || audPctText == null || micPctText == null || micTagText == null)
            return;
        UpdateBrushes();

        var snap = app.engine?.GetBtDebugSnapshot() ?? default;
        if (!snap.Active)
        {
            linkValText.Text = L.T("未激活", "Inactive");
            linkValText.Foreground = warnBrush;
            linkSubText.Text = L.T("需蓝牙连手柄并切 DS5", "BT + DS5 required");
            audioEpSubText.Text = NativeOpusEncoder.EnsureLoaded() ? "libopus OK" : "Opus Missing";
            writeValText.Text = "--";
            writeValText.Foreground = mutedBrush;
            writeSubText.Text = L.T("等待起搏器", "Pacer idle");
            errBanner.Visibility = Visibility.Collapsed;
            hid02Text.Text = L.T("游戏指令：--", "Game 0x02: --");
            streamText.Text = L.T("4ch 流：--", "4ch Stream: --");
            pacerSummaryText.Text = "0x31 0 · 0x32 0 · 0x39 0";
            micTagText.Text = L.T("未运行", "Inactive");
            hapScale.ScaleX = audScale.ScaleX = micScale.ScaleX = 0;
            hapPctText.Text = audPctText.Text = micPctText.Text = "0%";
        }
        else
        {
            linkValText.Text = L.T("运行中", "Active");
            linkValText.Foreground = okBrush;
            linkSubText.Text = L.F("音圈{0} · 流{1} · 麦{2}", "DSP:{0} · Aud:{1} · Mic:{2}",
                snap.VoiceCoilActive ? "✓" : "…",
                snap.AudioStreaming ? "✓" : "·",
                snap.MicDuplexActive ? "✓" : "·");

            string opusShort = snap.IsOpusAvailable
                ? (snap.OpusVersion.Replace("libopus ", "Opus ").Trim())
                : "Opus OFF";
            audioEpSubText.Text = $"{opusShort} · {snap.BtWriteLen}B";

            if (snap.WriteErrors > 0)
            {
                writeValText.Text = L.F("{0} 错误", "{0} Err", snap.WriteErrors);
                writeValText.Foreground = warnBrush;
                errBannerText.Text = snap.LastWriteError;
                errBanner.Visibility = Visibility.Visible;
            }
            else
            {
                writeValText.Text = L.T("正常", "Healthy");
                writeValText.Foreground = okBrush;
                errBanner.Visibility = Visibility.Collapsed;
            }
            writeSubText.Text = $"MaxOut {snap.MaxOutLen}B · {(snap.AsyncWritePoolActive ? "Async4" : "Sync")} · Drop {snap.WriteDrops}";

            pacerSummaryText.Text = $"0x31 {snap.Packets31} · 0x32 {snap.Packets32} · 0x39 {snap.Packets39}";
            hid02Text.Text = L.F("指令 {0} ({1})", "0x02: {0} ({1})", snap.Hid02Count, snap.LastHid02);
            streamText.Text = snap.AudioChunks > 0
                ? L.F("4ch 流：{0} 帧 · 缓冲 {1}ms · 欠载 {2} · 裁剪 {3}", "4ch: {0} · Ring {1}ms · UR {2} · Trim {3}", snap.AudioChunks, snap.RingLevelMs, snap.AudioUnderruns, snap.AudioTrims)
                : L.T("4ch 流：待机", "4ch: Idle");

            micTagText.Text = !snap.AllowBtMic
                ? L.T("已禁用（在主面板「音量 ▾」开启）", "Off (enable in Vol ▾ menu)")
                : !snap.MicStreaming
                    ? L.T("待机（有程序录音时自动唤醒）", "Standby (wakes when recording)")
                    : $"0xD4 rx={snap.MicPackets} · {snap.MicInfo}";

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
            var targetVal = audioEpValText;
            _ = Task.Run(() => AudioGuard.Inspect(preferVirtual: true)).ContinueWith(t =>
            {
                if (t.Status != TaskStatus.RanToCompletion) return;
                var h = t.Result;
                host.DispatcherQueue.TryEnqueue(() =>
                {
                    if (h.RenderState == EndpointState.Disabled)
                    {
                        targetVal.Text = L.T("已禁用", "Disabled");
                        targetVal.Foreground = warnBrush;
                    }
                    else if (h.RenderState == EndpointState.Ambiguous)
                    {
                        targetVal.Text = L.T("多设备冲突", "Ambiguous");
                        targetVal.Foreground = warnBrush;
                    }
                    else if (!h.Found || !h.HasRender)
                    {
                        targetVal.Text = L.T("未就绪", "Missing");
                        targetVal.Foreground = warnBrush;
                    }
                    else
                    {
                        targetVal.Text = h.RenderMuted
                            ? L.F("{0}ch · 静音", "{0}ch · Muted", h.Channels)
                            : $"{h.Channels}ch · {h.VolumePercent}%";
                        targetVal.Foreground = h.Quadraphonic && !h.RenderMuted ? okBrush : warnBrush;
                    }
                });
            });
        }
        else if (App.Testing)
        {
            audioEpValText.Text = "4ch · 100%";
            audioEpValText.Foreground = okBrush;
        }
    }
}
