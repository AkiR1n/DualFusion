using System;
using System.IO;
using System.Text.Json;

namespace DualFusion;

internal enum BluetoothRadioStatus
{
    Unknown = 0,
    NoAdapter = 1,
    RadioOff = 2,
    RadioOn = 3
}

internal enum BluetoothScanState
{
    Idle = 0,
    Scanning = 1,
    Pairing = 2,
    PairedWaitingConnect = 3,
    NotFound = 4,
    Failed = 5
}

internal enum BluetoothGuideStage
{
    Checking = 0,
    NoAdapter = 1,
    RadioOff = 2,
    PairedDisconnected = 3,
    ReadyToPair = 4,
    UsbConnectedHint = 5,
    ConnectedNeedDs5Mode = 6,
    ConnectedNeedDriver = 7,
    ConnectedNeedAdmin = 8,
    ConnectedReady = 9
}

internal enum GuideStepStatus
{
    Pending = 0,
    Active = 1,
    Done = 2,
    Blocked = 3
}

internal enum BluetoothGuideTone
{
    Neutral = 0,
    Accent = 1,
    Warning = 2,
    Success = 3
}

internal enum BluetoothGuideAction
{
    None = 0,
    TurnOnBluetooth = 1,
    OpenBluetoothSettings = 2,
    SwitchToDs5Mode = 3,
    InstallUsbipDriver = 4,
    OpenDriversSettings = 5,
    RestartAsAdmin = 6,
    CompleteGuide = 7
}

internal readonly record struct PairedDualSenseInfo(
    string Name,
    string DeviceId,
    bool IsEdge,
    bool IsConnected
);

internal sealed record BluetoothEnvSnapshot(
    BluetoothRadioStatus RadioStatus,
    bool CanToggleRadio,
    bool HasPairedDualSense,
    bool PairedDualSenseConnected,
    string PairedDeviceName = "",
    bool PairedIsEdge = false,
    bool ProbeFailed = false
)
{
    internal static readonly BluetoothEnvSnapshot Unknown = new(
        BluetoothRadioStatus.Unknown,
        CanToggleRadio: false,
        HasPairedDualSense: false,
        PairedDualSenseConnected: false);
}

internal sealed record BluetoothGuideInput(
    bool Connected,
    bool IsBluetooth,
    string Model,
    bool Paused,
    OutputMode CurrentBluetoothMode,
    bool UsbipAvailable,
    bool Elevated,
    bool IsStoreBuild,
    BluetoothEnvSnapshot Env,
    BluetoothScanState ScanState = BluetoothScanState.Idle,
    string ScanMessage = ""
);

internal sealed record BluetoothGuideStep(
    int Number,
    GuideStepStatus Status,
    string Title,
    string Detail
);

internal sealed record BluetoothGuideViewModel(
    BluetoothGuideStage Stage,
    BluetoothGuideTone BannerTone,
    string BannerText,
    string BannerActionText,
    BluetoothGuideAction BannerAction,
    BluetoothGuideStep Step1,
    BluetoothGuideStep Step2,
    BluetoothGuideStep Step3,
    bool CanScanInApp,
    bool IsScanningOrPairing,
    string ScanButtonText,
    string Step3ActionText,
    BluetoothGuideAction Step3Action,
    bool IsFirstRunDismissable,
    string CloseButtonText
);

internal static class BluetoothMatcher
{
    internal static string FormatMacHex(ulong btAddress) =>
        (btAddress & 0xFFFFFFFFFFFFUL).ToString("X12");

    // Matches Sony DualSense (VID 054C / PID 0CE6) and DualSense Edge (VID 054C / PID 0DF2)
    // across Windows PnP / BTHENUM / AEP / HID device IDs and Bluetooth device names,
    // without falsely matching DualShock 4 (05C4/09CC) or Sony audio peripherals.
    internal static bool TryMatchDualSense(string? name, string? deviceId, out bool isEdge)
    {
        isEdge = false;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            string upper = deviceId.ToUpperInvariant();
            bool hasSonyVid = upper.Contains("VID_054C", StringComparison.Ordinal)
                || upper.Contains("VID&0002054C", StringComparison.Ordinal)
                || upper.Contains("VID&01054C", StringComparison.Ordinal)
                || upper.Contains("VID&02054C", StringComparison.Ordinal)
                || upper.Contains("054C_PID", StringComparison.Ordinal)
                || upper.Contains("054C&PID", StringComparison.Ordinal);

            if (hasSonyVid)
            {
                if (upper.Contains("PID_0DF2", StringComparison.Ordinal)
                    || upper.Contains("PID&0DF2", StringComparison.Ordinal)
                    || upper.Contains("PID&00000DF2", StringComparison.Ordinal))
                {
                    isEdge = true;
                    return true;
                }
                if (upper.Contains("PID_0CE6", StringComparison.Ordinal)
                    || upper.Contains("PID&0CE6", StringComparison.Ordinal)
                    || upper.Contains("PID&00000CE6", StringComparison.Ordinal))
                {
                    isEdge = false;
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            if (name.Contains("DualSense", StringComparison.OrdinalIgnoreCase))
            {
                isEdge = name.Contains("Edge", StringComparison.OrdinalIgnoreCase);
                return true;
            }
        }

        return false;
    }

    internal static string FriendlyModelName(string? name, bool isEdge)
    {
        if (isEdge || (!string.IsNullOrWhiteSpace(name) && name.Contains("Edge", StringComparison.OrdinalIgnoreCase)))
            return "DualSense Edge";
        return "DualSense";
    }
}

internal sealed record BluetoothGuidePersistence(bool Completed = false, bool Dismissed = false)
{
    internal static BluetoothGuidePersistence LoadFromGeneralFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return new();
            using var doc = JsonDocument.Parse(File.ReadAllText(filePath));
            bool completed = doc.RootElement.TryGetProperty("BtGuideCompleted", out var c) && c.ValueKind == JsonValueKind.True;
            bool dismissed = doc.RootElement.TryGetProperty("BtGuideDismissed", out var d) && d.ValueKind == JsonValueKind.True;
            return new(completed, dismissed);
        }
        catch
        {
            return new();
        }
    }
}

internal sealed class BluetoothGuideSession
{
    internal bool Completed { get; private set; }
    internal bool Dismissed { get; private set; }
    internal bool ManualOpen { get; private set; }
    internal bool ShowingStep3Completion { get; private set; }
    internal bool CollapsedForSession { get; private set; }

    internal void Load(bool completed, bool dismissed)
    {
        Completed = completed;
        Dismissed = dismissed;
        if (completed || dismissed)
            CollapsedForSession = false;
    }

    internal bool ShouldShow(bool connected, bool isBluetooth, bool paused)
    {
        if (ManualOpen) return true;
        if (paused) return false;
        if (ShowingStep3Completion && connected && isBluetooth) return true;
        if (!Completed && !Dismissed && !CollapsedForSession && !connected) return true;
        return false;
    }

    // Returns true ONLY on the first transition to Completed so the caller persists BtGuideCompleted once.
    internal bool ObserveConnection(bool connected, bool isBluetooth, bool guideCurrentlyDisplayed)
    {
        if (connected && isBluetooth)
        {
            bool newlyCompleted = !Completed;
            Completed = true;
            CollapsedForSession = false;
            if (guideCurrentlyDisplayed)
                ShowingStep3Completion = true;
            return newlyCompleted;
        }

        if (!connected && ShowingStep3Completion && !ManualOpen)
            ShowingStep3Completion = false;

        return false;
    }

    internal void OpenManual()
    {
        ManualOpen = true;
        CollapsedForSession = false;
    }

    // Persistent "Don't show again" action; returns true if Dismissed changed from false to true.
    internal bool Dismiss()
    {
        bool newlyDismissed = !Completed && !Dismissed;
        if (!Completed) Dismissed = true;
        ManualOpen = false;
        ShowingStep3Completion = false;
        CollapsedForSession = false;
        return newlyDismissed;
    }

    internal void CompleteAndClose()
    {
        ManualOpen = false;
        ShowingStep3Completion = false;
        CollapsedForSession = false;
    }

    // Transient toggle from the footer Bluetooth Guide button without overwriting persistent Dismissed.
    internal void ToggleFromButton(bool connected, bool isBluetooth, bool paused)
    {
        if (ShouldShow(connected, isBluetooth, paused))
        {
            bool wasAutoOnly = !ManualOpen && !ShowingStep3Completion && !Completed && !Dismissed && !connected && !paused;
            ManualOpen = false;
            ShowingStep3Completion = false;
            if (wasAutoOnly) CollapsedForSession = true;
        }
        else
        {
            OpenManual();
        }
    }

    internal BluetoothGuideViewModel Evaluate(BluetoothGuideInput input)
    {
        bool isFirstRunAuto = !Completed && !Dismissed && !ManualOpen && !ShowingStep3Completion;
        return BluetoothGuideEvaluator.Evaluate(input, isFirstRunAuto);
    }
}

internal static class BluetoothGuideEvaluator
{
    internal static BluetoothGuideViewModel Evaluate(BluetoothGuideInput input, bool isFirstRunDismissable)
    {
        var env = input.Env ?? BluetoothEnvSnapshot.Unknown;
        bool btConnected = input.Connected && input.IsBluetooth;
        bool usbConnected = input.Connected && !input.IsBluetooth;
        bool isDs5Mode = input.CurrentBluetoothMode is OutputMode.DS5 or OutputMode.DSE;
        string model = string.IsNullOrWhiteSpace(input.Model)
            ? BluetoothMatcher.FriendlyModelName(env.PairedDeviceName, env.PairedIsEdge)
            : input.Model;

        BluetoothGuideStage stage;
        if (btConnected)
        {
            if (!isDs5Mode)
                stage = BluetoothGuideStage.ConnectedNeedDs5Mode;
            else if (!input.UsbipAvailable)
                stage = BluetoothGuideStage.ConnectedNeedDriver;
            else if (!input.Elevated)
                stage = BluetoothGuideStage.ConnectedNeedAdmin;
            else
                stage = BluetoothGuideStage.ConnectedReady;
        }
        else if (env.RadioStatus == BluetoothRadioStatus.NoAdapter)
        {
            stage = BluetoothGuideStage.NoAdapter;
        }
        else if (env.RadioStatus == BluetoothRadioStatus.RadioOff)
        {
            stage = BluetoothGuideStage.RadioOff;
        }
        else if (usbConnected)
        {
            stage = BluetoothGuideStage.UsbConnectedHint;
        }
        else if (env.RadioStatus == BluetoothRadioStatus.Unknown)
        {
            stage = BluetoothGuideStage.Checking;
        }
        else if (env.HasPairedDualSense)
        {
            stage = BluetoothGuideStage.PairedDisconnected;
        }
        else
        {
            stage = BluetoothGuideStage.ReadyToPair;
        }

        // ---- Prerequisite / Status Banner ----
        BluetoothGuideTone tone;
        string bannerText;
        string bannerActionText = "";
        BluetoothGuideAction bannerAction = BluetoothGuideAction.None;

        switch (stage)
        {
            case BluetoothGuideStage.Checking:
                tone = BluetoothGuideTone.Neutral;
                bannerText = L.T("正在检测本机蓝牙适配器与配对记录…", "Checking Bluetooth adapter & paired controllers…");
                break;

            case BluetoothGuideStage.NoAdapter:
                tone = BluetoothGuideTone.Warning;
                bannerText = L.T(
                    "未检测到蓝牙适配器：请插入蓝牙 5.0+ 适配器，或直接使用 USB 有线连接。",
                    "No Bluetooth adapter found. Plug in a Bluetooth 5.0+ dongle or connect via USB.");
                break;

            case BluetoothGuideStage.RadioOff:
                tone = BluetoothGuideTone.Warning;
                bannerText = L.T(
                    "Windows 蓝牙开关未开启，开启后即可配对 DualSense。",
                    "Windows Bluetooth is off. Turn it on to pair DualSense.");
                if (env.CanToggleRadio)
                {
                    bannerActionText = L.T("开启蓝牙", "Turn On");
                    bannerAction = BluetoothGuideAction.TurnOnBluetooth;
                }
                else
                {
                    bannerActionText = L.T("蓝牙设置", "Settings");
                    bannerAction = BluetoothGuideAction.OpenBluetoothSettings;
                }
                break;

            case BluetoothGuideStage.PairedDisconnected:
                tone = BluetoothGuideTone.Accent;
                bannerText = L.F(
                    "已配对 {0}：短按一下 PS 键回连；若回连失败请在蓝牙设置中删除设备后重新配对。",
                    "{0} is already paired: tap PS to reconnect. If it fails, remove it in Bluetooth Settings and pair again.",
                    BluetoothMatcher.FriendlyModelName(env.PairedDeviceName, env.PairedIsEdge));
                bannerActionText = L.T("去删除/重配", "BT Settings");
                bannerAction = BluetoothGuideAction.OpenBluetoothSettings;
                break;

            case BluetoothGuideStage.UsbConnectedHint:
                tone = BluetoothGuideTone.Accent;
                bannerText = L.T(
                    "当前为 USB 有线连接：请先拔掉 USB 线，再按步骤 1 进入蓝牙配对模式。",
                    "Connected via USB: unplug the cable first, then follow Step 1 to enter pairing mode.");
                break;

            case BluetoothGuideStage.ReadyToPair:
                tone = BluetoothGuideTone.Accent;
                bannerText = L.T(
                    "蓝牙已开启，按下方 3 步快速配对 DualSense / Edge。",
                    "Bluetooth is on. Follow the 3 steps below to pair DualSense / Edge.");
                break;

            case BluetoothGuideStage.ConnectedNeedDs5Mode:
                tone = BluetoothGuideTone.Success;
                bannerText = L.F(
                    "{0} 蓝牙已连上！当前为 {1}，切至 DS5 模式可解锁完整触觉、扳机与音频。",
                    "{0} connected over Bluetooth! Switch from {1} to DS5 for HD haptics, triggers & audio.",
                    model,
                    CoreRuntime.OutputShortName(input.CurrentBluetoothMode));
                break;

            case BluetoothGuideStage.ConnectedNeedDriver:
                tone = BluetoothGuideTone.Success;
                bannerText = L.F(
                    "{0} 蓝牙已连上！安装 USB/IP 驱动即可启用蓝牙满血触觉与音频。",
                    "{0} connected over Bluetooth! Install the USB/IP driver to unlock full wireless haptics & audio.",
                    model);
                break;

            case BluetoothGuideStage.ConnectedNeedAdmin:
                tone = BluetoothGuideTone.Success;
                bannerText = input.IsStoreBuild
                    ? L.F(
                        "{0} 蓝牙已连上！完整蓝牙触觉需桌面版管理员权限（请在驱动页查看）。",
                        "{0} connected over Bluetooth! Full wireless haptics require Desktop admin privileges (see Drivers).",
                        model)
                    : L.F(
                        "{0} 蓝牙已连上！USB/IP 已就绪，管理员重启即可启用蓝牙满血模式。",
                        "{0} connected over Bluetooth! USB/IP is ready — restart as Admin for full wireless mode.",
                        model);
                break;

            default: // ConnectedReady
                tone = BluetoothGuideTone.Success;
                bannerText = L.F(
                    "{0} 蓝牙满血模式已就绪！下次短按 PS 键回连，长按 PS 键 10 秒关机省电。",
                    "{0} Wireless Full Mode ready! Next time: tap PS to reconnect, hold PS 10s to power off.",
                    model);
                break;
        }

        // ---- Step Statuses ----
        bool blocked = stage is BluetoothGuideStage.NoAdapter or BluetoothGuideStage.RadioOff;
        var s1Status = btConnected ? GuideStepStatus.Done
            : blocked ? GuideStepStatus.Blocked
            : stage == BluetoothGuideStage.PairedDisconnected ? GuideStepStatus.Done
            : stage == BluetoothGuideStage.Checking ? GuideStepStatus.Pending
            : GuideStepStatus.Active;

        var s2Status = btConnected ? GuideStepStatus.Done
            : blocked ? GuideStepStatus.Blocked
            : stage == BluetoothGuideStage.PairedDisconnected ? GuideStepStatus.Done
            : stage is BluetoothGuideStage.ReadyToPair or BluetoothGuideStage.UsbConnectedHint ? GuideStepStatus.Active
            : GuideStepStatus.Pending;

        var s3Status = stage == BluetoothGuideStage.ConnectedReady ? GuideStepStatus.Done
            : btConnected || stage == BluetoothGuideStage.PairedDisconnected ? GuideStepStatus.Active
            : GuideStepStatus.Pending;

        // ---- Step 1 Copy ----
        string step1Title = L.T("进入配对模式", "Enter Pairing Mode");
        string step1Detail = L.T(
            "拔掉 USB 线并确认熄灭 → 同时长按 Create + PS 约 3 秒至快速双闪蓝灯（慢闪是在找上次设备）",
            "Unplug USB & power off → hold Create + PS ~3s until fast double blue blinks (slow = reconnect)");

        // ---- Step 2 Copy & In-App Scan State ----
        bool canScan = env.RadioStatus == BluetoothRadioStatus.RadioOn && !btConnected;
        bool scanningOrPairing = input.ScanState is BluetoothScanState.Scanning or BluetoothScanState.Pairing;
        string scanBtnText = input.ScanState switch
        {
            BluetoothScanState.Scanning => L.T("停止扫描", "Stop Scan"),
            BluetoothScanState.Pairing => L.T("配对中…", "Pairing…"),
            _ => L.T("扫描配对", "Scan & Pair")
        };

        string step2Title = L.T("在 Windows 中配对", "Pair in Windows");
        string step2Detail = input.ScanState switch
        {
            BluetoothScanState.Scanning => !string.IsNullOrWhiteSpace(input.ScanMessage)
                ? input.ScanMessage
                : L.T("正在扫描配对中的 DualSense，请保持快速双闪蓝灯…", "Scanning for DualSense… keep lightbar double-blinking blue."),
            BluetoothScanState.Pairing => !string.IsNullOrWhiteSpace(input.ScanMessage)
                ? input.ScanMessage
                : L.T("已发现手柄，正在一键配对…", "DualSense found — pairing now…"),
            BluetoothScanState.PairedWaitingConnect => !string.IsNullOrWhiteSpace(input.ScanMessage)
                ? input.ScanMessage
                : L.T("配对成功！等待手柄建立连接…", "Paired! Waiting for controller connection…"),
            BluetoothScanState.NotFound => !string.IsNullOrWhiteSpace(input.ScanMessage)
                ? input.ScanMessage
                : L.T("未发现配对中的手柄：请确认快速双闪蓝灯，或点右侧「蓝牙设置」手动添加", "No pairing controller found — ensure fast double-blink or use BT Settings"),
            BluetoothScanState.Failed => !string.IsNullOrWhiteSpace(input.ScanMessage)
                ? input.ScanMessage
                : L.T("应用内配对未完成，请点右侧「蓝牙设置」选 DualSense Wireless Controller", "In-app pairing did not finish — open BT Settings & pick DualSense Wireless Controller"),
            _ => L.T(
                "点「扫描配对」一键添加，或打开蓝牙设置选择 DualSense / Edge Wireless Controller",
                "Click Scan & Pair, or pick DualSense / Edge Wireless Controller in BT Settings")
        };

        // ---- Step 3 Copy & Action ----
        string step3Title = L.T("衔接蓝牙满血模式", "Wireless Full Mode");
        string step3Detail;
        string step3ActionText = "";
        BluetoothGuideAction step3Action = BluetoothGuideAction.None;

        switch (stage)
        {
            case BluetoothGuideStage.ConnectedNeedDs5Mode:
                step3Detail = L.T(
                    "已连上蓝牙！切至 DS5 模式启用高清触觉、自适应扳机与音频；下次短按 PS 回连",
                    "Bluetooth connected! Switch to DS5 for HD haptics, triggers & audio; next time tap PS");
                step3ActionText = L.T("切至 DS5", "Use DS5");
                step3Action = BluetoothGuideAction.SwitchToDs5Mode;
                break;

            case BluetoothGuideStage.ConnectedNeedDriver:
                step3Detail = L.T(
                    "已处 DS5 模式，但缺少 USB/IP 驱动；安装后即可开启完整无线触觉与音频",
                    "In DS5 mode, but USB/IP driver is missing — install it for full wireless haptics & audio");
                if (input.IsStoreBuild)
                {
                    step3ActionText = L.T("驱动设置", "Drivers");
                    step3Action = BluetoothGuideAction.OpenDriversSettings;
                }
                else
                {
                    step3ActionText = L.T("装 USB/IP", "Install");
                    step3Action = BluetoothGuideAction.InstallUsbipDriver;
                }
                break;

            case BluetoothGuideStage.ConnectedNeedAdmin:
                step3Detail = input.IsStoreBuild
                    ? L.T(
                        "USB/IP 已安装，商店沙盒无法提权；可在驱动页查看说明或使用桌面版",
                        "USB/IP found, but Store sandbox cannot elevate; see Drivers for details")
                    : L.T(
                        "USB/IP 已安装，管理员权限重启 DualFusion 即可激活蓝牙满血模式",
                        "USB/IP is ready — restart DualFusion as Administrator to activate full wireless mode");
                if (input.IsStoreBuild)
                {
                    step3ActionText = L.T("驱动设置", "Drivers");
                    step3Action = BluetoothGuideAction.OpenDriversSettings;
                }
                else
                {
                    step3ActionText = L.T("提权重启", "Elevate");
                    step3Action = BluetoothGuideAction.RestartAsAdmin;
                }
                break;

            case BluetoothGuideStage.ConnectedReady:
                step3Detail = L.T(
                    "下次短按 PS 键回连，长按 PS 键 10 秒关机省电",
                    "Next time: tap PS to reconnect · hold PS 10s to power off");
                step3ActionText = L.T("完成", "Done");
                step3Action = BluetoothGuideAction.CompleteGuide;
                break;

            case BluetoothGuideStage.PairedDisconnected:
                step3Detail = L.T(
                    "短按 PS 键回连后自动变绿，并检测 DS5 蓝牙满血模式就绪状态",
                    "Tap PS to reconnect — turns green automatically and checks DS5 full mode");
                break;

            default:
                step3Detail = L.T(
                    "实时监测蓝牙接入，连上后自动衔接 DS5 全功能模式与省电贴士",
                    "Auto-detects Bluetooth arrival, then bridges DS5 full mode & power tips");
                break;
        }

        string closeText = isFirstRunDismissable && !btConnected
            ? L.T("不再提示", "Don't show")
            : L.T("关闭", "Close");

        return new BluetoothGuideViewModel(
            Stage: stage,
            BannerTone: tone,
            BannerText: bannerText,
            BannerActionText: bannerActionText,
            BannerAction: bannerAction,
            Step1: new BluetoothGuideStep(1, s1Status, step1Title, step1Detail),
            Step2: new BluetoothGuideStep(2, s2Status, step2Title, step2Detail),
            Step3: new BluetoothGuideStep(3, s3Status, step3Title, step3Detail),
            CanScanInApp: canScan,
            IsScanningOrPairing: scanningOrPairing,
            ScanButtonText: scanBtnText,
            Step3ActionText: step3ActionText,
            Step3Action: step3Action,
            IsFirstRunDismissable: isFirstRunDismissable && !btConnected,
            CloseButtonText: closeText
        );
    }
}
