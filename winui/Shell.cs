using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DualFusion;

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

    [StructLayout(LayoutKind.Sequential)]
    struct MsllHookStruct
    {
        public WinPoint pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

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
    const nint WmMouseWheel = 0x020A;
    const uint WmDeviceChange = 0x0219;
    const uint WmTimer = 0x0113;
    const uint WmHotKey = 0x0312;
    const uint WmTrayCallback = 0x8041;
    const uint WmTrayWheel = 0x8042;
    const uint WmAppWake = 0x8043;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandleW(string? moduleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassExW(in WndClassExW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint module, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] static extern nuint SetTimer(nint hwnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);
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
    [DllImport("user32.dll")] static extern bool GetCursorPos(out WinPoint point);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int MessageBox(nint h, string text, string title, uint flags);
    [DllImport("user32.dll")] internal static extern bool ReleaseCapture();
    [DllImport("user32.dll")] internal static extern nint SendMessage(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint h, uint msg, nint w, nint l);
    [DllImport("user32.dll")] static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(WinPoint point);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool ChangeWindowMessageFilterEx(nint hwnd, uint message, uint action, nint pChangeFilterStruct);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint dwProcessId);

    static readonly uint WakeMessage = RegisterWindowMessage("DualFusion.Wake");
    static readonly string HostClassName = "DualFusion.TrayHost." + Environment.ProcessId;
    static WndProcDelegate? activeWndProc;
    static Shell? activeInstance;
    static bool classRegistered;

    readonly WndProcDelegate wndProc;
    readonly LowLevelMouseProc mouseHookProc;
    readonly uint recreated = RegisterWindowMessage("TaskbarCreated");
    readonly bool testingMode;
    Action<int> dispatch;
    long lastWakeTick;
    Notice data;
    nint hostHwnd;
    nint mouseHookHandle;
    WinRect cachedTrayRect;
    nint cachedTrayRootHwnd;
    long lastTrayHoverTick;
    long lastRectRefreshTick;
    int trayWheelRemainder;
    long lastTrayWheelTick;
    volatile bool trayRectValid;
    bool timerRunning;
    bool disposed;

    public nint Hwnd => hostHwnd;
    public bool HasTray { get; private set; }
    public event Action<int>? TrayScrolled;
    public event Action? DeviceChanged;
    public event Action<int>? AppWake;
    public event Action? TimerTick;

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
    }

    public void RebindDispatch(Action<int> newDispatch) => dispatch = newDispatch;

    public void PostAppWake(int code = 0)
    {
        if (!disposed && hostHwnd != 0)
            PostMessageW(hostHwnd, WmAppWake, code, 0);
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

    public static void WakeExisting()
    {
        try { AllowSetForegroundWindow(AsfwAny); } catch { }
        if (WakeMessage != 0) try { PostMessageW(HwndBroadcast, WakeMessage, 0, 0); } catch { }
    }

    public void SetTrayScrollEnabled(bool enabled)
    {
        if (testingMode || !HasTray) enabled = false;
        if (enabled)
        {
            if (mouseHookHandle == 0)
                mouseHookHandle = SetWindowsHookExW(WhMouseLl, mouseHookProc, 0, 0);
        }
        else if (mouseHookHandle != 0)
        {
            UnhookWindowsHookEx(mouseHookHandle);
            mouseHookHandle = 0;
            trayRectValid = false;
            trayWheelRemainder = 0;
        }
    }

    void RefreshTrayRectOnHover()
    {
        long now = Environment.TickCount64;
        lastTrayHoverTick = now;
        if (now - lastRectRefreshTick < 220 && trayRectValid) return;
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
            if (GetCursorPos(out var cur))
            {
                nint under = WindowFromPoint(cur);
                if (under != 0) cachedTrayRootHwnd = GetAncestor(under, GaRoot);
            }
            trayRectValid = true;
        }
    }

    // Ultra-fast non-blocking low-level mouse wheel hook: ONLY inspects WM_MOUSEWHEEL against
    // the cached tray icon rect + taskbar root HWND (<50ns), never blocks or hijacks game scroll.
    nint MouseWheelHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && wParam == WmMouseWheel && trayRectValid)
        {
            var info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
            var r = cachedTrayRect;
            if (info.pt.X >= r.Left && info.pt.X <= r.Right &&
                info.pt.Y >= r.Top && info.pt.Y <= r.Bottom)
            {
                nint under = WindowFromPoint(info.pt);
                nint root = under != 0 ? GetAncestor(under, GaRoot) : 0;
                bool sameTaskbar = cachedTrayRootHwnd != 0 && root == cachedTrayRootHwnd;
                bool freshHover = Environment.TickCount64 - lastTrayHoverTick <= 8000;
                if (sameTaskbar || (cachedTrayRootHwnd == 0 && freshHover))
                {
                    short delta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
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

    public void Notify(string text)
    {
        if (!HasTray || testingMode) return;
        var notice = data;
        notice.flags = 0x10;
        notice.title = L.T("DualFusion · 更新", "DualFusion · Update");
        notice.info = text;
        notice.infoFlags = 1;
        Shell_NotifyIcon(1, ref notice);
    }

    string? trayState;
    int trayPixels;

    public void SetTrayIcon(string state)
    {
        if (!HasTray || testingMode) return;
        int pixels = Math.Max(16, (int)Math.Round(16 * GetDpiForWindow(data.hwnd) / 96d));
        if (trayState == state && trayPixels == pixels) return;
        string path = Path.Combine(AppContext.BaseDirectory, "tray", state + ".ico");
        nint icon = LoadImage(0, path, 1, pixels, pixels, 0x10);
        if (icon == 0) icon = LoadImage(0, Icon, 1, pixels, pixels, 0x10);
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

    public void Tip(string text)
    {
        text = text.Replace("\r\n", "\n").TrimEnd('\r', '\n');
        if (text.Length > 120) text = text[..120].TrimEnd('\r', '\n');
        if (data.tip == text) return;
        data.tip = text;
        if (!HasTray) return;
        var update = data;
        update.flags = 4; // NIF_TIP
        Shell_NotifyIcon(1, ref update);
    }

    nint Process(nint h, uint msg, nint w, nint l)
    {
        if (msg == recreated)
        {
            HasTray = !testingMode && Shell_NotifyIcon(0, ref data);
            trayRectValid = false;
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
        if (msg == WmAppWake)
        {
            AppWake?.Invoke(unchecked((int)w));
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
            if (l == 0x200 && mouseHookHandle != 0) RefreshTrayRectOnHover();
            if (l == 0x202) dispatch(0);
            if (l == 0x208) dispatch(3);
            if (l == 0x205)
            {
                var menu = CreatePopupMenu();
                try
                {
                    AppendMenu(menu, 0, 1, L.T("打开主面板", "Open Panel"));
                    AppendMenu(menu, 0, 6, L.T("轮盘浮窗", "Radial Menu"));
                    AppendMenu(menu, 0, 7, L.T("蓝牙配对指南", "Bluetooth Pairing Guide"));
                    AppendMenu(menu, 0, 2, L.T("软件设置", "Settings"));
                    AppendMenu(menu, 0, 3, L.T("暂停 / 恢复", "Pause / Resume"));
                    AppendMenu(menu, 0x800, 0, "");
                    AppendMenu(menu, 0, 4, L.T("退出", "Exit"));
                    GetCursorPos(out var point);
                    SetForegroundWindow(h);
                    var command = TrackPopupMenu(menu, 0x102, point.X, point.Y, 0, h, 0);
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
        if (disposed) return;
        disposed = true;
        StopTimer();
        SetTrayScrollEnabled(false);
        foreach (int id in ids) if (id != 0 && !testingMode) Native.UnregisterHotKey(data.hwnd, id);
        if (HasTray) Shell_NotifyIcon(2, ref data);
        if (data.icon != 0) { DestroyIcon(data.icon); data.icon = 0; }
        if (hostHwnd != 0) { DestroyWindow(hostHwnd); hostHwnd = 0; }
        if (ReferenceEquals(activeInstance, this)) activeInstance = null;
    }
}
