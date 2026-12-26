using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace DualFusion;

// Pure-C# / Win32 runtime helpers with ZERO WinUI / WinRT type references.
// Shared cleanly by both HeadlessHost (pre-WinUI silent tray) and App (full WinUI)
// so JIT-compiling HeadlessHost never loads Microsoft.WinUI.dll, Microsoft.UI.Xaml.dll, or D3D11.
internal static class CoreRuntime
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);

    internal static bool TryTrimWorkingSet()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return SetProcessWorkingSetSizeEx(proc.Handle, new nint(-1), new nint(-1), 0);
        }
        catch { return false; }
    }

    static readonly Lazy<bool> PackagedLazy = new(() =>
    {
        try
        {
            int len = 0;
            return GetCurrentPackageFullName(ref len, null) == 122 && len > 0;
        }
        catch { return false; }
    });

    internal static bool IsPackaged => PackagedLazy.Value;
    internal static bool IsStoreBuild =>
#if DUALFUSION_STORE
        true;
#else
        IsPackaged;
#endif

    internal static string GeneralFile => Path.Combine(Settings.Folder, "general.json");
    internal static string TriggerFile => Path.Combine(Settings.Folder, "adaptive-triggers.json");
    internal static string PermissionFile => Path.Combine(Settings.Folder, "startup-permission.txt");

    internal static bool IsInstalled => !IsStoreBuild && !IsPackaged && !Settings.IsPortable && string.Equals(
        Environment.ProcessPath,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DualFusion", "DualFusion.exe"),
        StringComparison.OrdinalIgnoreCase);

    internal static bool CanConfigureStartup => !IsStoreBuild && !IsPackaged && (IsInstalled || Settings.IsPortable);

    internal static bool StartInTray(string mode, bool silent, bool forced) =>
        forced || (mode is "" or "--login" && silent);

    internal static bool? ParsePermission(string? value) => value switch
    {
        "ask-admin" => true,
        "standard" => false,
        _ => null
    };

    internal static bool AutoRequest(bool? preference, bool elevated, bool setup, bool packaged = false) =>
        preference == true && !elevated && !setup && !packaged;

    internal static string ResumeFlags(bool tray, bool settings, bool paused) =>
        (tray ? " --tray" : settings ? " --permissions" : "") + (paused ? " --paused" : "");

    internal static bool HasSetupFlags(string[] args) =>
        args.Any(a => a is "--setup-usbip" or "--setup-bt-ds5" or "--setup-oc"
            or "--setup-hidhide-on" or "--setup-hidhide-off" or "--setup-always-admin"
            or "--setup-mode" or "--setup-mode-bt"
            or "--oobe-done" or "--hud-bt-ready");

    internal static string ReadyName(Guid ticket) => @"Local\DualFusion.Relaunch." + ticket.ToString("N");

    internal const string ReclaimHeadlessFlag = "--reclaim-headless";
    internal static string ReclaimReadyName(Guid ticket) => @"Local\DualFusion.ReclaimReady." + ticket.ToString("N");
    internal static string ReclaimCommitName(Guid ticket) => @"Local\DualFusion.ReclaimCommit." + ticket.ToString("N");
    internal static string ReclaimAbortName(Guid ticket) => @"Local\DualFusion.ReclaimAbort." + ticket.ToString("N");

    internal readonly record struct ReclaimTransferState(
        bool LowBatteryNotified,
        string LowBatteryDevicePath,
        string BtIdleDevicePath,
        long BtIdleElapsedMs);

    static string EncodeReclaimPathHex(string path) =>
        Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(path.Trim()));

    static bool TryDecodeReclaimPathHex(string hex, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(hex) || hex.Length > 2048 || (hex.Length & 1) != 0)
            return false;
        try
        {
            byte[] bytes = Convert.FromHexString(hex);
            string decoded = System.Text.Encoding.UTF8.GetString(bytes).Trim();
            if (string.IsNullOrWhiteSpace(decoded)) return false;
            path = decoded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string FormatReclaimArgs(
        Guid ticket,
        int parentPid,
        string userSid,
        bool paused,
        bool lowBatteryNotified = false,
        string? lowBatteryDevicePath = null,
        string? btIdleDevicePath = null,
        long btIdleElapsedMs = 0)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(ReclaimHeadlessFlag).Append(' ')
          .Append(ticket.ToString("N")).Append(' ')
          .Append(parentPid.ToString(CultureInfo.InvariantCulture)).Append(' ')
          .Append(userSid);
        if (paused) sb.Append(" --paused");
        if (lowBatteryNotified && !string.IsNullOrWhiteSpace(lowBatteryDevicePath))
        {
            sb.Append(" --low-bat ").Append(EncodeReclaimPathHex(lowBatteryDevicePath));
        }
        if (btIdleElapsedMs > 0 && !string.IsNullOrWhiteSpace(btIdleDevicePath))
        {
            long clamped = Math.Min(btIdleElapsedMs, 86_400_000L);
            sb.Append(" --bt-idle ")
              .Append(clamped.ToString(CultureInfo.InvariantCulture)).Append(' ')
              .Append(EncodeReclaimPathHex(btIdleDevicePath));
        }
        return sb.ToString();
    }

    internal static bool TryParseReclaimArgs(string[] args, out Guid ticket, out int parentPid, out string userSid, out bool paused) =>
        TryParseReclaimArgs(args, out ticket, out parentPid, out userSid, out paused, out _);

    internal static bool TryParseReclaimArgs(
        string[] args,
        out Guid ticket,
        out int parentPid,
        out string userSid,
        out bool paused,
        out ReclaimTransferState transfer)
    {
        ticket = Guid.Empty;
        parentPid = 0;
        userSid = "";
        paused = false;
        transfer = default;
        if (args.Length < 4 || args[0] != ReclaimHeadlessFlag) return false;
        if (!Guid.TryParseExact(args[1], "N", out ticket) || ticket == Guid.Empty) return false;
        if (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out parentPid) || parentPid <= 0) return false;
        if (string.IsNullOrWhiteSpace(args[3])) return false;
        userSid = args[3];

        bool lowBat = false;
        string lowBatPath = "";
        bool sawBtIdle = false;
        string btIdlePath = "";
        long btIdleElapsedMs = 0;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--paused" && !paused)
            {
                paused = true;
            }
            else if (args[i] == "--low-bat" && !lowBat && i + 1 < args.Length)
            {
                if (!TryDecodeReclaimPathHex(args[++i], out lowBatPath)) return false;
                lowBat = true;
            }
            else if (args[i] == "--bt-idle" && !sawBtIdle && i + 2 < args.Length)
            {
                if (!long.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out btIdleElapsedMs) ||
                    btIdleElapsedMs <= 0 || btIdleElapsedMs > 86_400_000L)
                    return false;
                if (!TryDecodeReclaimPathHex(args[++i], out btIdlePath)) return false;
                sawBtIdle = true;
            }
            else
            {
                return false;
            }
        }
        transfer = new ReclaimTransferState(lowBat, lowBatPath, btIdlePath, btIdleElapsedMs);
        return true;
    }

    internal static bool VerifyReclaimPeer(
        int parentPid,
        int currentPid,
        string expectedUserSid,
        string? parentTokenUserSid,
        string actualUserSid,
        int parentSessionId,
        int currentSessionId,
        string? parentImagePath,
        string? currentImagePath) =>
        parentPid > 0 &&
        parentPid != currentPid &&
        !string.IsNullOrWhiteSpace(expectedUserSid) &&
        !string.IsNullOrWhiteSpace(parentTokenUserSid) &&
        !string.IsNullOrWhiteSpace(actualUserSid) &&
        string.Equals(expectedUserSid, actualUserSid, StringComparison.Ordinal) &&
        string.Equals(parentTokenUserSid, actualUserSid, StringComparison.Ordinal) &&
        parentSessionId == currentSessionId &&
        !string.IsNullOrWhiteSpace(parentImagePath) &&
        !string.IsNullOrWhiteSpace(currentImagePath) &&
        string.Equals(parentImagePath, currentImagePath, StringComparison.OrdinalIgnoreCase);

    internal enum ReclaimChildWaitOutcome
    {
        Committed = 0,
        Aborted = 1,
        TimedOut = 2
    }

    internal static ReclaimChildWaitOutcome RunReclaimChildHandshake(
        EventWaitHandle ready,
        EventWaitHandle commit,
        EventWaitHandle abort,
        int commitWaitMs = 8000)
    {
        ready.Set();
        int idx = WaitHandle.WaitAny([commit, abort], Math.Clamp(commitWaitMs, 50, 30_000));
        return idx switch
        {
            0 => ReclaimChildWaitOutcome.Committed,
            1 => ReclaimChildWaitOutcome.Aborted,
            _ => ReclaimChildWaitOutcome.TimedOut
        };
    }

    internal static bool AwaitReclaimPrevious(string[] args, out bool paused, out ReclaimTransferState transfer)
    {
        paused = false;
        transfer = default;
        if (IsPackaged || StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)
            return false;
        if (!TryParseReclaimArgs(args, out var ticket, out int parentPid, out string expectedUserSid, out paused, out transfer))
            throw new InvalidOperationException(L.T("空闲回收参数无效。", "Invalid headless reclaim parameters."));
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        string actualUserSid = user.User?.Value ?? "";
        if (!Native.TryGetProcessUserSid(parentPid, out string parentTokenSid))
            throw new InvalidOperationException(L.T("无法读取原实例令牌身份，已取消交接。", "Could not query parent process token SID; reclaim canceled."));
        using var previous = Process.GetProcessById(parentPid);
        using var current = Process.GetCurrentProcess();
        string? parentImage = Native.ImagePath(parentPid);
        if (string.IsNullOrEmpty(parentImage))
        {
            try { parentImage = previous.MainModule?.FileName; } catch { }
        }
        if (!VerifyReclaimPeer(parentPid, current.Id, expectedUserSid, parentTokenSid, actualUserSid,
            previous.SessionId, current.SessionId, parentImage, Environment.ProcessPath))
            throw new InvalidOperationException(L.T("无法验证原实例身份，已取消交接。", "Could not verify parent instance; reclaim canceled."));

        using var ready = EventWaitHandle.OpenExisting(ReclaimReadyName(ticket));
        using var commit = EventWaitHandle.OpenExisting(ReclaimCommitName(ticket));
        using var abort = EventWaitHandle.OpenExisting(ReclaimAbortName(ticket));

        var outcome = RunReclaimChildHandshake(ready, commit, abort, commitWaitMs: 8000);
        if (outcome != ReclaimChildWaitOutcome.Committed)
            return false;

        if (!previous.WaitForExit(15000))
            throw new TimeoutException(L.T("原界面进程尚未退出，已取消静默接管。", "Previous UI instance did not exit in time; reclaim canceled."));
        return true;
    }

    // Shared device-bound low-battery notification reconciler used by both App and HeadlessHost.
    // Preserves transferred notification state across startup until the first authoritative engine probe completes,
    // resets cleanly on controller swap, charge/recovery (>25% or charging), or authoritative disconnect.
    internal static bool ReconcileLowBatteryNotification(
        Status s,
        bool? effBt,
        ref bool lowBatteryNotified,
        ref string lowBatteryDevicePath)
    {
        if (s.Connected)
        {
            if (!string.IsNullOrEmpty(lowBatteryDevicePath) &&
                !string.IsNullOrEmpty(s.DevicePath) &&
                !s.DevicePath.Equals(lowBatteryDevicePath, StringComparison.OrdinalIgnoreCase))
            {
                lowBatteryNotified = false;
                lowBatteryDevicePath = "";
            }
            int effBat = s.EffectiveBattery;
            bool effChg = s.EffectiveCharging;
            if (effBat is >= 0 and <= 15 && !effChg)
            {
                if (!lowBatteryNotified)
                {
                    lowBatteryNotified = true;
                    lowBatteryDevicePath = s.DevicePath;
                    return true;
                }
            }
            else if (effBat > 25 || effChg)
            {
                lowBatteryNotified = false;
                lowBatteryDevicePath = "";
            }
            return false;
        }
        if (s.IsAuthoritative && effBt == null)
        {
            lowBatteryNotified = false;
            lowBatteryDevicePath = "";
        }
        return false;
    }

    internal static GeneralOptions LoadGeneralOptions()
    {
        var opts = new GeneralOptions();
        try
        {
            if (File.Exists(GeneralFile))
                opts = GeneralOptions.Parse(File.ReadAllText(GeneralFile));
        }
        catch (Exception ex) { Log.Write("通用设置：" + ex.GetType().Name); }
        L.Set(opts.Language);
        return opts;
    }

    internal static TriggerPair LoadTriggers()
    {
        try
        {
            if (File.Exists(TriggerFile))
                return TriggerPair.Parse(File.ReadAllText(TriggerFile));
        }
        catch (Exception e) { Log.Write("扳机设置：" + e.Message); }
        return TriggerPair.Default;
    }

    internal static bool? LoadPermission()
    {
        try
        {
            if (File.Exists(PermissionFile))
                return ParsePermission(File.ReadAllText(PermissionFile));
        }
        catch (IOException e) { Log.Write(e.Message); }
        return null;
    }

    internal static void AwaitPrevious(string[] args)
    {
        int baseIdx = args.Length > 0 && args[0] == "--restart-admin" ? 1 : 2;
        if (!VirtualSense.Elevated || args.Length < baseIdx + 2 || !Guid.TryParseExact(args[baseIdx], "N", out var ticket)
            || !int.TryParse(args[baseIdx + 1], out int pid))
            throw new InvalidOperationException(L.T("重启参数无效。", "Invalid restart parameters."));
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (args.Length < baseIdx + 3 || user.User?.Value != args[baseIdx + 2])
            throw new InvalidOperationException(L.T("请使用同一 Windows 账户。", "Please use the same Windows account."));
        using var previous = Process.GetProcessById(pid);
        using var current = Process.GetCurrentProcess();
        if (previous.SessionId != current.SessionId ||
            !string.Equals(previous.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.T("无法确认原程序。", "Could not verify previous instance."));
        using var ready = EventWaitHandle.OpenExisting(ReadyName(ticket));
        ready.Set();
        if (!previous.WaitForExit(15000))
            throw new TimeoutException(L.T("原程序尚未退出，已取消重启。", "Previous instance did not exit in time; restart canceled."));
    }

    internal static bool TryRequestAdminSync(bool tray, bool paused)
    {
        if (VirtualSense.Elevated || IsPackaged || StoreEnv.IsStoreBuild) return false;
        try
        {
            var ticket = Guid.NewGuid();
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(ticket));
            using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
            string userSid = user.User?.Value ?? "";
            var start = new ProcessStartInfo(Environment.ProcessPath!,
                $"--restart-admin {ticket:N} {Environment.ProcessId} {userSid}" + ResumeFlags(tray, false, paused))
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
                ErrorDialogParentHandle = 0
            };
            using var child = Process.Start(start);
            if (child == null) return false;
            long deadline = Environment.TickCount64 + 30_000;
            while (Environment.TickCount64 < deadline)
            {
                if (ready.WaitOne(100)) return !child.HasExited;
                if (child.HasExited) return false;
            }
            return ready.WaitOne(0) && !child.HasExited;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // UAC declined: continue running non-elevated.
            return false;
        }
        catch (Exception ex)
        {
            Log.Write("静默申请权限：" + ex.Message);
            return false;
        }
    }

    internal static bool IsEdge(string? model) =>
        !string.IsNullOrEmpty(model) && model.Contains("Edge", StringComparison.OrdinalIgnoreCase);

    internal static readonly OutputMode[] StandardModes =
    [
        OutputMode.XInput,
        OutputMode.Direct,
        OutputMode.DS5,
        OutputMode.Keyboard,
        OutputMode.DS4
    ];

    internal static OutputMode[] ModesFor(string? model, OutputMode current = OutputMode.Direct, bool bluetooth = false) =>
        StandardModes;

    internal static string OutputShortName(OutputMode mode) => mode switch
    {
        OutputMode.XInput => "Xbox",
        OutputMode.Direct => L.T("直连", "Direct"),
        OutputMode.DS4 => "DS4",
        OutputMode.DS5 => "DS5",
        OutputMode.DSE => "DSE",
        OutputMode.Keyboard => L.T("键盘", "Keys"),
        _ => mode.ToString()
    };

    internal static string OutputFullName(OutputMode mode) => mode switch
    {
        OutputMode.XInput => "Xbox 360",
        OutputMode.Direct => L.T("原生直连", "Direct"),
        OutputMode.DS4 => "DualShock 4",
        OutputMode.DS5 => "DualSense",
        OutputMode.DSE => "DualSense Edge",
        OutputMode.Keyboard => L.T("键盘模式", "Keyboard"),
        _ => mode.ToString()
    };

    internal static string TrayIconName(Status s, bool paused)
    {
        if (paused) return "Paused";
        if (!s.Connected) return "Waiting";
        if (s.Released) return IsEdge(s.Model) ? "DSE-Direct" : "Direct";
        if (s.Raw == null || s.Mode == OutputMode.Direct) return "Waiting";

        string suffix = s.Mode switch
        {
            OutputMode.XInput => "XInput",
            OutputMode.DS4 => "DS4",
            OutputMode.DS5 => "DS5",
            OutputMode.DSE => "DSE",
            OutputMode.Keyboard => "Keyboard",
            _ => ""
        };
        return suffix.Length == 0 ? "Waiting" : (IsEdge(s.Model) ? "DSE-" : "DS5-") + suffix;
    }

    internal const int MaxTrayTooltipLength = 120;

    internal readonly record struct TrayTipKey(
        bool Connected,
        string Model,
        bool? LinkBt,
        int Battery,
        bool Charging,
        ChargeEtaState EtaState,
        int EtaMinutes,
        bool Released,
        OutputMode Mode,
        bool Managed,
        bool Paused,
        string ProfileTitle,
        string Note,
        bool IsEnglish)
    {
        internal static TrayTipKey From(Status s, Profile targetProfile, bool paused)
        {
            bool? linkBt = s.Connected ? (s.Raw is Frame tf ? tf.BT : s.ProbedBluetooth) : null;
            var eta = s.EffectiveChargeEta;
            return new(
                s.Connected,
                s.Model,
                linkBt,
                s.EffectiveBattery,
                s.EffectiveCharging,
                eta.State,
                eta.RemainingMinutes,
                s.Released,
                s.Mode,
                s.Managed,
                paused,
                targetProfile.Title,
                s.Connected ? "" : s.DisplayNote,
                L.IsEnglish);
        }
    }

    internal static string FormatTrayTooltip(Status s, Profile targetProfile, bool paused)
    {
        var eta = s.EffectiveChargeEta;
        string linkLabel = s.Raw is Frame tf
            ? (tf.BT ? L.T("蓝牙", "BT") : "USB")
            : (s.ProbedBluetooth ? L.T("蓝牙", "BT") : "USB");

        string BuildTop(bool compactEta)
        {
            if (!s.Connected)
                return $"DualFusion · {(paused ? L.T("已暂停", "Paused") : s.DisplayNote)}";
            string batPart;
            if (eta.IsCharged)
                batPart = L.T(" · 已充满", " · Charged");
            else if (eta.HasEta && s.EffectiveBattery >= 0)
                batPart = L.F(" · 约 {0}% · {1}", " · ~{0}% · {1}", s.EffectiveBattery, ChargeEtaFormatter.FormatTrayPhrase(eta, compact: compactEta));
            else if (s.EffectiveBattery >= 0)
                batPart = L.F(" · 约 {0}%{1}", " · ~{0}%{1}", s.EffectiveBattery, s.EffectiveCharging ? L.T(" · 充电中", " · Charging") : "");
            else
                batPart = "";
            string linkInfo = linkLabel + batPart;
            return $"{s.Model} ({linkInfo}) → {(paused ? L.T("已暂停", "Paused") : OutputShortName(s.Released ? OutputMode.Direct : s.Mode))}";
        }

        string topTip = BuildTop(compactEta: false);
        string botTip = L.F("方案：{0}{1}", "Profile: {0}{1}", targetProfile.Title, s.Managed ? L.T(" · 实体手柄已隐藏", " · Physical hidden") : "");
        string combined = topTip + "\n" + botTip;
        if (combined.Length <= MaxTrayTooltipLength) return combined;

        if (eta.HasEta)
        {
            topTip = BuildTop(compactEta: true);
            combined = topTip + "\n" + botTip;
            if (combined.Length <= MaxTrayTooltipLength) return combined;
        }

        int botBudget = MaxTrayTooltipLength - topTip.Length - 1;
        if (botBudget >= 4)
            return topTip + "\n" + botTip[..(botBudget - 1)].TrimEnd() + "…";
        return topTip.Length <= MaxTrayTooltipLength ? topTip : topTip[..(MaxTrayTooltipLength - 1)].TrimEnd() + "…";
    }

    internal static bool IsShellOrSelfExe(string path)
    {
        if (string.IsNullOrEmpty(path)) return true;
        string name = Path.GetFileName(path);
        return name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("DualFusion.exe", StringComparison.OrdinalIgnoreCase);
    }

    // Isolated WinAppSDK StartupTask check — only JIT-loaded when running as a packaged MSIX Store build.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool IsPackagedStartupActivation()
    {
        try
        {
            var act = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            return act.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask;
        }
        catch { return false; }
    }
}

// Pure-C# UI non-fatal exception policy & storm breaker (zero WinUI dependency so it can be
// tested directly under --test and never forces WinUI loads during headless tray startup).
internal sealed class UiExceptionGuard
{
    internal const int DefaultMaxInWindow = 8;
    internal const long DefaultWindowMs = 5_000;
    internal const long DefaultLogCooldownMs = 3_000;

    readonly object gate = new();
    readonly long[] timestamps;
    readonly long windowMs;
    readonly long logCooldownMs;
    int count;
    string lastKey = "";
    long lastLogMs = long.MinValue;

    internal UiExceptionGuard(int maxInWindow = DefaultMaxInWindow, long windowMs = DefaultWindowMs, long logCooldownMs = DefaultLogCooldownMs)
    {
        timestamps = new long[Math.Max(1, maxInWindow)];
        this.windowMs = Math.Max(100, windowMs);
        this.logCooldownMs = Math.Max(0, logCooldownMs);
    }

    internal static bool IsFatal(Exception? ex)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is OutOfMemoryException or StackOverflowException or AccessViolationException
                or SEHException or BadImageFormatException or InvalidProgramException
                or TypeInitializationException)
                return true;
        }
        return false;
    }

    internal bool TryAbsorb(Exception? ex, long nowMs, out bool shouldLog, out int recentCount)
    {
        shouldLog = true;
        recentCount = 0;
        if (IsFatal(ex))
            return false;

        lock (gate)
        {
            // Prune entries outside the sliding window (and tolerate clock resets).
            int kept = 0;
            for (int i = 0; i < count; i++)
            {
                long ts = timestamps[i];
                long age = nowMs - ts;
                if (age >= 0 && age <= windowMs)
                {
                    timestamps[kept] = ts;
                    kept++;
                }
            }
            count = kept;

            if (count >= timestamps.Length)
            {
                recentCount = count + 1;
                shouldLog = true;
                return false;
            }

            timestamps[count] = nowMs;
            count++;
            recentCount = count;

            string key = ex == null ? "null" : $"{ex.GetType().FullName}:0x{ex.HResult:X8}:{ex.Message}";
            if (key == lastKey && nowMs >= lastLogMs && nowMs - lastLogMs < logCooldownMs)
            {
                shouldLog = false;
            }
            else
            {
                lastKey = key;
                lastLogMs = nowMs;
                shouldLog = true;
            }
            return true;
        }
    }
}

internal enum IdleReclaimAction
{
    None = 0,
    TrimInProcess = 1,
    ReclaimToHeadless = 2
}

internal readonly record struct IdleReclaimInput(
    bool Testing,
    bool Quitting,
    bool ReclaimInProgress,
    bool TakeoverReserved,
    bool AnyWindowVisible,
    bool WindowPinned,
    bool Busy,
    bool HardwareOpBusy,
    bool ConfigDirty,
    bool DraftDirty,
    bool AppearanceSavePending,
    bool ModeCandidateActive,
    bool PermissionPending,
    bool Updating,
    bool UpdateInstalling,
    bool PendingAutoUpdate,
    bool LoggingActive,
    bool HasTray,
    bool NeedsOnboarding,
    bool IsPackagedOrStore,
    bool Connected,
    bool Paused,
    bool Released,
    OutputMode LiveMode,
    bool VirtualOutputActive,
    bool HidHideActive,
    bool UsbAudioBridgeActive,
    bool BtAudioActive,
    bool KeyboardSessionActive,
    bool RadialActiveOrOpening,
    bool HasDanglingInputs,
    bool GyroCalibrating,
    bool ImpulseOrLoadTestActive,
    bool GuideOpening,
    bool HasGameBoundProfileActive);

// Pure-C# two-tier idle memory reclaim policy (zero WinUI dependency for direct --test verification):
// - Tier 2 (In-process trim): tears down idle secondary windows/caches & trims working set even during active gaming or Store MSIX.
// - Tier 1 (Reclaim to HeadlessHost): hands off seamlessly to zero-WinUI HeadlessHost ONLY when guaranteed zero controller disconnect.
internal static class IdleReclaimPolicy
{
    internal const long DefaultTrimDelayMs = 15_000;
    internal const long DefaultReclaimDelayMs = 45_000;

    internal static bool IsUiInteractive(in IdleReclaimInput x) =>
        x.AnyWindowVisible || x.ModeCandidateActive || x.RadialActiveOrOpening || x.LoggingActive || x.Busy;

    internal static bool CanTrimInProcess(in IdleReclaimInput x)
    {
        if (x.Testing || x.Quitting || x.ReclaimInProgress || x.TakeoverReserved) return false;
        if (IsUiInteractive(in x) || x.HardwareOpBusy || x.UpdateInstalling) return false;
        return true;
    }

    internal static bool CanReclaimToHeadless(in IdleReclaimInput x)
    {
        if (x.Testing || x.Quitting || x.ReclaimInProgress || x.TakeoverReserved) return false;
        if (IsUiInteractive(in x) || x.WindowPinned || x.HardwareOpBusy) return false;
        if (x.ConfigDirty || x.DraftDirty || x.AppearanceSavePending || x.PermissionPending) return false;
        if (x.Updating || x.UpdateInstalling || x.PendingAutoUpdate) return false;
        if (!x.HasTray || x.NeedsOnboarding || x.IsPackagedOrStore) return false;

        // Zero-disconnect hardware & engine invariants: never restart while any virtual device, HidHide cloak,
        // audio bridge, keyboard session, calibration, or input recovery is live.
        if (x.VirtualOutputActive || x.HidHideActive || x.UsbAudioBridgeActive || x.BtAudioActive) return false;
        if (x.KeyboardSessionActive || x.HasDanglingInputs || x.GyroCalibrating || x.ImpulseOrLoadTestActive || x.GuideOpening) return false;

        if (x.LiveMode is not (OutputMode.Direct or OutputMode.Keyboard)) return false;
        if (x.Connected)
        {
            if (x.HasGameBoundProfileActive) return false;
            if (!x.Paused && !(x.Released && x.LiveMode == OutputMode.Direct)) return false;
        }
        return true;
    }
}

internal sealed class IdleReclaimController
{
    internal static readonly long[] FailureBackoffScheduleMs = [60_000L, 300_000L, 900_000L, 3_600_000L];

    readonly long trimDelayMs;
    readonly long reclaimDelayMs;
    long hiddenSinceMs;
    long reclaimEligibleSinceMs;
    long nextAllowedReclaimMs;
    int consecutiveFailures;
    bool trimDone;

    internal int ConsecutiveFailures => consecutiveFailures;
    internal long NextAllowedReclaimMs => nextAllowedReclaimMs;
    internal bool TrimDone => trimDone;

    internal IdleReclaimController(
        long trimDelayMs = IdleReclaimPolicy.DefaultTrimDelayMs,
        long reclaimDelayMs = IdleReclaimPolicy.DefaultReclaimDelayMs)
    {
        this.trimDelayMs = Math.Max(1_000, trimDelayMs);
        this.reclaimDelayMs = Math.Max(this.trimDelayMs, reclaimDelayMs);
    }

    internal void ResetOnActivity()
    {
        hiddenSinceMs = 0;
        reclaimEligibleSinceMs = 0;
        trimDone = false;
    }

    internal void DeferTrim() => trimDone = false;

    internal void RecordReclaimAborted()
    {
        ResetOnActivity();
    }

    internal long RecordReclaimFailure(long nowMs)
    {
        int idx = Math.Min(consecutiveFailures, FailureBackoffScheduleMs.Length - 1);
        long delay = FailureBackoffScheduleMs[idx];
        consecutiveFailures++;
        nextAllowedReclaimMs = nowMs + delay;
        reclaimEligibleSinceMs = 0;
        return delay;
    }

    internal IdleReclaimAction Evaluate(long nowMs, in IdleReclaimInput input)
    {
        if (input.Testing || input.Quitting || input.ReclaimInProgress || input.TakeoverReserved)
            return IdleReclaimAction.None;

        if (IdleReclaimPolicy.IsUiInteractive(in input))
        {
            ResetOnActivity();
            return IdleReclaimAction.None;
        }

        if (hiddenSinceMs == 0 || nowMs < hiddenSinceMs)
            hiddenSinceMs = nowMs;

        bool canReclaim = IdleReclaimPolicy.CanReclaimToHeadless(in input);
        if (canReclaim)
        {
            if (reclaimEligibleSinceMs == 0 || nowMs < reclaimEligibleSinceMs)
                reclaimEligibleSinceMs = nowMs;

            if (nowMs >= nextAllowedReclaimMs && nowMs - reclaimEligibleSinceMs >= reclaimDelayMs)
                return IdleReclaimAction.ReclaimToHeadless;
        }
        else
        {
            reclaimEligibleSinceMs = 0;
        }

        if (!trimDone && nowMs - hiddenSinceMs >= trimDelayMs && IdleReclaimPolicy.CanTrimInProcess(in input))
        {
            trimDone = true;
            return IdleReclaimAction.TrimInProcess;
        }

        return IdleReclaimAction.None;
    }
}
