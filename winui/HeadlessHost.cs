using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DualFusion;

internal enum HandoffActionKind
{
    None = 0,
    ShowQuick = 1,
    OpenCompanion = 2,
    OpenRadialFromGamepad = 3,
    ToggleRadial = 4,
    NotifyHud = 5,
    StepTrayScroll = 6
}

internal sealed class HandoffState
{
    internal required Mutex Mutex;
    internal Mutex? ElevatedMutex;
    internal required EventWaitHandle UpdateRequest;
    internal required Engine Engine;
    internal required Shell Shell;
    internal required ForegroundMonitor Foreground;
    internal required Settings Config;
    internal required GeneralOptions General;
    internal required TriggerPair Triggers;
    internal bool? AlwaysAdmin;
    internal bool PermissionPending;
    internal bool Manage;
    internal bool Paused;
    internal Profile? Active;
    internal string Focused = "";
    internal string Recent = "";
    internal string StartupWarning = "";
    internal bool LowBatteryNotified;
    internal string LowBatteryDevicePath = "";
    internal bool? LastTransportBt;
    internal long BtDisconnectGraceUntilMs;
    internal long StartupElapsedMs;
    internal bool EngineStarted;
    internal bool UiRecentlyRecovered;

    internal bool ShouldQuit;
    internal HandoffActionKind Action;
    internal CompanionRoute ActionRoute;
    internal long RadialEpoch;
    internal int TrayScrollSteps;
    internal string HudTitle = "";
    internal string HudSubtitle = "";
    internal int HudDurationMs = 1800;
    internal OutputMode? HudModeOverride;
}

// Serializes HeadlessHost lifecycle transitions (UI handoff, quit, pause) against background
// admin takeover pipe requests so takeover decisions and pump exit wakes always run on the STA thread.
internal sealed class HeadlessTakeoverGate
{
    readonly object gate = new();
    TaskCompletionSource<TakeoverDecision>? pending;
    long reservationId;
    bool takeoverReserved;
    bool handoffCommitted;
    bool quitCommitted;
    bool loopCompleted;
    bool finalPaused;

    internal bool IsExited { get { lock (gate) return handoffCommitted || quitCommitted; } }
    internal bool IsTakeoverReserved { get { lock (gate) return takeoverReserved; } }
    internal bool CanRunHeadlessAction { get { lock (gate) return !handoffCommitted && !quitCommitted && !takeoverReserved; } }

    internal Task<TakeoverDecision> RequestTakeoverAsync(Func<bool> postWakeToSta)
    {
        TaskCompletionSource<TakeoverDecision> tcs;
        lock (gate)
        {
            if (quitCommitted)
                return Task.FromResult(new TakeoverDecision(Accepted: true, Paused: finalPaused));
            if (handoffCommitted || loopCompleted)
                return Task.FromResult(new TakeoverDecision(Accepted: false, Paused: false, HandedOff: true));
            if (takeoverReserved || pending != null)
                return Task.FromResult(new TakeoverDecision(Accepted: false, Paused: false));
            tcs = new TaskCompletionSource<TakeoverDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = tcs;
        }

        if (!postWakeToSta())
        {
            TaskCompletionSource<TakeoverDecision>? toCancel = null;
            TakeoverDecision fallback = default;
            lock (gate)
            {
                if (ReferenceEquals(pending, tcs))
                {
                    pending = null;
                    toCancel = tcs;
                    fallback = quitCommitted
                        ? new TakeoverDecision(Accepted: true, Paused: finalPaused)
                        : new TakeoverDecision(Accepted: false, Paused: false, HandedOff: handoffCommitted || loopCompleted);
                }
            }
            toCancel?.TrySetResult(fallback);
        }
        return tcs.Task;
    }

    internal void ProcessPendingTakeoverOnSta(bool paused, Action? onReservationCanceled = null)
    {
        TaskCompletionSource<TakeoverDecision>? tcs;
        TakeoverDecision result;
        lock (gate)
        {
            tcs = pending;
            pending = null;
            if (tcs == null) return;
            if (quitCommitted)
            {
                result = new TakeoverDecision(Accepted: true, Paused: finalPaused);
            }
            else if (handoffCommitted || loopCompleted)
            {
                result = new TakeoverDecision(Accepted: false, Paused: false, HandedOff: true);
            }
            else
            {
                long id = ++reservationId;
                takeoverReserved = true;
                finalPaused = paused;
                result = new TakeoverDecision(Accepted: true, Paused: paused, OnAborted: () =>
                {
                    if (CancelTakeoverReservation(id))
                        onReservationCanceled?.Invoke();
                });
            }
        }
        tcs.TrySetResult(result);
    }

    internal bool CancelTakeoverReservation(long id)
    {
        lock (gate)
        {
            if (takeoverReserved && reservationId == id && !quitCommitted && !handoffCommitted)
            {
                takeoverReserved = false;
                return true;
            }
            return false;
        }
    }

    internal bool TryBeginUiHandoffOnSta(Action beginShellHandoff)
    {
        TaskCompletionSource<TakeoverDecision>? displaced;
        lock (gate)
        {
            if (handoffCommitted || quitCommitted || takeoverReserved)
                return false;
            handoffCommitted = true;
            beginShellHandoff();
            displaced = pending;
            pending = null;
        }
        displaced?.TrySetResult(new TakeoverDecision(Accepted: false, Paused: false, HandedOff: true));
        return true;
    }

    internal bool TryBeginQuitOnSta(bool paused)
    {
        TaskCompletionSource<TakeoverDecision>? displaced;
        lock (gate)
        {
            if (handoffCommitted || quitCommitted)
                return false;
            quitCommitted = true;
            takeoverReserved = false;
            finalPaused = paused;
            displaced = pending;
            pending = null;
        }
        displaced?.TrySetResult(new TakeoverDecision(Accepted: true, Paused: paused));
        return true;
    }

    internal void CompleteLoopExitOnSta(bool wantQuit, bool paused, Action beginShellHandoff)
    {
        TaskCompletionSource<TakeoverDecision>? displaced;
        TakeoverDecision result;
        lock (gate)
        {
            loopCompleted = true;
            takeoverReserved = false;
            if (wantQuit || quitCommitted)
            {
                quitCommitted = true;
                finalPaused = paused;
                result = new TakeoverDecision(Accepted: true, Paused: finalPaused);
            }
            else
            {
                if (!handoffCommitted)
                {
                    handoffCommitted = true;
                    beginShellHandoff();
                }
                result = new TakeoverDecision(Accepted: false, Paused: false, HandedOff: true);
            }
            displaced = pending;
            pending = null;
        }
        displaced?.TrySetResult(result);
    }
}

// Phase 3: Pure-Win32 Zero-WinUI silent tray host.
// On silent startup (--tray / --login / Store StartupTask), runs Engine + Win32 Shell tray +
// SetWinEventHook foreground auto-switching + global hotkeys + mute-tap mic control WITHOUT
// loading Microsoft.WinUI.dll, Microsoft.UI.Xaml.dll, D3D11, or GPU driver DLLs (~18-22 MB RAM, ~15 threads).
// The instant any UI action is needed (tray click, Radial Wheel, Settings, HUD toast, Wake),
// exits the Win32 GetMessage loop and hands all live resources seamlessly into WinUI App on the same STA thread.
internal static class HeadlessHost
{
    [StructLayout(LayoutKind.Sequential)]
    struct Msg { public nint Hwnd; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Msg msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint threadId, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool TranslateMessage(in Msg msg);
    [DllImport("user32.dll")] static extern nint DispatchMessageW(in Msg msg);

    const uint WmNull = 0x0000;
    const uint WmQuit = 0x0012;
    const uint PmRemove = 0x0001;
    const int WakeRadialOpen = 1;
    const int WakeMicTap = 2;
    const int WakeMicHud = 3;
    internal const int WakeAdminTakeover = 4;
    const int WakeResyncAfterRollback = 5;
    const int WakeHeadphonePlug = 6;
    const int WakeBtIdleHud = 7;

    internal static void RunMessagePump(Func<bool> exited)
    {
        while (!exited() && GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(in msg);
            DispatchMessageW(in msg);
        }
    }

    // Wake a possibly blocked GetMessageW on the STA thread without calling PostQuitMessage(0).
    // PostQuitMessage arms the thread-wide QS_QUIT flag, and NtUserPeekMessage(..., WM_QUIT, WM_QUIT, PM_REMOVE)
    // does NOT synthesize or consume WM_QUIT while any other posted message remains in the queue — leaking
    // WM_QUIT straight into WinUI's Application.Start on the same STA thread and terminating/crashing it.
    internal static bool WakeMessagePump(Shell? shell)
    {
        Shell.DismissPopupMenu();
        if (shell != null && shell.PostNullWake()) return true;
        return PostThreadMessageW(GetCurrentThreadId(), WmNull, 0, 0);
    }

    internal static bool ShouldQuitAfterPumpExit(bool wantQuit, HeadlessTakeoverGate gate) =>
        wantQuit || !gate.IsExited;

    internal static bool BeginUiHandoffAndWakePump(HeadlessTakeoverGate gate, Shell? shell)
    {
        if (!gate.TryBeginUiHandoffOnSta(() => shell?.BeginAdminTakeoverHandoff())) return false;
        WakeMessagePump(shell);
        return true;
    }

    internal static bool BeginQuitAndWakePump(HeadlessTakeoverGate gate, Shell? shell, bool paused)
    {
        shell?.TryConsumeCommittedTakeover();
        if (!gate.TryBeginQuitOnSta(paused)) return false;
        WakeMessagePump(shell);
        return true;
    }

    internal static bool PostThreadMessageForTest(uint msg) => PostThreadMessageW(GetCurrentThreadId(), msg, 0, 0);

    internal static (bool SawQuit, bool SawTargetMsg) DrainThreadQueueForTest(uint targetMsg = 0)
    {
        bool sawQuit = false, sawTarget = false;
        while (PeekMessageW(out var msg, 0, 0, 0, PmRemove))
        {
            if (msg.Id == WmQuit) sawQuit = true;
            if (targetMsg != 0 && msg.Id == targetMsg) sawTarget = true;
        }
        return (sawQuit, sawTarget);
    }

    internal sealed record RecoveryLaunchState(
        bool Paused,
        CoreRuntime.RecoverOpenTarget OpenTarget,
        CoreRuntime.ReclaimTransferState Transfer);

    static SingleInstanceLease? preAcquiredLease;
    static RecoveryLaunchState? preAcquiredRecovery;

    internal static SingleInstanceLease? TakePreAcquiredLease()
    {
        var lease = preAcquiredLease;
        preAcquiredLease = null;
        return lease;
    }

    internal static RecoveryLaunchState? TakePreAcquiredRecovery()
    {
        var state = preAcquiredRecovery;
        preAcquiredRecovery = null;
        return state;
    }

    internal static bool TryRun(string[] args, Stopwatch startupSw, out HandoffState? handoff)
    {
        handoff = null;
        string mode = args.FirstOrDefault() ?? "";
        if (mode is "--smoke" or "--install-sony" or "--install-usbip" or "--test" or "--device" or "--loopback" or "--gamebar-test" or "--overclock-test" or "--gip-test")
            return false;

        if (string.IsNullOrEmpty(mode) && CoreRuntime.IsPackaged && CoreRuntime.IsPackagedStartupActivation())
            mode = "--login";

        bool restart = mode == "--restart-admin";
        bool reclaim = mode == CoreRuntime.ReclaimHeadlessFlag;
        bool recoverUi = mode == CoreRuntime.RecoverUiFlag;
        if ((reclaim || recoverUi) && (CoreRuntime.IsPackaged || StoreEnv.IsPackaged || StoreEnv.IsStoreBuild))
        {
            Environment.ExitCode = 0;
            handoff = null;
            return true;
        }
        bool explicitBackground = mode is "--tray" or "--login" || (restart && args.Contains("--tray")) || reclaim || recoverUi;
        bool forcedTray = mode == "--tray" || (restart && args.Contains("--tray")) || reclaim || recoverUi;

        SingleInstanceLease lease = default;
        // Ultra-fast duplicate-instance wake & authenticated elevated takeover (<20 ms, zero WinUI load!) for non-restart launches.
        if (!restart && !reclaim && !recoverUi)
        {
            lease = Shell.TryAcquireSingleInstance(allowTakeover: !explicitBackground);
            if (!lease.Acquired)
            {
                if (!explicitBackground)
                {
                    Shell.WakeExisting();
                    Environment.ExitCode = 0;
                }
                else
                {
                    Environment.ExitCode = 32;
                }
                handoff = null;
                return true;
            }
        }

        var general = CoreRuntime.LoadGeneralOptions();
        bool needsOnboarding = general.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion;
        bool trayLaunch = reclaim || recoverUi || (!lease.TookOverFromStandard && !(needsOnboarding && mode != "--login") && CoreRuntime.StartInTray(mode, general.Silent, forcedTray));
        bool firstLaunch = !reclaim && !recoverUi && !File.Exists(Settings.FileName) && !File.Exists(CoreRuntime.GeneralFile);
        if (!reclaim && !recoverUi && (firstLaunch || (needsOnboarding && mode != "--login") || lease.TookOverFromStandard || (restart && (args.Contains("--permissions") || CoreRuntime.HasSetupFlags(args))) || !trayLaunch))
        {
            if (lease.Acquired) preAcquiredLease = lease;
            return false;
        }

        // ---- Enter pure-Win32 Zero-WinUI silent tray mode (or direct UI recovery launch) ----
        Mutex? mutex = lease.DesktopMutex;
        Mutex? elevatedMutex = lease.ElevatedMutex;
        Engine? engine = null;
        Shell? shell = null;
        ForegroundMonitor? fgMon = null;
        EventWaitHandle? updateRequest = null;

        try
        {
            bool reclaimPaused = false;
            CoreRuntime.ReclaimTransferState reclaimTransfer = default;
            if (recoverUi)
            {
                if (!CoreRuntime.AwaitRecoverPrevious(args, out reclaimPaused, out var recoverOpen, out reclaimTransfer, out var handoffLock))
                {
                    Environment.ExitCode = 0;
                    handoff = null;
                    return true;
                }
                try
                {
                    lease = Shell.TryAcquireSingleInstance(allowTakeover: false, bypassHandoffLock: true);
                }
                finally
                {
                    CoreRuntime.ReleaseHandoffLock(ref handoffLock);
                }
                if (!lease.Acquired || lease.DesktopMutex == null)
                {
                    lease.Dispose();
                    Log.Write("界面恢复子进程未能接管单实例锁，已安全退出");
                    Environment.ExitCode = 32;
                    handoff = null;
                    return true;
                }
                if (recoverOpen != CoreRuntime.RecoverOpenTarget.None)
                {
                    preAcquiredLease = lease;
                    preAcquiredRecovery = new RecoveryLaunchState(reclaimPaused, recoverOpen, reclaimTransfer);
                    return false;
                }
                mutex = lease.DesktopMutex;
                elevatedMutex = lease.ElevatedMutex;
            }
            else if (reclaim)
            {
                if (!CoreRuntime.AwaitReclaimPrevious(args, out reclaimPaused, out reclaimTransfer, out var handoffLock))
                {
                    Environment.ExitCode = 0;
                    handoff = null;
                    return true;
                }
                try
                {
                    lease = Shell.TryAcquireSingleInstance(allowTakeover: false, bypassHandoffLock: true);
                }
                finally
                {
                    CoreRuntime.ReleaseHandoffLock(ref handoffLock);
                }
                if (!lease.Acquired || lease.DesktopMutex == null)
                {
                    lease.Dispose();
                    Log.Write("空闲内存回收子进程未能接管单实例锁，已安全退出");
                    Environment.ExitCode = 32;
                    handoff = null;
                    return true;
                }
                mutex = lease.DesktopMutex;
                elevatedMutex = lease.ElevatedMutex;
            }
            else if (restart)
            {
                CoreRuntime.AwaitPrevious(args);
                lease = Shell.TryAcquireSingleInstance(allowTakeover: false);
                if (!lease.Acquired || lease.DesktopMutex == null)
                {
                    lease.Dispose();
                    if (!explicitBackground) { Shell.WakeExisting(); Environment.ExitCode = 0; }
                    else Environment.ExitCode = 32;
                    return true;
                }
                mutex = lease.DesktopMutex;
                elevatedMutex = lease.ElevatedMutex;
            }
            if (mutex == null) return false;
            Mutex ownedMutex = mutex;

            bool seamlessTransfer = reclaim || recoverUi;
            bool paused = reclaimPaused || lease.InheritedPaused || ((trayLaunch || restart) && args.Contains("--paused"));
            bool? alwaysAdmin = CoreRuntime.LoadPermission();
            bool setup = trayLaunch && args.Contains("--setup-start");
            bool elevated = VirtualSense.Elevated;
            bool permissionPending = !seamlessTransfer && setup && alwaysAdmin == true && !elevated && !CoreRuntime.IsPackaged && !StoreEnv.IsStoreBuild;

            if (!seamlessTransfer && CoreRuntime.AutoRequest(alwaysAdmin, elevated, setup, CoreRuntime.IsPackaged || StoreEnv.IsStoreBuild) &&
                CoreRuntime.TryRequestAdminSync(tray: true, paused))
            {
                try { elevatedMutex?.Dispose(); } catch { }
                ownedMutex.Dispose();
                Environment.ExitCode = 0;
                return true;
            }

            bool recovered = Takeover.Recover();
            string startupWarning = recovered ? "" : L.T("无法恢复 HidHide 规则，请关闭 HidHide 配置器后重试。", "Failed to restore HidHide rules. Close HidHide Client and retry.");
            if (!recovered) Log.Write("启动警告：" + startupWarning);

            bool manage = Takeover.LoadPreference();
            var config = Settings.Load(Settings.FileName);
            var triggers = CoreRuntime.LoadTriggers();
            var modeCandidate = new ModeCandidateController();
            Profile? active = null;
            Profile? lastHudActive = null;
            string focused = "";
            string recent = "";
            bool lowBatteryNotified = seamlessTransfer && reclaimTransfer.LowBatteryNotified;
            string lowBatteryDevicePath = seamlessTransfer && reclaimTransfer.LowBatteryNotified ? reclaimTransfer.LowBatteryDevicePath : "";
            bool? lastTransportBt = null;
            long btDisconnectGraceUntilMs = 0;
            long pendingRadialEpoch = 0;
            int micBusy = 0;
            int headphoneCapBusy = 0;
            int pendingResync = 0;
            Tuple<string, string, int>? pendingMicHud = null;
            Tuple<string, int>? pendingBtIdleHud = null;
            var takeoverGate = new HeadlessTakeoverGate();
            if (!seamlessTransfer && !setup && elevated && alwaysAdmin == true && !CoreRuntime.IsPackaged && !StoreEnv.IsStoreBuild && CoreRuntime.IsInstalled)
            {
                string? selfExe = Environment.ProcessPath;
                long startupGen = ElevatedStartupTask.CurrentMutationGeneration;
                if (!string.IsNullOrEmpty(selfExe))
                    ThreadPool.QueueUserWorkItem(_ => ElevatedStartupTask.SyncStartupOnElevatedLaunch(
                        selfExe,
                        startupGen,
                        () => !takeoverGate.IsExited && CoreRuntime.LoadPermission() == true));
            }
            bool wantQuit = false;
            var trayTipSync = new TrayTipHostSync();
            (string Model, bool? Bluetooth, bool Released, OutputMode Mode, bool Managed, bool Paused, OutputMode? Requested, bool Warn)? lastReport = null;

            engine = new Engine(autoStart: false) { RadialMode = general.RadialTrigger, BtIdleDisconnectMinutes = general.BtIdleDisconnectMinutes, BtAntiSniffEnabled = general.BtAntiSniff, IsPaused = paused };
            if (seamlessTransfer && reclaimTransfer.BtIdleElapsedMs > 0 && !string.IsNullOrEmpty(reclaimTransfer.BtIdleDevicePath))
                engine.SeedBtIdleTransfer(reclaimTransfer.BtIdleDevicePath, reclaimTransfer.BtIdleElapsedMs);

            var state = new HandoffState
            {
                Mutex = ownedMutex,
                ElevatedMutex = elevatedMutex,
                UpdateRequest = updateRequest = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\DualFusion.Update." + Environment.ProcessId),
                Engine = engine,
                Shell = null!,
                Foreground = fgMon = new ForegroundMonitor(config),
                Config = config,
                General = general,
                Triggers = triggers,
                AlwaysAdmin = alwaysAdmin,
                PermissionPending = permissionPending,
                Manage = manage,
                Paused = paused,
                StartupWarning = startupWarning,
                UiRecentlyRecovered = recoverUi
            };

            void RequestUiHandoff(HandoffActionKind action, CompanionRoute route = CompanionRoute.None, long radialEpoch = 0,
                string hudTitle = "", string hudSub = "", int hudMs = 1800, OutputMode? hudMode = null, int scrollSteps = 0)
            {
                if (!BeginUiHandoffAndWakePump(takeoverGate, shell)) return;
                state.Action = action;
                state.ActionRoute = route;
                state.RadialEpoch = radialEpoch;
                state.HudTitle = hudTitle;
                state.HudSubtitle = hudSub;
                state.HudDurationMs = hudMs;
                state.HudModeOverride = hudMode;
                state.TrayScrollSteps = scrollSteps;
            }

            void RequestQuit()
            {
                if (!BeginQuitAndWakePump(takeoverGate, shell, paused)) return;
                wantQuit = true;
                state.ShouldQuit = true;
            }

            bool CurrentTransportIsBt()
            {
                var s = engine.Current;
                if (s.Connected) return s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth;
                long now = Environment.TickCount64;
                if (lastTransportBt == true && btDisconnectGraceUntilMs == 0)
                    btDisconnectGraceUntilMs = now + 3500;
                return now < btDisconnectGraceUntilMs;
            }

            bool? ReconcileTransportState(Status s, long now)
            {
                bool? rawBt = s.Connected ? (s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth) : null;
                if (rawBt.HasValue)
                    btDisconnectGraceUntilMs = 0;
                else if (lastTransportBt == true && btDisconnectGraceUntilMs == 0)
                    btDisconnectGraceUntilMs = now + 3500;
                bool? effBt = rawBt ?? (now < btDisconnectGraceUntilMs ? true : (bool?)null);
                if (effBt != lastTransportBt)
                {
                    bool prevBt = lastTransportBt == true;
                    bool curBt = effBt == true;
                    lastTransportBt = effBt;
                    if (prevBt != curBt)
                        modeCandidate.Cancel();
                }
                return effBt;
            }

            void ObservePath(string path)
            {
                focused = path;
                if (Settings.IsOverlay(path) || CoreRuntime.IsShellOrSelfExe(path)) return;
                recent = path;
            }

            void ApplyProfile(bool force = false)
            {
                var p = config.Resolve(focused, active, fgMon.IsRunning);
                if (!force && p == active) return;
                bool switchedAuto = !force && active != null && p != active;
                engine.Desired = p.Effective(manage, paused, triggers);
                active = p;
                if (switchedAuto && lastHudActive != p)
                {
                    lastHudActive = p;
                    if (general.HudEnabled)
                    {
                        var pMode = p.ModeFor(CurrentTransportIsBt());
                        RequestUiHandoff(
                            HandoffActionKind.NotifyHud,
                            hudTitle: $"{p.Title} · {CoreRuntime.OutputFullName(pMode)}",
                            hudSub: pMode == OutputMode.Direct ? L.T("自动切换 · 原生直连", "Auto-switched · Direct") : L.T("自动切换方案已生效", "Auto-switched profile"),
                            hudMode: pMode);
                    }
                }
            }

            void HandleTrayAction(int id)
            {
                if (id == 4)
                {
                    RequestQuit();
                    return;
                }
                if (!takeoverGate.CanRunHeadlessAction) return;
                switch (id)
                {
                    case 0:
                    case 1:
                        RequestUiHandoff(HandoffActionKind.ShowQuick);
                        break;
                    case 2:
                        RequestUiHandoff(HandoffActionKind.OpenCompanion, CompanionRoute.SettingsGeneral);
                        break;
                    case 3:
                        paused = !paused;
                        engine.IsPaused = paused;
                        modeCandidate.Cancel();
                        ApplyProfile(true);
                        SyncTray();
                        if (general.HudEnabled)
                        {
                            var cur = active ?? config.Profiles[0];
                            var curMode = cur.ModeFor(CurrentTransportIsBt());
                            RequestUiHandoff(
                                HandoffActionKind.NotifyHud,
                                hudTitle: paused ? L.T("已暂停所有方案", "Output Paused") : L.F("已恢复 · {0}", "Resumed · {0}", CoreRuntime.OutputFullName(curMode)),
                                hudSub: paused ? L.T("实体手柄已暂时释放", "Physical controller released") : cur.Title,
                                hudMode: curMode);
                        }
                        break;
                    case 5:
                        RequestUiHandoff(HandoffActionKind.OpenCompanion, CompanionRoute.Log);
                        break;
                    case 6:
                        RequestUiHandoff(HandoffActionKind.ToggleRadial);
                        break;
                }
            }

            shell = new Shell(HandleTrayAction, testing: false);
            state.Shell = shell;
            if (!shell.HasTray)
            {
                // Explorer taskbar unavailable: enter handoff state AND start the pipe server immediately so an elevated
                // takeover connecting during WinUI cold startup waits for App to bind instead of failing to connect.
                shell.BeginAdminTakeoverHandoff();
                shell.EnsureTakeoverServerStarted();
                shell.RebindDispatch(_ => { });
                state.EngineStarted = false;
                state.Active = active;
                state.Focused = focused;
                state.Recent = recent;
                state.Action = HandoffActionKind.ShowQuick;
                handoff = state;
                return true;
            }

            shell.DeviceChanged += () => engine.NotifyDeviceChange();
            shell.SetTrayScrollEnabled(general.TrayScroll);
            for (int i = 0; i < Shortcut.Count; i++)
            {
                if (general.Bindings[i] != default && !shell.Assign(i, general.Bindings[i], () => { }))
                    Log.Write("快捷键不可用：" + Shortcut.Labels[i]);
            }

            Action<int> onTrayScroll = steps =>
            {
                if (steps == 0 || paused || !general.TrayScroll || !takeoverGate.CanRunHeadlessAction) return;
                if (general.HudEnabled)
                {
                    RequestUiHandoff(HandoffActionKind.StepTrayScroll, scrollSteps: steps);
                    return;
                }
                // Headless tray scroll when HUD is disabled (commits cleanly after 1s without loading WinUI!).
                var s = engine.Current;
                var target = active ?? config.Profiles[0];
                bool isBt = ReconcileTransportState(s, Environment.TickCount64) == true;
                var baseMode = modeCandidate.Active ? modeCandidate.TargetMode : target.ModeFor(isBt);
                var modes = CoreRuntime.ModesFor(s.Model, baseMode, isBt);
                if (modes.Length == 0) return;
                int cur = Array.IndexOf(modes, baseMode);
                int nextIdx = cur < 0
                    ? (steps > 0 ? 0 : modes.Length - 1)
                    : ((cur + steps) % modes.Length + modes.Length) % modes.Length;
                modeCandidate.StartOrStep(ModeCandidateController.KeyFor(target), target.ModeFor(isBt), modes[nextIdx],
                    Environment.TickCount64, ModeCandidateController.HoverDelayMs, fromTray: true, steps > 0 ? 1 : -1);
            };
            shell.TrayScrolled += onTrayScroll;

            void SyncTray()
            {
                if (shell == null) return;
                if (!shell.HasTray) shell.EnsureTrayIcon();
                var s = engine.Current;
                bool? rawBt = s.Connected ? (s.Raw is Frame rf ? rf.BT : s.ProbedBluetooth) : null;
                bool? effBt = ReconcileTransportState(s, Environment.TickCount64);

                var reqMode = active?.ModeFor(effBt == true);
                var reportKey = (s.Model, rawBt, s.Released, s.Mode, s.Managed, paused, reqMode, s.Warning.Length > 0);
                if (reportKey != lastReport)
                {
                    lastReport = reportKey;
                    string link = rawBt == null ? "无" : rawBt.Value ? "蓝牙" : "USB";
                    Log.Write($"设备={s.Model} 连接={link} 方案={reqMode} 输出={(s.Released ? "直连" : s.Mode == OutputMode.Direct ? "未就绪" : s.Mode.ToString())} 接管={s.Managed} 暂停={paused} {s.Warning}");
                }

                shell.SetTrayIcon(CoreRuntime.TrayIconName(s, paused));
                var prof = active ?? config.Profiles[0];
                var tipKey = CoreRuntime.TrayTipKey.From(s, prof, paused);
                long tipNow = Environment.TickCount64;
                trayTipSync.Sync(
                    tipKey,
                    tipNow,
                    forceRetry: false,
                    shellNeedsApply: shell.NeedsTipApply,
                    () => CoreRuntime.FormatTrayTooltip(s, prof, paused),
                    shell.Tip);

                if (CoreRuntime.ReconcileLowBatteryNotification(s, effBt, ref lowBatteryNotified, ref lowBatteryDevicePath) && general.HudEnabled)
                {
                    RequestUiHandoff(HandoffActionKind.NotifyHud,
                        hudTitle: L.F("{0} 电量低 (约 {1}%)", "{0} Low Battery (~{1}%)", s.Model, s.EffectiveBattery),
                        hudSub: L.T("请连接 USB 充电", "Connect USB to charge"));
                }
            }

            engine.RadialOpenRequested = epoch =>
            {
                Interlocked.Exchange(ref pendingRadialEpoch, epoch);
                shell.PostAppWake(WakeRadialOpen);
            };
            engine.PhysicalMicTapRequested = () => shell.PostAppWake(WakeMicTap);
            engine.PhysicalHeadphonePluggedRequested = () => shell.PostAppWake(WakeHeadphonePlug);
            engine.BtIdleDisconnected = (model, minutes) =>
            {
                if (!general.HudEnabled || !takeoverGate.CanRunHeadlessAction) return;
                Interlocked.Exchange(ref pendingBtIdleHud, Tuple.Create(model, minutes));
                shell.PostAppWake(WakeBtIdleHud);
            };

            void ResyncAfterTakeoverRollback()
            {
                Interlocked.Exchange(ref pendingRadialEpoch, 0);
                string curPath = fgMon.CurrentPath;
                engine.GameBarFocused = Settings.IsOverlay(curPath);
                ObservePath(curPath);
                ApplyProfile();
                SyncTray();
            }

            Action<int> onAppWake = code =>
            {
                if (code == WakeAdminTakeover)
                {
                    takeoverGate.ProcessPendingTakeoverOnSta(paused, () =>
                    {
                        Interlocked.Exchange(ref pendingResync, 1);
                        shell.PostAppWake(WakeResyncAfterRollback);
                    });
                    return;
                }
                if (!takeoverGate.CanRunHeadlessAction) return;
                if (code == WakeResyncAfterRollback)
                {
                    if (Interlocked.Exchange(ref pendingResync, 0) != 0)
                        ResyncAfterTakeoverRollback();
                    return;
                }
                if (code == WakeRadialOpen)
                {
                    long ep = Interlocked.Exchange(ref pendingRadialEpoch, 0);
                    if (ep != 0) RequestUiHandoff(HandoffActionKind.OpenRadialFromGamepad, radialEpoch: ep);
                }
                else if (code == WakeMicTap)
                {
                    if (paused || Interlocked.CompareExchange(ref micBusy, 1, 0) != 0) return;
                    var snap = engine.Current;
                    bool directUsb = snap.Released && !snap.ProbedBluetooth && snap.DevicePath.Length > 0;
                    string devPath = snap.DevicePath;
                    string activeTitle = (active ?? config.Profiles[0]).Title;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var r = AudioGuard.ToggleMicMuteFast();
                            bool wrote = r.Ok && directUsb && Reports.TryWriteMicLed(devPath, r.Muted, isBluetooth: false);
                            if (r.Ok)
                            {
                                engine.NotifyManualMicToggle();
                                engine.SetMicLed(r.Muted, alreadyWritten: wrote, force: !wrote, directWrite: !wrote);
                            }
                            if (general.HudEnabled && takeoverGate.CanRunHeadlessAction)
                            {
                                string title = r.Ok
                                    ? (r.Muted ? L.T("手柄麦克风已静音", "Controller Mic Muted") : L.T("手柄麦克风已开启", "Controller Mic Unmuted"))
                                    : r.State == EndpointState.Ambiguous ? L.T("检测到多个手柄麦克风", "Multiple Controller Mics")
                                    : r.State == EndpointState.Missing ? L.T("未找到 USB 手柄麦克风", "USB Controller Mic Not Found")
                                    : L.T("麦克风状态修改失败", "Mic Toggle Failed");
                                string sub = r.Ok ? activeTitle
                                    : r.State == EndpointState.Ambiguous ? L.T("请只连接一只 DualSense 手柄", "Connect only one DualSense controller")
                                    : r.State == EndpointState.Missing ? L.T("通过 USB 连接即可使用静音键开关麦克风", "Connect via USB to toggle mic with Mute button")
                                    : r.Message;
                                // Post back to Win32 STA thread to hand off safely for HUD toast
                                Interlocked.Exchange(ref pendingMicHud, Tuple.Create(title, sub, r.Ok ? 1400 : 1800));
                                shell.PostAppWake(WakeMicHud);
                            }
                        }
                        finally { Volatile.Write(ref micBusy, 0); }
                    });
                }
                else if (code == WakeHeadphonePlug)
                {
                    if (paused || Interlocked.CompareExchange(ref headphoneCapBusy, 1, 0) != 0) return;
                    engine.ConsumePendingHeadphonePlug();
                    if (!general.EffectiveHeadphoneSafeCap)
                    {
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                var h = AudioGuard.Inspect(preferVirtual: false, strictScope: true);
                                if (h.RenderState == EndpointState.Unique && h.VolumeValid && h.VolumePercent > AudioGuard.SafeHeadphoneMaxPercent &&
                                    general.HudEnabled && takeoverGate.CanRunHeadlessAction)
                                {
                                    Interlocked.Exchange(ref pendingMicHud, Tuple.Create(
                                        L.T("检测到 3.5mm 耳机插入", "3.5mm Headset Connected"),
                                        L.F("当前手柄音量 {0}%，可在直连声音菜单开启自动限幅", "Controller volume is {0}%; enable auto-cap in Direct audio menu", h.VolumePercent),
                                        2600));
                                    shell.PostAppWake(WakeMicHud);
                                }
                            }
                            finally { Volatile.Write(ref headphoneCapBusy, 0); }
                        });
                        return;
                    }
                    var curProf = active ?? config.Profiles[0];
                    bool wiredDirect = !CurrentTransportIsBt() && curProf.ModeFor(false) == OutputMode.Direct;
                    bool clampedProfile = false;
                    if (wiredDirect && curProf.Speaker > AudioGuard.SafeHeadphoneMaxPercent)
                    {
                        curProf.Speaker = AudioGuard.SafeHeadphoneMaxPercent;
                        clampedProfile = true;
                        try { config.Save(Settings.FileName); } catch { }
                        ApplyProfile(true);
                    }
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var cap = AudioGuard.CapPhysicalRenderVolumeIfAbove(AudioGuard.SafeHeadphoneMaxPercent);
                            engine.NotifyPersistentRenderBaseline(AudioGuard.SafeHeadphoneMaxPercent, clampOnly: true);
                            if (cap.Ok && (cap.Capped || clampedProfile) && general.HudEnabled && takeoverGate.CanRunHeadlessAction)
                            {
                                Interlocked.Exchange(ref pendingMicHud, Tuple.Create(
                                    L.T("检测到 3.5mm 耳机插入", "3.5mm Headset Connected"),
                                    L.F("手柄音量已自动限幅至 {0}% 保护听力", "Controller volume capped at {0}% for hearing safety", cap.FinalPercent),
                                    2400));
                                shell.PostAppWake(WakeMicHud);
                            }
                            else if (!cap.Ok)
                            {
                                Log.Write("3.5mm 耳机插入音量限幅未完成：" + cap.Message);
                            }
                        }
                        finally { Volatile.Write(ref headphoneCapBusy, 0); }
                    });
                }
                else if (code == WakeMicHud)
                {
                    var hud = Interlocked.Exchange(ref pendingMicHud, null);
                    if (hud != null)
                        RequestUiHandoff(HandoffActionKind.NotifyHud, hudTitle: hud.Item1, hudSub: hud.Item2, hudMs: hud.Item3);
                }
                else if (code == WakeBtIdleHud)
                {
                    var btHud = Interlocked.Exchange(ref pendingBtIdleHud, null);
                    if (btHud != null)
                        RequestUiHandoff(
                            HandoffActionKind.NotifyHud,
                            hudTitle: L.T("蓝牙手柄已自动关机", "BT Controller Powered Off"),
                            hudSub: L.F("空闲 {0} 分钟 · 已断开蓝牙", "Idle {0} min · Bluetooth disconnected", btHud.Item2),
                            hudMs: 2400,
                            hudMode: OutputMode.Direct);
                }
            };
            shell.AppWake += onAppWake;
            shell.BindAdminTakeoverHandler(() => takeoverGate.RequestTakeoverAsync(() => shell.TryPostAppWake(WakeAdminTakeover)));

            Action<string> onFgChanged = path =>
            {
                if (!takeoverGate.CanRunHeadlessAction) return;
                engine.GameBarFocused = Settings.IsOverlay(path);
                ObservePath(path);
                ApplyProfile();
            };
            fgMon.ForegroundChanged += onFgChanged;

            long headlessTrimAt = Environment.TickCount64 + 5_000;
            int headlessTrimState = 0; // 0=pending, 1=running, 2=done

            Action onTimerTick = () =>
            {
                if (shell.TryConsumeCommittedTakeover())
                {
                    RequestQuit();
                    return;
                }
                if (updateRequest.WaitOne(0))
                {
                    updateRequest.Reset();
                    if (paused && EventWaitHandle.TryOpenExisting(@"Local\DualFusion.Paused." + Environment.ProcessId, out var ack))
                        using (ack) ack.Set();
                    RequestQuit();
                    return;
                }
                if (!takeoverGate.CanRunHeadlessAction) return;
                if (Interlocked.Exchange(ref pendingResync, 0) != 0)
                    ResyncAfterTakeoverRollback();
                long now = Environment.TickCount64;
                bool tickIsBt = ReconcileTransportState(engine.Current, now) == true;
                if (modeCandidate.Active && modeCandidate.TryConsumeDue(now, out var targetMode, out var profileKey, out _))
                {
                    var target = config.Profiles.FirstOrDefault(p => ModeCandidateController.KeyFor(p).Equals(profileKey, StringComparison.OrdinalIgnoreCase));
                    if (target != null)
                    {
                        target.SetModeFor(tickIsBt, targetMode);
                        try { config.Save(Settings.FileName); } catch { }
                        ApplyProfile(true);
                    }
                }
                if (fgMon.SweepMissingWatchPaths(config, now))
                    ApplyProfile();
                SyncTray();
                if (Volatile.Read(ref headlessTrimState) == 0 &&
                    now >= Interlocked.Read(ref headlessTrimAt) &&
                    !engine.IsVirtualSessionActive &&
                    !engine.IsKeyboardSessionActive &&
                    !engine.IsBtIdleDisconnecting &&
                    Volatile.Read(ref micBusy) == 0 &&
                    Volatile.Read(ref headphoneCapBusy) == 0 &&
                    Interlocked.CompareExchange(ref headlessTrimState, 1, 0) == 0)
                {
                    _ = Task.Run(() =>
                    {
                        bool gateHeld = false;
                        bool completed = false;
                        try
                        {
                            if (!takeoverGate.CanRunHeadlessAction ||
                                Volatile.Read(ref micBusy) != 0 ||
                                Volatile.Read(ref headphoneCapBusy) != 0 ||
                                !engine.TryBeginMemoryTrimOp())
                            {
                                Interlocked.Exchange(ref headlessTrimAt, Environment.TickCount64 + 2_000);
                                return;
                            }
                            gateHeld = true;
                            if (!takeoverGate.CanRunHeadlessAction) return;
                            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                            CoreRuntime.TryTrimWorkingSet();
                            completed = true;
                        }
                        catch { }
                        finally
                        {
                            if (gateHeld) engine.EndMemoryTrimOp();
                            Volatile.Write(ref headlessTrimState, completed ? 2 : 0);
                        }
                    });
                }
            };
            shell.TimerTick += onTimerTick;

            ObservePath(fgMon.CurrentPath);
            fgMon.SweepMissingWatchPaths(config, Environment.TickCount64, force: true);
            ApplyProfile(true);
            engine.Start();
            state.EngineStarted = true;
            _ = Task.Run(() =>
            {
                try
                {
                    var h = AudioGuard.Inspect();
                    if (h.CaptureState == EndpointState.Unique && h.MicMuteValid)
                        engine.SetMicLed(h.MicMuted);
                }
                catch { }
            });
            SyncTray();
            shell.StartTimer(500);
            Log.Write(recoverUi
                ? $"DualFusion {DebugReport.Version} 界面异常自愈已切回零 WinUI 静默宿主，管理员={elevated}，暂停={paused}，耗时={startupSw.ElapsedMilliseconds}ms"
                : reclaim
                    ? $"DualFusion {DebugReport.Version} 空闲内存回收已切回零 WinUI 静默宿主，管理员={elevated}，暂停={paused}，耗时={startupSw.ElapsedMilliseconds}ms"
                    : $"DualFusion {DebugReport.Version} 零 WinUI 静默启动完成，管理员={elevated}，OSBuild={Environment.OSVersion.Version.Build}，耗时={startupSw.ElapsedMilliseconds}ms");

            // Pure Win32 STA message pump — 0% CPU until event/timer/UI wake.
            RunMessagePump(() => takeoverGate.IsExited);
            if (ShouldQuitAfterPumpExit(wantQuit, takeoverGate))
            {
                wantQuit = true;
                state.ShouldQuit = true;
            }
            takeoverGate.CompleteLoopExitOnSta(wantQuit, paused, () => shell.BeginAdminTakeoverHandoff());

            shell.StopTimer();
            shell.SuspendTrayScrollForHandoff();
            if (wantQuit)
            {
                try { updateRequest.Dispose(); } catch { }
                try { fgMon.Dispose(); } catch { }
                try { shell.Dispose(); } catch { }
                try { engine.Dispose(); } catch { }
                Log.Write("DualFusion 静默退出（全程未加载 WinUI）");
                try { elevatedMutex?.Dispose(); } catch { }
                try { ownedMutex.Dispose(); } catch { }
                handoff = state;
                return true;
            }

            // Snapshot final state and hand over all live resources to WinUI App seamlessly.
            state.Paused = paused;
            state.Active = active;
            state.Focused = focused;
            state.Recent = recent;
            state.LowBatteryNotified = lowBatteryNotified;
            state.LowBatteryDevicePath = lowBatteryDevicePath;
            state.LastTransportBt = lastTransportBt;
            state.BtDisconnectGraceUntilMs = btDisconnectGraceUntilMs;
            state.StartupElapsedMs = startupSw.ElapsedMilliseconds;
            // Detach headless-only delegates before App rebinds them.
            shell.TrayScrolled -= onTrayScroll;
            shell.AppWake -= onAppWake;
            shell.TimerTick -= onTimerTick;
            fgMon.ForegroundChanged -= onFgChanged;
            handoff = state;
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("静默宿主异常：" + ex);
            try { updateRequest?.Dispose(); } catch { }
            try { fgMon?.Dispose(); } catch { }
            try { shell?.Dispose(); } catch { }
            try { engine?.Dispose(); } catch { }
            try { elevatedMutex?.Dispose(); } catch { }
            try { mutex?.Dispose(); } catch { }
            if (reclaim || recoverUi)
            {
                Environment.ExitCode = 1;
                handoff = null;
                return true;
            }
            return false;
        }
    }
}
