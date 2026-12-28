using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DualFusion;

// Single process-wide Raw Input gamepad receiver (Page 0x01 / Usage 0x05) on an engine-owned HWND_MESSAGE.
// Windows grants one registered target per process per Raw Input usage class, so this receiver serves
// BOTH passive background chord/wheel monitoring (Direct / Paused modes) AND the Xbox Game Bar HID fallback
// without holding an exclusive HID handle or colliding registrations.
sealed class GameBarInput : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct RawInputDevice { public ushort Page, Usage; public uint Flags; public nint Target; }

    [StructLayout(LayoutKind.Sequential)]
    struct Msg { public nint Hwnd; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X, Y; public uint Private; }

    [StructLayout(LayoutKind.Sequential)]
    struct RawInputHeader { public uint Type, Size; public nint Device; public nint WParam; }

    [StructLayout(LayoutKind.Sequential)]
    struct RidDeviceInfoHid
    {
        public uint VendorId;
        public uint ProductId;
        public uint VersionNumber;
        public ushort UsagePage;
        public ushort Usage;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct RidDeviceInfo
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public uint Type;
        [FieldOffset(8)] public RidDeviceInfoHid Hid;
        // Total RID_DEVICE_INFO size on Windows is 32 bytes (largest union member is keyboard/mouse = 24 bytes + 8 header).
        [FieldOffset(28)] public uint Pad;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint module, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(in RawInputDevice device, uint count, uint size);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Msg message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern nint DefWindowProcW(nint hwnd, uint msg, nuint w, nint l);
    [DllImport("user32.dll")] static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles, uint timeout, uint mask, uint flags);
    [DllImport("user32.dll")] static extern uint GetRawInputData(nint handle, uint command, [Out] byte[]? data, ref uint size, uint header);
    [DllImport("user32.dll", SetLastError = true)] static extern uint GetRawInputBuffer([Out] byte[]? data, ref uint size, uint header);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetRawInputDeviceInfoW(nint handle, uint command, StringBuilder? name, ref uint length);
    [DllImport("user32.dll")]
    static extern uint GetRawInputDeviceInfoW(nint handle, uint command, ref RidDeviceInfo info, ref uint size);

    const uint WmInput = 0x00FF;
    const uint WmInputDeviceChange = 0x00FE;
    const uint RidevRemove = 0x00000001;
    const uint RidevInputSink = 0x00000100;
    const uint RidevDevNotify = 0x00002000;
    const uint RidInput = 0x10000003;
    const uint RidiDeviceName = 0x20000007;
    const uint RidiDeviceInfo = 0x2000000B;
    const uint RimTypeHid = 2;
    const uint MaxPacketBytes = 65536;
    const int ErrorInsufficientBuffer = 122;

    static readonly int HeaderSize = Marshal.SizeOf<RawInputHeader>();

    internal readonly record struct RawFrame(Frame Frame, string DevicePath);

    readonly Dictionary<nint, string?> verifiedPaths = new();
    readonly HashSet<string> loggedRejects = new(StringComparer.OrdinalIgnoreCase);
    byte[] buffer = new byte[4096];
    byte[] batchBuf = new byte[16384];
    string targetPath;
    nint window;
    bool registered;
    public int LastError { get; private set; }
    public bool IsActive => registered;

    public GameBarInput(string path = "") => targetPath = NormalizePath(path);

    public void SetTargetPath(string path)
    {
        string normalized = NormalizePath(path);
        if (normalized == targetPath) return;
        targetPath = normalized;
        verifiedPaths.Clear();
    }

    public void InvalidateDevices() => verifiedPaths.Clear();

    static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string p = path.Trim();
        if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = @"\\?\" + p[4..];
        return p;
    }

    bool Register(uint flags, nint target)
    {
        var gamepad = new RawInputDevice { Page = 1, Usage = 5, Flags = flags, Target = target };
        bool ok = RegisterRawInputDevices(in gamepad, 1, (uint)Marshal.SizeOf<RawInputDevice>());
        LastError = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public bool Start()
    {
        if (registered) return true;
        window = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, new nint(-3), 0, 0, 0); // HWND_MESSAGE
        if (window == 0) { LastError = Marshal.GetLastWin32Error(); return false; }
        if (Register(RidevInputSink | RidevDevNotify, window))
        {
            registered = true;
            return true;
        }
        Stop();
        return false;
    }

    public void Stop()
    {
        if (registered)
        {
            Register(RidevRemove, 0);
            registered = false;
        }
        if (window != 0)
        {
            DestroyWindow(window);
            window = 0;
        }
        verifiedPaths.Clear();
    }

    string? ResolveVerifiedPath(nint deviceHandle)
    {
        if (deviceHandle == 0) return null;
        if (verifiedPaths.TryGetValue(deviceHandle, out string? cached)) return cached;
        string? ok = VerifyPhysicalDevice(deviceHandle);
        if (verifiedPaths.Count > 64) verifiedPaths.Clear();
        verifiedPaths[deviceHandle] = ok;
        return ok;
    }

    string? VerifyPhysicalDevice(nint deviceHandle)
    {
        // Step 1: Verify HID gamepad class and Sony DualSense / DualSense Edge VID/PID.
        var info = new RidDeviceInfo { Size = (uint)Marshal.SizeOf<RidDeviceInfo>() };
        uint infoSize = info.Size;
        if (GetRawInputDeviceInfoW(deviceHandle, RidiDeviceInfo, ref info, ref infoSize) == uint.MaxValue)
            return null;
        if (info.Type != RimTypeHid || info.Hid.VendorId != 0x054C ||
            info.Hid.ProductId is not (0x0CE6 or 0x0DF2) ||
            info.Hid.UsagePage != 1 || info.Hid.Usage != 5)
            return null;

        // Step 2: Two-pass RIDI_DEVICENAME query to get full interface path.
        uint charCount = 0;
        if (GetRawInputDeviceInfoW(deviceHandle, RidiDeviceName, null, ref charCount) == uint.MaxValue || charCount == 0 || charCount > 4096)
            return null;
        var sb = new StringBuilder((int)charCount + 1);
        if (GetRawInputDeviceInfoW(deviceHandle, RidiDeviceName, sb, ref charCount) == uint.MaxValue)
            return null;
        string name = NormalizePath(sb.ToString());
        if (name.Length == 0) return null;

        // Step 3: If pinned to a specific HidSharp stream path (Game Bar fallback), require exact interface match.
        if (targetPath.Length > 0 && !targetPath.Equals(name, StringComparison.OrdinalIgnoreCase))
            return null;

        // Step 4: Verify physical USB/BT ancestry and reject virtual personas (HIDMaestro / ViGEm / VirtualPad).
        if (Reports.IsPhysical(name)) return name;
        if (loggedRejects.Count < 16 && loggedRejects.Add(name))
            Log.Write($"Raw Input 忽略非物理设备路径: {name}");
        return null;
    }

    // Legacy single-latest report copy helper preserved for unit tests and strict final-report validation.
    internal static int CopyReport(ReadOnlySpan<byte> hid, Span<byte> output)
    {
        if (hid.Length < 8) return 0;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(hid);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hid[4..]);
        if (size is not (10 or 64 or 78) || size > output.Length || count == 0 ||
            (ulong)size * count > (ulong)(hid.Length - 8)) return 0;
        var report = hid.Slice(8 + (int)((count - 1) * size), (int)size);
        if (!Frame.Parse(report, out _)) return 0;
        report.CopyTo(output);
        return (int)size;
    }

    // Extracts EVERY validated report in a batched RAWHID packet (for press-and-release activity tracking)
    // while copying the latest validated report into latestOutput for virtual-session processing.
    internal static int CopyLatestReportAndExtractBatch(ReadOnlySpan<byte> hid, Span<byte> latestOutput, List<Frame>? batchFrames)
    {
        if (hid.Length < 8) return 0;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(hid);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hid[4..]);
        if (size is not (10 or 64 or 78) || size > latestOutput.Length || count == 0 || count > 128 ||
            (ulong)size * count > (ulong)(hid.Length - 8)) return 0;
        int lastValidOffset = -1;
        for (uint i = 0; i < count; i++)
        {
            int off = 8 + (int)(i * size);
            var report = hid.Slice(off, (int)size);
            if (Frame.Parse(report, out var parsed))
            {
                batchFrames?.Add(parsed);
                lastValidOffset = off;
            }
        }
        if (lastValidOffset < 0) return 0;
        hid.Slice(lastValidOffset, (int)size).CopyTo(latestOutput);
        return (int)size;
    }

    // Iterate EVERY report in a batched RAWHID packet so short chords starting and ending inside one packet are never missed.
    internal static int ExtractFrames(ReadOnlySpan<byte> hid, List<Frame> dest)
    {
        if (hid.Length < 8) return 0;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(hid);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hid[4..]);
        if (size is not (10 or 64 or 78) || count == 0 || count > 128 ||
            (ulong)size * count > (ulong)(hid.Length - 8)) return 0;
        int added = 0;
        for (uint i = 0; i < count; i++)
        {
            var report = hid.Slice(8 + (int)(i * size), (int)size);
            if (Frame.Parse(report, out var frame))
            {
                dest.Add(frame);
                added++;
            }
        }
        return added;
    }

    internal static int ExtractFrames(ReadOnlySpan<byte> hid, string devicePath, List<RawFrame> dest)
    {
        if (hid.Length < 8) return 0;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(hid);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(hid[4..]);
        if (size is not (10 or 64 or 78) || count == 0 || count > 128 ||
            (ulong)size * count > (ulong)(hid.Length - 8)) return 0;
        int added = 0;
        for (uint i = 0; i < count; i++)
        {
            var report = hid.Slice(8 + (int)(i * size), (int)size);
            if (Frame.Parse(report, out var frame))
            {
                dest.Add(new RawFrame(frame, devicePath));
                added++;
            }
        }
        return added;
    }

    // Parses a contiguous Win32 GetRawInputBuffer payload (aligned via NEXTRAWINPUTBLOCK on x64/x86).
    // Exposed as internal static so unit tests verify binary walking without live hardware.
    internal static int ExtractBufferedRawInput(
        ReadOnlySpan<byte> rawBuffer,
        int packetCount,
        Func<nint, string?> resolvePath,
        List<RawFrame> dest,
        int headerSize = 0)
    {
        int hdr = headerSize > 0 ? headerSize : HeaderSize;
        int align = IntPtr.Size;
        int offset = 0;
        int added = 0;
        for (int i = 0; i < packetCount && offset + hdr <= rawBuffer.Length; i++)
        {
            uint dwType = BinaryPrimitives.ReadUInt32LittleEndian(rawBuffer.Slice(offset, 4));
            uint dwSize = BinaryPrimitives.ReadUInt32LittleEndian(rawBuffer.Slice(offset + 4, 4));
            if (dwSize < (uint)hdr || offset + (long)dwSize > rawBuffer.Length)
                break;

            if (dwType == RimTypeHid && dwSize >= (uint)(hdr + 8))
            {
                nint dev = align == 8
                    ? (nint)BinaryPrimitives.ReadInt64LittleEndian(rawBuffer.Slice(offset + 8, 8))
                    : (nint)BinaryPrimitives.ReadInt32LittleEndian(rawBuffer.Slice(offset + 8, 4));
                string? path = resolvePath(dev);
                if (path != null)
                {
                    added += ExtractFrames(rawBuffer.Slice(offset + hdr, (int)dwSize - hdr), path, dest);
                }
            }

            // NEXTRAWINPUTBLOCK aligns each block to pointer size (8 bytes on x64).
            int step = (int)(((ulong)dwSize + (ulong)(align - 1)) & ~(ulong)(align - 1));
            if (step <= 0) break;
            offset += step;
        }
        return added;
    }

    bool TryReadRawInput(nint lParam, out int totalBytes, out string devicePath)
    {
        totalBytes = 0;
        devicePath = "";
        uint needed = 0;
        if (GetRawInputData(lParam, RidInput, null, ref needed, (uint)HeaderSize) == uint.MaxValue ||
            needed < HeaderSize + 8 || needed > MaxPacketBytes)
            return false;
        if (buffer.Length < needed)
            buffer = new byte[Math.Min((int)MaxPacketBytes, Math.Max(buffer.Length * 2, (int)needed))];
        uint actual = needed;
        uint n = GetRawInputData(lParam, RidInput, buffer, ref actual, (uint)HeaderSize);
        if (n == uint.MaxValue || n < HeaderSize + 8 || n > buffer.Length)
            return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != RimTypeHid)
            return false;
        nint dev = (nint)BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(8));
        string? resolved = ResolveVerifiedPath(dev);
        if (resolved == null)
            return false;
        totalBytes = (int)n;
        devicePath = resolved;
        return true;
    }

    // Bounded Game Bar fallback reader (returns raw bytes of latest report and optionally all validated frames in the RAWHID batch).
    public int Read(byte[] output) => Read(output, null);

    public int Read(byte[] output, List<Frame>? batchFrames)
    {
        batchFrames?.Clear();
        if (!registered) return 0;
        long until = Environment.TickCount64 + 48;
        do
        {
            if (PeekMessageW(out var m, window, 0, 0, 1))
            {
                int len = 0;
                if (m.Id == WmInputDeviceChange)
                {
                    verifiedPaths.Clear();
                }
                else if (m.Id == WmInput && TryReadRawInput(m.LParam, out int total, out _))
                {
                    batchFrames?.Clear();
                    len = CopyLatestReportAndExtractBatch(buffer.AsSpan(HeaderSize, total - HeaderSize), output, batchFrames);
                }
                DefWindowProcW(m.Hwnd, m.Id, m.WParam, m.LParam);
                if (len != 0) return len;
            }
            else
            {
                long wait = until - Environment.TickCount64;
                if (wait <= 0 || MsgWaitForMultipleObjectsEx(0, 0, (uint)wait, 0x0400, 4) != 0) break;
            }
        } while (Environment.TickCount64 < until);
        batchFrames?.Clear();
        return 0;
    }

    // Bounded passive frame pump for Direct / Paused modes (legacy Frame-only overload).
    public int DrainFrames(int waitMs, List<Frame> dest)
    {
        dest.Clear();
        var batch = new List<RawFrame>(16);
        int n = DrainFrames(waitMs, batch, out _);
        for (int i = 0; i < batch.Count; i++) dest.Add(batch[i].Frame);
        return n;
    }

    // Batched passive frame pump for Direct / Paused modes with verified per-device paths.
    // Uses Win32 GetRawInputBuffer to dequeue all pending WM_INPUT packets in a single kernel transition
    // (1 syscall per batch instead of 4 syscalls per packet), dramatically cutting kernel CPU at 1000 Hz.
    public int DrainFrames(int waitMs, List<RawFrame> dest, out bool deviceChanged)
    {
        dest.Clear();
        deviceChanged = false;
        if (!registered) return 0;

        bool gotAny = false;
        bool changed = false;

        void DrainQueued()
        {
            // 1. Dequeue any pending device arrival/removal notifications first (GetRawInputBuffer only reads WM_INPUT).
            int devGuard = 0;
            while (devGuard++ < 32 && PeekMessageW(out var dm, window, WmInputDeviceChange, WmInputDeviceChange, 1))
            {
                verifiedPaths.Clear();
                changed = true;
                DefWindowProcW(dm.Hwnd, dm.Id, dm.WParam, dm.LParam);
            }

            // 2. Batch-dequeue all queued WM_INPUT messages via GetRawInputBuffer (single syscall per chunk).
            int batchGuard = 0;
            while (batchGuard++ < 8)
            {
                uint cbSize = (uint)batchBuf.Length;
                uint count = GetRawInputBuffer(batchBuf, ref cbSize, (uint)HeaderSize);
                if (count == 0)
                    break;
                if (count == uint.MaxValue)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ErrorInsufficientBuffer && batchBuf.Length < MaxPacketBytes)
                    {
                        uint needed = 0;
                        GetRawInputBuffer(null, ref needed, (uint)HeaderSize);
                        int nextLen = Math.Min((int)MaxPacketBytes, Math.Max(batchBuf.Length * 2, (int)needed * 8));
                        if (nextLen > batchBuf.Length)
                        {
                            batchBuf = new byte[nextLen];
                            continue;
                        }
                    }
                    break;
                }
                if (ExtractBufferedRawInput(batchBuf.AsSpan(0, (int)cbSize), (int)count, ResolveVerifiedPath, dest) > 0)
                    gotAny = true;
                // Stop once a chunk wasn't near capacity or we collected plenty of frames for one pass.
                if (dest.Count >= 128)
                    break;
            }

            // 3. Drain any non-input messages — and ALWAYS parse any WM_INPUT message that PeekMessageW
            // dequeues (e.g. arrived after GetRawInputBuffer or past the 128-frame batch cap) so we never
            // silently drop finger lift-off or button release reports into DefWindowProcW.
            int msgGuard = 0;
            while (msgGuard++ < 64 && PeekMessageW(out var m, window, 0, 0, 1))
            {
                if (m.Id == WmInputDeviceChange)
                {
                    verifiedPaths.Clear();
                    changed = true;
                }
                else if (m.Id == WmInput && TryReadRawInput(m.LParam, out int total, out string path))
                {
                    if (ExtractFrames(buffer.AsSpan(HeaderSize, total - HeaderSize), path, dest) > 0)
                        gotAny = true;
                }
                DefWindowProcW(m.Hwnd, m.Id, m.WParam, m.LParam);
            }
        }

        DrainQueued();
        if (!gotAny && !changed && waitMs > 0)
        {
            if (MsgWaitForMultipleObjectsEx(0, 0, (uint)waitMs, 0x0400, 4) == 0)
                DrainQueued();
        }
        deviceChanged = changed;
        return dest.Count;
    }

    public void Dispose() => Stop();
}

// Zero-allocation read-only shared HID fallback listener for Direct mode when WM_INPUT (RIDEV_INPUTSINK)
// is blocked (e.g., standard-user DualFusion while an elevated window/game holds focus under Windows UIPI).
// Uses direct Win32 Overlapped ReadFile with a pinned buffer + 64-report kernel ring buffer so 1000 Hz
// polling allocates 0 bytes/sec and triggers 0 IOCP ThreadPool wakeups.
sealed class PassiveHidReader : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint attr, uint mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(
        SafeFileHandle hFile, nint lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetOverlappedResult(
        SafeFileHandle hFile, nint lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CancelIoEx(SafeFileHandle hFile, nint lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeWaitHandle CreateEventW(nint lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll")]
    static extern bool ResetEvent(SafeWaitHandle hEvent);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(SafeWaitHandle hHandle, uint dwMilliseconds);

    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_SetNumInputBuffers(SafeFileHandle hidDeviceObject, uint numberBuffers);

    const uint GenericRead = 0x80000000u;
    const uint FileShareReadWrite = 3u;
    const uint OpenExisting = 3u;
    const uint FileFlagOverlapped = 0x40000000u;
    const int ErrorIoPending = 997;
    const int ErrorNotFound = 1168;
    const uint WaitObject0 = 0u;
    const uint CancelWaitTimeoutMs = 500u;

    SafeFileHandle? handle;
    SafeWaitHandle? ioEvent;
    nint overlappedPtr;
    byte[]? readBuf;
    GCHandle bufPin;
    nint bufPtr;
    int reportLen;
    bool ioPending;
    string activePath = "";
    long backoffUntil;
    int pendingDeferredStops;

    public bool IsActive => handle != null && !handle.IsInvalid;
    public string ActivePath => activePath;
    public bool HasUnsettledStops => Volatile.Read(ref pendingDeferredStops) > 0;
    public bool LastStopSettled => !HasUnsettledStops;

    public bool TryEnsure(string devicePath, bool isBluetooth, long nowTick)
    {
        if (handle != null && !handle.IsInvalid &&
            activePath.Length > 0 &&
            (ReferenceEquals(devicePath, activePath) || devicePath.Equals(activePath, StringComparison.OrdinalIgnoreCase)))
            return true;

        string norm = Reports.NormalizeDevicePath(devicePath);
        if (norm.Length == 0) { Stop(); return false; }
        if (handle != null && !handle.IsInvalid && norm.Equals(activePath, StringComparison.OrdinalIgnoreCase))
            return true;

        Stop();
        if (nowTick < backoffUntil) return false;

        try
        {
            var h = CreateFileW(norm, GenericRead, FileShareReadWrite, 0, OpenExisting, FileFlagOverlapped, 0);
            if (h.IsInvalid)
            {
                h.Dispose();
                backoffUntil = nowTick + 2000;
                return false;
            }
            // Give the HID class driver a 64-report kernel ring so 16 ms batch draining never drops 1000 Hz packets.
            try { HidD_SetNumInputBuffers(h, 64); } catch { }

            var ev = CreateEventW(0, bManualReset: true, bInitialState: false, null);
            if (ev.IsInvalid)
            {
                ev.Dispose();
                h.Dispose();
                backoffUntil = nowTick + 2000;
                return false;
            }

            reportLen = isBluetooth ? 78 : 64;
            readBuf = new byte[reportLen];
            bufPin = GCHandle.Alloc(readBuf, GCHandleType.Pinned);
            bufPtr = bufPin.AddrOfPinnedObject();

            int ovSize = Marshal.SizeOf<NativeOverlapped>();
            overlappedPtr = Marshal.AllocHGlobal(ovSize);
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = ev.DangerousGetHandle() }, overlappedPtr, false);

            handle = h;
            ioEvent = ev;
            activePath = norm;
            ioPending = false;
            return true;
        }
        catch
        {
            Stop();
            backoffUntil = nowTick + 2000;
            return false;
        }
    }

    bool TryIssueRead(out uint syncBytes)
    {
        syncBytes = 0;
        if (handle == null || ioEvent == null || overlappedPtr == 0) return false;
        ResetEvent(ioEvent);
        Marshal.StructureToPtr(new NativeOverlapped { EventHandle = ioEvent.DangerousGetHandle() }, overlappedPtr, false);
        if (ReadFile(handle, bufPtr, (uint)reportLen, out syncBytes, overlappedPtr))
        {
            ioPending = false;
            return true;
        }
        int err = Marshal.GetLastWin32Error();
        if (err == ErrorIoPending)
        {
            ioPending = true;
            return true;
        }
        return false;
    }

    public int DrainFrames(int waitMs, List<GameBarInput.RawFrame> dest)
    {
        dest.Clear();
        if (handle == null || handle.IsInvalid || ioEvent == null || readBuf == null) return 0;

        try
        {
            int guard = 0;
            while (guard++ < 64 && handle != null && !handle.IsInvalid)
            {
                if (ioPending)
                {
                    uint wait = guard == 1 && waitMs > 0 ? (uint)waitMs : 0u;
                    if (WaitForSingleObject(ioEvent, wait) != WaitObject0)
                        break;
                    if (!GetOverlappedResult(handle, overlappedPtr, out uint got, bWait: false))
                    {
                        Stop();
                        backoffUntil = Environment.TickCount64 + 1500;
                        break;
                    }
                    ioPending = false;
                    if (got > 0 && Frame.Parse(readBuf.AsSpan(0, (int)Math.Min(got, (uint)readBuf.Length)), out var frame))
                        dest.Add(new GameBarInput.RawFrame(frame, activePath));
                    continue;
                }

                if (!TryIssueRead(out uint syncGot))
                {
                    Stop();
                    backoffUntil = Environment.TickCount64 + 1500;
                    break;
                }
                if (ioPending)
                {
                    // Newly issued async read; if caller allowed waiting and we got nothing yet, wait once.
                    if (dest.Count == 0 && waitMs > 0 && guard == 1)
                    {
                        if (WaitForSingleObject(ioEvent, (uint)waitMs) == WaitObject0)
                        {
                            if (!GetOverlappedResult(handle, overlappedPtr, out uint got, bWait: false))
                            {
                                Stop();
                                backoffUntil = Environment.TickCount64 + 1500;
                                break;
                            }
                            ioPending = false;
                            if (got > 0 && Frame.Parse(readBuf.AsSpan(0, (int)Math.Min(got, (uint)readBuf.Length)), out var frame))
                                dest.Add(new GameBarInput.RawFrame(frame, activePath));
                            continue;
                        }
                    }
                    break;
                }
                if (syncGot > 0 && Frame.Parse(readBuf.AsSpan(0, (int)Math.Min(syncGot, (uint)readBuf.Length)), out var syncFrame))
                    dest.Add(new GameBarInput.RawFrame(syncFrame, activePath));
            }
            return dest.Count;
        }
        catch
        {
            Stop();
            backoffUntil = Environment.TickCount64 + 2000;
            return dest.Count;
        }
    }

    public void Stop()
    {
        var h = handle;
        handle = null;
        activePath = "";
        bool ioSettled = !ioPending;
        if (h != null)
        {
            if (ioPending && overlappedPtr != 0 && !h.IsInvalid)
            {
                try
                {
                    if (CancelIoEx(h, overlappedPtr))
                    {
                        if (ioEvent != null && WaitForSingleObject(ioEvent, CancelWaitTimeoutMs) == WaitObject0)
                        {
                            GetOverlappedResult(h, overlappedPtr, out _, bWait: false);
                            ioSettled = true;
                        }
                    }
                    else if (Marshal.GetLastWin32Error() == ErrorNotFound)
                    {
                        // ERROR_NOT_FOUND can mean already completed OR mismatched request; positively verify completion.
                        if (GetOverlappedResult(h, overlappedPtr, out _, bWait: false)
                            || (ioEvent != null && WaitForSingleObject(ioEvent, 0) == WaitObject0))
                            ioSettled = true;
                    }
                }
                catch { }
            }
            else
            {
                ioSettled = true;
            }
            ioPending = false;
            try { h.Dispose(); } catch { }
        }
        else
        {
            ioSettled = true;
        }

        // Only release overlapped struct / pinned buffer / event once the kernel IRP is confirmed settled;
        // if a wedged driver ignored CancelIoEx past CancelWaitTimeoutMs, hand off ownership to a background
        // waiter so the Engine thread never blocks, kernel UAF is impossible, and memory is reclaimed once signaled.
        // Track outstanding deferred waiters via pendingDeferredStops so repeated Stop() calls with handle==null
        // never falsely overwrite an unsettled waiter back to settled.
        if (ioSettled)
        {
            if (overlappedPtr != 0)
            {
                Marshal.FreeHGlobal(overlappedPtr);
                overlappedPtr = 0;
            }
            if (bufPin.IsAllocated)
            {
                bufPin.Free();
                bufPtr = 0;
            }
            readBuf = null;
            if (ioEvent != null)
            {
                try { ioEvent.Dispose(); } catch { }
                ioEvent = null;
            }
        }
        else
        {
            Log.Write("被动 HID 读取取消超时，已转入后台等待释放避免引擎卡死");
            Interlocked.Increment(ref pendingDeferredStops);
            nint deferredOv = overlappedPtr;
            GCHandle deferredPin = bufPin;
            SafeWaitHandle? deferredEv = ioEvent;
            overlappedPtr = 0;
            bufPin = default;
            bufPtr = 0;
            readBuf = null;
            ioEvent = null;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                bool signaled = false;
                try
                {
                    if (deferredEv != null && !deferredEv.IsInvalid)
                        signaled = WaitForSingleObject(deferredEv, uint.MaxValue) == WaitObject0;
                }
                catch { }
                // ONLY free OVERLAPPED and pinned buffer when WaitForSingleObject explicitly returned WAIT_OBJECT_0
                // (never on WAIT_FAILED or exception while the kernel IRP could still touch those addresses).
                if (signaled)
                {
                    if (deferredOv != 0) try { Marshal.FreeHGlobal(deferredOv); } catch { }
                    if (deferredPin.IsAllocated) try { deferredPin.Free(); } catch { }
                    if (deferredEv != null) try { deferredEv.Dispose(); } catch { }
                    Interlocked.Decrement(ref pendingDeferredStops);
                }
            });
        }
    }

    public void Dispose() => Stop();
}
