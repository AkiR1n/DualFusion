using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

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

    static readonly int HeaderSize = Marshal.SizeOf<RawInputHeader>();

    internal readonly record struct RawFrame(Frame Frame, string DevicePath);

    readonly Dictionary<nint, string?> verifiedPaths = new();
    readonly HashSet<string> loggedRejects = new(StringComparer.OrdinalIgnoreCase);
    byte[] buffer = new byte[4096];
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

    // Legacy single-latest report copy helper preserved for unit tests and Game Bar raw buffer path.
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

    // Bounded Game Bar fallback reader (returns raw bytes of latest report).
    public int Read(byte[] output)
    {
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
                    len = CopyReport(buffer.AsSpan(HeaderSize, total - HeaderSize), output);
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

    // Bounded passive frame pump for Direct / Paused modes with verified per-device paths.
    public int DrainFrames(int waitMs, List<RawFrame> dest, out bool deviceChanged)
    {
        dest.Clear();
        deviceChanged = false;
        if (!registered) return 0;

        bool gotAny = false;
        bool changed = false;
        void DrainQueued()
        {
            int guard = 0;
            while (guard++ < 128 && PeekMessageW(out var m, window, 0, 0, 1))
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

// Read-only shared HID fallback listener for Direct mode when WM_INPUT (RIDEV_INPUTSINK) is blocked
// (e.g., standard-user DualFusion while an elevated window/game holds focus under Windows UIPI).
// Opens strictly GENERIC_READ + FILE_SHARE_READ|FILE_SHARE_WRITE without writing output or feature reports,
// so native DualSense games and BT simple/full report modes are never disturbed.
sealed class PassiveHidReader : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint attr, uint mode, uint flags, nint template);

    const uint GenericRead = 0x80000000u;
    const uint FileShareReadWrite = 3u;
    const uint OpenExisting = 3u;
    const uint FileFlagOverlapped = 0x40000000u;

    FileStream? stream;
    string activePath = "";
    byte[] readBuf = new byte[78];
    System.Threading.Tasks.Task<int>? pendingRead;
    long backoffUntil;

    public bool IsActive => stream != null;
    public string ActivePath => activePath;

    public bool TryEnsure(string devicePath, bool isBluetooth, long nowTick)
    {
        string norm = Reports.NormalizeDevicePath(devicePath);
        if (norm.Length == 0) { Stop(); return false; }
        if (stream != null && norm.Equals(activePath, StringComparison.OrdinalIgnoreCase))
            return true;
        Stop();
        if (nowTick < backoffUntil) return false;

        try
        {
            var handle = CreateFileW(norm, GenericRead, FileShareReadWrite, 0, OpenExisting, FileFlagOverlapped, 0);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                backoffUntil = nowTick + 2000;
                return false;
            }
            int reportLen = isBluetooth ? 78 : 64;
            if (readBuf.Length != reportLen) readBuf = new byte[reportLen];
            stream = new FileStream(handle, System.IO.FileAccess.Read, bufferSize: reportLen, isAsync: true);
            activePath = norm;
            pendingRead = stream.ReadAsync(readBuf, 0, readBuf.Length);
            return true;
        }
        catch
        {
            Stop();
            backoffUntil = nowTick + 2000;
            return false;
        }
    }

    public int DrainFrames(int waitMs, List<GameBarInput.RawFrame> dest)
    {
        dest.Clear();
        if (stream == null || pendingRead == null) return 0;

        try
        {
            if (!pendingRead.IsCompleted && waitMs > 0)
                pendingRead.Wait(waitMs);

            int guard = 0;
            while (stream != null && pendingRead != null && pendingRead.IsCompleted && guard++ < 24)
            {
                int n = pendingRead.GetAwaiter().GetResult();
                if (n <= 0)
                {
                    Stop();
                    backoffUntil = Environment.TickCount64 + 1500;
                    break;
                }
                if (Frame.Parse(readBuf.AsSpan(0, n), out var frame))
                    dest.Add(new GameBarInput.RawFrame(frame, activePath));
                pendingRead = stream.ReadAsync(readBuf, 0, readBuf.Length);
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
        var s = stream;
        stream = null;
        pendingRead = null;
        activePath = "";
        if (s != null)
        {
            try { s.Dispose(); } catch { }
        }
    }

    public void Dispose() => Stop();
}
