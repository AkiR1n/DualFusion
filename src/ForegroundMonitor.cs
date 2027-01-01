using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

// Pure-Win32 event-driven foreground window & bound-game process monitor.
// Uses SetWinEventHook(EVENT_SYSTEM_FOREGROUND) on the STA message loop thread so game switching
// reacts in <10 ms with 0% idle polling CPU, and tracks ONLY bound game profile PIDs via verified
// SYNCHRONIZE|QUERY_LIMITED_INFORMATION handles (single-handle identity + liveness check, multi-instance
// safe) — never leaking handles for unrelated desktop apps — with a single-pass CreateToolhelp32Snapshot
// fallback instead of O(N) Process.GetProcessesByName() calls.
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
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
    const uint ProcessQueryLimitedInformation = 0x00001000;
    const uint Th32csSnapProcess = 0x00000002;
    const uint WaitTimeout = 258;
    const int MaxTrackedHandlesPerPath = 16;
    static readonly nint InvalidHandleValue = new(-1);

    readonly WinEventDelegate hookProc;
    readonly Func<string, int, SafeProcessHandle?>? openAndVerifyOverride;
    readonly Func<SafeProcessHandle, bool>? isHandleAliveOverride;
    readonly Func<IEnumerable<(int Pid, string ExeName, string FullPath)>>? enumerateProcessesOverride;
    nint hookHandle;
    bool disposed;

    // Bound profile executable paths eligible for SYNCHRONIZE handle tracking (never arbitrary foreground apps).
    readonly HashSet<string> watchedPaths = new(StringComparer.OrdinalIgnoreCase);
    // Cache of live bound-game process handles (path -> list of live (pid, handle) instances for multi-instance safety).
    readonly Dictionary<string, List<(int Pid, SafeProcessHandle Handle)>> tracked = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> runningPaths = new(StringComparer.OrdinalIgnoreCase);
    int trackedHandleCount;
    int currentPid;
    long lastFullSweepTick;
    bool urgentSweepNeeded;

    public string CurrentPath { get; private set; } = "";
    public int TrackedCount => trackedHandleCount;
    internal int WatchedCount => watchedPaths.Count;
    public event Action<string>? ForegroundChanged;

    public ForegroundMonitor() : this(null, installHook: true) { }

    public ForegroundMonitor(Settings? initialConfig) : this(initialConfig, installHook: true) { }

    internal ForegroundMonitor(
        Settings? initialConfig,
        bool installHook,
        Func<string, int, SafeProcessHandle?>? openAndVerifyOverride = null,
        Func<SafeProcessHandle, bool>? isHandleAliveOverride = null,
        Func<IEnumerable<(int Pid, string ExeName, string FullPath)>>? enumerateProcessesOverride = null)
    {
        this.openAndVerifyOverride = openAndVerifyOverride;
        this.isHandleAliveOverride = isHandleAliveOverride;
        this.enumerateProcessesOverride = enumerateProcessesOverride;
        hookProc = OnWinEvent;
        if (initialConfig != null)
            SyncWatchPaths(initialConfig);
        if (installHook)
        {
            hookHandle = SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, hookProc, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
            RefreshForegroundNow();
        }
    }

    public bool HookInstalled => !disposed && hookHandle != 0;

    void OnWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (disposed || hwnd == 0) return;
        ObserveWindow(hwnd, notify: true);
    }

    public string RefreshForegroundNow(bool notify = false)
    {
        if (disposed) return "";
        nint fg = GetForegroundWindow();
        if (fg != 0) ObserveWindow(fg, notify);
        return CurrentPath;
    }

    void ObserveWindow(nint hwnd, bool notify)
    {
        if (disposed) return;
        if (GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid == Environment.ProcessId)
            return;
        string path = Native.ImagePath(pid);
        if (path.Length == 0) return;
        ObservePathCore(path, pid, notify);
    }

    internal void ObservePathCore(string path, int pid, bool notify)
    {
        if (disposed || string.IsNullOrEmpty(path)) return;
        currentPid = pid;

        // Only attach a verified SYNCHRONIZE handle if this foreground exe belongs to a bound profile.
        if (watchedPaths.Contains(path) && !IsPidTrackedForPath(path, pid))
            TryTrackPid(path, pid);

        bool changed = !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);
        CurrentPath = path;
        if (notify && changed)
            ForegroundChanged?.Invoke(path);
    }

    bool IsPidTrackedForPath(string path, int pid)
    {
        if (!tracked.TryGetValue(path, out var list)) return false;
        for (int i = 0; i < list.Count; i++)
            if (list[i].Pid == pid) return true;
        return false;
    }

    // Keeps watchedPaths synchronized with bound profile executables (zero allocation when unchanged)
    // and immediately releases handles for any removed profile.
    public bool SyncWatchPaths(Settings config)
    {
        if (disposed) return false;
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
                    if (tracked.TryGetValue(p, out var list))
                    {
                        for (int i = 0; i < list.Count; i++)
                            try { list[i].Handle.Dispose(); } catch { }
                        trackedHandleCount -= list.Count;
                        tracked.Remove(p);
                    }
                    runningPaths.Remove(p);
                }
                changed = true;
            }
        }

        // Safely verify currentPid against CurrentPath on the SAME opened handle (immune to PID reuse).
        if (currentPid > 0 && CurrentPath.Length > 0 && watchedPaths.Contains(CurrentPath) && !IsPidTrackedForPath(CurrentPath, currentPid))
        {
            if (TryTrackPid(CurrentPath, currentPid))
                changed = true;
        }
        return changed;
    }

    static string ReadImagePathFromHandle(SafeProcessHandle handle)
    {
        var buffer = new StringBuilder(512);
        int n = buffer.Capacity;
        if (QueryFullProcessImageNameW(handle, 0, buffer, ref n))
            return buffer.ToString();
        buffer.EnsureCapacity(32768);
        n = buffer.Capacity;
        return QueryFullProcessImageNameW(handle, 0, buffer, ref n) ? buffer.ToString() : "";
    }

    bool IsHandleAlive(SafeProcessHandle handle) =>
        isHandleAliveOverride != null ? isHandleAliveOverride(handle) : WaitForSingleObject(handle, 0) == WaitTimeout;

    // Single-handle atomic identity + liveness check: verifies the exact opened process handle still
    // matches expectedPath AND is still running before transferring ownership; disposes candidate on any failure.
    internal static SafeProcessHandle? TryVerifyOpenedProcessHandle(
        SafeProcessHandle candidate,
        string expectedPath,
        Func<SafeProcessHandle, string> readPath,
        Func<SafeProcessHandle, bool> isAlive)
    {
        if (candidate.IsInvalid)
        {
            try { candidate.Dispose(); } catch { }
            return null;
        }
        bool adopted = false;
        try
        {
            string actualPath = readPath(candidate);
            if (!string.Equals(actualPath, expectedPath, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!isAlive(candidate))
                return null;
            adopted = true;
            return candidate;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (!adopted)
                try { candidate.Dispose(); } catch { }
        }
    }

    SafeProcessHandle? OpenAndVerifyProcessHandle(string expectedPath, int pid)
    {
        if (openAndVerifyOverride != null)
            return openAndVerifyOverride(expectedPath, pid);
        if (pid <= 0) return null;
        SafeProcessHandle candidate;
        try { candidate = OpenProcess(ProcessSynchronize | ProcessQueryLimitedInformation, false, pid); }
        catch { return null; }
        return TryVerifyOpenedProcessHandle(candidate, expectedPath, ReadImagePathFromHandle, IsHandleAlive);
    }

    bool AdoptVerifiedHandle(string path, int pid, SafeProcessHandle verified)
    {
        if (disposed || !watchedPaths.Contains(path))
        {
            try { verified.Dispose(); } catch { }
            return false;
        }
        if (tracked.TryGetValue(path, out var existing))
        {
            for (int i = 0; i < existing.Count; i++)
            {
                if (existing[i].Pid == pid)
                {
                    try { verified.Dispose(); } catch { }
                    return true;
                }
            }
            if (existing.Count >= MaxTrackedHandlesPerPath)
            {
                try { verified.Dispose(); } catch { }
                return false;
            }
        }
        else
        {
            existing = new List<(int Pid, SafeProcessHandle Handle)>(2);
            tracked[path] = existing;
        }
        existing.Add((pid, verified));
        trackedHandleCount++;
        runningPaths.Add(path);
        return true;
    }

    bool TryTrackPid(string path, int pid)
    {
        if (disposed || pid <= 0 || !watchedPaths.Contains(path)) return false;
        if (tracked.TryGetValue(path, out var existing))
        {
            for (int i = 0; i < existing.Count; i++)
                if (existing[i].Pid == pid) return true;
            if (existing.Count >= MaxTrackedHandlesPerPath) return false;
        }
        var verified = OpenAndVerifyProcessHandle(path, pid);
        if (verified == null) return false;
        return AdoptVerifiedHandle(path, pid, verified);
    }

    // Single-OpenProcess verification for Toolhelp sweep candidates: opens the PID once with
    // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, checks image path against candidate bucket
    // and liveness on that exact same handle, and adopts or disposes atomically.
    bool TryTrackCandidateFromBucket(List<string> bucket, int pid)
    {
        if (disposed || pid <= 0) return false;
        SafeProcessHandle candidate;
        try { candidate = OpenProcess(ProcessSynchronize | ProcessQueryLimitedInformation, false, pid); }
        catch { return false; }
        if (candidate.IsInvalid)
        {
            try { candidate.Dispose(); } catch { }
            return false;
        }
        bool adopted = false;
        try
        {
            string actualPath = ReadImagePathFromHandle(candidate);
            if (actualPath.Length == 0) return false;
            string? matchedWp = null;
            for (int j = 0; j < bucket.Count; j++)
            {
                if (string.Equals(actualPath, bucket[j], StringComparison.OrdinalIgnoreCase))
                {
                    matchedWp = bucket[j];
                    break;
                }
            }
            if (matchedWp == null || !watchedPaths.Contains(matchedWp)) return false;
            if (!IsHandleAlive(candidate)) return false;
            adopted = true; // AdoptVerifiedHandle owns disposal from here on.
            return AdoptVerifiedHandle(matchedWp, pid, candidate);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!adopted)
                try { candidate.Dispose(); } catch { }
        }
    }

    // Checks whether any tracked game process exited (O(tracked) ~0.001ms per handle, zero process enumeration!).
    // Returns true if the set of running watched paths changed (only when the LAST live instance of a path exits).
    public bool PruneExitedTracked()
    {
        if (disposed || tracked.Count == 0) return false;
        List<string>? emptied = null;
        foreach (var kv in tracked)
        {
            var list = kv.Value;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (!IsHandleAlive(list[i].Handle))
                {
                    try { list[i].Handle.Dispose(); } catch { }
                    list.RemoveAt(i);
                    trackedHandleCount--;
                }
            }
            if (list.Count == 0)
            {
                emptied ??= [];
                emptied.Add(kv.Key);
            }
        }
        if (emptied == null) return false;
        foreach (var p in emptied)
        {
            tracked.Remove(p);
            runningPaths.Remove(p);
        }
        // Trigger an immediate replacement scan on the next SweepMissingWatchPaths call so a sibling
        // instance launched in the background is discovered before any false profile fallback.
        urgentSweepNeeded = true;
        return true;
    }

    // Slow fallback scan (every >=5s, or immediately when a watched path's last tracked instance exits)
    // to catch a bound game that was already running in the background or a sibling multi-instance process.
    // Uses a single lightweight Toolhelp32 process snapshot instead of N per-profile Process.GetProcessesByName() calls.
    public bool SweepMissingWatchPaths(Settings config, long nowTick, bool force = false)
    {
        if (disposed) return false;
        bool changed = SyncWatchPaths(config);
        changed |= PruneExitedTracked();
        if (!config.Auto)
        {
            urgentSweepNeeded = false;
            return changed;
        }
        bool bypassThrottle = force || urgentSweepNeeded;
        if (!bypassThrottle && nowTick - lastFullSweepTick < 5000)
            return changed;

        Dictionary<string, List<string>>? missingByName = null;
        int missingPathCount = 0;
        for (int i = 1; i < config.Profiles.Count; i++)
        {
            var prof = config.Profiles[i];
            if (string.IsNullOrEmpty(prof.Exe) || !(prof.WhileRunning ?? config.KeepRunning)) continue;
            if (runningPaths.Contains(prof.Exe)) continue;
            string fileName = Path.GetFileName(prof.Exe);
            if (string.IsNullOrEmpty(fileName)) continue;
            missingByName ??= new(StringComparer.OrdinalIgnoreCase);
            if (!missingByName.TryGetValue(fileName, out var bucket))
            {
                bucket = [];
                missingByName[fileName] = bucket;
            }
            bucket.Add(prof.Exe);
            missingPathCount++;
        }
        urgentSweepNeeded = false;
        if (missingByName == null || missingPathCount == 0)
            return changed;

        lastFullSweepTick = nowTick;
        if (ScanProcessesForBuckets(missingByName))
            changed = true;
        return changed;
    }

    bool ScanProcessesForBuckets(Dictionary<string, List<string>> missingByName)
    {
        bool foundAny = false;
        if (enumerateProcessesOverride != null)
        {
            foreach (var proc in enumerateProcessesOverride())
            {
                if (proc.Pid <= 0 || string.IsNullOrEmpty(proc.ExeName) || !missingByName.TryGetValue(proc.ExeName, out var bucket))
                    continue;
                for (int j = 0; j < bucket.Count; j++)
                {
                    string wp = bucket[j];
                    if (string.Equals(proc.FullPath, wp, StringComparison.OrdinalIgnoreCase))
                    {
                        // Do NOT remove wp from bucket when TryTrackPid fails; keep scanning sibling instances.
                        if (TryTrackPid(wp, proc.Pid))
                            foundAny = true;
                        break;
                    }
                }
            }
            return foundAny;
        }

        nint snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == 0 || snap == InvalidHandleValue)
            return false;
        try
        {
            var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            if (!Process32FirstW(snap, ref entry))
                return false;

            do
            {
                int pid = unchecked((int)entry.th32ProcessID);
                if (pid <= 0 || pid == Environment.ProcessId) continue;
                string? exeName = entry.szExeFile;
                if (string.IsNullOrEmpty(exeName) || !missingByName.TryGetValue(exeName, out var bucket))
                    continue;
                // Keep wp in bucket across the single snapshot so unopenable sibling PIDs never drop the path
                // and multiple live instances are all tracked cleanly in one pass.
                if (TryTrackCandidateFromBucket(bucket, pid))
                    foundAny = true;
            }
            while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }
        return foundAny;
    }

    // Targeted replacement check for a single watched path whose last tracked handle just exited,
    // ensuring foreground-driven Settings.Resolve() / IsRunning() never falls back to Global if a
    // sibling instance is still running in the background before the periodic timer runs.
    bool TryFindReplacementForPath(string path)
    {
        if (disposed || !watchedPaths.Contains(path)) return false;
        string fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName)) return false;
        var singleBucket = new Dictionary<string, List<string>>(1, StringComparer.OrdinalIgnoreCase)
        {
            [fileName] = [path]
        };
        return ScanProcessesForBuckets(singleBucket) && runningPaths.Contains(path);
    }

    public bool IsRunning(string path)
    {
        if (disposed || string.IsNullOrEmpty(path)) return false;
        if (!tracked.TryGetValue(path, out var list)) return false;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!IsHandleAlive(list[i].Handle))
            {
                try { list[i].Handle.Dispose(); } catch { }
                list.RemoveAt(i);
                trackedHandleCount--;
            }
        }
        if (list.Count > 0) return true;
        tracked.Remove(path);
        runningPaths.Remove(path);
        if (TryFindReplacementForPath(path))
            return true;
        urgentSweepNeeded = true;
        return false;
    }

    public bool HasAnyRunning => !disposed && runningPaths.Count > 0;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ForegroundChanged = null;
        currentPid = 0;
        CurrentPath = "";
        urgentSweepNeeded = false;
        if (hookHandle != 0)
        {
            UnhookWinEvent(hookHandle);
            hookHandle = 0;
        }
        foreach (var list in tracked.Values)
        {
            for (int i = 0; i < list.Count; i++)
                try { list[i].Handle.Dispose(); } catch { }
        }
        tracked.Clear();
        trackedHandleCount = 0;
        runningPaths.Clear();
        watchedPaths.Clear();
    }
}
