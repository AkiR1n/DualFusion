using System;

namespace DualFusion;

enum FooterNoticeKind
{
    None,
    SaveError,
    Audio,
    StoreDs5Admin,
    DriverSetup,
    OptionalFeature,
    Generic
}

readonly record struct FooterNoticeInput(
    string Warning,
    OutputMode CommittedMode,
    bool IsBluetooth,
    bool IsElevated,
    bool IsStoreBuild,
    bool IsPaused,
    bool OutputActive,
    OutputMode ActiveMode);

readonly record struct FooterNoticeDecision(
    FooterNoticeKind Kind,
    string Message,
    bool NeedDs5Admin);

readonly record struct FooterNoticeDismissKey(
    FooterNoticeKind Kind,
    string Message,
    OutputMode CommittedMode,
    bool IsBluetooth,
    long DeviceGeneration);

static class FooterNoticeEvaluator
{
    static string FormatModeName(OutputMode mode) => mode switch
    {
        OutputMode.XInput => "Xbox 360",
        OutputMode.Direct => L.T("原生直连", "Direct"),
        OutputMode.DS4 => "DualShock 4",
        OutputMode.DS5 => "DualSense",
        OutputMode.DSE => "DualSense Edge",
        OutputMode.Keyboard => L.T("键盘模式", "Keyboard"),
        _ => mode.ToString()
    };

    public static FooterNoticeDecision Evaluate(in FooterNoticeInput input)
    {
        string warning = input.Warning ?? "";
        bool ds5Committed = input.CommittedMode is OutputMode.DS5 or OutputMode.DSE;
        bool ds5AlreadyActive = input.OutputActive && input.ActiveMode == input.CommittedMode;
        bool needDs5Admin = !input.IsPaused && ds5Committed && !input.IsElevated && !ds5AlreadyActive;

        string message = warning != ""
            ? warning
            : needDs5Admin
                ? (input.IsStoreBuild
                    ? L.F("{0} 需要 USB/IP 驱动与管理员权限运行（开始菜单右键 DualFusion → 以管理员身份运行即可尝试自动接管）。",
                          "{0} requires the USB/IP driver and Administrator privileges (right-click DualFusion in Start → Run as administrator to take over).",
                          FormatModeName(input.CommittedMode))
                    : L.F("{0} 需要管理员权限与 HIDMaestro 驱动。",
                          "{0} requires Administrator privileges and the HIDMaestro driver.",
                          FormatModeName(input.CommittedMode)))
                : "";

        if (message == "")
            return new FooterNoticeDecision(FooterNoticeKind.None, "", needDs5Admin);

        if (warning != "")
        {
            bool isSaveMsg = warning.Contains("保存", StringComparison.Ordinal)
                || warning.Contains("save", StringComparison.OrdinalIgnoreCase);
            bool isOptionalFeatureMsg = !needDs5Admin &&
                (warning.Contains("蓝牙全功能需安装 USB/IP", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("wireless full features", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("喇叭与 4ch 触觉需 USB/IP", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("speaker & 4ch haptics need USB/IP", StringComparison.OrdinalIgnoreCase)
                 || (ds5Committed && ds5AlreadyActive && warning.Contains("USB/IP", StringComparison.OrdinalIgnoreCase)));
            bool isHidHideAdvisoryMsg =
                (warning.Contains("HidHide", StringComparison.OrdinalIgnoreCase) && warning.Contains("Steam", StringComparison.OrdinalIgnoreCase))
                || warning.Contains("HidHide 正忙", StringComparison.OrdinalIgnoreCase)
                || warning.Contains("HidHide is busy", StringComparison.OrdinalIgnoreCase);
            bool isAudioMsg = warning.Contains("音频", StringComparison.Ordinal)
                || warning.Contains("声音", StringComparison.Ordinal)
                || warning.Contains("声卡", StringComparison.Ordinal)
                || warning.Contains("默认音频", StringComparison.Ordinal)
                || warning.Contains("扬声器", StringComparison.Ordinal)
                || warning.Contains("Sound", StringComparison.OrdinalIgnoreCase)
                || warning.Contains("audio", StringComparison.OrdinalIgnoreCase)
                || warning.Contains("Quadraphonic", StringComparison.OrdinalIgnoreCase);
            bool isDs5AdminMsg = input.IsStoreBuild && needDs5Admin &&
                (warning.Contains("管理员", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("Admin", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("USB/IP", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("HIDMaestro", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("DS5", StringComparison.OrdinalIgnoreCase)
                 || warning.Contains("DSE", StringComparison.OrdinalIgnoreCase));
            bool isDriverMsg = warning.Contains("HidHide", StringComparison.OrdinalIgnoreCase)
                || warning.Contains("ViGEm", StringComparison.OrdinalIgnoreCase)
                || warning.Contains("HIDMaestro", StringComparison.OrdinalIgnoreCase)
                || warning.Contains("USB/IP", StringComparison.OrdinalIgnoreCase)
                || warning.Contains("驱动", StringComparison.Ordinal)
                || warning.Contains("driver", StringComparison.OrdinalIgnoreCase);

            var kind = isSaveMsg ? FooterNoticeKind.SaveError
                : isOptionalFeatureMsg ? FooterNoticeKind.OptionalFeature
                : isHidHideAdvisoryMsg ? FooterNoticeKind.Generic
                : isDs5AdminMsg ? FooterNoticeKind.StoreDs5Admin
                : isDriverMsg ? FooterNoticeKind.DriverSetup
                : isAudioMsg ? FooterNoticeKind.Audio
                : FooterNoticeKind.Generic;

            return new FooterNoticeDecision(kind, message, needDs5Admin);
        }

        return new FooterNoticeDecision(
            input.IsStoreBuild ? FooterNoticeKind.StoreDs5Admin : FooterNoticeKind.DriverSetup,
            message,
            needDs5Admin);
    }

    public static bool ShouldClearStartupWarning(string startupWarning, bool manageEnabled, bool managedActive) =>
        !string.IsNullOrEmpty(startupWarning) && (!manageEnabled || managedActive);
}

sealed class FooterNoticeDismissState
{
    FooterNoticeDismissKey? dismissed;

    public bool HasDismissed => dismissed.HasValue;

    public void Dismiss(in FooterNoticeDismissKey key)
    {
        if (key.Kind != FooterNoticeKind.None && !string.IsNullOrEmpty(key.Message))
            dismissed = key;
    }

    public bool ReconcileAndCheckSuppressed(
        FooterNoticeKind kind,
        string message,
        OutputMode committedMode,
        bool isBluetooth,
        long deviceGeneration)
    {
        if (kind == FooterNoticeKind.None || string.IsNullOrEmpty(message))
        {
            dismissed = null;
            return false;
        }
        var current = new FooterNoticeDismissKey(kind, message, committedMode, isBluetooth, deviceGeneration);
        if (dismissed is { } d)
        {
            if (d == current) return true;
            dismissed = null;
        }
        return false;
    }

    public void Reset() => dismissed = null;
}
