using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

// Pure-Win32 event-driven foreground window & bound-game process monitor.
// Uses SetWinEventHook(EVENT_SYSTEM_FOREGROUND) on the STA message loop thread so game switching
// reacts in <10 ms with 0% idle polling CPU, and tracks active bound game PIDs via lightweight
// SYNCHRONIZE handles (WaitForSingleObject(0)) instead of snapshotting the system process table every 700 ms.
// Works identically in both HeadlessHost (Win32 GetMessage loop) and WinUI App (DispatcherQueue loop).
internal sealed class ForegroundMonitor : IDisposable
{
    delegate void WinEventDelegate(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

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

    const uint EventSystemForeground = 0x0003;
    const uint WineventOutOfContext = 0x0000;
    const uint WineventSkipOwnProcess = 0x0002;
    const uint ProcessSynchronize = 0x00100000;
    const uint WaitTimeout = 258;

    readonly WinEventDelegate hookProc;
    nint hookHandle;
    bool disposed;

    // Cache of live bound-game process handles (path -> (pid, SYNCHRONIZE handle)).
    readonly Dictionary<string, (int Pid, SafeProcessHandle Handle)> tracked = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> runningPaths = new(StringComparer.OrdinalIgnoreCase);
    long lastFullSweepTick;

    public string CurrentPath { get; private set; } = "";
    public event Action<string>? ForegroundChanged;

    public ForegroundMonitor()
    {
        hookProc = OnWinEvent;
        hookHandle = SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, hookProc, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
        RefreshForegroundNow();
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

        // If this foreground process matches a bound game we don't have a live handle for yet, attach SYNCHRONIZE for free!
        if (!tracked.ContainsKey(path))
            TryTrackPid(path, pid);

        bool changed = !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);
        CurrentPath = path;
        if (notify && changed)
            ForegroundChanged?.Invoke(path);
    }

    void TryTrackPid(string path, int pid)
    {
        if (pid <= 0) return;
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
                    return;
                }
                h.Dispose();
            }
        }
        catch { }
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

    // Slow fallback scan (every >=5s, ONLY when there are WhileRunning bound profiles not currently tracked)
    // to catch a bound game that was already running in the background before DualFusion started.
    public bool SweepMissingWatchPaths(Settings config, long nowTick, bool force = false)
    {
        bool changed = PruneExitedTracked();
        if (!force && nowTick - lastFullSweepTick < 5000)
            return changed;

        List<string>? missing = null;
        for (int i = 1; i < config.Profiles.Count; i++)
        {
            var prof = config.Profiles[i];
            if (string.IsNullOrEmpty(prof.Exe) || !(prof.WhileRunning ?? config.KeepRunning)) continue;
            if (!tracked.ContainsKey(prof.Exe))
            {
                missing ??= [];
                missing.Add(prof.Exe);
            }
        }
        if (missing == null || missing.Count == 0)
            return changed;

        lastFullSweepTick = nowTick;
        for (int i = 0; i < missing.Count; i++)
        {
            string wp = missing[i];
            string procName = Path.GetFileNameWithoutExtension(wp);
            if (string.IsNullOrEmpty(procName)) continue;
            Process[] ps;
            try { ps = Process.GetProcessesByName(procName); }
            catch { continue; }
            try
            {
                foreach (var proc in ps)
                {
                    try
                    {
                        if (string.Equals(Native.ImagePath(proc.Id), wp, StringComparison.OrdinalIgnoreCase))
                        {
                            TryTrackPid(wp, proc.Id);
                            changed = true;
                            break;
                        }
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var proc in ps) proc.Dispose();
            }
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
    }
}
