using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace DualFusion;

// Pure-C# / Win32 runtime helpers with ZERO WinUI / WinRT type references.
// Shared cleanly by both HeadlessHost (pre-WinUI silent tray) and App (full WinUI)
// so JIT-compiling HeadlessHost never loads Microsoft.WinUI.dll, Microsoft.UI.Xaml.dll, or D3D11.
internal static class CoreRuntime
{
    [StructLayout(LayoutKind.Sequential)]
    struct WinPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct WinRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public uint Size; public WinRect Monitor; public WinRect Work; public uint Flags; }

    const uint MonitorDefaultToPrimary = 1;
    const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    static extern nint MonitorFromPoint(WinPoint point, uint flags);

    [DllImport("user32.dll")]
    static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    internal static bool TryGetMonitorBoundsForPoint(
        int x,
        int y,
        int minSize,
        bool defaultToNearest,
        out int workX,
        out int workY,
        out int workW,
        out int workH,
        out int outerX,
        out int outerY,
        out int outerW,
        out int outerH)
    {
        workX = workY = workW = workH = outerX = outerY = outerW = outerH = 0;
        try
        {
            nint mon = MonitorFromPoint(new WinPoint { X = x, Y = y }, defaultToNearest ? MonitorDefaultToNearest : MonitorDefaultToPrimary);
            if (mon == 0) return false;
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(mon, ref info)) return false;
            int ww = info.Work.Right - info.Work.Left;
            int wh = info.Work.Bottom - info.Work.Top;
            int ow = info.Monitor.Right - info.Monitor.Left;
            int oh = info.Monitor.Bottom - info.Monitor.Top;
            if (ww <= minSize || wh <= minSize || ow <= minSize || oh <= minSize) return false;
            workX = info.Work.Left; workY = info.Work.Top; workW = ww; workH = wh;
            outerX = info.Monitor.Left; outerY = info.Monitor.Top; outerW = ow; outerH = oh;
            return true;
        }
        catch { return false; }
    }

    internal static bool TryGetMonitorWorkAreaForWindow(
        nint hwnd,
        int minSize,
        out int workX,
        out int workY,
        out int workW,
        out int workH)
    {
        workX = workY = workW = workH = 0;
        if (hwnd == 0) return false;
        try
        {
            nint mon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (mon == 0) return false;
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(mon, ref info)) return false;
            int ww = info.Work.Right - info.Work.Left;
            int wh = info.Work.Bottom - info.Work.Top;
            if (ww <= minSize || wh <= minSize) return false;
            workX = info.Work.Left; workY = info.Work.Top; workW = ww; workH = wh;
            return true;
        }
        catch { return false; }
    }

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

    internal const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DualFusion";

    internal enum RegisteredInstallLocationState
    {
        Absent = 0,
        Present = 1,
        InvalidOrUnreadable = 2
    }

    internal static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DualFusion");

    // Matches NSIS installer's supported path grammar: local drive-rooted non-root directory only
    // (rejects relative paths, UNC/device paths, and bare volume roots such as "C:\").
    internal static string? TryNormalizeDirectoryPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim().Trim('"').Trim();
        if (trimmed.Length < 3 ||
            !char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            (trimmed[2] != '\\' && trimmed[2] != '/'))
            return null;
        try
        {
            string full = Path.GetFullPath(trimmed);
            string root = Path.GetPathRoot(full) ?? "";
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return null;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch { return null; }
    }

    internal static RegisteredInstallLocationState ReadRegisteredInstallLocation(out string? value)
    {
        value = null;
        if (IsStoreBuild || IsPackaged) return RegisteredInstallLocationState.Absent;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(UninstallRegistrySubKey);
            if (key == null) return RegisteredInstallLocationState.Absent;
            bool hasValue = false;
            foreach (string name in key.GetValueNames())
            {
                if (string.Equals(name, "InstallLocation", StringComparison.OrdinalIgnoreCase))
                {
                    hasValue = true;
                    break;
                }
            }
            if (!hasValue) return RegisteredInstallLocationState.Absent;
            var kind = key.GetValueKind("InstallLocation");
            if (kind != RegistryValueKind.String && kind != RegistryValueKind.ExpandString)
                return RegisteredInstallLocationState.InvalidOrUnreadable;
            object? raw = key.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw is string s && !string.IsNullOrWhiteSpace(s))
            {
                value = s;
                return RegisteredInstallLocationState.Present;
            }
            return RegisteredInstallLocationState.InvalidOrUnreadable;
        }
        catch
        {
            return RegisteredInstallLocationState.InvalidOrUnreadable;
        }
    }

    internal static bool IsInstalledAt(
        string? processPath,
        RegisteredInstallLocationState registeredState,
        string? registeredInstallLocation,
        string defaultInstallDir,
        bool isStoreBuild,
        bool isPackaged,
        bool isPortable)
    {
        if (isStoreBuild || isPackaged || isPortable || string.IsNullOrWhiteSpace(processPath))
            return false;
        if (registeredState == RegisteredInstallLocationState.InvalidOrUnreadable)
            return false;

        string? procDir = TryNormalizeDirectoryPath(Path.GetDirectoryName(processPath));
        string? procFile = Path.GetFileName(processPath);
        if (procDir == null || !string.Equals(procFile, "DualFusion.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        string? expectedDir = registeredState == RegisteredInstallLocationState.Present
            ? TryNormalizeDirectoryPath(registeredInstallLocation)
            : TryNormalizeDirectoryPath(defaultInstallDir);
        if (expectedDir == null) return false;

        return string.Equals(procDir, expectedDir, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsInstalledAt(
        string? processPath,
        string? registeredInstallLocation,
        string defaultInstallDir,
        bool isStoreBuild,
        bool isPackaged,
        bool isPortable) =>
        IsInstalledAt(
            processPath,
            string.IsNullOrWhiteSpace(registeredInstallLocation)
                ? RegisteredInstallLocationState.Absent
                : RegisteredInstallLocationState.Present,
            registeredInstallLocation,
            defaultInstallDir,
            isStoreBuild,
            isPackaged,
            isPortable);

    internal static bool IsInstalled
    {
        get
        {
            var state = ReadRegisteredInstallLocation(out string? registeredLocation);
            return IsInstalledAt(
                Environment.ProcessPath,
                state,
                registeredLocation,
                DefaultInstallDir,
                IsStoreBuild,
                IsPackaged,
                Settings.IsPortable);
        }
    }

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
    internal const string RecoverUiFlag = "--recover-ui";
    internal const string HandoffLockMutexName = @"Local\DualFusion.HandoffLock";
    internal const int HandoffChildCommitWaitMs = 8_000;
    internal const int HandoffParentMaxCommitAgeMs = 6_500;
    internal const int HandoffCommitAckWaitMs = 2_000;

    internal static string ReclaimReadyName(Guid ticket) => @"Local\DualFusion.ReclaimReady." + ticket.ToString("N");
    internal static string ReclaimCommitName(Guid ticket) => @"Local\DualFusion.ReclaimCommit." + ticket.ToString("N");
    internal static string ReclaimAbortName(Guid ticket) => @"Local\DualFusion.ReclaimAbort." + ticket.ToString("N");
    internal static string ReclaimCommitAckName(Guid ticket) => @"Local\DualFusion.ReclaimCommitAck." + ticket.ToString("N");
    internal static string ReclaimDecisionSlotName(Guid ticket) => @"Local\DualFusion.ReclaimDecisionSlot." + ticket.ToString("N");

    internal static bool TryAcquireHandoffLock(int timeoutMs, out Mutex? handoffLock) =>
        TryAcquireNamedMutex(HandoffLockMutexName, timeoutMs, out handoffLock);

    internal static bool TryAcquireNamedMutex(string name, int timeoutMs, out Mutex? acquired)
    {
        acquired = null;
        Mutex? m = null;
        bool held = false;
        try
        {
            m = new Mutex(false, name);
            try { held = m.WaitOne(Math.Clamp(timeoutMs, 0, 20_000)); }
            catch (AbandonedMutexException) { held = true; }
            if (held)
            {
                acquired = m;
                m = null;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { m?.Dispose(); } catch { }
        }
    }

    internal static void ReleaseHandoffLock(ref Mutex? handoffLock)
    {
        var m = handoffLock;
        handoffLock = null;
        if (m == null) return;
        try { m.ReleaseMutex(); } catch { }
        try { m.Dispose(); } catch { }
    }

    // Fail-closed serialization helper: executes action ONLY if the named handoff lock is acquired.
    // Never bypasses the lock on timeout or error.
    internal static bool TryWithNamedMutex(string name, int timeoutMs, Func<bool> action)
    {
        if (!TryAcquireNamedMutex(name, timeoutMs, out var guard) || guard == null)
            return false;
        try
        {
            return action();
        }
        finally
        {
            ReleaseHandoffLock(ref guard);
        }
    }

    internal static bool TryWithHandoffLock(int timeoutMs, Func<bool> action) =>
        TryWithNamedMutex(HandoffLockMutexName, timeoutMs, action);

    internal enum RecoverOpenTarget
    {
        None = 0,
        Quick = 1,
        Settings = 2
    }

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

    internal static string FormatRecoverArgs(
        Guid ticket,
        int parentPid,
        string userSid,
        bool paused,
        RecoverOpenTarget openTarget,
        bool lowBatteryNotified = false,
        string? lowBatteryDevicePath = null,
        string? btIdleDevicePath = null,
        long btIdleElapsedMs = 0)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(RecoverUiFlag).Append(' ')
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
        string openToken = openTarget switch
        {
            RecoverOpenTarget.Quick => "quick",
            RecoverOpenTarget.Settings => "settings",
            _ => "none"
        };
        sb.Append(" --open ").Append(openToken);
        return sb.ToString();
    }

    internal static bool TryParseRecoverArgs(
        string[] args,
        out Guid ticket,
        out int parentPid,
        out string userSid,
        out bool paused,
        out RecoverOpenTarget openTarget,
        out ReclaimTransferState transfer)
    {
        ticket = Guid.Empty;
        parentPid = 0;
        userSid = "";
        paused = false;
        openTarget = RecoverOpenTarget.None;
        transfer = default;
        if (args.Length < 4 || args[0] != RecoverUiFlag) return false;
        if (!Guid.TryParseExact(args[1], "N", out ticket) || ticket == Guid.Empty) return false;
        if (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out parentPid) || parentPid <= 0) return false;
        if (string.IsNullOrWhiteSpace(args[3])) return false;
        userSid = args[3];

        bool lowBat = false;
        string lowBatPath = "";
        bool sawBtIdle = false;
        string btIdlePath = "";
        long btIdleElapsedMs = 0;
        bool sawOpen = false;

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
            else if (args[i] == "--open" && !sawOpen && i + 1 < args.Length)
            {
                string tok = args[++i];
                if (tok == "none") openTarget = RecoverOpenTarget.None;
                else if (tok == "quick") openTarget = RecoverOpenTarget.Quick;
                else if (tok == "settings") openTarget = RecoverOpenTarget.Settings;
                else return false;
                sawOpen = true;
            }
            else
            {
                return false;
            }
        }
        if (!sawOpen) return false;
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

    // Lock-free, kernel-atomic single-token handoff protocol (4 events + Semaphore(1, 1) decisionSlot):
    // - decisionSlot starts with exactly 1 token and is NEVER released; WaitOne(0) is a 0ms non-blocking
    //   kernel-atomic CAS (Pending -> Committed | Aborted) with zero lock timeout or abandoned-mutex races.
    // - INVARIANT: ONLY the child claims decisionSlot for Committed; ONLY the parent claims decisionSlot
    //   for Aborted. Therefore, if the parent's WaitOne(0) returns false during TryCommitHandoff, the child
    //   is mathematically guaranteed to have already committed (even if descheduled before commitAck.Set()).
    // - Child timeout/abort/prep-failure NEVER claims decisionSlot; it only sets abort so parent's WaitOne(0)
    //   still succeeds and both peers agree on Aborted/TimedOut.
    internal static ReclaimChildWaitOutcome RunReclaimChildHandshake(
        EventWaitHandle ready,
        EventWaitHandle commit,
        EventWaitHandle abort,
        EventWaitHandle commitAck,
        Semaphore decisionSlot,
        Func<bool>? beforeAckCommit = null,
        Action? releaseBeforeAck = null,
        int commitWaitMs = HandoffChildCommitWaitMs,
        Action? afterClaimCommitForTesting = null)
    {
        ready.Set();
        int waitIdx = WaitHandle.WaitAny([commit, abort], Math.Clamp(commitWaitMs, 50, 30_000));
        if (waitIdx != 0)
        {
            // TimedOut or Aborted: signal abort (never claim decisionSlot) so a delayed parent observes Abort.
            try { abort.Set(); } catch { }
            return waitIdx == 1 ? ReclaimChildWaitOutcome.Aborted : ReclaimChildWaitOutcome.TimedOut;
        }

        // Run potentially blocking preparation (e.g. acquiring HandoffLock) before attempting the atomic commit claim.
        bool prepOk = true;
        if (beforeAckCommit != null)
        {
            try { prepOk = beforeAckCommit(); }
            catch { prepOk = false; }
        }

        bool committed = false;
        try
        {
            if (!prepOk || abort.WaitOne(0) || !commit.WaitOne(0))
            {
                try { abort.Set(); } catch { }
                return ReclaimChildWaitOutcome.Aborted;
            }
            // Single atomic kernel claim: either child wins Pending -> Committed, or parent already won Pending -> Aborted.
            if (!decisionSlot.WaitOne(0))
                return ReclaimChildWaitOutcome.Aborted;

            committed = true;
            afterClaimCommitForTesting?.Invoke();
            commitAck.Set();
            return ReclaimChildWaitOutcome.Committed;
        }
        finally
        {
            if (!committed)
            {
                try { releaseBeforeAck?.Invoke(); } catch { }
            }
        }
    }

    // Parent-side lock-free atomic commit/abort using the single-token Semaphore(1, 1) decisionSlot.
    // Because ONLY the child claims decisionSlot for Committed and ONLY the parent claims it for Aborted,
    // parent and child can NEVER reach contradictory terminal decisions even under arbitrary thread suspension.
    internal static bool TryCommitHandoff(
        EventWaitHandle commit,
        EventWaitHandle abort,
        EventWaitHandle commitAck,
        Semaphore decisionSlot,
        long childReadyAtMs,
        long nowMs,
        Func<bool>? isChildAlive = null,
        int maxCommitAgeMs = HandoffParentMaxCommitAgeMs,
        int ackWaitMs = HandoffCommitAckWaitMs)
    {
        bool expired = childReadyAtMs <= 0 || nowMs < childReadyAtMs || nowMs - childReadyAtMs > maxCommitAgeMs;
        if (abort.WaitOne(0) || expired || (isChildAlive != null && !isChildAlive()))
        {
            SignalAbortHandoff(abort, decisionSlot);
            return false;
        }

        commit.Set();

        long ackDeadline = Environment.TickCount64 + Math.Clamp(ackWaitMs, 50, 10_000);
        while (true)
        {
            if (commitAck.WaitOne(20))
                return isChildAlive == null || isChildAlive();
            if (abort.WaitOne(0))
            {
                // Child aborted or timed out; claim slot if still unclaimed so no late commit is possible.
                if (decisionSlot.WaitOne(0))
                {
                    try { abort.Set(); } catch { }
                    return false;
                }
                // Slot was already claimed by child before abort was observed -> child committed.
                return isChildAlive == null || isChildAlive();
            }
            if (isChildAlive != null && !isChildAlive())
            {
                SignalAbortHandoff(abort, decisionSlot);
                return false;
            }
            if (Environment.TickCount64 >= ackDeadline)
            {
                // Non-blocking atomic decision: if parent claims the single token, child can NEVER commit.
                if (decisionSlot.WaitOne(0))
                {
                    try { abort.Set(); } catch { }
                    return false;
                }
                // Child ALREADY claimed the single token (Committed), even if descheduled before commitAck.Set().
                return isChildAlive == null || isChildAlive();
            }
        }
    }

    internal static void SignalAbortHandoff(EventWaitHandle? abort, Semaphore? decisionSlot)
    {
        if (decisionSlot != null)
        {
            try { _ = decisionSlot.WaitOne(0); } catch { }
        }
        if (abort != null)
        {
            try { abort.Set(); } catch { }
        }
    }

    static bool AwaitVerifiedHandoffPrevious(Guid ticket, int parentPid, string expectedUserSid, out Mutex? handoffLock)
    {
        handoffLock = null;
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
        using var commitAck = EventWaitHandle.OpenExisting(ReclaimCommitAckName(ticket));
        using var decisionSlot = Semaphore.OpenExisting(ReclaimDecisionSlotName(ticket));

        Mutex? acquiredHandoffLock = null;
        var outcome = RunReclaimChildHandshake(
            ready,
            commit,
            abort,
            commitAck,
            decisionSlot,
            beforeAckCommit: () => TryAcquireHandoffLock(1_500, out acquiredHandoffLock),
            releaseBeforeAck: () => ReleaseHandoffLock(ref acquiredHandoffLock),
            commitWaitMs: HandoffChildCommitWaitMs);
        if (outcome != ReclaimChildWaitOutcome.Committed)
        {
            ReleaseHandoffLock(ref acquiredHandoffLock);
            return false;
        }

        if (!previous.WaitForExit(15000))
        {
            ReleaseHandoffLock(ref acquiredHandoffLock);
            throw new TimeoutException(L.T("原界面进程尚未退出，已取消静默接管。", "Previous UI instance did not exit in time; reclaim canceled."));
        }
        handoffLock = acquiredHandoffLock;
        return true;
    }

    internal static bool AwaitReclaimPrevious(string[] args, out bool paused, out ReclaimTransferState transfer, out Mutex? handoffLock)
    {
        paused = false;
        transfer = default;
        handoffLock = null;
        if (IsPackaged || StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)
            return false;
        if (!TryParseReclaimArgs(args, out var ticket, out int parentPid, out string expectedUserSid, out paused, out transfer))
            throw new InvalidOperationException(L.T("空闲回收参数无效。", "Invalid headless reclaim parameters."));
        return AwaitVerifiedHandoffPrevious(ticket, parentPid, expectedUserSid, out handoffLock);
    }

    internal static bool AwaitRecoverPrevious(
        string[] args,
        out bool paused,
        out RecoverOpenTarget openTarget,
        out ReclaimTransferState transfer,
        out Mutex? handoffLock)
    {
        paused = false;
        openTarget = RecoverOpenTarget.None;
        transfer = default;
        handoffLock = null;
        if (IsPackaged || StoreEnv.IsPackaged || StoreEnv.IsStoreBuild)
            return false;
        if (!TryParseRecoverArgs(args, out var ticket, out int parentPid, out string expectedUserSid, out paused, out openTarget, out transfer))
            throw new InvalidOperationException(L.T("界面恢复参数无效。", "Invalid UI recovery parameters."));
        return AwaitVerifiedHandoffPrevious(ticket, parentPid, expectedUserSid, out handoffLock);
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
    bool HasGameBoundProfileActive,
    bool PreviewingProfile = false);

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

    // Zero-disconnect safety gate for automatic / seamless UI recovery after WinUI XAML render/input stall:
    // unlike idle reclaim, allows recovery while a broken/frozen window is visible or pinned, while strictly
    // forbidding any restart that would drop a virtual controller, HidHide cloak, audio bridge, keyboard session,
    // profile preview, connected game-bound profile (whose runningOrder could resolve differently), or unsaved edits.
    internal static bool CanRestartZeroDisconnect(in IdleReclaimInput x)
    {
        if (x.Testing || x.Quitting || x.ReclaimInProgress || x.TakeoverReserved) return false;
        if (x.Busy || x.HardwareOpBusy || x.ModeCandidateActive || x.RadialActiveOrOpening || x.PreviewingProfile) return false;
        if (x.ConfigDirty || x.DraftDirty || x.AppearanceSavePending || x.PermissionPending) return false;
        if (x.Updating || x.UpdateInstalling || x.PendingAutoUpdate) return false;
        if (x.NeedsOnboarding || x.IsPackagedOrStore) return false;

        if (x.VirtualOutputActive || x.HidHideActive || x.UsbAudioBridgeActive || x.BtAudioActive) return false;
        if (x.KeyboardSessionActive || x.HasDanglingInputs || x.GyroCalibrating || x.ImpulseOrLoadTestActive || x.GuideOpening) return false;

        if (x.LiveMode is not (OutputMode.Direct or OutputMode.Keyboard)) return false;
        if (x.Connected && !x.Paused)
        {
            if (x.HasGameBoundProfileActive) return false;
            if (!(x.Released && x.LiveMode == OutputMode.Direct)) return false;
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

internal enum UiHealthState
{
    Healthy = 0,
    ProbingPostException = 1,
    ProbingWindowOpen = 2,
    SuspectedStall = 3,
    Corrupted = 4
}

internal enum UiHealthAction
{
    None = 0,
    PassedProbe = 1,
    EnteredSuspectedStall = 2,
    ConfirmedCorrupted = 3,
    RecoveredHealthy = 4,
    TriggerAutoRecover = 5
}

// Pure-C# WinUI XAML render-pipeline liveness monitor (zero WinUI dependency for --test verification).
// Detects the zombie-WinUI state (where DispatcherQueue + AppWindow + Engine remain alive after a native
// COMException such as 0x80070490, yet XAML rendering & pointer hit-testing stop permanently and new
// windows paint only Win32's default pure white background) using a zero-steady-state-overhead one-shot
// CompositionTarget.Rendering probe, and coordinates safe automatic or user-initiated recovery.
internal sealed class UiHealthMonitor
{
    internal const long DefaultPostExceptionStallMs = 2_500;
    internal const long DefaultSilentOpenStallMs = 4_500;
    internal const long DefaultAutoRecoverCooldownMs = 300_000;
    internal const long DefaultFailureBackoffMs = 60_000;

    readonly long postExceptionStallMs;
    readonly long silentOpenStallMs;
    readonly long autoRecoverCooldownMs;
    readonly long failureBackoffMs;

    UiHealthState state = UiHealthState.Healthy;
    long visibleProbeStartMs;
    long autoRecoverCooldownUntilMs;
    long lastExceptionTickMs;
    long generation;
    string lastReason = "";
    bool autoRecoverDispatched;
    bool degradedSignaled;

    internal UiHealthState State => state;
    internal bool IsCorrupted => state == UiHealthState.Corrupted;
    internal bool IsDegraded => state is UiHealthState.Corrupted or UiHealthState.SuspectedStall || degradedSignaled;
    internal bool WantsRenderHeartbeat => state != UiHealthState.Healthy;
    internal long Generation => generation;
    internal string LastReason => lastReason;
    internal long LastExceptionTickMs => lastExceptionTickMs;
    internal long AutoRecoverCooldownUntilMs => autoRecoverCooldownUntilMs;

    internal UiHealthMonitor(
        long postExceptionStallMs = DefaultPostExceptionStallMs,
        long silentOpenStallMs = DefaultSilentOpenStallMs,
        long autoRecoverCooldownMs = DefaultAutoRecoverCooldownMs,
        long failureBackoffMs = DefaultFailureBackoffMs)
    {
        this.postExceptionStallMs = Math.Max(200, postExceptionStallMs);
        this.silentOpenStallMs = Math.Max(this.postExceptionStallMs, silentOpenStallMs);
        this.autoRecoverCooldownMs = Math.Max(1_000, autoRecoverCooldownMs);
        this.failureBackoffMs = Math.Max(1_000, failureBackoffMs);
    }

    internal void NotifyRecentlyRecovered(long nowMs)
    {
        autoRecoverCooldownUntilMs = nowMs + autoRecoverCooldownMs;
    }

    internal void OnUnhandledUiException(long nowMs, string reason)
    {
        lastExceptionTickMs = nowMs;
        if (!string.IsNullOrWhiteSpace(reason)) lastReason = reason;
        if (state == UiHealthState.Corrupted) return;
        if (state == UiHealthState.ProbingPostException)
        {
            // Preserve the initial visible probe deadline so periodic exceptions (<2.5s apart) cannot starve confirmation.
            return;
        }
        state = UiHealthState.ProbingPostException;
        visibleProbeStartMs = 0;
    }

    internal void OnWindowShown(long nowMs)
    {
        _ = nowMs;
        if (state == UiHealthState.Healthy)
        {
            state = UiHealthState.ProbingWindowOpen;
            visibleProbeStartMs = 0;
        }
    }

    internal UiHealthAction MarkCorruptedImmediately(long nowMs, string reason)
    {
        _ = nowMs;
        if (!string.IsNullOrWhiteSpace(reason)) lastReason = reason;
        if (state == UiHealthState.Corrupted) return UiHealthAction.None;
        state = UiHealthState.Corrupted;
        degradedSignaled = true;
        generation++;
        visibleProbeStartMs = 0;
        autoRecoverDispatched = false;
        return UiHealthAction.ConfirmedCorrupted;
    }

    internal UiHealthAction OnRenderFrameObserved(long nowMs)
    {
        _ = nowMs;
        if (state == UiHealthState.Healthy && !degradedSignaled) return UiHealthAction.None;
        bool wasDegraded = IsDegraded;
        state = UiHealthState.Healthy;
        degradedSignaled = false;
        visibleProbeStartMs = 0;
        autoRecoverDispatched = false;
        generation++;
        return wasDegraded ? UiHealthAction.RecoveredHealthy : UiHealthAction.PassedProbe;
    }

    internal bool IsRecoveryStillValid(long expectedGeneration) =>
        state == UiHealthState.Corrupted && generation == expectedGeneration;

    internal bool IsUserRecoveryStillValid(long expectedGeneration) =>
        IsDegraded && generation == expectedGeneration;

    internal bool CanAutoRecoverNow(long nowMs, bool canRestartZeroDisconnect) =>
        state == UiHealthState.Corrupted &&
        canRestartZeroDisconnect &&
        !autoRecoverDispatched &&
        (autoRecoverCooldownUntilMs == 0 || nowMs >= autoRecoverCooldownUntilMs);

    internal UiHealthAction Evaluate(long nowMs, bool anyVisibleWindow, bool canRestartZeroDisconnect)
    {
        if (state == UiHealthState.Healthy)
            return UiHealthAction.None;

        if (state is UiHealthState.ProbingPostException or UiHealthState.ProbingWindowOpen)
        {
            if (!anyVisibleWindow)
            {
                visibleProbeStartMs = 0;
                return UiHealthAction.None;
            }
            if (visibleProbeStartMs == 0 || nowMs < visibleProbeStartMs)
            {
                visibleProbeStartMs = nowMs;
                return UiHealthAction.None;
            }
            long threshold = state == UiHealthState.ProbingPostException ? postExceptionStallMs : silentOpenStallMs;
            if (nowMs - visibleProbeStartMs >= threshold)
            {
                visibleProbeStartMs = 0;
                if (state == UiHealthState.ProbingPostException)
                {
                    state = UiHealthState.Corrupted;
                    degradedSignaled = true;
                    generation++;
                    autoRecoverDispatched = false;
                    return UiHealthAction.ConfirmedCorrupted;
                }
                state = UiHealthState.SuspectedStall;
                degradedSignaled = true;
                generation++;
                return UiHealthAction.EnteredSuspectedStall;
            }
            return UiHealthAction.None;
        }

        if (state == UiHealthState.Corrupted && CanAutoRecoverNow(nowMs, canRestartZeroDisconnect))
        {
            autoRecoverDispatched = true;
            return UiHealthAction.TriggerAutoRecover;
        }

        return UiHealthAction.None;
    }

    internal void RecordAutoRecoverOutcome(long nowMs, bool succeeded)
    {
        autoRecoverDispatched = false;
        autoRecoverCooldownUntilMs = nowMs + (succeeded ? autoRecoverCooldownMs : failureBackoffMs);
    }
}
