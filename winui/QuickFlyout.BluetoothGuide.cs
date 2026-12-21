using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DualFusion;

internal sealed partial class QuickFlyout
{
    readonly struct GuideStepVisuals(Border card, Border badge, TextBlock number, FontIcon check, TextBlock title, TextBlock detail)
    {
        internal readonly Border Card = card;
        internal readonly Border Badge = badge;
        internal readonly TextBlock Number = number;
        internal readonly FontIcon Check = check;
        internal readonly TextBlock Title = title;
        internal readonly TextBlock Detail = detail;
    }

    // Inline 3-Step First-Run Bluetooth Pairing Guide Card + Manual Reopen Controls
    StackPanel btGuideSection = null!;
    FontIcon btGuideHeaderIcon = null!;
    TextBlock btGuideHeaderTitle = null!;
    Button btGuideRefreshBtn = null!;
    Button btGuideCloseBtn = null!;
    Border btGuideBanner = null!;
    FontIcon btGuideBannerIcon = null!;
    TextBlock btGuideBannerText = null!;
    Button btGuideBannerActionBtn = null!;
    GuideStepVisuals btStep1Ui;
    GuideStepVisuals btStep2Ui;
    GuideStepVisuals btStep3Ui;
    Button btScanPairBtn = null!;
    Button btOpenSettingsBtn = null!;
    Button btStep3ActionBtn = null!;

    // Manual reopen entries: disconnected telemetry pill + always-available footer icon toggle
    Button btGuideReopenPill = null!;
    TextBlock btGuideReopenText = null!;
    Button btGuideFooterBtn = null!;

    BluetoothEnvSnapshot btEnv = BluetoothEnvSnapshot.Unknown;
    BluetoothScanState btScanState = BluetoothScanState.Idle;
    string btScanMessage = "";
    BluetoothGuideAction btBannerAction = BluetoothGuideAction.None;
    BluetoothGuideAction btStep3Action = BluetoothGuideAction.None;
    bool btGuideFirstRunDismissable;
    bool btGuideProbing;
    bool btGuideRadioBusy;
    bool btUsbipAvailable;
    bool btUsbipChecked;
    long nextBtProbeTick;
    long nextUsbipCheckTick;
    CancellationTokenSource? btProbeCts;
    CancellationTokenSource? btScanCts;

    // Deterministic overrides for --smoke automated UI verification
    bool? btTestUsbipOverride;
    bool? btTestElevatedOverride;
    bool? btTestStoreOverride;

    internal bool IsBluetoothGuideVisible => btGuideSection != null && btGuideSection.Visibility == Visibility.Visible;
    internal Button BtGuideDismissBtn => btGuideCloseBtn;
    internal Button BtGuideReopenPill => btGuideReopenPill;
    internal Button BtGuideFooterBtn => btGuideFooterBtn;
    internal FrameworkElement BtGuideSectionRoot => btGuideSection;

    internal double GetGuideOverflowDip()
    {
        if (btGuideSection == null || modeSlotHost == null) return 0;
        btGuideSection.UpdateLayout();
        modeSlotHost.UpdateLayout();
        double availW = modeSlotHost.ActualWidth > 0 ? modeSlotHost.ActualWidth : 360;
        btGuideSection.Measure(new Windows.Foundation.Size(availW, double.PositiveInfinity));
        double availH = modeSlotHost.ActualHeight > 0 ? modeSlotHost.ActualHeight : 260;
        return Math.Max(0, btGuideSection.DesiredSize.Height - availH);
    }

    internal void SetBluetoothGuideTestState(
        BluetoothEnvSnapshot env,
        bool? usbipAvailable = null,
        bool? elevated = null,
        bool? isStoreBuild = null,
        BluetoothScanState scanState = BluetoothScanState.Idle,
        string scanMessage = "")
    {
        btEnv = env;
        btTestUsbipOverride = usbipAvailable;
        btTestElevatedOverride = elevated;
        btTestStoreOverride = isStoreBuild;
        btScanState = scanState;
        btScanMessage = scanMessage;
        lastBtGuideKey = null;
        lastTelemetryKey = default;
    }

    void InitBluetoothGuideUi()
    {
        // ---- Disconnected-state quick reopen pill (shares right slot of telemetryRow when HidHide is hidden) ----
        btGuideReopenText = new TextBlock
        {
            Text = L.T("蓝牙配对指南", "BT Guide"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        btGuideReopenPill = new Button
        {
            Padding = new Thickness(8, 3, 8, 3),
            MinHeight = 26,
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new FontIcon { Glyph = "\uE702", FontFamily = IconFont, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center },
                    btGuideReopenText
                }
            }
        };
        AutomationProperties.SetName(btGuideReopenPill, L.T("打开蓝牙配对指南", "Open Bluetooth pairing guide"));
        ToolTipService.SetToolTip(btGuideReopenPill, L.T("打开 DualSense 蓝牙连接新手引导", "Open DualSense Bluetooth pairing guide"));
        btGuideReopenPill.Click += (_, _) => app.OpenBluetoothGuide();

        // ---- Always-reachable footer Bluetooth guide toggle button ----
        btGuideFooterBtn = FooterGlyph("\uE702", L.T("蓝牙配对指南", "Bluetooth Pairing Guide"), () => app.ToggleBluetoothGuide());

        // ---- Guide Header Row ----
        btGuideHeaderIcon = new FontIcon
        {
            Glyph = "\uE702",
            FontFamily = IconFont,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        btGuideHeaderTitle = new TextBlock
        {
            Text = L.T("蓝牙配对引导", "Bluetooth Setup Guide"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        btGuideRefreshBtn = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new FontIcon { Glyph = "\uE72C", FontFamily = IconFont, FontSize = 11 }
        };
        AutomationProperties.SetName(btGuideRefreshBtn, L.T("重新检测蓝牙状态", "Re-check Bluetooth status"));
        ToolTipService.SetToolTip(btGuideRefreshBtn, L.T("刷新蓝牙状态", "Refresh Bluetooth status"));
        btGuideRefreshBtn.Click += (_, _) => RefreshBluetoothEnvAsync(force: true);

        btGuideCloseBtn = new Button
        {
            Content = L.T("不再提示", "Don't show"),
            Height = 24,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        AutomationProperties.SetName(btGuideCloseBtn, L.T("不再提示蓝牙引导", "Dismiss Bluetooth guide"));
        btGuideCloseBtn.Click += (_, _) =>
        {
            CancelBluetoothScan();
            if (btGuideFirstRunDismissable)
                app.DismissBluetoothGuide();
            else
                app.CompleteBluetoothGuide();
        };

        var headerRow = new Grid { ColumnSpacing = 5, MinHeight = 22 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition());
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(btGuideHeaderIcon);
        Grid.SetColumn(btGuideHeaderTitle, 1);
        Grid.SetColumn(btGuideRefreshBtn, 2);
        Grid.SetColumn(btGuideCloseBtn, 3);
        headerRow.Children.Add(btGuideHeaderTitle);
        headerRow.Children.Add(btGuideRefreshBtn);
        headerRow.Children.Add(btGuideCloseBtn);

        // ---- Pre-Check & Live Status Banner ----
        btGuideBannerIcon = new FontIcon
        {
            Glyph = "\uE702",
            FontFamily = IconFont,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        btGuideBannerText = new TextBlock
        {
            Text = L.T("正在检测本机蓝牙状态…", "Checking Bluetooth status…"),
            FontSize = 11.2,
            LineHeight = 14.5,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        btGuideBannerActionBtn = new Button
        {
            Height = 24,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Visibility = Visibility.Collapsed
        };
        btGuideBannerActionBtn.Click += async (_, _) => await ExecuteBluetoothGuideActionAsync(btBannerAction);

        var bannerGrid = new Grid { ColumnSpacing = 7 };
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition());
        bannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bannerGrid.Children.Add(btGuideBannerIcon);
        Grid.SetColumn(btGuideBannerText, 1);
        Grid.SetColumn(btGuideBannerActionBtn, 2);
        bannerGrid.Children.Add(btGuideBannerText);
        bannerGrid.Children.Add(btGuideBannerActionBtn);

        btGuideBanner = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 6, 4),
            Child = bannerGrid
        };

        // ---- Step 1: Enter Pairing Mode ----
        btStep1Ui = CreateGuideStepCard(1, trailing: null);

        // ---- Step 2: Pair in Windows (In-App Scan & Pair + Windows BT Settings) ----
        btScanPairBtn = new Button
        {
            Content = L.T("扫描配对", "Scan & Pair"),
            Height = 22,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"]
        };
        AutomationProperties.SetName(btScanPairBtn, L.T("应用内扫描并配对 DualSense", "Scan and pair DualSense in-app"));
        ToolTipService.SetToolTip(btScanPairBtn, L.T("自动扫描快速双闪蓝灯的 DualSense 并一键配对", "Scan for a pairing-mode DualSense and pair in one click"));
        btScanPairBtn.Click += async (_, _) => await OnScanPairClickedAsync();

        btOpenSettingsBtn = new Button
        {
            Content = L.T("蓝牙设置 ↗", "BT Settings ↗"),
            Height = 22,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["DefaultButtonStyle"]
        };
        AutomationProperties.SetName(btOpenSettingsBtn, L.T("打开 Windows 蓝牙设置", "Open Windows Bluetooth Settings"));
        ToolTipService.SetToolTip(btOpenSettingsBtn, L.T("打开 Windows 蓝牙和设备设置（ms-settings:bluetooth）", "Open Windows Bluetooth & devices settings"));
        btOpenSettingsBtn.Click += (_, _) =>
        {
            if (!App.Testing) BluetoothService.OpenWindowsBluetoothSettings();
        };

        var step2Btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { btScanPairBtn, btOpenSettingsBtn }
        };
        btStep2Ui = CreateGuideStepCard(2, trailing: step2Btns);

        // ---- Step 3: Bridge to Wireless Full Mode ----
        btStep3ActionBtn = new Button
        {
            Height = 22,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(4),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Visibility = Visibility.Collapsed
        };
        btStep3ActionBtn.Click += async (_, _) => await ExecuteBluetoothGuideActionAsync(btStep3Action);
        btStep3Ui = CreateGuideStepCard(3, trailing: btStep3ActionBtn);

        btGuideSection = new StackPanel
        {
            Spacing = 4,
            Padding = new Thickness(0, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Children =
            {
                headerRow,
                btGuideBanner,
                btStep1Ui.Card,
                btStep2Ui.Card,
                btStep3Ui.Card
            }
        };
    }

    static GuideStepVisuals CreateGuideStepCard(int number, FrameworkElement? trailing)
    {
        var numText = new TextBlock
        {
            Text = number.ToString(),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var checkIcon = new FontIcon
        {
            Glyph = "\uE73E",
            FontFamily = IconFont,
            FontSize = 9.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var badge = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
            Child = new Grid { Children = { numText, checkIcon } }
        };

        var titleText = new TextBlock
        {
            FontSize = 11.8,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var topLine = new Grid { ColumnSpacing = 6 };
        topLine.ColumnDefinitions.Add(new ColumnDefinition());
        topLine.Children.Add(titleText);
        if (trailing != null)
        {
            topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(trailing, 1);
            topLine.Children.Add(trailing);
        }

        var detailText = new TextBlock
        {
            FontSize = 10.8,
            LineHeight = 14,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var body = new Grid { ColumnSpacing = 7, RowSpacing = 1 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRowSpan(badge, 2);
        body.Children.Add(badge);
        Grid.SetColumn(topLine, 1);
        body.Children.Add(topLine);
        Grid.SetRow(detailText, 1);
        Grid.SetColumn(detailText, 1);
        body.Children.Add(detailText);

        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Child = body
        };

        return new GuideStepVisuals(card, badge, numText, checkIcon, titleText, detailText);
    }

    void ApplyBluetoothGuideLanguage()
    {
        btGuideReopenText.Text = L.T("蓝牙配对指南", "BT Guide");
        AutomationProperties.SetName(btGuideReopenPill, L.T("打开蓝牙配对指南", "Open Bluetooth pairing guide"));
        ToolTipService.SetToolTip(btGuideReopenPill, L.T("打开 DualSense 蓝牙连接新手引导", "Open DualSense Bluetooth pairing guide"));
        AutomationProperties.SetName(btGuideFooterBtn, L.T("蓝牙配对指南", "Bluetooth Pairing Guide"));
        ToolTipService.SetToolTip(btGuideFooterBtn, L.T("蓝牙配对指南", "Bluetooth Pairing Guide"));
        AutomationProperties.SetName(btGuideRefreshBtn, L.T("重新检测蓝牙状态", "Re-check Bluetooth status"));
        ToolTipService.SetToolTip(btGuideRefreshBtn, L.T("刷新蓝牙状态", "Refresh Bluetooth status"));
        btOpenSettingsBtn.Content = L.T("蓝牙设置 ↗", "BT Settings ↗");
        AutomationProperties.SetName(btOpenSettingsBtn, L.T("打开 Windows 蓝牙设置", "Open Windows Bluetooth Settings"));
        ToolTipService.SetToolTip(btOpenSettingsBtn, L.T("打开 Windows 蓝牙和设备设置（ms-settings:bluetooth）", "Open Windows Bluetooth & devices settings"));
        AutomationProperties.SetName(btScanPairBtn, L.T("应用内扫描并配对 DualSense", "Scan and pair DualSense in-app"));
        ToolTipService.SetToolTip(btScanPairBtn, L.T("自动扫描快速双闪蓝灯的 DualSense 并一键配对", "Scan for a pairing-mode DualSense and pair in one click"));
        lastBtGuideKey = null;
    }

    void ApplyBluetoothGuideLook()
    {
        lastBtGuideKey = null;
    }

    internal void OnSystemDeviceChanged()
    {
        if (App.Testing) return;
        if (IsBluetoothGuideVisible && app.Coordinator?.IsPrimaryVisible == true)
        {
            nextBtProbeTick = 0;
            nextUsbipCheckTick = 0;
            RefreshBluetoothEnvAsync(force: true);
        }
    }

    internal void OnBluetoothGuideStateChanged(bool forceProbe)
    {
        lastBtGuideKey = null;
        lastTelemetryKey = default;
        if (!forceProbe)
            CancelBluetoothScan();
        else
        {
            nextBtProbeTick = 0;
            nextUsbipCheckTick = 0;
        }
        UpdateModeSectionVisibility();
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
        if (forceProbe && !App.Testing)
            RefreshBluetoothEnvAsync(force: true);
    }

    void OnBluetoothGuidePrimaryOpened()
    {
        nextBtProbeTick = 0;
        nextUsbipCheckTick = 0;
        lastBtGuideKey = null;
    }

    void OnBluetoothGuidePrimaryHidden()
    {
        CancelBluetoothScan();
        CancelBluetoothProbe();
    }

    void DisposeBluetoothGuide()
    {
        CancelBluetoothScan();
        CancelBluetoothProbe();
    }

    void CancelBluetoothProbe()
    {
        var cts = btProbeCts;
        btProbeCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    void CancelBluetoothScan()
    {
        var cts = btScanCts;
        btScanCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        if (btScanState is BluetoothScanState.Scanning or BluetoothScanState.Pairing)
        {
            btScanState = BluetoothScanState.Idle;
            btScanMessage = "";
            lastBtGuideKey = null;
        }
    }

    async void RefreshBluetoothEnvAsync(bool force = false)
    {
        if (App.Testing || (btGuideProbing && !force)) return;
        btGuideProbing = true;
        CancelBluetoothProbe();
        var cts = btProbeCts = new CancellationTokenSource();
        try
        {
            var snapshot = await BluetoothService.ProbeAsync(cts.Token);
            if (cts.IsCancellationRequested) return;
            btEnv = snapshot;
            if (btScanState is BluetoothScanState.PairedWaitingConnect && snapshot.PairedDualSenseConnected)
            {
                btScanState = BluetoothScanState.Idle;
                btScanMessage = "";
            }
            lastBtGuideKey = null;
            if (app.Coordinator?.IsPrimaryVisible == true)
                Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            btGuideProbing = false;
            nextBtProbeTick = Environment.TickCount64 + 2500;
        }
    }

    async void RefreshUsbipReadinessAsync()
    {
        if (App.Testing) return;
        try
        {
            bool avail = await Task.Run(VirtualSense.IsUsbipAvailable);
            btUsbipAvailable = avail;
            btUsbipChecked = true;
            lastBtGuideKey = null;
            if (app.Coordinator?.IsPrimaryVisible == true)
                Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
        }
        catch { }
        finally
        {
            nextUsbipCheckTick = Environment.TickCount64 + 6000;
        }
    }

    async Task OnScanPairClickedAsync()
    {
        if (App.Testing) return;
        if (btScanState == BluetoothScanState.Scanning)
        {
            CancelBluetoothScan();
            Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
            return;
        }
        if (btScanState == BluetoothScanState.Pairing) return;

        CancelBluetoothScan();
        var cts = btScanCts = new CancellationTokenSource();
        btScanState = BluetoothScanState.Scanning;
        btScanMessage = "";
        lastBtGuideKey = null;
        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);

        try
        {
            var (paired, _) = await BluetoothService.ScanAndPairDualSenseAsync((state, msg) =>
            {
                window.DispatcherQueue.TryEnqueue(() =>
                {
                    if (cts.IsCancellationRequested) return;
                    btScanState = state;
                    btScanMessage = msg;
                    lastBtGuideKey = null;
                    if (app.Coordinator?.IsPrimaryVisible == true)
                        Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
                });
            }, cts.Token);

            if (!cts.IsCancellationRequested && paired)
            {
                app.engine?.NotifyDeviceChange();
                nextBtProbeTick = 0;
                RefreshBluetoothEnvAsync(force: true);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(btScanCts, cts)) btScanCts = null;
            cts.Dispose();
        }
    }

    async Task ExecuteBluetoothGuideActionAsync(BluetoothGuideAction action)
    {
        switch (action)
        {
            case BluetoothGuideAction.TurnOnBluetooth:
                if (App.Testing || btGuideRadioBusy) return;
                btGuideRadioBusy = true;
                btGuideBannerActionBtn.IsEnabled = false;
                try
                {
                    var (ok, msg) = await BluetoothService.TryTurnOnRadioAsync();
                    if (!ok)
                    {
                        BluetoothService.OpenWindowsBluetoothSettings();
                        if (!string.IsNullOrWhiteSpace(msg))
                            ShowSaveFeedback(saving: false, error: false, customText: L.T("已打开蓝牙设置", "Opened BT Settings"));
                    }
                    else
                    {
                        await Task.Delay(350);
                        RefreshBluetoothEnvAsync(force: true);
                    }
                }
                finally
                {
                    btGuideRadioBusy = false;
                    btGuideBannerActionBtn.IsEnabled = true;
                }
                break;

            case BluetoothGuideAction.OpenBluetoothSettings:
                if (!App.Testing) BluetoothService.OpenWindowsBluetoothSettings();
                break;

            case BluetoothGuideAction.SwitchToDs5Mode:
                app.CancelModeCandidate();
                app.Mode(OutputMode.DS5, bluetoothOverride: true);
                nextUsbipCheckTick = 0;
                lastBtGuideKey = null;
                Sync();
                Render(app.CurrentStatusSnapshot, app.CurrentWarningText);
                break;

            case BluetoothGuideAction.InstallUsbipDriver:
                await app.InstallUsbipFromGuideAsync();
                nextUsbipCheckTick = 0;
                break;

            case BluetoothGuideAction.OpenDriversSettings:
                app.CancelModeCandidate();
                app.OpenCompanion(CompanionRoute.SettingsDrivers, toggleIfSame: false);
                break;

            case BluetoothGuideAction.RestartAsAdmin:
                await app.ElevateFromGuideAsync();
                break;

            case BluetoothGuideAction.CompleteGuide:
                app.CompleteBluetoothGuide();
                break;
        }
    }

    void UpdateModeSectionVisibility(bool? connectedOverride = null, bool? isBtOverride = null, bool? pausedOverride = null)
    {
        var s = app.CurrentStatusSnapshot;
        bool conn = connectedOverride ?? s.Connected;
        bool isBt = isBtOverride ?? (conn && (s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth));
        bool paused = pausedOverride ?? app.Paused;
        bool showGuide = app.BtGuide.ShouldShow(conn, isBt, paused);
        var mode = CommittedMode;
        bool isVirtual = mode is not (OutputMode.Direct or OutputMode.Keyboard);

        btGuideSection.Visibility = showGuide ? Visibility.Visible : Visibility.Collapsed;
        virtualSection.Visibility = !showGuide && isVirtual ? Visibility.Visible : Visibility.Collapsed;
        directSection.Visibility = !showGuide && mode == OutputMode.Direct ? Visibility.Visible : Visibility.Collapsed;
        keyboardSection.Visibility = !showGuide && mode == OutputMode.Keyboard ? Visibility.Visible : Visibility.Collapsed;

        btGuideFooterBtn.Style = (Style)Application.Current.Resources[showGuide ? "AccentButtonStyle" : "SubtleButtonStyle"];
        UpdateWindowTargetSize();
    }

    (bool Show, bool Connected, bool IsBt, string Model, bool Paused, OutputMode BtMode, bool Usbip, bool Elevated, bool Store,
     BluetoothRadioStatus Radio, bool CanToggle, bool HasPaired, bool PairedConn, string PairedName,
     BluetoothScanState Scan, string ScanMsg, bool FirstRunAuto, bool Dark, bool IsEn, Color Accent)? lastBtGuideKey;

    void RenderBluetoothGuide(Status s, bool paused, bool connected, bool isBt)
    {
        bool showGuide = app.BtGuide.ShouldShow(connected, isBt, paused);
        bool visibilityChanged = showGuide != IsBluetoothGuideVisible;
        if (visibilityChanged)
        {
            if (showGuide)
            {
                nextBtProbeTick = 0;
                nextUsbipCheckTick = 0;
            }
            else
            {
                CancelBluetoothScan();
            }
            UpdateModeSectionVisibility(connected, isBt, paused);
            lastTelemetryKey = default;
        }

        if (!showGuide)
        {
            lastBtGuideKey = null;
            return;
        }

        if (connected && isBt && btScanState is BluetoothScanState.Scanning or BluetoothScanState.Pairing or BluetoothScanState.PairedWaitingConnect)
        {
            CancelBluetoothScan();
            btScanState = BluetoothScanState.Idle;
            btScanMessage = "";
        }

        long now = Environment.TickCount64;
        if (!App.Testing && app.Coordinator?.IsPrimaryVisible == true)
        {
            if (!btGuideProbing && btScanState is not (BluetoothScanState.Scanning or BluetoothScanState.Pairing) && now >= nextBtProbeTick)
                RefreshBluetoothEnvAsync();

            if ((connected && isBt) && (!btUsbipChecked || now >= nextUsbipCheckTick))
                RefreshUsbipReadinessAsync();
        }

        OutputMode btMode = Edited.ModeFor(bluetooth: true);
        bool usbip = btTestUsbipOverride ?? btUsbipAvailable;
        bool elevated = btTestElevatedOverride ?? VirtualSense.Elevated;
        bool isStore = btTestStoreOverride ?? StoreEnv.IsStoreBuild;
        bool firstRunAuto = !app.BtGuide.Completed && !app.BtGuide.Dismissed && !app.BtGuide.ManualOpen && !app.BtGuide.ShowingStep3Completion;

        var key = (showGuide, connected, isBt, s.Model, paused, btMode, usbip, elevated, isStore,
                   btEnv.RadioStatus, btEnv.CanToggleRadio, btEnv.HasPairedDualSense, btEnv.PairedDualSenseConnected, btEnv.PairedDeviceName,
                   btScanState, btScanMessage, firstRunAuto, dark, L.IsEnglish, accentColor);
        if (lastBtGuideKey == key) return;
        lastBtGuideKey = key;

        var vm = app.BtGuide.Evaluate(new BluetoothGuideInput(
            Connected: connected,
            IsBluetooth: isBt,
            Model: s.Model,
            Paused: paused,
            CurrentBluetoothMode: btMode,
            UsbipAvailable: usbip,
            Elevated: elevated,
            IsStoreBuild: isStore,
            Env: btEnv,
            ScanState: btScanState,
            ScanMessage: btScanMessage));

        btGuideFirstRunDismissable = vm.IsFirstRunDismissable;
        btGuideHeaderTitle.Text = vm.IsFirstRunDismissable
            ? L.T("首次蓝牙配对引导", "Bluetooth Setup Guide")
            : L.T("蓝牙配对指南", "Bluetooth Pairing Guide");
        btGuideHeaderIcon.Foreground = new SolidColorBrush(ProtocolTheme.OutputColor(OutputMode.DS5, s.Model, false, false, dark));
        btGuideCloseBtn.Content = vm.CloseButtonText;
        AutomationProperties.SetName(btGuideCloseBtn, vm.CloseButtonText);

        ApplyGuideBanner(vm);
        ApplyGuideStep(btStep1Ui, vm.Step1);
        ApplyGuideStep(btStep2Ui, vm.Step2);
        ApplyGuideStep(btStep3Ui, vm.Step3);

        btScanPairBtn.Content = vm.ScanButtonText;
        btScanPairBtn.IsEnabled = vm.CanScanInApp && btScanState != BluetoothScanState.Pairing;
        bool emphasizeScan = vm.CanScanInApp && !vm.IsScanningOrPairing && vm.Stage != BluetoothGuideStage.PairedDisconnected;
        btScanPairBtn.Style = (Style)Application.Current.Resources[emphasizeScan ? "AccentButtonStyle" : "DefaultButtonStyle"];

        btStep3Action = vm.Step3Action;
        if (vm.Step3Action != BluetoothGuideAction.None && !string.IsNullOrEmpty(vm.Step3ActionText))
        {
            btStep3ActionBtn.Content = vm.Step3ActionText;
            AutomationProperties.SetName(btStep3ActionBtn, vm.Step3ActionText);
            btStep3ActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            btStep3ActionBtn.Visibility = Visibility.Collapsed;
        }
    }

    void ApplyGuideBanner(BluetoothGuideViewModel vm)
    {
        Color toneColor = vm.BannerTone switch
        {
            BluetoothGuideTone.Success => dark ? ProtocolTheme.XInput : ProtocolTheme.XInputDarkText,
            BluetoothGuideTone.Warning => dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText,
            BluetoothGuideTone.Accent => ProtocolTheme.OutputColor(OutputMode.DS5, "", false, false, dark),
            _ => ProtocolTheme.MutedGray
        };

        btGuideBannerIcon.Glyph = vm.BannerTone switch
        {
            BluetoothGuideTone.Success => "\uE73E",
            BluetoothGuideTone.Warning => "\uE7BA",
            BluetoothGuideTone.Accent => "\uE702",
            _ => "\uE895"
        };
        btGuideBannerIcon.Foreground = new SolidColorBrush(toneColor);
        btGuideBanner.Background = new SolidColorBrush(ProtocolTheme.WithAlpha(toneColor, dark ? (byte)34 : (byte)22));
        btGuideBanner.BorderBrush = new SolidColorBrush(ProtocolTheme.WithAlpha(toneColor, dark ? (byte)96 : (byte)76));
        btGuideBannerText.Text = vm.BannerText;

        btBannerAction = vm.BannerAction;
        if (vm.BannerAction != BluetoothGuideAction.None && !string.IsNullOrEmpty(vm.BannerActionText))
        {
            btGuideBannerActionBtn.Content = vm.BannerActionText;
            AutomationProperties.SetName(btGuideBannerActionBtn, vm.BannerActionText);
            btGuideBannerActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            btGuideBannerActionBtn.Visibility = Visibility.Collapsed;
        }
    }

    void ApplyGuideStep(GuideStepVisuals ui, BluetoothGuideStep step)
    {
        ui.Title.Text = step.Title;
        ui.Detail.Text = step.Detail;

        Color green = dark ? ProtocolTheme.XInput : ProtocolTheme.XInputDarkText;
        Color blue = ProtocolTheme.OutputColor(OutputMode.DS5, "", false, false, dark);
        Color amber = dark ? ProtocolTheme.AmberWarn : ProtocolTheme.AmberWarnDarkText;
        Color white = Color.FromArgb(255, 255, 255, 255);

        switch (step.Status)
        {
            case GuideStepStatus.Done:
                ui.Badge.Background = new SolidColorBrush(green);
                ui.Badge.BorderBrush = new SolidColorBrush(green);
                ui.Number.Visibility = Visibility.Collapsed;
                ui.Check.Visibility = Visibility.Visible;
                ui.Check.Foreground = new SolidColorBrush(white);
                ui.Card.Background = new SolidColorBrush(ProtocolTheme.WithAlpha(green, dark ? (byte)20 : (byte)14));
                ui.Card.BorderBrush = new SolidColorBrush(ProtocolTheme.WithAlpha(green, dark ? (byte)64 : (byte)52));
                ui.Card.Opacity = 0.96;
                break;

            case GuideStepStatus.Active:
                ui.Badge.Background = new SolidColorBrush(blue);
                ui.Badge.BorderBrush = new SolidColorBrush(blue);
                ui.Number.Visibility = Visibility.Visible;
                ui.Number.Foreground = new SolidColorBrush(white);
                ui.Check.Visibility = Visibility.Collapsed;
                ui.Card.Background = new SolidColorBrush(ProtocolTheme.WithAlpha(blue, dark ? (byte)22 : (byte)14));
                ui.Card.BorderBrush = new SolidColorBrush(ProtocolTheme.WithAlpha(blue, dark ? (byte)76 : (byte)56));
                ui.Card.Opacity = 1.0;
                break;

            case GuideStepStatus.Blocked:
                ui.Badge.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                ui.Badge.BorderBrush = new SolidColorBrush(ProtocolTheme.WithAlpha(amber, 160));
                ui.Number.Visibility = Visibility.Visible;
                ui.Number.Foreground = new SolidColorBrush(amber);
                ui.Check.Visibility = Visibility.Collapsed;
                ui.Card.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                ui.Card.BorderBrush = GlassBackdrop.SubtleDividerBrush(dark);
                ui.Card.Opacity = 0.62;
                break;

            default: // Pending
                ui.Badge.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                ui.Badge.BorderBrush = new SolidColorBrush(ProtocolTheme.WithAlpha(ProtocolTheme.MutedGray, 165));
                ui.Number.Visibility = Visibility.Visible;
                ui.Number.Foreground = new SolidColorBrush(ProtocolTheme.MutedGray);
                ui.Check.Visibility = Visibility.Collapsed;
                ui.Card.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                ui.Card.BorderBrush = GlassBackdrop.SubtleDividerBrush(dark);
                ui.Card.Opacity = 0.78;
                break;
        }
    }
}
