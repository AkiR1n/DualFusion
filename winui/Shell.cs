using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

internal readonly record struct TakeoverDecision(bool Accepted, bool Paused, Action? OnAborted = null, bool HandedOff = false);

internal readonly record struct SingleInstanceLease(
    bool Acquired,
    Mutex? DesktopMutex,
    Mutex? ElevatedMutex,
    bool TookOverFromStandard,
    bool InheritedPaused) : IDisposable
{
    public void Dispose()
    {
        try { ElevatedMutex?.Dispose(); } catch { }
        try { DesktopMutex?.Dispose(); } catch { }
    }
}

internal sealed class TrayTipSyncState
{
    public const int MaxTipLength = 120;
    public string PendingTip { get; private set; } = "DualFusion";
    public string? AppliedTip { get; private set; }

    public static string Normalize(string? text)
    {
        string normalized = (text ?? "").Replace("\r\n", "\n").TrimEnd('\r', '\n');
        if (normalized.Length > MaxTipLength)
            normalized = normalized[..MaxTipLength].TrimEnd('\r', '\n');
        return normalized;
    }

    public void OnIconCreated(bool hasTray, string initialTip)
    {
        PendingTip = Normalize(initialTip);
        AppliedTip = hasTray ? PendingTip : null;
    }

    public void OnTaskbarRecreated(bool hasTray)
    {
        AppliedTip = hasTray ? PendingTip : null;
    }

    public bool NeedsApply => AppliedTip != PendingTip;

    public bool Apply(string text, bool hasTray, Func<string, bool> sendToShell)
    {
        string norm = Normalize(text);
        PendingTip = norm;
        if (hasTray && AppliedTip == norm) return true;
        if (!hasTray)
        {
            AppliedTip = null;
            return false;
        }
        if (sendToShell(norm))
        {
            AppliedTip = norm;
            return true;
        }
        return false;
    }

    public bool RetryPending(bool hasTray, Func<string, bool> sendToShell) =>
        hasTray && !NeedsApply ? true : Apply(PendingTip, hasTray, sendToShell);
}

// Shared dirty-gate for both WinUI App and HeadlessHost tray tooltip updates.
// Guarantees that if key A succeeds, key B fails transiently (leaving Shell PendingTip=B), and state
// returns to A, we still invoke applyToShell(A) so PendingTip is immediately replaced with A and
// WM_MOUSEMOVE hover retry can never resurrect obsolete B.
internal sealed class TrayTipHostSync
{
    CoreRuntime.TrayTipKey? lastAppliedKey;
    CoreRuntime.TrayTipKey? lastFailedKey;
    long nextRetryMs;

    internal bool HasPendingFailure => lastFailedKey != null;

    internal bool Sync(
        CoreRuntime.TrayTipKey tipKey,
        long nowMs,
        bool forceRetry,
        bool shellNeedsApply,
        Func<string> formatTooltip,
        Func<string, bool> applyToShell)
    {
        if (!forceRetry && lastFailedKey == null && !shellNeedsApply && lastAppliedKey == tipKey)
            return true;
        if (!forceRetry && lastFailedKey == tipKey && nowMs < nextRetryMs)
            return false;
        if (applyToShell(formatTooltip()))
        {
            lastAppliedKey = tipKey;
            lastFailedKey = null;
            nextRetryMs = 0;
            return true;
        }
        lastFailedKey = tipKey;
        nextRetryMs = nowMs + 500;
        return false;
    }
}

// Bounded low-frequency backoff policy for recreating the Win32 notification icon when Explorer
// is not ready at cold startup or transiently rejects NIM_ADD right after TaskbarCreated.
internal sealed class TrayRecreatePolicy
{
    public const int MaxAttempts = 12;
    public static readonly long[] RetryDelaysMs = [1_000, 2_000, 4_000, 8_000, 15_000, 30_000];

    int attempts;
    long nextRetryAtMs;
    bool retryArmed;

    public int Attempts => attempts;
    public bool IsRetryArmed => retryArmed;
    public long NextRetryAtMs => retryArmed ? nextRetryAtMs : 0;
    public bool IsExhausted => !retryArmed && attempts >= MaxAttempts;

    public void OnTrayState(bool hasTray, long nowMs)
    {
        if (hasTray)
        {
            attempts = 0;
            retryArmed = false;
            nextRetryAtMs = 0;
        }
        else if (!retryArmed && attempts == 0)
        {
            retryArmed = true;
            nextRetryAtMs = nowMs + RetryDelaysMs[0];
        }
    }

    public void OnTaskbarCreatedFailed(long nowMs)
    {
        attempts = 0;
        retryArmed = true;
        nextRetryAtMs = nowMs + RetryDelaysMs[0];
    }

    public bool ShouldRetryNow(bool hasTray, long nowMs) =>
        !hasTray && retryArmed && attempts < MaxAttempts && nowMs >= nextRetryAtMs;

    public bool RecordAttemptResult(bool succeeded, long nowMs)
    {
        if (succeeded)
        {
            attempts = 0;
            retryArmed = false;
            nextRetryAtMs = 0;
            return true;
        }
        attempts++;
        if (attempts >= MaxAttempts)
        {
            retryArmed = false;
            nextRetryAtMs = 0;
        }
        else
        {
            int idx = Math.Min(attempts, RetryDelaysMs.Length - 1);
            retryArmed = true;
            nextRetryAtMs = nowMs + RetryDelaysMs[idx];
        }
        return false;
    }
}

// Pure on-demand lifecycle policy for the tray-icon wheel WH_MOUSE_LL hook.
// Installs the global mouse hook ONLY while the user actually hovers over the tray icon,
// and unhooks automatically after IdleUnhookMs once the cursor leaves the icon so gameplay
// never suffers permanent system-wide low-level mouse hook overhead.
internal sealed class TrayScrollHookPolicy
{
    public const long IdleUnhookMs = 2500;
    public const uint IdleCheckIntervalMs = 500;

    public bool Enabled { get; private set; }
    public bool HookActive { get; private set; }
    long lastHoverTick;
    long lastWheelTick;

    public bool SetEnabled(bool enabled)
    {
        Enabled = enabled;
        if (!enabled && HookActive)
        {
            HookActive = false;
            return true;
        }
        return false;
    }

    public bool OnTrayHover(long nowMs)
    {
        lastHoverTick = nowMs;
        if (!Enabled || HookActive) return false;
        HookActive = true;
        return true;
    }

    public void MarkHookInstallFailed() => HookActive = false;

    public void MarkUnhookRetryNeeded() => HookActive = true;

    public void OnTrayWheel(long nowMs) => lastWheelTick = nowMs;

    public bool ShouldUnhookOnIdleCheck(long nowMs, bool cursorInsideTrayRect)
    {
        if (!HookActive) return false;
        if (!Enabled)
        {
            HookActive = false;
            return true;
        }
        if (cursorInsideTrayRect)
        {
            lastHoverTick = nowMs;
            return false;
        }
        long lastActivity = Math.Max(lastHoverTick, lastWheelTick);
        if (nowMs - lastActivity >= IdleUnhookMs)
        {
            HookActive = false;
            return true;
        }
        return false;
    }

    public bool SuspendForHandoff()
    {
        if (!HookActive) return false;
        HookActive = false;
        return true;
    }

    public bool ResetForTaskbarRecreate()
    {
        if (!HookActive) return false;
        HookActive = false;
        return true;
    }
}

// Pure-Win32 tray icon, global hotkey, tray wheel scroll, and WM_DEVICECHANGE host.
// Owns its own lightweight hidden top-level Win32 window (ZERO WinUI / WinRT / D3D11 dependencies!),
// enabling Phase 3 zero-WinUI silent startup and flicker-free handoff into App on first UI open.
internal sealed class Shell : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct WinPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Notice
    {
        public int size;
        public nint hwnd;
        public uint id, flags, message;
        public nint icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string tip;
        public uint state, mask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string info;
        public uint version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string title;
        public uint infoFlags;
        public Guid guid;
        public nint balloon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NotifyIconIdentifier
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WinRect { public int Left, Top, Right, Bottom; }

    // MSLLHOOKSTRUCT layout (identical on x86/x64): int pt.x @0, int pt.y @4, DWORD mouseData @8.
    const int MsllOffsetX = 0;
    const int MsllOffsetY = 4;
    const int MsllOffsetMouseData = 8;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    delegate nint WndProcDelegate(nint hwnd, uint msg, nint w, nint l);
    delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    const int WhMouseLl = 14;
    const uint WmNull = 0x0000;
    const nint WmMouseWheel = 0x020A;
    const uint WmDeviceChange = 0x0219;
    const uint WmTimer = 0x0113;
    const uint WmHotKey = 0x0312;
    const uint WmTrayCallback = 0x8041;
    const uint WmTrayWheel = 0x8042;
    internal const uint WmAppWake = 0x8043;
    const uint WmDispatchAction = 0x8044;
    const uint DbtDevnodesChanged = 0x0007;
    const uint DbtDeviceArrival = 0x8000;
    const uint DbtDeviceRemoveComplete = 0x8004;
    const uint GaRoot = 2;
    const int WheelDetent = 120;
    const uint MsgfltAllow = 1;
    const nint HwndBroadcast = 0xFFFF;
    const uint AsfwAny = unchecked((uint)-1);
    const uint WsPopup = 0x80000000u;
    const uint WsExToolWindow = 0x00000080u;
    const nuint HostTimerId = 1;
    const nuint TrayHookIdleTimerId = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? moduleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassExW(in WndClassExW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint module, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll", SetLastError = true)] static extern nuint SetTimer(nint hwnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);
    [DllImport("user32.dll")] static extern bool KillTimer(nint hwnd, nuint uIDEvent);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint action, ref Notice data);
    [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out WinRect iconLocation);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint LoadImage(nint h, string path, int type, int x, int y, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string msg);
    [DllImport("user32.dll")] static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(nint h, uint flags, nuint id, string label);
    [DllImport("user32.dll")] static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] static extern bool EndMenu();
    [DllImport("user32.dll")] static extern bool GetCursorPos(out WinPoint point);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint hwnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int MessageBox(nint h, string text, string title, uint flags);
    [DllImport("user32.dll")] internal static extern bool ReleaseCapture();
    [DllImport("user32.dll")] internal static extern nint SendMessage(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll", SetLastError = true)] static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(WinPoint point);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool ChangeWindowMessageFilterEx(nint hwnd, uint message, uint action, nint pChangeFilterStruct);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint dwProcessId);

    public const string DesktopMutexName = @"Local\DualFusion.Desktop";
    public const string ElevatedMutexName = @"Local\DualFusion.Elevated";
    static string TakeoverPipeName => $"DualFusion.AdminTakeover.S{System.Diagnostics.Process.GetCurrentProcess().SessionId}";
    static readonly uint WakeMessage = RegisterWindowMessage("DualFusion.Wake");
    static readonly string HostClassName = "DualFusion.TrayHost." + Environment.ProcessId;
    static WndProcDelegate? activeWndProc;
    static Shell? activeInstance;
    static bool classRegistered;

    readonly WndProcDelegate wndProc;
    readonly LowLevelMouseProc mouseHookProc;
    readonly uint recreated = RegisterWindowMessage("TaskbarCreated");
    readonly bool testingMode;
    readonly object takeoverGate = new();
    volatile Action<int> dispatch;
    Func<Task<TakeoverDecision>>? takeoverHandler;
    TaskCompletionSource<Func<Task<TakeoverDecision>>?>? handoffRebindTcs;
    CancellationTokenSource? takeoverCts;
    Task? takeoverTask;
    long takeoverSeq;
    long committedTakeoverId;
    long handledTakeoverId;
    long lastWakeTick;
    readonly TrayTipSyncState tipSync = new();
    readonly TrayRecreatePolicy recreatePolicy = new();
    readonly TrayScrollHookPolicy trayScrollPolicy = new();
    Func<bool>? testingRestoreTrayOverride;
    Notice data;
    nint hostHwnd;
    nint mouseHookHandle;
    bool trayScrollRequested;
    bool trayScrollHandoffSuspended;
    bool trayHookTimerRunning;
    WinRect cachedTrayRect;
    nint cachedTrayRootHwnd;
    long lastTrayHoverTick;
    long lastRectRefreshTick;
    int trayWheelRemainder;
    long lastTrayWheelTick;
    volatile bool trayRectValid;
    volatile bool uiDegraded;
    volatile bool allowRestartUi = true;
    bool timerRunning;
    volatile bool disposed;

    public nint Hwnd => hostHwnd;
    public bool HasTray { get; private set; }
    public bool IsDisposed => disposed;
    public bool IsUiDegraded => uiDegraded;

    public void SetUiDegraded(bool degraded, bool canRestartUi = true)
    {
        uiDegraded = degraded;
        allowRestartUi = canRestartUi;
    }
    public event Action<int>? TrayScrolled;
    public event Action? DeviceChanged;
    public event Action<int>? AppWake;
    public event Action? TimerTick;
    public event Action<bool>? TrayAvailabilityChanged;

    readonly int[] ids = new int[Shortcut.Count];
    internal bool Bound(int slot) => ids[slot] != 0;

    internal bool Assign(int slot, Shortcut value, Action save)
    {
        int old = ids[slot], first = 1509 + 2 * slot;
        int next = old == first ? first + 1 : first;
        // Keep the previous registration until both Windows and the file accept the change.
        if (value == default) next = 0;
        else if (!testingMode && !Native.RegisterHotKey(data.hwnd, next, value.Modifiers | 0x4000, value.Key)) return false;
        try { save(); }
        catch
        {
            if (next != 0 && !testingMode) Native.UnregisterHotKey(data.hwnd, next);
            throw;
        }
        ids[slot] = next;
        if (old != 0 && !testingMode) Native.UnregisterHotKey(data.hwnd, old);
        return true;
    }

    static nint StaticWndProc(nint hwnd, uint msg, nint w, nint l)
    {
        var inst = activeInstance;
        if (inst != null && (inst.hostHwnd == hwnd || inst.hostHwnd == 0))
            return inst.Process(hwnd, msg, w, l);
        return DefWindowProcW(hwnd, msg, w, l);
    }

    public Shell(Action<int> action, bool testing = false)
    {
        testingMode = testing;
        dispatch = action;
        wndProc = StaticWndProc;
        mouseHookProc = MouseWheelHook;

        nint hMod = GetModuleHandleW(null);
        if (!classRegistered)
        {
            activeWndProc = wndProc;
            var wc = new WndClassExW
            {
                cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(activeWndProc),
                hInstance = hMod,
                lpszClassName = HostClassName
            };
            RegisterClassExW(in wc);
            classRegistered = true;
        }

        activeInstance = this;
        hostHwnd = CreateWindowExW(WsExToolWindow, HostClassName, "DualFusion", WsPopup, 0, 0, 0, 0, 0, 0, hMod, 0);
        if (hostHwnd == 0)
            throw new InvalidOperationException(L.T("托盘窗口初始化失败", "Failed to initialize tray window"));

        // Allow TaskbarCreated (Explorer restart) and single-instance wake messages across UIPI
        // when DualFusion is running elevated while Explorer or a duplicate launch is Medium integrity.
        if (recreated != 0) try { ChangeWindowMessageFilterEx(hostHwnd, recreated, MsgfltAllow, 0); } catch { }
        if (WakeMessage != 0) try { ChangeWindowMessageFilterEx(hostHwnd, WakeMessage, MsgfltAllow, 0); } catch { }

        int pixels = Math.Max(16, (int)Math.Round(16 * GetDpiForWindow(hostHwnd) / 96d));
        data = new()
        {
            size = Marshal.SizeOf<Notice>(),
            hwnd = hostHwnd,
            id = 1,
            flags = 7,
            message = WmTrayCallback,
            icon = LoadImage(0, Icon, 1, pixels, pixels, 0x10),
            tip = "DualFusion",
            info = "",
            title = ""
        };
        HasTray = Shell_NotifyIcon(0, ref data);
        tipSync.OnIconCreated(HasTray, data.tip);
        recreatePolicy.OnTrayState(HasTray, Environment.TickCount64);
    }

    public void RebindDispatch(Action<int> newDispatch) => dispatch = newDispatch;

    internal void BeginAdminTakeoverHandoff()
    {
        lock (takeoverGate)
        {
            if (disposed) return;
            takeoverHandler = null;
            handoffRebindTcs ??= new TaskCompletionSource<Func<Task<TakeoverDecision>>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal void EnsureTakeoverServerStarted()
    {
        lock (takeoverGate)
        {
            if (disposed || testingMode || VirtualSense.Elevated || takeoverCts != null) return;
            takeoverCts = new CancellationTokenSource();
            var token = takeoverCts.Token;
            takeoverTask = Task.Run(() => RunAdminTakeoverServerAsync(token));
        }
    }

    public void BindAdminTakeoverHandler(Func<Task<TakeoverDecision>>? handler)
    {
        TaskCompletionSource<Func<Task<TakeoverDecision>>?>? waiting = null;
        lock (takeoverGate)
        {
            if (disposed) return;
            takeoverHandler = handler;
            if (handler != null && handoffRebindTcs != null)
            {
                waiting = handoffRebindTcs;
                handoffRebindTcs = null;
            }
            if (!testingMode && !VirtualSense.Elevated && handler != null && takeoverCts == null)
            {
                takeoverCts = new CancellationTokenSource();
                var token = takeoverCts.Token;
                takeoverTask = Task.Run(() => RunAdminTakeoverServerAsync(token));
            }
        }
        waiting?.TrySetResult(handler);
    }

    internal async Task<TakeoverDecision> EvaluateTakeoverDecisionAsync(CancellationToken ct, int handoffWaitMs = 2000, int decisionTimeoutMs = 2000)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Func<Task<TakeoverDecision>>? handler;
            Task<Func<Task<TakeoverDecision>>?>? rebindTask;
            lock (takeoverGate)
            {
                if (disposed) return new(false, false);
                handler = takeoverHandler;
                rebindTask = handoffRebindTcs?.Task;
            }

            if (handler == null)
            {
                if (rebindTask == null) return new(false, false);
                using var handoffCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handoffCts.CancelAfter(handoffWaitMs);
                try { handler = await rebindTask.WaitAsync(handoffCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, false); }
                if (handler == null) return new(false, false);
            }

            Task<TakeoverDecision> handlerTask;
            try { handlerTask = handler(); }
            catch { return new(false, false); }

            TakeoverDecision decision;
            using var decisionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            decisionCts.CancelAfter(Math.Max(200, decisionTimeoutMs));
            try { decision = await handlerTask.WaitAsync(decisionCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // If the STA/UI thread resolves after our timeout, immediately roll back any reservation so the app cannot stay frozen.
                _ = handlerTask.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully)
                        try { t.Result.OnAborted?.Invoke(); } catch { }
                }, TaskScheduler.Default);
                return new(false, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return new(false, false); }

            if (decision.HandedOff) continue;
            return decision;
        }
        return new(false, false);
    }

    internal bool HasPendingCommittedTakeover
    {
        get
        {
            lock (takeoverGate)
                return committedTakeoverId != 0 && handledTakeoverId != committedTakeoverId;
        }
    }

    internal bool TryConsumeCommittedTakeover()
    {
        lock (takeoverGate)
        {
            if (committedTakeoverId == 0 || handledTakeoverId == committedTakeoverId)
                return false;
            handledTakeoverId = committedTakeoverId;
            return true;
        }
    }

    internal bool CommitAndPostTakeoverQuit()
    {
        lock (takeoverGate)
        {
            if (disposed) return false;
            committedTakeoverId = ++takeoverSeq;
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (PostDispatch(4)) return true;
            if (disposed || Volatile.Read(ref hostHwnd) == 0) return false;
            Thread.Sleep(25);
        }
        // Even if PostMessageW failed transiently, committedTakeoverId remains armed for the STA/UI timer fallback.
        return false;
    }

    internal static PipeSecurity CreateAdminOnlyPipeSecurity()
    {
        var ps = new PipeSecurity();
        // Kernel ACL gate: ONLY elevated tokens with enabled BuiltinAdministrators SID can connect (ReadWrite).
        // Standard UAC-filtered user tokens carry BuiltinAdministrators as deny-only and are rejected with ACCESS_DENIED.
        ps.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        return ps;
    }

    async Task RunAdminTakeoverServerAsync(CancellationToken ct)
    {
        int selfSession = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        string selfUserSid = "";
        try { using var me = WindowsIdentity.GetCurrent(); selfUserSid = me.User?.Value ?? ""; } catch { }
        string? selfPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfUserSid) || string.IsNullOrEmpty(selfPath)) return;

        while (!ct.IsCancellationRequested && !disposed)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    TakeoverPipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                    0,
                    0,
                    CreateAdminOnlyPipeSecurity());

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || disposed) break;

                // Authenticate OS-reported peer PID, session, executable image, user SID, and enabled Administrator group.
                bool authenticated = false;
                uint clientPid = 0;
                if (GetNamedPipeClientProcessId(server.SafePipeHandle, out clientPid) &&
                    IsSameBinaryPeer(unchecked((int)clientPid), Native.ImagePath(unchecked((int)clientPid)), selfPath))
                {
                    bool sameSession = false;
                    try
                    {
                        using var peerProc = System.Diagnostics.Process.GetProcessById(unchecked((int)clientPid));
                        sameSession = peerProc.SessionId == selfSession;
                    }
                    catch { sameSession = false; }

                    bool sameUserAndAdmin = false;
                    if (sameSession)
                    {
                        try
                        {
                            server.RunAsClient(() =>
                            {
                                using var id = WindowsIdentity.GetCurrent();
                                sameUserAndAdmin =
                                    string.Equals(id.User?.Value, selfUserSid, StringComparison.OrdinalIgnoreCase) &&
                                    new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                            });
                        }
                        catch { sameUserAndAdmin = false; }
                    }
                    authenticated = sameSession && sameUserAndAdmin;
                }

                using var reader = new StreamReader(server, Encoding.UTF8, false, 128, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 128, leaveOpen: true) { AutoFlush = true };

                if (!authenticated)
                {
                    try { await writer.WriteLineAsync("DENY").ConfigureAwait(false); } catch { }
                    continue;
                }

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(1200);
                string? req = null;
                try { req = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false); } catch { }
                if (!string.Equals(req, "TAKEOVER", StringComparison.Ordinal))
                {
                    try { await writer.WriteLineAsync("DENY").ConfigureAwait(false); } catch { }
                    continue;
                }

                if (!server.IsConnected) continue;

                var decision = await EvaluateTakeoverDecisionAsync(ct).ConfigureAwait(false);
                if (!decision.Accepted)
                {
                    if (server.IsConnected)
                        try { await writer.WriteLineAsync("BUSY").ConfigureAwait(false); } catch { }
                    continue;
                }

                if (!server.IsConnected)
                {
                    decision.OnAborted?.Invoke();
                    continue;
                }

                Log.Write($"已验证同程序管理员实例 (pid={clientPid})，正在交接退出");
                try
                {
                    using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    ackCts.CancelAfter(1000);
                    await writer.WriteLineAsync((decision.Paused ? "ACK:1" : "ACK:0").AsMemory(), ackCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Single client ACK write timed out — abort reservation and keep the pipe server alive for future launches.
                    try { decision.OnAborted?.Invoke(); } catch { }
                    continue;
                }
                catch
                {
                    try { decision.OnAborted?.Invoke(); } catch { }
                    throw;
                }
                // Record committed takeover before waking STA so even a dropped PostMessageW/TryEnqueue
                // is guaranteed to execute quit once via the STA/UI timer fallback.
                if (!CommitAndPostTakeoverQuit())
                    Log.Write("管理员交接 PostDispatch(4) 未立即送达，已启用定时兜底退出");
                break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                Log.Write("管理员交接管道初始化被拒绝（已安全关闭自动交接）：" + ex.Message);
                break;
            }
            catch (IOException)
            {
                try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { break; }
            }
            catch (Exception ex)
            {
                Log.Write("管理员交接服务异常：" + ex.Message);
                try { await Task.Delay(300, ct).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                try { server?.Dispose(); } catch { }
            }
        }
    }

    internal bool TryPostAppWake(int code = 0)
    {
        nint hwnd = Volatile.Read(ref hostHwnd);
        return !disposed && hwnd != 0 && PostMessageW(hwnd, WmAppWake, code, 0);
    }

    public void PostAppWake(int code = 0) => TryPostAppWake(code);

    internal bool PostNullWake()
    {
        nint hwnd = Volatile.Read(ref hostHwnd);
        return !disposed && hwnd != 0 && PostMessageW(hwnd, WmNull, 0, 0);
    }

    internal static void DismissPopupMenu() => EndMenu();

    internal bool PostDispatch(int id)
    {
        nint hwnd = Volatile.Read(ref hostHwnd);
        return !disposed && hwnd != 0 && PostMessageW(hwnd, WmDispatchAction, id, 0);
    }

    public void StartTimer(uint intervalMs)
    {
        if (disposed || hostHwnd == 0) return;
        SetTimer(hostHwnd, HostTimerId, Math.Max(50u, intervalMs), 0);
        timerRunning = true;
    }

    public void StopTimer()
    {
        if (!timerRunning || hostHwnd == 0) return;
        KillTimer(hostHwnd, HostTimerId);
        timerRunning = false;
    }

    // Safe non-blocking foreground activation (NEVER uses AttachThreadInput across arbitrary processes,
    // avoiding Raymond Chen's hung-foreground-queue deadlock on the WinUI thread).
    internal static bool BringToForegroundSafe(nint hwnd)
    {
        if (hwnd == 0) return false;
        BringWindowToTop(hwnd);
        return SetForegroundWindow(hwnd);
    }

    internal static string GetWindowClassName(nint hwnd)
    {
        if (hwnd == 0) return "";
        try
        {
            var sb = new StringBuilder(128);
            int len = GetClassNameW(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : "";
        }
        catch { return ""; }
    }

    public static bool IsExistingInstanceElevated()
    {
        try
        {
            if (Mutex.TryOpenExisting(ElevatedMutexName, out var m))
            {
                m.Dispose();
                return true;
            }
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Shared atomic single-instance acquisition used by both HeadlessHost and App:
    // - ALWAYS disposes any non-owner mutex handle immediately (never keeps a duplicate handle alive across wait).
    // - When an elevated interactive launch collides with a running standard instance, performs an authenticated
    //   named-pipe handshake (kernel Admin-only DACL + PID/image/session/SID check) and waits for acknowledged exit
    //   before atomically acquiring DesktopMutex.
    public static SingleInstanceLease TryAcquireSingleInstance(bool allowTakeover, int takeoverTimeoutMs = 4500, bool bypassHandoffLock = false)
    {
        static bool TryCreateOwned(out Mutex? desktop, out Mutex? elevated)
        {
            desktop = null;
            elevated = null;
            bool owner = false;
            try
            {
                desktop = new Mutex(true, DesktopMutexName, out owner);
            }
            catch (UnauthorizedAccessException)
            {
                owner = false;
            }
            if (!owner || desktop == null)
            {
                try { desktop?.Dispose(); } catch { }
                desktop = null;
                return false;
            }
            if (VirtualSense.Elevated)
            {
                try
                {
                    var elev = new Mutex(true, ElevatedMutexName, out bool elevOwner);
                    if (elevOwner) elevated = elev;
                    else elev.Dispose();
                }
                catch { }
            }
            return true;
        }

        // Serialize non-handoff launches against any in-flight --reclaim-headless / --recover-ui child so
        // ordinary launches cannot steal DesktopMutex between parent release and child acquisition.
        // Fails closed if HandoffLock cannot be acquired; only a verified child already holding HandoffLock
        // passes bypassHandoffLock=true. Always releases HandoffLock before any pipe I/O.
        bool TryCreateOwnedSerialized(int lockTimeoutMs, out Mutex? desktop, out Mutex? elevated)
        {
            desktop = null;
            elevated = null;
            if (bypassHandoffLock)
                return TryCreateOwned(out desktop, out elevated);
            Mutex? d = null, e = null;
            bool acquired = CoreRuntime.TryWithHandoffLock(lockTimeoutMs, () => TryCreateOwned(out d, out e));
            if (!acquired) return false;
            desktop = d;
            elevated = e;
            return true;
        }

        if (TryCreateOwnedSerialized(16_000, out var desk, out var elev))
            return new SingleInstanceLease(true, desk, elev, TookOverFromStandard: false, InheritedPaused: false);

        if (!allowTakeover || !VirtualSense.Elevated || IsExistingInstanceElevated())
            return new SingleInstanceLease(false, null, null, TookOverFromStandard: false, InheritedPaused: false);

        long deadline = Environment.TickCount64 + Math.Clamp(takeoverTimeoutMs, 1000, 10000);
        bool acked = false;
        bool inheritedPaused = false;

        // Retry connecting briefly in case the standard instance is still binding its pipe server or finishing headless->UI handoff.
        long connectDeadline = Math.Min(deadline, Environment.TickCount64 + 1400);
        while (Environment.TickCount64 < connectDeadline && !acked)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", TakeoverPipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
                int remain = (int)Math.Max(150, connectDeadline - Environment.TickCount64);
                client.Connect(Math.Min(remain, 400));
                using var writer = new StreamWriter(client, new UTF8Encoding(false), 128, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, Encoding.UTF8, false, 128, leaveOpen: true);
                writer.WriteLine("TAKEOVER");
                var readTask = reader.ReadLineAsync();
                int waitMs = (int)Math.Max(200, deadline - Environment.TickCount64);
                if (readTask.Wait(waitMs))
                {
                    string? reply = readTask.Result;
                    if (reply == "ACK:0" || reply == "ACK:1")
                    {
                        acked = true;
                        inheritedPaused = reply == "ACK:1";
                        break;
                    }
                    // Explicit BUSY or DENY: do not retry or force shutdown.
                    return new SingleInstanceLease(false, null, null, TookOverFromStandard: false, InheritedPaused: false);
                }
                // Requester timed out waiting for ACK: disconnect immediately and abort takeover.
                return new SingleInstanceLease(false, null, null, TookOverFromStandard: false, InheritedPaused: false);
            }
            catch (TimeoutException)
            {
                Thread.Sleep(70);
            }
            catch (IOException)
            {
                Thread.Sleep(70);
            }
            catch
            {
                return new SingleInstanceLease(false, null, null, TookOverFromStandard: false, InheritedPaused: false);
            }
        }

        if (!acked)
            return new SingleInstanceLease(false, null, null, TookOverFromStandard: false, InheritedPaused: false);

        // Standard instance acknowledged shutdown; grant a dedicated post-ACK exit window (covering Engine.Dispose)
        // so slow handoff/decision latency never starves DesktopMutex acquisition after ACK.
        long postAckDeadline = Math.Max(deadline, Environment.TickCount64 + 3500);
        while (Environment.TickCount64 < postAckDeadline)
        {
            int lockBudget = (int)Math.Clamp(postAckDeadline - Environment.TickCount64, 50, 1000);
            if (TryCreateOwnedSerialized(lockBudget, out var postDesk, out var postElev))
                return new SingleInstanceLease(true, postDesk, postElev, TookOverFromStandard: true, InheritedPaused: inheritedPaused);
            Thread.Sleep(50);
        }
        return new SingleInstanceLease(false, null, null, TookOverFromStandard: false, InheritedPaused: false);
    }

    internal static bool IsSameBinaryPeer(int senderPid, string? senderPath, string? selfPath) =>
        senderPid > 0 &&
        senderPid != Environment.ProcessId &&
        !string.IsNullOrEmpty(senderPath) &&
        !string.IsNullOrEmpty(selfPath) &&
        string.Equals(senderPath, selfPath, StringComparison.OrdinalIgnoreCase);

    public static void WakeExisting()
    {
        if (WakeMessage == 0) return;
        try { AllowSetForegroundWindow(AsfwAny); } catch { }
        try
        {
            if (PostMessageW(HwndBroadcast, WakeMessage, 0, 0))
                Thread.Sleep(40);
        }
        catch { }
    }

    // Win32 PtInRect semantics: Left/Top inclusive, Right/Bottom exclusive.
    internal static bool PointInWinRect(int x, int y, int left, int top, int right, int bottom) =>
        x >= left && x < right && y >= top && y < bottom;

    internal static bool ComputeEffectiveTrayScrollEnabled(
        bool requested, bool handoffSuspended, bool testingMode, bool hasTray, bool disposed) =>
        requested && !handoffSuspended && !testingMode && hasTray && !disposed;

    public void SetTrayScrollEnabled(bool enabled)
    {
        trayScrollRequested = enabled;
        ApplyEffectiveTrayScrollPolicy();
    }

    void ApplyEffectiveTrayScrollPolicy()
    {
        bool effective = ComputeEffectiveTrayScrollEnabled(trayScrollRequested, trayScrollHandoffSuspended, testingMode, HasTray, disposed);
        if (trayScrollPolicy.SetEnabled(effective) || (!effective && (mouseHookHandle != 0 || trayHookTimerRunning)))
            UnhookTrayScroll();
    }

    // Explicitly unhooks any active WH_MOUSE_LL hook, stops its idle timer, and blocks premature re-arming
    // during the Headless -> WinUI handoff gap while preserving trayScrollRequested.
    internal void SuspendTrayScrollForHandoff()
    {
        trayScrollHandoffSuspended = true;
        trayScrollPolicy.SuspendForHandoff();
        ApplyEffectiveTrayScrollPolicy();
    }

    internal static bool IsTrayHostWindowClass(string? className) =>
        !string.IsNullOrEmpty(className) && (
            className.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("NotifyIconOverflowWindow", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("TopLevelWindowForOverflowXamlIsland", StringComparison.OrdinalIgnoreCase));

    internal static bool ShouldRearmAfterHandoff(bool cursorInsideTrayRect, nint rootHwnd, string? rootClassName) =>
        cursorInsideTrayRect && rootHwnd != 0 && IsTrayHostWindowClass(rootClassName);

    static string ReadWindowClassName(nint hwnd)
    {
        if (hwnd == 0) return "";
        var sb = new StringBuilder(128);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    // Called once WinUI's DispatcherQueue message pump and TrayScrolled subscription are live.
    // Re-enables tray scroll policy and actively re-arms the hook ONLY if the stationary pointer is
    // inside the tray icon rect AND the root window under the cursor is a real taskbar/overflow host.
    internal void ResumeTrayScrollAfterHandoff()
    {
        if (!trayScrollHandoffSuspended) return;
        trayScrollHandoffSuspended = false;
        ApplyEffectiveTrayScrollPolicy();
        if (!trayScrollPolicy.Enabled || testingMode || !HasTray || disposed) return;
        long now = Environment.TickCount64;
        // Refresh rect WITHOUT adopting the cursor's window as cachedTrayRootHwnd (fromHover: false),
        // then independently verify the Win32 class name so an occluding fullscreen game never arms the hook.
        RefreshTrayRectOnHover(now, fromHover: false);
        if (!trayRectValid) return;
        bool cursorInside = GetCursorPos(out var cur) &&
            PointInWinRect(cur.X, cur.Y, cachedTrayRect.Left, cachedTrayRect.Top, cachedTrayRect.Right, cachedTrayRect.Bottom);
        nint under = cursorInside ? WindowFromPoint(cur) : 0;
        nint root = under != 0 ? GetAncestor(under, GaRoot) : 0;
        string rootClass = root != 0 ? ReadWindowClassName(root) : "";
        if (ShouldRearmAfterHandoff(cursorInside, root, rootClass))
        {
            cachedTrayRootHwnd = root;
            lastTrayHoverTick = now;
            EnsureTrayScrollHookArmed(now);
        }
        else
        {
            ClearCachedTrayGeometry();
        }
    }

    void ClearCachedTrayGeometry()
    {
        trayRectValid = false;
        cachedTrayRect = default;
        cachedTrayRootHwnd = 0;
    }

    bool TryUnhookMouseHook()
    {
        nint h = mouseHookHandle;
        if (h == 0) return true;
        if (UnhookWindowsHookEx(h))
        {
            mouseHookHandle = 0;
            return true;
        }
        // ERROR_INVALID_HOOK_HANDLE (1404): Windows already removed the hook.
        const int ErrorInvalidHookHandle = 1404;
        if (Marshal.GetLastWin32Error() == ErrorInvalidHookHandle)
        {
            mouseHookHandle = 0;
            return true;
        }
        return false;
    }

    void EnsureTrayScrollHookArmed(long now)
    {
        if (trayScrollHandoffSuspended || !trayScrollPolicy.Enabled || testingMode || !HasTray || disposed) return;
        RefreshTrayRectOnHover(now, fromHover: true);
        if (!trayRectValid) return;
        if (!trayScrollPolicy.OnTrayHover(now)) return;
        nint hwnd = Volatile.Read(ref hostHwnd);
        if (hwnd == 0)
        {
            trayScrollPolicy.MarkHookInstallFailed();
            return;
        }
        // Acquire idle-unhook timer FIRST before installing WH_MOUSE_LL so SetTimer failure can NEVER
        // leave a global mouse hook stranded without its timer; rollback KillTimer if SetWindowsHookExW fails.
        bool timerCreatedNow = false;
        if (!trayHookTimerRunning)
        {
            if (SetTimer(hwnd, TrayHookIdleTimerId, TrayScrollHookPolicy.IdleCheckIntervalMs, 0) == 0)
            {
                trayScrollPolicy.MarkHookInstallFailed();
                return;
            }
            trayHookTimerRunning = true;
            timerCreatedNow = true;
        }
        if (mouseHookHandle == 0)
        {
            mouseHookHandle = SetWindowsHookExW(WhMouseLl, mouseHookProc, 0, 0);
            if (mouseHookHandle == 0)
            {
                if (timerCreatedNow)
                {
                    KillTimer(hwnd, TrayHookIdleTimerId);
                    trayHookTimerRunning = false;
                }
                trayScrollPolicy.MarkHookInstallFailed();
            }
        }
    }

    void UnhookTrayScroll()
    {
        bool unhooked = TryUnhookMouseHook();
        if (unhooked || disposed)
        {
            if (trayHookTimerRunning)
            {
                nint hwnd = Volatile.Read(ref hostHwnd);
                if (hwnd != 0) KillTimer(hwnd, TrayHookIdleTimerId);
                trayHookTimerRunning = false;
            }
        }
        else
        {
            // Keep policy/timer alive so the next idle tick retries UnhookWindowsHookEx instead of losing the handle.
            trayScrollPolicy.MarkUnhookRetryNeeded();
        }
        ClearCachedTrayGeometry();
        trayWheelRemainder = 0;
    }

    void RefreshTrayRectOnHover(long now, bool fromHover)
    {
        if (fromHover) lastTrayHoverTick = now;
        long minInterval = fromHover ? 220 : 1500;
        if (now - lastRectRefreshTick < minInterval && trayRectValid) return;
        lastRectRefreshTick = now;
        var id = new NotifyIconIdentifier
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            hWnd = data.hwnd,
            uID = data.id,
            guidItem = Guid.Empty
        };
        if (Shell_NotifyIconGetRect(ref id, out var rect) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            cachedTrayRect = rect;
            if (fromHover && GetCursorPos(out var cur) && PointInWinRect(cur.X, cur.Y, rect.Left, rect.Top, rect.Right, rect.Bottom))
            {
                nint under = WindowFromPoint(cur);
                cachedTrayRootHwnd = under != 0 ? GetAncestor(under, GaRoot) : 0;
            }
            trayRectValid = true;
        }
        else
        {
            ClearCachedTrayGeometry();
        }
    }

    bool IsCursorOverActiveTrayIcon(long now)
    {
        if (!trayRectValid || !HasTray) return false;
        // If no real WM_MOUSEMOVE tray hover arrived recently, refresh the tray icon rect at low frequency
        // on the STA timer (never in WH_MOUSE_LL) so auto-hidden taskbar / closed overflow flyout stops renewing.
        if (now - lastTrayHoverTick >= 1500 && now - lastRectRefreshTick >= 1500)
        {
            RefreshTrayRectOnHover(now, fromHover: false);
            if (!trayRectValid) return false;
        }
        if (!GetCursorPos(out var cur)) return false;
        var r = cachedTrayRect;
        if (!PointInWinRect(cur.X, cur.Y, r.Left, r.Top, r.Right, r.Bottom))
            return false;
        nint under = WindowFromPoint(cur);
        nint root = under != 0 ? GetAncestor(under, GaRoot) : 0;
        if (cachedTrayRootHwnd != 0)
            return root != 0 && root == cachedTrayRootHwnd;
        return now - lastTrayHoverTick <= TrayScrollHookPolicy.IdleUnhookMs;
    }

    // Zero-alloc on-demand low-level mouse wheel hook: ONLY armed while hovering over the tray icon
    // and auto-unhooked once cursor leaves, preventing permanent global WH_MOUSE_LL overhead during gameplay.
    nint MouseWheelHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && wParam == WmMouseWheel && lParam != 0 && trayRectValid)
        {
            int ptX = Marshal.ReadInt32(lParam, MsllOffsetX);
            int ptY = Marshal.ReadInt32(lParam, MsllOffsetY);
            var r = cachedTrayRect;
            if (PointInWinRect(ptX, ptY, r.Left, r.Top, r.Right, r.Bottom))
            {
                var pt = new WinPoint { X = ptX, Y = ptY };
                nint under = WindowFromPoint(pt);
                nint root = under != 0 ? GetAncestor(under, GaRoot) : 0;
                bool sameTaskbar = cachedTrayRootHwnd != 0 && root == cachedTrayRootHwnd;
                bool freshHover = Environment.TickCount64 - lastTrayHoverTick <= 8000;
                if (sameTaskbar || (cachedTrayRootHwnd == 0 && freshHover))
                {
                    uint mouseData = unchecked((uint)Marshal.ReadInt32(lParam, MsllOffsetMouseData));
                    short delta = unchecked((short)((mouseData >> 16) & 0xFFFF));
                    if (delta != 0)
                    {
                        PostMessageW(data.hwnd, WmTrayWheel, (nint)delta, 0);
                        return 1;
                    }
                }
            }
        }
        return CallNextHookEx(mouseHookHandle, nCode, wParam, lParam);
    }

    public static string Icon => Path.Combine(AppContext.BaseDirectory, "controller.ico");

    public void Notify(string text) => Notify(L.T("DualFusion · 更新", "DualFusion · Update"), text);

    public void Notify(string title, string text)
    {
        if (!HasTray || testingMode) return;
        var notice = data;
        notice.flags = 0x10;
        notice.title = title.Length <= 63 ? title : title[..63];
        notice.info = text.Length <= 255 ? text : text[..255];
        notice.infoFlags = 1;
        Shell_NotifyIcon(1, ref notice);
    }

    string? trayState;
    string? desiredTrayState;
    int trayPixels;

    nint LoadTrayIconHandle(string? state, int pixels)
    {
        nint icon = 0;
        if (!string.IsNullOrEmpty(state))
        {
            string path = Path.Combine(AppContext.BaseDirectory, "tray", state + ".ico");
            icon = LoadImage(0, path, 1, pixels, pixels, 0x10);
        }
        if (icon == 0) icon = LoadImage(0, Icon, 1, pixels, pixels, 0x10);
        return icon;
    }

    bool AddTrayIconCore(bool isRetry, bool previousHasTray)
    {
        if (disposed || testingMode) return !disposed && HasTray;
        int pixels = Math.Max(16, (int)Math.Round(16 * GetDpiForWindow(data.hwnd) / 96d));
        string? targetState = desiredTrayState ?? trayState;
        nint freshIcon = 0;
        if (data.icon == 0 || trayState != targetState || trayPixels != pixels)
            freshIcon = LoadTrayIconHandle(targetState, pixels);
        nint prevIcon = data.icon;
        if (freshIcon != 0) data.icon = freshIcon;
        data.tip = tipSync.PendingTip;
        if (!Shell_NotifyIcon(0, ref data))
        {
            if (freshIcon != 0)
            {
                data.icon = prevIcon;
                DestroyIcon(freshIcon);
            }
            return false;
        }
        if (freshIcon != 0)
        {
            trayState = targetState;
            trayPixels = pixels;
            if (prevIcon != 0 && prevIcon != freshIcon) DestroyIcon(prevIcon);
        }
        HasTray = true;
        ClearCachedTrayGeometry();
        tipSync.OnTaskbarRecreated(true);
        if (tipSync.NeedsApply) tipSync.RetryPending(true, SendTipToShell);
        ApplyEffectiveTrayScrollPolicy();
        if (isRetry || !previousHasTray) Log.Write("托盘图标已重建恢复");
        if (!previousHasTray) TrayAvailabilityChanged?.Invoke(true);
        return true;
    }

    public bool EnsureTrayIcon()
    {
        if (disposed) return false;
        if (HasTray || testingMode) return HasTray;
        long now = Environment.TickCount64;
        if (!recreatePolicy.ShouldRetryNow(HasTray, now)) return false;
        bool ok = AddTrayIconCore(isRetry: true, previousHasTray: false);
        recreatePolicy.RecordAttemptResult(ok, now);
        return ok;
    }

    public bool TryRestoreTrayIcon()
    {
        if (disposed) return false;
        if (HasTray) return true;
        if (testingMode)
        {
            bool restored = testingRestoreTrayOverride?.Invoke() == true;
            if (restored)
            {
                HasTray = true;
                ApplyEffectiveTrayScrollPolicy();
                TrayAvailabilityChanged?.Invoke(true);
            }
            return restored;
        }
        long now = Environment.TickCount64;
        bool ok = AddTrayIconCore(isRetry: true, previousHasTray: false);
        if (ok) recreatePolicy.RecordAttemptResult(true, now);
        else if (!recreatePolicy.IsRetryArmed) recreatePolicy.OnTaskbarCreatedFailed(now);
        return ok;
    }

    internal void OverrideHasTrayForTesting(bool hasTray, Func<bool>? restoreOverride = null)
    {
        if (!testingMode || disposed) return;
        testingRestoreTrayOverride = restoreOverride;
        bool changed = HasTray != hasTray;
        HasTray = hasTray;
        ApplyEffectiveTrayScrollPolicy();
        if (changed) TrayAvailabilityChanged?.Invoke(hasTray);
    }

    internal void SetHasTrayRawForTesting(bool hasTray, Func<bool>? restoreOverride = null)
    {
        if (!testingMode || disposed) return;
        testingRestoreTrayOverride = restoreOverride;
        HasTray = hasTray;
        ApplyEffectiveTrayScrollPolicy();
    }

    public void SetTrayIcon(string state)
    {
        desiredTrayState = state;
        if (!HasTray || testingMode || disposed) return;
        int pixels = Math.Max(16, (int)Math.Round(16 * GetDpiForWindow(data.hwnd) / 96d));
        if (trayState == state && trayPixels == pixels) return;
        nint icon = LoadTrayIconHandle(state, pixels);
        if (icon == 0) return;
        var update = data;
        update.flags = 2; // NIF_ICON
        update.icon = icon;
        if (!Shell_NotifyIcon(1, ref update))
        {
            DestroyIcon(icon);
            return;
        }
        nint previous = data.icon;
        data.icon = icon;
        trayState = state;
        trayPixels = pixels;
        if (previous != 0) DestroyIcon(previous);
    }

    bool SendTipToShell(string normalizedTip)
    {
        var update = data;
        update.flags = 4; // NIF_TIP
        update.tip = normalizedTip;
        if (!Shell_NotifyIcon(1, ref update)) return false;
        data.tip = normalizedTip;
        return true;
    }

    public bool NeedsTipApply => tipSync.NeedsApply;

    public bool Tip(string text)
    {
        bool ok = tipSync.Apply(text, HasTray, SendTipToShell);
        data.tip = tipSync.PendingTip;
        return ok;
    }

    nint Process(nint h, uint msg, nint w, nint l)
    {
        if (recreated != 0 && msg == recreated && !disposed)
        {
            if (testingMode)
            {
                ClearCachedTrayGeometry();
            }
            else
            {
                bool wasTray = HasTray;
                HasTray = false;
                if (trayScrollPolicy.ResetForTaskbarRecreate() || mouseHookHandle != 0 || trayHookTimerRunning)
                    UnhookTrayScroll();
                else
                    ClearCachedTrayGeometry();
                long now = Environment.TickCount64;
                bool ok = AddTrayIconCore(isRetry: false, previousHasTray: wasTray);
                if (ok)
                {
                    recreatePolicy.OnTrayState(true, now);
                }
                else
                {
                    tipSync.OnTaskbarRecreated(false);
                    ApplyEffectiveTrayScrollPolicy();
                    recreatePolicy.OnTaskbarCreatedFailed(now);
                    if (wasTray)
                    {
                        Log.Write("TaskbarCreated 重建托盘图标失败，将自动重试");
                        TrayAvailabilityChanged?.Invoke(false);
                    }
                }
            }
        }
        if (msg == WmDeviceChange)
        {
            uint ev = unchecked((uint)w);
            if (ev is DbtDevnodesChanged or DbtDeviceArrival or DbtDeviceRemoveComplete)
                DeviceChanged?.Invoke();
            return 1;
        }
        if (msg == WmTimer && (nuint)w == HostTimerId)
        {
            TimerTick?.Invoke();
            return 0;
        }
        if (msg == WmTimer && (nuint)w == TrayHookIdleTimerId)
        {
            long now = Environment.TickCount64;
            bool cursorInside = IsCursorOverActiveTrayIcon(now);
            if (trayScrollPolicy.ShouldUnhookOnIdleCheck(now, cursorInside))
                UnhookTrayScroll();
            return 0;
        }
        if (msg == WmAppWake)
        {
            AppWake?.Invoke(unchecked((int)w));
            return 0;
        }
        if (msg == WmDispatchAction)
        {
            if (disposed) return 0;
            int action = unchecked((int)w);
            // Only honor committed takeover quit messages (or direct testingMode probes);
            // ignore arbitrary or stale external WmDispatchAction messages.
            if (action == 4 && (HasPendingCommittedTakeover || testingMode))
            {
                EndMenu();
                dispatch(4);
            }
            return 0;
        }
        if (WakeMessage != 0 && msg == WakeMessage)
        {
            long now = Environment.TickCount64;
            if (now - lastWakeTick >= 150)
            {
                lastWakeTick = now;
                dispatch(1);
            }
            return 0;
        }
        if (msg == WmTrayWheel)
        {
            int delta = unchecked((int)w);
            if (delta != 0)
            {
                long now = Environment.TickCount64;
                trayScrollPolicy.OnTrayWheel(now);
                if (now - lastTrayWheelTick > 250 || (trayWheelRemainder != 0 && Math.Sign(trayWheelRemainder) != Math.Sign(delta)))
                    trayWheelRemainder = 0;
                lastTrayWheelTick = now;
                trayWheelRemainder += delta;
                int detents = trayWheelRemainder / WheelDetent;
                if (detents != 0)
                {
                    trayWheelRemainder -= detents * WheelDetent;
                    TrayScrolled?.Invoke(-detents);
                }
            }
            return 0;
        }
        if (msg == WmHotKey && w != 0)
        {
            int slot = Array.IndexOf(ids, (int)w);
            if (slot >= 0) { dispatch(slot switch { 0 => 3, 1 => 1, 2 => 2, 3 => 5, 4 => 6, _ => 5 }); return 0; }
        }
        if (msg == data.message && w == 1)
        {
            if (l == 0x200)
            {
                if (tipSync.NeedsApply) tipSync.RetryPending(HasTray, SendTipToShell);
                if (trayScrollPolicy.Enabled) EnsureTrayScrollHookArmed(Environment.TickCount64);
            }
            if (l == 0x202) dispatch(0);
            if (l == 0x208) dispatch(3);
            if (l == 0x205)
            {
                var menu = CreatePopupMenu();
                try
                {
                    if (uiDegraded && allowRestartUi)
                    {
                        AppendMenu(menu, 0, 7, L.T("重启界面（恢复假死）", "Restart UI (Recover)"));
                        AppendMenu(menu, 0x800, 0, "");
                    }
                    AppendMenu(menu, 0, 1, L.T("打开主面板", "Open Panel"));
                    AppendMenu(menu, 0, 6, L.T("轮盘浮窗", "Radial Menu"));
                    AppendMenu(menu, 0, 2, L.T("软件设置", "Settings"));
                    AppendMenu(menu, 0, 3, L.T("暂停 / 恢复", "Pause / Resume"));
                    AppendMenu(menu, 0x800, 0, "");
                    AppendMenu(menu, 0, 4, L.T("退出", "Exit"));
                    GetCursorPos(out var point);
                    SetForegroundWindow(h);
                    var command = TrackPopupMenu(menu, 0x102, point.X, point.Y, 0, h, 0);
                    // MSDN Q135788: post WM_NULL after TrackPopupMenu on a hidden tray window so
                    // subsequent right-clicks and click-away dismissals always behave reliably.
                    PostMessageW(h, WmNull, 0, 0);
                    if (command != 0) dispatch((int)command);
                }
                finally { DestroyMenu(menu); }
            }
            return 0;
        }
        return DefWindowProcW(h, msg, w, l);
    }

    public void Dispose()
    {
        TaskCompletionSource<Func<Task<TakeoverDecision>>?>? waiting;
        CancellationTokenSource? cts;
        Task? task;
        lock (takeoverGate)
        {
            if (disposed) return;
            disposed = true;
            takeoverHandler = null;
            waiting = handoffRebindTcs;
            handoffRebindTcs = null;
            cts = takeoverCts;
            takeoverCts = null;
            task = takeoverTask;
            takeoverTask = null;
        }
        waiting?.TrySetResult(null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (task != null)
            {
                try { task.Wait(300); } catch { }
                if (task.IsCompleted) { try { cts.Dispose(); } catch { } }
                else _ = task.ContinueWith(_ => { try { cts.Dispose(); } catch { } }, TaskScheduler.Default);
            }
            else
            {
                try { cts.Dispose(); } catch { }
            }
        }
        StopTimer();
        SetTrayScrollEnabled(false);
        foreach (int id in ids) if (id != 0 && !testingMode) Native.UnregisterHotKey(data.hwnd, id);
        if (HasTray)
        {
            Shell_NotifyIcon(2, ref data);
            HasTray = false;
        }
        if (data.icon != 0) { DestroyIcon(data.icon); data.icon = 0; }
        nint hwnd = Volatile.Read(ref hostHwnd);
        if (hwnd != 0)
        {
            Volatile.Write(ref hostHwnd, 0);
            DestroyWindow(hwnd);
        }
        if (ReferenceEquals(activeInstance, this)) activeInstance = null;
    }
}
