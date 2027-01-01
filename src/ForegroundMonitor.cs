using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

// Pure-Win32 event-driven foreground window & bound-game process monitor.
// Uses SetWinEventHook(EVENT_SYSTEM_FOREGROUND) on the STA message loop thread so game switching
// reacts in <10 ms with 0% idle polling CPU, and tracks ONLY bound game profile PIDs via lightweight
// SYNCHRONIZE handles (WaitForSingleObject(0)) — never leaking handles for unrelated desktop apps —
// with a single-pass CreateToolhelp32Snapshot fallback instead of O(N) Process.GetProcessesByName() calls.
// Works identically in both HeadlessHost (Win32 GetMessage loop) and WinUI App (DispatcherQueue loop).
internal sealed class ForegroundMonitor : IDisposable
{
    delegate void WinEventDelegate(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string? szExeFile;
    }

    [DllImport("user32.dll")]
    static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32FirstW(nint hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32NextW(nint hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint hObject);

    const uint EventSystemForeground = 0x0003;
    const uint WineventOutOfContext = 0x0000;
    const uint WineventSkipOwnProcess = 0x0002;
    const uint ProcessSynchronize = 0x00100000;
    const uint Th32csSnapProcess = 0x00000002;
    const uint WaitTimeout = 258;
    static readonly nint InvalidHandleValue = new(-1);

    readonly WinEventDelegate hookProc;
    nint hookHandle;
    bool disposed;

    // Bound profile executable paths eligible for SYNCHRONIZE handle tracking (never arbitrary foreground apps).
    readonly HashSet<string> watchedPaths = new(StringComparer.OrdinalIgnoreCase);
    // Cache of live bound-game process handles (path -> (pid, SYNCHRONIZE handle)).
    readonly Dictionary<string, (int Pid, SafeProcessHandle Handle)> tracked = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> runningPaths = new(StringComparer.OrdinalIgnoreCase);
    int currentPid;
    long lastFullSweepTick;

    public string CurrentPath { get; private set; } = "";
    public int TrackedCount => tracked.Count;
    internal int WatchedCount => watchedPaths.Count;
    public event Action<string>? ForegroundChanged;

    public ForegroundMonitor() : this(null, installHook: true) { }

    public ForegroundMonitor(Settings? initialConfig) : this(initialConfig, installHook: true) { }

    internal ForegroundMonitor(Settings? initialConfig, bool installHook)
    {
        hookProc = OnWinEvent;
        if (initialConfig != null)
            SyncWatchPaths(initialConfig);
        if (installHook)
        {
            hookHandle = SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, hookProc, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
            RefreshForegroundNow();
        }
    }

    public bool HookInstalled => hookHandle != 0;

    void OnWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (disposed || hwnd == 0) return;
        ObserveWindow(hwnd, notify: true);
    }

    public string RefreshForegroundNow(bool notify = false)
    {
        nint fg = GetForegroundWindow();
        if (fg != 0) ObserveWindow(fg, notify);
        return CurrentPath;
    }

    void ObserveWindow(nint hwnd, bool notify)
    {
        if (GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid == Environment.ProcessId)
            return;
        string path = Native.ImagePath(pid);
        if (path.Length == 0) return;
        ObservePathCore(path, pid, notify);
    }

    internal void ObservePathCore(string path, int pid, bool notify)
    {
        currentPid = pid;

        // Only attach a SYNCHRONIZE process handle if this foreground exe belongs to a bound profile.
        if (watchedPaths.Contains(path) && !tracked.ContainsKey(path))
            TryTrackPid(path, pid);

        bool changed = !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);
        CurrentPath = path;
        if (notify && changed)
            ForegroundChanged?.Invoke(path);
    }

    // Keeps watchedPaths synchronized with bound profile executables (zero allocation when unchanged)
    // and immediately releases handles for any removed profile.
    public bool SyncWatchPaths(Settings config)
    {
        int expectedCount = 0;
        bool unchanged = true;
        for (int i = 1; i < config.Profiles.Count; i++)
        {
            string exe = config.Profiles[i].Exe;
            if (string.IsNullOrEmpty(exe)) continue;
            expectedCount++;
            if (!watchedPaths.Contains(exe))
                unchanged = false;
        }
        if (unchanged && expectedCount == watchedPaths.Count)
            return false;

        watchedPaths.Clear();
        for (int i = 1; i < config.Profiles.Count; i++)
        {
            string exe = config.Profiles[i].Exe;
            if (!string.IsNullOrEmpty(exe))
                watchedPaths.Add(exe);
        }

        bool changed = false;
        if (tracked.Count > 0)
        {
            List<string>? removed = null;
            foreach (var p in tracked.Keys)
            {
                if (!watchedPaths.Contains(p))
                {
                    removed ??= [];
                    removed.Add(p);
                }
            }
            if (removed != null)
            {
                foreach (var p in removed)
                {
                    tracked[p].Handle.Dispose();
                    tracked.Remove(p);
                    runningPaths.Remove(p);
                }
                changed = true;
            }
        }

        if (currentPid > 0 && CurrentPath.Length > 0 && watchedPaths.Contains(CurrentPath) && !tracked.ContainsKey(CurrentPath))
        {
            if (TryTrackPid(CurrentPath, currentPid))
                changed = true;
        }
        return changed;
    }

    bool TryTrackPid(string path, int pid)
    {
        if (pid <= 0) return false;
        try
        {
            var h = OpenProcess(ProcessSynchronize, false, pid);
            if (!h.IsInvalid)
            {
                if (WaitForSingleObject(h, 0) == WaitTimeout)
                {
                    if (tracked.TryGetValue(path, out var old)) old.Handle.Dispose();
                    tracked[path] = (pid, h);
                    runningPaths.Add(path);
                    return true;
                }
                h.Dispose();
            }
        }
        catch { }
        return false;
    }

    // Checks whether any tracked game process exited (O(tracked) ~0.001ms per handle, zero process enumeration!).
    // Returns true if the set of running watched paths changed.
    public bool PruneExitedTracked()
    {
        if (tracked.Count == 0) return false;
        List<string>? exited = null;
        foreach (var kv in tracked)
        {
            if (WaitForSingleObject(kv.Value.Handle, 0) != WaitTimeout)
            {
                exited ??= [];
                exited.Add(kv.Key);
            }
        }
        if (exited == null) return false;
        foreach (var p in exited)
        {
            tracked[p].Handle.Dispose();
            tracked.Remove(p);
            runningPaths.Remove(p);
        }
        return true;
    }

    // Slow fallback scan (every >=5s, ONLY when Auto is enabled and there are WhileRunning bound profiles not tracked)
    // to catch a bound game that was already running in the background before DualFusion started.
    // Uses a single lightweight Toolhelp32 process snapshot instead of N per-profile Process.GetProcessesByName() calls.
    public bool SweepMissingWatchPaths(Settings config, long nowTick, bool force = false)
    {
        bool changed = SyncWatchPaths(config);
        changed |= PruneExitedTracked();
        if (!config.Auto)
            return changed;
        if (!force && nowTick - lastFullSweepTick < 5000)
            return changed;

        Dictionary<string, List<string>>? missingByName = null;
        int remaining = 0;
        for (int i = 1; i < config.Profiles.Count; i++)
        {
            var prof = config.Profiles[i];
            if (string.IsNullOrEmpty(prof.Exe) || !(prof.WhileRunning ?? config.KeepRunning)) continue;
            if (tracked.ContainsKey(prof.Exe)) continue;
            string fileName = Path.GetFileName(prof.Exe);
            if (string.IsNullOrEmpty(fileName)) continue;
            missingByName ??= new(StringComparer.OrdinalIgnoreCase);
            if (!missingByName.TryGetValue(fileName, out var bucket))
            {
                bucket = [];
                missingByName[fileName] = bucket;
            }
            bucket.Add(prof.Exe);
            remaining++;
        }
        if (missingByName == null || remaining == 0)
            return changed;

        lastFullSweepTick = nowTick;
        nint snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == 0 || snap == InvalidHandleValue)
            return changed;
        try
        {
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            if (!Process32FirstW(snap, ref entry))
                return changed;

            do
            {
                int pid = unchecked((int)entry.th32ProcessID);
                if (pid <= 0 || pid == Environment.ProcessId) continue;
                string? exeName = entry.szExeFile;
                if (string.IsNullOrEmpty(exeName) || !missingByName.TryGetValue(exeName, out var bucket))
                    continue;

                string fullPath = Native.ImagePath(pid);
                if (fullPath.Length == 0) continue;

                for (int j = 0; j < bucket.Count; j++)
                {
                    string wp = bucket[j];
                    if (string.Equals(fullPath, wp, StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryTrackPid(wp, pid))
                            changed = true;
                        bucket.RemoveAt(j);
                        remaining--;
                        if (bucket.Count == 0)
                            missingByName.Remove(exeName);
                        break;
                    }
                }
                if (remaining == 0) break;
            }
            while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }
        return changed;
    }

    public bool IsRunning(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (!tracked.TryGetValue(path, out var entry)) return false;
        if (WaitForSingleObject(entry.Handle, 0) == WaitTimeout)
            return true;
        entry.Handle.Dispose();
        tracked.Remove(path);
        runningPaths.Remove(path);
        return false;
    }

    public bool HasAnyRunning => runningPaths.Count > 0;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (hookHandle != 0)
        {
            UnhookWinEvent(hookHandle);
            hookHandle = 0;
        }
        foreach (var kv in tracked.Values)
            try { kv.Handle.Dispose(); } catch { }
        tracked.Clear();
        runningPaths.Clear();
        watchedPaths.Clear();
    }
}
